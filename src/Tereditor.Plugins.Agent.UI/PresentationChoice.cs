using Avalonia.Controls;

using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Agent.UI;

/// <summary>
/// The Presentation setting of an agent that tereditor starts either in a terminal tab or in the shared chat view: two option cards, Terminal
/// first. Where the host has no terminal for the agent, the Terminal card is not offered and the note says why. It saves nothing itself: the
/// plugin stores the choice it raises in its own settings.
/// </summary>
public sealed class PresentationChoice
{
    /// <summary>The Terminal card's id; its control is named <c>&lt;cards name&gt;_Terminal</c>.</summary>
    public const string Terminal = "Terminal";

    /// <summary>The Chat card's id; its control is named <c>&lt;cards name&gt;_Chat</c>.</summary>
    public const string Chat = "Chat";

    private readonly OptionCards cards;
    private readonly TextBlock? note;
    private readonly string chatDescription;
    private string noTerminal = "";
    private bool chat;

    /// <summary>Fills <paramref name="cards"/> with the two choices.</summary>
    /// <param name="cards">The card group in the plugin's settings page.</param>
    /// <param name="chatDescription">What the chat view offers this agent, under the Chat card's title.</param>
    /// <param name="note">The line that says why there is no Terminal card, hidden while there is one.</param>
    public PresentationChoice(OptionCards cards, string chatDescription, TextBlock? note = null)
    {
        this.cards = cards;
        this.note = note;
        this.chatDescription = chatDescription;
        Fill();
        cards.Chosen += id => Chosen?.Invoke(id == Chat);
    }

    /// <summary>Raised when the user picks the other card: true for the chat view, false for the terminal.</summary>
    public event Action<bool>? Chosen;

    /// <summary>Whether the Terminal card is offered now.</summary>
    public bool TerminalOffered => noTerminal.Length == 0;

    /// <summary>Selects the saved choice without raising <see cref="Chosen"/>. A saved terminal shows as chat while the host has no terminal.</summary>
    /// <param name="chatView">The saved choice: true for the chat view.</param>
    public void Show(bool chatView)
    {
        chat = chatView;
        cards.Show(chat || !TerminalOffered ? Chat : Terminal);
    }

    /// <summary>Offers the Terminal card again (<paramref name="reason"/> empty), or drops it and shows the reason in plain words.</summary>
    /// <param name="reason">Why the host has no terminal for the agent; null or empty when it has one.</param>
    public void NoTerminal(string? reason)
    {
        var next = reason ?? "";
        if (next == noTerminal) return;
        noTerminal = next;
        Fill();
    }

    private void Fill()
    {
        var options = new List<OptionCard>();
        if (TerminalOffered) options.Add(new(Terminal, "Terminal", "Run the agent in a terminal tab."));
        options.Add(new(Chat, "Chat", chatDescription));
        cards.SetOptions(options, chat || !TerminalOffered ? Chat : Terminal);
        if (note is null) return;
        note.Text = noTerminal;
        note.IsVisible = !TerminalOffered;
    }
}