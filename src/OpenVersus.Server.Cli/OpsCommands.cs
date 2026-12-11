using System.ComponentModel;
using OpenVersus.Server.Core.Inventory;
using OpenVersus.Server.Core.Leaderboards;
using OpenVersus.Server.Core.Ops;
using OpenVersus.Server.Core.Steam;
using Spectre.Console;
using Spectre.Console.Cli;

namespace OpenVersus.Server.Cli;

/// <summary>The matchmaking service by default: the queues are its.</summary>
public sealed class QueuesSettings : ConnectionSettings
{
    protected override string DefaultService => "matchmaking";
}

public sealed class QueuesCommand : AsyncCommand<QueuesSettings>
{
    private readonly IAnsiConsole _console;

    public QueuesCommand(IAnsiConsole console)
    {
        _console = console;
    }

    protected override async Task<int> ExecuteAsync(CommandContext context, QueuesSettings settings, CancellationToken cancellation)
    {
        using var client = ControlClient.For(settings);
        return OvsCtl.Report(_console, settings, await client.QueuesAsync(), queues =>
        {
            foreach (var queue in queues)
            {
                _console.MarkupLineInterpolated($"[bold]{queue.Queue}[/]: {queue.Players} player(s) in {queue.Tickets} ticket(s)");
                if (queue.Entries.Count == 0)
                {
                    continue;
                }

                var table = new Table().Border(TableBorder.Rounded).AddColumn("Waiting").AddColumn("Players").AddColumn("Skill").AddColumn("Party");
                foreach (var ticket in queue.Entries.OrderByDescending(t => t.WaitingSeconds))
                {
                    table.AddRow(
                        Markup.Escape(TimeSpan.FromSeconds(ticket.WaitingSeconds).ToString()),
                        Markup.Escape(string.Join(", ", ticket.Players.Select(p => $"{p.Name} ({p.Id})"))),
                        Markup.Escape(string.Join(", ", ticket.Players.Select(p => p.Skill?.ToString("0") ?? "?"))),
                        $"[grey]{Markup.Escape(ticket.PartyId)}[/]");
                }

                _console.Write(table);
            }
        });
    }
}

public sealed class OnlineSettings : ConnectionSettings
{
    // The access service by default: players and their sessions are its (and it has their names, in Mongo).
    protected override string DefaultService => "access";

    [CommandOption("--players")]
    [Description("List the players too, not just how many.")]
    public bool Players { get; set; }
}

public sealed class OnlineCommand : AsyncCommand<OnlineSettings>
{
    private readonly IAnsiConsole _console;

    public OnlineCommand(IAnsiConsole console)
    {
        _console = console;
    }

    protected override async Task<int> ExecuteAsync(CommandContext context, OnlineSettings settings, CancellationToken cancellation)
    {
        using var client = ControlClient.For(settings);
        return OvsCtl.Report(_console, settings, await client.OnlineAsync(settings.Players), online => OnlineRender.Show(_console, online));
    }
}

/// <summary>ovsctl player online: who is connected, with every handle the player commands take.</summary>
/// <summary>The access service by default: players and their sessions are its.</summary>
public sealed class PlayerOnlineSettings : ConnectionSettings
{
    protected override string DefaultService => "access";
}

public sealed class PlayerOnlineCommand : AsyncCommand<PlayerOnlineSettings>
{
    private readonly IAnsiConsole _console;

    public PlayerOnlineCommand(IAnsiConsole console)
    {
        _console = console;
    }

    protected override async Task<int> ExecuteAsync(CommandContext context, PlayerOnlineSettings settings, CancellationToken cancellation)
    {
        using var client = ControlClient.For(settings);
        return OvsCtl.Report(_console, settings, await client.OnlineAsync(true), online => OnlineRender.Show(_console, online));
    }
}

internal static class OnlineRender
{
    public static void Show(IAnsiConsole console, OnlineView online)
    {
        console.MarkupLineInterpolated($"[bold]{online.Count}[/] player(s) connected");
        if (online.Players is not { Count: > 0 } players)
        {
            return;
        }

        var table = new Table().Border(TableBorder.Rounded)
            .AddColumn("Name").AddColumn("Username").AddColumn("Id").AddColumn("Steam id").AddColumn("IP").AddColumn("Status")
            .AddColumn("Gateway node").AddColumn("Edge").AddColumn("Node port");
        foreach (var p in players)
        {
            table.AddRow(Markup.Escape(p.Name), Markup.Escape(p.Username ?? "-"), $"[grey]{Markup.Escape(p.Id)}[/]",
                Markup.Escape(p.SteamId ?? "-"), Markup.Escape(p.Ip ?? "-"), Markup.Escape(p.Status ?? "-"),
                Markup.Escape(p.Node ?? "-"), PlayerRender.Edge(p.Edge), NodePort(p));
        }

        console.Write(table);
    }

