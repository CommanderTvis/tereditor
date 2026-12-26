---
id: submodule-host-submodules
type: submodule-design
status: active
title: Submodules — repositories inside a project
parent: module-host-core
depends-on: [submodule-host-git, submodule-host-workspaces]
---

# Submodules — repositories inside a project

## Responsibility

`Submodules` (`Submodules.cs`) is the one place that reads a project's submodules. Everything else asks it: status, diffs,
file marks, workspaces, removal, push and the watchers. One record describes a submodule (`Tereditor.Host.Abstractions.Submodule`):
name, path, recorded commit, checked-out commit, branch and state (`NotCheckedOut`, `Current`, `Different`, `Conflict`,
`Unreadable`), its parent for a submodule of a submodule, and its remotes when asked for.

## Rules

- A project without submodules pays nothing. `GitIndex` reads the submodule entries (gitlinks, mode 160000) from the index file in
  this process: versions 2 to 4, SHA-1 and SHA-256, remembered by time and size. No entry means no extra Git run anywhere. An
  index it does not understand (split index) is asked of Git with `ls-files --stage`.
- Git never runs in the folder of a submodule that is not checked out: it would climb to the project and answer for that.
- Reading is bounded: 8 levels, 200 submodules, 4 at a time. One unreadable submodule never fails the whole.
- `.gitmodules` is untrusted. Git parses it (`git config --file`, no includes), up to 1 MiB, never through a symbolic link, and only
  `path`, `url` and `update` are read. Of `update` only `none` counts: a clone leaves that submodule alone. No command it names is
  ever run, and `branch`, `ignore` and every other key mean nothing to tereditor. Names follow Git's own rule
  (no `..`), never start like an option, and paths pass the workspace containment rule (inside the project, no link on the way).
  URLs are shown without user info.

## Never lose work

- Git refuses `worktree remove` for a worktree with checked-out submodules, and `--force` discards what they hold. `WorktreeRemoval`
  first looks into every submodule (`Submodules.UnsavedAsync`): uncommitted files, commits of HEAD and the branches that no remote of
  it has, stashes, files in the folder of a submodule that is not checked out, and submodules whose folder is gone but whose Git
  directory is still under the worktree's. Commits the project's own checkout of the same submodule can reach are not lost. Any finding
  refuses with the submodule's name; the client then offers Delete anyway. When nothing would be lost, the look is repeated right
  before Git is run with one `--force`, which still refuses a locked worktree. As for the worktree itself, ignored files are not looked at.
- A revert of a file inside a submodule reads its original from the submodule's repository. The pointer itself is no file and refuses.
- Moving a folder that is or holds a submodule uses `git mv`, which keeps the Git directory, `.gitmodules` and the index right and
  carries uncommitted files. It therefore stages the move. A submodule cannot move into or out of another one.

## Checking out

`SubmoduleCheckouts` runs one job per workspace, outside the call that started it. Its `SubmoduleCheckout` (running, done, total,
current, failures) travels with the workspace's file changes, so every window shows the same progress and any of them can cancel. A
finished job is remembered for a few minutes, for a window that opens late. A project without submodules starts no job.

- New workspaces copy from this disk and never use the network. A submodule is checked out when it is checked out in the workspace the
  new one comes from, or in the project's own folder, recursively, at the commit the new branch records. The copy has its own objects
  (`clone --local --dissociate`), so it stays whole when its source goes. It keeps the source's remotes, remote refs, tags and partial
  clone settings, takes none of its branches, and has a detached HEAD. A commit that no remote had still counts as not pushed.
- It is built beside its place and moved in at the end. A failure or a cancel removes what was begun and leaves the empty folder.
- A commit that is not on this disk fails that submodule alone, marked as needing a fetch. The notice has one button for all of them.
- Removing a workspace first stops its job. Language servers wait for it, up to the clone wait. `workspace_create` (MCP) waits up to
  a minute and names what is not checked out.
- Clone repository returns when the project is there; its submodules follow over the network, with their whole history also when the
  clone is shallow. One that fails is named in a notice of the opened project.
- Opening a project fetches nothing. Files shows an empty submodule folder as "not checked out"; its menu checks out all of them, or
  that one with the submodules it holds. This is `git submodule update --init --checkout`: `--checkout` overrides any configured way
  to update, and which transports are allowed stays Git's own rule.

## Files

A folder listing reads the submodule entries of the repository that owns the folder. It marks submodule folders and those not checked
out, asks that repository which entries are ignored, and never joins a chain of folders past a submodule.

In the client a submodule's folder has a box icon. Its tooltip names the branch and commit, the commit the project records when that is
another one, and how many files in it changed. A folder on another commit is marked M; one with changes inside has the dot of any folder.

## Changes and diffs

