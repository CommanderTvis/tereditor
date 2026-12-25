using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Tereditor.A2ui;

/// <summary>
/// A component in plain words: what it is, its labels and its current values, for a reader who does not see it drawn. The same tree and
/// data always give the same words, on every machine. One function per component kind, children included.
/// </summary>
public static class A2uiDescription
{
    /// <summary>The longest description, in characters; a longer one ends with <see cref="Cut"/>.</summary>
    public const int MaxLength = 20_000;

    /// <summary>The last line of a description that was cut.</summary>
    public const string Cut = "… and more";

    private const int MaxLabel = 300;

    private static readonly Dictionary<string, Func<A2uiSession, A2uiNode, IEnumerable<string>>> Kinds = new(StringComparer.Ordinal)
    {
        ["Text"] = Text,
        ["Image"] = Image,
        ["Icon"] = Icon,
        ["Video"] = Video,
        ["AudioPlayer"] = AudioPlayer,
        ["Row"] = (session, node) => Group(session, node, "side by side:"),
        ["Column"] = (session, node) => Group(session, node, "one below another:"),
        ["List"] = (session, node) => Group(session, node, "list:"),
        ["Card"] = Card,
        ["Tabs"] = Tabs,
        ["Modal"] = Modal,
        ["Divider"] = (_, _) => ["dividing line"],
        ["Button"] = Button,
        ["TextField"] = TextField,
        ["CheckBox"] = CheckBox,
        ["ChoicePicker"] = ChoicePicker,
        ["Slider"] = Slider,
        ["DateTimeInput"] = DateTimeInput
    };

    /// <summary>The component kinds with a description; a check holds this against the catalog.</summary>
    public static IReadOnlyCollection<string> Described => Kinds.Keys;

    /// <summary>Whether a component of this kind holds a value the user can change.</summary>
    public static bool IsInput(string type) => type is "TextField" or "CheckBox" or "ChoicePicker" or "Slider" or "DateTimeInput";

    /// <summary>The description of a node and its children, lines joined by "\n", with no trailing spaces or outer blank lines.</summary>
    public static string Of(A2uiSession session, A2uiNode node)
    {
        var text = new StringBuilder();
        foreach (var raw in Lines(session, node))
        {
            var line = raw.TrimEnd();
            if (text.Length + line.Length > MaxLength) { text.Append(Cut); break; }
            text.Append(line).Append('\n');
        }
        return text.ToString().Trim('\n');
    }

    /// <summary>What an input is called: its label, or its component id when it has none.</summary>
    public static string Title(A2uiSession session, A2uiNode node) => Label(session, node, "label") is { Length: > 0 } label ? label : node.ComponentId;

    /// <summary>An input's current value in words: the chosen labels, "checked", the text, the number or the date.</summary>
    public static string Value(A2uiSession session, A2uiNode node) => node.Type switch
    {
        "ChoicePicker" => Chosen(session, node) is { Count: > 0 } chosen ? string.Join(", ", chosen) : "nothing",
        "CheckBox" => session.Evaluator.Boolean(node["value"], node.Context) ? "checked" : "not checked",
        "Slider" => session.Evaluator.Number(node["value"], node.Context) is { } number ? Number(number) : "not set",
        "DateTimeInput" => Label(session, node, "value") is { Length: > 0 } date ? date : "not set",
        "TextField" when Word(node, "variant") == "obscured" => String(session, node, "value").Length > 0 ? "filled in, not shown" : "empty",
        "TextField" => String(session, node, "value") is { Length: > 0 } text ? text : "empty",
        _ => ""
    };

    private static IEnumerable<string> Lines(A2uiSession session, A2uiNode node) => node.State switch
    {
        A2uiNodeState.Ok when Kinds.TryGetValue(node.Type, out var kind) => kind(session, node),
        A2uiNodeState.Missing => [$"missing component \"{node.ComponentId}\""],
        A2uiNodeState.Cycle => [$"\"{node.ComponentId}\" again (it contains itself)"],
        A2uiNodeState.TooMuch => [Cut],
        _ => [$"unknown component {One(node.Type)} \"{node.ComponentId}\""]
    };

    private static string String(A2uiSession session, A2uiNode node, string property) => session.Evaluator.String(node[property], node.Context);

    private static string Label(A2uiSession session, A2uiNode node, string property) => One(String(session, node, property));

