using System.ComponentModel;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using OpenVersus.Server.Core.Compat;
using OpenVersus.Server.Core.FunFacts;
using OpenVersus.Server.Core.Lobbies;
using OpenVersus.Server.Core.Preferences;
using OpenVersus.Server.Core.Realtime;
using OpenVersus.Server.Core.Settings;
using StackExchange.Redis;

namespace OpenVersus.Server.Core.Matches;

// The lobby the game fetches after making one (create_party_lobby, create_arena_lobby), ported from the TS server's PUT
// /matches/:id (handlers/matches.ts handleMatches_id, branch infinity-war). The game keeps its own lobby id (it sends it
// to matchmaking later) and ignores the answer's id. Four answers, each the lobby as stored:
//   join           the lobby is someone else's: the player is added to it, and every member, the joiner and the owner
//                  included, is sent the lobby (below)
//   owner refresh  the player owns the lobby and it has 2+ players: everyone in it, in the lobby's mode
//   own            the player owns the lobby alone: the lobby, in its mode
//   arena          an Arena lobby, whoever asks: everyone in it on their teams (eight of two), nobody added or told
//   no lobby       nothing stored under the id (a custom lobby, kept apart: CustomLobbyService): the player alone, 1v1
//
// Redis, read     player_lobby:{player} (a lobby id), lobby:{id} (JSON, below),
//                 connections:{player} (GameplayPreferences, hydraUsername, username, wb_network_id, character, skin),
//                 player:{player} (character, skin: the owner's and the members' loadouts)
// Redis, written  lobby:{id} on a join that adds the player: the JSON as read with the player pushed onto playerIds
//                 (other fields kept as they were), EX 8 h when it then has 2+ players, else 1 h
// Sent (ws:send)  on every join, to every member, the three messages the TS websocket built from
//                 lobby:player_joined (handlePlayerJoinedLobby): lobby-join {lobby, match, party_id, players}, then the
//                 updates OnLobbyRuntimeDataUpdated and PlayerJoinedLobby, each carrying the lobby and its players. Built
//                 from each member's connections:{player} (preferences, character, skin, names, wb id), one rand and one
//                 time for all three; the lobby's GameVersion is "local" and it names its MatchID, as there
// Client gate     none: a player who must update may join and be joined (the TS server refused the join); what leads into
//                 a match is gated (ClientGameplayGate, MatchmakingRequestService)
//
// lobby:{id}: the lobby record (Lobbies/Lobby.cs), read and changed through LobbyStore; one with no playerIds (an older
// custom lobby) is no lobby there, and gets the solo answer.
//
// GameplayPreferences: the player's stored value, 0 included, 964 only when there is none (Core/Preferences; the TS
// server does the same since 2026-09-30, before which a 0 became 964 and a missing value NaN).
//
// Differences from the TS server: a lobby:{id} that is not JSON is treated as no lobby (the TS request fails and never answers); a
// token with no id is refused (the TS server would build a lobby for the player "undefined"); a token claim that is
// missing is sent as "" (the TS server sends undefined, a NaN double where the game expects a string); each player's
// Steam entry carries their Steam id, else Epic id, else account id (the TS server sends 76561195177950873 for everyone),
// in the answer and in the messages a join sends; a joining player's fighter, and each member's in the lobby a join sends
// them, is the one their lobby has (player:{player}, written by the lobby's creation and every loadout lock), then the
// session's, then Shaggy (the TS server read the session only, which has a fighter only once a matchmaking request has
// written one: a player who had not queued yet showed as Shaggy).
// A join that makes a solo party lobby a duo gives it the duo form of its mode (PartyLobby.Join: 1v1 and FFA are 2v2,
// ranked 1v1 is ranked 2v2), and the answer and messages say so (the TS server sent the stored mode, always 1v1). A
// join that adds the player cancels any search either of them was in, as join_party_lobby does (the TS PUT did not).
// lobby_redirect:{id} is not read: nothing writes it (the TS server read it on every request; redisSaveLobbyRedirect
// has no caller).
// The answers carry the stored lobby (2026-10-10): the player's own lobby is answered with its id, its creation date,
// its mode, the player's fighter and its kind's template (an Arena lobby with its own document); the TS server answered
// it, and any id with nothing stored, with a fixed fake (2025 dates, one rand, Wonder Woman, 1v1, new ids). An owner's
// refresh carries the lobby's mode; the TS server sent 2v2 for any lobby of two or more.

