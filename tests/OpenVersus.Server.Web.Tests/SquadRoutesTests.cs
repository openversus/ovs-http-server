using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using MongoDB.Bson;
using MongoDB.Driver;
using OpenVersus.Server.Core.Access;
using OpenVersus.Server.Core.CustomLobbies;
using OpenVersus.Server.TestSupport;
using StackExchange.Redis;

namespace OpenVersus.Server.Web.Tests;

/// <summary>
/// The Squad Fight pregame picker's routes, GET /ovs/squad and POST /ovs/squad/picks, against a real Redis (database 4,
/// OVS_TEST_REDIS) and Mongo (a database of its own, dropped: OVS_TEST_MONGO). The player is identified by an identify
/// token, as the OpenVersus client is.
/// </summary>
public sealed class SquadRoutesTests : IAsyncLifetime
{
    private const int TestRedisDb = 4;
    private const string TestMongoDb = "ovs_squad_tests";
    private const string Ip = "198.51.100.80";
    private static readonly string? s_redis = Environment.GetEnvironmentVariable("OVS_TEST_REDIS");
    private static readonly string? s_mongo = Environment.GetEnvironmentVariable("OVS_TEST_MONGO");

    private readonly string _player = ObjectId.GenerateNewId().ToString();
    private Factory? _factory;
    private ConnectionMultiplexer? _redis;
    private IMongoClient? _mongo;

    private static bool Configured => !string.IsNullOrEmpty(s_redis) && !string.IsNullOrEmpty(s_mongo);

    private IDatabase Redis => _redis!.GetDatabase(TestRedisDb);

