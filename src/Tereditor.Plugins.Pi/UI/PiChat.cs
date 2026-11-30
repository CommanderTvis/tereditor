using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.Chat;
using Tereditor.Plugins.Chat.UI;

namespace Tereditor.Plugins.Pi.UI;

/// <summary>What the shared chat view needs to know about Pi: its words, document, thinking levels and chips.</summary>
internal static class PiChat
{
    public static readonly ChatAgent Agent = new("Pi", "Pi", PiContract.DocumentScheme, PiManifest.Icon)
    {
        EffortLevels = PiThinking.Levels,
        // Pi has no --advisor or --chrome launch, and offers one permission mode (it runs tools freely), so there is never a mode to pick.
        Chips = [ChatChips.Environment, ChatChips.Cwd, ChatChips.Ide, ChatChips.Attach, ChatChips.Context, ChatChips.Usage]
    };

    /// <summary>The agent with the user's chip choice kept in Pi's settings, which the host stores for every client.</summary>
    public static ChatAgent For(IPluginUIContext context) => Agent with
    {
        ChipChoices = ChatChipChoices.InSettings<PiSettings>(context, nameof(PiSettings.ChatHiddenChips), settings => settings.ChatHiddenChips, (settings, hidden) => settings with { ChatHiddenChips = hidden })
    };
}