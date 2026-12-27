#!/bin/sh
# Code-intelligence reminders for Claude Code sessions tereditor starts, including subagents (plugin hooks fire for
# their tool calls too, and SubagentStart reaches the subagent that never sees the appended system prompt).
#
#   code-intel.sh session    SessionStart: a short reminder naming lsp_navigate and lsp_diagnostics.
#   code-intel.sh subagent   SubagentStart: the same, for the subagent.
#   code-intel.sh pretool    PreToolUse on Grep, Glob and Bash: when the search targets a C#/code symbol, an
#                            advisory note with the equivalent lsp_navigate call. Never blocks: no permission
#                            decision, always exit 0. Rate-limited per session and agent (first time, then every
#                            CODE_INTEL_EVERY-th code-symbol search) with a counter under $TMPDIR.
#
# POSIX sh and awk only (no jq), so it runs wherever Claude Code runs hooks (sh on macOS/Linux, Git Bash on
# Windows). Silent without tereditor's MCP server (THINKRAIL_MCP_URL), where the tools it names do not exist, and while
# that server lists no lsp_navigate (language servers turned off in Settings). It asks each time, so the switch applies
# to running sessions; without curl or an answer the reminder stays.
#
# hooks.json starts this for Bash only when an "if" condition names one of the search tools. Claude Code before 2.1.85
# ignores "if" and runs it for every Bash call, which only costs a process: the script checks the command itself.

[ -n "${THINKRAIL_MCP_URL:-}" ] || exit 0

# True only when the server answered with a tool list that has no lsp_navigate.
lsp_off() {
	command -v curl >/dev/null 2>&1 || return 1
	LISTED=$(curl --silent --fail --noproxy '*' --max-time 2 --header "Content-Type: application/json" \
		--data-binary '{"jsonrpc":"2.0","id":1,"method":"tools/list"}' "$THINKRAIL_MCP_URL" 2>/dev/null) || return 1
	case $LISTED in
		*'"name":"lsp_navigate"'*) return 1 ;;
		*'"tools":['*) return 0 ;;
		*) return 1 ;;
	esac
}

# The session's appended prompt (TEREDITOR_CLAUDE_PROMPT_FILE) names this project's servers and a real example; the
# reminder repeats those, or stays generic before the host has read the project's languages.
SERVERS=''; EXAMPLE=''
if [ -r "${TEREDITOR_CLAUDE_PROMPT_FILE:-}" ]; then
	SERVERS=$(awk '/^This project.s language servers/ { on = 1; next } on && /^- `/ { sub(/^- `/, ""); sub(/`.*/, ""); printf "%s%s", (n++ ? ", " : ""), $0; next } on { exit }' "$TEREDITOR_CLAUDE_PROMPT_FILE" 2>/dev/null)
	EXAMPLE=$(awk '/^Examples in this project/ { getline; sub(/^- `/, ""); sub(/`.*/, ""); gsub(/": /, "\":"); gsub(/, "/, ",\""); print; exit }' "$TEREDITOR_CLAUDE_PROMPT_FILE" 2>/dev/null)
fi
[ -n "$EXAMPLE" ] || EXAMPLE='{"operation":"references","query":"TypeName","workspace":"<absolute path>"}'
REMINDER="tereditor code intelligence: for code questions use lsp_navigate before grep, by name with no position, e.g. $EXAMPLE (also definition, implementation, hover; symbols/symbolBody with a path).${SERVERS:+ Servers for this project: $SERVERS.} grep misses implementations, overloads, partial classes, generated and platform-specific code; keep it for literals, config and docs. Diagnostics from servers already running arrive after each edit; still run lsp_diagnostics with paths on every edited file before reporting (it starts servers and covers skipped files) and for broader scans. Pass the absolute workspace to every tereditor tool."

context() {
	# $1 event name, $2 text without double quotes or backslashes needing more than the escaping below.
	printf '{"hookSpecificOutput":{"hookEventName":"%s","additionalContext":"%s"}}\n' "$1" "$(printf '%s' "$2" | sed 's/\\/\\\\/g; s/"/\\"/g')"
}

case "${1:-}" in
	session) lsp_off || context SessionStart "$REMINDER"; exit 0 ;;
	subagent) lsp_off || context SubagentStart "$REMINDER Report how many lsp_navigate and lsp_diagnostics calls you made."; exit 0 ;;
	pretool) ;;
	*) exit 0 ;;
esac

