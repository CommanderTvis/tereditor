using System.Globalization;

using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

using Tereditor.Host.Abstractions;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.UI.Panels;

/// <summary>
/// The Running section of the Code Intelligence tool window: the running language servers of the pane's workspace, with their state, memory and
/// idle time, each with a Stop. Servers of other workspaces are left out of the list, the count and the memory total; the host's own
/// listing and totals stay host-wide. Collapsible; it starts collapsed when more than a handful of servers run.
/// </summary>
internal sealed class LanguageRunningView : UserControl
{
    private const int ExpandedRows = 5;
    private readonly IProjectServices host;
    private readonly Button header = new() { Classes = { "link" }, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly StackPanel body = new() { Spacing = 2, Name = "RunningServers" };
    private readonly TextBlock message = new() { FontSize = 12, Foreground = Ui.Muted, TextWrapping = TextWrapping.Wrap };
    private CancellationTokenSource? lifetime;
    private bool? open;
    private string summary = "Reading running servers…";
    private int count;
    private bool failed;
    private bool suppressed;
    private string workspace;
    // The last host-wide listing, so a retarget filters it for the new workspace without waiting for the next poll.
    private LanguageResult? listed;

    /// <summary>Hides the list while language services are off, whatever the last poll found.</summary>
    internal bool Suppressed { get => suppressed; set { if (suppressed == value) return; suppressed = value; Render(); } }

    internal LanguageRunningView(IProjectServices host, string workspace)
    {
        this.host = host; this.workspace = workspace;
        AutomationProperties.SetName(body, "Running language servers");
        header.Click += (_, _) => { open = !IsOpen; Render(); };
        Content = new StackPanel { Spacing = 4, Children = { header, body, message } };
        Render();
        AutomationProperties.SetName(this, "Running servers");
        AttachedToVisualTree += (_, _) => { lifetime = new(); _ = PollAsync(lifetime.Token); };
        DetachedFromVisualTree += (_, _) => { lifetime?.Cancel(); lifetime?.Dispose(); lifetime = null; };
    }

    /// <summary>The pane's current workspace, the only one whose servers show.</summary>
    internal string Workspace
    {
        get => workspace;
        set
        {
            if (workspace == value) return;
            workspace = value; message.Text = "";
            if (listed is not null) Show(listed);
        }
    }

    private bool IsOpen => open ?? count <= ExpandedRows;

    private static string Mib(long bytes) => (bytes / (1024 * 1024)).ToString("N0", CultureInfo.InvariantCulture) + Units.NoBreak + "MiB";

    private async Task PollAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                if ((Parent as Avalonia.Visual)?.IsEffectivelyVisible ?? true) await ReadAsync(token);
                await Task.Delay(TimeSpan.FromSeconds(5), token);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception error) { summary = "unavailable: " + error.Message; count = 0; failed = true; listed = null; body.Children.Clear(); Render(); return; }
        }
    }

    private async Task ReadAsync(CancellationToken token)
    {
        var result = await Task.Run(async () => await host.LanguageAsync(new(Workspace, Operation: "running"), token), token);
        if (token.IsCancellationRequested) return;
        Show(result);
    }

    private void Render()
    {
        header.Content = (IsOpen ? "▾ " : "▸ ") + "Running servers · " + summary;
        body.IsVisible = IsOpen;
        // Nothing runs, nothing shows: no empty band under the server list.
        IsVisible = !suppressed && (count > 0 || failed);
    }

    internal void Show(LanguageResult result)
    {
        listed = result;
        // The host stores roots without a trailing separator; its paths are not resolved here, since the host may be remote.
        var root = Path.TrimEndingDirectorySeparator(Workspace);
        var servers = result.Servers.Where(server => server.Workspace == root).OrderByDescending(server => server.MemoryBytes).ToArray();
        count = servers.Length; failed = false;
        summary = $"{count} · {Mib(servers.Sum(server => server.MemoryBytes))}";
        body.Children.Clear();
        foreach (var server in servers) body.Children.Add(Row(server));
        Render();
    }

    private Control Row(LanguageServerState server)
    {
        var row = new Grid { RowDefinitions = new("Auto,Auto"), ColumnDefinitions = new("*,Auto,Auto"), ColumnSpacing = 8 };
        Ui.Place(row, new TextBlock { Text = LanguageServerNameConverter.Display(server.Id), TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center }, 0, 0);
        Ui.Place(row, new TextBlock { Text = server.MemoryBytes > 0 ? Mib(server.MemoryBytes) : "—", VerticalAlignment = VerticalAlignment.Center, Foreground = Ui.Muted }, 0, 1);
        var id = server.Id; var root = server.Workspace;
        var stop = new Button { Content = "Stop" };
        AutomationProperties.SetName(stop, $"Stop {id} in {root}");
        stop.Click += (_, _) => _ = StopAsync(root, id);
        Ui.Place(row, stop, 0, 2);
        var idle = server.IdleSeconds < 60 ? "used just now" : $"idle {Units.Pair(server.IdleSeconds / 60, "min")}";
        var detail = new TextBlock { Text = $"{server.Detail} · {idle}", FontSize = 12, Foreground = Ui.Muted, TextWrapping = TextWrapping.Wrap, MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis };
        ToolTip.SetTip(detail, server.Detail);
        Grid.SetRow(detail, 1); Grid.SetColumnSpan(detail, 2);
        row.Children.Add(detail);
        return row;
    }

    private async Task StopAsync(string root, string id)
    {
        var token = lifetime?.Token ?? CancellationToken.None;
        try
        {
            var result = await Task.Run(async () => await host.LanguageAsync(new(root, Operation: "release", Server: id), token), token);
            message.Text = result.Detail;
            await ReadAsync(token);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { message.Text = error.Message; }
    }
}