    /// <summary>ovsctl player nodeless: who is connected without a P2P node, so their matches go to a relay.</summary>
    public static void ShowNodeless(IAnsiConsole console, NodelessView nodeless)
    {
        console.MarkupLineInterpolated($"[bold]{nodeless.Players.Count}[/] of {nodeless.Connected} connected player(s) reported no P2P node (their matches run on a relay)");
        if (nodeless.Players.Count == 0)
        {
            return;
        }

        var table = new Table().Border(TableBorder.Rounded)
            .AddColumn("Name").AddColumn("Id").AddColumn("Status").AddColumn("IP").AddColumn("Username").AddColumn("Steam id");
        foreach (var p in nodeless.Players)
        {
            table.AddRow(Markup.Escape(p.Name), $"[grey]{Markup.Escape(p.Id)}[/]", Markup.Escape(p.Status ?? "-"), Markup.Escape(p.Ip ?? "-"),
                Markup.Escape(p.Username ?? "-"), Markup.Escape(p.SteamId ?? "-"));
        }

        console.Write(table);
    }

    private static string NodePort(OnlinePlayer p) => p.NodePort > 0 ? p.NodePort.ToString() : "[yellow]none[/]";
}

public sealed class PlayerNodelessSettings : ConnectionSettings
{
    /// <summary>The canned warning <c>--warn</c> sends; <c>--message</c> replaces it for one run.</summary>
    public const string DefaultMessage = "All of your matches will be played through a relay server and will likely be MUCH lower in quality as a result.\nTry restarting your game to fix it, or ask for help in the OVS Discord server.";

    protected override string DefaultService => "access";

    [CommandOption("--warn")]
    [Description("Also send every listed player a banner (the OpenVersus client's admin banner).")]
    public bool Warn { get; set; }

    [CommandOption("--message <MESSAGE>")]
    [Description("The banner's text (its lower line), with --warn. Default: \"" + DefaultMessage + "\"")]
    public string Message { get; set; } = DefaultMessage;

    [CommandOption("--title <TITLE>")]
    [Description("The banner's upper line, with --warn. Default: OpenVersus.")]
    public string Title { get; set; } = "Your P2P rollback node isn't running.";

    [CommandOption("--timeout <SECONDS>")]
    [Description("How long the banner shows, in seconds (1 to 300), with --warn. Default: 8.")]
    public int Timeout { get; set; } = 30;
}

public sealed class PlayerNodelessCommand : AsyncCommand<PlayerNodelessSettings>
{
    private readonly IAnsiConsole _console;

    public PlayerNodelessCommand(IAnsiConsole console)
    {
        _console = console;
    }

    protected override async Task<int> ExecuteAsync(CommandContext context, PlayerNodelessSettings settings, CancellationToken cancellation)
    {
        using var client = ControlClient.For(settings);
        if (!settings.Warn)
        {
            return OvsCtl.Report(_console, settings, await client.NodelessAsync(), nodeless => OnlineRender.ShowNodeless(_console, nodeless));
        }

        // Markup only in the format string: what is interpolated is escaped, markup included.
        return OvsCtl.Report(_console, settings, await client.WarnNodelessAsync(settings.Title, settings.Message, settings.Timeout), warned =>
        {
            OnlineRender.ShowNodeless(_console, new NodelessView(warned.Connected, warned.Warned));
            _console.MarkupLineInterpolated($"Banner queued for {warned.Warned.Count} player(s), shown for {warned.TimeoutSeconds} s: [bold]{settings.Title}[/] / {settings.Message}");
        });
    }
}

/// <summary>The match flow service by default: matches in progress are its.</summary>
public sealed class MatchesSettings : ConnectionSettings
{
    protected override string DefaultService => "matchflow";
}

public sealed class MatchesCommand : AsyncCommand<MatchesSettings>
{
    private readonly IAnsiConsole _console;

    public MatchesCommand(IAnsiConsole console)
    {
        _console = console;
    }

    protected override async Task<int> ExecuteAsync(CommandContext context, MatchesSettings settings, CancellationToken cancellation)
    {
        using var client = ControlClient.For(settings);
        return OvsCtl.Report(_console, settings, await client.MatchesAsync(), matches =>
        {
            int finished = matches.Count(m => m.Finished);
            _console.MarkupLineInterpolated($"[bold]{matches.Length - finished}[/] match(es) in progress, [bold]{finished}[/] finished in the last {MatchView.FinishedListedFor.TotalMinutes:0} minutes");
            if (matches.Length == 0)
            {
                return;
            }

            var table = new Table().Border(TableBorder.Rounded).AddColumn("Mode").AddColumn("Score").AddColumn("Teams").AddColumn("Set");
            foreach (var m in matches)
            {
                string teams = string.Join("  vs  ", m.Teams.Where(t => t.Key != "4").OrderBy(t => t.Key)
                    .Select(t => string.Join(" & ", t.Value.Select(p => $"{p.Name} ({p.Character.Replace("character_", "")})"))));
                table.AddRow(
                    Markup.Escape(m.Mode ?? "?"),
                    Markup.Escape(string.Join(" - ", m.Scores)) + (m.Conceded ? " [yellow](conceded)[/]" : "") + (m.Finished ? " [grey](finished)[/]" : ""),
                    Markup.Escape(teams),
                    $"[grey]{Markup.Escape(m.SetId)}[/]");
            }

            _console.Write(table);
        });
    }
}

