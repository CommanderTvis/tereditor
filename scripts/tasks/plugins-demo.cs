#!/usr/bin/env dotnet
// `scripts/mise run plugins:demo`: tereditor on a throwaway profile, to try external plugins (docs/plugins.md, Try the
// demo). A new folder in the temp directory holds the profile (Developer Mode on, the stress and hello samples copied in,
// their folder added and both on) and an empty workspace; the app starts on it through `run dev`, so ~/.tereditor is not
// touched. The checks' build stages the samples, and its --plugin-demo-seed makes the demo as the --plugin-demo check does.
// Arguments go to the app.
#:include ../lib/Tasks.cs
using static Tasks;

return Guard(() =>
{
    Environment.SetEnvironmentVariable("DOTNET_ROOT", Tool("dotnet"));
    var folder = Path.Combine(Path.GetTempPath(), "tereditor-plugin-demo-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture));
    Check(Dotnet, ["run", "--project", At("tests", "Tereditor.Checks"), "-c", "Release", "--", "--plugin-demo-seed", folder], Root);
    Environment.SetEnvironmentVariable("TEREDITOR_PROFILE", Path.Combine(folder, "profile"));
    Environment.SetEnvironmentVariable("TEREDITOR_ROOT", Path.Combine(folder, "workspace"));
    Console.WriteLine($"Plugin demo in {folder}. Open the Stress test panel from the left rail; delete the folder when you are done.");
    return Run(Dotnet, ["run", "--file", At("scripts", "tasks", "dev.cs"), "--", .. args], Root);
});
