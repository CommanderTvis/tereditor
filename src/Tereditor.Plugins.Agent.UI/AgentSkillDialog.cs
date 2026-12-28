using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Agent.UI;

/// <summary>
/// The dialog behind "Add a skill…" of every agent: where the skill comes from, then which skills, for which agents and where, then every file that would
/// be written, and only then the button that writes. The host does the work (<see cref="AgentSkillsContract"/>); this only asks and shows. A download
/// starts on the click, can be canceled, and is deleted when the dialog closes, however it closes.
/// </summary>
public static class AgentSkillDialog
{
    /// <summary>The menu entry's words, the same for every agent.</summary>
    public const string MenuLabel = "Add a skill…";

    /// <summary>The dialog's tag, for checks.</summary>
    public const string Tag = "AgentSkillDialog";

    /// <summary>The entry for an agent's add menu.</summary>
    /// <param name="run">Shows the dialog.</param>
    public static AgentAddItem AddItem(Action run) => new("skill", MenuLabel, run);

    /// <summary>Shows the dialog; true when a skill was written, so the caller reads its list again.</summary>
    /// <param name="context">The agent plugin's context; its host half serves <see cref="AgentSkillsContract"/>.</param>
    /// <param name="workspaceId">The workspace.</param>
    /// <param name="agentId">The plugin id of the agent whose tab this is; it starts chosen.</param>
    public static async Task<bool> ShowAsync(IPluginUIContext context, Window owner, string workspaceId, string agentId)
    {
        var flow = new Flow(context, workspaceId, agentId);
        using var progress = context.Subscribe(AgentSkillsContract.Progress, said => Dispatcher.UIThread.Post(() => flow.Progress(said)));
        await flow.Dialog.ShowDialog(owner);
        if (flow.Added.Count > 0)
            context.Notify(PluginNotificationKind.Info, flow.Added.Count == 1 ? $"Added the skill {flow.Added[0]}" : $"Added {flow.Added.Count} skills", "Start a new session to use " + (flow.Added.Count == 1 ? "it." : "them."));
        return flow.Added.Count > 0;
    }

    private enum Step { Source, Choose, Review }

    private sealed class Flow
    {
        private readonly IPluginUIContext context;
        private readonly string workspaceId;
        private readonly StackPanel fields;
        private readonly TextBlock explanation, status, problem;
        private readonly TextBox source;
        private readonly Button cancel, back, download, review, add;
        private readonly HashSet<string> chosenSkills = new(StringComparer.Ordinal), chosenAgents = new(StringComparer.Ordinal);
        private string scope = AgentSkillFolder.Project;
        private string id = "";
        private CancellationTokenSource? running;
        private Step step = Step.Source;
        private IReadOnlyList<AgentSkillFolder> folders = [];
        private AgentSkillFetched? fetched;
        private AgentSkillPlan? plan;
        private bool replace, closed;

        public DialogWindow Dialog { get; }
        public IReadOnlyList<string> Added { get; private set; } = [];

        public Flow(IPluginUIContext context, string workspaceId, string agentId)
        {
            (this.context, this.workspaceId) = (context, workspaceId);
            chosenAgents.Add(agentId);
            Dialog = DialogWindow.Create("Add a skill", 640);
            Dialog.Tag = Tag;
            explanation = Dialog.FindControl<TextBlock>("DialogExplanation")!;
            explanation.IsVisible = true;
            fields = Dialog.FindControl<StackPanel>("DialogFields")!;
            source = new TextBox { Name = "AgentSkillSource", FontSize = 13, FontFamily = Ui.CodeFont, PlaceholderText = "owner/repo" };
            AutomationProperties.SetName(source, "Where the skill comes from");
            source.TextChanged += (_, _) => Buttons();
            source.KeyDown += (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; if (download!.IsEffectivelyEnabled) Download(); } };
            status = Named(Ui.Note("", Ui.Muted, 12), "AgentSkillStatus");
            problem = Named(Ui.Note("", Ui.Danger, 12), "AgentSkillProblem");
            var actions = Dialog.FindControl<StackPanel>("DialogActions")!;
            Button Action(string name, string label, Action run, bool primary)
            {
                var button = Ui.Button(label, run);
                button.Name = name;
                if (primary) button.Classes.Add("primary");
                actions.Children.Add(button);
                return button;
            }
            cancel = Action("AgentSkillCancel", "Cancel", Cancel, false);
            back = Action("AgentSkillBack", "Back", Back, false);
            download = Action("AgentSkillDownload", "Download", Download, true);
            review = Action("AgentSkillReview", "Review files", Review, true);
            add = Action("AgentSkillAdd", "Add", Apply, true);
            Dialog.Opened += (_, _) => source.Focus();
            Dialog.Closed += (_, _) =>
            {
                closed = true;
                running?.Cancel();
                Discard();
            };
            Render();
        }

