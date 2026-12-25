using Avalonia.Threading;

using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.Api.UI;

namespace Tereditor.Plugins.Antigravity.UI;

/// <summary>The last report of each Antigravity terminal, as the host pushes them. UI thread only.</summary>
internal sealed class AntigravityStore
{
    private readonly IPluginUIContext context;
    private readonly Dictionary<(string WorkspaceId, string TabKey), AntigravityReport> reports = [];
    private readonly HashSet<string> read = [];

    public AntigravityStore(IPluginUIContext context)
    {
        this.context = context;
        context.Subscribe(AntigravityContract.Reported, report =>
        {
            Set(report);
            Reported?.Invoke(report);
        });
        context.OnWorkspaceRemoved(workspaceId =>
        {
            read.Remove(workspaceId);
            foreach (var key in reports.Keys.Where(key => key.WorkspaceId == workspaceId).ToArray()) reports.Remove(key);
        });
    }

    /// <summary>Raised when a report changed.</summary>
    public event Action? Changed;

    /// <summary>Raised for a report that just came in, not for the ones read when a workspace opens.</summary>
    public event Action<AntigravityReport>? Reported;

    public AntigravityReport? Of(string workspaceId, string tabKey) => reports.GetValueOrDefault((workspaceId, tabKey));

    /// <summary>What the tab wears for its last report.</summary>
    public AgentTabStatus TabStatus(string workspaceId, string tabKey) => Of(workspaceId, tabKey)?.Activity switch
    {
        AntigravityActivity.Running => AgentTabStatus.Running,
        AntigravityActivity.Blocked => AgentTabStatus.Blocked,
        AntigravityActivity.Done => AgentTabStatus.Done,
        AntigravityActivity.Failed => AgentTabStatus.Failed,
        _ => AgentTabStatus.None
    };

    /// <summary>The terminal's agy left: the next one starts without the old one's state.</summary>
    public void Drop(string workspaceId, string tabKey)
    {
        if (reports.Remove((workspaceId, tabKey))) Changed?.Invoke();
    }

    /// <summary>Reads the workspace's reports once: they may have come before the app connected.</summary>
    public void Ensure(string workspaceId)
    {
        if (read.Add(workspaceId)) _ = Read();

        async Task Read()
        {
            try
            {
                var rows = await Task.Run(async () => await context.RequestAsync(AntigravityContract.Reports, new AntigravityWorkspaceParams(workspaceId)));
                Dispatcher.UIThread.Post(() =>
                {
                    // A report that was pushed meanwhile is newer.
                    foreach (var row in rows.Where(row => !reports.ContainsKey((row.WorkspaceId, row.TabKey)))) Set(row);
                });
            }
            catch (Exception) { }
        }
    }

    private void Set(AntigravityReport report)
    {
        reports[(report.WorkspaceId, report.TabKey)] = report;
        Changed?.Invoke();
    }
}
