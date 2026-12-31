# Glass Widgets: show long-running terminal commands in the Tasks widget.
# The app's Permissions page gives the line for the end of ~/.zshrc. It sources the copy the app
# keeps in ~/Library/Application Support/GlassWidgets/shell, and does nothing if that's gone.
# Reports go to the app on 127.0.0.1 only. Commands under 3 seconds never appear, and neither do
# commands typed with a leading space (the usual way to keep one out of history).
#
# The app writes its port, process id and a per-launch token to api.json in its support folder.
# This hook reads it with builtins only, re-reads it only when the file changes, and does nothing
# at all when the file is missing or that process isn't running (the app crashed, say: then
# another program may be listening on that port). Requests run in the background, so the prompt
# never waits on them. The token and command text go to curl on stdin, not its arguments, so
# other users on this Mac can't see them in `ps`.

autoload -Uz add-zsh-hook
zmodload zsh/datetime 2>/dev/null
zmodload -F zsh/stat b:zstat 2>/dev/null
zmodload zsh/zselect 2>/dev/null

typeset -g _GLASS_API_FILE="$HOME/Library/Application Support/GlassWidgets${GLASS_PROFILE:+-$GLASS_PROFILE}/api.json"
typeset -g _GLASS_API_STAMP= _GLASS_API_PORT= _GLASS_API_PID= _GLASS_API_TOKEN= _GLASS_LAST_PID=

# Loads the port and token. Returns 1 when the app hasn't published them or isn't running.
_glass_api() {
  emulate -L zsh
  setopt extended_glob
  if [[ ! -r $_GLASS_API_FILE ]]; then
    _GLASS_API_STAMP= _GLASS_API_PORT= _GLASS_API_PID= _GLASS_API_TOKEN=
    return 1
  fi
  # The app replaces the file on every launch, so a new inode or mtime means a new token.
  local -A st
  local stamp=
  if (( $+builtins[zstat] )) && zstat -H st -- $_GLASS_API_FILE 2>/dev/null; then
    stamp="$st[inode]:$st[mtime]"
  fi
  if [[ -z $stamp || $stamp != $_GLASS_API_STAMP || -z $_GLASS_API_PORT ]]; then
    local line= port= pid= token=
    IFS= read -r line 2>/dev/null < $_GLASS_API_FILE
    port=${${line#*\"port\":}%%[^0-9]*}
    pid=${${line#*\"pid\":}%%[^0-9]*}
    token=${${line#*\"token\":\"}%%\"*}
    if [[ $port == <1-65535> && $pid == <2-> && $token == [0-9a-f](#c64) ]]; then
      _GLASS_API_PORT=$port _GLASS_API_PID=$pid _GLASS_API_TOKEN=$token _GLASS_API_STAMP=$stamp
    else
      _GLASS_API_STAMP= _GLASS_API_PORT= _GLASS_API_PID= _GLASS_API_TOKEN=
      return 1
    fi
  fi
  # The builtin kill fails for a process that's gone and for one that isn't this user's.
  kill -0 $_GLASS_API_PID 2>/dev/null || return 1
  return 0
}

# Escapes a string for a JSON string literal into $REPLY (no subshell). Control characters
# become spaces.
_glass_json_escape() {
  emulate -L zsh
  REPLY=${1//\\/\\\\}
  REPLY=${REPLY//\"/\\\"}
  REPLY=${REPLY//[[:cntrl:]]/ }
}

# Posts JSON to the app in the background. With a PID as $2, waits (in the background) for that
# earlier post to finish first, so a quick command's "end" can't overtake its "start".
_glass_post() {
  emulate -L zsh
  _GLASS_LAST_PID=
  _glass_api || return 0
  # curl config syntax: inside quotes, backslashes and quotes are escaped once more. noproxy
  # keeps a configured HTTP proxy from ever seeing these requests.
  local body=${1//\\/\\\\}
  body=${body//\"/\\\"}
  local config="url = \"http://127.0.0.1:$_GLASS_API_PORT/v1/tasks\"
header = \"content-type: application/json\"
header = \"x-glass-token: $_GLASS_API_TOKEN\"
noproxy = \"*\"
data-binary = \"$body\""
  {
    if [[ -n $2 ]]; then
      local i
      for i in {1..60}; do
        kill -0 $2 2>/dev/null || break
        if (( $+builtins[zselect] )); then zselect -t 2; else sleep 0.02; fi
      done
    fi
    print -r -- "$config" | command curl -q -s -m 1 -o /dev/null -K -
  } >/dev/null 2>&1 &!
  _GLASS_LAST_PID=$!
}

_glass_preexec() {
  emulate -L zsh
  typeset -g _GLASS_TASK_ID= _GLASS_START_PID=
  # A leading space keeps a command out of history (HIST_IGNORE_SPACE), often because it holds a
  # password or key, so it isn't reported either.
  [[ $1 == [[:space:]]* ]] && return
  _GLASS_TASK_ID="zsh-$$-${EPOCHREALTIME:-$SECONDS}"
  local REPLY
  _glass_json_escape "${1[1,100]}"
  _glass_post "{\"id\":\"$_GLASS_TASK_ID\",\"title\":\"$REPLY\",\"state\":\"start\",\"source\":\"shell\",\"pid\":$$}"
  _GLASS_START_PID=$_GLASS_LAST_PID
}

_glass_precmd() {
  local code=$?
  emulate -L zsh
  [[ -z $_GLASS_TASK_ID ]] && return 0
  _glass_post "{\"id\":\"$_GLASS_TASK_ID\",\"state\":\"end\",\"code\":$code,\"source\":\"shell\"}" "$_GLASS_START_PID"
  unset _GLASS_TASK_ID _GLASS_START_PID
  return 0
}

# The shell is exiting with a command still reported as running. (When a terminal window is
# closed mid-command the shell may not get this far; the app then notices the shell is gone.)
_glass_zshexit() {
  emulate -L zsh
  [[ -z $_GLASS_TASK_ID ]] && return 0
  _glass_post "{\"id\":\"$_GLASS_TASK_ID\",\"state\":\"end\",\"code\":129,\"source\":\"shell\"}" "$_GLASS_START_PID"
  unset _GLASS_TASK_ID _GLASS_START_PID
  return 0
}

add-zsh-hook preexec _glass_preexec
add-zsh-hook precmd _glass_precmd
add-zsh-hook zshexit _glass_zshexit
