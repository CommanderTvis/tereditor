using System.Text.Json;
using System.Text.Json.Nodes;

using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;

namespace Tereditor.Plugins.Chat.UI;

/// <summary>
/// The chips under a chat's input that the user can hide. An agent declares the ones its chats can show (<see cref="ChatAgent.Chips"/>); the
/// gear's popup lists only those, and a chip the agent does not declare never shows.
/// </summary>
internal static class ChatChips
{
    public const string Environment = "environment", Advisor = "advisor", Cwd = "cwd", Ide = "ide", Chrome = "chrome", Attach = "attach", Mode = "mode", Context = "context", Usage = "usage";

    /// <summary>Every chip the view knows, in the order the popup lists them.</summary>
    public static readonly IReadOnlyList<string> All = [Environment, Advisor, Cwd, Ide, Chrome, Attach, Mode, Context, Usage];

    /// <summary>The wire name of the settings member each agent plugin keeps its hidden chips in.</summary>
    public const string SettingsMember = "chatHiddenChips";

    /// <summary>What a fresh setup hides: the working directory, the token spending and the advisor.</summary>
    public static readonly IReadOnlyList<string> DefaultHidden = [Cwd, Usage, Advisor];
}

/// <summary>
/// Where the user's choice of hidden chips lives for one agent. <see cref="Hidden"/> reads the choice for a chat (null before the user made one:
/// <see cref="ChatChips.DefaultHidden"/> applies), <see cref="SaveAsync"/> changes it through the host, and <see cref="Watch"/> calls back on the
/// UI thread when it may have changed (the host's broadcast). The arguments are the chat's workspace and id, so a plugin with several agents
/// (ACP) keeps one choice per agent.
/// </summary>
internal sealed record ChatChipChoices(Func<string, string, IReadOnlyList<string>?> Hidden, Func<string, string, IReadOnlyList<string>, Task> SaveAsync, Func<string, string, Action, IDisposable> Watch)
{
    /// <summary>A choice held in memory, for a view that is not mounted in a workbench: one value for every chat that shares the instance.</summary>
    public static ChatChipChoices InMemory()
    {
        IReadOnlyList<string>? hidden = null;
        var watchers = new List<Action>();
        return new((_, _) => hidden, (_, _, next) =>
        {
            hidden = next;
            foreach (var watcher in watchers.ToList()) watcher();
            return Task.CompletedTask;
        }, (_, _, changed) =>
        {
            watchers.Add(changed);
            return new Watcher(() => watchers.Remove(changed));
        });
    }

    /// <summary>
    /// A choice kept in one member of the plugin's settings namespace, which the host stores and broadcasts to every client. A save writes that
    /// member alone (<paramref name="member"/> is its wire name), so it never puts back another client's older value of the other settings.
    /// </summary>
    public static ChatChipChoices InSettings<TSettings>(IPluginUIContext context, string member, Func<TSettings, IReadOnlyList<string>?> read, Func<TSettings, IReadOnlyList<string>, TSettings> write)
        where TSettings : class =>
        new((_, _) => read(context.Settings<TSettings>()),
            (_, _, hidden) => context.UpdateSettingsAsync(Member(write(context.Settings<TSettings>(), hidden), member)).AsTask(),
            (_, _, changed) => context.OnSettings<TSettings>(_ => changed()));

    /// <summary>One member of a settings record as the namespace stores it: an object holding only that member, by its wire name.</summary>
    /// <exception cref="ArgumentException">The record has no member by that wire name.</exception>
    public static JsonObject Member<TSettings>(TSettings settings, string member)
    {
        var whole = JsonSerializer.SerializeToNode(settings, PluginJson.TypeInfo<TSettings>())!.AsObject();
        if (!whole.TryGetPropertyValue(member, out var value)) throw new ArgumentException($"{typeof(TSettings).Name} has no member named {member}.", nameof(member));
        return new JsonObject { [member] = value?.DeepClone() };
    }

    private sealed class Watcher(Action stop) : IDisposable
    {
        public void Dispose() => stop();
    }
}