---
id: module-plugin-forge
type: module-design
status: active
title: Forge — one pane for every repo hosting service, and how to add one
parent: group-plugins-source-control
references: [module-plugin-api, submodule-host-plugins, submodule-ui-plugins, module-plugin-github, module-plugin-gitea]
tags: [plugins, git, ui]
---

# Forge

The Forge pane shows what a project's forge holds: issues, change requests (pull requests, merge requests), CI runs and their
logs, and anything else the forge offers. It works like the Agent pane: the workbench owns the pane, a shared library owns the
screens, and each forge is a plugin that registers into them. Nothing shared names a forge. GitHub
([GitHub](../Tereditor.Plugins.GitHub/SPEC.md)) is the first forge and [Gitea and Forgejo](../Tereditor.Plugins.Gitea/SPEC.md) the second; both join only
through the points below.

## Parts

| project | holds | depends on |
| --- | --- | --- |
| `Tereditor.Plugins.Forge` | the neutral contract: records, the shared method names (`ForgeMethods`), `ForgeSettings`, `ForgeJson` | plugin API |
| `Tereditor.Plugins.Forge.Host` | host code forges share: the saved copy of answers (`ForgeCache`, `ForgeAnswers`, stale while revalidate) and avatar images (`ForgeAvatarStore`) | host plugin API |
| `Tereditor.Plugins.Forge.UI` | the shared screens and `ForgeUI`, which a forge's UI half calls | UI plugin API, Kit, Avalonia |
| workbench `ForgePane` | the pane frame: which forge, which remote | UI plugin API |

None of them is a plugin. Host projects stay free of UI code.

## The pane

- One core tool, `forge` (cloud icon, right side, in the default layout after Agent). It replaces the GitHub side tool. There is no layout migration:
  a layout that still names the old tool keeps an empty slot.
- Which forge: the pane asks every active repo hosting provider with a Forge part (`RepoHostUIRegistration.Forge`, W28) which of the
  workspace's remotes it serves. Each provider's host half answers through `ForgeMethods.Remotes`, which reads the host's own routing
  (`RepoHostRemotesAsync`, H24): every remote's URL goes through the same `Recognizes` step `origin` already used, first active
  provider by plugin id. So an address belongs to at most one forge, and the pane never guesses from a URL itself.
- One remote can lead to two forges: a second URL (`git remote set-url --add`) or a `pushurl` on the other one. Each forge that owns an
  address gets the remote; the one git only pushes to is marked `PushOnly`, sorts after the other and its tabs add the forge's name to
  their titles, since both have tabs for that remote. Addresses are read as git uses them, with `insteadOf` applied.
- The questions run off the UI thread, all providers at once, with a 15 second deadline. A forge that answers late holds nobody up: after
  400 ms the pane shows what it has, with "Still asking …" for the rest. A forge that fails or times out never reads as "no forge" and
  never disappears silently: it gets one line with the reason and Retry beside the working one, and keeps the remotes it named before. A
  workspace or plugin change cancels the questions, and an answer for a workspace no longer shown is dropped.
- One line always names the repository shown (`GitHub · Owner/app`); its tooltip names the server and the git remotes behind it. Several
  repositories get a row of choices above it: the forge's name, plus the remote's name when one forge repeats. Remotes that lead to the
  same repository on the same server are one choice. Order: origin, then by name.
- Which one shows: the project's remembered choice (`HostState.ForgeChoices`, changed through the host, so it survives a restart and every
  window follows), else the repository of the remote the current branch belongs to, else origin's, else the first by name. A remembered
  remote that is gone is skipped, not deleted, so it counts again when the remote comes back. On a host below protocol 34 a choice lasts for the session.
- Submodules: see below.
- The pane asks again behind what it shows (at most every 3 s, a burst counts once) when the repository changes (`config` is part of the Git
  change notification), when a forge publishes `ForgeMethods.RemotesChanged` (its sign-ins changed) and when the window comes to the front.
  Nothing polls. An equal answer replaces no control.
- None: "No forge serves this project. None of its git remotes is on a host that a forge plugin knows." No forge plugin on: "No forge
  plugin is on. Turn one on in Settings, Plugins."
- The shown content belongs to the provider (`Create`, `Retarget`), and a failure to render stays inside it.

## Submodules

A checked-out submodule ([Submodules](../Tereditor.Host.Core/Submodules.SPEC.md)), nested ones too, brings its own remotes. A project without
submodules looks as before and runs no more Git than before.

