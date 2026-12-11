using System.ComponentModel;
using System.Globalization;
using OpenVersus.Server.Core.Ops;
using Spectre.Console;
using Spectre.Console.Cli;

namespace OpenVersus.Server.Cli;

public sealed class BansShowSettings : ConnectionSettings
{
    protected override string DefaultService => "access";

    [CommandArgument(0, "[QUERY]")]
    [Description("A ban id, a player (anything `player show` takes), or any identifier (an IP, a block, a Steam, Epic, hardware, install or device id, a player id): every ban it matches, and why. Without one, the bans, newest first.")]
    public string? Query { get; set; }

    [CommandOption("--lifted")]
    [Description("Only lifted bans (active ones only by default).")]
    public bool Lifted { get; set; }

    [CommandOption("--all")]
    [Description("Active and lifted bans.")]
    public bool All { get; set; }

    [CommandOption("--source <SOURCE>")]
    [Description("Only bans of this source, as recorded: login, namechange, sweep, manual, file.")]
    public string? Source { get; set; }

    [CommandOption("--kind <KIND>")]
    [Description("Only person bans (person), or only single values of a kind (ip, cidr, steam, epic, hardware, install, device, id).")]
    public string? Kind { get; set; }

    [CommandOption("--since <WHEN>")]
    [Description("Only bans made since: 7d, 12h, 30m ago, or a UTC date (yyyy-MM-dd).")]
    public string? Since { get; set; }

    [CommandOption("--limit <N>")]
    [Description("At most this many, newest first (default 50); 0 for all.")]
    public int Limit { get; set; } = 50;

    /// <summary>--since as a UTC time (set by <see cref="Validate"/>).</summary>
    public DateTime? SinceUtc { get; private set; }

    public string State => All ? "all" : Lifted ? "lifted" : "active";

    public override ValidationResult Validate()
    {
        if (base.Validate() is { Successful: false } connection)
        {
            return connection;
        }

        if (Lifted && All)
        {
            return ValidationResult.Error("--lifted or --all, not both (--all is active and lifted)");
        }

        if (Limit < 0)
        {
            return ValidationResult.Error("--limit is 0 (all) or more");
        }

        if (Since is not null)
        {
            if (ParseSince(Since, DateTime.UtcNow) is not { } since)
            {
                return ValidationResult.Error($"--since takes 7d, 12h, 30m or a date (yyyy-MM-dd), not '{Since}'");
            }

            SinceUtc = since;
        }

        return ValidationResult.Success();
    }

    /// <summary>"7d", "12h", "30m" before <paramref name="now"/>, or a date (yyyy-MM-dd, UTC midnight); null when it is neither.</summary>
    internal static DateTime? ParseSince(string text, DateTime now)
    {
        string t = text.Trim();
        if (t.Length > 1 && int.TryParse(t[..^1], NumberStyles.None, CultureInfo.InvariantCulture, out int n))
        {
            DateTime? ago = char.ToLowerInvariant(t[^1]) switch
            {
                'd' => now.AddDays(-n),
                'h' => now.AddHours(-n),
                'm' => now.AddMinutes(-n),
                _ => null,
            };
            if (ago is not null)
            {
                return ago;
            }
        }

        return DateTime.TryParseExact(t, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var date) ? date : null;
    }
}

public sealed class BansShowCommand : AsyncCommand<BansShowSettings>
{
    private readonly IAnsiConsole _console;

    public BansShowCommand(IAnsiConsole console)
    {
        _console = console;
    }

