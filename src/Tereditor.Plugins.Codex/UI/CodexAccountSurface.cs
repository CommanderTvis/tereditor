using System.Globalization;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Codex.UI;

/// <summary>With another plugin governing Codex launches, that source's account and credits instead; otherwise identity, ChatGPT usage windows and the CLI version, read through the plugin's <c>account</c> method on each show.</summary>
public static class CodexAccountSurface
{
    private static string Duration(double minutes) =>
        minutes % 1440 == 0 ? Units.Pair($"{minutes / 1440:0}", "day") : minutes % 60 == 0 ? Units.Pair($"{minutes / 60:0}", "hr") : Units.Pair($"{minutes:0}", "min");

    private static TextBlock Line(string name, string text, IBrush brush)
    {
        var line = Ui.Text(text, brush, 13);
        line.Name = name;
        line.TextWrapping = TextWrapping.Wrap;
        line.TextTrimming = TextTrimming.None;
        return line;
    }

    public static Control Create(IPluginUIContext context) => Create(context, _ => { }).View;

    /// <summary>The surface and its re-read, which keeps what is shown until the answer; <paramref name="reading"/> hears when a read starts and ends, on the UI thread.</summary>
    internal static (Control View, Action Reload) Create(IPluginUIContext context, Action<bool> reading)
    {
        var host = new ContentControl { Content = new RefreshSlot(Line("CodexAccountReading", "Reading account…", Ui.Muted)), Margin = new Thickness(8) };
        var running = false;
        // One for the surface's life: a reload draws the account again, and a sign-in that runs stays.
        AgentSignInView? signIn = null;
        Reload();
        return (host, Reload);

        void Reload()
        {
            if (running) return;
            running = true;
            reading(true);
            // Off the UI thread: the embedded host would otherwise start the read on the caller's thread.
            _ = Task.Run(Load);
        }

        async Task Load()
        {
            Func<Control>? next = null;
            try
            {
                var account = await context.RequestAsync(CodexContract.Account, new CodexNoParams());
                next = () => Account.WithProvider(account.Provider, "Codex", Render(account, signIn ??= new AgentSignInView(context, Reload)));
            }
            // A canceled read leaves what is shown.
            catch (Exception error) when (error is not OperationCanceledException)
            {
                next = () => new RefreshSlot(Line("CodexAccountError", error.Message, Ui.Danger));
            }
            finally
            {
                Dispatcher.UIThread.Post(() =>
                {
                    running = false;
                    if (next is not null) host.Content = next();
                    reading(false);
                });
            }
        }
    }

    private static Control Render(CodexAccount account, AgentSignInView signIn)
    {
        if (account.Governed is { } governed)
        {
            var group = (Panel)Account.Governed(governed.Source, governed.Identity, governed.Plan, governed.Remaining, governed.Total, governed.TopUp, governed.RefillNext, governed.Problem, "Codex");
            RefreshSlot.Claim((Panel)group.Children[0]);
            return group;
        }
        var panel = new StackPanel { Name = "CodexAccount", Spacing = 16 };
        var identity = new StackPanel { Name = "CodexAccountSection", Spacing = 4 };
        identity.Children.Add(Account.Heading("Account"));
        if (account.LoggedIn)
        {
            if (account.Email is { } email) identity.Children.Add(Account.Row("Email", email));
            identity.Children.Add(Account.Row(account.Plan is not null ? "Plan" : "Authentication", account.Plan ?? account.AuthMethod ?? "Unknown"));
        }
        else
        {
            identity.Children.Add(Line("CodexAccountSignedOut", account.RequiresOpenaiAuth ? "Not signed in." : "This provider does not require an OpenAI account.", Ui.Muted));
            if (account.RequiresOpenaiAuth)
            {
                (signIn.Parent as Panel)?.Children.Remove(signIn);
                identity.Children.Add(signIn);
            }
        }
        panel.Children.Add(identity);

        var usage = new StackPanel { Name = "CodexUsageSection", Spacing = 8 };
        usage.Children.Add(Account.Heading("Usage"));
        if (account.UsageError is { } error) usage.Children.Add(Line("CodexUsageError", error, Ui.Danger));
        else if (account.Usage.Count == 0)
            usage.Children.Add(Line("CodexUsageEmpty", account.AuthMethod == "chatgpt"
                ? "No usage limits returned by Codex."
                : "Remaining usage limits are available for ChatGPT accounts.", Ui.Muted));
        else
            foreach (var window in account.Usage)
                usage.Children.Add(Account.UsageWindow(window.Id,
                    window.WindowDurationMins is { } minutes ? $"{window.Label} ({Duration(minutes)})" : window.Label,
                    window.UsedPercent, window.ResetsAt is { } at ? DateTimeOffset.FromUnixTimeSeconds(at) : null, "Codex"));
        if (account.UsageFetchedAt is { } fetched && DateTimeOffset.TryParse(fetched, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var reading))
            usage.Children.Add(Account.Reading("Codex", reading, "CodexUsageAge"));
        panel.Children.Add(usage);
        // The reload button is at the usage, which a press reads again.
        RefreshSlot.Claim(usage);

        if (account.Version is { } version)
        {
            var cli = new StackPanel { Name = "CodexCliSection", Spacing = 4 };
            cli.Children.Add(Account.Heading("Codex CLI"));
            cli.Children.Add(Account.Row("Version", version));
            panel.Children.Add(cli);
        }
        return panel;
    }
}