- A changed commit is one row (`GitChange.Pointer`): both commits, no lines. Its diff (`DiffSides.Submodule`) is a page with both commits and
  the commits between them, at most 100 a side, when both are on this computer. A conflict names base, ours and theirs. A folder that is a
  repository but no submodule says so.
- Files changed inside are rows of their own, with `Submodule` naming the owner. Changes groups them under it, nested ones too. Their range
  is always what is not committed in the submodule: what is committed there shows through the changed commit. A commit's range shows
  changed commits only. `ignore` in `.gitmodules` is not followed, so nothing changed is hidden.
- Stage, unstage, revert and the diff run in the repository that owns the file. Totals count each line once and a changed commit as none.
- "Go back to recorded commit" (`restore-submodule`) refuses in a conflict, for a new submodule, with uncommitted changes, when the recorded
  commit is not on this computer, and when the current commit is on no branch and would be lost.
- The Review plugin's summary counts the rows of plain `git status`, where a submodule with changes is one.
- A submodule whose Git configuration is damaged stops every Git command in the project, as in Git itself. Other damage affects only that one.

## Push

Push and Publish ask first (`confirmSubmodules`) when the commits that the branch's own remote does not have yet record a commit that no remote of the submodule has:
the rule of `git push --recurse-submodules=check`. As there, a submodule that is not checked out or has no remote branches is not judged, and
one inside another is judged when that one is pushed. The push itself always runs with `--recurse-submodules=no`, whatever the user's Git says.

## A submodule as a project

Git names the Git directory (`.git/modules/<name>`) as the main worktree of a submodule. `Submodules.WorkingTree` reads the folder from its
configuration and accepts it only when the folder points back. Opening it, its worktrees and its workspaces then work as for any project.

## Watching

One recursive watcher covers `modules` in the worktree's Git directory, however many submodules there are. Only HEAD, index, packed-refs,
refs and `config` (a changed remote) count; objects, logs and lock files do not. If the system refuses it, the other watchers stay, and the metadata digest still covers the
submodules. A Git directory kept inside a submodule's folder is seen by the watcher of the workspace, not by the digest.

## Forges

The Forge pane shows the repositories of checked-out submodules ([Forge](../Tereditor.Plugins.Forge/SPEC.md), Submodules). `SubmoduleRemotes` reads
their remotes with `git remote -v` in each folder, four at a time, and keeps an answer while the submodule's `config` is unchanged, for at most a
minute (the user's own `insteadOf` can change without it). Without submodules no Git runs. A client names a submodule by its path; the path only selects among
the entries of the index, must match one exactly, and its folder must be checked out inside the project without passing a symbolic link.
Changes stays as it is: a submodule's commit list has no web links or checks. Opened as its own project, a submodule has both.

## Search and the rest

Search, go to file, workspace diagnostics and the `@` lists in the agents' chats show each checked-out submodule with its own ignore rules, so
a file is found once. The chats (Claude Code, ACP, Pi) get the list with one call of the plugin host, `IPluginHostContext.ListFilesAsync`. The
project's `.tereditor/workspace.toml` also applies to ignored paths inside submodules, once they are checked out.

## Before this support (audit, 2026-12-26, git 2.43)

| Place | What happened |
| --- | --- |
| Open a project, status | Worked. A submodule with new commits or edits was one row; its files were not shown. |
| Diff of a pointer | Side by side failed with `git cat-file …: bad file`; the plain diff showed two `Subproject commit` lines. |
| Diff of a file inside | Empty, or the whole file as added. |
| Totals | A moved pointer counted as one line added and one removed. |
| Stage a file inside | Failed: `Pathspec … is in submodule`. |
| Revert a file inside | Removed the file: it was taken for a new one. |
| Conflict | A `UU` row with an empty diff. |
| File list | Ignore marks were lost for a whole folder listing as soon as one path was inside a submodule. |
| Search, go to file | Files inside submodules were never found. |
| New workspace | Every submodule folder empty. |
| Remove a workspace | Failed as soon as a submodule was checked out. Delete anyway dropped unpushed commits without a word. |
| Move a submodule | A plain folder move: the submodule was no repository any more. |
| Push | Nothing said that a recorded commit was on no remote. |
| Clone | Submodules stayed empty, with no word about them. |
| Submodule opened as a project | Its project was `.git/modules/<name>`; listing or creating workspaces failed. |
| Watching | Commits, checkouts and staging inside a submodule were not seen. |

## Checks

`--submodules` runs on real repositories (`SubmoduleFixture`): one, nested, relative URL, not checked out, spaces and non-ASCII path,
detached and on a branch, conflict, and a plain nested repository. Fixtures alone allow the file transport, in their own Git configuration.
`--submodules <word>` runs the steps with that word in their name. `--submodules-ui` renders Files, Changes, the page of each kind and the notices.
