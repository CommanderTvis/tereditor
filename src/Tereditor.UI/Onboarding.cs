using Avalonia.Threading;

using Tereditor.Host.Abstractions;
using Tereditor.UI.Panels;

namespace Tereditor.UI;

/// <summary>
/// The first-run guide (<see cref="OnboardingView"/>) in this window: opened by hand from the Help menu, the app menu or Settings › About,
/// and offered once on its own while the host's <c>onboarding-done</c> flag is off. The offer waits until the window has finished its
/// startup routing and gone idle, so it adds nothing before the workbench is usable; it reads in-memory state only.
/// </summary>
public sealed partial class WorkbenchWindow
{
    private Action? removeOnboarding;
#if !ANDROID && !BROWSER
    private bool onboardingWatched;
#endif

    /// <summary>The open guide, or null.</summary>
    internal OnboardingView? OpenOnboarding { get; private set; }

    /// <summary>Opens the guide on its first step, above the workbench and Settings; already open, it only takes focus.</summary>
    public void ShowOnboarding()
    {
        if (OpenOnboarding is { } open) { open.Focus(); return; }
        var view = new OnboardingView(this, state, workbench.PluginRegistry, workbench.Notifier, workbench.Remote);
        OpenOnboarding = view;
        view.Closed += () =>
        {
            if (OpenOnboarding != view) return;
            OpenOnboarding = null;
            var remove = removeOnboarding; removeOnboarding = null;
            remove?.Invoke();
        };
        removeOnboarding = Present(view, view.SetUpLater, OnboardingView.PreferredWidth, OnboardingView.PreferredHeight, sheet: false);
    }

    /// <summary>
    /// Called once the window's startup routing ended: from then on the guide is offered at the first idle moment the host allows it.
    /// Desktop windows only; a phone layout, the browser and Android never offer it on their own.
    /// </summary>
    private void WatchOnboardingOffer()
    {
#if !ANDROID && !BROWSER
        if (onboardingWatched || workbench.Compact) return;
        onboardingWatched = true;
        void Changed(HostState previous, HostState next) => ScheduleOnboardingOffer();
        void Handshake(HostHandshake? handshake) => ScheduleOnboardingOffer();
        state.Changed += Changed;
        state.HandshakeChanged += Handshake;
        Closed += (_, _) => { state.Changed -= Changed; state.HandshakeChanged -= Handshake; };
        ScheduleOnboardingOffer();
#endif
    }

    private void ScheduleOnboardingOffer()
    {
        if (workbench.OnboardingOffered) return;
        // After layout, input and the first frames: the guide never competes with the workbench becoming usable.
        Dispatcher.UIThread.Post(OfferOnboarding, DispatcherPriority.ApplicationIdle);
    }

    private void OfferOnboarding()
    {
        if (workbench.OnboardingOffered || !IsVisible || workbench.ShuttingDown) return;
        // A host below the guide's protocol cannot keep its flag, so it is never offered there.
        if (!state.Connected || !state.Supports(HostProtocol.Onboarding) || state.Current.Settings.OnboardingDone) return;
        // Only the first window offers it, and never over Settings or a dialog the user is already in; a later broadcast tries again.
        if (workbench.Windows.FirstOrDefault() != this || openSettings is not null || dialogsOpen > 0 || OpenOnboarding is not null) return;
        workbench.OnboardingOffered = true;
        ShowOnboarding();
    }
}