    private sealed class Factory : ServiceFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            string[] parts = s_redis!.Split(':');
            builder.UseSetting("REDIS", parts[0]);
            builder.UseSetting("REDIS_PORT", parts.Length > 1 ? parts[1] : "6379");
            builder.UseSetting("REDIS_USERNAME", Environment.GetEnvironmentVariable("OVS_TEST_REDIS_USER") ?? "");
            builder.UseSetting("REDIS_PW", Environment.GetEnvironmentVariable("OVS_TEST_REDIS_PW") ?? "");
            builder.UseSetting("REDIS_DB", TestRedisDb.ToString());
            builder.UseSetting("MONGODB_URI", new MongoUrlBuilder(s_mongo) { DatabaseName = TestMongoDb }.ToMongoUrl().ToString());
            builder.UseSetting("Control:Port", "0");
            builder.UseSetting("Control:Socket", "off");
        }
    }

    public async Task InitializeAsync()
    {
        if (!Configured)
        {
            return;
        }

        string[] parts = s_redis!.Split(':');
        _redis = await ConnectionMultiplexer.ConnectAsync(new ConfigurationOptions
        {
            EndPoints = { { parts[0], parts.Length > 1 ? int.Parse(parts[1]) : 6379 } },
            User = Environment.GetEnvironmentVariable("OVS_TEST_REDIS_USER"),
            Password = Environment.GetEnvironmentVariable("OVS_TEST_REDIS_PW"),
        });
        _mongo = new MongoClient(new MongoUrlBuilder(s_mongo) { DatabaseName = TestMongoDb }.ToMongoUrl());
        await _mongo.DropDatabaseAsync(TestMongoDb);
        await ClearRedisAsync();

        // Mixed-case slugs as the game has them; Random, a test character, a disabled fighter and a skin are never picks.
        await _mongo.GetDatabase(TestMongoDb).GetCollection<BsonDocument>("dataassets").InsertManyAsync([
            Asset("CharacterData", "character_shaggy", "/Game/Panda_Main/Characters/Shaggy/character_shaggy.character_shaggy"),
            Asset("CharacterData", "character_Jason", "/Game/Character/Jason/character_Jason.character_Jason"),
            Asset("CharacterData", "character_C030", "/MvsSeason03/Character/C030/character_C030.character_C030"),
            Asset("CharacterData", "character_ovs_random", "/OVS/Rewards/Characters/Random/character_ovs_random.character_ovs_random"),
            Asset("CharacterData", "character_C022", "/Character_C022/Character/Character_C022.Character_C022"),
            Asset("CharacterData", "character_velma", "/Game/Panda_Main/Characters/Velma/Character_Velma.character_Velma", enabled: false),
            Asset("SkinData", "skin_shaggy_default", "/Game/Panda_Main/Characters/Shaggy/Skins/S01.S01"),
            // 2026-11-05, the catalog check: a skin of Jason's (its row spells the slug in lower case), a disabled one, and perks.
            Asset("SkinData", "skin_jason_default", "/Game/Character/Jason/Skins/S01.S01").Add("character_slug", "character_jason"),
            Asset("SkinData", "skin_jason_off", "/Game/Character/Jason/Skins/S02.S02", enabled: false).Add("character_slug", "character_Jason"),
            Asset("MvsPerkHsda", "perk_gen_boxer", "/Game/Perks/Boxer.Boxer_C"),
            Asset("MvsPerkHsda", "perk_gen_well_rounded", "/Game/Perks/WellRounded.WellRounded_C"),
        ]);
        await Redis.HashSetAsync($"connections:{_player}", [new HashEntry("id", _player)]);
        _factory = new Factory();
    }

    public async Task DisposeAsync()
    {
        if (_factory is not null)
        {
            await _factory.DisposeAsync();
        }

        if (_redis is not null)
        {
            await ClearRedisAsync();
            _redis.Dispose();
        }

        if (_mongo is not null)
        {
            await _mongo.DropDatabaseAsync(TestMongoDb);
        }
    }

    private async Task ClearRedisAsync()
    {
        foreach (var server in _redis!.GetServers())
        {
            await foreach (var key in server.KeysAsync(TestRedisDb, "*"))
            {
                await Redis.KeyDeleteAsync(key);
            }
        }
    }

    private static BsonDocument Asset(string type, string slug, string path, bool enabled = true) =>
        new() { { "assetType", type }, { "slug", slug }, { "assetPath", path }, { "enabled", enabled } };

    // The OpenVersus client: its identify token, from its own IP.
    private HttpClient Client(Factory? factory = null)
    {
        var client = (factory ?? _factory!).CreateClient();
        client.DefaultRequestHeaders.Add("x-real-ip", Ip);
        client.DefaultRequestHeaders.Add("x-hydra-access-token",
            AccessTokens.Sign(new JsonObject { ["id"] = _player }, ServiceFactory<Program>.IdentifySecret, TimeSpan.FromHours(1), DateTimeOffset.UtcNow));
        return client;
    }

    private Task PutInLobbyAsync(string worldBuffs)
    {
        string lobby = ObjectId.GenerateNewId().ToString();
        return Task.WhenAll(
            Redis.StringSetAsync($"ssc_custom_lobby_player:{_player}", lobby),
            Redis.StringSetAsync($"custom_lobby_ssc:{lobby}", $$"""{"MatchID":"{{lobby}}","GameModeSlug":"gm_classic_2v2","WorldBuffs":{{worldBuffs}}}"""));
    }

    private static async Task<(HttpStatusCode Status, JsonNode Body)> GetAsync(HttpClient client)
    {
        using var response = await client.GetAsync("/ovs/squad");
        return (response.StatusCode, JsonNode.Parse(await response.Content.ReadAsStringAsync())!);
    }

    private static async Task<(HttpStatusCode Status, JsonNode Body)> PostAsync(HttpClient client, string body)
    {
        using var response = await client.PostAsync("/ovs/squad/picks", new StringContent(body, Encoding.UTF8, "application/json"));
        return (response.StatusCode, JsonNode.Parse(await response.Content.ReadAsStringAsync())!);
    }

    private static string[] Strings(JsonNode? array) => [.. array!.AsArray().Select(n => (string)n!)];

    [SkippableFact]
    public async Task OutsideASquadFightLobbyItIsInactiveWithTheWholeRoster()
    {
        Skip.IfNot(Configured, "set OVS_TEST_REDIS and OVS_TEST_MONGO to run");

        var (status, body) = await GetAsync(Client());

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(["active", "size", "roster", "picks", "team", "others", "match", "perkPages"], body.AsObject().Select(p => p.Key));
        Assert.Equal("{}", body["perkPages"]!.ToJsonString()); // 2026-11-05: no saved perk pages yet
        Assert.Null(body["match"]);
        Assert.Equal((false, 3), ((bool?)body["active"], (int?)body["size"]));
        // By slug, ignoring case; slugs and paths as stored.
        Assert.Equal(["character_C030", "character_Jason", "character_shaggy"], body["roster"]!.AsArray().Select(f => (string?)f!["slug"]));
        Assert.Equal("/Game/Character/Jason/character_Jason.character_Jason", (string?)body["roster"]![1]!["assetPath"]);
        Assert.Equal(["slug", "assetPath"], body["roster"]![0]!.AsObject().Select(p => p.Key));
        Assert.Empty(body["picks"]!.AsArray());
    }

    [SkippableTheory]
    [InlineData("""["ovs_beta_speed"]""")]
    [InlineData("""{}""")]
    // A lobby without the mutator (an empty WorldBuffs is {} as cjson writes it).
    public async Task ALobbyWithoutSquadFightIsInactive(string worldBuffs)
    {
        Skip.IfNot(Configured, "set OVS_TEST_REDIS and OVS_TEST_MONGO to run");
        await PutInLobbyAsync(worldBuffs);

        var (status, body) = await GetAsync(Client());

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal((false, 3), ((bool?)body["active"], (int?)body["size"]));
        Assert.Equal(3, body["roster"]!.AsArray().Count);
    }

    [SkippableTheory]
    [InlineData("""["ovs_beta_speed","ovs_squad_fight"]""", 3)]
    [InlineData("""["ovs_tag_team"]""", 2)]
    [InlineData("""["ovs_beta_speed","ovs_tag_team"]""", 2)]
    // Squad Fight takes three fighters, Tag Team two; both on, Squad Fight's three.
    [InlineData("""["ovs_tag_team","ovs_squad_fight"]""", 3)]
    public async Task ALobbyWithSquadFightOrTagTeamIsActiveWithItsSize(string worldBuffs, int size)
    {
        Skip.IfNot(Configured, "set OVS_TEST_REDIS and OVS_TEST_MONGO to run");
        await PutInLobbyAsync(worldBuffs);

        var (status, body) = await GetAsync(Client());

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal((true, size), ((bool?)body["active"], (int?)body["size"]));
        Assert.Equal(3, body["roster"]!.AsArray().Count);
    }

    [SkippableFact]
    public async Task ValidPicksAreSavedForTwoHoursAndGivenBack()
    {
        Skip.IfNot(Configured, "set OVS_TEST_REDIS and OVS_TEST_MONGO to run");
        var client = Client();

        // A partial squad is saved as is, exactly as sent.
        var (status, body) = await PostAsync(client, """{"picks":["character_Jason","character_C030"]}""");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(["character_Jason", "character_C030"], Strings(body["picks"]));
        Assert.Equal("""["character_Jason","character_C030"]""", (string?)await Redis.StringGetAsync($"squad_picks:{_player}"));
        var ttl = await Redis.KeyTimeToLiveAsync($"squad_picks:{_player}");
        Assert.InRange(ttl!.Value, TimeSpan.FromHours(2) - TimeSpan.FromMinutes(1), TimeSpan.FromHours(2));
        Assert.Equal(["character_Jason", "character_C030"], Strings((await GetAsync(client)).Body["picks"]));

        // A full squad replaces it; an empty one clears it.
        (_, body) = await PostAsync(client, """{"picks":["character_shaggy","character_Jason","character_C030"]}""");
        Assert.Equal(["character_shaggy", "character_Jason", "character_C030"], Strings(body["picks"]));
        (status, body) = await PostAsync(client, """{"picks":[]}""");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Empty(body["picks"]!.AsArray());
        Assert.Empty((await GetAsync(client)).Body["picks"]!.AsArray());
    }

    [SkippableFact]
    // 2026-11-05 (the Squad Fight review): every client loads the frozen skins and perks, so only the catalog's are kept; the
    // rest is dropped and the picks still saved.
    public async Task OnlyTheCatalogsSkinsAndPerksAreKept()
    {
        Skip.IfNot(Configured, "set OVS_TEST_REDIS and OVS_TEST_MONGO to run");
        var client = Client();

        var (status, body) = await PostAsync(client, """
            {"picks":["character_Jason","character_C030","character_shaggy"],
             "skins":{"character_Jason":"/Game/Character/Jason/Skins/S01.S01","character_C030":"/Game/Character/Jason/Skins/S01.S01","character_shaggy":"/Game/Nope.Nope"},
             "perks":{"character_Jason":["perk_gen_boxer","perk_gen_well_rounded"],"character_C030":["perk_gen_boxer","perk_made_up"]}}
            """);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(["character_Jason", "character_C030", "character_shaggy"], Strings(body["picks"]));
        Assert.Equal("""{"character_Jason":"/Game/Character/Jason/Skins/S01.S01"}""", (string?)await Redis.StringGetAsync($"squad_skins:{_player}"));
        Assert.Equal("""{"character_Jason":["perk_gen_boxer","perk_gen_well_rounded"]}""", (string?)await Redis.StringGetAsync($"squad_perks:{_player}"));

        // A disabled skin is not the catalog's either.
        (status, _) = await PostAsync(client, """{"picks":["character_Jason"],"skins":{"character_Jason":"/Game/Character/Jason/Skins/S02.S02"}}""");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("{}", (string?)await Redis.StringGetAsync($"squad_skins:{_player}"));
    }

    [SkippableFact]
    // 2026-11-05: a match's launch clears each human's picks and the skins and perks chosen for them; a bot's seat clears nothing.
    public async Task AMatchsLaunchClearsThePicksSkinsAndPerks()
    {
        Skip.IfNot(Configured, "set OVS_TEST_REDIS and OVS_TEST_MONGO to run");
        var client = Client();
        await PostAsync(client, """{"picks":["character_Jason"],"skins":{"character_Jason":"/Game/Character/Jason/Skins/S01.S01"},"perks":{"character_Jason":["perk_gen_boxer"]}}""");
        Assert.True(await Redis.KeyExistsAsync($"squad_perks:{_player}"));

        await SquadFight.RecordMatchAsync(Redis, "lobby1", "match1", 3, [new SquadFight.Seat(_player, 0, 0), new SquadFight.Seat("bot1", 1, 1, Bot: true)]);

        Assert.False(await Redis.KeyExistsAsync($"squad_picks:{_player}"));
        Assert.False(await Redis.KeyExistsAsync($"squad_skins:{_player}"));
        Assert.False(await Redis.KeyExistsAsync($"squad_perks:{_player}"));
    }

    [SkippableTheory]
    [InlineData("""{"picks":["character_Jason","character_Jason"]}""", "character_Jason is picked twice")]
    [InlineData("""{"picks":["character_Jason","character_nobody"]}""", "character_nobody is not in the roster")]
    [InlineData("""{"picks":["character_jason"]}""", "character_jason is not in the roster")]
    [InlineData("""{"picks":["character_ovs_random"]}""", "character_ovs_random is not in the roster")]
    [InlineData("""{"picks":["character_C022"]}""", "character_C022 is not in the roster")]
    [InlineData("""{"picks":["character_velma"]}""", "character_velma is not in the roster")]
    [InlineData("""{"picks":["character_shaggy","character_Jason","character_C030","character_shaggy"]}""", "at most 3 picks")]
    [InlineData("""{"picks":[7]}""", "picks must be character slugs")]
    [InlineData("""{"picks":"character_Jason"}""", "picks must be an array of character slugs")]
    [InlineData("""["character_Jason"]""", "picks must be an array of character slugs")]
    [InlineData("""{"picks":[""", "Invalid JSON")]
    // Refused with the reason, and what was saved before stays.
    public async Task AnInvalidListIsRefusedAndNothingChanges(string request, string error)
    {
        Skip.IfNot(Configured, "set OVS_TEST_REDIS and OVS_TEST_MONGO to run");
        var client = Client();
        await PostAsync(client, """{"picks":["character_shaggy"]}""");

        var (status, body) = await PostAsync(client, request);

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal(error, (string?)body["error"]);
        Assert.Equal("""["character_shaggy"]""", (string?)await Redis.StringGetAsync($"squad_picks:{_player}"));
    }

    [SkippableFact]
    public async Task AnUnknownPlayerIsRefused()
    {
        Skip.IfNot(Configured, "set OVS_TEST_REDIS and OVS_TEST_MONGO to run");
        // No token, and nobody active at the IP; a token for a player with no session is no player either.
        var anonymous = _factory!.CreateClient();
        anonymous.DefaultRequestHeaders.Add("x-real-ip", "198.51.100.81");
        var stranger = _factory.CreateClient();
        stranger.DefaultRequestHeaders.Add("x-real-ip", "198.51.100.82");
        stranger.DefaultRequestHeaders.Add("x-hydra-access-token",
            AccessTokens.Sign(new JsonObject { ["id"] = ObjectId.GenerateNewId().ToString() }, ServiceFactory<Program>.IdentifySecret, TimeSpan.FromHours(1), DateTimeOffset.UtcNow));

        foreach (var client in new[] { anonymous, stranger })
        {
            var (status, body) = await GetAsync(client);
            Assert.Equal((HttpStatusCode.Unauthorized, "not_connected"), (status, (string?)body["error"]));
            (status, body) = await PostAsync(client, """{"picks":["character_Jason"]}""");
            Assert.Equal((HttpStatusCode.Unauthorized, "not_connected"), (status, (string?)body["error"]));
        }

        Assert.False(await Redis.KeyExistsAsync($"squad_picks:{_player}"));
    }
}
