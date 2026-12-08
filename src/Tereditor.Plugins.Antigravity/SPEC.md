---
id: module-plugin-antigravity
type: module-design
status: active
title: Google Antigravity (Early support), a child of the ACP plugin
parent: module-plugin-acp-children
depends-on: [module-plugin-acp]
tags: [plugins, agents]
---

# Google Antigravity (Early support)

A builtin child of the ACP plugin ([Children.SPEC.md](../Tereditor.Plugins.Acp/Children.SPEC.md)) for Google's Antigravity ACP server
(registry id `antigravity-acp`). It has a host half only: it tells ACP about the agent and reads the agent's own files; ACP sends what it
says on the wire and draws its data in the agent's pane. The manifest says `Support = early`, `EnabledByDefault = true` (it does nothing until
ACP is on and an Antigravity agent is set up), `Headless = No`, `UnavailableOn = [pureWeb]` and `DependsOn = [acp at ACP's wire version]`:
it starts after ACP and stops before it, and turning ACP off turns it off. Turning it off alone withdraws its profile at once.

Facts come from antigravity-acp 1.5.2 (`agy_acp_server.par`, Linux x86_64, checked against the registry's SHA-256): read from its Python
modules, never run, and nobody signed in. Where a fact is the harness guide's and not the ACP server's, this says so.

## Profile (`AntigravityProfile`)

- Matches the registry id `antigravity-acp`, and a custom agent whose `agentInfo.name` is `antigravity-acp` (the server's `initialize`
  answers `name: "antigravity-acp"`, `title: "Google Antigravity"`).
- Instructions: the server advertises `agentCapabilities._meta.antigravity.systemPrompt.append: true` and reads a string at
  `_meta.antigravity.systemPrompt.append` of `session/new`, `session/load` and `session/resume` (`system_prompt.py`, `request_meta.py`). It does
  not advertise the standard `systemPrompt`, so without this child it gets no tereditor instructions. ACP sends the text there only when the
  agent advertises it and has no standard field; support then reads `both`.
- Plan: `_meta.antigravity.tier.name` of a session answer (`tier_info.py`); ACP shows it on the Account tab as the agent said it.
- Launch variable: `GEMINI_HOME` (the agent's home is `$GEMINI_HOME` when set and not empty, else `~/.gemini`; `paths.py`).
- Protected folders: `.agents`, `.agent`, `_agents`, `_agent` and `.gemini` anywhere in the workspace. A write the agent makes there through
  `fs/write_text_file` asks on the chat's permission card first, because those folders hold its hooks (which run commands), rules, skills and
  settings.

## Context (`AntigravityFiles`)

The harness guide's rule files, which the pane lists with size: `<home>/GEMINI.md` (user), then from the repository root (the nearest folder up
with `.git`; only the agent's folder when there is none) down to the agent's folder, each folder's `GEMINI.md`, `AGENTS.md` and
`.agents/rules/*.md` (project). A file over 24,000 bytes says Antigravity reads only the first 24,000. A folder with neither `AGENTS.md` nor
`GEMINI.md` is offered an empty `AGENTS.md`. The ACP server passes no rule paths to its harness, so the tab says this is not confirmed for ACP.
Imports inside a rule are not listed.

## Gaps against the Claude Code plugin

`AntigravityGaps` is the one list; the pane shows each under its tab. Context: rule files are the guide's, not confirmed for ACP; imports are
not listed.

## Checks

`--acp` (`AcpChildrenChecks`): ACP and this plugin in the real plugin runtime over the fake agent advertising the field. The child waits for
ACP, registers when it starts and again after ACP or itself comes back, and withdraws when either stops; the text goes to the field on new and
load, never twice when the standard field is also advertised, not at all when the agent does not advertise it or the child is off; a custom
agent matches by name; the plan reaches the sign-in list; writes to the five folders ask first and do not once the child is off. The
Context tab: the files in order with the cut note, `GEMINI_HOME` from the entry, no key from the environment in the answer or the log, the
offer and its creation, a refused path, a child that never answers, and the headless tab asking nothing for an agent without a child.
