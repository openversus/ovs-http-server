using System.Text.Json;
using System.Text.Json.Nodes;
using MongoDB.Bson;
using MongoDB.Driver;
using OpenVersus.Server.Core.Assets;
using OpenVersus.Server.Core.Compat;
using StackExchange.Redis;

namespace OpenVersus.Server.Core.CustomLobbies;

// Squad Fight (the ovs_squad_fight mutator, a custom lobby world buff): each player brings a squad of up to three
// fighters, picked before the match in the OpenVersus client's pregame picker (GET /ovs/squad, POST /ovs/squad/picks).
// Tag Team (the ovs_tag_team mutator) uses the same picker with two fighters: a down taunt tags in the other one.
// The server only keeps the picks and says whether a mode is on and how many fighters it takes; the client runs it.
// C# only, no TS counterpart.
//
// Redis, read     ssc_custom_lobby_player:{player} (the lobby a player is in; CustomLobbyService keeps it on the lobby for
//                 the 20 minutes of its match, so the match counts too), custom_lobby_ssc:{lobby} (its WorldBuffs, and its
//                 Teams: who else is in it, for the picks they share), squad_picks:{other player} (theirs)
// Redis, written  squad_picks:{player}: the player's picks, a JSON array of character slugs exactly as the client sent
//                 them (0 to 3, distinct, each in the roster); EX 2 hours, renewed by every save
// Mongo, read     dataassets: the enabled CharacterData rows (slug, assetPath); the enabled SkinData (assetPath,
//                 character_slug) and MvsPerkHsda (slug) rows a pick's skin and perks must be (SquadFight.Catalog)

/// <summary>Squad Fight: whether a player's lobby runs it, the fighters they can pick, and their picks.</summary>
public static class SquadFight
{
    /// <summary>The mutator (a custom lobby world buff) that turns the mode on.</summary>
    public const string Mutator = "ovs_squad_fight";

    /// <summary>
    /// The team style the lobby's Team Layout entry "Squad Fight" asks for (the game's ETeamStyleMC::Other, which its own Team
    /// Layout list never sends): a 1v1 lobby with <see cref="Mutator"/> on (Tuggernuts, 2026-11-17).
    /// </summary>
    public const string TeamStyle = "Other";

    /// <summary>
    /// The invite target the lobby's Team Layout entry "Tag Team" sends ("ovs:mode:tag_team"; Tuggernuts, 2026-11-20: Tag Team in
    /// Team Layout too): the game's ChangeTeamStyle only carries its own team styles (COUNT arrived as Other), and an invite is
    /// the one lobby request with free text. A 1v1 lobby with <see cref="TagMutator"/> on; nobody is invited.
    /// </summary>
    public const string ModeInvitePrefix = "ovs:mode:";

    /// <summary>The mutator that turns Tag Team on: the same picker, <see cref="TagSize"/> fighters.</summary>
    public const string TagMutator = "ovs_tag_team";

    /// <summary>The most fighters a squad holds (Squad Fight's squad; also the most a save takes).</summary>
    public const int Size = 3;

    /// <summary>Tag Team's fighters per player.</summary>
    public const int TagSize = 2;

    /// <summary>How long a player's picks are kept after their last save.</summary>
    public static readonly TimeSpan PicksTtl = TimeSpan.FromHours(2);

    // The Random tile is a CharacterData of its own, never a fighter.
    private const string Random = "character_ovs_random";

    /// <summary>A fighter a squad can take: its CharacterData slug and asset path, as stored.</summary>
    public sealed record Fighter(string Slug, string AssetPath);

    public static string PicksKey(string playerId) => $"squad_picks:{playerId}";

    /// <summary>
    /// Whether <paramref name="playerId"/> is in a custom lobby (or that lobby's match) whose world buffs include
    /// <see cref="Mutator"/>. A lobby that is gone, or not JSON, is no Squad Fight.
    /// </summary>
    public static async Task<bool> ActiveAsync(IDatabase redis, string playerId) =>
        (await WorldBuffsAsync(redis, playerId)).Contains(Mutator, StringComparer.Ordinal);

    /// <summary>
    /// Which picker mode <paramref name="playerId"/>'s custom lobby (or its match) runs: Squad Fight (<see cref="Mutator"/>,
    /// <see cref="Size"/> fighters), else Tag Team (<see cref="TagMutator"/>, <see cref="TagSize"/>), else none
    /// (inactive, <see cref="Size"/>, so the picker can still draw its grid).
    /// </summary>
    public static async Task<(bool Active, int Size)> ModeAsync(IDatabase redis, string playerId) =>
        await LobbyAsync(redis, playerId) is { } lobby ? ModeOf(lobby) : (false, Size);

    /// <summary>The picker mode a lobby document runs (see <see cref="ModeAsync"/>).</summary>
    public static (bool Active, int Size) ModeOf(JsonObject lobby)
    {
        var buffs = WorldBuffs(lobby);
        return buffs.Contains(Mutator, StringComparer.Ordinal) ? (true, Size)
            : buffs.Contains(TagMutator, StringComparer.Ordinal) ? (true, TagSize)
            : (false, Size);
    }

