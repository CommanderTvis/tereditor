---
id: module-plugin-api
type: module-design
status: active
title: Plugin API — the contract between the host, the app, and a plugin
parent: group-plugins
depends-on: [module-host-abstractions]
references: [submodule-host-plugins, submodule-ui-plugins, module-plugin-ui-kit, submodule-host-terminals, submodule-host-state, submodule-ui-panels]
tags: [plugins]
---

# Plugin API — the contract between the host, the app, and a plugin

Plugins add features to tereditor without building them into every host and window. A plugin can
provide host operations, terminal integrations, settings and UI surfaces. It has a manifest plus
a host half, a UI half, or both. Builtin plugins are compiled into the app and the remote host, and
each can be enabled or disabled without restarting. Separately installed plugins are discovered and
listed; in Developer Mode, each runs in a plugin process of its own as the user's trusted code
([Developer Mode](Security.SPEC.md#developer-mode)), and otherwise it is refused.

```mermaid
flowchart TB
    Feature[Feature needs integration] --> Need{What does it need?}
    Need -->|Only tools for an agent| Tool["Use the agent's own tools or MCP server"]
    Need -->|Host services or terminal lifecycle| Host[Plugin host half]
    Need -->|Workbench panels or commands| UI[Plugin UI half]
    Host --> Both[Combine halves when the feature needs both]
    UI --> Both
```

The host half runs where the project files and shells live; the UI half runs in the app. A remote
connection must preserve that boundary. The API defines what each half may do and how they
communicate; it does not implement the runtimes themselves.

Read [when to use a plugin](#when-something-should-be-a-plugin) and [stability](#stability) first.
The remaining sections are the detailed authoring contract: names, capabilities, lifecycle and
failure rules. Exact signatures belong in the XML documentation and the public-API listings.
The builtin plugins and a check-only fixture plugin exercise these same boundaries.

## Responsibility

Three contract assemblies separate shared vocabulary, host capabilities and UI capabilities.
They contain types and identity helpers, with no runtime of their own. This spec covers all three:
`Tereditor.Plugins.Api`, `Tereditor.Plugins.Api.Host` and `Tereditor.Plugins.Api.UI` have no spec of
their own. The [host runtime](../Tereditor.Host.Core/Plugins.SPEC.md) and
[UI runtime](../Tereditor.UI/Plugins/SPEC.md) connect those contracts to host services, shells,
shared state and the workbench. What an isolated plugin may reach is in the
[plugin security spec](Security.SPEC.md).

| assembly | holds |
| --- | --- |
| `Tereditor.Plugins.Api` | identity and names (`PluginIdentity.cs`, `PluginApi.Generation`), the manifest and categories (`PluginManifest.cs`, `PluginCategories.cs`), roster and agent records (`PluginRoster.cs`), contracts and JSON (`PluginContract.cs`, `PluginJson.cs`), tools (`PluginTool.cs`), crossing attributes (`PluginCrossing.cs`, `isolation-pending.txt`), the shared tool-list call every agent contract merges (`AgentTools.cs`: `AgentToolsContract.Tools`, `ListedTools`), agent launch, install probe and routing (`AgentLaunch.cs`, `AgentInstall.cs`, `AgentRouting.cs`), instruction section values (`InstructionSections.cs`) |
| `Tereditor.Plugins.Api.Host` | `IPluginHostContext` and `PluginHostModule` (`PluginHostContext.cs`), host value types (`PluginHostTypes.cs`), language servers (`LanguageServerTypes.cs`), repo hosting (`RepoHost.cs`), runtimes (`RuntimeTypes.cs`), processes (`ProcessHost.cs`), workspace environment (`WorkspaceEnvironmentEdit.cs`), the known agent executables (`AgentExecutables.cs`), the host's one executable lookup (`ExecutableSearch.cs`) and the generated-instructions file rules (`GeneratedInstructions.cs`) |
| `Tereditor.Plugins.Api.UI` | `IPluginUIContext` and `PluginUIModule` (`PluginUIContext.cs`), registrations and slot/page ids (`PluginUIRegistrations.cs`), UI value types (`PluginUITypes.cs`), the Agent pane (`AgentPane.cs`), the agent roster (`AgentRoster.cs`), repo hosting UI (`RepoHostUI.cs`), and the selection kept for plugin documents (`PluginDocumentSelection.cs`) |

### When something should be a plugin

Existing extension points come first. An agent capability that needs nothing of tereditor is an MCP server or
a tool in the agent's own configuration; it needs no tereditor code. This API covers what such a tool cannot do
on its own: own host methods and channels, mount an HTTP route terminals reach, stamp terminal environment,
observe host lifecycle, hold settings and state, and contribute UI.

The distinction applies per capability, not per feature. A feature whose agent side is already portable can
still own a plugin for everything around it.

### Builtin and external plugins

A builtin plugin lives in this repository, ships inside the app and the remote host, and is updated in the same
commit that changes this contract. An external plugin is owned by someone else, released on their schedule,
and installed by a user.

Both declare the same manifest, receive the same capabilities, and appear in the same roster. Ownership affects
trust and lifecycle only: whether the manifest's default enablement is honored, whether the API generation is
guaranteed to match, and what the user is told they are trusting.

Capability parity is deliberate. Most of the features this contract is measured against are external work, so
a capability restricted to builtin plugins would be unavailable to almost every consumer it has.

External plugins run only in Developer Mode, the user's switch for their own trusted plugins
([Developer Mode](Security.SPEC.md#developer-mode)). The host discovers them and lists them in the roster; while
Developer Mode is off it refuses one that is enabled, with the reason "Turn on Developer Mode in Settings › Plugins to run external
plugins." On, each runs in its own runner process ([Isolated runtime](#isolated-runtime)). Neither the host nor the
app loads an external assembly, so both are free of dynamic code loading and can be published as NativeAOT.

## Stability

This API carries no compatibility promise yet. There is no semantic versioning, no deprecation window, no
shims, and no commitment to keep a capability that stops being used. Any release may rename, reshape, or remove
anything described here, including the UI kit a plugin's UI is built against.

`PluginApi.Generation` records the shape a plugin was built against. It is declared in the manifest
(`ApiGeneration`), incremented with any breaking change, and checked before load. A mismatch is refused and
reported, rather than allowed to half-load and fail somewhere further from the cause. Builtin plugins are
updated alongside it; external plugins are expected to break on upgrade and are told so directly. The refusal
names the plugin, the generation it declares, and the generation the host is on, or it reads as the app quietly
losing features.

Two guarantees do hold. The wire stays versioned per plugin (`WireVersion`), because a remote host and the app
ship independently. Persisted state stays readable across a generation change, because user data is not part
of the API.

### API validation

No stability promise is not the same as no accounting. Every change to the plugin-facing surface has to be
visible in review.

The three API assemblies, the UI kit, the shared agent UI and `Tereditor.Host.Abstractions` run
`Microsoft.CodeAnalysis.PublicApiAnalyzers` against a committed `PublicAPI.Shipped.txt` /
`PublicAPI.Unshipped.txt` pair listing every public symbol with its signature. Because warnings are errors, a
public symbol missing from the listing (RS0016) or a listed symbol that no longer exists (RS0017) fails the
build. Since nothing is shipped under a compatibility promise, every entry lives in `PublicAPI.Unshipped.txt`;
`Shipped` stays empty. `dotnet format analyzers <project> --diagnostics RS0016` rewrites the listing after a
deliberate change.

Specs describe behavior and compatibility policy, not declarations; Markdown is not compared to compiled types.
The reviewer decides whether a listed change is acceptable. One rule is written down for that judgement:
removing a member, narrowing a parameter, or widening a return is a breaking change and has to come with a
generation bump. The checks pin `PluginApi.Generation`'s value, so a breaking change fails them until someone
bumps it deliberately.

## Boundary

- Owns: the contract vocabulary. A plugin declares one `PluginContract` naming its methods, channels, settings
  type and wire version. These assemblies own that shape, the manifest and roster shapes, the naming rules
  below, the tool shape, and the two context interfaces.
- Host and UI entries do not reference each other. Shared vocabulary includes plugin identity, manifests,
  methods, channels, settings, roster state, agent facts and project/workspace metadata.
  Plugins obtain the new-worktree directory from the host, including remote hosts and custom state
  directories, rather than deriving a path beside the checkout.
- Allowed deps: the .NET base library for the root and host entries; the root entry, and Avalonia's `Control`
  types, for the UI entry.
- Forbidden: any `Tereditor.Host.*` or `Tereditor.UI` project, ASP.NET Core, WebSocket RPC or protobuf types,
  Avalonia in the root or host entry, and any runtime beyond identity helpers and name builders
  (`PluginJson`, the registry of generated JSON metadata with its conversions, `PluginTool<T>.RunAsync`,
  `AgentLaunchComposition`, `AgentExecutable.Probe` and `AgentRoster` are the exceptions they need). The UI kit
  is a separate assembly ([SPEC.md](../Tereditor.Plugins.UI.Kit/SPEC.md)), since controls here would make it a
  dependency of every host half.
- Dependents: `Tereditor.Host.Abstractions` references the root entry, because `HostState` carries the roster
  and agent records and `IPluginService` speaks in them. Records here are shared rather than mirrored in
  Abstractions so there is one definition.

### Reference documentation

Every public symbol of the three entries carries an XML doc comment: what it is for a plugin author, the rules
that bind it, and `<param>`/`<returns>`/`<example>` where they earn their place. `GenerateDocumentationFile`
makes a missing comment (CS1591) a build error. This is the one deliberate exception to the low-comment rule in
`AGENTS.md`: the readers are external plugin authors, who read the documentation their editor shows rather than
this spec. The spec stays the design record and the source of every rule; the comments are its per-symbol
reference. The kit is not enrolled in this rule.

### Contract boundaries

`IPluginLogger` and `IPluginUILogger`, and the two `PluginDisposer` delegates, are declared independently with
the same shape rather than shared, since the host and UI entries do not reference each other. The host disposer
returns a `ValueTask` (a toggle awaits it); the UI one is synchronous.

```mermaid
flowchart LR
    subgraph api["the contract"]
        A["Tereditor.Plugins.Api"]
        AH["Tereditor.Plugins.Api.Host"]
        AU["Tereditor.Plugins.Api.UI"]
    end
    K["Tereditor.Plugins.UI.Kit"]
    subgraph hostring["host"]
        HA["Host.Abstractions"]
        HC["Host.Core (runtime in Plugins/)"]
        PBH["builtin plugin host half"]
    end
    subgraph appring["app"]
        UI["Tereditor.UI (runtime in Plugins/)"]
        PBU["builtin plugin UI half"]
    end
    IP["external plugin directory"]
    AH --> A
    AU --> A
    HA --> A
    HC --> HA
    HC --> AH
    HC --> PBH
    HC -.->|"manifest and assets, read only"| IP
    PBH --> AH
    UI --> AU
    UI --> K
    UI --> PBU
    PBU --> AU
    PBU --> K
```

An arrow means "may depend on". There is no edge from a plugin to any `Tereditor.Host.*` or `Tereditor.UI`
project, none between two plugins' host halves, and none from a UI half into the app's state, transport or
workbench.

### Names that are part of the contract

| what | shape |
| --- | --- |
| method and channel | `plugin.<id>.<name>` (`PluginIdentity.MethodName`/`ChannelName`); the generic call carries id and name separately |
| HTTP route | `/plugin/<id>/<subpath>` on the host's loopback HTTP/1.1 server (`PluginIdentity.Route`) |
| side-tool id in a layout | `plugin:<id>:<tool>` (`PluginIdentity.ToolId`/`ParseToolId`) |
| host settings | `HostState.PluginSettings[<id>]`, with `enabled` reserved to core |
| extra plugin roots | `HostState.PluginPaths` |
| host state files | `<stateDir>/plugin-state/<id>/<name>.json` (`PluginIdentity.StateFile`) |
| external plugin on disk | `<stateDir>/plugins/<id>/`, manifest `tereditor-plugin.json` (`PluginManifest.FileName`) |
| client-local preference keys | `plugin:<id>:<key>` (`PluginIdentity.PreferenceKey`), endpoint-qualified, in the profile |
| builtin plugin assets | `plugins/<id>/<assets>` under the app's and the remote host's output directory |
| core roster wire | `HostState.Plugins` on every snapshot; `IPluginService.ListAsync`, `RescanAsync`, `RetryAsync` |

`<stateDir>` is the host state directory: `~/.tereditor` for the app's own host, `TEREDITOR_STATE_DIR` for a
remote host. An id is lowercase alphanumeric with hyphens. For an external plugin it must equal its directory
name, so the id cannot claim more than the user placed there. Code and state live in sibling trees, so
replacing a plugin does not disturb the state it wrote.

## What a plugin is

A plugin is a manifest plus a host half, a UI half, or both. A plugin with no host half is an ordinary case
rather than an exception.

### The manifest

`PluginManifest` is the same fields with two carriers: a builtin plugin constructs the record in code, and an
external plugin ships the same fields as `tereditor-plugin.json`, read with `PluginJson.Options` (camelCase
names and enum values, unknown members refused).

| field | meaning |
| --- | --- |
| `id` | the namespace for every name above; for an external plugin it must equal its directory name |
| `label` | shown in the roster and Settings › Plugins |
| `description` | optional one sentence, shown under the label in Settings |
| `icon` | a Remix Icon name, or `asset:<path>` naming an SVG or PNG under `assets` (builtin language server plugins name the mark Code Intelligence shows); an unknown name falls back to a generic glyph, which keeps the icons-only invariant without admitting arbitrary drawing |
| `category` | optional group Settings › Plugins lists the plugin under. The builtin names are `PluginCategories`: one per language (`C & C++`, `C#`, `CSS`, `Dart`, `Go`, `JavaScript & TypeScript`, `JVM`, `PHP`, `PowerShell`, `Python`, `R`, `Ruby`, `Rust`, `Shell`, `Swift`), then `Environment`, `Code Intelligence` (Code Intelligence and Air Context; the language servers stay with their language), `Agents`, `Model providers`, `Version Control`, `Documents` and `Integrations`, listed in that order (`PluginCategories.Order`); any other name is its own group, sorted after them, and none means `Other`. All the plugins of one language share its category. `PluginCategories.IconOf` names the icon shown before a category's chip: a core kit icon, or `file-type:<name>` (a language's logo) for most languages. The letter languages (`C & C++`, `C#`, `CSS`, `Go`, `JavaScript & TypeScript`, `PHP`, `R`) have none, as their chips already spell the letters. Other names get the puzzle glyph |
| `support` | optional support level; `early` (`PluginSupportLevels.Early`) marks basic support, shown as an "Early support" badge on the plugin's Settings › Plugins card. Absent means fully supported. It travels in the roster (`PluginRosterEntry.Support`) |
| `managedDownload` | for an agent plugin whose program tereditor can download as a pinned copy (Pi and omp, on the Runtimes plugin's Bun). It only states what is possible; nothing downloads until the user asks. It travels in the roster (`PluginRosterEntry.ManagedDownload`) |
| `version` | the plugin's own version, informational |
| `apiGeneration` | refused before load if it does not match `PluginApi.Generation` |
| `wireVersion` | incremented when the plugin's methods or channels change, so a separately shipped half can detect drift |
| `enabledByDefault` | honored for builtin plugins; an external plugin always arrives disabled |
| `headless` | whether the plugin works in headless tereditor, which has no window, terminal or agent of its own: `yes`, `no` or `undeclared` (the default). A builtin must say `yes` or `no`, and a headless host (`HostKind.Headless`) runs only plugins that say `yes`, refusing the rest and their dependents. An external plugin that says nothing is not headless |
| `headlessEnabledByDefault` | optional; replaces `enabledByDefault` on a headless host, so a headless plugin can start on there while a desktop leaves it off |
| `agentRouting` | optional, for an agent plugin: what its model can come from. A list of `accepts` (API kind, how a provider is injected, which credentials it takes: `api-key`, `oauth`) and `ownLogin`. Kinds are `anthropic-messages`, `openai-responses`, `openai-chat`, `google-generative`, `vertex` and `bedrock`; injections are `settings-file`, `config-override` and `models-file`. It is plain data in the roster, so it exists whether or not any plugin reads it. An agent never depends on a plugin that fills it in; tereditor never translates one API kind into another |
| `dependsOn` | other plugins, by id and exact wire version |
| `unavailableOn` | host kinds the plugin cannot run on (`pureWeb`: a host that lives in a browser tab with no operating system under it). A host of a listed kind refuses the plugin before load, naming the kind, and refuses its dependents with it; empty means everywhere. A plugin that needs a shell, a process or a socket lists `pureWeb` |
| `host`, `ui` | relative paths of the two entry assemblies; each holds exactly one public concrete `PluginHostModule` / `PluginUIModule` subclass. An external plugin's are not loaded into the host or the app |
| `assets` | optional directory the host hands the host half (`AssetsDirectory`) and serves to the UI half (`ReadAssetAsync`, W19), for either origin |
| `contributes` | the statically known parts: side tools with label, icon, default side and whether they need Git; file viewers with extensions, names and read strategy |
| `pi` | ThinkRail's agent block; parsed so a shared manifest reads, and ignored, since tereditor has no in-process agent |

`contributes` exists because two rules below need a contribution to be known before any plugin code runs: the
file-open path picks a read strategy while restoring a window's tabs, before plugins activate, and the layout
has to name a side tool in order to render a dormant placeholder. Parts that need code, such as the control or
a finer predicate, are registered by the UI half during activation. A UI half carries its styles as compiled
XAML inside its own assembly, so the manifest has no styles field.

### Delivery

```mermaid
flowchart LR
    subgraph author["what the author writes"]
        MAN["manifest"]
        HOST["host half assembly"]
        UIH["UI half assembly"]
    end
    subgraph b["builtin · in this repository"]
        B1["referenced by Host.Core, listed in its builtin array"]
        B2["referenced by Tereditor.UI, listed in its builtin array"]
    end
    subgraph i["external · installed by the user"]
        I1["manifest read and listed; in Developer Mode run in its own process, else refused"]
    end
    MAN --> B1
    MAN --> I1
    HOST --> B1
    UIH --> B2
```

Both paths hand the halves the same contexts. A builtin plugin is a set of projects (contract, host half, UI
half) under `src/`, with its own `SPEC.md`; its host half may not reference `Tereditor.Host.*`, and its UI half
may not reference `Tereditor.UI`, which project references make checkable rather than conventional. An external
plugin is a directory holding the manifest, the built assemblies with their own dependencies, and any assets.
tereditor reads its manifest and its assets, and never loads its assemblies into the host or the app: its plugin
runner process does. The SDK (`sdk/plugins/Tereditor.Plugin.props`) and the sample (`samples/plugins/hello`, both
halves in one assembly) show how such a directory is built (docs/plugins.md).

### The shared UI runtime

A UI half cannot carry its own copy of Avalonia, the API or the kit, because two copies of an assembly in one
process are two sets of types: a `Control` from the plugin's copy is not a `Control` to the app.

Every builtin UI half is compiled into the app through the builtin array, so it binds to the app's own Avalonia,
API assemblies and kit, and types unify. Nothing loads an assembly into the app at runtime: an external UI half
is not loaded at all; the isolated runtime runs it in a process of its own.

A plugin styles itself with the kit's brushes and fonts (`Ui`), which are what a theme change rewrites. A
plugin that writes literal colors will stop following theme changes, and nothing will report it.

The UI kit is a real assembly, `Tereditor.Plugins.UI.Kit`. It carries the primitives and the heavy shared
pieces: the Markdown renderer, the code editor frame, and the diagram view. It is the single home for the
primitives the app uses, and the app uses them from it, because two copies would drift. The theme catalog
stays in the app; the kit owns the brush tokens a theme writes, which makes the token names a contract
documented in the kit's own spec.

### Trust

Discovery reads one directory, `<stateDir>/plugins`, plus the plugin folders the user added (`HostState.PluginPaths`).
Projects, worktrees, and repository checkouts are never scanned, so a cloned repository cannot place executable code
in a host. A builtin plugin is code in the host process and in the app; an external plugin's code runs in neither,
only in its own runner process.

A discovered plugin is listed in Settings › Plugins as installed and off, with its label, version, any manifest
problems, and its declared contributions. Enabling it with Developer Mode off refuses it with its reason, and nothing
loads. Nothing enables an external plugin automatically, including a project, a settings change from another
client, or an upgrade; nothing turns Developer Mode on but the user.

There is no sandbox yet. A builtin plugin's host half runs in the host process with its privileges and without crash
isolation, and its UI half runs in the app, so a fault can take down the host or the app; it is trusted as part of
the build. An external plugin in Developer Mode is the user's own trusted code: its process runs with the user's
rights, and only a crash or hang is contained, in that process. A plugin the user does not trust is not run until it
can run sandboxed, under the [plugin security spec](Security.SPEC.md).

### Depending on another plugin

One plugin may be built on another: a document format owned by one plugin, consumed by a second. That names one
specific plugin rather than a behavior any provider could supply, and it is ordinarily a dependency across
ownership, external on builtin.

A dependency is declared in the manifest and grants three things.

- Presence and order. A plugin whose dependency is absent, disabled, failed, refused, or at a different wire
  version is refused, and the reason names the dependency. Activation runs dependency-first and disposal
  dependent-first in both runtimes. A cycle is refused at load.
- Types. The dependent may reference the dependency's contract project. For a builtin dependency that is a
  project reference; for an external one it is a copy of the contract the dependent's author vendors, where the
  wire version makes drift visible. Because payloads cross as JSON, two copies of a contract interoperate.
- Calls. The dependent may invoke the dependency's declared methods and subscribe to its channels through
  `Dependency(contract)`. In the app this is the ordinary plugin call path. On the host the runtime dispatches
  in process.

A dependency grants nothing beyond those three. It does not reach the other host half, share objects, or
register into the dependency's surfaces. The grant is wire-level, so it does not cover a synchronous
render-time provider in the app; those are registered into a core slot instead, which is how one plugin's file
icons reach another plugin's file picker without a plugin-to-plugin edge.

A plugin cannot be enabled while a dependency is off, and the Settings toggle offers to enable both. Turning a
dependency off also turns off its dependents, which are named first. Turning it back on re-enables exactly those
that were on before, since the host remembers them as suspended; a dependent the user had off, or switched
themselves meanwhile, is left as the user set it.

Dependencies make one plugin's failure into another's, and a dependency chain is a load-order constraint in a
system that otherwise has none. Two edges are manageable. A third is the point to ask whether the shared part
belongs in core instead.

Where several plugins could satisfy a need, a core contribution point is preferable to a dependency. A feature
that needs an agent to author with, where any agent plugin would do, goes through the launcher registry (W9). A
feature that needs one specific plugin's format declares a dependency. The test is whether the need names a
capability or a particular plugin.

```mermaid
flowchart LR
    DEP["a plugin that owns a format · builtin"]
    USER["a plugin built on it · external"] -->|"declared dependency · one possible owner"| DEP
    USER -.->|"needs an agent · any provider will do"| REG["agent launcher registry in core"]
    AGENT["an agent plugin · external"] -->|"registers a launcher"| REG
```

### Allowed dependencies of a plugin

A host half may depend on the root and host entries, a dependency's contract, and exact-pinned third parties.
Builtin agent plugins may also share a library that is not a plugin (`Agent.Host` for host halves, `Agent.UI` for
UI halves). A host half may not depend on any `Tereditor.Host.*` project, `Tereditor.UI`, or another plugin's host
half. Git goes through `GitAsync`; everything else a host half needs (sockets, files, processes) is ordinary .NET.

A UI half may depend on the root and UI entries, the UI kit, Avalonia, a dependency's contract, and its own
third parties. It may not reach the app's state, transport, workbench or panels. It reaches the app through the
UI context alone, which is what allows it to live outside this repository.

## Enforcement

1. Project references are the boundary. The API projects, the kit and each builtin plugin's projects reference
   only what this spec allows, and `Tereditor.slnx` holds them all, so an illegal edge is a missing reference
   and a build error rather than a review comment.
2. The public-API listings and `GenerateDocumentationFile` (see [API validation](#api-validation)) fail the build
   on an unlisted or undocumented public symbol.
3. The checks pin `PluginApi.Generation`, and assert that an external plugin in a temporary plugin root is
   listed, refused when enabled with its reason while Developer Mode is off, and loads no code into the host or the
   app; with it on, the sample runs in its own process (`--developer-mode`).
4. Plugin checks live in `tests/Tereditor.Checks` beside the other host and UI checks. The fixture plugin's
   projects live under `tests/`, and the checks compose them as a check-only builtin on both sides, so every
   capability path runs as it does for a shipped plugin. The fixture never ships in the app.

## Loading, composition, the enable gate

The runtimes own the mechanics described here: the roster state machine, discovery, activation ids, drain and the
bounded disposer are in the [host runtime spec](../Tereditor.Host.Core/Plugins.SPEC.md), the registry and mounts
in the [UI runtime spec](../Tereditor.UI/Plugins/SPEC.md). This section states what a plugin author can rely on.

Builtin plugins are composed statically in both runtimes: a literal array of host halves in
`Tereditor.Host.Core/Plugins/BuiltinPlugins.cs`, and a literal array of manifest plus UI half in
`Tereditor.UI/Plugins/BuiltinPlugins.cs`.

External plugins are discovered, and run only in Developer Mode. When the host starts, and whenever the plugin
folders change or the user reloads, it lists `<stateDir>/plugins` and every root in `HostState.PluginPaths`
(a root that holds a manifest itself is one plugin, whose id need not match the folder's name), reads each manifest,
and refuses a manifest that does not parse, an id that does not match its directory, or an API generation that
differs. A valid external plugin arrives disabled. Enabling it with Developer Mode off refuses it: a missing or
refused dependency gives that reason first, and otherwise the reason is "Turn on Developer Mode above to run
external plugins." Its switch in Settings › Plugins stays on, and turning it off returns it to disabled. With
Developer Mode on, it runs in its own runner process ([where the isolated runtime stands](#where-the-isolated-runtime-stands)).
No external assembly loads into the host or the app, and the plugin file read serves only the external plugin's assets.

Extra roots are host state rather than a separate file, so they are validated, broadcast, and editable from
Settings like anything else, and a plugin found in one still arrives disabled.

`HostState.PluginSettings[<id>].enabled` is owned by core inside the plugin's own namespace. A settings type may
not declare `enabled`, so there is no second private toggle. Under a roster gate, a plugin-private toggle would
unmount the section the user is standing in.

The host's plugin runtime is created where the host is composed (the app's `App.cs` for its own host,
`RemoteServer.Create` for a remote one, and headless tereditor's `Program.cs`), after the terminal service, the
shared-state store and the loopback server exist, and before the first client can call. Within that window the
order is topological by declared dependency. A throwing activation is caught, the plugin is marked failed, its
dependents are refused with that as the reason, and the host continues. Deactivation is the first step of host
shutdown.

A disabled plugin is inert rather than absent: methods answer `PluginCallError.Disabled`, its route returns
404, environment contributors and tools are skipped, and publishes do nothing. Channels are the exception: a
subscription to a known plugin's channel stays open across disable and enable, so a client never has to notice
a toggle to keep receiving.

Discovery is a read rather than a watch. It runs at host start and on an explicit rescan from Settings, so
installing a plugin needs no restart, but nothing watches the directories: a watcher over executable code would
reload on every partial write.

UI activation runs from the app's plugin runtime once the workbench has its host. Each plugin whose roster row
is active and whose wire version matches is taken from the builtin array and activated; an external row stays
dormant even if a host reports it active. Manifests from the roster are always known, so the tool catalog knows
every plugin tool, active or not, and a disabled plugin's tool can be hidden without its saved slot being lost.

```mermaid
flowchart TB
    boot["host composed"] --> seams["terminal service, shared state, loopback server"]
    seams --> known["builtin array · scan of plugin roots"]
    known --> gen{"API generation matches?"}
    gen -->|no| refused["roster: refused, with the reason"]
    gen -->|yes| dep{"dependencies present, enabled, same wire version?"}
    dep -->|no| refused
    dep -->|yes| ext{"builtin?"}
    ext -->|no, external| dev{"Developer Mode on?"}
    dev -->|no| refused
    dev -->|yes| proc["start its runner process · load both halves there"]
    proc --> act
    ext -->|yes| act["activate, dependencies first"]
    act -->|returned| active["roster: active"]
    act -->|threw| failed["roster: failed · dependents refused"]
    active --> serve["serve clients"]
    failed --> serve
    refused --> serve
```

Teardown runs in reverse: plugins dispose first, and dependents before the plugins they depend on.

Settings › Plugins is a single section in core. It lists every roster row, builtin and external alike, with
label, description, icon, version, origin, support badge, toggle, declared contributions, and the reason for a
failed or refused row. It is the only place a plugin is turned on, and the only place a generation mismatch is
explained.

```mermaid
stateDiagram-v2
    [*] --> known: builtin, in the build · or external, found at start or rescan
    known --> refused: generation mismatch · missing dependency · cycle · unavailable on this host kind · external and enabled
    known --> disabled: enable flag off
    known --> active: enabled and activation returned
    known --> failed: enabled and activation threw
    disabled --> active: toggled on, dependencies first
    active --> disabled: toggled off · a dependency was turned off
    active --> failed: reactivation threw
    failed --> active: retried and activation returned
    failed --> disabled: toggled off
    refused --> disabled: rescan, once the cause is fixed on disk · an external plugin toggled off
```

Every transition is live and publishes the roster. None of them requires a restart, including recovery from
`failed` and from `refused`.

## Enabling and disabling at runtime

Every builtin plugin can be turned on and off while the app runs, with no restart of the host or the app.

### One reconciler, not a toggle handler

Desired state is `HostState.PluginSettings[<id>].enabled` over the set of known manifests. Actual state is what
the runtime currently has activated. A single serialized reconciler converges the two and then publishes the
roster, and every event that can change either side goes through it: host start, a settings change, a dependency
cascade, a retry, and a rescan. Two rapid toggles collapse into one convergence on the final desired state.

### Activation ids

Each activation of a plugin receives a monotonically increasing activation id, unrelated to the API
generation. Every registration and every callback the runtime hands out closes over that id, and anything
arriving from a stale activation is dropped: a late publish from a disposed activation cannot reach a client, and
a timer the plugin forgot to stop cannot resurrect it.

### Disabling, host side

Disabling happens in this order. Routing stops first: methods answer the disabled error, the route returns 404,
publishes become no-ops, environment contributors are skipped for future shells, and the plugin's tools leave the
MCP table. Then in-flight method calls, route requests and tool runs of the current activation drain, bounded by
a timeout after which the runtime proceeds and logs. Then the disposer runs: awaited, bounded, on a toggle; started
and not awaited on host shutdown.

When the user turned the plugin off (the `enabled` setting; not host shutdown, a dependency that went away or a
plugin whose code was removed), the handlers registered with `OnUserDisabled` then run once, after the disposer,
bounded at two minutes each. A plugin that downloads something uses them to delete everything it downloaded and
nothing the user made (sign-ins, keys, settings), with `PluginDownloads.Purge`. A language server plugin gets this
without code of its own (`LanguageServerPlugin` registers the handler).

Persisted state is untouched. The plugin's settings namespace and its state files stay exactly as they were, so
turning a plugin off and on again is not a reset.

### Enabling, host side

Activation runs and its registrations take effect immediately. If activation throws, the row becomes `failed`
with the reason, desired state stays on so the user can see that it is enabled and broken, and the Settings row
offers a retry that triggers another reconcile.

### The app runs the same reconcile

The roster is the contract between the host and the app. The app's runtime treats the roster on each
`HostState` snapshot as desired state, and the set of activated UI halves as actual state. Reconnecting after a
dropped connection is therefore not a special case.

Disabling unmounts a plugin's contributions and drops its registrations. Nothing is unloaded, since every UI
half is compiled into the app, so re-enabling re-activates without loading anything.

Every contribution's control is created by the plugin's factory inside a host control the runtime owns per
plugin and per mount, and removing a plugin removes those host controls, so nothing a plugin created outlives its
mount and no core control holds a plugin control directly.

```mermaid
sequenceDiagram
    participant U as user
    participant S as host state
    participant R as host reconciler
    participant P as plugin host half
    participant APP as app runtime
    U->>S: turn the plugin off
    S->>R: enqueue a reconcile
    R->>P: stop routing · methods, route, publishes, tools
    R->>P: drain in-flight calls, bounded
    R->>P: await the disposer, bounded
    R->>S: publish roster · row is disabled
    S->>APP: snapshot
    APP->>APP: unmount contributions, drop registrations
```

### Open resources when a plugin leaves

A side tool tab of a disabled plugin is hidden everywhere (strip entry, tab, drawer section, catalog menu) and no
placeholder is drawn. It keeps its saved place in the layout, so the frame is not rearranged by a toggle and the
tab returns in that place when the plugin is enabled again. A companion pane collapses. A file tab whose viewer has
gone shows a placeholder offering to open the file as text, because a viewer with a read strategy of none never
had its content read. A request already in flight to a departing plugin fails with the disabled error, which the
runtime treats as expected during teardown rather than surfacing it as a failure.

### What is hot, and what is not

Enabling and disabling are hot for every plugin. Installing, updating or removing an external plugin shows in the
roster after Reload (a rescan), or at once when its folder is added to or removed from the plugin folders. Reload
also restarts a running external plugin whose files changed, so a rebuilt plugin runs its new code; Restart on its
card starts a new process whatever changed. An external plugin's process is a real unload, which builtin plugins never have.

Two things are deliberately not hot. A running shell keeps the environment it was given at start, since there is
no way to restamp a live process, so a plugin's environment contribution reaches only shells started after it.
And a tool call already executing finishes against the activation that started it, which is what the drain step
exists to allow.

## Wire

A plugin declares one `PluginContract`, built with `PluginContract.Create`, that the host half hands to the
runtime: `PluginMethod<TParams, TResult>` and `PluginChannel<TPayload>` values, a settings record type, and a
wire version. A call is typed from the descriptor it names. What the UI half needs at runtime beyond its
descriptors (a channel's kind, its snapshot method, its key fields, and the wire version to check against)
travels on `PluginRosterEntry` (`Channels`, `WireVersion`), built by the host from the contract it has loaded. The
app's runtime reads channel behavior from the roster rather than from a UI half's descriptor, and compares a
builtin UI half's manifest `WireVersion` against the roster's.

Method and channel names are `plugin.<id>.<name>`. A plugin's changes move only its own wire version. A UI half
whose version differs from the host's stays dormant with that as its reason, which matters most when the two
halves can be updated separately.

There is one generic method and one generic stream, not a WebSocket RPC service per plugin: `IPluginService.CallAsync`
(plugin id, method name, params → result) and `IPluginService.SubscribeAsync` (plugin id, channel name, optional
key → payloads). Over WebSocket RPC the params, results and payloads are JSON bytes written with `PluginJson.Options`.
In the app's own host the call is direct, with no serialization, as with every other host service: params and
results stay objects, and `PluginJson.Convert` turns a value into the declared type, passing an instance of
that type through untouched and converting anything else (a JSON element from the wire, or an equivalent
object) through JSON.

A state channel names a snapshot method and its key fields, mapping the channel's scope onto that method's
params (architecture Decision 8): a channel keyed per workspace or per terminal needs a keyed snapshot. The
snapshot method returns either one payload or a list of payloads (for example, all terminal states in a
workspace), enforced by the two `PluginChannel<TPayload>.State` overloads. List snapshots hydrate subscribers one
payload at a time.

```mermaid
sequenceDiagram
    participant P as plugin UI half
    participant H as plugin host half
    P->>H: snapshot method, keyed to this pane's scope
    H-->>P: current state for that key
    P->>H: subscribe to the state channel
    H->>P: push
    H->>P: push
    Note over P,H: reconnect re-reads the snapshot, it is never replayed from a cache
```

An event channel is documented as lossy and has no snapshot. It exists for host-to-client requests that time
out on their own. Plugin channels are never replayed.

### JSON metadata

Every type a plugin exchanges through `PluginJson` is serialized from metadata the `System.Text.Json` source
generator writes at build time, never by reflection, so the host, the remote host and the app can be published
as NativeAOT. A plugin declares a `JsonSerializerContext` naming its types and passes it as the last argument of
`PluginContract.Create`: each method's params and result, each channel's payload and the settings type. A plugin
merging a shared contract's methods passes that contract's context too (the chat plugins pass
`ChatContract.Json`). A host half whose state files or tool parameters live outside the contract project names a
second context as `PluginHostModule.Json`. Nested types need no listing; the generator follows properties,
elements and derived types.

`PluginJson.Options` combines every registered context. Creating a contract registers its contexts, the host
runtime registers `PluginHostModule.Json` when it loads the plugin, and the app registers every builtin
contract's contexts before any UI half runs, since a UI half may read its settings before touching a descriptor.
A context may be registered at any time: the options are rebuilt with it rather than amended, because the
serializer remembers a type it once failed to find. A type no registered context names fails with a
`NotSupportedException` naming it, and contract intake refuses a plugin whose declared types are not covered.
Calls go through `PluginJson.Serialize`, `Deserialize`, `SerializeToElement` and `TypeInfo`, the
`JsonTypeInfo` overloads that need no reflection.

The JSON shape is stable, because settings, state files and the wire cross versions:

- Enums are camelCase strings and numbers are refused. The generator cannot apply a naming policy to an enum, so
  a context names a `PluginJson.EnumConverter<TEnum>` per enum its types reach, in its
  `JsonSourceGenerationOptions.Converters`; an enum without one fails rather than being written as a number.
- Generated deserialization assigns every init-only property in the object initializer, its type's default when
  the member is absent, so an initializer on one never applies. A property with an initializer (a settings
  default, an optional list, a manifest's `dependsOn`) is settable instead.
- `PluginJson.Convert` passes an instance of the declared type through untouched and converts anything else by
  its runtime type, which a context must name. Anonymous objects have no generated metadata and cannot cross;
  logger fields are a string map.
- A tool's input schema is derived from its parameters type's generated metadata; `[Description]` on a property
  is read through the attribute provider the generator emits.

Params are validated at dispatch. Over the wire, validation is strict deserialization into the method's params
record with `PluginJson.Options`: required constructor parameters, nullable annotations and unknown members are
all enforced, and a failure is `PluginCallError.InvalidParams` naming the offending JSON path. In process, the
params are already an instance of the declared type and the type system is the validation. Results and channel
payloads are not validated per message.

`PluginCallException` carries one `PluginCallError` (`Unknown`, `Disabled`, `InvalidParams`, `Failed`) the same
way locally and remotely; a client behaves differently only for `Disabled`, and learns enablement from the
roster.

Core's side of the wire is `IPluginService` in `Host.Abstractions` with its WebSocket RPC contract; the roster,
`PluginSettings`, `PluginPaths`, `TerminalAgents` and `Platform` on `HostState`, with the `plugin-settings` and
`plugin-paths` changes; and the `plugin:` tool ids the layout accepts. Carrying label, icon, and contributions on
the roster is what lets the app list an external plugin and its contributions without loading its code. Status
alone encodes enablement.

A plugin's declared methods have one implementation and two callers: the app, through `IPluginService`, and a
dependent plugin's host half, in process.

```mermaid
flowchart LR
    B["a UI half in the app"] -->|"IPluginService.CallAsync · direct or WebSocket RPC"| REG
    D["a dependent plugin's host half"] -->|"in process"| REG["plugin runtime"]
    REG --> V["convert params to the method's type"]
    V --> H["the plugin's registered handler"]
```

The roster follows hydrate-then-stream. Every `HostState` snapshot carries it, `IPluginService.ListAsync`
reads it at any time, and the host publishes a snapshot after every activation, disposal, and failure. Runtime
status rides the snapshot, not the settings, because a client that never witnessed a toggle still has to be
able to read it.

## Host capabilities

The host context is passed to `PluginHostModule.ActivateAsync`, which may return a disposer. Every registration
is recorded by the runtime and torn down on dispose, so a plugin keeps no cleanup bookkeeping of its own. The
set is closed. Numbers are stable labels that code comments and other specs cite; a gap (H11, H16, H25, H26) is
never reused.

| # | capability |
| --- | --- |
| H1 | register a request method, with validated params and the calling client's key (`Method`) |
| H2 | publish on a declared channel, optionally addressed to one client (`Publish`) |
| H3 | mount an HTTP route under `/plugin/<id>/` on the loopback server, read its base URL (`Route`, `PublicBaseUrl`) |
| H4 | register a tool on the per-terminal MCP surface (`Tool`) |
| H5 | contribute shell environment, computed per terminal (`TerminalEnvironment`); read the full environment a shell for a terminal would get, with every step and contribution applied (`ShellEnvironmentAsync`) |
| H6 | mint and resolve a per-terminal identity token (`TerminalToken`, `TerminalForToken`) |
| H7 | read and write a typed agent record per terminal, persisted, broadcast, dropped on close (`AgentRecord`, `SetAgentRecord`); read a tab's title (`TerminalTitle`); register a source of running agent sessions that are not terminals, such as chats, and list every source's sessions (`AgentSessions`, `ListAgentSessions`) |
| H8 | observe terminal lifecycle: spawned with pid, exited, closed, agent changed; list terminals; map a process to its workspace (`OnTerminal`, `Terminals`, `WorkspaceForProcess`) |
| H9 | offer text, a submit flag, `Program` (run the text as the tab's program) and `Fresh` (the command for Start fresh) when a shell starts again for a tab with an agent record (`RevivePrefill`); the host composes the first text and all flags, delivered with the attachment, and offers it for the user to Resume rather than running it |
| H10 | write into a terminal host-side, bypassing client attachment (`WriteTerminal`); start a terminal's shell with a program before any client shows it, and close it (`StartTerminalAsync`, `CloseTerminalAsync`; Claude Code's agent-team teammates) |
| H12 | read projects and workspaces, watch a workspace, observe lifecycle and filesystem-change batches (`Projects`, `WorkspacesAsync`, `WorkspaceAsync`, `WatchWorkspaceAsync`, `OnWorkspace`, `OnFilesChanged`) |
| H13 | read its own settings namespace and observe changes (`Settings<T>`, `OnSettings<T>`) |
| H14 | read and write namespaced JSON state under the state directory (`ReadState`, `WriteState`) |
| H15 | a logger, its own assets directory, activation and a disposer awaited on a toggle (`Log`, `AssetsDirectory`) |
| H17 | run Git in a project or workspace through the host's bounded runner (`GitAsync`), or list its files as Search does, submodules included (`ListFilesAsync`) |
| H18 | contribute to another plugin's agent launch on the host, and read the active plugins' contributions (`AgentLaunch`, `AgentLaunchContributions`; [below](#agent-launch-contributions-h18-w22)) |
| H19 | its own directory for files under the state directory (`StateDirectory`) |
| H20 | contribute text to the instructions agent plugins give sessions, and read what the host and the enabled plugins contribute (`Prompt` with a `PromptContribution`, `ToolGuidance`, `PromptTexts`, `ToolGuidanceSections`); list and toggle a project's instruction sections (`InstructionSectionsAsync`, `SetInstructionSectionAsync`, `OnInstructionSectionsChanged`) |
| H21 | provide a language server (`LanguageServer` with a `LanguageServerSpec`; `LanguageServerPlugin` is the host half of a plugin that provides only one) and delete what the host downloaded for it (`PurgeLanguageServerDownloadsAsync`); read and change the host's language settings, run the Code Intelligence page's operations and record a server's terms (`LanguageSettingsAsync`, `SetLanguageSettingAsync`, `OnLanguageChanged`, `LanguageCallAsync`, `LanguageTermsAsync`) |
| H22 | own the workspace environment policy (`WorkspaceEnvironment`): the order of steps, the merge of their variables, failure and timeout rules, and the observer of each finished resolution (`OnWorkspaceEnvironment`). One active owner (`Env`); the host resolves before a shell starts, bounded, shared per workspace, kept as the last good result |
| H23 | provide a workspace environment step: edit variables and PATH, run tools through the host (`WorkspaceEnvironmentStep` with `IWorkspaceEnvironmentEdit`), add shell init and report a labeled fact for the chips; the policy (H22), not the step, decides its order. Exactly one step per plugin, which declares `dependsOn` `Env` |
| H24 | provide a repo hosting provider for the remotes it recognizes (`RepoHost` with a `RepoHostProvider`), observe each finished branch status (`OnBranchStatus`), ask core for the checks of commits (`CommitChecksAsync`), list every remote with its owning provider (`RepoHostRemotesAsync`), those of submodules too (`RepoHostSubmoduleRemotesAsync`, `RepoHostFolderAsync`), and run a forge tool with the host's bounds (`RunToolAsync`); [below](#repo-hosting-contributions-h24-w28) |
| H27 | read the host process table, per-process CPU and memory, the running language servers and the owned-process registry, and switch agent-owned process management on or off (`Processes`, an `IProcessHost`, null on a host without one); only the Processes plugin uses it |
| H28 | find a runtime for a program the plugin starts (`ResolveRuntimeAsync`, `BunPathAsync`, `TrackRuntimeProcess`); the status, download, remove, purge and consent members are for the Runtimes for tooling plugin (`RuntimeStatusAsync`, `DownloadRuntimeAsync`, `RemoveRuntimeDownloadAsync`, `PurgeRuntimeDownloadsAsync`, `SetRuntimeConsent`); `OnUserDisabled` and `PluginDownloads.Purge` (see [Disabling](#disabling-host-side)) |
| — | expose exact absolute files outside the worktree for core text editing (`ExternalFiles`, `ReadOnlyExternalFiles`; [below](#external-configuration-files)) |

H11 (send text to an agent session) and H16 (contribute agent extensions and skills) do not exist: tereditor
has no in-process agent. Nor is there a host-side workspace-name suggestion: Start work keeps the generated name
until the launched agent titles its task, and `set_title` names an untouched generated managed workspace once.

H7: `TerminalAgentRecord.LaunchedByUi` is nullable launch provenance: true for a detected UI launch, false for a
detected manual launch, null when unknown. Providers determine it independently of optional prompts or MCP
settings; status-only updates retain it. `Model` and `Effort` keep the latest choices the session reported, for
revival; an absent field in a later report keeps the known value, and a new session does not inherit the previous
session's choices. All three persist and cross WebSocket RPC; older state leaves them unknown.

H20 rules. The host's own text comes first and is gated on its feature (Code Intelligence guidance only while
language services are enabled); then plugins by ascending `Order`, ties in activation order. Ids are
`[a-z0-9._-]` up to 64 characters, unique per plugin; text is at most 16000 characters with no control characters
but line feeds and tabs; a condition (`When`) is evaluated each time the instructions are composed, and one that
throws leaves the text out. `WorkspaceText` appends text computed for the workspace a session starts in, once, when
its instructions are composed (never polled; omitted from workspace-independent text; a throw or out-of-bounds
result adds nothing). `PromptTexts` with a workspace makes the host's Code Intelligence text name that project's
languages with examples on its symbols, without waiting for the workspace's census, and leaves out the project's
disabled sections. A contribution may carry a `Title` and `Description` for the instructions view; its
project-facing id is `plugin.<plugin id>.<id>` (the host's are `core.<id>`). The value types (`InstructionSection`,
`InstructionSectionList`, `InstructionSectionQuery`, `InstructionSectionToggle`, `InstructionSectionsChanged`) live
in the root API so contracts and UI share them. The `.tereditor/instructions.toml` schema is in
[Plugins](../Tereditor.Host.Core/Plugins.SPEC.md#agent-instruction-sections).

H21 rules. A `LanguageServerSpec` carries the server's identity, pins, owned files, configuration, launch and
initialization hooks (`ILanguageServerInstallation`, `ILanguageServerStart`, `ILanguageServerSession`), and
optionally custom requests, server messages, plugin state (`SetState`), a hold on answers (`SetUnavailable`),
named actions (`ActionAsync`) and terms questions (`LanguageServerTerms.Questions`). The host keeps the session,
the protocol, the installation lock and readiness marker, archive and npm installs, executable overrides and the
PATH policy. A server is in the catalog only while its plugin is active; deactivation stops its sessions and keeps
its saved settings. Ids are `[a-z0-9-]` up to 64 characters and unique among active plugins.
`SetLanguageSettingAsync` accepts only `lsp-enabled`, `java-kotlin-provider`, `language-limits`,
`language-server:<id>` and `language-tool:<program>`. Details:
[Workspace language services](../Tereditor.Host.Core/Language/SPEC.md#providers-are-plugins).

H28 rules. `ResolveRuntimeAsync(RuntimeKind.Bun, Uv or Jdk, workspace)` answers the command, the arguments that go
before the package (`x` for Bun, `tool run` for uv), the environment (caches in the host's cache; configuration
files and `.env` in the working directory ignored) and the source, tried in this order: the path the user set, the
verified downloaded copy, then the computer's own. Otherwise it answers "unavailable" with a plain sentence, and
`OfferEnable` when only the Runtimes for tooling plugin is missing. `TrackRuntimeProcess` lets the host stop a
process that runs from the downloaded copy when that copy is removed.

Git is a capability rather than something a plugin spawns for itself, which is the one exception to the rule
that a host half is ordinary .NET code. The host's runner already disables terminal prompts, bounds every child,
and sets `GIT_OPTIONAL_LOCKS=0` so a host read is never mistaken for a repository change by a watcher; a plugin
re-deriving those would reintroduce the loop that rule prevents.

Several things are deliberately absent. There is no whole-host-state read, since no feature reads core's or a
sibling's namespace once settings are namespaced, and reading a sibling's namespace directly would bypass the
declared-dependency rule. There is no raw host state-directory path, since H14 covers persistence and H19 is a
plugin's own file directory. There are no dialog, process, or filesystem wrappers, no generic event bus, and no
core agent-kind framework.

Per-client addressing in H1 and H2 exists for one case: a bridge that reports per-client editor facts and has to
answer the client that owns a terminal. A client key names one app instance connected to the host (the app's
own host has one). Broadcasting such an action to every client assumes their layouts agree, which is not true
under architecture Decision 9. A plugin channel may therefore carry per-client facts as reports tagged with the
reporting client, but never as authority installed on another client, and an action is addressed rather than
broadcast.

A tool is declared once: name, label, description, a parameters record, and a run function receiving the
resolved working directory, the workspace and the owning terminal. The runtime adds it to the per-terminal MCP
table bound to the token owner, deriving the input schema from the parameters record and validating arguments
by strict deserialization.

## UI capabilities

| # | capability |
| --- | --- |
| W1 | request its methods, subscribe to its channels, read a keyed snapshot on subscribe and reconnect (`RequestAsync`, `Subscribe`) |
| W2 | read and write its own settings namespace (`Settings<T>`, `OnSettings<T>`, `UpdateSettingsAsync<T>`) |
| W3 | read a projection: projects, workspaces, active workspace, context project, active editor, applied settings, terminals, shown terminals, per-workspace file revision, roster, host platform; synchronously (`Host`) or observed by selection (`WatchHost`) |
| W4 | contribute a Settings section (`SettingsSection`) |
| W5 | contribute a side tool under `plugin:<id>:<tool>`, declared in the manifest, rendered by the UI half (`SideTool`) |
| W5a | contribute an agent to the core Agent pane (`AgentPane`): chip label and icon, `Usable`, `Owns`/`AgentOf` (which focused tab holds it), `Create`, `ShowTab`, `Focus` (the focused tab of the agent, so the content describes that session), `Retarget`; a plugin that runs agents the user configures lists them with `Agents` (each its own chip, re-read on `Invalidate`), `SelectAgent` (which agent a new content describes) and `AddLabel` (the button the empty pane shows while no agent is set up, opening the plugin's settings section) |
| W6 | contribute an embedded companion pane beside a terminal, and focus it (`Companion`, `FocusCompanion`; optional `Items` and `SelectItem` for the strip, or `ShowsAllItems` when the pane shows them all at once) |
| W7 | register a file viewer: extensions, names and read strategy from the manifest, control and finer predicate from the UI half, optionally handling the open outright (`FileViewer`) |
| W8 | decorate a tab with an icon or adornment (`TabDecoration`) |
| W9 | register an agent launcher, and enumerate registered launchers (`Launcher`, `Launchers`, `OnLaunchersChanged`) |
| W10 | contribute a workspace-level or project-level action (`WorkspaceAction` with `WorkspaceScopedActionRegistration` or `ProjectScopedActionRegistration`; a project-scoped one renders on Project Home) |
| W11 | contribute a terminal accessory row that can write, paste (bracketed where the program asked), say whether input reaches the shell (`AcceptsInput`: not while watching another client's terminal), hold the user's input, read the buffer tail, set key encoding (`TerminalAccessory`); a row tags each chip with `TerminalChips.IdProperty` and declares its kinds with `TerminalChips.KindsProperty`, or the strip's gear cannot hide them |
| W12 | observe editor events; open (optionally bypassing every viewer, `Raw`), close, list, check, save editors; report a selection into the editor-event stream (`Editors`) |
| W13 | open or select a terminal tab, enter a project's Default workspace, ask for a file or folder, show a host path in the file manager when the host is this computer (`OpenTerminalAsync`, `EnterDefaultWorkspaceAsync`, `PickFileAsync`, `RevealLabel`, `RevealAsync`); embed a view of a terminal tab's session in the plugin's own surface, read-only while a tab or another client holds it (`EmbedTerminal`) |
| W14 | read a worktree file's bytes, observe its revision, keep the workspace watched (`ReadFileAsync`, `FileRevision`, `ObserveFileRevision`, `WatchWorkspaceAsync`) |
| W15 | observe reconnection and workspace removal (`OnReconnect`, `OnWorkspaceRemoved`) |
| W16 | reveal a tool by id (`RevealTool`) |
| W17 | contribute a file-icon resolver, consulted wherever core renders a file (`FileIconSlot`), and a document-link resolver, consulted when a rendered document's link is followed (`DocumentLinkSlot`) |
| W18 | scope the Changes panel (`SetDiffScope`) or open a kept continuous commit review (`OpenCommitChanges`), delete a local branch through the app's confirm-and-undo flow (`DeleteBranchAsync`) |
| W19 | read a file under the manifest's declared `assets` directory (`ReadAssetAsync`); a plugin with no assets gets an exception rather than a guessed path |
| W20 | ask for a desktop notification about a terminal that needs the user while the app is away (`NotifyAttention` with an `AttentionNotification`); in-window notices are `Notify` |
| W21 | contribute an action to the context menu of a file and of lines selected in it (`FileAction` with a `FileActionRegistration`; the target names the workspace, path and one-based lines) |
| W22 | the UI-side twin of H18: contribute to and read agent launch contributions, so every launcher, start action and resume of an agent applies them (`AgentLaunch`, `AgentLaunchContributions`) |
| W23 | contribute a section to a named place in one of core's own pages (`SlotSection` with a `SlotSectionRegistration`; places are `UiSlots` ids), show a slot inside the plugin's own page (`SlotView`), and open a core Settings page (`OpenSettings`, `UiPages`; `UiPages.PluginCard(id)` shows Settings, Plugins at one plugin's card) |
| W24 | contribute an item to the trailing end of every window's header, before the connection status and Settings (`HeaderItem` with a `HeaderItemRegistration`), and open a plugin's own Settings section (`OpenSettings(UiPages.PluginSection(id))`) |
| W25 | prompt the user in every window with a notification carrying choices and an optional code-font value; it does not expire and comes down when disposed, dismissed or answered by a closing choice, disables its choices while one runs and shows a failure inline (`Prompt` with a `PluginPrompt`) |
| W26 | contribute an item to the context menu of a terminal tab (`TerminalTabAction` with a `TerminalTabActionRegistration`; the label callback names the terminal's item or `null` to hide it), and put text on the active window's clipboard with a notification (`CopyText`) |
| W27 | register the control for a document scheme the plugin owns (`Document` with a `PluginDocumentRegistration`), open its tabs in the editor area (`OpenDocumentAsync`), learn when a tab goes away (`Closed`), add entries to the tab's context menu (`MenuEntries`, a list of `PluginDocumentMenuEntry`), open a read-only diff of a file against proposed text that is not on disk (`OpenTextDiffAsync`; not a Git diff, not restored with the layout), present an agent launcher's start without a terminal (`AgentLauncher.Open`), and ask for the accessory rows that offer themselves to a workspace without a terminal (`TerminalAccessoryRegistration.ForWorkspace`, `WorkspaceChips`) |
| W28 | contribute a repo hosting provider's UI (`RepoHostUI` with a `RepoHostUIRegistration`) over the window's `IRepoHostSurface`; embed the active provider's review section (`RepoHostReviewSection`) and open a provider's link in its own tab (`OpenRepoHostLinkAsync`); [below](#repo-hosting-contributions-h24-w28) |
| W29 | contribute keymap actions: an id (namespaced by the plugin), a title, a plugin-chosen group, default chords for macOS and other platforms, and the command to run (`KeymapAction` with `KeymapActionRegistration`); bindable in Settings › Keymap, conflict-checked, stored per keymap preset, removed from the live keymap when the plugin is disabled but kept in presets |
| — | turn on Runtimes for tooling and download one runtime because the user pressed a button, which is the consent (`TurnOnRuntimeAsync`) |

W27. `MenuEntries` adds entries to the context menu of the tabs of that registration's scheme, and of no other
scheme: one group after Close and Rename, behind a separator, in list order, each with a label, an optional icon,
and optional `Visible` (hides the entry) and `Enabled` (grays it out) predicates over the document's
`PluginDocumentProps`. Core reads the predicates as the menu opens, from in-memory facts only; a predicate that
throws hides or disables its entry. Choosing an entry runs its `Run` off the UI thread with the document's
identity, and a failure is reported against the plugin. There are no submenus and no checkable items. `Closed`
runs once per document, on the UI thread, when its tab leaves the layout (closed by the user, its group removed,
or its window closed); a plugin deactivation or a workspace switch that only unmounts the control does not run
it. `AgentLauncher.Open` is consulted first by the Create-workspace and Project Home starts with the options the
terminal command would have received; `false` falls back to the terminal command.

W24. Core's `PluginHeaderItems` follows the registry like a slot, so a disabled plugin leaves no item; the item
hides itself while it has nothing to show and reads its data from the plugin's channels. A compact (phone)
workbench shows no header items.

W23. The places are `core:code-intelligence-settings` and `core:workspace-languages` (`UiSlots`, created with the
page's workspace id) and `core:model-source:<agent id>` (`UiSlots.ModelSource`). A slot section exists only while
its plugin is enabled: core's `PluginSlot` follows the registry, so a disabled plugin leaves no section and no
placeholder, and enabling adds it without reopening the page. Core rebuilds a section only when the set of
contributing registrations changes. `SlotView(slot, workspaceId, emptyHint)` is the reading side for a plugin's
own page: a plain control that shows the sections plugins contribute to a slot, follows the registry, and shows
`emptyHint` while none is there. An agent's settings page embeds `UiSlots.ModelSourceView(context, agentId)`, with
`UiSlots.ModelSourceHint` for when no plugin supplies model providers. The plugin that does (Model providers)
contributes one section per agent; the agent never knows which plugin that is, and with none on, its page gains
only the hint line. Model source is the first setting of every agent page, right below its heading.

W26. Core reads the label callback, from in-memory facts only, each time a terminal tab's menu opens (tab
strips, rails and the Projects list; a phone has no tab menu), so an item appears and vanishes with the fact it
depends on; a terminal that gets no label shows no item and no gap. `CopyText` uses the window's clipboard, which
is the platform's own on desktop, Android and Browser, and reports a failed write as a toast.

W21. The label callback is the predicate, so an action can be withheld per target and worded for what it would
act on; core reads it as each menu opens.

W20. The plugin states what happened (terminal, headline, body, and an optional `StillNeeded` predicate); core
owns every notification decision: the host's master toggle, the focused-window rule, the collection window,
delivery, and routing the click back to the terminal's workspace and tab
([the app runtime](../Tereditor.UI/Plugins/SPEC.md)).

W17. No builtin plugin registers a file-icon resolver; core's generic glyph is the fallback when none answers.
No builtin registers a document-link resolver either.

Chat is not part of this API: the chat modes are plugins over a shared chat contract
([Chat](../Tereditor.Plugins.Chat/SPEC.md)), not a core surface.

Some contributions are excluded. There is no state-slice contribution, since a plugin owns its own state.
There are no plugin center-tab kinds beyond W27 documents. There are no layout-mode, drop-target or
group-metadata contributions, because layout modes stay in the app. Viewer and decoration ordering is
registration order, first non-null wins. A disabled plugin's tool tab is hidden but keeps its slot. No
layout-arrangement verb is offered at all (architecture Decision 5). W3 is a read projection rather than the
app's state: no raw file-change map, which W14 covers, and no actions bag.

W5 needs a catalog seam rather than just an id pattern. Tool name, default side, icon and restore order are
closed in `DockState`/`DockGroups`, and the docking layer may not reference features. The catalog is therefore
an input of the layout, threaded through name lookup, tool-tab construction, the unplaced-tool menus, and tool
restore, and built by the workbench from core's tools plus the roster's declared side tools. Without it a
`plugin:` id validates, renders an empty name, and never appears in a reveal menu.

Tool controls and workspace actions are retained per window and workspace. An optional W5 `Retarget` callback
reuses one control for another workspace: on true the control shows the new workspace's state and none of the
old one's (in-flight work canceled or rejected by a generation or workspace check, unsaved drafts dropped,
subscriptions still registered once); returning false leaves it unchanged and the host builds a separate
instance. Plugin removal, project/workspace closure, appearance changes and window closure release retained
controls.

Editor events come from one emitter in the app's plugin runtime, fed by the Scintilla editor and the Markdown
preview, so nothing in the editor needs to know an IDE bridge exists.

`Editors.OpenAsync` accepts a JSON `KeyPath` to reveal a declaration in the editor's current contents. It takes
precedence over `Line`; an unresolved key opens at the top. The editor owns resolution so unsaved changes cannot
make a plugin's cached line number stale. `Raw` bypasses the viewer dispatch entirely, for a plugin whose own
viewer needs an escape hatch back to the file's text. `Editors.ReportSelection` feeds a selection into the same
stream the editor and the preview report through, so a plugin's own rendered document reaches an IDE bridge the
same way selecting code does; `PluginDocumentSelection` keeps that selection per workspace for integrations whose
editor list does not hold it.

### Shapes of UI contributions

- A component is a factory returning a new `Control` per mount (`Func<…, Control>`), because an Avalonia control
  has one parent. The runtime places it in a host control it owns per plugin and per mount.
- An icon is an icon name (a Remix name or `asset:<path>`), resolved like the manifest's, because a single control
  instance cannot appear in several places. Launchers additionally offer `CreateIcon(size, color)` for consumers
  in another plugin: its factory retains the owning plugin's asset reader and returns a fresh control at the
  requested size and tint.
- A reactive read is a synchronous read plus an observer returning `IDisposable`, or a predicate the runtime
  re-evaluates on `Invalidate()`. Launcher observers also fire on invalidation so availability and model reads
  remain current.
- File and asset access are byte reads (`ReadFileAsync`, `ReadAssetAsync`), not URLs.
- A settings update is `UpdateSettingsAsync<T>(settings)`, merged field by field into the namespace.

## Settings, persistence, client-local state

`HostState.PluginSettings` is merged per namespace, two levels deep: a `plugin-settings` change touches only
its own id, merging its JSON object's members into that namespace, and an empty value resets the namespace.
The whole-map update would delete every other plugin's namespace, reset their enablement to manifest defaults,
and make the host dispose them. A check writes two namespaces in sequence and asserts that both survive.

Each touched namespace is validated against its plugin's settings type with defaults filled before it is
persisted and broadcast. An invalid namespace rejects the whole change batch, matching the existing
all-or-nothing rule. An invalid namespace found when the store loads falls back to defaults with one warning.
A namespace for a plugin whose host half has not loaded yet is stored unvalidated and validated from its next
write.

The app never writes settings locally. A change is sent and the value changes when the snapshot carrying it
arrives, so the initiating client converges like any other. Only the writing context reads its own write before
then, so that its next whole-record write keeps it ([app seam](../Tereditor.UI/Plugins/SPEC.md)).

Host persistence is namespaced under the state directory and survives the plugin being replaced. Facts scoped to
a terminal live in its agent record instead, so the shell's lifecycle stays with core.

Client-local preferences live in the profile under an endpoint-qualified key. Companion visibility is
per-window view state (architecture Decision 9). Nothing plugin-local crosses the wire.

Persisted layout tolerates unknown values. Tool-id validation accepts the `plugin:` pattern, and a tab naming a
tool from a plugin the user has since removed keeps its slot, hidden, rather than invalidating the layout.

## Isolated runtime

How an external plugin runs apart from tereditor's processes: the two runtimes behind one API, the channel and
runner, the rules for calls across the boundary and the UI protocol. What the sandbox and the grants allow is in
the [plugin security spec](Security.SPEC.md). The projects that implement it have their own specs:
[channel](../Tereditor.Plugins.Isolation/SPEC.md), [runner](../Tereditor.Plugins.Runner/SPEC.md),
[generator](../Tereditor.Plugins.Isolation.Generator/SPEC.md) and [trusted UI side](../Tereditor.Plugins.Isolation.UI/SPEC.md).

### One API, two runtimes

The API above has two implementations behind the same types, the way core services have a direct path in the
app's own host and a WebSocket RPC path for a remote one.

| | trusted runtime | isolated runtime |
| --- | --- | --- |
| who | builtin plugins | every external plugin |
| where | compiled into the host and the app | one sandboxed process per plugin on the host, holding both halves and serving every client |
| API calls | direct objects, no serialization | generated proxies over the plugin's channel |
| computer access | ordinary .NET | only granted capabilities, through the broker |
| UI | the plugin's controls in the app's visual tree | Avalonia in the plugin's process on the host, shown by every connected client from streamed pixel tiles |
| unload | not unloaded | the process exits |

Builtin plugins pay nothing for the isolated runtime. Trust follows ownership; there is no setting that moves an
external plugin into the trusted runtime. A builtin plugin can also run in the isolated runtime, so the checks
can exercise the proxies, the broker and the remote UI with real plugins rather than only the fixture.

```mermaid
flowchart LR
    subgraph app["app · NativeAOT · trusted"]
        W["workbench"]
        BU["builtin UI halves"]
        RS["remote surfaces"]
    end
    subgraph host["host · NativeAOT · trusted"]
        R["plugin runtime"]
        BH["builtin host halves"]
        BR["broker · grants · audit"]
    end
    subgraph pp["plugin process · JIT · sandboxed, the plugin's grants"]
        UI["external UI half · Avalonia · kit"]
        HH["external host half"]
    end
    W --- BU
    W --- RS
    RS <-->|"pixel tiles · input · accessibility"| UI
    UI <-->|"plugin methods and channels"| R
    HH <-->|"API calls"| BR
    BR --- R
    R --- BH
```

### The host and the app are NativeAOT

No external code loads into tereditor's own processes, so nothing in them needs dynamic assembly loading. The
host, the remote host, the desktop app and headless tereditor are published as NativeAOT binaries. How they are
built, packaged and checked is in [Building](../../docs/develop/building.md#nativeaot) and the
[scripts spec](../../scripts/SPEC.md#nativeaot-packages).

Builtin plugins are bundled, not loaded. They are project references composed by the literal builtin arrays in
both runtimes, so the AOT compiler sees them like any other code in the binary. The plugin load context and
loading by path live only in the plugin runner.

The plugin runner is the only JIT process. It is meant to ship with a self-contained .NET runtime beside
tereditor's binaries, with the shared assemblies (the API, Avalonia, SkiaSharp, the kit, and the shared chat
contract and view, `Tereditor.Plugins.Chat` and `Tereditor.Plugins.Chat.UI`, so an external agent plugin can offer
the shared chat mode) precompiled with ReadyToRun. Today it is framework-dependent: a build of the desktop app, the remote host
or headless tereditor stages it at `plugin-runner/` beside the program (`Tereditor.Plugins.Runner/Stage.targets`), a
publish does so with `TereditorPluginRunner=true` (the `native` task passes it; on macOS it stays beside the bundle,
outside its signature), and the host starts it on the .NET runtime it finds (`PluginRunnerLocation`: `DOTNET_ROOT`, this process's
runtime when it is not NativeAOT, then the usual install locations; `TEREDITOR_PLUGIN_RUNNER` names another runner).
Packages do not ship it yet.

What AOT asks of code that crosses the boundary or is serialized:

- Every serialized type is described at build time ([JSON metadata](#json-metadata)): plugin method and channel
  payloads, settings, state, and the manifest.
- The input schema of a builtin tool is derived from its parameters record's generated metadata; only a property's
  `[Description]` is read, through the attribute provider the generator emits.
- The proxies and the dispatcher are generated (see [Calls across the boundary](#calls-across-the-boundary)).

### The host is the source of truth

The host decides which plugins exist. The roster on every `HostState` snapshot is the only list: the builtin
plugins it knows, the external plugins it discovered and the state of each. A client keeps no list of its own and
no plugin-specific configuration.

- A builtin UI half is compiled into the client. The roster names it; a client that does not contain it keeps it
  dormant with that reason.
- An external UI half is not delivered to the client at all. The host runs it and streams its surface, so the
  client needs no plugin assembly, no loading and no matching API generation.
- Discovery, enablement, grants, failure and the audit log live in host state. Every client sees the same
  roster and the same reasons.

Hosts that cannot sandbox run no external plugins. A host that lives in a browser tab (`pureWeb`, the playground)
has no external plugins at all: discovery is off, the roster lists builtin plugins only, and nothing offers an
install. Headless tereditor has no client, so an external plugin there runs its host half only
([Headless tereditor](Security.SPEC.md#headless-tereditor)).

### The channel and the runner process

`Tereditor.Plugins.Isolation` implements these rules and `Tereditor.PluginRunner` is the process; shipping hosts run
external plugins through them in Developer Mode ([below](#where-the-isolated-runtime-stands)), and no sandbox is
applied yet. The channel protocol is versioned (`IsoProtocol.Version`, 2 since the host half crossed); a runner that
speaks another version, or was generated from other member tables, is refused.

- The channel is a Unix stream socket pair, the runner's end placed at descriptor 3, or on Windows one named pipe
  with a random name, one instance and an access list for the current user, which the host creates and connects
  end to end before it passes the client handle to the runner (`--channel <handle>`). The runner never opens a pipe
  by name.
- Frames are a 4-byte little-endian length and an `IsoFrame` in the same generated protobuf codec as the RPC
  (`Tereditor.Wire`), at most 4 MiB each. The host allocates odd call ids and the runner even ones. A call gets a
  reply or a fault, can be canceled, and can carry a deadline that both sides enforce. One-ways run one at a time in
  arrival order. A stream sends at most 16 items ahead of the reader's credit. Objects lent across are handles; a
  released or revoked handle answers `Released` or `Denied` with its permission, and only an id never lent on that
  connection is a violation. A runner queues at most 1,024 frames or 32 MiB. The host cuts off a runner that stops
  reading: past 1,024 queued frames once the runner has left one frame untaken for 15 seconds, and at 65,536 frames or
  32 MiB in any case. How fast the host sends is never the runner's fault: a burst of input waits in the queue, and a
  runner takes one-ways faster than it runs them without ending the channel. The host does end it for a runner that
  has more than 1,024 one-ways waiting to run.
- Descriptors travel with a frame as SCM_RIGHTS on Unix; on Windows the host duplicates a handle into the runner,
  which holds no handle to the host and so cannot send one. Any descriptor the host receives is closed as it
  arrives, even inside a frame that never completes, so a runner cannot fill the host's descriptor table. The runner
  holds at most two frames' worth (the frame it is reading and the first byte of the next) and ends the channel past
  that. A descriptor from the runner, a misnumbered call, a call or release on a never-lent handle, an answer to a
  call never made, a malformed or oversized frame, an out-of-turn handshake frame or a stream past its credit ends
  the channel as a protocol violation, and the host kills the runner.
- The handshake is the runner's `Hello` (protocol version, pid, mode, the member tables' hash), the host's `Init`
  and the runner's `Ready`. A runner that speaks another protocol version is refused.
- The runner is started with a raw spawn, not `Process.Start`, which can neither place a descriptor nor keep a handle
  out of every other child: `posix_spawn` with its own session (no controlling terminal; its pid names the group a
  kill takes down), or `CreateProcess` with an explicit handle list, suspended until it is in a job that dies with
  the host. It gets an environment built from scratch (home and temporary directories of its own,
  `DOTNET_EnableDiagnostics=0`, `LANG`, a minimal `PATH`), standard input from the null device, and one pipe for
  standard output and error that the host reads into the plugin log at most 64 KiB/s, dropping and counting the
  rest.
- The exit is observed by a thread that waits for it (`waitid` without reaping, then `waitpid`; on Windows the
  process handle), so a kill never reaches a recycled pid and the runner is reaped exactly once, also while .NET
  reaps its own children. On Unix that thread kills the runner's process group before it reaps the runner, while
  the zombie still holds the group's id, so everything still in that group dies with the runner, even when it exits
  on its own. A child that starts its own session or group escapes this until the Linux sandbox denies `setsid`
  and `setpgid` (pending). On Windows the job takes every process the runner started when the host closes it. The
  runner exits when its channel ends.
- What the runner inherits: on macOS only the descriptors the spawn places (`POSIX_SPAWN_CLOEXEC_DEFAULT`); on Linux
  everything above descriptor 3 is closed where glibc has `posix_spawn_file_actions_addclosefrom_np` (2.34 and
  later, so the packages' 2.35 baseline has it); on Windows only the handle list. On macOS a socket pair cannot be
  created close-on-exec, and on Windows the three listed handles are inheritable while the process is created, so
  a `Process.Start` on another thread in that instant could inherit them. The runner's end arrives inheritable, so
  the runner marks it close-on-exec as it starts (ioctl `FIOCLEX`, because `fcntl` would pass the flag as a
  variadic argument, which Apple's arm64 calling convention reads from elsewhere) or clears the pipe handle's
  inherit flag, and a process the runner starts does not hold the channel.

`--plugin-channel` checks all of this against the real runner, framework-dependent from the checks' build: in the
smoke gate on Linux, and as its own step in the Windows and macOS CI jobs. It asserts that the runner inherits no
host handle, that a process the runner starts does not hold the channel, that the host closes a runner's
descriptor before its frame completes, that a child the runner started dies with it, that its standard input is at
end of file and its output reaches the log, and that no runner is left behind, not even as a zombie. The Windows
half is compiled on every platform but first runs in CI.

A plugin process that crashes or exits marks its plugin `failed` with the reason, and retry starts a new process.
Disabling a plugin ends its process after the drain, which is the real unload builtin plugins never have.
Memory and CPU limits per process are pending (unconfirmed: rlimits in the Linux sandbox, job objects on Windows,
none yet on macOS).

### Where the isolated runtime stands

An external plugin runs isolated in Developer Mode, with a host half, a UI half or both (`--developer-mode` with the
sample, `--plugin-isolated-ui` with the UI-only outsider fixture). Every shipping composition sets the host's seam
(`PluginHostSeams.Isolation`, from `PluginRunnerLocation.Seam()`, which requires no sandbox) in `App.cs`,
`RemoteServer.Create` and headless tereditor's `Program.cs`, and the app's (`Workbench.IsolatedPlugins`) in `App.cs`.

- With Developer Mode on, an enabled external plugin is not refused. Refusals remain, each with its reason:
  Developer Mode off, no seam (the browser's host), no runner, no .NET runtime for it, a seam that requires a
  sandbox (none is applied yet), a manifest with neither half, and a host that keeps no files.
- The host starts one runner in `plugin` mode for the plugin. The runner loads both halves into one
  `AssemblyLoadContext` before it answers `Ready` (both may be the same assembly): the assemblies the runner ships
  (the framework, the API, the kit, the chat contract, Avalonia) are shared, and everything else comes from the
  plugin's directory, copied without its assets into the plugin's temporary directory first, so a rebuild of a running
  plugin never meets a locked or mapped file and a restart loads the files as they are then. An assembly it cannot
  load fails the plugin with that reason.
- The host half. The host asks the runner for the contract as names (`DescribeHost`: wire version, methods, and each
  channel's kind, snapshot and key) and builds a stand-in contract over JSON (`IsolatedHostModule`), so dispatch,
  the roster's channels and contract intake work as for a builtin. It then activates the half (`ActivateHost`, with
  the settings), which answers the method handlers and tools it registered; later registrations arrive as one-ways.
  A call reaches the handler in the process (`CallMethod`) with a deadline of 60 seconds (`PluginIsolation.MethodTimeout`),
  past which the caller gets an error and the plugin goes on; the plugin's own types validate the params there, and
  their refusal answers `InvalidParams`. A tool's schema is made in the process from its parameters' type and its runs
  go there (`RunTool`). A publish is a one-way the host publishes as the plugin's own (`Publish`). Settings changes
  reach the process (`HostSettings`) and its observers; the host stores the namespace unvalidated, since it has no
  type for it. State files, the directories, the id and the log are the process's own (`LocalInRunner`). On
  disable, restart or shutdown the host runs the half's disposer in the process, bounded, then ends the process.
- The UI half's `RequestAsync` and `Subscribe` reach its own host half in the same process, as the client whose
  context it runs on; a state channel's snapshot comes first, and pushes arrive on the UI thread. A plugin with only a
  host half registers nothing in a client.
- Each client context is a handle the host lends the runner. Activating the UI half on it answers what `Activate`
  registered, in order, in the reply, so the client replays the registrations at once with its activation guard
  open. The client records them in its registry as it does a builtin's. A factory the client calls answers a remote
  surface, and the plugin's factory runs only when the host opens that surface ([UI halves](#ui-halves)).
- The plugin's settings are mirrored into its process when the context opens and whenever they change, and the
  client brings the mirror up to date before it answers any call, so a plugin that awaited `UpdateSettingsAsync`
  reads what it wrote. `Host()`, `WatchHost` and preference reads are not mirrored yet: they throw.
- The host checks what the plugin sends a client: the call must name a context it lent, its arguments must be under
  256 Ki characters, an activation registers at most 1,024 things, and a client that leaves 1,024 calls unread loses
  its session. The host passes a remote client's calls on at once, so that client holds the same cap itself,
  counting the calls its app has not read yet: one more ends its session with the reason and closes it on the host.
  The client replays an activation without waiting: a replayed call that would wait fails the activation instead of
  holding its UI thread. The client's generated dispatcher checks the member against the UI member table and the
  arguments against the API. The host checks only the host half of the runner's tables hash; the client refuses a
  runner whose UI table differs from its own. The host's own copy of the UI table, so that a remote client parses
  only checked messages, is pending.
- A remote client reaches a session over WebSocket RPC (`IPluginRpc.SurfaceAsync`, protocol 19,
  `HostProtocol.IsolatedSurfaces`): one call per client and plugin carries the plugin's calls on the client's
  context, the client's answers and callbacks, and every surface's messages. Each client's session is its own
  context and its own top-levels in the plugin's one process, with its own keyboard focus, so one client's input and
  views never move another's. No frame message of the call passes 1 MiB: the host splits a frame message into
  several, its moves in the first. Other messages are bounded by the channel's caps. A surface has one frame in
  flight until the client draws and acknowledges it, so with 32 KiB chunks a terminal on the same connection waits
  behind at most one such message per surface. The client holds every frame to the same caps again. A call that
  drops leaves the session waiting 20 seconds for the client: the client resumes it with the token the host gave it,
  each side sends again the numbered messages the other did not acknowledge (frames are not numbered), and every
  surface repaints from a keyframe, so the plugin's views keep their state. Past the grace the host ends the
  session, and the client opens a new one. A client that closes ends its session alone.
- Surfaces (`--plugin-surface`, `--plugin-surface-remote`). The runner runs the plugin's code on the UI thread of
  tereditor's remote platform backend, drawn by Skia's CPU raster. Each surface is the factory's control in its own
  top-level, one per client and mount, at the size and scale the client pushes, transparent where the plugin draws
  nothing. When the client has taken the last frame, the runner renders, diffs against what the client holds in
  64-pixel tiles and sends the changed tiles; scrolling seen since the last frame goes first as moves, which both
  ends apply the same way. Messages from the client are applied one at a time in arrival order. The host holds a
  surface's messages until the runner has shown it. Render timing and the backend are in the
  [runner spec](../Tereditor.Plugins.Runner/SPEC.md).
- Tiles are lossless: one color is 4 bytes, anything else is QOI without its header.
- Shared frames. A client in the host's own process (the app's own host; `PluginRuntime.Local`) takes frames through
  shared memory instead (`--plugin-shared-frames`). For each top-level at each size the runner asks the host for a
  buffer (`surface.buffer`); the host makes it, an unnamed file of three slots of one whole BGRA frame each (unlinked at
  once on Unix, under `/dev/shm` on Linux; deleted on close on Windows), and lends its descriptor with the answer, so the
  runner never sends one. The runner draws the frame into the next slot and sends a frame message naming the slot, with
  its damage as tiles that carry no bytes and no moves. The host holds it to the same caps, checks the slot and the size
  against a buffer it made, and hands the client the frame with the buffer (`SurfaceSharedFrame`), holding the mapping
  for it (`SharedFrameBuffer.Acquire`). The client copies nothing: it holds the slot (`SharedSlot`, one more hold on the
  mapping) and its renderer draws the slot's memory as an image (`SKImage.FromPixels`) in a custom draw operation that holds
  it too, so a mapping goes only when the host, the frame shown and every draw operation the renderer may still run let
  go, and a resize or an ended session never unmaps memory being drawn. Where the canvas maps one frame pixel to one device
  pixel the slot is drawn at a whole device pixel without filtering, so text is sharp at every scale even when the surface
  sits between device pixels; a frame of the scale before a change is scaled smoothly to its size until the frame of the
  new scale comes. Only the UI thread, which records the draws, swaps or lets go of the slot shown; the pump only sets the
  next one. A frame's ack goes once the renderer drew the frame before it (or after 100 ms when nothing draws it, as for a
  covered view): the plugin renders the next frame while one waits for the display, so frames follow the renderer's pace
  (in the headless checks the plugin's rate equals the app's render rate), and a slot, written again only after two later
  frames were acknowledged, is no longer drawn by then while the renderer keeps up; an ack after the 100 ms without a
  draw can let a slow renderer draw a slot being rewritten (a torn frame, never unmapped memory). A resize makes a new buffer, the one before
  is kept while a frame of its size may be in flight, and a closed popup, a closed surface or an ended session releases
  its buffers. A host that offers no buffer (a remote client's session) refuses, and the runner sends tiles; so does a
  runner that is still waiting for its buffer. The runner names the kinds of buffer it can draw into (`Kinds`, its
  preference first; none means CPU pixels) and the host makes the first it can (`SharedFrameBuffer.Choose`), else refuses:
  only `SharedFrameBuffer.CpuBgra` is made. `iosurface` and `d3d11-shared` are reserved for GPU textures shared across
  processes; pending, since the runner draws with Skia's CPU raster and the app would import them through Avalonia's GPU
  interop. The runner renders right after input, an ack or a resize (one pass at a time: rendering runs pending jobs, and
  a pass run inside another sent two frames at once, the popup race the 16 ms timer used to hide) and on its timer
  otherwise. Pending: frames of tiles (remote clients) are still decoded into the client's own pixels and copied whole
  into a bitmap; every shared frame is a new image, so a GPU renderer uploads the whole frame each time; a resize goes
  through one frame of tiles while the new buffer is made; the plugin draws through Avalonia, with no plain SkiaSharp
  surface API yet.
- Clipboard and drops. Text the plugin copies goes to the client whose surface last had input
  (`surface.clipboard`, held to 1 MiB), which puts it on its clipboard only shortly after input to that surface, as with
  popups. The plugin never reads the app's clipboard: the client pushes its text (`SurfaceInputKind.Clipboard`) with
  the paste shortcut, just before the keys, so a paste from the plugin's own menu pastes what the plugin copied last. A
  drag from the app over a surface arrives as drag input (`DragEnter`, `DragOver`, `DragLeave`, `Drop`) carrying text
  or local file paths, one per line, always as a copy. A drag the plugin starts (`DragDrop.DoDragDropAsync` with text or
  files) goes to the client of the surface it started on (`surface.drag`, held to 1 MiB) as text or paths one per line,
  and the app carries it on as its own drag, a copy, only while a press on that surface is still held; the plugin hears a
  copy at once and its press end when the app's drag ends. Remote clients take neither the plugin's copies nor its
  drags yet, and anything but text and paths is pending.
- The host's relay (`UiSessionRelay`) numbers each surface and holds every frame message to the caps before the
  client sees it: a surface up to 8,192 pixels a side and 16 Mi pixels, tiles of 1 to 256 pixels inside it, at most
  4,096 tiles and 1 MiB of tile bytes a message, a known codec, a QOI tile of at most 5 bytes a pixel (so one tile
  always fits a message), bytes that match the tiles, at most 64 moves inside a surface of the previous frame's
  size, frames in order, and one frame in flight per surface. A client that lost what it held asks for a keyframe:
  the relay drops frames sent before the request and takes the keyframe, which repaints the whole surface from
  transparent. A frame that breaks the caps, or one the host cannot read, ends that surface, which shows the reason;
  one that names no surface ends every surface of that client. A client holds at most 64 surfaces in one plugin.
- The client's `RemoteSurface` decodes off the UI thread and draws 1:1 at device pixels. It pushes its size, scale
  and the kit theme, forwards pointer, wheel, key and text input, and moves focus in with Tab or a click; Tab past
  the plugin's last element (Shift+Tab past its first) moves focus on in the app. It takes the size the plugin's
  control asks for at its width. Detached for 2 seconds, it closes its surface; shown again after that, it opens a
  new one and the plugin makes its control again, so what only the control held (scroll position, typed text)
  starts over.
- Popups (menus, flyouts, tooltips) are surfaces of their own, each a top-level at its surface's scale, numbered
  within the surface from 1 and never reused. The runner sends its place from the surface's corner and its size in
  device-independent pixels when it opens, moves or resizes, then its frames (the first a keyframe), and its
  closing after its last frame. The relay holds a popup to its own caps: at most 8 open per surface, a place within
  8,192 pixels of the surface's corner, a size of up to 8,192 pixels a side, frames only while it is open. A popup
  that asks for its surface's overlay stays inside its surface.
- The client shows each popup in a layer of its own over the cell of the child holding the surface, clipped to it,
  at that child's z-order. A popup reaches past the plugin's slot but never past that cell (so never over the title
  bar), and never covers the app's dialogs, prompts, Settings or toasts above that child; a bar drawn inside the
  workbench's content is content, which a popup may cover as one of the app's own menus would. A click in a popup
  reaches the plugin. A popup never takes focus, so keys stay with the surface; a tooltip lets the pointer through.
  The client does not trust the plugin to close its popups: a popup shows only when it opens within 2 seconds of
  input to the surface or its popups. A dialog is exempt and shows whenever it opens, since the app's frame names
  the plugin, so it cannot pose as the app. A press anywhere else in the client's window, focus leaving the
  surface, the window deactivating or the surface detaching hides every popup at once and tells the plugin, whose
  process closes them all. Escape while a popup that takes input shows stays with the plugin: the client hides the
  newest such popup and the runner closes it. A tooltip alone does not keep Escape from the app. A popup the client
  hid never shows again under its number.
- Each client's scale is its own, set on that client's top-levels; tile coordinates stay in device pixels. A client
  whose window moves to a monitor of another scale pushes it and gets the surface rendered again at it.
- The cursor, input method composition and dialogs cross too. The runner reports the cursor over each top-level as
  a standard shape, and the client shows it; a bitmap cursor of the plugin's own shows as the arrow. While a text
  field that composes has focus, the runner reports its caret; the client then offers its own input method at that
  caret, sends the composition to the plugin's field as it changes and the committed text as text input, and offers
  none while no such field has focus. A window the plugin opens (the kit's `DialogWindow` or any `Window`) is a
  dialog of the surface its owner belongs to, else of the surface that last had input, and with neither it closes.
  It travels as a popup marked as a dialog, with its title as plain text of at most 128 characters. The client shows
  it in the surface's popup layer, centered and never larger than that layer, in a frame the app draws that names
  the plugin and the dialog, with a close button that removes the dialog at once and tells the plugin; that number
  never shows again. It takes focus and its own keys and composition, a press elsewhere does not close it, and it is
  modal to the plugin only: the runner gives the same client's other surfaces, popups and dialogs of that plugin no
  input while it is open, and the rest of the app stays usable.
- Accessibility crosses too. The runner reads the automation peers of each top-level of a surface and sends the
  tree as nodes (role, name, value, automation id, states, the actions the node offers, bounds from the top-level's
  corner and child order), whole at first and as changes after; the relay holds it to caps (at most 512 nodes, 64
  levels, 200 characters of name and value and 64 of id, plain text, a known role and state, every node reached
  once from the root, a tree only for an open top-level). The client shows the nodes as peers under the control
  that shows the top-level, so the platform's accessibility reaches a plugin's controls as it reaches the app's,
  and the actions a client asks of a node (invoke, focus, set a value, expand, collapse, toggle) go back to the
  plugin's process, which acts only on a node it described, and are dropped by the relay for a node it did not or
  one that does not offer the action.
- Pending: the backend keeps a popup inside a 1,920×1,280-pixel screen of its own, so near the bottom of a tall
  surface at scale 2 a menu may open flipped or slid; a popup opened from inside a dialog (a combo box's list) does
  not show, and a dialog cannot be moved or resized; the clipboard carries text only (above); the terminal delay behind surface traffic is bounded by construction and not measured; one process holds one
  kit theme, the last a client pushed, because the kit's brushes are process-wide; wheel events stay with the
  surface; keys with Control, Alt or Meta, and Escape while no popup is open, reach the plugin but also the app's
  shortcuts; app styles outside the kit (such as the app's `Switch` theme) are absent; `Host()`, `WatchHost` and
  preference reads still throw. The browser and Android clients compile `RemoteSurface` and the remote session, but
  no browser check runs the fixture yet. That a screen reader on each platform reads the peers is not checked, and a
  node with several actions offers the platform the closest single kind of peer.

### Calls across the boundary

Proxies and the dispatcher on the trusted side are generated at build time from the API's C# types. No runtime
reflection or emitted code is used. The wire format is internal and carries no stability promise beyond the
per-plugin `WireVersion`. C# is the only supported SDK; another language could speak the protocol, but that is
not supported and gains no rights.

#### Classified in source

How a member crosses and what it needs is written on the member, in the root API, so a reader of the API sees it
and the generator reads it:

- `[PluginAmbient]` or `[PluginPermission("name")]` on every member of `IPluginHostContext` and `IPluginUIContext`.
  `Condition` names the case where a permission applies only sometimes, such as `OpenTerminalAsync` with a
  `Command`, or the pids in `Terminals`. Members of the interfaces and records reached from the two contexts carry
  no permission attribute; their classification is in the [security spec](Security.SPEC.md#every-member-classified).
- `[PluginCrossing(...)]` on every synchronous member and on every synchronous callback, with one of the classes
  under [Synchronous members](#synchronous-members): `Mirrored`, `Resolver`, `Live`, `UnderLock`, `Blocking`,
  `LocalInRunner` or `Unavailable`. A callback's class sits on the delegate parameter or record property.
  `IsolatedShape` says what a member that cannot cross as it is becomes. Asynchronous members cross as calls and
  `void` members as one-way messages without an attribute, and so does a synchronous member that returns
  `IDisposable`, whose handle the plugin process mints.
- `isolation-pending.txt` beside this spec lists, by documentation-comment id, the members the isolated runtime does
  not implement yet. The plugin process gets a `NotSupportedException` saying the member is not available to
  isolated plugins yet. A new member is never pending by default: it is generated, or listed on purpose. The list
  must be empty before a plugin the user does not trust runs in a shipping build; Developer Mode runs the user's own
  plugins with it as it is.

`Tereditor.Plugins.Isolation.Generator` turns this into code. In the plugin process: a proxy per root context that
implements every member explicitly, default members included; an object for each interface a `LocalInRunner` member
hands out; an interface listing the members the runner implements itself; and an invoker for the callbacks the
plugin lent. On the trusted side: a dispatcher per root context that replays each call onto the real context, with
delegates that call the plugin's callbacks back (a factory's result is the remote surface). A record the plugin
passes crosses split: its data as JSON members, each callback as a handle. Calls carry the handle of the context
they are on, one per activation and client, so one runner can serve several clients. Arguments travel as a JSON
array in `PluginJson.Options`, with nulls written so a record's nullable constructor parameter arrives as `null`.
The dispatcher trusts none of it: JSON null for a non-nullable reference (a parameter, a record member, or the
arguments a handle was reached through) is refused as invalid arguments, and a value of the plugin's own type (a
type parameter, such as the settings object of `UpdateSettingsAsync`) arrives as a JSON object with its null members
dropped, as a builtin's typed value would be written. It also writes one member table per root context: each
member's id (FNV-1a 32 of its documentation-comment id), permission, crossing class and whether it is pending, and a
hash of the whole table. The runner sends the hash of both tables in `Hello`, and the side that holds a table
refuses a runner whose hash for it differs. The table reaches what the non-pending members reach: the interfaces a
`LocalInRunner` member hands out, the delegate properties of records the plugin passes in, and delegate parameters.
The build fails on:

| rule | fails when |
| --- | --- |
| SRI001 | a member of a root context has no permission or ambient mark; a reached member that is not pending has none; a synchronous member or callback has no crossing class, or a class meant for the other direction; the pending list names a member nothing reaches |
| SRI002 | a reached signature uses what cannot cross (`Type`, `HttpClient`, a stream, a span, a pointer, a `ref` or `out` parameter, a window, a `Control` other than a factory's result) without an `IsolatedShape`, or a shape the generator does not produce yet and is not pending |
| SRI003 | a type a non-pending member serializes has no `[JsonSerializable]` in `PluginApiJson`, `IsolationJsonContext` or `IsolationUiJsonContext` (source generators do not chain, so the contexts list each type) |
| SRI004 | two members of a table share an id |
| SRI005 | a class implementing a reached interface, the generated proxies included, inherits a default interface member instead of implementing it, so it would answer with the silent default |
| SRI006 | a tuple element in a reached signature has no name |

The UI half came first, because the first plugin to run isolated had only a UI half. What a UI-only plugin needs
from `IPluginUIContext` is generated: `Id`, `Log`, `Settings`, `OnSettings`, `UpdateSettingsAsync`, `Preference`,
`ReadAssetAsync`, `Host`, `WatchHost`, `SideTool`, `AgentPane`, `SettingsSection`, `FileViewer`, `HeaderItem`,
`Notify`, `Invalidate`, `OnReconnect`, and the `Func<..., Control>` factories as surface handles; `RequestAsync` and
`Subscribe` are `LocalInRunner`, reaching the host half in the same process. Of `IPluginHostContext`, the plugin's
own slice is `LocalInRunner`: `Id`, `Log`, `AssetsDirectory`, `StateDirectory`, `Method`, `Publish`, `Tool`,
`Settings`, `OnSettings`, `ReadState` and `WriteState` (the runner keeps the typed handlers and tells the host names,
JSON and schemas). Every other member of `IPluginHostContext` and the rest of `IPluginUIContext` is classified and
pending, and so are the callbacks of
`SideToolRegistration` and `AgentPaneRegistration` that take the control (`Retarget`, `Owns`, `ShowTab`, `Focus`
and the like). A settings section's `Create` and `CreateForWorkspace` factories are both surface handles; the
second is called with the root of the workspace the Settings window belongs to.

Until the settings schema below lands, a UI-only plugin's `UpdateSettingsAsync` writes its own namespace
unvalidated: the host has no contract to check it against. Two things hold already: a settings object that names
`enabled` is refused for every plugin, so a plugin cannot turn itself or its dependents off or on, and null members
are dropped, so a write cannot clear a stored value a builtin's write would keep. Checking the keys and values
against the build-time schema is pending with the host-mode runner, which sends the schema in `Ready`.

#### How each kind of member crosses

- Records, enums and JSON nodes go by value, through the contexts `PluginJson.Options` combines, as plugin method
  payloads do, except that nulls are written. A logger's `fields` object is serialized in the plugin process.
- Interfaces, abstract classes and delegates the plugin passes in become handles that the trusted side calls back.
  Examples are handlers, providers, predicates, factories, `RepoHostProvider`, `IWorkspaceEnvironmentPolicy`,
  `PluginToolDefinition.RunAsync` and the `LanguageServerSpec` hooks.
- Interfaces the trusted side hands out become handles too. Examples are `IPluginDependencyHandle`,
  `IPluginEditors`, `IPluginPreference`, `ITerminalAccessoryApi`, `IRepoHostSurface`, `IProcessHost`,
  `ILanguageServerInstallation`, `ILanguageServerStart`, `ILanguageServerSession`, `ILanguageServerPrime` and
  `IWorkspaceEnvironmentEdit`.
- A handle is a per-connection number for an object that exists only on the trusted side, like a file descriptor.
  A plugin cannot forge one or use another plugin's.
- `Task`/`ValueTask`, `IAsyncEnumerable<T>`, `CancellationToken` and `IDisposable` have dedicated encodings: replies,
  pushed items, cancellation messages and release messages.
- A `void` call is a one-way message in either direction. From the plugin that covers `Publish`, `WriteTerminal`,
  `SetAgentRecord`, `Notify` and the registrations. Towards the plugin it covers the `On…` handlers and the
  `Run`, `Rename` and `Closed` callbacks of registrations. Order is kept per channel, and a failure is logged
  against the plugin.
- A `Control` returned by a UI factory becomes a remote surface (see [UI halves](#ui-halves)).
- Generic members over the plugin's own types, such as `Settings<T>`, `ReadState<T>` and `RequestAsync<TParams,
  TResult>`, serialize in the plugin process. The trusted side sees only JSON.

The plugin runner implements some members locally, inside the sandbox, because they only touch what the sandbox
already allows: `ReadState`/`WriteState` against the mounted state directory, `StateDirectory`, `AssetsDirectory`
and `ReadAssetAsync` against the read-only plugin directory, and the loggers, which forward their output.

#### Members that cannot cross as they are

These members hand over an object that only makes sense inside tereditor's process. Each one changes shape in the
isolated runtime, while the trusted runtime keeps them as they are.

| member | problem | isolated shape |
| --- | --- | --- |
| `ILanguageServerInstallation.Http` | a raw `HttpClient` | an `HttpClient` over a brokered handler, so every request passes the `net:` check |
| `IRepoHostSurface.Owner` | the app's `Window` | not available; dialogs go through the surface's own methods |
| `IPluginUIContext.SlotView`, `WorkspaceChips`, `EmbedTerminal`, `RepoHostReviewSection` | controls owned by core or by other plugins | a placeholder control in the plugin's tree, with the app compositing the real control into that rectangle (unconfirmed: the placeholder is the reverse direction of a remote surface, and no precedent in Avalonia is known) |
| another plugin's `AgentLauncher.CreateIcon` | a control owned by another plugin | takes a named icon and a color instead of a size and an `IBrush` |
| the `Control` passed to `SideToolRegistration.Retarget` and the `AgentPaneRegistration` and `RepoHostUIRegistration` callbacks | the client's control | the plugin process passes its own control for the surface the factory returned |
| `PluginToolDefinition.ParametersType`, the settings type behind H13 and W2 | a `System.Type` the trusted side reflects over | a JSON schema generated at build time and sent with the registration; arguments and settings are validated against it, then deserialized in the plugin process. Pending: until the host-mode runner sends it, a UI-only plugin's settings are stored unvalidated |

The public-API analyzer is to be extended so that a new plugin-facing member which cannot cross fails the build,
with the same weight as an undocumented symbol; until then SRI002 catches it once the member is reached.

#### Synchronous members

A remote call cannot be synchronous for free. Every synchronous member in the API falls into one of four
patterns, or is one of the two classes after them.

1. Mirrored reads. The plugin runner keeps a local copy, fed by the same streams that drive the observers. A read
   never waits. The members are:
   - host: `Projects`, `Terminals`, `AgentRecord`, `TerminalTitle`, `Settings<T>`, `AgentLaunchContributions`,
     `PromptTexts`, `ToolGuidanceSections` and `ListAgentSessions`;
   - UI: `Host` and `WatchHost`, `Settings<T>`, `FileRevision`, `Launchers`, `AgentLaunchContributions`,
     `Preference.Get`, `Editors.Active`, `Editors.List`, `Editors.IsDirty`, and `IRepoHostSurface.Status`,
     `IsBusy`, `IsRemote` and `MergePreference`.
2. Pure resolvers and predicates. The trusted side calls the plugin with a deadline, and caches the result per
   argument until the plugin calls `Invalidate()`, its settings change, or it is reactivated. The members are:
   - UI: `FileIconSlot`, `DocumentLinkSlot`, `FileViewerRegistration.Matches`;
   - host: `RepoHostProvider.Recognizes` and `CompareUrl`, `IWorkspaceEnvironmentPolicy.Rank`, and the
     `LanguageServerSpec` predicates and shapers (`Installed`, `IsProjectManifest`, `IsProjectDirectory`,
     `IsProjectInput`, `LanguageId`, `ProjectKind`, `ProjectScope`, `WorkspaceFolders`, `AdditionalManifests`,
     `LoadsProjects`, `AcceptsPathExecutable`, `DefaultInitialization`, `DefaultSettings`). Unconfirmed: that
     every one of these is pure in the plugins that exist.
3. Live callbacks. These are called with a deadline at a known moment, such as a menu opening or a launch, and are
   not cached. A miss counts as no contribution: the item is hidden, the decoration absent, or the launch left
   unchanged. It is logged against the plugin. The members are:
   - UI: the label callbacks of `FileActionRegistration` and `TerminalTabActionRegistration`,
     `PluginDocumentMenuEntry.Visible` and `Enabled`, `TabDecoration`'s `decorate`, `IsWorking` and `Adornment`,
     `AgentLauncher.Availability`, `Models` and `TerminalCommand`, `CompanionRegistration.IsAvailable`,
     `InstanceTitle`, `Items`, `AttentionNotification.StillNeeded`, `KeymapActionRegistration.Enabled`,
     `SideToolRegistration.Retarget`, the `AgentPaneRegistration` callbacks and `FileViewerRegistration.Open`;
   - host: `AgentLaunch` contributors, `PromptContribution.When` and `WorkspaceText`, `ExternalFiles`,
     `AgentSessions`, and `LanguageServerSpec.ConfigureLaunch`, `ConfigureInitialization` and `OnMessage`.
4. Callbacks whose result is applied under a host lock. `TerminalEnvironment` (H5) and `RevivePrefill` run before
   the terminal service takes its lock, and their results are applied under it, since a remote call must never be
   made while holding a lock. They may run for different tabs at once.

The other two classes are for synchronous calls from the plugin:

- `Blocking`: a call the plugin process waits on with a short deadline (1 s, 250 ms on the UI thread), throwing
  `TimeoutException` when it passes. It is for what cannot be mirrored: `TerminalToken`, `TerminalForToken`,
  `WorkspaceForProcess`, `PublicBaseUrl`, and parts of `IProcessHost`, `IWorkspaceEnvironmentEdit` and the
  language-server interfaces.
- `LocalInRunner`: implemented in the plugin process, against what its sandbox allows or what it keeps itself: `Id`,
  `Log`, `ReadState`, `WriteState`, `StateDirectory`, `AssetsDirectory`, `ReadAssetAsync`, and the observers of
  mirrored data (`OnSettings`, `WatchHost`, `OnReconnect`). A `LocalInRunner` member that returns an API interface,
  such as `Preference`, gives the plugin a generated object whose calls name that member and its arguments, so the
  trusted side finds the same object again.

Plugin-to-plugin dependencies already cross load contexts as JSON. Between isolated plugins they route through the
host runtime, which checks the dependency declaration.

### UI halves

An external UI half runs real Avalonia, with the UI kit, in its sandboxed process on the host. The client owns a
host control per plugin and per mount; in the isolated runtime that host control is a remote surface instead of the
plugin's control. The plugin's one process serves every connected client: each client gets its own remote
top-levels and surfaces in it, and its own UI context, because layout, companions, DPI, theme and keyboard focus are
per client. A crash or hang there fails the plugin for every client, with the reason, and retry starts a new
process.

Every client is a renderer of this protocol and nothing more: the desktop app, the browser app and Android alike.
They need no sandbox of their own and run no plugin code. Input latency over a remote host is accepted: a plugin
panel may lag behind the pointer and keyboard on a slow link, and no client-side prediction is specified. The local
host is a pipe on the same machine, so the same protocol applies.

The wire carries pixels, not drawing commands. The plugin process rasterizes on the CPU and sends changed tiles,
losslessly compressed, at the scale the client asked for. A move message carries scrolling, so a scroll sends only
the newly exposed strip. The client's only parsing of plugin content is decoding tiles, with sizes and counts
capped. Drawing commands remain a later option if bandwidth becomes the problem; they would put a command parser on
the client.

- The plugin process runs a remote platform backend (`RemotePlatform`, in the runner) built the way Avalonia's
  previewer and headless backends are: its own windowing platform, top-levels for surfaces, popups and windows,
  each drawn into memory by Skia's CPU raster on the UI thread, a cursor factory and a mouse per top-level, so one
  client's pointer capture never reaches another's surfaces. No Avalonia fork is needed.
- Avalonia hides the interfaces this backend implements from its reference assemblies: implementing
  `IWindowingPlatform` against them fails with CS0535 and CS9044, which no suppression can turn off. The plugin
  runner alone compiles against Avalonia's implementation assemblies (`AvaloniaAccessUnstablePrivateApis`). Its only
  diagnostic is the MSBuild warning AVA3001, which warnings-as-errors does not make an error; the runner suppresses
  it, and no other project may. The runner's `probe avalonia-private` checks that a stub `IWindowingPlatform`
  registered through `AvaloniaLocator` resolves.
- The plugin process never touches a GPU or a window.
- The app forwards input to the plugin, and the plugin hit-tests against its own visual tree. Focus moves in and
  out of the surface with Tab and with clicks.
- Popups, menus and tooltips are separate remote surfaces that the app places. They can extend outside the
  plugin's slot but cannot cover the app's own prompts.
- The app owns the native IME session and shows the cursor shape the plugin reports.
- The plugin serializes its automation-peer tree incrementally, and the app exposes it through the platform's
  accessibility API.
- The app pushes the theme's kit tokens and its font set, so a sandboxed plugin follows theme changes exactly as an
  in-process one does.
- Clipboard, drag and drop, and file pickers go through the broker, under the plugin's permissions (pending).

A sandboxed UI half can use only what Avalonia draws through Skia. This is a decided limitation:

- The natively rendered terminal views (the `NativeControlHost` view over Metal and the texture view) are not
  available to a sandboxed plugin. A plugin cannot create or embed one. It can still contribute a terminal
  accessory row, which is an ordinary Skia control beside the terminal (W11), and open terminals through
  `OpenTerminalAsync`. The Skia-drawn cell view could later be offered in their place.
- The UI kit contains no native-surface control, so every kit piece is available to a sandboxed plugin: the
  primitives, the Markdown renderer, the diagram views, the icons and the code editor frame. The code editor is
  the managed Scintilla port, drawn through Skia's lease feature, so the CPU raster backend draws it like any
  other control. Keeping the kit free of native-surface controls is a rule: a kit control that wraps one is
  withheld from sandboxed plugins.
- Any other native-surface control, such as a native control host, is unavailable to a sandboxed plugin.
  Builtin plugins in the trusted runtime are unaffected.
- `DialogWindow` is an Avalonia `Window`. In the isolated runtime it becomes a remote top-level that the app
  places and draws a plugin-attributed frame around, modal to the plugin's views only, as does any `Window` a
  plugin opens.

Fonts: the plugin process draws its own text, so no font crosses the wire. It uses the bundled set (Geist, and
JetBrains Mono for code) and its own fonts from its plugin directory. Fallback for glyphs the bundled set lacks
(emoji, CJK, symbols) comes from the host machine's fonts, which the sandbox exposes read-only.

#### What reaches a client

No external plugin code reaches a client. Installing, updating and removing a plugin happen on the host, so a
client has no plugin assembly to load, update or match against an API generation. The only version a client has
to agree on with a host for external plugins is the surface protocol.

A client receives, from the host, only these things about an external plugin:

- Roster entries: label, description, declared contributions, state and failure reason. The client draws this text
  itself, as plain text with length caps and never as markup, beside the plugin's name and icon.
- Icons named by the manifest. The client draws them in its own chrome (settings card, tab strip). Parsing a
  plugin-supplied SVG would be client-side attack surface, so a client is to accept bitmaps only, with the host
  rasterizing anything else before sending. Unconfirmed: whether the current icon path can do this.
- Prompts and notifications, which the client draws with the plugin's name and a capped plain-text body, outside
  any plugin surface.
- The surface stream, which is the one channel that carries content a plugin drew, with the places and sizes of
  its popups and dialogs, a dialog's title as plain text of at most 128 characters, the cursor as a standard shape
  number and a focused text field's caret as a rectangle, all capped.

Builtin UI halves are part of the client binary and are not delivered at all.

## Out of scope

Contributing into another plugin's surfaces, and cross-plugin UI composition; optional dependencies and version
ranges; any registry, marketplace, installer, updater, or signature check, since installing is a copy into a
directory; loading any assembly at runtime in the host or the app; compatibility shims for an older generation;
layout intents and layout modes; plugin-defined theme tokens; a host event bus; core agent-kind detection; a
generic settings form rendered by core, since a plugin has the kit and can ship a real section; native menu
contributions; runtime validation of results and pushes; and an external-file tab kind beyond the exact-file
allowlist below. Agent-side extension points (H11, H16, agent extensions and skills) are out of scope, since
tereditor has no in-process agent.

## External configuration files

`IPluginHostContext.ExternalFiles(provider)` registers a synchronous, workspace-scoped list of absolute paths the
plugin exposes for text editing. The host checks current providers on every absolute file read or save; only
active registrations count. This is an exact file allowlist, not directory access. Plugins own discovery; core
owns reading, compare-and-swap saves, editor buffers, and restoration
([host runtime](../Tereditor.Host.Core/Plugins.SPEC.md#external-configuration-files)). `ReadOnlyExternalFiles(provider)`
takes the same kind of list for files that open for reading only; the host refuses to save them.

`WatchWorkspaceAsync` is idempotent per activation and workspace, including concurrent calls. Its lease shares the
host's workspace watcher set with other plugins and clients; workspace removal, project close and activation
teardown release it, and a late lookup cannot admit a lease after those boundaries
([host runtime](../Tereditor.Host.Core/Plugins.SPEC.md#workspace-watch-ownership)).

## Agent launch contributions (H18, W22)

`AgentLaunchContribution` is what one plugin adds to another plugin's agent launch: `Wrapper` words, whether they
`ReplacesExecutable`, `Environment` variables and extra `Arguments`. Contributors register per context and are asked
for an agent id (the launcher id: `claude`, `codex`); registrations belong to the activation, so a disabled plugin
contributes nothing and the next launch is unchanged. The agent's own plugin owns the command line and applies the
active contributions with `AgentLaunchComposition.Apply` where it builds one: the launcher, its start action and
right-click flags, the Create-workspace and Project Home starts (which call `TerminalCommand`), and the host's revive
offer. Running terminals keep the command they were started with.

Rules, all in `Apply`: contributions are ordered by plugin activation, outermost first. A line whose executable is not
the agent's own (a custom command line) is returned unchanged. Wrappers that do not replace the executable come first;
only the first replacing contribution applies and sits innermost (later replacers are ignored); arguments follow in
order; for a variable the first contribution wins and `TEREDITOR_` and `THINKRAIL_` names, invalid names and any
variable for a Windows shell are dropped. Every word is one literal word, quoted for the target shell (single quotes
on POSIX, double quotes on Windows); a contribution containing a word that cannot be quoted safely is skipped whole.

A host-side contribution may also set `Account`, an `AgentAccountSource` (a name and an async `Read` returning an
`AgentGovernedAccount`) for launches it governs, such as through an organization's proxy. The agent's plugin, reading
`AgentLaunchContributions`, shows the first such source in place of the vendor account and usage, and must not start
the vendor account read while one is present. `Read` runs on the host, reports an unavailable source in `Problem`
(not installed, signed out, limit unreadable) rather than throwing, and is requested again on each refresh. UI-side
contributions leave `Account` unset because reading it is I/O. `Provider` names the model provider a launch runs
under (a chosen Model source, or Air Gateway); an agent's Account reads it through
`AgentLaunchComposition.ProviderName`. Neither affects `Apply`. Unset means the agent's own provider.

A contribution may be blocked: `BlockedReason` is a short plain sentence saying why the agent cannot start now (not
signed in, not supported on this host). The other members are then ignored. `AgentLaunchComposition.Blocked` returns
the first reason, and `LauncherAvailability.Of(contributions, notInstalled, installed)` turns it into an unavailable
launcher with that reason, which the Start work dialog and the other launcher lists show. `Apply` fails closed for a
line that still reaches a blocked contribution (a revive, a typed command): it returns
`AgentLaunchComposition.BlockedCommand` (`sh -c 'echo "launcher unavailable: <reason>" >&2; exit 1'`), and on Windows
a program name that does not exist, so a governed launch never runs ungoverned. A contribution may also name
`ConflictingArguments`: option words (also as `--word=value`) the agent's own command line must not contain for it to
apply. `AgentLaunchComposition.Conflict` returns its `ConflictReason` when one is there, and the launch is blocked as
for `BlockedReason`.

`AgentExecutable.Probe(command)` is the installed probe for an agent's launcher: it looks for the configured command in
the `PATH` files (or at its own path when it names a directory) without starting anything, and answers found, not
found or undecided (`AgentInstall.Installed` true, false or null). A command line with arguments or shell words is
undecided. It reads files, so a plugin calls it from its host half; `AgentInstall.Reason(product)` is the sentence for
a launcher that is not installed. An undecided probe leaves the launcher available. `AgentArgument.Valid` is the rule
for a word an agent pane passes to its tool as one argument without a shell: not empty, within a length, no
surrounding blanks or control characters, and not an option.

`ExecutableSearch` (Plugins.Api.Host) is the host's `which`. `SearchPath` is the process `PATH`, which the host sets to
the login shell's merged `PATH` once it has read it ([Host core](../Tereditor.Host.Core/SPEC.md)). `Find(name, path?)`
skips empty and relative entries, needs the executable bit on POSIX and tries `PATHEXT` on Windows. `FindAsync` and
`WhenResolvedAsync` wait for the host's first resolution (at once with a cached PATH; on a first start at most two 5 s shell runs) before a miss is final, so a host half
that caches "not installed" calls one of them first; the agent install probes do.

### Agent roster

`AgentRoster` (UI entry; `AgentRoster.Read(context)`) is a read-only list any plugin can ask whether an agent
exists, so a plugin never has to guess from another plugin's enabled state. An `AgentRosterEntry` has the agent's
stable id (the plugin id for the built-in agents: `claude-code`, `codex`, `omp`, `pi`; the launcher id for any other
registered launcher), the launcher id (`claude` for Claude Code), the display name, the owning plugin's id (null for
another plugin's launcher), the plugin's state (`AgentPluginState`: Active, Failed, Disabled, Refused, Absent),
`Installed` (true, false, or null when nobody has decided: no probe yet, a command line the probe cannot read, or the
plugin is off) and a plain `Reason` when the launcher cannot be used now (program not found, or a blocked launch
contribution). `Offered` is "plugin on (Active or Failed) and `Installed` is not false". The four built-in agents are
always listed, also when their plugin is off; other launchers follow in registration order. ACP agents are not
listed: their plugin registers no launcher.

The roster is built from `Launchers()` and the plugin roster in the host projection, and each launcher's
`Availability`, which carries `Installed`, is the one source: the Start work dialog reads the same launchers, so the
two cannot disagree. It reads cached answers only: each agent plugin runs its probe on the host, off the UI thread,
and calls `Invalidate` when the answer arrives. `AgentRoster.Watch(context, handler)` calls the handler on the UI
thread with the new roster when an entry, its plugin's state or its availability changes (an unchanged roster is not
announced). It adds no member to `IPluginUIContext`, so the crossing tables are unchanged. No builtin plugin reads
it yet; the checks cover it.

## Repo hosting contributions (H24, W28)

H24 and W28 are the two halves of one contribution, as H18 and W22 are for agent launches. Details:
[Plugins](../Tereditor.Host.Core/Plugins.SPEC.md#repo-hosting-providers-h24-w28).

H24: `RepoHost(provider)` takes a `RepoHostProvider` (`Recognizes`, `SignInAsync`, `FindAsync`,
`CreateOrUpdateAsync`, `ReadyAsync`, `ReopenAsync`, `MergeAsync`, `CompareUrl`, `CommitChecksAsync`) over
`RepoHostBranch` and the neutral `PullRequest` model. The host routes by the branch's remote (`RepoHostBranch.Remote`; `PushOnly` when only its push address is the forge's) and owns Git, guards, push, cache
and budgets. `OnBranchStatus` delivers a `BranchStatusEvent`. `CommitChecksAsync` on the context is a call from any
plugin's host half to core, not to the provider's plugin; `RepoHostRemotesAsync` lists every remote with its owning
provider by the same routing, `RepoHostSubmoduleRemotesAsync` those of checked-out submodules, and `RepoHostFolderAsync` gives the folder a remote's
text (`RepoHostRemoteId`) means; `RunToolAsync` is the host-bounded tool runner. Types: `src/Tereditor.Plugins.Api.Host/RepoHost.cs`.

W28: a `RepoHostUIRegistration` carries a Review panel section built per window, which hides itself while it has
nothing to show and on a workspace whose remote it does not own (with several providers, the one that owns the branch's remote is shown); an optional `OpenLink` that opens a link the
provider gave out in its own tab, which any plugin reaches through `OpenRepoHostLinkAsync` (every active provider is offered the link until one takes it); and an optional `Forge`
part of the workbench's Forge pane (`RepoHostForge`: the remotes it serves, the content, its retarget, `NotifyChanged` when a sign-in changes what it serves, and an
optional `SignIn` (`RepoHostForgeSignIn`): the servers of remotes nobody serves that it could sign in to, how to open that sign-in, and the button that helps
against a problem it gave). It works
over the window's `IRepoHostSurface` (branch status, apply/preview/open-PR, toasts, dialogs). The section follows the
registry like a slot (W24): a disabled provider leaves no section. A provider's channel carries the status per
`workspaceId` (snapshot `get`); the UI half never runs a tool itself. The header's status area carries no pull
request, and a provider's Settings page is a W4 section.
