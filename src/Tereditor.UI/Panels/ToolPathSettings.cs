using Avalonia.Controls;

using Tereditor.Host.Abstractions;

namespace Tereditor.UI.Panels;

// Settings › Host › Tool PATH, on every client: the desktop app, Android and the browser show the PATH of the host they use.
public sealed partial class SettingsView
{
    /// <summary>
    /// Settings › Host › Tool PATH: the PATH the host runs tools with and where it came from, a button that asks the login shell again
    /// and the folders the user adds. All of it is host state, so a remote host shows its own.
    /// </summary>
    private void ToolPathSettings(Control page)
    {
        var source = PageControl<TextBlock>(page, "HostToolsSource");
        var path = PageControl<TextBox>(page, "HostToolsPath");
        var refresh = PageControl<Button>(page, "HostToolsRefresh");
        var extra = PageControl<TextBox>(page, "HostToolsExtra");
        var save = PageControl<Button>(page, "HostToolsSave");
        var hint = PageControl<TextBlock>(page, "HostToolsHint");
        var shown = state.Current.Settings.ExtraPath;
        extra.Text = shown;
        void Show()
        {
            var supported = state.Supports(HostProtocol.ToolPath);
            refresh.IsEnabled = save.IsEnabled = extra.IsEnabled = supported;
            var tools = state.Current.ToolPath;
            path.IsVisible = tools is not null;
            path.Text = tools is null ? "" : string.Join('\n', tools.Path.Split(state.Current.Platform == Tereditor.Plugins.Api.HostPlatform.Windows ? ';' : ':', StringSplitOptions.RemoveEmptyEntries));
            source.Text = !supported ? "This host is too old to show its tool PATH. Update it to see and change it here." : ToolPathSource(tools);
            // A folder list the user is typing stays; one another client saved replaces an unchanged box.
            if (state.Current.Settings.ExtraPath != shown && extra.Text == shown) extra.Text = state.Current.Settings.ExtraPath;
            shown = state.Current.Settings.ExtraPath;
        }
        refreshers.Add(Show);
        Show();
        refresh.Click += (_, _) => Share(HostStateChange.RefreshToolPath());
        save.Click += (_, _) =>
        {
            var folders = (extra.Text ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var windows = state.Current.Platform == Tereditor.Plugins.Api.HostPlatform.Windows;
            if (folders.FirstOrDefault(folder => !FullFolderPath(folder, windows)) is { } wrong)
            {
                hint.Text = $"“{wrong}” is not a full folder path.";
                return;
            }
            hint.Text = folders.Length == 0 ? "No extra folders." : "Saved.";
            Share(HostStateChange.Setting("extra-path", string.Join('\n', folders)));
        };
    }

    /// <summary>Where the host's tool PATH came from, in a sentence or two.</summary>
    internal static string ToolPathSource(HostToolPath? tools)
    {
        if (tools is null) return "The host has not reported its tool PATH yet.";
        var shell = Path.GetFileName(tools.Shell);
        var origin = tools.Source switch
        {
            "shell" => $"From your login shell ({shell}), then your extra folders and the usual tool folders.",
            "cache" => $"From your login shell ({shell}) when the app last started.",
            "registry" => "From the Windows system and user PATH, then your extra folders and the usual tool folders.",
            _ => "From the app’s own start and the usual tool folders.",
        };
        return tools.Problem.Length == 0 ? origin : origin + " " + tools.Problem;
    }

    private static bool FullFolderPath(string folder, bool windows) => !folder.Any(char.IsControl) && (windows
        ? folder.Length >= 3 && char.IsAsciiLetter(folder[0]) && folder[1] == ':' && folder[2] is '\\' or '/' || folder.StartsWith(@"\\", StringComparison.Ordinal)
        : folder.StartsWith('/'));
}