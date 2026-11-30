using System.Diagnostics.CodeAnalysis;

// Sites the threading gates allow until the slice that changes them removes them (src/Tereditor.Analyzers/SPEC.md).
// Delete an entry together with its site.

// Terminals
[assembly: SuppressMessage("ApiDesign", "RS0030", Scope = "member", Target = "~M:Tereditor.Host.Remote.TerminalRpc.RunAsync(System.Collections.Generic.IAsyncEnumerable{Tereditor.Host.Protocol.TerminalInput},Tereditor.Host.Protocol.CallContext)", Justification = "threading slice pending")]
[assembly: SuppressMessage("ApiDesign", "RS0030", Scope = "member", Target = "~P:Tereditor.Host.Remote.LoopbackServer.BaseUrl", Justification = "threading slice pending")]