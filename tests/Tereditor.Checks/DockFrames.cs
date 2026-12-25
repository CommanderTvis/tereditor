using Tereditor.UI.Docking;
using Tereditor.UI.State;

namespace Tereditor.Checks;

/// <summary>
/// The frame the docking and panel checks start from. The default layout has one right pane; these checks need two, with
/// Review shown under Code Intelligence, to move tabs between panes, fold one and read both panels. LayoutChecks covers the default.
/// </summary>
internal static class DockFrames
{
    /// <summary>The tool the upper right pane shows, before Files and Agent.</summary>
    internal const string TopTool = "lsp";

    internal static DockState TwoRightPanes()
    {
        var center = new DockGroup();
        var left = new DockGroup { Region = "left", Tools = [DockState.Tool("projects")] };
        var top = new DockGroup { Region = "right", Tools = [DockState.Tool(TopTool), DockState.Tool("files"), DockState.Tool("agent")], Weight = 1.25 };
        var lower = new DockGroup { Region = "right", Tools = [DockState.Tool(DockState.ReviewTool)] };
        return new() { Center = new() { GroupId = center.Id }, Groups = [center, left, top, lower] };
    }

    /// <summary>The profile in <paramref name="directory"/>; one that was never saved starts with two right panes.</summary>
    internal static ProfileStore Profile(string directory)
    {
        var profile = new ProfileStore(directory);
        if (!File.Exists(Path.Combine(directory, "profile.json"))) profile.Data.Windows[0].Layout = TwoRightPanes();
        return profile;
    }

    /// <summary>Starts the first window with both sides hidden, as a phone does.</summary>
    internal static void HideSides(ProfileStore profile)
    {
        var layout = profile.Data.Windows[0].Layout;
        layout.LeftVisible = layout.RightVisible = false;
    }

    /// <summary>Replaces a live session's frame in one transition, keeping every workspace's tabs in the center.</summary>
    internal static void Install(this LayoutSession session, DockState frame) => session.Geometry(state =>
    {
        var next = frame.Copy();
        var center = next.Center.Leaves().First();
        state.Center = next.Center;
        state.Groups = next.Groups;
        state.LeftVisible = next.LeftVisible; state.RightVisible = next.RightVisible;
        state.LeftWidth = next.LeftWidth; state.RightWidth = next.RightWidth;
        state.SideLimit = next.SideLimit;
        state.ToolRestore.Clear(); state.ToolRestorePositions.Clear();
        foreach (var tool in session.Tools.Where(tool => !next.Groups.Any(group => group.Tools.Any(tab => tab.Id == tool.Id))))
            state.ToolRestore[tool.Id] = "";
        foreach (var view in state.Workspaces.Values)
        {
            var documents = view.Documents.Values.SelectMany(tabs => tabs).Select(tab => tab with { Preview = false }).ToList();
            view.Documents.Clear(); view.Selected.Clear(); view.BeforeToolByTabId.Clear(); view.Panes.Clear();
            if (documents.Count > 0) view.Documents[center] = documents;
            view.FocusedCenter = view.FocusedGroup = center;
        }
    });
}