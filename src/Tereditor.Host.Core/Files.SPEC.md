---
id: submodule-host-files
type: submodule-design
status: active
title: Files — workspace reads, saves and change notification
parent: module-host-core
---

# Files — workspace reads, saves and change notification

## Responsibility

Read directories and files inside a workspace root, save edited text back safely, change paths on request, and tell
the workbench when the worktree changed so it re-reads. Reads and saves are host operations
(`IProjectServices.ListFilesAsync`, `ReadFileAsync`, `SaveFileAsync`; `IWorkspaceHost.ListRootFilesAsync`).
Change notification is host-owned (`IProjectServices.WatchFilesAsync` in `WorkspaceFiles.cs`, with the shared
watchers in `WorkspaceWatches.cs` and `PrewarmWorkspaceAsync` to start them early), with direct local and streaming
WebSocket RPC adapters. The UI consumes the same stream for either host.

## Boundary

- Owns: path containment (`ProjectServices.Contain`, `Containment.cs`), directory listing with single-directory
  compaction, typed reads bounded by `FileLimits`, the conflict-checked atomic save (`ProjectFileSaving.cs`), path
  actions (`FileActions.cs`), client file transfers (`FileTransfers.cs`), workspace search (`WorkspaceSearch.cs`) and
  the watchers.
- Forbidden: following a symbolic link anywhere below the workspace root; writing outside it.

## Reads

- Every path goes through one containment rule (`ProjectServices.Contain`), shared by listings, reads,
  saves, diffs, language services and the change write path: resolved against the workspace root and rejected when it
  escapes it, names `.git` at any component in any letter case, or crosses a symbolic link. On Windows it also rejects
  NTFS alternate streams and components with trailing dots or spaces. The leaf may be missing, which the operation
  then reports itself. A read also refuses a linked leaf; a change write leaves the leaf to its caller, which never
  follows it. Listings skip links entirely.
- Workspace-relative file, search and spec paths use `/` on the wire and in the UI.
- Listings hide `.git`, `.tools` (a toolchain folder older checkouts kept) and transfer staging entries, but show the
  project's `.tereditor` like any directory: its committed config (`workspace.toml`, `language.toml`,
  `instructions.toml`) is edited there, and ignored local state inside it carries the usual ignore mark. They sort
  directories first and then by name case-insensitively, and compact a run of directories that each hold exactly one
  directory into one `a/b/c` row.
- Listings mark Git-ignored entries without hiding them, using a NUL-delimited `git check-ignore` batch for each listed
  directory. Git decides nested patterns, negation, repository and global excludes, and tracked-file exceptions.
  Non-Git folders or Git failures remain readable without ignore marks; local and remote listings carry the same flag.
  The ignore check is bounded at 5 s because listing is interactive; a check that times out, or whose killed Git does
  not release its pipes within a 2 s grace, is abandoned and the entries are listed unmarked. A bounded Git run slower
  than 5 s writes one stderr `Trace` line with its phase times and Git arguments (never file contents), and so does a
  remote listing slower than 5 s.
- A read is decided by the shared classification (`ContentClassifier.Classify`, below) and always carries
  its metadata. Text is returned decoded. A byte-only file (a recognized magic number, NUL in the sniffed
  prefix or invalid UTF-8) answers empty text plus metadata instead of failing; a raster picture (PNG,
  JPEG, GIF, WebP, BMP, by its bytes rather than its extension) no larger than `FileLimits.PreviewBytes` (8 MiB)
  also carries its bytes, and the workbench shows any other byte-only file as a card with its type, size
  and hash. Control characters other than NUL stay text. Markdown previews are limited to
  `FileLimits.PreviewBytes`, every read to `FileLimits.EditableBytes` (64 MiB), and a WebSocket RPC message is sized
  for one whole read or save.