- Order: the project's repositories are first and stay the default. The submodules' stand under them in a part named "Submodules", by path. Up to
  four are choices named by the path (plus the forge, then the remote, where one submodule has several). More are one button that opens a list
  with a search field over path, forge and repository, 100 at a time, so the part never grows wider than the pane or higher than one line.
  A project with no repository of its own on a forge shows its first submodule's. The same repository in the project and in a submodule stays two
  choices, since the folders differ. A submodule's forge that answers first waits for the project's, unless it is the remembered choice.
- Name: `RepoHostRemoteId`, one text for a remote of the project (`origin`) or of a submodule (`libs/foo:origin`, the path percent-encoded, at
  most 1000 characters). It is the `Remote` of every request, the end of a document id (`issues@libs/foo:origin`), the key of drafts, and
  part of the remembered choice, so nothing of a submodule mixes with the project's. Titles add the path: `Issues (libs/foo)`, `Issues (libs/foo, upstream)`.
- Host: a forge's host half turns the name into a folder with `RepoHostFolderAsync` on every request, then runs its tool in that folder with
  the plain remote name. The host accepts only the exact path of a submodule that is in the project's index and checked out now. Any other spelling, `..`, an
  absolute path, a plain folder, a symbolic link or a remote that reads as an option is refused before a program starts. A document id can
  therefore not name another folder. Saved answers are kept per folder, remote and repository.
- Gone: a tab of a submodule that was removed or is not checked out says so in one sentence, and loads again when it is back.
- Links: a link into a repository of the workspace opens in that repository's tab, the project's own first. A commit clicked in a submodule's tab opens
  on the forge's web page, since the app's commit page shows the project's history.
- Sign-in: a submodule on a server nobody is signed in to is offered like the project's own, after it.

## Screens

The shared screens are documents of the forge's own scheme. Ids: `issues`, `changes`, `issue:N`, `change:N`, `runs`, `run:ID`,
`settings`, and the forge's own tabs. A remote other than origin adds `@remote` (`issues@upstream`) and the title adds `(upstream)`.
A restored tab of a forge without a default host first asks which server its remote is on. A link opens as a tab only when it leads into a
repository of this workspace on its own forge; the same number in another repository goes to the browser.

- Issues and change requests: list with Open and Closed counts, query box, Author, Label and Sort chips, rows; the conversation with
  its timeline, labels, assignees, avatars and the change request facts; the comment box with Close and Reopen; the New issue form
  with labels and assignees. Behavior, caching and freshness are described in the GitHub spec, where they first were.
