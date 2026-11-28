# Documentation

| Document | What's in it |
|---|---|
| [functional-spec.md](functional-spec.md) | What the app does: accounts, scheduling, filing, gaps, actions, credentials, sign-in, notifications, UI and commands. |
| [architecture.md](architecture.md) | How it's built: projects, key flows (tick, account run, assisted sign-in, shared logins, gaps, config reload), persistence and security. |
| [site-recipes.md](site-recipes.md) | The YAML recipe format for adding a site. |
| [agent-guide.md](agent-guide.md) | Instructions for an AI agent setting the app up from the command line. |

## Planned: receipts

| Document | What's in it |
|---|---|
| [receipts/functional-spec.md](receipts/functional-spec.md) | Per-order receipts (Amazon first) with per-item business/personal classification, rules, an optional AI categorizer command, review and hand-off. |
| [receipts/architecture.md](receipts/architecture.md) | Data model, fetching orders through the existing sign-in pipeline, the classification pipeline, the categorizer contract, API and tests. |

Keep these documents current with the code. A change in behaviour updates the functional spec in
the same commit, and a change in structure updates the architecture doc.
