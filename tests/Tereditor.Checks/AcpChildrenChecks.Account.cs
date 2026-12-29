using Avalonia;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Tereditor.Plugins.Acp;
using Tereditor.Plugins.Acp.UI;
using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.Antigravity;
using Tereditor.Plugins.Antigravity.Host;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.ClaudeCode;
using Tereditor.Plugins.ClaudeCode.UI;

namespace Tereditor.Checks;

/// <summary>An ACP agent's Account section beside Claude Code's: signed in, signed out and nothing found, each with a picture.</summary>
internal static partial class AcpChildrenChecks
{
    private static void AccountLayout(Window window, string directory)
    {
        var requests = new List<string>();
        AcpChildAnswer Answer(bool signedIn)
        {
            var (home, _, folder) = Tree(Path.Combine(directory, signedIn ? "in" : "out"));
            var token = Path.Combine(home, ".gemini", "antigravity-cli", "antigravity-oauth-token");
            if (signedIn)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(token)!);
                File.WriteAllText(token, "x");
                File.SetLastWriteTime(token, new DateTime(2026, 12, 28, 13, 49, 0));
            }
            return AntigravityHost.Answer(new AcpChildAsk("q", AntigravityManifest.Id, Agy.Id, "/w", folder, new Dictionary<string, string>()), home);
        }
        var methods = new AcpSignInMethod[] { new("google", "Log in with Google", null) { Authenticate = true }, new("enterprise", "Log in with Gemini Enterprise", null) { Authenticate = true } };
        AcpAgentPane Antigravity(bool signedIn) => Pane(UiContext(requests, new Dictionary<string, Func<object>>
        {
            [AcpContract.Child.Name] = () => new AcpChildInfo("Google Antigravity", Answer(signedIn)),
            // As the host answers when it finds nothing of its own: only what the agent offers, which is no sign-in.
            [AcpContract.SignIn.Name] = () => new AcpSignInInfo(Agy.Id, [new("agent", "The agent offers this sign-in: Log in with Google")], "Why.", methods)
        }), Listed(), Agy.Id, AgentPaneTab.Account);

        void Picture(string name)
        {
            Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            using var frame = Avalonia.Headless.HeadlessWindowExtensions.CaptureRenderedFrame(window);
            var path = CheckRoot.Artifact("acp-children", $"account-{name}.png");
            frame?.Save(path, Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
            Console.WriteLine("RENDER " + path);
        }
        static List<Control> Visible(Control root) => [.. root.GetVisualDescendants().OfType<Control>().Where(control => control.IsEffectivelyVisible)];
        static List<string> Words(Control root) => [.. Visible(root).OfType<TextBlock>().Select(text => text.Text ?? "")];
        static List<string> Rows(Control root) => [.. Visible(root).Where(control => control.Name == "AcpChildValue").Select(control => (string)control.Tag!)];
        Point At(Control control) => control.TranslatePoint(default, window)!.Value;
        (Point Heading, Point Sentence, Point Button, string Label) SignedOut(Control root, string sentence)
        {
            var parts = Visible(root);
            var heading = parts.OfType<TextBlock>().First(text => text.Text == "ACCOUNT");
            var line = parts.OfType<TextBlock>().First(text => text.Text == sentence);
            var button = parts.OfType<Button>().First(item => item.Classes.Contains("primary"));
            return (At(heading), At(line), At(button), Avalonia.Automation.AutomationProperties.GetName(button) ?? button.Content as string ?? "");
        }
        void Show(Control pane, Func<bool> ready)
        {
            window.Content = pane;
            E2E.E2eWorkspace.Until(() => { window.UpdateLayout(); return ready(); });
            E2E.E2eWorkspace.Settle(50);
        }

        var context = new AgentContextChecks.Fixture();
        context.Answers[typeof(ClaudeAccount)] = new ClaudeAccount(true, []) { Email = "someone@example.com", Subscription = "Max", ProviderInternal = true };
        var claude = new ClaudeAccountSurface(context.Context()) { Spacing = 16, Margin = new Thickness(8) };
        claude.Read(refresh: false);
        Show(claude, () => Words(claude).Contains("someone@example.com"));
        Picture("claude-signed-in");
        var claudeHeading = At(Visible(claude).OfType<TextBlock>().First(text => text.Text == "ACCOUNT"));

        var signed = Antigravity(true);
        Show(signed, () => Rows(signed).Count > 0);
        Require(Rows(signed).SequenceEqual(["Google login", "Provider"]), "Signed in: how, then the provider, and nothing that is absent: " + string.Join(", ", Rows(signed)));
        Require(Words(signed).Contains("Signed in on 2026-12-28") && !Words(signed).Any(word => word.Contains("sign-in found", StringComparison.Ordinal) || word.Contains("Not signed in", StringComparison.Ordinal) || word.Contains("Signs in with", StringComparison.Ordinal) || word.Contains("antigravity-oauth-token", StringComparison.Ordinal)),
            "Signed in: the date is in the row, nothing says otherwise, and no path is a line: " + string.Join(" | ", Words(signed)));
        Require(!Visible(signed).OfType<Button>().Any(button => button.Classes.Contains("primary") || button.Name?.StartsWith("AcpSignInAuthenticate_", StringComparison.Ordinal) == true), "Signed in: no sign-in button shows.");
        var row = Visible(signed).First(control => control.Name == "AcpChildValue");
        Require(ToolTip.GetTip(row) is string tip && tip.Contains("antigravity-oauth-token", StringComparison.Ordinal) && tip.Contains("13:49", StringComparison.Ordinal), "The path and the time are the row's tooltip.");
        var headingAt = At(Visible(signed).OfType<TextBlock>().First(text => text.Text == "ACCOUNT"));
        Require(headingAt == claudeHeading, $"The Account heading sits where Claude Code's does: {headingAt} and {claudeHeading}");
        Require(Visible(signed).OfType<RefreshButton>().Count() == 1, "One refresh button, and no Check again button.");
        Picture("signed-in");
        var others = Visible(signed).OfType<Expander>().Single(expander => expander.Name == "AcpSignInOthers");
        others.IsExpanded = true;
        E2E.E2eWorkspace.Until(() => Rows(signed).Contains("GEMINI_API_KEY"));
        Require(Rows(signed).Contains("Gemini Enterprise login") && Visible(signed).OfType<Button>().Count(button => button.Name?.StartsWith("AcpSignInAuthenticate_", StringComparison.Ordinal) == true) == 2,
            "Unfolded: what is absent and the agent's sign-ins.");
        Picture("signed-in-unfolded");

        // Shown again, the sign-in is checked again, and what was unfolded stays.
        int Asked() { lock (requests) return requests.Count(name => name == AcpContract.SignIn.Name); }
        var before = Asked();
        signed.IsVisible = false;
        E2E.E2eWorkspace.Settle(50);
        signed.IsVisible = true;
        E2E.E2eWorkspace.Until(() => Asked() == before + 1);
        E2E.E2eWorkspace.Settle(50);
        Require(Rows(signed).Contains("GEMINI_API_KEY"), "A check again keeps the folded part open.");

        context.Answers[typeof(ClaudeAccount)] = new ClaudeAccount(false, []) { ProviderInternal = true };
        var claudeOut = new ClaudeAccountSurface(context.Context()) { Spacing = 16, Margin = new Thickness(8) };
        claudeOut.Read(refresh: false);
        Show(claudeOut, () => Words(claudeOut).Contains("Not signed in."));
        Picture("claude-signed-out");
        var like = SignedOut(claudeOut, "Not signed in.");

        var signedOut = Antigravity(false);
        Show(signedOut, () => Words(signedOut).Contains("Not signed in."));
        var ours = SignedOut(signedOut, "Not signed in.");
        Require(ours == like, $"Signed out looks like Claude Code: {ours} and {like}");
        Require(Rows(signedOut).SequenceEqual(["Provider"]), "Signed out: absent logins and variables are folded: " + string.Join(", ", Rows(signedOut)));
        Picture("signed-out");

        var none = Pane(UiContext(requests, new Dictionary<string, Func<object>>
        {
            [AcpContract.SignIn.Name] = () => new AcpSignInInfo("plain", [new("none", "Nothing found.")], "Why.", [])
        }), Listed(), "plain", AgentPaneTab.Account);
        Show(none, () => Words(none).Contains("No sign-in found."));
        Require(!Visible(none).OfType<Expander>().Any() && !Visible(none).OfType<Button>().Any(button => button.Classes.Contains("primary")), "Nothing found and nothing offered: one sentence only.");
        Picture("nothing-found");

        var found = Pane(UiContext(requests, new Dictionary<string, Func<object>>
        {
            [AcpContract.SignIn.Name] = () => new AcpSignInInfo("plain", [new("gh", "GitHub CLI account octocat") { Method = "GitHub CLI", State = "octocat", CheckedFirst = true }], "Why.", [])
        }), Listed(), "plain", AgentPaneTab.Account);
        Show(found, () => Words(found).Contains("octocat"));
        Require(Words(found).Contains("GitHub CLI") && !Words(found).Contains("No sign-in found."), "What the host finds is an account row.");
        Picture("host-found");
        window.Content = null;
        Console.WriteLine("PASS ACP account: signed in, signed out and nothing found look like Claude Code's Account tab");
    }
}