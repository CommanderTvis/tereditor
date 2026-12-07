using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace Tereditor.A2ui;

/// <summary>
/// The <c>formatString</c> template language: literal text with <c>${expression}</c> interpolations (<c>\${</c> escapes one).
/// An expression is a literal (quoted string, number, true, false, null), a data path, a nested <c>${...}</c>, or a call
/// <c>name(arg: value, ...)</c>. Parsed parts use the conformance suite's shapes: a string or scalar literal,
/// <c>{"path": p}</c>, or <c>{"call": name, "args": {...}, "returnType": "any"}</c>.
/// </summary>
public static class A2uiTemplate
{
    /// <summary>The deepest nesting of interpolations and call arguments accepted.</summary>
    public const int MaxDepth = 100;

    /// <summary>A template that does not parse.</summary>
    public sealed class ParseException(string message) : Exception(message);

    /// <summary>Parses a template into its parts, adjacent text merged.</summary>
    public static IReadOnlyList<JsonNode?> Parse(string template)
    {
        var parts = new List<JsonNode?>();
        var text = new StringBuilder();
        var at = 0;
        while (at < template.Length)
        {
            if (template[at] == '\\' && at + 2 < template.Length + 0 && template[at + 1] == '$' && template[at + 2] == '{')
            {
                text.Append("${");
                at += 3;
                continue;
            }
            if (template[at] == '$' && at + 1 < template.Length && template[at + 1] == '{')
            {
                var parser = new Parser(template, at + 2);
                var value = parser.Interpolation(1);
                at = parser.Position;
                if (value is null) continue;
                if (value is JsonValue scalar && scalar.TryGetValue<string>(out var literal)) { text.Append(literal); continue; }
                if (text.Length > 0) { parts.Add(text.ToString()); text.Clear(); }
                parts.Add(value);
                continue;
            }
            text.Append(template[at++]);
        }
        if (text.Length > 0) parts.Add(text.ToString());
        return parts;
    }

    private sealed class Parser(string source, int position)
    {
        public int Position { get; private set; } = position;

        private char? Peek => Position < source.Length ? source[Position] : null;

        private void Space()
        {
            while (Position < source.Length && char.IsWhiteSpace(source[Position])) Position++;
        }

        /// <summary>The expression after a consumed "${", through its closing brace. Null stands for the null literal.</summary>
        public JsonNode? Interpolation(int depth)
        {
            if (depth > MaxDepth) throw new ParseException("Max recursion depth exceeded.");
            Space();
            var value = Expression(depth);
            Space();
            if (Peek is null) throw new ParseException("Unclosed interpolation: expected '}'.");
            if (Peek != '}') throw new ParseException($"Unexpected characters at {Position}: '{source[Position..Math.Min(source.Length, Position + 8)]}'.");
            Position++;
            return value;
        }

        private JsonNode? Expression(int depth)
        {
            if (depth > MaxDepth) throw new ParseException("Max recursion depth exceeded.");
            if (Peek is null) throw new ParseException("Unclosed interpolation: expected an expression.");
            var c = Peek.Value;
            if (c == '$' && Position + 1 < source.Length && source[Position + 1] == '{')
            {
                Position += 2;
                return Interpolation(depth + 1);
            }
            if (c is '\'' or '"') return Quoted(c);
            if (NumberStart()) return Number();
            var start = Position;
            while (Position < source.Length && PathChar(source, Position)) Position += char.IsSurrogatePair(source, Position) ? 2 : 1;
            var token = source[start..Position];
            if (token.Length == 0)
            {
                var end = Position;
                while (end < source.Length && !char.IsWhiteSpace(source[end]) && source[end] is not ('(' or ')' or '}' or ',' or ':' or '\'' or '"' or '$')) end++;
                if (end > Position && end < source.Length && source[end] == '(') throw new ParseException($"Invalid function name '{source[Position..end]}'.");
                throw new ParseException($"Unexpected characters at {Position}.");
            }
            if (Peek == '(')
            {
                if (!(A2uiProtocol.IsIdentifier(token) || token == "@index")) throw new ParseException($"Invalid function name '{token}'.");
                Position++;
                return Call(token, depth);
            }
            return token switch
            {
                "true" => JsonValue.Create(true),
                "false" => JsonValue.Create(false),
                "null" => JsonValue.Create(""),
                _ => new JsonObject { ["path"] = token }
            };
        }

