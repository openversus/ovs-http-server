using System.Text.Json.Nodes;
using OpenVersus.Server.Core.Hiss;
using OpenVersus.Server.Core.Matches;
using OpenVersus.Server.Core.Matchmaking;

namespace OpenVersus.Server.Core.Tests.Matchmaking;

/// <summary>
/// Testing Grounds (OpenVersus's modes): 1v1 (Beta Speed + Shield HP) every day, 2v2 (those plus Individual Stocks and
/// Friendly Fire) in FFA's place on the days FFA is not and during Twosday, when 1v1's searches go to 2v2's queue; the hiss
/// shows the open ones only, and a
/// player whose game runs another Beta Speed is refused. Needs no stores.
/// </summary>
public sealed class TestingGroundsTests
{
    // The schedule before Friendly Fire (2v2 in FFA's place, 1v1 every day): BesideFfa off, 1v1 on.
    private static readonly TestingGroundsSettings s_on = new() { Enabled = true, OneVsOneEnabled = true, BesideFfa = false };

    [Theory]
    // The days FFA is not (Monday, Wednesday, Friday and Sunday, New York time) are 2v2's: Wednesday, Friday 00:00 and a
    // Sunday; a Saturday is FFA's; Monday 23:59:59 is still 2v2's, Tuesday 00:00 FFA's (EDT). 1v1 is open on every one.
    [InlineData("2026-10-07T18:00:00Z", true)]
    [InlineData("2026-10-02T04:00:00Z", true)]
    [InlineData("2026-10-04T15:00:00Z", true)]
    [InlineData("2026-10-03T15:00:00Z", false)]
    [InlineData("2026-10-06T03:59:59Z", true)]
    [InlineData("2026-10-06T04:00:00Z", false)]
    public void TwoVsTwoTakesFfasPlaceAndOneVsOneIsOpenEveryDay(string now, bool twoVsTwo)
    {
        var at = DateTimeOffset.Parse(now);
        var schedule = TestingGrounds.ScheduleAt(at, s_on, new FfaSettings { WeekendOnly = true });
        Assert.True(schedule.OneVsOne);
        Assert.Equal(twoVsTwo, schedule.TwoVsTwo);
        Assert.NotEqual(twoVsTwo, schedule.FfaTile);
        Assert.NotEqual(twoVsTwo, FfaSchedule.IsOpen(at, new FfaSettings { WeekendOnly = true }));
    }

    [Fact]
    // During Twosday FFA closes and 2v2 takes its slot; 1v1 stays open, its searches going to 2v2's queue, so no FFA tile.
    // With 2v2 off, 1v1 stays (its searches stay 1v1) and FFA's tile shows as it does all week then.
    public void TwosdayOpensTwoVsTwoInFfasPlace()
    {
        var tuesday = new DateTimeOffset(2026, 10, 13, 22, 0, 0, TimeSpan.FromHours(-4));
        var wednesday = new DateTimeOffset(2026, 10, 14, 22, 0, 0, TimeSpan.FromHours(-4));
        Assert.Equal(new TestingGrounds.Schedule(true, true, false), TestingGrounds.ScheduleAt(tuesday, s_on, new FfaSettings { WeekendOnly = true }, twosday: true));
        // Twosday moved onto a 2v2 day by its hash: the same.
        Assert.Equal(new TestingGrounds.Schedule(true, true, false), TestingGrounds.ScheduleAt(wednesday, s_on, new FfaSettings { WeekendOnly = true }, twosday: true));
        // 2v2 off: as any day with 2v2 off.
        Assert.Equal(new TestingGrounds.Schedule(true, false, true),
            TestingGrounds.ScheduleAt(tuesday, new TestingGroundsSettings { OneVsOneEnabled = true, BesideFfa = false, Enabled = true, TwoVsTwoEnabled = false }, new FfaSettings { WeekendOnly = true }, twosday: true));
        // Always open: as any day.
        Assert.Equal(new TestingGrounds.Schedule(true, true, false),
            TestingGrounds.ScheduleAt(tuesday, new TestingGroundsSettings { OneVsOneEnabled = true, BesideFfa = false, Enabled = true, AlwaysOpen = true }, new FfaSettings { WeekendOnly = true }, twosday: true));
        Assert.False(s_on.AlwaysOpen);
    }

