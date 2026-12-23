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

## Layout

```
src/    Loom.Core (domain, ports, no I/O)
        Loom.Store.Sqlite, Loom.Sources.*, Loom.Llm   adapters, each referencing Core (some also Loom.Cli)
        Loom.Llm.*                                    one project per LLM provider, referencing Loom.Llm and Core (some also Loom.Cli)
        Loom.Cli                                      running Claude Code and Cursor read-only; reading session files and git remotes
        Loom.Host                                     composition root (ASP.NET Core daemon, MCP server, web panel)
        Loom.Shell.Windows                            the Windows tray and flyout (net10.0-windows, Loom.Windows.slnx only)
tests/  Loom.Core.Tests        the core's rules, in memory
        Loom.Contracts.Tests   each adapter against recorded or fake services, and the store
        Loom.Scenarios.Tests   the daemon end to end, in memory
        Loom.Panel.Tests       the web panel in Chromium (Playwright)
        Loom.Eval              the evaluation console: extraction, mention matching and recall measured on the corpora
        Loom.Testing, Loom.CliDouble   shared helpers and a stand-in command-line program
docs/   install.md, using.md, sources.md, slack.md, configuration.md, releasing.md
        adr/ (architecture decision records)
```

An architecture test in `Loom.Core.Tests` fails on a forbidden project reference.

## Build and test

You need the .NET 10 SDK, 10.0.204 or later, or a newer SDK with the ASP.NET Core 10 runtime beside it, which the tests
and the daemon run on. The gate below builds with a fixed SDK, and that is the build that counts.

```sh
dotnet build Loom.slnx
dotnet test --solution Loom.slnx
```

The tests run on Microsoft Testing Platform (selected in `global.json`), hence `--solution`.

On Windows, `Loom.Windows.slnx` is `Loom.slnx` plus the tray (`src/Loom.Shell.Windows`, net10.0-windows), which the Linux
gate compiles but does not run:

```sh
dotnet build Loom.Windows.slnx
```

### The gate

Linux is the reference platform. Before opening a pull request, run the gate (it needs Docker). It builds and tests, and
compiles the Windows tray, inside the `mcr.microsoft.com/dotnet/sdk:10.0.403` container, on a copy of the repo:

```sh
pwsh scripts/gate.ps1      # Windows; starts Docker Desktop if needed
sh scripts/gate.sh         # inside a Linux container with the repo at /src
```

On GitHub, the workflow `.github/workflows/gate.yml` runs the same script in the same container on every pull request to
`main` and every push to it (the check "Test execution"), without the mutation run (`LOOM_GATE_MUTATION`) and the
evaluation. See [docs/adr/0007-gate-in-a-linux-container.md](docs/adr/0007-gate-in-a-linux-container.md).

### Trying your build on Windows

The first command runs the tray alone. The tray starts the daemon, so to try the two together publish them side by side,
as the other two do:

```
dotnet run --project src/Loom.Shell.Windows
dotnet publish src/Loom.Host -c Release -o %LOCALAPPDATA%\Programs\loom
dotnet publish src/Loom.Shell.Windows -c Release -o %LOCALAPPDATA%\Programs\loom-tray
```

### Measuring a model

The models are pinned (see [docs/configuration.md](docs/configuration.md#pinned-models)). Change a pin only through the
evaluation: `Loom.Eval` reads the pin from the same file, Foundry's reasoning effort included, and an answer from another
model fails its run. `--models a,b` compares other deployments unpinned; with Foundry, `--reasoning-effort` sets the
effort they are measured at.

It measures one provider per run: `--provider Foundry` (default), `Anthropic`, `ClaudeSubscription` or `Cursor`, with
the keys from `LOOM_FOUNDRY_KEY`, `LOOM_ANTHROPIC_KEY` and `LOOM_CURSOR_KEY` or, when unset, from the daemon's own
`secrets.json` (`LOOM_CONFIG_DIR` applies). Foundry also needs its resource's URL, in `LOOM_FOUNDRY_ENDPOINT` or with
`--endpoint`. `--claude-cli` names Claude Code as `ClaudeCode:Cli` does. `--corpus` chooses what is measured:
`synthetic` (the extraction, the default), `mentions` or `recall`. For the subscription mode the result file records
the Claude Code version, which is recorded rather than pinned, since Claude Code updates itself.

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
- **Docs.** Update the pages of `docs/`, the README or the ADRs your change makes stale. A new setting goes in the tables of
  [docs/configuration.md](docs/configuration.md).
- **English** for code comments, documentation and commit messages.

## Pull requests

Keep a pull request to one concern, explain the why in the description, and expect the gate to be green before review.
Dependency updates arrive through Dependabot; if you bump a dependency by hand, say what changed for loom.

## Releases

The packages for Windows and Linux are built, checked and published by `.github/workflows/release.yml`, started by hand:
see [docs/releasing.md](docs/releasing.md).
