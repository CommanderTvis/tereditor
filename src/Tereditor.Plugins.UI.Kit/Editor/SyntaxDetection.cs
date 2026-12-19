using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Tereditor.Plugins.UI.Kit.Editor;

/// <summary>
/// Picks a grammar for files the bundled grammar table does not know: a table of extra extensions and names first, then
/// a look at the start of the text. Pure and allocation-light; callers run it off the UI thread.
/// </summary>
internal static partial class SyntaxDetection
{
    /// <summary>Sniffing reads at most this many bytes of the start of the text.</summary>
    internal const int SniffBytes = 8192;

    private const string Json = "source.json", JsonComments = "source.json.comments", Yaml = "source.yaml", Markdown = "text.html.markdown",
        Xml = "text.xml", Html = "text.html.basic", Ini = "source.ini", Shell = "source.shell", Toml = "source.toml";

    private static readonly Dictionary<string, string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        [".canvas"] = Json,
        [".geojson"] = Json,
        [".topojson"] = Json,
        [".webmanifest"] = Json,
        [".ipynb"] = Json,
        [".har"] = Json,
        [".mcmeta"] = Json,
        [".jsonld"] = Json,
        [".gltf"] = Json,
        [".babelrc"] = Json,
        [".jsonc"] = JsonComments,
        [".json5"] = JsonComments,
        [".code-workspace"] = JsonComments,
        [".code-snippets"] = JsonComments,
        [".base"] = Yaml,
        [".yml"] = Yaml,
        [".yaml"] = Yaml,
        [".mdx"] = Markdown,
        [".markdown"] = Markdown,
        [".env"] = Shell,
        [".mk"] = "source.makefile",
        [".mak"] = "source.makefile",
        [".ini"] = Ini,
        [".cfg"] = Ini,
        [".editorconfig"] = Ini,
        [".toml"] = Toml,
    };

    private static readonly Dictionary<string, string> Names = new(StringComparer.OrdinalIgnoreCase)
    {
        [".editorconfig"] = Ini,
        [".prettierrc"] = Yaml,
        [".stylelintrc"] = Yaml,
        [".eslintrc"] = Yaml,
        [".babelrc"] = Json,
        [".clang-format"] = Yaml,
        [".clang-tidy"] = Yaml,
        [".yarnrc.yml"] = Yaml,
        [".nvmrc"] = Shell,
        ["Containerfile"] = "source.dockerfile",
        ["makefile"] = "source.makefile",
        ["Cargo.lock"] = Toml,
        ["poetry.lock"] = Toml,
        ["uv.lock"] = Toml,
        ["Pipfile"] = Toml,
        ["Pipfile.lock"] = Json,
        ["composer.lock"] = Json,
        ["bun.lock"] = JsonComments,
        ["flake.lock"] = Json,
        ["deno.lock"] = Json,
        ["pnpm-lock.yaml"] = Yaml,
        ["Podfile.lock"] = Yaml,
    };

    /// <summary>The languages the picker offers besides custom grammars, in the order it lists them.</summary>
    internal static readonly (string Name, string Scope)[] Languages =
    [
        ("Markdown", Markdown), ("JSON", Json), ("JSON with Comments", JsonComments), ("YAML", Yaml), ("TOML", Toml), ("INI", Ini),
        ("XML", Xml), ("HTML", Html), ("CSS", "source.css"), ("JavaScript", "source.js"), ("TypeScript", "source.ts"),
        ("C#", "source.cs"), ("C", "source.c"), ("C++", "source.cpp"), ("Java", "source.java"), ("Kotlin", "source.kotlin"),
        ("Swift", "source.swift"), ("Go", "source.go"), ("Rust", "source.rust"), ("Python", "source.python"), ("Ruby", "source.ruby"),
        ("PHP", "source.php"), ("Lua", "source.lua"), ("Shell", Shell), ("PowerShell", "source.powershell"), ("SQL", "source.sql"),
        ("Dockerfile", "source.dockerfile"), ("Makefile", "source.makefile"), ("Diff", "source.diff"),
    ];

    /// <summary>The name the picker shows for a scope; null is plain text, and a scope nobody knows shows as itself.</summary>
    internal static string DisplayName(string? scope, CustomGrammar[] custom) =>
        scope is null or TextMateHighlighter.PlainText ? "Plain text"
        : custom.LastOrDefault(definition => definition.Scope == scope)?.Name
            ?? Languages.FirstOrDefault(language => language.Scope == scope).Name ?? TextMateHighlighter.LanguageName(scope) ?? scope;

    /// <summary>The scope for a file name from the extra table, or null.</summary>
    internal static string? ByName(string path)
    {
        var name = Path.GetFileName(path);
        if (Names.TryGetValue(name, out var scope)) return scope;
        if (name.StartsWith(".env.", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".env", StringComparison.OrdinalIgnoreCase)) return Shell;
        var extension = Path.GetExtension(name);
        if (extension.Length > 0 && Extensions.TryGetValue(extension, out scope)) return scope;
        // Dotfiles such as ".canvas" have an empty extension in some path APIs; the whole name is the key then.
        return name.StartsWith('.') && Extensions.TryGetValue(name, out scope) ? scope : null;
    }

    /// <summary>The scope the start of <paramref name="text"/> suggests, or null when nothing is clear.</summary>
    internal static string? Sniff(string text)
    {
        if (text.Length == 0) return null;
        var head = Head(text, out var whole);
        head = head.TrimStart('\uFEFF');
        var trimmed = head.TrimStart();
        if (trimmed.Length == 0) return null;
        if (trimmed.StartsWith("#!", StringComparison.Ordinal)) return Shebang(trimmed);
        if (trimmed[0] is '{' or '[')
        {
            if (JsonKind(head, whole) is { } json) return json;
            if (trimmed[0] == '[' && IniSection().IsMatch(trimmed) && KeyValue().IsMatch(trimmed)) return Ini;
            return null;
        }
        if (trimmed[0] == '<') return Markup(trimmed);
        if (trimmed.StartsWith("---", StringComparison.Ordinal) || trimmed.StartsWith("%YAML", StringComparison.Ordinal)) return FrontMatter(trimmed);
        if (IsMarkdown(trimmed)) return Markdown;
        return IsYaml(trimmed) ? Yaml : null;
    }

    private static string Head(string text, out bool whole)
    {
        // 8 KiB of UTF-8 at most; a character cut by the limit is dropped.
        var bytes = Encoding.UTF8.GetBytes(text[..Math.Min(text.Length, SniffBytes)]);
        if (bytes.Length <= SniffBytes) { whole = text.Length <= SniffBytes; return text[..Math.Min(text.Length, SniffBytes)]; }
        whole = false;
        return Encoding.UTF8.GetString(bytes, 0, SniffBytes).TrimEnd('\uFFFD');
    }

    private static string? Shebang(string text)
    {
        var end = text.IndexOfAny(['\r', '\n']);
        var words = (end < 0 ? text : text[..end])[2..].Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return null;
        var program = Path.GetFileName(words[0]);
        if (program == "env") program = words.Skip(1).Select(Path.GetFileName).FirstOrDefault(word => word is not null && !word.StartsWith('-') && !word.Contains('=')) ?? "";
        program = Regex.Replace(program, @"[\d.]+$", "");
        return Interpreters.GetValueOrDefault(program);
    }

    private static readonly Dictionary<string, string> Interpreters = new()
    {
        ["sh"] = Shell,
        ["bash"] = Shell,
        ["zsh"] = Shell,
        ["dash"] = Shell,
        ["ksh"] = Shell,
        ["ash"] = Shell,
        ["fish"] = "source.fish",
        ["python"] = "source.python",
        ["pypy"] = "source.python",
        ["node"] = "source.js",
        ["nodejs"] = "source.js",
        ["deno"] = "source.js",
        ["bun"] = "source.js",
        ["ruby"] = "source.ruby",
        ["perl"] = "source.perl",
        ["php"] = "source.php",
        ["lua"] = "source.lua",
        ["pwsh"] = "source.powershell",
        ["powershell"] = "source.powershell",
        ["Rscript"] = "source.r",
    };

    /// <summary>Every grammar scope detection can return, for checking that each one loads.</summary>
    internal static IEnumerable<string> Scopes =>
        Extensions.Values.Concat(Names.Values).Concat(Interpreters.Values).Concat(Languages.Select(language => language.Scope)).Distinct();

    // Strict JSON first; comments and trailing commas make it JSON with comments. A head cut short is valid when its prefix is.
    private static string? JsonKind(string head, bool whole)
    {
        var bytes = Encoding.UTF8.GetBytes(head);
        if (Parses(bytes, whole, JsonCommentHandling.Disallow)) return Json;
        return Parses(bytes, whole, JsonCommentHandling.Skip, trailing: true) ? JsonComments : null;
    }

    private static bool Parses(byte[] bytes, bool whole, JsonCommentHandling comments, bool trailing = false)
    {
        try
        {
            var reader = new Utf8JsonReader(bytes, isFinalBlock: whole, new JsonReaderState(new JsonReaderOptions { CommentHandling = comments, AllowTrailingCommas = trailing }));
            while (reader.Read()) { }
            return true;
        }
        catch (JsonException) { return false; }
    }

    private static string? Markup(string text)
    {
        if (text.StartsWith("<?xml", StringComparison.OrdinalIgnoreCase)) return Xml;
        if (text.StartsWith("<!doctype html", StringComparison.OrdinalIgnoreCase) || text.StartsWith("<html", StringComparison.OrdinalIgnoreCase)) return Html;
        if (text.StartsWith("<!--", StringComparison.Ordinal) || (text.Length > 1 && char.IsLetter(text[1]))) return OpenTag().IsMatch(text) ? (HtmlTags().IsMatch(text) ? Html : Xml) : null;
        return null;
    }

    // "---" opens YAML, but also Markdown front matter: a heading after the closing "---" means Markdown.
    private static string? FrontMatter(string text)
    {
        var lines = text.Split('\n');
        if (lines[0].TrimEnd() != "---" && !lines[0].StartsWith("%YAML", StringComparison.Ordinal)) return null;
        for (var index = 1; index < lines.Length; index++)
        {
            if (lines[index].TrimEnd() is not ("---" or "...")) continue;
            var after = string.Join('\n', lines.Skip(index + 1));
            return after.TrimStart().Length > 0 && IsMarkdown(after.TrimStart()) ? Markdown : Yaml;
        }
        return Yaml;
    }

    private static bool IsMarkdown(string text)
    {
        var lines = text.Split('\n').Take(20).Select(line => line.TrimEnd('\r')).Where(line => line.Trim().Length > 0).ToArray();
        if (lines.Length == 0 || !Heading().IsMatch(lines[0])) return false;
        // A "# comment" first line starts many scripts and config files: code-looking lines after it rule Markdown out.
        return !lines.Skip(1).Any(line => CodeLine().IsMatch(line));
    }

    private static bool IsYaml(string text)
    {
        var lines = text.Split('\n').Take(20).Select(line => line.TrimEnd('\r')).Where(line => line.Trim().Length > 0 && !line.TrimStart().StartsWith('#')).ToArray();
        var keys = lines.Count(line => YamlKey().IsMatch(line));
        return keys >= 2 && lines.All(line => YamlKey().IsMatch(line) || YamlItem().IsMatch(line) || char.IsWhiteSpace(line[0]));
    }

    [GeneratedRegex(@"^#{1,6}\s+\S")] private static partial Regex Heading();
    [GeneratedRegex(@"(^\w+=)|([;{}]\s*$)|(^\s*(import|using|def|class|function|echo|export)\b)|(^\s*""[^""]+""\s*:)|(^\s+\w+ ""[^""]*""$)|(^[*/][^\s]*\s+@)|(^\d+\.\d+\.\d+\.\d+\s)")] private static partial Regex CodeLine();
    [GeneratedRegex(@"^[A-Za-z_][\w.\- ]*:(\s|$)")] private static partial Regex YamlKey();
    [GeneratedRegex(@"^-\s+\S")] private static partial Regex YamlItem();
    [GeneratedRegex(@"^\[[^\]\r\n]+\]\s*$", RegexOptions.Multiline)] private static partial Regex IniSection();
    [GeneratedRegex(@"^\s*[\w.\-]+\s*[=:]\s*\S", RegexOptions.Multiline)] private static partial Regex KeyValue();
    [GeneratedRegex(@"^<!?[A-Za-z][\w:.\-]*(\s|/?>)")] private static partial Regex OpenTag();
    [GeneratedRegex(@"<(div|span|p|a|body|head|script|style|ul|li|table|img|br|h[1-6])[\s>/]", RegexOptions.IgnoreCase)] private static partial Regex HtmlTags();
}