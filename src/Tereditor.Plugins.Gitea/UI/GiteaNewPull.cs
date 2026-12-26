using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Gitea.UI;

/// <summary>
/// The New pull request form, laid out as Gitea's compare page: "merge into" the base branch, "pull from" the head branch (this checkout's branch
/// first when the server has it), then the title and description and Create pull request. It loads the branches off the UI thread when shown;
/// nothing is sent until Create is clicked, and a sent request locks the form until Gitea answers.
/// </summary>
internal sealed class GiteaNewPull : Border
{
    private readonly IPluginUIContext context;
    private readonly ForgeSite site;
    private readonly string workspace;
    private readonly ComboBox baseBranch = new() { Name = "GiteaPullBase", MinWidth = 180 };
    private readonly ComboBox headBranch = new() { Name = "GiteaPullHead", MinWidth = 180 };
    private readonly TextBox title = new() { Name = "GiteaPullTitle", PlaceholderText = "Title" };
    private readonly TextBox body = new() { Name = "GiteaPullBody", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 160, PlaceholderText = "Leave a description" };
    private readonly TextBlock problem = new() { Name = "GiteaPullProblem", Foreground = Ui.Danger, TextWrapping = TextWrapping.Wrap, IsVisible = false };
    private readonly ForgeFixButton fix;
    private readonly Button create;
    private bool sending, loaded;

    public GiteaNewPull(IPluginUIContext context, ForgeSite site, string workspace)
    {
        this.context = context; this.site = site; this.workspace = workspace;
        Name = "GiteaNewPullForm";
        var root = new StackPanel { Spacing = 12, Margin = new Thickness(24, 16), MaxWidth = 1012 };
        var heading = Ui.Text("Compare changes", Ui.TextBrush, 22); heading.FontWeight = FontWeight.SemiBold;
        root.Children.Add(heading);
        root.Children.Add(Ui.Text("Compare two branches and make a pull request for the changes.", Ui.Muted, 13));
        var branches = new WrapPanel { Orientation = Orientation.Horizontal };
        branches.Children.Add(Label("merge into:")); branches.Children.Add(baseBranch);
        branches.Children.Add(Label("  ←  pull from:")); branches.Children.Add(headBranch);
        root.Children.Add(branches);
        root.Children.Add(title);
        root.Children.Add(body);
        root.Children.Add(problem);
        fix = new(context, site, workspace, () => { problem.IsVisible = false; if (baseBranch.ItemsSource is null) _ = LoadAsync(); });
        root.Children.Add(fix);
        create = Ui.Button("Create pull request", () => _ = CreateAsync());
        create.Name = "GiteaPullCreate"; create.HorizontalAlignment = HorizontalAlignment.Left;
        create.Background = ForgeColors.Open; create.Foreground = Brushes.White; create.BorderBrush = ForgeColors.Open;
        root.Children.Add(create);
        Child = new ScrollViewer { Content = root };
        title.TextChanged += (_, _) => Enable();
        AttachedToVisualTree += (_, _) => { if (!loaded) { loaded = true; _ = LoadAsync(); } };
        Enable();
    }

    private static TextBlock Label(string text)
    {
        var label = Ui.Text(text, Ui.Muted, 13);
        label.VerticalAlignment = VerticalAlignment.Center; label.Margin = new Thickness(0, 0, 8, 0);
        return label;
    }

    private void Enable() => create.IsEnabled = !sending && (title.Text ?? "").Trim().Length > 0 && baseBranch.SelectedItem is string && headBranch.SelectedItem is string;

    private async Task LoadAsync()
    {
        GiteaBranches answer;
        try { answer = await Task.Run(async () => await context.RequestAsync(GiteaContract.Branches, new GiteaBranchesParams(workspace) { Remote = site.Remote }).AsTask()); }
        catch (Exception error) when (error is not OperationCanceledException) { answer = new([], "", "", error.Message); }
        if (answer.Problem is { } why) { problem.Text = why; problem.IsVisible = true; fix.Problem = why; return; }
        baseBranch.ItemsSource = answer.Names; headBranch.ItemsSource = answer.Names;
        baseBranch.SelectedItem = answer.Names.Contains(answer.Default) ? answer.Default : answer.Names.FirstOrDefault();
        headBranch.SelectedItem = answer.Names.Contains(answer.Current) && answer.Current != answer.Default ? answer.Current : answer.Names.FirstOrDefault(n => n != answer.Default);
        if ((title.Text ?? "").Length == 0 && headBranch.SelectedItem is string head) title.Text = head;
        baseBranch.SelectionChanged += (_, _) => Enable();
        headBranch.SelectionChanged += (_, _) => Enable();
        Enable();
    }

    private async Task CreateAsync()
    {
        if (sending || baseBranch.SelectedItem is not string target || headBranch.SelectedItem is not string source) return;
        sending = true; Enable();
        problem.IsVisible = false; fix.Problem = "";
        create.Content = "Creating the pull request…";
        var request = new GiteaCreatePullParams(workspace, target, source, title.Text ?? "", body.Text ?? "") { Remote = site.Remote };
        GiteaCreatePullResult result;
        try { result = await Task.Run(async () => await context.RequestAsync(GiteaContract.CreatePull, request).AsTask()); }
        catch (Exception error) when (error is not OperationCanceledException) { result = new(false, "Gitea could not be asked. The pull request may exist. Check the list before you try again. " + error.Message); }
        sending = false; create.Content = "Create pull request"; Enable();
        if (!result.Ok) { problem.Text = result.Problem; problem.IsVisible = true; fix.Problem = result.Problem ?? ""; return; }
        title.Text = ""; body.Text = "";
        try { await context.OpenDocumentAsync(workspace, GiteaContract.Scheme, site.DocumentId("change:" + result.Number), ForgeUI.Title(site, "PR #" + result.Number)); }
        catch (Exception error) when (error is not OperationCanceledException) { context.Notify(PluginNotificationKind.Error, "Couldn't open Gitea", error.Message); }
    }
}