    protected override async Task<int> ExecuteAsync(CommandContext context, BansShowSettings settings, CancellationToken cancellation)
    {
        using var client = ControlClient.For(settings);
        var reply = await client.BansAsync(settings.Query, settings.State, settings.Source, settings.Kind, settings.SinceUtc, settings.Limit);
        return OvsCtl.Report(_console, settings, reply, view =>
        {
            if (settings.Query is null)
            {
                List(view);
            }
            else
            {
                LookUp(view);
            }

            if (view.Bans.Count < view.Total)
            {
                _console.MarkupLineInterpolated($"[grey]Showing {view.Bans.Count} of {view.Total}; --limit 0 for all.[/]");
            }

            if (view.Total == 0)
            {
                _console.MarkupLineInterpolated($"No {(settings.State == "lifted" ? "lifted " : settings.State == "active" ? "active " : "")}bans match.");
            }

            if (view.Total == 0 && view.LiftedHidden > 0)
            {
                _console.MarkupLineInterpolated($"{view.LiftedHidden} lifted; --lifted or --all to see them.");
            }
        });
    }

    private static string When(DateTime? at) => at is { } t ? t.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) : "?";

    // Markup only in the format strings and literals: what is interpolated is escaped, markup included.
    private void List(BanListView view)
    {
        if (view.Bans.Count == 0)
        {
            return;
        }

        var table = new Table().Border(TableBorder.Rounded).AddColumn("When").AddColumn("Kind").AddColumn("Who / value").AddColumn("Reason / note").AddColumn("Source").AddColumn("State");
        foreach (var b in view.Bans)
        {
            var who = b.Kind == "person"
                ? new Markup($"{Markup.Escape(b.Name ?? "?")} ({Markup.Escape(b.PlayerId ?? "?")})\n[grey]ban {Markup.Escape(b.BanId ?? "?")}[/]")
                : new Markup($"{Markup.Escape(b.Value ?? "")}" + (b.File is null ? "" : $"\n[grey]{Markup.Escape(b.File)}[/]"));
            table.AddRow(new Markup(Markup.Escape(When(b.At))), new Markup(Markup.Escape(b.Kind)), who, new Markup(Markup.Escape(b.Reason)), new Markup(Markup.Escape(b.Source)),
                b.Lifted ? new Markup($"[green]lifted[/] {Markup.Escape(When(b.LiftedAt))}") : new Markup("[red]active[/]"));
        }

        _console.Write(table);
    }

    private void LookUp(BanListView view)
    {
        if (view.Player is { } p)
        {
            _console.MarkupLineInterpolated($"[bold]{p.Name}[/] ({p.Id})");
            if (p.BannedNow == true)
            {
                _console.MarkupLineInterpolated($"  banned right now: [red]yes[/], through {p.BannedThrough}");
            }
            else if (p.BannedNow == false)
            {
                _console.MarkupLineInterpolated($"  banned right now: [green]no[/]");
            }
        }

        if (view.Note is { } note)
        {
            _console.MarkupLineInterpolated($"[yellow]{note}[/]");
        }

        foreach (var b in view.Bans)
        {
            _console.WriteLine();
            string state = b.Lifted ? "lifted" : "active";
            if (b.Kind == "person")
            {
                _console.MarkupLineInterpolated($"[bold]person ban {b.BanId}[/] ({state}); matched by {string.Join(", ", b.Why)}");
                _console.MarkupLineInterpolated($"  at {When(b.At)}, source {b.Source}: {b.Reason}");
                _console.MarkupLineInterpolated($"  player {b.Name} ({b.PlayerId}), created {b.PlayerCreatedAt ?? "?"}");
                if (b.AttemptedName is not null)
                {
                    _console.MarkupLineInterpolated($"  attempted name \"{b.AttemptedName}\"");
                }

                if (b.MatchedList is not null || b.MatchedTerm is not null)
                {
                    _console.MarkupLineInterpolated($"  matched {b.MatchedList ?? "?"}: {b.MatchedTerm ?? "?"}");
                }

                foreach (string identifier in b.Identifiers)
                {
                    _console.MarkupLineInterpolated($"  {identifier}");
                }

                foreach (string skipped in b.DeviceIdsSkipped)
                {
                    _console.MarkupLineInterpolated($"  [grey]device id left out: {skipped}[/]");
                }
            }
            else
            {
                _console.MarkupLineInterpolated($"[bold]{b.Kind} {b.Value}[/] ({state}); matched by {string.Join(", ", b.Why)}");
                _console.MarkupLineInterpolated($"  at {When(b.At)}, source {b.Source}{(b.File is null ? "" : ", file " + b.File)}{(b.Reason.Length == 0 ? "" : ": " + b.Reason)}");
            }

            if (b.Lifted)
            {
                _console.MarkupLineInterpolated($"  [green]lifted[/] {When(b.LiftedAt)} by {b.LiftedSource ?? "?"}: {b.LiftedReason ?? ""}");
            }
            else
            {
                string lift = b.Kind == "person" ? $"ovsctl bans lift {b.BanId}" : b.LiftCommand ?? "";
                if (lift.Length > 0)
                {
                    _console.MarkupLineInterpolated($"  [grey]lift: {lift}[/]");
                }
            }
        }
    }
}

