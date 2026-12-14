#!/usr/bin/env bash
#
# run-all-tests.sh — ContentLink integrated test runner
#
# Runs the package's dotnet verification harness (Tests~/Verify, `dotnet run`
# against API stubs and a fake engine) and the Unity Test Runner suites of
# tests/LinkTests.<major.minor> — one project per editor line — (EditMode, then
# PlayMode in the editor; optionally PlayMode in a standalone player) from a single
# entry point, then prints a final console summary report.
#
# The harness is not a `dotnet test` project: it is a console program that
# prints one "  PASS <name>" / "  FAIL <name>" line per check and ends with
# "ALL PASS" or "<n> FAIL", so its console output is parsed.
#
# EditMode runs first on purpose: its TestContentBuildTests.S0 builds the test
# content directories (StreamingAssets/ContentLinkTests/{A,B,C}) and
# DeliveryEditorTests the delivery profiles' builds (Build/DeliveryTests) that
# every PlayMode fixture's prebuild hook only validates. The Unity projects must not be
# open in another editor instance (batch mode needs the project lock).
#
# The projects share the test code, which is in the package (com.xpTURN.ContentLink/Tests) and compiles only with
# the scripting define XPTURN_CONTENTLINK_TESTS (their Assets/csc.rsp). Each has its own copy of the
# fixtures: tools/check-linktests-sync.sh runs before the Unity suites, and a difference fails the run. A project is run only by the editor version it is
# saved with (ProjectSettings/ProjectVersion.txt); with another one its suites fail without
# starting an editor, which would upgrade the project.
#
# Usage:
#   tools/run-all-tests.sh                 # dotnet harness + Unity EditMode + Unity PlayMode (editor)
#   tools/run-all-tests.sh --dotnet-only   # dotnet harness only
#   tools/run-all-tests.sh --unity-only    # Unity suites only
#   tools/run-all-tests.sh --editmode-only # Unity EditMode only (builds the test content, runs the builder tests)
#   tools/run-all-tests.sh --no-playmode   # skip the editor PlayMode run
#   tools/run-all-tests.sh --unity 6000.7  # the Unity suites of one editor line only (6000.6 or 6000.7; default: both)
#   tools/run-all-tests.sh --player        # also run PlayMode in a standalone player of this machine (builds a player: minutes)
#   tools/run-all-tests.sh --il2cpp        # the same in an IL2CPP player (the platform's C++ tools must be installed)
#   tools/run-all-tests.sh -h | --help
#
# One -only option at most. --dotnet-only and --editmode-only stand alone; --unity-only, like no -only option,
# takes --no-playmode, --player and --il2cpp. --unity goes with any of them but --dotnet-only. Any other mix is refused (exit 2),
# whatever the order.
#
# Runs on macOS (StandaloneOSX) and on Windows in Git Bash (StandaloneWindows64; python3 must be on the PATH).
#
# Environment variables:
#   UNITY_PATH        Override the Unity executable path (default: the Hub editor of the project's version). Needs --unity:
#                     one path cannot be both editors.
#   UNITY_TIMEOUT     Outer limit of each Unity run in seconds (default: 3600; 0 = none)
#
# Exit code: non-zero if anything fails (CI friendly). A suite that ran no tests fails, and so does a fixture that
# failed outside its tests (a one-time setup or teardown), an inconclusive test, or a skipped one that is not on the
# expected list (EXPECTED_SKIPS in the summary below), and an editor that wrote its results and did not quit (Windows).

set -uo pipefail

# ── Path resolution (derive the ContentLink root from the script's own location) ──
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "${SCRIPT_DIR}/.." && pwd)"

# Intermediate artifacts go under the gitignored Logs/ directory.
RESULTS_DIR="${REPO_ROOT}/Logs/test-results"

