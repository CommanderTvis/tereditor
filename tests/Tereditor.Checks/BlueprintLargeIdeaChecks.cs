using System.Diagnostics;
using System.Net;
using System.Text;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.LogicalTree;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;

using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;

using Tereditor.Checks.E2E;
using Tereditor.Host.Remote;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.Blueprint;
using Tereditor.Plugins.UI.Kit;

using static Tereditor.Checks.E2E.E2eWorkspace;

namespace Tereditor.Checks;

/// <summary>A large idea: the field and the pane scroll inside the window, the agent gets a short prompt that points at a file with the exact text, and there is a limit.</summary>
internal static class BlueprintLargeIdeaChecks
{
    /// <summary>About 60 KB of Markdown with headings, lists, code, long unbroken lines, CRLF and non-ASCII text.</summary>
    internal static string Idea(int minimum = 60_000)
    {
        var text = new StringBuilder("# Local, unsynced Android passkeys — “короткая версия” 日本語 😀\r\n\r\n");
        for (var i = 0; text.Length < minimum; i++)
            text.Append($"## Option {i}: authenticatorSelection.authenticatorAttachment\r\n\r\n- `CredentialProviderService` (androidx.credentials, API 34+): BE=0, BS=0 → naïve café ✓\r\n- **bold** and _italic_ and [a link](https://example.com/{i}) stay as typed\r\n\r\n```kotlin\r\nsetIsStrongBoxBacked(true)\r\n```\r\n\r\n{new string((char)('a' + i % 26), 180)}\r\n\r\nA long paragraph about attestation, flags & 0x08 is BE, flags & 0x10 is BS, and how the relying party enforces it on the server side. ");
        return text.ToString();
    }

