## What and why

<!-- What does this change, and what problem does it solve? Link the issue if there is one. -->

## What a user will notice

<!-- New or changed MCP tools, panel or tray behaviour, settings, defaults, stored data (a migration), sources read.
     Write "nothing" if the change is internal. -->

## How it was verified

<!-- The commands you ran and on which OS (the gate: `pwsh scripts/gate.ps1`). For a change to the Windows tray, what
     you checked by hand. For a change to a prompt, a schema or a pinned model, the Loom.Eval scores before and after.
     Say what you did not run. -->

## Checklist

- [ ] Tests cover the change and would fail without it; no test removed or skipped without saying why here
- [ ] The gate is green on Linux
- [ ] Sources stay read-only: every new call to a shared system only reads
- [ ] Only invented data in fixtures, recordings and corpus cases: no real names, messages, transcripts or tokens
- [ ] README, `docs/` and ADRs updated, or not affected
