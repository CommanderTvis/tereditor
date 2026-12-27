# Headless tereditor for AI experiments

tereditor can run without a window. It serves its language tools to an agent over MCP, on stdin and stdout, for one project. The Blueprint tool is off by default and you opt in (see [Blueprint tool](#blueprint-tool)). The main use is research: do the language tools help an agent do a task?

To use it in a cloud session of Claude Code on the web, see [headless-cloud.md](headless-cloud.md).

## Run it from the image

```json
{
  "mcpServers": {
    "tereditor": {
      "command": "docker",
      "args": ["run", "-i", "--rm", "--init", "-v", "${PWD}:/workspace", "-v", "tereditor-cache:/cache", "ghcr.io/commandertvis/tereditor:nightly"]
    }
  }
}
```

That is the exact snippet for Docker. With the Blueprint tool, add `"-e", "TEREDITOR_TOOLS_ENABLE=blueprint"` before the image name. With Apple `container` use a host directory for the cache, because it has no named volumes in this form, and make it writable by uid 1654:

```sh
mkdir -p ~/.cache/tereditor && chmod 777 ~/.cache/tereditor
```

```json
{
  "mcpServers": {
    "tereditor": {
      "command": "container",
      "args": ["run", "-i", "--rm", "-v", "${PWD}:/workspace", "-v", "/Users/me/.cache/tereditor:/cache", "ghcr.io/commandertvis/tereditor:nightly"]
    }
  }
}
```

Apple `container` has no `--init` flag and needs absolute host paths for the cache.

### The first start is slow: run `warm` first

A cold cache downloads the pinned runtime and the language server of each language the first time it is used: for C# the .NET SDK (about 650 MB unpacked) and the Roslyn server, for the Bun-based servers about 100 MB. Until that is done, `lsp_*` calls answer `initializing`. A cold start can take from under two minutes to several minutes, depending on the network. With a warm cache the server is ready in a few seconds. Install it before the first session:

```sh
container run --rm -v ~/.cache/tereditor:/cache ghcr.io/commandertvis/tereditor:nightly warm
```

`warm` takes server ids (`csharp`, `typescript`, `python`, `css`, `shell`, `php`, `clangd`, `kotlin`, `java`; default `csharp`), installs the runtimes and servers into `/cache` and exits. A second run returns at once.

Use `-i` so the server can talk to your agent, and `--init` so it shuts down cleanly. The image is for linux/amd64 and linux/arm64 under one tag.

- The `nightly` tag moves to each new build. Every build also has an immutable `sha-<short commit>` tag.
- The headless archives for the cloud setup script are pinned by day instead, see [headless-cloud.md](headless-cloud.md).
- To pin the image, use the digest: `docker pull ghcr.io/commandertvis/tereditor:nightly` then `docker inspect --format '{{index .RepoDigests 0}}' ghcr.io/commandertvis/tereditor:nightly`, and put `ghcr.io/commandertvis/tereditor@sha256:...` in the config.
- The `/cache` volume holds the downloaded runtimes and language servers, and the state. The first run downloads them. Keep the volume to avoid that. A run with `--network none` works only after a run with the same volume has downloaded what the project needs.
- The workspace mount is read-write. The container user has uid 1654. Git accepts a checkout owned by another user.

## Run it from a build

```sh
dotnet run --project src/Tereditor.Host.Headless -c Release -- mcp --workspace /path/to/project
```

In a project's `.mcp.json`:

```json
{
  "mcpServers": {
    "tereditor": {
      "command": "/path/to/tereditor-headless",
      "args": ["mcp", "--workspace", "."]
    }
  }
}
```

The server stops when your agent closes it. A configuration error stops it with exit code 2 and a message.

## Tool names and startup in Claude Code

The server lists its tools at once, on a cold start too. By default there are six `lsp_*` tools. A seventh, `blueprint_check`, appears when you opt in to it. A language that is still installing answers `initializing` when you call it.

Claude Code names a tool `mcp__<server>__<tool>`, where `<server>` is the key in `mcpServers`. With the key `tereditor` they are `mcp__tereditor__lsp_navigate`, `mcp__tereditor__lsp_diagnostics`, `mcp__tereditor__lsp_status`, `mcp__tereditor__lsp_code_actions`, `mcp__tereditor__lsp_rename`, `mcp__tereditor__lsp_format` and `mcp__tereditor__blueprint_check`.

Claude Code starts MCP servers in the background, and a server that has not connected within `MCP_TIMEOUT` (30 s by default) is marked failed. In a Claude Code cloud session do not use a `.mcp.json` or Docker at all: paste `scripts/headless-cloud-setup.sh` into the environment's setup script, see [headless-cloud.md](headless-cloud.md). The rest of this section applies to a `.mcp.json` on your own machine.

Two rules follow:

- `"alwaysLoad": true` puts the tools into the first prompt instead of leaving the agent to find them. It needs a server that starts within a few seconds: the installed binary does, `docker run` with an image pull does not.
- Do not start the server with `docker run` in a cloud session unless the image is already on the VM. The pull takes many seconds to minutes and counts against the 30 s. Use the setup script from [headless-cloud.md](headless-cloud.md) (one archive from the nightly release, no Docker), or set `MCP_TIMEOUT=300000` in the environment variables of the cloud environment and run `docker pull ghcr.io/commandertvis/tereditor:nightly` in the setup script, so the first start only creates the container.

```json
{
  "mcpServers": {
    "tereditor": {
      "command": "${HOME}/.local/bin/tereditor-headless",
      "args": ["mcp"],
      "env": {"TEREDITOR_TOOLCHAINS": "managed"},
      "alwaysLoad": true
    }
  }
}
```

The Docker variant, only with the image pulled beforehand: `"command": "docker"`, `"args": ["run", "-i", "--rm", "--init", "-v", "${PWD}:/workspace", "-v", "tereditor-cache:/cache", "ghcr.io/commandertvis/tereditor:nightly"]`, and the same `alwaysLoad`.

If the agent finds no tools, the server is still connecting or has failed: run `/mcp` (or `claude mcp list`), look again, and do not start the work without the tools.

## Settings

| Setting | Meaning |
| --- | --- |
| `--workspace <dir>` | The project. Defaults to `TEREDITOR_ROOT`, then the current directory. |
| `--arm`, `--disable-tools`, `--enable-tools` | Tool switches, see below. |
| `TEREDITOR_STATE_DIR` | Where settings and language server installs live. Defaults to `~/.tereditor/headless`. |

Tools by default: `lsp_navigate`, `lsp_diagnostics`, `lsp_status`, `lsp_code_actions`, `lsp_rename` and `lsp_format`. Paths are relative to the workspace. The optional `workspace` argument is ignored.

### Blueprint tool

The Blueprint plugin (`blueprint_check`) is off by default, in headless and in the desktop app. To opt in, set `TEREDITOR_TOOLS_ENABLE=blueprint`, pass `--enable-tools blueprint`, or put `enable = ["blueprint"]` under `[tools]` in `.tereditor/mcp.toml`. With the tool off, the server only says how to turn it on. The setting applies to one run.

```json
{
  "mcpServers": {
    "tereditor": {
      "command": "/path/to/tereditor-headless",
      "args": ["mcp", "--workspace", "."],
      "env": { "TEREDITOR_TOOLS_ENABLE": "blueprint" }
    }
  }
}
```

### The workspace root and paths

The server serves one directory, its root: `--workspace`, else `TEREDITOR_ROOT`, else the directory it was started in. If your project is a child of that directory (a cloud session starts in `/home/user`, the project is in `/home/user/demo`), either set `--workspace` or `TEREDITOR_ROOT` to the project, or use paths from the root. The server tells the agent its root at startup.

The `lsp_*` tools take a path relative to the root (`demo/Shapes.cs`) or an absolute path inside it. A relative path that does not exist, but exists under exactly one child directory of the root, is refused with the answer `Did you mean demo/Shapes.cs?`. A path outside the root is refused. Globs and dependency URIs are passed on as they are.

### The Blueprint format

A Blueprint is a Markdown file, `BLUEPRINT.md`. It begins with a YAML block that holds the [A2UI](https://a2ui.org) components and their values. A comment in the text shows where a component belongs and says in words what it is. `blueprint_check` lists the components and names every problem with its line. It also describes the format in brief. An agent gets the full format reference by calling it with `reference: true`.

## Languages

Headless serves the language servers that it can download and check itself, so nothing must be installed on the machine. Each server is downloaded on the first `lsp_*` call (or by `warm`) into the cache and verified. `tereditor-headless languages` prints the list of the build you run.

| Language | Server | Downloaded from |
| --- | --- | --- |
| C# | Roslyn | builds.dotnet.microsoft.com, api.nuget.org, globalcdn.nuget.org |
| TypeScript, JavaScript | typescript-language-server | github.com, registry.npmjs.org |
| Python | Pyright | github.com, registry.npmjs.org |
| CSS, SCSS, Less | VS Code CSS server | github.com, registry.npmjs.org |
| Shell | bash-language-server | github.com, registry.npmjs.org |
| PHP | Intelephense | github.com, registry.npmjs.org |
| C, C++ | clangd | github.com (not needed on linux/arm64, where the image carries it) |
| Kotlin | JetBrains Kotlin LS | download.jetbrains.com |
| Java | Eclipse JDT LS, with a JDK it downloads | download.eclipse.org, github.com (the JDK) |
| Java, Kotlin | IntelliJ server by JetBrains, only when you ask for it (see below), about 380 MB | download.jetbrains.com |

The first call of a language answers `initializing` while it downloads: the network must reach the hosts above (github.com, release-assets.githubusercontent.com, registry.npmjs.org and the others in the row). Later runs on the same cache need no network.

Not available in headless, because the server needs a toolchain that the machine would have to provide:

| Language | Why |
| --- | --- |
| Go | gopls needs the Go toolchain |
| Rust | rust-analyzer needs cargo and rustc |
| Scala | Metals needs Coursier |
| Ruby | ruby-lsp needs Ruby |
| R | needs R |
| PowerShell | needs PowerShell 7 |
| Swift, Dart | they need the machine's own SDK |

They are desktop-only for now. Air Context is not available in headless. Kotlin analyses a single file without a JDK; importing a Gradle or Maven project with Kotlin needs a JDK on the machine. Java needs none: tereditor downloads a JDK into the cache and uses it, also for a Maven or Gradle import.

With `TEREDITOR_TOOLCHAINS=managed` (the image sets it) the servers use only the runtimes tereditor downloads. Outside the image, set it to `managed` too, or tereditor looks for .NET on your PATH. The JavaScript-based servers need no Node or npm.

- `TEREDITOR_TOOLCHAINS` says where runtimes such as .NET come from: `path` (your PATH), `managed` (only the copies tereditor downloads) or `managed-then-path`.
- `TEREDITOR_MANAGED_CACHE` is an absolute path for those copies.
- `TEREDITOR_OFFLINE=1` stops their download. A start that needs a missing one fails at once and names it.

## The IntelliJ server (opt-in)

The IntelliJ server for Java and Kotlin is not part of the default headless roster. Without the flag below it does not exist: it is not in `languages`, the initialize text, the server list or the tool list (there is no `accept_terms` tool), no file is downloaded or written for it, `.kt` files go to the Kotlin server and `.java` files go to the Eclipse JDT server. The desktop app is unaffected.

Java has two servers here, and IntelliJ has priority, as it has for Kotlin. Until you accept its terms (with `accept_terms` after reading them, or `TEREDITOR_ACCEPT_TERMS=intellij`), the Eclipse JDT server answers Java files and the answer carries a hint saying why IntelliJ is not in use. Once the terms are accepted and IntelliJ works, it answers Java and Kotlin and the Eclipse JDT server is not started at all: no process and no JDK use. `warm java` only installs the JDT server and the JDK; it starts nothing.

Ask for it with an environment variable passed into the container:

```json
"args": ["run", "-i", "--rm", "--init", "-v", "${PWD}:/workspace", "-v", "tereditor-cache:/cache", "-e", "TEREDITOR_PREFETCH=intellij", "ghcr.io/commandertvis/tereditor:nightly"]
```

`TEREDITOR_PREFETCH=intellij` (a comma list for other servers with terms) makes the host download the server in the background at start. The download comes from JetBrains and is checked; nothing in it runs before you agreed. Naming `intellij` in `TEREDITOR_ACCEPT_TERMS` also asks for the server.

It is a JetBrains product with its own terms (the JetBrains User Agreement, version 2.0) and its own license. tereditor never accepts for you, and the image holds no acceptance.

1. After the download, `accept_terms` with only the server shows the FULL text of the terms from the file inside the download, with its hash and version, in pages if it is long. Before the download has finished only a summary is shown, and nothing can be accepted.
2. The agent asks you in chat. After your yes it calls `accept_terms` with the hash and your answers to two questions JetBrains asks: your region, and whether usage statistics go to JetBrains. The tool only works with the exact hash of the downloaded text. Nothing technical stops an agent from calling it without asking you, so read what it reports.
3. If your MCP client supports elicitation, the host asks you directly and shows the terms with Accept and Decline; a client that cannot show a long text gets the first pages and the instruction to read the rest through `accept_terms`. A Decline, a failure or no elicitation falls back to the text, and a declined prompt is not repeated in the same run.
4. To accept without a question, also set `TEREDITOR_ACCEPT_TERMS=intellij` and your answers: `INTELLIJ_REGION` (`europe`, `africa`, `americas`, `apac`, `china`, `middle_east`, `oceania`) and `INTELLIJ_DATA_SHARING` (`full`, `anonymous`, `none`). `intellij:<hash>` accepts only the exact text that hash names. With both `TEREDITOR_PREFETCH=intellij` and `TEREDITOR_ACCEPT_TERMS=intellij` the host downloads and then starts the server. A missing or unknown answer means no acceptance, and stderr says why.
5. A yes given to `accept_terms` or a prompt is stored in the state directory, so it lasts as long as the state: with the cache volume mounted it survives restarts, without a volume it lasts until the container is gone. tereditor records the acceptance only after the download is installed and its terms match.
6. The license: there is no trial and no sign-in here, because there is no window. The server needs a license you own, in one of these ways (a license the server finds itself also counts):
   - Your personal license, mounted as a directory (see "Your own license, mounted" below).
   - `-e INTELLIJ_SERVER_LICENSE=...` (the code itself), `-e INTELLIJ_SERVER_LICENSE_FILE=<file, directory or the downloaded zip>`, or `-e JETBRAINS_LICENSE_SERVER=<url>`. `INTELLIJ_SERVER_LICENSE` wins over a mounted license; so does `JETBRAINS_LICENSE_SERVER`.

   If the project needs a JDK that is not in the image, give the server one with `lsp_status` operation `configure` and the `projectJdk` setting.
7. When IntelliJ takes over: once it works, it replaces the Kotlin server for `.kt` and is the only server for `.java`. Working means the terms are accepted, it started and it is licensed. If any of these fails (not accepted, fails to start, no license or an expired one), the previous server keeps serving, nothing regresses, and the answer carries a hint saying why IntelliJ is not in use. There is no setting to keep the old server once IntelliJ works. `retry` for `intellij` tries it again.
8. `warm intellij` downloads the server and prints the terms (exit 2) unless the consent variable is set.

### Your own license, mounted

If you own an IntelliJ IDEA license, use JetBrains' offline activation code. On account.jetbrains.com, open Licenses, choose the license and use "Download a code for offline activation". That gives a zip named `<LICENSEID> - <your account email>.zip` holding two one-line text files, `... - for 2018.2 or later.txt` and `... - for 2018.1 or earlier.txt`. Only the first one is used here; the second is for old IDEs.

Put the zip, as downloaded, in a directory of its own (the extracted text files work too, or one bare file holding the code) and mount it read-only at `/license`. The host finds it without any flag:

```sh
mkdir -p ~/jetbrains-license && mv ~/Downloads/*.zip ~/jetbrains-license/
docker run -i --rm --init -v "$PWD:/workspace" -v tereditor-cache:/cache -v ~/jetbrains-license:/license:ro \
  -e TEREDITOR_PREFETCH=intellij ghcr.io/commandertvis/tereditor:nightly
```

In `.mcp.json` the `args` pass through no shell, so `~` is not expanded there; use `${HOME}`:

```json
"args": ["run", "-i", "--rm", "--init", "-v", "${PWD}:/workspace", "-v", "tereditor-cache:/cache", "-v", "${HOME}/jetbrains-license:/license:ro", "-e", "TEREDITOR_PREFETCH=intellij", "ghcr.io/commandertvis/tereditor:nightly"]
```

tereditor copies the code to a private file under `/cache` (never into `/license`) before the server starts. The code is never logged. `INTELLIJ_SERVER_LICENSE_FILE` may also name the file, the directory or the zip, in place of the mount. A directory with several licenses uses the one that includes IntelliJ IDEA; if more than one does, the answer lists their ids and you mount a directory with just one.

To see whether it worked, ask the agent to call `lsp_status` with operation `servers`. The IntelliJ row says whether the mounted license was found, and whether the server accepted it. The same note goes to stderr at start. An expired-looking license is still handed to the server, which decides. The license stays your own: do not share a container that holds it.

## Tool switches and the call log

Both live in one file, `.tereditor/mcp.toml` in the project. Without the file, the language tools are offered and nothing is logged or written.

```toml
version = 1

[tools]
disable = ["blueprint_check"]        # these tools do not exist for the run
# enable = ["blueprint"]     # opt in to blueprint_check (off by default)
# allow = ["lsp_navigate"]           # if set, only these exist (disable still wins)

[tools.lsp_navigate]
operations = ["definition", "references"]   # lsp_navigate (also incomingCalls, outgoingCalls, request), lsp_status (also capabilities), lsp_code_actions, lsp_rename, lsp_format
[tools.lsp_code_actions]
operations = ["list", "preview"]            # read-only: apply is removed
[tools.lsp_diagnostics]
enabled = false

[log]
enabled = false                      # opt in
level = "meta"                       # meta | args | full
max_result_chars = 4000              # full level only
max_file_kb = 51200                  # the log stops here
dir = ".tereditor/runs"              # relative to the project

[arms.nolsp]                         # same keys as the top level: tools and log
tools.disable = ["lsp_navigate", "lsp_diagnostics", "lsp_status"]
```

Unknown keys, wrong types and unknown operations are errors. The server exits with code 2 and names the file, the line and the key. An unknown tool name only gives a warning.

An arm replaces the top-level value of every key it sets. Precedence, lowest to highest: defaults, the top level of the file, the selected arm, environment variables, flags.

| Setting | Environment | Flag |
| --- | --- | --- |
| Arm | `TEREDITOR_ARM` | `--arm <name>` |
| `tools.disable` | `TEREDITOR_TOOLS_DISABLE` (comma list) | `--disable-tools <a,b>` |
| `tools.allow` | `TEREDITOR_TOOLS_ALLOW` (comma list) | |
| `tools.enable` | `TEREDITOR_TOOLS_ENABLE` (`blueprint`) | `--enable-tools <a,b>` |
| `log.enabled` | `TEREDITOR_LOG` (`0` or `1`) | |
| `log.level` | `TEREDITOR_LOG_LEVEL` | |
| `log.dir` | `TEREDITOR_RUNS_DIR` | |

An empty variable counts as unset. A selected arm that the file does not define is an error.

A switched-off tool does not exist for the agent. Narrowed operations are refused when called. Tool descriptions are not rewritten, so the `lsp_navigate` text still names operations you removed.

Show the result without starting anything: `tereditor-headless check-config --workspace . --arm nolsp` prints the effective configuration as JSON and exits 0, or 2 for an invalid one. The tool list in it assumes the full roster.

### The call log

With `log.enabled`, each run writes `<dir>/<session>.jsonl`. The session name is announced on stderr. This is the one case where tereditor writes more than shareable configuration into `.tereditor`. Add `.tereditor/runs/` to `.git/info/exclude`, or set `TEREDITOR_RUNS_DIR` to a separate mount.

Each line is one event: `start`, `call` or `end`. A call line has the tool, its operation, how long it took, whether it failed and how big the result was. Level `args` adds the arguments, each cut at 500 characters. Level `full` adds the result, cut at `max_result_chars`. At `max_file_kb` the log stops with one warning on stderr.

### A/B experiment: language tools on and off

Commit one `.tereditor/mcp.toml` with `[arms.nolsp]` as above, then give the agent two server entries on the same image. Each run uses one of them.

```json
{
  "mcpServers": {
    "tereditor": {
      "command": "docker",
      "args": ["run", "-i", "--rm", "--init", "-v", "${PWD}:/workspace", "-v", "tereditor-cache:/cache",
               "-e", "TEREDITOR_ARM=lsp", "-e", "TEREDITOR_LOG=1", "ghcr.io/commandertvis/tereditor:nightly"]
    }
  }
}
```

Save the second file with `TEREDITOR_ARM=nolsp` and pass each to its own run with `claude --mcp-config <file> --strict-mcp-config`. Define an `[arms.lsp]` table too, even an empty one, because an undefined arm is an error. Logs land in `.tereditor/runs/` of the project.

Comparing the arms with `jq`, one directory of logs per arm:

```sh
# calls per tool
jq -r 'select(.ev=="call") | .tool' runs/*.jsonl | sort | uniq -c
# totals: calls, tool time, errors, bytes returned
jq -s '[.[]|select(.ev=="call")] | {calls:length, ms:(map(.durationMs)|add), errors:(map(select(.isError))|length), chars:(map(.resultChars)|add)}' runs/*.jsonl
# error rate per tool
jq -s '[.[]|select(.ev=="call")] | group_by(.tool) | map({tool:.[0].tool, calls:length, errors:(map(select(.isError))|length)})' runs/*.jsonl
# slowest ten calls
jq -s '[.[]|select(.ev=="call")] | sort_by(-.durationMs) | .[:10] | map({tool,operation,durationMs})' runs/*.jsonl
```