/// <summary>What the lobby answers carry about the game build (GAME_VERSION).</summary>
public sealed class LobbySettings
{
    [Description("The game build the lobby answers state (GameVersion; GAME_VERSION).")]
    public string GameVersion { get; set; } = "195303.1.1";

    [Description("The mode a login's new party lobby starts in, as the game names modes: 2v2, 1v1, or an event queue (evtq_2v2testinggrounds, evtq_1v1testinggrounds, evtq_ffa). An event queue that is closed at that moment (its days, Twosday, its switch) falls back to 2v2.")]
    // 2v2 since 2026-11-06: Testing Grounds is off (ranked plays its rules, Matchmaking/ModeRules.cs).
    public string LoginMode { get; set; } = "2v2";

    [Description("The address a player on this machine (127.0.0.1) is given to the matchmaker as, as the TS server's LOCAL_PUBLIC_IP does. Empty: 127.0.0.1 stays as it is.")]
    public string LocalPublicIp { get; set; } = "";
}

/// <summary>The player asking, from their session token.</summary>
public sealed record LobbyPlayer(string Id, string HydraUsername, string Username, string WbNetworkId, string SteamId = "", string EpicId = "");

public interface IPartyLobbyService
{
    /// <summary>The lobby answer for <paramref name="player"/> asking for <paramref name="matchId"/>; null when this service has no Redis.</summary>
    Task<JsonObject?> PutAsync(LobbyPlayer player, string matchId, CancellationToken ct = default);
}

internal sealed class PartyLobbyService(IServiceProvider services, IOptionsMonitor<LobbySettings> settings, TimeProvider time, ILogger<PartyLobbyService> log) : IPartyLobbyService
{
    private const string Avatar = "https://s3.amazonaws.com/wb-agora-hydra-ugc-dokken/identicons/identicon.584.png";
    // The TS server sends this avatar for every player.
    private const string SteamAvatar = "https://avatars.steamstatic.com/fef49e7fa7e1997310d705b2a6158ff8dc1cdfeb.jpg";

    public async Task<JsonObject?> PutAsync(LobbyPlayer player, string matchId, CancellationToken ct)
    {
        if (services.GetService<IConnectionMultiplexer>()?.GetDatabase() is not { } redis)
        {
            return null;
        }

        string me = player.Id;
        var connection = await HashAsync(redis, $"connections:{me}");
        if (connection.Count == 0 || !connection.ContainsKey("id"))
        {
            log.LogWarning("No Redis player connection found for player ID {Player}, cannot set loadout.", me);
        }

        if (await LobbyStore.PointerAsync(redis, me) is { } assigned && assigned != matchId
            && await LobbyStore.GetAsync(redis, assigned) is { } assignedLobby && assignedLobby.PlayerIds.Contains(me) && assignedLobby.OwnerId != me)
        {
            log.LogInformation("Player {Player} was force-joined into lobby {Lobby}, redirecting from {From}", me, assigned, matchId);
            matchId = assigned;
        }

        // A record with no playerIds (an older custom lobby) is no lobby to the store: the solo answer, as it always was.
        var lobby = matchId.Length > 0 ? await LobbyStore.GetAsync(redis, matchId) : null;
        // An Arena lobby is joined by join_arena_lobby, which tells the others; here it is only shown, as it stands.
        if (lobby is ArenaLobby arena)
        {
            return await ArenaAsync(redis, player, connection, matchId, arena);
        }

        // Twosday: no new party members; the player is answered alone, as with no lobby (Matchmaking/Twosday.cs).
        if (lobby is PartyLobby && lobby.OwnerId != me && !lobby.PlayerIds.Contains(me) && Matchmaking.Twosday.IsActive(services, time.GetUtcNow()))
        {
            log.LogInformation("[Twosday]: {Player} not joined to party lobby {Lobby}", me, matchId);
            return Alone(player, connection, matchId);
        }

        if (lobby is not null && lobby.OwnerId != me)
        {
            return await JoinAsync(redis, player, connection, matchId, lobby);
        }

        if (lobby is { PlayerIds.Count: > 1 })
        {
            return await RefreshAsync(redis, player, matchId, lobby);
        }

        return lobby is not null ? await OwnAsync(redis, player, connection, matchId, lobby) : Alone(player, connection, matchId);
    }

