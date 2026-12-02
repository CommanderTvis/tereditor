using Avalonia;

namespace Tereditor.UI;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        StartupPhases.Mark("managed-entry");
        UiErrorGuard.Shared.InstallProcessHooks();
        if (args is [Terminal.TerminalRelay.Argument]) Environment.Exit(Terminal.TerminalRelay.Run());
        if (args is [Tereditor.Plugins.Acp.AcpMcpBridge.Argument]) Environment.Exit(Tereditor.Plugins.Acp.AcpMcpBridge.Run());
        // The host without a window, as tereditor-host runs it: pairing code on the terminal, loopback bind, no Avalonia.
        if (args is ["--host-only"]) Environment.Exit(Tereditor.Host.Remote.HostMain.Run());
        Console.WriteLine($"TEREDITOR_MAIN {DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}");
        var builder = AppBuilder.Configure<App>().UsePlatformDetect()
            .With(new AvaloniaNativePlatformOptions { RenderingMode = [AvaloniaNativeRenderingMode.Metal, AvaloniaNativeRenderingMode.OpenGl, AvaloniaNativeRenderingMode.Software] })
            .LogToTrace();
        // Avalonia's X11 backend ignores the extended client area unless it may draw the window frame itself. Allowing it is harmless
        // while a window asks for system decorations, so each window chooses at run time (WorkbenchWindow.ApplyLinuxChrome).
        // The option is marked experimental in Avalonia 12.2; the desktop allowlist and the Window decorations setting contain that.
#pragma warning disable AVALONIA_X11_CSD
        if (LinuxWindowChrome.Available) builder.With(new X11PlatformOptions { EnableDrawnDecorations = true });
#pragma warning restore AVALONIA_X11_CSD
        // Memory switches (scripts/README.md): unset, Avalonia keeps its own Skia GPU budget, so nothing is registered.
        var memory = MemorySwitches.Current;
        if (memory.SkiaGpuBytes is { } budget) builder.With(new SkiaOptions { MaxGpuResourceSizeBytes = budget });
        memory.ApplyEarly();
        // The profile and embedded host need the asset loader, but none of native windowing or Skia.
        // Start them as soon as runtime platform services exist, overlapping the remaining UI bootstrap.
        if (!args.Contains("--tailscale", StringComparer.Ordinal) && builder.RuntimePlatformServicesInitializer is { } platform)
            builder.UseRuntimePlatformSubsystem(() =>
            {
                platform();
                App.PrepareStartup();
            }, builder.RuntimePlatformServicesName ?? "");
        StartupPhases.Instrument(builder);
        builder.StartWithClassicDesktopLifetime(args);
    }
}