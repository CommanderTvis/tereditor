# Install, update and remove sfah

The user agreed to one thing by adding this skill: installing this program in
their home folder without administrator rights. Never use `sudo`, never edit
shell files, and do not connect repositories you are not working in.

## Install

It needs a .NET SDK for C# or a JDK 21 or newer for Kotlin, which you do not
install. On macOS (Apple Silicon) and
Linux:

    curl -fsSL "${SFAH_URL_BASE:-https://github.com/CommanderTvis/software-factory-at-home/releases/download/nightly-2026-12-28}/install.sh" | sh && ~/.local/bin/sfah --version

The installer checks the archive against its SHA-256. The program goes to
`~/.local/share/sfah`, a link to it to `~/.local/bin/sfah`, its cache and logs
later to `~/.sfah`. A version number at the end means success. If
`~/.local/bin` is not in PATH, call `~/.local/bin/sfah` by its path.

On Windows:

    winget install --id @WINGET_ID@ --exact --source commandertvis --scope user --disable-interactivity

If winget does not know this source, stop: adding a source needs administrator
rights and is up to the user.

If the address in the command above is still a placeholder between at signs, this
skill came from the repository itself (the Claude Code plugin): use
`https://github.com/CommanderTvis/software-factory-at-home/releases/download/nightly`
in its place.

If any of this fails or is refused, use `dotnet build` or `./gradlew` and
say so in one line.
An address or id that still looks like `@...@` means that nothing is published
yet.

## Substitute dotnet build and test

Do this only when the user asks to turn it on in a project. It is the one change
to a project file this skill allows, and only in the file that already pins the
SDK. No source file changes, and the commands stay the usual ones.

Once per user, after the install: `~/.local/bin/sfah front`. It creates
`~/.sfah/front/dotnet`, the folder that the project lines below put first in PATH.

### mise

Add to the project's `mise.toml`, keeping what is there. The version is 11.0.100
or 10.0.404:

    [tools]
    dotnet = "11.0.100"

    [env]
    _.path = ["{{env.HOME}}/.sfah/front"]

Then run `mise trust` and `mise install` in the project. Use `mise exec -- dotnet
build` and `mise exec -- dotnet test`, or plain `dotnet build` where mise is
activated. Shims do not work: a PATH with only `~/.local/share/mise/shims` runs
the stock SDK, because mise starts the SDK from its own folder and skips
`_.path`. `mise exec -- which dotnet` ends in `.sfah/front/dotnet` when it works.

### Nix

Add to the project's `flake.nix`. The address of sfah is not published yet, so
this does not work until it is (`OWNER/REPO` is then replaced):

    inputs.sfah.url = "github:OWNER/REPO?dir=packaging/nix";
    inputs.sfah.inputs.nixpkgs.follows = "nixpkgs";

and in the outputs, for the devShell:

    devShells.${system}.default = pkgs.mkShell {
      packages = [ pkgs.dotnetCorePackages.sdk_11_0 sfah.packages.${system}.default ];
      shellHook = ''eval "$(sfah front)"'';
    };

Use `nix develop -c dotnet build` and `nix develop -c dotnet test`.

### What each way substitutes

| Way | Substituted | Stays stock | Checked |
|---|---|---|---|
| mise `_.path`, with `mise exec --` or an activated shell | `dotnet build`, `dotnet test` | restore and publish (their store works as before), `dotnet run`, `dotnet pack`, all other commands | clean HOME: output and exit code equal to stock, also for a build with an error |
| mise shims | nothing: the SDK runs stock | everything | shown, not fixed |
| Nix devShell | `dotnet build`, `dotnet test` | the same | clean HOME: output and exit code equal. nixpkgs has SDK 11.0.101, no worker is built for it, so the daemon compiles with the stock csc |
| `sfah link` (MSBuild import) | csc in `dotnet build` of a linked git repository | restore, publish, run | from before this table |
| asdf | nothing yet. A plugin could put the stand-in in its bin folder, as `_.path` does | everything | not built |
| SDKMAN! | nothing: it has no .NET candidate, and `.sdkmanrc` pins JVM tools | everything | not built |
| `global.json` | nothing: it chooses the SDK version. An MSBuild SDK there needs a package, which changes the project | everything | not built |
| Gradle wrapper | nothing for C#: it chooses Gradle. For Kotlin, `sfah check` | everything | not built |

To remove it from a project, delete the lines above from its file. `sfah uninstall`
deletes `~/.sfah`, so after it the `_.path` and `shellHook` lines point nowhere:
remove them too, and tell the user.

## Update

Run the install command again (on Windows `winget upgrade` with the same
options). Linked repositories stay linked. Update when `sfah check` says it has
no worker for the project's .NET SDK, once; if it still says so, that SDK is not
supported and `dotnet build` is the way.

## Remove

Only when the user asks:

    sfah uninstall

It stops the daemon, returns every linked repository to the stock compiler and
deletes the program, its link and `~/.sfah`. On Windows run
`winget uninstall --id @WINGET_ID@ --exact` after it. To return only one
repository, run `sfah unlink` there instead.

This skill stays: tell the user to remove it too, or a later task installs the
program again. `bunx skills remove software-factory-at-home` does it (`-g` if it
was added for all projects).
