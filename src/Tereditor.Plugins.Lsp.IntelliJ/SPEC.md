---
id: module-plugin-lsp-intellij
type: module-design
status: draft
title: Java / Kotlin (IntelliJ) — a language server as a builtin plugin
parent: group-plugins-language-servers
depends-on: [module-plugin-code-intelligence, module-plugin-api]
references: [module-host-language]
tags: [plugins, language]
---

# Java / Kotlin (IntelliJ) language server plugin

`lsp-intellij` ships enabled and depends on `code-intelligence`. Its host half, `IntelliJPlugin` (a
`LanguageServerPlugin`, Plugin API H21), provides one server and has no UI half, methods, channels or plugin settings.
The facts below are that class's `LanguageServerSpec`. What every server shares is in
[language services](../Tereditor.Host.Core/Language/SPEC.md), including the provider choice, the terms review and its
records ("Optional IntelliJ Java/Kotlin provider"); this spec owns what the plugin itself does.

## Server

- Id `intellij`: IntelliJ Java and Kotlin · JetBrains, build `263.7084.0`. It needs a JetBrains license: a free 30-day
  trial per build in the desktop app, then an IntelliJ IDEA Ultimate subscription, an activation code or a license
  server.
- Launch: `<installation>/bin/intellij-server --stdio --system-path <session directory> --eula <first 16 hex digits of
  the EULA's SHA-256>`, with `INTELLIJ_REGION` and `INTELLIJ_DATA_SHARING` from the recorded terms answers and
  `IJ_LAUNCHER_DEBUG` removed. Overrides are refused, and so are `--stdio`, `--eula` and `--system-path` in configured
  arguments. Not PATH-capable.
- Files: `.java`, `.kt`, `.kts`, `.kotlin_builtins`. It replaces `java` and `kotlin` once chosen.
- Source: `download.jetbrains.com/language-server/intellij-server`, one archive per platform (macOS, Linux and
  Windows, each x64 and arm64), SHA-256 pinned from JetBrains' catalog for the official Neovim client
  (`IntelliJDistribution`). Extraction is bounded (3 GiB, 100,000 entries) and refuses paths and links that leave the
  installation; the product code (`ILS`), build number, launcher and `EULA.txt` are checked. A user-selected
  installation directory is used as is.
- Needs: nothing; the archive bundles its JVM.
- Manifests: `pom.xml`, `settings.gradle(.kts)`, `build.gradle(.kts)`, `workspace.json`.
- Settings: no named settings; the installation and JVM project option groups (`installationPath`, `projectJdk`,
  `buildTool`).
- Hosts: headless yes, but only when the environment names `intellij` (see Headless); refused on a pure web host.

It reads `jar:` and `jrt:` sources through the server's `decompile` command (at most 1 Mi characters), waits up to 15
minutes for `initialize` (progress token `tereditor-intellij-init`), and treats every server exit alike: the build is
licensed through the protocol, not an exit code.

## Initialization and build import

`JvmInitialization` turns IntelliJ extensions, lazy intentions and run code lenses off, sends `projects` as an array,
maps `buildTool` to `buildTools` for the workspace, and sets `indexDir` (see Primed index). The project JDK the host
resolves (`projectJdk`, then `defaultSdk`, `.sdkmanrc`, SDKMAN) is `defaultSdk` for analysis and the `java-home` of a
discovered root Gradle or Maven import; it is not the server runtime, and the start logs which JDK it is. The Kotlin
plugin keeps its own copy of this code without the index directory and Maven lookup.

The importer is the server's own: given `pom.xml` it runs the project's Maven Wrapper (`mvnw`, logged as
`Using Maven: <checkout>/mvnw`), and given a Gradle build it uses the Gradle wrapper's pinned distribution through the
Tooling API, so a project with a wrapper needs no `mvn` or `gradle` on PATH; one without a wrapper needs them there.

Before a Maven import (Maven chosen, a `maven` project, or a lone root `pom.xml`) the plugin looks for Maven: `mvn` on
PATH, `MAVEN_HOME`, `M2_HOME`, then the project's `mvnw`, and logs what it found (`Maven: Using <path> (<source>)`).
When none exists the start fails with "Maven was not found, so this project cannot be imported. Install Maven and put
mvn on PATH, set MAVEN_HOME, or add mvnw to the project." No Maven is downloaded.

The server may leave `mavenPluginInstall-pom*.xml` files in the workspace or a manifest's directory. The plugin records
those names when a Maven session starts and, on server messages (at most every 10 s), deletes only matching regular
files that appeared afterwards; a file that existed before, a link or any other name stays. Check mode
`--intellij-maven` covers discovery, the missing-Maven error and this guard.

