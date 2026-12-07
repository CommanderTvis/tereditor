using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Tereditor.A2ui;

/// <summary>
/// The A2UI regex dialect: a portable subset of ECMAScript patterns in Unicode mode, parsed here, checked against the
/// protocol's four static safety rules, and matched with a .NET pattern emitted from the parsed tree (never from the
/// source text) under a match timeout.
/// </summary>
public static class A2uiRegex
{
    /// <summary>The longest pattern accepted, in code points.</summary>
    public const int MaxPatternLength = 256;

    /// <summary>The longest value matched, in code points; a longer one does not match.</summary>
    public const int MaxValueLength = 4096;

    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(200);
    private static readonly Dictionary<string, Regex> Cache = [];
    private static readonly Lock CacheGate = new();

    /// <summary>Whether the pattern matches anywhere in the value. Throws an expression error for a refused pattern.</summary>
    public static bool Test(string pattern, string value)
    {
        var regex = Compile(pattern);
        if (CodePoints(value) > MaxValueLength) return false;
        try { return regex.IsMatch(value); }
        catch (RegexMatchTimeoutException) { throw A2uiException.Expression("TIMEOUT: The pattern took too long to match."); }
    }

    /// <summary>Parses, checks and compiles a pattern (cached).</summary>
    public static Regex Compile(string pattern)
    {
        lock (CacheGate) if (Cache.TryGetValue(pattern, out var cached)) return cached;
        if (CodePoints(pattern) > MaxPatternLength) throw A2uiException.Expression($"PATTERN_TOO_LONG: The pattern is longer than {MaxPatternLength} code points.");
        Node tree;
        try { tree = new Parser(pattern).ParseAll(); }
        catch (SyntaxException error) { throw A2uiException.Expression(error.Message); }
        Safety(tree);
        var emitted = new StringBuilder();
        Emit(tree, emitted);
        var regex = new Regex(emitted.ToString(), RegexOptions.CultureInvariant, Timeout);
        lock (CacheGate)
        {
            if (Cache.Count > 256) Cache.Clear();
            Cache[pattern] = regex;
        }
        return regex;
    }

    private static int CodePoints(string text)
    {
        var count = 0;
        for (var at = 0; at < text.Length; at++) { if (char.IsHighSurrogate(text[at]) && at + 1 < text.Length && char.IsLowSurrogate(text[at + 1])) at++; count++; }
        return count;
    }

    private sealed class SyntaxException(string message) : Exception(message);

    // ---- Character sets over code points ----

    private sealed class CharSet
    {
        public readonly List<(int Lo, int Hi)> Ranges = [];

        public static CharSet Of(params (int, int)[] ranges)
        {
            var set = new CharSet();
            foreach (var range in ranges) set.Add(range.Item1, range.Item2);
            return set;
        }

        public void Add(int lo, int hi)
        {
            Ranges.Add((lo, hi));
            Normalize();
        }

        public void Add(CharSet other)
        {
            Ranges.AddRange(other.Ranges);
            Normalize();
        }

        private void Normalize()
        {
            Ranges.Sort();
            for (var at = 1; at < Ranges.Count;)
            {
                if (Ranges[at].Lo <= Ranges[at - 1].Hi + 1) { Ranges[at - 1] = (Ranges[at - 1].Lo, Math.Max(Ranges[at - 1].Hi, Ranges[at].Hi)); Ranges.RemoveAt(at); }
                else at++;
            }
        }

        public CharSet Complement()
        {
            var result = new CharSet();
            var next = 0;
            foreach (var (lo, hi) in Ranges)
            {
                if (lo > next) result.Ranges.Add((next, lo - 1));
                next = hi + 1;
            }
            if (next <= 0x10FFFF) result.Ranges.Add((next, 0x10FFFF));
            return result;
        }

        public bool Overlaps(CharSet other) =>
            Ranges.Any(a => other.Ranges.Any(b => a.Lo <= b.Hi && b.Lo <= a.Hi));
    }

    private static readonly CharSet Digit = CharSet.Of(('0', '9'));
    private static readonly CharSet Word = CharSet.Of(('0', '9'), ('A', 'Z'), ('a', 'z'), ('_', '_'));
    private static readonly CharSet Space = CharSet.Of((9, 13), (0x20, 0x20), (0xA0, 0xA0), (0x1680, 0x1680), (0x2000, 0x200A), (0x2028, 0x2029), (0x202F, 0x202F), (0x205F, 0x205F), (0x3000, 0x3000), (0xFEFF, 0xFEFF));
    private static readonly CharSet Dot = CharSet.Of((0x0A, 0x0A), (0x0D, 0x0D), (0x2028, 0x2029)).Complement();

