using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Acp.UI;

/// <summary>
/// "Signs in with" in an agent's settings: the sources the host found, in the order the agent checks them, with the reason in a tooltip,
/// and a button that runs the agent's own terminal login in a terminal tab. The host does the detection; nothing here touches a process or a file.
/// </summary>
internal sealed class AcpSignInSection : StackPanel
{
    private readonly IPluginUIContext context;
    private readonly string agentId;
    private readonly double size;
    private readonly Action? signedIn;
    private int generation;

    /// <param name="size">The text size: 12 on the settings page, 13 on the Account tab.</param>
    /// <param name="signedIn">Called on the UI thread after a sign-in that a button here started.</param>
    internal AcpSignInSection(IPluginUIContext context, string agentId, double size = 12, Action? signedIn = null)
    {
        this.signedIn = signedIn;
        this.size = size;
        this.context = context;
        this.agentId = agentId;
        Name = "AcpSignIn_" + agentId;
        Spacing = 4;
        Refresh();
    }

    /// <summary>Asks the host again, for example after the user signed in in the terminal.</summary>
    internal void Refresh()
    {
        var mine = ++generation;
        Children.Clear();
        Children.Add(Line("Signs in with: checking…", muted: true));
        _ = LoadAsync(mine);
    }

    private async Task LoadAsync(int mine)
    {
        AcpSignInInfo info;
        try { info = await Task.Run(() => context.RequestAsync(AcpContract.SignIn, new AcpSignInParams(agentId)).AsTask()); }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            await Dispatcher.UIThread.InvokeAsync(() => { if (mine == generation) Show(null, error.Message); });
            return;
        }
        await Dispatcher.UIThread.InvokeAsync(() => { if (mine == generation) Show(info, null); });
    }

    private TextBlock Line(string text, bool muted = false) =>
        new() { Text = text, FontSize = size, TextWrapping = Avalonia.Media.TextWrapping.Wrap, Foreground = muted ? Ui.Muted : Ui.TextBrush };

    private void Show(AcpSignInInfo? info, string? failure)
    {
        Children.Clear();
        var heading = Line("Signs in with", muted: true);
        heading.Name = "AcpSignInHeading";
        Children.Add(heading);
        if (info is null)
        {
            Children.Add(Line("Could not check: " + failure));
            return;
        }
        ToolTip.SetTip(heading, info.Why);
        var index = 0;
        foreach (var line in info.Lines)
        {
            var row = Line((info.Lines.Count > 1 ? "• " : "") + line.Display());
            row.Name = "AcpSignInLine_" + index++;
            ToolTip.SetTip(row, info.Why);
            Children.Add(row);
        }
        if (info.Plan.Length > 0)
        {
            var plan = Line("Plan: " + info.Plan + ". The agent said so in its last chat.");
            plan.Name = "AcpSignInPlan";
            Children.Add(plan);
        }
        // Wraps: a narrow side pane does not hold the agent's sign-in buttons on one line.
        var actions = new WrapPanel { ItemSpacing = 8, LineSpacing = 4 };
        if (info.Terminal is { } terminal)
        {
            var run = Ui.Button(terminal.Label is { Length: > 0 } label ? "Run in terminal: " + label : "Run in terminal", () => _ = RunAsync(terminal.CommandLine!));
            run.Name = "AcpSignInRun";
            ToolTip.SetTip(run, "Opens a terminal and runs: " + terminal.CommandLine);
            actions.Children.Add(run);
        }
        foreach (var method in info.Authenticable)
        {
            var id = method.Id;
            var button = Ui.Button(method.Name, () => _ = AuthenticateAsync(id));
            button.Name = "AcpSignInAuthenticate_" + id;
            ToolTip.SetTip(button, method.Description is { Length: > 0 } description ? description : "Asks the agent to sign you in. It finishes in its own tool, for example your browser.");
            actions.Children.Add(button);
        }
        var again = Ui.Button("Check again", Refresh);
        again.Name = "AcpSignInAgain";
        actions.Children.Add(again);
        Children.Add(actions);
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