public sealed class LobbySettings : ConnectionSettings
{
    // The lobbies service by default, the one the command is about.
    protected override string DefaultService => "lobbies";

    [CommandArgument(0, "[CODE]")]
    [Description("The lobby's join code (any case), or its id.")]
    public string? Code { get; set; }

    [CommandOption("--all")]
    [Description("Every custom lobby, oldest first, instead of one.")]
    public bool All { get; set; }

    public override ValidationResult Validate() =>
        base.Validate() is { Successful: false } connection ? connection
        : All == (Code is not null) ? ValidationResult.Error("give a lobby's code or id, or --all (not both)")
        : ValidationResult.Success();
}

public sealed class LobbyCommand : AsyncCommand<LobbySettings>
{
    private readonly IAnsiConsole _console;

    public LobbyCommand(IAnsiConsole console)
    {
        _console = console;
    }

    protected override async Task<int> ExecuteAsync(CommandContext context, LobbySettings settings, CancellationToken cancellation)
    {
        using var client = ControlClient.For(settings);
        if (settings.All)
        {
            return OvsCtl.Report(_console, settings, await client.LobbiesAsync(), lobbies =>
            {
                _console.MarkupLineInterpolated($"[bold]{lobbies.Length}[/] custom lobby(ies)");
                foreach (var lobby in lobbies)
                {
                    Show(lobby);
                }
            });
        }

        return OvsCtl.Report(_console, settings, await client.LobbyAsync(settings.Code!), Show);
    }

    private void Show(LobbyView lobby)
    {
        _console.MarkupLineInterpolated($"[bold]{lobby.Id}[/]  code {lobby.Code ?? "(none yet)"}  mode {lobby.Mode ?? "?"}  leader {lobby.LeaderName ?? "?"} [grey]({lobby.LeaderId ?? "?"})[/]");
        var table = new Table().Border(TableBorder.Rounded).AddColumn("Team").AddColumn("Name").AddColumn("Id").AddColumn("LobbyPlayerIndex").AddColumn("Joined").AddColumn("Ready");
        foreach (var m in lobby.Members)
        {
            table.AddRow(
                m.Team == 4 ? "spectators" : $"team {m.Team}",
                Markup.Escape(m.Name),
                $"[grey]{Markup.Escape(m.Id)}[/]",
                m.LobbyPlayerIndex?.ToString() ?? "?",
                Markup.Escape(m.JoinedAt ?? "?"),
                m.Ready ? "yes" : "");
        }

        _console.Write(table);
    }
}

public class PlayerSettings : ConnectionSettings
{
    // The access service by default: players and their sessions are its.
    protected override string DefaultService => "access";

    [CommandArgument(0, "<WHO>")]
    [Description("The player: their id, their exact name (any case), their generated username, their Steam id, or the IP address they are connected from (online players only).")]
    public string Who { get; set; } = "";
}

public sealed class PlayerBanSettings : PlayerSettings
{
    [CommandOption("--reason <REASON>")]
    [Description("Why, kept in the record (of the ban, or of the lift).")]
    public string Reason { get; set; } = "";
}

public sealed class RenameSettings : PlayerSettings
{
    [CommandArgument(1, "<NAME>")]
    [Description("The new name (at most 24 characters; must not be taken, in any case).")]
    public string Name { get; set; } = "";
}

public sealed class PlayerBannerSettings : PlayerSettings
{
    [CommandArgument(1, "<MESSAGE>")]
    [Description("The banner's text (its lower line).")]
    public string Message { get; set; } = "";

    [CommandOption("--title <TITLE>")]
    [Description("The banner's upper line. Default: OpenVersus.")]
    public string Title { get; set; } = "OpenVersus";

    [CommandOption("--timeout <SECONDS>")]
    [Description("How long the banner shows, in seconds (1 to 300). Default: 8.")]
    public int Timeout { get; set; } = 8;
}

