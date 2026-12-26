---
id: module-plugin-gitea
type: module-design
status: active
title: Gitea and Forgejo — a forge over the tea command-line tool, as a builtin repo hosting plugin
parent: group-plugins-source-control
references: [module-plugin-api, module-plugin-forge, module-plugin-github, submodule-host-plugins]
tags: [plugins, git]
---

# Gitea and Forgejo — a forge over the tea command-line tool

## Responsibility

`Gitea and Forgejo` (`gitea`, enabled by default, category Version Control, wire version 1, not offered on a pure web host, no
headless support) is the second forge of the Forge pane ([Forge](../Tereditor.Plugins.Forge/SPEC.md)) and a repo hosting provider
(H24). It owns everything that is Gitea and not git:

- Recognition of remotes on servers that `tea` has a login for (below). It never probes a host tea does not know.
- `tea`, the only way it talks to the server: `tea login list --output json` for the logins and `tea api --login NAME --include ...`
  for every request. No token is read, stored or logged; tea's config file is never opened.
- The mapping from Gitea's API (v1, checked against the swagger of Gitea 28.4, `/swagger.v1.json`, and a live Gitea 28.4 server) onto the shared Forge records, and
  onto the provider-neutral `PullRequest` and `CommitChecks` of the Review panel's branch status.
- Its UI: the shared screens in Gitea's words, its own tabs (Releases, Milestones, Labels, Notifications), the pull request's
  Commits and Files changed, the Edit, Review and Merge boxes, the New pull request form, the Settings page and the keymap action
  "Open Gitea settings".

Forgejo is a fork of Gitea; tea and this plugin talk to it the same way. Checked live with Forgejo 11.0.7: lists, conversations,
files, commits, releases, labels, milestones, notifications, comments, reviews and a squash merge work. Forgejo has no API that lists
Actions runs, so the Actions tab says so. Settings names the server "Forgejo 11.0.7" (its `/version` has `+gitea-`); the screens
say Gitea.

## Logins and recognition

- Logins come from `tea login list --output json` (name, url, ssh_host, user, default), read off the UI thread when the host starts,
  then at most once a minute and on demand (single flight). `Recognizes` is synchronous: it answers from the last snapshot and asks
  for a fresh one when the snapshot is old. The Forge pane's `remotes` method waits for the read, so a cold start does not show "no
  forge". A read that failed is not kept for the minute: the next question after 2 s runs tea again.
- A failed read is told, not hidden: when no remote is ours and one is on a host that is not known to run something else (github.com,
  gitlab.com, bitbucket.org, dev.azure.com), `remotes` fails with tea's scrubbed reason. Nothing is said when tea is missing and was never set
  up here (none of its config files exists).
- A login added or removed while the app runs is noticed: `TeaConfig` watches tea's config folders (never opening the file, which holds
  tokens), reads the logins again, and publishes `RemotesChanged` when they differ.
- A remote counts with its fetch address, else with the first push address a login serves.
- A remote belongs to a login when (stricter than tea's own prefix match in `modules/context/context_remote.go`):
  - http(s): same scheme, host and port as the login URL, and the path is under the login URL's path (a server under `/git`), then
    exactly `owner/name[.git]`;
  - ssh and scp-like (`git@host:owner/name.git`, `ssh://git@host:2222/owner/name.git`): the host is the login's `ssh_host` (its port
    ignored) or the login URL's host, or an SSH alias whose `HostName` (from `ssh -G alias`, run off the UI thread for remotes no
    provider took) is one of those.
  - User info in a remote URL is ignored and never shown or passed on.
  The default login wins when several match; otherwise tea's order.
- Every request names the login and an endpoint this plugin built from the matched owner and name. An address from a payload never
  reaches tea, so tea never sends a token to another host.
- No tea: the screens say "The tea command-line tool was not found on PATH. Install tea from gitea.com/gitea/tea, then run: tea login
  add". No login for the remote: "tea has no login for <host>. Run: tea login add --url <server>". Nothing is downloaded.
- `TEREDITOR_TEA_OFFLINE=1` makes every call report that Gitea is switched off.

## tea api

`tea api` exits 0 on an HTTP error (checked with tea 0.16.0, the version this plugin was run with). With `--include` it writes the status line and headers to standard error,
so the status comes from there: 401 and 403 say to sign in again with `tea login add`, 404 says the repository or item is not there or
not visible to the login. `X-Total-Count` gives list counts. User text travels only in a JSON body (`-d`, written with the JSON
writer); `-f` and `-F` are never used (`-F` reads `@file`). Queries time out after 20 seconds, writes after 60. Error text is scrubbed
of anything that looks like a token or user info before it is shown.

## Screens

Words: "Gitea", "Pull requests", "pull request", "PR", "Actions", "workflow". Layout and order follow Gitea's web UI:

