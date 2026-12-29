using System.Collections;
using System.Diagnostics;
using System.Text;

using TextMateSharp.Grammars;
using TextMateSharp.Internal.Grammars.Parser;
using TextMateSharp.Internal.Grammars.Reader;
using TextMateSharp.Internal.Types;
using TextMateSharp.Registry;
using TextMateSharp.Themes;

namespace Tereditor.Plugins.UI.Kit.Editor;

/// <summary>How a displayed diff row contributes to the old and new source streams. The prefix counts UTF-16 units and is not source.</summary>
public sealed record SyntaxLine(int PrefixLength, bool Old, bool New, bool Reset = false);

internal sealed class TextMateHighlighter
{
    internal static readonly string[] Roles = ["foreground", "comment", "commentDoc", "keyword", "string", "number", "regexp",
        "annotation", "tag", "attributeName", "attributeValue", "property", "function", "type", "variable", "constant", "operator", "punctuation",
        "markupHeading", "markupBold", "markupItalic", BoldItalic, "link", "deleted"];
    /// <summary>Bold inside italic or the reverse: no theme key, it takes the bold color and both roles' font styles.</summary>
    internal const string BoldItalic = "markupBoldItalic";
    /// <summary>The theme key whose color a role takes.</summary>
    internal static string ThemeKey(int role) => Roles[role] == BoldItalic ? "markupBold" : Roles[role];
    /// <summary>The language choice that forces plain text, because an empty choice means "detect".</summary>
    internal const string PlainText = "plain";
    internal const int MaximumCharacters = 1_048_576;
    /// <summary>Longer lines are not tokenized: a minified line costs seconds, and its colors are no use.</summary>
    internal const int MaximumLineCharacters = 10_000;
    /// <summary>Texts up to this size are hidden until their first colors arrive; larger ones show at once and color in the background.</summary>
    internal const int HiddenUntilColoredCharacters = 100_000;
    private static readonly Lazy<Options> Catalog = new(() => new());
    private CustomGrammar[] custom = CustomHighlighting.Current;
    // Grammars load once and are shared by every editor: a registry costs far more than a pass over a small diff.
    // TextMateSharp grammars are not thread-safe, so passes take the lock.
    private static readonly object SharedLock = new();
    private static CustomGrammar[]? sharedCustom;
    private static Registry? sharedRegistry;
    private static readonly Dictionary<string, IGrammar?> SharedGrammars = [];
    private string? scope, used;
    private IGrammar? grammar;
    private List<CachedLine> cache = [];
    /// <summary>Lines the last <see cref="Highlight"/> call tokenized rather than reused from the per-line cache.</summary>
    internal int TokenizedLines { get; private set; }
    /// <summary>The scope the last <see cref="Highlight"/> call used, or null for plain text.</summary>
    internal string? Detected { get; private set; }
    /// <summary>False when the last <see cref="Highlight"/> call stopped at its time budget; the next call carries on from the lines it cached.</summary>
    internal bool Complete { get; private set; } = true;
    private sealed record CachedLine(string Text, IStateStack? Before, IStateStack? After, byte[] Styles);

