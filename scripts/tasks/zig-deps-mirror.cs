#!/usr/bin/env dotnet
// Rebuilds scripts/zig-deps.lock and the mirror archive for the pinned Ghostty revisions (run it after changing a Ghostty
// pin in mise.toml): scripts/mise run zig-deps:mirror. It builds the Ghostty libraries of this host into a fresh Zig
// cache, so the package list is measured (macOS: the view and libghostty-vt, which fetch the most; Linux: libghostty-vt for linux-x64),
// then archives every package in that cache, whatever its host. Publishing is a
// separate, explicit step (printed at the end); this task uploads nothing. Zig must be able to fetch from the network here.
#:include ../lib/Tasks.cs
using System.Runtime.InteropServices;
using static Tasks;

return Guard(() =>
{
    if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()) throw new TaskFailure("Run on macOS (builds both Ghostty libraries) or Linux (libghostty-vt).");
    var work = At(".bench", "zig-deps");
    DeleteAll(work);
    Directory.CreateDirectory(Path.Combine(work, "gc"));
    Directory.CreateDirectory(Path.Combine(work, "out"));
    // build-ghostty-macos.cs builds the view and libghostty-vt into one fresh cache; every other target (Linux, Windows, WASM)
    // fetches a subset of the VT packages.
    var architecture = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "arm64" : "x64";
    var recipe = OperatingSystem.IsMacOS() ? "build-ghostty-macos.cs" : "build-ghostty-linux.cs";
    Check(Dotnet, ["run", "--file", At("scripts", recipe), "--", $"{(OperatingSystem.IsMacOS() ? "osx" : "linux")}-{architecture}", Path.Combine(work, "native")], env: new Dictionary<string, string>
    {
        ["TEREDITOR_CACHE_DIR"] = Path.Combine(work, "cache"),
        ["ZIG_GLOBAL_CACHE_DIR"] = Path.Combine(work, "gc"),
        ["ZIG_DEPS_NO_RESTORE"] = "1",
    });
    Check(Dotnet, ["run", "--file", "scripts/zig-deps-pack.cs", "--", Path.Combine(work, "out"), Path.Combine(work, "gc"),
        Path.Combine(work, "cache", "ghostty-avalonia", "view-source"), Path.Combine(work, "cache", "ghostty-avalonia", "vt-source")]);
    File.Copy(Path.Combine(work, "out", "zig-deps.lock"), "scripts/zig-deps.lock", true);
    string Field(string key) => File.ReadLines("scripts/zig-deps.lock")
        .Select(line => line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
        .FirstOrDefault(fields => fields.Length > 1 && fields[0] == key)?[1] ?? "";
    var (tag, asset) = (Field("tag"), Field("asset"));
    Console.WriteLine($"Publish with: gh release create {tag} --repo {Field("repo")} --prerelease --latest=false --title {tag} --notes 'Zig dependency mirror (scripts/lib/Native.cs)' {work}/out/{asset}");
    Console.WriteLine($"Then commit scripts/zig-deps.lock and remove {work}.");
    return 0;
});
