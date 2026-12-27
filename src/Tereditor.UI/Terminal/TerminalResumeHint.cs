using Tereditor.Host.Abstractions;

namespace Tereditor.UI.Terminal;

/// <summary>A renderer that tells when the shell printed something, so a hidden tab can show it has news.</summary>
internal interface ITerminalOutput
{
    /// <summary>Raised on the UI thread after output reached the screen.</summary>
    event Action? Output;
}

internal interface ITerminalResumeHint
{
    TerminalResumeHint ResumeHint { get; }
    bool NativeResumeHint => false;
}

/// <summary>
/// Whether a tab says that Enter resumes its previous session: only once an offered command was written and not submitted.
/// A dismissal is final, so a write acknowledged after the user typed cannot bring it back.
/// </summary>
internal sealed class TerminalResumeHint
{
    private readonly Lock gate = new();
    private bool visible, dismissed;
    internal event Action? Changed;
    internal bool Visible { get { lock (gate) return visible; } }
    internal static bool IsOffer(TerminalPrefill? prefill) => prefill is { Submit: false, Text.Length: > 0 };
    internal void Delivered(TerminalPrefill? prefill) { if (IsOffer(prefill)) Offer(); }
    internal void Offer() => Update(true, false);
    internal void Dismiss() => Update(false, true);
    private void Update(bool value, bool dismiss)
    {
        lock (gate)
        {
            dismissed |= dismiss;
            value &= !dismissed;
            if (visible == value) return;
            visible = value;
        }
        Changed?.Invoke();
    }
}