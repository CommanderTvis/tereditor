---
id: module-plugin-branch-graph
type: module-design
status: active
title: plugin-branch-graph — the branch graph as a builtin plugin
parent: group-plugins-source-control
depends-on: [module-plugin-api]
tags: [v1, plugins]
---

## Responsibility

Owns the Git Graph side tool: the project's branches drawn as commit history, paged and lane-laid-out
in the right rail.
Enabled by default, no dependencies, wire version 1.
The manifest declares `graph`, label Git Graph, icon `git-branch`, right side and `RequiresGit`.
The host and UI assemblies reference only their plugin API entry and shared contract; the UI also uses the kit.

## Contract and host

- `graph({ projectId, skip?, take? })` returns `{ commits, worktrees, hasMore }`. `take` reads more than a page
  (at most 20,000 commits): a refresh rereads as many commits as the panel has paged in. Each commit carries sha,
  shortSha, parents, refs, subject, author and committedAt. Worktrees carry sha, name and optional workspaceId.
- `patch({ projectId, sha })` returns `{ patch }` from `git format-patch -1 -m <sha> --stdout`.
  Git revision expressions are accepted. Nothing in this plugin mutates a repository.
- `details({ projectId, sha })` returns the full message (subject and body, at most 4,000 characters), author and committer name,
  email and ISO date, and every parent, from one `git show -s`. `stats({ projectId, sha })` returns `{ files, insertions, deletions }`
  against the first parent (`git show --first-parent --numstat`; a binary file counts as a file only). They are two calls so a large
  commit's counts never hold up its message. The sha must be hexadecimal; anything else is refused before Git runs.
- Project lookup uses the host's project list; an unknown project fails with its id.
  `graph` uses the project's path, the generic host Git runner and the project's workspaces.
- Log arguments: branches, date order, nonnegative skip, 401 commits and fixed NUL-separated
  fields. A page returns at most 400 commits; the extra commit answers whether another page follows.
  Subjects and authors strip control, invisible and directional characters. Decorations drop `HEAD ->` and bare `HEAD`.
- Worktree porcelain output pairs canonical paths with known workspaces; unmatched trees use the path's basename.
  Symbolic links, including macOS `/var` versus `/private/var`, are resolved before matching.
- A failed Git launch or process operation reports Could not read the history / Could not generate patch
  with the runner's detail. A nonzero or empty log without a runner failure returns an empty graph.
  An unsuccessful worktree listing contributes no marks.

## UI

The list is top-aligned in the pane whatever the commit count (the fixed-height body does not stretch, so 1 or 5 commits sit at the
top, not the middle). A row's lanes and text take their geometry from the row's actual height: the dot and each line are centered on it,
and the two text lines need at least 32 px.

Commit subjects, metadata, refs and worktree labels are drawn together in one row surface.
Text layouts are cached at the current width and released when the row leaves the visual
tree; theme changes invalidate the cache. The existing viewport window and lane drawing
remain in charge of paging and graph geometry. A commit stays a keyboard-focusable button
with an accessible name and decoration help text. Its compiled context menu is instantiated
only when requested, and keeps targeting the row's current commit after a refresh. Right-clicking a local branch
label adds "Delete branch…" to that menu, handed to the app's shared delete flow (refusals, confirmation, undo
toast); the item is absent over tags, remote-tracking labels and the rest of the row, and remote branches are never
deleted from the graph.

- `BranchGraphUI` registers `GraphPanel` under the manifest's tool. Its project is the one owning the panel's own workspace in the
  projection's `Workspaces`, not `ContextProjectId`, which follows the active window, so a graph in a background
  window stays on its project. A project change resets history.
  Late reads after a newer refresh or detach are discarded.
- The graph is the repository's source of truth. It rereads history whenever `Host().GitRevisions` advances for any
  workspace of its project: a ref, any worktree's `HEAD` or the index moved, however and wherever (the app, an
  agent's terminal, another terminal, another worktree; loose refs, `packed-refs` or reftable). A file edit alone
  reads nothing. The revision advances on the host's change stream (Files.SPEC.md, Change notification), locally
  and over WebSocket alike, typically within 100 to 200 ms of the change. A window taking focus asks the host to
  verify the refs, which catches changes a failing watcher missed.
