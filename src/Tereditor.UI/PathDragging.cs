using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

using Tereditor.Host.Abstractions;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.UI;

// Dragging a workspace or project row from the rail carries its absolute host path to a terminal or a chat composer.
public sealed partial class WorkbenchWindow
{
    /// <summary>A dragged rail row's path as the host sees it, and the workbench that owns the rail.</summary>
    internal sealed record WorkspacePathDrag(Workbench Owner, string Path, FileDragSession? Session = null);

    /// <summary>
    /// A format of its own, so no Files tree, license window or other file target mistakes a workspace for a file to move or import.
    /// The text is for other applications.
    /// </summary>
    internal static readonly DataFormat<WorkspacePathDrag> WorkspacePathFormat = DataFormat.CreateInProcessFormat<WorkspacePathDrag>("Tereditor.WorkspacePath");

    internal static DataTransfer CreateWorkspacePathData(WorkspacePathDrag source)
    {
        var item = DataTransferItem.Create(WorkspacePathFormat, source);
        item.SetText(source.Path);
        var data = new DataTransfer();
        data.Add(item);
        return data;
    }

    /// <summary>Starts the platform drag for a rail row; replaceable so checks can observe it instead of entering a native drag loop.</summary>
    internal Func<PointerEventArgs, WorkspacePathDrag, Task>? StartPathDrag { get; set; }

    private const double PathDragDistance = 6;