        private static T Named<T>(T control, string name) where T : Control { control.Name = name; return control; }

        // The host starts a request on the caller's thread when it is embedded.
        private Task<TResult> AskAsync<TParams, TResult>(PluginMethod<TParams, TResult> method, TParams parameters, CancellationToken token = default) =>
            Task.Run(async () => await context.RequestAsync(method, parameters, token) ?? throw new InvalidOperationException("tereditor sent no answer."), token);

        public void Progress(AgentSkillProgress said) { if (running is not null && step == Step.Source && said.Id == id) status.Text = said.Text; }

        /// <summary>One request at a time. Its answer is dropped when the user canceled or closed the dialog meanwhile.</summary>
        private async Task RunAsync(string words, Func<CancellationToken, Task> work)
        {
            if (running is not null || closed) return;
            using var mine = new CancellationTokenSource();
            running = mine;
            problem.Text = "";
            status.Text = words;
            Buttons();
            var failure = "";
            try { await work(mine.Token); }
            catch (Exception error) when (mine.IsCancellationRequested || error is OperationCanceledException) { }
            catch (Exception error) { failure = error.Message.Length > 0 ? error.Message : "The request failed."; }
            running = null;
            if (closed) return;
            status.Text = "";
            problem.Text = failure;
            Buttons();
            if (failure.Length > 0) problem.BringIntoView();
        }

        // Tells the host to stop and delete a download. Nothing waits for it.
        private void Discard()
        {
            if (id.Length == 0) return;
            var gone = id;
            id = "";
            fetched = null;
            plan = null;
            _ = Task.Run(async () =>
            {
                try { await context.RequestAsync(AgentSkillsContract.Discard, new AgentSkillDiscard(gone)); }
                catch (Exception error) when (error is not OutOfMemoryException) { } // The host deletes what is left after an hour.
            });
        }

        private void Cancel()
        {
            if (running is { } request && step == Step.Source)
            {
                request.Cancel();
                Discard();
                return;
            }
            Dialog.Close();
        }

        private void Back()
        {
            if (running is not null) return;
            if (step == Step.Choose) Discard();
            step = step == Step.Review ? Step.Choose : Step.Source;
            problem.Text = "";
            Render();
        }

        private void Download() => _ = RunAsync("Connecting…", async token =>
        {
            Discard();
            var mine = id = Guid.NewGuid().ToString("N");
            var known = await AskAsync(AgentSkillsContract.Folders, new AgentSkillQuery(workspaceId), token);
            var got = await AskAsync(AgentSkillsContract.Fetch, new AgentSkillFetch(workspaceId, mine, source.Text ?? ""), token);
            if (id != mine) return;
            (folders, fetched) = (known.Folders, got);
            chosenSkills.Clear();
            // One skill is what the user came for; of several they pick.
            if (got.Skills.Where(skill => skill.Problem.Length == 0).ToArray() is [var only]) chosenSkills.Add(only.Folder);
            chosenAgents.IntersectWith(folders.Where(folder => folder.Own).Select(folder => folder.AgentId));
            step = Step.Choose;
            Render();
        });

        private AgentSkillChoice Choice() => new(workspaceId, id, [.. chosenSkills], [.. chosenAgents], scope);

        private void Review() => _ = RunAsync("Reading the files…", async token =>
        {
            var made = await AskAsync(AgentSkillsContract.Plan, Choice(), token);
            (plan, replace, step) = (made, false, Step.Review);
            Render();
        });

