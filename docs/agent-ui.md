# Forms and cards from agents

An agent can show you a small interface instead of plain text: a form, a card, a list of choices, buttons. tereditor
draws it with its own controls and theme. This uses [A2UI](https://a2ui.org) version 1.0 with its basic catalog.
Version 0.9 is not accepted.

## Where it shows

- An agent in a terminal or chat calls the `a2ui` tool. The surface opens in the Visualize pane beside that tab, together
  with the diagram the agent drew, if any.
- Several surfaces share one column that you scroll. The × in a surface's header removes that surface, and the agent learns that
  you closed it. The strip above the pane hides the pane and opens it again.
- When the agent changes something out of sight, the pane scrolls to it. It does not scroll while you type in a field.
- A chat reply that carries A2UI content shows it inline in the conversation.

## Your answers

- What you type into fields goes to the agent's copy of the surface. The agent can read it with `a2ui_read`.
- When you press a button, the agent gets the action. If the agent is waiting for it, it gets it at once.
- If not, tereditor sends the action to the agent as a message, with Enter, when the agent waits at an empty prompt.
- If the agent is working or shows a question, a permission request or another dialog, nothing is typed. The action
  waits and is sent when the agent is done. A note at the bottom of the pane says so, and Discard drops it. A Claude Code chat
  queues messages safely, so there the action is queued at once while a turn runs.
- If you have a draft in the prompt, the action goes after your draft, unsent. Your draft is never sent for you. In a
  chat, the action is sent on its own and your draft stays in the box.
- If tereditor can't tell what the agent is doing, the action goes into the prompt unsent. Press Enter to send it.
- Only your own button presses are sent. A surface can't press a button by itself.
- Claude Code and Codex terminals and agent chats work this way. In other agent terminals, and when the agent's tab is
  not open in this window, the action is typed into the prompt unsent, as before.

## Safety

- A surface runs no code. It can only use the catalog's controls and functions.
- A link opens only after you see its address and choose Open. Only http and https links open.
- Images from your workspace show at once. Web images show only after you click Load image, unless you turn on
  Settings, Visualize, Always load web images.
- Video and audio show as a card with an Open button. tereditor has no player for them.

## Turning it off

Surfaces are part of the Visualize plugin. Turn it off in Settings, Plugins. While it is off:

- Agents get neither the `a2ui` tools nor the `visualize` tools.
- No pane opens for diagrams or surfaces, and the settings are gone.
- A2UI content in chats shows as plain text. Nothing loads from the web.

Turn it on again to get all of this back. No restart is needed. Surfaces an agent made before stay saved.
