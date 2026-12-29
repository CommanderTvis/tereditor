using System.Collections.Concurrent;

using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;

using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Forge.UI;

/// <summary>
/// The one "Open in browser" button every Forge document shows. It opens the forge's page of the same thing through
/// <see cref="ForgeSite.Open"/> (system browser, off the UI thread, only pages <see cref="ForgeSite.Allows"/> accepts). The address is in <c>Tag</c>.
/// </summary>
public static class ForgeWebLink
{
    internal const string ButtonName = "ForgeOpenInBrowser";

    public static Button Create(ForgeSite? site, string url)
    {
        Button? self = null;
        var button = self = Ui.Button("Open in browser", () => site?.Open((string)(self!.Tag ?? "")), ForgeIcons.ExternalLink);
        button.Name = ButtonName;
        if (site is not null) ToolTip.SetTip(button, "Open this page on " + site.WebHost);
        AutomationProperties.SetName(button, "Open in browser");
        Set(button, url);
        return button;
    }

    // The address each open Forge document shows, so its tab menu offers the same Open in browser without reaching into the control.
    private static readonly ConcurrentDictionary<string, string> known = new();

    internal static string Key(string workspace, string id) => workspace + "\n" + id;

    /// <summary>The key of a document of one forge's scheme.</summary>
    public static string Key(ForgeSite site, string workspace, string id) => site.Forge.Scheme + "\n" + Key(workspace, site.DocumentId(id));

    public static void Remember(string key, string url)
    {
        if (key.Length == 0) return;
        if (url.Length == 0) known.TryRemove(key, out _);
        else known[key] = url;
    }

    /// <summary>The address a document of a scheme shows now, empty when unknown.</summary>
    public static string Known(string scheme, string workspace, string documentId) => known.GetValueOrDefault(scheme + "\n" + Key(workspace, documentId), "");

    /// <summary>Drops a closed document's address.</summary>
    public static void Forget(string scheme, string workspace, string documentId) => known.TryRemove(scheme + "\n" + Key(workspace, documentId), out _);

    internal static void Set(Button button, string url)
    {
        button.Tag = url;
        button.IsVisible = url.Length > 0;
    }

    /// <summary>The repository's address from an answer: its own, or the first address of the site in its rows or summary cut to owner and name.</summary>
    internal static string RepoUrl(ForgeSite site, ForgeView view)
    {
        if (view.RepoUrl.Length > 0) return view.RepoUrl;
        var url = view.Rows.Select(r => r.Url).Concat([view.Summary]).FirstOrDefault(site.Allows) ?? "";
        var parts = url.Split('/');
        return parts.Length > 4 ? string.Join('/', parts[..5]) : "";
    }
}