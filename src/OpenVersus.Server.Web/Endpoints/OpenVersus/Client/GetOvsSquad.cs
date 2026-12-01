using System.Text.Json.Nodes;
using FastEndpoints;
using MongoDB.Driver;
using OpenVersus.Server.Core.Assets;
using OpenVersus.Server.Core.Compat;
using OpenVersus.Server.Core.CustomLobbies;
using StackExchange.Redis;

namespace OpenVersus.Server.Web.Endpoints.OpenVersus.Client;

/// <summary>
/// GET /ovs/squad: the OpenVersus client's Squad Fight pregame picker (<see cref="SquadFight"/>) asks whether its
/// player's custom lobby, or that lobby's match, runs a picker mode (world buff ovs_squad_fight: size 3; ovs_tag_team:
/// size 2; neither: inactive, size 3), which fighters can be picked and what the player picked:
/// <c>{"active": bool, "size": 3 or 2, "roster": [{"slug", "assetPath"}, ...], "picks": [slug, ...], "team": int or null,
/// "others": [{"accountId", "team", "picks": [slug, ...]}, ...]}</c>: "others" are the other humans of the same lobby (or its
/// match) with the picks they saved, and "team" the player's own team there (2026-10-30: the players see each other's picks);
/// a Squad Fight match's bots come there too, with their squads, "bot": true and their "playerIndex" (round 7).
/// "match" (2026-10-30, online Squad Fight / Tag Team): the squads frozen for the match the player plays, the same copy for
/// every player of it (<see cref="SquadFight.MatchSquadsAsync"/>); null outside a recorded Squad Fight / Tag Team match.
/// "perkPages" (2026-11-05): the player's saved custom perk pages, {character: {"0": {DisplayName, Description, Perks}}}, as
/// perks_get_all_pages gives them ({} when none), for the pregame's per-fighter perk sets.
/// The roster comes whether or not the mode is on, so the client can draw the grid; picks are [] until the player saves
/// some (POST /ovs/squad/picks). The player is found as /ovs/notifications finds them (<see cref="ClientPlayer"/>); 401
/// {error: "not_connected"} when nothing does, 500 {error: "internal_error"} when a store fails. C# only, no TS route.
/// <para>
/// Redis, read: ssc_custom_lobby_player:{player}, custom_lobby_ssc:{lobby}, squad_picks:{player} (and each other lobby
/// member's). Mongo, read: dataassets.
/// </para>
/// </summary>
public sealed class GetOvsSquad : EndpointWithoutRequest
{
    public override void Configure()
    {
        Verbs(FastEndpoints.Http.GET);
        Routes("/ovs/squad");
    }

    public override async Task HandleAsync(CancellationToken ct)
    {
        try
        {
            if (await ClientPlayer.ResolveAsync(HttpContext) is not { Id.Length: > 0 } player)
            {
                await JsonAsync(new JsonObject { ["error"] = "not_connected" }, StatusCodes.Status401Unauthorized, ct);
                return;
            }

            var services = Resolve<IServiceProvider>();
            var mongo = services.GetService<IMongoDatabase>() ?? throw new InvalidOperationException("this service has no Mongo (MONGODB_URI)");
            var redis = Resolve<IConnectionMultiplexer>().GetDatabase();
            var roster = await SquadFight.RosterAsync(mongo, ct);
            var (active, size) = await SquadFight.ModeAsync(redis, player.Id);
            var (team, others) = await SquadFight.LobbySquadsAsync(redis, player.Id);
            // The squads frozen for the player's match (online Squad Fight / Tag Team): null outside one. Asked first: it locks
            // the match's bots' squads (round 7), which then come in "others" too, so the pregame shows them.
            var match = await SquadFight.MatchSquadsAsync(redis, player.Id, roster, DateTimeOffset.UtcNow);
            others.AddRange(await SquadFight.MatchBotsAsync(redis, player.Id));
            await JsonAsync(new JsonObject
            {
                ["active"] = active,
                ["size"] = size,
                ["roster"] = SquadFight.RosterJson(roster),
                ["picks"] = SquadFight.PicksJson(await SquadFight.PicksAsync(redis, player.Id)),
                ["team"] = team,
                ["others"] = SquadFight.OthersJson(others),
                ["match"] = match,
                // 2026-11-05: the player's custom perk pages by character, for the pregame's per-fighter perk sets.
                ["perkPages"] = await SquadFight.PerkPagesAsync(mongo, player.Id, ct),
            }, StatusCodes.Status200OK, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            Logger.LogError(e, "Error in GET /ovs/squad");
            await JsonAsync(new JsonObject { ["error"] = "internal_error" }, StatusCodes.Status500InternalServerError, ct);
        }
    }

    private Task JsonAsync(JsonObject body, int status, CancellationToken ct) =>
        Send.StringAsync(Js.Stringify(body), status, "application/json; charset=utf-8", ct);
}