    private static void Shot(Window window, string name)
    {
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); Dispatcher.UIThread.RunJobs();
        using var frame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("No frame.");
        var path = CheckRoot.Artifact("blueprint-large-idea", name + ".png");
        frame.Save(path, PngBitmapEncoderOptions.Default);
        if (Environment.GetEnvironmentVariable("TEREDITOR_BLUEPRINT_SHOTS") is { Length: > 0 } copy)
        {
            Directory.CreateDirectory(copy);
            File.Copy(path, Path.Combine(copy, name + ".png"), true);
        }
    }

    internal static ThemeVariant? Original;

    private static void Look(ThemeVariant variant)
    {
        Original ??= Application.Current!.RequestedThemeVariant ?? ThemeVariant.Default;
        Application.Current!.RequestedThemeVariant = variant;
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>The host half: a long idea is a file holding the exact text and the opening prompt stays short; one over the limit is refused.</summary>
    internal static async Task Host(Func<BlueprintOpen, Task<BlueprintOpened>> open, Func<string, BlueprintOpen> request, string project)
    {
        var idea = Idea();
        var opened = await open(request(idea));
        var file = Path.Combine(project, BlueprintContract.IdeaFile);
        Require(File.Exists(file) && File.ReadAllText(file, new UTF8Encoding(false, true)) == idea && idea.EndsWith(' '), "The long idea is written exactly as typed, with its CRLF, Unicode and outer whitespace.");
        Require(!File.ReadAllBytes(file).AsSpan().StartsWith(Encoding.UTF8.GetPreamble()), "The idea file has no byte order mark.");
        Require(opened.Opening.Length < 1_000 && opened.Opening.Contains(BlueprintContract.IdeaFile, StringComparison.Ordinal) && !opened.Opening.Contains("Option 3", StringComparison.Ordinal),
            $"The opening prompt points at the file and does not hold the idea ({opened.Opening.Length} characters).");
        Require(opened.State.Source is BlueprintIdea { Brief: var brief } && brief == idea.Trim(), "The shown idea is the whole text.");
        // A file already there that is not this idea stays: the idea takes the next free name.
        File.Delete(file);
        File.WriteAllText(file, "my own notes");
        var second = await open(request(idea));
        Require(File.ReadAllText(file) == "my own notes" && second.Opening.Contains("BLUEPRINT-IDEA-2.md", StringComparison.Ordinal) &&
            File.ReadAllText(Path.Combine(project, "BLUEPRINT-IDEA-2.md")) == idea, "A different file of that name is kept and the idea takes a numbered name.");
        var again = await open(request(idea.Trim()));
        Require(again.Opening.Contains("BLUEPRINT-IDEA-2.md", StringComparison.Ordinal) && !File.Exists(Path.Combine(project, "BLUEPRINT-IDEA-3.md")), "Reopening the same idea reuses its file.");
        File.Delete(Path.Combine(project, "BLUEPRINT-IDEA-2.md"));
        File.Delete(file);
        // The most it takes, in Unicode, through the same call.
        var watch = Stopwatch.StartNew();
        var limit = Idea(BlueprintContract.MaxIdeaLength)[..BlueprintContract.MaxIdeaLength];
        limit = limit.TrimEnd();
        var atLimit = await open(request(limit));
        Require(File.ReadAllText(file, new UTF8Encoding(false, true)) == limit && atLimit.Opening.Length < 1_000, "An idea at the limit is written whole too.");
        Console.WriteLine($"INFO opening an idea of {limit.Length:N0} characters took {watch.ElapsedMilliseconds} ms");
    }

    internal static void Run(string root)
    {
        var project = Path.Combine(root, "blueprint-large-idea");
        Directory.CreateDirectory(project);
        var server = RemoteServer.Create(project, IPAddress.Loopback, 0, "blueprint-large", project + "-state");
        server.StartAsync().GetAwaiter().GetResult();
        try
        {
            var address = new Uri(server.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
            using var app = new E2eWorkspace(address, "blueprint-large", project, project + "-profile", project);
            Until(() => app.Workbench.PluginRegistry.Active.Contains("blueprint"));
            var launches = new List<LauncherCommandOptions>();
            app.Workbench.PluginRegistry.AddLauncher("fixture", new("claude", "Fixture author", "terminal", options => { launches.Add(options); return ":"; }, () => new(true)));
            var home = app.Window.OpenProjectHomeAsync(project);
            Until(() => home.IsCompleted);
            home.GetAwaiter().GetResult();
            Until(() => app.Window.GetLogicalDescendants().OfType<Button>().Any(button => button.Name == "ProjectDraftBlueprint"));
            app.Click(app.Find<Button>("ProjectDraftBlueprint"));
            Until(() => DialogWindow.On(app.Window).Any(window => Equals(window.Tag, "BlueprintStart")));
            var dialog = (DialogWindow)DialogWindow.On(app.Window).Single(window => Equals(window.Tag, "BlueprintStart"));
            T Find<T>(string name) where T : Control => dialog.GetLogicalDescendants().OfType<T>().Single(control => control.Name == name);
            var brief = Find<TextBox>("Brief");
            var start = Find<Button>("BlueprintStart");
            var idea = Idea();
            var timer = Stopwatch.StartNew();
            brief.Text = idea;
            Until(() => start.IsEnabled);
            app.Window.UpdateLayout();
            Require(timer.Elapsed < TimeSpan.FromSeconds(5), $"Pasting a 60 KB idea took {timer.ElapsedMilliseconds} ms.");
            Console.WriteLine($"INFO pasting {idea.Length:N0} characters and laying out the dialog took {timer.ElapsedMilliseconds} ms");
            var scroll = brief.GetVisualDescendants().OfType<ScrollViewer>().First();
            var bar = scroll.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ScrollBar>().Single(item => item.Orientation == Avalonia.Layout.Orientation.Vertical);
            Require(!scroll.AllowAutoHide && bar.IsVisible && bar.Bounds.Width >= 4, "The idea field shows its scrollbar.");
            Require(brief.Bounds.Height <= 240.5, $"The idea field stops growing at its maximum ({brief.Bounds.Height}).");
            Require(scroll.Extent.Height > scroll.Viewport.Height * 4 && scroll.Extent.Width <= scroll.Viewport.Width + 0.5,
                $"The idea field scrolls down and not sideways (extent {scroll.Extent}, viewport {scroll.Viewport}).");
            var card = dialog.Surface ?? dialog.Content as Control ?? throw new InvalidOperationException("No dialog card.");
            void Inside(string what)
            {
                var box = card.TranslatePoint(default, app.Window)!.Value;
                Require(box.Y >= -0.5 && box.Y + card.Bounds.Height <= app.Window.Bounds.Height + 0.5 && box.X >= -0.5 && box.X + card.Bounds.Width <= app.Window.Bounds.Width + 0.5,
                    $"The start dialog stays inside the window {what}: {box} {card.Bounds.Size} in {app.Window.Bounds.Size}.");
                Require(start.TranslatePoint(default, app.Window)!.Value.Y + start.Bounds.Height <= app.Window.Bounds.Height + 0.5, $"The start button stays reachable {what}.");
            }
            Inside("with a large idea");
            Look(ThemeVariant.Dark); Shot(app.Window, "dialog-large-dark");
            Look(ThemeVariant.Light); Shot(app.Window, "dialog-large-light");
            var size = (app.Window.Width, app.Window.Height);
            app.Window.Width = 420; app.Window.Height = 520;
            app.Window.UpdateLayout();
            Inside("in a narrow, short window");
            Shot(app.Window, "dialog-large-narrow-light");
            Look(ThemeVariant.Dark); Shot(app.Window, "dialog-large-narrow-dark");
            app.Window.Width = size.Width; app.Window.Height = size.Height;
            app.Window.UpdateLayout();

            // At the limit the field still takes an edit at once.
            var limitIdea = Idea(BlueprintContract.MaxIdeaLength)[..BlueprintContract.MaxIdeaLength];
            timer.Restart();
            brief.Text = limitIdea;
            Until(() => start.IsEnabled);
            app.Window.UpdateLayout();
            var setMs = timer.ElapsedMilliseconds;
            timer.Restart();
            brief.Text += "x";
            Until(() => !start.IsEnabled);
            app.Window.UpdateLayout();
            Console.WriteLine($"INFO the field at the limit: paste {setMs} ms, one more edit {timer.ElapsedMilliseconds} ms");
            Require(timer.Elapsed < TimeSpan.FromSeconds(5) && setMs < 10_000, "The field at the limit stays responsive.");

            // Over the limit: nothing is cut, the form says so in plain words and start stays off.
            brief.Text = Idea(BlueprintContract.MaxIdeaLength + 1);
            Until(() => !start.IsEnabled && Find<TextBlock>("Error").IsVisible);
            var message = Find<TextBlock>("Error").Text!;
            Require(message == BlueprintContract.IdeaTooLong(brief.Text.Length) && message.Contains("200,000", StringComparison.Ordinal),
                "An idea over the limit shows the limit and what to do.");
            Require(brief.Text.Length > BlueprintContract.MaxIdeaLength, "An idea over the limit is kept whole in the field, not cut.");
            Look(ThemeVariant.Dark); Shot(app.Window, "dialog-over-limit-dark");
            brief.Text = idea;
            Until(() => start.IsEnabled && !Find<TextBlock>("Error").IsVisible);

            app.Click(start);
            Until(() => !DialogWindow.On(app.Window).Contains(dialog) && launches.Count == 1 &&
                app.Window.GetLogicalDescendants().OfType<Control>().Any(control => control.Name == "Blueprint"));
            var file = Path.Combine(project, BlueprintContract.IdeaFile);
            Until(() => File.Exists(file));
            Require(File.ReadAllText(file, new UTF8Encoding(false, true)) == idea.Trim(), "The remote host's idea file holds the exact text (the start form trims outer whitespace).");
            var launch = launches[0];
            Require(launch.InitialPrompt is { Length: < 1_000 } prompt && prompt.Contains(BlueprintContract.IdeaFile, StringComparison.Ordinal) && launch.SystemPrompt is { Length: > 0 },
                $"The agent launch gets a short prompt that names the file ({launch.InitialPrompt?.Length} characters).");

            var pane = app.Find<UserControl>("Blueprint");
            Until(() => pane.GetLogicalDescendants().OfType<TextBlock>().Any(block => block.Name == "Brief" && block.Text == idea.Trim()));
            app.Window.UpdateLayout();
            var shown = pane.GetLogicalDescendants().OfType<ScrollViewer>().Single(viewer => viewer.Name == "BriefScroll");
            var text = pane.GetLogicalDescendants().OfType<TextBlock>().Single(block => block.Name == "Brief");
            void PaneInside(string what)
            {
                pane.UpdateLayout();
                var bottom = shown.TranslatePoint(default, app.Window)!.Value.Y + shown.Bounds.Height;
                Require(shown.Bounds.Height <= 160.5 && bottom <= app.Window.Bounds.Height + 0.5, $"The shown idea stays inside the window {what} ({shown.Bounds.Height}, bottom {bottom}).");
                Require(shown.Extent.Height > shown.Viewport.Height * 4 && shown.Extent.Width <= shown.Viewport.Width + 0.5, $"The shown idea scrolls down and wraps {what}.");
                Require(pane.GetLogicalDescendants().OfType<Button>().Single(button => button.Name == "Raw").Bounds.Height > 0, $"The pane's toolbar is still visible {what}.");
                Require(!shown.AllowAutoHide && shown.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ScrollBar>().Any(item => item.Orientation == Avalonia.Layout.Orientation.Vertical && item.IsVisible), $"The shown idea shows its scrollbar {what}.");
                Require(text.TextWrapping == Avalonia.Media.TextWrapping.Wrap && text.Inlines is not { Count: > 0 }, "The idea is plain wrapped text, not rendered Markdown.");
            }
            PaneInside("beside the agent");
            Look(ThemeVariant.Dark); Shot(app.Window, "pane-large-dark");
            Look(ThemeVariant.Light); Shot(app.Window, "pane-large-light");
            app.Window.Width = 520; app.Window.Height = 420;
            app.Window.UpdateLayout();
            PaneInside("in a narrow, short window");
            Shot(app.Window, "pane-large-narrow-light");
            Look(ThemeVariant.Dark); Shot(app.Window, "pane-large-narrow-dark");
            app.Window.Width = size.Width; app.Window.Height = size.Height;
            Application.Current!.RequestedThemeVariant = Original ?? ThemeVariant.Default;
            Console.WriteLine("PASS Blueprint large idea: the field and the pane scroll inside the window, the agent gets a short prompt and the file holds the exact text, over the limit is refused, through a remote host");
        }
        finally
        {
            Task.Run(async () => { await server.StopAsync(); await server.DisposeAsync(); }).GetAwaiter().GetResult();
        }
    }
}