    [Fact]
    // Lobbies:LoginMode: the mode wanted while its queue is open; an event queue that is closed falls back to 2v2; a plain
    // mode is taken as it is; nothing at all is 2v2.
    public void TheLoginModeFallsBackTo2v2WhenItsQueueIsClosed()
    {
        var open = new TestingGrounds.Schedule(true, true, false);
        var ffaDay = new TestingGrounds.Schedule(true, false, true);
        var nothing = new TestingGrounds.Schedule(false, false, false);
        Assert.Equal("evtq_2v2testinggrounds", TestingGrounds.LoginMode(open, "evtq_2v2testinggrounds"));
        Assert.Equal("2v2", TestingGrounds.LoginMode(ffaDay, "evtq_2v2testinggrounds"));
        Assert.Equal("evtq_1v1testinggrounds", TestingGrounds.LoginMode(ffaDay, "evtq_1v1testinggrounds"));
        Assert.Equal("2v2", TestingGrounds.LoginMode(nothing, "evtq_1v1testinggrounds"));
        Assert.Equal("evtq_ffa", TestingGrounds.LoginMode(ffaDay, "evtq_ffa"));
        Assert.Equal("2v2", TestingGrounds.LoginMode(open, "evtq_ffa"));
        Assert.Equal("1v1", TestingGrounds.LoginMode(nothing, "1v1"));
        Assert.Equal("2v2", TestingGrounds.LoginMode(nothing, ""));
        Assert.Equal("2v2", new LobbySettings().LoginMode);
    }

    [Fact]
    public void OffSwitches()
    {
        var wednesday = DateTimeOffset.Parse("2026-10-07T18:00:00Z");
        var saturday = DateTimeOffset.Parse("2026-10-03T15:00:00Z");
        // Testing Grounds off: neither queue, and FFA's tile all week, as before Testing Grounds existed.
        Assert.Equal(new TestingGrounds.Schedule(false, false, true), TestingGrounds.ScheduleAt(wednesday, new TestingGroundsSettings { OneVsOneEnabled = true, BesideFfa = false, Enabled = false }, new FfaSettings { WeekendOnly = true }));
        // 2v2 off: 1v1 stays, FFA's tile shows all week.
        Assert.Equal(new TestingGrounds.Schedule(true, false, true), TestingGrounds.ScheduleAt(wednesday, new TestingGroundsSettings { OneVsOneEnabled = true, BesideFfa = false, Enabled = true, TwoVsTwoEnabled = false }, new FfaSettings { WeekendOnly = true }));
        // FFA every day: 2v2 never opens, FFA's tile always shows.
        Assert.Equal(new TestingGrounds.Schedule(true, false, true), TestingGrounds.ScheduleAt(wednesday, s_on, new FfaSettings { WeekendOnly = false }));
        Assert.Equal(new TestingGrounds.Schedule(true, false, true), TestingGrounds.ScheduleAt(saturday, s_on, new FfaSettings { WeekendOnly = true }));
        Assert.True(s_on.Enabled);
        Assert.True(s_on.TwoVsTwoEnabled);
    }

    [Fact]
    // Every schedule has its own Crc offset, under Arenas' 200,000 so no sum with Arenas' offsets meets another
    // (ArenaHissTests).
    public void EverySchedulesCrcOffsetIsItsOwn()
    {
        var offsets = (from a in new[] { false, true } from b in new[] { false, true } from c in new[] { false, true }
                       select new TestingGrounds.Schedule(a, b, c).CrcOffset).ToList();
        // Beside FFA (Friendly Fire) a schedule may show 2v2 and FFA together, so all eight have their own.
        Assert.Equal(8, offsets.Distinct().Count());
        Assert.All(offsets, o => Assert.InRange(o, 0, 199_999));
        // FFA's tile alone stays 0, nothing at all 50,000, as before.
        Assert.Equal(0, new TestingGrounds.Schedule(false, false, true).CrcOffset);
        Assert.Equal(50_000, new TestingGrounds.Schedule(false, false, false).CrcOffset);
    }