public sealed class BansStatsSettings : ConnectionSettings
{
    protected override string DefaultService => "access";
}

public sealed class BansStatsCommand : AsyncCommand<BansStatsSettings>
{
    private readonly IAnsiConsole _console;

    public BansStatsCommand(IAnsiConsole console)
    {
        _console = console;
    }

    protected override async Task<int> ExecuteAsync(CommandContext context, BansStatsSettings settings, CancellationToken cancellation)
    {
        using var client = ControlClient.For(settings);
        return OvsCtl.Report(_console, settings, await client.BanStatsAsync(), stats =>
        {
            foreach (var group in stats.Counts.GroupBy(c => (c.Collection, c.By)))
            {
                var table = new Table().Border(TableBorder.Rounded).Title(Markup.Escape($"{group.Key.Collection} by {group.Key.By}")).AddColumn(group.Key.By).AddColumn("Active").AddColumn("Lifted");
                foreach (var c in group)
                {
                    table.AddRow(Markup.Escape(c.Name), c.Active.ToString(CultureInfo.InvariantCulture), c.Lifted.ToString(CultureInfo.InvariantCulture));
                }

                _console.Write(table);
            }

            if (stats.Redis is null)
            {
                _console.MarkupLine("[yellow]This service has no Redis: the ban sets were not compared.[/]");
                return;
            }

            var keys = new Table().Border(TableBorder.Rounded).Title("Redis ban sets against Mongo")
                .AddColumn("Key").AddColumn("In Redis").AddColumn("Expected").AddColumn("Extra").AddColumn("Missing");
            foreach (var k in stats.Redis)
            {
                keys.AddRow(new Markup(Markup.Escape(k.Key)), new Markup(k.InRedis.ToString(CultureInfo.InvariantCulture)), new Markup(k.Expected.ToString(CultureInfo.InvariantCulture)),
                    new Markup(k.Extra > 0 ? $"[yellow]{k.Extra}[/]" : "0"), new Markup(k.Missing > 0 ? $"[red]{k.Missing}[/]" : "0"));
            }

            _console.Write(keys);
            foreach (var k in stats.Redis.Where(k => k.Extra > 0 || k.Missing > 0))
            {
                if (k.ExtraSample.Count > 0)
                {
                    _console.MarkupLineInterpolated($"[grey]{k.Key} extra (in Redis, no active ban): {string.Join(", ", k.ExtraSample)}{(k.Extra > k.ExtraSample.Count ? ", ..." : "")}[/]");
                }

                if (k.MissingSample.Count > 0)
                {
                    _console.MarkupLineInterpolated($"[grey]{k.Key} missing (active, not in Redis): {string.Join(", ", k.MissingSample)}{(k.Missing > k.MissingSample.Count ? ", ..." : "")}[/]");
                }
            }

            _console.MarkupLine("[grey]Missing values come back at the next load (every minute). The load only adds, so extra ones stay: nothing in Mongo bans them, though a check still finds them.[/]");
        });
    }
}