# One awk pass reads the hook JSON and prints "<key>\t<symbol>\t<kind>\t<cwd>" for a code-symbol search, else nothing.
VERDICT=$(awk -v q="'" '
function field(name,    m, rest, out, c) {
	if (!match(input, "\"" name "\"[ \t\r\n]*:[ \t\r\n]*\"")) return ""
	rest = substr(input, RSTART + RLENGTH); out = ""
	while (length(rest) > 0) {
		c = substr(rest, 1, 1)
		if (c == "\\") {
			c = substr(rest, 2, 1)
			if (c == "u") { c = unicode(substr(rest, 3, 4)); rest = substr(rest, 7) } else { rest = substr(rest, 3) }
			if (c == "n" || c == "t" || c == "r") c = " "
			out = out c; continue
		}
		if (c == "\"") break
		out = out c; rest = substr(rest, 2)
	}
	return out
}
function unicode(hex) {
	hex = toupper(hex)
	return hex == "0022" ? "\"" : hex == "0027" ? q : hex == "0026" ? "&" : hex == "003C" ? "<" : hex == "003E" ? ">" : hex == "002B" ? "+" : hex == "005C" ? "\\" : "?"
}
function symbol(p,    q) {
	q = p
	gsub(/\\b|\\<|\\>|\^|\$/, "", q)
	sub(/^(public |private |internal |protected |static |sealed |abstract |partial |async |override )*(class|interface|struct|record|enum|void|new) +/, "", q)
	sub(/ *\\?\( *$/, "", q)
	if (q !~ /^[A-Za-z_][A-Za-z0-9_]*(\.[A-Za-z_][A-Za-z0-9_]*)?$/) return ""
	if (length(q) < 4 || q !~ /[A-Z]/ || q !~ /[a-z]/) return ""
	return q
}
function unquote(t) { gsub("^[\"" q "]+|[\"" q "]+$", "", t); return t }
function docs(path) { return path ~ /\.(md|txt|json|toml|ya?ml|xml|props|targets|csproj|slnx|sh|ps1|bat|lock|html|css|svg)$/ }
function code(path) { return path == "" || path ~ /\.cs$|\.cs[^a-z]|(^|[^a-z])cs$|^\.?\/?(src|tests)(\/|$)|\*\*/ || path !~ /\./ }
{ input = input $0 "\n" }
END {
	tool = field("tool_name"); cwd = field("cwd"); key = field("session_id") "-" field("agent_id")
	found = ""; kind = "references"
	if (tool == "Grep") {
		scope = field("path") " " field("glob") " " field("type")
		if (!docs(field("path")) && !docs(field("glob")) && (code(field("path")) || field("type") == "cs" || field("glob") ~ /\.cs/)) found = symbol(field("pattern"))
	} else if (tool == "Glob") {
		g = field("pattern"); n = split(g, parts, "/"); base = parts[n]
		if (base ~ /\.cs$/ || base !~ /\./) { gsub(/\*|\.cs$/, "", base); found = symbol(base); kind = "workspaceSymbols" }
	} else if (tool == "Bash") {
		command = field("command"); n = split(command, segments, /\||;|&&/)
		for (s = 1; s <= n && found == ""; s++) {
			raw = split(segments[s], pieces, /[ \t\n]+/); w = 0
			# Rejoin quoted arguments that contain spaces, such as "class Foo".
			for (k = 1; k <= raw; k++) {
				t = pieces[k]; open = substr(t, 1, 1)
				if ((open == "\"" || open == q) && (length(t) == 1 || substr(t, length(t)) != open))
					while (k < raw) { k++; t = t " " pieces[k]; if (substr(pieces[k], length(pieces[k])) == open) break }
				words[++w] = t
			}
			i = 1
			while (i <= w && words[i] == "") i++
			if (words[i] == "git" && words[i + 1] == "grep") i++
			if (words[i] !~ /^(rg|grep|egrep|sed)$/) continue
			sed = words[i] == "sed"; pattern = ""; paths = ""; codey = 0
			for (j = i + 1; j <= w; j++) {
				t = unquote(words[j])
				if (t ~ /^(-t|--type)$/ && words[j + 1] ~ /cs/) codey = 1
				if (t ~ /^(--type=|-t)cs$/ || t ~ /\.cs/) codey = 1
				if (t ~ /^-(g|t|T|A|B|C|m|f|-glob|-type|-max-count|-type-not)$/) { j++; continue }
				if (t ~ /^-e$/) { j++; t = unquote(words[j]); pattern = t; continue }
				if (t ~ /^-/) continue
				if (pattern == "") { pattern = t; continue }
				paths = paths " " t
				if (docs(t)) codey = codey ? codey : -1; else if (code(t)) codey = 1
			}
			if (sed) { if (match(pattern, /\/[A-Za-z_][A-Za-z0-9_.]*\//)) pattern = substr(pattern, RSTART + 1, RLENGTH - 2); else pattern = ""; if (paths !~ /\.cs/) codey = 0 }
			if (paths == "" && !sed && codey == 0) codey = 1
			if (codey == 1) found = symbol(pattern)
		}
	}
	if (found != "") printf "%s\t%s\t%s\t%s\n", key, found, kind, cwd
}' 2>/dev/null) || exit 0

[ -n "$VERDICT" ] || exit 0
! lsp_off || exit 0
TAB=$(printf '\t')
KEY=${VERDICT%%"$TAB"*}; REST=${VERDICT#*"$TAB"}
NAME=${REST%%"$TAB"*}; REST=${REST#*"$TAB"}
KIND=${REST%%"$TAB"*}; CWD=${REST#*"$TAB"}

# Rate limit: the first code-symbol search of each session/agent, then every CODE_INTEL_EVERY-th.
EVERY=${CODE_INTEL_EVERY:-5}
DIR=${CODE_INTEL_STATE:-${TMPDIR:-/tmp}/tereditor-code-intel}
KEY=$(printf '%s' "$KEY" | tr -c 'A-Za-z0-9_-' '_')
mkdir -p "$DIR" 2>/dev/null
COUNT=0
[ -f "$DIR/$KEY" ] && read -r COUNT <"$DIR/$KEY" 2>/dev/null
case "$COUNT" in '' | *[!0-9]*) COUNT=0 ;; esac
COUNT=$((COUNT + 1))
printf '%s\n' "$COUNT" >"$DIR/$KEY" 2>/dev/null
[ $(((COUNT - 1) % EVERY)) -eq 0 ] || exit 0

context PreToolUse "Advisory (tereditor): \"$NAME\" looks like a code symbol. Text search misses implementations, overloads, partial classes and generated or platform-specific code; lsp_navigate answers this semantically: {\"operation\":\"$KIND\",\"query\":\"$NAME\",\"workspace\":\"$CWD\"}$( [ "$KIND" = references ] && printf ' (or definition, implementation)'). Keep grep for literals, config and docs."
exit 0