internal static class PlayerRender
{
    public static void Show(IAnsiConsole console, PlayerView p)
    {
        var grid = new Grid().AddColumn().AddColumn();
        grid.AddRow("[grey]Name[/]", Markup.Escape(p.Name));
        grid.AddRow("[grey]Id[/]", Markup.Escape(p.Id));
        grid.AddRow("[grey]Generated name[/]", Markup.Escape(p.HydraUsername ?? "-"));
        grid.AddRow("[grey]Steam id[/]", Markup.Escape(p.SteamId is { Length: > 0 } s ? s : "-"));
        grid.AddRow("[grey]Public id[/]", Markup.Escape(p.PublicId ?? "-"));
        grid.AddRow("[grey]Connected[/]", p.Online ? $"[green]yes[/] ({Markup.Escape(p.Status ?? "?")})" : "no");
        if (p.Runtime is { Length: > 0 } runtime)
        {
            grid.AddRow("[grey]Runtime[/]", $"{Markup.Escape(runtime)}{(p.VirtualMachine ? " [yellow](virtual machine)[/]" : "")}");
        }

        foreach (var device in p.DeviceIds ?? [])
        {
            string shared = device.Holders > 1 ? $" [yellow]shared by {device.Holders} accounts[/]" : "";
            string past = device.Current ? "" : " [grey](past)[/]";
            grid.AddRow($"[grey]Device {Markup.Escape(device.Kind)}[/]", $"{Markup.Escape(device.Id)}{past}{shared}");
        }

        if (p.RecentQuits > 0 || p.QuitLockoutUntil is not null || p.QuitsTotal > 0)
        {
            string lockout = p.QuitLockoutUntil is { } until ? $" [red]matchmaking refused until {Markup.Escape(until.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"))}[/]" : "";
            grid.AddRow("[grey]Walk-outs[/]", $"{p.RecentQuits} in the window, {p.QuitsTotal} ever, {p.QuitTimeouts} lockout(s){lockout}");
        }

        foreach (var change in (p.NameHistory ?? []).TakeLast(10))
        {
            grid.AddRow("[grey]Name change[/]", $"{Markup.Escape(change.At.ToLocalTime().ToString("yyyy-MM-dd HH:mm"))} \"{Markup.Escape(change.From)}\" to \"{Markup.Escape(change.To)}\" ({Markup.Escape(change.Source)}{(change.Ip.Length > 0 ? $", {Markup.Escape(change.Ip)}" : "")})");
        }

        if (p.Steam is { } steam)
        {
            string state = steam.State switch
            {
                "ok" => "[green]ok[/]",
                "refused" => "[red]refused[/]",
                "pending" => "[yellow]pending[/]",
                _ => $"[grey]{Markup.Escape(steam.State)}[/]",
            };
            long ms = steam.VerdictAtMs ?? steam.OpenedAtMs ?? 0;
            string at = ms > 0 ? $" at {DateTimeOffset.FromUnixTimeMilliseconds(ms).ToLocalTime():yyyy-MM-dd HH:mm:ss}" : "";
            grid.AddRow("[grey]Steam session[/]", $"{state}{Markup.Escape(steam.Response.Length > 0 ? $" ({steam.Response})" : "")}{Markup.Escape(at)}");
            if (steam.OwnerSteamId.Length > 0 && steam.OwnerSteamId != p.SteamId)
            {
                grid.AddRow("[grey]Steam licence owner[/]", Markup.Escape(steam.OwnerSteamId));
            }
        }

        if (p.Connection is { } connection)
        {
            grid.AddRow("[grey]Gateway node[/]", Markup.Escape(connection.Node ?? "-"));
            grid.AddRow("[grey]Through edge[/]", Edge(connection.Edge));
            string since = connection.SinceMs is { } ms ? $" since {DateTimeOffset.FromUnixTimeMilliseconds(ms).ToLocalTime():yyyy-MM-dd HH:mm:ss}" : "";
            grid.AddRow("[grey]Connection[/]", $"[grey]{Markup.Escape(connection.Id)}[/]{Markup.Escape(since)}");
        }

        console.Write(grid);
    }

    // The edge a connection comes through: its instance; "" connected directly; null not recorded (an older node).
    public static string Edge(string? edge) => edge switch
    {
        null => "[grey]?[/]",
        "" => "[grey]none (direct)[/]",
        _ => Markup.Escape(edge),
    };
}

public sealed class PlayerShowCommand : AsyncCommand<PlayerSettings>
{
    private readonly IAnsiConsole _console;

    public PlayerShowCommand(IAnsiConsole console)
    {
        _console = console;
    }

    protected override async Task<int> ExecuteAsync(CommandContext context, PlayerSettings settings, CancellationToken cancellation)
    {
        using var client = ControlClient.For(settings);
        return OvsCtl.Report(_console, settings, await client.PlayerAsync(settings.Who), p => PlayerRender.Show(_console, p));
    }
}

public sealed class PlayerDisconnectCommand : AsyncCommand<PlayerSettings>
{
    private readonly IAnsiConsole _console;