    /// <summary>
    /// Lets a rail button start a path drag once the pointer moves a few pixels with the left button down; a press and release
    /// stay a click. Returns a check the click handler asks: true once, right after a drag, so the drag does not also open the row.
    /// </summary>
    private Func<bool> WirePathDragSource(Button button, Func<string?> path)
    {
        PointerPressedEventArgs? pressed = null;
        FileDragSession? activeSession = null;
        Point origin = default;
        var dragged = false;
        void Cancel()
        {
            pressed = null;
            activeSession?.End();
            activeSession = null;
        }
        void OnDeactivated(object? sender, EventArgs e) => Cancel();
        void OnKeyDown(object? sender, KeyEventArgs e)
        {
            if (e.Key != Key.Escape || (pressed is null && activeSession is null)) return;
            Cancel();
            e.Handled = true;
        }
        button.AttachedToVisualTree += (_, _) =>
        {
            Deactivated -= OnDeactivated;
            Deactivated += OnDeactivated;
            RemoveHandler(KeyDownEvent, OnKeyDown);
            AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel, handledEventsToo: true);
        };
        button.DetachedFromVisualTree += (_, _) =>
        {
            Deactivated -= OnDeactivated;
            RemoveHandler(KeyDownEvent, OnKeyDown);
            Cancel();
        };
        button.AddHandler(InputElement.PointerPressedEvent, (_, e) =>
        {
            dragged = false;
            Cancel();
            var properties = e.GetCurrentPoint(button).Properties;
            pressed = IsActive && e.Pointer.Type == PointerType.Mouse &&
                properties.PointerUpdateKind == PointerUpdateKind.LeftButtonPressed && properties.IsLeftButtonPressed ? e : null;
            origin = e.GetPosition(button);
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        button.AddHandler(InputElement.PointerReleasedEvent, (_, e) =>
        {
            if (pressed is not null && ReferenceEquals(pressed.Pointer, e.Pointer)) pressed = null;
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        button.PointerCaptureLost += (_, e) =>
        {
            if (pressed is not null && ReferenceEquals(pressed.Pointer, e.Pointer)) pressed = null;
        };
        button.AddHandler(InputElement.PointerMovedEvent, async (_, e) =>
        {
            if (pressed is null || dragged || !ReferenceEquals(e.Pointer, pressed.Pointer)) return;
            if (!IsActive || !button.IsEnabled || !e.GetCurrentPoint(button).Properties.IsLeftButtonPressed)
            {
                pressed = null;
                return;
            }
            var at = e.GetPosition(button);
            if (Math.Abs(at.X - origin.X) < PathDragDistance && Math.Abs(at.Y - origin.Y) < PathDragDistance) return;
            if (path() is not { Length: > 0 } dragPath || !WorkspaceMounted) { pressed = null; return; }
            var trigger = pressed;
            dragged = true; pressed = null;
            var session = new FileDragSession(() => !IsActive);
            activeSession = session;
            try
            {
                var source = new WorkspacePathDrag(workbench, dragPath, session);
                if (StartPathDrag is { } start) await start(trigger, source);
                else
                {
                    using var data = CreateWorkspacePathData(source);
                    await DragDrop.DoDragDropAsync(trigger, data, DragDropEffects.Copy);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception error) { Report(error); }
            finally
            {
                session.End();
                if (ReferenceEquals(activeSession, session)) activeSession = null;
            }
        }, RoutingStrategies.Bubble, handledEventsToo: true);
        return () => { var was = dragged; dragged = false; return was; };
    }

    /// <summary>The host path a drag carries into a terminal or chat: a rail row, or a Files pane entry, both from this workbench.</summary>
    internal string? DraggedHostPath(IDataTransfer data)
    {
        if (data.TryGetValue(WorkspacePathFormat) is { } row)
            return ReferenceEquals(row.Owner, workbench) && row.Session is not { IsLive: false } ? row.Path : null;
        if (data.TryGetValue(WorkspaceFileFormat) is { } file)
            return ReferenceEquals(file.Owner, workbench) && file.Session is not { IsLive: false } ? Path.Combine(file.Root, file.Path) : null;
        return null;
    }

    /// <summary>
    /// A path written for a shell prompt: as is when it holds only plain characters, else quoted. A host path with a drive
    /// letter or UNC prefix is a Windows path, quoted with double quotes (single quotes when it holds <c>$</c> or a backtick, which
    /// PowerShell expands). Null for a path with a control character, which a prompt could take as a line break.
    /// </summary>
    internal static string? ShellQuotePath(string path)
    {
        if (path.Length == 0 || path.Any(char.IsControl)) return null;
        var windows = path.StartsWith(@"\\", StringComparison.Ordinal) || path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '\\' or '/';
        if (windows)
        {
            if (path.All(c => char.IsAsciiLetterOrDigit(c) || c is '\\' or '/' or ':' or '.' or '_' or '-')) return path;
            return path.Any(c => c is '$' or '`') ? "'" + path.Replace("'", "''") + "'" : "\"" + path + "\"";
        }
        if (path.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '.' or '_' or '-' or '+' or ',' or ':' or '@' or '%' or '=')) return path;
        return "'" + path.Replace("'", "'\\''") + "'";
    }

    /// <summary>Lets a plugin document that can take a typed path (a chat) accept dragged workspace and file paths, outlining it while one is over.</summary>
    internal void WirePathDrop(Control document)
    {
        if (document.GetValue(FileDrop.InsertPathProperty) is null || document.GetValue(WirePathDropProperty)) return;
        document.SetValue(WirePathDropProperty, true);
        DragDrop.SetAllowDrop(document, true);
        bool Valid(IDataTransfer data) => WorkspaceMounted && !switchingWorkspace && DraggedHostPath(data) is not null && document.GetValue(FileDrop.InsertPathProperty) is not null;
        document.AddHandler(DragDrop.DragOverEvent, (_, e) =>
        {
            var valid = Valid(e.DataTransfer);
            e.DragEffects = valid ? DragDropEffects.Copy : DragDropEffects.None;
            document.SetValue(FileDrop.ActiveProperty, valid);
            e.Handled = true;
        }, RoutingStrategies.Bubble);
        document.AddHandler(DragDrop.DragLeaveEvent, (_, _) => document.SetValue(FileDrop.ActiveProperty, false));
        document.AddHandler(DragDrop.DropEvent, (_, e) =>
        {
            document.SetValue(FileDrop.ActiveProperty, false);
            if (!Valid(e.DataTransfer) || DraggedHostPath(e.DataTransfer) is not { } path) return;
            e.Handled = true;
            document.GetValue(FileDrop.InsertPathProperty)!(path);
        }, RoutingStrategies.Bubble);
    }

    private static readonly AttachedProperty<bool> WirePathDropProperty = AvaloniaProperty.RegisterAttached<WorkbenchWindow, Control, bool>("PathDropWired");
}