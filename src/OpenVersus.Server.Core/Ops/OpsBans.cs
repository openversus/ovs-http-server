using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using OpenVersus.Server.Core.Bans;
using OpenVersus.Server.Core.Control;
using StackExchange.Redis;

namespace OpenVersus.Server.Core.Ops;

/// <summary>
/// One ban, as `ovsctl bans show` lists it: a person ban (<paramref name="Kind"/> "person", from player_bans, with its
/// <paramref name="BanId"/>) or a single value (its kind: ip, cidr, steam, ..., from bans). A single value has no id to
/// show (its Mongo id looks like a player id): <paramref name="LiftCommand"/> is what lifts it. <paramref name="Source"/>
/// is "?" when the record has none; <paramref name="Reason"/> is a person ban's reason or a single value's note.
/// <paramref name="Why"/>: what a lookup matched it through.
/// </summary>
public sealed record BanEntryView(
    string Kind,
    string? BanId,
    DateTime? At,
    string Source,
    string Reason,
    bool Lifted,
    DateTime? LiftedAt,
    string? LiftedReason,
    string? LiftedSource,
    string? PlayerId,
    string? Name,
    string? AttemptedName,
    string? PlayerCreatedAt,
    string? Value,
    string? File,
    string? LiftCommand,
    IReadOnlyList<string> Identifiers,
    IReadOnlyList<string> DeviceIdsSkipped,
    string? MatchedList,
    string? MatchedTerm,
    IReadOnlyList<string> Why);

/// <summary>The player a lookup found: who, and whether a ban stops them right now (null: this service cannot check) and through what.</summary>
public sealed record BanPlayerHeader(string Id, string Name, bool? BannedNow, string? BannedThrough);

/// <summary>
/// Bans listed or looked up, newest first: <paramref name="Total"/> match, <paramref name="Bans"/> is the page;
/// <paramref name="LiftedHidden"/> lifted ones also match but were left out (active only was asked).
/// </summary>
public sealed record BanListView(long Total, IReadOnlyList<BanEntryView> Bans, long LiftedHidden, BanPlayerHeader? Player = null, string? Note = null);

/// <summary>How many bans of a collection (player_bans or bans) have a source or kind, active and lifted.</summary>
public sealed record BanCountView(string Collection, string By, string Name, long Active, long Lifted);

/// <summary>
/// A Redis ban set against what Mongo says it should hold: its size, the expected size, the values in it that no active
/// ban explains (<paramref name="Extra"/>), and the active values not in it (<paramref name="Missing"/>), with a few of each.
/// </summary>
public sealed record BanRedisKeyView(string Key, long InRedis, long Expected, long Extra, long Missing, IReadOnlyList<string> ExtraSample, IReadOnlyList<string> MissingSample);

/// <summary>The bans counted by source and kind, and each Redis set against Mongo (null: this service has no Redis).</summary>
public sealed record BanStatsView(IReadOnlyList<BanCountView> Counts, IReadOnlyList<BanRedisKeyView>? Redis);

// The bans as the access service keeps them, read for an administrator, and the lift of one ban record by its id.
internal sealed partial class OpsService
{
    private const string NoBans = "this service does not keep bans; ask the access service (--service access)";

    public async Task<ControlResult<BanListView>> BansAsync(string? query, string? state, string? source, string? kind, DateTime? since, int limit)
    {
        if (_services.GetService<IMongoDatabase>() is not { } mongo || Players is not { } players)
        {
            return NoMongo<BanListView>();
        }

        if (_services.GetService<IPersonBans>() is null)
        {
            return ControlResult<BanListView>.Refused(NoBans);
        }

        string wanted = (state ?? "active").Trim().ToLowerInvariant();
        if (wanted is not ("active" or "lifted" or "all"))
        {
            return ControlResult<BanListView>.Refused($"state must be active, lifted or all, not '{state}'");
        }

        string? kindFilter = string.IsNullOrWhiteSpace(kind) ? null : kind.Trim().ToLowerInvariant();
        if (kindFilter is not null && kindFilter != "person" && !BanValueKinds.Contains(kindFilter))
        {
            return ControlResult<BanListView>.Refused($"unknown kind '{kind}'; person, or one of: {string.Join(", ", BanValueKinds)}");
        }

        if (limit < 0)
        {
            return ControlResult<BanListView>.Refused("the limit is 0 (all) or more");
        }

        string? sourceFilter = string.IsNullOrWhiteSpace(source) ? null : source.Trim();
        var filter = new BanFilter(wanted, sourceFilter, kindFilter, since);
        var people = mongo.GetCollection<BsonDocument>(PersonBans.Collection);
        var values = mongo.GetCollection<BsonDocument>(BanStore.Values);

        if (string.IsNullOrWhiteSpace(query))
        {
            return ControlResult<BanListView>.Ok(await ListAsync(people, values, filter, limit));
        }

        string q = query.Trim();
        // A ban id names one ban, whatever its state. Only the dashed form: 32 bare hex digits are an Epic or install id.
        if (Guid.TryParseExact(q, "D", out var banId))
        {
            var record = await people.Find(Builders<BsonDocument>.Filter.Eq("ban_id", banId.ToString())).FirstOrDefaultAsync();
            return record is null
                ? ControlResult<BanListView>.Missing($"no ban with id {banId}")
                : ControlResult<BanListView>.Ok(new BanListView(1, [Entry(record, true, ["ban id"])], 0));
        }

        return ControlResult<BanListView>.Ok(await LookUpAsync(players, people, values, q, filter, limit));
    }

