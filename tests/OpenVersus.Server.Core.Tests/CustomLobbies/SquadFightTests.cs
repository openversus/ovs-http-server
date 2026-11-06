using System.Text.Json.Nodes;
using OpenVersus.Server.Core.CustomLobbies;

namespace OpenVersus.Server.Core.Tests.CustomLobbies;

/// <summary>
/// Squad Fight's picks (POST /ovs/squad/picks): what <see cref="SquadFight.Validate"/> takes and why it refuses the rest.
/// Needs no stores; the routes themselves are in the web tests (SquadRoutesTests).
/// </summary>
public sealed class SquadFightTests
{
    private static readonly SquadFight.Fighter[] s_roster =
    [
        new("character_C030", "/MvsSeason03/Character/C030/character_C030.character_C030"),
        new("character_Jason", "/Game/Character/Jason/character_Jason.character_Jason"),
        new("character_shaggy", "/Game/Panda_Main/Characters/Shaggy/character_shaggy.character_shaggy"),
    ];

    [Fact]
    // The lobby's other humans with their teams (bots left out), and the player's own team.
    public void MembersAreTheOtherHumansWithTheirTeams()
    {
        var lobby = JsonNode.Parse("""
            {"Teams":[{"TeamIndex":0,"Players":{"me":{"BotSettingSlug":""},"mate":{"BotSettingSlug":""}}},
                      {"TeamIndex":1,"Players":{"them":{"BotSettingSlug":""},"bot1":{"BotSettingSlug":"bot_hard"}}}]}
            """)!.AsObject();

        var (team, others) = SquadFight.Members(lobby, "me");

        Assert.Equal(0, team);
        Assert.Equal([("mate", 0), ("them", 1)], others);
    }

    [Fact]
    // Not in the lobby's teams (a spectator, a lobby without Teams): no team; the humans still listed.
    public void NoTeamWhenThePlayerIsNotInTheTeams()
    {
        var (team, others) = SquadFight.Members(JsonNode.Parse("""{"Teams":[{"TeamIndex":1,"Players":{"them":{"BotSettingSlug":""}}}]}""")!.AsObject(), "me");

        Assert.Null(team);
        Assert.Equal([("them", 1)], others);
    }

    [Theory]
    [InlineData("""{"picks":[]}""")]
    [InlineData("""{"picks":["character_Jason"]}""")]
    [InlineData("""{"picks":["character_shaggy","character_C030"]}""")]
    [InlineData("""{"picks":["character_C030","character_Jason","character_shaggy"]}""")]
    // 0 to 3 distinct roster slugs, kept in the order and casing sent.
    public void ZeroToThreeDistinctRosterFightersAreTaken(string body)
    {
        var (picks, error) = SquadFight.Validate(JsonNode.Parse(body), s_roster);

        Assert.Null(error);
        Assert.Equal(JsonNode.Parse(body)!["picks"]!.AsArray().Select(n => (string)n!), picks);
    }

    [Theory]
    [InlineData("""{"picks":["character_Jason","character_Jason"]}""", "character_Jason is picked twice")]
    [InlineData("""{"picks":["character_nobody"]}""", "character_nobody is not in the roster")]
    [InlineData("""{"picks":["character_jason"]}""", "character_jason is not in the roster")]
    [InlineData("""{"picks":["character_C030","character_Jason","character_shaggy","character_C030"]}""", "at most 3 picks")]
    [InlineData("""{"picks":["character_Jason",null]}""", "picks must be character slugs")]
    [InlineData("""{"picks":[""]}""", "picks must be character slugs")]
    [InlineData("""{"picks":{"0":"character_Jason"}}""", "picks must be an array of character slugs")]
    [InlineData("""{}""", "picks must be an array of character slugs")]
    [InlineData("""["character_Jason"]""", "picks must be an array of character slugs")]
    public void TheRestIsRefusedWithAReason(string body, string reason)
    {
        var (picks, error) = SquadFight.Validate(JsonNode.Parse(body), s_roster);

        Assert.Null(picks);
        Assert.Equal(reason, error);
    }

