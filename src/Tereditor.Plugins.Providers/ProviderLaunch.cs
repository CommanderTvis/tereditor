using Tereditor.Plugins.Api;

namespace Tereditor.Plugins.Providers;

/// <summary>
/// What the chosen model source adds to an agent's launch. Codex and Claude Code have a seam here (Pi and omp have theirs in the host half).
/// A key is never part of it: Codex's launch names the <c>provider-key</c> helper, and Claude Code's settings file does.
/// A provider whose contributor wires the agent itself (<see cref="ProviderDefinition.WiredAgents"/>) adds nothing here.
/// </summary>
public static class ProviderLaunch
{
    /// <summary>The launcher id and agent id of Codex.</summary>
    public const string Codex = "codex";

    /// <summary>The launcher id Claude Code asks with.</summary>
    public const string Claude = "claude";

    /// <summary>The launcher id and agent id of Freehand.</summary>
    public const string Freehand = "freehand";

    /// <summary>
    /// The variables Freehand's own program reads (the Freehand plugin's <c>FreehandLaunch</c>): the helper's path, the provider id and the variable to fill
    /// go in; the program runs the helper and puts the key in that variable for Freehand alone. A key is never in the contribution.
    /// </summary>
    public const string FreehandKeyHelper = "FREEHAND_KEY_HELPER", FreehandKeyProvider = "FREEHAND_KEY_PROVIDER", FreehandKeyName = "FREEHAND_KEY_VARIABLE", FreehandKeyPrefix = "FREEHAND_PROVIDER_KEY_";

