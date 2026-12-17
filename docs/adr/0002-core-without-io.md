# 0002. A core without I/O, adapters around it

Status: Accepted

## Context

loom's rules (how a plan's steps become due, how a decision is answered, how references resolve, which mention matches
a condition) are the product. They must be testable fast and deterministically, while the sources, the store and the
models they depend on are slow, remote, or both.

## Decision

`Loom.Core` holds the domain and the ports, and does no I/O. Every adapter is a project of its own that references the
core: `Loom.Store.Sqlite`, one `Loom.Sources.*` per source, `Loom.Llm` for the semantic operations, and one
`Loom.Llm.*` per model provider, which also references `Loom.Llm`. Some adapters also reference `Loom.Cli`: the
Fireflies, Linear and Microsoft 365 sources and the Claude Code and Cursor providers, which run Claude Code or Cursor
through it read-only, and the Claude Code and Codex session sources, which use its readers of session files and of a
repository's remote. `Loom.Host` is the composition root.

Time comes in through `TimeProvider`. The system clock, `Thread.Sleep`, `Task.Delay` without a `TimeProvider`,
file reads and writes without an explicit encoding, and `Environment.NewLine` are banned at build time
(`BannedSymbols.txt`, with warnings as errors).

An architecture test in `Loom.Core.Tests` fails on any project reference outside these rules.

## Consequences

- The core's tests run in memory with a fake clock, with no waiting and no flakiness from time.
- Adding a source or a provider is a new project behind an existing port, with contract tests of its own.
- Some code that would be shorter inline goes through a port instead.