- One refresh is in flight at a time; changes while it runs ask for one more read when it lands, so a rebase's
  burst of ref writes ends on the final history without overlapping reads. A refresh rereads every row paged in,
  and unless the view is at the very top it keeps the commit at the top of the viewport where it was, so new
  commits above do not move what the reader is looking at; at the top, new commits show.
- The log draws local branches (`--branches`). Stashes and fetched commits that no local branch holds are not
  drawn; fetching or stashing rereads history, so remote-tracking labels on drawn commits move.
- Workspaces of the same repository reuse the graph, its rows and scroll position without rereading
  history merely for navigation. Commit actions target the currently mounted workspace; revisions from
  any workspace in the project refresh the shared history. Pending routing retains known workspace identity.
- Reading history…, No commits on any branch yet. and Could not read the history. cover loading, empty
  and failed reads. File and Git events arrive through the shared local/remote host stream.
- Rows have height 40 and lane width 14. A lane waits for a sha; a commit takes the leftmost waiting lane,
  its first parent inherits it and other parents open lanes. The layout is uncapped, so every line keeps
  leading to its commit; the drawing has eight lanes, and lanes past the eighth are drawn on it as one
  unbroken line with their commits' dots on it. Layout carries pending lanes across pages. Orphan roots terminate their own lanes.
- Only the viewport plus twelve rows of overscan on each side has controls. Counting all rows sizes the
  scroll extent. Near the end, another page appends to history. Every visible row shares one gutter width,
  measured from the rows in the window; a 120 ms transition follows changes in that width.
  Rows use compiled XAML for their frame, metadata templates, context menu and styles. Their bundled
  commit and code-file glyphs match Remix Icon 4.9.0. Changed refs update labels without replacing the
  row, lane art, focus or open menu. Paging is reconsidered
  after refreshed history is laid out, even if no new scroll event fires; a refresh prevents a simultaneous page append.
- Lane strokes and dots use the kit's subtle color; commits with worktree marks have a larger accent dot.
  Half-lines depend on actual parents/children; merges use identical quarter-circle turns.
- A row shows subject, short hash, author, ref chips and worktree names. Text yields to the available rail width.
  Rows have 8 px horizontal padding so the first graph lane is inset from the pane edge.
  Clicking a row calls `SetDiffScope` with the commit's full sha and opens its kept Changes review tab. Changes validates that commit with the
  host's independent `GetCommitAsync`, even without a comparison target or beyond its 200-entry menu.
- Right-click offers View changes, Copy commit hash and Copy patch to clipboard. View changes opens
  a kept continuous review tab for that commit in the mounted workspace, reusing the same commit tab
  on repeated invocation. It compares against the first parent (the empty tree for a root), including
  an empty-state view for an empty commit, without changing the sidebar scope. Historical reviews
  offer neither Keep nor revert actions. Clipboard and patch failures notify
  the user ("Could not copy commit hash", "Could not copy patch to clipboard", "Could not copy patch").

## CI status on commits