- `ContentClassifier` (`Content.cs`, with `ContentInfo` for SHA-256 and strict UTF-8) is the one byte classification:
  media type from magic numbers (PNG, JPEG, GIF, WebP, AVIF, BMP, ICO, PDF, zip, gzip, WOFF/WOFF2), SVG from a text
  root element (after an optional XML prolog), a Git LFS pointer from its exact three-line form, and the filename only
  when the bytes say nothing. Text means no recognized magic number, no NUL in the first 8 KiB and a strict UTF-8
  decode, so an ASCII-only PDF is still byte-only. The metadata is `ContentMetadata` (SHA-256, byte length, textness,
  media type) and `IsActive` marks HTML, XHTML and SVG, which a client must show inert. Diff sides, file reads and the
  line counts of untracked files in a Git snapshot all use it, so a file is text everywhere or nowhere.
- Relative Markdown images resolve through the same contained read.
- A read of a file that is gone throws `FileNotFoundException` (a remote client gets it back from WebSocket RPC's
  `NotFound`), the one read failure a client acts on: an open tab marks its file deleted on disk.

## Search

`SearchAsync` is a plain case-insensitive substring sweep of the workspace, with no index, query language
or external tool. In a Git worktree it reads the files `ls-files --cached --others --exclude-standard`
names, so ignored files are skipped; a folder without Git has nothing ignored and skips only what listings hide.
Links, files over 512 KB and files carrying a NUL byte are skipped. Each hit is a path, a 1-based line and that
line's text cut at 400 characters; the sweep stops at 200 hits and says it was truncated.

`FindFilesAsync` is Go to file: the same file list, matched by name instead of content
(`FileNameMatch` in Host.Abstractions, which a client also uses to highlight and to rank its in-memory Changed list).
The query's characters must appear in order, ignoring case. A query without a slash ranks the whole file name, then
a name that starts with it, then one that contains it, then one it is spread over, and only then a match in the
folders; a query with a slash matches the whole path, so `tasks/dmg` finds `scripts/tasks/dmg.cs`. Ties go to the
shorter path, then ordinal order. Files the index lists but the worktree lost are skipped; ignored files are not
searched. Each hit is a path with line 0; the list stops at 200 and says it was truncated. Over the wire it is
`IProjectRpc.FindFilesAsync` (`HostProtocol.FileNameSearch`, protocol 23), reusing the search request and reply.

## Saves

A save names the workspace root it was edited in and the text it started from. It is refused when
the root is neither the session's current workspace nor another checkout of the same project (a buffer kept
open in a workspace the window left saves to its own checkout, which is how quitting saves every workspace's
edits), when the file on disk no longer matches that original text (the editor keeps
the user's edits and the save fails as the named `HostErrorCode.FileChangedOnDisk`, so local and remote
clients recognize it by code instead of by message), and when the text exceeds the editable limit. A request
with `Overwrite` (`HostProtocol.SaveOverwrite`, protocol 17) skips only that comparison: containment,
symlink, external-file, read-only, size and generated-instruction refusals, the temporary file and the check that
the file did not change during the write all still apply.
The editor reads the file's current text through `ReadFileAsync`. The new text is
written to a sibling temporary file with the original's Unix mode, the path and content are checked again,
and the temporary file is moved over the original. Saves are serialized with the session's other
mutations.

## Path actions

`ApplyFileActionAsync(FileAction)` changes one workspace path through the same containment, serialized with
the session's other mutations. A request may pin its expected workspace (`WorkspaceRoot`) so a switch before the
mutation acquires its gate is refused. Path actions, reverts and undo are refused when the session's workspace folder
no longer exists, so a session left on a removed workspace cannot bring its folder back. The actions are:

- `create-file` / `create-folder` make an empty file or folder, plus any folders on the way, and refuse an
  existing path.
