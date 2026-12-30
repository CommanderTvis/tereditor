using System.Net;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.LogicalTree;
using Avalonia.Media.Imaging;
using Avalonia.Threading;

using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;

using Tereditor.Host.Abstractions;
using Tereditor.Host.Client;
using Tereditor.Host.Core;
using Tereditor.Host.Protocol;
using Tereditor.Host.Remote;
using Tereditor.UI;

namespace Tereditor.Checks;

internal static class Program
{
    internal static void Checks(string[] args)
    {
        if (args.SequenceEqual(["--native-editor-find"])) { NativeEditorFindChecks.Run(args); return; }
        if (args.Contains("--fake-agent-launch")) { Thread.Sleep(30_000); return; }
        if (args.SequenceEqual(["--fake-agent-hold"])) { Thread.Sleep(TimeSpan.FromMinutes(5)); return; }
        if (args.SequenceEqual([AirContextChecks.FakeMcpArgument])) { AirContextChecks.FakeMcp(); return; }
        if (args.SequenceEqual([FontFallbackChecks.ChildArgument])) { FontFallbackChecks.Child(); return; }
        Environment.SetEnvironmentVariable("TEREDITOR_LSP_DISABLE", "1");
        // Set when the checks run from a terminal an agent was started in, and inherited by every fixture terminal: a typed agent there would read as launched by the app.
        Environment.SetEnvironmentVariable("TEREDITOR_UI_LAUNCH", null);
        // No host the checks start asks a real tea; the Gitea checks use a fake one (GiteaChecks).
        Environment.SetEnvironmentVariable("TEREDITOR_TEA_OFFLINE", "1");
        // No check may take this machine's real Secure Event Input.
        RecordingSecureEventInput.Install();
        E2E.IsolatedGit.ForProcess();
        if (args.Length > 0 && E2E.CodexE2E.Fake(args[0], args[1..]) is { } fixtureExit) { Environment.Exit(fixtureExit); return; }
        if (!args.Contains("--terminal-relay")) E2E.IsolatedGit.CheckIsolation();
        if (args.SequenceEqual(["--mac-app-menu"])) { MacAppMenuChecks.Run(); return; }
        if (args.Contains("--native-terminal"))
        {
            if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException();
            NativeTerminalChecks.Run(args); return;
        }
        if (args.Contains("--native-terminal-links") || args.Contains("--native-scroll") || args.Contains("--native-file-links") || args.Contains("--native-direct") || args.Contains("--native-texture") || args.Contains("--texture-fallback") || args.Contains("--native-skia") || args.Contains("--native-osc52") || args.Contains("--native-frame-pump") || args.Contains("--native-surface-memory") || args.Contains("--native-prompts")) { NativeTextureChecks.Run(args); return; }
        if (args.Contains("--terminal-relay")) { Environment.Exit(Tereditor.UI.Terminal.TerminalRelay.Run()); return; }
        var root = CheckRoot.Create("fixture");
        Environment.SetEnvironmentVariable("TEREDITOR_STATE_DIR", Path.Combine(root, "host-state"));
        // Agent session locks are machine-wide; the checks keep theirs in the run's root.
        Environment.SetEnvironmentVariable(Tereditor.Host.Core.Plugins.AgentSessionOwnership.DirectoryVariable, Path.Combine(root, "agent-sessions"));
        // Enabling Codex installs its skills under CODEX_HOME; no check may reach the developer's own.
        Environment.SetEnvironmentVariable("CODEX_HOME", Path.Combine(root, "codex-home"));
        // The checks assume the top bar and the dock's left column; UnifiedChromeChecks turns the new layout on for its own windows.
        Tereditor.UI.UnifiedChrome.Override = false;
        // A fresh profile would open the first-run guide over the workbench; the harness marks it done, and OnboardingChecks clears this for its own stores.
        HostStateStore.FreshOnboardingDone = true;
        // No check runs the developer's own login shell or rewrites this process's PATH; ToolPathChecks drives fake shells itself.
        ToolPath.AutoStart = false;
        Directory.CreateDirectory(root);
        // The memory guard keeps its events in a file under the home folder; no check may write the developer's own.
        Tereditor.Host.Core.GuardEventLog.Path = Path.Combine(root, "logs", "memory-guard.log");
        // The checks binary is the fake language server and lives in the repository, which executables are otherwise never taken from.
        Tereditor.Host.Core.Language.LanguageExecutables.CheckExemptions.Add(Tereditor.Host.Core.Language.LanguageExecutables.Real(Environment.ProcessPath!));
        Directory.CreateDirectory(Path.Combine(root, "src"));
        Environment.SetEnvironmentVariable("GIT_CEILING_DIRECTORIES", CheckRoot.Parent);
        File.WriteAllText(Path.Combine(root, "hello.txt"), "hello");
        File.WriteAllText(Path.Combine(root, "README.md"), "# Preview\n\nA **bold** paragraph with a [link](#preview).\n\n- [x] Done\n- [ ] Next\n\n| Name | Value |\n| --- | --- |\n| A | 1 |\n\n> [!NOTE]\n> A callout.\n\n\u0060\u0060\u0060cs\npublic class Example { }\n\u0060\u0060\u0060\n");
        File.WriteAllText(Path.Combine(root, "SPEC.md"), "---\nid: goal\ntitle: Project goal\ntype: product-goal\n---\n# Goal\n");
        File.WriteAllText(Path.Combine(root, "src", "SPEC.md"), "---\nid: architecture\ntitle: Architecture — components\nparent: goal\ntype: module-design\n---\n# Architecture\n");
        if (args.SequenceEqual(["--memory-switches"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            try { MemorySwitchChecks.Run(root); }
            finally { Directory.Delete(root, true); }
            return;
        }
        if (args.SequenceEqual(["--memory-log"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            try { MemoryLogChecks.Run(root); }
            finally { Directory.Delete(root, true); }
            return;
        }
        if (args is ["--rendering-bench", var surface])
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            try { RenderingBenchmarks.Run(surface, root); }
            finally { Directory.Delete(root, true); }
            return;
        }
        if (args.SequenceEqual(["--drawn-rendering"]) || args.SequenceEqual(["--drawn-trees"]) || args.SequenceEqual(["--drawn-caret"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            if (args[0] == "--drawn-trees") DrawnRenderingChecks.Trees();
            else if (args[0] == "--drawn-caret") DrawnRenderingChecks.CaretGap();
            else DrawnRenderingChecks.Run();
            return;
        }
        if (args.SequenceEqual(["--windows"]))
        {
            try
            {
                CheckOpenWorld();
                PackagedBinaries.Run(root).GetAwaiter().GetResult();
                WindowsChecks.RunHost(root).GetAwaiter().GetResult();
                AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
                SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
                PackagedPlugins.Run(root);
                WindowsChecks.RunUi(root);
            }
            finally { E2E.IsolatedGit.DeleteFixture(root); }
            return;
        }
        if (args.SequenceEqual(["--linux"]))
        {
            try
            {
                CheckOpenWorld();
                PackagedBinaries.Run(root).GetAwaiter().GetResult();
                LinuxChecks.RunHost(root).GetAwaiter().GetResult();
                AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
                SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
                PackagedPlugins.Run(root);
                LinuxChecks.RunUi(root);
            }
            finally { E2E.IsolatedGit.DeleteFixture(root); }
            return;
        }
        if (args.SequenceEqual(["--browser"]) || args.SequenceEqual(["--transport"]))
        {
            BrowserTransportChecks.Run(root).GetAwaiter().GetResult();
            WebSocketFlowChecks.Run().GetAwaiter().GetResult();
            return;
        }
        if (args.SequenceEqual(["--plugin-crossing", "--update"]))
        {
            PluginCrossingChecks.UpdateMembers();
            return;
        }
        if (args.SequenceEqual(["--rpc-codec"]) || args.SequenceEqual(["--rpc-codec", "--update"]))
        {
            RpcCodecChecks.Run(update: args.Length == 2);
            return;
        }
        if (args.SequenceEqual(["--plugin-channel"]))
        {
            PluginChannelChecks.Run().GetAwaiter().GetResult();
            return;
        }
        if (args.SequenceEqual(["--plugin-sandbox"]))
        {
            PluginSandboxChecks.Run(root).GetAwaiter().GetResult();
            return;
        }
        if (args.SequenceEqual(["--plugin-crossing"]))
        {
            PluginCrossingChecks.Run().GetAwaiter().GetResult();
            return;
        }
        if (args.SequenceEqual(["--plugin-isolated-ui"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            PluginIsolatedUIChecks.Run(root);
            return;
        }
        if (args.SequenceEqual(["--tailscale-settings"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            TailscaleSettingsChecks.Run(root);
            return;
        }
        if (args.SequenceEqual(["--plugin-stress"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            PluginStressChecks.Run(root);
            return;
        }
        if (args.SequenceEqual(["--plugin-demo"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            PluginDemoChecks.Run(root);
            return;
        }
        if (args is ["--plugin-demo-seed", var demoFolder])
        {
            PluginDemoChecks.Seed(Path.GetFullPath(demoFolder));
            Console.WriteLine("Plugin demo made in " + Path.GetFullPath(demoFolder));
            return;
        }
        if (args.SequenceEqual(["--plugin-shared-frames"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            PluginSharedFramesChecks.Run(root);
            return;
        }
        if (args.SequenceEqual(["--developer-mode"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            DeveloperModeChecks.Run(root);
            return;
        }
        if (args.SequenceEqual(["--plugin-surface"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            PluginSurfaceChecks.Run(root);
            return;
        }
        if (args.SequenceEqual(["--plugin-surface-remote"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            PluginSurfaceRemoteChecks.Run(root);
            return;
        }
        if (args.SequenceEqual(["--persisted-json"]) || args.SequenceEqual(["--persisted-json", "--update"]))
        {
            PersistedJsonChecks.Run(root, update: args.Length == 2).GetAwaiter().GetResult();
            return;
        }
        if (args.SequenceEqual(["--file-transfer-actions"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            E2E.FilesE2E.Transfers(root);
            return;
        }
        if (args.SequenceEqual(["--files-trash-key"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            E2E.FilesE2E.TrashKey(root);
            return;
        }
        if (args.SequenceEqual(["--rename-follows"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            E2E.FilesE2E.RenameFollows(root);
            return;
        }
        if (args.SequenceEqual(["--file-drop"]))
        {
            try
            {
                FileDropChecks.Host(root).GetAwaiter().GetResult();
                AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
                SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
                FileDropChecks.Gestures();
                FileDropChecks.WorkbenchDrops(root);
            }
            finally { Directory.Delete(root, true); }
            return;
        }
        if (args.SequenceEqual(["--path-drop"]))
        {
            try
            {
                AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
                SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
                ClaudeChatUiChecks.PathDrops(root);
            }
            finally { Directory.Delete(root, true); }
            return;
        }
        if (args.SequenceEqual(["--project-host"]))
        {
            ProjectChecks.Run(root).GetAwaiter().GetResult();
            return;
        }
        if (args.SequenceEqual(["--window-release"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            WindowReleaseChecks.Run(root);
            return;
        }
        if (args.SequenceEqual(["--processes"]))
        {
            ProcessesChecks.Run(root).GetAwaiter().GetResult();
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            ProcessesChecks.RunUi();
            ProcessesSettingsUiChecks.Run(root);
            return;
        }
        if (args.SequenceEqual(["--agent-session-ownership"]))
        {
            AgentSessionOwnershipChecks.Run(root).GetAwaiter().GetResult();
            return;
        }
        if (args.SequenceEqual(["--tool-path"]))
        {
            ToolPathChecks.Run(root).GetAwaiter().GetResult();
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            ToolPathChecks.Ui(root);
            return;
        }
        if (args.SequenceEqual(["--owned-processes"]))
        {
            OwnedProcessChecks.Run(root).GetAwaiter().GetResult();
            return;
        }
        if (args.SequenceEqual(["--workspace-tools"]))
        {
            WorkspaceToolChecks.Run(root).GetAwaiter().GetResult();
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            WorkspaceToolChecks.RunUi(root);
            return;
        }
        if (args.SequenceEqual(["--workspace-create-stall"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            WorkspaceCreateStallChecks.Run(root);
            return;
        }
        if (args.SequenceEqual(["--changes-branch-switch"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            ChangesBranchSwitchChecks.Run(root);
            return;
        }
        if (args.SequenceEqual(["--context-ui"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            AirContextChecks.Ui(root);
            return;
        }
        if (args.SequenceEqual(["--managed-artifacts"]))
        {
            ManagedLanguageChecks.Run(root).GetAwaiter().GetResult();
            return;
        }
        if (args.SequenceEqual(["--runtimes"]))
        {
            RuntimesChecks.Run(root).GetAwaiter().GetResult();
            return;
        }
        if (args.SequenceEqual(["--managed-runtimes"]))
        {
            ManagedRuntimeChecks.Run(root);
            return;
        }
        if (args.SequenceEqual(["--project-toml"]))
        {
            ProjectTomlChecks.Run();
            return;
        }
        if (args.SequenceEqual(["--project-language-file"]))
        {
            ProjectLanguageFileChecks.Run(root).GetAwaiter().GetResult();
            return;
        }
        if (args.SequenceEqual(["--context"]))
        {
            AirContextChecks.Run(root).GetAwaiter().GetResult();
            AirContextChecks.Lifecycle(root).GetAwaiter().GetResult();
            AirContextChecks.Migration(root).GetAwaiter().GetResult();
            AirContextChecks.ProjectScope(root).GetAwaiter().GetResult();
            AirContextChecks.OffSwitches(root).GetAwaiter().GetResult();
            return;
        }
        if (args.SequenceEqual(["--lsp-real-csharp"]))
        {
            LanguageChecks.RealCSharp(root).GetAwaiter().GetResult();
            return;
        }
        if (args.SequenceEqual(["--lsp-real"]))
        {
            LanguageChecks.Real(root).GetAwaiter().GetResult();
            return;
        }
        if (args.SequenceEqual(["--lsp-settings"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            LanguageChecks.SettingsChecks(root);
            return;
        }
        if (args.SequenceEqual(["--lsp-icons"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            LanguageChecks.ProviderIconsUi();
            return;
        }
        if (args.SequenceEqual(["--lsp-ui"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            LanguageChecks.UiChecks(root);
            return;
        }
        if (args.SequenceEqual(["--diff-lsp"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            DiffLanguageChecks.Run(root);
            return;
        }
        if (args.SequenceEqual(["--lsp-hover"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            LanguageHoverChecks.Run();
            return;
        }
        if (args.SequenceEqual(["--lsp-dependencies"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            LanguageDependencyChecks.Run(root);
            return;
        }
        if (args is ["--lsp-render", var renderDirectory])
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            LanguagePaneRender.Run(root, renderDirectory);
            return;
        }
        if (args.SequenceEqual(["--lsp-narrow"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            LanguagePaneNarrowChecks.Run(root);
            return;
        }
        if (args.SequenceEqual(["--lsp-refactoring"]))
        {
            LanguageRefactoringChecks.Run(root).GetAwaiter().GetResult();
            return;
        }
        if (args.SequenceEqual(["--agent-refresh"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            RefreshButtonChecks.Run();
            return;
        }
        if (args.SequenceEqual(["--lsp-on-demand"]))
        {
            LanguageOnDemandChecks.Run(root).GetAwaiter().GetResult();
            LanguageOnDemandChecks.Lifetime(root).GetAwaiter().GetResult();
            LanguageFreshnessChecks.Run(root).GetAwaiter().GetResult();
            EditDiagnosticsChecks.Run(root).GetAwaiter().GetResult();
            return;
        }
        if (args.SequenceEqual(["--headless"]))
        {
            HeadlessChecks.Run(root).GetAwaiter().GetResult();
            return;
        }
        if (args.SequenceEqual(["--lsp-catalog"]))
        {
            LanguageCatalogChecks.Run(root).GetAwaiter().GetResult();
            return;
        }
        if (args.SequenceEqual(["--lsp-limits"]))
        {
            LanguageLimitChecks.Run(root).GetAwaiter().GetResult();
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            LanguageLimitChecks.Ui(root);
            return;
        }
        if (args.SequenceEqual(["--intellij-license-ui"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            IntelliJLicenseChecks.Ui(root);
            return;
        }
        if (args.SequenceEqual(["--settings-terms-ui"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            IntelliJLicenseChecks.SettingsTerms(root);
            return;
        }
        if (args.SequenceEqual(["--settings-terms-status"]))
        {
            IntelliJLicenseChecks.TermsStatus();
            return;
        }
        if (args.SequenceEqual(["--intellij-license-mount"]))
        {
            IntelliJLicenseMountChecks.Run(root);
            return;
        }
        if (args.SequenceEqual(["--intellij-maven"]))
        {
            IntelliJMavenChecks.Run(root);
            return;
        }
        if (args.SequenceEqual(["--language-stall"]))
        {
            LanguageStallChecks.Run();
            return;
        }
        if (args.SequenceEqual(["--intellij-license"]))
        {
            IntelliJLicenseChecks.Run().GetAwaiter().GetResult();
            return;
        }
        if (args.SequenceEqual(["--lsp"]))
        {
            LanguageChecks.Run(root).GetAwaiter().GetResult();
            return;
        }
        if (args.SequenceEqual(["--scintilla-core"]))
        {
            ScintillaCore.ScintillaCoreChecks.Run();
            return;
        }
        if (args.SequenceEqual(["--syntax"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            SyntaxHighlightChecks.Run();
            return;
        }
        if (args.SequenceEqual(["--editor"]))
        {
            CheckOpenWorld();
            FileSavingChecks.Run(root).GetAwaiter().GetResult();
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            EditorChecks.Run();
            EditorTextChecks.Run();
            EditorWorkbenchChecks.Run(root);
            EditorSettingsChecks.Run(root);
            E2E.EditorE2E.Run(Path.Combine(root, "upstream-e2e"));
            Console.WriteLine("PASS editor integration checks");
            return;
        }
        if (args.SequenceEqual(["--ghostty-skia"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            GhosttySkiaChecks.Run(root);
            return;
        }
        if (args.SequenceEqual(["--switch"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            SwitchChecks.Run();
            return;
        }
        if (args.SequenceEqual(["--keymap"]))
        {
            KeymapChecks.Model();
            KeymapChecks.Host(root).GetAwaiter().GetResult();
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            KeymapChecks.Runtime(root);
            KeymapChecks.Page(root);
            KeymapChecks.BrowserPlatform(root);
            KeymapChecks.PluginActions(root);
            Console.WriteLine("PASS keymap checks");
            return;
        }
        if (args.SequenceEqual(["--state"]))
        {
            StateChecks.Run(root).GetAwaiter().GetResult();
            Console.WriteLine("PASS host state checks");
            return;
        }
        if (args.SequenceEqual(["--rail-grouping"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            E2E.RailGroupingE2E.Run(Path.Combine(root, "upstream-e2e"));
            E2E.RailEdgePillE2E.Run(Path.Combine(root, "upstream-e2e"));
            return;
        }
        if (args.SequenceEqual(["--vertical-tabs"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            E2E.VerticalTabsE2E.Run(Path.Combine(root, "upstream-e2e"));
            return;
        }
        if (args.SequenceEqual(["--tab-overflow"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            E2E.LayoutE2E.OverflowFades(Path.Combine(root, "upstream-e2e"));
            return;
        }
        if (args.SequenceEqual(["--agent-marks"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            E2E.AgentTabMarksE2E.Run(root);
            E2E.RemoteAgentMarksE2E.Run(root);
            E2E.TerminalSessionIdE2E.Run(root);
            return;
        }
        if (args.SequenceEqual(["--agent-launches"]))
        {
            AgentLaunchChecks.RunHost();
            AgentLaunchContributionChecks.Run();
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            AgentLaunchChecks.RunUi(root);
            return;
        }
        if (args.SequenceEqual(["--ui-smoke"]))
        {
            UiChecks.Run(root, translations: false);
            return;
        }
        if (args.SequenceEqual(["--bottom-panel"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            E2E.BottomPanelE2E.Run(Path.Combine(root, "upstream-e2e"));
            return;
        }
        if (args.SequenceEqual(["--global-tabs"]))
        {
            Task.Run(() => GlobalTabsChecks.RunHost(Path.Combine(root, "global-tabs"))).GetAwaiter().GetResult();
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            GlobalTabsChecks.RunUi(Path.Combine(root, "global-tabs-ui"));
            return;
        }
        if (args.SequenceEqual(["--project-close"]))
        {
            TerminalHostChecks.Run(root).GetAwaiter().GetResult();
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            E2E.ProjectContextE2E.Run(root);
            E2E.ProjectPinE2E.Run(root);
            Console.WriteLine("PASS project closure checks");
            return;
        }
        if (args.SequenceEqual(["--terminal-wrapped-links"]))
        {
            TerminalFileLinkChecks.Run(root).GetAwaiter().GetResult();
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            TerminalWrappedLinkChecks.Run(root);
            TerminalWrappedLinkChecks.RunRoute(root);
            return;
        }
        if (args.SequenceEqual(["--terminal-surfaces"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            GhosttySkiaChecks.CheckHiddenTerminalsHoldNoSurface();
            return;
        }
        if (args.SequenceEqual(["--terminal-badges"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            GhosttySkiaChecks.CheckFailedBadgesFollowContent();
            return;
        }
        if (args.SequenceEqual(["--file-link-position"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            EditorWorkbenchChecks.FileLinkPosition(root);
            EditorWorkbenchChecks.FileLinkJsonPosition(root);
            return;
        }
        if (args.SequenceEqual(["--terminal-links"]))
        {
            TerminalFileLinkChecks.Run(root).GetAwaiter().GetResult();
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            GhosttySkiaChecks.CheckFileLinks();
            GhosttySkiaChecks.CheckHyperlinks();
            GhosttySkiaChecks.CheckUnderlinesBeforeFrame();
            GhosttySkiaChecks.CheckEditedLineKeepsUnderlines();
            GhosttySkiaChecks.CheckFailedBadgesFollowContent();
            TerminalFileLinkChecks.RunUi(root);
            TerminalFileLinkChecks.RunWorkbench(root);
            EditorWorkbenchChecks.FileLinkPosition(root);
            EditorWorkbenchChecks.FileLinkJsonPosition(root);
            if (OperatingSystem.IsMacOS()) TerminalFileLinkChecks.RunNativeRenderers();
            return;
        }
        if (args.SequenceEqual(["--menu-layout"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            MenuLayoutChecks.Run();
            var menuRoot = CheckRoot.Create("fixture");
            Directory.CreateDirectory(menuRoot);
            File.WriteAllText(Path.Combine(menuRoot, "notes.txt"), "n");
            MenuLayoutChecks.RealFileMenu(menuRoot);
            MenuLayoutChecks.GroupAndReveal(menuRoot);
            return;
        }
        if (args.SequenceEqual(["--menu-popups"]))
        {
            // The desktop heads show each menu in its own popup window; the headless default is the overlay the browser and Android use.
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false, OverlayPopups = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            MenuPopupChecks.Run(CheckRoot.Create("menu-popups"));
            return;
        }
        if (args.SequenceEqual(["--companion-header"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            CompanionHeaderChecks.Run();
            return;
        }
        if (args.SequenceEqual(["--companion-layout"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            CompanionLayoutChecks.Run();
            return;
        }
        if (args.SequenceEqual(["--menu-placement"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            MenuPlacementChecks.Run();
            return;
        }
        if (args.SequenceEqual(["--terminal-resume-hint"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            TerminalResumeHintChecks.Run();
            return;
        }
        if (args.Length is >= 1 and <= 3 && args[0] == "--pty-output-allocations")
        {
            // Optional: the measured seconds (default 20) and "remote" to also measure the WebSocket host.
            var seconds = args.Length > 1 && int.TryParse(args[1], out var parsed) ? parsed : 20;
            PtyOutputAllocationChecks.Run(root, TimeSpan.FromSeconds(seconds), args.Contains("remote")).GetAwaiter().GetResult();
            return;
        }
        if (args.SequenceEqual(["--secure-input"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            SecureInputChecks.Run(root);
            return;
        }
        if (args.SequenceEqual(["--loopback-terminals"]))
        {
            LoopbackTerminalChecks.Run().GetAwaiter().GetResult();
            return;
        }
        if (args.SequenceEqual(["--terminal-replay"]))
        {
            TerminalReplayChecks.Run();
            TerminalDeclarationChecks.Run();
            return;
        }
        if (args.SequenceEqual(["--terminal-watch-replay"]))
        {
            TerminalHostChecks.Run(root, watchReplayOnly: true).GetAwaiter().GetResult();
            return;
        }
        if (args.SequenceEqual(["--terminal-directory"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            using var git = new E2E.IsolatedGit(Path.Combine(root, "terminals-git"));
            E2E.TerminalsE2E.InheritsDirectory(Path.Combine(root, "upstream-e2e"));
            return;
        }
        if (args.SequenceEqual(["--shell-integration"]))
        {
            ShellIntegrationChecks.RunHost(root).GetAwaiter().GetResult();
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            ShellIntegrationChecks.RunSkia(root);
            return;
        }
        if (args.SequenceEqual(["--terminals"]))
        {
            TerminalHostChecks.Run(root).GetAwaiter().GetResult();
            ShellIntegrationChecks.RunHost(root).GetAwaiter().GetResult();
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            E2E.TerminalsE2E.Run(Path.Combine(root, "upstream-e2e"));
            E2E.BottomPanelE2E.Run(Path.Combine(root, "upstream-e2e"));
            GhosttySkiaChecks.Run(root);
            ShellIntegrationChecks.RunSkia(root);
            SecureInputChecks.Run(root);
            TerminalFontZoomChecks.Run();
            Console.WriteLine("PASS terminal checks");
            return;
        }
        if (args.SequenceEqual(["--shared-terminals"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            using var git = new E2E.IsolatedGit(Path.Combine(root, "terminals-git"));
            E2E.SharedTerminalsE2E.Run(Path.Combine(root, "upstream-e2e"));
            return;
        }
        if (args.SequenceEqual(["--sync"]))
        {
            // Host checks block on async work, so they run before the UI synchronisation context, as in the full run.
            StateChecks.Run(root).GetAwaiter().GetResult();
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            var e2e = Path.Combine(root, "upstream-e2e");
            E2E.MultiClientE2E.Run(e2e);
            E2E.ProjectContextE2E.Run(e2e);
            E2E.LayoutSettingsE2E.Run(e2e);
            E2E.LineWidthE2E.Run(e2e);
            E2E.ThemeE2E.Run(e2e);
            Console.WriteLine("PASS multi-window and multi-client checks");
            return;
        }
        if (args.SequenceEqual(["--live-diffs"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            E2E.RenderedDiffE2E.Run(Path.Combine(root, "upstream-e2e"));
            return;
        }
        if (args.SequenceEqual(["--host-state"]))
        {
            StateChecks.Run(root).GetAwaiter().GetResult();
            StateStoreChecks.Run(root).GetAwaiter().GetResult();
            ProjectPathChecks.Run(root).GetAwaiter().GetResult();
            return;
        }
        if (args.SequenceEqual(["--native-fsevents"]))
        {
            NativeFSEventsChecks.Run(root).GetAwaiter().GetResult();
            return;
        }
        if (args.SequenceEqual(["--watcher-hygiene"]))
        {
            WatcherHygieneChecks.Run(root).GetAwaiter().GetResult();
            return;
        }
        if (args.SequenceEqual(["--watchers"]))
        {
            WatchChecks.Run(root).GetAwaiter().GetResult();
            return;
        }
        if (args.SequenceEqual(["--git-events"]))
        {
            GitEventChecks.RunAsync(root).GetAwaiter().GetResult();
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            GitEventChecks.RunUi(root);
            return;
        }
        if (args.SequenceEqual(["--files"]))
        {
            ProjectChecks.Run(root).GetAwaiter().GetResult();
            WatchChecks.Run(root).GetAwaiter().GetResult();
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            E2E.FilesE2E.Run(Path.Combine(root, "upstream-e2e"));
            E2E.LiveRefreshE2E.Run(Path.Combine(root, "upstream-e2e"));
            Console.WriteLine("PASS file watching checks");
            return;
        }
        if (args.SequenceEqual(["--commands"]))
        {
            QuitConfirmationChecks.Run();
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            AppCommandChecks.Run(root);
            KeyboardShortcutChecks.Run(root);
            Console.WriteLine("PASS quit and close command checks");
            return;
        }
        if (args.SequenceEqual(["--about"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            AboutChecks.Run();
            Console.WriteLine("PASS about screen checks");
            return;
        }
        if (args.SequenceEqual(["--connection-errors"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            ShellChecks.RunConnectionErrors(Path.Combine(root, "upstream-e2e"));
            Console.WriteLine("PASS connection error details and retry");
            return;
        }
        if (args.SequenceEqual(["--unified-chrome"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            UnifiedChromeChecks.Run(Path.Combine(root, "upstream-e2e"));
            Console.WriteLine("PASS unified chrome checks");
            return;
        }
        if (args.SequenceEqual(["--shell"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            ShellChecks.Run(Path.Combine(root, "upstream-e2e"));
            Console.WriteLine("PASS shell and header checks");
            return;
        }
        if (args.SequenceEqual(["--branch-status"]))
        {
            BranchStatusChecks.Run(root).GetAwaiter().GetResult();
            TwoForgesChecks.RunHost(root).GetAwaiter().GetResult();
            return;
        }
        if (args.SequenceEqual(["--github"]))
        {
            PullRequestChecks.Run(root).GetAwaiter().GetResult();
            return;
        }
        if (args.SequenceEqual(["--setting-words"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SettingWordsChecks.Run();
            return;
        }
        if (args.SequenceEqual(["--forge"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            ForgeChecks.Run(root);
            TwoForgesChecks.RunUi();
            return;
        }
        if (args.SequenceEqual(["--two-forges"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            Task.Run(() => TwoForgesChecks.RunHost(root)).GetAwaiter().GetResult();
            TwoForgesChecks.RunUi();
            return;
        }
        if (args.SequenceEqual(["--forge-sign-in"]))
        {
            // Off the UI thread: no dispatcher is pumped while this waits.
            Task.Run(ForgeSignInChecks.RunHost).GetAwaiter().GetResult();
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            ForgeSignInChecks.RunUi();
            return;
        }
        if (args.SequenceEqual(["--agent-sign-in"]))
        {
            // Off the UI thread: no dispatcher is pumped while this waits.
            Task.Run(AgentSignInChecks.RunHost).GetAwaiter().GetResult();
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            AgentSignInChecks.RunUi();
            return;
        }
        if (args.SequenceEqual(["--agent-skills"]))
        {
            // Off the UI thread: no dispatcher is pumped while this waits.
            Task.Run(() => AgentSkillChecks.RunHost(Path.Combine(root, "agent-skills"))).GetAwaiter().GetResult();
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            AgentSkillChecks.RunUi(Path.Combine(root, "agent-skills-ui"));
            return;
        }
        if (args.SequenceEqual(["--gitea"]))
        {
            // Off the UI thread: no dispatcher is pumped while this waits.
            Task.Run(GiteaChecks.RunHost).GetAwaiter().GetResult();
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            GiteaChecks.RunUi();
            return;
        }
        if (args.SequenceEqual(["--github-browser"]))
        {
            GitHubBrowserChecks.Run().GetAwaiter().GetResult();
            CommitChecksChecks.RunAsync().GetAwaiter().GetResult();
            GitHubBrowserChecks.RunCache().GetAwaiter().GetResult();
            GitHubContributorsChecks.Run().GetAwaiter().GetResult();
            GitHubBrowserChecks.RunAvatars().GetAwaiter().GetResult();
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            GitHubBrowserChecks.RunUi();
            GitHubActionsChecks.RunSweep();
            CommitChecksChecks.RunUi();
            GitHubContributorsChecks.RunUi();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            GitHubBrowserChecks.RunTabIcon(root);
            GitHubBrowserChecks.RunTabMenu(root);
            return;
        }
        if (args.SequenceEqual(["--content"]))
        {
            ContentChecks.Run(root).GetAwaiter().GetResult();
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            ContentChecks.RunUi(root);
            ResourceChecks.Run(root);
            return;
        }
        if (args.SequenceEqual(["--images"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            ImageChecks.Run(root);
            return;
        }
        if (args.SequenceEqual(["--documents"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            ResourceChecks.RunDocuments(root);
            return;
        }
        if (args.SequenceEqual(["--git-host"]))
        {
            GitHostChecks.Run(root).GetAwaiter().GetResult();
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            E2E.ChangesScopeE2E.Run(Path.Combine(root, "upstream-e2e"));
            return;
        }
        if (args.SequenceEqual(["--tereditor-exclude"]))
        {
            TereditorExcludeChecks.Host(root).GetAwaiter().GetResult();
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            TereditorExcludeChecks.Ui(root);
            return;
        }
        if (args.SequenceEqual(["--workspace-clone"]))
        {
            WorkspaceCloneChecks.Run(root).GetAwaiter().GetResult();
            return;
        }
        if (args is ["--submodules", ..] and { Length: <= 2 })
        {
            SubmoduleChecks.Run(root, args.ElementAtOrDefault(1)).GetAwaiter().GetResult();
            return;
        }
        if (args.SequenceEqual(["--process"]))
        {
            ProcessChecks.Run(root).GetAwaiter().GetResult();
            return;
        }
        if (args.SequenceEqual(["--reconnect"]))
        {
            ReconnectChecks.Run(root).GetAwaiter().GetResult();
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            E2E.ReconnectE2E.Run(Path.Combine(root, "upstream-e2e"));
            return;
        }
        if (args.SequenceEqual(["--registry"]))
        {
            WorkspaceRegistryChecks.Run(root).GetAwaiter().GetResult();
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            E2E.ExternalWorkspaceE2E.Run(Path.Combine(root, "upstream-e2e"));
            return;
        }
        if (args.SequenceEqual(["--change-actions"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            ChangeActionChecks.Run(Path.Combine(root, "change-actions"));
            return;
        }
        if (args.SequenceEqual(["--review-presentation"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            ChangesReviewChecks.Presentation();
            return;
        }
        if (args.SequenceEqual(["--diff-virtualization"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            DiffVirtualizationChecks.Run();
            ChangesReviewChecks.Run(Path.Combine(root, "diff-virtualization"));
            return;
        }
        if (args.Length >= 1 && args[0] == "--review-toolbar")
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            if (args.Length == 1)
            {
                ChangesReviewToolbarChecks.CheckBoxIndicators();
                ChangesReviewToolbarChecks.Toolbar();
                ChangesReviewToolbarChecks.Outline();
                ChangesReviewToolbarChecks.OutlineTree();
                ChangesReviewToolbarChecks.OutlineCounts();
                ChangesReviewToolbarChecks.OutlineResize();
            }
            ChangesReviewToolbarChecks.Renders(args.Length > 1 ? args[1] : "review");
            return;
        }
        if (args.Length >= 1 && args[0] == "--diff-width")
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            if (args.Length == 1) DiffWidthChecks.Run();
            DiffWidthChecks.Renders(args.Length > 1 ? args[1] : "diff-width");
            return;
        }
        if (args.SequenceEqual(["--review-mode"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            ChangesReviewModeChecks.Run();
            return;
        }
        if (args.SequenceEqual(["--review-retention"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            ChangesReviewChecks.Retention();
            return;
        }
        if (args.SequenceEqual(["--review"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            ReviewChecks.Run(Path.Combine(root, "review"));
            return;
        }
        if (args.SequenceEqual(["--ui"]))
        {
            UiChecks.Run(root);
            return;
        }
        if (args.Length > 0 && args[0] == "--design")
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            Design.DesignChecks.Run(args.Contains("--write"));
            if (args.Contains("--write")) return;
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            Design.RoleChecks.Run();
            Design.OptionCardChecks.Run();
            E2E.ThemeE2E.Run(Path.Combine(root, "upstream-e2e"));
            Console.WriteLine("PASS design-system checks");
            return;
        }
        if (args.SequenceEqual(["--conformance"]))
        {
            BoundaryChecks.Run(root);
            ActionIconChecks.Run();
            TabNameChecks.Run();
            CiCoverageChecks.Run();
            return;
        }
        if (args.SequenceEqual(["--mise-lock"]))
        {
            MiseLockChecks.Run();
            return;
        }
        if (args.SequenceEqual(["--zig-deps"]))
        {
            ZigDepsChecks.Run();
            return;
        }
        if (args.SequenceEqual(["--lock-script"]))
        {
            LockScriptChecks.Run();
            return;
        }
        if (args.SequenceEqual(["--run-file"]))
        {
            RunFileChecks.Run();
            return;
        }
        if (args is ["--android-package", ..] && args.Length <= 2)
        {
            AndroidPackageChecks.Run(args.ElementAtOrDefault(1));
            return;
        }
        if (args.SequenceEqual(["--android"]))
        {
            AndroidClientChecks.Run(root);
            return;
        }
        if (args.SequenceEqual(["--check-root"]))
        {
            CheckRootChecks.Run();
            return;
        }
        if (args.SequenceEqual(["--runner"]))
        {
            RunnerChecks.Run(root);
            return;
        }
        if (args.SequenceEqual(["--results-selftest"]))
        {
            ResultsChecks.Run(root);
            return;
        }
        if (args.SequenceEqual(["--plugin-lock-order"]))
        {
            PluginHostChecks.StartupLockOrder(Path.Combine(root, "plugin-lock-order")).GetAwaiter().GetResult();
            return;
        }
        // Every known threading race, failing while one is unfixed; the fixed ones are the gate case below (ThreadingRaces.cs).
        if (args.Length is 1 or 2 && args[0] == "--threading-races")
        {
            ThreadingRaces.Run(root, args.ElementAtOrDefault(1));
            return;
        }
        if (args.SequenceEqual(["--plugins"]))
        {
            PluginHostChecks.Run(root).GetAwaiter().GetResult();
            PluginJsonChecks.Run(root).GetAwaiter().GetResult();
            ReviewPluginChecks.Migration();
            BlueprintChecks.Run(root).GetAwaiter().GetResult();
            ClaudeCodeChecks.Run(root).GetAwaiter().GetResult();
            DiscordChecks.RunHostAsync(root).GetAwaiter().GetResult();
            WorkspaceWatchChecks.Run(root).GetAwaiter().GetResult();
            BranchGraphChecks.RunHostAsync(root).GetAwaiter().GetResult();
            ProcessesChecks.Run(root).GetAwaiter().GetResult();
            VisualizeChecks.Host(root).GetAwaiter().GetResult();
            FileIconsChecks.Host(root).GetAwaiter().GetResult();
            CodexChecks.RunHost(root).GetAwaiter().GetResult();
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            PluginUiChecks.Run(root);
            ProcessesChecks.RunUi();
            FileActionChecks.Run(root);
            PluginWatchChecks.Run(root);
            ReviewPluginChecks.RunUi(Path.Combine(root, "review-plugin-e2e"));
            BlueprintChecks.RunUi(root);
            ClaudeCodeChecks.RunUi(root);
            ClaudeCodeChecks.Launcher(root);
            DiscordChecks.RunUi(root);
            PdfPreviewChecks.Run(root);
            EpubChecks.Run(root);
            BranchGraphChecks.RunUi(root);
            E2E.VisualizeE2E.Run(root);
            FileIconsChecks.UiChecks(root);
            E2E.CodexE2E.Run(root);
            AwayNotificationChecks.Run(root);
            Console.WriteLine("PASS plugin checks");
            return;
        }
        if (args.SequenceEqual(["--workspace-views"]))
        {
            WorkspaceViewChecks.Run();
            return;
        }
        if (args.SequenceEqual(["--gitless-panes"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            GitlessPaneChecks.Run(root);
            return;
        }
        if (args.SequenceEqual(["--drawers"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            DrawerChecks.Run(root);
            DrawerChecks.Pages(root);
            DrawerChecks.TabGroups(root);
            DrawerChecks.Wide(root);
            return;
        }
        if (args.SequenceEqual(["--settings-touch"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            SettingsTouchChecks.Run(root);
            return;
        }
        if (args.SequenceEqual(["--settings-navigation"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            SettingsNavigationChecks.Run(root);
            return;
        }
        if (args.SequenceEqual(["--branch-graph"]))
        {
            BranchGraphChecks.RunHostAsync(root).GetAwaiter().GetResult();
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            BranchGraphChecks.RunUi(root);
            Console.WriteLine("PASS Branch Graph checks");
            return;
        }
        if (args.SequenceEqual(["--visualize"]))
        {
            VisualizeChecks.Host(root).GetAwaiter().GetResult();
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            E2E.VisualizeE2E.Run(root);
            E2E.MarkdownMermaidE2E.Run(root);
            return;
        }
        if (args.SequenceEqual(["--visualize-pane"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            VisualizePaneChecks.Run();
            return;
        }
        if (args.SequenceEqual(["--visualize-choice"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            VisualizeChoiceChecks.Run();
            return;
        }
        if (args.SequenceEqual(["--visualize-selection"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            VisualizeSelectionChecks.Run();
            return;
        }
        if (args.SequenceEqual(["--a2ui-render"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            A2uiRenderChecks.Run();
            return;
        }
        if (args.SequenceEqual(["--a2ui-plugin"]))
        {
            A2uiPluginChecks.RunHost(root);
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            A2uiPluginChecks.RunUi();
            E2E.A2uiToggleE2E.Run(root);
            return;
        }
        if (args.SequenceEqual(["--a2ui-submit"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            A2uiSubmitChecks.Run();
            return;
        }
        if (args.SequenceEqual(["--a2ui-conformance"]))
        {
            A2uiConformanceChecks.Run();
            return;
        }
        if (args.SequenceEqual(["--disk-changes"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            DiskChangeChecks.Run(root);
            return;
        }
        if (args.SequenceEqual(["--visualize-host"]))
        {
            VisualizeChecks.Host(root).GetAwaiter().GetResult();
            return;
        }
        if (args.SequenceEqual(["--codex-terminals"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            E2E.CodexE2E.RunTerminals(root);
            return;
        }
        if (args.SequenceEqual(["--codex"]))
        {
            CodexChecks.RunHost(root).GetAwaiter().GetResult();
            AccountProviderChecks.Run();
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            E2E.CodexE2E.Run(root);
            return;
        }
        if (args.SequenceEqual(["--file-icons"]))
        {
            FileIconsChecks.Host(root).GetAwaiter().GetResult();
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            FileIconsChecks.UiChecks(root);
            return;
        }
        if (args.SequenceEqual(["--file-watch"]))
        {
            WorkspaceWatchChecks.Run(root).GetAwaiter().GetResult();
            return;
        }
        if (args.SequenceEqual(["--pdf-preview"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            PdfPreviewChecks.Run(root);
            Console.WriteLine("PASS PDF Preview checks");
            return;
        }
        if (args.SequenceEqual(["--environment"]))
        {
            EnvironmentChecks.RunBlocking(root);
            return;
        }
        if (args.SequenceEqual(["--epub"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            EpubChecks.Run(root);
            Console.WriteLine("PASS EPUB Reader checks");
            return;
        }
        if (args.SequenceEqual(["--discord"]))
        {
            DiscordChecks.RunHostAsync(root).GetAwaiter().GetResult();
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            DiscordChecks.RunUi(root);
            Console.WriteLine("PASS Discord checks");
            return;
        }
        if (args.SequenceEqual(["--workspace-emigrate"]))
        {
            if (OperatingSystem.IsWindows()) { Console.WriteLine("SKIP workspace emigrate: the fake claude needs a POSIX shell"); return; }
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            ClaudeCodeChecks.Emigrate(root);
            return;
        }
        if (args.SequenceEqual(["--state-change-waits"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            StateWaitChecks.Run(root);
            return;
        }
        if (args.SequenceEqual(["--claude-chat-e2e"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            ClaudeChatE2E.TabClicks(root);
            ClaudeChatE2E.Run(root);
            ClaudeChatE2E.AgentPane(root);
            ClaudeChatE2E.StartWork(root);
            ClaudeChatDraftE2E.Run(root);
            Console.WriteLine("PASS Claude chat end-to-end checks");
            return;
        }
        if (args.SequenceEqual(["--claude-code"]))
        {
            ClaudeCodeChecks.Run(root).GetAwaiter().GetResult();
            AccountProviderChecks.Run();
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            ClaudeCodeChecks.RunUi(root);
            ClaudeCodeChecks.Launcher(root);
            Console.WriteLine("PASS Claude Code checks");
            return;
        }
        if (args.SequenceEqual(["--agent-teams"]))
        {
            AgentTeamsChecks.Run(root).GetAwaiter().GetResult();
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            E2E.AgentTeamsE2E.Run(root);
            Console.WriteLine("PASS agent teams checks");
            return;
        }
        if (args.SequenceEqual(["--claude-chat-host"]))
        {
            ClaudeChatChecks.Run(root).GetAwaiter().GetResult();
            Console.WriteLine("PASS Claude chat host checks");
            return;
        }
        if (args.SequenceEqual(["--closed-chat-views"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            ClaudeChatUiChecks.ClosedViewsCollectable();
            ClaudeChatUiChecks.ClosedRunningViewHasNoTimer();
            ClaudeChatUiChecks.ClosedChatForgetsLocalState();
            ClaudeChatUiChecks.ClosedTabsForgetWindowState(root);
            Console.WriteLine("PASS closed chat views are collectable");
            return;
        }
        if (args.SequenceEqual(["--memory-leaks"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            MemoryLeakChecks.Run(root);
            Console.WriteLine("PASS closed dialogs, tabs and chats leave nothing behind");
            return;
        }
        if (args.SequenceEqual(["--ui-errors"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            UiErrorChecks.Run(root);
            return;
        }
        if (args.SequenceEqual(["--chat-composer-narrow"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            ClaudeChatUiChecks.NarrowComposer();
            Console.WriteLine("PASS Chat composer in narrow panes");
            return;
        }
        if (args.SequenceEqual(["--claude-chat-ui"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            ClaudeChatUiChecks.InputHistoryMachine();
            ClaudeChatUiChecks.Run();
            ClaudeChatUiChecks.ResumeOfferDismiss();
            ClaudeChatUiChecks.Launcher(root);
            ClaudeChatUiChecks.ActivityMark();
            Console.WriteLine("PASS Claude chat UI checks");
            return;
        }
        if (args.SequenceEqual(["--chat-tool-files"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            ClaudeChatUiChecks.ToolFileLines();
            ClaudeChatUiChecks.ToolFileNames();
            Console.WriteLine("PASS chat tool file checks");
            return;
        }
        if (args.SequenceEqual(["--chat-mentions"]))
        {
            ChatMentionChecks.Run(root);
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            ClaudeChatUiChecks.MentionMenus();
            return;
        }
        if (args.SequenceEqual(["--chat-copy"]))
        {
            // Both run after the headless setup, as in the gate: the text checks must hold under the UI thread's context too.
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            ChatCopyChecks.Run();
            ChatCopyChecks.Menu();
            ChatCopyChecks.Notices();
            Console.WriteLine("PASS Chat copy whole conversation and notice text checks");
            return;
        }
        if (args.SequenceEqual(["--chat-outline"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            ClaudeChatUiChecks.StaleOutline();
            Console.WriteLine("PASS Chat outline checks");
            return;
        }
        if (args.SequenceEqual(["--chat-find"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            ClaudeChatUiChecks.FindInChat();
            ClaudeChatUiChecks.FindInLongChat();
            Console.WriteLine("PASS Find in Chat checks");
            return;
        }
        if (args.SequenceEqual(["--chat-chips"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            ClaudeChatUiChecks.RunChips(root);
            return;
        }
        if (args.SequenceEqual(["--terminal-signals"]))
        {
            TerminalHostChecks.Signals(root).GetAwaiter().GetResult();
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            TerminalSignalUiChecks.Run(root);
            return;
        }
        if (args.SequenceEqual(["--notifications"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            AwayNotificationChecks.Run(root);
            return;
        }
        if (args.SequenceEqual(["--blueprint-no-git"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            BlueprintWithoutGitChecks.Run(root);
            Console.WriteLine("PASS Blueprint without Git checks");
            return;
        }
        if (args.SequenceEqual(["--blueprint"]))
        {
            BlueprintChecks.Run(root).GetAwaiter().GetResult();
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            BlueprintChecks.RunUi(root);
            Console.WriteLine("PASS Blueprint checks");
            return;
        }
        if (args.SequenceEqual(["--shared-controls"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            SharedControlChecks.Run();
            return;
        }
        if (args.SequenceEqual(["--create-project"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            CreateProjectChecks.Run(root);
            return;
        }
        if (args.SequenceEqual(["--dialog-overlay"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            DialogOverlayChecks.Run(root);
            return;
        }
        if (args.SequenceEqual(["--agent-pane"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            AgentPaneChecks.Run(root);
            return;
        }
        if (args.SequenceEqual(["--agent-context"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            AgentContextChecks.Run();
            return;
        }
        if (args.SequenceEqual(["--pane-retarget"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            PaneRetargetChecks.Run(root);
            PaneRetargetChecks.InstructionSections();
            return;
        }
        if (args.SequenceEqual(["--pane-retention"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            PaneRetentionChecks.Run(root);
            return;
        }
        if (args.SequenceEqual(["--dock-input"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            DockInputChecks.Run(root);
            return;
        }
        if (args.SequenceEqual(["--spelling"]))
        {
            SpellingChecks.Run();
            return;
        }
        if (args.SequenceEqual(["--runtime-async"]))
        {
            RuntimeAsyncChecks.Run();
            return;
        }
        if (args.SequenceEqual(["--threading-gates"]))
        {
            ThreadingGateChecks.Run(CheckRoot.Root);
            return;
        }
        if (args.SequenceEqual(["--font-fallback"]))
        {
            FontFallbackChecks.Run();
            return;
        }
        if (args.Length is >= 1 and <= 3 && args[0] == "--memory-soak")
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            MemorySoak.Run(root, args.Length >= 2 ? int.Parse(args[1], System.Globalization.CultureInfo.InvariantCulture) : 12, args.Length == 3 ? args[2] : null);
            return;
        }
        if (args.SequenceEqual(["--memory-workload"]))
        {
            MemoryWorkloadMeasure.Run(root).GetAwaiter().GetResult();
            return;
        }
        if (args.SequenceEqual(["--gc-settings"]))
        {
            GcSettingsChecks.Run(root);
            return;
        }
        if (args.SequenceEqual(["--packaged"]))
        {
            PackagedApp.Run();
            PackagedBinaries.Run(root).GetAwaiter().GetResult();
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            PackagedPlugins.Run(root);
            return;
        }
        if (args.SequenceEqual(["--startup"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            StartupChecks.Run(root);
            Console.WriteLine("PASS startup");
            return;
        }
        if (args.SequenceEqual(["--scratch"]))
        {
            LayoutChecks.Run();
            ProjectChecks.Run(root).GetAwaiter().GetResult();
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            var e2e = Path.Combine(root, "upstream-e2e");
            E2E.TerminalChromeChecks.Run(e2e);
            E2E.WorkspaceTabsE2E.Run(e2e);
            E2E.MarkdownDocumentE2E.Run(e2e);
            E2E.LayoutE2E.Run(e2e);
            NavigationChecks.Run(root);
            StartupChecks.Run(root);
            DockInputChecks.Run(root);
            Console.WriteLine("PASS scratch");
            return;
        }
        if (args.SequenceEqual(["--review-plugin"]))
        {
            ReviewPluginChecks.Migration();
            LayoutChecks.Run();
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            ReviewPluginChecks.RunUi(Path.Combine(root, "review-plugin-e2e"));
            GitlessPaneChecks.Run(root);
            PaneRetentionChecks.Run(root);
            Console.WriteLine("PASS review plugin checks");
            return;
        }
        if (args.SequenceEqual(["--code-intelligence-plugin"]))
        {
            PluginHostChecks.CodeIntelligencePlugin(root).GetAwaiter().GetResult();
            Console.WriteLine("PASS code intelligence plugin checks");
            return;
        }
        if (args.SequenceEqual(["--welcome"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            E2E.WelcomeE2E.Run(root);
            Console.WriteLine("PASS Welcome checks");
            return;
        }
        if (args.SequenceEqual(["--new-workspace"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            E2E.NewWorkspaceShortcutE2E.Run(Path.Combine(root, "upstream-e2e"));
            E2E.NewWorkspaceE2E.Run(Path.Combine(root, "upstream-e2e"));
            Console.WriteLine("PASS new-workspace E2E checks");
            return;
        }
        if (args.SequenceEqual(["--github-tab-close"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            E2E.GitHubTabCloseE2E.Run(Path.Combine(root, "upstream-e2e"));
            return;
        }
        if (args.SequenceEqual(["--rail"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            E2E.CrossProjectTabsE2E.Run(Path.Combine(root, "upstream-e2e"));
            E2E.RailRetentionChecks.Run(Path.Combine(root, "upstream-e2e"));
            return;
        }
        if (args.SequenceEqual(["--switch-latency"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            E2E.SwitchLatencyChecks.Run(Path.Combine(root, "upstream-e2e"));
            return;
        }
        if (args.SequenceEqual(["--workspace-switch"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            E2E.WorkspaceSwitchProfile.Run(Path.Combine(root, "upstream-e2e"));
            return;
        }
        if (args.SequenceEqual(["--browser-pairing"]))
        {
            LocalBrowserConnectionChecks.RunPairing(root).GetAwaiter().GetResult();
            return;
        }
        if (args.SequenceEqual(["--local-browser-fixture"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            E2E.LocalBrowserApprovalFixture.Run(root);
            return;
        }
        if (args.SequenceEqual(["--local-browser-approval"]))
        {
            LocalBrowserConnectionChecks.RunHost(root).GetAwaiter().GetResult();
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            E2E.LocalBrowserApprovalE2E.Run(root);
            return;
        }
        if (args.SequenceEqual(["--serving"]))
        {
            HostListenerChecks.Run(root).GetAwaiter().GetResult();
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            E2E.HostServingE2E.Run(Path.Combine(root, "upstream-e2e"));
            return;
        }
        if (args.SequenceEqual(["--markdown-chunks"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            DrawnRenderingChecks.MarkdownChunks();
            DrawnRenderingChecks.MarkdownTableSpacing();
            return;
        }
        if (args.SequenceEqual(["--markdown-find"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            E2E.MarkdownFindE2E.Run(Path.Combine(root, "upstream-e2e"));
            return;
        }
        if (args.SequenceEqual(["--mermaid-stroke"]))
        {
            MermaidStrokeChecks.Run();
            return;
        }
        if (args.SequenceEqual(["--mermaid-render"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            MermaidRenderChecks.Run();
            return;
        }
        if (args.SequenceEqual(["--markdown-tables"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            MarkdownTableDiffChecks.Run();
            MarkdownMermaidDiffChecks.Run();
            return;
        }
        if (args.SequenceEqual(["--markdown-table-zoom"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            MarkdownTableZoomChecks.Run();
            return;
        }
        if (args.SequenceEqual(["--markdown-link-diffs"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            MarkdownLinkDiffChecks.Run();
            return;
        }
        if (args.SequenceEqual(["--markdown-images"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            MarkdownImageChecks.Run();
            return;
        }
        if (args.SequenceEqual(["--frontmatter"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            E2E.MarkdownDocumentE2E.FrontmatterEditing(Path.Combine(root, "upstream-e2e"));
            return;
        }
        if (args.SequenceEqual(["--markdown-link-layout"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            MarkdownSelectionChecks.LinkDiffLayout();
            return;
        }
        if (args.SequenceEqual(["--markdown-code"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            MarkdownSelectionChecks.CodeCopyLayout();
            return;
        }
        if (args.SequenceEqual(["--markdown-copy-link"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            var project = Directory.CreateDirectory(Path.Combine(root, "copy-link")).FullName;
            SelectionChecks.CopiesLinks(new LocalProjectAdapter(new ProjectServices(project)));
            return;
        }
        if (args.SequenceEqual(["--markdown"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            var e2e = Path.Combine(root, "upstream-e2e");
            E2E.MarkdownLinksE2E.Run(e2e);
            E2E.MarkdownAlertsE2E.Run(e2e);
            E2E.MarkdownDocumentE2E.Run(e2e);
            MarkdownHtmlTableChecks.Run();
            return;
        }
        if (args.SequenceEqual(["--plugin-json"]))
        {
            PluginJsonChecks.Run(root).GetAwaiter().GetResult();
            return;
        }
        if (args.SequenceEqual(["--onboarding"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            OnboardingChecks.Run(Path.Combine(root, "onboarding"));
            return;
        }
        if (args.SequenceEqual(["--plugins-settings"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            PluginsSettingsScrollChecks.Run(Path.Combine(root, "plugins-settings"));
            return;
        }
        if (args.SequenceEqual(["--settings"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            E2E.SettingsGitHubE2E.Run(Path.Combine(root, "upstream-e2e"));
            return;
        }
        if (args.SequenceEqual(["--branches"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            E2E.BranchListE2E.Run(Path.Combine(root, "upstream-e2e"));
            return;
        }
        if (args.SequenceEqual(["--workspace-delete"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            using (new E2E.IsolatedGit(Path.Combine(root, "workspace-delete-git")))
                E2E.WorkspaceResponsivenessE2E.DeleteOther(Path.Combine(root, "workspace-delete"));
            return;
        }
        if (args.SequenceEqual(["--workspaces"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            UiChecks.RunWorkspaceSuites(Path.Combine(root, "upstream-e2e"));
            Console.WriteLine("PASS workspace and project E2E checks");
            return;
        }
        if (args.SequenceEqual(["--submodules-ui"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            E2E.SubmodulesE2E.Run(root);
            Console.WriteLine("PASS submodule UI checks");
            return;
        }
        if (args.SequenceEqual(["--files-modes"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            E2E.FilesModesE2E.Run(root);
            Console.WriteLine("PASS Files modes checks");
            return;
        }
        if (args.SequenceEqual(["--changes"]))
        {
            ChangeChecks.Run(root).GetAwaiter().GetResult();
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            E2E.ChangesE2E.Run(Path.Combine(root, "upstream-e2e"));
            E2E.ChangesScopeE2E.Run(Path.Combine(root, "upstream-e2e"));
            Console.WriteLine("PASS Changes checks");
            return;
        }
        if (args.SequenceEqual(["--changes-revision-picker"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            E2E.ChangesScopeE2E.RevisionPicker(Path.Combine(root, "upstream-e2e"), E2E.ChangesFixture.Source ?? throw new InvalidOperationException("Set TEREDITOR_TEST_GIT_SOURCE."));
            Console.WriteLine("PASS Changes revision picker check");
            return;
        }
        if (args.SequenceEqual(["--changes-failed-action"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            E2E.ChangesScopeE2E.FailedActionWhileLoading(Path.Combine(root, "upstream-e2e"), E2E.ChangesFixture.Source ?? throw new InvalidOperationException("Set TEREDITOR_TEST_GIT_SOURCE."));
            Console.WriteLine("PASS Changes failed action check");
            return;
        }
        if (args.SequenceEqual(["--changes-menu"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            E2E.ChangesScopeE2E.FailedRead(root, E2E.ChangesFixture.Source ?? throw new InvalidOperationException("Set TEREDITOR_TEST_GIT_SOURCE."));
            Console.WriteLine("PASS Changes failed-read checks");
            return;
        }
        // Opt-in: the pinned omp itself (TEREDITOR_OMP_REAL_CLI, bun on PATH) against a fake provider, through a real terminal's IDE context address.
        if (args.SequenceEqual(["--omp-real"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            OmpChecks.RunUi(Path.Combine(root, "omp-real"), real: true);
            return;
        }
        if (args.SequenceEqual(["--omp"]))
        {
            OmpChecks.RunHost(root).GetAwaiter().GetResult();
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            OmpChecks.RunUi(Path.Combine(root, "omp-ui"));
            return;
        }
        if (args.SequenceEqual(["--antigravity"]))
        {
            Task.Run(() => AntigravityChecks.RunHost(Path.Combine(root, "antigravity"))).GetAwaiter().GetResult();
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            AntigravityChecks.RunUi(Path.Combine(root, "antigravity-ui"));
            return;
        }
        if (args.SequenceEqual(["--chat-start"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            ChatStartChecks.RunUi(Path.Combine(root, "chat-start"));
            return;
        }
        if (args.SequenceEqual(["--omp-extensions"]))
        {
            OmpExtensionsChecks.RunHost(Path.Combine(root, "omp-extensions")).GetAwaiter().GetResult();
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            OmpExtensionsChecks.RunUi(Path.Combine(root, "omp-extensions-ui"));
            return;
        }
        if (args.SequenceEqual(["--lsp-switch"]))
        {
            LspSwitchChecks.Run(root).GetAwaiter().GetResult();
            return;
        }
        if (args.SequenceEqual(["--agent-consistency"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            PiPackageChecks.Run(Path.Combine(root, "pi-packages"));
            AgentConsistencyChecks.Run();
            return;
        }
        if (args.SequenceEqual(["--agent-resume"]))
        {
            AgentResumeChecks.RunHost(Path.Combine(root, "agent-resume"));
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            AgentResumeChecks.RunUi(root);
            return;
        }
        if (args.SequenceEqual(["--runtimes-ui"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            RuntimesUiChecks.Run(Path.Combine(root, "runtimes-ui-run"));
            return;
        }
        if (args.SequenceEqual(["--providers-ui"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            ProvidersUiChecks.Run(Path.Combine(root, "providers-ui-run"));
            return;
        }
        if (args.SequenceEqual(["--openai"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            OpenAiChecks.Run(Path.Combine(root, "openai-run"));
            Console.WriteLine("PASS openai checks");
            return;
        }
        if (args.SequenceEqual(["--cloud-platforms"]))
        {
            CloudPlatformChecks.Run(root);
            Console.WriteLine("PASS cloud platforms checks");
            return;
        }
        if (args.SequenceEqual(["--providers"]))
        {
            ProvidersChecks.Run(root);
            Console.WriteLine("PASS providers checks");
            return;
        }
        if (args.SequenceEqual(["--pi"]))
        {
            PiChecks.Run(Path.Combine(root, "pi")).GetAwaiter().GetResult();
            PiTerminalChecks.RunHost(Path.Combine(root, "pi-terminal")).GetAwaiter().GetResult();
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            PiChecks.PackagesLayout();
            PiChecks.Account();
            PiChecks.ContextInsets();
            PiChecks.ContextRows();
            PiChecks.PaneLive(Path.Combine(root, "pi"));
            AgentUiChecks.PiPaneHeader();
            AgentUiChecks.PiSettings();
            AgentUiChecks.ManagedButtons();
            AgentUiChecks.PiPresentation();
            PiTerminalChecks.RunUi();
            AgentUiChecks.EffortPickers();
            PiChecks.ExtensionUiView();
            AccountProviderChecks.Run();
            Console.WriteLine("PASS Pi checks");
            return;
        }
        if (args.SequenceEqual(["--chat-commands"]))
        {
            Task.Run(ChatCommandChecks.Run).GetAwaiter().GetResult();
            return;
        }
        if (args.SequenceEqual(["--acp"]))
        {
            AcpChecks.SettingsText();
            AcpChecks.Run(Path.Combine(root, "acp")).GetAwaiter().GetResult();
            AcpCapabilitiesChecks.RunHost().GetAwaiter().GetResult();
            Task.Run(ChatCommandChecks.Run).GetAwaiter().GetResult();
            // No UI here, but the run above leaves the dispatcher's context on this thread: run off it, so every await finishes.
            Task.Run(() => AcpResumeChecks.Run(Path.Combine(root, "acp-resume"))).GetAwaiter().GetResult();
            Task.Run(() => AcpMcpServersChecks.Run(Path.Combine(root, "acp-mcp-servers"))).GetAwaiter().GetResult();
            Task.Run(() => AcpChildrenChecks.Run(Path.Combine(root, "acp-children"))).GetAwaiter().GetResult();
            // The chat view after a sign-in runs on the headless dispatcher the ACP UI cases set up, never inside the async run above.
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            AcpSignInChecks.RunUi(Path.Combine(root, "acp"));
            ClaudeChatUiChecks.FailureDetails();
            Console.WriteLine("PASS ACP failure details: the banner's Details shows the whole text");
            AcpChecks.DetailPages();
            AcpChecks.RunsLine();
            AcpChecks.RowMenus();
            AcpChecks.RegistryRefresh();
            AcpChecks.ServedAgents();
            Task.Run(() => AcpChecks.ServedRemoval(Path.Combine(root, "acp-served"))).GetAwaiter().GetResult();
            AcpCapabilitiesChecks.RunUi(root);
            AcpChildrenChecks.RunUi(root);
            AcpChildrenChecks.Attention();
            Console.WriteLine("PASS ACP checks");
            return;
        }
        if (args.SequenceEqual(["--acp-mcp-sign-in"]))
        {
            Task.Run(() => AcpMcpSignInChecks.Run(Path.Combine(root, "acp-mcp-sign-in"))).GetAwaiter().GetResult();
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            AcpMcpSignInChecks.RunUi();
            return;
        }
        if (args.SequenceEqual(["--freehand"]))
        {
            Task.Run(() => FreehandChecks.Run(Path.Combine(root, "freehand"))).GetAwaiter().GetResult();
            return;
        }
        if (args.SequenceEqual(["--air-gateway"]))
        {
            AirGatewayChecks.Run(root).GetAwaiter().GetResult();
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            AirGatewayChecks.RunUi(root);
            return;
        }
        if (args.SequenceEqual(["--host-launch"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            HostLaunchChecks.RunUi();
            return;
        }
        if (args.SequenceEqual(["--segmented"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            SegmentedChecks.RunUi();
            return;
        }
        if (args.SequenceEqual(["--large-file-open"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            LargeFileOpenChecks.Run();
            return;
        }
        if (args is ["--large-file-open-report", ..])
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            LargeFileOpenChecks.Report([.. args.Skip(1).Select(int.Parse)]);
            return;
        }
        if (args.SequenceEqual(["--button-centering"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            ButtonCenteringChecks.RunUi();
            return;
        }
        if (args.SequenceEqual(["--number-box-centering"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            NumberBoxCenteringChecks.RunUi();
            return;
        }
        if (args.SequenceEqual(["--section-headers"]))
        {
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            SectionHeaderAlignmentChecks.RunUi(root);
            return;
        }
        if (args.SequenceEqual(["--tailscale"]))
        {
            TailscaleChecks.Run(root).GetAwaiter().GetResult();
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().AfterSetup(HostHotkeys.Apply).SetupWithoutStarting();
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            TailscaleChecks.RunUi(root);
            return;
        }
        if (args.SequenceEqual(["--headscale"]))
        {
            // Opt-in and slow: never a gate case. Needs `dotnet run --file scripts/build-headscale-test.cs`.
            try { HeadscaleChecks.Run(root).GetAwaiter().GetResult(); }
            finally { Directory.Delete(root, true); }
            return;
        }
        Gate.Case("packaged-app", PackagedApp.Run);
        Gate.Case("packaged-binaries", () => PackagedBinaries.Run(root).GetAwaiter().GetResult());
        Gate.Case("gc-settings", () => GcSettingsChecks.Run(root));
        Gate.Case("spelling", () => SpellingChecks.Run());
        Gate.Case("boundaries", () => BoundaryChecks.Run(root));
        Gate.Case("action-icons", ActionIconChecks.Run);
        Gate.Case("zig-deps", () => ZigDepsChecks.Run());
        Gate.Case("lock-script", () => LockScriptChecks.Run());
        Gate.Case("run-file", RunFileChecks.Run);
        Gate.Case("check-root", CheckRootChecks.Run);
        Gate.Case("runner", () => RunnerChecks.Run(root));
        Gate.Case("results", () => ResultsChecks.Run(root));
        Gate.Case("layout", LayoutChecks.Run);
        Gate.Case("workspace-creator", () => WorkspaceCreatorChecks.Run(root));
        Gate.Case("scintilla-core", ScintillaCore.ScintillaCoreChecks.Run);
        Gate.Case("quit-confirmation", QuitConfirmationChecks.Run);
        Gate.Case("android-client", () => AndroidClientChecks.Run(root));
        Gate.Case("open-world", CheckOpenWorld);
        Gate.Case("websocket-flow", () => WebSocketFlowChecks.Run().GetAwaiter().GetResult());
        Gate.Case("rpc-codec", () => RpcCodecChecks.Run(update: false));
        Gate.Case("plugin-channel", () => PluginChannelChecks.Run().GetAwaiter().GetResult());
        Gate.Case("plugin-crossing", () => PluginCrossingChecks.Run().GetAwaiter().GetResult());
        Gate.Case("persisted-json", () => PersistedJsonChecks.Run(root, update: false).GetAwaiter().GetResult());
        Gate.Case("browser-transport", () => BrowserTransportChecks.Run(root).GetAwaiter().GetResult());
        Gate.Case("context-consent", () => AirContextChecks.Run(root).GetAwaiter().GetResult());
        Gate.Case("air-context-lifecycle", () => AirContextChecks.Lifecycle(root).GetAwaiter().GetResult());
        Gate.Case("air-context-migration", () => AirContextChecks.Migration(root).GetAwaiter().GetResult());
        Gate.Case("air-context-project", () => AirContextChecks.ProjectScope(root).GetAwaiter().GetResult());
        Gate.Case("global-jvm-provider", () => GlobalJvmProviderChecks.Run(root).GetAwaiter().GetResult());

        Gate.Case("managed-language-servers", () => ManagedLanguageChecks.Run(root).GetAwaiter().GetResult());
        Gate.Case("managed-runtimes", () => ManagedRuntimeChecks.Run(root));
        Gate.Case("project-toml", ProjectTomlChecks.Run);
        Gate.Case("project-language-file", () => ProjectLanguageFileChecks.Run(root).GetAwaiter().GetResult());
        Gate.Case("project-language-autostart", () => ProjectLanguageAutostartChecks.Run(root).GetAwaiter().GetResult());
        Gate.Case("language-services", () => LanguageChecks.Run(root).GetAwaiter().GetResult(), slow: true);
        Gate.Case("mcp-resources", () => McpResourceChecks.Run().GetAwaiter().GetResult());
        Gate.Case("intellij-license", () => IntelliJLicenseChecks.Run().GetAwaiter().GetResult());
        Gate.Case("settings-terms-status", IntelliJLicenseChecks.TermsStatus);
        Gate.Case("intellij-license-mount", () => IntelliJLicenseMountChecks.Run(root));
        Gate.Case("intellij-maven", () => IntelliJMavenChecks.Run(root));
        Gate.Case("language-stall", LanguageStallChecks.Run);
        Gate.Case("language-catalog", () => LanguageCatalogChecks.Run(root).GetAwaiter().GetResult());
        Gate.Case("language-on-demand", () => { LanguageOnDemandChecks.Run(root).GetAwaiter().GetResult(); LanguageOnDemandChecks.Lifetime(root).GetAwaiter().GetResult(); LanguageFreshnessChecks.Run(root).GetAwaiter().GetResult(); LanguageOnDemandChecks.CloneWait(root).GetAwaiter().GetResult(); EditDiagnosticsChecks.Run(root).GetAwaiter().GetResult(); }, slow: true);
        Gate.Case("language-refactoring", () => LanguageRefactoringChecks.Run(root).GetAwaiter().GetResult(), slow: true);
        Gate.Case("language-exit", () => LanguageExitChecks.Run(root).GetAwaiter().GetResult(), slow: true);
        Gate.Case("language-limits", () => LanguageLimitChecks.Run(root).GetAwaiter().GetResult(), slow: true);
        Gate.Case("hosts", () => CheckHosts(root).GetAwaiter().GetResult());
        Gate.Case("terminal-commit-links", () => TerminalCommitLinkChecks.Run(root).GetAwaiter().GetResult());
        Gate.Case("terminal-links", () => TerminalFileLinkChecks.Run(root).GetAwaiter().GetResult());
        Gate.Case("pty-output-allocations", () => { if (!OperatingSystem.IsWindows()) PtyOutputAllocationChecks.Run(root, TimeSpan.FromSeconds(5), remote: false).GetAwaiter().GetResult(); });
        Gate.Case("loopback-terminals", () => LoopbackTerminalChecks.Run().GetAwaiter().GetResult());
        Gate.Case("terminal-memory-guard", () => TerminalMemoryGuardChecks.Run(root).GetAwaiter().GetResult());
        Gate.Case("terminal-hosts", () => TerminalHostChecks.Run(root).GetAwaiter().GetResult());
        Gate.Case("missing-projects", () => MissingProjectChecks.Run(root).GetAwaiter().GetResult());
        Gate.Case("idle-git", () => IdleGitChecks.Run(root).GetAwaiter().GetResult());
        Gate.Case("deleted-folders", () => DeletedFolderChecks.Run(root).GetAwaiter().GetResult());
        Gate.Case("shell-integration", () => ShellIntegrationChecks.RunHost(root).GetAwaiter().GetResult());
        Gate.Case("windows-host", () => WindowsChecks.RunHost(root).GetAwaiter().GetResult());
        Gate.Case("processes", () => ProcessesChecks.Run(root).GetAwaiter().GetResult());
        Gate.Case("runtimes", () => RuntimesChecks.Run(root).GetAwaiter().GetResult());
        Gate.Case("owned-processes", () => OwnedProcessChecks.Run(root).GetAwaiter().GetResult());
        Gate.Case("workspace-tools", () => WorkspaceToolChecks.Run(root).GetAwaiter().GetResult());
        Gate.Case("agent-launch-origins", AgentLaunchChecks.RunHost);
        Gate.Case("agent-launch-contributions", AgentLaunchContributionChecks.Run);
        Gate.Case("file-drop-host", () => FileDropChecks.Host(root).GetAwaiter().GetResult());
        Gate.Case("projects", () => ProjectChecks.Run(root).GetAwaiter().GetResult());
        Gate.Case("github", () => PullRequestChecks.Run(root).GetAwaiter().GetResult());
        Gate.Case("branch-status", () => BranchStatusChecks.Run(root).GetAwaiter().GetResult());
        Gate.Case("changes", () => ChangeChecks.Run(root).GetAwaiter().GetResult());
        Gate.Case("content", () => ContentChecks.Run(root).GetAwaiter().GetResult());
        Gate.Case("state", () => StateChecks.Run(root).GetAwaiter().GetResult());
        Gate.Case("file-saving", () => FileSavingChecks.Run(root).GetAwaiter().GetResult());
        Gate.Case("process", () => ProcessChecks.Run(root).GetAwaiter().GetResult());
        Gate.Case("workspace-clone", () => WorkspaceCloneChecks.Run(root).GetAwaiter().GetResult());
        Gate.Case("git-host", () => GitHostChecks.Run(root).GetAwaiter().GetResult());
        Gate.Case("tereditor-exclude", () => TereditorExcludeChecks.Host(root).GetAwaiter().GetResult());
        Gate.Case("registry", () => WorkspaceRegistryChecks.Run(root).GetAwaiter().GetResult());
        Gate.Case("watcher-hygiene", () => WatcherHygieneChecks.Run(root).GetAwaiter().GetResult());
        Gate.Case("watchers", () => WatchChecks.Run(root).GetAwaiter().GetResult());
        Gate.Case("reconnect", () => ReconnectChecks.Run(root).GetAwaiter().GetResult());
        Gate.Case("host-state", () => StateStoreChecks.Run(root).GetAwaiter().GetResult());
        Gate.Case("project-paths", () => ProjectPathChecks.Run(root).GetAwaiter().GetResult());
        Gate.Case("air-gateway", () => AirGatewayChecks.Run(root).GetAwaiter().GetResult());
        Gate.Case("tailscale", () => TailscaleChecks.Run(root).GetAwaiter().GetResult());
        Gate.Case("local-browser-approval", () => LocalBrowserConnectionChecks.RunHost(root).GetAwaiter().GetResult());
        Gate.Case("browser-pairing", () => LocalBrowserConnectionChecks.RunPairing(root).GetAwaiter().GetResult());
        Gate.Case("host-listener", () => HostListenerChecks.Run(root).GetAwaiter().GetResult());
        Gate.Case("plugin-host", () => PluginHostChecks.Run(root).GetAwaiter().GetResult());
        Gate.Case("code-intelligence-plugin", () => PluginHostChecks.CodeIntelligencePlugin(root).GetAwaiter().GetResult());
        Gate.Case("review-plugin", () => ReviewPluginChecks.Migration());
        Gate.Case("blueprint", () => BlueprintChecks.Run(root).GetAwaiter().GetResult());
        Gate.Case("claude-code", () => ClaudeCodeChecks.Run(root).GetAwaiter().GetResult());
        Gate.Case("claude-chat-host", () => ClaudeChatChecks.Run(root).GetAwaiter().GetResult());
        Gate.Case("DiscordChecks-RunHostAsync", () => DiscordChecks.RunHostAsync(root).GetAwaiter().GetResult());
        Gate.Case("BranchGraphChecks-RunHostAsync", () => BranchGraphChecks.RunHostAsync(root).GetAwaiter().GetResult());
        Gate.Case("VisualizeChecks-Host", () => VisualizeChecks.Host(root).GetAwaiter().GetResult());
        Gate.Case("FileIconsChecks-Host", () => FileIconsChecks.Host(root).GetAwaiter().GetResult());
        Gate.Case("codex-host", () => CodexChecks.RunHost(root).GetAwaiter().GetResult());
        Gate.Case("omp-host", () => OmpChecks.RunHost(Path.Combine(root, "omp")).GetAwaiter().GetResult());
        Gate.Case("providers", () => ProvidersChecks.Run(root));
        Gate.Case("cloud-platforms", () => CloudPlatformChecks.Run(Path.Combine(root, "cloud-platforms")));
        Gate.Case("acp", () =>
        {
            AcpChecks.Run(Path.Combine(root, "acp")).GetAwaiter().GetResult();
            AcpChecks.DetailPages();
            AcpChecks.RunsLine();
            AcpChecks.RowMenus();
            AcpChecks.RegistryRefresh();
            AcpChecks.ServedAgents();
            Task.Run(() => AcpChecks.ServedRemoval(Path.Combine(root, "acp-served"))).GetAwaiter().GetResult();
        });
        Gate.Case("pi", () =>
        {
            PiChecks.Run(Path.Combine(root, "pi")).GetAwaiter().GetResult();
            PiTerminalChecks.RunHost(Path.Combine(root, "pi-terminal")).GetAwaiter().GetResult();
        });
        Gate.Case("account-providers", () => AccountProviderChecks.Run());
        Gate.Case("workspace-watch", () => WorkspaceWatchChecks.Run(root).GetAwaiter().GetResult());
        UiChecks.Run(root);
        Gate.Case("resources", () => ResourceChecks.Run(root));
        Gate.Case("markdown-table-diffs", MarkdownTableDiffChecks.Run);
        Gate.Case("markdown-mermaid-diffs", MarkdownMermaidDiffChecks.Run);
        Gate.Case("mermaid-stroke", MermaidStrokeChecks.Run);
        Gate.Case("mermaid-render", MermaidRenderChecks.Run);
        Gate.Case("markdown-images", MarkdownImageChecks.Run);
        Gate.Case("markdown-html-tables", MarkdownHtmlTableChecks.Run);
        Gate.Case("markdown-table-zoom", MarkdownTableZoomChecks.Run);
        Gate.Case("drawn-rendering", DrawnRenderingChecks.Run);
        Gate.Case("design", () => Design.DesignChecks.Run(write: false));
        Gate.Case("design-roles", () => { Design.RoleChecks.Run(); Design.OptionCardChecks.Run(); });
        Gate.Case("tailscale-ui", () => TailscaleChecks.RunUi(root));
        Gate.Case("button-centering", ButtonCenteringChecks.RunUi);
        Gate.Case("host-launch", HostLaunchChecks.RunUi);
        Gate.Case("number-box-centering", NumberBoxCenteringChecks.RunUi);
        Gate.Case("section-headers", () => SectionHeaderAlignmentChecks.RunUi(root));
        Gate.Case("air-gateway-ui", () => AirGatewayChecks.RunUi(root));
        Gate.Case("openai", () => OpenAiChecks.Run(Path.Combine(root, "openai-run")));
        Gate.Case("providers-ui", () => ProvidersUiChecks.Run(Path.Combine(root, "providers-ui-run")));
        Gate.Case("runtimes-ui", () => RuntimesUiChecks.Run(Path.Combine(root, "runtimes-ui-run")));
        Gate.Case("language-limits-ui", () => LanguageLimitChecks.Ui(root));
        Gate.Case("intellij-license-ui", () => IntelliJLicenseChecks.Ui(root));
        Gate.Case("settings-terms-ui", () => IntelliJLicenseChecks.SettingsTerms(root));
        Gate.Case("plugin-ui", () => PluginUiChecks.Run(root));
        Gate.Case("plugin-isolated-ui", () => PluginIsolatedUIChecks.Run(root));
        Gate.Case("plugin-surface", () => PluginSurfaceChecks.Run(root));
        Gate.Case("plugin-surface-remote", () => PluginSurfaceRemoteChecks.Run(root));
        Gate.Case("file-drop-ui", () => FileDropChecks.WorkbenchDrops(root));
        Gate.Case("file-drop-gestures", FileDropChecks.Gestures);
        Gate.Case("file-manager", FileManagerChecks.Run);
        Gate.Case("file-reveal-ui", () => E2E.FileRevealE2E.Run(root));
        Gate.Case("listing-git-stall", () => Task.Run(() => ListingGitStallChecks.Run(root)).GetAwaiter().GetResult());
        Gate.Case("files-modes-ui", () => E2E.FilesModesE2E.Run(root));
        Gate.Case("plain-folder-panes", () => E2E.PlainFolderPanesE2E.Run(root));
        Gate.Case("file-actions", () => FileActionChecks.Run(root));
        Gate.Case("review-plugin-ui", () => ReviewPluginChecks.RunUi(Path.Combine(root, "review-plugin-e2e")));
        Gate.Case("blueprint-ui", () => BlueprintChecks.RunUi(root));
        Gate.Case("claude-code-ui", () => ClaudeCodeChecks.RunUi(root));
        Gate.Case("workspace-emigrate", () => { if (!OperatingSystem.IsWindows()) ClaudeCodeChecks.Emigrate(root); });
        Gate.Case("chat-input-history", ClaudeChatUiChecks.InputHistoryMachine);
        Gate.Case("claude-chat-ui", ClaudeChatUiChecks.RunSurfaces);
        Gate.Case("DiscordChecks-RunUi", () => DiscordChecks.RunUi(root));
        Gate.Case("PdfPreviewChecks-Run", () => PdfPreviewChecks.Run(root));
        Gate.Case("ui-errors", () => UiErrorChecks.Run(root));
        Gate.Case("epub-reader", () => EpubChecks.Run(root));
        Gate.Case("environment", () => EnvironmentChecks.RunBlocking(root));
        Gate.Case("BranchGraphChecks-RunUi", () => BranchGraphChecks.RunUi(root));
        Gate.Case("FileIconsChecks-UiChecks", () => FileIconsChecks.UiChecks(root));
        Gate.Case("codex-ui", () => E2E.CodexE2E.Run(root));
        Gate.Case("omp-ui", () => OmpChecks.RunUi(Path.Combine(root, "omp-ui")));
        Gate.Case("away-notifications", () => AwayNotificationChecks.Run(root));
        Gate.Case("terminal-signals-ui", () => TerminalSignalUiChecks.Run(root));
        Gate.Case("plugin-watch", () => PluginWatchChecks.Run(root));
        Gate.Case("visualize-ui", () => E2E.VisualizeE2E.Run(root));
        Gate.Case("visualize-selection", VisualizeSelectionChecks.Run);
        // Cases for modes that had no gate case, appended so no earlier case changes its shard. CiCoverageChecks pins every mode to a case, a CI job or an exemption.
        // Placed in triples (shard 3, 1, 2) by the cost the CI timings show: shard 1 already carries claude-chat-ui (20 minutes), so it gets the cheap ones; the heavy ones go to shard 2.
        // These run after UiChecks.Run has started the headless Avalonia app on this thread, so an async host check runs through RunPumped: blocking on it here would deadlock whatever it posts to the dispatcher.
        // The Metal renderers of --terminal-links open a real window (see --native-terminal-links), so terminal-links-ui leaves them out.
        Gate.Case("lsp-settings", () => LanguageChecks.SettingsChecks(root), slow: true);
        Gate.Case("agent-session-ownership", () => RunPumped(() => AgentSessionOwnershipChecks.Run(root)));
        Gate.Case("documents", () => ResourceChecks.RunDocuments(root));
        Gate.Case("claude-code-launcher", () => ClaudeCodeChecks.Launcher(root));
        Gate.Case("forge", () => ForgeChecks.Run(root));
        Gate.Case("github-browser", () => { RunPumped(GitHubBrowserChecks.Run); GitHubBrowserChecks.RunUi(); GitHubActionsChecks.RunSweep(); GitHubBrowserChecks.RunTabIcon(root); GitHubBrowserChecks.RunTabMenu(root); });
        Gate.Case("workspace-switch", () => E2E.WorkspaceSwitchProfile.Run(Path.Combine(root, "upstream-e2e")));
        Gate.Case("agent-pane", () => AgentPaneChecks.Run(root));
        Gate.Case("pane-retarget", () => { PaneRetargetChecks.Run(root); PaneRetargetChecks.InstructionSections(); });
        Gate.Case("pi-pane", () => { PiChecks.PaneLive(Path.Combine(root, "pi")); AgentUiChecks.PiPaneHeader(); AgentUiChecks.PiSettings(); AgentUiChecks.ManagedButtons(); AgentUiChecks.PiPresentation(); PiTerminalChecks.RunUi(); });
        Gate.Case("agent-effort-pickers", AgentUiChecks.EffortPickers);
        Gate.Case("agent-context", AgentContextChecks.Run);
        Gate.Case("content-ui", () => ContentChecks.RunUi(root));
        Gate.Case("claude-chat-e2e", () => { ClaudeChatE2E.TabClicks(root); ClaudeChatE2E.Run(root); ClaudeChatE2E.AgentPane(root); ClaudeChatE2E.StartWork(root); ClaudeChatDraftE2E.Run(root); });
        Gate.Case("codex-terminals", () => E2E.CodexE2E.RunTerminals(root));
        Gate.Case("workspace-views", WorkspaceViewChecks.Run);
        Gate.Case("headless", () => RunPumped(() => HeadlessChecks.Run(root)));
        Gate.Case("menu-layout-real", () =>
        {
            var menuRoot = CheckRoot.Create("menu-layout-real");
            Directory.CreateDirectory(menuRoot);
            File.WriteAllText(Path.Combine(menuRoot, "notes.txt"), "n");
            MenuLayoutChecks.RealFileMenu(menuRoot);
            MenuLayoutChecks.GroupAndReveal(menuRoot);
            SubmenuPlacementChecks.Run(overlay: true);
        });
        Gate.Case("tab-names", TabNameChecks.Run);
        Gate.Case("rename-follows", () => E2E.FilesE2E.RenameFollows(root));
        Gate.Case("lsp-dependencies", () => LanguageDependencyChecks.Run(root), slow: true);
        Gate.Case("ci-coverage", CiCoverageChecks.Run);
        Gate.Case("plugins-settings", () => PluginsSettingsScrollChecks.Run(Path.Combine(root, "plugins-settings")));
        Gate.Case("dialog-overlay", () => DialogOverlayChecks.Run(root));
        Gate.Case("closed-chat-tabs", () => ClaudeChatUiChecks.ClosedTabsForgetWindowState(root));
        Gate.Case("editor-settings", () => EditorSettingsChecks.Run(root));
        Gate.Case("terminal-links-ui", () => { GhosttySkiaChecks.CheckUnderlinesBeforeFrame(); GhosttySkiaChecks.CheckEditedLineKeepsUnderlines(); GhosttySkiaChecks.CheckFailedBadgesFollowContent(); TerminalFileLinkChecks.RunUi(root); TerminalFileLinkChecks.RunWorkbench(root); EditorWorkbenchChecks.FileLinkPosition(root); EditorWorkbenchChecks.FileLinkJsonPosition(root); });
        Gate.Case("plugin-json", () => RunPumped(() => PluginJsonChecks.Run(root)));
        Gate.Case("keymap", () => { KeymapChecks.Model(); RunPumped(() => KeymapChecks.Host(root)); KeymapChecks.Runtime(root); KeymapChecks.Page(root); KeymapChecks.BrowserPlatform(root); KeymapChecks.PluginActions(root); });
        // The rest of the Claude chat UI checks, split off claude-chat-ui (20 minutes on CI, nearly all of shard 1's overrun) onto shards 2, 3 and 1, in that order (ordinals 286, 287, 288).
        Gate.Case("claude-chat-ui-transcript", () => { ClaudeChatUiChecks.RunTranscript(); ClaudeChatUiChecks.ResumeOfferDismiss(); ClaudeChatUiChecks.Launcher(root); });
        Gate.Case("claude-chat-ui-composer", ClaudeChatUiChecks.RunComposer);
        Gate.Case("claude-chat-ui-menus", () => { ClaudeChatUiChecks.PlusMenuAlignment(); ClaudeChatUiChecks.ActivityMark(); });
        Gate.Case("runtime-async", RuntimeAsyncChecks.Run);
        Gate.Case("font-fallback", FontFallbackChecks.Run);
        Gate.Case("threading-races", () => ThreadingRaces.Run(root, null, gate: true));
        Gate.Case("chat-chips", () => ClaudeChatUiChecks.RunChips(root));
        Gate.Case("chat-lifecycle", ChatLifecycleChecks.Run);
        Gate.Case("threading-gates", () => ThreadingGateChecks.Run(root));
        Gate.Case("markdown-link-diffs", MarkdownLinkDiffChecks.Run);
        Gate.Case("mise-lock", () => MiseLockChecks.Run());
        Gate.Case("acp-sign-in-ui", () => AcpSignInChecks.RunUi(Path.Combine(root, "acp")));
        Gate.Case("terminal-focus", () => E2E.TerminalFocusE2E.Run(Path.Combine(root, "upstream-e2e")));
        Gate.Case("setting-words", SettingWordsChecks.Run);
        Gate.Case("review-toolbar", () => { ChangesReviewToolbarChecks.CheckBoxIndicators(); ChangesReviewToolbarChecks.Toolbar(); ChangesReviewToolbarChecks.Outline(); ChangesReviewToolbarChecks.OutlineTree(); ChangesReviewToolbarChecks.OutlineCounts(); ChangesReviewToolbarChecks.OutlineResize(); });
        Gate.Case("onboarding", () => OnboardingChecks.Run(Path.Combine(root, "onboarding")));
        // The host half runs on the pool: after the headless setup an await on this thread would wait on a dispatcher nobody pumps.
        Gate.Case("omp-extensions", () =>
        {
            Task.Run(() => OmpExtensionsChecks.RunHost(Path.Combine(root, "omp-extensions"))).GetAwaiter().GetResult();
            OmpExtensionsChecks.RunUi(Path.Combine(root, "omp-extensions-ui"));
        });
        Gate.Case("state-change-waits", () => StateWaitChecks.Run(root));
        Gate.Case("memory-switches", () => MemorySwitchChecks.Run(root));
        Gate.Case("agent-consistency", () => { PiPackageChecks.Run(Path.Combine(root, "pi-packages")); AgentConsistencyChecks.Run(); });
        Gate.Case("diff-width", DiffWidthChecks.Run);
        Gate.Case("a2ui-conformance", A2uiConformanceChecks.Run);
        Gate.Case("a2ui-render", A2uiRenderChecks.Run);
        Gate.Case("a2ui-plugin", () => { A2uiPluginChecks.RunHost(root); A2uiPluginChecks.RunUi(); E2E.A2uiToggleE2E.Run(root); });
        // Last, so no earlier case changes shard (cases go to shards by ordinal).
        Gate.Case("memory-leaks", () => MemoryLeakChecks.Run(root));
        Gate.Case("acp-capabilities", () => { AcpCapabilitiesChecks.RunHost().GetAwaiter().GetResult(); AcpCapabilitiesChecks.RunUi(root); });
        Gate.Case("path-drop", () => ClaudeChatUiChecks.PathDrops(root));
        Gate.Case("agent-teams", () => RunPumped(() => AgentTeamsChecks.Run(root)));
        Gate.Case("agent-teams-ui", () => E2E.AgentTeamsE2E.Run(root));
        Gate.Case("disk-changes", () => DiskChangeChecks.Run(root));
        Gate.Case("chat-mentions", () => ChatMentionChecks.Run(root));
        // New cases go after the last one, so no earlier case changes shard (cases go to shards by ordinal).
        // The host half runs on the pool: after the headless setup an await on this thread would wait on a dispatcher nobody pumps.
        Gate.Case("git-events", () => Task.Run(() => GitEventChecks.RunAsync(root)).GetAwaiter().GetResult());
        Gate.Case("git-events-ui", () => GitEventChecks.RunUi(root));
        Gate.Case("a2ui-submit", A2uiSubmitChecks.Run);
        Gate.Case("agent-resume", () => { AgentResumeChecks.RunHost(Path.Combine(root, "agent-resume")); AgentResumeChecks.RunUi(root); });
        Gate.Case("chat-copy", () => { ChatCopyChecks.Run(); ChatCopyChecks.Menu(); ChatCopyChecks.Notices(); });
        Gate.Case("acp-mcp-servers", () => Task.Run(() => AcpMcpServersChecks.Run(Path.Combine(root, "acp-mcp-servers"))).GetAwaiter().GetResult());
        Gate.Case("diff-lsp", () => DiffLanguageChecks.Run(root));
        // Off the dispatcher's context, as in the --acp mode, so every await finishes.
        Gate.Case("acp-resume", () => Task.Run(() => AcpResumeChecks.Run(Path.Combine(root, "acp-resume"))).GetAwaiter().GetResult());
        Gate.Case("acp-children", () => Task.Run(() => AcpChildrenChecks.Run(Path.Combine(root, "acp-children"))).GetAwaiter().GetResult());
        Gate.Case("acp-children-ui", () => { AcpChildrenChecks.RunUi(root); AcpChildrenChecks.Attention(); });
        Gate.Case("window-release", () => WindowReleaseChecks.Run(root));
        Gate.Case("gitea", () => { RunPumped(GiteaChecks.RunHost); GiteaChecks.RunUi(); });
        Gate.Case("chat-commands", () => Task.Run(ChatCommandChecks.Run).GetAwaiter().GetResult());
        Gate.Case("chat-find", () => { ClaudeChatUiChecks.FindInChat(); ClaudeChatUiChecks.FindInLongChat(); });
        Gate.Case("freehand", () => Task.Run(() => FreehandChecks.Run(Path.Combine(root, "freehand"))).GetAwaiter().GetResult());
        Gate.Case("review-mode", ChangesReviewModeChecks.Run);
        Gate.Case("segmented", SegmentedChecks.RunUi);
        Gate.Case("chat-outline", ClaudeChatUiChecks.StaleOutline);
        Gate.Case("developer-mode", () => DeveloperModeChecks.Run(root));
        Gate.Case("plugin-shared-frames", () => PluginSharedFramesChecks.Run(root));
        Gate.Case("plugin-stress", () => PluginStressChecks.Run(root));
        Gate.Case("image-checks", () => ImageChecks.Run(root));
        Gate.Case("tool-path", () => { Task.Run(() => ToolPathChecks.Run(root)).GetAwaiter().GetResult(); ToolPathChecks.Ui(root); });
        Gate.Case("tailscale-settings", () => TailscaleSettingsChecks.Run(root));
        Gate.Case("terminal-wrapped-links", () => { TerminalWrappedLinkChecks.Run(root); TerminalWrappedLinkChecks.RunRoute(root); });
        Gate.Case("large-file-open", LargeFileOpenChecks.Run);
        Gate.Case("plugin-demo", () => PluginDemoChecks.Run(root));
        Gate.Case("acp-mcp-sign-in", () => { Task.Run(() => AcpMcpSignInChecks.Run(Path.Combine(root, "acp-mcp-sign-in"))).GetAwaiter().GetResult(); AcpMcpSignInChecks.RunUi(); });
        Gate.Case("lsp-switch", () => Task.Run(() => LspSwitchChecks.Run(root)).GetAwaiter().GetResult());
        Gate.Case("companion-header", CompanionHeaderChecks.Run);
        Gate.Case("menu-placement", MenuPlacementChecks.Run);
        Gate.Case("visualize-pane", VisualizePaneChecks.Run);
        Gate.Case("air-context-off", () => Task.Run(() => AirContextChecks.OffSwitches(root)).GetAwaiter().GetResult());
        Gate.Case("agent-refresh", RefreshButtonChecks.Run);
        Gate.Case("antigravity", () => Task.Run(() => AntigravityChecks.RunHost(Path.Combine(root, "antigravity"))).GetAwaiter().GetResult());
        Gate.Case("antigravity-ui", () => AntigravityChecks.RunUi(Path.Combine(root, "antigravity-ui")));
        Gate.Case("companion-layout", CompanionLayoutChecks.Run);
        Gate.Case("visualize-choice", VisualizeChoiceChecks.Run);
        Gate.Case("two-forges", () => { Task.Run(() => TwoForgesChecks.RunHost(root)).GetAwaiter().GetResult(); TwoForgesChecks.RunUi(); });
        Gate.Case("forge-sign-in", () => { RunPumped(ForgeSignInChecks.RunHost); ForgeSignInChecks.RunUi(); });
        Gate.Case("submodules", () => Task.Run(() => SubmoduleChecks.Run(root)).GetAwaiter().GetResult());
        Gate.Case("submodules-ui", () => E2E.SubmodulesE2E.Run(root));
        Gate.Case("agent-sign-in", () => { RunPumped(AgentSignInChecks.RunHost); AgentSignInChecks.RunUi(); });
        Gate.Case("agent-skills", () => { RunPumped(() => AgentSkillChecks.RunHost(Path.Combine(root, "agent-skills"))); AgentSkillChecks.RunUi(Path.Combine(root, "agent-skills-ui")); });
        Gate.Case("plugin-sandbox", () => Task.Run(() => PluginSandboxChecks.Run(root)).GetAwaiter().GetResult());
        Gate.Case("global-tabs", () => Task.Run(() => GlobalTabsChecks.RunHost(Path.Combine(root, "global-tabs"))).GetAwaiter().GetResult());
        Gate.Case("global-tabs-ui", () => GlobalTabsChecks.RunUi(Path.Combine(root, "global-tabs-ui")));
        Gate.Case("memory-log", () => MemoryLogChecks.Run(root));
        Gate.Case("chat-start", () => ChatStartChecks.RunUi(Path.Combine(root, "chat-start")));
        Gate.Case("lsp-hover", LanguageHoverChecks.Run);
        Gate.Case("files-trash-key", () => E2E.FilesE2E.TrashKey(root));
        Console.WriteLine("PASS prototype checks and open-world runtime");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static async Task CheckHosts(string root)
    {
        IWorkspaceHost core = new WorkspaceHost(root);
        var local = new LocalHostAdapter(core);
        var expected = await local.GetWorkspaceAsync();
        var files = await local.ListRootFilesAsync();
        Assert(files.Any(file => file.Name == "hello.txt" && !file.IsDirectory), "Local files missing.");
        Assert(files[0].IsDirectory, "Directories must sort first.");
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        try
        {
            await local.ListRootFilesAsync(canceled.Token);
            throw new InvalidOperationException("Local cancellation ignored.");
        }
        catch (OperationCanceledException) { }

        await using var app = RemoteServer.Create(root, IPAddress.Loopback, 0, "test-session-token");
        await app.StartAsync();
        try
        {
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var remote = new RemoteHostAdapter(new Uri(address), "test-session-token");
            Assert(await remote.GetWorkspaceAsync() == expected, "Remote metadata differs.");
            Assert((await remote.ListRootFilesAsync()).SequenceEqual(files), "Remote listing differs.");
            try
            {
                await remote.ListRootFilesAsync(canceled.Token);
                throw new InvalidOperationException("Remote cancellation ignored.");
            }
            catch (RpcException error) when (error.StatusCode == StatusCode.Cancelled) { }
            catch (OperationCanceledException) { }

            using var unauthorized = new RemoteHostAdapter(new Uri(address), "wrong-token");
            try
            {
                await unauthorized.GetWorkspaceAsync();
                throw new InvalidOperationException("Remote accepted a bad token.");
            }
            catch (RpcException error) when (error.StatusCode == StatusCode.Unauthenticated) { }
        }
        finally { await app.StopAsync(); }
    }

    private static void RunPumped(Func<Task> body)
    {
        var task = Task.Run(body);
        while (!task.IsCompleted) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(1); }
        task.GetAwaiter().GetResult();
    }

    private static void CheckOpenWorld()
    {
        Assert(RuntimeFeature.IsDynamicCodeSupported && RuntimeFeature.IsDynamicCodeCompiled, "JIT is unavailable.");
        var method = new DynamicMethod("ResearchProbe", typeof(int), Type.EmptyTypes);
        var il = method.GetILGenerator();
        il.Emit(OpCodes.Ldc_I4, 42);
        il.Emit(OpCodes.Ret);
        Assert(method.CreateDelegate<Func<int>>()() == 42, "Runtime emission failed.");
        var context = new AssemblyLoadContext("ResearchProbe", isCollectible: true);
        using var stream = File.OpenRead(typeof(WorkspaceInfo).Assembly.Location);
        var loaded = context.LoadFromStream(stream);
        Assert(loaded.GetType(typeof(WorkspaceInfo).FullName!) is not null, "Dynamic assembly loading failed.");
        context.Unload();
    }

}