A commit with checks shows one small icon at the right end of its row: a green check circle (success), a red x circle
(failure), an amber loader (queued or running) or a gray dot (canceled, skipped, neutral or unknown). A commit without checks, a
repository without a supported host, and a host that is off, signed out or rate limited show nothing and no error. The tooltip
reads "CI: 3 of 4 checks passed" and then the names of the failing or running checks, five at most, then "and N more". A click on the
icon opens the commit's workflow run in the repo host's own tab (GitHub's Actions tab) and does not select the row; the system browser opens the link only when the host has no tab for it.

- There is no plugin dependency. Git Graph does not name GitHub: the host method `checks({ projectId, shas })` (at most 50) asks core
  (`IPluginHostContext.CommitChecksAsync`), which routes by the project's `origin` to the active repo hosting provider (H24). A
  provider that knows nothing, none at all, or an `origin` nobody recognizes answers an empty list. This is why Git Graph works fully
  with GitHub off or uninstalled; a declared dependency would have turned Git Graph off with it.
- Only the commits on screen are asked, 300 ms after scrolling settles, once per commit (a commit without checks is not asked again
  until history is read again). The panel looks again every 30 seconds at the on-screen commits that are running, and stops when none are
  or the pane is detached or hidden. Answers are applied only when the panel's read generation still matches; the UI thread does no I/O.
- Git Graph does not open the Actions tab itself, since a plugin may only open documents of its own scheme. The click asks core
  (`IPluginUIContext.OpenRepoHostLinkAsync`) to hand the check's link to the active repo hosting provider's UI (`RepoHostUIRegistration.OpenLink`, W28). GitHub
  opens a run link as its `run:N` tab. With no provider on, or a link it does not know (a commit's checks page, when no workflow run exists), the answer
  is false and the click opens the https link in the browser.

## Hover card

Resting the pointer on a row for 500 ms, arriving on it by Tab or the arrow keys, or pressing Ctrl+I on it opens one card beside the
pane (`GraphHover`, `GraphHoverCard.axaml`). It shows at once what the row holds (subject, author, committer date, hash, parents,
refs) and fills in the whole message, author and committer with email, relative and exact dates, and the file summary
("3 files changed, +10 −2") as the host answers. Both host reads start on open, run off the UI thread and are canceled when the card
closes. Leaving the row, a press, a context menu, focus leaving, Escape, any scroll, a new history read or detaching the panel closes
it. Ctrl+I again closes it. The card takes no pointer input, so moving toward it never keeps it open.

## Checks and remaining gates

`tests/Tereditor.Checks/BranchGraphChecks.cs` runs through `--branch-graph`, `--plugins` and the full runner.
Parser and lane checks cover control stripping, fields, page cropping, worktree pairing,
straight/branched/merged/orphan histories, lane caps and carried pages.

Set `TEREDITOR_TEST_GIT_SOURCE` to a local clone of this repository for real Git checks. These fetch its `HEAD`
history (at least 451 commits) and create refs/worktrees in an isolated fixture; they create no commits and never alter signing configuration.
The UI checks also cover the list starting at the top and each dot centered on its row for 1, 5 and 5,000 commits and at several row heights, and the hover card (delay, full details, lazy file counts, leave, scroll, Ctrl+I, Escape).
Local and WebSocket RPC host checks cover pagination, refs, worktrees, patches and errors. UI checks cover windowing,
shared gutters, copying, Changes scope and paging through both host modes. Independent local and
WebSocket RPC fixtures cover View changes for multi-file, root and empty commits, kept-tab reuse, committed
content despite worktree edits and the absence of historical Keep/revert actions. Fresh committed fixtures
(isolated, unsigned) cover merge/orphan rendering (branch art only on the merge row, the
orphan's `docs-site` chip) and gutter scenarios (one lane at the tip, widening on scroll into dated
branches), and cover two windows on different projects (no re-read, Copy patch from the background
window), project-switch reset, empty history and a failed read that recovers; they need no Git source.
`--git-events` (`GitEventChecks.cs`) opens the graph on an isolated, unsigned fixture with 450 older commits, in local
and WebSocket modes, and changes the repository only with Git from outside the app: commit, amend, tag, branch
create and delete from the main checkout and a linked worktree, a checkout in the linked worktree moving its mark,
pull, push, fetch, stash, a reader paged past 400 rows staying on their commit, a 30-commit rebase read one
refresh at a time, and (local) two ref changes during a held read costing exactly one more read. Waits are bounded and on graph state, never on time.
`CommitChecksChecks` (in `--github-browser` and `--branch-graph`) cover each icon and tooltip, a click through the real pointer event (repo host first, browser as the fallback), the empty cases, batching, caching and back-off against canned gh output.
The UI checks also cover Git-only
ref refresh with retained focus/menu, disable into a dormant tool tab, re-enable/remount and Gitless withholding.

Still required: in-flight lifecycle races,
native appearance, published output and full-suite verification.
