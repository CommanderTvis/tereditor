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