    /// <summary>A label on one line, without control characters, cut when it is very long.</summary>
    private static string One(string text)
    {
        if (text.Length > MaxLabel * 4) text = text[..(MaxLabel * 4)];
        text = string.Join(' ', new string([.. text.Select(c => char.IsControl(c) ? ' ' : c)]).Split(' ', StringSplitOptions.RemoveEmptyEntries));
        return text.Length <= MaxLabel ? text : text[..MaxLabel] + "…";
    }

    private static string Number(double value) => A2uiFormat.Stringify(JsonValue.Create(value));

    private static string? Word(A2uiNode node, string property) => node[property] is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;

    private static bool Flag(A2uiNode node, string property) => node[property]?.GetValueKind() == JsonValueKind.True;

    private static string Named(string label, string rest) => label.Length > 0 ? label + ": " + rest : rest;

    /// <summary>A child as one bullet, its further lines indented under it.</summary>
    private static IEnumerable<string> Item(A2uiSession session, A2uiNode child, string prefix = "")
    {
        var first = true;
        foreach (var line in Lines(session, child))
        {
            yield return line.Length == 0 ? "" : first ? "- " + prefix + line : "  " + line;
            first = false;
        }
    }

    private static IEnumerable<string> Group(A2uiSession session, A2uiNode node, string title)
    {
        if (node.Children.Count == 0) { yield return title.TrimEnd(':') + ", empty"; yield break; }
        yield return title;
        foreach (var child in node.Children)
            foreach (var line in Item(session, child)) yield return line;
    }

    private static IEnumerable<string> Failing(A2uiSession session, A2uiNode node) =>
        A2uiTree.Checks(session, node).Where(result => result["valid"]?.GetValue<bool>() == false).Take(1)
            .Select(result => "Not valid" + (result["message"] is { } message ? ": " + One(A2uiFormat.Stringify(message)) : ""));

    private static IEnumerable<string> Text(A2uiSession session, A2uiNode node)
    {
        var text = String(session, node, "text").ReplaceLineEndings("\n").Trim('\n');
        return text.Trim().Length == 0 ? ["empty text"] : text.Split('\n').Select(line => new string([.. line.Select(c => char.IsControl(c) ? ' ' : c)]));
    }

    private static string Address(string url) => A2uiUrls.Media(url) switch
    {
        null => url.Trim().Length == 0 ? "no address" : "address not allowed",
        { Kind: A2uiMediaKind.Data } => "embedded",
        // The address as the file has it: a checked local path differs between machines.
        _ => One(url)
    };

    private static IEnumerable<string> Image(A2uiSession session, A2uiNode node) =>
        [$"image{Quoted(Label(session, node, "description"))} ({Address(String(session, node, "url"))})"];

    private static string Quoted(string label) => label.Length > 0 ? $" \"{label}\"" : "";

    private static IEnumerable<string> Icon(A2uiSession session, A2uiNode node) =>
        [node["name"] is JsonObject custom && custom.ContainsKey("svgPath") ? "icon" : "icon" + Quoted(Label(session, node, "name"))];

    private static IEnumerable<string> Video(A2uiSession session, A2uiNode node) => [$"video ({Address(String(session, node, "url"))})"];

    private static IEnumerable<string> AudioPlayer(A2uiSession session, A2uiNode node) =>
        [$"audio{Quoted(Label(session, node, "description"))} ({Address(String(session, node, "url"))})"];

    private static IEnumerable<string> Card(A2uiSession session, A2uiNode node)
    {
        yield return "card:";
        if (node.Slots.TryGetValue("child", out var child))
            foreach (var line in Item(session, child)) yield return line;
    }

    private static IEnumerable<string> Tabs(A2uiSession session, A2uiNode node)
    {
        yield return "tabs:";
        var tabs = node["tabs"] as JsonArray ?? [];
        for (var index = 0; index < tabs.Count; index++)
        {
            yield return "- " + One(session.Evaluator.String(tabs[index]?["title"], node.Context));
            if (node.Slots.TryGetValue("tab" + index.ToString(CultureInfo.InvariantCulture), out var child))
                foreach (var line in Lines(session, child)) yield return line.Length == 0 ? "" : "  " + line;
        }
    }

