namespace Tereditor.Plugins.ClaudeCode.Host.Teams;

/// <summary>
/// The <c>tmux</c> script tereditor puts first on PATH for a Claude Code launch with teammates as terminals. It answers only
/// the calls Claude Code makes for its own teammate server (<c>tmux -L claude-swarm-&lt;pid&gt; …</c>) and its <c>tmux -V</c>
/// probe, by posting the arguments to the host; everything else runs the user's own tmux, found on PATH after this directory.
/// </summary>
public static class TmuxShim
{
    public const string DirectoryVariable = ClaudeCodeContract.TmuxShimDirectoryVariable;

    // The host route answers 200 with what tmux prints on stdout, or 422 with what it prints on stderr (tmux exits 1 then).
    // The arguments go as NUL-terminated words, so any byte but NUL survives. The URL comes from the terminal's own status
    // address, whose token the host checks: without it, or outside tereditor, every call goes to the real tmux.
    public const string Script = """
        #!/bin/sh
        # tereditor's tmux for Claude Code agent teams. Calls for Claude Code's teammate server go to the tereditor host,
        # which opens each teammate as a terminal; every other call runs your own tmux. See the Claude Code plugin's SPEC.md.
        shim_dir=$(CDPATH= cd -- "$(dirname -- "$0")" 2>/dev/null && pwd)
        real_tmux() {
        	old_ifs=$IFS
        	IFS=:
        	for dir in $PATH; do
        		case $dir in /*) ;; *) continue ;; esac
        		[ "$dir" = "$shim_dir" ] && continue
        		if [ -x "$dir/tmux" ] && [ ! -d "$dir/tmux" ]; then
        			IFS=$old_ifs
        			exec "$dir/tmux" "$@"
        		fi
        	done
        	IFS=$old_ifs
        	return 1
        }
        ours=
        case ${1-} in
        	-L) case ${2-} in claude-swarm-*) ours=1 ;; esac ;;
        	-V) real_tmux "$@" ;;
        esac
        status_url=${TEREDITOR_AGENT_STATUS_URL-}
        if [ -z "$ours" ] || [ -z "$status_url" ]; then
        	if [ "${1-}" = -V ] && [ -n "$status_url" ]; then echo "tmux 3.4"; exit 0; fi
        	real_tmux "$@"
        	echo "tmux: not found (tereditor's tmux only serves Claude Code teammates)" >&2
        	exit 127
        fi
        tmux_url=$(printf '%s' "$status_url" | sed 's#/status/#/tmux/#')
        out=$(mktemp "${TMPDIR:-/tmp}/tereditor-tmux.XXXXXX") || exit 1
        code=$(for word in "$@"; do printf '%s\000' "$word"; done | curl --silent --max-time 60 --output "$out" \
        	--write-out '%{http_code}' --header 'Content-Type: application/octet-stream' --data-binary @- "$tmux_url" 2>/dev/null)
        case $code in
        	200) cat "$out"; rc=0 ;;
        	422) cat "$out" >&2; rc=1 ;;
        	*) echo "tmux: tereditor did not answer (HTTP ${code:-none})" >&2; rc=1 ;;
        esac
        rm -f "$out"
        exit $rc

        """;

    /// <summary>Writes the script into <paramref name="directory"/> as an executable <c>tmux</c>, unless it is there already; returns the directory.</summary>
    public static string Install(string directory)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "tmux");
        var text = Script.Replace("\r\n", "\n", StringComparison.Ordinal);
        if (!File.Exists(path) || File.ReadAllText(path) != text)
        {
            var temporary = path + "." + Environment.ProcessId + ".tmp";
            File.WriteAllText(temporary, text);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                    UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            File.Move(temporary, path, true);
        }
        return directory;
    }

    /// <summary>Splits a request body of NUL-terminated words.</summary>
    public static IReadOnlyList<string> Words(ReadOnlySpan<byte> body)
    {
        var words = new List<string>();
        while (body.Length > 0)
        {
            var end = body.IndexOf((byte)0);
            if (end < 0) { words.Add(System.Text.Encoding.UTF8.GetString(body)); break; }
            words.Add(System.Text.Encoding.UTF8.GetString(body[..end]));
            body = body[(end + 1)..];
        }
        return words;
    }
}