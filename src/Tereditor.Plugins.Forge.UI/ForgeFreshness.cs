using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;

using Tereditor.Plugins.Api;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Forge.UI;

/// <summary>
/// Wraps a tab's scroll area with a pinned line of fixed height above it, so the text never moves the content. It says
/// "Updating…" while the host refreshes a saved answer, and "Showing saved data from …" with Retry when the forge could not be reached.
/// </summary>
internal sealed class ForgeFreshness : Grid
{
    private readonly TextBlock text = Ui.Text("", Ui.Muted, 12);
    private readonly Button retryButton;
    private readonly Action refresh;
    private readonly string key;
    private readonly Button web;
    private readonly DockPanel line;
    private readonly ForgeFixButton? fix;
    private readonly ForgeSite? site;

    public ForgeFreshness(Control content, Action refresh, string key = "", ForgeSite? site = null)
    {
        web = ForgeWebLink.Create(site, "");
        this.site = site;
        this.refresh = refresh;
        this.key = key;
        Name = "ForgeFreshness";
        RowDefinitions = new("Auto,*");
        text.VerticalAlignment = VerticalAlignment.Center;
        text.TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis;
        retryButton = Ui.Button("Retry", () => { Show("Updating…", false); refresh(); });
        retryButton.IsVisible = false;
        retryButton.Padding = new Thickness(8, 0);
        line = new DockPanel { Height = 24, Margin = new Thickness(24, 8, 24, 0), LastChildFill = true };
        DockPanel.SetDock(retryButton, Dock.Right);
        web.Padding = new Thickness(8, 0); web.Margin = new Thickness(8, 0, 0, 0);
        DockPanel.SetDock(web, Dock.Right);
        line.Children.Add(web);
        line.Children.Add(retryButton);
        line.Children.Add(text);
        Children.Add(line);
        SetRow(content, 1);
        Children.Add(content);
    }

    /// <summary>The Sign in or Allow access… button beside the reason why only saved data shows.</summary>
    public ForgeFixButton? Fix
    {
        get => fix;
        init
        {
            fix = value;
            if (value is null) return;
            value.Margin = new Thickness(8, 0, 0, 0);
            DockPanel.SetDock(value, Dock.Right);
            line.Children.Insert(line.Children.Count - 1, value);
        }
    }

    /// <summary>The line for an answer. A saved answer that is being refreshed asks again at once, after the caller has drawn it.</summary>
    public void Apply(ForgeCacheNote? note)
    {
        if (fix is not null) fix.Problem = note is { Refreshing: false } ? note.Reason ?? "" : "";
        if (note is null) Show("", false);
        else if (note.Refreshing)
        {
            Show("Updating…", false);
            Dispatcher.UIThread.Post(refresh, DispatcherPriority.Background);
        }
        else Show($"Showing saved data from {Ago(note.FetchedAt)}. {note.Reason}".TrimEnd(), true);
    }

    /// <summary>The forge's page of what this tab shows; empty, or a page the site would not open (<see cref="ForgeSite.Allows"/>), hides the Open in browser button.</summary>
    public string Url
    {
        get => (string)(web.Tag ?? "");
        set
        {
            var page = site is null || site.Allows(value) ? value : "";
            ForgeWebLink.Set(web, page);
            ForgeWebLink.Remember(key, page);
        }
    }

    internal string Line => text.Text ?? "";

    private void Show(string message, bool retry)
    {
        text.Text = message;
        retryButton.IsVisible = retry;
    }

    private static string Ago(string iso) => DateTimeOffset.TryParse(iso, out var time) ? Ui.RelativeTime(time, DateTimeOffset.UtcNow) : "an earlier visit";
}