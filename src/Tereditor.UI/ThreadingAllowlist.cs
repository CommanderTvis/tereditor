using System.Diagnostics.CodeAnalysis;

// Sites the threading gates allow until the slice that changes them removes them (src/Tereditor.Analyzers/SPEC.md).
// Delete an entry together with its site.

// Workbench switching and project sessions
[assembly: SuppressMessage("Threading", "TDT001", Scope = "member", Target = "~M:Tereditor.UI.WorkbenchWindow.WireEditorLifetime", Justification = "threading slice pending")]
[assembly: SuppressMessage("Threading", "TDT001", Scope = "member", Target = "~M:Tereditor.UI.WorkbenchWindow.DeliverSharedAttachments", Justification = "threading slice pending")]
[assembly: SuppressMessage("Threading", "TDT001", Scope = "member", Target = "~M:Tereditor.UI.WorkbenchWindow.SaveHiddenChips(System.Collections.Generic.IReadOnlyList{System.String})", Justification = "threading slice pending")]
[assembly: SuppressMessage("Threading", "TDT001", Scope = "member", Target = "~M:Tereditor.UI.WorkbenchWindow.ResolveRailDefaults", Justification = "threading slice pending")]
[assembly: SuppressMessage("Threading", "TDT001", Scope = "member", Target = "~M:Tereditor.UI.WorkbenchWindow.RenamePluginDocument(System.String,Tereditor.UI.Docking.DockTab)", Justification = "threading slice pending")]
[assembly: SuppressMessage("Threading", "TDT001", Scope = "member", Target = "~M:Tereditor.UI.WorkbenchWindow.CopyText(System.String,System.String)", Justification = "threading slice pending")]
[assembly: SuppressMessage("Threading", "TDT001", Scope = "member", Target = "~M:Tereditor.UI.WorkbenchWindow.CommitRename", Justification = "threading slice pending")]
[assembly: SuppressMessage("Threading", "TDT001", Scope = "member", Target = "~M:Tereditor.UI.WorkbenchWindow.Prewarm(System.String)", Justification = "threading slice pending")]
[assembly: SuppressMessage("Threading", "TDT001", Scope = "member", Target = "~M:Tereditor.UI.Workbench.LoadHighlighting(System.String)", Justification = "threading slice pending")]

// Terminals
[assembly: SuppressMessage("Threading", "TDT001", Scope = "member", Target = "~M:Tereditor.UI.WorkbenchWindow.RenameTerminal(System.String,Tereditor.UI.Docking.DockTab)", Justification = "threading slice pending")]
[assembly: SuppressMessage("Threading", "TDT001", Scope = "member", Target = "~M:Tereditor.UI.WorkbenchWindow.ShareTerminals(System.String)", Justification = "threading slice pending")]
[assembly: SuppressMessage("Reliability", "CA2008", Scope = "member", Target = "~M:Tereditor.UI.Terminal.TerminalView.InputHold.#ctor(Tereditor.UI.Terminal.TerminalView)", Justification = "threading slice pending")]
[assembly: SuppressMessage("Threading", "TDT001", Scope = "member", Target = "~M:Tereditor.UI.Terminal.TerminalView.PollPassword", Justification = "threading slice pending")]
[assembly: SuppressMessage("Threading", "TDT001", Scope = "member", Target = "~M:Tereditor.UI.Terminal.TerminalView.Start(System.Boolean,System.Boolean,System.Boolean)", Justification = "threading slice pending")]

// Plugin runtime
[assembly: SuppressMessage("ApiDesign", "RS0030", Scope = "member", Target = "~M:Tereditor.UI.Plugins.PluginLoader.MountIsolated(Tereditor.Plugins.Api.PluginRosterEntry,System.Func{Tereditor.Plugins.Api.PluginRosterEntry,System.String,System.Action,System.Threading.CancellationToken,System.Threading.Tasks.Task{Tereditor.Plugins.Api.UI.PluginUIModule}})", Justification = "threading slice pending")]