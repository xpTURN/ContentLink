#!/usr/bin/env bash
#
# check-linktests-sync.sh — the Unity test projects carry the same fixtures.
#
# tests/LinkTests.<major.minor> is one project per editor line. The test code is one copy, in the package
# (com.xpTURN.ContentLink/Tests); the fixtures are a copy in each project (Assets/Test*, and the package
# Packages/com.xpturn.contentlink.tests.resources), because an editor writes into them. A change made in one copy only
# would test the editors against different content, so this compares the files git tracks or would track: the same
# paths, the same bytes — .meta GUIDs included. A material's "version:" line is left out: each editor writes its own.
#
# Usage:
#   tools/check-linktests-sync.sh
#
# Exit code: 0 when the copies agree, 1 with the files that differ, 2 when there is nothing to compare.
set -uo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "${REPO_ROOT}" || exit 2

python3 - <<'PY'
import glob, os, re, subprocess, sys

projects = sorted(p for p in glob.glob("tests/LinkTests.*") if os.path.isdir(p))
if len(projects) < 2:
    print(f"two projects or more are needed to compare, found: {', '.join(projects) or 'none'}", file=sys.stderr)
    sys.exit(2)

SHARED = re.compile(r"(Assets/Test[^/]*(/|$)|Packages/com\.xpturn\.contentlink\.tests\.resources/)")
MATERIAL_VERSION = re.compile(rb"(?m)^  version: \d+\r?$")   # the render pipeline's AssetVersion, upgraded by each editor

def files(project):
    out = subprocess.run(["git", "ls-files", "-z", "--cached", "--others", "--exclude-standard", "--", project],
                         check=True, stdout=subprocess.PIPE).stdout.decode("utf-8")
    names = (f[len(project) + 1:] for f in out.split("\0") if f and os.path.isfile(f))
    return {n for n in names if SHARED.match(n)}

def content(project, name):
    with open(os.path.join(project, name), "rb") as f:
        data = f.read()
    return MATERIAL_VERSION.sub(b"", data) if name.endswith(".mat") else data

first, problems = projects[0], []
base = files(first)
if not base:
    print(f"{first} holds no fixtures", file=sys.stderr)
    sys.exit(2)
for other in projects[1:]:
    theirs = files(other)
    problems += [f"only in {first}: {n}" for n in sorted(base - theirs)]
    problems += [f"only in {other}: {n}" for n in sorted(theirs - base)]
    problems += [f"{first} and {other} differ: {n}" for n in sorted(base & theirs) if content(first, n) != content(other, n)]
if problems:
    print("The Unity test projects do not carry the same fixtures — make the change in every copy:", file=sys.stderr)
    for p in problems:
        print("  " + p, file=sys.stderr)
    sys.exit(1)
print(f"{len(base)} fixture file(s) are the same in {', '.join(projects)}.")
PY
