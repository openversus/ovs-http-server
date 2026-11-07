using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using OpenVersus.Server.Core.Clients;
using OpenVersus.Server.Core.Compat;
using OpenVersus.Server.Core.Cosmetics;
using OpenVersus.Server.Core.Hiss;
using OpenVersus.Server.Core.Leaderboards;
using OpenVersus.Server.Core.Lobbies;
using OpenVersus.Server.Core.Realtime;
using OpenVersus.Server.Core.Settings;
using StackExchange.Redis;

namespace OpenVersus.Server.Core.Matches;

// POST /matches/matchmaking/{criteria}/request and POST /matches/matchmaking/request/{id}/cancel, ported from the TS
// server's handleMatches_matchmaking_1v1_retail_request, handleMatches_matchmaking_2v2_retail_request and
// handle_cancel_matchmaking (handlers/matches.ts) with queueMatch and cancelMatchmakingForAll (services/matchmakingService.ts).
//
// Criteria (2026-11-06, Matchmaking/ModeRules.cs): 1v1-retail and 2v2-retail, the game's normal 1v1 and 2v2, are the Casual
// queue's (never rated), answered with the criteria they asked for; ranked-1v1-retail and ranked-2v2-retail, the game's
// Ranked, are the rated 1v1 and 2v2 lists (until then normal 1v1 and ranked 1v1 were both the rated 1v1 request, as the TS
// server had it, and ranked 2v2 was not answered). A 1v1 request from a lobby of two or more is the 2v2 request.
// casual-retail (the Casual queue, which the TS server never answered): the same requests on their own lists, casual1v1
// for a player alone in their lobby and casual2v2 for a lobby of two or more; the matchmaker pairs those with anyone not
// blocked (no skill), and never rates the match. Their tickets' skill is 0 and the regular ratings are not read (a Casual
// rating of its own would go in SkillAsync). When nobody turns up, the game itself cancels after 45-65 s and asks for a
// match against bots: PUT /ssc/invoke/casual_queue (CasualBotsAsync). Its players: the requester's lobby (two at most)
// on team 0, as many bots on team 1, each a different fighter (Matchmaking/bot-fighters.json) in a random skin, at Medium
// (bot_config:{bot}, which the TS websocket builds a bot's config from: character, skin, difficultyMin/Max, settingSlug;
// EX 1 day), with the default bot perks; an enabled map for the mode; started by IMatchLauncher (so isPasswordMatch:
// never rated, MIGRATION-BRIDGES.md 6), unranked as Casual matches are (BotDefaults.UnrankedNotificationFields). The
// answer is the TS catch-all's, which is what the game was always given and
// which it takes as "match found"; the match itself reaches it over the websocket.
// ffa (the public Free For All queue, the TS handleMatches_matchmaking_ffa_request): the 1v1 request onto the FFA list,
// answered with criteria ffa; solo only (a lobby of two or more is answered as queued, nothing is queued, and its games
// are told the search was cancelled 1.5 s later, with a banner: a refused request would leave the game waiting with its
// cancel greyed out) and only while the queue is open (Matchmaking/FfaSchedule.cs; closed: FfaSchedule.ClosedFailure, 200,
// right after the client check, before anything is cleaned up). Its tickets' skill is 0, as Casual's: the TS server read
// the 2v2 rating (and made one when missing), which FFA matching never looks at.
//
// The request, in the TS server's order:
//   1v1: the requester's client must be current (else the update modal and the gate's failure body, 200)
//   ffa: the queue must be open (else the closed failure, 200; Testing Grounds' too); a second after a closed queue's
//        refusal the searcher's lobby is disconnected, so the game logs in again and shows the open queues
//        (DisconnectForClosedQueueAsync)
//   both: the requester's tickets leave every list (1v1, 2v2, FFA and Casual's; LREM, silently), and a ranked set they
//         were in is ended
//   ffa: a lobby of two or more is refused (1v1: it is the 2v2 request)
//   both: the requester's session (connections:{id}); when player:{id}:cosmetics is missing (never equipped), the
//         equipped cosmetics become the match copy (connections:{id}:cosmetics); no player:{id} character or skin: 500
//         {error: "player_loadout_not_found"}; else the loadout becomes the session's (PlayedLoadout)
//   2v2: everyone in the requester's lobby: current clients (else modal + failure body), ranked sets ended, every
//        teammate connected (else 200 {error: "Not all party members are connected"}), each teammate's loadout the
//        session's when the session has an address
//   both: the answer (the Hydra matchmaking request), THEN the ticket is queued (MatchmakingQueue: OnMatchmakerStarted
//         for each player, the ticket onto its list for the matchmaker), which the TS server left to its websocket
//         (party:queued). The answer goes first, as there: the game learns the request id from it.
// The ticket's bytes matter: the matchmaker removes a matched ticket with LREM of JSON.stringify(JSON.parse(ticket)), so
// its keys are the TS queueMatch's, in its order, and a player's ip is left out (not null) when player:{id} has none.
// Each player's skill is their rating for the character in player:{id} (eloratings characters_1v1/characters_2v2, made
// with the default rating when missing, as getOrCreateRating); for a character with none, their rating in the mode
// (Ranked:NewCharacterSkill Account; the TS server searched at 0, and so waited out the window: Zero), 0 when this
// service has no Mongo. partyId is the request's match (the game's lobby match), not the lobby id.
//
// Cancel: everyone in the requester's lobby (or the requester) is canceled (MatchmakingQueue; the TS server published
// matchmaking:cancel for its websocket); each of those players' party_ready:{lobby} is deleted. Answer {body: {}, metadata: null,
// return_code: 0}.
//
// Not ported: queueMatch's leaveLobby from services/customLobbyService.ts (the custom lobbies of the web UI, retired
// 2026-09-26): nothing has made those lobbies since (no code imports its createLobby or joinLobby; no
// custom_lobby_player:* key on the bench), so it never had a lobby to leave. The game's custom lobbies are
// CustomLobbyService's.
// Unlike there: a teammate's loadout is copied only when they have a character and a skin (TS wrote undefined fields);
// a request with no data answers with null MultiplayParams and cluster (TS threw before answering).

/// <summary>An answer, and what happens once it has been sent (the ticket is published after the game has the answer).</summary>
public sealed record MatchmakingAnswer(int Status, JsonNode Body, Func<Task>? After = null);

public interface IMatchmakingRequestService
{
    /// <summary>The matchmaking request for <paramref name="criteria"/>; null for a criteria the game is not answered for.</summary>
    Task<MatchmakingAnswer?> RequestAsync(string criteria, PartyRequest request, CancellationToken ct);

    /// <summary>Cancels matchmaking request <paramref name="requestId"/> for the requester's lobby.</summary>
    Task<JsonObject> CancelAsync(string requestId, PartyRequest request, CancellationToken ct);

    /// <summary>casual_queue: the game stopped waiting in the Casual queue; its lobby plays bots instead.</summary>
    Task<JsonObject> CasualBotsAsync(PartyRequest request, CancellationToken ct);
}

