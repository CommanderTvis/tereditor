#!/usr/bin/env dotnet
// `scripts/mise run browser [build|run|publish|check]`: builds, publishes, checks or runs the browser client.
#:include ../lib/Tasks.cs
using static Tasks;

return Guard(() =>
{
    EnsureWorkload("wasm-tools", "Microsoft.NETCore.App.Runtime.Mono.browser-wasm", "--skip-manifest-update");
    var configuration = Env("TEREDITOR_CONFIGURATION") ?? "Release";
    void Dotnet_(params string[] arguments) => Check(Dotnet, arguments);
    // Node and pnpm are the browser mise environment's pins, not on PATH on a plain runner: every Node script runs through here.
    void MiseBrowser(string directory, params string[] command)
    {
        var env = new Dictionary<string, string> { ["MISE_ENV"] = "browser" };
        if (OperatingSystem.IsWindows()) Check(At("scripts", "mise.cmd"), ["x", "--", .. command], directory, env);
        else Check("sh", [At("scripts", "mise"), "x", "--", .. command], directory, env);
    }
    // Only a publish is servable: the bundle is its wwwroot. An earlier publish goes first, or its fingerprinted files stay.
    var published = At("src", "Tereditor.Browser", "bin", configuration, "net11.0-browser", "publish");
    string Bundle(params string[] properties)
    {
        DeleteAll(published);
        Dotnet_(["publish", "src/Tereditor.Browser", "-c", configuration, "-m:2", .. properties]);
        return Path.Combine(published, "wwwroot");
    }
    switch (args.Length > 0 ? args[0] : "build")
    {
        case "build":
            Bundle();
            return 0;
        case "publish":
            var site = At("artifacts", "browser");
            var bundle = Bundle();
            DeleteAll(site);
            Copy(bundle, site);
            return 0;
        case "check" when OperatingSystem.IsWindows():
            Dotnet_("build", "src/Tereditor.Host.Remote", "-c", configuration, "-m:2");
            Bundle("-p:BrowserChecks=true");
            MiseBrowser("src/Tereditor.Browser", "pnpm", "exec", "playwright", "install", "chromium");
            MiseBrowser(Root, "node", Path.Combine("tests", "Tereditor.Browser.Checks", "check.mjs"));
            return 0;
        case "check":
            Dotnet_("run", "--file", "tests/Tereditor.Browser.Checks/compression.cs", "--", Dotnet);
            MiseBrowser(Root, "node", "tests/Tereditor.Browser.Checks/tailscale.mjs");
            Dotnet_("build", "tests/Tereditor.Checks", "-c", configuration, "-m:2");
            Bundle("-p:BrowserChecks=true");
            // pnpm is the mise pin (not on PATH on a plain runner); Linux also needs Chromium's system libraries (apt, via sudo).
            MiseBrowser("src/Tereditor.Browser", ["pnpm", "exec", "playwright", "install", "chromium", .. OperatingSystem.IsLinux() ? new[] { "--with-deps" } : []]);
            MiseBrowser(Root, "node", "tests/Tereditor.Browser.Checks/tailscale-control.mjs");
            MiseBrowser(Root, "node", "tests/Tereditor.Browser.Checks/tabpi-keys.mjs");
            MiseBrowser(Root, "node", "tests/Tereditor.Browser.Checks/tabpi-browser.mjs");
            MiseBrowser(Root, "node", "tests/Tereditor.Browser.Checks/selection.mjs");
            MiseBrowser(Root, "node", "tests/Tereditor.Browser.Checks/check.mjs");
            MiseBrowser(Root, "node", "tests/Tereditor.Browser.Checks/local-approval.mjs");
            MiseBrowser(Root, "node", "tests/Tereditor.Browser.Checks/playground.mjs");
            MiseBrowser(Root, "node", "tests/Tereditor.Browser.Checks/phone.mjs");
            MiseBrowser(Root, "node", "tests/Tereditor.Browser.Checks/restty.mjs", "--hover");
            MiseBrowser(Root, "node", "tests/Tereditor.Browser.Checks/restty.mjs", "--stream");
            MiseBrowser(Root, "node", "tests/Tereditor.Browser.Checks/terminal-glyphs.mjs");
            return 0;
        case "run":
            if (Env("TEREDITOR_TOKEN") is null) throw new TaskFailure("Set TEREDITOR_TOKEN to the host session token.");
            Environment.SetEnvironmentVariable("TEREDITOR_BROWSER_ROOT", Bundle());
            Dotnet_("build", "src/Tereditor.Host.Remote", "-c", configuration, "-m:2");
            Environment.SetEnvironmentVariable("TEREDITOR_PORT", Env("TEREDITOR_PORT") ?? "54123");
            return Run(Dotnet, ["run", "--no-build", "--project", "src/Tereditor.Host.Remote", "-c", configuration]);
        default:
            throw new TaskFailure("Usage: scripts/mise run browser [build|run|publish|check]");
    }
});