- CI runs: the runs list (virtualized, paged, auto-refresh, filters, search split into the forge's qualifiers and free text), a run
  page with jobs, steps and bounded logs.
- Generic view: rows and Markdown cards, for a forge's own tabs.
- Settings tab: account, repository, refresh interval, cache switch.

What a forge supplies (`ForgeDefinition`, in `Forge.UI`):

- `ForgeWords`: its name, its change request words ("Pull requests", "pull request", "PR"), its runs tab's name, run group word,
  the runs list's title and count noun, and its tool's name. Sentences are built from these.
- `ForgeCapabilities`: Issues, NewIssue, Changes, Runs, Comments, RunGroups. A screen or button for an undeclared one is not shown.
- `Tabs`: its own tabs (`ForgeTab`), each the generic view or its own control; item pages (`discussion:N`) may end with the comment box.
- `ParseLink` (its links to tab ids), `IssueUrl` (for a bare #N), `PageUrl` (its web page of a list or item), `AvatarKey` (its
  avatar host rule), `RunQualifiers`. A forge whose server can live under a path or on its own port sets `ParseSiteLink`,
  `IssueSiteUrl` and `PageSiteUrl` instead, which get the site with its root (`ForgeRemote.WebRoot`, `ForgeSite.Root`).
- The list header: `ListChips` (which filter chips, in order: `author`, `label` and `sort` are built in, any other key is a choice
  the host half sends in `ForgeList.Choices`), `SortOptions` (label and `sort:` value), `RowMeta` (the line under a row's title)
  and `ListAction` (a control beside the search box, such as New pull request).
- `DetailHeader` and `DetailExtras`: controls above and under an issue or change request's conversation, for the forge's own tabs and
  actions (edit, commits, files, review, merge); each gets a `ForgeChangeContext` with the detail and a refresh. `ChangeLine`: the
  change request's summary line in the forge's words.
- `DefaultWebHost` may be empty for a self-hosted forge: its pages then open nowhere until the host half names the remote's host.
- Open in browser shows only for a page the site would open (`Allows`), so a server on plain http shows none.
- A `ForgeTab` with `InPane = false` is a document only (a form), not a pane entry.
- Records carry optional facts a forge may fill: `ForgeItem.Milestone`, `ForgeLabel.Exclusive` (a scoped label, drawn as two
  parts) and `Description`, and `ForgeChangeFacts.Commits` (else the timeline's commit events are counted).

## Signing in

One flow and one form for every forge (`ForgeSignInContract`, `ForgeSignInHost`, `ForgeSignInFlows`, `ForgeAccounts`,
`ForgeSignInForm`, `ForgeFixButton`). The forge's tool owns the logins; the shared parts store nothing.

- A host half calls `ForgeSignInHost.Register` with functions that list the logins, run a sign-in, sign out, name the fix for a
  problem and offer addresses. A UI half sets `ForgeDefinition.SignIn` (`ForgeSignInOptions`: words, ways, install and token page).
- A sign-in is a flow with an id: `startSignIn` returns at once and `signInFlow` reports its state (working, waiting for the browser
  with a page and maybe a code, done, failed with a reason, canceled) or cancels it. A new flow ends the one before it. Closing the
  form or leaving the page cancels it, and so does a UI that stops asking. The tool's process ends with it.
- After every change the host half reads the logins again and publishes `remotesChanged`, the one notice of changed logins: it also
  comes when a login changed outside tereditor (Gitea). The settings rows, open tabs and the Forge pane follow it without a restart.
- In the pane, a server without a login gets a line like a failed forge's, with "Sign in" in place of Retry. A failed forge's own
  line gets the button that helps beside Retry. Both come from the pane's one question per forge.
- Settings show one row per login, with "Sign in again" when it is refused and "Sign out…" with a confirmation in the row when the
  tool owns it.
- "Sign in again" opens the form inside that login's row, in place of its buttons. It has no title and no address field: the row
  names the server. Cancel brings the buttons back. The result of a sign-in or a sign-out shows at the row while the row is there,
  else below the list.
- Every other sign-in (add a server, the first sign-in, allow a permission) opens by the add button, with its title and address. A
  request from another place with a login opens in that login's row, after the logins are read; with no such login, by the button.
- One form at a time. Opening another one closes the first and ends its sign-in. "Sign out…" on another row keeps the open form.
- A redraw changes the rows in place and never takes the form out of the tree, so it keeps the typed text, the focus and the
  running sign-in. A login that goes while its form is open keeps its row until the form closes.
- `ForgeFixButton` stands beside every reported problem and asks `signInFix` what helps: "Sign in" (opens the form with the server
  filled in), "Allow access…" (the same flow for one permission), the install page, or nothing.
- No text names a command. A tool's output is never shown as is when it says to run something.

## Trust

- A link opens in the browser only through `ForgeSite.Open`: https, the default port, no user info, and the host is the remote's web
  host. When the host half gives a root (`WebRoot`, such as `https://git.example.com:8443/code`), the link must instead be https on
  the root's host and port and under its path. The host half reads that host from the remote's URL; until it has, the forge's default host is used. A link from a payload on
  any other host stays plain text.
- Avatars: the UI never fetches. It asks its own host half (`avatar`), whose `ForgeAvatarStore` takes only what the forge's rule
  allows, and then only public https without user info; it keeps the size and type limits (PNG, JPEG, GIF, WebP, 256 KB).
- Remote content is Markdown or plain text in records. No contract field carries HTML or a control. Markdown renders through the
  Kit's preview with its own link and image rules.
- A forge's host half runs its tools through the host's bounded runner. Nothing reads or stores a token.

## Writing a forge provider

A forge is one plugin with a host half and a UI half. GitLab would look like this.

1. Contract. Declare your plugin contract with `ForgeSettings`, `ForgeMethods.All` and `ForgeMethods.Json` (and your own methods and
   JSON context for tabs only you have). Set a document scheme.
2. Host half.
   - Register a `RepoHostProvider` (H24) whose `Recognizes` accepts your remotes. Its lookup and actions feed the branch status; the
     Review panel's section that draws them (`ReviewSection`) is still each provider's own control (GitHub's is not shared yet).
   - Answer every `ForgeMethods` method. `remotes`: call `RepoHostRemotesAsync` and `RepoHostSubmoduleRemotesAsync`, copy `Submodule`, keep the remotes whose provider is your plugin id,
     and give each its repository name and web host. Throw with a plain reason when you cannot know (a sign-in list that could not be read);
     an empty answer means "none of mine". Publish `ForgeMethods.RemotesChanged` when a sign-in changes what you serve, and declare
     `ForgeMethods.Channels` in your contract. The other methods take a workspace id and a remote (empty means origin): pass both to
     `RepoHostFolderAsync` and use only the folder and remote it returns. Map
     your service's answers onto the records. Use the shared kinds `issues`, `changes`, `runs` and the shared states.
   - Wrap your fetches in `ForgeAnswers` with a `ForgeCache` under your state folder, and keep avatars in a `ForgeAvatarStore` with
     your avatar host rule. You get the saved copy, single flight and Unchanged answers for free.
3. UI half. Build one `ForgeDefinition` with your words, capabilities, tabs and link rules. Then:
   - register your scheme with `ForgeUI.Document`, `ForgeUI.Closed` and an Open in browser entry from `ForgeUI.WebPage`;
   - register `RepoHostUI` with `Forge = ForgeUI.Pane(context, definition)` and `OpenLink = ForgeUI.OpenLinkAsync`.
4. Check. Copy the fake forge (`tests/Tereditor.ForgeFixture.UI`, mode `--forge`) and feed your screens canned records.

## Fit against GitLab

Checked against GitLab's public API documentation (issues, merge requests, pipelines, job logs):

- Fits: issues and merge requests map onto the item, detail and timeline records (`iid` is the number, state `opened` maps to
  `open`, `locked` to closed); drafts, labels, assignees, avatars and web URLs exist; merge request facts (branches, changes,
  merge status, head pipeline) fill `ForgeChangeFacts`; pipelines map onto runs (status, ref, sha, source, user, duration, web URL)
  and jobs onto rows; `source` gives the shared trigger (`push`, `web` as `manual`, `schedule`, `merge_request_event` as `change`).
- Words and capabilities cover the rest: "Merge requests", "Pipelines", no run groups (GitLab pipelines have names but no workflow
  list), no "New workflow" or management links.
- Does not fit as is, and is left to that provider:
  - Query: GitLab lists take structured parameters (`state`, `labels`, `author_username`, `search`, `order_by`), not a query
    language. The list header edits shared tokens (`is:open`, `author:`, `label:`, `sort:`); a GitLab host half must turn them into
    parameters, and GitHub-only qualifiers would be plain search words there.
  - Timeline: GitLab's system notes are sentences, not typed events. They map to the event kind `note`, shown as the actor plus the
    forge's own sentence; the typed events GitHub has stay GitHub's.
  - Job logs: GitLab splits a log into collapsible sections (`section_start` and `section_end` markers), not steps. A host half maps
    sections onto `ForgeLogStep`s or sends one step with the whole log.
  - Repository names: GitLab nests groups (`group/subgroup/project`). The generic view's fallback that reads owner/name from a row's
    link assumes two parts; a GitLab view should set `RepoUrl`.
  - Label colors: GitLab sends `#rrggbb`; the host half strips the `#`.
- Not modeled, since neither needs it in common: approvals rules, epics, iterations, wiki editing.

## Checks

`--forge`: the fake forge Tanuki (`tests/Tereditor.ForgeFixture.UI`, referencing only the plugin API and the shared Forge projects)
shows its issues, merge requests, pipelines, a pipeline page with its log, its own tab and its settings in the shared screens; every
word a person can read or hear is scanned for GitHub's words; undeclared capabilities leave no button; links on other hosts stay
plain; the screens call only the shared methods; the workbench pane offers several remotes, keeps a choice, says when none serves
and drops a late answer; no file of the shared projects names GitHub, Gitea or Forgejo or runs gh or tea. It saves PNGs of the pane beside an issue list and a
runs list for GitHub and Tanuki (`forge-pane/*.png`). GitHub's own checks (`--github-browser`, `--github`) and Gitea's (`--gitea`) run
against the shared screens. `--forge-sign-in` covers signing in for both, host halves and screens.

`--two-forges` (also part of `--branch-status` and `--forge`): one repository on GitHub and Forgejo over real git repositories with fake `gh` and `tea`:
two remotes, one remote with two URLs, a pushurl, insteadOf, a branch on the second remote, a remote and a login added later, tea failing;
and the pane's line, choices, default, remembered choice, failure and late lines, with PNGs at 300 and 640 px, light and dark (`two-forges/*.png`).
Submodules have their own part of it: a project on GitHub with submodules on Forgejo, on GitHub (one nested), on an unknown host and not checked out;
the folder and repository of every request, hostile ids, submodules added, renamed and removed; then the pane with few and many, titles, restored tabs and links.
