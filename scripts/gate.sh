#!/bin/sh
# Runs INSIDE the Linux SDK container (see gate.ps1). The repo is mounted read-only at /src
# and copied to /work, so that host (Windows) and container (Linux) builds never share bin/ or obj/.
#
# Steps, in order; each prints its name and any non-zero exit fails the gate:
#   build, tray (compiled only), notices (each NuGet package shipped has its row), browsers (Chromium for the panel's
#   Playwright tests), test (with TRX), and only when LOOM_GATE_MUTATION=1 the Stryker run (slow, so opt-in).
set -eu

# Tells tests they run inside the reference gate (see PlatformTests in Loom.Core.Tests).
export LOOM_GATE=1

SRC=${LOOM_SRC:-/src}
WORK=${LOOM_WORK:-/work}

step() {
    echo
    echo "=== gate step: $1"
}

rm -rf "$WORK"
mkdir -p "$WORK"
(cd "$SRC" && tar --exclude=bin --exclude=obj --exclude=TestResults --exclude=StrykerOutput --exclude=./.claude/worktrees -cf - .) | (cd "$WORK" && tar -xf -)
cd "$WORK"

# LOOM_GATE_MUTATION_SINCE=<commit-ish> mutates only the files changed since it, plus every mutant that a changed test
# covers. Resolved here, before the build, so a wrong target fails in seconds rather than after the tests. Stryker reads
# the history through LibGit2Sharp, so it needs the repository itself (a worktree's .git is a file pointing outside the
# container), and it is handed a full commit id: Stryker 5.0.0 does not find an abbreviated one.
STRYKER_SINCE=
if [ "${LOOM_GATE_MUTATION:-0}" = "1" ] && [ -n "${LOOM_GATE_MUTATION_SINCE:-}" ]; then
    if [ ! -d "$WORK/.git" ]; then
        echo "LOOM_GATE_MUTATION_SINCE needs the main checkout: $SRC/.git is not a repository directory (a worktree?)."
        exit 1
    fi
    # The copy in $WORK is not owned by the container's user, and git and libgit2 refuse such a repository otherwise.
    git config --global --add safe.directory "$WORK"
    STRYKER_SINCE=$(git -C "$WORK" rev-parse --verify "${LOOM_GATE_MUTATION_SINCE}^{commit}")
    echo "Mutation since $LOOM_GATE_MUTATION_SINCE = $STRYKER_SINCE"
fi

dotnet --version

step build
dotnet build Loom.slnx -c Release

# The Windows tray is not in Loom.slnx and does not run here, but it compiles on Linux with the flag package.sh
# publishes it with. Without this step a change that breaks it stays green until a release is built.
step "tray (compiled, not run)"
dotnet build src/Loom.Shell.Windows -c Release -p:EnableWindowsTargeting=true

# package.sh stops on the same check: without this step a new package with no row stays green until a release is built.
step notices
sh scripts/notices.sh src/Loom.Host/bin/Release/net10.0/Loom.Host.deps.json \
    src/Loom.Shell.Windows/bin/Release/*/loom-tray.deps.json

# The panel's end-to-end tests (tests/Loom.Panel.Tests) drive the full Chromium in headless mode: the script
# Microsoft.Playwright generates at build installs the browser build pinned by the package and, as root in the
# container, the system libraries it needs (apt). gate.ps1 keeps the downloaded browser in a volume between runs.
step browsers
pwsh "$WORK/tests/Loom.Panel.Tests/bin/Release/net10.0/playwright.ps1" install --with-deps chromium

step test
# One results folder per test project: in the flat default, two projects starting at the same instant name their TRX
# alike and one overwrites the other.
dotnet test --solution Loom.slnx -c Release --no-build --report-xunit-trx --results-directory "$WORK/TestResults" \
    --results-directory-layout per-module

if [ "${LOOM_GATE_MUTATION:-0}" = "1" ]; then
    step "stryker (mutation score on Loom.Core)"
    dotnet tool restore
    # Run from the test project's folder (Stryker's project mode), so the mutants are tested by Loom.Core.Tests alone.
    # From the solution, Stryker 5.0.0 takes every test project reaching Loom.Core (Contracts, Scenarios and the
    # panel's Chromium tests too) whatever the configuration names.
    # Six runners, not Stryker's default of half the cores: the default can keep the Docker VM so busy that the docker
    # CLI stops answering and the container is lost with no score. Each runner's test host runs its own tests in
    # parallel, so fewer runners still use the machine.
    cd "$WORK/tests/Loom.Core.Tests"
    set -- --config-file "$WORK/stryker-config.json" --concurrency 6
    if [ -n "$STRYKER_SINCE" ]; then
        set -- "$@" "--since:$STRYKER_SINCE"
    fi
    # The reports (the survivors and timeouts mutant by mutant) outlive the container only in a folder of the host:
    # gate.ps1 mounts the repo's StrykerOutput there. One folder per run, named like Stryker's own (UTC).
    if [ -d /stryker-output ]; then
        out="/stryker-output/$(date -u +%Y-%m-%d.%H-%M-%S)"
        echo "Stryker reports: $out (StrykerOutput in the repo on the host)"
        set -- "$@" --output "$out"
    fi
    dotnet stryker "$@"
else
    echo
    echo "(stryker skipped: set LOOM_GATE_MUTATION=1 to run the mutation score)"
fi

echo
echo "GATE: green"
