#!/usr/bin/env bash
# Builds a ContentLink content directory from the command line.
#
# The Unity call is fixed here so nobody has to remember it:
#   Unity -batchmode -nographics -quit -projectPath <project> -buildTarget <target> -logFile <log> \
#         -executeMethod xpTURN.ContentLink.Editor.ContentBuildCLI.Build -contentlink.<key> <value> ...
#
# Usage:
#   tools/build-content.sh [-p <projectPath>] [-t <buildTarget>] [-l <logFile>] [-c] [-contentlink.<key> <value> ...]
#
#   tools/build-content.sh -contentlink.profile Main
#   tools/build-content.sh -p samples/LinkSample -contentlink.profile all
#   tools/build-content.sh -contentlink.profile Main -contentlink.output Build/Content/Main -contentlink.archive Packed
#   tools/build-content.sh -c -contentlink.profile Main      # catalogs only: no build (-executeMethod ContentBuildCLI.UpdateCatalogs)
#
# Keys (after -contentlink.): profile (name | all) · source · output · archive (None | Engine | Packed) · maxArchiveMB
#   · compression (Uncompressed | LZ4 | LZMA) · cleanBuildCache · disableWriteTypeTree · failBuildWhenErrorsLogged
#   (true | false) · postProcessors (comma separated type names; Namespace.Type, Assembly is one) · nameStyle
#   (PathWithoutExtension | PathWithExtension) · contentVersion (a string stamped into every packed index the run
#   builds). Overrides are the run's: the profile is put back after it, and the settings file is never written. With
#   `profile all` no profile override is allowed; contentVersion belongs to the run and is accepted there too. No
#   profile = the active one.
#
# Defaults: project samples/LinkSample (relative to the ContentLink root) · target StandaloneOSX on macOS and
# StandaloneWindows64 on Windows · log Logs/build-content.log
#
# Runs on macOS and on Windows in Git Bash. Content belongs to a build target, not to a scripting backend: a Mono and
# an IL2CPP player of the target load the same build (measured on StandaloneWindows64: the files are the same).
#
# Exit code: Unity's — 0 when the build succeeded, 1 when the build failed or an option was wrong
# (ContentBuildCLI calls EditorApplication.Exit(1)), 2 when this script refused to start, 142 when the editor
# ran past UNITY_TIMEOUT and was stopped.
#
# The project must not be open in another editor instance: batch mode needs the project lock and fails
# without a clear message otherwise, so the lock file is checked first. A lock file no process holds (left by a
# crash or a stopped run) is not a refusal: the editor takes it over.
#
# Environment variables:
#   UNITY_PATH        Override the Unity executable path (default: Hub 6000.6.8f1)
#   UNITY_TIMEOUT     Outer limit of the editor run in seconds (default: 3600; 0 = none)

set -uo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "${SCRIPT_DIR}/.." && pwd)"

UNITY_VERSION="6000.6.8f1"
# The machine: the default target, where the Hub keeps its editors, and how a path is handed to one
case "$(uname -s)" in
  MINGW*|MSYS*|CYGWIN*)
    HOST=windows; TARGET="StandaloneWindows64"
    UNITY_PATH="${UNITY_PATH:-$(cygpath -u "${PROGRAMFILES}")/Unity/Hub/Editor/${UNITY_VERSION}/Editor/Unity.exe}"
    native_path() { cygpath -w "$1"; }
    # An editor holds its lock file open, and Windows does not open it for writing meanwhile.
    project_is_open() { [[ -f "$1/Temp/UnityLockfile" ]] && ! { : >> "$1/Temp/UnityLockfile"; } 2>/dev/null; } ;;
  *)
    HOST=macos; TARGET="StandaloneOSX"
    UNITY_PATH="${UNITY_PATH:-/Applications/Unity/Hub/Editor/${UNITY_VERSION}/Unity.app/Contents/MacOS/Unity}"
    native_path() { echo "$1"; }
    project_is_open() { lsof -t "$1/Temp/UnityLockfile" >/dev/null 2>&1; } ;;
esac
UNITY_TIMEOUT="${UNITY_TIMEOUT:-3600}"
PROJECT="${REPO_ROOT}/samples/LinkSample"
LOG="${REPO_ROOT}/Logs/build-content.log"
METHOD="Build"
CL_ARGS=()

usage() { awk 'NR>1 && /^#/ {sub(/^# ?/, ""); print; next} NR>1 {exit}' "${BASH_SOURCE[0]}"; }