    private async Task<JsonObject> JoinAsync(IDatabase redis, LobbyPlayer player, Dictionary<string, string> connection, string matchId, Lobby lobby)
    {
        string me = player.Id;
        string ownerId = lobby.OwnerId;
        log.LogInformation("Player {Player} ({Name}) joining existing lobby {Lobby} owned by {Owner}", me, player.Username, matchId, ownerId);
        bool added = false;
        lobby = await LobbyStore.UpdateAsync(redis, matchId, joined =>
        {
            added = !joined.PlayerIds.Contains(me);
            if (!added)
            {
                return LobbyWrite.Keep;
            }

            joined.Join(me);
            log.LogInformation("Saved lobby state for {Lobby} with players: {Players}", matchId, string.Join(", ", joined.PlayerIds));
            return LobbyWrite.Save;
        }) ?? lobby;
        var playerIds = lobby.PlayerIds;
        if (added)
        {
            // An accepted invite ends any search either of them was in (as join_party_lobby does).
            await MatchmakingQueue.CancelAsync(redis, playerIds, "party-changed");
        }

        var ownerConnection = await HashAsync(redis, $"connections:{ownerId}");
        var ownerLoadout = await HashAsync(redis, $"player:{ownerId}");
        var myLoadout = await HashAsync(redis, $"player:{me}");
        string mode = Or(lobby.Mode, "1v1");
        var now = time.GetUtcNow();

        await TellMembersAsync(redis, player, matchId, ownerId, Or(player.Username, player.HydraUsername, "Unknown"), playerIds, mode);

        string ownerName = Or(Get(ownerConnection, "username"), lobby.OwnerUsername);
        // The owner's fighter as their lobby has it, else Shaggy; the joiner's, else their session's, else Shaggy.
        var members = new List<LobbyDocuments.Member>
        {
            new(ownerId, lobby.CreatedSeconds, Preferences(ownerConnection),
                Or(Get(ownerLoadout, "character"), "character_shaggy"), Or(Get(ownerLoadout, "skin"), "skin_shaggy_default")),
            new(me, now.ToUnixTimeSeconds(), Preferences(connection),
                Or(Get(myLoadout, "character"), Get(connection, "character"), "character_shaggy"), Or(Get(myLoadout, "skin"), Get(connection, "skin"), "skin_shaggy_default")),
        };
        string ownerUsername = lobby.OwnerUsername;
        return Match(
            updatedAt: now.ToUnixTimeSeconds(), createdAt: lobby.CreatedSeconds, rand: Random.Shared.NextDouble(),
            LobbyDocuments.Lobby(members, ownerId, settings.CurrentValue.GameVersion, mode, matchId: null),
            all: new JsonArray(
                Member(ownerId, hydraName: Or(Get(ownerConnection, "hydraUsername"), ownerUsername), wbId: Or(Get(ownerConnection, "wb_network_id"), ownerId), name: ownerName, hydraListed: Or(Get(ownerConnection, "hydraUsername"), ownerUsername), PlatformId(ownerId, ownerConnection)),
                Member(me, hydraName: player.HydraUsername, wbId: player.WbNetworkId, name: player.Username, hydraListed: player.HydraUsername, PlatformId(me, connection, player))),
            current: new JsonArray(ownerId, me), count: 2,
            templateAt: now.ToUnixTimeSeconds(), templateId: ObjectId.GenerateNewId().ToString(), id: matchId, template: lobby.Template);
    }

