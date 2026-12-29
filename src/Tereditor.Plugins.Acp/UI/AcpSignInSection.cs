using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

using Tereditor.Plugins.Agent.UI;

using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Acp.UI;

/// <summary>
/// How an ACP agent is signed in, under an "Account" heading, laid out as Claude Code's Account tab: the ways the user is signed in as account
/// rows, else one sentence and the sign-in action; then the plain facts (the model provider first); then, folded, the other ways to sign in.
/// What is there comes from the host's detection and from the agent's child plugin; nothing here touches a process or a file.
/// </summary>
internal sealed class AcpSignInSection : StackPanel
{
    private readonly IPluginUIContext context;
    private readonly string agentId;
    private readonly Action? signedIn;
    private readonly bool detect;
    private int generation;
    private AcpSignInInfo? info;
    private string? failure;
    private IReadOnlyList<AcpChildValue> facts = [];
    private bool awaitingFacts;
    private string factsProblem = "";
    private Expander? others;

    /// <param name="detect">False for terminal sessions, which have no connection to sign in on: only the child's facts show.</param>
    /// <param name="child">Whether a child plugin serves the agent, so its facts come with <see cref="Facts"/>.</param>
    /// <param name="signedIn">Called on the UI thread after a sign-in that a button here started.</param>
    internal AcpSignInSection(IPluginUIContext context, string agentId, bool detect = true, bool child = false, Action? signedIn = null)
    {
        this.signedIn = signedIn;
        this.context = context;
        this.agentId = agentId;
        this.detect = detect;
        awaitingFacts = child;
        Name = "AcpSignIn_" + agentId;
        Spacing = 4;
        Refresh();
    }

    /// <summary>Asks the host again, for example after the user signed in in the terminal. What is shown stays until the answer.</summary>
    internal void Refresh()
    {
        var mine = ++generation;
        if (info is null && failure is null) Render();
        if (detect) _ = LoadAsync(mine);
    }

    /// <summary>The agent's child answered. UI thread.</summary>
    internal void Facts(AcpChildInfo child)
    {
        awaitingFacts = false;
        facts = [.. (child.Answer?.Values ?? []).Where(value => value.Tab == "account")];
        factsProblem = child.Answer is not null ? "" : child.Error.Length > 0 ? child.Error : child.Label.Length > 0 ? "No plugin reads this agent's files." : "";
        Render();
    }

