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
    // Codex's own limits have the names every agent gives them; another limit keeps its own name with its length.
    private static string Label(CodexUsageWindow window) => window switch
    {
        { WindowDurationMins: 300 } when window.Id.StartsWith("codex:", StringComparison.Ordinal) => "Session (5 hr)",
        { WindowDurationMins: 10080 } when window.Id.StartsWith("codex:", StringComparison.Ordinal) => "Weekly (7 day)",
        { WindowDurationMins: { } minutes } => $"{window.Label} ({Duration(minutes)})",
        _ => window.Label
    };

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
        long asked = 0;
        // One for the surface's life: a reload draws the account again, and a sign-in that runs stays.
        AgentSignInView? signIn = null;
        Reload();
        // Codex answers from the server it already runs, so a read is cheap: on show, and while shown as often as Claude Code's.
        new AccountUsageWatch(host, () => ReloadAfter(TimeSpan.FromMinutes(1)), () => ReloadAfter(TimeSpan.FromMinutes(15))).Start();
        return (host, Reload);

        void ReloadAfter(TimeSpan age)
        {
            if (Environment.TickCount64 - asked >= age.TotalMilliseconds) Reload();
        }

        void Reload()
        {
            if (running) return;
            running = true;
            asked = Environment.TickCount64;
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
                next = () => new RefreshSlot(Line("CodexAccountError", "Could not read the account: " + error.Message, Ui.Danger));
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

        var usage = new AccountUsage(new("Codex")
        {
            Limits = [.. account.Usage.Select(window => new AccountUsageLimit(window.Id, Label(window), window.UsedPercent) { ResetsAt = window.ResetsAt is { } at ? DateTimeOffset.FromUnixTimeSeconds(at) : null })],
            ReadAt = DateTimeOffset.TryParse(account.UsageFetchedAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var fetched) ? fetched : null,
            Error = account.UsageError,
            Empty = account.UsageError is not null ? null : account.AuthMethod == "chatgpt" ? "No usage limits returned by Codex." : "Remaining usage limits are available for ChatGPT accounts."
        }, "Codex")
        { Name = "CodexUsageSection" };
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