    [Theory]
    // Friendly Fire (2026-11-13, the defaults): 2v2 Testing Grounds open every day beside FFA (both on Twosday too while FFA
    // keeps no days), FFA on its own hours, 1v1 closed.
    [InlineData("2026-10-07T18:00:00Z", false, true)]
    [InlineData("2026-10-03T15:00:00Z", false, true)]
    [InlineData("2026-10-07T18:00:00Z", true, false)]
    [InlineData("2026-10-03T15:00:00Z", true, true)]
    public void FriendlyFireIsOpenEveryDayBesideFfa(string now, bool ffaWeekendOnly, bool ffaTile)
    {
        var defaults = new TestingGroundsSettings();
        Assert.True(defaults.Enabled);
        Assert.True(defaults.BesideFfa);
        Assert.False(defaults.OneVsOneEnabled);
        Assert.Equal("Friendly Fire", defaults.TwoVsTwoName);
        var at = DateTimeOffset.Parse(now);
        Assert.Equal(new TestingGrounds.Schedule(false, true, ffaTile), TestingGrounds.ScheduleAt(at, defaults, new FfaSettings { WeekendOnly = ffaWeekendOnly }));
        Assert.Equal(new TestingGrounds.Schedule(false, true, true), TestingGrounds.ScheduleAt(at, defaults, new FfaSettings(), twosday: true));
        // Switched off: nothing but FFA.
        Assert.Equal(new TestingGrounds.Schedule(false, false, true),
            TestingGrounds.ScheduleAt(at, new TestingGroundsSettings { Enabled = false }, new FfaSettings()));
    }

    [Fact]
    // The catalog names 2v2 Testing Grounds by TestingGrounds:TwoVsTwoName, its own string; empty keeps the game's.
    public void TheCatalogNamesTwoVsTwoFriendlyFire()
    {
        var answer = HissService.Fill(HissService.Values(1, 2, []));
        TestingGrounds.ApplyTo(answer, new TestingGrounds.Schedule(false, true, true), new TestingGroundsSettings());
        var entry = answer["body"]!["Data"]!["event-queue-config"]!["_hydra_compressed"]!["evtq_2v2testinggrounds"]!["data"]!;
        Assert.Equal("Friendly Fire", (string?)entry["DisplayName"]!["localizations"]!["loc_Friendly_Fire"]);
        Assert.True(entry["bAlwaysAvailable"]!.GetValue<bool>());
        var kept = HissService.Fill(HissService.Values(1, 2, []));
        TestingGrounds.ApplyTo(kept, new TestingGrounds.Schedule(false, true, true), new TestingGroundsSettings { TwoVsTwoName = "" });
        Assert.Equal("2v2 Testing Grounds",
            (string?)kept["body"]!["Data"]!["event-queue-config"]!["_hydra_compressed"]!["evtq_2v2testinggrounds"]!["data"]!["DisplayName"]!["localizations"]!["loc_2v2_Testing_Grounds"]);
        Assert.Equal("Friendly Fire is closed right now.",
            (string?)TestingGrounds.ClosedFailure(TestingGrounds.TwoVsTwo, new FfaSettings(), new TestingGroundsSettings())["body"]!["ErrorMessage"]);
    }

    [Fact]
    public void TheClosedAnswerNamesTheQueuesDays()
    {
        Assert.Equal("1v1 Testing Grounds is open every day; during Twosday its searches go to 2v2 Testing Grounds.",
            (string?)TestingGrounds.ClosedFailure(TestingGrounds.OneVsOne, new FfaSettings { WeekendOnly = true })["body"]!["ErrorMessage"]);
        Assert.Equal(
            "2v2 Testing Grounds is open Monday, Wednesday, Friday and Sunday (US Eastern) and during Twosday; Free For All takes its place on Tuesday, Thursday and Saturday.",
            (string?)TestingGrounds.ClosedFailure(TestingGrounds.TwoVsTwo, new FfaSettings { WeekendOnly = true })["body"]!["ErrorMessage"]);
    }