    public PlayerDisconnectCommand(IAnsiConsole console)
    {
        _console = console;
    }

    protected override async Task<int> ExecuteAsync(CommandContext context, PlayerSettings settings, CancellationToken cancellation)
    {
        using var client = ControlClient.For(settings);
        // Markup only in the format string: what is interpolated is escaped, markup included.
        return OvsCtl.Report(_console, settings, await client.DisconnectAsync(settings.Who), d =>
        {
            if (d.WasOnline)
            {
                _console.MarkupLineInterpolated($"Disconnect sent for [bold]{d.Name}[/] ({d.Id}) to {d.Websockets} websocket service(s); they were online.");
            }
            else
            {
                _console.MarkupLineInterpolated($"Disconnect sent for [bold]{d.Name}[/] ({d.Id}) to {d.Websockets} websocket service(s); [yellow]they were not online[/].");
            }
        });
    }
}

public sealed class PlayerBannerCommand : AsyncCommand<PlayerBannerSettings>
{
    private readonly IAnsiConsole _console;

    public PlayerBannerCommand(IAnsiConsole console)
    {
        _console = console;
    }

    protected override async Task<int> ExecuteAsync(CommandContext context, PlayerBannerSettings settings, CancellationToken cancellation)
    {
        using var client = ControlClient.For(settings);
        // Markup only in the format string: what is interpolated is escaped, markup included.
        return OvsCtl.Report(_console, settings, await client.BannerAsync(settings.Who, settings.Title, settings.Message, settings.Timeout), b =>
        {
            if (b.WasOnline)
            {
                _console.MarkupLineInterpolated($"Banner queued for [bold]{b.Name}[/] ({b.Id}), shown for {b.TimeoutSeconds} s; they are online.");
            }
            else
            {
                _console.MarkupLineInterpolated($"Banner queued for [bold]{b.Name}[/] ({b.Id}), shown for {b.TimeoutSeconds} s; [yellow]they are not online[/]: it expires in 60 s unless they connect.");
            }
        });
    }
}

public sealed class PlayerBanCommand : AsyncCommand<PlayerBanSettings>
{
    private readonly IAnsiConsole _console;

    public PlayerBanCommand(IAnsiConsole console)
    {
        _console = console;
    }

    protected override async Task<int> ExecuteAsync(CommandContext context, PlayerBanSettings settings, CancellationToken cancellation)
    {
        using var client = ControlClient.For(settings);
        // Markup only in the format string: what is interpolated is escaped, markup included.
        return OvsCtl.Report(_console, settings, await client.BanAsync(settings.Who, settings.Reason), b =>
        {
            _console.MarkupLineInterpolated($"[red]Banned[/] [bold]{b.Name}[/] ({b.Id}), ban {b.BanId}:");
            foreach (string identifier in b.Identifiers)
            {
                _console.MarkupLineInterpolated($"  {identifier}");
            }

            _console.MarkupLineInterpolated($"Online: {b.WasOnline}; disconnected: {b.Disconnected}.");
        });
    }
}

public sealed class BansLiftSettings : ConnectionSettings
{
    protected override string DefaultService => "access";

    [CommandArgument(0, "<KIND|WHO|BANID>")]
    [Description("The value's kind (ip, cidr, steam, epic, hardware, install, device, id); with --all, the player (anything `player show` takes, or a player id); alone, a person ban's id (as `bans show` lists it): that one ban is lifted.")]
    public string Target { get; set; } = "";

    [CommandArgument(1, "[VALUE]")]
    [Description("The value, as in its ban file (without --all).")]
    public string? Value { get; set; }

    [CommandOption("--all")]
    [Description("Every value that is one of the player's identifiers (IP blocks excepted: they cover others).")]
    public bool All { get; set; }

    [CommandOption("--reason <REASON>")]
    [Description("Why, kept in the record of the lift.")]
    public string Reason { get; set; } = "";

    public override ValidationResult Validate() =>
        base.Validate() is { Successful: false } connection ? connection
        : All && Value is not null ? ValidationResult.Error("give a kind and a value, a ban id, or --all and a player (not both)")
        : !All && Value is null && !IsBanId(Target) ? ValidationResult.Error("give a kind and a value, a ban id, or --all and a player")
        : ValidationResult.Success();

    /// <summary>A person ban's id: a Guid in its dashed form (32 bare hex digits are an Epic or install id).</summary>
    internal static bool IsBanId(string text) => Guid.TryParseExact(text.Trim(), "D", out _);
}

public sealed class BansLiftCommand : AsyncCommand<BansLiftSettings>
{
    private readonly IAnsiConsole _console;

    public BansLiftCommand(IAnsiConsole console)
    {
        _console = console;
    }

