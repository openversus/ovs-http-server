using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using MongoDB.Driver;
using OpenVersus.Server.Core.Bans;
using OpenVersus.Server.Core.Hosting;
using OpenVersus.Server.Core.Ops;
using StackExchange.Redis;

namespace OpenVersus.Server.Core.Tests;

/// <summary>
/// `ovsctl bans show` and `bans stats` through the ops service, against a real Redis (database 15) and Mongo (a database
/// of its own, dropped), seeded with person bans and single values as the access service writes them, in a service with
/// the ban services (as the access service has). Runs with OVS_TEST_REDIS and OVS_TEST_MONGO, like OpsTests.
/// </summary>
[Collection(RedisTestDatabase.Name)]
public sealed class BanViewsTests : IAsyncLifetime
{
    private const int TestRedisDb = 15;
    private const string TestMongoDb = "ovs_ban_views_tests";
    private const string AliceSteam = "76561190000000101", CarolSteam = "76561190000000103", NoAccountSteam = "76561190000000199";
    private const string SharedIp = "198.51.100.10";
    private static readonly string? s_redis = Environment.GetEnvironmentVariable("OVS_TEST_REDIS");
    private static readonly string? s_mongo = Environment.GetEnvironmentVariable("OVS_TEST_MONGO");

    private readonly string _dir = Directory.CreateTempSubdirectory("ovs-ban-views-").FullName;
    private readonly ObjectId _alice = ObjectId.GenerateNewId(), _carol = ObjectId.GenerateNewId();
    private readonly string _aliceActive = Guid.NewGuid().ToString(), _aliceLifted = Guid.NewGuid().ToString(), _carolActive = Guid.NewGuid().ToString();
    private ObjectId _fileEntryId;
    private WebApplication? _app;
    private ConnectionMultiplexer? _seedRedis;
    private IMongoClient? _seedMongo;

    private static bool Configured => !string.IsNullOrEmpty(s_redis) && !string.IsNullOrEmpty(s_mongo);

    private IOpsService Ops => _app!.Services.GetRequiredService<IOpsService>();

    private IDatabase Redis => _seedRedis!.GetDatabase(TestRedisDb);

    private IMongoDatabase Mongo => _seedMongo!.GetDatabase(TestMongoDb);

    public async Task InitializeAsync()
    {
        if (!Configured)
        {
            return;
        }

        string[] parts = s_redis!.Split(':');
        string user = Environment.GetEnvironmentVariable("OVS_TEST_REDIS_USER") ?? "", pw = Environment.GetEnvironmentVariable("OVS_TEST_REDIS_PW") ?? "";
        _seedRedis = await ConnectionMultiplexer.ConnectAsync(new ConfigurationOptions
        {
            EndPoints = { { parts[0], parts.Length > 1 ? int.Parse(parts[1]) : 6379 } },
            User = user,
            Password = pw,
        });
        var mongoUrl = new MongoUrlBuilder(s_mongo) { DatabaseName = TestMongoDb };
        _seedMongo = new MongoClient(mongoUrl.ToMongoUrl());
        await _seedMongo.DropDatabaseAsync(TestMongoDb);
        await ClearRedisAsync();
        await SeedAsync();

        var builder = OpenVersusHost.CreateBuilder(new ServiceDefinition("banviewtest", "TEST_PORT", 1, 1),
        [
            "--TEST_PORT=0", "--Control:Port=0", "--Control:Socket=off",
            $"--REDIS={parts[0]}", $"--REDIS_PORT={(parts.Length > 1 ? parts[1] : "6379")}", $"--REDIS_USERNAME={user}", $"--REDIS_PW={pw}",
            $"--REDIS_DB={TestRedisDb}", $"--MONGODB_URI={mongoUrl.ToMongoUrl()}", $"--Bans:AutoBansFile={Path.Combine(_dir, "auto_bans.yaml")}",
        ]);
        builder.AddBans();
        _app = builder.Build();
        _app.UseOpenVersus();
        await _app.StartAsync();
    }

