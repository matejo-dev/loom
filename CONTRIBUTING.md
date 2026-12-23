# Contributing to loom

Thanks for considering a contribution. This page is the short version of how loom is built, tested and reviewed. By
participating you agree to the [Code of Conduct](CODE_OF_CONDUCT.md).

## Before you start

- **Bugs and ideas**: open an issue with one of the templates.
- **Security problems**: do not open a public issue. Follow [SECURITY.md](SECURITY.md).
- **Larger changes**: open an issue first and describe the approach there; the design of a change is discussed in its
  issue. Decisions that shape loom as a whole are recorded as ADRs in [docs/adr](docs/adr/README.md): read the ones
  that touch your area before proposing to change them. A change to an accepted decision comes with a new ADR that
  supersedes the old one.

## Build and test

You need the .NET SDK pinned in `global.json`.

```sh
dotnet build Loom.slnx
dotnet test --solution Loom.slnx
```

The tests run on Microsoft Testing Platform, hence `--solution`. On Windows, `Loom.Windows.slnx` also builds the tray.

Linux is the reference platform. Before opening a pull request, run the gate, which builds and tests inside the pinned
.NET SDK container exactly as CI does (it needs Docker):

```sh
pwsh scripts/gate.ps1
```

CI runs the same script on every pull request (the check "Test execution"). See
[docs/adr/0007-gate-in-a-linux-container.md](docs/adr/0007-gate-in-a-linux-container.md).

## What a change needs

- **Tests that can fail.** A test must break when the behaviour it names breaks: no tests that only assert what a fake
  returns, no sleeps used as synchronisation, no network, time through the fake clock. The rules of the domain live in
  `Loom.Core` and are tested there, in memory; an architecture test fails on a forbidden project reference.
- **Linux as well as Windows.** Build paths with the `Path` APIs, and do not assume `.exe`, a drive letter, a
  case-insensitive file system, CRLF line endings or the machine's culture.
- **Sources stay read-only.** A new source, or a new call to an existing one, shows in its contract tests which calls
  it makes, and every one of them only reads. See [docs/adr/0003-read-only-sources.md](docs/adr/0003-read-only-sources.md).
- **Model changes are measured.** A change to a prompt, a schema or a pinned model comes with a run of `Loom.Eval` on
  the corpus in `tests/Loom.Eval/corpus`, and its scores before and after in the pull request. See
  [docs/adr/0005-pinned-models-and-evaluation.md](docs/adr/0005-pinned-models-and-evaluation.md).
- **Invented data only.** Fixtures, recordings and corpus cases use invented people, organisations and texts (for
  example `contoso`, `example.com`). Never commit a real message, transcript, work item, name or token, even from your
  own work.
- **The Windows tray is checked by hand.** The gate compiles `src/Loom.Shell.Windows`, which has no automated tests: if you
  change it, say in the pull request what you checked on Windows.
- **Docs.** Update the README or the ADRs your change makes stale.
- **English** for code comments, documentation and commit messages.

## Pull requests

Keep a pull request to one concern, explain the why in the description, and expect the gate to be green before review.
Dependency updates arrive through Dependabot; if you bump a dependency by hand, say what changed for loom.