internal sealed class MatchmakingRequestService(IServiceProvider services, IClientUpdateGate gate, ICosmeticsService cosmetics, EloRatings ratings, IMatchLauncher launcher,
    IOptionsMonitor<LobbySettings> settings, IOptionsMonitor<Matchmaking.FfaSettings> ffa, IOptionsMonitor<RankedSettings> ranked, TimeProvider time,
    ILogger<MatchmakingRequestService> log) : IMatchmakingRequestService
{

    private static readonly JsonObject s_founders = new()
    {
        ["FoundersPack3"] = true,
        ["FoundersPack3_steam"] = true,
        ["founderpackcoolnameflag"] = true,
        ["closed_alpha_battlepass_completed"] = true,
    };

    private IDatabase Redis() => services.GetService<IConnectionMultiplexer>()?.GetDatabase() ?? throw new InvalidOperationException("this service has no Redis (REDIS)");

    public async Task<MatchmakingAnswer?> RequestAsync(string criteria, PartyRequest request, CancellationToken ct)
    {
        switch (criteria)
        {
            case "1v1-retail":
                return await OneVersusOneAsync(request, Normal, ct);
            case "2v2-retail":
                return await TwoVersusTwoAsync(request, Normal, ct);
            case "ranked-1v1-retail" or "ranked-1v1":
                return await OneVersusOneAsync(request, Regular, ct);
            case "ranked-2v2-retail" or "ranked-2v2":
                return await TwoVersusTwoAsync(request, Regular, ct);
            case "casual-retail":
                return await OneVersusOneAsync(request, Casual, ct);
            case "ffa":
                return await OneVersusOneAsync(request, FreeForAll, ct);
            case "ffa-retail":
                return await OneVersusOneAsync(request, FreeForAllRetail, ct);
            case Matchmaking.TestingGrounds.Criteria or Matchmaking.TestingGrounds.BareCriteria:
                return await OneVersusOneAsync(request, TestingGrounds1v1Queue, ct);
            case "EVT_4_Player_2-retail" or "EVT_4_Player_2":
                return await TwoVersusTwoAsync(request, TestingGrounds2v2Queue, ct);
            case Arenas.ArenaMatchmaking.Criteria or Arenas.ArenaMatchmaking.BareCriteria:
                return await ArenaAsync(request, ct);
            default:
                return null;
        }
    }

    /// <summary>A queue's names: the answer's criteria_slug for 1v1 and 2v2, and the ticket's matchType (its list) for each.</summary>
    private sealed record Queue(string Criteria1v1, string Criteria2v2, string List1v1, string List2v2)
    {
        public bool IsCasual => List1v1 == Matchmaking.MatchmakingWorker.Casual1v1;

        public bool IsFfa => List1v1 == Matchmaking.MatchmakingWorker.Ffa;

        /// <summary>The Testing Grounds queue it is, or null.</summary>
        public Matchmaking.TestingGrounds.Queue? TestingGrounds => Matchmaking.TestingGrounds.ByList(List1v1);

        /// <summary>Solo entry only: FFA and 1v1 Testing Grounds (the game's bPartyEligible false; 2v2's takes parties).</summary>
        public bool IsSoloOnly => IsFfa || TestingGrounds == Matchmaking.TestingGrounds.OneVsOne;
    }

    // Ranked: the rated lists, answered with the game's ranked criteria.
    private static readonly Queue Regular = new("ranked-1v1-retail", "ranked-2v2-retail", "1v1", "2v2");
    private static readonly Queue Casual = new("casual-retail", "casual-retail", Matchmaking.MatchmakingWorker.Casual1v1, Matchmaking.MatchmakingWorker.Casual2v2);
    // The game's normal 1v1 and 2v2: the Casual queue's lists, answered with their own criteria.
    private static readonly Queue Normal = Casual with { Criteria1v1 = "1v1-retail", Criteria2v2 = "2v2-retail" };
    // Solo only: its 2v2 names are never used.
    private static readonly Queue FreeForAll = new("ffa", "ffa", Matchmaking.MatchmakingWorker.Ffa, Matchmaking.MatchmakingWorker.Ffa);
    // The same queue as the game also asks for it, with the retail suffix as every other criteria (seen 2026-10-27 from the
    // Deck: POST /matches/matchmaking/ffa-retail/request; the TS server routed only ffa, and a request it does not know is
    // answered with nothing queued, so the game waited on its search for ever). Answered with the criteria it asked for.
    private static readonly Queue FreeForAllRetail = FreeForAll with { Criteria1v1 = "ffa-retail", Criteria2v2 = "ffa-retail" };
    // 1v1 Testing Grounds, solo only: its 2v2 names are never used.
    private static readonly Queue TestingGrounds1v1Queue = new(Matchmaking.TestingGrounds.Criteria, Matchmaking.TestingGrounds.Criteria,
        Matchmaking.TestingGrounds.List, Matchmaking.TestingGrounds.List);
    // 2v2 Testing Grounds, solos and parties of two: its 1v1 names are never used.
    private static readonly Queue TestingGrounds2v2Queue = new(Matchmaking.TestingGrounds.TwoVsTwo.Criteria, Matchmaking.TestingGrounds.TwoVsTwo.Criteria,
        Matchmaking.TestingGrounds.TwoVsTwo.List, Matchmaking.TestingGrounds.TwoVsTwo.List);
    // The Arena lobby, whole, as one ticket: its 1v1 names are never used.
    private static readonly Queue ArenaQueue = new(Arenas.ArenaMatchmaking.Criteria, Arenas.ArenaMatchmaking.Criteria, Arenas.ArenaMatchmaking.List,
        Arenas.ArenaMatchmaking.List);

    // Start Matchmaking in an Arena lobby (ArenaMatchmaking.cs): its leader's request queues the lobby's players as one
    // ticket, the 2v2 way (each player answered, the connected ones told); anyone else is refused.
    private async Task<MatchmakingAnswer> ArenaAsync(PartyRequest request, CancellationToken ct)
    {
        var redis = Redis();
        string me = request.AccountId;
        if (await LobbyStore.PointerAsync(redis, me) is not { } lobbyId || await LobbyStore.GetAsync(redis, lobbyId) is not ArenaLobby arena || arena.OwnerId != me)
        {
            log.LogWarning("Refused Arena matchmaking for {Player}: not the leader of an Arena lobby", me);
            return new MatchmakingAnswer(200, Arenas.ArenaMatchmaking.Unavailable());
        }

        log.LogInformation("Arena matchmaking for lobby {Lobby}: {Count} players, queued until the game starts it with bots", lobbyId, arena.PlayerIds.Count);
        return await TwoVersusTwoAsync(request, ArenaQueue, ct);
    }

    private async Task<MatchmakingAnswer> OneVersusOneAsync(PartyRequest request, Queue queue, CancellationToken ct)
    {
        string me = request.AccountId;
        string kind = queue.IsFfa ? "FFA" : queue.TestingGrounds is not null ? "Testing Grounds" : "1v1";
        log.LogInformation("Received {Kind} {Criteria} matchmaking request", kind, queue.Criteria1v1);

        if (await gate.BlockOutdatedAsync([me], log, "1v1 matchmaking"))
        {
            return new MatchmakingAnswer(200, gate.FailureBody());
        }

        if (services.GetService<IQuitTracker>() is { } quits1v1 && await quits1v1.RefuseLockedAsync([me], log, "1v1 matchmaking"))
        {
            return new MatchmakingAnswer(200, gate.FailureBody());
        }

        if (queue.IsFfa && !await Matchmaking.FfaSchedule.IsOpenAsync(services, time.GetUtcNow(), ffa.CurrentValue))
        {
            log.LogInformation("Rejected FFA matchmaking for {Player}: outside the weekend window", me);
            return new MatchmakingAnswer(200, Matchmaking.FfaSchedule.ClosedFailure(ffa.CurrentValue), () => DisconnectForClosedQueueAsync(me));
        }

        // Twosday (Matchmaking/Twosday.cs): a 1v1 search goes to its 2v2 queue, as the TS server sent it: ranked 1v1 to ranked
        // 2v2, 1v1 Testing Grounds to 2v2 Testing Grounds. The answer stays the 1v1 request's; the ticket is queued on the
        // 2v2 list (its skill the 2v2 rating), a party's search is the 2v2 request, and the checks are the 2v2 queue's. A 1v1
        // Testing Grounds search stays 1v1 while 2v2 Testing Grounds is off (TestingGrounds:TwoVsTwoEnabled): nowhere to send it.
        // Since 2026-11-06 normal 1v1 (on the Casual queue's lists) goes to normal 2v2, as ranked to ranked; the game's own
        // Casual queue (casual-retail) stays as it was.
        Queue? twosday = null;
        bool regular = queue == Regular || queue == Normal;
        if ((regular || queue.TestingGrounds == Matchmaking.TestingGrounds.OneVsOne) && Matchmaking.Twosday.IsActive(services, time.GetUtcNow()))
        {
            twosday = regular ? queue
                : await Matchmaking.TestingGrounds.IsOpenAsync(services, time.GetUtcNow(), Matchmaking.TestingGrounds.TwoVsTwo) ? TestingGrounds2v2Queue : null;
            if (twosday is not null)
            {
                log.LogInformation("[Twosday]: {Kind} search by {Player} goes to the {Queue} queue", kind, me, twosday.List2v2);
            }
        }

        if (await TestingGroundsRefusalAsync(twosday ?? queue, request) is { } refused)
        {
            return refused;
        }

        if (ModeBetaSpeedRefusal(twosday?.List2v2 ?? queue.List1v1, request, kind) is { } wrongSpeed)
        {
            return wrongSpeed;
        }

        // Beta Speed (FFA's with Ffa:Mutators; Testing Grounds' above): a game that runs another speed than the server's
        // (started before a change) would desync the match.
        if (queue.IsFfa && Matchmaking.FfaSchedule.WrongBetaSpeed(ffa.CurrentValue, BetaSpeed.Of(services), request.BetaSpeed))
        {
            log.LogInformation("Rejected {Kind} matchmaking for {Player}: X-OVS-BetaSpeed {Theirs}, the server's is {Ours}", kind, me, request.BetaSpeed ?? "none", BetaSpeed.Of(services).Percent);
            return new MatchmakingAnswer(200, Matchmaking.TestingGrounds.BetaSpeedFailure());
        }

        var redis = Redis();
        await RemoveTicketsAsync(redis, me, s_allLists);
        await EndRankedSetAsync(redis, me);

        if (await LobbyPlayersAsync(redis, me) is { Count: >= 2 } players)
        {
            if (queue.IsFfa)
            {
                // A party may not play FFA. A refused request leaves the game waiting for a ticket with its cancel greyed
                // out, so the request is answered as queued, nothing is queued, and a moment later the party's games are
                // told the search was cancelled, with a banner saying why (no toast).
                var (partyId, partyProfile, partyFailure) = await PrepareRequesterAsync(redis, request, ct);
                if (partyFailure is not null)
                {
                    return partyFailure;
                }

                var accepted = OneVersusOneAnswer(request, queue, partyId, partyProfile);
                log.LogWarning("Refused FFA matchmaking for {Player}, whose lobby has {Count} players: answered as queued, nothing queued, cancelled in {Delay} s",
                    me, players.Count, FfaPartyCancelDelay.TotalSeconds);
                return new MatchmakingAnswer(200, accepted, () => CancelFfaPartyAsync(redis, players, accepted["id"], request.Body?["match"]));
            }

            // 1v1 Testing Grounds is solo only, except that during Twosday the party's search is 2v2 Testing Grounds', which takes parties.
            if (queue.IsSoloOnly && twosday is null)
            {
                log.LogWarning("Rejected {Kind} matchmaking for {Player}, whose lobby has {Count} players; {Kind} is solo-entry only", kind, me, players.Count, kind);
                return new MatchmakingAnswer(200, new JsonObject { ["error"] = $"{kind} matchmaking requires a solo party" });
            }

            log.LogInformation("Lobby of {Player} has {Count} players, redirecting 1v1 request to 2v2 handler", me, players.Count);
            return await TwoVersusTwoAsync(request, twosday ?? queue, ct);
        }

        var (id, profile, failure) = await PrepareRequesterAsync(redis, request, ct);
        if (failure is not null)
        {
            return failure;
        }

        var answer = OneVersusOneAnswer(request, queue, id, profile);
        string list = twosday?.List2v2 ?? queue.List1v1;
        return new MatchmakingAnswer(200, answer, () => QueueAsync(redis, id, [id], request.Body?["match"], (string)answer["id"]!, list));
    }

    // A Testing Grounds request outside its queue's window, or from a game that runs another Beta Speed than its matches
    // (started before a change: the match would desync; only the requester's game reports its speed): the refusal.
    private async Task<MatchmakingAnswer?> TestingGroundsRefusalAsync(Queue queue, PartyRequest request)
    {
        if (queue.TestingGrounds is not { } testingGrounds)
        {
            return null;
        }

        string me = request.AccountId;
        if (!await Matchmaking.TestingGrounds.IsOpenAsync(services, time.GetUtcNow(), testingGrounds))
        {
            log.LogInformation("Rejected {Queue} matchmaking for {Player}: the queue is closed (its days, Twosday, or TestingGrounds:Enabled off)", testingGrounds.ListedMode, me);
            return new MatchmakingAnswer(200, Matchmaking.TestingGrounds.ClosedFailure(testingGrounds, ffa.CurrentValue), () => DisconnectForClosedQueueAsync(me));
        }

        if (Matchmaking.TestingGrounds.WrongBetaSpeed(Matchmaking.TestingGrounds.Of(services), testingGrounds, BetaSpeed.Of(services), request.BetaSpeed))
        {
            log.LogInformation("Rejected {Queue} matchmaking for {Player}: X-OVS-BetaSpeed {Theirs}, the server's is {Ours}", testingGrounds.ListedMode, me, request.BetaSpeed ?? "none", BetaSpeed.Of(services).Percent);
            return new MatchmakingAnswer(200, Matchmaking.TestingGrounds.BetaSpeedFailure());
        }

        return null;
    }

    // A ranked or normal search whose list's mutators include Beta Speed (Matchmaking/ModeRules.cs: ranked's) from a game
    // that runs another speed (started before a change: the match would desync; only the requester's game reports it).
    private MatchmakingAnswer? ModeBetaSpeedRefusal(string list, PartyRequest request, string kind)
    {
        if (!Matchmaking.ModeRules.WrongBetaSpeed(Matchmaking.ModeRules.Of(services), list, BetaSpeed.Of(services), request.BetaSpeed))
        {
            return null;
        }

        log.LogInformation("Rejected {Kind} {List} matchmaking for {Player}: X-OVS-BetaSpeed {Theirs}, the server's is {Ours}",
            kind, list, request.AccountId, request.BetaSpeed ?? "none", BetaSpeed.Of(services).Percent);
        return new MatchmakingAnswer(200, Matchmaking.TestingGrounds.BetaSpeedFailure());
    }

    /// <summary>How long after a closed queue's refusal the searcher's game is disconnected (DisconnectForClosedQueueAsync).</summary>
    internal static TimeSpan ClosedQueueDisconnectDelay = TimeSpan.FromSeconds(1);

    // A search for a queue that closed while the game was running (FFA or Testing Grounds at midnight US Eastern, or a
    // setting changed): the game only learns which tiles to show when it logs in (the hiss), and it hangs on the refusal
    // (Tuggernuts, 2026-10-27: froze on a closed FFA). So ClosedQueueDisconnectDelay after the refusal, the searcher and
    // everyone in their lobby are disconnected, as ovsctl player disconnect does: the game logs out, logs back in and shows
    // the queues that are open now (tried by hand the same day). Runs once the refusal has gone.
    private async Task DisconnectForClosedQueueAsync(string me)
    {
        var redis = Redis();
        var players = await LobbyPlayersAsync(redis, me) is { Count: > 0 } lobby ? lobby : [me];
        foreach (string id in players.Append(me).Distinct())
        {
            await DelayedMessages.ScheduleDisconnectAsync(redis, time, new JsonObject { ["playerId"] = id }, ClosedQueueDisconnectDelay);
        }

        log.LogInformation("Searched a closed queue: disconnecting {Players} in {Delay} s so their games log in again and show the open queues",
            string.Join(", ", players.Append(me).Distinct()), ClosedQueueDisconnectDelay.TotalSeconds);
    }

    private JsonObject OneVersusOneAnswer(PartyRequest request, Queue queue, string id, JsonNode? profile) =>
        Answer(request, id, queue.Criteria1v1, 1, 606.406234735998, "character_wonder_woman", s_founders.DeepClone(),
            new JsonObject { [id] = Region(0.04239736124873161) },
            new JsonObject { [id] = new JsonArray(Guid.NewGuid().ToString()) },
            new JsonObject { [id] = OneVersusOnePlayer(id, profile) },
            new JsonObject { [id] = new JsonArray() },
            partyId: null, profileId: "1252922", idFirst: false);

    /// <summary>How long a party's refused FFA search shows as searching before its games are told it was cancelled.</summary>
    internal static TimeSpan FfaPartyCancelDelay = TimeSpan.FromSeconds(1.5);

    // A party's FFA search, answered as queued and never queued: the party's connected games are told it started (as a
    // queueing tells them), then, FfaPartyCancelDelay later, that it was cancelled (as a cancel tells them), and each
    // player gets a banner; the party's ready goes, as a cancel's does. Runs on its own once the answer has gone.
    private Task CancelFfaPartyAsync(IDatabase redis, IReadOnlyList<string> players, JsonNode? requestId, JsonNode? match)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                var connected = new List<string>();
                foreach (string pid in players.Distinct())
                {
                    if (await redis.KeyExistsAsync(GatewayPresence.ConnectionKey(pid)))
                    {
                        connected.Add(pid);
                    }
                }

                await PlayerMessages.SendAsync(redis, connected, MatchmakingQueue.MatchmakerStarted(new JsonObject
                {
                    ["matchmakingRequestId"] = requestId?.DeepClone(),
                    ["partyId"] = match?.DeepClone(),
                }));
                await Task.Delay(FfaPartyCancelDelay, time);
                await PlayerMessages.SendAsync(redis, connected, MatchLauncher.MatchmakingCancelled(requestId?.DeepClone()));
                foreach (string pid in players.Distinct())
                {
                    await LobbyStore.ResetReadyOfAsync(redis, pid);
                    await PlayerMessages.NotifyClientAsync(redis, pid, "admin_banner", "Free For All", "Free For All is for solo players only.",
                        new JsonObject { ["timeout"] = 10 }, time.GetUtcNow().ToUnixTimeMilliseconds());
                }
            }
            catch (Exception e)
            {
                log.LogError("Cancelling a party's FFA search ({Players}) failed: {Error}", string.Join(", ", players), e.Message);
            }
        });
        return Task.CompletedTask;
    }

    private async Task<MatchmakingAnswer> TwoVersusTwoAsync(PartyRequest request, Queue queue, CancellationToken ct)
    {
        var redis = Redis();
        string me = request.AccountId;
        log.LogInformation("Received 2v2 {Criteria} matchmaking request", queue.Criteria2v2);

        if (await TestingGroundsRefusalAsync(queue, request) is { } refused)
        {
            return refused;
        }

        if (ModeBetaSpeedRefusal(queue.List2v2, request, "2v2") is { } wrongSpeed)
        {
            return wrongSpeed;
        }

        await RemoveTicketsAsync(redis, me, s_allLists);
        await EndRankedSetAsync(redis, me);

        var (id, profile, failure) = await PrepareRequesterAsync(redis, request, ct);
        if (failure is not null)
        {
            return failure;
        }

        string? lobbyId = await LobbyStore.PointerAsync(redis, id);
        var lobbyPlayers = lobbyId is null ? null : await LobbyStore.PlayersOfAsync(redis, lobbyId);
        var all = lobbyPlayers ?? [id];

        if (await gate.BlockOutdatedAsync(all, log, "2v2 matchmaking"))
        {
            return new MatchmakingAnswer(200, gate.FailureBody());
        }

        if (services.GetService<IQuitTracker>() is { } quits2v2 && await quits2v2.RefuseLockedAsync(all, log, "2v2 matchmaking"))
        {
            return new MatchmakingAnswer(200, gate.FailureBody());
        }

        foreach (string pid in all.Where(p => p != id))
        {
            await EndRankedSetAsync(redis, pid);
        }

        log.LogInformation("2v2 matchmaking: lobby {Lobby}, all players: {Players}", lobbyId, string.Join(", ", all));
        foreach (string pid in all.Where(p => p != id))
        {
            if ((await redis.HashGetAsync($"connections:{pid}", "id")).IsNullOrEmpty)
            {
                log.LogWarning("2v2 matchmaking: Player {Player} has no active connection — cannot queue with disconnected teammate", pid);
                return new MatchmakingAnswer(200, new JsonObject { ["error"] = "Not all party members are connected" });
            }
        }

        // A party's 2v2 Testing Grounds search with TestingGrounds:SplitParties on: the leader is answered as a solo searcher
        // (the answer names them alone); once the answer has gone the party is broken up as the TS server's Twosday breakup
        // does (IPartyService.BreakUpAsync: the others get solo lobbies of their own, every game is told party_left), and
        // only then the tickets go, one per player (SplitAndQueueAsync).
        var members = all;
        var split = new List<string>();
        if (queue.TestingGrounds == Matchmaking.TestingGrounds.TwoVsTwo && all.Count >= 2 && lobbyId is not null && Matchmaking.TestingGrounds.Of(services).SplitParties)
        {
            split = all.Where(p => p != id).ToList();
            all = [id];
            log.LogInformation("[TestingGrounds]: parties are split: {Leader} searches alone; {Others} kicked from lobby {Lobby} to search alone", id, string.Join(", ", split), lobbyId);
        }

        foreach (string pid in members.Where(p => p != id))
        {
            var loadout = await HashAsync(redis, $"player:{pid}");
            if (Get(loadout, "character") is { Length: > 0 } character && Get(loadout, "skin") is { Length: > 0 } skin
                && !(await redis.HashGetAsync($"connections:{pid}", "current_ip")).IsNullOrEmpty)
            {
                await PlayedLoadout.RecordAsync(redis, pid, character, skin, Get(loadout, "profileIcon"));
                await RollRandomAsync(redis, pid);
            }
        }

        var connectionInfo = new JsonObject();
        var connections = new JsonObject();
        var players = new JsonObject();
        var recentlyPlayed = new JsonObject();
        foreach (string pid in all)
        {
            connectionInfo[pid] = Region(0.04791003838181496);
            connections[pid] = new JsonArray(Guid.NewGuid().ToString());
            string? theirProfile = (string?)await redis.HashGetAsync($"connections:{pid}", "profile_id");
            players[pid] = TwoVersusTwoPlayer(pid, string.IsNullOrEmpty(theirProfile) ? profile : JsonValue.Create(theirProfile));
            recentlyPlayed[pid] = new JsonArray();
        }

        var answer = Answer(request, id, queue.Criteria2v2, all.Count, 724.7928014055103, "character_TODO_SAME_CHAR_IN_SAME_TEAM", null,
            connectionInfo, connections, players, recentlyPlayed, partyId: lobbyId, profileId: "1252928", idFirst: true);
        if (split.Count > 0)
        {
            return new MatchmakingAnswer(200, answer, () => SplitAndQueueAsync(redis, lobbyId!, id, split, request.Body?["match"], (string)answer["id"]!, queue.List2v2));
        }

        return new MatchmakingAnswer(200, answer, () => QueueAsync(redis, id, all, request.Body?["match"], (string)answer["id"]!, queue.List2v2));
    }

    /// <summary>What a split party's players are told (TestingGrounds:SplitParties).</summary>
    internal const string SplitBannerTitle = "Testing Grounds", SplitBanner = "Parties are temporarily disabled in 2v2 Testing Grounds. Your party was split and individual matchmaking tickets were created instead.";

    // The party is broken up first (the Twosday breakup's path: the others get solo lobbies of their own, their games are
    // told party_left with the message, as the TS server's performGenuineLeave told them; a banner says it too), then the
    // tickets go: the leader's, then one per player created with their new solo lobby as its party and a request id of its
    // own, which their cancel names; QueueAsync tells each game OnMatchmakerStarted with it. A player who does not want the
    // search cancels it as any solo search.
    private async Task SplitAndQueueAsync(IDatabase redis, string lobbyId, string leader, IReadOnlyList<string> others, JsonNode? fromMatch, string requestId, string list)
    {
        if (await LobbyStore.GetAsync(redis, lobbyId) is { } lobby && services.GetService<IPartyService>() is { } party)
        {
            await party.BreakUpAsync(lobby, SplitBanner);
            foreach (string pid in lobby.PlayerIds)
            {
                // The party's ready goes with the party (a breakup leaves it; a cancel would take it).
                await LobbyStore.ResetReadyOfAsync(redis, pid);
                await PlayerMessages.NotifyClientAsync(redis, pid, "admin_banner", SplitBannerTitle, SplitBanner, new JsonObject { ["timeout"] = 10 }, time.GetUtcNow().ToUnixTimeMilliseconds());
            }
        }
        else
        {
            log.LogWarning("[TestingGrounds]: lobby {Lobby} is gone or this service has no party service; {Others} queued alone without a split", lobbyId, string.Join(", ", others));
        }

        await QueueAsync(redis, leader, [leader], fromMatch, requestId, list);
        foreach (string pid in others)
        {
            string? solo = await LobbyStore.PointerAsync(redis, pid);
            await QueueAsync(redis, pid, [pid], solo is null ? null : JsonValue.Create(solo), ObjectId.GenerateNewId().ToString(), list);
        }
    }

    // The requester's part of both requests: their session, cosmetics and loadout.
    private async Task<(string Id, JsonNode? Profile, MatchmakingAnswer? Failure)> PrepareRequesterAsync(IDatabase redis, PartyRequest request, CancellationToken ct)
    {
        var connection = await HashAsync(redis, $"connections:{request.AccountId}");
        if (Get(connection, "id") is not { Length: > 0 })
        {
            log.LogError("No Redis player connection found for player ID {Player}, this should not happen.", request.AccountId);
        }

        string id = Or(Get(connection, "id"), request.AccountId);
        JsonNode? profile = Get(connection, "profile_id") is { Length: > 0 } stored ? JsonValue.Create(stored) : request.Claims?["profile_id"]?.DeepClone();

        if (!await redis.KeyExistsAsync($"player:{id}:cosmetics"))
        {
            log.LogWarning("No cosmetics found in Redis for AccountId {Player} during matchmaking; caching the equipped ones", request.AccountId);
            await cosmetics.WriteMatchCopyAsync(id, await cosmetics.EquippedAsync(id, ct));
        }

        var loadout = await HashAsync(redis, $"player:{id}");
        if (Get(loadout, "character") is not { Length: > 0 } character || Get(loadout, "skin") is not { Length: > 0 } skin)
        {
            log.LogError("No Redis player loadout found for player ID {Player}, cannot matchmake.", id);
            return (id, profile, new MatchmakingAnswer(500, new JsonObject { ["error"] = "player_loadout_not_found" }));
        }

        await PlayedLoadout.RecordAsync(redis, id, character, skin, Get(loadout, "profileIcon"));
        await RollRandomAsync(redis, id);
        return (id, profile, null);
    }

    // The Random fighter is rolled when the player queues (not when the match is made), so the ticket's skill is that
    // fighter's rating (TicketAsync) and the match plays that fighter: the match config finds it already in the session.
    private async Task RollRandomAsync(IDatabase redis, string playerId)
    {
        if (await RandomFighter.ResolveAsync(redis, "queue-" + Guid.NewGuid().ToString("N"), playerId, $"connections:{playerId}") is { } pick)
        {
            log.LogInformation("Player {Player} queued as Random: rolled {Character} ({Skin})", playerId, pick.Character, pick.Skin);
        }
    }

    // The Hydra matchmaking request the game is answered with. The 2v2 answer starts with its id; the 1v1 one ends with it.
    private JsonObject Answer(PartyRequest request, string me, string criteria, int playerCount, double rating, string doubleCharacter,
        JsonNode? serverData, JsonObject connectionInfo, JsonObject connections, JsonObject players, JsonObject recentlyPlayed,
        string? partyId, string profileId, bool idFirst)
    {
        long now = time.GetUtcNow().ToUnixTimeSeconds();
        var data = request.Body?["data"] as JsonObject;
        var answer = new JsonObject();
        string id = ObjectId.GenerateNewId().ToString();
        if (idFirst)
        {
            answer["id"] = id;
        }

        answer["updated_at"] = new JsonObject { ["_hydra_unix_date"] = now };
        answer["requester_account_id"] = me;
        answer["is_concurrent"] = false;
        answer["concurrent_identifier"] = Guid.NewGuid().ToString();
        answer["created_at"] = new JsonObject { ["_hydra_unix_date"] = now };
        answer["data"] = new JsonObject
        {
            ["MultiplayParams"] = data?["MultiplayParams"]?.DeepClone(),
            ["crossplay_buckets"] = new JsonArray("All", "PC"),
            ["version"] = settings.CurrentValue.GameVersion,
            ["matchmaking_rating"] = rating,
            ["player_count"] = playerCount,
            ["double_character_key"] = doubleCharacter,
            ["rp"] = 0,
            ["allowed_buckets"] = new JsonArray("Any"),
            ["allowed_buckets_relaxed"] = new JsonArray("Any"),
        };
        answer["server_data"] = serverData;
        answer["criteria_slug"] = criteria;
        answer["cluster"] = data?["MultiplayParams"]?["MultiplayClusterSlug"]?.DeepClone();
        answer["players_connection_info"] = connectionInfo;
        answer["player_connections"] = connections;
        answer["players"] = players;
        answer["groups"] = new JsonArray(1);
        answer["relationships"] = new JsonArray();
        answer["recently_played"] = recentlyPlayed;
        // undefined in the TS answer when the game sends no match, which its Hydra encoding (the game's) writes as null.
        answer["from_match"] = request.Body?["match"]?.DeepClone();

        answer["reuse_match"] = false;
        answer["party_id"] = partyId;
        answer["state"] = 2;
        answer["user_rule_config"] = new JsonArray();
        answer["game_server"] = new JsonObject
        {
            ["unique_key"] = null,
            ["backend"] = "multiplay",
            ["launch_configs"] = new JsonArray(new JsonObject
            {
                ["profile_id"] = profileId,
                ["fleet_id"] = "6edd4138-20ef-11ec-a2b7-4a5119a45304",
                ["region_id"] = "19c714ff-f21f-11ea-b144-4d87911ee195",
                ["backend"] = "multiplay",
            }),
            ["optional_launch_config_params"] = new JsonObject(),
        };
        answer["server_submitted"] = false;
        if (!idFirst)
        {
            answer["id"] = id;
        }

        return answer;
    }

    private static JsonObject Region(double latency) =>
        new() { ["game_server_region_data"] = new JsonArray(new JsonObject { ["region_id"] = "19c465a7-f21f-11ea-a5e3-0954f48c5682", ["latency"] = latency }) };

    private static JsonObject OneVersusOnePlayer(string id, JsonNode? profile)
    {
        var player = new JsonObject
        {
            ["updated_at"] = null,
            ["account_id"] = id,
            ["created_at"] = null,
            ["last_login"] = null,
            ["last_inbox_read"] = null,
            ["points"] = null,
            ["data"] = new JsonObject(),
            ["server_data"] = s_founders.DeepClone(),
            ["private_data"] = new JsonObject(),
            ["server_owner_data"] = new JsonObject(),
            ["inventory"] = new JsonObject(),
            ["matches"] = new JsonObject(),
            ["cross_match_results"] = new JsonObject(),
            ["notifications"] = new JsonObject(),
            ["aggregates"] = new JsonObject(),
            ["calculations"] = new JsonObject(),
            ["files"] = new JsonArray(),
            ["user_segments"] = new JsonArray(),
            ["random_distribution"] = null,
        };
        // undefined when neither the session nor the token has one.
        if (profile is not null)
        {
            player["id"] = profile.DeepClone();
        }

        return player;
    }

    private static JsonObject TwoVersusTwoPlayer(string id, JsonNode? profile)
    {
        var player = new JsonObject();
        if (profile is not null)
        {
            player["id"] = profile.DeepClone();
        }

        player["updated_at"] = null;
        player["account_id"] = id;
        player["created_at"] = null;
        player["last_login"] = null;
        player["last_inbox_read"] = null;
        player["points"] = null;
        player["data"] = new JsonObject();
        player["cross_match_results"] = new JsonObject();
        player["notifications"] = new JsonObject();
        player["aggregates"] = new JsonObject();
        player["calculations"] = new JsonObject();
        player["files"] = new JsonArray();
        player["random_distribution"] = null;
        return player;
    }

    // queueMatch: the ticket queued; anything failing cancels the request for the leader.
    private async Task QueueAsync(IDatabase redis, string leader, IReadOnlyList<string> players, JsonNode? fromMatch, string requestId, string matchType)
    {
        try
        {
            string ticket = await TicketAsync(redis, leader, players, fromMatch, requestId, matchType, time.GetUtcNow(), CancellationToken.None);
            await MatchmakingQueue.QueueAsync(redis, ticket);

            log.LogInformation("Party ({Party}) matchmakingRequestId({Request}) has been added to {Mode} matchmaking queue. Players ({Players})",
                fromMatch is null ? "undefined" : Js.Stringify(fromMatch).Trim('"'), requestId, matchType, string.Join(",", players));
        }
        catch (Exception e) when (e is RedisException or TimeoutException or InvalidOperationException)
        {
            log.LogError("Error queueing player: {Error}", e.Message);
            await PublishCancelAsync(redis, [leader], requestId);
            await LobbyStore.ResetReadyOfAsync(redis, leader);
        }
    }

    /// <summary>The ticket queueMatch publishes, as JSON.stringify writes it.</summary>
    internal async Task<string> TicketAsync(IDatabase redis, string leader, IReadOnlyList<string> players, JsonNode? fromMatch, string requestId,
        string matchType, DateTimeOffset now, CancellationToken ct)
    {
        var entries = new JsonArray();
        foreach (string pid in players)
        {
            var config = await HashAsync(redis, $"player:{pid}");
            // A Random pick's rolled fighter (RollRandomAsync put it in the session).
            string character = Get(config, "character") ?? "";
            if (RandomFighter.IsRandom(character) && (string?)await redis.HashGetAsync($"connections:{pid}", "character") is { Length: > 0 } rolled)
            {
                character = rolled;
            }

            var entry = new JsonObject { ["id"] = pid, ["region"] = "MVSI", ["skill"] = await SkillAsync(pid, character, matchType, ct) };
            if (Get(config, "ip") is { } ip)
            {
                entry["ip"] = ip;
            }

            entries.Add(entry);
        }

        var ticket = new JsonObject
        {
            ["created_at"] = now.ToUnixTimeSeconds(),
            ["matchType"] = matchType,
            ["partyLeaderId"] = leader,
            ["matchmakingRequestId"] = requestId,
        };
        // undefined when the game sends no match: JSON leaves the key out.
        if (fromMatch is not null)
        {
            ticket["partyId"] = fromMatch.DeepClone();
        }

        ticket["party_size"] = players.Count;
        ticket["players"] = entries;
        return Js.Stringify(ticket);
    }

    // The player's rating for the character they locked in this mode; for a character not played yet, their rating in the
    // mode (Ranked:NewCharacterSkill Account), or 0 (Zero, the TS server's); the same when the rating cannot be read.
    private async Task<JsonNode> SkillAsync(string playerId, string character, string matchType, CancellationToken ct)
    {
        if (matchType is not ("1v1" or "2v2"))
        {
            // The Casual and FFA queues: the regular ratings are for the regular queues only, never read (or made) here. A
            // Casual rating of its own would be read here; until then the matchmaker pairs Casual players without skill.
            // FFA matches without skill.
            return 0;
        }

        try
        {
            if (await ratings.GetOrCreateAsync(playerId, "", ct) is not { } rating)
            {
                return 0;
            }

            string field = matchType == "1v1" ? "characters_1v1" : "characters_2v2";
            if (character.Length > 0 && rating.TryGetValue(field, out var chars) && chars is BsonDocument map
                && map.TryGetValue(character, out var entry) && entry is BsonDocument stats && stats.TryGetValue("elo", out var elo) && elo.IsNumeric
                && elo.ToDouble() is var value && value != 0 && !double.IsNaN(value))
            {
                log.LogInformation("Player {Player} using character ELO: {Character} = {Elo}", playerId, character, value);
                return JsonValue.Create(value);
            }

            // The Random fighter (RandomFighter) has no rating of its own: the player's best character rating in this mode.
            if (RandomFighter.IsRandom(character) && rating.TryGetValue(field, out var all) && all is BsonDocument allMap
                && allMap.Values.OfType<BsonDocument>().Select(s => s.TryGetValue("elo", out var e) && e.IsNumeric ? e.ToDouble() : 0).DefaultIfEmpty(0).Max() is var best
                && best != 0 && !double.IsNaN(best))
            {
                log.LogInformation("Player {Player} picked Random: using their best character ELO = {Elo}", playerId, best);
                return JsonValue.Create(best);
            }

            if (ranked.CurrentValue.NewCharacterSkill == NewCharacterSkill.Zero)
            {
                log.LogInformation("Player {Player} using new character ELO: 0 (char: {Character}, no ranked data)", playerId, character.Length > 0 ? character : "unknown");
                return 0;
            }

            // Their rating in the mode: their best character's (SetRatings keeps it so), Ranked:DefaultElo for a player with no
            // set yet. It is what the character's first set rates from, and where the players like them are: at 0 nobody is
            // near, the ticket waits out the window and takes whoever is there (prod, September 2026: 9 in 10 new-character
            // tickets waited the full 10 s; searched this way, 2 in 3 match within 5 s, against the same kind of opponent).
            double mode = ModeRating(rating, matchType);
            log.LogInformation("Player {Player} using new character ELO: {Elo} (char: {Character}, no ranked data: their {Mode} rating)", playerId, mode,
                character.Length > 0 ? character : "unknown", matchType);
            return JsonValue.Create(mode);
        }
        catch (Exception e) when (e is MongoDB.Driver.MongoException or TimeoutException)
        {
            double fallback = ranked.CurrentValue.NewCharacterSkill == NewCharacterSkill.Zero ? 0 : ranked.CurrentValue.DefaultElo;
            log.LogWarning("Could not fetch ELO for player {Player}, defaulting to {Elo}: {Error}", playerId, fallback, e.Message);
            return JsonValue.Create(fallback);
        }
    }

    // The player's rating in the mode (elo_1v1 / elo_2v2), Ranked:DefaultElo when it is missing or not a positive number.
    private double ModeRating(BsonDocument rating, string matchType) =>
        rating.TryGetValue(matchType == "1v1" ? "elo_1v1" : "elo_2v2", out var elo) && elo.IsNumeric && elo.ToDouble() is var value && value > 0 && !double.IsNaN(value)
            ? value
            : ranked.CurrentValue.DefaultElo;

    public async Task<JsonObject> CancelAsync(string requestId, PartyRequest request, CancellationToken ct)
    {
        var redis = Redis();
        string me = request.AccountId;
        string? lobbyId = await LobbyStore.PointerAsync(redis, me);
        var players = (lobbyId is null ? null : await LobbyStore.PlayersOfAsync(redis, lobbyId)) ?? [me];

        await PublishCancelAsync(redis, players, requestId);
        log.LogInformation("Canceling matchmaking {Request} for all players: {Players}", requestId, string.Join(", ", players));
        // The TS websocket takes a cancelled ticket out of the 1v1, 2v2 and FFA lists only: the Casual ones go here, and the
        // Arena one (a whole Arena lobby's, which MatchmakingQueue takes out only for a player whose game held it).
        foreach (string pid in players)
        {
            await RemoveTicketsAsync(redis, pid, [Casual.List1v1, Casual.List2v2, ArenaQueue.List2v2]);
        }

        foreach (string pid in players)
        {
            await LobbyStore.ResetReadyOfAsync(redis, pid);
        }

        return new JsonObject { ["body"] = new JsonObject(), ["metadata"] = null, ["return_code"] = 0 };
    }

    public async Task<JsonObject> CasualBotsAsync(PartyRequest request, CancellationToken ct)
    {
        var redis = Redis();
        string me = request.AccountId;
        var lobby = await LobbyPlayersAsync(redis, me);
        List<string> humans = lobby is { Count: >= 2 } && lobby.Contains(me) ? [me, .. lobby.Where(p => p != me).Take(1)] : [me];
        string mode = humans.Count == 2 ? "2v2" : "1v1";
        log.LogInformation("casual_queue from {Player}: a {Mode} against bots for {Players}", me, mode, string.Join(", ", humans));

        foreach (string pid in humans)
        {
            await RemoveTicketsAsync(redis, pid, [Casual.List1v1, Casual.List2v2]);
        }

        if (await gate.BlockOutdatedAsync(humans, log, "a Casual bot match"))
        {
            return gate.FailureBody();
        }

        var players = new List<MatchPlayer>();
        for (int i = 0; i < humans.Count; i++)
        {
            var loadout = await HashAsync(redis, $"player:{humans[i]}");
            if (Get(loadout, "character") is { Length: > 0 } character && Get(loadout, "skin") is { Length: > 0 } skin)
            {
                await PlayedLoadout.RecordAsync(redis, humans[i], character, skin, Get(loadout, "profileIcon"));
            }

            players.Add(new MatchPlayer(humans[i], i * 2, 0, IsHost: i == 0, Get(loadout, "ip") ?? "", IsBot: false));
        }

        var fighters = BotFighters.Pick(humans.Count, Random.Shared);
        for (int i = 0; i < fighters.Count; i++)
        {
            players.Add(new MatchPlayer(await BotAsync(redis, fighters[i]), i * 2 + 1, 1, IsHost: false, "", IsBot: true));
        }

        var launched = await launcher.LaunchAsync(new MatchLaunch(mode, Matchmaking.MatchmakingMaps.Pick(mode, "casual", log), mode, players,
            GameplayConfigOverride: BotDefaults.UnrankedConfigOverride(), BotPerks: BotDefaults.PerksArray(),
            NotificationFields: BotDefaults.UnrankedNotificationFields()), ct);
        if (launched is null)
        {
            log.LogError("casual_queue from {Player}: no match was started", me);
        }

        return await TsCatchAll.AnswerAsync(services, ct);
    }

    // A Medium bot playing fighter: its bot_config:{bot}, which the TS websocket builds a bot's config from (EX 1 day).
    internal static async Task<string> BotAsync(IDatabase redis, (string Character, string Skin) fighter)
    {
        string bot = "Bot" + Guid.NewGuid().ToString("N").ToUpperInvariant();
        string difficulty = BotDefaults.Difficulty["Medium"].ToString(System.Globalization.CultureInfo.InvariantCulture);
        await redis.HashSetAsync($"bot_config:{bot}",
        [
            new("character", fighter.Character),
            new("skin", fighter.Skin),
            new("difficultyMin", difficulty),
            new("difficultyMax", difficulty),
            new("settingSlug", "Medium"),
        ]);
        await redis.KeyExpireAsync($"bot_config:{bot}", TimeSpan.FromDays(1));
        return bot;
    }

    // The cancel (MatchmakingQueue); the TS server published matchmaking:cancel for its websocket.
    private Task PublishCancelAsync(IDatabase redis, IReadOnlyList<string> players, string requestId) =>
        MatchmakingQueue.CancelAsync(redis, players, requestId);

    // Every queue's list: a player queueing anywhere leaves all of them.
    private static readonly string[] s_allLists = [Regular.List1v1, Regular.List2v2, FreeForAll.List1v1, Casual.List1v1, Casual.List2v2, TestingGrounds1v1Queue.List1v1,
        TestingGrounds2v2Queue.List2v2, ArenaQueue.List2v2];

    private Task RemoveTicketsAsync(IDatabase redis, string playerId, IReadOnlyList<string> lists) => RemoveTicketsAsync(redis, playerId, lists, log);

    // redisRemoveExistingTicketsForPlayer: any ticket of the player's leaves the lists (TS: 1v1, 2v2 and FFA), with no notice.
    internal static async Task RemoveTicketsAsync(IDatabase redis, string playerId, IReadOnlyList<string> lists, ILogger log)
    {
        try
        {
            int removed = 0;
            foreach (string queue in lists)
            {
                foreach (var raw in await redis.ListRangeAsync(queue))
                {
                    JsonObject? ticket;
                    try
                    {
                        ticket = Js.Parse(raw.ToString()) as JsonObject;
                    }
                    catch (System.Text.Json.JsonException)
                    {
                        continue;
                    }

                    if (ticket?["players"] is JsonArray players && players.Any(p => p?["id"] is JsonValue v && v.TryGetValue(out string? s) && s == playerId))
                    {
                        await redis.ListRemoveAsync(queue, raw);
                        removed++;
                    }
                }
            }

            if (removed > 0)
            {
                log.LogInformation("Cleaned up {Count} stale ticket(s) for player {Player} before re-queuing", removed, playerId);
            }
        }
        catch (RedisException e)
        {
            log.LogError("Error cleaning up stale tickets for player {Player}: {Error}", playerId, e.Message);
        }
    }

    // clearStaleRankedSetForPlayer: a player back in the queue is in no ranked set; the set, its check-ins and every
    // member's pointer to it go.
    private async Task EndRankedSetAsync(IDatabase redis, string playerId)
    {
        try
        {
            if ((string?)await redis.StringGetAsync($"player_ranked_set:{playerId}") is not { Length: > 0 } setId)
            {
                return;
            }

            var members = new List<string> { playerId };
            if ((string?)await redis.StringGetAsync($"ranked_set:{setId}") is { } raw)
            {
                try
                {
                    if (Js.Parse(raw)?["players"] is JsonArray players)
                    {
                        foreach (var p in players)
                        {
                            if (p?["playerId"] is JsonValue v && v.TryGetValue(out string? pid) && pid.Length > 0 && !members.Contains(pid))
                            {
                                members.Add(pid);
                            }
                        }
                    }
                }
                catch (System.Text.Json.JsonException e)
                {
                    log.LogError("Error parsing ranked_set:{Set} during stale-set cleanup: {Error}", setId, e.Message);
                }
            }

            foreach (string pid in members)
            {
                await redis.KeyDeleteAsync($"player_ranked_set:{pid}");
            }

            await redis.KeyDeleteAsync($"ranked_set:{setId}");
            await redis.KeyDeleteAsync($"ranked_set_checkins:{setId}");
            log.LogInformation("Cleared stale ranked set {Set} on fresh matchmaking enqueue (player {Player}, {Count} pointer(s) cleared)", setId, playerId, members.Count);
        }
        catch (RedisException e)
        {
            log.LogError("Error clearing stale ranked set for player {Player}: {Error}", playerId, e.Message);
        }
    }

    // The players of the player's lobby (redisGetLobbyState); null when they are in none.
    private static async Task<List<string>?> LobbyPlayersAsync(IDatabase redis, string playerId) =>
        await LobbyStore.PointerAsync(redis, playerId) is { } lobbyId ? await LobbyStore.PlayersOfAsync(redis, lobbyId) : null;

    private static async Task<Dictionary<string, string>> HashAsync(IDatabase redis, string key) =>
        (await redis.HashGetAllAsync(key)).ToDictionary(e => e.Name.ToString(), e => e.Value.ToString());

    private static string? Get(Dictionary<string, string> hash, string field) => hash.TryGetValue(field, out var value) ? value : null;

    private static string Or(params string?[] values) => values.FirstOrDefault(v => !string.IsNullOrEmpty(v)) ?? "";
}

public static class MatchmakingRequestHosting
{
    /// <summary>The matchmaking request and its cancel; reads the lobby settings AddPartyLobbies binds.</summary>
    public static WebApplicationBuilder AddMatchmakingRequests(this WebApplicationBuilder builder)
    {
        builder.AddEloRatings();
        builder.AddSetting<Matchmaking.FfaSettings>("Ffa");
        builder.AddSetting<Matchmaking.TestingGroundsSettings>("TestingGrounds");
        builder.AddSetting<Matchmaking.TwosdaySettings>("Twosday");
        builder.AddSetting<BetaSpeedSettings>("BetaSpeed");
        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<IMatchmakingRequestService, MatchmakingRequestService>();
        return builder;
    }
}