    private sealed record BanFilter(string State, string? Source, string? Kind, DateTime? Since)
    {
        public bool Matches(BsonDocument doc, bool person, bool ignoreState = false) =>
            (ignoreState || State == "all" || (State == "lifted") == IsLifted(doc))
            && (Source is null || (doc.GetValue("source", BsonNull.Value) is { IsString: true } s && s.AsString == Source))
            && (Kind is null || (person ? Kind == "person" : Kind == PersonBans.Str(doc, "kind")))
            && (Since is null || (DateOf(doc, person) is { } at && at >= Since.Value));

        public FilterDefinition<BsonDocument> Of(bool person, string? state = null)
        {
            var f = Builders<BsonDocument>.Filter;
            var all = (state ?? State) switch
            {
                "active" => BanStore.Active,
                "lifted" => f.Exists("lifted_at"),
                _ => f.Empty,
            };
            if (Source is not null)
            {
                all &= f.Eq("source", Source);
            }

            if (Kind is not null && !person)
            {
                all &= f.Eq("kind", Kind);
            }

            if (Since is { } since)
            {
                all &= f.Gte(person ? "at" : "created_at", since);
            }

            return all;
        }

        // Which collections the kind filter leaves.
        public bool People => Kind is null or "person";

        public bool Values => Kind is not "person";
    }

    private static async Task<BanListView> ListAsync(IMongoCollection<BsonDocument> people, IMongoCollection<BsonDocument> values, BanFilter filter, int limit)
    {
        long total = 0, liftedHidden = 0;
        var found = new List<BanEntryView>();
        foreach (var (collection, person) in new[] { (people, true), (values, false) })
        {
            if (person ? !filter.People : !filter.Values)
            {
                continue;
            }

            total += await collection.CountDocumentsAsync(filter.Of(person));
            if (filter.State == "active")
            {
                liftedHidden += await collection.CountDocumentsAsync(filter.Of(person, "lifted"));
            }

            // Newest first; Mongo puts a missing date last in a descending sort, as the merge below does.
            var page = collection.Find(filter.Of(person)).Sort(Builders<BsonDocument>.Sort.Descending(person ? "at" : "created_at"));
            foreach (var doc in await (limit > 0 ? page.Limit(limit) : page).ToListAsync())
            {
                found.Add(Entry(doc, person, []));
            }
        }

        return new BanListView(total, Newest(found, limit), liftedHidden);
    }

    private static List<BanEntryView> Newest(IEnumerable<BanEntryView> bans, int limit)
    {
        var sorted = bans.OrderBy(b => b.At is null).ThenByDescending(b => b.At);
        return [.. limit > 0 ? sorted.Take(limit) : sorted];
    }

