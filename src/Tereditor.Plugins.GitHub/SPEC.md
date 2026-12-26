---
id: module-plugin-github
type: module-design
status: active
title: GitHub — pull requests and GitHub sign-in, as a builtin repo hosting plugin
parent: group-plugins-source-control
references: [module-plugin-api, submodule-host-plugins, submodule-host-git, submodule-ui-plugins]
tags: [plugins, git]
---

# GitHub — pull requests and GitHub sign-in, as a builtin repo hosting plugin

## Responsibility

`GitHub` (`github`, enabled by default, category Version Control, no dependencies, wire version 2, not offered on a
pure web host, no headless support) is the first provider of the generic repo hosting surface ([Plugins](../Tereditor.Host.Core/Plugins.SPEC.md#repo-hosting-providers-h24-w28),
Plugin API H24 and W28). It owns everything that is GitHub and not git:

- Recognition: a remote URL belongs to it when its host is `github.com` (https, ssh and scp forms; enterprise hosts are
  not recognized).
- The `gh` CLI, the only way it talks to GitHub: `gh auth status`, `gh pr list/create/edit/ready/merge/reopen`,
  `gh repo view` for the allowed merge methods (cached per remote for ten minutes). No tokens are read or stored.
  `TEREDITOR_GH_OFFLINE=1` makes every lookup and mutation report unavailable.
- The mapping from GitHub's values to the provider-neutral `PullRequest` (below), including GitHub's merge state and
  status-check rollup.
- Its part of the Forge pane ([Forge](../Tereditor.Plugins.Forge/SPEC.md)): the shared screens in GitHub's words ("Pull requests",
  "PR", "Actions", "workflow"), GitHub's own tabs (Discussions, Releases, Contributors, Deployments, Packages) and its link rules.