    // ---- Tree ----

    private abstract record Node;
    private sealed record Chars(CharSet Set) : Node;
    private sealed record Sequence(List<Node> Items) : Node;
    private sealed record Alternation(List<Node> Branches) : Node;
    private sealed record Group(Node Body, bool Capturing) : Node;
    private sealed record Look(Node Body, bool Negative) : Node;
    private sealed record Quantified(Node Body, int Min, int Max, bool Lazy) : Node;
    private sealed record Anchor(char Kind) : Node;

    private sealed class Parser(string pattern)
    {
        private int at;

        private SyntaxException Unsupported(string what) => new($"UNSUPPORTED_SYNTAX: {what} is not allowed in the A2UI regex dialect.");

        private SyntaxException Invalid(string what) => new($"Invalid regular expression: {what}.");

        public Node ParseAll()
        {
            var node = Disjunction();
            if (at < pattern.Length) throw Invalid($"unexpected '{pattern[at]}' at {at}");
            return node;
        }

        private Node Disjunction()
        {
            var branches = new List<Node> { Alternative() };
            while (at < pattern.Length && pattern[at] == '|') { at++; branches.Add(Alternative()); }
            return branches.Count == 1 ? branches[0] : new Alternation(branches);
        }

        private Node Alternative()
        {
            var items = new List<Node>();
            while (at < pattern.Length && pattern[at] is not ('|' or ')'))
            {
                var term = Term();
                items.Add(term);
            }
            return items.Count == 1 ? items[0] : new Sequence(items);
        }

        private Node Term()
        {
            var c = pattern[at];
            Node atom;
            switch (c)
            {
                case '^': at++; return new Anchor('^');
                case '$': at++; return new Anchor('$');
                case '(':
                    at++;
                    if (Next("?<=") || Next("?<!")) throw Unsupported("Lookbehind");
                    if (Next("?<")) throw Unsupported("A named group");
                    if (Next("?=") || Next("?!"))
                    {
                        var negative = pattern[at + 1] == '!';
                        at += 2;
                        var body = Disjunction();
                        Expect(')');
                        if (at < pattern.Length && pattern[at] is '*' or '+' or '?' or '{') throw Invalid("a lookahead cannot be quantified");
                        return new Look(body, negative);
                    }
                    if (Next("?:")) { at += 2; atom = new Group(Disjunction(), false); Expect(')'); break; }
                    if (at < pattern.Length && pattern[at] == '?') throw Unsupported("An inline flag or group modifier");
                    atom = new Group(Disjunction(), true);
                    Expect(')');
                    break;
                case '[': atom = new Chars(Class()); break;
                case '.': at++; atom = new Chars(Dot); break;
                case '\\':
                    if (at + 1 < pattern.Length && pattern[at + 1] is 'b' or 'B') { at += 2; return new Anchor(pattern[at - 1]); }
                    atom = new Chars(Escape(false));
                    break;
                case '*' or '+' or '?' or '{': throw Invalid("nothing to repeat");
                case '}' or ']': throw Invalid($"lone '{c}'");
                case ')': throw Invalid("unmatched ')'");
                default:
                    var rune = Rune.GetRuneAt(pattern, at);
                    at += rune.Utf16SequenceLength;
                    atom = new Chars(CharSet.Of((rune.Value, rune.Value)));
                    break;
            }
            return Quantifier(atom);
        }

        private Node Quantifier(Node atom)
        {
            if (at >= pattern.Length) return atom;
            int min, max;
            switch (pattern[at])
            {
                case '*': min = 0; max = -1; at++; break;
                case '+': min = 1; max = -1; at++; break;
                case '?': min = 0; max = 1; at++; break;
                case '{':
                    var start = at;
                    at++;
                    min = Integer() ?? throw Invalid("incomplete quantifier");
                    max = min;
                    if (at < pattern.Length && pattern[at] == ',')
                    {
                        at++;
                        max = Integer() ?? -1;
                    }
                    if (at >= pattern.Length || pattern[at] != '}') { at = start; throw Invalid("incomplete quantifier"); }
                    at++;
                    if (max != -1 && max < min) throw Invalid("numbers out of order in quantifier");
                    break;
                default: return atom;
            }
            var lazy = at < pattern.Length && pattern[at] == '?';
            if (lazy) at++;
            if (at < pattern.Length && pattern[at] is '*' or '+' or '?' or '{') throw Invalid("nothing to repeat");
            return new Quantified(atom, min, max, lazy);
        }