    private async Task LoadAsync(int mine)
    {
        AcpSignInInfo? next = null;
        string? problem = null;
        try { next = await Task.Run(() => context.RequestAsync(AcpContract.SignIn, new AcpSignInParams(agentId)).AsTask()); }
        catch (Exception error) when (error is not OperationCanceledException) { problem = "Could not read the account: " + error.Message; }
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (mine != generation) return;
            info = next;
            failure = problem;
            Render();
        });
    }

    private static TextBlock Line(string text, string name, IBrush? color = null)
    {
        var line = Ui.Note(text, color ?? Ui.Muted, 13);
        line.Name = name;
        return line;
    }

    private void Render()
    {
        var open = others?.IsExpanded == true;
        others = null;
        Children.Clear();
        if (failure is not null) Children.Add(Line(failure, "AcpSignInError", Ui.Danger));
        else if (awaitingFacts || detect && info is null)
        {
            Children.Add(Line("Reading account…", "AcpSignInReading"));
            return;
        }
        var why = info?.Why;
        var rows = facts.Where(value => value.SignIn == AcpSignInState.SignedIn).Select(Fact).ToList();
        var lines = (info?.Lines ?? []).Where(line => line.Method.Length > 0 && facts.All(value => value.Label != line.Method)).ToList();
        var index = 0;
        foreach (var line in lines.Where(line => !line.Maybe)) rows.Add(Source(line, index++, why));
        var signed = rows.Count > 0;
        Children.AddRange(rows);
        if (info?.Plan is { Length: > 0 } plan)
        {
            var row = Agent.UI.Account.Row("Plan", plan);
            row.Name = "AcpSignInPlan";
            ToolTip.SetTip(row, "The agent said so in its last chat.");
            Children.Add(row);
        }
        var actions = Actions();
        if (!signed)
        {
            var absent = facts.Any(value => value.SignIn == AcpSignInState.Absent);
            // Claim no missing sign-in when something could not be read.
            if (failure is null && factsProblem.Length == 0 && facts.All(value => value.SignIn != AcpSignInState.Unknown) && (detect || absent))
            {
                var none = Line(absent ? "Not signed in." : "No sign-in found.", "AcpSignInNone");
                ToolTip.SetTip(none, "The agent asks when it needs you to sign in." + (why is { Length: > 0 } ? " " + why : ""));
                Children.Add(none);
            }
            if (actions.Count > 0)
            {
                var start = new StackPanel { Spacing = 8 };
                start.Children.Add(Primary(actions[0]));
                start.Children.AddRange(actions.Skip(1).Select(Link));
                Children.Add(start);
            }
        }
        if (factsProblem.Length > 0) Children.Add(Line(factsProblem, "AcpChildError"));
        Children.AddRange(facts.Where(value => value.SignIn is AcpSignInState.None or AcpSignInState.Unknown).Select(Fact));
        var folded = facts.Where(value => value.SignIn == AcpSignInState.Absent).Select(Fact).ToList();
        foreach (var line in lines.Where(line => line.Maybe)) folded.Add(Source(line, index++, why));
        // Signed in already: the agent's sign-ins are one of the other ways.
        if (signed) folded.AddRange(actions.Select(Link));
        if (folded.Count == 0) return;
        var content = new StackPanel { Spacing = 4 };
        content.Children.AddRange(folded);
        others = new Expander { Name = "AcpSignInOthers", Header = Ui.Note("Other ways to sign in", Ui.Muted, 13), Content = content, IsExpanded = open, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch };
        Children.Add(others);
    }

    // A child's fact: the file it comes from and its note are the row's tooltip.
    private static Control Fact(AcpChildValue value)
    {
        var row = Agent.UI.Account.Row(value.Label, value.Value);
        row.Name = AcpTab.Prefix + "Value";
        row.Tag = value.Label;
        Tip(row, value.Value, value.Note, ScopedSetting.AbbreviateHomePath(value.Path));
        return row;
    }

    private static Control Source(AcpSignInLine line, int index, string? why)
    {
        var row = Agent.UI.Account.Row(line.Method, line.State);
        row.Name = "AcpSignInLine_" + index;
        Tip(row, line.Display(), why);
        return row;
    }

    // One tooltip for the whole row, the value's own included, so a trimmed value can still be read.
    private static void Tip(Control row, params string?[] parts)
    {
        var text = string.Join('\n', parts.Where(part => part is { Length: > 0 }));
        ToolTip.SetTip(row, text);
        foreach (var child in ((Panel)row).Children) ToolTip.SetTip(child, null);
    }

    /// <summary>The ways to sign in that the agent offered: the ones it runs itself, then its terminal login.</summary>
    private List<(string Name, string Label, string Tip, Action Run)> Actions()
    {
        var actions = new List<(string, string, string, Action)>();
        foreach (var method in info?.Authenticable ?? [])
        {
            var id = method.Id;
            actions.Add(("AcpSignInAuthenticate_" + id, method.Name, method.Description is { Length: > 0 } description ? description : "Asks the agent to sign you in. It finishes in its own tool, for example your browser.",
                () => _ = AuthenticateAsync(id)));
        }
        if (info?.Terminal is { } terminal)
            actions.Add(("AcpSignInRun", terminal.Label is { Length: > 0 } label ? "Run in terminal: " + label : "Run in terminal", "Opens a terminal and runs: " + terminal.CommandLine,
                () => _ = RunAsync(terminal.CommandLine!)));
        return actions;
    }

    // Claude Code's sign-in: one primary "Sign in" button, the other kinds of account as links under it.
    private static Control Primary((string Name, string Label, string Tip, Action Run) action)
    {
        var button = Ui.Button("Sign in", action.Run);
        button.Name = action.Name;
        button.Classes.Add("primary");
        button.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left;
        ToolTip.SetTip(button, action.Label + ". " + action.Tip);
        return button;
    }

    private static Control Link((string Name, string Label, string Tip, Action Run) action)
    {
        var link = Ui.WebLink(action.Label, action.Run);
        link.Name = action.Name;
        ToolTip.SetTip(link, action.Tip);
        return link;
    }

    /// <summary>The section on the agent's settings page: the same heading, rows and refresh button as on its Account tab.</summary>
    internal static Control OnSettings(IPluginUIContext context, string agentId, bool child)
    {
        var workspace = child ? context.Host().ActiveWorkspaceId : null;
        // Without a workspace the child cannot be asked: only the sign-in actions show, and nothing is claimed.
        var section = new AcpSignInSection(context, agentId, child: child);
        var heading = Agent.UI.Account.Section("Account", section);
        RefreshSlot.Claim(heading);
        var refresh = new RefreshButton { Name = "AcpSignInAgain", Tip = "Refresh account" };
        var host = new RefreshHost(heading);
        host.Take(refresh);
        void ReadChild()
        {
            if (!child) return;
            if (workspace is null) { section.Facts(new("", null, "Open a workspace to read the account.")); return; }
            _ = Task.Run(async () =>
            {
                AcpChildInfo info;
                try { info = await context.RequestAsync(AcpContract.Child, new AcpChildParams(workspace, agentId)) ?? new("", null, "ACP sent nothing."); }
                catch (Exception error) when (error is not OperationCanceledException) { info = new("", null, "Could not read it: " + error.Message); }
                Dispatcher.UIThread.Post(() => section.Facts(info));
            });
        }
        refresh.Click += (_, _) => { section.Refresh(); ReadChild(); };
        ReadChild();
        return host;
    }

    private async Task AuthenticateAsync(string methodId)
    {
        context.Notify(PluginNotificationKind.Info, "Signing in", "Finish the sign-in in the agent's own tool, for example your browser.");
        var problem = await AuthenticateAsync(context, new AcpAuthenticateParams(agentId, methodId).Encode());
        if (problem is not null) context.Notify(PluginNotificationKind.Error, "Couldn't sign in", problem);
        else context.Notify(PluginNotificationKind.Info, "Signed in", "Chats with this agent that were waiting for it continue now.");
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            Refresh();
            if (problem is null) signedIn?.Invoke();
        });
    }

    /// <summary>The handler of a chat's sign-in card buttons (<see cref="AcpChatSignIn"/>): null when the host took it, else what went wrong.</summary>
    internal static Task<string?> ChatRequestAsync(IPluginUIContext context, string request) => AcpChatSignIn.Decode(request) is { Kind: AcpChatSignIn.McpKind } mcp ? McpAsync(context, mcp) : ChatRequestAsync(
        async sign => await Task.Run(() => context.RequestAsync(AcpContract.ChatSignIn, sign).AsTask()),
        async (workspace, command) => await context.OpenTerminalAsync(workspace, new TerminalOpenOptions { Command = command }),
        async watch => await Task.Run(() => context.RequestAsync(AcpContract.WatchSignIn, watch).AsTask()),
        request);

    // Sign in… on the card of a chat that an MCP server refused: the host continues the chat when the browser comes back.
    private static async Task<string?> McpAsync(IPluginUIContext context, AcpChatSignIn sign)
    {
        if (!AcpMcpSignInFlow.Here(context)) return AcpMcpSignInFlow.ElsewhereNote;
        try
        {
            // A server that no longer asks for a sign-in: the chat only has to start again.
            if (!await AcpMcpSignInFlow.StartAsync(context, sign.Value))
                await Task.Run(() => context.RequestAsync(AcpContract.ChatSignIn, new AcpChatSignInParams(sign.WorkspaceId, sign.ChatId, "")).AsTask());
            return null;
        }
        catch (Exception error) when (error is not OperationCanceledException) { return error.Message; }
    }

    /// <summary>
    /// A sign-in button of the chat's card. The agent's own sign-in and Try again go to the host, which answers at once and lets the chat
    /// report the rest; a terminal login opens a terminal tab the host watches, so the chat continues when the command ends.
    /// </summary>
    internal static async Task<string?> ChatRequestAsync(Func<AcpChatSignInParams, Task> chatSignIn, Func<string, string, Task<string>> openTerminal, Func<AcpWatchSignInParams, Task> watch, string request)
    {
        if (AcpChatSignIn.Decode(request) is not { } sign) return "That sign-in is not known.";
        try
        {
            switch (sign.Kind)
            {
                case AcpChatSignIn.TerminalKind:
                    var terminal = await openTerminal(sign.WorkspaceId, sign.Value);
                    await watch(new AcpWatchSignInParams(sign.AgentId, sign.WorkspaceId, terminal));
                    break;
                case AcpChatSignIn.AuthenticateKind:
                    await chatSignIn(new AcpChatSignInParams(sign.WorkspaceId, sign.ChatId, sign.Value));
                    break;
                default:
                    await chatSignIn(new AcpChatSignInParams(sign.WorkspaceId, sign.ChatId, ""));
                    break;
            }
            return null;
        }
        catch (Exception error) when (error is not OperationCanceledException) { return error.Message; }
    }

    /// <summary>Asks the host to sign in with one method, apart from any chat; null when it worked, else what went wrong.</summary>
    internal static async Task<string?> AuthenticateAsync(IPluginUIContext context, string request)
    {
        if (AcpAuthenticateParams.Decode(request) is not { } sign) return "That sign-in is not known.";
        try
        {
            await Task.Run(() => context.RequestAsync(AcpContract.Authenticate, sign).AsTask());
            return null;
        }
        catch (Exception error) when (error is not OperationCanceledException) { return error.Message; }
    }

    private async Task RunAsync(string commandLine)
    {
        if (context.Host().ActiveWorkspaceId is not { } workspace)
        {
            context.Notify(PluginNotificationKind.Info, "Open a workspace first", "The sign-in runs in a terminal tab of a workspace.");
            return;
        }
        try
        {
            var terminal = await context.OpenTerminalAsync(workspace, new TerminalOpenOptions { Command = commandLine });
            // Chats of this agent that wait for a sign-in continue when the command ends.
            await Task.Run(() => context.RequestAsync(AcpContract.WatchSignIn, new AcpWatchSignInParams(agentId, workspace, terminal)).AsTask());
            // The user signs in there; the next time this page gets focus it asks the host again.
            recheck = true;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            context.Notify(PluginNotificationKind.Error, "Couldn't open the terminal", error.Message);
        }
    }

    private TopLevel? top;
    private bool recheck;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        top = TopLevel.GetTopLevel(this);
        if (top is not null) top.GotFocus += Focused;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (top is not null) top.GotFocus -= Focused;
        top = null;
        base.OnDetachedFromVisualTree(e);
    }

    // After the user used the terminal, the next time focus comes back to the window the host is asked again.
    private void Focused(object? sender, EventArgs e)
    {
        if (!recheck) return;
        recheck = false;
        Refresh();
    }
}