    protected override async Task<int> ExecuteAsync(CommandContext context, BansLiftSettings settings, CancellationToken cancellation)
    {
        using var client = ControlClient.For(settings);
        if (!settings.All && settings.Value is null)
        {
            return OvsCtl.Report(_console, settings, await client.LiftBanIdAsync(settings.Target.Trim(), settings.Reason), u => PlayerUnbanCommand.ShowLift(_console, u));
        }

        var reply = settings.All ? await client.LiftBansOfAsync(settings.Target, settings.Reason) : await client.LiftBanAsync(settings.Target, settings.Value!, settings.Reason);
        // Markup only in the format string: what is interpolated is escaped, markup included.
        return OvsCtl.Report(_console, settings, reply, l =>
        {
            _console.MarkupLineInterpolated($"{l.Lifted.Count} value(s) lifted.");
            foreach (string value in l.Lifted)
            {
                _console.MarkupLineInterpolated($"  lifted {value}");
            }

            foreach (string value in l.NoLongerBanned)
            {
                _console.MarkupLineInterpolated($"  [green]no longer banned[/] {value}");
            }

            foreach (string value in l.StillBanned)
            {
                _console.MarkupLineInterpolated($"  [red]still banned[/] {value}");
            }

            foreach (string value in l.NotFound)
            {
                _console.MarkupLineInterpolated($"  [yellow]no active entry[/] {value}");
            }
        });
    }
}

public sealed class PlayerUnbanCommand : AsyncCommand<PlayerBanSettings>
{
    private readonly IAnsiConsole _console;

    public PlayerUnbanCommand(IAnsiConsole console)
    {
        _console = console;
    }

    protected override async Task<int> ExecuteAsync(CommandContext context, PlayerBanSettings settings, CancellationToken cancellation)
    {
        using var client = ControlClient.For(settings);
        // Markup only in the format string: what is interpolated is escaped, markup included.
        return OvsCtl.Report(_console, settings, await client.UnbanAsync(settings.Who, settings.Reason), u => ShowLift(_console, u));
    }

    /// <summary>A lift of ban records: what was lifted, what is no longer banned, and what still is and why.</summary>
    internal static void ShowLift(IAnsiConsole console, UnbanView u)
    {
        // Markup only in the format string: what is interpolated is escaped, markup included.
        console.MarkupLineInterpolated($"[bold]{u.Name}[/] ({u.Id}): {u.LiftedBans.Count} ban record(s) lifted.");
        foreach (string identifier in u.NoLongerBanned)
        {
            console.MarkupLineInterpolated($"  [green]no longer banned[/] {identifier}");
        }

        foreach (string identifier in u.StillBanned)
        {
            console.MarkupLineInterpolated($"  [red]still banned[/] {identifier}");
        }

        if (u.StillBanned.Any(s => s.Contains("ovsctl bans lift", StringComparison.Ordinal)))
        {
            console.MarkupLineInterpolated($"Their ban file entries: one at a time as shown, or all at once with [bold]ovsctl bans lift --all {u.Id}[/].");
        }
    }
}

public sealed class PlayerRenameCommand : AsyncCommand<RenameSettings>
{
    private readonly IAnsiConsole _console;

    public PlayerRenameCommand(IAnsiConsole console)
    {
        _console = console;
    }

    protected override async Task<int> ExecuteAsync(CommandContext context, RenameSettings settings, CancellationToken cancellation)
    {
        using var client = ControlClient.For(settings);
        return OvsCtl.Report(_console, settings, await client.RenameAsync(settings.Who, settings.Name), p => PlayerRender.Show(_console, p));
    }
}

/// <summary>ovsctl ranked floor-reset: the match flow service by default (it rates the sets; any service with Mongo will do).</summary>
public sealed class RankedFloorResetSettings : ConnectionSettings
{
    protected override string DefaultService => "matchflow";

    [CommandOption("--apply")]
    [Description("Write the reset. Without it, a dry run: the counts of what would change, nothing written.")]
    public bool Apply { get; set; }

    [CommandOption("--min-sets <SETS>")]
    [Description("A character (or mode rating) with fewer sets than this goes to the default rating instead of its tier's floor: a couple of provisional sets are noise, and one lost set would otherwise send a 976 to Silver. Default 10.")]
    [DefaultValue(10)]
    public int MinSets { get; set; } = 10;

    public override ValidationResult Validate() =>
        base.Validate() is { Successful: false } connection ? connection
        : MinSets is < 0 or > RankedFloorReset.MaxMinSets ? ValidationResult.Error($"--min-sets must be 0 to {RankedFloorReset.MaxMinSets}")
        : ValidationResult.Success();
}

public sealed class RankedFloorResetCommand : AsyncCommand<RankedFloorResetSettings>
{
    private readonly IAnsiConsole _console;

    public RankedFloorResetCommand(IAnsiConsole console)
    {
        _console = console;
    }

