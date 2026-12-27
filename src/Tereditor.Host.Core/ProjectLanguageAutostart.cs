using System.Text.Json;

using Tereditor.Host.Abstractions;
using Tereditor.Host.Core.Language;

namespace Tereditor.Host.Core;

public sealed partial class HostStateStore
{
    private readonly SemaphoreSlim agentLanguageStarts = new(1, 1);
    /// <summary>
    /// Reads or changes the project's autostart list, or starts its servers before an agent launches (<c>prepareAgent</c>). A server that fails
    /// to start is only logged, because it must never keep the agent from launching.
    /// </summary>
    internal async ValueTask<LanguageResult> ProjectLanguageAutostartAsync(LanguageRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var workspace = Path.TrimEndingDirectorySeparator(Path.GetFullPath(request.Workspace));
        var project = "";
        string[] selected = [];
        var shared = (ProjectOfWorkspace(workspace) ?? (Current.Projects.Contains(workspace) ? workspace : null)) is { } known
            ? ProjectLanguage(known).Servers.Where(item => item.Value["autoStart"]?.GetValue<bool>() == true).Select(item => item.Key).Order(StringComparer.Ordinal).ToArray()
            : [];
        Mutate(current =>
        {
            project = current.Workspaces.FirstOrDefault(item => item.Path == workspace)?.ProjectRoot
                ?? (current.Projects.Contains(workspace) ? workspace : null)
                ?? throw new ArgumentException("Choose a registered project workspace.");
            // The local list, once it exists, overrides the project file; its first change starts from the file's choices.
            selected = current.ProjectLanguageAutostart.TryGetValue(project, out var local)
                ? JsonSerializer.Deserialize(local, HostJson.Default.StringArray) ?? []
                : shared;
            if (request.Operation != "setProjectAutostart") return current;
            if (LanguageServers.Known(request.Server) is null) throw new ArgumentException("Unknown language server.");
            if (!bool.TryParse(request.Configuration, out var enabled)) throw new ArgumentException("Choose true or false for project autostart.");
            selected = (enabled ? selected.Append(request.Server) : selected.Where(id => id != request.Server))
                .Distinct().Order(StringComparer.Ordinal).ToArray();
            var projects = current.ProjectLanguageAutostart.ToDictionary();
            projects[project] = JsonSerializer.Serialize(selected, HostJson.Default.StringArray);
            return current with { ProjectLanguageAutostart = projects };
        });
        if (request.Operation != "prepareAgent") return new("ready") { Configuration = JsonSerializer.Serialize(selected, HostJson.Default.StringArray) };
        // The project's autostart choices belong to its Default workspace; a created workspace starts a server on its first request or from workspace_create.
        if (workspace != project) return new("ready", "A created workspace starts language servers on demand.");
        // A server the user hid in this project is never started for agents.
        var hidden = HiddenLanguageServers(project);
        selected = [.. selected.Where(id => !hidden.Contains(id))];
        if (!Current.Settings.LspEnabled) return new("disabled", "Code Intelligence is disabled.");
        var starts = agentLanguageStarts;
        await starts.WaitAsync(token);
        try
        {
            foreach (var server in selected)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var result = await Languages.ExecuteAsync(new(workspace, Operation: "status", Server: server, Origin: LanguageOrigins.Config), token);
                    if (result.State is "error" or "stopped")
                        await Languages.ExecuteAsync(new(workspace, Operation: "restart", Server: server,
                            Configuration: WorkspaceLanguage(workspace, server), Origin: LanguageOrigins.Config), token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception error) { System.Diagnostics.Trace.WriteLine("Language server startup: " + error.Message); }
            }
        }
        finally { starts.Release(); }
        return new("ready", "Selected server startup requested; installation and indexing may continue after the agent starts.");
    }

    /// <summary>The server ids the user hid in <paramref name="project"/>'s Code Intelligence pane.</summary>
    internal IReadOnlySet<string> HiddenLanguageServers(string project) =>
        Current.ProjectLanguageHidden.TryGetValue(project, out var json) ? (JsonSerializer.Deserialize(json, HostJson.Default.StringArray) ?? []).ToHashSet(StringComparer.Ordinal) : new HashSet<string>();

    /// <summary>
    /// Reads (<c>projectHidden</c>) or changes (<c>setProjectHidden</c>, <c>Configuration</c> "true" or "false") the servers the user
    /// hid in a project's pane. A personal preference kept in host state, never in the shared <c>language.toml</c>.
    /// </summary>
    internal ValueTask<LanguageResult> ProjectLanguageHiddenAsync(LanguageRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var workspace = Path.TrimEndingDirectorySeparator(Path.GetFullPath(request.Workspace));
        string[] hidden = [];
        Mutate(current =>
        {
            // An unregistered folder is its own project, as the pane treats it.
            var project = current.Workspaces.FirstOrDefault(item => item.Path == workspace)?.ProjectRoot ?? workspace;
            hidden = current.ProjectLanguageHidden.TryGetValue(project, out var json) ? JsonSerializer.Deserialize(json, HostJson.Default.StringArray) ?? [] : [];
            if (request.Operation != "setProjectHidden") return current;
            if (LanguageServers.Known(request.Server) is null) throw new ArgumentException("Unknown language server.");
            if (!bool.TryParse(request.Configuration, out var hide)) throw new ArgumentException("Choose true or false for hiding.");
            hidden = (hide ? hidden.Append(request.Server) : hidden.Where(id => id != request.Server)).Distinct().Order(StringComparer.Ordinal).ToArray();
            var projects = current.ProjectLanguageHidden.ToDictionary();
            if (hidden.Length > 0) projects[project] = JsonSerializer.Serialize(hidden, HostJson.Default.StringArray);
            else projects.Remove(project);
            return current with { ProjectLanguageHidden = projects };
        });
        return ValueTask.FromResult(new LanguageResult("ready") { Configuration = JsonSerializer.Serialize(hidden, HostJson.Default.StringArray) });
    }
}