    // Every way the query can match, none guessed: (a) a player it names, their bans and every ban on one of their
    // identifiers (past or present); (b) the query itself as each kind of identifier; (c) an IPv4 inside a block.
    private async Task<BanListView> LookUpAsync(IMongoCollection<BsonDocument> players, IMongoCollection<BsonDocument> people, IMongoCollection<BsonDocument> values,
        string q, BanFilter filter, int limit)
    {
        var f = Builders<BsonDocument>.Filter;
        var matches = new Dictionary<string, (BsonDocument Doc, bool Person, List<string> Why)>();
        void Add(BsonDocument doc, bool person, string why)
        {
            string key = person ? "p:" + doc["_id"] : $"v:{PersonBans.Str(doc, "kind")}\n{PersonBans.Str(doc, "value")}";
            if (!matches.TryGetValue(key, out var match))
            {
                matches[key] = match = (doc, person, []);
            }

            if (!match.Why.Contains(why))
            {
                match.Why.Add(why);
            }
        }

        var blocks = await values.Find(f.Eq("kind", "cidr")).ToListAsync();
        async Task AddIdentifierAsync(BanKind kind, string value, string? exceptPlayer)
        {
            string label = kind == BanKind.Player ? "player id" : $"{BanStore.ValueKind(kind)} {value}";
            foreach (var doc in await values.Find(f.In("kind", PersonBans.ValueKinds(kind)) & f.Eq("value", value)).ToListAsync())
            {
                Add(doc, false, label);
            }

            var onRecords = f.Eq(BanStore.RecordField(kind), value);
            if (exceptPlayer is not null)
            {
                onRecords &= f.Ne("player.id", exceptPlayer);
            }

            foreach (var doc in await people.Find(onRecords).ToListAsync())
            {
                Add(doc, true, label);
            }

            if (kind == BanKind.Ip)
            {
                foreach (var block in blocks.Where(b => BanService.InCidr(value, PersonBans.Str(b, "value"))))
                {
                    Add(block, false, $"ip {value} in {PersonBans.Str(block, "value")}");
                }
            }
        }

        // (a) A player: their own records, and every ban on an identifier of theirs (their records', lifted too, and the account's now).
        BanPlayerHeader? header = null;
        string? note = null;
        var found = await ResolveAsync(players, q);
        if (found.Value is { } account)
        {
            string id = account["_id"].AsObjectId.ToString();
            var own = await people.Find(f.Eq("player.id", id)).ToListAsync();
            foreach (var doc in own)
            {
                Add(doc, true, "player id");
            }

            var identifiers = own.SelectMany(r => PersonBans.IdentifiersOf(r).Known()).Concat(BanIdentifiers.OfPlayer(account).Known())
                .Where(k => k.Kind != BanKind.Player).Select(k => (k.Kind, Value: BanService.Canonical(k.Kind, k.Value))).Distinct();
            foreach (var (kind, value) in identifiers)
            {
                await AddIdentifierAsync(kind, value, id);
            }

            header = new BanPlayerHeader(id, PersonBans.Str(account, "name"), null, null);
            if (_services.GetService<IBanService>() is { } bans && Redis is not null)
            {
                var match = await bans.FindAsync(BanIdentifiers.OfPlayer(account));
                header = header with { BannedNow = match is not null, BannedThrough = match is null ? null : $"{BanStore.ValueKind(match.Kind)} {match.Value} ({match.Source})" };
            }
        }
        else if (found.Error is { } error && error.StartsWith("more than one", StringComparison.Ordinal))
        {
            note = error;
        }

        // (b) The query itself as every kind of identifier, in each kind's canonical form: a Steam id from a ban file with no account shows up.
        foreach (var kind in Enum.GetValues<BanKind>())
        {
            string value = BanService.Canonical(kind, q);
            if (value.Length > 0)
            {
                await AddIdentifierAsync(kind, value, null);
            }
        }

        foreach (var block in blocks.Where(b => PersonBans.Str(b, "value") == q))
        {
            Add(block, false, $"cidr {q}");
        }

        // (c) is AddIdentifierAsync's block check, for the query as an IP.
        var all = matches.Values.Where(m => filter.Matches(m.Doc, m.Person, ignoreState: true)).ToList();
        var shown = all.Where(m => filter.Matches(m.Doc, m.Person)).Select(m => Entry(m.Doc, m.Person, m.Why)).ToList();
        long liftedHidden = filter.State == "active" ? all.Count(m => IsLifted(m.Doc)) : 0;
        return new BanListView(shown.Count, Newest(shown, limit), liftedHidden, header, note);
    }

    private static bool IsLifted(BsonDocument doc) => doc.Contains("lifted_at");

    private static DateTime? DateOf(BsonDocument doc, bool person) =>
        doc.GetValue(person ? "at" : "created_at", BsonNull.Value) is { IsValidDateTime: true } at ? at.ToUniversalTime() : null;

    private static string? Text(BsonDocument? doc, string field) => PersonBans.Str(doc, field) is { Length: > 0 } s ? s : null;