    private async Task<JsonObject> RefreshAsync(IDatabase redis, LobbyPlayer player, string matchId, Lobby lobby)
    {
        var playerIds = lobby.PlayerIds;
        log.LogInformation("OWNER REFRESH: Player {Player} ({Name}) refreshing their own lobby {Lobby} with {Count} players", player.Id, player.Username, matchId, playerIds.Count);
        var now = time.GetUtcNow();
        var members = new List<LobbyDocuments.Member>();
        var all = new JsonArray();
        for (int i = 0; i < playerIds.Count; i++)
        {
            string pid = playerIds[i];
            var connection = await HashAsync(redis, $"connections:{pid}");
            var loadout = await HashAsync(redis, $"player:{pid}");
            // Each fighter as their lobby has it, else Shaggy.
            members.Add(new LobbyDocuments.Member(pid, i == 0 ? lobby.CreatedSeconds : now.ToUnixTimeSeconds(), Preferences(connection),
                Or(Get(loadout, "character"), "character_shaggy"), Or(Get(loadout, "skin"), "skin_shaggy_default")));
            all.Add(Member(pid,
                hydraName: Or(Get(connection, "hydraUsername"), Get(connection, "username"), "Unknown"),
                wbId: Or(Get(connection, "wb_network_id"), pid),
                name: Or(Get(connection, "username"), "Unknown"),
                hydraListed: Or(Get(connection, "hydraUsername"), "Unknown"),
                PlatformId(pid, connection)));
        }

        return Match(
            updatedAt: now.ToUnixTimeSeconds(), createdAt: lobby.CreatedSeconds, rand: Random.Shared.NextDouble(),
            LobbyDocuments.Lobby(members, lobby.OwnerId, settings.CurrentValue.GameVersion, Or(lobby.Mode, "2v2"), matchId: null),
            all, current: new JsonArray([.. playerIds.Select(id => (JsonNode)id)]), count: playerIds.Count,
            templateAt: now.ToUnixTimeSeconds(), templateId: matchId, id: matchId, template: lobby.Template);
    }

    // The player's own lobby with only them in it: the lobby's id, creation and mode, their fighter as their lobby has it
    // (player:{player}, then the session's, then Shaggy). A rift lobby gets the party shape in its mode (what its create sent).
    private async Task<JsonObject> OwnAsync(IDatabase redis, LobbyPlayer player, Dictionary<string, string> connection, string matchId, Lobby lobby)
    {
        string me = player.Id;
        var loadout = await HashAsync(redis, $"player:{me}");
        string character = Or(Get(loadout, "character"), Get(connection, "character"), "character_shaggy");
        string skin = Or(Get(loadout, "skin"), Get(connection, "skin"), "skin_shaggy_default");
        string version = settings.CurrentValue.GameVersion;
        var now = time.GetUtcNow();
        var serverData = LobbyDocuments.Lobby([new LobbyDocuments.Member(me, lobby.CreatedSeconds, Preferences(connection), character, skin)], me, version, Or(lobby.Mode, PartyLobby.LoginMode), matchId: null);
        return Match(
            updatedAt: now.ToUnixTimeSeconds(), createdAt: lobby.CreatedSeconds, rand: Random.Shared.NextDouble(), serverData,
            all: new JsonArray(Member(me, hydraName: player.HydraUsername, wbId: player.WbNetworkId, name: player.Username, hydraListed: player.HydraUsername, PlatformId(me, connection, player))),
            current: new JsonArray(me), count: 1,
            templateAt: now.ToUnixTimeSeconds(), templateId: matchId, id: matchId, template: lobby.Template);
    }

