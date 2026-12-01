using System.Net;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using OpenVersus.Server.Core.Static;
using OpenVersus.Server.Http.Shared.Hosting;
using HydraCodec = OpenVersus.Server.Core.Hydra.Hydra;

namespace OpenVersus.Server.Http.Tests;

/// <summary>get_hiss_calendar_events: the ranked event ends at RankedSeason:End when it is set, else as the calendar has it.</summary>
public sealed class RankedSeasonEndpointTests(GameAppFactory factory) : IClassFixture<GameAppFactory>
{
    private static async Task<JsonNode> CalendarAsync(HttpClient client)
    {
        using var response = await client.GetAsync("/ssc/invoke/get_hiss_calendar_events");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        byte[] body = await response.Content.ReadAsByteArrayAsync();
        string json = response.Content.Headers.ContentType?.MediaType == HydraBodies.ContentType ? HydraCodec.DecodeToJson(body) : System.Text.Encoding.UTF8.GetString(body);
        return JsonNode.Parse(json)!;
    }

    private static long RankedEnd(JsonNode calendar) =>
        calendar["body"]!["Events"]!.AsArray().OfType<JsonObject>()
            .Single(e => e["name"]!.GetValue<string>() == "event_rankedseason5")["entry_options"]!["end_at"]!["_hydra_unix_date"]!.GetValue<long>();

    [Fact]
    public async Task TheRankedEventEndsAtTheSetting()
    {
        using var app = factory.WithWebHostBuilder(b => b.UseSetting("RankedSeason:End", "2027-01-30T05:00:00Z"));
        var client = app.CreateClient();
        client.DefaultRequestHeaders.Add(HydraToken.Header, GameAppFactory.Token());
        Assert.Equal(new DateTimeOffset(2027, 1, 30, 5, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds(), RankedEnd(await CalendarAsync(client)));
    }

    [Fact]
    public async Task UnsetTheCalendarsOwnEnd()
    {
        var calendar = await CalendarAsync(factory.CreateGameClient());
        Assert.Equal(RankedEnd(JsonNode.Parse(StaticResponses.Json("ssc-get-hiss-calendar-events"))!), RankedEnd(calendar));
    }
}
