using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Gitea.UI;

/// <summary>
/// Settings › Gitea and Forgejo (W4): every login of the tea command-line tool with its server and whether the server accepts it now, read when
/// shown and every half minute while visible, then the cache switch. tea keeps the tokens; tereditor never reads them.
/// </summary>
internal sealed class GiteaSettingsPage : StackPanel
{
    private readonly IPluginUIContext context;
    private readonly StackPanel logins = new() { Name = "GiteaLogins", Spacing = 6 };
    private readonly DispatcherTimer poll = new() { Interval = TimeSpan.FromSeconds(30) };
    private CancellationTokenSource? lifetime;

    public GiteaSettingsPage(IPluginUIContext context)
    {
        this.context = context;
        Spacing = 8;
        var description = new TextBlock { Text = "tereditor uses the tea command-line tool on this computer. A remote shows in the Forge pane when its server has a tea login. tea keeps the tokens; tereditor never reads them.", TextWrapping = TextWrapping.Wrap };
        description.Classes.Add("settings-description");
        var how = new TextBlock { Text = "To add a server, run: tea login add --url https://your.server", TextWrapping = TextWrapping.Wrap };
        how.Classes.Add("settings-description");
        logins.Children.Add(Line("Checking…", ""));
        var row = new Border { Child = logins };
        row.Classes.Add("settings-row");
        Children.Add(description);
        Children.Add(how);
        Children.Add(row);
        Children.Add(ForgeUI.CacheSettings(context, GiteaUI.Definition));
        poll.Tick += async (_, _) => await CheckAsync();
        AttachedToVisualTree += async (_, _) =>
        {
            lifetime = new();
            poll.Start();
            await CheckAsync();
        };
        DetachedFromVisualTree += (_, _) => { poll.Stop(); lifetime?.Cancel(); };
    }

    private static Control Line(string title, string detail, string name = "")
    {
        var panel = new StackPanel { Spacing = 2, Name = name.Length > 0 ? "GiteaLogin_" + name : null };
        var head = new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap };
        head.Classes.Add("settings-label");
        panel.Children.Add(head);
        if (detail.Length > 0)
        {
            var text = new TextBlock { Text = detail, TextWrapping = TextWrapping.Wrap };
            text.Classes.Add("settings-description");
            panel.Children.Add(text);
        }
        return panel;
    }

    private async Task CheckAsync()
    {
        var token = lifetime?.Token ?? CancellationToken.None;
        GiteaLogins result;
        try { result = await Task.Run(async () => await context.RequestAsync(GiteaContract.Logins, new GiteaLoginsQuery(), token).AsTask(), token); }
        catch (OperationCanceledException) { return; }
        catch (Exception error) { result = new([], error.Message); }
        if (token.IsCancellationRequested) return;
        logins.Children.Clear();
        if (result.Problem is { } problem) { logins.Children.Add(Line("Not connected", problem)); return; }
        foreach (var login in result.Logins)
        {
            var title = login.Name + (login.Default ? " (default)" : "") + " · " + (login.SignedIn ? "Connected" : "Not connected");
            var detail = login.Url + (login.Server.Length > 0 ? " · " + login.Server : "") + "\n" + login.Detail;
            logins.Children.Add(Line(title, detail, login.Name));
        }
    }
}