    protected override async Task<int> ExecuteAsync(CommandContext context, RankedFloorResetSettings settings, CancellationToken cancellation)
    {
        using var client = ControlClient.For(settings);
        // Markup only in the format string: what is interpolated is escaped, markup included.
        return OvsCtl.Report(_console, settings, await client.RankedFloorResetAsync(settings.Apply, settings.MinSets), r =>
        {
            if (r.Applied)
            {
                _console.MarkupLineInterpolated($"[red]Reset applied[/]: {r.PlayersChanged} of {r.Players} players changed (min sets {r.MinSets}, default {r.DefaultElo:0}).");
            }
            else
            {
                _console.MarkupLineInterpolated($"[yellow]Dry run[/]: {r.PlayersChanged} of {r.Players} players would change (min sets {r.MinSets}, default {r.DefaultElo:0}); add --apply to write it.");
            }

            var table = new Table().Border(TableBorder.Rounded).AddColumn("Mode").AddColumn("Character ratings to their floor").AddColumn("To the default").AddColumn("Unchanged")
                .AddColumn("Mode ratings floored").AddColumn("Mode ratings to the default");
            foreach (var m in r.Modes)
            {
                table.AddRow(Markup.Escape(m.Mode), Markup.Escape(m.Floored.Count == 0 ? "-" : string.Join(", ", m.Floored.Select(f => $"{f.Value} to {f.Key}"))),
                    m.ToDefault.ToString(), m.Unchanged.ToString(), m.ModeFloored.ToString(), m.ModeToDefault.ToString());
            }

            _console.Write(table);
        });
    }
}

/// <summary>ovsctl asset retire: the match flow service by default (any service with Mongo and Redis will do).</summary>
public sealed class AssetRetireSettings : ConnectionSettings
{
    protected override string DefaultService => "matchflow";

    [CommandArgument(0, "<ASSET>")]
    [Description("The slug of the asset that left the game (any kind but a fighter).")]
    public string Asset { get; set; } = "";

    [CommandOption("--replace-with <ITEM>")]
    [Description("The item whoever was paid it holds instead (any kind). Its catalog row must be there before --apply. Without it, their entry is just removed.")]
    public string? ReplaceWith { get; set; }

    [CommandOption("--equip <ASSET>")]
    [Description("What whoever has it equipped holds instead: an enabled asset of the same kind (and the same fighter, for a fighter's skins and taunts). Needed for --apply only when someone has it equipped.")]
    public string? Equip { get; set; }

    [CommandOption("--apply")]
    [Description("Write it. Without it, a dry run: the counts of what would change, nothing written.")]
    public bool Apply { get; set; }

    [CommandOption("--search")]
    [Description("Afterwards, search every collection for the asset's name and list where it is still named (read only). Reads the whole database through the service: minutes on a real one.")]
    public bool Search { get; set; }
}

public sealed class AssetRetireCommand : AsyncCommand<AssetRetireSettings>
{
    private readonly IAnsiConsole _console;

    public AssetRetireCommand(IAnsiConsole console)
    {
        _console = console;
    }

    protected override async Task<int> ExecuteAsync(CommandContext context, AssetRetireSettings settings, CancellationToken cancellation)
    {
        using var client = ControlClient.For(settings);
        // Markup only in the format string: what is interpolated is escaped, markup included.
        return OvsCtl.Report(_console, settings, await client.RetireAssetAsync(settings.Asset, settings.ReplaceWith, settings.Equip, settings.Apply, settings.Search), r =>
        {
            string kind = r.AssetType ?? "no longer in the catalog";
            if (r.Applied)
            {
                _console.MarkupLineInterpolated($"[red]Retired[/] {r.Asset} ({kind}):");
            }
            else
            {
                _console.MarkupLineInterpolated($"[yellow]Dry run[/] for {r.Asset} ({kind}); add --apply to write it:");
            }

            string does = r.Applied ? "now" : "would";
            string instead = r.Equip ?? "(no --equip named)";
            var table = new Table().Border(TableBorder.Rounded).AddColumn("What").AddColumn("Count");
            table.AddRow(Markup.Escape(r.ReplaceWith is null ? $"Owners who {does} lose their entry" : $"Owners who {does} hold {r.ReplaceWith} instead"), r.Owners.ToString());
            foreach (var equipped in r.Equipped)
            {
                table.AddRow(Markup.Escape($"Players with it equipped in {equipped.Collection} who {does} hold {instead}"), equipped.Documents.ToString());
            }

            if (r.Equipped.Count == 0)
            {
                table.AddRow("Players with it equipped", "0");
            }

            table.AddRow(Markup.Escape($"Players whose live session or cache {(r.Applied ? "held" : "holds")} it"), r.SessionsChanged.ToString());
            table.AddRow(Markup.Escape(r.Applied ? "Catalog rows removed" : "Catalog rows to remove"), r.AssetRowsRemoved.ToString());
            _console.Write(table);
            if (!r.Applied && r.Equip is null && (r.Equipped.Count > 0 || r.SessionsChanged > 0))
            {
                _console.MarkupLineInterpolated($"[red]Someone has it equipped[/]: --apply needs --equip (what they hold instead).");
            }

            if (r.ReplaceWith is not null && !r.ReplacementInCatalog)
            {
                _console.MarkupLineInterpolated($"[red]{r.ReplaceWith} is not an enabled asset in the catalog[/]: sync its row before --apply.");
            }
            else if (r.ReplaceWith is not null && !r.ReplacementPaidOnly)
            {
                _console.MarkupLineInterpolated($"[yellow]Note[/]: this service gives {r.ReplaceWith} to every player (it is not on its paid-only list). If it is meant to be a reward, this service runs an older build.");
            }

            if (!r.Searched)
            {
                _console.MarkupLineInterpolated($"Not searched for other mentions of {r.Asset}; --search reads every collection for them (slow).");
            }
            else if (r.StillNamedIn.Count == 0)
            {
                _console.MarkupLineInterpolated($"No document names {r.Asset}{(r.Applied ? " any more" : "")}.");
            }
            else
            {
                _console.MarkupLineInterpolated($"{(r.Applied ? "Still named in" : "Named in")}: {string.Join(", ", r.StillNamedIn.Select(n => $"{n.Collection} ({n.Documents})"))}");
            }

            if (r.NotSearched.Count > 0)
            {
                _console.MarkupLineInterpolated($"Not searched: {string.Join(", ", r.NotSearched)}");
            }
        });
    }
}