        private void Apply() => _ = RunAsync("Writing the files…", async token =>
        {
            if (plan is not { } shown) return;
            try { await AskAsync(AgentSkillsContract.Apply, new AgentSkillApply(Choice(), shown.Hash, replace), token); }
            catch (Exception error) when (error is not OperationCanceledException && !closed)
            {
                // What was shown may be out of date: the next look has to be a new one.
                plan = null;
                step = Step.Choose;
                Render();
                throw;
            }
            Added = [.. shown.Targets.Select(target => target.Skill).Distinct()];
            Dialog.Close();
        });

        private void Buttons()
        {
            var idle = running is null;
            source.IsEnabled = idle;
            cancel.Content = !idle && step == Step.Source ? "Cancel download" : "Cancel";
            back.IsVisible = step != Step.Source;
            download.IsVisible = step == Step.Source;
            review.IsVisible = step == Step.Choose;
            add.IsVisible = step == Step.Review;
            back.IsEnabled = idle;
            download.IsEnabled = idle && !string.IsNullOrWhiteSpace(source.Text);
            review.IsEnabled = idle && chosenSkills.Count > 0 && chosenAgents.Count > 0;
            add.IsEnabled = idle && plan is not null && (replace || plan.Targets.All(target => !target.Exists));
            status.IsVisible = status.Text is { Length: > 0 } || !idle;
            problem.IsVisible = problem.Text is { Length: > 0 };
        }

        private void Render()
        {
            fields.Children.Clear();
            switch (step)
            {
                case Step.Source: RenderSource(); break;
                case Step.Choose: RenderChoose(fetched!); break;
                default: RenderReview(plan!); break;
            }
            fields.Children.Add(status);
            fields.Children.Add(problem);
            fields.IsVisible = true;
            Buttons();
            // The control that had the focus is gone, and Escape reaches the dialog only from inside it.
            Dispatcher.UIThread.Post(() => { if (!closed) (step == Step.Source ? (Control)source : step == Step.Choose && review.IsEnabled ? review : back).Focus(); }, DispatcherPriority.Input);
        }

        private void RenderSource()
        {
            explanation.Text = "Copy a skill someone else made. tereditor shows every file before it writes one, and runs nothing from the source.";
            fields.Children.Add(source);
            fields.Children.Add(Ui.Note("Type owner/repo for GitHub, a repository address (https or ssh), the web address of a folder in a repository, or a local folder. Private repositories use the sign-in git has saved.", Ui.Hint, 12));
        }

        private static TextBlock Heading(string text)
        {
            var heading = AgentCapabilities.Heading(text);
            heading.Margin = new Thickness(0, 8, 0, 0);
            return heading;
        }

