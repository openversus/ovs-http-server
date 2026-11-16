using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace OpenVersus.Server.Core.Matchmaking;

// The OVS mutators of the regular queues (Tuggernuts, 2026-11-06: "1v1 and 2v2 regular does NO beta speed, but does include
// shield hp. and is no longer routing to ranked. then 1v1 and 2v2 ranked take the testing grounds rules. and are ranked"):
//   Normal  the game's 1v1 and 2v2 (1v1-retail, 2v2-retail): the Casual queue's lists (casual1v1, casual2v2), never rated,
//           with Modes:NormalMutators (Shield HP).
//   Ranked  the game's Ranked 1v1 and 2v2 (ranked-1v1-retail, ranked-2v2-retail): the rated lists (1v1, 2v2: their ranked
//           sets, ratings and leaderboards as before), with what Testing Grounds ran: Modes:Ranked1v1Mutators (Beta Speed,
//           Shield HP) and Modes:Ranked2v2Mutators (the same; parties of two welcome). Tuggernuts, 2026-11-13: "2v2 ranked is
//           not going to have individual stocks or friendly fire", so it keeps 2v2's 4 shared ringouts. Modes:Ranked2v2Lives
//           still applies if Individual Stocks is put back in its list.
// The matchmaker puts a list's mutators in its matches' worldBuffs (the rollback registry's tick rate and every client's
// speed read them); with Beta Speed a client that runs another speed is refused from the queue (MatchmakingRequestService),
// as it was from Testing Grounds. A mutator that lives in a pak needs every player to have it: the release's paks
// (Clients/RequiredPaks.cs).

/// <summary>The regular queues' mutators.</summary>
public sealed class ModeRulesSettings
{
    [Description("The OVS mutators every normal (unranked) 1v1 and 2v2 match runs, comma-separated world buff slugs. Default ovs_shield_hp. Empty: none.")]
    public string NormalMutators { get; set; } = "ovs_shield_hp";

    [Description("The OVS mutators every ranked 1v1 match runs, comma-separated. Default ovs_beta_speed,ovs_shield_hp, as 1v1 Testing Grounds ran. ovs_beta_speed also sets the match's rollback tick rate, and a client that runs another speed is refused until it restarts.")]
    public string Ranked1v1Mutators { get; set; } = "ovs_beta_speed,ovs_shield_hp";

    [Description("The OVS mutators every ranked 2v2 match runs, comma-separated. Default ovs_beta_speed,ovs_shield_hp, as ranked 1v1 (no Individual Stocks or Friendly Fire: 2v2's 4 shared ringouts).")]
    public string Ranked2v2Mutators { get; set; } = "ovs_beta_speed,ovs_shield_hp";

    [Description("The lives each fighter has in a ranked 2v2 match while its mutators include Individual Stocks (ovs_2v2_individual_stocks): the match is played to twice this many ringouts. Without Individual Stocks it keeps 2v2's 4 shared ringouts.")]
    [Range(1, 49)]
    public int Ranked2v2Lives { get; set; } = 6;
}

public static class ModeRules
{
    /// <summary>The settings in force (defaults when the service has none).</summary>
    public static ModeRulesSettings Of(IServiceProvider services) =>
        services.GetService<IOptionsMonitor<ModeRulesSettings>>()?.CurrentValue ?? new ModeRulesSettings();

    /// <summary>The mutators of a list's matches (the tickets' matchType), in order, without blanks or repeats; none for any other list.</summary>
    public static string[] MutatorsOf(ModeRulesSettings settings, string list) => Split(list switch
    {
        "1v1" => settings.Ranked1v1Mutators,
        "2v2" => settings.Ranked2v2Mutators,
        MatchmakingWorker.Casual1v1 or MatchmakingWorker.Casual2v2 => settings.NormalMutators,
        _ => "",
    });

    private static string[] Split(string slugs) =>
        slugs.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct().ToArray();

    /// <summary>A list's matches' worldBuffs.</summary>
    public static JsonArray WorldBuffs(ModeRulesSettings settings, string list) =>
        new(MutatorsOf(settings, list).Select(m => (JsonNode?)m).ToArray());

    /// <summary>
    /// The ringouts to win a list's matches when it sets them (the notification's customNumRingouts): ranked 2v2 with
    /// Individual Stocks, twice Ranked2v2Lives; otherwise null, the mode's own.
    /// </summary>
    public static int? RingoutsOf(ModeRulesSettings settings, string list) =>
        list == "2v2" && MutatorsOf(settings, list).Contains(TestingGrounds.IndividualStocksMutator) ? settings.Ranked2v2Lives * 2 : null;

    /// <summary>The ranked season event every ranked season runs on: Season 5's, the last WB ran, open until 2027 in the calendar.</summary>
    public const string RankedEvent = "event_rankedseason5";

    /// <summary>
    /// The hiss with ranked open for <paramref name="currentSeason"/> (the game's Season:Current): the game takes the running
    /// ranked season from the ranked settings' SeasonIdToCurrentRankedEvent for the current season and that event's calendar
    /// window, and locks its Ranked column when there is none (Season 6 named event_rankedseason6, which the calendar has
    /// not; seen 2026-11-06). So the current season's ranked event is <see cref="RankedEvent"/>.
    /// </summary>
    public static void ApplyTo(JsonNode answer, string currentSeason)
    {
        if (answer["body"]?["Data"]?["ranked-settings"]?["_hydra_compressed"]?["rankedsettings_default"]?["data"] is JsonObject ranked)
        {
            if (ranked["SeasonIdToCurrentRankedEvent"] is not JsonObject events)
            {
                ranked["SeasonIdToCurrentRankedEvent"] = events = new JsonObject();
            }

            events[currentSeason] = RankedEvent;
        }
    }

    /// <summary>
    /// Whether a list's mutators include Beta Speed and <paramref name="header"/> (the client's X-OVS-BetaSpeed) does not
    /// report <paramref name="betaSpeed"/>'s speed: missing (an older client), or read before a change.
    /// </summary>
    public static bool WrongBetaSpeed(ModeRulesSettings settings, string list, Matches.BetaSpeedSettings betaSpeed, string? header) =>
        MutatorsOf(settings, list).Contains(Matches.GameplayConfigs.BetaSpeedMutator) && !Matches.BetaSpeed.Reports(header, betaSpeed.Percent);
}