    [Fact]
    public void ItsMatchesRunTheirQueuesMutatorsUnranked()
    {
        var config = TestingGrounds.ConfigOverride(s_on, TestingGrounds.OneVsOne);
        Assert.False(config["bIsCustomGame"]!.GetValue<bool>());
        // No XP and no missions (MissionService reads it), whatever RewardTracks:MatchXp says.
        Assert.False(config["bModeGrantsProgress"]!.GetValue<bool>());
        Assert.Equal("evtq_1v1testinggrounds", config["EventQueueSlug"]!.GetValue<string>());
        Assert.Equal(["ovs_beta_speed", "ovs_shield_hp"], config["WorldBuffs"]!.AsArray().Select(b => b!.GetValue<string>()));

        var twos = TestingGrounds.ConfigOverride(s_on, TestingGrounds.TwoVsTwo);
        Assert.False(twos["bModeGrantsProgress"]!.GetValue<bool>());
        Assert.Equal("evtq_2v2testinggrounds", twos["EventQueueSlug"]!.GetValue<string>());
        Assert.Equal(["ovs_beta_speed", "ovs_shield_hp", "ovs_2v2_individual_stocks", "ovs_friendly_fire"],
            twos["WorldBuffs"]!.AsArray().Select(b => b!.GetValue<string>()));
        Assert.Equal("2v2", TestingGrounds.TwoVsTwo.Mode);
    }

    [Fact]
    // Tuggernuts, 2026-10-27: 6 lives each in 2v2 with Individual Stocks, so 12 ringouts to win; without it, and in 1v1, the
    // mode's own.
    public void TwoVsTwoWithIndividualStocksIsPlayedToTwiceItsLives()
    {
        Assert.Equal(6, s_on.TwoVsTwoLives);
        Assert.Equal(12, TestingGrounds.RingoutsOf(s_on, TestingGrounds.TwoVsTwo));
        Assert.Equal(8, TestingGrounds.RingoutsOf(new TestingGroundsSettings { OneVsOneEnabled = true, BesideFfa = false, Enabled = true, TwoVsTwoLives = 4 }, TestingGrounds.TwoVsTwo));
        Assert.Null(TestingGrounds.RingoutsOf(s_on, TestingGrounds.OneVsOne));
        Assert.Null(TestingGrounds.RingoutsOf(new TestingGroundsSettings { OneVsOneEnabled = true, BesideFfa = false, Enabled = true, TwoVsTwoMutators = "ovs_beta_speed" }, TestingGrounds.TwoVsTwo));
    }

    [Fact]
    public void ItsMutatorsComeFromTheSettings()
    {
        var settings = new TestingGroundsSettings { OneVsOneEnabled = true, BesideFfa = false, Enabled = true, Mutators = " ovs_beta_speed , ,ovs_friendly_fire,ovs_beta_speed", TwoVsTwoMutators = "ovs_shield_hp" };
        Assert.Equal(["ovs_beta_speed", "ovs_friendly_fire"], TestingGrounds.MutatorsOf(settings));
        Assert.Equal(["ovs_shield_hp"], TestingGrounds.MutatorsOf(settings, TestingGrounds.TwoVsTwo));
        Assert.Empty(TestingGrounds.MutatorsOf(new TestingGroundsSettings { OneVsOneEnabled = true, BesideFfa = false, Enabled = true, Mutators = "" }));
    }