    [Fact]
    public void NoBodyIsRefused() => Assert.Equal("picks must be an array of character slugs", SquadFight.Validate(null, s_roster).Error);

    [Fact]
    public void SquadFightTakesThreeAndTagTeamTwo() =>
        Assert.Equal(("ovs_squad_fight", 3, "ovs_tag_team", 2), (SquadFight.Mutator, SquadFight.Size, SquadFight.TagMutator, SquadFight.TagSize));

    [Fact]
    // Skins for the picked fighters only, as sent; none without "skins"; refused when not slug: path.
    public void SkinsAreTakenForThePicksOnly()
    {
        var body = JsonNode.Parse("""{"picks":["character_Jason"],"skins":{"character_Jason":"/Game/J/S01.S01","character_C030":"/Game/C/S02.S02"}}""");
        var (skins, error) = SquadFight.ValidateSkins(body, ["character_Jason"]);
        Assert.Null(error);
        Assert.Equal(new Dictionary<string, string> { ["character_Jason"] = "/Game/J/S01.S01" }, skins);

        Assert.Empty(SquadFight.ValidateSkins(JsonNode.Parse("""{"picks":[]}"""), []).Skins!);
        Assert.Equal("skins must be an object of slug: skin asset path", SquadFight.ValidateSkins(JsonNode.Parse("""{"skins":["/a"]}"""), []).Error);
        Assert.Equal("skins must be skin asset paths", SquadFight.ValidateSkins(JsonNode.Parse("""{"skins":{"character_Jason":"S01"}}"""), ["character_Jason"]).Error);
        Assert.True(SquadFight.WantsLock(JsonNode.Parse("""{"picks":[],"lock":true}""")));
        Assert.False(SquadFight.WantsLock(JsonNode.Parse("""{"picks":[]}""")));
    }

    [Fact]
    // Frozen when every human locked, or 5 s after the first lock; not before.
    public void TheSquadsFreezeWhenAllLockedOrAfterTheWait()
    {
        var now = DateTimeOffset.FromUnixTimeMilliseconds(100_000);
        Assert.True(SquadFight.FreezeDue(2, 2, 99_000, now));
        Assert.False(SquadFight.FreezeDue(2, 1, 96_000, now));
        Assert.True(SquadFight.FreezeDue(2, 1, 95_000, now));
        Assert.False(SquadFight.FreezeDue(2, 0, null, now));
    }

    [Fact]
    // By player index; roster fighters only, slugs as picked, at most the mode's size; each pick's path and chosen skin.
    public void TheFrozenSquadsAreByPlayerIndexWithPathsAndSkins()
    {
        var seats = new[] { new SquadFight.Seat("deck", 1, 1), new SquadFight.Seat("pc", 0, 0) };
        var squads = new Dictionary<string, SquadFight.Squad>
        {
            ["pc"] = new(["character_C030", "character_nobody", "character_Jason", "character_shaggy"], new() { ["character_Jason"] = "/Game/J/S01.S01" }),
            ["deck"] = new(["character_shaggy", "character_C030"], []),
        };

        var frozen = SquadFight.Freeze("m1", 2, seats, squads, s_roster);

        Assert.Equal("""
            {"matchId":"m1","frozen":true,"size":2,"players":[{"accountId":"pc","playerIndex":0,"team":0,"picks":[{"slug":"character_C030","assetPath":"/MvsSeason03/Character/C030/character_C030.character_C030","skin":null},{"slug":"character_Jason","assetPath":"/Game/Character/Jason/character_Jason.character_Jason","skin":"/Game/J/S01.S01"}]},{"accountId":"deck","playerIndex":1,"team":1,"picks":[{"slug":"character_shaggy","assetPath":"/Game/Panda_Main/Characters/Shaggy/character_shaggy.character_shaggy","skin":null},{"slug":"character_C030","assetPath":"/MvsSeason03/Character/C030/character_C030.character_C030","skin":null}]}]}
            """.Trim(), frozen.ToJsonString());
    }

