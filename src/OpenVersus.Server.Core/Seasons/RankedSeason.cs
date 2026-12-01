using System.ComponentModel;
using System.Text.Json.Nodes;
using OpenVersus.Server.Core.Matchmaking;

namespace OpenVersus.Server.Core.Seasons;

// The ranked season's end, as the game counts down to it: the playlist screen's timer ("ENDS IN 30d 19h") runs to the end
// of the ranked event's window in the calendar the game is sent (ModeRules.RankedEvent, event_rankedseason5, in
// get_hiss_calendar_events), which the calendar has ending 2027-01-01 10:55 UTC. With RankedSeason:End set, that entry
// ends then instead (data.TimeSpan.EndTime and entry_options.end_at), so a season's length is a setting; the ratings are
// reset by hand when a season starts (Tuggernuts, 2026-12-01: 60-day ranked seasons, the first from Dec 1). Seen
// 2026-12-01: the game's timer leaves out whole years (the calendar's 395 days showed as 30d 19h).

/// <summary>Ranked season settings.</summary>
public sealed class RankedSeasonSettings
{
    [Description("When the ranked season ends, UTC (e.g. 2027-01-30T05:00:00Z): the game's ranked countdown runs to it (the ranked event's end in the calendar the game is sent). Empty: the calendar's own end, 2027-01-01 10:55 UTC.")]
    public DateTimeOffset? End { get; set; }
}

/// <summary>The calendar the game is sent (get_hiss_calendar_events) with the ranked event ending at RankedSeason:End.</summary>
public static class RankedSeasonCalendar
{
    /// <summary>Moves the ranked event's end in <paramref name="calendar"/> (a parsed answer); true when it changed.</summary>
    public static bool Adjust(JsonNode calendar, RankedSeasonSettings settings)
    {
        if (settings.End is not { } at || calendar["body"]?["Events"] is not JsonArray events)
        {
            return false;
        }

        var end = at.ToUniversalTime();
        bool changed = false;
        foreach (var entry in events.OfType<JsonObject>().Where(e => e["name"] is JsonValue n && n.TryGetValue(out string? name) && name == ModeRules.RankedEvent))
        {
            if (entry["data"]?["TimeSpan"] is JsonObject span)
            {
                span["EndTime"] = new JsonObject
                {
                    ["Year"] = end.Year,
                    ["Month"] = end.Month,
                    ["Day"] = end.Day,
                    ["Hour"] = end.Hour,
                    ["Minute"] = end.Minute,
                };
                span["bHasFiniteEndTime"] = true;
            }

            if (entry["entry_options"] is JsonObject options)
            {
                options["end_at"] = new JsonObject { ["_hydra_unix_date"] = end.ToUnixTimeSeconds() };
            }

            changed = true;
        }

        return changed;
    }
}
