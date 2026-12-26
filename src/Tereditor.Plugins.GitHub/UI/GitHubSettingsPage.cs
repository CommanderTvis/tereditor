using Avalonia.Controls;
using Avalonia.Media;

using Tereditor.Plugins.Api.UI;

namespace Tereditor.Plugins.GitHub.UI;

/// <summary>
/// Settings › GitHub (W4): the accounts of the <c>gh</c> command-line tool with Sign in, Sign in again and Sign out…
/// (<see cref="ForgeAccounts"/>), then the cache switch. gh keeps the logins and tokens.
/// </summary>
internal sealed class GitHubSettingsPage : StackPanel
{
    public GitHubSettingsPage(IPluginUIContext context)
    {
        Spacing = 8;
        var description = new TextBlock { Text = "tereditor works with GitHub through the GitHub command-line tool gh. gh keeps the logins and tokens, and tereditor stores none. Signing in here changes neither your Git settings nor your SSH keys.", TextWrapping = TextWrapping.Wrap };
        description.Classes.Add("settings-description");
        var row = new Border { Child = new ForgeAccounts(context, GitHubUI.Definition) };
        row.Classes.Add("settings-row");
        Children.Add(description);
        Children.Add(row);
        Children.Add(ForgeUI.CacheSettings(context, GitHubUI.Definition));
    }
}