while [[ $# -gt 0 ]]; do
  case "$1" in
    -p|-t|-l)
      [[ $# -ge 2 && -n "$2" ]] || { echo "$1 needs a value" >&2; exit 2; }
      case "$2" in -p|-t|-l|-c|-h|--help|-contentlink.*) echo "$1 needs a value, not the option $2" >&2; exit 2 ;; esac
      case "$1" in -p) PROJECT="$2" ;; -t) TARGET="$2" ;; -l) LOG="$2" ;; esac
      shift 2 ;;
    -c) METHOD="UpdateCatalogs"; shift ;;
    -h|--help) usage; exit 0 ;;
    -contentlink.*)
      [[ $# -ge 2 ]] || { echo "$1 needs a value" >&2; exit 2; }
      case "$2" in -p|-t|-l|-c|-h|--help|-contentlink.*) echo "$1 needs a value, not the option $2" >&2; exit 2 ;; esac
      CL_ARGS+=("$1" "$2"); shift 2 ;;
    *) echo "unknown argument: $1" >&2; usage >&2; exit 2 ;;
  esac
done

[[ -d "${PROJECT}" ]] || PROJECT="${REPO_ROOT}/${PROJECT}"
PROJECT="$(cd "${PROJECT}" 2>/dev/null && pwd)" || { echo "project folder not found" >&2; exit 2; }
[[ -f "${PROJECT}/ProjectSettings/ProjectVersion.txt" ]] || { echo "not a Unity project: ${PROJECT}" >&2; exit 2; }

if [[ ! -x "${UNITY_PATH}" ]]; then
  echo "Unity executable not found: ${UNITY_PATH}" >&2
  echo "  Set the UNITY_PATH environment variable to point at it." >&2
  exit 2
fi

if project_is_open "${PROJECT}"; then
  echo "refusing to start: ${PROJECT} is open in another editor instance (it holds Temp/UnityLockfile)." >&2
  echo "  Batch mode needs the project lock. Close the editor." >&2
  exit 2
fi

mkdir -p "$(dirname "${LOG}")"
echo "▶ ContentLink ${METHOD} · project ${PROJECT} · target ${TARGET} · ${#CL_ARGS[@]} option value(s)"
echo "  log: ${LOG}"

# run_editor <command…> — cut off after UNITY_TIMEOUT seconds (exit 142): by perl's alarm, or by a watch on Windows,
# where the alarm does not reach a native process.
run_editor() {
  if [[ "${HOST}" != windows ]]; then
    perl -e 'alarm shift; exec @ARGV' "${UNITY_TIMEOUT}" "$@"
    return
  fi
  local start=${SECONDS} pid
  "$@" &
  pid=$!
  while kill -0 "${pid}" 2>/dev/null; do
    sleep 1
    if [[ ${UNITY_TIMEOUT} -gt 0 && $(( SECONDS - start )) -ge ${UNITY_TIMEOUT} ]]; then
      kill -9 "${pid}" 2>/dev/null; disown "${pid}" 2>/dev/null; return 142
    fi
  done
  wait "${pid}"
}

LOG_ARG="${LOG}"
[[ "${LOG}" == - ]] || LOG_ARG="$(native_path "${LOG}")"   # `-l -` logs to stdout

# ${CL_ARGS[@]+…} below: bash < 4.4 calls an empty array unbound under set -u
run_editor "${UNITY_PATH}" \
  -batchmode \
  -nographics \
  -quit \
  -projectPath "$(native_path "${PROJECT}")" \
  -buildTarget "${TARGET}" \
  -logFile "${LOG_ARG}" \
  -executeMethod "xpTURN.ContentLink.Editor.ContentBuildCLI.${METHOD}" \
  ${CL_ARGS[@]+"${CL_ARGS[@]}"}
rc=$?

# The runner's and the entry point's own lines are the useful part of a long editor log.
[[ -f "${LOG}" ]] && grep -h "\[ContentLink" < "${LOG}" | sed 's/^/  /' | tail -n 20   # a regular file only: `-l -` logs to stdout
if [[ ${rc} -eq 0 ]]; then
  echo "✔ ${METHOD} done (exit 0)"
elif [[ ${rc} -eq 142 ]]; then
  echo "✗ stopped at UNITY_TIMEOUT (${UNITY_TIMEOUT} s, exit 142) — see ${LOG}"
else
  echo "✗ failed (exit ${rc}) — see ${LOG}"
fi
exit ${rc}
