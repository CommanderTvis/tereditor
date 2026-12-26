using Avalonia.Controls;
using Avalonia.Layout;

using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Forge.UI;

/// <summary>
/// The button under a problem text that a sign-in helps with: Sign in (the right server's form), Allow access… (one more permission) or the
/// tool's install page. The forge's host half says which, off the UI thread; for any other problem nothing shows. When the logins change it
/// hides and asks its screen to load again.
/// </summary>
public sealed class ForgeFixButton : StackPanel
{
    private readonly IPluginUIContext? context;
    private readonly ForgeSite site;
    private readonly string workspace;
    private readonly Action? again;
    private IDisposable? changes;
    private string problem = "";
    private int generation;

    /// <param name="context">The forge's UI context; without one nothing ever shows.</param>
    /// <param name="site">The forge and the remote the problem is about.</param>
    /// <param name="workspace">The workspace.</param>
    /// <param name="again">What to do when the logins changed while a problem with a button shows; null when the screen follows them itself.</param>
    public ForgeFixButton(IPluginUIContext? context, ForgeSite site, string workspace, Action? again)
    {
        this.context = context; this.site = site; this.workspace = workspace; this.again = again;
        Name = "ForgeFix";
        IsVisible = false;
        HorizontalAlignment = HorizontalAlignment.Left;
        if (context is null || site.Forge.SignIn is null) return;
        AttachedToVisualTree += (_, _) =>
        {
            changes = context.Subscribe(ForgeMethods.RemotesChanged, change =>
            {
                if (!IsVisible) return;
                // The screen that owns the problem hears of the change itself; until it does, only what helps may differ.
                if (again is null) { _ = AskAsync(); return; }
                Problem = "";
                again?.Invoke();
            });
            if (problem.Length > 0 && !IsVisible) _ = AskAsync();
        };
        DetachedFromVisualTree += (_, _) => { changes?.Dispose(); changes = null; };
    }

    /// <summary>A small button for a line that has others beside it.</summary>
    public bool Compact { get; init; }

    /// <summary>The problem text the screen shows, or an empty text.</summary>
    public string Problem
    {
        get => problem;
        set
        {
            if (problem == value) return;
            problem = value;
            generation++;
            Children.Clear(); IsVisible = false;
            if (problem.Length > 0 && changes is not null) _ = AskAsync();
        }
    }

    /// <summary>A message with its button under it.</summary>
    public static StackPanel Under(Control message, string problem, IPluginUIContext? context, ForgeSite site, string workspace, Action? again)
    {
        var button = new ForgeFixButton(context, site, workspace, again) { HorizontalAlignment = message.HorizontalAlignment == HorizontalAlignment.Center ? HorizontalAlignment.Center : HorizontalAlignment.Left, Problem = problem };
        return new StackPanel { Spacing = 8, HorizontalAlignment = message.HorizontalAlignment, VerticalAlignment = message.VerticalAlignment, Children = { message, button } };
    }

    private async Task AskAsync()
    {
        var mine = ++generation;
        var text = problem;
        ForgeFix fix;
        try { fix = await Task.Run(async () => await context!.RequestAsync(ForgeSignInMethods.Fix, new ForgeFixQuery(workspace, text) { Remote = site.Remote }).AsTask()); }
        catch (Exception error) when (error is not OutOfMemoryException) { return; }
        if (mine != generation || site.Forge.SignIn is not { } options || context is null) return;
        Children.Clear();
        switch (fix.Kind)
        {
            case ForgeFix.SignIn: Add("Sign in", "ForgeFixSignIn", new(fix.Address, fix.LoginId)); break;
            case ForgeFix.Access: Add("Allow access…", "ForgeFixAccess", new(Scope: fix.Scope)); break;
            case ForgeFix.Install: Children.Add(ForgeAccounts.Install(options)); break;
        }
        IsVisible = Children.Count > 0;
    }

    private void Add(string label, string name, ForgeSignInRequest request)
    {
        var button = Ui.Button(label, () => ForgeAccounts.Open(context!, site.Forge, request));
        button.Name = name;
        if (Compact) button.Padding = new Avalonia.Thickness(8, 0);
        else button.Classes.Add("primary");
        Children.Add(button);
    }
}