    // Never the Mongo _id: a single value's looks like a player id.
    private static BanEntryView Entry(BsonDocument doc, bool person, IReadOnlyList<string> why)
    {
        string source = Text(doc, "source") ?? "?";
        bool lifted = IsLifted(doc);
        DateTime? liftedAt = doc.GetValue("lifted_at", BsonNull.Value) is { IsValidDateTime: true } l ? l.ToUniversalTime() : null;
        if (person)
        {
            var player = doc.GetValue("player", BsonNull.Value) as BsonDocument;
            var matched = doc.GetValue("matched", BsonNull.Value) as BsonDocument;
            var identifiers = doc.GetValue("identifiers", BsonNull.Value) as BsonDocument;
            var skipped = identifiers?.GetValue("device_ids_skipped", BsonNull.Value) is BsonArray list
                ? list.OfType<BsonDocument>().Select(d => $"{PersonBans.Str(d, "id")} (held by {(d.GetValue("holders", 0).IsNumeric ? d["holders"].ToInt64() : 0)} accounts)").ToList()
                : [];
            return new BanEntryView("person", Text(doc, "ban_id"), DateOf(doc, true), source, Text(doc, "reason") ?? "", lifted, liftedAt, Text(doc, "lifted_reason"), Text(doc, "lifted_source"),
                Text(player, "id"), Text(player, "name_at_ban"), Text(player, "attempted_name"), Text(player, "created_at"), null, null, null,
                [.. PersonBans.IdentifiersOf(doc).Known().Where(k => k.Kind != BanKind.Player).Select(k => $"{BanStore.ValueKind(k.Kind)} {k.Value}")],
                skipped, Text(matched, "list"), Text(matched, "term"), why);
        }

        string kind = Text(doc, "kind") ?? "?";
        string value = PersonBans.Str(doc, "value");
        return new BanEntryView(kind, null, DateOf(doc, false), source, Text(doc, "note") ?? "", lifted, liftedAt, Text(doc, "lifted_reason"), Text(doc, "lifted_source"),
            null, null, null, null, value, Text(doc, "file"), BanValueKinds.Contains(kind) && !lifted ? $"ovsctl bans lift {kind} {value}" : null,
            [], [], null, null, why);
    }

    public async Task<ControlResult<BanStatsView>> BanStatsAsync()
    {
        if (_services.GetService<IMongoDatabase>() is not { } mongo)
        {
            return NoMongo<BanStatsView>();
        }

        if (_services.GetService<IPersonBans>() is null)
        {
            return ControlResult<BanStatsView>.Refused(NoBans);
        }

        var counts = new List<BanCountView>();
        var fields = Builders<BsonDocument>.Projection.Include("source").Include("kind").Include("lifted_at");
        foreach (var (name, person) in new[] { (PersonBans.Collection, true), (BanStore.Values, false) })
        {
            var docs = await mongo.GetCollection<BsonDocument>(name).Find(FilterDefinition<BsonDocument>.Empty).Project(fields).ToListAsync();
            foreach (var (by, key) in new (string, Func<BsonDocument, string>)[] { ("source", d => Text(d, "source") ?? "?"), ("kind", d => person ? "person" : Text(d, "kind") ?? "?") })
            {
                counts.AddRange(docs.GroupBy(key).OrderBy(g => g.Key, StringComparer.Ordinal)
                    .Select(g => new BanCountView(name, by, g.Key, g.LongCount(d => !IsLifted(d)), g.LongCount(IsLifted))));
            }
        }

        List<BanRedisKeyView>? keys = null;
        if (Redis is { } redis)
        {
            keys = [];
            var expected = await BanStore.ExpectedAsync(mongo, default);
            foreach (string key in BanStore.Keys.Concat(expected.Keys).Distinct())
            {
                var want = expected.TryGetValue(key, out var set) ? set : [];
                var have = (await redis.SetMembersAsync(key)).ToHashSet();
                var extra = have.Where(v => !want.Contains(v)).Select(v => v.ToString()).Order(StringComparer.Ordinal).ToList();
                var missing = want.Where(v => !have.Contains(v)).Select(v => v.ToString()).Order(StringComparer.Ordinal).ToList();
                keys.Add(new BanRedisKeyView(key, have.Count, want.Count, extra.Count, missing.Count, [.. extra.Take(5)], [.. missing.Take(5)]));
            }
        }

        return ControlResult<BanStatsView>.Ok(new BanStatsView(counts, keys));
    }

    public async Task<ControlResult<UnbanView>> LiftBanByIdAsync(string banId, string reason)
    {
        if (_services.GetService<IMongoDatabase>() is null)
        {
            return NoMongo<UnbanView>();
        }

        if (_services.GetService<IPersonBans>() is not { } personBans)
        {
            return ControlResult<UnbanView>.Refused("this service does not lift bans; ask the access service (--service access)");
        }

        if (!Guid.TryParseExact(banId.Trim(), "D", out _))
        {
            return ControlResult<UnbanView>.Refused($"'{banId}' is not a ban id");
        }

        var lift = await personBans.LiftBanAsync(banId, Reason(reason), "manual");
        return lift switch
        {
            null => NoMongo<UnbanView>(),
            { Found: false } => ControlResult<UnbanView>.Missing($"no ban with id {banId.Trim()}"),
            { AlreadyLiftedAt: { } at } => ControlResult<UnbanView>.Refused($"ban {banId.Trim()} was already lifted at {at.ToString("yyyy-MM-dd HH:mm:ss'Z'", CultureInfo.InvariantCulture)}"),
            { Lift: { } l } => ControlResult<UnbanView>.Ok(new UnbanView(l.PlayerId, l.Name, l.LiftedBans, l.NoLongerBanned, l.StillBanned)),
            _ => ControlResult<UnbanView>.Missing($"no ban with id {banId.Trim()}"),
        };
    }
}