# The machine: the build target of the suites, where the Hub keeps its editors, and how a path is handed to one
case "$(uname -s)" in
  MINGW*|MSYS*|CYGWIN*)
    HOST=windows; BUILD_TARGET=StandaloneWindows64
    export PYTHONUTF8=1   # the summary is UTF-8 whatever the console's code page
    editor_path() { echo "$(cygpath -u "${PROGRAMFILES}")/Unity/Hub/Editor/$1/Editor/Unity.exe"; }
    native_path() { cygpath -w "$1"; }
    # An editor holds its lock file open, and Windows does not open it for writing meanwhile.
    project_is_open() { [[ -f "$1/Temp/UnityLockfile" ]] && ! { : >> "$1/Temp/UnityLockfile"; } 2>/dev/null; } ;;
  *)
    HOST=macos; BUILD_TARGET=StandaloneOSX
    editor_path() { echo "/Applications/Unity/Hub/Editor/$1/Unity.app/Contents/MacOS/Unity"; }
    native_path() { echo "$1"; }
    project_is_open() { lsof -t "$1/Temp/UnityLockfile" >/dev/null 2>&1; } ;;
esac

# Editor lines, each with a project tests/LinkTests.<line> and the editor version it is run by
UNITY_LINES=("6000.6" "6000.7")
unity_version_of() { case "$1" in 6000.6) echo "6000.6.8f1" ;; 6000.7) echo "6000.7.0f1" ;; *) return 1 ;; esac; }
UNITY_PATH="${UNITY_PATH:-}"
UNITY_TIMEOUT="${UNITY_TIMEOUT:-3600}"

# dotnet verification harness (console program, see header)
HARNESS_PROJECT="${REPO_ROOT}/com.xpTURN.ContentLink/Tests~/Verify"

# ── Option parsing ───────────────────────────────────────────────────────────
RUN_DOTNET=1
RUN_EDITMODE=1
RUN_PLAYMODE=1
RUN_PLAYER=0
RUN_IL2CPP=0
ONLY=""        # the -only option given, if any
ONLY2=""       # a second one: refused
MODIFIER=""    # --no-playmode, --player or --il2cpp, if given
LINE=""        # the editor line given to --unity, if any

usage() { awk 'NR>1 && /^#/ {sub(/^# ?/, ""); print; next} NR>1 {exit}' "${BASH_SOURCE[0]}"; }

while [[ $# -gt 0 ]]; do
  case "$1" in
    --dotnet-only|--unity-only|--editmode-only)
      if [[ -z "${ONLY}" ]]; then ONLY="$1"; elif [[ "$1" != "${ONLY}" ]]; then ONLY2="$1"; fi ;;
    --no-playmode)   RUN_PLAYMODE=0; MODIFIER="$1" ;;
    --player)        RUN_PLAYER=1; MODIFIER="$1" ;;
    --il2cpp)        RUN_IL2CPP=1; MODIFIER="$1" ;;
    --unity)
      [[ $# -ge 2 ]] && unity_version_of "$2" >/dev/null || { echo "--unity needs one of: ${UNITY_LINES[*]}" >&2; exit 2; }
      [[ -z "${LINE}" || "${LINE}" == "$2" ]] || { echo "--unity ${LINE} and --unity $2 cannot be combined — leave the option out for both" >&2; exit 2; }
      LINE="$2"; shift ;;
    -h|--help)       usage; exit 0 ;;
    *) echo "Unknown option: $1" >&2; usage; exit 2 ;;
  esac
  shift
done
# Applied after the loop, so the order of the options does not matter.
[[ -z "${ONLY2}" ]] || { echo "${ONLY} and ${ONLY2} cannot be combined" >&2; usage; exit 2; }
if [[ -n "${MODIFIER}" && ( "${ONLY}" == --dotnet-only || "${ONLY}" == --editmode-only ) ]]; then
  echo "${ONLY} and ${MODIFIER} cannot be combined" >&2; usage; exit 2
fi
if [[ -n "${LINE}" && "${ONLY}" == --dotnet-only ]]; then
  echo "--dotnet-only and --unity cannot be combined" >&2; usage; exit 2
