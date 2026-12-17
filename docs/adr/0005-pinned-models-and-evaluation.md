# 0005. Semantic operations on pinned models, measured on a corpus, confirmed by the user

Status: Accepted

## Context

loom uses a model for what code cannot decide: extracting commitments and decisions from a text, matching a mention to
a condition, rewriting a question and answering it from meeting passages, reading a calendar through a connector. A
model's answers change with the model, its version and its settings, and a wrong answer that acts silently would cost
the user's trust.

## Decision

- **Operations, not prompts.** Each semantic operation (`Extract`, `MatchMentions`, `AnswerRecall`, …) is a class in
  `Loom.Llm` with its own prompt and a JSON schema for its answer. The provider (Foundry, the Anthropic API, a Claude
  subscription through Claude Code, the Cursor CLI, or recorded answers on disk) is chosen by configuration.
- **Pinned models.** Each provider's model, version and settings are pinned in the shipped `appsettings.json`. An answer
  from any other model is discarded and the text stays pending, with the reason.
- **Measured before shipped.** `Loom.Eval` runs an operation over the corpus in `tests/Loom.Eval/corpus` (invented
  texts, most cases tagged with what they check) and scores it. A pin changes only after the evaluation measured it.
  Code decides whatever it can (dates, references, "no meeting covers this") without a model call.
- **The user confirms.** Extracted steps are candidates; nothing becomes a plan until the user confirms it. A step that
  repeats one already proposed is not proposed again, and near-duplicates are marked.

## Consequences

- Changing a model is deliberate and costs an evaluation run.
- A provider that cannot be reached leaves texts pending until a poll succeeds; nothing is lost.
- Recorded answers (the `File` provider) make the daemon's behaviour on a given answer reproducible in tests.