/// <summary>ovsctl steam status: the Steam identity service by default (the sessions are its).</summary>
public sealed class SteamCommandSettings : ConnectionSettings
{
    protected override string DefaultService => "steam";
}

public sealed class SteamStatusCommand : AsyncCommand<SteamCommandSettings>
{
    private readonly IAnsiConsole _console;

    public SteamStatusCommand(IAnsiConsole console)
    {
        _console = console;
    }

    protected override async Task<int> ExecuteAsync(CommandContext context, SteamCommandSettings settings, CancellationToken cancellation)
    {
        using var client = ControlClient.For(settings);
        return OvsCtl.Report(_console, settings, await client.SteamStatusAsync(), status =>
        {
            var grid = new Grid().AddColumn().AddColumn();
            grid.AddRow("[grey]Steam:Enabled[/]", status.Enabled ? "[green]on[/]" : "[yellow]off: nothing is asked of Steam[/]");
            string since = status.ConnectedSinceMs is { } ms ? $" since {DateTimeOffset.FromUnixTimeMilliseconds(ms).ToLocalTime():yyyy-MM-dd HH:mm:ss}" : "";
            grid.AddRow("[grey]Connected to Steam[/]", status.Connected ? $"[green]yes[/]{Markup.Escape(since)}" : "[red]no[/]");
            grid.AddRow("[grey]Instance[/]", Markup.Escape(status.Instance));
            grid.AddRow("[grey]Open requests queued[/]", status.Queued < 0 ? "[grey]?[/]" : status.Queued.ToString());
            grid.AddRow("[grey]Held sessions[/]", status.Sessions.Count == 0 ? "none" : Markup.Escape(string.Join(", ", status.Sessions.OrderBy(s => s.Key).Select(s => $"{s.Value} {s.Key}"))));
            grid.AddRow("[grey]Verdicts since start[/]", Markup.Escape(string.Join(", ", status.Verdicts.OrderBy(v => v.Key).Select(v => $"{v.Value} {v.Key}"))));
            if (status.LastError is { Length: > 0 } error)
            {
                grid.AddRow("[grey]Last error[/]", $"[red]{Markup.Escape(error)}[/]");
            }

            grid.AddRow("[grey]Via[/]", Markup.Escape(client.Where));
            _console.Write(grid);
            if (status.Held.Count == 0)
            {
                return;
            }

            var table = new Table().Border(TableBorder.Rounded).AddColumn("Steam id").AddColumn("Player").AddColumn("State").AddColumn("Response").AddColumn("Owner").AddColumn("Opened");
            foreach (var held in status.Held)
            {
                table.AddRow(Markup.Escape(held.SteamId), Markup.Escape(held.PlayerId.Length > 0 ? held.PlayerId : "-"), Markup.Escape(held.State), Markup.Escape(held.Response),
                    Markup.Escape(held.OwnerSteamId.Length > 0 && held.OwnerSteamId != held.SteamId ? held.OwnerSteamId : "-"),
                    DateTimeOffset.FromUnixTimeMilliseconds(held.OpenedAtMs).ToLocalTime().ToString("HH:mm:ss"));
            }

            _console.Write(table);
        });
    }
}