fi
if [[ -n "${UNITY_PATH}" && -z "${LINE}" && "${ONLY}" != --dotnet-only ]]; then
  echo "UNITY_PATH is one editor, and the projects need one each: add --unity <${UNITY_LINES[0]}|${UNITY_LINES[1]}>" >&2; exit 2
fi
[[ -z "${LINE}" ]] || UNITY_LINES=("${LINE}")
case "${ONLY}" in
  --dotnet-only)   RUN_EDITMODE=0; RUN_PLAYMODE=0; RUN_PLAYER=0; RUN_IL2CPP=0 ;;
  --unity-only)    RUN_DOTNET=0 ;;
  --editmode-only) RUN_DOTNET=0; RUN_PLAYMODE=0; RUN_PLAYER=0; RUN_IL2CPP=0 ;;
esac

# ── Colors (only when writing to a tty) ──────────────────────────────────────
if [[ -t 1 ]]; then
  C_RED=$'\033[31m'; C_GRN=$'\033[32m'; C_YEL=$'\033[33m'; C_CYN=$'\033[36m'; C_BLD=$'\033[1m'; C_RST=$'\033[0m'
else
  C_RED=""; C_GRN=""; C_YEL=""; C_CYN=""; C_BLD=""; C_RST=""
fi

section() { echo; echo "${C_BLD}${C_CYN}=== $* ===${C_RST}"; }