- Issues and Pull requests: the filter bar has Label, Milestone, Poster, Assignee and Sort (Newest, Oldest, Recently updated, Least
  recently updated, Most commented, Least commented); rows say "#N opened 3 days ago by alice", "#N by alice was closed …" or "was
  merged …", then the milestone. Scoped labels (`kind/bug` with exclusive set) draw as two-part pills. Queries are the shared tokens:
  `is:open|closed`, `author:` (created_by), `label:` (ids), `milestone:`, `assignee:` (assigned_by), `sort:`; other words are the
  `q` search. Gitea's issue list has no sort parameter: sorts other than newest order the first 100 matches.
- A conversation: under the title, Gitea's line ("alice wants to merge 1 commit from fix into main · 1 file changed, +1 -0"), the
  commit status of the head, labels and milestone, then Edit (title and description) and, for a pull request, Commits, Files changed
  (per file, colored diff, 400 lines a file, 2 MB a diff) and Review (Approve, Comment, Request changes). Then Gitea's timeline
  (comments, reviews with their inline comments, close, reopen, merge, label added or removed, milestone, assignees, title change,
  branch deleted, pushed commits, references, target branch change, review requests, lock, pin), the merge box and the comment box.
  A draft is a title starting with `WIP:` or `[WIP]`, as on Gitea.
- Merge box: the styles the repository allows (Create merge commit, Rebase then fast-forward, Rebase then create merge commit,
  Create squash commit, Fast-forward only, Mark as manually merged), its default style first, then a confirm step with the commit
  title, message and "Delete branch" (the repository's default). The merge sends the head the box was shown for
  (`head_commit_id`): if the branch moved, Gitea refuses and the box says to look again. It is blocked, with the reason, when the pull
  request is merged or closed, a draft, conflicting, or the login cannot write.
- New pull request: Gitea's compare page as a document ("merge into" base, "pull from" head, title, description).
- Actions: runs with Workflow, Event, Status, Branch and Actor filters; a run page with jobs, steps and the job log split by step
  (`::group::` sections, `::error::` lines). The Runners link shows for logins that can write.
- Own tabs: Releases (tag, name, notes, assets), Milestones (open and closed, progress, due date), Labels (scoped, with
  descriptions), Notifications (this repository, unread and read).
- Links: `/{owner}/{name}/issues/N`, `/pulls/N`, `/actions/runs/N` and the list pages under the server's root (including a path such
  as `/git`) open as tabs; `#N` is an issue link (Gitea redirects a pull request's number).

## Trust

- The site root is the login URL. Links open in the browser only when they are https, have no user info, are on the root's host and
  port and under its path. A server on plain http shows its links as plain text.
- Avatars: only https URLs on a login's host with `/avatars/` or `/avatar/`, or Gravatar and Libravatar, through the shared avatar
  store.
- Writes run only from a click: comment, close, reopen, edit, new issue, review, merge, new pull request.
- Gitea has no default web host: until the Forge pane has read a workspace's remotes, a Gitea tab opens nothing in the browser.

## Review panel (H24)

The provider implements the whole H24 surface. `FindAsync` finds the branch's pull request (head on the same repository; only when its
link is https, as the contract asks), `CreateOrUpdateAsync` opens or edits it (a draft gets a `WIP:` prefix; ready removes it),
`MergeAsync` merges with the matching style and head, `CommitChecksAsync` reads `/commits/{sha}/status`
(four at a time, cached ten minutes when final, 30 seconds when pending, two minutes of quiet after a failure). The Review panel's
pull request section is GitHub's own control and is not shown for Gitea yet, so no UI calls create, ready, reopen or merge through
the provider today; the branch status and commit checks are shown.

## Gaps against GitHub

Not offered, because Gitea has no matching feature or API: Discussions, Deployments, Contributors, a per-repository Packages tab
(Gitea's packages belong to an owner), check runs with annotations (Gitea has commit statuses only), resolving review threads,
suggested changes, auto-merge. Not done yet: the Review panel's pull request section (GitHub's is its own control), inline review
comments on the Files changed diff, label, milestone and assignee edits on an existing item. A server on plain http shows its
links as text and its pull requests are not offered to the Review panel, whose contract wants an https link. Forgejo's Actions
runs are not listed (no API).

## Checks

`--gitea`: a fake `tea` answers from answers recorded against a real Gitea 28.4 (`tests/Tereditor.Checks/Fixtures/gitea/`). It
covers login matching (http, https under a path, ssh ports, scp, SSH aliases, user info, unknown hosts, default login), the status
from tea's header lines, refusals, list, detail and timeline mapping, runs, jobs and log steps, releases, labels, milestones,
notifications, the JSON bodies of every write, merge styles and blocks, the endpoint and login guard, and the screens in Gitea's
words. `--forge` scans the shared projects for Gitea's and tea's names too.
