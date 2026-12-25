# A2UI engine

`Tereditor.A2ui` implements the renderer side of [A2UI](https://a2ui.org) protocol 1.0 with the v1.0 basic catalog
(`https://a2ui.org/specification/v1_0/catalogs/basic/catalog.json`, MIME type `application/a2ui+json`). It has no UI, host or
plugin dependency, so the Visualize and Blueprint plugins, the Avalonia renderer (`Tereditor.A2ui.Avalonia`) and the checks share it.
All JSON goes through `System.Text.Json.Nodes`; nothing uses reflection serialization (NativeAOT, browser and Android builds).

## Versions

Only `"version": "1.0"` is accepted. A 0.9.x message (or any other version) is refused with `VALIDATION_FAILED` on `/version`
and a message that says 1.0 only. 0.9 differs on the wire (`call`/`path` keys, `theme`, bool-returning checks), so it is not
quietly reinterpreted.

## Session (`A2uiSession`)

- Processes `createSurface` (inline `components` and `dataModel`, data first; `theme` refused), `updateComponents`,
  `updateDataModel` (absent path is `/`, `null` deletes), `deleteSurface`, `callRendererFunction` and
  `agentFunctionResponse`, in arrival order. Each message holds `version` and exactly one kind.
- Renderer-to-agent messages (errors, `rendererFunctionResponse`, `callAgentFunction`, `action`) collect in an outbox
  (`TakeOutbox`). Error codes and paths follow the conformance suites: paths point into the message body
  (`/components/0/text`).
- Unknown catalog: `CATALOG_NOT_FOUND`, the surface is still created and its components show as placeholders naming the
  type and catalog. Unknown component in a known catalog: `VALIDATION_FAILED` on `/components/N/component`, stored and
  shown as a placeholder. Missing references are normal while streaming and show "Waiting for …".
- Cycles: `RECURSION_LIMIT_EXCEEDED` ("Self-reference detected" / "Circular reference detected"); the back reference is
  drawn as a placeholder. `A2uiTree.Integrity` lists missing root, dangling references (with the field), unreachable
  components and nesting past the global limit; the tool reports them as warnings.
- Data model writes refuse `__proto__`, `constructor` and `prototype` keys (`DATA_ERROR`), bad array segments and writes
  through scalars (`DATA_ERROR`, "Cannot set path"), and malformed pointers (`VALIDATION_FAILED`, "Invalid path syntax").
- `Snapshot`/`Restore` carry surfaces, components, data and agent-call state as JSON, so a host can persist and publish.

Bounds (`A2uiProtocol`): 2 MB per payload and per data model, 1000 messages per delivery, 16 surfaces, 2000 components
per surface, global nesting depth 50 (message JSON and component tree), 500 template items, 5000 rendered nodes,
evaluation depth 32, pointer length 1024, `formatString` template depth 100.

## Expressions and functions (`A2uiEvaluator`)

- Bindings `{"@path"}` (absolute or relative to the template scope), calls `{"@call", "args", "catalogId"}`, literal
  objects (only `@path` and `@call` are directives; `@@key` unescapes to `@key`; another single-`@` key is refused).
- Catalog of a call: its own `catalogId`, else the enclosing `formatString`'s catalog (template calls), else the surface
  default, else an error. `@index` (with `offset`) has no catalog and works only inside a template.
- All 14 basic functions run locally: `required`, `regex` (the v1.0 dialect: `A2uiRegex` parses it, applies the four
  safety rules and runs .NET with a 200 ms timeout), `length`, `numeric`, `email` (fails with code `INVALID_EMAIL` and a
  default message), `formatString`, `formatNumber`, `formatCurrency`, `formatDate` (TR35 tokens, `ISO`), `pluralize`,
  `openUrl` (user gesture only; http and https only), `and`, `or`, `not`. Formatting is fixed to en-US.
- A function a known catalog declares but this renderer does not implement is routed to the agent with
  `callAgentFunction`. Reactive calls (bindings, checks) are shared and cached per surface by catalog, name and canonical
  arguments; action calls always run fresh. `agentOnly` functions are refused statically and at run time.
- Literal argument wire types are checked when a component arrives (`A2uiValidation`), not at run time, where values
  are coerced the way the protocol's coercion tables say.

## Tree (`A2uiTree`)

`Build` expands the adjacency list from `root`, or from another component a caller names (Blueprint draws each referenced component on its own), into `A2uiNode`s. A node's `Key` is the component id plus the template
data path it is instantiated for, stable across updates, so a renderer patches the control it made before. `Resolve`
returns a node's properties evaluated in its scope; `Checks` returns each `@checks` rule's `ValidationResult` (an explicit
rule message overrides a function's default; a bound result keeps its own); `Accessibility` resolves `@accessibility`;
`Act` runs an action on a user gesture: an event becomes an `action` message with its context and `userMessage`
resolved at that moment, a `functionCall` runs locally (with user activation) or routes to the agent.

## Words and media

`A2uiDescription` says what a component is in plain words, one function per catalog kind with its children below it: a choice lists
its options and what is chosen, an input its label and value, a table its cells. Blueprint writes these into its file.
`A2uiMediaLoader` reads the images of a surface on the host: local paths only inside the given folders (links resolved first), web
addresses only as images, 10 MB at most.

## Checks

`--a2ui-conformance` runs the vendored official conformance cases (`tests/Tereditor.Checks/Fixtures/a2ui`, converted from
a2ui-project/a2ui `conformance/core` at commit `aaf3b14`, Apache-2.0) and the 43 basic-catalog examples. Suites run:
`functions`, `expressions`, `index_function`, `validation_result`, `reserved_keys`, `data_deletion`,
`data_model_pointers`, `error_responses`, `validator_v1_0` and the v1.0 `validate` case of `message_processor_v1_0`.
Three composition-constraint cases are skipped: those constraints belong to custom catalogs, and the renderer draws only
the basic catalog. Not run: the SDK-API suites (`catalog`, `common_types`, `agent_to_renderer`, `data_model`,
`data_context`, `node_resolution`, `rpc_functions`, `agent_function_routing`, `actions`, `accessibility`,
`adapter_conformance`, `message_processor_*` `process_messages`, scaling): they drive SDK interfaces this engine does not
expose in that shape.