    // An Arena lobby as it stands: its document from the store (ArenaLobbyService.DocumentAsync) and every player in it.
    private async Task<JsonObject> ArenaAsync(IDatabase redis, LobbyPlayer player, Dictionary<string, string> connection, string matchId, ArenaLobby lobby)
    {
        long now = time.GetUtcNow().ToUnixTimeSeconds();
        var all = new JsonArray();
        foreach (string pid in lobby.PlayerIds)
        {
            if (pid == player.Id)
            {
                all.Add(Member(pid, hydraName: player.HydraUsername, wbId: player.WbNetworkId, name: player.Username, hydraListed: player.HydraUsername, PlatformId(pid, connection, player)));
                continue;
            }

            var other = await HashAsync(redis, $"connections:{pid}");
            all.Add(Member(pid,
                hydraName: Or(Get(other, "hydraUsername"), Get(other, "username"), "Unknown"),
                wbId: Or(Get(other, "wb_network_id"), pid),
                name: Or(Get(other, "username"), "Unknown"),
                hydraListed: Or(Get(other, "hydraUsername"), "Unknown"),
                PlatformId(pid, other)));
        }

        return Match(
            updatedAt: now, createdAt: lobby.CreatedSeconds, rand: Random.Shared.NextDouble(),
            await Arenas.ArenaLobbyService.DocumentAsync(redis, lobby, settings.CurrentValue.GameVersion, now),
            all, current: new JsonArray([.. lobby.PlayerIds.Select(id => (JsonNode)id)]), count: lobby.PlayerIds.Count,
            templateAt: now, templateId: matchId, id: matchId, template: lobby.Template);
    }

    // Nothing stored under the id: the player alone, under the id the game asked for, with the session's fighter, in 1v1
    // (the TS server's answer, whose dates, rand, Wonder Woman and new ids were fixed fakes).
    private JsonObject Alone(LobbyPlayer player, Dictionary<string, string> connection, string matchId)
    {
        string me = player.Id;
        long seconds = time.GetUtcNow().ToUnixTimeSeconds();
        string character = Or(Get(connection, "character"), "character_shaggy"), skin = Or(Get(connection, "skin"), "skin_shaggy_default");
        return Match(
            updatedAt: seconds, createdAt: seconds, rand: Random.Shared.NextDouble(),
            LobbyDocuments.Lobby([new LobbyDocuments.Member(me, seconds, Preferences(connection), character, skin)],
                me, settings.CurrentValue.GameVersion, "1v1", matchId: null),
            all: new JsonArray(Member(me, hydraName: player.HydraUsername, wbId: player.WbNetworkId, name: player.Username, hydraListed: player.HydraUsername, PlatformId(me, connection, player))),
            current: new JsonArray(me), count: 1,
            templateAt: seconds, templateId: ObjectId.GenerateNewId().ToString(), id: matchId.Length > 0 ? matchId : ObjectId.GenerateNewId().ToString());
    }

    /// <summary>The match document every answer and a join's messages share, its template the lobby's kind; its keys in the TS server's order.</summary>
    private static JsonObject Match(long updatedAt, long createdAt, double rand, JsonObject serverData,
        JsonArray all, JsonArray current, int count, long templateAt, string templateId, string id, string template = PartyLobby.TemplateName) => new()
    {
        ["updated_at"] = LobbyDocuments.Date(updatedAt),
        ["created_at"] = LobbyDocuments.Date(createdAt),
        ["account_id"] = null,
        ["completion_time"] = null,
        ["name"] = "white-green-wind-breeze-OS5dF",
        ["state"] = "open",
        ["access_level"] = "public",
        ["origin"] = "client",
        ["rand"] = rand,
        ["winning_team"] = new JsonArray(),
        ["win"] = new JsonArray(),
        ["loss"] = new JsonArray(),
        ["draw"] = null,
        ["arbitration"] = null,
        ["data"] = new JsonObject(),
        ["server_data"] = serverData,
        ["players"] = new JsonObject { ["all"] = all, ["current"] = current, ["count"] = count },
        ["matchmaking"] = null,
        ["cluster"] = "ec2-us-east-1-dokken",
        ["last_warning_time"] = null,
        ["template"] = new JsonObject
        {
            ["type"] = "async",
            ["name"] = template,
            ["slug"] = template,
            ["min_players"] = 2,
            ["max_players"] = 2,
            ["game_server_integration_enabled"] = false,
            ["game_server_config"] = null,
            ["created_at"] = LobbyDocuments.Date(templateAt),
            ["updated_at"] = LobbyDocuments.Date(templateAt),
            ["data"] = new JsonObject(),
            ["id"] = templateId,
        },
        ["criteria"] = new JsonObject { ["slug"] = null },
        ["shortcode"] = null,
        ["id"] = id,
        ["access"] = "public",
    };