    [Fact]
    // A squad short of the size (unknown picks, or none in time) is filled with roster fighters it does not have yet.
    public void AShortSquadIsFilledWithRandomFighters()
    {
        var seats = new[] { new SquadFight.Seat("pc", 0, 0), new SquadFight.Seat("deck", 1, 1) };
        var squads = new Dictionary<string, SquadFight.Squad> { ["pc"] = new(["character_Jason"], []) };

        for (int seed = 0; seed < 20; seed++)
        {
            var players = SquadFight.Freeze("m1", 3, seats, squads, s_roster, new Random(seed))["players"]!.AsArray();
            var pc = players[0]!["picks"]!.AsArray().Select(p => (string)p!["slug"]!).ToList();
            var deck = players[1]!["picks"]!.AsArray().Select(p => (string)p!["slug"]!).ToList();
            Assert.Equal("character_Jason", pc[0]);
            Assert.Equal(s_roster.Select(f => f.Slug).Order(), pc.Order());
            Assert.Equal(s_roster.Select(f => f.Slug).Order(), deck.Order());
        }
    }

    [Fact]
    // Round 7: a bot's squad starts with the fighter the game gives it (the roster's slug, its casing; its lobby skin kept),
    // then random roster fighters it does not have; frozen like a human's, marked "bot".
    public void ABotGetsItsOwnFighterFirstThenRandomOnes()
    {
        var bot = new SquadFight.Seat("bot1", 1, 1, Bot: true, Character: "character_jason", Skin: "/Game/J/S02.S02");
        for (int seed = 0; seed < 20; seed++)
        {
            var squad = SquadFight.BotSquad(bot, 3, s_roster, new Random(seed));
            Assert.Equal("character_Jason", squad.Picks[0]);
            Assert.Equal(s_roster.Select(f => f.Slug).Order(), squad.Picks.Order());
            Assert.Equal(new Dictionary<string, string> { ["character_Jason"] = "/Game/J/S02.S02" }, squad.Skins);
        }

        // A fighter not in the roster: all three random.
        Assert.Equal(3, SquadFight.BotSquad(bot with { Character = "character_nobody", Skin = null }, 3, s_roster).Picks.Distinct().Count());

        var seats = new[] { new SquadFight.Seat("pc", 0, 0), bot };
        var frozen = SquadFight.Freeze("m1", 3, seats, new Dictionary<string, SquadFight.Squad> { ["bot1"] = SquadFight.BotSquad(bot, 3, s_roster, new Random(1)) }, s_roster);
        var players = frozen["players"]!.AsArray();
        Assert.Null(players[0]!["bot"]);
        Assert.True((bool)players[1]!["bot"]!);
        Assert.Equal("character_Jason", (string)players[1]!["picks"]![0]!["slug"]!);
        Assert.Equal("/Game/J/S02.S02", (string?)players[1]!["picks"]![0]!["skin"]);

        var others = SquadFight.OthersJson([new SquadFight.Squadmate("bot1", 1, ["character_Jason"], Bot: true, PlayerIndex: 1)]).ToJsonString();
        Assert.Equal("""[{"accountId":"bot1","team":1,"picks":["character_Jason"],"bot":true,"playerIndex":1}]""", others);
    }

    [Fact]
    public void ThePicksAreKeptPerPlayerForTwoHours()
    {
        Assert.Equal("squad_picks:0000000000000000000a0001", SquadFight.PicksKey("0000000000000000000a0001"));
        Assert.Equal(TimeSpan.FromHours(2), SquadFight.PicksTtl);
        Assert.Equal("""["character_Jason","character_C030"]""", SquadFight.PicksJson(["character_Jason", "character_C030"]).ToJsonString());
    }
}