- Its UI: the pull request section of the
  Review panel (state, title, checks and link of the branch's pull request, its next-step button, compose, push updates, merge dialog, setup guidance), the compare-link fallback, the Settings
  page `GitHub` (the accounts from `gh auth status`, signing in and out, and the cache switch) and the
  keymap action "Open GitHub settings". Wording stays "PR".
- Signing in (`GitHubSignIn`, over the shared flow and form in [Forge](../Tereditor.Plugins.Forge/SPEC.md#signing-in)). gh owns the
  accounts and tokens.
  - Sign in: `gh auth login --web --hostname github.com --skip-ssh-key` without a terminal and with `GH_PROMPT_DISABLED=1`, so gh
    asks nothing, opens no browser and leaves the Git protocol, Git's settings and SSH keys alone. The form shows its one-time code;
    the user's click opens `https://github.com/login/device`, a constant, never an address from gh's output. This also works when the
    host is another computer.
  - "Allow access…" runs `gh auth refresh --hostname github.com --scopes X` for the one permission named; X must look like a scope.
  - Sign out: `gh auth logout --hostname github.com --user NAME`. An account that comes from `GH_TOKEN` or `GITHUB_TOKEN` has no Sign out.
  - The pull request flow shows the form in its dialog and tries again when it is done. For an https push that cannot
    authenticate, "Use my GitHub login for Git" runs `gh auth setup-git`; the text beside it says that this changes Git's settings.
    The ssh hint still shows `ssh-add`, since tereditor cannot answer a passphrase prompt.
  - Check: `--forge-sign-in`, with a fake `gh` that runs as a real process. No real sign-in was tried.

It does not run `git`: pushes, fetches, ahead/behind and the remote branch stay in the host.

## What stays in the host

The choice of the branch's remote and remote-URL reading, `GetBranchStatusAsync` git facts (has origin, published, ahead, behind, ahead of
base, on base, HEAD), push (never forced, `confirmBase`), delete-remote-branch (leased `git push <remote> --delete`),
the Remote segment and its Publish/Push/Sync step, the Open-review guards and push step, the draft proposal (branch
name and commit subjects), request budgets, the lookup cache and routing ([Git](../Tereditor.Host.Core/Git.SPEC.md)).

## Parts

The contract (`GitHubContract`, `GitHubLinks`, `GitHubAvatarUrl`); the host half (`GitHubProvider`
for pull requests and sign-in, `GitHubBrowser` and its partial files for the Forge methods, `GitHubCommitChecks`);
the UI half (`GitHubUI`, the Review section `GitHubReviewSection` with `GitHubPrFlow` and `GitHubDialogs`,
`GitHubSettingsPage`, and the Contributors tab with its charts).

Out of scope: the `shipping-a-pr` skill and other agent workflows (they instruct an agent to use `gh`
itself; they are not a host feature), GitHub URLs in docs and in the Claude Code marketplace source field, and issue
references in commit messages.

## Data contract

The host sees only the neutral `PullRequest`; GitHub's own strings never cross the boundary.

| field | values |
| --- | --- |
| `number`, `title`, `url` | the pull request's identity; `url` is https or the result is dropped |
| `state` | `open`, `merged`, `closed` |
| `draft` | bool |
| `checks` | `passing`, `failing`, `pending`, `none` |
| `review` | `approved`, `changes-requested`, `required`, `none` |
| `mergeability` | `clean`, `blocked`, `behind`, `conflicting`, `unknown` (GitHub's merge state, never approvals) |
| `mergeMethods` | subset of `merge`, `squash`, `rebase` the repository allows |
| `sameRepository` | false when the head is a fork's branch; the provider refuses actions on it |
| `unpushed`, `behind` | commit counts against the pull request head; -1 when unknown |

The lookup returns the open pull request of the branch, else the newest in any state, else `null`.

## Browsing issues and pull requests

A second surface next to the repo hosting provider: GitHub's part of the Forge pane. The host half (`GitHubBrowser`) answers the shared
Forge methods; the screens are the shared ones (`Tereditor.Plugins.Forge.UI`), fed GitHub's words and capabilities by `GitHubUI.Definition`:

- Every tab of the `github` document scheme wears the GitHub icon (the scheme's registered icon); a tab restored before the plugin registers gets it as soon as it does, because registering a document scheme redraws the tab strip.
- GitHub's part of the Forge pane is only buttons: Issues, Pull requests, Actions, Discussions, Releases, Contributors, Deployments,
  Packages, Settings. Each opens a tab of the plugin's document scheme `github` (ids `issues`, `changes`, `runs`, `settings`, `issue:N`,
  `change:N`, `run:ID`, `discussion:N` and the own tabs' ids; `@remote` for a remote other than origin). The pane shows GitHub for every
  remote the host routes to it (`remotes`: `RepoHostRemotesAsync`, github.com URLs only, push addresses included); for a remote other than origin, every `gh repo
  view` names that repository, so gh never falls back to its default repository. A branch on such a remote passes `--repo` to every `gh pr`
  call, and its pull request is opened in that remote's own repository. A submodule's remotes are served too, its origin named to gh like any other remote.
- The list tabs show GitHub's layout: Open and Closed counts, a query box that takes GitHub's own search syntax (the host adds
  `repo:` and `is:issue|pr`), rows with state icon, labels, checks, author, age and comment count. A plain click opens the
  conversation in the same tab; right click or Command/Control click opens it in a tab of its own.
- The conversation shows the description, comments, reviews with their inline comments, commits, labels, assignment, close,
  reopen, merge, rename, milestone, reference, review-request, ready, draft, force-push and branch-deleted events, plus a pull
  request's branches, size, merge state and check runs. Up to 500 timeline events load (five pages of 100); the tab says when more exist. Besides comments, reviews and the common state events, the timeline shows commits that reference the item (below), link and unlink, duplicate, lock and unlock, pin and unpin, transfer and demilestone rows in the same compact style. The cache format version bumps when the saved event shape changes.
- Commit references (`ForgeCommitGroup`) follow GitHub's timeline. Consecutive references by the same actor, with no other shown event between them, share one entry: a round commit icon on a line, the actor's avatar and name, "added a commit that references this issue" (or "added N commits that reference this …") and the time of the oldest one, plain like other timeline times (it is not a link). Each commit is one row: the subject in muted monospace, cut with an ellipsis; a "…" button (horizontal dots, as on GitHub) right after it when there is a body (open bodies are kept by commit id, so a redraw leaves them open); a Verified or Unverified pill; and the short id (with `owner/name@` for another repository). Pills and ids line up in columns and the subject gives way first in a narrow tab. The subject and id are links: the host method `hasCommit` (`git cat-file -e`, asked only on a click) says whether this clone holds the commit, which then opens as its changes in the app; otherwise its github.com page opens in the browser. The pill comes only from `signature.state`: `VALID` is Verified; no signature, `UNSIGNED`, `GPGVERIFY_ERROR`, `GPGVERIFY_UNAVAILABLE`, `OCSP_PENDING`, `OCSP_ERROR` and unknown values show nothing; every other state is Unverified. GitHub's "Partially verified" and vigilant mode are not in the API and are not shown. The signature and the avatar address come inside the timeline pages already loaded (at most five), so no request is made per commit. Pushed commits of a pull request keep the one-line row.
- Everything is `gh api graphql` and `gh repo view`; no OAuth, no token read. Methods `list`, `detail` and `info` take a workspace
  and a remote and run `gh` in the workspace's folder. A view stays reactive by polling (setting `pollSeconds`, 15 to 600, default 60, while the tab is shown);
  the host keeps a hash of the last answer per view and answers `Unchanged` without the payload.
- Local cache (stale while revalidate, `GitHubBrowser.Cache.cs`, `ForgeCache`): lists, conversations and generic views are saved as the parsed contract records (the source-generated `ForgeJson`; no reflection) with the revision and fetch time, under `<stateDir>/plugin-state/github/files/cache/`, one small JSON file per gh login, repository (the chosen remote's owner/name, read locally) and kind, keyed inside by the exact request (query, filters, limit, id). A request without a revision (a tab just opened) is answered at once from the saved copy with `Cached` set (`Refreshing`, `FetchedAt`) while one gh call runs and saves its result; the tab asks again, waits for that same call and gets the fresh answer, or `Unchanged`. If gh fails, the saved copy is returned with `Cached.Reason` (the short gh error) and the tab shows "Showing saved data from … reason" with Retry; with no saved copy the answer is the old problem. The tab shows "Updating…" or that line in a fixed-height strip above the content (`ForgeFreshness`), so nothing moves; it redraws as before (scroll offset, drafts and expanded state live in fields, not in the redrawn tree). The gh login comes from `gh api user` (kept 10 minutes), or offline from the active account in `gh auth status`, so another account never reads this one's copy; nothing is cached when the login or the remote is unknown. Bounds: 200 requests per file (oldest fetch goes first), 30 days, 20 MB over all files (oldest entries first). Files are written atomically, owner-only (0600, directory 0700 on Unix), and a file that does not parse or has another format version is deleted, never migrated. Issue and discussion text is stored; credentials and `gh` auth are not. Job logs and lookups of the sign-in are not cached. No conditional requests (ETag): lists and details are GraphQL, which has none, and the REST views already skip unchanged data by revision.
- Setting `keepCache` (default on) and the Clear cache button, with the size, are on Settings › GitHub and the GitHub settings tab; the host method `cache` reports or clears the size. Off: nothing is read or written.
- Bodies and comments render as Markdown through the Kit's `MarkdownPreview`. Issue and pull request lists have Author, Label and Sort chips that edit the query text.
- Link-like click targets (row titles, the Author / Label / Sort and Actions filter chips, the Open and Closed toggles, log group headers) use the Kit's `HoverLink`: plain text color at rest; underlined and `Ui.Accent` while the pointer is over the row or the control, or while it has keyboard focus (Enter and Space activate a focused row); the row also shows the hover fill and a hand cursor. Timeline actors, branch names, #N references outside Markdown and the Releases, Deployments and Packages rows are not click targets, so they carry no link styling.
- Avatars: wherever github.com shows a person's or bot's picture and the tab shows that person, one component draws it (`ForgeAvatars`): the Author menu (picture, login and display name when GitHub has one; bots have none), the Actions Actor menu (picture and login; the runs API has no name), the conversation's description, comments, reviews and their inline comments, event, pushed-commit and commit-reference entries, a posted comment, Discussions rows, posts and replies, Releases cards, Deployments rows, a run page's actor, Contributors cards, and assignees. The names and addresses come inside the queries and REST answers already made. Rows of the issue, pull request and Actions lists show their author as text, as github.com does. The comment box shows the signed-in account's picture beside "Add a comment" (`viewer`, asked inside the conversation and discussion queries); it shows neither without a signed-in account or while gh cannot answer.
- Assignees: the list and detail queries ask for each assignee's login and avatar URL (`ForgePerson`; `ForgeItem.Assignees`, `ForgeDetail.People`). Rows and the conversation header draw up to three overlapping round avatars and a +N count, with the login as tooltip. Avatars are fetched by the host, never by the UI: the host method `avatar` takes the address, accepts only public https addresses on githubusercontent.com, asks for the 80 pixel size without volatile query parts (`GitHubAvatarUrl`), refuses anything that is not a PNG, JPEG, GIF or WebP of 256 KB at most, and sends no credentials. Images are saved by `ForgeAvatarStore` under `cache/avatars` in the plugin's state folder (one file per address, owner-only, atomic writes, at most 500 files and 8 MB, least recently used first; not saved while `keepCache` is off), so a saved list shows them at once and after a restart; simultaneous asks share one request, and Clear cache removes them and counts them in its size. The UI decodes each address once off the UI thread and keeps 128 decoded images, so scrolling, refreshing and several rows of one person ask nothing again; a failed address waits a minute. A circle shows the login's initial until its image arrives, is replaced in place at the same size, and keeps the initial when the image fails. Label chips use GitHub's color with black or white text by contrast.
- Layout shared by every tab (`ForgePage`): a fixed header (title, search box, filter chips) above the one scroller, so the header stays at the top while the list scrolls. A single conversation has no pinned header. Status text (loading, errors) comes from the Kit's `Ui.Status` and sits in the middle of the tab, both ways.
- More tabs, all from the generic `view` method (rows and Markdown cards): Actions (its own page, below), Run pages (below), Discussions (GraphQL, Category filter, question with answer and replies; needs Discussions turned on), Releases (cards with notes and assets), Deployments (GraphQL, latest status) and Packages (REST per package type; `gh` needs the `read:packages` scope, and the tab says so instead of guessing).
- Contributors has its own method `contributors` (GitHub's `stats/contributors` plus the default branch from `gh api repos/{repo}`; `gh api --include` tells 202 and 204 from data, since all answer with an empty body). The host answers `Computing` for a 202 and the tab asks again after 2, 4, 8 and 16 seconds (about 30 in all) under the text "GitHub is computing these numbers..."; a 204 or an empty list is a plain message. A finished answer is kept per repository for the session, and a known revision answers `Unchanged`. The page follows GitHub's: a header with the Period (last month, 3 months, 6 months, year, all time) and Contributions (commits, additions, deletions) menus, a bordered bar chart of the weekly totals (`GitHubBarChart`, drawn on the drawing context: no gaps, dashed grid, values at the right edge, rotated axis title, week labels) with a range selector below (`GitHubRangeSelector`: area chart of the whole history, two handles and a draggable window; dragging changes the window of every chart, cards are re-ranked on release), then a two-column grid of contributor cards (avatar, login link, rank, "N commits  N ++  N --", weekly chart). Contributors with nothing in the window are left out. The page is one virtualized list (header, chart, then rows of two cards), so only rows in view are controls. Cards draw their avatar with the shared component at 40 pixels.
- Links in rendered Markdown: the Kit's `MarkdownContext.OpenLink` is offered each link first. Links to this repository's issues, pull requests, discussions, runs and releases (`GitHubLinks.Parse`) open the matching tab (same tab from a list tab, else the document is opened or focused); the Markdown view reports no right click or Command click, so there is no new-tab variant. Bare #N becomes an issue link outside code. Other http and https links open in the system browser through the preview; other schemes never open. Images load in the preview off the UI thread (http and https only, 8 MB at most, no credentials sent) and show their alt text when they fail; they are not cached.
- Job logs: a run page (`run:ID`) shows its jobs on the left (status icon, duration) and the selected job's steps on the right (chevron, name, status icon, duration). A click opens or closes a step and loads its log (`gh api repos/{repo}/actions/jobs/{id}/logs`, one request per job, cached by id once the job is done). The host splits the log into steps by the job's step start times (a line belongs to the last step that began at or before its time) and keeps `##[group]` headers, `##[error]` marks and color codes in the lines. Expand all and Collapse all act on the selected job; failed steps start open. What is open lives in a state object keyed by run, job and step (groups: plus the header line), so polls and redraws keep it. Running jobs show "Not ready yet" per step; the row shows the step's elapsed time. Memory bound: at most 5000 lines per step and 20000 per job are kept (the tail of a step wins, the earliest steps lose first), the view says how many were cut, and Open full log on GitHub opens the job page.
- Actions tab (`runs`, `ForgeRunsTab`): GitHub's layout. A sidebar with its own scroll (All workflows, the repository's workflows from `gh api repos/{repo}/actions/workflows` with disabled ones muted, a collapsible Management group that opens GitHub pages, Collapse sidebar), then a pinned header (title, subtitle, New workflow, search) and a pinned table header (count, auto-refresh 30s, 60s or off, and the Workflow, Event, Status, Branch and Actor dropdowns) above the run list. The table header is one wrapping row, so a narrow pane moves controls to a new line instead of overlapping them, and below 560 px the sidebar hides (the Workflow filter still picks a workflow); `--github-browser` sweeps widths from 1280 to 320 px and asserts no two controls intersect or clip. A workflow filter reads `actions/workflows/{id}/runs`. The runs API filters by `branch:`, `event:`, `actor:`, `status:`, `created:` and `head_sha:` only; it has no title or free-text search, so other words are matched by the host against the title, workflow, branch and actor of each page that comes back. Re-run is not offered: it needs the `repo` write scope and the run id does not fit the post contract.
- Virtualization and paging: the run list and each step's log lines are `ItemsControl`s over a `VirtualizingStackPanel`, so only the rows in view (and a small buffer) are controls. Their data is light records (strings and numbers; no controls, no Markdown). The host pages runs (`ForgeViewParams.Page`, 30 per page); the next page loads when the list scrolls within 400 px of its end, with a Loading more row, and at most 500 runs are kept before the list says to refine the search. A poll reads page one only and diffs by run id, so a changed run replaces one row. A log step is one fixed-height viewport (about 480 px) with its own scroll; color codes are parsed per visible line. There are no avatars or images in these lists, so no image cache is needed.
- Titles are selectable: the big title of an issue, pull request, discussion, run and Actions page and a discussion's first post heading are `Ui.SelectableText` (the Kit's `SelectableTextBlock` with the look of `Ui.Text`): drag to select, Ctrl/Cmd+C, and Copy in the right-click menu.
- Every GitHub document (issue, pull request, lists, Actions, a run, discussions, releases, deployments, packages, contributors) shows one "Open in browser" button with the github.com address of the same thing. It sits in the freshness line above the tab (`ForgeFreshness.Url`, 8 px below the tab's top edge), or in the contributors header, and opens the page through the system browser off the UI thread. The tab menu of every GitHub document also offers Open in browser (`PluginDocumentRegistration.MenuEntries`), once the tab knows its address (`ForgeUI.WebPage`, kept by `ForgeFreshness.Url` and the contributors header, dropped when the tab closes); it uses the same github.com-only opener.
- Commenting (a click only): issue, pull request and discussion tabs end with a composer (one 12 px inset on every side, so the Write and Preview buttons, the text box and the buttons below share the same left and right edge; Write and Preview, Comment, and Close or Reopen with an optional comment; Ctrl/Cmd+Enter comments). The host posts with `gh api repos/{repo}/issues/{n}/comments`, `PATCH .../issues/{n}` for the state and the `addDiscussionComment` mutation. A failure keeps the text and shows gh's line; a scope error names the missing permission (`repo`, or `write:discussion` for discussions) and shows "Allow access…". A posted comment is added at once and dropped when a refresh returns the same id. Drafts live per tab in `ForgeDrafts`, so a refresh keeps them (focus in the box may reset when a changed view redraws).
- New issue (a click only): the Issues list header has a green "New issue" button at the right end of the search row, as on github.com; the pull request list has none. The list answer carries `NewIssueBlocked` (`gh repo view --json …,hasIssuesEnabled,isArchived`): only an explicit "issues off" or "archived" blocks. Then there is no button, only a muted line saying why. The host does not know of other limits (interaction limits, a missing role), so GitHub's own line on Create covers those. The button opens a form in the same tab (`ForgeNewIssue`): a title, a description with the same Write and Preview editor as the comment box (`ForgeMarkdownEditor`), Cancel and Create. Create is on only with a non-blank title and is the only way anything is sent (no Ctrl/Cmd+Enter). Title, description and "form is open" live in `ForgeDrafts` by workspace, so a tab switch, a poll, a failed send and Cancel keep them; they are cleared only when GitHub answers with the new issue. The tab does not poll or redraw while the form is open. The host method `createIssue` runs `gh api -X POST repos/{repo}/issues -f title=… -f body=…` (raw fields, never `-F`) on the host, off the UI thread, through the request with its own cancellation (a tab switch does not cancel it); it refuses a blank title and a blocked repository before any call, answers with the issue as a list row, and gives gh's first line on failure (a 403 names the `repo` permission and shows "Allow access…"). The per-workspace sending flag is taken before the first await, so two clicks make one request; the form shows "Creating the issue…" with a progress bar and locks the draft. Cancel during a send cancels the request and says the issue may already exist (the outcome is unknown); a gh timeout says the same. A timeout is 60 seconds. After success the host deletes the saved `list:issues` file for that account and repository and forgets list calls still running, so the next list read is live (without a saved copy to show first); the tab opens the new issue in place and keeps the new row on the list (and counts it as open) until a list from GitHub holds it or two minutes pass, because GitHub's search can lag behind a new issue. Labels and assignees: the form also offers them, but only to an account with push access (`gh repo view` `viewerPermission` ADMIN, MAINTAIN or WRITE; the list answer carries `NewIssueExtras`). GitHub's REST docs say labels and assignees are silently dropped for anyone without push access, so for others the pickers are hidden, the host sends neither, and a result that still asked for them says so. The pickers are two buttons (Labels, Assignees) over multi-select lists in flyouts, the repository's labels (first 100, from the list answer) and `GET repos/{repo}/assignees?per_page=100` (host method `assignees`, first 100, asked when the form first learns it may offer them); what is chosen shows as chips under them. A form restored before any list was read asks for one row once (`LoadChoicesAsync`) to learn the labels and the rights. The choices are part of the draft (`ForgeDrafts`, by workspace) with the same rules as the text. Create sends them as raw array fields (`-f labels[]=… -f assignees[]=…`, trimmed, once each). After the answer the host compares what GitHub applied with what was chosen; the result's `Note` names what is missing ("Not applied: label bug. GitHub dropped them. Set them on GitHub." or, without push access, that the account needs write access), shown on the new issue and as a notice. Milestones and templates are not built.
- gh cannot serve: reactions, the Projects and Security tabs, conditional ETag requests through `gh api` (each poll is one call; the host answers Unchanged by hashing), avatar images, and package versions.

## Checks of commits for the Git Graph

`RepoHostProvider.CommitChecksAsync` is the one optional member the Git Graph reads, through core's `IPluginHostContext.CommitChecksAsync`
(no plugin dependency; GitHub off means no provider and an empty answer). `GitHubCommitChecks` answers it with one `gh api graphql` call per
50 commits, aliasing `object(oid:)` per commit and reading `statusCheckRollup.contexts` (`totalCount`, `checkRunCountsByState`,
`statusContextCountsByState` and the first 30 nodes for names). Failure counts failures, timeouts and required actions; queued, waiting
and running count as pending; success, neutral and skipped count as passed; canceled leaves it neutral. Results are kept per commit in memory:
finished ones for ten minutes, running ones for 30 seconds, commits without checks for two minutes. After a rate limit or any failed call
(403, 429, not signed in, no network) it asks nothing for two minutes, doubling up to 30, answers only what it holds and logs once.
`TEREDITOR_GH_OFFLINE=1` and non-GitHub remotes answer nothing.
Each commit's link is its workflow run (`https://github.com/{repo}/actions/runs/{id}`, read from each check run's `checkSuite.workflowRun.databaseId`): the run of the first
check that failed or is still running, else the first run; a commit with no workflow run (only statuses or other apps) links its checks page. The UI half's
`RepoHostUI` registration has an `OpenLink` that opens a run, issue, pull request, discussion or releases link in the plugin's own `github` tab (a run as `run:{id}`) and answers
false for anything else, so Git Graph's CI icon lands on the Actions tab (core routes through `OpenRepoHostLinkAsync`) and falls back to the browser.

## Failure and timeouts

Everything runs on pool threads; the UI thread only applies results after checking the workspace and branch still
match (AGENTS.md). A pull request query has an 8 second budget and kills the child's process group; a mutation
has a 60 second deadline. Browsing queries have 20 seconds. A missing or unauthenticated `gh`, a timeout, a non-https link or an exception reads as "no pull
request" for lookups (logged against the plugin, never cached) and as a `Problem` of `missing` or `unauthenticated`
for mutations, which the host turns into the compare-link outcome with the setup guidance the UI half draws.

## Settings and migration

The plugin has two settings beyond `enabled`, both from the shared `ForgeSettings`: `pollSeconds` and `keepCache`
(above). The merge dialog's remembered method and branch-deletion choice per project stays in the UI profile
(`MergePreferences[projectRoot]`, the string `method|delete` or `method|keep`) behind the repo hosting surface, not in
plugin state (H14). Profiles without an explicit `plugins.github.enabled` get the plugin on.

## Switching off

Switching `GitHub` off (plugin enable switch, no dependents to cascade) removes only its segment, Review section,
part of the Forge pane, Settings page and the `gh` calls; the host drops the cached lookups and reports no review. Remote, Publish, Push, Sync,
branch status and Open PR's push step keep working; Open PR then pushes and reports `pushed`. With it off, a
GitHub remote is simply a remote.

## Limits

- Only `github.com`; no Enterprise Server.
- Needs `gh` on the host's PATH; the browser never runs it (the host probes authentication, as before).
- Fix with agent, templates, description sources and Merge locally stay unported.

## Implementation and checks

`GitHubProvider` runs every `gh` call through the host's bounded runner; the Review section is the W28 registration (`RepoHostUI`, over the
window's `IRepoHostSurface`; the section is not a W23 slot because it needs the window surface); the Settings page is a W4
section: the shared account list (`ForgeAccounts`) reads the sign-in `logins` method when shown, after each change and every 30 s while visible; the wire is protocol 15 (neutral
`PullRequest` in field 14, provider = plugin id). Category is Version Control. Checks: `--forge` (GitHub's pane and renders beside the fake forge), `--github-browser` (list, counts, query, conversation, unchanged polling, failures, over canned gh output), `--github` (provider, cache, failures, plugin off = plain remote), `--branch-status`, `--review`,
`--settings`, `--shell`. Open: the Settings page does not follow a host broadcast; no `--plugins` case switches the
plugin off through the registry.