        private int? Integer()
        {
            var start = at;
            while (at < pattern.Length && char.IsAsciiDigit(pattern[at])) at++;
            if (at == start) return null;
            return int.TryParse(pattern.AsSpan(start, at - start), NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? Math.Min(value, 100_000) : 100_000;
        }

        private bool Next(string text) => string.CompareOrdinal(pattern, at, text, 0, text.Length) == 0;

        private void Expect(char c)
        {
            if (at >= pattern.Length || pattern[at] != c) throw Invalid($"expected '{c}'");
            at++;
        }

        private CharSet Class()
        {
            at++;
            var negated = at < pattern.Length && pattern[at] == '^';
            if (negated) at++;
            var set = new CharSet();
            while (true)
            {
                if (at >= pattern.Length) throw Invalid("unterminated character class");
                if (pattern[at] == ']') { at++; break; }
                var (low, lowIsClass) = ClassAtom();
                if (at + 1 < pattern.Length && pattern[at] == '-' && pattern[at + 1] != ']')
                {
                    at++;
                    var (high, highIsClass) = ClassAtom();
                    if (lowIsClass || highIsClass) throw Invalid("a class escape cannot bound a range");
                    var lo = low.Ranges[0].Lo; var hi = high.Ranges[0].Lo;
                    if (hi < lo) throw Invalid("range out of order in character class");
                    set.Add(lo, hi);
                }
                else set.Add(low);
            }
            return negated ? set.Complement() : set;
        }

        private (CharSet Set, bool IsClass) ClassAtom()
        {
            if (pattern[at] == '\\')
            {
                if (at + 1 < pattern.Length && pattern[at + 1] is 'd' or 'D' or 'w' or 'W' or 's' or 'S') return (Escape(true), true);
                if (at + 1 < pattern.Length && pattern[at + 1] == 'b') { at += 2; return (CharSet.Of((8, 8)), false); }
                if (at + 1 < pattern.Length && pattern[at + 1] == '-') { at += 2; return (CharSet.Of(('-', '-')), false); }
                return (Escape(true), false);
            }
            var rune = Rune.GetRuneAt(pattern, at);
            at += rune.Utf16SequenceLength;
            return (CharSet.Of((rune.Value, rune.Value)), false);
        }

        private CharSet Escape(bool inClass)
        {
            at++;
            if (at >= pattern.Length) throw Invalid("\\ at end of pattern");
            var c = pattern[at++];
            switch (c)
            {
                case 'd': return Digit;
                case 'D': return Digit.Complement();
                case 'w': return Word;
                case 'W': return Word.Complement();
                case 's': return Space;
                case 'S': return Space.Complement();
                case 't': return CharSet.Of((9, 9));
                case 'n': return CharSet.Of((10, 10));
                case 'v': return CharSet.Of((11, 11));
                case 'f': return CharSet.Of((12, 12));
                case 'r': return CharSet.Of((13, 13));
                case '0':
                    if (at < pattern.Length && char.IsAsciiDigit(pattern[at])) throw Unsupported("A legacy octal escape");
                    return CharSet.Of((0, 0));
                case 'x':
                    var hex = Hex(2);
                    return CharSet.Of((hex, hex));
                case 'u':
                    if (at < pattern.Length && pattern[at] == '{')
                    {
                        at++;
                        var start = at;
                        while (at < pattern.Length && Uri.IsHexDigit(pattern[at])) at++;
                        if (at == start || at >= pattern.Length || pattern[at] != '}' || at - start > 6) throw Invalid("invalid \\u{...} escape");
                        var value = int.Parse(pattern.AsSpan(start, at - start), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                        at++;
                        if (value > 0x10FFFF) throw Invalid("code point out of range");
                        return CharSet.Of((value, value));
                    }
                    var unit = Hex(4);
                    if (char.IsHighSurrogate((char)unit) && Next("\\u") && at + 6 <= pattern.Length)
                    {
                        var save = at;
                        at += 2;
                        var low = Hex(4);
                        if (char.IsLowSurrogate((char)low)) { var cp = char.ConvertToUtf32((char)unit, (char)low); return CharSet.Of((cp, cp)); }
                        at = save;
                    }
                    return CharSet.Of((unit, unit));
                case 'k': throw Unsupported("A named backreference");
                case 'p' or 'P': throw Unsupported("A Unicode property escape");
                case 'c': throw Unsupported("A control letter escape");
                case >= '1' and <= '9': throw Unsupported("A backreference");
                case '^' or '$' or '\\' or '.' or '*' or '+' or '?' or '(' or ')' or '[' or ']' or '{' or '}' or '|' or '/': return CharSet.Of((c, c));
                case '-' when inClass: return CharSet.Of(('-', '-'));
                default: throw Invalid($"invalid escape '\\{c}'");
            }
        }

        private int Hex(int digits)
        {
            if (at + digits > pattern.Length) throw Invalid("incomplete hex escape");
            for (var index = 0; index < digits; index++) if (!Uri.IsHexDigit(pattern[at + index])) throw Invalid("invalid hex escape");
            var value = int.Parse(pattern.AsSpan(at, digits), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            at += digits;
            return value;
        }
    }

    // ---- Safety rules ----

    private static void Safety(Node node)
    {
        switch (node)
        {
            case Quantified quantified:
                if ((quantified.Max == -1 || quantified.Max > 1) && ContainsUnbounded(quantified.Body))
                    throw A2uiException.Expression("NESTED_QUANTIFIER: A repeated part contains an unbounded quantifier.");
                if (quantified.Max == -1 && Unwrap(quantified.Body) is Alternation alternation)
                {
                    var firsts = alternation.Branches.Select(First).ToArray();
                    for (var a = 0; a < firsts.Length; a++)
                        for (var b = a + 1; b < firsts.Length; b++)
                            if (firsts[a].Overlaps(firsts[b])) throw A2uiException.Expression("OVERLAPPING_ALTERNATION: Repeated alternatives can start with the same character.");
                }
                Safety(quantified.Body);
                break;
            case Sequence sequence:
                Adjacent(sequence.Items);
                foreach (var item in sequence.Items) Safety(item);
                break;
            case Alternation choice:
                foreach (var branch in choice.Branches) Safety(branch);
                break;
            case Group group: Safety(group.Body); break;
            case Look look: Safety(look.Body); break;
        }
    }

    private static void Adjacent(List<Node> items)
    {
        var open = new List<CharSet>();
        foreach (var item in items)
        {
            var atom = UnboundedAtom(item);
            if (atom is not null && open.Any(previous => previous.Overlaps(atom)))
                throw A2uiException.Expression("ADJACENT_OVERLAP: Two unbounded repeats next to each other can match the same characters.");
            if (item is Anchor or Look || CanBeEmpty(item)) { if (atom is not null) open.Add(atom); }
            else open = atom is null ? [] : [atom];
        }
    }

    /// <summary>The character set of an unbounded quantifier over one atom (a group holding only such a quantifier counts).</summary>
    private static CharSet? UnboundedAtom(Node node)
    {
        node = Unwrap(node);
        if (node is Quantified { Max: -1 } quantified && Unwrap(quantified.Body) is Chars chars) return chars.Set;
        return null;
    }

    private static Node Unwrap(Node node)
    {
        while (node is Group group) node = group.Body;
        return node;
    }

    private static bool ContainsUnbounded(Node node) => node switch
    {
        Quantified quantified => quantified.Max == -1 || ContainsUnbounded(quantified.Body),
        Sequence sequence => sequence.Items.Any(ContainsUnbounded),
        Alternation alternation => alternation.Branches.Any(ContainsUnbounded),
        Group group => ContainsUnbounded(group.Body),
        Look look => ContainsUnbounded(look.Body),
        _ => false
    };

    private static bool CanBeEmpty(Node node) => node switch
    {
        Chars => false,
        Anchor or Look => true,
        Quantified quantified => quantified.Min == 0 || CanBeEmpty(quantified.Body),
        Sequence sequence => sequence.Items.All(CanBeEmpty),
        Alternation alternation => alternation.Branches.Any(CanBeEmpty),
        Group group => CanBeEmpty(group.Body),
        _ => true
    };

    private static CharSet First(Node node)
    {
        var set = new CharSet();
        switch (Unwrap(node))
        {
            case Chars chars: set.Add(chars.Set); break;
            case Quantified quantified: set.Add(First(quantified.Body)); break;
            case Alternation alternation: foreach (var branch in alternation.Branches) set.Add(First(branch)); break;
            case Sequence sequence:
                foreach (var item in sequence.Items)
                {
                    set.Add(First(item));
                    if (!CanBeEmpty(item)) break;
                }
                break;
        }
        return set;
    }

    // ---- Emission ----

    private const string WordClass = "[A-Za-z0-9_]";

    private static void Emit(Node node, StringBuilder output)
    {
        switch (node)
        {
            case Chars chars: EmitSet(chars.Set, output); break;
            case Sequence sequence: foreach (var item in sequence.Items) Emit(item, output); break;
            case Alternation alternation:
                output.Append("(?:");
                for (var index = 0; index < alternation.Branches.Count; index++)
                {
                    if (index > 0) output.Append('|');
                    Emit(alternation.Branches[index], output);
                }
                output.Append(')');
                break;
            case Group group:
                output.Append(group.Capturing ? "(" : "(?:");
                Emit(group.Body, output);
                output.Append(')');
                break;
            case Look look:
                output.Append(look.Negative ? "(?!" : "(?=");
                Emit(look.Body, output);
                output.Append(')');
                break;
            case Quantified quantified:
                output.Append("(?:");
                Emit(quantified.Body, output);
                output.Append(')');
                output.Append(quantified switch
                {
                    { Min: 0, Max: -1 } => "*",
                    { Min: 1, Max: -1 } => "+",
                    { Min: 0, Max: 1 } => "?",
                    { Max: -1 } => "{" + quantified.Min.ToString(CultureInfo.InvariantCulture) + ",}",
                    _ when quantified.Min == quantified.Max => "{" + quantified.Min.ToString(CultureInfo.InvariantCulture) + "}",
                    _ => "{" + quantified.Min.ToString(CultureInfo.InvariantCulture) + "," + quantified.Max.ToString(CultureInfo.InvariantCulture) + "}"
                });
                if (quantified.Lazy) output.Append('?');
                break;
            case Anchor anchor:
                output.Append(anchor.Kind switch
                {
                    '^' => @"\A",
                    '$' => @"\z",
                    'b' => $"(?:(?<={WordClass})(?!{WordClass})|(?<!{WordClass})(?={WordClass}))",
                    _ => $"(?:(?<={WordClass})(?={WordClass})|(?<!{WordClass})(?!{WordClass}))"
                });
                break;
        }
    }

    /// <summary>One code point from the set: BMP ranges as a .NET class, astral ranges as surrogate pairs.</summary>
    private static void EmitSet(CharSet set, StringBuilder output)
    {
        var bmp = new StringBuilder();
        var astral = new List<string>();
        foreach (var (lo, hi) in set.Ranges)
        {
            var bmpHi = Math.Min(hi, 0xFFFF);
            for (var start = lo; start <= bmpHi;)
            {
                // Lone surrogates never match a well-formed string as single code points; leave them out of the class.
                if (start is >= 0xD800 and <= 0xDFFF) { start = 0xE000; continue; }
                var end = bmpHi >= 0xD800 && start < 0xD800 ? Math.Min(bmpHi, 0xD7FF) : bmpHi;
                bmp.Append(Unit(start));
                if (end > start) bmp.Append('-').Append(Unit(end));
                start = end + 1;
            }
            if (hi > 0xFFFF) astral.AddRange(AstralPieces(Math.Max(lo, 0x10000), hi));
        }
        var parts = new List<string>();
        if (bmp.Length > 0) parts.Add("[" + bmp + "]");
        parts.AddRange(astral);
        output.Append(parts.Count switch { 0 => "(?!)", 1 when astral.Count == 0 => parts[0], _ => "(?:" + string.Join('|', parts) + ")" });
    }

    private static string Unit(int value) => "\\u" + value.ToString("X4", CultureInfo.InvariantCulture);

    private static IEnumerable<string> AstralPieces(int lo, int hi)
    {
        var (loHigh, loLow) = Split(lo);
        var (hiHigh, hiLow) = Split(hi);
        if (loHigh == hiHigh) { yield return Unit(loHigh) + "[" + Unit(loLow) + "-" + Unit(hiLow) + "]"; yield break; }
        yield return Unit(loHigh) + "[" + Unit(loLow) + "-\\uDFFF]";
        if (hiHigh - loHigh > 1) yield return "[" + Unit(loHigh + 1) + "-" + Unit(hiHigh - 1) + "][\\uDC00-\\uDFFF]";
        yield return Unit(hiHigh) + "[\\uDC00-" + Unit(hiLow) + "]";
    }

    private static (int High, int Low) Split(int codePoint)
    {
        var offset = codePoint - 0x10000;
        return (0xD800 + (offset >> 10), 0xDC00 + (offset & 0x3FF));
    }
}