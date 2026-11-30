using System.Diagnostics.CodeAnalysis;

// Sites the threading gates allow until the slice that changes them removes them (src/Tereditor.Analyzers/SPEC.md).
// Delete an entry together with its site.

// Chat hosts
[assembly: SuppressMessage("ApiDesign", "RS0030", Scope = "member", Target = "~M:Tereditor.Plugins.ClaudeCode.Host.Chat.ClaudeChatSession.SpawnAsync(Tereditor.Plugins.ClaudeCode.Host.Chat.ChatSpawn)", Justification = "threading slice pending")]