A Gradle toolchain that asks for another Java version (`languageVersion=21`) fails the import when that JDK is missing
and no toolchain download repository is configured; set `projectJdk` to a matching JDK. Gradle dependency verification
applies to the import too: it also requests `-sources.jar` and `-src.zip` files that `gradle/verification-metadata.xml`
may not list, and a rejected file fails the import.

## Import failure

The server never reports a failed Gradle or Maven import through the protocol: answers then come back empty or wrong
while the process looks healthy. The plugin names the server's log (`LogFiles`: `log/intellij-server.log` under the
session directory, or under `system/`) and finds the failure in it (`ImportFailure`, `IntelliJImport`). A Gradle import
writes `[IMPORT PROGRESS]: Run build started`, then `Run build failed` or `Run build succeeded`, and after a failure the
build tool's own words as `[IMPORT ERR]:` lines up to `* Try:`. The last run decides, and a block still being written is
read again later. The reported line (at most 300 characters, with a hint) is the first known cause ("Cannot find a Java
installation", "Toolchain download repositories have not been configured", "Dependency verification failed"), else the
first Kotlin script error (`build.gradle.kts:3:32: ...`), else the line under `* What went wrong:`. Maven's log lines
were never seen live, so only the phrases "import failed" and "Failed to import" cover it. How the host reads the log
and marks answers is in [language services](../Tereditor.Host.Core/Language/SPEC.md#import-failure). Check:
`--language-stall`.

The host's stall warning applies to this server like any other: after the progress line (such as `2%; Gradle`) has not
changed for 5 minutes, the status detail adds `no progress for N min at "<line>"`, for Gradle the usual causes, and one
block with the session directory and the last 20 server lines, which the first warning also writes to the language log
(`LanguageSession.StallText`, check `--language-stall`). The cause of the stall in a Kotlin Multiplatform project
(issue 65) is not reproduced.

## License and consent

The server licenses itself over `jetbrains/licensing/*` requests and the `jetbrains/licensing/state` push (the client
advertises `experimental.licensingUi`, which makes the server push whole states and stop its own warnings; it also accepts
`window/showDocument` for the sign-in page). The license store belongs to the operating-system user and only the
server writes it; tereditor never reads or writes it. The plugin tracks the last state per session, publishes a projection
(`kind`: `licensed`, `session-expired`, `grace`, `parked`, `unlicensed` or `authenticating`, with the message, source, days left,
valid-through date, grace deadline, account, license server, subscriptions, a notice and the sign-in page) and, while
`parked`, `unlicensed` or `authenticating`, holds language answers with the state's message plus "Open Settings, Code
Intelligence, Java / Kotlin (IntelliJ) to activate a license." (for example "No active license. Activate a license to use
Java and Kotlin features. Open Settings, …"). A server that never pushes a state is not held. The notice reads "The trial
ends in N days" at 7 days left or fewer (tomorrow, today), and the grace and parked messages as JetBrains words them. A
server without any license is offered `discovery/autoActivate` once.

Actions: `refresh` (`state/get`), `trial`, `signIn` (`jba/login`; the server waits up to five minutes in the browser, so the
request waits six; canceling it signs out so the server stops waiting; one valid subscription is used at once, several are
offered through `useSubscription`), `cancelSignIn`, `signOut`, `code` (`activationCode/use`, whitespace removed), `codeFile` (a path on the host to the zip downloaded from the JetBrains portal, a text file or a directory; the path may be quoted, a `file://` address or start with `~`. A zip is read by entry names matched in any case: the text file "for 2018.2 or later" first, else a text file that names neither version, else the one "for 2018.1 or earlier"; a zip with no text file is refused. Read by the same code as the mounted license, then sent as `code`; the file must exist and hold a code, and no answer repeats the code),
`serverAdd` (http/https only), `serverReconnect`, `serverRemove` and `removeLicense` (by license source: unuse subscriptions,
disable the activation code, or remove the license server). A license set by `INTELLIJ_SERVER_LICENSE`,
`INTELLIJ_SERVER_LICENSE_FILE` or `JETBRAINS_LICENSE_SERVER` overrides the store, so activation actions (`trial`, `signIn`, `useSubscription`, `code`, `codeFile`, `serverAdd`) refuse and say so.
The Code Intelligence workspace settings show the state, trial days, the notice and the actions, and open the sign-in page
in the browser of the machine running the UI.

Offline activation code (headless): a directory or file mounted at `/license`, or named by `INTELLIJ_SERVER_LICENSE_FILE`, is taken as input before launch: the downloaded zip (its entry "for 2018.2 or later" only), the extracted text files, or one bare file. The shape is checked (license id, three base64 parts, JSON starting with `licenseId`); a directory with several licenses uses the one that includes IntelliJ IDEA, else reports the ids as ambiguous. The chosen code is written to a private file in the launch's session directory (under the cache, never into the mount) and only that path is set as `INTELLIJ_SERVER_LICENSE_FILE` for the server, which reads it into memory (its documented semantics); `INTELLIJ_SERVER_LICENSE` and `JETBRAINS_LICENSE_SERVER` win and the mount is then ignored. The license id, a kind (`provided`, `expired`, `invalid`, `ambiguous`, `unreadable`, `unchecked`, `overridden`) and a sentence are published as `mountedLicense` and added to the hold message; the code, the file names and the account never appear in a message, argument or log. An expired-looking license is still handed over. Not verified against a real server.

First-start consent: the terms review asks the region (`europe`, `africa`, `americas`, `apac`, `china`, `middle_east`,
`oceania`) and data sharing (`full`, `anonymous`, `none`), unanswered until chosen (`IntelliJTerms`). The launch passes
them as `INTELLIJ_REGION` and `INTELLIJ_DATA_SHARING` and refuses to start without recorded answers. The pinned terms are
the JetBrains User Agreement 2.0 (`TermsSha256`).

Checks: `--intellij-license`, `--intellij-license-ui`, `--intellij-license-mount`. They use a fake licensing server; no
run against a real sign-in, trial or license store is recorded (only the user may touch that store).

## Headless

Without a window the server exists only when the environment names `intellij` in `TEREDITOR_PREFETCH` or
`TEREDITOR_ACCEPT_TERMS`. The host then downloads the pinned archive, shows the full terms from it, and asks for the same
agreement with a tool, a prompt or an environment variable. Headless never starts the trial and never signs in: it needs
a license from the environment, the `/license` mount or the server's discovery, and an unlicensed server is superseded by
the previous one (the hold message names those routes).

## Superseded builds

Managed builds live in `servers/intellij/<build>-<platform>`. When one installs and passes its checksum, older managed
builds of the same platform beside it, and `.expired` markers left by earlier tereditor versions, are removed in the
background. A user-selected installation, the installed build, other platforms and any build a session of this process
still runs from (known by its session directory) are kept; a deletion that fails is ignored and retried at the next
install. A session of another tereditor process on the same machine is not known, so its build can be removed.

## Primed index in new workspaces

Each launch passes `indexDir = <session directory>/index` (unless the workspace's initialization options name one), so
the index (a RocksDB database plus `workspace-model-v2.cache`) lives in the launch's own directory and is removed with
it. Without `indexDir` the server puts it under `<system path>/workspaces/<32-hex key of the workspace>/index/intellij-server`;
the shared `system/index` holds nothing (4 KiB), and no shared-index plugin ships, so a copy without the per-workspace
directory gains nothing. The server stores project paths relative to its workspace folders, so an index copied from
another checkout of the same project opens as is: the log reads `Workspace model restored from cache`, indexing takes
a fraction of a second, and workspace symbols resolve to the new checkout's files.

The plugin's `PrimeWorkspaceAsync` (`IntelliJIndexPrimer`) takes the newest session index in the source checkout's
state directory, which exists while that checkout's server runs, and copies it (APFS clones) into
`<target state>/primed-index` through a staging directory. It skips an index with any file written in the last 2 s and
discards the copy when the source's file list, sizes or times changed meanwhile: the server does not recover from a
RocksDB copy missing a file (it fails to open it), so only a copy of an idle, unchanged index is kept. It never
replaces an existing primed index. The workspace's first launch moves the primed index into its session directory as
its `indexDir`. Check mode `--workspace-clone` covers the copy, the idle and replace rules, and the claim.

Measured once each (Apple silicon, build 263.6379.0, Temurin 21, wrapper caches and `~/.m2` warm, time from launch to
`intellij/ready-for-test`, a fresh `--system-path` per run) on a Maven project (guava, jackson-databind, commons-lang3;
Maven Wrapper 3.3.2, Maven 3.9.10) and a Gradle project (Kotlin 2.1.21, guava, kotlinx-coroutines,
jackson-module-kotlin; Gradle wrapper 8.14.3), each a Git repository with a second worktree:

| Run | Maven | Gradle |
| --- | --- | --- |
| (a) main checkout, cold | 38.7 s | 23.7 s |
| (b) worktree, cold | 23.3 s | 22.8 s |
| (c) worktree, system directory copied without `workspaces/` | 19.4 s | 50.5 s |
| (d) worktree, main's `workspaces/<key>` copied under the worktree's key | 5.4 s | 3.7 s |
| worktree, main's index passed as `indexDir` | 5.2 s | — |

Cold indexing took 14–43 s of each cold run and 0.2–0.3 s of each primed one; the per-workspace index was 397 MB
(Maven) and 369 MB (Gradle). (c) is a cold start; its spread is run-to-run noise.
