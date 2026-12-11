using System.Text.Json.Nodes;
using OpenVersus.Server.Core.Compat;
using OpenVersus.Server.Core.Matchmaking;
using OpenVersus.Server.Core.Seasons;
using OpenVersus.Server.Core.Static;

namespace OpenVersus.Server.Core.Tests.Seasons;

/// <summary>get_hiss_calendar_events with RankedSeason:End: the ranked event ends then, nothing else changes.</summary>
public sealed class RankedSeasonCalendarTests
{
    private static JsonNode Calendar() => JsonNode.Parse(StaticResponses.Json("ssc-get-hiss-calendar-events"))!;

    private static JsonObject Ranked(JsonNode calendar) =>
        calendar["body"]!["Events"]!.AsArray().OfType<JsonObject>().Single(e => e["name"]!.GetValue<string>() == ModeRules.RankedEvent);

    [Fact]
    public void TheRankedEventEndsAtTheSettingAndNothingElseChanges()
    {
        var calendar = Calendar();
        var end = new DateTimeOffset(2027, 1, 30, 5, 0, 0, TimeSpan.Zero);
        Assert.True(RankedSeasonCalendar.Adjust(calendar, new RankedSeasonSettings { End = end }));

        var ranked = Ranked(calendar);
        var endTime = ranked["data"]!["TimeSpan"]!["EndTime"]!;
        Assert.Equal((2027, 1, 30, 5, 0), (endTime["Year"]!.GetValue<int>(), endTime["Month"]!.GetValue<int>(), endTime["Day"]!.GetValue<int>(),
            endTime["Hour"]!.GetValue<int>(), endTime["Minute"]!.GetValue<int>()));
        Assert.Equal(end.ToUnixTimeSeconds(), ranked["entry_options"]!["end_at"]!["_hydra_unix_date"]!.GetValue<long>());

        // Put the two values back: the rest is the static answer, byte for byte.
        var original = Ranked(Calendar());
        ranked["data"]!["TimeSpan"]!["EndTime"] = original["data"]!["TimeSpan"]!["EndTime"]!.DeepClone();
        ranked["entry_options"]!["end_at"] = original["entry_options"]!["end_at"]!.DeepClone();
        Assert.Equal(StaticResponses.Json("ssc-get-hiss-calendar-events"), Js.Stringify(calendar));
    }

    [Fact]
    public void AnEndWithAnOffsetIsWrittenInUtc()
    {
        var calendar = Calendar();
        Assert.True(RankedSeasonCalendar.Adjust(calendar, new RankedSeasonSettings { End = new DateTimeOffset(2027, 1, 30, 0, 0, 0, TimeSpan.FromHours(-5)) }));
        var endTime = Ranked(calendar)["data"]!["TimeSpan"]!["EndTime"]!;
        Assert.Equal((30, 5), (endTime["Day"]!.GetValue<int>(), endTime["Hour"]!.GetValue<int>()));
    }

    [Fact]
    public void NoEndLeavesTheCalendar() =>
        Assert.False(RankedSeasonCalendar.Adjust(Calendar(), new RankedSeasonSettings()));
}
