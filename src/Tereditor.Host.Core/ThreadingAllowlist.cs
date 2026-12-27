using System.Diagnostics.CodeAnalysis;

// Sites the threading gates allow until the slice that changes them removes them; src/Tereditor.Analyzers holds the rules.
// Delete an entry together with its site.

// Terminals
[assembly: SuppressMessage("ApiDesign", "RS0030", Scope = "member", Target = "~M:Tereditor.Host.Core.PtyTerminalService.AttachAsync(Tereditor.Host.Abstractions.TerminalAttachRequest,System.Threading.CancellationToken)", Justification = "threading slice pending")]
[assembly: SuppressMessage("ApiDesign", "RS0030", Scope = "member", Target = "~M:Tereditor.Host.Core.PtyTerminalService.Write(Tereditor.Plugins.Api.TerminalRef,System.String)", Justification = "threading slice pending")]
[assembly: SuppressMessage("ApiDesign", "RS0030", Scope = "member", Target = "~M:Tereditor.Host.Core.PtySession.Pump", Justification = "threading slice pending")]
[assembly: SuppressMessage("ApiDesign", "RS0030", Scope = "member", Target = "~M:Tereditor.Host.Core.PtySession.WriteAsync(System.ReadOnlyMemory{System.Byte},System.Threading.CancellationToken)", Justification = "threading slice pending")]
[assembly: SuppressMessage("ApiDesign", "RS0030", Scope = "member", Target = "~M:Tereditor.Host.Core.ConPtySession.Pump", Justification = "threading slice pending")]
[assembly: SuppressMessage("ApiDesign", "RS0030", Scope = "member", Target = "~M:Tereditor.Host.Core.HostedTerminal.Resize(System.Int32,System.Int32,System.Boolean)", Justification = "threading slice pending")]

// Plugin runtime
[assembly: SuppressMessage("ApiDesign", "RS0030", Scope = "member", Target = "~M:Tereditor.Host.Core.Plugins.PluginRuntime.ActivateIsolatedAsync(Tereditor.Host.Core.Plugins.PluginEntry)", Justification = "threading slice pending")]