    // What a join sends every member (the TS websocket's handlePlayerJoinedLobby): the lobby with everyone on team 0 in
    // lobby order, each from their own session (connections:{player}) and their fighter as their lobby has it
    // (player:{player}, then the session's), and the same three messages to each of them.
    private async Task TellMembersAsync(IDatabase redis, LobbyPlayer joiner, string lobbyId, string ownerId, string joinedUsername, List<string> memberIds, string mode)
    {
        long now = time.GetUtcNow().ToUnixTimeSeconds();
        var members = new List<LobbyDocuments.Member>();
        var connections = new Dictionary<string, Dictionary<string, string>>();
        foreach (string pid in memberIds)
        {
            var connection = connections[pid] = await HashAsync(redis, $"connections:{pid}");
            var loadout = await HashAsync(redis, $"player:{pid}");
            members.Add(new LobbyDocuments.Member(pid, now, Preferences(connection),
                Or(Get(loadout, "character"), Get(connection, "character"), "character_shaggy"), Or(Get(loadout, "skin"), Get(connection, "skin"), "skin_shaggy_default")));
        }

        var lobby = LobbyDocuments.Lobby(members, ownerId, gameVersion: "local", mode, matchId: lobbyId);
        var all = new JsonArray();
        foreach (string pid in memberIds)
        {
            var connection = connections[pid];
            string name = Or(Get(connection, "username"), Get(connection, "hydraUsername"), joinedUsername, "Unknown");
            string hydraName = Or(Get(connection, "hydraUsername"), name);
            all.Add(Member(pid, hydraName, wbId: Or(Get(connection, "wb_network_id"), pid), name, hydraListed: hydraName,
                PlatformId(pid, connection, pid == joiner.Id ? joiner : null)));
        }

        var players = new JsonObject { ["all"] = all, ["current"] = new JsonArray([.. memberIds.Select(id => (JsonNode)id)]), ["count"] = memberIds.Count };
        var match = Match(now, now, Random.Shared.NextDouble(), (JsonObject)lobby.DeepClone(), (JsonArray)all.DeepClone(),
            (JsonArray)players["current"]!.DeepClone(), memberIds.Count, now, lobbyId, lobbyId);
        var lobbyJoin = new JsonObject
        {
            ["data"] = new JsonObject(),
            ["payload"] = new JsonObject { ["lobby"] = lobby.DeepClone(), ["match"] = match, ["party_id"] = lobbyId, ["players"] = players.DeepClone() },
            ["header"] = "",
            ["cmd"] = "lobby-join",
        };
        var runtimeData = PlayerMessages.Update(new JsonObject
        {
            ["template_id"] = "OnLobbyRuntimeDataUpdated",
            ["LobbyId"] = lobbyId,
            ["ModeString"] = mode,
            ["lobby"] = lobby.DeepClone(),
            ["players"] = players.DeepClone(),
        }, new JsonObject { ["match"] = new JsonObject { ["id"] = lobbyId } });
        var joined = PlayerMessages.Update(new JsonObject
        {
            ["template_id"] = "PlayerJoinedLobby",
            ["LobbyId"] = lobbyId,
            ["ModeString"] = mode,
            ["lobby"] = lobby,
            ["JoinedPlayerId"] = joiner.Id,
            ["players"] = players,
        }, new JsonObject { ["match"] = new JsonObject { ["id"] = lobbyId } });
        foreach (var message in new[] { lobbyJoin, runtimeData, joined })
        {
            await PlayerMessages.SendAsync(redis, memberIds, message);
        }

        log.LogInformation("Sent lobby {Lobby} to its {Count} members (joined: {Player})", lobbyId, memberIds.Count, joiner.Id);
    }

