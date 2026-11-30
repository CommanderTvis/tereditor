#!/usr/bin/env dotnet
// Builds the Merman library (Mermaid rendering, C ABI 3) that MermaidRenderer loads, for one target, into
// <output-directory>/<target>/:
//   osx-arm64, osx-x64      libTereditorMermaid.dylib: the release SDK's static library (mise.toml pin) linked into a dylib
//                           that exports the ABI's one entry point (needs Xcode's clang)
//   linux-x64, linux-arm64  libTereditorMermaid.so: the release SDK's shared library (mise.toml pin), as published
//   win-x64, win-arm64      TereditorMermaid.dll: built from MERMAN_COMMIT with the pinned Rust on a Windows host (needs
//                           Visual Studio's C++ build tools), with the C runtime linked in, so no Visual C++ runtime is needed
//   arm64-v8a, x86_64       Android's libTereditorMermaid.so: built from MERMAN_COMMIT with the pinned Rust and NDK
//                           (MISE_ENV=android), with 16 KB aligned segments
// Source builds use the release's own SDK recipe (package merman-ffi, profile native-sdk) with only the features SVG
// rendering needs: every diagram, Cytoscape layouts and SVG output. Their SVG matches the standard SDK's byte for byte
// (checked on linux-x64) at about two thirds of its size, without PNG, JPEG, PDF, ASCII, analysis or bundled fonts.
// and keep each result in the machine-wide cache under merman/results/<key> (scripts/lib/Native.cs).
// Usage: scripts/mise x -- dotnet run --file scripts/build-merman.cs -- <target> <output-directory>
#:include lib/Tasks.cs
#:include lib/Native.cs
using System.Runtime.InteropServices;
using static Native;
using static Tasks;