    public async Task DisposeAsync()
    {
        if (_app is not null)
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }

        if (_seedRedis is not null)
        {
            await ClearRedisAsync();
            _seedRedis.Dispose();
        }

        if (_seedMongo is not null)
        {
            await _seedMongo.DropDatabaseAsync(TestMongoDb);
        }

        Directory.Delete(_dir, recursive: true);
    }

    private async Task ClearRedisAsync()
    {
        foreach (var server in _seedRedis!.GetServers())
        {
            await foreach (var key in server.KeysAsync(TestRedisDb, "*"))
            {
                await Redis.KeyDeleteAsync(key);
            }
        }
    }

    private static BsonDocument PersonBan(string banId, ObjectId player, string name, DateTime at, string source, string ip, string steam, DateTime? liftedAt = null)
    {
        var doc = new BsonDocument
        {
            { "ban_id", banId }, { "at", at }, { "reason", $"{source} ban" }, { "source", source },
            { "player", new BsonDocument { { "id", player.ToString() }, { "name_at_ban", name }, { "attempted_name", "" }, { "created_at", "2026-01-01T00:00:00Z" } } },
            { "matched", new BsonDocument { { "list", "" }, { "term", "" } } },
            {
                "identifiers", new BsonDocument
                {
                    { "ip", ip }, { "steam_id", steam }, { "epic_id", "" }, { "hardware_id", "" }, { "install_id", "" },
                    { "device_ids", new BsonArray() }, { "device_ids_skipped", new BsonArray() },
                }
            },
        };
        if (liftedAt is { } lifted)
        {
            doc.AddRange(new BsonDocument { { "lifted_at", lifted }, { "lifted_reason", "a false positive" }, { "lifted_source", "manual" } });
        }

        return doc;
    }

    private static BsonDocument Value(string kind, string value, DateTime? createdAt, string file, DateTime? liftedAt = null)
    {
        var doc = new BsonDocument { { "kind", kind }, { "value", value }, { "source", "file" }, { "file", file }, { "note", $"{kind} entry" } };
        if (createdAt is { } at)
        {
            doc["created_at"] = at;
        }

        if (liftedAt is { } lifted)
        {
            doc.AddRange(new BsonDocument { { "lifted_at", lifted }, { "lifted_reason", "a false positive" }, { "lifted_source", "manual" } });
        }

        return doc;
    }

    // Active, newest first: Alice's ban, Carol's (sharing Alice's IP), the file entry of Alice's Steam id, a Steam id with
    // no account, a block, an install id with no date. Lifted: Alice's older ban, an IP entry.
    private async Task SeedAsync()
    {
        var now = DateTime.UtcNow;
        await Mongo.GetCollection<BsonDocument>("playertesters").InsertManyAsync(
        [
            new BsonDocument { { "_id", _alice }, { "name", "Alice" }, { "steamId", AliceSteam }, { "account", new BsonDocument("current_ip", SharedIp) } },
        ]);
        await Mongo.GetCollection<BsonDocument>(PersonBans.Collection).InsertManyAsync(
        [
            PersonBan(_aliceActive, _alice, "Alice", now.AddDays(-1), "manual", SharedIp, AliceSteam),
            PersonBan(_carolActive, _carol, "Carol", now.AddDays(-2), "sweep", SharedIp, CarolSteam),
            PersonBan(_aliceLifted, _alice, "Alice", now.AddDays(-10), "login", "198.51.100.11", AliceSteam, liftedAt: now.AddDays(-9)),
        ]);
        var fileEntry = Value("steam", AliceSteam, now.AddDays(-3), "steamid_bans.txt");
        await Mongo.GetCollection<BsonDocument>(BanStore.Values).InsertManyAsync(
        [
            fileEntry,
            Value("steam", NoAccountSteam, now.AddDays(-4), "steamid_bans.txt"),
            Value("cidr", "203.0.113.0/24", now.AddDays(-5), "cidr_bans.txt"),
            Value("ip", "192.0.2.9", now.AddDays(-6), "bans.txt", liftedAt: now.AddDays(-1)),
            Value("install", "0123456789abcdef0123456789abcdef", null, "installid_bans.txt"),
        ]);
        _fileEntryId = fileEntry["_id"].AsObjectId;
    }

    [SkippableFact]
    public async Task TheListingIsActiveBansNewestFirstAndLiftedOnesAreAskedFor()
    {
        Skip.IfNot(Configured, "set OVS_TEST_REDIS and OVS_TEST_MONGO to run");
        var active = (await Ops.BansAsync(null, null, null, null, null, 50)).Value!;
        Assert.Equal(6, active.Total);
        Assert.Equal(2, active.LiftedHidden);
        Assert.Equal(["person", "person", "steam", "steam", "cidr", "install"], active.Bans.Select(b => b.Kind));
        Assert.Equal([_aliceActive, _carolActive], active.Bans.Take(2).Select(b => b.BanId));
        Assert.Null(active.Bans[^1].At);
        Assert.Equal($"ovsctl bans lift steam {AliceSteam}", active.Bans[2].LiftCommand);
        // A single value's Mongo id looks like a player id: it is never shown.
        Assert.DoesNotContain(_fileEntryId.ToString(), JsonSerializer.Serialize(active, JsonSerializerOptions.Web));

        var lifted = (await Ops.BansAsync(null, "lifted", null, null, null, 50)).Value!;
        Assert.Equal(2, lifted.Total);
        Assert.Equal([null, _aliceLifted], lifted.Bans.Select(b => b.BanId));
        Assert.All(lifted.Bans, b => Assert.True(b.Lifted));
        Assert.Equal(8, (await Ops.BansAsync(null, "all", null, null, null, 0)).Value!.Bans.Count);

        var page = (await Ops.BansAsync(null, null, null, null, null, 2)).Value!;
        Assert.Equal(6, page.Total);
        Assert.Equal([_aliceActive, _carolActive], page.Bans.Select(b => b.BanId));

        Assert.Equal([_carolActive], (await Ops.BansAsync(null, null, "sweep", null, null, 50)).Value!.Bans.Select(b => b.BanId));
        Assert.Equal(2, (await Ops.BansAsync(null, null, null, "person", null, 50)).Value!.Total);
        Assert.Equal(["steam", "steam"], (await Ops.BansAsync(null, null, null, "steam", null, 50)).Value!.Bans.Select(b => b.Kind));
        Assert.Equal(3, (await Ops.BansAsync(null, null, null, null, DateTime.UtcNow.AddDays(-3.5), 50)).Value!.Total);
        Assert.NotNull((await Ops.BansAsync(null, null, null, "nonsense", null, 50)).Error);
    }

    [SkippableFact]
    public async Task ABanIdIsThatBanWhateverItsState()
    {
        Skip.IfNot(Configured, "set OVS_TEST_REDIS and OVS_TEST_MONGO to run");
        var view = (await Ops.BansAsync(_aliceLifted.ToUpperInvariant(), null, null, null, null, 50)).Value!;
        var ban = Assert.Single(view.Bans);
        Assert.Equal(_aliceLifted, ban.BanId);
        Assert.True(ban.Lifted);
        Assert.Equal(["ban id"], ban.Why);

        var unknown = await Ops.BansAsync(Guid.NewGuid().ToString(), null, null, null, null, 50);
        Assert.True(unknown.NotFound);
    }

    [SkippableFact]
    public async Task APlayersLookupHasTheirBansTheFileEntriesOnTheirIdentifiersAndOthersSharingThem()
    {
        Skip.IfNot(Configured, "set OVS_TEST_REDIS and OVS_TEST_MONGO to run");
        await BanStore.LoadAsync(Mongo, Redis, NullLogger.Instance, default);

        var view = (await Ops.BansAsync("alice", null, null, null, null, 50)).Value!;
        Assert.Equal(_alice.ToString(), view.Player!.Id);
        Assert.Equal("Alice", view.Player.Name);
        Assert.True(view.Player.BannedNow);
        Assert.NotNull(view.Player.BannedThrough);
        Assert.Equal(1, view.LiftedHidden);
        Assert.Equal(3, view.Total);
        Assert.Contains("player id", view.Bans.Single(b => b.BanId == _aliceActive).Why);
        Assert.Equal([$"steam {AliceSteam}"], view.Bans.Single(b => b.Kind == "steam").Why);
        Assert.Equal([$"ip {SharedIp}"], view.Bans.Single(b => b.BanId == _carolActive).Why);
        Assert.DoesNotContain(view.Bans, b => b.BanId == _aliceLifted);

        var all = (await Ops.BansAsync("alice", "all", null, null, null, 50)).Value!;
        Assert.Equal(4, all.Total);
        Assert.Contains(all.Bans, b => b.BanId == _aliceLifted);
    }

    [SkippableFact]
    public async Task ASteamIdWithNoAccountAndAnIpInsideABlockAreFound()
    {
        Skip.IfNot(Configured, "set OVS_TEST_REDIS and OVS_TEST_MONGO to run");
        var steam = (await Ops.BansAsync(NoAccountSteam, null, null, null, null, 50)).Value!;
        Assert.Null(steam.Player);
        var entry = Assert.Single(steam.Bans);
        Assert.Equal(NoAccountSteam, entry.Value);
        Assert.Equal([$"steam {NoAccountSteam}"], entry.Why);

        var ip = (await Ops.BansAsync("203.0.113.7", null, null, null, null, 50)).Value!;
        var block = Assert.Single(ip.Bans);
        Assert.Equal("203.0.113.0/24", block.Value);
        Assert.Equal(["ip 203.0.113.7 in 203.0.113.0/24"], block.Why);

        var nothing = (await Ops.BansAsync("192.0.2.9", null, null, null, null, 50)).Value!;
        Assert.Empty(nothing.Bans);
        Assert.Equal(1, nothing.LiftedHidden);
    }

    [SkippableFact]
    public async Task StatsCountTheBansAndCompareEachRedisSetWithMongo()
    {
        Skip.IfNot(Configured, "set OVS_TEST_REDIS and OVS_TEST_MONGO to run");
        await BanStore.LoadAsync(Mongo, Redis, NullLogger.Instance, default);
        await Redis.SetRemoveAsync("bans:steam", NoAccountSteam);
        await Redis.SetAddAsync("bans:steam", "76561190000000999");
        // A set Mongo expects nothing in.
        await Redis.SetAddAsync("bans:epic", "abcdef0123456789abcdef0123456789");

        var stats = (await Ops.BanStatsAsync()).Value!;

        Assert.Contains(new BanCountView(PersonBans.Collection, "source", "login", 0, 1), stats.Counts);
        Assert.Contains(new BanCountView(PersonBans.Collection, "kind", "person", 2, 1), stats.Counts);
        Assert.Contains(new BanCountView(BanStore.Values, "kind", "steam", 2, 0), stats.Counts);
        Assert.Contains(new BanCountView(BanStore.Values, "kind", "ip", 0, 1), stats.Counts);
        var steam = stats.Redis!.Single(k => k.Key == "bans:steam");
        Assert.Equal((3, 3, 1, 1), (steam.InRedis, steam.Expected, steam.Extra, steam.Missing));
        Assert.Equal(["76561190000000999"], steam.ExtraSample);
        Assert.Equal([NoAccountSteam], steam.MissingSample);
        var epic = stats.Redis!.Single(k => k.Key == "bans:epic");
        Assert.Equal((1, 0, 1, 0), (epic.InRedis, epic.Expected, epic.Extra, epic.Missing));
        var ip = stats.Redis!.Single(k => k.Key == "bans:ip");
        Assert.Equal((0, 0), (ip.Extra, ip.Missing));
    }
}
