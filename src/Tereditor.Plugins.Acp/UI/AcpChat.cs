using Tereditor.Plugins.Chat.UI;

namespace Tereditor.Plugins.Acp.UI;

/// <summary>What the shared chat view needs to know about an ACP agent: its words, document and chips.</summary>
internal static class AcpChat
{
    public static readonly ChatAgent Agent = new("ACP agent", "agent", AcpContract.DocumentScheme, AcpManifest.Manifest.Icon)
    {
        PickersWhenOffered = true,
        StructuredContext = true,
        UnavailableHint = ". Turn on the ACP plugin and choose an agent in Settings.",
        // An ACP agent has no --advisor or --chrome launch. Its mode picker shows once it lists modes, and its usage comes from usage_update.
        Chips = [ChatChips.Environment, ChatChips.Cwd, ChatChips.Ide, ChatChips.Attach, ChatChips.Mode, ChatChips.Context, ChatChips.Usage]
    };

    /// <summary>The agent with the user's chip choice kept per ACP agent in the plugin's settings.</summary>
    public static ChatAgent For(AcpChipChoices choices) => Agent with { ChipChoices = choices.Choices };
}