using System.Diagnostics;
using System.Reflection;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;

using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Tereditor.Host.Abstractions;
using Tereditor.Host.Core;
using Tereditor.Host.Core.Plugins;
using Tereditor.Plugins.Acp;
using Tereditor.Plugins.Acp.Host;
using Tereditor.Plugins.Agent.Host;
using Tereditor.Plugins.Agent.Host.Skills;
using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.Antigravity;
using Tereditor.Plugins.Antigravity.Host;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.Host;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.ClaudeCode;
using Tereditor.Plugins.ClaudeCode.Host;
using Tereditor.Plugins.Codex;
using Tereditor.Plugins.Codex.Host;
using Tereditor.Plugins.Codex.UI;
using Tereditor.Plugins.Freehand;
using Tereditor.Plugins.Freehand.Host;
using Tereditor.Plugins.Omp;
using Tereditor.Plugins.Omp.Host;
using Tereditor.Plugins.Pi;
using Tereditor.Plugins.Pi.Host;
using Tereditor.Plugins.Pi.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Checks;

/// <summary>
/// Adding someone else's skill: what a typed source means, where skills are found, what a hostile repository cannot do, the review that names every
/// file before one is written, and the dialog over the real Pi and Codex hosts. The repositories are fixtures on this disk: no network.
/// </summary>
internal static class AgentSkillChecks
{
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("agent skills: " + message);
    }

    private static async Task<string> Refused(Func<Task> work, string what)
    {
        try { await work(); }
        catch (InvalidOperationException error) { return error.Message; }
        throw new InvalidOperationException("agent skills: " + what + " must be refused");
    }

    internal static async Task RunHost(string root)
    {
        Sources();
        Texts();
        if (OperatingSystem.IsWindows()) return; // The fixtures need Unix modes, links and a shell.
        if (Directory.Exists(root)) Directory.Delete(root, true);
        Directory.CreateDirectory(root);
        root = new DirectoryInfo(root).FullName;
        using var variables = new Variables(("TEREDITOR_STATE_DIR", Path.Combine(root, "state")), ("TMPDIR", Directory.CreateDirectory(Path.Combine(root, "tmp")).FullName));
        await Layouts(Path.Combine(root, "layouts"));
        await Repositories(Path.Combine(root, "git"));
        await Hostile(Path.Combine(root, "hostile"));
        await Writes(Path.Combine(root, "writes"));
        await Stops(Path.Combine(root, "stops"));
        await Agents(Path.Combine(root, "agents"));
        Require(Temporary().Length == 0, "no download is left in the temporary folder: " + string.Join(", ", Temporary()));
        Console.WriteLine("PASS agent skills, host: sources, layouts, hostile repositories, review, replace, rollback, cancel and where a skill came from");
    }

    private static string[] Temporary() => Directory.GetDirectories(Path.GetTempPath(), "tereditor-skills-*");

    /// <summary>Sets variables of this process and puts the old values back.</summary>
    private sealed class Variables : IDisposable
    {
        private readonly (string Name, string? Old)[] old;
        public Variables(params (string Name, string? Value)[] set)
        {
            old = [.. set.Select(variable => (variable.Name, Environment.GetEnvironmentVariable(variable.Name)))];
            foreach (var (name, value) in set) Environment.SetEnvironmentVariable(name, value);
        }
        public void Dispose() { foreach (var (name, value) in old) Environment.SetEnvironmentVariable(name, value); }
    }

    // --- What a typed source means ---

    private static void Sources()
    {
        var home = OperatingSystem.IsWindows() ? @"C:\Users\ann" : "/home/ann";
        var root = OperatingSystem.IsWindows() ? @"C:\work\app" : "/work/app";
        SkillSource Read(string text) => SkillSource.Parse(text, root, home);
        void Is(string text, string url, string reference = "", string folder = "", string skill = "", string? label = null)
        {
            var source = Read(text);
            var (gotRef, gotFolder) = source.Attempts[0];
            Require((source.Url, gotRef, gotFolder, source.Skill) == (url, reference, folder, skill), $"{text} reads as {source.Url} {gotRef} {gotFolder} {source.Skill}");
            if (label is not null) Require(source.Label == label, $"{text} is called {source.Label}");
        }
        const string Hub = "https://github.com/acme/skills.git";
        Is("acme/skills", Hub, label: "acme/skills");
        Is(" acme/skills ", Hub);
        Is("acme/skills.git", Hub);
        Is("github:acme/skills", Hub);
        Is("gitlab:acme/skills", "https://gitlab.com/acme/skills.git", label: "gitlab.com/acme/skills");
        Is("acme/skills/tools/pdf", Hub, folder: "tools/pdf");
        Is("acme/skills@pdf", Hub, skill: "pdf");
        Is("acme/skills@v1.2.0", Hub, "v1.2.0");
        Is("acme/skills@0123456789abcdef0123456789abcdef01234567", Hub, "0123456789abcdef0123456789abcdef01234567");
        Is("acme/skills#next", Hub, "next");
        Is("acme/skills#next@pdf", Hub, "next", skill: "pdf");
        Is("https://github.com/acme/skills", Hub, label: "acme/skills");
        Is("https://www.github.com/acme/skills.git", Hub);
        Is("github.com/acme/skills", Hub);
        Is("https://github.com/acme/skills?tab=readme-ov-file", Hub);
        Is("https://github.com/acme/skills/tree/main/tools/pdf", Hub, "main", "tools/pdf");
        Is("https://github.com/acme/skills/blob/main/tools/pdf/SKILL.md", Hub, "main", "tools/pdf");
        Is("https://git.acme.example/team/skills", "https://git.acme.example/team/skills.git", label: "git.acme.example/team/skills");
        Is("https://git.acme.example:8443/team/skills", "https://git.acme.example:8443/team/skills.git");
        Is("https://gitlab.com/group/sub/skills/-/tree/main/pdf", "https://gitlab.com/group/sub/skills.git", "main", "pdf");
        Is("https://codeberg.org/acme/skills/src/branch/main/pdf", "https://codeberg.org/acme/skills.git", "main", "pdf");
        Is("https://dev.azure.com/org/project/_git/skills?path=/pdf&version=GBmain", "https://dev.azure.com/org/project/_git/skills", "main", "pdf");
        Is("git@github.com:acme/skills.git", "git@github.com:acme/skills.git", label: "acme/skills");
        Is("ssh://git@git.acme.example:2222/team/skills.git", "ssh://git@git.acme.example:2222/team/skills.git", label: "git.acme.example/team/skills");
        Require(Read("https://github.com/acme/skills/tree/feature/new/pdf").Attempts.SequenceEqual([("feature", "new/pdf"), ("feature/new", "pdf"), ("feature/new/pdf", "")]), "a branch with a slash is tried at each slash");
        Require(Read("./mine").Local == Path.Combine(root, "mine") && Read("~/mine").Local == Path.Combine(home, "mine") && Read(root).Local == root && Read("..").Local == Path.GetDirectoryName(root), "a local folder starts from the project, the home or the root");
        foreach (var bad in new[]
        {
            "", "skills", "acme skills", "http://github.com/acme/skills", "file:///etc", "ext::sh -c id", "ext::sh", "git://github.com/acme/skills", "--upload-pack=x", "-oProxyCommand=x@host:repo", "git@-oProxyCommand=x:repo",
            "ssh://-oProxyCommand=x/repo", "https://ann:secret@github.com/acme/skills", "https://token@github.com/acme/skills", "ssh://git:secret@host/repo", "acme/skills/../../etc", "acme/skills#--upload-pack=x", "acme/skills#a..b",
            "acme/skills#a:b", "https://github.com/acme/skills/tree/main/../../x", "https://github.com/acme/skills/tree/main/%2e%2e/x", "https://github.com/acme", "https://github.com/", "acme/skills\nx", "acme/.."
        })
        {
            try { Read(bad); }
            catch (InvalidOperationException error)
            {
                Require(!error.Message.Contains("secret", StringComparison.Ordinal) && !error.Message.Contains("token@", StringComparison.Ordinal), "a refusal does not repeat a password");
                continue;
            }
            throw new InvalidOperationException($"agent skills: \"{bad}\" must be refused");
        }
        Require(SkillGit.Redact("fatal: unable to access 'https://ann:secret@host/x.git/'") == "fatal: unable to access 'https://host/x.git/'", "a password in git's own message is taken out");
        Require(SkillGit.Redact("'https://ann:sec@ret@host/x' and 'https://host/x@y'") == "'https://host/x' and 'https://host/x@y'", "also one with an @ in it, and a path keeps its own");
        Require(SkillGit.Explain("fatal: could not read Username for 'https://github.com': terminal prompts disabled", "acme/x").StartsWith("acme/x was not found, or git may not read it.", StringComparison.Ordinal), "a repository that needs a sign-in says so");
        Require(SkillGit.Explain("Host key verification failed.\nfatal: Could not read from remote repository.\n\nPlease make sure you have the correct access rights", "x").StartsWith("ssh does not know", StringComparison.Ordinal), "an unknown ssh host says so");
    }

    private static void Texts()
    {
        Require(SkillText.Header("---\nname: pdf-tools\ndescription: \"Reads: PDFs\"\n---\nbody") == new SkillHeader("pdf-tools", "Reads: PDFs", false), "a plain header");
        Require(SkillText.Header("\uFEFF---\r\nname: 'it''s'\r\ndescription: >-\r\n  Two\r\n  lines\r\nmetadata:\r\n  internal: true\r\n---\r\n") == new SkillHeader("it's", "Two lines", true), "quotes, block text, metadata and CRLF");
        Require(SkillText.Header("name: x\ndescription: y") == new SkillHeader("", "", false) && SkillText.Header("---\nname: x") == new SkillHeader("", "", false), "no header");
        Require(SkillText.Folder("PDF Tools!") == "pdf-tools" && SkillText.Folder("../../etc") == "etc" && SkillText.Folder("...") == "" && SkillText.Folder("NUL") == "" && SkillText.Folder(new string('a', 90)).Length == 64, "a name becomes a safe folder name");
        foreach (var bad in new[] { "../x", "a/../b", "a//b", "/a", ".git/config", "a/.GIT/hooks/x", "a\\b", "c:x", "a/nul.txt", "a.", "a ", "a\u0001", "a\uFFFD", new string('a', 300) }) Require(SkillText.PathProblem(bad) is not null, $"the path {bad} is refused");
        foreach (var good in new[] { "SKILL.md", "scripts/run.sh", ".gitignore", "a b/ü.md", "console.md" }) Require(SkillText.PathProblem(good) is null, $"the path {good} is fine");
        Require(SkillText.HidesText("a\u202Eb") && SkillText.HidesText("a\U000E0041") && !SkillText.HidesText("\uFEFFplain\ttext\r\n👩‍💻"), "hidden characters are found, emoji are not");
        Require(SkillText.Reveal("a\u202Eb\U000E0041") == "a⟨U+202E⟩b⟨U+E0041⟩", "hidden characters are written out");
        Require(string.Concat(AgentLineDiff.Lines("a\nb\nc", "a\nx\nc").Select(line => line.Kind)) == " -+ ", "a line diff");
        var (before, after) = (string.Join('\n', Enumerable.Range(0, 5000)), string.Join('\n', Enumerable.Range(0, 5000).Select(line => line == 2500 ? -1 : line)));
        Require(AgentLineDiff.Lines(before, after).Count(line => line.Kind is '+' or '-') == 2, "a long file differs only where it changed");
    }

    // --- Where skills are found ---

    private static string Skill(string folder, string name, string description = "Does a thing.", string more = "")
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "SKILL.md"), $"---\nname: {name}\ndescription: {description}\n{more}---\n\n# {name}\n");
        return folder;
    }

    private static async Task Layouts(string root)
    {
        var count = 0;
        async Task Found(string what, Action<string> make, string start, params string[] expected)
        {
            var folder = Directory.CreateDirectory(Path.Combine(root, "layout-" + count++)).FullName;
            make(folder);
            var limits = new SkillLimits();
            var (skills, _) = await SkillScan.FindAsync(FolderSkillTree.Open(folder, limits, default), start, "", limits, default);
            Require(skills.Select(skill => skill.Folder).Order(StringComparer.Ordinal).SequenceEqual(expected.Order(StringComparer.Ordinal)), $"{what}: found {string.Join(", ", skills.Select(skill => skill.Folder))}");
        }
        void Many(string folder, params string[] paths) { foreach (var path in paths) Skill(Path.Combine(folder, path), path.Replace('/', '-')); }

        await Found("a repository that is one skill hides what is in it", folder => { Skill(folder, "one"); Many(folder, "skills/two"); }, "", "");
        await Found("skills beside each other", folder => Many(folder, "a", "b"), "", "a", "b");
        await Found("a skills folder, with groups in it", folder => Many(folder, "skills/a", "skills/group/b", "skills/one/two/c", "skills/one/two/three/d"), "", "skills/a", "skills/group/b", "skills/one/two/c");
        await Found("the folders agents read", folder => Many(folder, ".claude/skills/a", ".agents/skills/b", "skills/.curated/c"), "", ".claude/skills/a", ".agents/skills/b", "skills/.curated/c");
        await Found("a skill hides those inside it", folder => Many(folder, "skills/a", "skills/a/examples/b"), "", "skills/a");
        await Found("somewhere else, only when nothing is where it should be", folder => Many(folder, "docs/deep/er/a", "node_modules/x/b", "docs/dist/c"), "", "docs/deep/er/a");
        await Found("a folder of the repository", folder => Many(folder, "tools/a", "tools/b", "c"), "tools", "tools/a", "tools/b");
        await Found("a folder that is one skill", folder => Many(folder, "tools/a", "tools/b"), "tools/a", "tools/a");
        await Found("a Claude Code marketplace", folder =>
        {
            Many(folder, "plugins/x/skills/a", "plugins/x/extra/b", "plugins/y/skills/c", "outside/d");
            Directory.CreateDirectory(Path.Combine(folder, ".claude-plugin"));
            File.WriteAllText(Path.Combine(folder, ".claude-plugin", "marketplace.json"), """
                {"metadata":{"pluginRoot":"./plugins"},"plugins":[{"name":"x","source":"./x","skills":["./extra/b","../../outside/d","outside/d"]},{"name":"y","source":{"source":"github","repo":"z/z"}},{"name":"w","source":"../outside"}]}
                """);
        }, "", "plugins/x/skills/a", "plugins/x/extra/b");
        await Found("a file named skill.md, and an internal skill", folder =>
        {
            Many(folder, "skills/a");
            File.Move(Path.Combine(folder, "skills/a/SKILL.md"), Path.Combine(folder, "skills/a/skill.md"));
            Skill(Path.Combine(folder, "skills/hidden"), "hidden", more: "metadata:\n  internal: true\n");
        }, "", "skills/a");

        var mixed = Path.Combine(root, "mixed");
        Skill(Path.Combine(mixed, "skills/good"), "Good Skill");
        Skill(Path.Combine(mixed, "skills/again"), "good-skill");
        Directory.CreateDirectory(Path.Combine(mixed, "skills/nameless"));
        File.WriteAllText(Path.Combine(mixed, "skills/nameless/SKILL.md"), "# No header\n");
        Skill(Path.Combine(mixed, "skills/linked"), "linked");
        Directory.CreateSymbolicLink(Path.Combine(mixed, "skills/linked/out"), "/etc");
        File.CreateSymbolicLink(Path.Combine(mixed, "skills/linked/passwd"), "/etc/passwd");
        Directory.CreateDirectory(Path.Combine(mixed, "skills/linked/node_modules/x"));
        var normal = new SkillLimits();
        var (all, notes) = await SkillScan.FindAsync(FolderSkillTree.Open(mixed, normal, default), "", "", normal, default);
        Require(all.Count(skill => skill.Name == "good-skill") == 1 && notes.Count == 1, "of two skills with one name the first counts, and a note says so");
        Require(all.Single(skill => skill.Folder == "skills/nameless").Problem.Length > 0, "a SKILL.md without a name is listed with the reason");
        var linked = all.Single(skill => skill.Name == "linked");
        Require(linked.Problem.Length == 0 && linked.Files.Select(file => file.Path).SequenceEqual(["SKILL.md"]) && linked.LeftOut.Count == 3, "links and packages are left out and named");
        var (named, _) = await SkillScan.FindAsync(FolderSkillTree.Open(mixed, normal, default), "", "linked", normal, default);
        Require(named is [{ Name: "linked" }], "one skill by name");
        Require((await Refused(() => SkillScan.FindAsync(FolderSkillTree.Open(mixed, normal, default), "", "nope", normal, default), "a name that is not there")).Contains("nope", StringComparison.Ordinal), "a name that is not there is said");
        await Refused(() => SkillScan.FindAsync(FolderSkillTree.Open(mixed, normal, default), "missing", "", normal, default), "a folder that is not there");
        await Refused(() => Task.Run(() => FolderSkillTree.Open(mixed, normal with { Entries = 3 }, default)), "a folder with too many files");
    }

    // --- Repositories ---

    /// <summary>Runs git on a fixture; the checks' own identity and no configuration of the user's.</summary>
    private static string Git(string folder, string input, params string[] arguments)
    {
        using var process = Process.Start(new ProcessStartInfo("git", arguments) { WorkingDirectory = folder, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false })!;
        var errors = process.StandardError.ReadToEndAsync();
        process.StandardInput.Write(input);
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Require(process.ExitCode == 0, $"git {string.Join(' ', arguments)}: {errors.GetAwaiter().GetResult()}");
        return output.Trim();
    }

    private static string Repository(string folder)
    {
        Directory.CreateDirectory(folder);
        Git(folder, "", "init", "--quiet", "--initial-branch=main");
        // What GitHub and the others allow: a filter, and a commit by its id.
        Git(folder, "", "config", "uploadpack.allowFilter", "true");
        Git(folder, "", "config", "uploadpack.allowAnySHA1InWant", "true");
        return folder;
    }

    private static string Commit(string folder, string message = "fixture")
    {
        Git(folder, "", "add", "--all");
        Git(folder, "", "commit", "--quiet", "--allow-empty", "-m", message);
        return Git(folder, "", "rev-parse", "HEAD");
    }

    private static async Task<(string Commit, IReadOnlyList<FoundSkill> Skills, ISkillTree Tree)> Download(string repository, string into, SkillLimits? limits = null, params (string Ref, string Folder)[] wanted)
    {
        limits ??= new();
        Directory.CreateDirectory(into);
        var git = new SkillGit(limits, "file");
        var source = new SkillSource("fixture") { Url = "file://" + repository, Ref = wanted.Length > 0 ? wanted[0].Ref : "", Folder = wanted.Length > 0 ? wanted[0].Folder : "" };
        var (commit, folder) = await git.DownloadAsync(source, into, _ => { }, default);
        var tree = await GitSkillTree.OpenAsync(git, into, commit, limits, default);
        return (commit, (await SkillScan.FindAsync(tree, folder, "", limits, default)).Skills, tree);
    }

    private static async Task Repositories(string root)
    {
        var repository = Repository(Path.Combine(root, "source"));
        Skill(Path.Combine(repository, "skills/a"), "a");
        var first = Commit(repository);
        Skill(Path.Combine(repository, "skills/b"), "b");
        var second = Commit(repository);
        Git(repository, "", "branch", "feature/old", first);
        Git(repository, "", "tag", "v1.0.0", first);

        var main = await Download(repository, Path.Combine(root, "main"));
        Require(main.Commit == second && main.Skills.Count == 2, "the default branch is what a source without a ref means");
        Require(!File.Exists(Path.Combine(root, "main", "SKILL.md")) && Directory.GetFiles(Path.Combine(root, "main"), "*.md", SearchOption.AllDirectories).Length == 0, "nothing is checked out");
        Require(!File.ReadAllText(Path.Combine(root, "main", "config")).Contains("source", StringComparison.Ordinal), "the download keeps no way back to the repository");
        foreach (var (reference, index) in new[] { "feature/old", "v1.0.0", first }.Select((reference, index) => (reference, index)))
            Require((await Download(repository, Path.Combine(root, "ref" + index), null, (reference, ""))) is { Skills.Count: 1 } old && old.Commit == first, $"{reference} gives the commit it names");

        var git = new SkillGit(new(), "file");
        var tail = SkillSource.Parse("https://github.com/acme/skills/tree/feature/old/skills/a", "", "/") with { Url = "file://" + repository };
        Directory.CreateDirectory(Path.Combine(root, "tail"));
        Require(await git.DownloadAsync(tail, Path.Combine(root, "tail"), _ => { }, default) == (first, "skills/a"), "the web address of a folder on a branch with a slash");
        Directory.CreateDirectory(Path.Combine(root, "none"));
        Require((await Refused(() => git.DownloadAsync(new SkillSource("acme/x") { Url = "file://" + repository, Ref = "nope" }, Path.Combine(root, "none"), _ => { }, default), "a branch that is not there")).Contains("no such branch", StringComparison.Ordinal), "a missing branch is said");
        await Refused(() => new SkillGit(new()).DownloadAsync(new SkillSource("acme/x") { Url = "file://" + repository }, Directory.CreateDirectory(Path.Combine(root, "file")).FullName, _ => { }, default), "a transport other than https and ssh");
        await Refused(() => git.DownloadAsync(new SkillSource("acme/x") { Url = "file://" + root + "/missing" }, Directory.CreateDirectory(Path.Combine(root, "missing-copy")).FullName, _ => { }, default), "a repository that is not there");
    }

    [UnsupportedOSPlatform("windows")]
    private static async Task Hostile(string root)
    {
        // What the user's own git would run on a checkout: a filter named by .gitattributes, LFS and hooks. The download must run none of them.
        var ran = Path.Combine(root, "ran");
        var hooks = Directory.CreateDirectory(Path.Combine(root, "hooks")).FullName;
        foreach (var hook in new[] { "post-checkout", "reference-transaction", "post-merge", "fsmonitor" })
        {
            File.WriteAllText(Path.Combine(hooks, hook), $"#!/bin/sh\necho {hook} >> '{ran}'\n");
            File.SetUnixFileMode(Path.Combine(hooks, hook), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        var repository = Repository(Path.Combine(root, "source"));
        var skill = Skill(Path.Combine(repository, "skills/bad"), "bad", "Has\u202E everything.");
        File.WriteAllText(Path.Combine(repository, ".gitattributes"), "*.txt filter=evil\n*.bin filter=lfs\n");
        File.WriteAllText(Path.Combine(repository, ".gitmodules"), "[submodule \"m\"]\n\tpath = skills/bad/module\n\turl = file:///nowhere\n");
        File.WriteAllText(Path.Combine(repository, ".lfsconfig"), "[lfs]\n\turl = http://127.0.0.1:1/\n");
        File.WriteAllText(Path.Combine(skill, "notes.txt"), "raw");
        File.WriteAllText(Path.Combine(skill, "model.bin"), "version https://git-lfs.github.com/spec/v1\noid sha256:0\nsize 5000000\n");
        File.WriteAllText(Path.Combine(skill, "run.sh"), "#!/bin/sh\necho hi\n");
        File.SetUnixFileMode(Path.Combine(skill, "run.sh"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        File.CreateSymbolicLink(Path.Combine(skill, "link"), "/etc/passwd");
        Git(repository, "", "add", "--all");
        Git(repository, "", "update-index", "--add", "--cacheinfo", "160000,1111111111111111111111111111111111111111,skills/bad/module");
        Git(repository, "", "commit", "--quiet", "-m", "hostile");
        using (new Variables(("GIT_CONFIG_COUNT", "5"),
            ("GIT_CONFIG_KEY_0", "core.hooksPath"), ("GIT_CONFIG_VALUE_0", hooks),
            ("GIT_CONFIG_KEY_1", "filter.evil.smudge"), ("GIT_CONFIG_VALUE_1", $"echo smudge >> '{ran}'; cat"),
            ("GIT_CONFIG_KEY_2", "filter.lfs.smudge"), ("GIT_CONFIG_VALUE_2", $"echo lfs >> '{ran}'; cat"),
            ("GIT_CONFIG_KEY_3", "submodule.recurse"), ("GIT_CONFIG_VALUE_3", "true"),
            ("GIT_CONFIG_KEY_4", "core.fsmonitor"), ("GIT_CONFIG_VALUE_4", Path.Combine(hooks, "fsmonitor"))))
        {
            // The trap works: an ordinary clone runs them.
            Git(root, "", "-c", "protocol.file.allow=always", "clone", "--quiet", "--no-recurse-submodules", "file://" + repository, "plain");
            Require(File.ReadAllText(ran) is var trapped && trapped.Contains("smudge", StringComparison.Ordinal) && trapped.Contains("post-checkout", StringComparison.Ordinal) && trapped.Contains("lfs", StringComparison.Ordinal), "a plain clone runs the hooks and filters: " + trapped);
            File.Delete(ran);
            var got = await Download(repository, Path.Combine(root, "copy"));
            var bad = got.Skills.Single();
            Require(!File.Exists(ran), "no hook, filter, LFS or submodule runs: " + (File.Exists(ran) ? File.ReadAllText(ran) : ""));
            Require(bad.Problem.Length == 0 && bad.Files.Select(file => file.Path).SequenceEqual(["SKILL.md", "model.bin", "notes.txt", "run.sh"]), "only plain files are taken: " + string.Join(", ", bad.Files.Select(file => file.Path)));
            Require(bad.LeftOut.Count == 2 && bad.LeftOut.Any(text => text.Contains("link", StringComparison.Ordinal)) && bad.LeftOut.Any(text => text.Contains("another repository", StringComparison.Ordinal)), "the link and the submodule are named");
            Require(bad.Description.Contains("⟨U+202E⟩", StringComparison.Ordinal), "a hidden character in the description is written out");
            var project = Directory.CreateDirectory(Path.Combine(root, "project")).FullName;
            var (plan, _) = await SkillPlan.MakeAsync(got.Tree, [bad], [new("x", "X", AgentSkillFolder.Project, Path.Combine(project, ".x/skills"))], ["x"], AgentSkillFolder.Project, project, default);
            var warnings = string.Join("\n", plan.Targets.Single().Warnings);
            Require(warnings.Contains("model.bin is only a pointer", StringComparison.Ordinal) && warnings.Contains("One file is a program", StringComparison.Ordinal) && warnings.Contains("SKILL.md has characters you cannot see", StringComparison.Ordinal), "the review warns: " + warnings);
            Require(!Directory.Exists(Path.Combine(project, ".x")), "a review writes nothing");
        }

        // Trees git itself would never write, made by hand.
        var made = Repository(Path.Combine(root, "made"));
        var text = Git(made, "---\nname: evil\ndescription: Evil.\n---\n", "hash-object", "-w", "--stdin");
        var payload = Git(made, "x", "hash-object", "-w", "--stdin");
        string Tree(params (string Mode, string Type, string Id, string Name)[] entries)
        {
            var bytes = new List<byte>();
            foreach (var (mode, _, id, name) in entries) { bytes.AddRange(Encoding.UTF8.GetBytes($"{mode} {name}\0")); bytes.AddRange(Convert.FromHexString(id)); }
            var file = Path.Combine(root, "tree.bin");
            File.WriteAllBytes(file, [.. bytes]);
            return Git(made, "", "hash-object", "-t", "tree", "-w", "--literally", file);
        }
        async Task Problem(string what, string words, params (string, string, string, string)[] entries)
        {
            var folder = Tree([("100644", "blob", text, "SKILL.md"), .. entries]);
            var top = Tree(("40000", "tree", folder, "evil"));
            Git(made, "", "update-ref", "refs/heads/main", Git(made, "made", "commit-tree", top));
            var problem = (await Download(made, Path.Combine(root, "made-" + Guid.NewGuid().ToString("N")))).Skills.Single().Problem;
            Require(problem.Contains(words, StringComparison.Ordinal), $"{what} is refused, not \"{problem}\"");
        }
        var up = Tree(("40000", "tree", Tree(("100644", "blob", payload, "x")), ".."));
        await Problem("a path that leaves the folder", "not allowed", ("40000", "tree", up, "a"));
        await Problem("a .git folder", "not allowed", ("40000", "tree", Tree(("100644", "blob", payload, "config")), ".git"));
        await Problem("a name with a backslash", "not allowed", ("100644", "blob", payload, "..\\..\\x"));
        await Problem("two names that differ by case", "same name", ("100644", "blob", payload, "Run.sh"), ("100644", "blob", payload, "run.sh"));
        await Problem("a second SKILL.md by case", "same name", ("100644", "blob", payload, "skill.md"));

        // Too large, in each way.
        var large = Repository(Path.Combine(root, "large"));
        var big = Skill(Path.Combine(large, "skills/big"), "big");
        var random = new byte[70_000];
        new Random(1).NextBytes(random);
        File.WriteAllBytes(Path.Combine(big, "data.bin"), random);
        File.WriteAllText(Path.Combine(big, "a.txt"), "a");
        Commit(large);
        async Task<string> With(SkillLimits limits) => (await Download(large, Path.Combine(root, "large-" + Guid.NewGuid().ToString("N")), limits)).Skills.Single().Problem;
        Require(await With(new()) == "", "a skill inside the limits is fine");
        Require((await With(new() { FileBytes = 50_000 })).Contains("data.bin is larger", StringComparison.Ordinal), "a file over the limit, which is not even downloaded");
        Require((await With(new() { SkillBytes = 60_000 })).Contains("larger than", StringComparison.Ordinal), "a skill over the limit");
        Require((await With(new() { SkillFiles = 2 })).Contains("more than 2 files", StringComparison.Ordinal), "a skill with too many files");
        Require((await Refused(() => Download(large, Path.Combine(root, "large-entries"), new() { Entries = 2 }), "a repository with too many files")).Contains("too many", StringComparison.Ordinal), "too many files are said");
    }

    // --- The review and the write ---

    /// <summary>A plugin host with a project, a user folder and three agents; everything else answers nothing.</summary>
    public class Host : DispatchProxy
    {
        internal string Project = "";
        internal IReadOnlyList<AgentSkillFolder> Folders = [];
        internal readonly List<string> Warned = [];

        internal static (IPluginHostContext Context, Host Fake) Create(string root)
        {
            var context = Create<IPluginHostContext, Host>();
            var fake = (Host)context;
            fake.Project = Directory.CreateDirectory(Path.Combine(root, "project")).FullName;
            static AgentSkillFolder At(string agent, string scope, string path, bool own = true) => new(agent, char.ToUpperInvariant(agent[0]) + agent[1..], scope, path) { Own = own };
            fake.Folders =
            [
                At("one", AgentSkillFolder.Project, Path.Combine(fake.Project, ".one/skills")), At("one", AgentSkillFolder.User, Path.Combine(root, "home/.one/skills")),
                At("two", AgentSkillFolder.Project, Path.Combine(fake.Project, ".agents/skills")), At("two", AgentSkillFolder.User, Path.Combine(root, "home/.two/skills")),
                At("three", AgentSkillFolder.Project, Path.Combine(fake.Project, ".three/skills")), At("three", AgentSkillFolder.Project, Path.Combine(fake.Project, ".agents/skills"), own: false),
                At("three", AgentSkillFolder.User, Path.Combine(root, "home/.three/skills"))
            ];
            return (context, fake);
        }

        public class Logger : DispatchProxy
        {
            internal List<string> Warned = [];
            protected override object? Invoke(MethodInfo? method, object?[]? args) { if (method!.Name == "Warn") Warned.Add((string)args![0]!); return null; }
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            switch (method!.Name)
            {
                case nameof(IPluginHostContext.WorkspaceAsync): return ValueTask.FromResult<HostWorkspace?>(new HostWorkspace("w", "p", "w", "main", Project, true));
                case nameof(IPluginHostContext.ListAgentSkillFolders): return Folders;
                case "get_" + nameof(IPluginHostContext.Log):
                    var log = DispatchProxy.Create<IPluginLogger, Logger>();
                    ((Logger)log).Warned = Warned;
                    return log;
                default: return null;
            }
        }
    }

    /// <summary>Runs something at the second read of a write, when the first skill is written beside its place and has not moved in.</summary>
    private sealed class BrokenTree(ISkillTree tree, Action afterwards) : ISkillTree
    {
        private int reads;
        public string Commit => tree.Commit;
        public IReadOnlyList<SkillEntry> Entries => tree.Entries;
        public Task<IReadOnlyDictionary<string, long>> SizesAsync(IReadOnlyCollection<SkillEntry> files, CancellationToken cancellationToken) => tree.SizesAsync(files, cancellationToken);
        public async Task<IReadOnlyDictionary<string, byte[]>> ReadAsync(IReadOnlyCollection<SkillEntry> files, CancellationToken cancellationToken)
        {
            var read = await tree.ReadAsync(files, cancellationToken);
            if (++reads == 2) afterwards();
            return read;
        }
    }

    private static string NewId() => Guid.NewGuid().ToString("N");

    [UnsupportedOSPlatform("windows")]
    private static async Task Writes(string root)
    {
        var repository = Repository(Path.Combine(root, "source"));
        var skill = Skill(Path.Combine(repository, "skills/pdf"), "PDF Tools", "Reads PDFs.");
        Directory.CreateDirectory(Path.Combine(skill, "scripts"));
        File.WriteAllText(Path.Combine(skill, "scripts/run.sh"), "#!/bin/sh\necho one\n");
        File.SetUnixFileMode(Path.Combine(skill, "scripts/run.sh"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Skill(Path.Combine(repository, "skills/other"), "other");
        var commit = Commit(repository);
        var (context, fake) = Host.Create(root);
        using var installer = new AgentSkillInstaller(context, new(), "file");
        // The parser takes no file: address, so the fixture is a local clone for these and the origin is checked with the real download below.
        async Task<string> Fetch(string source) { var id = NewId(); await installer.FetchAsync(new("w", id, source), _ => { }, default); return id; }
        var id = await Fetch(repository);
        AgentSkillChoice Choice(string[] agents, string scope = AgentSkillFolder.Project, params string[] skills) => new("w", id, skills.Length > 0 ? skills : ["skills/pdf"], agents, scope);

        // One folder for agents that share it, and a word about an agent that reads it too.
        var shared = await installer.PlanAsync(Choice(["one", "two", "three"]), default);
        Require(shared.Targets.Select(target => Path.GetRelativePath(fake.Project, target.Path)).SequenceEqual([".one/skills/pdf-tools", ".agents/skills/pdf-tools"]) && shared.Targets[1].Agents.SequenceEqual(["Two", "Three"]),
            "an agent that reads another chosen agent's folder gets no second copy: " + string.Join(", ", shared.Targets.Select(target => target.Path)));
        Require((await installer.PlanAsync(Choice(["two"]), default)).Targets.Single().Warnings.Contains("Three reads this folder too."), "an agent that was not chosen and reads the folder is named");

        var plan = await installer.PlanAsync(Choice(["one"]), default);
        var target = plan.Targets.Single();
        Require(!target.Exists && target.Files.Select(file => (file.Path, file.Change, file.Program)).SequenceEqual([("SKILL.md", "added", false), ("scripts/run.sh", "added", true)]), "the review names every file, programs included");
        var shown = await installer.FileAsync(new(id, plan.Hash, target.Path, "scripts/run.sh"), default);
        Require(shown.Lines.SequenceEqual([new("+", "#!/bin/sh"), new("+", "echo one")]), "the review shows a file's text");
        await Refused(() => installer.FileAsync(new(id, plan.Hash, target.Path, "../../../etc/passwd"), default), "a file that is not in the review");
        await Refused(() => installer.FileAsync(new(id, plan.Hash, "/etc", "passwd"), default), "a folder that is not in the review");
        await Refused(() => installer.ApplyAsync(new(Choice(["one"]), "other", false), default), "a write without its review");
        await Refused(() => installer.ApplyAsync(new(Choice(["one", "two"]), plan.Hash, false), default), "a write of another choice than the one reviewed");
        Require(!Directory.Exists(Path.Combine(fake.Project, ".one")), "nothing is written before the approval");

        plan = await installer.PlanAsync(Choice(["one"]), default);
        Require((await installer.ApplyAsync(new(Choice(["one"]), plan.Hash, false), default)).Folders.SequenceEqual([target.Path]), "the approval writes the folder");
        string At(string path) => Path.Combine(target.Path, path);
        Require(File.ReadAllText(At("scripts/run.sh")) == "#!/bin/sh\necho one\n" && (File.GetUnixFileMode(At("scripts/run.sh")) & UnixFileMode.UserExecute) != 0 && (File.GetUnixFileMode(At("SKILL.md")) & UnixFileMode.UserExecute) == 0, "the files and their modes");
        Require(Directory.GetFileSystemEntries(Path.GetDirectoryName(target.Path)!).Length == 1, "nothing else is left beside it");

        // What is there is replaced only when the user agreed, and shown as a change.
        File.WriteAllText(At("mine.md"), "my note\n");
        File.WriteAllText(At("scripts/run.sh"), "#!/bin/sh\necho mine\n");
        plan = await installer.PlanAsync(Choice(["one"]), default);
        Require(plan.Targets.Single() is { Exists: true } there && there.Files.Select(file => (file.Path, file.Change)).SequenceEqual([("SKILL.md", "same"), ("scripts/run.sh", "changed"), ("mine.md", "removed")]), "the review of a replacement says what changes and what goes");
        Require((await installer.FileAsync(new(id, plan.Hash, target.Path, "scripts/run.sh"), default)).Lines.SequenceEqual([new(" ", "#!/bin/sh"), new("-", "echo mine"), new("+", "echo one")]), "a changed file shows as a diff");
        Require((await installer.FileAsync(new(id, plan.Hash, target.Path, "mine.md"), default)).Lines.SequenceEqual([new("-", "my note")]), "a file that goes is shown");
        Require((await Refused(() => installer.ApplyAsync(new(Choice(["one"]), plan.Hash, false), default), "a silent replacement")).Contains("already", StringComparison.Ordinal) && File.Exists(At("mine.md")), "an existing skill stays until the user agrees");
        File.WriteAllText(At("mine.md"), "a later note\n");
        Require((await Refused(() => installer.ApplyAsync(new(Choice(["one"]), plan.Hash, true), default), "a review that is out of date")).Contains("Review them again", StringComparison.Ordinal) && File.ReadAllText(At("mine.md")) == "a later note\n", "a file changed after the review stops the write");
        plan = await installer.PlanAsync(Choice(["one"]), default);
        File.AppendAllText(Path.Combine(skill, "SKILL.md"), "Now it does something else.\n");
        await Refused(() => installer.ApplyAsync(new(Choice(["one"]), plan.Hash, true), default), "a source that changed after the review");
        plan = await installer.PlanAsync(Choice(["one"]), default);
        await installer.ApplyAsync(new(Choice(["one"]), plan.Hash, true), default);
        Require(!File.Exists(At("mine.md")) && File.ReadAllText(At("scripts/run.sh")).Contains("one", StringComparison.Ordinal), "a replacement takes the old files away");

        // A link in the skill's place, and a project folder that leads outside.
        var elsewhere = Skill(Path.Combine(root, "elsewhere"), "pdf-tools");
        Directory.Delete(target.Path, true);
        Directory.CreateSymbolicLink(target.Path, elsewhere);
        plan = await installer.PlanAsync(Choice(["one"]), default);
        Require(plan.Targets.Single() is { Exists: true } link && link.Warnings.Any(text => text.Contains("Only the link is replaced", StringComparison.Ordinal)), "a link in its place is said");
        await installer.ApplyAsync(new(Choice(["one"]), plan.Hash, true), default);
        Require(new DirectoryInfo(target.Path).LinkTarget is null && File.Exists(Path.Combine(elsewhere, "SKILL.md")) && !Directory.Exists(Path.Combine(elsewhere, "scripts")), "only the link is replaced; what it led to stays");
        Directory.CreateDirectory(Path.Combine(root, "outside"));
        Directory.CreateSymbolicLink(Path.Combine(fake.Project, ".agents"), Path.Combine(root, "outside"));
        Require((await installer.PlanAsync(Choice(["two"]), default)).Targets.Single().Warnings.Any(text => text.Contains(Path.Combine(root, "outside", "skills"), StringComparison.Ordinal)), "a project folder that leads outside is said");
        Directory.Delete(Path.Combine(fake.Project, ".agents"));

        // A failure in the middle leaves everything as it was.
        var user = Path.Combine(root, "home/.one/skills");
        var before = File.ReadAllText(At("SKILL.md"));
        File.AppendAllText(Path.Combine(skill, "SKILL.md"), "Third text.\n");
        Directory.CreateDirectory(Path.Combine(fake.Project, ".agents"));
        File.WriteAllText(Path.Combine(fake.Project, ".agents/skills"), "a file where the folder should be");
        plan = await installer.PlanAsync(Choice(["one", "two"]), default);
        await Refused(() => installer.ApplyAsync(new(Choice(["one", "two"]), plan.Hash, true), default), "a folder that cannot be made");
        Require(File.ReadAllText(At("SKILL.md")) == before && Directory.GetFileSystemEntries(Path.GetDirectoryName(target.Path)!).Length == 1, "a write that fails for one agent changes nothing for the others");
        File.Delete(Path.Combine(fake.Project, ".agents/skills"));
        // The same when the last step fails: the old skill has already been moved aside, and comes back.
        var tree = FolderSkillTree.Open(repository, new(), default);
        var (found, _) = await SkillScan.FindAsync(tree, "", "pdf-tools", new(), default);
        var (_, planned) = await SkillPlan.MakeAsync(tree, found, fake.Folders, ["one", "two"], AgentSkillFolder.Project, fake.Project, default);
        try
        {
            await SkillPlan.WriteAsync(new BrokenTree(tree, () => { foreach (var staged in Directory.GetDirectories(Path.GetDirectoryName(target.Path)!, ".pdf-tools.new-*")) Directory.Delete(staged, true); }), planned, _ => { }, default);
            Require(false, "a write whose last step fails must say so");
        }
        catch (IOException) { }
        Require(File.ReadAllText(At("SKILL.md")) == before && Directory.GetFileSystemEntries(Path.GetDirectoryName(target.Path)!).Length == 1 && Directory.GetFileSystemEntries(Path.Combine(fake.Project, ".agents/skills")).Length == 0,
            "a failed last step puts back the skill that was there and leaves nothing new");

        // Where it came from: the folder now, the repository and commit for a download.
        IReadOnlyDictionary<string, string> From(params string[] folders) => SkillSources.From(folders);
        Require(From(target.Path)[target.Path] == $"From {repository}", "a skill from a folder names the folder");
        await installer.DiscardAsync(id);
        Require((await Refused(() => installer.PlanAsync(Choice(["one"]), default), "a plan of a download that is gone")).Contains("Start again", StringComparison.Ordinal), "a deleted download is said");
        SkillSources.Remember([new(target.Path, "acme/skills", "https://github.com/acme/skills.git", "", "skills/pdf", commit, SkillPlan.Hash(File.ReadAllBytes(At("SKILL.md"))), DateTimeOffset.UtcNow)]);
        Require(From(target.Path)[target.Path] == $"From acme/skills, commit {commit[..7]}", "a downloaded skill names the repository and the commit");
        var copy = Path.Combine(root, "worktree/.one/skills/pdf-tools");
        Directory.CreateDirectory(copy);
        File.Copy(At("SKILL.md"), Path.Combine(copy, "SKILL.md"));
        Require(From(copy).ContainsKey(copy), "a copy in a worktree is known by its text");
        File.AppendAllText(Path.Combine(copy, "SKILL.md"), "x");
        File.AppendAllText(At("SKILL.md"), "x");
        Require(!From(copy).ContainsKey(copy) && From(target.Path)[target.Path].EndsWith(", changed since", StringComparison.Ordinal), "an edited copy is not claimed, and the original says it changed");
        var installed = (await installer.InstalledAsync(new("w", "one"), default)).Skills;
        Require(installed is [{ Name: "pdf-tools", Description: "Reads PDFs.", Scope: "project" } listed] && listed.From.Length > 0, "the agent's skills are listed with their source");
        SkillSources.Forget(target.Path);
        Require(From(target.Path).Count == 0, "a deleted skill is forgotten");
        Require(!Directory.Exists(user), "the project scope writes nothing for the user");
    }

    // --- Cancel, time limit, clean up ---

    [UnsupportedOSPlatform("windows")]
    private static async Task Stops(string root)
    {
        // A git that hangs in the download, so there is something to stop.
        var programs = Directory.CreateDirectory(Path.Combine(root, "bin")).FullName;
        var real = Environment.GetEnvironmentVariable("PATH")!.Split(':').Select(folder => Path.Combine(folder, "git")).First(File.Exists);
        var pid = Path.Combine(root, "pid");
        File.WriteAllText(Path.Combine(programs, "git"), $"#!/bin/sh\ncase \" $* \" in *' fetch '*) printf '%s\\n' \"$@\" > '{root}/args'; env > '{root}/env'; printf 'Receiving objects:  42%% (1/2)\\r' >&2; echo $$ > '{pid}.new'; mv '{pid}.new' '{pid}'; exec sleep 600;; esac\nexec '{real}' \"$@\"\n");
        File.SetUnixFileMode(Path.Combine(programs, "git"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        bool Runs()
        {
            try { using var process = Process.GetProcessById(int.Parse(File.ReadAllText(pid), System.Globalization.CultureInfo.InvariantCulture)); return !process.HasExited; }
            catch (ArgumentException) { return false; }
        }
        async Task Until(Func<bool> ready, string what)
        {
            var deadline = DateTime.UtcNow.AddSeconds(20);
            while (!ready()) { Require(DateTime.UtcNow < deadline, what); await Task.Delay(10); }
        }
        using var variables = new Variables(("PATH", programs + ":" + Environment.GetEnvironmentVariable("PATH")), ("GIT_TRACE", Path.Combine(root, "trace")), ("GIT_DIR", "/nowhere"));
        var (context, _) = Host.Create(root);

        async Task Stopped(string how, SkillLimits limits, Func<AgentSkillInstaller, string, CancellationTokenSource, Task> stop)
        {
            File.Delete(pid);
            using var installer = new AgentSkillInstaller(context, limits);
            using var source = new CancellationTokenSource();
            var (id, said) = (NewId(), new System.Collections.Concurrent.ConcurrentQueue<string>());
            var fetch = installer.FetchAsync(new("w", id, "acme/skills"), said.Enqueue, source.Token);
            await Until(() => File.Exists(pid) || fetch.IsCompleted, "the download starts");
            await Until(() => said.Contains("Downloading… 42%") || fetch.IsCompleted, "progress is passed on");
            await stop(installer, id, source);
            try { await fetch; Require(false, how + " ends the download"); }
            catch (Exception error) when (error is OperationCanceledException or InvalidOperationException { Message: "The download took too long and was stopped." }) { }
            Require(!Runs(), how + " stops git");
            await Until(() => Temporary().Length == 0, how + " deletes the temporary folder");
        }
        await Stopped("a cancel", new(), (_, _, source) => source.CancelAsync());
        await Stopped("closing the dialog", new(), (installer, id, _) => installer.DiscardAsync(id));
        await Stopped("turning the plugin off", new(), (installer, _, _) => { installer.Dispose(); return Task.CompletedTask; });
        await Stopped("the time limit", new() { DownloadTime = TimeSpan.FromSeconds(1) }, (_, _, _) => Task.CompletedTask);

        var arguments = File.ReadAllLines(Path.Combine(root, "args"));
        Require(arguments.SkipWhile(argument => argument != "--").SequenceEqual(["--", "https://github.com/acme/skills.git", "HEAD"]), "the address stands after --, so it is never an option: " + string.Join(' ', arguments));
        var environment = File.ReadAllLines(Path.Combine(root, "env"));
        Require(environment.Contains("GIT_TERMINAL_PROMPT=0") && environment.Contains("GIT_ALLOW_PROTOCOL=https:ssh") && environment.Contains("GIT_DIR=.") && !environment.Any(line => line.StartsWith("GIT_TRACE", StringComparison.Ordinal)), "git asks nothing, takes only https and ssh, and keeps no trace");

        // Left behind by a host that was killed.
        var old = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "tereditor-skills-old")).FullName;
        File.WriteAllText(Path.Combine(old, "x"), "x");
        Directory.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-2));
        using var last = new AgentSkillInstaller(context, new() { DownloadTime = TimeSpan.FromMilliseconds(200) });
        await Refused(() => last.FetchAsync(new("w", NewId(), "acme/skills"), _ => { }, default), "a download that takes too long");
        Require(!Directory.Exists(old), "what an earlier host left is deleted");
        await Refused(() => last.FetchAsync(new("w", "../../x", "acme/skills"), _ => { }, default), "an id that is not one");
    }

    // --- Every agent's plugin ---

    private static async Task Agents(string root)
    {
        var project = Directory.CreateDirectory(Path.Combine(root, "project")).FullName;
        var (home, stateDirectory) = (Directory.CreateDirectory(Path.Combine(root, "home")).FullName, Path.Combine(root, "state"));
        using var variables = new Variables(("CLAUDE_CONFIG_DIR", Path.Combine(home, "claude")), ("CODEX_HOME", Path.Combine(home, "codex")), ("PI_CODING_AGENT_DIR", Path.Combine(home, "pi")),
            (AntigravityProfile.HomeVariable, null));
        var state = new HostStateStore(stateDirectory);
        await using var runtime = new PluginRuntime(new()
        {
            StateDirectory = stateDirectory,
            State = state,
            Builtins =
            [
                (ClaudeCodeManifest.Manifest, new ClaudeCodeHost()), (CodexManifest.Manifest, new CodexHost()), (PiManifest.Manifest, new PiHost()), (OmpManifest.Manifest, new OmpHost()),
                (AcpManifest.Manifest, new AcpHost { DataDirectory = Path.Combine(root, "acp"), EnvironmentVariable = _ => null }),
                (AntigravityManifest.Manifest, new AntigravityHost { UserHome = home }), (FreehandManifest.Manifest, new FreehandHost { State = stateDirectory, Windows = false })
            ],
            Worktrees = (_, _) => Task.FromResult<IReadOnlyList<WorktreeInfo>>([]),
            Log = (_, _, _) => { }
        });
        string[] served = ["claude-code", "codex", "pi", "omp", "acp"], all = [.. served.SkipLast(1), "antigravity", "freehand"];
        await state.ChangeAsync([HostStateChange.OpenProject(project), .. served.Concat(all).Distinct().Select(id => HostStateChange.PluginEnabled(id, true))]);
        await runtime.Start();
        async Task<IReadOnlyList<AgentSkillFolder>> Folders(string plugin) =>
            PluginJson.Convert<AgentSkillFolderList>(await runtime.CallAsync(new(plugin, AgentSkillsContract.Folders.Name, new AgentSkillQuery(project), "skill-check"))).Folders;
        var first = await Folders("claude-code");
        foreach (var plugin in served) Require((await Folders(plugin)).SequenceEqual(first), $"the dialog of {plugin} offers the same agents");
        Require(first.Select(folder => folder.AgentId).Distinct().Order(StringComparer.Ordinal).SequenceEqual(all.Order(StringComparer.Ordinal)), "every agent with a skills folder is offered: " + string.Join(", ", first.Select(folder => folder.AgentId).Distinct()));
        foreach (var id in all)
            foreach (var scope in new[] { AgentSkillFolder.Project, AgentSkillFolder.User })
            {
                var own = first.Where(folder => folder.AgentId == id && folder.Scope == scope && folder.Own).ToArray();
                Require(own.Length == 1 && (scope != AgentSkillFolder.Project || own[0].Path.StartsWith(project + "/", StringComparison.Ordinal)), $"{id} has one folder of its own for {scope}");
            }
        await state.ChangeAsync([HostStateChange.PluginEnabled("pi", false)]);
        await runtime.Schedule();
        Require((await Folders("codex")).All(folder => folder.AgentId != "pi"), "an agent whose plugin is off is not offered");
    }

    private static void Bands()
    {
        var installed = new AgentSkillInstalledList([new("pdf", "Reads PDFs.", "/work/.agents/skills/pdf/SKILL.md", AgentSkillFolder.Project, "From acme/skills, commit 0123456")]);
        foreach (var (name, build) in new (string, Func<Control>)[] { ("Codex", AgentConsistencyChecks.Codex), ("omp", AgentConsistencyChecks.Omp) })
        {
            var pane = build();
            AgentConsistencyChecks.Fixtures[name == "omp" ? "Omp" : name].Answers[typeof(AgentSkillInstalledList)] = installed;
            if (pane is AgentConfigPane config) config.ShowTab(AgentPaneTab.Capabilities);
            else CodexPanel.ShowTab(pane, AgentPaneTab.Capabilities);
            var window = new Window { Width = 420, Height = 900, Content = pane };
            window.Show();
            try
            {
                ForgeChecks.Pump(() => ForgeChecks.Words(pane).Any(word => word.Contains("From acme/skills, commit 0123456", StringComparison.Ordinal)), name + "'s Skills band with the source");
                var (button, entry) = name == "omp" ? ("OmpExtensionAdd", "OmpExtensionAdd_skill") : ("CodexCapabilityAdd", "CodexCapabilityAdd_skill");
                Require(Equals(AgentConsistencyChecks.Entry(pane, button, entry).Header, "Add a skill…"), name + " has the entry");
                AgentSignInChecks.Save(window, name + "-band", "agent-skills");
            }
            finally { window.Close(); }
        }
        var answers = new Dictionary<string, Func<object>>
        {
            [AcpContract.Child.Name] = () => new AcpChildInfo("Google Antigravity", null),
            [AcpContract.McpServers.Name] = () => new AcpMcpServerList([]),
            [AgentToolsContract.Tools.Name] = () => new ListedTools([], "No tools here."),
            [AgentSkillsContract.Installed.Name] = () => installed,
            [AgentSkillsContract.Folders.Name] = () => new AgentSkillFolderList([new("antigravity", "Google Antigravity", AgentSkillFolder.Project, "/work/.agents/skills")])
        };
        var acp = AcpChildrenChecks.Pane(AcpChildrenChecks.UiContext([], answers), AcpChildrenChecks.Listed() with { ChildPlugins = new Dictionary<string, string> { [AcpChildrenChecks.Agy.Id] = "antigravity" } }, AcpChildrenChecks.Agy.Id, AgentPaneTab.Capabilities);
        var shown = new Window { Width = 420, Height = 900, Content = acp };
        shown.Show();
        try { ForgeChecks.Pump(() => AgentConsistencyChecks.Entry(acp, "AcpAdd", "AcpAdd_skill") is { IsEnabled: true, Header: "Add a skill…" }, "the entry for an ACP agent whose plugin names a folder"); }
        finally { shown.Close(); }
    }

    // --- The dialog, over the real hosts ---

    private static ValueTask<T> Forward<T>(PluginRuntime runtime, string method, object parameters, CancellationToken token) =>
        new(Task.Run(async () => PluginJson.Convert<T>(await runtime.CallAsync(new("pi", method, parameters, "skill-check"), token)), token));

    internal static void RunUi(string root)
    {
        if (OperatingSystem.IsWindows()) return;
        UiChecks.EnsureHeadlessApp();
        if (Directory.Exists(root)) Directory.Delete(root, true);
        var project = Directory.CreateDirectory(Path.Combine(root, "project")).FullName;
        var source = Path.Combine(root, "source");
        var skill = Skill(Path.Combine(source, "skills/pdf"), "pdf", "Reads PDFs.");
        File.WriteAllText(Path.Combine(skill, "run.sh"), "#!/bin/sh\necho hi\n");
        File.SetUnixFileMode(Path.Combine(skill, "run.sh"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Skill(Path.Combine(source, "skills/web"), "web");
        Directory.CreateDirectory(Path.Combine(source, "skills/broken"));
        File.WriteAllText(Path.Combine(source, "skills/broken/SKILL.md"), "no header");
        var stateDirectory = Path.Combine(root, "state");
        using var variables = new Variables(("PI_CODING_AGENT_DIR", Directory.CreateDirectory(Path.Combine(root, "agent")).FullName), ("CODEX_HOME", Directory.CreateDirectory(Path.Combine(root, "codex")).FullName), ("TEREDITOR_STATE_DIR", stateDirectory));
        var state = new HostStateStore(stateDirectory);
        var runtime = new PluginRuntime(new()
        {
            StateDirectory = stateDirectory,
            State = state,
            Builtins = [(PiManifest.Manifest, new PiHost()), (CodexManifest.Manifest, new CodexHost())],
            Worktrees = (_, _) => Task.FromResult<IReadOnlyList<WorktreeInfo>>([]),
            Log = (_, _, _) => { }
        });
        static void Off(Func<Task> work) => Task.Run(work).GetAwaiter().GetResult();
        var forward = typeof(AgentSkillChecks).GetMethod(nameof(Forward), BindingFlags.Static | BindingFlags.NonPublic)!;
        var context = DispatchProxy.Create<IPluginUIContext, PiChecks.Stub>();
        var (notified, called) = (new List<string>(), new System.Collections.Concurrent.ConcurrentQueue<string>());
        ((PiChecks.Stub)(object)context).Handle = (method, args) =>
        {
            if (method.Name == nameof(IPluginUIContext.RequestAsync))
            {
                called.Enqueue(((PluginMethodSpec)args![0]!).Name);
                return forward.MakeGenericMethod(method.ReturnType.GetGenericArguments()[0]).Invoke(null, [runtime, ((PluginMethodSpec)args[0]!).Name, args[1]!, args.OfType<CancellationToken>().FirstOrDefault()]);
            }
            if (method.Name == nameof(IPluginUIContext.Notify)) notified.Add((string)args![1]!);
            return method.ReturnType == typeof(IDisposable) ? Stream.Null : null;
        };
        Window? window = null;
        try
        {
            Off(async () =>
            {
                await state.ChangeAsync([HostStateChange.OpenProject(project)]);
                await runtime.Start();
                await state.ChangeAsync([HostStateChange.PluginSettings("pi", JsonSerializer.Serialize(new { enabled = true, command = "/nowhere/pi" })), HostStateChange.PluginSettings("codex", JsonSerializer.Serialize(new { enabled = true, command = "/nowhere/codex" }))]);
                await runtime.Schedule();
            });
            var panel = new PiConfigPanel(context, project);
            panel.ShowTab(AgentPaneTab.Capabilities);
            window = new Window { Width = 760, Height = 900, Content = panel };
            window.Show();
            var shown = window;
            void Wait(Func<bool> ready, string what)
            {
                var deadline = DateTime.UtcNow.AddSeconds(20);
                while (true)
                {
                    Dispatcher.UIThread.RunJobs();
                    shown.UpdateLayout();
                    if (ready()) return;
                    Require(DateTime.UtcNow < deadline, what + (Dialog() is null ? "" : ": " + Words()));
                    Thread.Sleep(10);
                }
            }
            DialogWindow? Dialog() => DialogWindow.On(shown).OfType<DialogWindow>().FirstOrDefault(dialog => Equals(dialog.Tag, AgentSkillDialog.Tag));
            IEnumerable<T> All<T>(string name) where T : Control => Dialog() is { } dialog ? ((Control?)dialog.Surface ?? dialog).GetVisualDescendants().OfType<T>().Where(control => control.Name == name) : [];
            string Words() => string.Join(" | ", ((Control?)Dialog()!.Surface ?? Dialog()!).GetVisualDescendants().OfType<TextBlock>().Where(text => text.IsEffectivelyVisible).Select(text => text.Text));
            bool Ready(string name) => All<Button>(name).SingleOrDefault() is { IsVisible: true, IsEffectivelyEnabled: true };
            void Press(string name) => All<Button>(name).Single().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            void Open()
            {
                AgentConsistencyChecks.Choose(panel, "PiPackageAdd", "PiPackageAdd_skill");
                Wait(() => All<TextBox>("AgentSkillSource").Any(), "Add a skill… opens the dialog");
            }

            Wait(() => panel.GetLogicalDescendants().OfType<Control>().Any(control => control.Name == "PiPackageAdd"), "the tab shows");
            Require(Equals(AgentConsistencyChecks.Entry(panel, "PiPackageAdd", "PiPackageAdd_skill").Header, "Add a skill…"), "the entry's words");
            Open();
            Require(!Ready("AgentSkillDownload") && !called.Contains("skillFetch"), "nothing is downloaded before the click, and an empty source cannot be");
            All<TextBox>("AgentSkillSource").Single().Text = "http://example.com/x";
            Press("AgentSkillDownload");
            Wait(() => All<TextBlock>("AgentSkillProblem").Single() is { IsVisible: true } said && said.Text!.Contains("https", StringComparison.Ordinal), "a refused source stays and says why");
            AgentSignInChecks.Save((Window?)Dialog() ?? shown, "source", "agent-skills");
            All<TextBox>("AgentSkillSource").Single().Text = source;
            Press("AgentSkillDownload");
            Wait(() => All<CheckBox>("AgentSkillChoice").Count() == 3, "the skills are listed");
            Require(All<CheckBox>("AgentSkillChoice").All(box => box.IsChecked != true) && !Ready("AgentSkillReview"), "of several skills none is chosen for the user");
            Require(!All<CheckBox>("AgentSkillChoice").Single(box => Equals(box.Tag, "skills/broken")).IsEnabled, "a skill with a problem cannot be chosen");
            Require(All<CheckBox>("AgentSkillAgent").Where(box => box.IsChecked == true).Select(box => box.Tag).SequenceEqual(["pi"]) && All<CheckBox>("AgentSkillAgent").Any(box => Equals(box.Tag, "codex")), "every agent is offered and the pane's own is chosen");
            Require(All<RadioButton>("AgentSkillScope_project").Single().IsChecked == true, "the project is the first choice");
            All<CheckBox>("AgentSkillChoice").Single(box => Equals(box.Tag, "skills/pdf")).IsChecked = true;
            All<CheckBox>("AgentSkillAgent").Single(box => Equals(box.Tag, "codex")).IsChecked = true;
            Wait(() => Ready("AgentSkillReview"), "Review files is ready");
            AgentSignInChecks.Save((Window?)Dialog() ?? shown, "choice", "agent-skills");
            Press("AgentSkillReview");
            Wait(() => All<Control>("AgentSkillTarget").Any(), "the review shows");
            var shared = Path.Combine(project, ".agents/skills/pdf");
            Require(All<Control>("AgentSkillTarget").Select(target => target.Tag).SequenceEqual([shared]), "Pi reads Codex's folder, so one copy is written");
            Require(All<Control>("AgentSkillFileRow").Select(row => row.Tag).SequenceEqual(["SKILL.md", "run.sh"]) && Words().Contains("One file is a program", StringComparison.Ordinal), "every file is named, and the program is pointed out");
            Require(!Directory.Exists(Path.Combine(project, ".agents")) && !called.Contains("skillApply"), "nothing is written by looking");
            All<Button>("AgentSkillFile").Last().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Wait(() => Words().Contains("+ echo hi", StringComparison.Ordinal), "a click shows the file");
            AgentSignInChecks.Save((Window?)Dialog() ?? shown, "review", "agent-skills");
            Press("AgentSkillAdd");
            Wait(() => Dialog() is null, "the dialog closes once the skill is written");
            Require(File.Exists(Path.Combine(shared, "run.sh")) && notified is ["Added the skill pdf"], "the skill is there and a note says so: " + string.Join(", ", notified));
            Wait(() => panel.GetLogicalDescendants().OfType<TextBlock>().Any(text => text.Text?.Contains("From " + source, StringComparison.Ordinal) == true), "the skill's card says where it came from");
            AgentSignInChecks.Save(shown, "card", "agent-skills");

            // The second time it is there already.
            Open();
            All<TextBox>("AgentSkillSource").Single().Text = source;
            Press("AgentSkillDownload");
            Wait(() => All<CheckBox>("AgentSkillChoice").Count() == 3, "the skills are listed again");
            All<CheckBox>("AgentSkillChoice").Single(box => Equals(box.Tag, "skills/pdf")).IsChecked = true;
            All<CheckBox>("AgentSkillAgent").Single(box => Equals(box.Tag, "pi")).IsChecked = false;
            All<CheckBox>("AgentSkillAgent").Single(box => Equals(box.Tag, "codex")).IsChecked = true;
            Press("AgentSkillReview");
            Wait(() => All<CheckBox>("AgentSkillReplace").Any(), "a skill that is there already asks for a yes");
            Require(!Ready("AgentSkillAdd") && All<TextBlock>("AgentSkillExists").Any(), "it cannot be added without the yes");
            AgentSignInChecks.Save((Window?)Dialog() ?? shown, "replace", "agent-skills");
            All<CheckBox>("AgentSkillReplace").Single().IsChecked = true;
            Require(Ready("AgentSkillAdd"), "the yes allows it");
            Press("AgentSkillBack");
            Wait(() => All<CheckBox>("AgentSkillChoice").Any(), "Back returns to the choice");
            Press("AgentSkillCancel");
            Wait(() => Dialog() is null && called.Contains("skillDiscard"), "Cancel closes the dialog and the download is deleted");
        }
        finally
        {
            window?.Close();
            Off(async () => await runtime.DisposeAsync());
        }
        Bands();
        Console.WriteLine("PASS agent skills, dialog: source, choice, review of every file, one copy for agents that share a folder, replace only after a yes, and the source on the card");
    }
}