mkdir -p "${RESULTS_DIR}"
# Clean up results from the previous run, logs included (an editor log grows to hundreds of MB and a
# renamed suite must not leave a stale result behind for the summary to pick up).
rm -f "${RESULTS_DIR}"/*.xml "${RESULTS_DIR}"/*.log 2>/dev/null || true

# ── dotnet verification harness (dotnet run) ─────────────────────────────────
# One log; the summary parses the PASS/FAIL lines. The program always exits 0, so the parsed final
# line ("ALL PASS" / "<n> FAIL") is authoritative, and a build error shows up as "no result lines".
run_dotnet_harness() {
  section "dotnet verification harness (Tests~/Verify, dotnet run)"
  if ! command -v dotnet >/dev/null 2>&1; then
    echo "${C_RED}dotnet not found. The .NET SDK must be installed.${C_RST}" >&2
    return 1
  fi
  local log="${RESULTS_DIR}/harness-verify.log"
  echo "${C_BLD}▶ Tests~/Verify${C_RST}  (log: ${log})"
  # The project targets net8.0; roll forward so a newer installed SDK/runtime runs it.
  # stdin from /dev/null: a foreground `dotnet run` can otherwise wait on the terminal.
  DOTNET_ROLL_FORWARD=Major dotnet run --project "${HARNESS_PROJECT}" -v q < /dev/null 2>&1 | tee "${log}"
  local rc=${PIPESTATUS[0]}
  grep -q $'^ALL PASS\r\\{0,1\\}$' "${log}" || rc=1   # Windows ends the line with CR LF
  return ${rc}
}

# run_editor <results.xml> <editor.log> <command…> — cut off after UNITY_TIMEOUT seconds (142).
# Windows: perl's alarm does not reach a native process, so the editor is watched. One that wrote its results and then
# said nothing for QUIT_LIMIT seconds hangs while it quits (measured: EditMode, 6000.6 and 6000.7): it is stopped (99).
QUIT_LIMIT=180
run_editor() {
  local xml="$1" log="$2"; shift 2
  if [[ "${HOST}" != windows ]]; then
    perl -e 'alarm shift; exec @ARGV' "${UNITY_TIMEOUT}" "$@"
    return
  fi
  local start=${SECONDS} pid
  "$@" &
  pid=$!
  while kill -0 "${pid}" 2>/dev/null; do
    sleep 2
    # Not waited for once stopped: the process may stay behind in the kernel.
    if [[ -f "${xml}" && -f "${log}" && $(( $(date +%s) - $(stat -c %Y "${log}") )) -gt ${QUIT_LIMIT} ]]; then
      kill -9 "${pid}" 2>/dev/null; disown "${pid}" 2>/dev/null; return 99
    fi
    if [[ ${UNITY_TIMEOUT} -gt 0 && $(( SECONDS - start )) -ge ${UNITY_TIMEOUT} ]]; then
      kill -9 "${pid}" 2>/dev/null; disown "${pid}" 2>/dev/null; return 142
    fi
  done
  wait "${pid}"
}

# ── Unity Test Runner ────────────────────────────────────────────────────────
# run_unity <label> <testPlatform> <slug> [editor argument…] — for UNITY_PROJECT and UNITY_EXE, set by run_unity_tests
# The slug names both artifacts (unity-<slug>.xml / .log); the .xml name is what the summary parser
# globs, so it must stay unique per run.
run_unity() {
  local label="$1" platform="$2" slug="$3"; shift 3

  local results_xml="${RESULTS_DIR}/unity-${slug}.xml"
  local unity_log="${RESULTS_DIR}/unity-${slug}.log"

  echo "${C_BLD}▶ ${label}${C_RST}  (log: ${unity_log})"
  # A Play Mode run that was cut off leaves UTF's bootstrap scene (Assets/InitTestScene<guid>.unity and its .meta)
  # behind, and the next run does not remove it. Cleared unless an editor holds the project.
  project_is_open "${UNITY_PROJECT}" || rm -f "${UNITY_PROJECT}"/Assets/InitTestScene*
  # -runTests handles batch mode and exit automatically (do not combine with -quit).
  # Unity returns an exit code based on the test result (0=pass, 2=test failure, etc.).
  # -buildTarget: the content directories are built per target and must match the
  # editor's active target for Play Mode to load them.
  run_editor "${results_xml}" "${unity_log}" "${UNITY_EXE}" \
    -runTests \
    -batchmode \
    -nographics \
    -projectPath "$(native_path "${UNITY_PROJECT}")" \
    -testPlatform "${platform}" \
    -testResults "$(native_path "${results_xml}")" \
    -logFile "$(native_path "${unity_log}")" \
    -buildTarget "${BUILD_TARGET}" \
    "$@"
  local rc=$?
  [[ ${rc} -eq 142 ]] && echo "${C_RED}The editor ran past UNITY_TIMEOUT (${UNITY_TIMEOUT} s) and was stopped.${C_RST}" >&2
  [[ ${rc} -eq 99 ]] && echo "${C_RED}The editor wrote its results and did not quit: it was stopped after ${QUIT_LIMIT} s.${C_RST}" >&2

  if [[ ! -f "${results_xml}" ]]; then
    echo "${C_RED}Unity result file was not produced. Check the log:${C_RST} ${unity_log}" >&2
    # Print the last log lines to help diagnose licence / compile / project-lock errors
    tail -n 20 "${unity_log}" 2>/dev/null
    return 1
  fi
  return ${rc}
}

# The version an editor says it is, read without opening a project. Empty when it cannot be read.
editor_version() { "$1" -version 2>/dev/null | tr -d '\r' | grep -oE '^[0-9]+\.[0-9]+\.[0-9]+[abfp][0-9]+' | head -1; }

run_unity_tests() {
  local overall=0 line version saved actual
  section "Unity test projects carry the same fixtures (tools/check-linktests-sync.sh)"
  "${SCRIPT_DIR}/check-linktests-sync.sh" || overall=1

  for line in "${UNITY_LINES[@]}"; do
    version="$(unity_version_of "${line}")"
    UNITY_PROJECT="${REPO_ROOT}/tests/LinkTests.${line}"
    UNITY_EXE="${UNITY_PATH:-$(editor_path "${version}")}"
    section "Unity Test Runner (tests/LinkTests.${line}, batch mode)"

    if [[ ! -x "${UNITY_EXE}" ]]; then
      echo "${C_RED}Unity executable not found:${C_RST} ${UNITY_EXE}" >&2
      echo "  Set the UNITY_PATH environment variable to point at it, with --unity ${line}." >&2
      overall=1; continue
    fi
    saved="$(awk '/^m_EditorVersion:/ {print $2}' "${UNITY_PROJECT}/ProjectSettings/ProjectVersion.txt" 2>/dev/null)"
    actual="$(editor_version "${UNITY_EXE}")"
    if [[ -z "${saved}" || "${saved}" != "${actual}" ]]; then
      echo "${C_RED}tests/LinkTests.${line} is saved with '${saved:-?}', and this editor is '${actual:-?}':${C_RST} not started — it would upgrade the project." >&2
      overall=1; continue
    fi

    if [[ "${RUN_EDITMODE}" -eq 1 ]]; then
      run_unity "EditMode (builder tests + test content build)" EditMode "linktests-${line}-editmode" || overall=1
    else
      echo "${C_YEL}▶ EditMode — skipped${C_RST}"
    fi

    if [[ "${RUN_PLAYMODE}" -eq 1 ]]; then
      run_unity "PlayMode (editor)" PlayMode "linktests-${line}-playmode" || overall=1
    else
      echo "${C_YEL}▶ PlayMode (editor) — skipped${C_RST}"
    fi

    if [[ "${RUN_PLAYER}" -eq 1 ]]; then
      run_unity "PlayMode (${BUILD_TARGET} player)" "${BUILD_TARGET}" "linktests-${line}-player" || overall=1
    fi

    if [[ "${RUN_IL2CPP}" -eq 1 ]]; then
      # The backend is the run's: the test framework puts the project's own back after it.
      echo '{ "scriptingBackend": "IL2CPP" }' > "${RESULTS_DIR}/il2cpp-settings.json"
      run_unity "PlayMode (${BUILD_TARGET} player, IL2CPP)" "${BUILD_TARGET}" "linktests-${line}-il2cpp" \
        -testSettingsFile "$(native_path "${RESULTS_DIR}/il2cpp-settings.json")" || overall=1
    fi
  done

  return ${overall}
}

# ── Final summary report (parses harness log + Unity NUnit XML) ──────────────
print_summary() {
  section "Final report"
  # Which suites this invocation was supposed to produce. Without it the summary cannot tell
  # "the suite passed" from "the suite left no file". The labels below have to match the ones the
  # parser derives from file names.
  local expected=() line
  [[ "${RUN_DOTNET}"   -eq 1 ]] && expected+=("Harness: verify")
  for line in "${UNITY_LINES[@]}"; do
    [[ "${RUN_EDITMODE}" -eq 1 ]] && expected+=("Unity: linktests-${line}-editmode")
    [[ "${RUN_PLAYMODE}" -eq 1 ]] && expected+=("Unity: linktests-${line}-playmode")
    [[ "${RUN_PLAYER}"   -eq 1 ]] && expected+=("Unity: linktests-${line}-player")
    [[ "${RUN_IL2CPP}"   -eq 1 ]] && expected+=("Unity: linktests-${line}-il2cpp")
  done

  EXPECTED_SUITES="$(printf '%s\n' ${expected[@]+"${expected[@]}"})" \
  HOST="${HOST}" RESULTS_DIR="${RESULTS_DIR}" DOTNET_RC="${DOTNET_RC}" UNITY_RC="${UNITY_RC}" python3 - <<'PY'
import glob, os, re, sys
import xml.etree.ElementTree as ET

results_dir = os.environ["RESULTS_DIR"]

# Colors (only when stdout is a tty)
tty = sys.stdout.isatty()
RED = "\033[31m" if tty else ""
GRN = "\033[32m" if tty else ""
YEL = "\033[33m" if tty else ""
BLD = "\033[1m"  if tty else ""
RST = "\033[0m"  if tty else ""

rows = []          # (suite, total, passed, failed, skipped)
failures = []      # (suite, test_fullname)
unexpected = []    # (suite, test_fullname, result, reason): skipped or inconclusive, not on EXPECTED_SKIPS
fixtures = []      # (suite, fixture_fullname, site, message): a fixture that failed outside its tests

# Tests a suite skips on purpose — each says why in its Ignore message. Any other skipped test, and any inconclusive
# one, fails the run: a broken condition or a missing fixture makes tests skip, and a skipped test proves nothing.
# The same tests run on every editor line, so the list is by platform — the end of the suite's name.
EXPECTED_SKIPS = {
    "playmode": {   # the editor cannot show these; the player run checks them
        "xpTURN.ContentLink.Tests.AtlasSpriteTests.AS18_TheAtlasName_LoadsTheSpriteOnThePage",
        "xpTURN.ContentLink.Tests.ResourcesSourceTests.T22_Release_UnloadsInAPlayer_SameObject_SamePath_TheSwitch",
        "xpTURN.ContentLink.Tests.ResourcesSourceTests.T23_APrefab_LeavesWithTheSweep",
        "xpTURN.ContentLink.Tests.ResourcesSourceTests.T28_ASweepKeepsADeferral_AndTheSwitchOffLeavesItToTheSweep",
        "xpTURN.ContentLink.Tests.DeliveryPlayerTests.T17a_APackedBuiltInProfile_RegistersAndLoads",
        "xpTURN.ContentLink.Tests.DeliveryPlayerTests.T17b_AFlatBuiltInProfile_WithItsStamp_RegistersAndLoads",
        "xpTURN.ContentLink.Tests.DeliveryPlayerTests.T18_BuiltInAndRemote_WithNoServer_CopiesTheShippedBuild",
        "xpTURN.ContentLink.Tests.DeliveryPlayerTests.T19_ARemoteProfile_IsNotInThePlayer",
    },
    "player": {     # editor-only fixtures leave one ignored test each in a player
        "xpTURN.ContentLink.Tests.SimulationProbeTests.EditorOnly",
        "xpTURN.ContentLink.Tests.SimulationProjectTruthTests.EditorOnly",
        "xpTURN.ContentLink.Tests.SimulationTests.EditorOnly",
        "xpTURN.ContentLink.Tests.SimulationTruthProbeTests.EditorOnly",
    },
}

# What Windows cannot show: the macOS spelling of paths, and files made unreadable or read-only.
if os.environ.get("HOST") == "windows":
    EXPECTED_SKIPS["editmode"] = {
        "xpTURN.ContentLink.Tests.Editor.UnicodeFormTests.U1_TheEditorSpellsTheFoldersDecomposed",
        "xpTURN.ContentLink.Tests.Editor.ContentBuildRunnerTests.R15_AReadOnlyMarker_GoesWithTheClear_AndTheBuildSucceeds",
    }
    for platform in ("playmode", "player"):
        EXPECTED_SKIPS[platform].add("xpTURN.ContentLink.Tests.PackedRegistrationGuardTests.T42_AnArchiveThatCannotBeRead_LeavesNothingMounted")
EXPECTED_SKIPS["il2cpp"] = EXPECTED_SKIPS["player"]

# Suites the runner said it would produce. Empty when nothing was asked for.
expected = [x.strip() for x in os.environ.get("EXPECTED_SUITES", "").split("\n") if x.strip()]

# --- dotnet harness (console log) ---
# One "  PASS <check>" / "  FAIL <check>" line per check, and a final "ALL PASS" or "<n> FAIL" line.
# The final line is the gate: a build error or a crash mid-run prints no final line at all.
for path in sorted(glob.glob(os.path.join(results_dir, "harness-*.log"))):
    suite = "Harness: " + os.path.basename(path)[len("harness-"):-len(".log")]
    try:
        text = open(path, encoding="utf-8", errors="replace").read()
    except Exception as e:
        rows.append((suite, 0, 0, 0, 0)); failures.append((suite, f"<parse failed: {e}>")); continue
    passed = len(re.findall(r"^  PASS ", text, re.M))
    failed_names = re.findall(r"^  FAIL (.*)$", text, re.M)
    final = re.search(r"^(ALL PASS|(\d+) FAIL)$", text, re.M)
    if final is None:
        rows.append((suite, passed + len(failed_names), passed, len(failed_names), 0))
        failures.append((suite, "<parse failed: no final result line — build error or the harness crashed>"))
        continue
    failed = len(failed_names) if final.group(1) == "ALL PASS" else int(final.group(2))
    rows.append((suite, passed + failed, passed, failed, 0))
    for name in failed_names:
        failures.append((suite, name.strip()))

# --- Unity NUnit3 XML ---
for path in sorted(glob.glob(os.path.join(results_dir, "unity-*.xml"))):
    suite = "Unity: " + os.path.basename(path)[len("unity-"):-len(".xml")]
    try:
        root = ET.parse(path).getroot()   # <test-run ...>
    except Exception as e:
        rows.append((suite, 0, 0, 0, 0)); failures.append((suite, f"<parse failed: {e}>")); continue
    total   = int(root.get("total", root.get("testcasecount", 0)))
    passed  = int(root.get("passed", 0))
    failed  = int(root.get("failed", 0))
    skipped = int(root.get("skipped", 0)) + int(root.get("inconclusive", 0))
    rows.append((suite, total, passed, failed, skipped))
    for tc in root.iter("test-case"):
        if tc.get("result") == "Failed":
            failures.append((suite, tc.get("fullname", tc.get("name", "?"))))
        elif tc.get("result") in ("Skipped", "Inconclusive"):
            name = tc.get("fullname", tc.get("name", "?"))
            if tc.get("result") == "Inconclusive" or name not in EXPECTED_SKIPS.get(suite.rsplit("-", 1)[-1], ()):   # the list takes skips only
                unexpected.append((suite, name, tc.get("result"), (tc.findtext("reason/message") or "").strip()))
    # A fixture that failed outside its tests says so on its own suite only. After a one-time teardown (a leak check)
    # its tests passed, so the root counts and the editor's exit code (0) miss it. A suite that failed because a test
    # under it did says site="Child".
    for ts in root.iter("test-suite"):
        if ts.get("result") == "Failed" and ts.get("site") != "Child":
            fixtures.append((suite, ts.get("fullname", ts.get("name", "?")), ts.get("site", "?"), (ts.findtext("failure/message") or "").strip()))

if not rows:
    # Exiting 0 here would call a run that produced nothing a success.
    if expected:
        print(f"{RED}{BLD}No test results were collected, but {len(expected)} suite(s) were expected:{RST}")
        for name in expected:
            print(f"  {RED}✗{RST} {name}")
        sys.exit(1)
    print(f"{YEL}No test results were collected.{RST}")
    sys.exit(0)

real_failures = [x for x in failures if not x[1].startswith("<parse")]
parse_errors  = [x for x in failures if x[1].startswith("<parse")]
# A suite that ran no tests — none passed, none failed: no test at all (an assembly left out by a define constraint,
# a filter that matches nothing, a harness that printed its final line and no check) or skips alone. A suite whose
# result did not parse is reported there instead.
empty = [r[0] for r in rows if r[2] == 0 and r[3] == 0 and r[0] not in {x[0] for x in parse_errors}]
bad = set(empty) | {x[0] for x in parse_errors + unexpected + fixtures}   # rows that fail the gate besides their FAIL count

# Print the table
name_w = max(len(r[0]) for r in rows + [("SUITE", 0, 0, 0, 0)])
def fmt(s, t, p, f, k):
    return f"  {s:<{name_w}}  {t:>6}  {p:>6}  {f:>6}  {k:>7}"
print(f"{BLD}{fmt('SUITE', 'TOTAL', 'PASS', 'FAIL', 'SKIP')}{RST}")
print("  " + "-" * (name_w + 31))
tot = pas = fai = ski = 0
for s, t, p, f, k in rows:
    tot += t; pas += p; fai += f; ski += k
    color = RED if f > 0 or s in bad else GRN
    print(f"{color}{fmt(s, t, p, f, k)}{RST}")
print("  " + "-" * (name_w + 31))
print(f"{BLD}{fmt('TOTAL', tot, pas, fai, ski)}{RST}")

# Suites that were expected but left no result file. A compile error, a licence failure, a locked
# project or a hung editor (stopped at UNITY_TIMEOUT) all land here, and none of them produce a row of their own.
found = {r[0] for r in rows}
missing = [name for name in expected if name not in found]
if missing:
    print()
    print(f"{RED}{BLD}Missing suites ({len(missing)}) — expected but produced no result file:{RST}")
    for name in missing:
        print(f"  {RED}✗{RST} {name}")

# Failure list
if real_failures:
    print()
    print(f"{RED}{BLD}Failed tests ({len(real_failures)}):{RST}")
    for suite, name in real_failures:
        print(f"  {RED}✗{RST} [{suite}] {name}")
if empty:
    print()
    print(f"{RED}{BLD}Suites that ran no tests ({len(empty)}):{RST}")
    for name in empty:
        print(f"  {RED}✗{RST} {name}")
if fixtures:
    print()
    print(f"{RED}{BLD}Fixtures that failed outside their tests ({len(fixtures)}):{RST}")
    for suite, name, site, msg in fixtures:
        print(f"  {RED}✗{RST} [{suite}] {name} @{site} — {msg}")
if unexpected:
    print()
    print(f"{RED}{BLD}Inconclusive, or skipped and not on EXPECTED_SKIPS ({len(unexpected)}):{RST}")
    for suite, name, result, reason in unexpected:
        print(f"  {RED}✗{RST} [{suite}] {name} — {result}: {reason}")
if parse_errors:
    print()
    print(f"{YEL}Result parse warnings:{RST}")
    for suite, msg in parse_errors:
        print(f"  {YEL}![{suite}] {msg}{RST}")

# A runner that exited non-zero although nothing failed in its results (a crash after the results were written, an
# editor error): the script exits 1 for it, so the last line must not say all passed.
dotnet_rc, unity_rc = os.environ.get("DOTNET_RC", "0"), os.environ.get("UNITY_RC", "0")   # the harness's exit code · a flag for the Unity runs
runners = ([f"dotnet exited {dotnet_rc}"] if dotnet_rc not in ("", "0") else []) + (["a Unity run exited non-zero, was not started, or the projects differ"] if unity_rc not in ("", "0") else [])
inconclusive = sum(1 for x in unexpected if x[2] == "Inconclusive")
reasons = fai or parse_errors or missing or empty or unexpected or fixtures

print()
if not reasons and not runners:
    print(f"{GRN}{BLD}✔ All passed ({pas}/{tot}){RST}")
    sys.exit(0)
else:
    suffix = f", {len(missing)} suite(s) missing" if missing else ""
    suffix += f", {len(empty)} suite(s) ran no tests" if empty else ""
    suffix += f", {len(parse_errors)} unreadable result(s)" if parse_errors else ""
    suffix += f", {len(fixtures)} fixture failure(s) outside tests" if fixtures else ""
    suffix += f", {inconclusive} inconclusive" if inconclusive else ""
    suffix += f", {len(unexpected) - inconclusive} unexpected skip(s)" if len(unexpected) > inconclusive else ""
    suffix += f", but {' · '.join(runners)} with nothing failed in its results — see its log" if not reasons else ""
    print(f"{RED}{BLD}✗ {fai} failed / {tot} total{suffix}{RST}")
    sys.exit(1)
PY
}

# ── Run ──────────────────────────────────────────────────────────────────────
DOTNET_RC=0
UNITY_RC=0

[[ "${RUN_DOTNET}" -eq 1 ]] && { run_dotnet_harness; DOTNET_RC=$?; }
if [[ "${RUN_EDITMODE}" -eq 1 || "${RUN_PLAYMODE}" -eq 1 || "${RUN_PLAYER}" -eq 1 || "${RUN_IL2CPP}" -eq 1 ]]; then
  run_unity_tests; UNITY_RC=$?
fi

print_summary
SUMMARY_RC=$?

echo
echo "Result files: ${RESULTS_DIR}"

# Exit code: non-zero if any run or the summary failed
if [[ ${DOTNET_RC} -ne 0 || ${UNITY_RC} -ne 0 || ${SUMMARY_RC} -ne 0 ]]; then
  exit 1
fi
exit 0
