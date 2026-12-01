using Avalonia.Controls;

using Tereditor.Host.Abstractions;
using Tereditor.UI.Notifications;

namespace Tereditor.UI.Panels;

/// <summary>
/// Step 4: the two notification settings Settings already has, a test notification and, on macOS, the system's notification settings.
/// The system is asked for permission only when the user clicks Allow or turns a switch on, never when the step opens.
/// </summary>
internal sealed partial class OnboardingView
{
    /// <summary>How many times this guide asked the system for permission; the checks read it.</summary>
    internal int PermissionRequests { get; private set; }

    /// <summary>The macOS page of notification settings; other systems have no address a program may open.</summary>
    internal const string MacNotificationSettings = "x-apple.systempreferences:com.apple.Notifications-Settings.extension";

    private void WireNotifications()
    {
        var available = notifier is not null;
        var mac = OperatingSystem.IsMacOS() && !OperatingSystem.IsBrowser();
        this.FindControl<TextBlock>("AllowExplainer")!.Text = notifier switch
        {
            null => "Desktop notifications are not available here.",
            _ when OperatingSystem.IsBrowser() => "Your browser asks for permission when you click Allow.",
            _ when mac => "Click Allow, then confirm in the macOS dialog.",
            _ => "Notifications go through your desktop's notification service."
        };
        var allow = Button("NotificationsAllow");
        allow.Content = "Allow";
        allow.IsVisible = available;
        AutomationProperty(allow, "Allow notifications for tereditor");
        allow.Click += (_, _) => _ = AllowAsync();
        var system = Button("NotificationsSystemSettings");
        system.Content = "Open System Settings";
        system.IsVisible = available && mac;
        system.Click += (_, _) => OpenSystemSettings();
        var test = Button("NotificationsTest");
        test.Content = "Send test notification";
        test.IsVisible = available;
        test.Click += (_, _) => SendTest();
        var agents = this.FindControl<Switch>("OnboardingNotifications")!;
        agents.CheckedChange += on => _ = SwitchNotifications("notifications", on);
        var programs = this.FindControl<Switch>("OnboardingTerminalNotifications")!;
        programs.CheckedChange += on => _ = SwitchNotifications("terminal-notifications", on);
        RefreshNotifications();
    }

    private static void AutomationProperty(Control control, string name) => Avalonia.Automation.AutomationProperties.SetName(control, name);

    private void RefreshNotifications()
    {
        this.FindControl<Switch>("OnboardingNotifications")!.IsChecked = state.Current.Settings.NotificationsEnabled;
        this.FindControl<Switch>("OnboardingTerminalNotifications")!.IsChecked = state.Current.Settings.TerminalNotificationsEnabled;
    }

    private void RequestPermission()
    {
        if (notifier is null) return;
        PermissionRequests++;
        notifier.RequestPermission();
    }

    private async Task AllowAsync()
    {
        RequestPermission();
        if (!state.Current.Settings.NotificationsEnabled) await Share(HostStateChange.Setting("notifications", "true"));
        Status(OperatingSystem.IsMacOS() ? "If macOS asks, click Allow. You can change this later in System Settings." : "Notifications are on.");
    }

    private async Task SwitchNotifications(string key, bool on)
    {
        // Turning one on is the user's gesture: the system asks now, not at the first notification, as in Settings.
        if (on) RequestPermission();
        await Share(HostStateChange.Setting(key, on ? "true" : "false"));
    }

    private void SendTest()
    {
        if (notifier is null) return;
        notifier.Show(new DesktopNotification("tereditor-test", "tereditor", null, "This is a test. You will see one like it when an agent is done or needs you."));
        Status("Sent a test notification. If none appeared, check that notifications for tereditor are allowed.");
    }

    private void OpenSystemSettings()
    {
#if !ANDROID && !BROWSER
        if (!OperatingSystem.IsMacOS()) return;
        _ = TopLevel.GetTopLevel(this)?.Launcher.LaunchUriAsync(new Uri(MacNotificationSettings));
#endif
    }

    private void Status(string text)
    {
        var status = this.FindControl<TextBlock>("NotificationsStatus")!;
        status.Text = text;
        status.IsVisible = true;
    }
}