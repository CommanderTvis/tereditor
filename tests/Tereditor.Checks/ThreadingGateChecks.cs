using System.Diagnostics;
using System.Text.RegularExpressions;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Tereditor.Checks;

/// <summary>
/// <c>--threading-gates</c>: the threading gates still fail a build (<c>src/Tereditor.Analyzers/Rules.cs</c>). The banned list
/// names every blocking overload this SDK has and nothing else. A throwaway project under a copy of the shared build files
/// then breaks every banned entry and every other rule once, and the build must report exactly those lines: a removed
/// reference, rule, severity or misspelled entry is a missing line.
/// </summary>
internal static class ThreadingGateChecks
{
    private const string Banned = "src/Tereditor.Analyzers/BannedSymbols.Threading.txt";

    private static void Require(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    internal static void Run(string root)
    {
        if (BoundaryChecks.Checkout() is not { } checkout) { Console.WriteLine("SKIP threading gates: no source checkout"); return; }
        var entries = File.ReadAllLines(Path.Combine(checkout, Banned)).Select(line => line.Split(';')[0].Trim())
            .Where(entry => entry.Length > 0 && !entry.StartsWith("//", StringComparison.Ordinal)).ToArray();
        var compilation = Compile(Violations);
        Complete(compilation, entries);
        Console.WriteLine($"PASS threading banned list: {entries.Length} entries, every blocking overload of this SDK");

        var probe = Directory.CreateDirectory(Path.Combine(root, "threading-gates")).FullName;
        try
        {
            Copy(checkout, probe);
            Broken(probe, compilation, entries);
            Console.WriteLine("PASS threading gates: a build fails on every banned wait, an unscheduled continuation, async void outside event handlers and an allowlist without a reason");
            Lowered(probe);
            Console.WriteLine("PASS threading gates stay on: NoWarn, an .editorconfig line, a stronger global config, a misspelled banned entry, a build without its analyzers and a dropped analyzer reference each fail");
        }
        finally { Directory.Delete(probe, true); }
    }

    private static CSharpCompilation Compile(string source) => CSharpCompilation.Create("Probe",
        [CSharpSyntaxTree.ParseText("global using System;global using System.Collections.Generic;global using System.Threading;global using System.Threading.Tasks;"),
         CSharpSyntaxTree.ParseText(source, path: "Probe.cs")],
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Where(path => Path.GetFileName(path).StartsWith("System.", StringComparison.Ordinal))
            .Select(path => MetadataReference.CreateFromFile(path)),
        new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

    // An overload a new SDK adds is not banned until it is listed, and a removed entry lifts its ban silently.
    private static void Complete(Compilation compilation, string[] entries)
    {
        IEnumerable<ISymbol> Members(string type, params string[] names) =>
            (compilation.GetTypeByMetadataName(type) ?? throw new InvalidOperationException("No type " + type))
            .GetMembers().Where(member => member.DeclaredAccessibility == Accessibility.Public && names.Contains(member.Name));
        const string tasks = "System.Threading.Tasks.", services = "System.Runtime.CompilerServices.";
        var required = Members(tasks + "Task", "Wait", "WaitAll", "WaitAny")
            .Concat(Members("System.Threading.Thread", "Sleep"))
            .Concat(Members(tasks + "Task`1", "Result")).Concat(Members(tasks + "ValueTask`1", "Result"))
            .Concat(new[]
            {
                "TaskAwaiter", "TaskAwaiter`1", "ValueTaskAwaiter", "ValueTaskAwaiter`1",
                "ConfiguredTaskAwaitable+ConfiguredTaskAwaiter", "ConfiguredTaskAwaitable`1+ConfiguredTaskAwaiter",
                "ConfiguredValueTaskAwaitable+ConfiguredValueTaskAwaiter", "ConfiguredValueTaskAwaitable`1+ConfiguredValueTaskAwaiter",
            }.SelectMany(awaiter => Members(services + awaiter, "GetResult")))
            .Select(member => member.GetDocumentationCommentId()!).ToHashSet(StringComparer.Ordinal);
        var missing = required.Except(entries).Order(StringComparer.Ordinal).ToArray();
        var unknown = entries.Except(required).Order(StringComparer.Ordinal).ToArray();
        Require(missing.Length == 0 && unknown.Length == 0, Banned + " does not match the blocking overloads.\nMissing:\n"
            + string.Join('\n', missing) + "\nNot a blocking overload of this SDK:\n" + string.Join('\n', unknown));
    }

    private static void Copy(string checkout, string probe)
    {
        foreach (var file in new[] { "Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props", "nuget.config", "global.json", ".editorconfig" })
            File.Copy(Path.Combine(checkout, file), Path.Combine(probe, file));
        const string analyzers = "src/Tereditor.Analyzers";
        Directory.CreateDirectory(Path.Combine(probe, analyzers));
        // Without the committed lock: the probe restores unlocked (Build).
        foreach (var file in Directory.EnumerateFiles(Path.Combine(checkout, analyzers)).Where(file => Path.GetFileName(file) != "packages.lock.json"))
            File.Copy(file, Path.Combine(probe, analyzers, Path.GetFileName(file)));
    }

    private static void Broken(string probe, Compilation compilation, string[] entries)
    {
        // Every banned entry has a probe line that uses it.
        var tree = compilation.SyntaxTrees.Last();
        var model = compilation.GetSemanticModel(tree);
        var lines = Violations.Split('\n');
        var marked = Enumerable.Range(0, lines.Length).Where(index => lines[index].Trim() == "//! RS0030").Select(index => index + 1).ToHashSet();
        var used = tree.GetRoot().DescendantNodes().OfType<SimpleNameSyntax>()
            .Where(name => marked.Contains(name.GetLocation().GetLineSpan().StartLinePosition.Line))
            .Select(name => model.GetSymbolInfo(name).Symbol?.OriginalDefinition.GetDocumentationCommentId())
            .OfType<string>().ToHashSet(StringComparer.Ordinal);
        var unproven = entries.Except(used).ToArray();
        Require(unproven.Length == 0, "No probe line breaks:\n" + string.Join('\n', unproven));

        var project = Project(probe, "Broken", "", Violations);
        var (exit, output) = Build(probe, project);
        Require(exit != 0, "The probe build succeeded:\n" + output);
        var expected = Enumerable.Range(0, lines.Length).Where(index => lines[index].Trim().StartsWith("//! ", StringComparison.Ordinal))
            .Select(index => $"{index + 2} {lines[index].Trim()[4..]}").ToHashSet(StringComparer.Ordinal);
        var reported = Regex.Matches(output, @"Probe\.cs\((\d+),\d+\): error (\w+):").Select(match => $"{match.Groups[1].Value} {match.Groups[2].Value}").ToHashSet(StringComparer.Ordinal);
        Require(expected.SetEquals(reported), "The probe build did not report exactly the broken lines (line rule).\nMissing: " + string.Join(", ", expected.Except(reported))
            + "\nUnexpected: " + string.Join(", ", reported.Except(expected)) + "\n" + output);
    }

    private static void Lowered(string probe)
    {
        var project = Project(probe, "Lowered", """
            <PropertyGroup><NoWarn>$(NoWarn);RS0030</NoWarn></PropertyGroup>
            <ItemGroup><EditorConfigFiles Include="lower.globalconfig" /></ItemGroup>
            <ItemGroup><AdditionalFiles Include="typo/BannedSymbols.Threading.txt" /></ItemGroup>
            <Target Name="DropBannedApi" BeforeTargets="RequireThreadingGates" Condition="'$(DropBannedApi)' == 'true'">
              <ItemGroup><Analyzer Remove="@(Analyzer)" Condition="'%(Filename)' == 'Microsoft.CodeAnalysis.BannedApiAnalyzers'" /></ItemGroup>
            </Target>
            """, "internal static class Empty;");
        var directory = Path.GetDirectoryName(project)!;
        File.WriteAllText(Path.Combine(directory, ".editorconfig"), "[*.cs]\ndotnet_diagnostic.CA2008.severity = none\n");
        File.WriteAllText(Path.Combine(directory, "lower.globalconfig"), "is_global = true\nglobal_level = 100\ndotnet_diagnostic.TDT001.severity = warning\n");
        Directory.CreateDirectory(Path.Combine(directory, "typo"));
        File.WriteAllText(Path.Combine(directory, "typo", "BannedSymbols.Threading.txt"), "M:System.Threading.Thread.Slep(System.Int32)\n");
        var (exit, output) = Build(probe, project);
        foreach (var message in new[] { "error TDT003: Threading gate: RS0030 is set to Suppress", "error TDT003: Threading gate: TDT001 is not an error in Threading.globalconfig", "error TDT003: Threading gate: CA2008 is set to Suppress for ", "error TDT004: No symbol is named M:System.Threading.Thread.Slep(System.Int32)" })
            Require(exit != 0 && output.Contains(message, StringComparison.Ordinal), "Expected `" + message + "`:\n" + output);
        foreach (var (off, message) in new[]
        {
            ("-p:RunAnalyzers=false", "must run its analyzers"), ("-p:RunAnalyzersDuringBuild=false", "must run its analyzers"),
            ("-p:EnableNETAnalyzers=false", "must run its analyzers"), ("-p:DropBannedApi=true", "compiles without Microsoft.CodeAnalysis.BannedApiAnalyzers,"),
        })
        {
            (exit, output) = Build(probe, project, off);
            Require(exit != 0 && output.Contains(message, StringComparison.Ordinal), "A build with " + off + " did not fail with `" + message + "`:\n" + output);
        }
    }

    private static string Project(string probe, string name, string body, string source)
    {
        var directory = Directory.CreateDirectory(Path.Combine(probe, "src", name)).FullName;
        File.WriteAllText(Path.Combine(directory, "Probe.cs"), source);
        var project = Path.Combine(directory, name + ".csproj");
        File.WriteAllText(project, "<Project Sdk=\"Microsoft.NET.Sdk\">\n" + body + "\n</Project>\n");
        return project;
    }

    private static (int Exit, string Output) Build(string probe, string project, params string[] extra)
    {
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        { WorkingDirectory = probe, RedirectStandardOutput = true, RedirectStandardError = true };
        // The packages are the checkout's, already restored; the probe commits no lock.
        foreach (var argument in new[] { "build", project, "--disable-build-servers", "-tl:off", "-p:UseSharedCompilation=false",
            "-p:RestorePackagesWithLockFile=false", "-p:RestoreLockedMode=false", "-p:NuGetAudit=false" }.Concat(extra))
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(TimeSpan.FromMinutes(5)))
        {
            process.Kill(true);
            throw new InvalidOperationException("The probe build of " + project + " did not end in 5 minutes.");
        }
        return (process.ExitCode, output.GetAwaiter().GetResult() + error.GetAwaiter().GetResult());
    }

    // Each "//! ID" line says the next line breaks that rule; every other line must build clean.
    private const string Violations = """
        using System.Diagnostics.CodeAnalysis;

        //! TDT002
        [assembly: SuppressMessage("ApiDesign", "RS0030", Scope = "member", Target = "~T:Whole", Justification = "A type named as a member.")]

        internal sealed class Probe : System.Collections.ObjectModel.ObservableCollection<int>
        {
            public event EventHandler? Changed;
            public event EventHandler<Exception>? Failed;

            public static void Waits(Task task, Task<int> value, ValueTask plain, ValueTask<int> valued, Task[] many, List<Task> list, CancellationToken token)
            {
                var span = TimeSpan.Zero;
                ReadOnlySpan<Task> spanned = many;
                //! RS0030
                task.Wait();
                //! RS0030
                task.Wait(1);
                //! RS0030
                task.Wait(1, token);
                //! RS0030
                task.Wait(token);
                //! RS0030
                task.Wait(span);
                //! RS0030
                task.Wait(span, token);
                //! RS0030
                Task.WaitAll(many);
                //! RS0030
                Task.WaitAll(spanned);
                //! RS0030
                Task.WaitAll(list, token);
                //! RS0030
                Task.WaitAll(many, 1);
                //! RS0030
                Task.WaitAll(many, 1, token);
                //! RS0030
                Task.WaitAll(many, token);
                //! RS0030
                Task.WaitAll(many, span);
                //! RS0030
                Task.WaitAny(many);
                //! RS0030
                Task.WaitAny(many, 1);
                //! RS0030
                Task.WaitAny(many, 1, token);
                //! RS0030
                Task.WaitAny(many, token);
                //! RS0030
                Task.WaitAny(many, span);
                //! RS0030
                _ = value.Result;
                //! RS0030
                _ = valued.Result;
                //! RS0030
                task.GetAwaiter().GetResult();
                //! RS0030
                _ = value.GetAwaiter().GetResult();
                //! RS0030
                plain.GetAwaiter().GetResult();
                //! RS0030
                _ = valued.GetAwaiter().GetResult();
                //! RS0030
                task.ConfigureAwait(false).GetAwaiter().GetResult();
                //! RS0030
                _ = value.ConfigureAwait(false).GetAwaiter().GetResult();
                //! RS0030
                plain.ConfigureAwait(false).GetAwaiter().GetResult();
                //! RS0030
                _ = valued.ConfigureAwait(false).GetAwaiter().GetResult();
                //! RS0030
                Thread.Sleep(1);
                //! RS0030
                Thread.Sleep(span);
                //! RS0030
                Action wait = task.Wait;
                wait();
            }

            public static async Task Continuations(Task task, Task<int> value)
            {
                //! CA2008
                _ = task.ContinueWith(_ => { });
                //! CA2008
                _ = value.ContinueWith(done => done.Status);
                //! CA2008
                _ = Task.Factory.StartNew(() => { });
                _ = task.ContinueWith(_ => { }, TaskScheduler.Default);
                await task;
                await task.ConfigureAwait(false);
                await Task.Delay(1);
                _ = await value;
            }

            //! TDT001
            public async void Method() => await Task.Yield();

            //! TDT001
            public async void TwoStrings(object first, string second) => await Task.Yield();

            public async void Handler(object? sender, EventArgs e) => await Task.Yield();

            public async void NamedSender(object? sender, Exception error) => await Task.Yield();

            protected override async void OnCollectionChanged(System.Collections.Specialized.NotifyCollectionChangedEventArgs e) => await Task.Yield();

            public void Lambdas()
            {
                //! TDT001
                async void Local() => await Task.Yield();
                //! TDT001
                Action action = async () => await Task.Yield();
                //! TDT001
                Action<object, int> pair = async (_, _) => await Task.Yield();
                //! TDT001
                Action anonymous = async delegate { await Task.Yield(); };
                Changed += async (_, _) => await Task.Yield();
                Failed += async (_, _) => await Task.Yield();
                Func<Task> awaited = async () => await Task.Yield();
                Local();
                action();
                pair(this, 0);
                anonymous();
                Changed?.Invoke(this, EventArgs.Empty);
                Failed?.Invoke(this, new InvalidOperationException());
                _ = awaited();
            }

            public static void Allowlist(Task task)
            {
        #pragma warning disable RS0030 // The probe's allowed wait.
                task.Wait();
        #pragma warning restore RS0030
                //! TDT002
        #pragma warning disable RS0030
                task.Wait();
        #pragma warning restore RS0030
                //! TDT002
        #pragma warning disable
                task.Wait();
        #pragma warning restore
                //! TDT002
        #pragma warning disable CA2008 // Never restored.
                _ = task.ContinueWith(_ => { });
            }

            [SuppressMessage("ApiDesign", "RS0030", Justification = "The probe's allowed wait.")]
            public static void Allowed(Task task) => task.Wait();

            //! TDT002
            [SuppressMessage("ApiDesign", "RS0030")]
            public static void NoReason(Task task) => task.Wait();

            //! TDT002
            [UnconditionalSuppressMessage("ApiDesign", "RS0030")]
            public static void Unconditional(Task task) => task.Wait();
        }

        //! TDT002
        [SuppressMessage("Threading", "TDT001", Justification = "A whole type.")]
        internal static class Whole;
        """;
}