return Guard(() =>
{
    if (args.Length != 2) throw new TaskFailure("Usage: build-merman.cs <osx-arm64|osx-x64|linux-x64|linux-arm64|win-x64|win-arm64|arm64-v8a|x86_64> <output-directory>");
    var target = args[0];
    var (library, triple) = target switch
    {
        "osx-arm64" => ("libTereditorMermaid.dylib", "aarch64-apple-darwin"),
        "osx-x64" => ("libTereditorMermaid.dylib", "x86_64-apple-darwin"),
        "linux-x64" => ("libTereditorMermaid.so", "x86_64-unknown-linux-gnu"),
        "linux-arm64" => ("libTereditorMermaid.so", "aarch64-unknown-linux-gnu"),
        "win-x64" => ("TereditorMermaid.dll", "x86_64-pc-windows-msvc"),
        "win-arm64" => ("TereditorMermaid.dll", "aarch64-pc-windows-msvc"),
        "arm64-v8a" => ("libTereditorMermaid.so", "aarch64-linux-android"),
        "x86_64" => ("libTereditorMermaid.so", "x86_64-linux-android"),
        _ => throw new TaskFailure($"Unknown Merman target {target}."),
    };
    var output = Path.Combine(Path.GetFullPath(args[1]), target);
    var version = Pin("MERMAN_VERSION");
    var commit = Pin("MERMAN_COMMIT");
    var source = target.StartsWith("win-", StringComparison.Ordinal) || triple.EndsWith("-android", StringComparison.Ordinal);
    var fingerprint = $"{target} {version} {commit} {ShaSum(Recipe)}";
    if (File.Exists(Path.Combine(output, library)) && ReadStamp(Path.Combine(output, "merman.fingerprint")) == fingerprint) return 0;
    Directory.CreateDirectory(output);

    if (!source)
    {
        // The release SDK of this target (mise.toml pins one per target, so any host can fetch another architecture's).
        var sdk = Path.Combine(Tool("merman-" + target), "lib");
        var partial = Path.Combine(output, library + ".partial");
        if (target.StartsWith("osx-", StringComparison.Ordinal))
        {
            if (!OperatingSystem.IsMacOS()) throw new TaskFailure("The macOS Merman library is linked on macOS.");
            Check("clang", ["-dynamiclib", "-arch", target == "osx-arm64" ? "arm64" : "x86_64", "-mmacosx-version-min=13.0",
                $"-Wl,-force_load,{Path.Combine(sdk, "libmerman_ffi.a")}", "-Wl,-exported_symbol,_merman_get_native_api",
                "-framework", "CoreFoundation", "-framework", "Security", "-framework", "SystemConfiguration", "-lc++",
                "-install_name", "@rpath/libTereditorMermaid.dylib", "-o", partial], Root);
        }
        else Copy(Path.Combine(sdk, "libmerman_ffi.so"), partial);
        File.Move(partial, Path.Combine(output, library), true);
        File.WriteAllText(Path.Combine(output, "merman.fingerprint"), fingerprint + "\n");
        return 0;
    }

    if (target.StartsWith("win-", StringComparison.Ordinal))
    {
        if (!OperatingSystem.IsWindows()) throw new TaskFailure("The Windows Merman library is built on Windows.");
        // The MSVC linker of the build host links for its own architecture: build win-arm64 on an ARM64 host, as the packages are.
        var native = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "win-arm64" : "win-x64";
        if (target != native) throw new TaskFailure($"Build the {target} Merman library on a {target} host.");
    }
    else if (OperatingSystem.IsWindows()) throw new TaskFailure("The Android Merman library is built on macOS or Linux.");

    var work = Path.Combine(CacheDir(), "merman");
    Directory.CreateDirectory(Path.Combine(work, "results"));
    using var buildLock = AcquireLock(Path.Combine(work, "build.lock"));
    var (rustCode, rustc) = Capture("rustc", ["--version"]);
    if (rustCode != 0) throw new TaskFailure("No rustc: run through scripts/mise x -- (the Rust pin of mise.toml or mise.android.toml).");
    var environment = new Dictionary<string, string> { ["CARGO_TARGET_DIR"] = Path.Combine(work, "target"), ["CARGO_INCREMENTAL"] = "0" };
    var flags = new List<string>();
    var ndkVersion = "";
    if (triple.EndsWith("-android", StringComparison.Ordinal))
    {
        // The NDK's clang for API 24 (the app's minimum, as in build-ghostty-android.cs) links, and builds the C the crates carry.
        const int api = 24;
        var ndk = Tool("android-ndk");
        ndkVersion = ShaSum(Path.Combine(ndk, "source.properties"));
        var host = OperatingSystem.IsMacOS() ? "darwin-x86_64" : "linux-x86_64";
        var bin = Path.Combine(ndk, "toolchains", "llvm", "prebuilt", host, "bin");
        var clang = Path.Combine(bin, $"{triple}{api}-clang");
        var variable = triple.Replace('-', '_');
        environment[$"CARGO_TARGET_{variable.ToUpperInvariant()}_LINKER"] = clang;
        environment[$"CC_{variable}"] = clang;
        environment[$"AR_{variable}"] = Path.Combine(bin, "llvm-ar");
        flags.AddRange(["-C", "link-arg=-Wl,-z,max-page-size=16384", "-C", "link-arg=-Wl,-soname,libTereditorMermaid.so"]);
    }
    else flags.AddRange(["-C", "target-feature=+crt-static"]);
    environment[$"CARGO_TARGET_{triple.Replace('-', '_').ToUpperInvariant()}_RUSTFLAGS"] = string.Join(' ', flags);
    // The SDK profile keeps a symbol table; the library needs only its dynamic exports.
    environment["CARGO_PROFILE_NATIVE_SDK_STRIP"] = "symbols";
    var key = CacheKey($"{fingerprint} {rustc.Trim()} {ndkVersion} {string.Join(' ', flags)}");
    var result = Path.Combine(work, "results", $"{target}-{key}");
    if (!File.Exists(Path.Combine(result, library)))
    {
        var checkout = Path.Combine(work, "source");
        if (GitHead(checkout) != commit)
        {
            Delete(checkout);
            Delete(checkout + ".partial");
            FetchGit(checkout + ".partial", "https://github.com/Latias94/merman.git", commit);
            Directory.Move(checkout + ".partial", checkout);
        }
        // The release's sdk-native-standard recipe (capabilities/artifact-profiles-v2.json), narrowed to SVG rendering.
        Check("cargo", ["build", "--locked", "-p", "merman-ffi", "--lib", "--profile", "native-sdk", "--no-default-features",
            "--features", "all-diagrams,layout-cytoscape,svg",
            "--target", triple], checkout, environment);
        var built = Path.Combine(work, "target", triple, "native-sdk", triple.EndsWith("-msvc", StringComparison.Ordinal) ? "merman_ffi.dll" : "libmerman_ffi.so");
        Delete(result + ".partial");
        Directory.CreateDirectory(result + ".partial");
        Copy(built, Path.Combine(result + ".partial", library));
        PublishResult(result);
        // Several GB of intermediate files and a large checkout; the cache keeps only results.
        Delete(Path.Combine(work, "target"));
        Delete(checkout);
    }
    InstallOutput(result, output, library);
    File.WriteAllText(Path.Combine(output, "merman.fingerprint"), fingerprint + "\n");
    return 0;
});