        private void RenderChoose(AgentSkillFetched got)
        {
            explanation.Text = $"From {got.Source}" + (got.Commit.Length >= 7 ? $", commit {got.Commit[..7]}" : "") + ". Choose the skills to look at.";
            fields.Children.Add(Heading("Skills"));
            var boxes = new StackPanel { Name = "AgentSkillList", Spacing = 4 };
            foreach (var skill in got.Skills)
            {
                var words = new StackPanel();
                words.Children.Add(Ui.Text(skill.Name, Ui.TextBrush, 13));
                var about = Ui.Note(skill.Description, Ui.Muted, 12);
                about.MaxLines = 3;
                about.TextTrimming = TextTrimming.CharacterEllipsis;
                if (skill.Description.Length > 0) { ToolTip.SetTip(about, skill.Description); words.Children.Add(about); }
                words.Children.Add(skill.Problem.Length > 0 ? Named(Ui.Note(skill.Problem, Ui.Danger, 12), "AgentSkillFoundProblem")
                    : Ui.Note((skill.Folder.Length > 0 ? skill.Folder + " · " : "") + (skill.Files == 1 ? "1 file" : $"{skill.Files} files") + " · " + Size(skill.Bytes), Ui.Hint, 12));
                boxes.Children.Add(Box("AgentSkillChoice", skill.Folder, words, skill.Name, chosenSkills, skill.Problem.Length == 0));
            }
            fields.Children.Add(boxes);
            foreach (var note in got.Notes) fields.Children.Add(Named(Ui.Note(note, Ui.Warning, 12), "AgentSkillNote"));

            fields.Children.Add(Heading("Agents"));
            var agents = new WrapPanel { Name = "AgentSkillAgents", ItemSpacing = 16 };
            foreach (var agent in folders.Where(folder => folder.Own).DistinctBy(folder => folder.AgentId))
                agents.Children.Add(Box("AgentSkillAgent", agent.AgentId, Ui.Text(agent.Agent, Ui.TextBrush, 13), agent.Agent, chosenAgents, true));
            fields.Children.Add(agents);

            fields.Children.Add(Heading("Where"));
            var where = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16 };
            if (folders.All(folder => folder.Scope != AgentSkillFolder.Project)) scope = AgentSkillFolder.User;
            foreach (var (value, label) in new[] { (AgentSkillFolder.Project, "This project"), (AgentSkillFolder.User, "All your projects") })
            {
                var button = new RadioButton { Name = "AgentSkillScope_" + value, GroupName = "AgentSkillScope", Content = label, FontSize = 13, IsChecked = scope == value, IsEnabled = folders.Any(folder => folder.Scope == value) };
                button.IsCheckedChanged += (_, _) => { if (button.IsChecked == true) scope = value; };
                where.Children.Add(button);
            }
            fields.Children.Add(where);
        }

        private CheckBox Box(string name, string value, Control content, string words, HashSet<string> chosen, bool enabled)
        {
            var box = new CheckBox { Name = name, Tag = value, Content = content, IsChecked = enabled && chosen.Contains(value), IsEnabled = enabled };
            AutomationProperties.SetName(box, words);
            box.IsCheckedChanged += (_, _) =>
            {
                if (box.IsChecked == true) chosen.Add(value); else chosen.Remove(value);
                Buttons();
            };
            return box;
        }

        private void RenderReview(AgentSkillPlan made)
        {
            var skills = made.Targets.Select(target => target.Skill).Distinct().Count();
            explanation.Text = "Read the files before you add them. An agent follows the instructions in a skill and can run its programs with your permissions.";
            add.Content = skills == 1 ? "Add skill" : $"Add {skills} skills";
            foreach (var target in made.Targets)
            {
                var block = new StackPanel { Name = "AgentSkillTarget", Tag = target.Path, Spacing = 4, Margin = new Thickness(8) };
                block.Children.Add(Ui.Text(target.Skill, Ui.TextBrush, 13));
                block.Children.Add(new PathText { Path = ScopedSetting.AbbreviateHomePath(target.Path), FontFamily = Ui.CodeFont, Foreground = Ui.Muted });
                block.Children.Add(Ui.Note("For " + string.Join(", ", target.Agents), Ui.Hint, 12));
                if (target.Exists) block.Children.Add(Named(Ui.Note(target.Files.All(file => file.Change == AgentSkillFileChange.Same) ? "This skill is here already, with the same files." : "There is a skill here already. This one replaces it.", Ui.Danger, 12), "AgentSkillExists"));
                foreach (var warning in target.Warnings) block.Children.Add(Named(Ui.Note(warning, Ui.Warning, 12), "AgentSkillWarning"));
                foreach (var file in target.Files) block.Children.Add(FileRow(made.Hash, target, file));
                fields.Children.Add(new Border { BorderBrush = Ui.BorderBrush, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Child = block });
            }
            if (made.Targets.All(target => !target.Exists)) return;
            var agreed = new CheckBox { Name = "AgentSkillReplace", Content = Ui.Text("Replace the skills that are there already", Ui.TextBrush, 13), IsChecked = replace };
            agreed.IsCheckedChanged += (_, _) => { replace = agreed.IsChecked == true; Buttons(); };
            fields.Children.Add(agreed);
        }

        // A file opens under its row on a click, read from the host then: a skill may have hundreds.
        private StackPanel FileRow(string hash, AgentSkillTarget target, AgentSkillFileChange file)
        {
            var (mark, color) = file.Change switch
            {
                AgentSkillFileChange.Added => ("new", (IBrush)Ui.Success),
                AgentSkillFileChange.Changed => ("changed", Ui.Warning),
                AgentSkillFileChange.Removed => ("deleted", Ui.Danger),
                _ => ("same", Ui.Hint)
            };
            var line = new DockPanel();
            var size = Ui.Text((file.Program ? "program · " : "") + Size(file.Bytes), file.Program ? Ui.Warning : Ui.Hint, 12);
            size.Margin = new Thickness(8, 0, 0, 0);
            DockPanel.SetDock(size, Dock.Right);
            line.Children.Add(size);
            var change = Ui.Text(mark, color, 12);
            change.Width = 56;
            DockPanel.SetDock(change, Dock.Left);
            line.Children.Add(change);
            line.Children.Add(new PathText { Path = file.Path, FontFamily = Ui.CodeFont, Foreground = Ui.TextBrush });
            var whole = new StackPanel { Name = "AgentSkillFileRow", Tag = file.Path };
            var body = new ContentControl { Name = "AgentSkillFileText", IsVisible = false, HorizontalContentAlignment = HorizontalAlignment.Stretch };
            var asked = false;
            var button = Ui.Button("", () =>
            {
                body.IsVisible = !body.IsVisible;
                if (asked) return;
                asked = true;
                body.Content = Ui.Note("Reading the file…", Ui.Muted, 12);
                _ = ReadAsync();
            });
            button.Name = "AgentSkillFile";
            button.Content = line;
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
            button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            button.Background = Brushes.Transparent;
            button.BorderThickness = default;
            AutomationProperties.SetName(button, $"{file.Path}, {mark}");
            whole.Children.Add(button);
            whole.Children.Add(body);
            return whole;

            async Task ReadAsync()
            {
                Control shown;
                try { shown = Text(await AskAsync(AgentSkillsContract.File, new AgentSkillFileQuery(id, hash, target.Path, file.Path))); }
                catch (Exception error) when (error is not OutOfMemoryException) { shown = Ui.Note(error.Message, Ui.Danger, 12); asked = false; }
                body.Content = shown;
            }
        }

        private static Control Text(AgentSkillFileText text)
        {
            var column = new StackPanel { Spacing = 4 };
            if (text.Note.Length > 0) column.Children.Add(Named(Ui.Note(text.Note, Ui.Muted, 12), "AgentSkillFileNote"));
            if (text.Lines.Count == 0) return column;
            // A list draws only the lines in view, so a long file stays quick.
            var lines = new ListBox
            {
                Name = "AgentSkillLines",
                MaxHeight = 320,
                Background = Ui.Surface,
                BorderBrush = Ui.BorderBrush,
                BorderThickness = new Thickness(1),
                Padding = default,
                ItemsSource = text.Lines,
                ItemTemplate = new FuncDataTemplate<AgentSkillLine>((line, _) => line is null ? null : Line(line))
            };
            lines.Styles.Add(new Avalonia.Styling.Style(selector => Avalonia.Styling.Selectors.OfType<ListBoxItem>(selector))
            {
                Setters = { new Avalonia.Styling.Setter(ListBoxItem.PaddingProperty, default(Thickness)), new Avalonia.Styling.Setter(Layoutable.MinHeightProperty, 0d) }
            });
            ScrollViewer.SetHorizontalScrollBarVisibility(lines, Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled);
            column.Children.Add(lines);
            return column;
        }

        // The colors of the reviews Claude Code's pane shows.
        private static Border Line(AgentSkillLine line)
        {
            var (prefix, foreground, background) = line.Kind switch
            {
                "+" => ("+ ", (IBrush)Ui.Success, (IBrush)Ui.SuccessWash),
                "-" => ("- ", Ui.Danger, Ui.DangerWash),
                "~" => ("⋯ ", Ui.Hint, Ui.Elevated),
                _ => ("  ", Ui.Muted, Brushes.Transparent)
            };
            var text = Ui.Text(prefix + line.Text, foreground, 12);
            text.FontFamily = Ui.CodeFont;
            text.TextWrapping = TextWrapping.Wrap;
            return new Border { Background = background, Padding = new Thickness(8, 0), Child = text };
        }

        private static string Size(long bytes) => bytes < 1024 ? $"{bytes} B" : bytes < 1 << 20 ? $"{(bytes + 512) / 1024} KB" : $"{bytes / 1048576d:0.0} MB";
    }
}