    private static readonly Lazy<Dictionary<string, string>> LanguageNames = new(() =>
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["source.kotlin"] = "Kotlin",
            ["source.scala"] = "Scala",
            ["source.toml"] = "TOML",
            ["source.fish"] = "Fish",
            ["source.gitattributes"] = "Git Attributes",
            ["source.ignore"] = "Ignore File",
            ["source.ini"] = "INI",
            ["source.shell"] = "Shell",
        };
        foreach (var language in Catalog.Value.Bundled.GetAvailableLanguages())
            if (Catalog.Value.Bundled.GetScopeByLanguageId(language.Id) is { } scope && !names.ContainsKey(scope))
                names[scope] = language.Aliases?.FirstOrDefault() ?? language.Id;
        return names;
    });

    /// <summary>A readable name for a bundled or pinned grammar scope, or null when the scope is not one of them.</summary>
    internal static string? LanguageName(string scope) => LanguageNames.Value.GetValueOrDefault(scope);

    internal static string? Detect(string path) => Detect(path, CustomHighlighting.Current);

    private static string? Detect(string path, CustomGrammar[] custom)
    {
        var name = Path.GetFileName(path);
        if (CustomHighlighting.Detect(path, custom) is { } customScope) return customScope;
        var extension = Path.GetExtension(name).ToLowerInvariant();
        if (extension is ".kt" or ".kts" or ".kotlin_builtins") return "source.kotlin";
        if (extension is ".scala" or ".sc" or ".sbt") return "source.scala";
        if (name is ".gitignore" or ".gitignore_global" or ".dockerignore" or ".containerignore" or ".ignore" or ".npmignore" or ".prettierignore" or ".eslintignore" or ".stylelintignore" or ".vscodeignore" or ".helmignore" or ".vercelignore" or ".gcloudignore" or ".rgignore" or ".fdignore") return "source.ignore";
        if (name == ".gitattributes") return "source.gitattributes";
        if (name is ".gitconfig" or ".gitmodules" or "gitconfig") return "source.ini";
        if (name is ".bashrc" or ".bash_aliases" or ".bash_profile" or ".bash_login" or ".bash_logout" or ".profile" or ".zshrc" or ".zshenv" or ".zprofile" or ".zlogin" or ".zlogout" or ".envrc" or ".cshrc" or ".tcshrc" or ".yashrc" or ".yash_profile" or ".xprofile" or ".xsession" or ".xsessionrc") return "source.shell";
        if (extension == ".toml") return "source.toml";
        if (extension == ".fish") return "source.fish";
        if (extension == ".slnx") return "text.xml";
        if (name.Equals("Dockerfile", StringComparison.OrdinalIgnoreCase) || name.StartsWith("Dockerfile.", StringComparison.OrdinalIgnoreCase)) return "source.dockerfile";
        if (name is "Makefile" or "GNUmakefile") return "source.makefile";
        // By language, not GetScopeByExtension: that returns the first grammar of a package, so C++ would read as C and TSX as TypeScript.
        var language = Catalog.Value.Bundled.GetLanguageByExtension(extension);
        return (language is null ? null : Catalog.Value.Bundled.GetScopeByLanguageId(language.Id)) ?? SyntaxDetection.ByName(path);
    }

    /// <summary>
    /// The grammar for a Markdown code fence's language name, such as "csharp" or "shellscript"; <see cref="PlainText"/>
    /// for a text fence, and null for a name no grammar answers to.
    /// </summary>
    internal static string? FenceScope(string language)
    {
        language = language.ToLowerInvariant();
        if (language is "text" or "txt" or "plaintext" or PlainText) return PlainText;
        if (language is "kotlin" or "scala" or "toml" or "fish") return "source." + language;
        if (language is "shellscript" or "shell" or "sh" or "bash" or "zsh") return "source.shell";
        var bundled = Catalog.Value.Bundled;
        var named = bundled.GetAvailableLanguages().FirstOrDefault(candidate => candidate.Id == language ||
            candidate.Aliases?.Contains(language, StringComparer.OrdinalIgnoreCase) == true);
        return (named is null ? null : bundled.GetScopeByLanguageId(named.Id)) ?? Detect("fence." + language);
    }

    /// <summary>
    /// The grammar for a file: the user's choice first, then custom grammars, then names and extensions, then the start of the text.
    /// <paramref name="text"/> is null where the text is not the file's own (diff rows), which skips sniffing.
    /// </summary>
    internal static string? Detect(string path, string? text, string? forced, CustomGrammar[]? custom = null)
    {
        if (forced == PlainText) return null;
        if (!string.IsNullOrEmpty(forced)) return forced;
        return Detect(path, custom ?? CustomHighlighting.Current) ?? (text is null ? null : SyntaxDetection.Sniff(text));
    }

    internal byte[] Highlight(string text, string path, IReadOnlyList<SyntaxLine>? rows, CancellationToken token, string? forced = null, bool sniff = false, TimeSpan? budget = null)
    {
        token.ThrowIfCancellationRequested();
        lock (SharedLock) return HighlightShared(text, path, rows, token, forced, sniff, budget);
    }

    private IGrammar? LoadOrNull(string detected)
    {
        try { return SharedGrammar(detected); }
        catch (Exception error) when (error is not OperationCanceledException) { return null; }
    }

    private string? stickyPath, stickyScope;

    // A sniffed scope sticks until the path changes, so typing never flips the grammar; plain text is sniffed again each pass.
    private string? Resolve(string path, string text, string? forced, bool sniff, CustomGrammar[] custom)
    {
        if (forced is not null && forced.Length > 0) return Detect(path, null, forced, custom);
        var named = Detect(path, custom);
        if (named is not null || !sniff) { stickyPath = null; stickyScope = null; return named; }
        if (stickyPath != path || stickyScope is null) { stickyPath = path; stickyScope = SyntaxDetection.Sniff(text); }
        return stickyScope;
    }

    private IGrammar? SharedGrammar(string detected)
    {
        if (!ReferenceEquals(sharedCustom, custom)) { sharedCustom = custom; sharedRegistry = null; SharedGrammars.Clear(); }
        if (SharedGrammars.TryGetValue(detected, out var known)) return known;
        sharedRegistry ??= new(new Options(custom));
        return SharedGrammars[detected] = sharedRegistry.LoadGrammar(detected);
    }

    private byte[] HighlightShared(string text, string path, IReadOnlyList<SyntaxLine>? rows, CancellationToken token, string? forced, bool sniff, TimeSpan? budget)
    {
        var current = CustomHighlighting.Current;
        if (!ReferenceEquals(custom, current))
        {
            custom = current;
            scope = null;
            grammar = null;
            cache = [];
        }
        var requested = Resolve(path, text, forced, sniff && rows is null, custom);
        if (requested != scope)
        {
            var detected = requested;
            grammar = detected is null ? null : LoadOrNull(detected);
            // A remembered choice whose grammar is gone (a removed custom grammar) falls back to detection.
            if (grammar is null && detected is not null && forced is not null)
            {
                detected = Resolve(path, text, null, sniff && rows is null, custom);
                grammar = detected is null ? null : LoadOrNull(detected);
            }
            // The requested scope is remembered, not the fallback, so the next pass sees nothing changed and keeps the line cache.
            scope = requested; used = detected;
            cache = [];
        }
        Detected = used;
        TokenizedLines = 0;
        Complete = true;
        var clock = Stopwatch.StartNew();
        var styles = new byte[Encoding.UTF8.GetByteCount(text)];
        if (grammar is null || text.Length > MaximumCharacters) return styles;
        var lines = SplitLines(text);
        var nextCache = new List<CachedLine>(lines.Count);
        var shift = lines.Count - cache.Count;
        IStateStack? oldState = null, newState = null;
        var offset = 0;
        for (var index = 0; index < lines.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            // Stopping keeps the lines done so far in the cache, so the next call resumes after them.
            if (budget is { } limit && rows is null && clock.Elapsed > limit && TokenizedLines > 0) { Complete = false; break; }
            var (line, ending) = lines[index];
            var row = rows is not null && index < rows.Count ? rows[index] : new SyntaxLine(0, false, true);
            // The text between two hunks is unknown, so colors right after a boundary can be approximate.
            if (row.Reset) { oldState = null; newState = null; }
            var prefix = Math.Min(row.PrefixLength, line.Length);
            var source = line[prefix..];
            CachedLine? highlighted = null;
            if (row.Old) { highlighted = Tokenize(source, oldState); oldState = highlighted.After; }
            if (row.New)
            {
                highlighted = rows is null ? Cached(index, source, newState) ?? Cached(index - shift, source, newState) : null;
                highlighted ??= Tokenize(source, newState);
                newState = highlighted.After;
            }
            if (highlighted is not null)
                highlighted.Styles.CopyTo(styles, offset + Encoding.UTF8.GetByteCount(line.AsSpan(0, prefix)));
            if (rows is null) nextCache.Add(highlighted!);
            offset += Encoding.UTF8.GetByteCount(line) + ending.Length;
        }
        if (rows is null) cache = nextCache;
        return styles;
    }

    // Lines after an inserted or deleted line sit at index - shift in the previous cache; reuse stops mattering once the state converges.
    private CachedLine? Cached(int index, string source, IStateStack? state) =>
        index >= 0 && index < cache.Count && cache[index].Text == source && Equals(cache[index].Before, state) ? cache[index] : null;

    private CachedLine Tokenize(string line, IStateStack? state)
    {
        TokenizedLines++;
        var styles = new byte[Encoding.UTF8.GetByteCount(line)];
        if (line.Length > MaximumLineCharacters) return new(line, state, state, styles);
        // No time limit: a line stopped early returns the mid-line rule stack (e.g. still inside a string), which then mis-scopes every later line and
        // makes cached styles depend on machine load. The line cap above bounds the work, and a pass budget stops between lines.
        var result = grammar!.TokenizeLine(line, state!, TimeSpan.MaxValue);
        foreach (var token in result.Tokens)
        {
            var start = Math.Clamp(token.StartIndex, 0, line.Length);
            var end = Math.Clamp(token.EndIndex, start, line.Length);
            var first = Encoding.UTF8.GetByteCount(line.AsSpan(0, start));
            var count = Encoding.UTF8.GetByteCount(line.AsSpan(start, end - start));
            Array.Fill(styles, Role(token.Scopes), first, count);
        }
        return new(line, state, result.RuleStack, styles);
    }

    private static byte Role(IReadOnlyList<string> scopes)
    {
        for (var index = scopes.Count - 1; index >= 0; index--)
        {
            var scope = scopes[index];
            var role = scope switch
            {
                _ when scope.StartsWith("markup.inserted", StringComparison.Ordinal) => "string",
                _ when scope.StartsWith("markup.deleted", StringComparison.Ordinal) || scope.StartsWith("markup.strikethrough", StringComparison.Ordinal) => "deleted",
                _ when scope.StartsWith("markup.changed", StringComparison.Ordinal) || scope.StartsWith("meta.diff.header", StringComparison.Ordinal) => "keyword",
                _ when scope.StartsWith("markup.heading", StringComparison.Ordinal) => "markupHeading",
                _ when scope.StartsWith("markup.bold", StringComparison.Ordinal) => Within(scopes, index, "markup.italic") ? BoldItalic : "markupBold",
                _ when scope.StartsWith("markup.italic", StringComparison.Ordinal) => Within(scopes, index, "markup.bold") ? BoldItalic : "markupItalic",
                _ when scope.StartsWith("markup.inline.raw", StringComparison.Ordinal) => "string",
                // Only the address itself: a link's title and brackets keep their own colors.
                _ when scope.StartsWith("markup.underline.link", StringComparison.Ordinal) => "link",
                _ when scope.StartsWith("comment.block.documentation", StringComparison.Ordinal) => "commentDoc",
                _ when scope.StartsWith("comment", StringComparison.Ordinal) => "comment",
                _ when scope.StartsWith("string.regexp", StringComparison.Ordinal) => "regexp",
                _ when scope.StartsWith("string", StringComparison.Ordinal) => "string",
                _ when scope.StartsWith("constant.numeric", StringComparison.Ordinal) => "number",
                _ when scope.StartsWith("keyword.operator", StringComparison.Ordinal) => "operator",
                _ when scope.StartsWith("keyword", StringComparison.Ordinal) || scope.StartsWith("storage", StringComparison.Ordinal) => "keyword",
                _ when scope.StartsWith("entity.name.function", StringComparison.Ordinal) || scope.StartsWith("support.function", StringComparison.Ordinal) => "function",
                // Before the types: support.type would take support.type.property-name.
                _ when scope.StartsWith("variable.other.property", StringComparison.Ordinal) || scope.StartsWith("support.type.property-name", StringComparison.Ordinal) => "property",
                _ when scope.StartsWith("entity.name.type", StringComparison.Ordinal) || scope.StartsWith("support.type", StringComparison.Ordinal) || scope.StartsWith("entity.name.class", StringComparison.Ordinal) => "type",
                _ when scope.StartsWith("entity.name.tag", StringComparison.Ordinal) => "tag",
                _ when scope.StartsWith("entity.other.attribute-name", StringComparison.Ordinal) => "attributeName",
                _ when scope.Contains("annotation", StringComparison.Ordinal) || scope.Contains("decorator", StringComparison.Ordinal) => "annotation",
                _ when scope.StartsWith("variable", StringComparison.Ordinal) => "variable",
                _ when scope.StartsWith("constant", StringComparison.Ordinal) => "constant",
                _ when scope.StartsWith("punctuation", StringComparison.Ordinal) => "punctuation",
                _ => null
            };
            if (role is not null) return (byte)Array.IndexOf(Roles, role);
        }
        return 0;
    }

    private static bool Within(IReadOnlyList<string> scopes, int before, string prefix)
    {
        for (var index = 0; index < before; index++)
            if (scopes[index].StartsWith(prefix, StringComparison.Ordinal)) return true;
        return false;
    }

    private static List<(string Text, string Ending)> SplitLines(string text)
    {
        var lines = new List<(string, string)>();
        var start = 0;
        for (var index = 0; index < text.Length; index++)
        {
            if (text[index] is not ('\r' or '\n')) continue;
            var length = text[index] == '\r' && index + 1 < text.Length && text[index + 1] == '\n' ? 2 : 1;
            lines.Add((text[start..index], text.Substring(index, length)));
            index += length - 1;
            start = index + 1;
        }
        lines.Add((text[start..], ""));
        return lines;
    }

    // TextMateSharp loses the enclosing repository when a rule has one of its own, which the Swift grammar does: this gives every rule a unique
    // name in one flat repository.
    private static void FlattenRepositories(Raw grammar)
    {
        var flattened = new Raw();
        var sequence = 0;
        void Visit(object? value, Dictionary<string, string> inherited)
        {
            if (value is Raw rule)
            {
                var scope = inherited;
                Raw? repository = null;
                if (rule.TryGetValue("repository", out var local) && local is Raw definitions)
                {
                    repository = definitions;
                    scope = new(inherited);
                    foreach (var pair in definitions)
                    {
                        var name = "tereditor-rule-" + sequence++;
                        scope[pair.Key] = name;
                        flattened[name] = pair.Value;
                    }
                    rule.Remove("repository");
                }
                if (rule.TryGetValue("include", out var include) && include is string reference && reference.StartsWith('#') &&
                    scope.TryGetValue(reference[1..], out var resolved)) rule["include"] = "#" + resolved;
                foreach (var child in rule.Values) Visit(child, scope);
                if (repository is not null) foreach (var child in repository.Values) Visit(child, scope);
            }
            else if (value is IList list) foreach (var child in list) Visit(child, inherited);
        }
        Visit(grammar, []);
        grammar["repository"] = flattened;
    }

    // The bundled Markdown grammar has no rule for ~~struck~~ text. Two tildes only, so a lone ~ (as in ~/path) never starts one.
    private static void AddStrikethrough(Raw grammar)
    {
        var inline = (IList)((Raw)((Raw)grammar["repository"])["inline"])["patterns"];
        var tildes = new Raw { ["name"] = "punctuation.definition.strikethrough.markdown" };
        var rule = new Raw
        {
            ["name"] = "markup.strikethrough.markdown",
            ["match"] = @"(?<!~)(~~)(?![\s~])(?:[^~]|~(?!~))+?(?<![\s~])(~~)(?!~)",
            ["captures"] = new Raw { ["1"] = tildes, ["2"] = tildes },
        };
        inline.Add(rule);
    }

    internal sealed class Options(CustomGrammar[]? custom = null) : IRegistryOptions
    {
        internal readonly RegistryOptions Bundled = new(ThemeName.DarkPlus);
        public IRawGrammar GetGrammar(string scopeName)
        {
            if (custom?.LastOrDefault(definition => definition.Scope == scopeName) is { } definition)
            {
                using var customStream = new MemoryStream(Encoding.UTF8.GetBytes(definition.Grammar));
                using var source = new StreamReader(customStream);
                return GrammarReader.ReadGrammarSync(source);
            }
            var file = scopeName switch { "source.kotlin" => "kotlin", "source.scala" => "scala", "source.toml" => "toml", "source.fish" => "fish", "source.gitattributes" => "gitattributes", _ => null };
            if (file is null)
            {
                var bundled = Bundled.GetGrammar(scopeName);
                if (scopeName == "source.swift" && bundled is Raw raw) FlattenRepositories(raw);
                if (scopeName == "text.html.markdown" && bundled is Raw markdown) AddStrikethrough(markdown);
                return bundled;
            }
            using var stream = typeof(TextMateHighlighter).Assembly.GetManifestResourceStream($"Tereditor.Plugins.UI.Kit.Editor.Grammars.{file}.json")!;
            using var reader = new StreamReader(stream);
            return GrammarReader.ReadGrammarSync(reader);
        }
        public ICollection<string> GetInjections(string scopeName) => Bundled.GetInjections(scopeName);
        public IRawTheme GetTheme(string scopeName) => Bundled.GetTheme(scopeName);
        public IRawTheme GetDefaultTheme() => Bundled.GetDefaultTheme();
    }
}