        private JsonObject Call(string name, int depth)
        {
            var args = new JsonObject();
            while (true)
            {
                Space();
                if (Peek == ')') { Position++; break; }
                if (Peek == ':') throw new ParseException("Expected argument name before ':'.");
                var start = Position;
                while (Position < source.Length && !char.IsWhiteSpace(source[Position]) && source[Position] is not (':' or ',' or ')' or '}')) Position++;
                var argument = source[start..Position];
                Space();
                if (!A2uiProtocol.IsIdentifier(argument) || Peek != ':') throw new ParseException($"Expected ':' after argument name '{argument}'.");
                Position++;
                Space();
                var value = Expression(depth + 1);
                args[argument] = value;
                Space();
                if (Peek == ',') { Position++; continue; }
                if (Peek == ')') { Position++; break; }
                throw new ParseException("Expected ',' or ')' after function arguments.");
            }
            return new JsonObject { ["call"] = name, ["args"] = args, ["returnType"] = "any" };
        }

        private JsonValue Quoted(char quote)
        {
            Position++;
            var text = new StringBuilder();
            while (true)
            {
                if (Peek is null) throw new ParseException("Unclosed string literal.");
                var c = source[Position++];
                if (c == quote) break;
                if (c != '\\') { text.Append(c); continue; }
                if (Peek is null) throw new ParseException("Unclosed string literal.");
                var escaped = source[Position++];
                text.Append(escaped switch { 'n' => '\n', 't' => '\t', 'r' => '\r', _ => escaped });
            }
            return JsonValue.Create(text.ToString());
        }

        /// <summary>A number starts with a digit, or a sign or dot followed (after an optional dot) by a digit.</summary>
        private bool NumberStart()
        {
            var at = Position;
            if (at < source.Length && source[at] is '+' or '-') at++;
            if (at < source.Length && source[at] == '.') at++;
            return at < source.Length && char.IsAsciiDigit(source[at]);
        }

        private JsonValue Number()
        {
            var start = Position;
            if (Peek is '+' or '-') Position++;
            var digits = 0;
            while (Peek is { } d && char.IsAsciiDigit(d)) { Position++; digits++; }
            if (Peek == '.')
            {
                Position++;
                while (Peek is { } d && char.IsAsciiDigit(d)) { Position++; digits++; }
            }
            if (digits == 0) throw new ParseException("Invalid number literal.");
            if (Peek is 'e' or 'E')
            {
                Position++;
                if (Peek is '+' or '-') Position++;
                var exponent = 0;
                while (Peek is { } d && char.IsAsciiDigit(d)) { Position++; exponent++; }
                if (exponent == 0) throw new ParseException("Invalid number literal.");
            }
            if (Peek is '.') throw new ParseException("Invalid number literal.");
            if (Peek is { } next && (char.IsLetterOrDigit(next) || next == '_')) throw new ParseException($"Unexpected characters after number at {Position}.");
            var text = source[start..Position];
            var value = double.Parse(text.TrimEnd('.').Replace("+.", "0.", StringComparison.Ordinal).Replace("-.", "-0.", StringComparison.Ordinal) is var cleaned && cleaned.StartsWith('.') ? "0" + cleaned : cleaned,
                NumberStyles.Float, CultureInfo.InvariantCulture);
            if (double.IsInfinity(value)) throw new ParseException("Number literal out of range.");
            if (value == 0) value = 0;
            return value == Math.Floor(value) && Math.Abs(value) <= 9007199254740991 ? JsonValue.Create((long)value) : JsonValue.Create(value);
        }
    }

    /// <summary>Whether the character at an index continues a path or name: XID_Continue, or '/', '-', '.', '@'.</summary>
    private static bool PathChar(string text, int index)
    {
        var c = text[index];
        if (c is '/' or '-' or '.' or '_' or '@') return true;
        var rune = Rune.GetRuneAt(text, index);
        return Rune.GetUnicodeCategory(rune) is UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter or UnicodeCategory.TitlecaseLetter
            or UnicodeCategory.ModifierLetter or UnicodeCategory.OtherLetter or UnicodeCategory.LetterNumber or UnicodeCategory.NonSpacingMark
            or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.DecimalDigitNumber or UnicodeCategory.ConnectorPunctuation;
    }
}