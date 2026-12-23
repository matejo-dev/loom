# 0007. One gate, in a pinned Linux container, locally and in CI

Status: Accepted, except where the tray is built: see [0008](0008-tray-compiled-in-the-gate.md)

## Context

loom is developed on Windows and runs on Windows and Linux. Tests that pass on one machine and fail on another, or
locally and not in CI, waste review time.

## Decision

- **Linux is the reference platform.** The gate (`scripts/gate.sh`) builds and runs every test project inside the
  pinned `mcr.microsoft.com/dotnet/sdk` image, on a copy of the repository. `scripts/gate.ps1` runs it the same way from
  Windows through Docker.
- **CI runs the same script** in the same image (`.github/workflows/gate.yml`) on every pull request to `main` and
  every push to it.
- **Tests are deterministic**: a fake clock (see 0002), no network, recorded or fake services for every source, and the
  panel tested end to end in Chromium with Playwright.
- **Opt-in, local only**: mutation testing of `Loom.Core` with Stryker (`LOOM_GATE_MUTATION=1`) and the evaluation of
  the models (see 0005), which needs the providers' credentials.
- The Windows tray (`Loom.Windows.slnx`) is built on Windows only; the Linux gate builds `Loom.slnx`.

## Consequences

- One command answers "is this ready": the same on every machine and in CI.
- The tray's rendering is not covered by the gate.
- Each new external dependency needs a fake or a recording before its code can be tested.
