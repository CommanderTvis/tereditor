using System.Text.Json;

using Tereditor.Plugins.Acp;

namespace Tereditor.Plugins.Antigravity.Host;

/// <summary>
/// The Settings tab: the values of <c>&lt;home&gt;/antigravity-acp/settings.json</c> the agent reads (<c>settings.py</c>: <c>auth.type</c>, <c>gcp.project</c>,
/// <c>gcp.location</c>, <c>telemetry.*</c>), the workspace's hook trust and the folder's <c>.aiexclude</c>. Read-only: tereditor never writes these.
/// </summary>
internal static class AntigravitySettingsFile
{
    private static readonly (string Path, string Label)[] Keys =
    [
        ("auth.type", "Sign-in method"),
        ("gcp.project", "Google Cloud project"),
        ("gcp.location", "Google Cloud location"),
        ("telemetry.enabled", "Telemetry"),
        ("telemetry.target", "Telemetry target"),
        ("telemetry.outfile", "Telemetry file")
    ];

    public static IReadOnlyList<AcpChildValue> Read(AntigravityPlace place, string trust)
    {
        var values = new List<AcpChildValue>();
        var file = Path.Combine(place.AcpDirectory, "settings.json");
        if (!File.Exists(file))
            values.Add(new("settings", "Settings file", "Not created. Antigravity uses its defaults.") { Path = file, Open = false });
        else if (Parse(file) is not { } document)
            values.Add(new("settings", "Settings file", "Antigravity reads it as Hjson. Tereditor reads JSON with comments only, so it shows no values.") { Path = file });
        else
            using (document)
            {
                values.Add(new("settings", "Settings file", "Read") { Path = file });
                foreach (var (key, label) in Keys)
                    values.Add(new("settings", label + " (" + key + ")", Value(document.RootElement, key)) { Path = file });
            }

        var trustFile = Path.Combine(place.AcpDirectory, "trusted_workspaces.json");
        values.Add(new("settings", "Hook trust for this folder", trust switch
        {
            AntigravityTrust.Trusted => "Trusted",
            AntigravityTrust.Untrusted => "Not trusted",
            _ => "Not decided. Antigravity asks in the chat."
        })
        {
            Path = trustFile,
            Open = File.Exists(trustFile),
            Note = place.TrustOff ? AntigravityProfile.TrustOffVariable + " is set for this agent, so it trusts every folder." : ""
        });

        var exclude = Path.Combine(place.Folder, ".aiexclude");
        values.Add(new("settings", ".aiexclude", File.Exists(exclude) ? "Present" : "None in this folder")
        {
            Path = exclude,
            Open = File.Exists(exclude),
            Note = "Antigravity also reads .aiexclude files in subfolders."
        });
        return values;
    }

    // The value at a dotted path as the agent takes it: a non-empty string, or a boolean for telemetry.enabled.
    private static string Value(JsonElement root, string path)
    {
        var node = root;
        foreach (var part in path.Split('.'))
            if (node.ValueKind != JsonValueKind.Object || !node.TryGetProperty(part, out node)) return "Not set";
        return node.ValueKind switch
        {
            JsonValueKind.True => "On",
            JsonValueKind.False => "Off",
            JsonValueKind.String when node.GetString() is { Length: > 0 } text => text,
            _ => "Not set"
        };
    }

    // JSON with comments and trailing commas: the part of Hjson people write. Anything else (unquoted keys or strings) is not shown.
    private static JsonDocument? Parse(string file)
    {
        try
        {
            var document = JsonDocument.Parse(File.ReadAllBytes(file), new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            if (document.RootElement.ValueKind == JsonValueKind.Object) return document;
            document.Dispose();
            return null;
        }
        catch (JsonException) { return null; }
    }
}