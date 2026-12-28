using Tereditor.Plugins.Api.UI;

namespace Tereditor.Plugins.ClaudeCode.UI;

/// <summary>
/// The host CLI's own Chrome default, as the launcher and Settings last heard it (off until the host answers). The lookup runs off the
/// UI thread and only its result is applied here.
/// </summary>
internal static class ClaudeChromeSource
{
    public static bool ByDefault { get; private set; }

    public static async Task<bool> RefreshAsync(IPluginUIContext context)
    {
        try { ByDefault = (await Task.Run(async () => await context.RequestAsync(ClaudeCodeContract.ChromeDefault, new NoParams()))).Enabled; }
        catch (Exception error) when (error is not OperationCanceledException) { }
        return ByDefault;
    }

    /// <summary>Whether a start without a choice of its own gets Chrome.</summary>
    public static bool Effective(ClaudeCodeSettings settings) => settings.Chrome || ByDefault;

    /// <summary>What Settings says will happen.</summary>
    public static string Note(bool setting, bool byDefault) =>
        (setting ? "New sessions and chats start with Claude in Chrome."
            : byDefault ? "New sessions and chats still start with Claude in Chrome, because Claude Code's own default is on. You can change that with /chrome in a terminal."
            : "New sessions and chats start without Claude in Chrome.")
        + " An open chat keeps what it started with: close it and open it again to apply a change.";
}