    [Fact]
    public void WithBetaSpeedAPlayerMustRunTheServersSpeed()
    {
        var betaSpeed = new OpenVersus.Server.Core.Matches.BetaSpeedSettings { Percent = 120 };
        foreach (var queue in new[] { TestingGrounds.OneVsOne, TestingGrounds.TwoVsTwo })
        {
            Assert.False(TestingGrounds.WrongBetaSpeed(s_on, queue, betaSpeed, "120"));
            // Another speed (read before a change), or none (an older client).
            Assert.True(TestingGrounds.WrongBetaSpeed(s_on, queue, betaSpeed, "110"));
            Assert.True(TestingGrounds.WrongBetaSpeed(s_on, queue, betaSpeed, null));
        }

        // Without the mutator the speed does not matter.
        Assert.False(TestingGrounds.WrongBetaSpeed(new TestingGroundsSettings { OneVsOneEnabled = true, BesideFfa = false, Enabled = true, Mutators = "ovs_shield_hp" }, betaSpeed, null));
        Assert.False(TestingGrounds.WrongBetaSpeed(new TestingGroundsSettings { OneVsOneEnabled = true, BesideFfa = false, Enabled = true, TwoVsTwoMutators = "ovs_shield_hp" }, TestingGrounds.TwoVsTwo, betaSpeed, null));
        var failure = TestingGrounds.BetaSpeedFailure();
        Assert.Equal(1, failure["return_code"]!.GetValue<int>());
        Assert.Equal("BetaSpeedChanged", failure["body"]!["ErrorCode"]!.GetValue<string>());
    }

    [Fact]
    public void QueuesAreFoundByTheirListAndEventQueue()
    {
        Assert.Same(TestingGrounds.OneVsOne, TestingGrounds.ByList("testinggrounds1v1"));
        Assert.Same(TestingGrounds.TwoVsTwo, TestingGrounds.ByList("testinggrounds2v2"));
        Assert.Null(TestingGrounds.ByList("2v2"));
        Assert.Same(TestingGrounds.TwoVsTwo, TestingGrounds.ByEventQueue("evtq_2v2testinggrounds"));
        Assert.Null(TestingGrounds.ByEventQueue("evtq_ffa"));
        Assert.Equal(TestingGrounds.List, TestingGrounds.OneVsOne.List);
        Assert.Equal(TestingGrounds.Criteria, TestingGrounds.OneVsOne.Criteria);
    }

    [Theory]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    public void TheHissShowsTheOpenQueuesOnly(bool oneVsOne, bool twoVsTwo, bool ffaTile)
    {
        var answer = HissService.Fill(HissService.Values(1, 2, []));
        TestingGrounds.ApplyTo(answer, new TestingGrounds.Schedule(oneVsOne, twoVsTwo, ffaTile), s_on);
        var data = answer["body"]!["Data"]!;
        var toggles = data["feature-toggles"]!["_hydra_compressed"]!;
        var queues = data["event-queue-config"]!["_hydra_compressed"]!;
        Assert.Equal(oneVsOne, toggles["evtq_1v1testinggrounds"]!.GetValue<bool>());
        Assert.Equal(twoVsTwo, toggles["evtq_2v2testinggrounds"]!.GetValue<bool>());
        Assert.Equal(ffaTile, toggles["FFA"]!.GetValue<bool>());
        Assert.Equal(ffaTile, toggles["evtq_ffa"]!.GetValue<bool>());
        Assert.Equal(ffaTile, queues["evtq_ffa"]!["data"]!["bAlwaysAvailable"]!.GetValue<bool>());
        Assert.Equal(oneVsOne, queues["evtq_1v1testinggrounds"]!["data"]!["bAlwaysAvailable"]!.GetValue<bool>());
        Assert.Equal(twoVsTwo, queues["evtq_2v2testinggrounds"]!["data"]!["bAlwaysAvailable"]!.GetValue<bool>());
        // 2v2's catalog entry takes parties, as the game has it.
        Assert.True(queues["evtq_2v2testinggrounds"]!["data"]!["bPartyEligible"]!.GetValue<bool>());
        var modes = data["game-mode-config"]!["_hydra_compressed"]!;
        Assert.Equal(["ovs_beta_speed", "ovs_shield_hp"],
            modes["gm_1v1shields"]!["data"]!["GameModeData"]!["RequiredWorldBuffs"]!.AsArray().Select(b => b!.GetValue<string>()));
        Assert.Equal(["ovs_beta_speed", "ovs_shield_hp", "ovs_2v2_individual_stocks", "ovs_friendly_fire"],
            modes["gm_2v2shields"]!["data"]!["GameModeData"]!["RequiredWorldBuffs"]!.AsArray().Select(b => b!.GetValue<string>()));
    }
}
