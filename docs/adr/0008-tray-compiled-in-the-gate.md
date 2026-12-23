# 0008. The gate compiles the Windows tray

Status: Accepted

## Context

[0007](0007-gate-in-a-linux-container.md) left the tray (`src/Loom.Shell.Windows`) out of the gate, to be built on
Windows only. A pull request could therefore break its compilation and still be green: the break showed when someone
built it on Windows, or when a release was built. The release already compiles the tray in the same Linux container,
with `EnableWindowsTargeting`.

## Decision

The gate compiles the tray in the Linux container, as a step of its own after `Loom.slnx`. This replaces what 0007 says
about where the tray is built; the rest of 0007 stands. `Loom.slnx` still leaves the tray out, and `Loom.Windows.slnx`
is still the solution to open on Windows.

## Consequences

- A change that breaks the tray's compilation, or adds a warning to it, fails the pull request's check.
- The gate takes a little longer, and downloads the Windows desktop reference packages when they are not cached.
- The tray is still not run: its behaviour and its rendering are checked by hand on Windows.