    /// <summary>
    /// The id a player's entry gives under Steam: their Steam id, else their Epic id, else their account id (from their
    /// session, else their token). Never the hardware or install id: those identify a player to this server (see
    /// AccountResolver) and would reach everyone in the lobby. "", "Unknown" and "ip_..." (placeholders /access
    /// replaces) are no id.
    /// </summary>
    internal static string PlatformId(string accountId, Dictionary<string, string> connection, LobbyPlayer? token = null)
    {
        static bool Real(string? id) => !string.IsNullOrEmpty(id) && id != "Unknown" && !id.StartsWith("ip_", StringComparison.Ordinal);
        foreach (string? id in new[] { Get(connection, "steamId"), token?.SteamId, Get(connection, "epicId"), token?.EpicId })
        {
            if (Real(id))
            {
                return id!;
            }
        }

        return accountId;
    }

    /// <summary>A player's entry in players.all: their Hydra name, and their name and id under Steam and the WB network.</summary>
    private static JsonObject Member(string id, string hydraName, string wbId, string name, string hydraListed, string platformId) => new()
    {
        ["account_id"] = id,
        ["source"] = new JsonObject(),
        ["state"] = "join",
        ["data"] = new JsonObject(),
        ["identity"] = new JsonObject
        {
            ["username"] = hydraName,
            ["avatar"] = Avatar,
            ["default_username"] = true,
            ["personal_data"] = new JsonObject(),
            ["alternate"] = new JsonObject
            {
                ["wb_network"] = new JsonArray(new JsonObject { ["id"] = wbId, ["username"] = name, ["avatar"] = null, ["email"] = null }),
                ["steam"] = new JsonArray(new JsonObject { ["id"] = platformId, ["username"] = name, ["avatar"] = SteamAvatar, ["email"] = null }),
            },
            ["usernames"] = new JsonArray(
                new JsonObject { ["auth"] = "hydra", ["username"] = hydraListed },
                new JsonObject { ["auth"] = "steam", ["username"] = name },
                new JsonObject { ["auth"] = "wb_network", ["username"] = name }),
            ["platforms"] = new JsonArray("steam"),
            ["current_platform"] = "steam",
            ["is_cross_platform"] = false,
        },
    };

    // The player's stored value, 0 included; 964 only when there is none (GameplayPreferences.Of, as the TS server's
    // gameplayPreferencesOf).
    private static JsonNode Preferences(Dictionary<string, string> connection) =>
        JsonValue.Create(GameplayPreferences.Of(Get(connection, "GameplayPreferences")));

    private static async Task<Dictionary<string, string>> HashAsync(IDatabase redis, string key) =>
        (await redis.HashGetAllAsync(key)).ToDictionary(e => e.Name.ToString(), e => e.Value.ToString());

    private static string? Get(Dictionary<string, string> hash, string field) => hash.TryGetValue(field, out var value) ? value : null;

    // a || b || c for strings: the first non-empty.
    private static string Or(params string?[] values) => values.FirstOrDefault(v => !string.IsNullOrEmpty(v)) ?? "";

}

public static class PartyLobbyHosting
{
    public static WebApplicationBuilder AddPartyLobbies(this WebApplicationBuilder builder)
    {
        builder.AddSetting<LobbySettings>("Lobbies");
        builder.AddSetting<Matchmaking.TwosdaySettings>("Twosday");
        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<IPartyLobbyService, PartyLobbyService>();
        builder.Services.AddSingleton<IPartyService, PartyService>();
        builder.Services.AddHostedService<TwosdayPartyBreakup>();
        builder.Services.AddFunFacts();
        return builder;
    }
}
