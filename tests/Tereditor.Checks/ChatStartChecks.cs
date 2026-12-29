using System.Net;
using System.Text.Json;

using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;

using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;

using Tereditor.Checks.E2E;
using Tereditor.Host.Abstractions;
using Tereditor.Host.Client;
using Tereditor.Host.Remote;
using Tereditor.Plugins.Acp;
using Tereditor.Plugins.ClaudeCode;
using Tereditor.Plugins.Freehand;
using Tereditor.Plugins.Pi;

namespace Tereditor.Checks;

/// <summary>
/// A chat of an agent whose program is neither downloaded nor on PATH does not open: the New ACP chat button (a pinned Freehand that is not
/// downloaded, whose own script exists), the Claude Code button (a missing command) and the Pi button (a pinned Pi) each open the agent's
/// settings page instead. With the program there, the same button opens the chat.
/// </summary>
internal static class ChatStartChecks
{
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("chat start: " + message);
    }

    internal static void RunUi(string root)
    {
        if (OperatingSystem.IsWindows()) return;
        var workspace = Path.Combine(root, "workspace");
        Directory.CreateDirectory(Path.Combine(workspace, ".git"));
        var claude = Path.Combine(root, "claude");
        // The pinned Pi lives under the home folder: a developer's own download must not count.
        var previousHome = Environment.GetEnvironmentVariable("HOME");
        var home = Path.Combine(root, "home");
        Directory.CreateDirectory(home);
        Environment.SetEnvironmentVariable("HOME", home);
        const string token = "chat-start-fixture";
        var server = RemoteServer.Create(workspace, IPAddress.Loopback, 0, token, workspace + "-host");
        Task.Run(() => server.StartAsync()).GetAwaiter().GetResult();
        var endpoint = new Uri(server.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
        var app = new E2eWorkspace(endpoint, token, workspace, workspace + "-profile", workspace);
        try
        {
            E2eWorkspace.Until(() => app.Window.WorkspaceMounted);
            void Settings(string plugin, object values) => _ = app.Workbench.State.ChangeAsync(HostStateChange.PluginSettings(plugin, JsonSerializer.Serialize(values)));
            Settings(ClaudeCodeContract.Id, new { command = claude, mode = "Chat" });
            Settings(PiManifest.Id, new { source = PiSources.Managed, presentation = PiPresentations.Chat });
            Settings(FreehandManifest.Id, new { source = FreehandSources.Managed });
            foreach (var id in new[] { ClaudeCodeContract.Id, PiManifest.Id, AcpManifest.Id, FreehandManifest.Id })
                _ = app.Workbench.State.ChangeAsync(HostStateChange.PluginEnabled(id, true));
            E2eWorkspace.Until(() => app.Workbench.PluginLoader!.Registry.LauncherList.Any(launcher => launcher.Id == FreehandManifest.Id && launcher.Availability().Installed == false));

            Button Live(string name)
            {
                Button? live = null;
                E2eWorkspace.Until(() => (live = app.Window.GetLogicalDescendants().OfType<Button>().FirstOrDefault(button => button.Name == name && button.IsEffectivelyVisible && button.Bounds.Width > 0)) is not null, name);
                E2eWorkspace.Settle(100);
                return live!;
            }
            bool Chat() => app.Window.GetLogicalDescendants().OfType<Control>().Any(control => control.Name == "ChatView");
            void Refused(string button, string page)
            {
                app.Click(Live(button));
                E2eWorkspace.Until(() => app.Window.OpenSettingsViews.Any(view => view.IsVisible && view.GetLogicalDescendants().Any(item => item.GetType().Name == page)), page);
                E2eWorkspace.Settle(300);
                Require(!Chat(), button + " opens no chat");
                foreach (var view in app.Window.OpenSettingsViews.Where(view => view.IsVisible).ToArray())
                    view.GetLogicalDescendants().OfType<Button>().Single(close => close.Name == "SettingsClose").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
            }
            Refused("NewAcp", "FreehandSettingsView");
            Refused("NewClaude", "ClaudeCodeSettingsSection");
            // The Create-workspace dialog reads this: a pinned Pi that is not downloaded is off there before anything is typed.
            E2eWorkspace.Until(() => app.Workbench.PluginLoader!.Registry.LauncherList.Any(launcher => launcher.Id == PiManifest.Id && launcher.Availability() is { Available: false, Installed: false }));
            Refused("NewPi", "PiSettingsView");

            // The program appears: the same button opens the chat, with no restart.
            File.WriteAllText(claude, "#!/bin/sh\nexit 1\n");
            File.SetUnixFileMode(claude, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            app.Click(Live("NewClaude"));
            E2eWorkspace.Until(Chat);
            Console.WriteLine("PASS chat start: no chat opens for a missing Freehand, Claude Code or Pi; the settings page opens instead");
        }
        finally
        {
            app.Dispose();
            Task.Run(async () => { await server.StopAsync(); await server.DisposeAsync(); }).GetAwaiter().GetResult();
            Environment.SetEnvironmentVariable("HOME", previousHome);
        }
    }
}