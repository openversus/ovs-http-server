using System.Text.Json;
using System.Text.Json.Nodes;
using FastEndpoints;
using MongoDB.Driver;
using OpenVersus.Server.Core.Assets;
using OpenVersus.Server.Core.Compat;
using OpenVersus.Server.Core.CustomLobbies;
using StackExchange.Redis;

namespace OpenVersus.Server.Web.Endpoints.OpenVersus.Client;

/// <summary>
/// POST /ovs/squad/picks {picks: [slug, ...]}: the Squad Fight pregame picker saves its player's squad
/// (<see cref="SquadFight"/>): 0 to 3 slugs, distinct, each a roster fighter's exactly as GET /ovs/squad gave it; a
/// partial squad is saved as is. Answers {picks: [...]} as saved, 400 {error} with the reason for a list it refuses (or a
/// body that is not JSON), 401 {error: "not_connected"} when nothing identifies the player (<see cref="ClientPlayer"/>),
/// 500 {error: "internal_error"} when a store fails. Saving does not need the mode to be on. C# only, no TS route.
/// 2026-10-30 (online Squad Fight / Tag Team): optional "skins" {slug: SkinData asset path} for the picks, saved with them;
/// optional "lock": true as the player's pregame ends locks the squad for their match (<see cref="SquadFight.LockAsync"/>),
/// answered with "locked" and "match" (the match's squads as GET /ovs/squad gives them).
/// <para>
/// Redis, written: squad_picks:{player} (JSON array; EX 2 hours). Mongo, read: dataassets (the roster).
/// </para>
/// </summary>
public sealed class PostOvsSquadPicks : EndpointWithoutRequest
{
    public override void Configure()
    {
        Verbs(FastEndpoints.Http.POST);
        Routes("/ovs/squad/picks");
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

            JsonNode? body;
            try
            {
                using var reader = new StreamReader(HttpContext.Request.Body);
                string text = await reader.ReadToEndAsync(ct);
                body = text.Trim().Length == 0 ? null : JsonNode.Parse(text);
            }
            catch (JsonException)
            {
                await JsonAsync(new JsonObject { ["error"] = "Invalid JSON" }, StatusCodes.Status400BadRequest, ct);
                return;
            }

            var services = Resolve<IServiceProvider>();
            var mongo = services.GetService<IMongoDatabase>() ?? throw new InvalidOperationException("this service has no Mongo (MONGODB_URI)");
            var roster = await SquadFight.RosterAsync(mongo, ct);
            var (picks, error) = SquadFight.Validate(body, roster);
            if (picks is null)
            {
                await JsonAsync(new JsonObject { ["error"] = error }, StatusCodes.Status400BadRequest, ct);
                return;
            }

            var (skins, skinError) = SquadFight.ValidateSkins(body, picks);
            if (skins is null)
            {
                await JsonAsync(new JsonObject { ["error"] = skinError }, StatusCodes.Status400BadRequest, ct);
                return;
            }

            var redis = Resolve<IConnectionMultiplexer>().GetDatabase();
            await SquadFight.SavePicksAsync(redis, player.Id, picks);
            await SquadFight.SaveSkinsAsync(redis, player.Id, skins);
            var answer = new JsonObject { ["picks"] = SquadFight.PicksJson(picks) };
            if (SquadFight.WantsLock(body))
            {
                // The pregame is over for this player: their squad locked for the match, and the match's squads as they stand.
                bool locked = await SquadFight.LockAsync(redis, player.Id, picks, skins, DateTimeOffset.UtcNow);
                answer["locked"] = locked;
                answer["match"] = locked ? await SquadFight.MatchSquadsAsync(redis, player.Id, roster, DateTimeOffset.UtcNow) : null;
            }

            Logger.LogInformation("Squad Fight picks of {Player} saved{Lock}: [{Picks}] skins [{Skins}] via={Source}", player.Id,
                answer["locked"] is null ? "" : $" and locked ({answer["locked"]})", string.Join(", ", picks), string.Join(", ", skins.Select(s => $"{s.Key}={s.Value}")), player.Source);
            await JsonAsync(answer, StatusCodes.Status200OK, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            Logger.LogError(e, "Error in POST /ovs/squad/picks");
            await JsonAsync(new JsonObject { ["error"] = "internal_error" }, StatusCodes.Status500InternalServerError, ct);
        }
    }

    private Task JsonAsync(JsonObject body, int status, CancellationToken ct) =>
        Send.StringAsync(Js.Stringify(body), status, "application/json; charset=utf-8", ct);
}