    /// <summary>The world buffs of the player's custom lobby; none when there is no lobby, or it is gone or not JSON.</summary>
    private static async Task<List<string>> WorldBuffsAsync(IDatabase redis, string playerId) =>
        await LobbyAsync(redis, playerId) is { } lobby ? WorldBuffs(lobby) : [];

    private static List<string> WorldBuffs(JsonObject lobby) =>
        lobby["WorldBuffs"] is JsonArray buffs
            // cjson writes an empty WorldBuffs as {}: not an array, no buffs.
            ? [.. buffs.Select(b => b is JsonValue v && v.TryGetValue(out string? slug) ? slug : null).OfType<string>()]
            : [];

    /// <summary>The player's custom lobby (or its match's) document; null when there is none, or it is gone or not JSON.</summary>
    private static async Task<JsonObject?> LobbyAsync(IDatabase redis, string playerId)
    {
        string? lobbyId = await redis.StringGetAsync(CustomLobbyService.PlayerKey(playerId));
        if (string.IsNullOrEmpty(lobbyId))
        {
            return null;
        }

        var raw = await redis.StringGetAsync(CustomLobbyService.LobbyKey(lobbyId));
        if (raw.IsNullOrEmpty)
        {
            return null;
        }

        try
        {
            return Js.Parse(raw.ToString()) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Another player in the player's lobby (or its match): their account id, their team, and their saved picks. A bot of the
    /// match (round 7) comes with <paramref name="Bot"/> and its <paramref name="PlayerIndex"/> (the game knows a bot by it).
    /// </summary>
    public sealed record Squadmate(string AccountId, int Team, List<string> Picks, bool Bot = false, int? PlayerIndex = null);

    /// <summary>
    /// The picks the other humans of <paramref name="playerId"/>'s custom lobby (or its match) saved, so every client can
    /// show (and, later, run) everyone's squad (Tuggernuts, 2026-10-30: "The server should share each other's picks"), and
    /// the player's own team. Players and teams as the lobby's Teams hold them ([{TeamIndex, Players: {id: player}}]);
    /// bots are left out (a bot has its one fighter, which the match itself shows). No lobby: no team, nobody.
    /// </summary>
    public static async Task<(int? Team, List<Squadmate> Others)> LobbySquadsAsync(IDatabase redis, string playerId)
    {
        if (await LobbyAsync(redis, playerId) is not { } lobby)
        {
            return (null, []);
        }

        var (team, others) = Members(lobby, playerId);
        var squads = new List<Squadmate>();
        foreach (var (id, index) in others)
        {
            squads.Add(new Squadmate(id, index, await PicksAsync(redis, id)));
        }

        return (team, squads);
    }

    /// <summary>
    /// The player's team in <paramref name="lobby"/> (null when they are not in its Teams) and the other humans, with their
    /// teams, in the order the lobby lists them.
    /// </summary>
    public static (int? Team, List<(string Id, int Team)> Others) Members(JsonObject lobby, string playerId)
    {
        int? team = null;
        var others = new List<(string Id, int Team)>();
        foreach (var t in (lobby["Teams"] as JsonArray ?? []).OfType<JsonObject>())
        {
            int index = t["TeamIndex"] is JsonValue v && v.TryGetValue(out int i) ? i : -1;
            foreach (var (id, player) in t["Players"] as JsonObject ?? [])
            {
                if (id == playerId)
                {
                    team = index;
                }
                else if (CustomLobbyService.IsHuman(player))
                {
                    others.Add((id, index));
                }
            }
        }

        return (team, others);
    }

    /// <summary>The other players' squads as GET /ovs/squad answers them: [{accountId, team, picks: [slug, ...]}, ...].</summary>
    public static JsonArray OthersJson(IEnumerable<Squadmate> others) =>
        new([.. others.Select(o =>
        {
            var other = new JsonObject { ["accountId"] = o.AccountId, ["team"] = o.Team, ["picks"] = PicksJson(o.Picks) };
            if (o.Bot)
            {
                // Round 7: a bot of the match, with its squad (pick 1 its fighter, the rest random) and its player index.
                other["bot"] = true;
                other["playerIndex"] = o.PlayerIndex;
            }

            return (JsonNode?)other;
        })]);

    /// <summary>
    /// The fighters a squad can take: the enabled CharacterData rows, by slug (ignoring case, then exactly), without
    /// Random and without the test characters (as the hiss leaves them out, DataAssets.EnabledAsync). Slugs keep the
    /// casing they are stored with.
    /// </summary>
    public static async Task<List<Fighter>> RosterAsync(IMongoDatabase mongo, CancellationToken ct)
    {
        var rows = await mongo.GetCollection<BsonDocument>("dataassets")
            .Find(new BsonDocument { { "assetType", "CharacterData" }, { "enabled", true } })
            .Project(new BsonDocument { { "slug", 1 }, { "assetPath", 1 } }).ToListAsync(ct);
        return rows
            .Select(r => (Slug: DataAssets.Str(r, "slug") ?? "", Path: DataAssets.Str(r, "assetPath") ?? ""))
            .Where(r => r.Slug.Length > 0 && r.Path.Length > 0 && !string.Equals(r.Slug, Random, StringComparison.OrdinalIgnoreCase)
                && !DataAssets.IsTestCharacter(r.Slug))
            .DistinctBy(r => r.Slug, StringComparer.Ordinal)
            .OrderBy(r => r.Slug, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.Slug, StringComparer.Ordinal)
            .Select(r => new Fighter(r.Slug, r.Path))
            .ToList();
    }

    /// <summary>The player's saved picks; none when there are none, they expired, or what is stored is not a JSON array.</summary>
    public static async Task<List<string>> PicksAsync(IDatabase redis, string playerId)
    {
        var raw = await redis.StringGetAsync(PicksKey(playerId));
        if (raw.IsNullOrEmpty)
        {
            return [];
        }

        try
        {
            return JsonNode.Parse(raw.ToString()) is JsonArray picks
                ? [.. picks.Select(p => p is JsonValue v && v.TryGetValue(out string? slug) ? slug : null).OfType<string>()]
                : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>Saves the player's picks (already <see cref="Validate"/>d) for <see cref="PicksTtl"/>.</summary>
    public static Task SavePicksAsync(IDatabase redis, string playerId, IReadOnlyList<string> picks) =>
        redis.StringSetAsync(PicksKey(playerId), Js.Stringify(PicksJson(picks)), PicksTtl);

    /// <summary>
    /// The picks in a POST /ovs/squad/picks body (<c>{"picks": [slug, ...]}</c>), or why they are refused: 0 to
    /// <see cref="Size"/> slugs, distinct, each a <paramref name="roster"/> fighter's exactly (no case folding: the client
    /// looks its fighters up by the slug it sent). A partial squad is allowed.
    /// </summary>
    public static (List<string>? Picks, string? Error) Validate(JsonNode? body, IReadOnlyCollection<Fighter> roster)
    {
        if (body is not JsonObject fields || fields["picks"] is not JsonArray list)
        {
            return (null, "picks must be an array of character slugs");
        }

        if (list.Count > Size)
        {
            return (null, $"at most {Size} picks");
        }

        var known = roster.Select(f => f.Slug).ToHashSet(StringComparer.Ordinal);
        var picks = new List<string>();
        foreach (var item in list)
        {
            if (item is not JsonValue value || !value.TryGetValue(out string? slug) || slug.Length == 0)
            {
                return (null, "picks must be character slugs");
            }

            if (picks.Contains(slug, StringComparer.Ordinal))
            {
                return (null, $"{slug} is picked twice");
            }

            if (!known.Contains(slug))
            {
                return (null, $"{slug} is not in the roster");
            }

            picks.Add(slug);
        }

        return (picks, null);
    }

    /// <summary>Picks as the routes answer them.</summary>
    public static JsonArray PicksJson(IEnumerable<string> picks) => new([.. picks.Select(p => (JsonNode?)JsonValue.Create(p))]);

    /// <summary>The roster as GET /ovs/squad answers it: [{slug, assetPath}, ...].</summary>
    public static JsonArray RosterJson(IEnumerable<Fighter> roster) =>
        new([.. roster.Select(f => (JsonNode?)new JsonObject { ["slug"] = f.Slug, ["assetPath"] = f.AssetPath })]);

    // ── The match's squads, frozen (online Squad Fight / Tag Team, 2026-10-30) ──────────────────────────────────────
    //
    // Both clients of a match run every player's swaps in their own simulation, so both must know every squad, the same
    // on both. The lobby's match records who plays it (its humans, by player index, as the match was launched); each
    // client locks its squad as its pregame ends (POST /ovs/squad/picks with "lock": true); once every human has locked,
    // or LockWait after the first lock, the squads are frozen once (SET NX) and every GET /ovs/squad gives that one copy.
    //
    // Redis, written  squad_skins:{player} (the skins chosen for picks: {slug: SkinData asset path}; EX PicksTtl, with the
    //                 picks), squad_match:{lobby} ({matchId, size, players: [{accountId, playerIndex, team}]}, at match
    //                 launch; EX MatchTtl), squad_lock:{match} (hash accountId -> {picks, skins}), squad_lock_start:{match}
    //                 (unix ms of the first lock, NX), squad_frozen:{match} (the frozen squads, NX); all EX MatchTtl

    /// <summary>How long a match's seats, locks and frozen squads are kept (as long as the lobby keeps its match).</summary>
    public static readonly TimeSpan MatchTtl = TimeSpan.FromMinutes(20);

    /// <summary>How long after the first lock the squads freeze even if a player has not locked (their saved picks then).</summary>
    public static readonly TimeSpan LockWait = TimeSpan.FromSeconds(5);

    public static string SkinsKey(string playerId) => $"squad_skins:{playerId}";

    public static string MatchKey(string lobbyId) => $"squad_match:{lobbyId}";

    public static string LockKey(string matchId) => $"squad_lock:{matchId}";

    public static string LockStartKey(string matchId) => $"squad_lock_start:{matchId}";

    public static string FrozenKey(string matchId) => $"squad_frozen:{matchId}";

    /// <summary>
    /// A player of a launched match: account id, player index and team, as the match was launched with them. Round 7
    /// (Tuggernuts: "can you not just assign the bot 2 extra random fighters?"): a Squad Fight match's bots are seats too,
    /// with <paramref name="Bot"/> set, the fighter the game gives them (<paramref name="Character"/>, a slug) and its skin
    /// (<paramref name="Skin"/>, an asset path, when the lobby has one).
    /// </summary>
    public sealed record Seat(string AccountId, int PlayerIndex, int Team, bool Bot = false, string? Character = null, string? Skin = null);

    /// <summary>A player's squad: picks (slugs) and the skins chosen for them ({slug: SkinData asset path}).</summary>
    public sealed record Squad(List<string> Picks, Dictionary<string, string> Skins, Dictionary<string, List<string>>? Perks = null);

    /// <summary>
    /// The skins in a picks body (<c>"skins": {slug: path}</c>, optional): for the picked slugs only (a choice for a fighter no
    /// longer picked is dropped), each an asset path ("/...", at most 512 characters). Null with the reason when "skins" is
    /// there but not that.
    /// </summary>
    public static (Dictionary<string, string>? Skins, string? Error) ValidateSkins(JsonNode? body, IReadOnlyCollection<string> picks)
    {
        var skins = new Dictionary<string, string>(StringComparer.Ordinal);
        if (body is not JsonObject fields || fields["skins"] is null)
        {
            return (skins, null);
        }

        if (fields["skins"] is not JsonObject map)
        {
            return (null, "skins must be an object of slug: skin asset path");
        }

        foreach (var (slug, value) in map)
        {
            if (value is not JsonValue v || !v.TryGetValue(out string? path) || path.Length is 0 or > 512 || path[0] != '/')
            {
                return (null, "skins must be skin asset paths");
            }

            if (picks.Contains(slug, StringComparer.Ordinal))
            {
                skins[slug] = path;
            }
        }

        return (skins, null);
    }

    // -- Perks per pick (2026-11-05, Tuggernuts: EDIT PERKS cycles each fighter through "all 6" of its perk sets) --------------
    //
    // The client picks one of six sets for each fighter (the game's three premade sets and the player's three custom pages
    // for that character, GET /ovs/squad "perkPages") and sends the set's perks, resolved: "perks": {slug: [perk slug, ...]}.
    // They are saved and locked with the picks and frozen into the match like the skins, so every client applies the same
    // perks when a fighter comes in.
    //
    // Redis, written  squad_perks:{player} ({slug: [perk slugs]}; EX PicksTtl, with the picks)
    // Mongo, read     perkpages {account_id: ObjectId}: perk_pages (as perks_get_all_pages reads it)

    /// <summary>The most perks a set holds (signature, team, strong ability, ability).</summary>
    public const int PerksPerSet = 4;

    public static string PerksKey(string playerId) => $"squad_perks:{playerId}";

    private static bool IsPerkSlug(string s) =>
        s.Length is > 5 and <= 96 && s.StartsWith("perk_", StringComparison.Ordinal) && s.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

    /// <summary>
    /// The perks in a picks body (<c>"perks": {slug: [perk slug, ...]}</c>, optional): for the picked slugs only, each 1 to
    /// <see cref="PerksPerSet"/> perk slugs ("perk_" and letters, digits, underscores). Null with the reason when "perks" is
    /// there but not that.
    /// </summary>
    public static (Dictionary<string, List<string>>? Perks, string? Error) ValidatePerks(JsonNode? body, IReadOnlyCollection<string> picks)
    {
        var perks = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        if (body is not JsonObject fields || fields["perks"] is null)
        {
            return (perks, null);
        }

        if (fields["perks"] is not JsonObject map)
        {
            return (null, "perks must be an object of slug: [perk slug, ...]");
        }

        foreach (var (slug, value) in map)
        {
            if (value is not JsonArray list || list.Count is 0 or > PerksPerSet)
            {
                return (null, $"perks must be lists of 1 to {PerksPerSet} perk slugs");
            }

            var set = new List<string>();
            foreach (var item in list)
            {
                if (item is not JsonValue v || !v.TryGetValue(out string? perk) || !IsPerkSlug(perk))
                {
                    return (null, "perks must be perk slugs");
                }

                set.Add(perk);
            }

            if (picks.Contains(slug, StringComparer.Ordinal))
            {
                perks[slug] = set;
            }
        }

        return (perks, null);
    }

    /// <summary>Saves the perks chosen for the player's picks, as long as the picks are kept.</summary>
    public static Task SavePerksAsync(IDatabase redis, string playerId, IReadOnlyDictionary<string, List<string>> perks) =>
        redis.StringSetAsync(PerksKey(playerId), Js.Stringify(PerksJson(perks)), PicksTtl);

    /// <summary>The perks the player chose for their picks; none when there are none or what is stored is not an object.</summary>
    public static async Task<Dictionary<string, List<string>>> PerksAsync(IDatabase redis, string playerId)
    {
        var raw = await redis.StringGetAsync(PerksKey(playerId));
        try
        {
            return !raw.IsNullOrEmpty && JsonNode.Parse(raw.ToString()) is JsonObject map ? Perks(map) : new(StringComparer.Ordinal);
        }
        catch (JsonException)
        {
            return new(StringComparer.Ordinal);
        }
    }

    private static Dictionary<string, List<string>> Perks(JsonObject map) =>
        map.Where(p => p.Value is JsonArray).ToDictionary(p => p.Key,
            p => ((JsonArray)p.Value!).Select(v => v is JsonValue s && s.TryGetValue(out string? perk) && IsPerkSlug(perk) ? perk : null).OfType<string>().Take(PerksPerSet).ToList(),
            StringComparer.Ordinal);

    private static JsonObject PerksJson(IReadOnlyDictionary<string, List<string>> perks) =>
        new(perks.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => KeyValuePair.Create(p.Key, (JsonNode?)new JsonArray([.. p.Value.Select(v => (JsonNode?)v)]))));

    /// <summary>
    /// The player's saved custom perk pages, as perks_get_all_pages reads them: <c>{character slug: {"0": {DisplayName,
    /// Description, Perks: [perk slug, ...]}, ...}}</c>; {} when there are none, the id is no ObjectId or the read fails.
    /// </summary>
    public static async Task<JsonObject> PerkPagesAsync(IMongoDatabase mongo, string playerId, CancellationToken ct)
    {
        if (!ObjectId.TryParse(playerId, out var id))
        {
            return [];
        }

        try
        {
            var doc = await mongo.GetCollection<BsonDocument>("perkpages").Find(new BsonDocument("account_id", id))
                .Project(new BsonDocument { { "perk_pages", 1 }, { "_id", 0 } }).Limit(1).FirstOrDefaultAsync(ct);
            return doc?.GetValue("perk_pages", BsonNull.Value) is BsonDocument pages && Lean.Value(pages) is JsonObject json ? json : [];
        }
        catch (Exception e) when (e is MongoException or TimeoutException or FormatException)
        {
            return [];
        }
    }

    // -- The catalog check (2026-11-05, the Squad Fight review) ----------------------------------------------------------
    //
    // Every client applies the frozen squads, so one player's skin path or perk slug is loaded by everyone in the match. A
    // skin must be an enabled SkinData row of the pick's fighter, a perk an enabled MvsPerkHsda row. What is not is dropped,
    // not refused: the pick keeps its default skin or the game's own perks, and the picks are still saved.

    /// <summary>What a pick may carry: the enabled skins by asset path (to their fighter's slug) and the enabled perk slugs.</summary>
    public sealed record Catalog(IReadOnlyDictionary<string, string> SkinFighters, IReadOnlySet<string> Perks);

    /// <summary>The enabled SkinData and MvsPerkHsda rows, as <see cref="Catalog"/>.</summary>
    public static async Task<Catalog> CatalogAsync(IMongoDatabase mongo, CancellationToken ct)
    {
        var rows = await mongo.GetCollection<BsonDocument>("dataassets")
            .Find(new BsonDocument { { "assetType", new BsonDocument("$in", new BsonArray { "SkinData", "MvsPerkHsda" }) }, { "enabled", true } })
            .Project(new BsonDocument { { "assetType", 1 }, { "slug", 1 }, { "assetPath", 1 }, { "character_slug", 1 } }).ToListAsync(ct);
        var skins = new Dictionary<string, string>(StringComparer.Ordinal);
        var perks = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            if (DataAssets.Str(row, "assetType") == "SkinData")
            {
                if (DataAssets.Str(row, "assetPath") is { Length: > 0 } path && DataAssets.Str(row, "character_slug") is { Length: > 0 } fighter)
                {
                    skins.TryAdd(path, fighter);
                }
            }
            else if (DataAssets.Str(row, "slug") is { Length: > 0 } perk)
            {
                perks.Add(perk);
            }
        }

        return new Catalog(skins, perks);
    }

    /// <summary>
    /// Drops from <paramref name="skins"/> and <paramref name="perks"/> what the catalog does not have: a skin that is not an
    /// enabled skin of that fighter (its slug compared ignoring case: skin rows do not always spell it as the fighter's row
    /// does), and a perk set with any perk that is not an enabled perk (the whole set, so the fighter gets the game's own
    /// perks rather than part of a set). Returns what was dropped, for the log.
    /// </summary>
    public static List<string> KeepKnown(Catalog catalog, Dictionary<string, string> skins, Dictionary<string, List<string>> perks)
    {
        var dropped = new List<string>();
        foreach (var (slug, path) in skins.ToList())
        {
            if (!catalog.SkinFighters.TryGetValue(path, out string? fighter) || !string.Equals(fighter, slug, StringComparison.OrdinalIgnoreCase))
            {
                skins.Remove(slug);
                dropped.Add($"skin {slug}={path}");
            }
        }

        foreach (var (slug, set) in perks.ToList())
        {
            if (set.FirstOrDefault(p => !catalog.Perks.Contains(p)) is { } unknown)
            {
                perks.Remove(slug);
                dropped.Add($"perks of {slug} ({unknown})");
            }
        }

        return dropped;
    }

    /// <summary>Whether a picks body asks to lock the squad for the match (<c>"lock": true</c>).</summary>
    public static bool WantsLock(JsonNode? body) => body is JsonObject fields && fields["lock"] is JsonValue v && v.TryGetValue(out bool b) && b;

    /// <summary>Saves the skins chosen for the player's picks, as long as the picks are kept.</summary>
    public static Task SaveSkinsAsync(IDatabase redis, string playerId, IReadOnlyDictionary<string, string> skins) =>
        redis.StringSetAsync(SkinsKey(playerId), Js.Stringify(SkinsJson(skins)), PicksTtl);

    /// <summary>The skins the player chose for their picks; none when there are none or what is stored is not an object.</summary>
    public static async Task<Dictionary<string, string>> SkinsAsync(IDatabase redis, string playerId)
    {
        var raw = await redis.StringGetAsync(SkinsKey(playerId));
        try
        {
            return !raw.IsNullOrEmpty && JsonNode.Parse(raw.ToString()) is JsonObject map ? Skins(map) : new(StringComparer.Ordinal);
        }
        catch (JsonException)
        {
            return new(StringComparer.Ordinal);
        }
    }

    private static Dictionary<string, string> Skins(JsonObject map) =>
        map.Where(p => p.Value is JsonValue v && v.TryGetValue(out string? _)).ToDictionary(p => p.Key, p => (string)p.Value!, StringComparer.Ordinal);

    private static JsonObject SkinsJson(IReadOnlyDictionary<string, string> skins) =>
        new(skins.OrderBy(s => s.Key, StringComparer.Ordinal).Select(s => KeyValuePair.Create(s.Key, (JsonNode?)JsonValue.Create(s.Value))));

    /// <summary>
    /// At a custom match's launch (CustomLobbyService), in a lobby that runs Squad Fight or Tag Team: who plays it, so the
    /// squads can be frozen for exactly them. Replaces the lobby's previous match's. Each human's saved picks (and their skins and
    /// perks) are cleared here too (2026-10-31, Tuggernuts: the pregame "still loaded with remembering the enemies fighters"): every pregame
    /// starts with none, and a client that asks before the other one has cleared its own no longer gets the last match's.
    /// </summary>
    public static async Task RecordMatchAsync(IDatabase redis, string lobbyId, string matchId, int size, IEnumerable<Seat> seats)
    {
        var seated = seats.ToList();
        foreach (var seat in seated.Where(s => !s.Bot))
        {
            // 2026-11-05: the skins and perks chosen for the picks go with them, so nothing of the last match is left over.
            await redis.KeyDeleteAsync(new RedisKey[] { PicksKey(seat.AccountId), SkinsKey(seat.AccountId), PerksKey(seat.AccountId) });
        }

        await RecordSeatsAsync(redis, lobbyId, matchId, size, seated);
    }

    /// <summary>
    /// At a custom match's launch without Squad Fight or Tag Team: the lobby's recorded match is dropped, so a player of the
    /// new match is told no squads (match null) rather than the last Squad Fight / Tag Team match's.
    /// </summary>
    public static Task ForgetMatchAsync(IDatabase redis, string lobbyId) => redis.KeyDeleteAsync(MatchKey(lobbyId));

    private static Task RecordSeatsAsync(IDatabase redis, string lobbyId, string matchId, int size, IEnumerable<Seat> seats) =>
        redis.StringSetAsync(MatchKey(lobbyId), Js.Stringify(new JsonObject
        {
            ["matchId"] = matchId,
            ["size"] = size,
            ["players"] = new JsonArray([.. seats.OrderBy(h => h.PlayerIndex).Select(h =>
            {
                var seat = new JsonObject { ["accountId"] = h.AccountId, ["playerIndex"] = h.PlayerIndex, ["team"] = h.Team };
                if (h.Bot)
                {
                    seat["bot"] = true;
                    seat["character"] = h.Character;
                    seat["skin"] = h.Skin;
                }

                return (JsonNode?)seat;
            })]),
        }), MatchTtl);

    /// <summary>The player's lobby's recorded match (id, size, seats) when they play in it; null otherwise.</summary>
    private static async Task<(string MatchId, int Size, List<Seat> Seats)?> MatchOfAsync(IDatabase redis, string playerId)
    {
        string? lobbyId = await redis.StringGetAsync(CustomLobbyService.PlayerKey(playerId));
        if (string.IsNullOrEmpty(lobbyId))
        {
            return null;
        }

        var raw = await redis.StringGetAsync(MatchKey(lobbyId));
        try
        {
            if (raw.IsNullOrEmpty || JsonNode.Parse(raw.ToString()) is not JsonObject match || match["matchId"] is not JsonValue id || !id.TryGetValue(out string? matchId))
            {
                return null;
            }

            int size = match["size"] is JsonValue s && s.TryGetValue(out int n) ? n : Size;
            var seats = (match["players"] as JsonArray ?? []).OfType<JsonObject>()
                .Select(p => new Seat((string?)p["accountId"] ?? "", (int?)p["playerIndex"] ?? -1, (int?)p["team"] ?? -1,
                    p["bot"] is JsonValue b && b.TryGetValue(out bool isBot) && isBot, (string?)p["character"], (string?)p["skin"]))
                .Where(p => p.AccountId.Length > 0).ToList();
            return seats.Any(s => s.AccountId == playerId) ? (matchId, size, seats) : null;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    /// <summary>
    /// The player's squad locked for their lobby's match (the first lock starts <see cref="LockWait"/>). False when they
    /// play in no recorded Squad Fight / Tag Team match. A lock after the freeze changes nothing.
    /// </summary>
    public static async Task<bool> LockAsync(IDatabase redis, string playerId, IReadOnlyList<string> picks, IReadOnlyDictionary<string, string> skins, DateTimeOffset now,
        IReadOnlyDictionary<string, List<string>>? perks = null)
    {
        if (await MatchOfAsync(redis, playerId) is not { } match)
        {
            return false;
        }

        var squad = new JsonObject { ["picks"] = PicksJson(picks), ["skins"] = SkinsJson(skins), ["perks"] = PerksJson(perks ?? new Dictionary<string, List<string>>()) };
        await redis.HashSetAsync(LockKey(match.MatchId), playerId, Js.Stringify(squad));
        await redis.KeyExpireAsync(LockKey(match.MatchId), MatchTtl);
        await redis.StringSetAsync(LockStartKey(match.MatchId), now.ToUnixTimeMilliseconds(), MatchTtl, When.NotExists);
        return true;
    }

    /// <summary>Whether the squads freeze now: every seat locked, or <see cref="LockWait"/> since the first lock.</summary>
    public static bool FreezeDue(int seats, int locked, long? firstLockMs, DateTimeOffset now) =>
        locked >= seats || (firstLockMs is { } first && now.ToUnixTimeMilliseconds() - first >= (long)LockWait.TotalMilliseconds);

    /// <summary>
    /// The player's match's squads as GET /ovs/squad answers them ("match"): null when the player plays in no recorded Squad
    /// Fight / Tag Team match; else <c>{matchId, frozen: false, locked, humans}</c> while waiting, frozen here when due, and
    /// once frozen the one stored copy, the same for every player: <c>{matchId, frozen: true, size, players: [{accountId,
    /// playerIndex, team, picks: [{slug, assetPath, skin, perks}]}]}</c> (by player index; skin null for the default, perks null
    /// for the game's own).
    /// </summary>
    public static async Task<JsonObject?> MatchSquadsAsync(IDatabase redis, string playerId, IReadOnlyCollection<Fighter> roster, DateTimeOffset now)
    {
        if (await MatchOfAsync(redis, playerId) is not { } match)
        {
            return null;
        }

        if (await FrozenAsync(redis, match.MatchId) is { } frozen)
        {
            return frozen;
        }

        // Round 7: the bots' squads, chosen once (the first ask locks them), so the pregame can show them before the freeze.
        await LockBotsAsync(redis, match.MatchId, match.Size, match.Seats, roster);
        var locks = await redis.HashGetAllAsync(LockKey(match.MatchId));
        var first = await redis.StringGetAsync(LockStartKey(match.MatchId));
        var humans = match.Seats.Where(s => !s.Bot).ToList();
        var lockedBy = locks.Select(e => e.Name.ToString()).Where(id => humans.Any(s => s.AccountId == id)).ToHashSet(StringComparer.Ordinal);
        // RedisValue.TryParse reads a missing key as 0 (true), which froze every match at its first poll, before any pick
        // (Tuggernuts' 2026-10-31 test: both squads random); no first lock is null.
        if (!FreezeDue(humans.Count, lockedBy.Count, !first.IsNullOrEmpty && first.TryParse(out long ms) ? ms : null, now))
        {
            return new JsonObject { ["matchId"] = match.MatchId, ["frozen"] = false, ["locked"] = lockedBy.Count, ["humans"] = humans.Count };
        }

        // Each seat's locked squad, else what they saved (a player who never locked: an older client, or no pregame).
        var squads = new Dictionary<string, Squad>(StringComparer.Ordinal);
        foreach (var seat in match.Seats)
        {
            var locked = locks.FirstOrDefault(e => e.Name == seat.AccountId);
            squads[seat.AccountId] = !locked.Value.IsNullOrEmpty && ParseSquad(locked.Value.ToString()) is { } squad
                ? squad
                : new Squad(await PicksAsync(redis, seat.AccountId), await SkinsAsync(redis, seat.AccountId), await PerksAsync(redis, seat.AccountId));
        }

        await redis.StringSetAsync(FrozenKey(match.MatchId), Js.Stringify(Freeze(match.MatchId, match.Size, match.Seats, squads, roster)), MatchTtl, When.NotExists);
        return await FrozenAsync(redis, match.MatchId);
    }

    /// <summary>
    /// Round 7: each bot seat's squad locked for the match, once (HSETNX, so every client and every ask gets the same): pick 1
    /// the fighter the game gives the bot (the roster's slug for it, matched ignoring case when no slug matches exactly: the
    /// lobby may store it in another casing; its lobby skin kept), then random roster fighters it does not have, up to
    /// <paramref name="size"/>.
    /// </summary>
    public static async Task LockBotsAsync(IDatabase redis, string matchId, int size, IEnumerable<Seat> seats, IReadOnlyCollection<Fighter> roster)
    {
        foreach (var seat in seats.Where(s => s.Bot))
        {
            if (await redis.HashExistsAsync(LockKey(matchId), seat.AccountId))
            {
                continue;
            }

            var squad = BotSquad(seat, size, roster);
            await redis.HashSetAsync(LockKey(matchId), seat.AccountId,
                Js.Stringify(new JsonObject { ["picks"] = PicksJson(squad.Picks), ["skins"] = SkinsJson(squad.Skins) }), When.NotExists);
            await redis.KeyExpireAsync(LockKey(matchId), MatchTtl);
        }
    }

    /// <summary>Round 7: a bot's squad (see <see cref="LockBotsAsync"/>).</summary>
    public static Squad BotSquad(Seat bot, int size, IReadOnlyCollection<Fighter> roster, Random? random = null)
    {
        random ??= System.Random.Shared;
        var picks = new List<string>();
        var skins = new Dictionary<string, string>(StringComparer.Ordinal);
        var own = roster.FirstOrDefault(f => string.Equals(f.Slug, bot.Character, StringComparison.Ordinal))
            ?? roster.FirstOrDefault(f => string.Equals(f.Slug, bot.Character, StringComparison.OrdinalIgnoreCase));
        if (own != null)
        {
            picks.Add(own.Slug);
            if (bot.Skin is { Length: > 1 } skin && skin[0] == '/')
            {
                skins[own.Slug] = skin;
            }
        }

        var unpicked = roster.Select(f => f.Slug).Where(slug => !picks.Contains(slug, StringComparer.OrdinalIgnoreCase)).ToList();
        while (picks.Count < size && unpicked.Count > 0)
        {
            int i = random.Next(unpicked.Count);
            picks.Add(unpicked[i]);
            unpicked.RemoveAt(i);
        }

        return new Squad(picks, skins);
    }

    /// <summary>
    /// Round 7: the bots of the player's match with their locked squads, as more "others" for GET /ovs/squad (the pregame
    /// shows them); none outside a recorded match or before their squads are locked.
    /// </summary>
    public static async Task<List<Squadmate>> MatchBotsAsync(IDatabase redis, string playerId)
    {
        if (await MatchOfAsync(redis, playerId) is not { } match || !match.Seats.Any(s => s.Bot))
        {
            return [];
        }

        var bots = new List<Squadmate>();
        foreach (var seat in match.Seats.Where(s => s.Bot))
        {
            var raw = await redis.HashGetAsync(LockKey(match.MatchId), seat.AccountId);
            if (!raw.IsNullOrEmpty && ParseSquad(raw.ToString()) is { } squad)
            {
                bots.Add(new Squadmate(seat.AccountId, seat.Team, squad.Picks, Bot: true, PlayerIndex: seat.PlayerIndex));
            }
        }

        return bots;
    }

    private static async Task<JsonObject?> FrozenAsync(IDatabase redis, string matchId)
    {
        var raw = await redis.StringGetAsync(FrozenKey(matchId));
        try
        {
            return raw.IsNullOrEmpty ? null : JsonNode.Parse(raw.ToString()) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static Squad? ParseSquad(string json)
    {
        try
        {
            return JsonNode.Parse(json) is JsonObject o
                ? new Squad([.. (o["picks"] as JsonArray ?? []).Select(p => p is JsonValue v && v.TryGetValue(out string? s) ? s : null).OfType<string>()],
                    o["skins"] is JsonObject map ? Skins(map) : new(StringComparer.Ordinal),
                    o["perks"] is JsonObject perkMap ? Perks(perkMap) : new(StringComparer.Ordinal))
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The frozen squads: each seat by player index with its picks (at most <paramref name="size"/>, roster fighters only,
    /// slugs exactly as picked) and each pick's chosen skin (null: the fighter's default). A squad short of
    /// <paramref name="size"/> (picks unknown, or not made in time) is filled with random roster fighters it does not
    /// already have (Tuggernuts, 2026-10-30), frozen here like any pick so every player gets the same ones.
    /// </summary>
    public static JsonObject Freeze(string matchId, int size, IEnumerable<Seat> seats, IReadOnlyDictionary<string, Squad> squads, IReadOnlyCollection<Fighter> roster,
        Random? random = null)
    {
        random ??= System.Random.Shared;
        var bySlug = roster.ToDictionary(f => f.Slug, StringComparer.Ordinal);
        return new JsonObject
        {
            ["matchId"] = matchId,
            ["frozen"] = true,
            ["size"] = size,
            ["players"] = new JsonArray([.. seats.OrderBy(s => s.PlayerIndex).Select(seat =>
            {
                var squad = squads.TryGetValue(seat.AccountId, out var s) ? s : new Squad([], []);
                var picks = squad.Picks.Where(bySlug.ContainsKey).Distinct(StringComparer.Ordinal).Take(size).ToList();
                var unpicked = roster.Select(f => f.Slug).Where(slug => !picks.Contains(slug, StringComparer.OrdinalIgnoreCase)).ToList();
                while (picks.Count < size && unpicked.Count > 0)
                {
                    int i = random.Next(unpicked.Count);
                    picks.Add(unpicked[i]);
                    unpicked.RemoveAt(i);
                }

                var player = new JsonObject
                {
                    ["accountId"] = seat.AccountId,
                    ["playerIndex"] = seat.PlayerIndex,
                    ["team"] = seat.Team,
                    ["picks"] = new JsonArray([.. picks.Select(slug => (JsonNode?)new JsonObject
                    {
                        ["slug"] = slug,
                        ["assetPath"] = bySlug[slug].AssetPath,
                        ["skin"] = squad.Skins.TryGetValue(slug, out string? skin) ? skin : null,
                        // 2026-11-05: the pick's perk set (perk slugs), null when none was chosen (the game's own perks then).
                        ["perks"] = squad.Perks?.TryGetValue(slug, out var perks) == true ? new JsonArray([.. perks.Select(v => (JsonNode?)v)]) : null,
                    })]),
                };
                if (seat.Bot)
                {
                    player["bot"] = true;   // round 7: a bot of the match, swapped on KO like a human
                }

                return (JsonNode?)player;
            })]),
        };
    }
}