    private static IEnumerable<string> Modal(A2uiSession session, A2uiNode node)
    {
        yield return "dialog:";
        if (node.Slots.TryGetValue("trigger", out var trigger))
            foreach (var line in Item(session, trigger, "opened by ")) yield return line;
        if (node.Slots.TryGetValue("content", out var content))
            foreach (var line in Item(session, content, "shows ")) yield return line;
    }

    private static IEnumerable<string> Button(A2uiSession session, A2uiNode node)
    {
        var label = node.Slots.TryGetValue("child", out var child) ? One(string.Join(' ', Lines(session, child).Take(3))) : "";
        var action = node["action"] as JsonObject;
        var does = action?["event"]?["name"] is { } name ? $", sends \"{One(A2uiFormat.Stringify(name))}\" to the agent"
            : action?["functionCall"] is JsonObject call ? call["@call"]?.GetValue<string>() == "openUrl"
                ? ", opens " + One(session.Evaluator.String(call["args"]?["url"], node.Context)) : $", runs {One(A2uiFormat.Stringify(call["@call"]))}"
            : "";
        return ["button" + Quoted(label) + does];
    }

    private static IEnumerable<string> TextField(A2uiSession session, A2uiNode node)
    {
        var value = Value(session, node).ReplaceLineEndings("\n");
        var kind = Word(node, "variant") == "number" ? "number field" : "text field";
        var hint = Label(session, node, "placeholder") is { Length: > 0 } placeholder && String(session, node, "value").Length == 0 ? $" (hint: {placeholder})" : "";
        var lines = value.Trim('\n').Split('\n');
        var plain = lines.Select(line => new string([.. line.Select(c => char.IsControl(c) ? ' ' : c)])).ToArray();
        yield return Named(Label(session, node, "label"), kind + (plain.Length == 1 ? ", " + plain[0] + hint : ":"));
        if (plain.Length > 1) foreach (var line in plain) yield return "  " + line;
        foreach (var problem in Failing(session, node)) yield return problem;
    }

    private static IEnumerable<string> CheckBox(A2uiSession session, A2uiNode node) =>
        [Named(Label(session, node, "label"), "checkbox, " + Value(session, node)), .. Failing(session, node)];

    private static List<string> Chosen(A2uiSession session, A2uiNode node)
    {
        var values = session.Evaluator.ResolveSafe(node["value"], node.Context) is JsonArray array ? array.Select(A2uiFormat.Stringify).ToArray() : [];
        var options = Options(session, node);
        // Options keep their own order; a value that is no option is named as it stands.
        return [.. options.Where(option => values.Contains(option.Value)).Select(option => option.Label),
            .. values.Where(value => options.All(option => option.Value != value)).Select(value => $"{One(value)} (not an option)")];
    }

    private static List<(string Value, string Label)> Options(A2uiSession session, A2uiNode node) =>
        [.. (node["options"] as JsonArray ?? []).OfType<JsonObject>().Select(option =>
            (A2uiFormat.Stringify(option["value"]), One(session.Evaluator.String(option["label"], node.Context))))];

    private static IEnumerable<string> ChoicePicker(A2uiSession session, A2uiNode node)
    {
        var options = Options(session, node);
        var any = Word(node, "variant") == "multipleSelection";
        yield return Named(Label(session, node, "label"), options.Count == 0 ? "choice without options" : any ? "any of" : "choice between");
        for (var index = 0; index < options.Count; index++) yield return options[index].Label + (index < options.Count - 1 ? "," : "");
        yield return "Chosen: " + Value(session, node);
        foreach (var problem in Failing(session, node)) yield return problem;
    }

    private static IEnumerable<string> Slider(A2uiSession session, A2uiNode node)
    {
        var min = session.Evaluator.Number(node["min"], node.Context) ?? 0;
        var max = session.Evaluator.Number(node["max"], node.Context) ?? 100;
        return [Named(Label(session, node, "label"), $"slider from {Number(min)} to {Number(max)}, {Value(session, node)}"), .. Failing(session, node)];
    }

    private static IEnumerable<string> DateTimeInput(A2uiSession session, A2uiNode node)
    {
        var (date, time) = (Flag(node, "enableDate"), Flag(node, "enableTime"));
        var kind = date == time ? "date and time" : date ? "date" : "time";
        return [Named(Label(session, node, "label"), kind + ", " + Value(session, node)), .. Failing(session, node)];
    }
}