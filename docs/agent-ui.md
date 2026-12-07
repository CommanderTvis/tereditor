# Agent UI

An agent can show you a small interface instead of plain text: a form, a card, a list of choices, buttons. tereditor
draws it with its own controls and theme. This uses [A2UI](https://a2ui.org) version 1.0 with its basic catalog.
Version 0.9 is not accepted.

## Where it shows

- An agent in a terminal or chat calls the `a2ui` tool. The surface opens in the Agent UI pane beside that tab.
- When an agent has several surfaces, the pane's switcher lists them. Close removes the one you see, and the agent
  learns that you closed it.
- A chat reply that carries A2UI content shows it inline in the conversation.

## Your answers

- What you type into fields goes to the agent's copy of the surface. The agent can read it with `a2ui_read`.
- When you press a button, the agent gets the action. If the agent is waiting for it, it gets it at once. If not, the
  action is typed into the agent's prompt. Nothing is sent until you press Enter or Send.

## Safety

- A surface runs no code. It can only use the catalog's controls and functions.
- A link opens only after you see its address and choose Open. Only http and https links open.
- Images from your workspace show at once. Web images show only after you click Load image, unless you turn on
  Settings, Agent UI, Always load web images.
- Video and audio show as a card with an Open button. tereditor has no player for them.

## Turning it off

Agent UI is a plugin. Turn it off in Settings, Plugins. While it is off:

- Agents do not get the `a2ui` tools.
- No Agent UI pane opens, and its settings are gone.
- A2UI content in chats shows as plain text. Nothing loads from the web.

Turn it on again to get all of this back. No restart is needed. Surfaces an agent made before stay saved.
