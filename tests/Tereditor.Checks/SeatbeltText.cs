using System.Text;

namespace Tereditor.Checks;

/// <summary>
/// Reads a macOS sandbox profile's file rules and answers what they decide, so that a check on any system finds a rule that takes
/// away what another one gave. Apple does not document which rule wins. In every account the last one that matches does, but a rule that
/// names one operation (<c>file-read-data</c>) was seen to beat all rules for its group (<c>file-read*</c>), whatever the order. A profile must
/// mean the same in both readings, so <see cref="Allows"/> refuses to answer when they differ. Imported profiles are not read.
/// </summary>
internal sealed class SeatbeltText
{
    private sealed record Rule(bool Allow, string[] Operations, object[] Filters);

    private readonly List<Rule> rules = [];

    public SeatbeltText(string text)
    {
        var at = 0;
        while (Next(text, ref at) is { } form)
            if (form is object[] { Length: > 1 } list && list[0] is "allow" or "deny")
            {
                var parts = (object[])form;
                rules.Add(new(parts[0] is "allow", [.. parts.Skip(1).OfType<string>()], [.. parts.Skip(1).OfType<object[]>()]));
            }
    }

    /// <summary>Whether the profile lets the process do <paramref name="operation"/> (one, such as <c>file-read-data</c>) to <paramref name="path"/>.</summary>
    public bool Allows(string operation, string path)
    {
        var group = operation.StartsWith("file-read-", StringComparison.Ordinal) ? "file-read*" : operation.StartsWith("file-write-", StringComparison.Ordinal) ? "file-write*" : operation;
        bool? Last(params string[] names) => rules.LastOrDefault(rule => rule.Operations.Any(name => name == "default" || names.Contains(name)) && (rule.Filters.Length == 0 || rule.Filters.Any(filter => Matches(filter, path))))?.Allow;
        var last = Last(operation, group) ?? false;
        bool? named = rules.LastOrDefault(rule => rule.Operations.Contains(operation) && (rule.Filters.Length == 0 || rule.Filters.Any(filter => Matches(filter, path))))?.Allow;
        if ((named ?? last) != last) throw new InvalidOperationException($"The profile's answer to {operation} of {path} depends on which of its rules wins: the last one or the one that names the operation.");
        return last;
    }

    private static bool Matches(object filter, string path) => filter is object[] { Length: > 1 } parts && parts[0] switch
    {
        "subpath" => path == Text(parts[1]) || path.StartsWith(Text(parts[1]).TrimEnd('/') + "/", StringComparison.Ordinal),
        "literal" => path == Text(parts[1]),
        "require-all" => parts.Skip(1).All(part => Matches(part, path)),
        "require-any" => parts.Skip(1).Any(part => Matches(part, path)),
        "require-not" => !Matches(parts[1], path),
        var other => throw new InvalidOperationException($"This check does not know the filter {other} in a file rule."),
    };

    private static string Text(object quoted) => ((StringBuilder)quoted).ToString();

    // A list is an array, a word a string and a quoted string a StringBuilder. Null at the end of the text.
    private static object? Next(string text, ref int at)
    {
        while (at < text.Length && char.IsWhiteSpace(text[at])) at++;
        if (at == text.Length) return null;
        if (text[at] == '(')
        {
            at++;
            var list = new List<object>();
            while (true)
            {
                while (at < text.Length && char.IsWhiteSpace(text[at])) at++;
                if (at == text.Length) throw new InvalidOperationException("The profile does not close a bracket.");
                if (text[at] == ')') { at++; return list.ToArray(); }
                list.Add(Next(text, ref at)!);
            }
        }
        if (text[at] == ')') throw new InvalidOperationException("The profile closes a bracket it did not open.");
        if (text[at] == '"')
        {
            var value = new StringBuilder();
            for (at++; at < text.Length && text[at] != '"'; at++) value.Append(text[at] == '\\' ? text[++at] : text[at]);
            if (at++ >= text.Length) throw new InvalidOperationException("The profile does not close a string.");
            return value;
        }
        var start = at;
        while (at < text.Length && !char.IsWhiteSpace(text[at]) && text[at] is not ('(' or ')' or '"')) at++;
        return text[start..at];
    }
}