    /// <summary>
    /// The key variable of one provider: <c>FREEHAND_PROVIDER_KEY_&lt;ID&gt;</c>. Freehand keeps a session's <c>--api-key-env</c> when the session is resumed,
    /// so a session started under one provider never gets another provider's key in its variable; it finds none and fails.
    /// </summary>
    public static string FreehandKeyVariable(string providerId) => FreehandKeyPrefix + new string([.. providerId.ToUpperInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '_')]);

    /// <summary>The agent id of Claude Code, which its model source is recorded under.</summary>
    public const string ClaudeAgent = "claude-code";

    /// <summary>
    /// The generated settings file Claude Code starts with: <c>providers/claude-code/settings.json</c> next to the helper's <c>providers/bin</c>.
    /// Both halves derive it from the helper's path, so the launch line never reads a file or needs a second report field.
    /// </summary>
    /// <param name="helper">The path of the <c>provider-key</c> helper.</param>
    public static string? ClaudeSettings(string? helper) =>
        Path.GetDirectoryName(Path.GetDirectoryName(helper)) is { Length: > 0 } providers ? Path.Combine(providers, ClaudeAgent, "settings.json") : null;

    /// <summary>The Anthropic-compatible API Claude Code can be started with, or null: Claude Code takes only an API key.</summary>
    /// <param name="provider">The provider.</param>
    public static ProviderApi? ClaudeApi(ProviderDefinition provider) =>
        provider.Apis.FirstOrDefault(api => api.Kind == ModelApiKinds.AnthropicMessages && api.Auth.Contains(ModelAuthKind.ApiKey));

    /// <summary>The prefix of the provider id Codex sees. Codex keeps its built-in ids (<c>openai</c>) for itself, so this one is always ours.</summary>
    public const string CodexIdPrefix = "tereditor-";

    /// <summary>
    /// The Codex launch contribution for the model source <paramref name="report"/> records, or <see langword="null"/> when there is
    /// no report, the launcher is not Codex or no source is chosen: then the launch is exactly the agent's own. A chosen source that
    /// cannot be used blocks the launch with a reason, so it never starts on another account.
    /// </summary>
    /// <param name="launcherId">The launcher asking.</param>
    /// <param name="report">The latest merged list and sources.</param>
    /// <param name="windows">Whether the launch line is read by a Windows shell, which gets no variables; null reads this host's system.</param>
    public static AgentLaunchContribution? For(string launcherId, ModelProvidersReport? report, bool? windows = null) =>
        ForLauncher(launcherId, report, windows) is { } contribution ? contribution with { Provider = SourceName(report!, launcherId == Claude ? ClaudeAgent : launcherId) } : null;

    /// <summary>The name of the provider an agent's model source chose (the provider's name, else its id); null when the agent uses its own provider.</summary>
    public static string? SourceName(ModelProvidersReport report, string agentId) =>
        report.Sources.FirstOrDefault(choice => choice.AgentId == agentId) is not { } source ? null
            : report.Providers.FirstOrDefault(row => row.Provider.Id == source.ProviderId)?.Provider.Name ?? source.ProviderId;

    private static AgentLaunchContribution? ForLauncher(string launcherId, ModelProvidersReport? report, bool? windows)
    {
        if (launcherId == Claude) return ForClaude(report, windows ?? OperatingSystem.IsWindows());
        if (launcherId == Freehand) return ForFreehand(report);
        if (launcherId != Codex || report?.Sources.FirstOrDefault(choice => choice.AgentId == Codex) is not { } source) return null;
        if (report.Providers.FirstOrDefault(row => row.Provider.Id == source.ProviderId) is not { Ready: true } row) return Blocked("The chosen model source is not ready. Choose another in Settings › Plugins › Model providers.");
        var provider = row.Provider;
        if (provider.WiredAgents.Contains(Codex)) return null;
        if (provider.Apis.FirstOrDefault(api => api.Kind == ModelApiKinds.OpenAiResponses && api.Auth.Contains(ModelAuthKind.ApiKey)) is not { } responses)
            return Blocked("The chosen model source has no OpenAI Responses API for Codex.");
        var id = CodexIdPrefix + new string([.. provider.Id.Select(c => char.IsAsciiLetterOrDigit(c) || c == '-' ? c : '-')]);
        var name = new string([.. provider.Name.Where(c => c != '\'' && !char.IsControl(c))]);
        var words = new List<string>();
        void Set(string key, string value) => words.AddRange(["-c", key + "=" + value]);
        // TOML literal strings, so no word needs a double quote and Windows quoting keeps them.
        Set("model_provider", "'" + id + "'");
        Set("model_providers." + id + ".name", "'" + name + "'");
        Set("model_providers." + id + ".base_url", "'" + responses.BaseUrl + "'");
        Set("model_providers." + id + ".wire_api", "'responses'");
        if (provider.NeedsKey)
        {
            if (report.Helper is not { Length: > 0 } helper) return Blocked("The key helper is missing. Save the key again in Settings › Plugins › Model providers.");
            Set("model_providers." + id + ".auth.command", "'" + helper + "'");
            Set("model_providers." + id + ".auth.args", "['" + provider.Id + "']");
        }
        return words.Any(word => word.Any(char.IsControl)) || responses.BaseUrl.Contains('\'') || report.Helper?.Contains('\'') == true
            ? Blocked("The chosen model source has a name or address Codex cannot take.")
            : new() { Arguments = words };
    }

    /// <summary>
    /// Claude Code takes either the generated settings file (a provider with an Anthropic Messages API and a key) or, on a cloud platform
    /// (<c>CLAUDE_CODE_USE_BEDROCK</c>, <c>CLAUDE_CODE_USE_VERTEX</c>), the platform's non-secret variables; its credentials stay the platform's own.
    /// A chosen source that cannot be used blocks the launch, so it never starts on another account.
    /// </summary>
    private static AgentLaunchContribution? ForClaude(ModelProvidersReport? report, bool windows)
    {
        if (report?.Sources.FirstOrDefault(choice => choice.AgentId == ClaudeAgent) is not { } source) return null;
        if (report.Providers.FirstOrDefault(row => row.Provider.Id == source.ProviderId) is not { Ready: true } row) return Blocked("The chosen model source is not ready. Choose another in Settings › Plugins › Model providers.");
        if (row.Provider.WiredAgents.Contains(ClaudeAgent)) return null;
        if (row.Provider.Apis.Any(api => api.Kind is ModelApiKinds.Bedrock or ModelApiKinds.Vertex && api.Auth.Contains(ModelAuthKind.Platform)))
        {
            // A launch line a Windows shell reads gets no variables, so Claude Code would start on the user's own account instead.
            if (windows) return Blocked("Claude Code runs on a cloud platform only in a POSIX shell for now. Choose its own provider.");
            return row.Provider.Environment.Count == 0 ? Blocked("The chosen cloud platform has no settings yet. Fill them in Settings › Plugins › Model providers.")
                : new() { Environment = row.Provider.Environment };
        }
        if (ClaudeApi(row.Provider) is null) return Blocked("The chosen model source has no Anthropic API for Claude Code.");
        if (ClaudeSettings(report.Helper) is not { } path) return Blocked("The key helper is missing. Save the key again in Settings › Plugins › Model providers.");
        // A path the launch line cannot quote safely would drop the whole contribution and start Claude Code on its own account.
        return path.Any(char.IsControl) || windows && path.IndexOfAny(['"', '%', '$', '`', '^', '&', '|', '<', '>']) >= 0
            ? Blocked("The settings file path has a character Claude Code cannot take.")
            : new()
            {
                Arguments = ["--settings", path],
                // Claude Code may not merge two --settings, so the user's own one blocks the launch instead of dropping either.
                ConflictingArguments = ["--settings"],
                ConflictReason = "The Claude command has its own --settings, so the model source cannot apply. Remove it or clear the source."
            };
    }

    /// <summary>
    /// Freehand takes a provider on its command line (<c>--provider</c>, <c>--api-base</c>, <c>--api-key-env</c>, <c>--model</c>; Freehand 0.1.5 <c>cli.py</c>),
    /// before its command, for the terminal and for <c>freehand acp</c> alike. The OpenAI Responses API is preferred, then Anthropic Messages, then OpenAI Chat.
    /// The key variable is always named (one per provider), so Freehand never falls back to a key of its own for this endpoint; for a keyless provider it stays unset.
    /// Freehand reads a key only from a variable or its own <c>auth.json</c>, so it is the one agent whose key reaches a process environment.
    /// OpenAI Chat needs a model: the source's, else the provider's first; the Freehand page's model, placed later on the line, wins.
    /// </summary>
    private static AgentLaunchContribution? ForFreehand(ModelProvidersReport? report)
    {
        if (report?.Sources.FirstOrDefault(choice => choice.AgentId == Freehand) is not { } source) return null;
        if (report.Providers.FirstOrDefault(row => row.Provider.Id == source.ProviderId) is not { Ready: true } row) return Blocked("The chosen model source is not ready. Choose another in Settings › Plugins › Model providers.");
        var provider = row.Provider;
        if (provider.WiredAgents.Contains(Freehand)) return null;
        ProviderApi? Find(string kind) => provider.Apis.FirstOrDefault(api => api.Kind == kind && api.Auth.Contains(ModelAuthKind.ApiKey));
        var (api, flag) = Find(ModelApiKinds.OpenAiResponses) is { } responses ? (responses, "openai-responses")
            : Find(ModelApiKinds.AnthropicMessages) is { } messages ? (messages, "anthropic")
            : Find(ModelApiKinds.OpenAiChat) is { } chat ? (chat, "openai-chat") : (null, "");
        if (api is null) return Blocked("The chosen model source has no API Freehand takes (OpenAI Responses, Anthropic Messages or OpenAI Chat).");
        var variable = FreehandKeyVariable(provider.Id);
        List<string> words = ["--provider", flag, "--api-base", api.BaseUrl, "--api-key-env", variable];
        if (flag == "openai-chat" && (source.Model ?? provider.Models.FirstOrDefault()) is { Length: > 0 } model) words.AddRange(["--model", model]);
        var env = new Dictionary<string, string>();
        if (provider.NeedsKey)
        {
            if (report.Helper is not { Length: > 0 } helper) return Blocked("The key helper is missing. Save the key again in Settings › Plugins › Model providers.");
            env[FreehandKeyHelper] = helper;
            env[FreehandKeyProvider] = provider.Id;
            env[FreehandKeyName] = variable;
        }
        return words.Any(word => word.Any(char.IsControl)) ? Blocked("The chosen model source has a name or address Freehand cannot take.") : new() { Arguments = words, Environment = env };
    }

    private static AgentLaunchContribution Blocked(string reason) => new() { BlockedReason = reason };
}