- Search, go to file and the watchers also cover the files and Git folders of checked-out submodules ([Submodules](Submodules.SPEC.md)).
- `copy` copies a file or directory inside the workspace, preserves Unix modes and empty directories,
  rejects links anywhere in the source and refuses an existing target or a descendant of the source.
  It stages beside the destination before installing the completed copy. Transfer staging entries
  (`.tereditor-transfer-*`) are hidden from listings and watcher invalidations, so partial transfers never enter the
  file tree.
- `rename` moves within the workspace and refuses an existing target unless it differs only in case (a
  case-only rename on a case-insensitive disk).
- `trash` moves the entry to the OS trash (`NSFileManager` on macOS, `gio trash` on Linux, the Recycle Bin on
  Windows), so a mis-click is recoverable. Windows recycling uses the recycle-on-delete and early-failure flags on a
  background STA thread through source-generated COM interop (`WindowsTrash.cs`), which NativeAOT keeps; an
  unavailable recycle operation fails instead of falling back to a permanent delete. The move runs off the caller's
  thread, and the host awaits `gio` without blocking a thread; once started it runs to its end.
- `reveal` selects the entry in the file manager (`FileManagerReveal.cs`: `open -R`, `explorer /select,`; on Linux the
  FileManager1 `ShowItems` D-Bus call through `gdbus` or `busctl`, else `xdg-open` or `gio open` on the containing
  folder, run with AppImage `APPDIR` entries removed from the environment, off the caller's thread, and failing with a
  message when no launcher exists). Trash and reveal run on the host's computer, so clients hide reveal when the host
  is remote.
- None of them touches the workspace folder itself.

## Client file transfers

`ImportFilesAsync` accepts a workspace root, an optional destination folder and relative file/directory
entries. The root must still be this session's workspace. A null destination stores prompt attachments
in a unique private directory under the host state's `attachments` folder; the response returns absolute host paths.
Workspace imports refuse existing root names before staging and never follow symbolic links. Validated paths
reject traversal, Git metadata, duplicates and ambiguous separators. Empty folders and arbitrary bytes
are preserved. A transfer is bounded to 4096 entries and 64 MB in total. Cancellation or a refused
installation removes staged and newly installed entries. The same operation serves local and remote clients.

Pasted prompt images use `SavePromptImageAsync`: PNG bytes up to `FileLimits.PreviewBytes` are saved under the host
state's `clipboard` directory, returning an absolute host path. Local calls run off the dispatcher; remote calls
carry the bytes and return the same host path, never a client-local file path.

## Host folder listing

`ListHostDirectoryAsync` (`HostProtocol.HostDirectoryBrowse`, protocol 11) is the one read outside a
workspace: it lists any host directory by absolute path, `~` or an empty path meaning the host user's home,
and refuses relative input like project paths (`ProjectPaths.ListDirectory`). It returns the resolved path,
its parent (none at a root), the home and every entry (nothing hidden; a link is listed as what it points
to), folders first and then by name ignoring case, files with their byte size. It never writes. A missing
folder fails as not found and an unreadable one as permission denied, kept distinct over RPC (`NotFound`,
`PermissionDenied`) so clients show which inline. Every caller is an authenticated (master or paired)
connection; the host has no watch-only client role.

## Files outside the workspace

