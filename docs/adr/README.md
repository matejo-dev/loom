# Architecture decision records

Each record states one decision that shapes loom, why it was taken, and what it costs. A record is not edited once
accepted: a decision that changes gets a new record that supersedes the old one.

| # | Decision | Status |
|---|---|---|
| [0001](0001-local-daemon-thin-surfaces.md) | A local daemon owns everything; MCP, panel, tray and CLI are thin surfaces | Accepted |
| [0002](0002-core-without-io.md) | A core without I/O, adapters around it | Accepted |
| [0003](0003-read-only-sources.md) | Every source is read-only | Accepted |
| [0004](0004-sqlite-store.md) | One SQLite file per user, every row scoped to its owner | Accepted |
| [0005](0005-pinned-models-and-evaluation.md) | Semantic operations on pinned models, measured on a corpus, confirmed by the user | Accepted |
| [0006](0006-settings-store-and-file.md) | Settings in the store, `loom.json` as their copy and fallback | Accepted |
| [0007](0007-gate-in-a-linux-container.md) | One gate, in a pinned Linux container, locally and in CI | Accepted, amended by 0008 |
| [0008](0008-tray-compiled-in-the-gate.md) | The gate compiles the Windows tray | Accepted |
