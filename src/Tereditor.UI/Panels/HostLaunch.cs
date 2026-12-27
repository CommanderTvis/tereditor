namespace Tereditor.UI.Panels;

public enum HostOs { Windows, MacOs, Linux, Other }

/// <summary>One command line of the page. <paramref name="Note"/> is the line under it, when it needs one.</summary>
public sealed record LaunchOption(string Id, string Title, string Command, string? Note = null);

/// <summary>
/// What the browser's connect screen offers for starting and uninstalling a host: one line per shell, which downloads and runs
/// <c>scripts/host.sh</c> or <c>scripts/host.ps1</c>. The scripts live only in those files. There is no container command: a host pairs
/// only with a loopback peer, and a published container port reaches it from the container network's gateway. Relaxing that rule is a
/// security decision.
/// </summary>
public static class HostLaunch
{
    /// <summary>
    /// Reads the system from the browser's own words: <c>navigator.userAgentData.platform</c> or <c>navigator.platform</c>, then the
    /// user agent. Phones and tablets are <see cref="HostOs.Other"/>, since they cannot run a host.
    /// </summary>
    public static HostOs Detect(string? platform, string? userAgent)
    {
        var text = ((platform ?? "") + " " + (userAgent ?? "")).ToLowerInvariant();
        if (text.Contains("android") || text.Contains("iphone") || text.Contains("ipad") || text.Contains("cros")) return HostOs.Other;
        if (text.Contains("win")) return HostOs.Windows;
        if (text.Contains("mac")) return HostOs.MacOs;
        if (text.Contains("linux") || text.Contains("x11")) return HostOs.Linux;
        return HostOs.Other;
    }

    private const string Scripts = "https://raw.githubusercontent.com/CommanderTvis/tereditor/main/scripts/";
    private const string UnixTitle = "macOS and Linux";
    private const string WindowsTitle = "Windows (PowerShell)";

    /// <summary>The start commands, the visitor's own system first. An unknown system gets macOS and Linux first.</summary>
    public static IReadOnlyList<LaunchOption> Start(HostOs os) => Order(os,
        new("unix", UnixTitle, "curl -fsSL " + Scripts + "host.sh | bash",
            "Downloads the nightly build to ~/.tereditor/host-install and checks its SHA-256."),
        new("windows", WindowsTitle, "irm " + Scripts + "host.ps1 | iex",
            @"Downloads the nightly build to %LOCALAPPDATA%\tereditor-host and checks its SHA-256."));

    /// <summary>The commands that remove what the start commands installed, in the same order.</summary>
    public static IReadOnlyList<LaunchOption> Uninstall(HostOs os) => Order(os,
        new("unix-uninstall", UnixTitle, "curl -fsSL " + Scripts + "host.sh | bash -s -- uninstall"),
        new("windows-uninstall", WindowsTitle, "& ([scriptblock]::Create((irm " + Scripts + "host.ps1))) uninstall"));

    private static IReadOnlyList<LaunchOption> Order(HostOs os, LaunchOption unix, LaunchOption windows) =>
        os == HostOs.Windows ? [windows, unix] : [unix, windows];

    /// <summary>What to do with a start command.</summary>
    public const string PairingNotice = "Run this in your project folder, then enter the address and pairing code it prints.";

    public const string UninstallNotice = "Removes the host. Asks before it deletes settings and workspaces.";

    /// <summary>What the visitor must allow, and what to do after a refusal.</summary>
    public const string LocalNetworkNotice =
        "Chrome, Edge and Brave ask for \"Local network access\" or \"Access other apps and services on this device\". Click Allow. " +
        "If you blocked it, click the icon left of the address bar, open Site settings, set it to Allow and reload. " +
        "Safari and Firefox may not ask. If they cannot connect, turn off content blockers for this site.";
}