`ProjectServices` takes two delegates from its composer: `allowsExternalFile(workspaceRoot, path)` (the plugin
runtime's `AllowsExternalFile`) and `isReadOnlyExternalFile`. An absolute path the first admits bypasses workspace
containment and goes through the ordinary text read and compare-and-swap save; the delegate is asked again just
before the save's move, so a plugin disabled mid-save withdraws the file. A read-only external file can be read but
every save is refused. Any other absolute path is still refused as outside the workspace. Core knows no plugin id.

- Plugin configuration files use this path.
- Terminal file references admit exact existing paths resolved by a host-owned terminal for its workspace, through
  the same lifecycle; they do not relax containment for arbitrary client paths. See
  [Terminals.SPEC.md](Terminals.SPEC.md#file-references-in-terminal-output).
- Language-server navigation exposes exact dependency files read-only, scoped to the workspace that requested
  navigation, until that workspace closes. This authorizes no writes and no other external reads.

## Change notification

- `IProjectServices.WatchFilesAsync` owns watchers for the workspace captured when enumeration starts.
  Its first empty batch confirms registration and requests a rescan. Each subscriber disposes its watchers on
  cancellation. Local and remote windows consume the same stream; no initial scan or Git snapshot is required.
- The notification is an invalidation nudge, not data: the workbench re-reads through the same host
  reads, so a duplicate or coalesced event costs one extra read and never produces wrong state.
- One set of watchers serves every subscription to a workspace root (`WorkspaceWatches`); each
  subscription keeps its own coalescing window and path set, and the set is released when its last
  subscriber cancels. Switching workspace or closing a window cancels its subscription.
- Host batches of file changes settle after 250 ms of quiet and come at least once a second; a batch carrying
  a repository change settles after 100 ms and comes within half a second, so a commit shows while an agent
  keeps writing files. Frames cap paths at 100 and request a full rescan on overflow, watcher errors and initial
  registration. `GitChanged` is set only for a repository change (or a rescan, which covers one), never for a file
  edit alone.
- One recursive watcher covers the workspace root and reports `.tereditor` and everything inside it, so a new
  project config directory refreshes Git (see Panels.SPEC.md) and an edited `workspace.toml` refreshes Files. It
  ignores `.git`, `.tools`, `node_modules`, `.DS_Store` and transfer staging entries.
- Repository changes, from the app, an agent's terminal or any other process, in this worktree or another of the
  same repository, are seen through Git watchers (`GitMetadata.cs`): the common directory itself (`HEAD`,
  `packed-refs`, `config` with the remotes and what each branch tracks, the main worktree's `index`, and `worktrees` or `reftable` appearing), recursive ones on `refs` and
  `reftable`, one on `worktrees` (each linked worktree's `HEAD` and, with reftable, its own `reftable` tables,
  worktrees added and removed), and for a linked worktree its own Git directory (`HEAD`, `index`). So commit, amend,
  rebase, reset, checkout, branch and tag create or delete, fetch, pull, push, stash, `pack-refs` and
  `worktree add|remove` all reach every workspace of the repository, and external staging refreshes Changes without a
  file-content change. The Git directories are found from the `.git` entry of the workspace or the nearest folder
  above it (a project below the repository root), never by running Git. Only `worktrees` or `reftable` appearing or
  going restarts the set (a watched Git folder that vanishes is no failure), so the first linked worktree is watched
  and removing the last keeps changes arriving; more worktrees beside an existing one restart nothing. Git watchers
  start before the root's, so a root that cannot be watched (a full inotify table, a refused FSEventStream) leaves
  repository changes watched. `--git-events` checks every operation above from the main checkout, a linked
  worktree, a folder below the root and a WebSocket client; reftable only where Git can create one.
- A fetch that moves a remote-tracking ref raises `BaseMoved`; a stream whose workspace's review target is that ref
  reports a repository change although no file changed ([Git.SPEC.md](Git.SPEC.md#review-target)).
- Safety net for file systems that drop events: `PrewarmWorkspaceAsync` also verifies the repository. It compares a
  digest of the Git metadata's sizes and modification times (no Git process, no file content) with the one last
  verified, and sends a repository change through the open streams when it moved. A Git watcher event clears the
  digest, so only changes the watchers missed cause a second refresh. The workbench calls it when a window takes
  focus; there is no polling.
- The workbench (`WorkspaceWatcher.cs` in the UI) coalesces again: one refresh after 250 ms of quiet, at least once a
  second, and 50 ms for a batch with a repository change, which also advances the workspace's repository revision
  (`Host().GitRevisions`) at once for Git Graph. A refresh re-lists loaded folders (leaving the tree untouched when
  nothing moved), refreshes Specs, reloads clean open documents in place, keeps unsaved editor text, and refreshes
  Changes and open diffs. Document, Git and folder reads start independently so folder enumeration cannot delay
  editor or Git updates. Directory invalidations include open descendants. Markdown reloads preserve the selected
  source/preview mode and its controls. Conflict-checked saves prevent overwriting an agent's version on disk. The UI
  retries a failed stream after one second; the fresh registration rescan and a reload of open documents cover
  changes missed while disconnected.
- Watchers heal. A subscription or pre-warm that finds the root replaced by another directory (its
  creation time changed, the portable stand-in for upstream's inode) restarts the set in place, keeps
  the subscribers and sends them a rescan. A watched root that is deleted or moved is an error that stops its watcher
  (.NET 11): the set is looked for again with the same backoff, and a subscription or pre-warm that finds a folder
  there restarts it at once. Watcher errors, including synchronous startup errors,
  defer recovery off the native callback stack. One pending retry per workspace backs off from 250 ms
  to 30 seconds; duplicate errors cannot multiply retries, and a stable 30 seconds resets the backoff.
  Retries preserve subscriptions and request a rescan, while last-unsubscribe, forgetting and pool
  eviction cancel recovery. Stale callbacks cannot recreate a removed or replaced watcher set.
- `PrewarmWorkspaceAsync` starts the watchers of a workspace a client is about to open, which the
  workbench asks for when a workspace row is pointed at or focused. Watchers without a subscriber form a
  pool of at most eight (`WorkspaceWatches.PrewarmLimit`), the least recently warmed evicted first; a subscription
  takes one over instead of starting another, and one with subscribers is never evicted. A pre-warmed watcher whose
  folder is gone is reaped on the next subscription or pre-warm, and removing a worktree drops its own.
- A watcher that cannot start degrades to read-on-demand with a logged reason; Git failure never blocks
  opening files. A browser tab's host has no file system events, so its stream rescans only on request.

## Watcher hygiene and diagnostics

All host-owned `FileSystemWatcher` instances are admitted through `WorkspaceWatches`; plugin activations
hold named logical leases on that same pool instead of creating independent recursive watchers. A
canonical absolute root (including trailing separator and filesystem-resolved aliases) identifies a
single watcher set. Repeated/concurrent Specs graph and Blueprint reads acquire at most one lease per
activation and workspace. Activation teardown, workspace removal and project close release those leases;
a stale admission completing after teardown or removal must not revive a removed watch. An open plugin
activation may intentionally retain a workspace lease until one of those boundaries, independently of
whether a window currently displays it. Registry removal uses the host's lossless removal event rather
than relying only on the coalescing shared-state snapshots; adding/removing a workspace within one
snapshot interval must still release its lease.

The opt-in `tereditor-WorkspaceWatchers` EventSource (`WatcherTelemetry.cs`) records watcher
allocation/enabling/failure/disposal with root, watched path and generation, and logical lease acquisition/release
with activation owner and lease ID. Enabling it emits catch-up snapshots of retained roots, paths and owners. Its
polling counters are `allocated-watchers`, `enabled-watchers`, `logical-subscriptions`, `idle-roots`,
`pending-retries`, `created-watchers` and `disposed-watchers`. These count managed instances in this host process,
not native FSEventStreams or the system-wide FSEvents pool. Failed instances remain allocated until deferred recovery
or last-release. Successful starts are tracked per instance: a failed set may still contain other enabled
watchers. Every snapshot satisfies `created - disposed == allocated`. Counts from separate host processes must be
collected separately. The framework-owned configuration reload watchers of the standalone `RemoteServer` builder and
of `LoopbackServer` (`McpRoute.cs`) are outside this registry; the embedded listener disables configuration reload.
Browser serving also owns a `PhysicalFileProvider` (static serving makes no explicit `Watch` request). Registry
gauges therefore do not represent every managed watcher in the process. The native probe below includes
intercepted framework streams too.

From the repository root, use the performance toolkit's pinned local tools:

```sh
watcher_pid=12345 # replace with the host process ID
mkdir -p artifacts
(cd performance && dotnet tool restore)
(cd performance && dotnet tool run dotnet-counters -- monitor --process-id "$watcher_pid" --counters tereditor-WorkspaceWatchers)
(cd performance && dotnet tool run dotnet-trace -- collect --process-id "$watcher_pid" --providers tereditor-WorkspaceWatchers --output ../artifacts/watchers.nettrace)
scripts/mise run check:fsevents
```

The last command builds Release and compiles a test-only macOS dyld interposer, injecting it only into
its own checks subprocess (`--native-fsevents`). `-- --no-build` reuses a previously built checks executable. Its
scratch tree and generated dylib are removed on exit. It first proves interception with a known enabled watcher,
then compares actual live/running FSEventStreams across repeated reads, client reconnects and three
real Git-host shutdown/disposal cycles, including metadata/refs watchers. The separate gitless
managed plateau case still asserts one workspace watcher. Create/retain/release accounting is separate from
start/stop/invalidate state; a failed start still owns an allocated stream until release. Unknown operations or
a probe capacity overflow fail the test instead of silently undercounting. The fixed probe table has
4096 slots and retains no released stream history. These are intercepted public API streams in the
owned subprocess, not a measurement of the kernel's global pool or other host processes. The probe
is neither linked into production nor an app setting.

Lease events and catch-up snapshots identify activation owners and exact lease IDs; watcher events
and snapshots identify instance IDs, paths and generations. Counters retain scalar lifetime totals,
not historical paths/owners; polling does not allocate whole registry snapshots. A legitimate idle
pre-warm contributes an allocated instance with zero subscriptions; a failed set can retain instances
and one retry until recovery/disposal. Inspect all these dimensions before diagnosing a leak.

`--watcher-hygiene` verifies repeated/concurrent real Specs and Blueprint reads, shared client leases,
activation owners, disable, project close/reopen and host-runtime teardown against baseline counts.
`--watchers` covers failed synchronous starts, replacement, backoff and cancellation of pending recovery.
The native check on macOS also covers framework-host start/stop/dispose and RPC reconnection; its control
watcher must prove actual API interception before native counts are accepted.
Logical subscription count never substitutes for underlying watcher count when checking resource return.

Verified on macOS arm64: the native probe observed 22 created/22 released streams, peak six, and returned to zero
live/running streams after the gitless plateau/removal case and three real Git-host lifecycles with 24 RPC
reconnects. Each Git host admitted four enabled managed instances (workspace, Git metadata and refs) and four
additional live/running native streams; repeated reads and reconnects did not allocate more. There were zero failed
native starts and zero untracked operations. These scoped subprocess checks include framework-created streams, not
global pool availability or resources of a running user host.

## Not built

- A periodic identity check for a root replaced while its only subscribers stay attached and no client
  subscribes or pre-warms; today such a watcher heals on the next of those or on a watcher error.
- A readiness answer for a subscription; the registration rescan covers it.

## Path spelling

Ported from ThinkRail #775. A directory identity (project root, workspace path, recents) has one stored spelling:
the host's resolved full path (`ProjectPaths.DirectoryIdentity`), with the platform's separators, no trailing
separator except at a root, and case kept (no case folding). Paths take it where they enter: user input
(`~`, and `~\` on Windows), `git rev-parse --show-toplevel` and `git worktree list`. Records stored before the rule
are healed on load and saved with the next write. Workspace-relative paths travel with `/` on every host; the UI's
Files tree joins, splits and compares them with `/` (`HostPaths.Parent/Join/IsUnder`) rather than the client's
separator. Covered by `ProjectPathChecks`; the Windows drive and backslash forms run only on a Windows host and are
unverified here.
