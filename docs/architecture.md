# Statement Downloader — Architecture

Status: current · Last updated: 2026-11-28 · See also [functional-spec.md](functional-spec.md),
[site-recipes.md](site-recipes.md), and the planned [receipts architecture](receipts/architecture.md)

## 1. Overview

A single cross-platform .NET 10 application. One process runs as a per-user
background agent with an hourly scheduler and a localhost web UI; the same
executable also offers one-shot CLI commands.

```
          ┌────────────────────── StatementDownloader.App ───────────────────────┐
 OS start │  CLI commands      Agent (hourly tick)        Web UI (localhost)     │
 at login │        └──────────────┬──────────┴─────────────────┘                 │
          └───────────────────────┼──────────────────────────────────────────────┘
                                  ▼
          ┌────────────────────── StatementDownloader.Core ──────────────────────┐
          │ Config · SchedulePlanner · CycleEstimator · AccountRunner            │
          │ DocumentFiler · Auth state · NotificationCenter · Stores (JSON)      │
          │ Interfaces: ISiteFetcher · ISecretProvider · IDocumentAction ·       │
          │             INotificationChannel                                     │
          └────────┬──────────────────┬───────────────────┬─────────────────────┘
                   ▼                  ▼                   ▼
          .Sites (Playwright,  .Secrets (Bitwarden   .Actions (webhook,
           PdfPig parsers)      SDK, OS keychain)     run-command)
```

Core has no dependency on Playwright, Bitwarden or any OS API; everything external
sits behind an interface, which keeps it testable and keeps the platform-specific
code small.

## 2. Projects

| Project | Responsibility | Key dependencies |
|---|---|---|
| `StatementDownloader.Core` | Domain model, config loading, in-place config edits (`ConfigEditor`) and live reload (`ConfigReload`), scheduling, cycle learning, gap finding (`GapFinder`), shared logins (`Logins`), account runs, filing, auth state, notifications, the sign-in-code mailbox (`Mailbox`), JSON stores. | YamlDotNet, MailKit |
| `StatementDownloader.Sites` | A Playwright base class (profiles, downloads, assisted sign-in, diagnostics), the site-recipe engine that runs the YAML recipes in `sites/` (embedded at build), PDF text extraction, and any code-based sites. | Microsoft.Playwright, PdfPig, YamlDotNet |
| `StatementDownloader.Secrets` | `ISecretProvider` for Bitwarden Secrets Manager and env vars; `ITokenStore` for Windows Credential Manager / macOS Keychain. | Bitwarden.Secrets.Sdk |
| `StatementDownloader.Actions` | `IDocumentAction` implementations: `webhook`, `run-command`. Notification channels (`ntfy`, `email`). | — |
| `StatementDownloader.App` | Composition root: CLI parsing, agent commands (`AgentCommands`: `accounts …`, `settings …`, `agent-guide`), `SettingsService` (shared by the Settings page and those commands), `ConfigWatcher`, hosted agent, minimal-API web UI (`WebUi`, single-page `ui/index.html`), OS install. | ASP.NET Core |
| `StatementDownloader.Tests` | Unit tests for core logic and parsers. | xUnit |

## 3. Key flows

### 3.1 Tick

```
Agent timer (hourly) / `tick`
  └─ acquire run lock (dataDir/run.lock)
  └─ for each enabled account (accounts sharing a login are run together, see §3.4):
        decision = SchedulePlanner.Decide(account, schedule state, document history, auth state, now)
        None          → skip
        SignInOnly    → AccountRunner.Run(signInOnly)
        FullCheck     → AccountRunner.Run(full)
        Overdue/Stale → NotificationCenter.Raise(...) and maybe FullCheck
  └─ NotificationCenter.SendReminders(now); flush held notifications
```

### 3.2 Account run

```
AccountRunner.Run(account, mode, interactive)
  1. Auth pre-check: expired remembered sign-in → NeedsAssist (unattended runs stop here)
  2. credential = ISecretProvider.Get(account.credential)
  3. result = ISiteFetcher.Run(SiteContext{ credential, profileDir, tempDir,
                                            known documents, signInOnly, interactive })
  4. sign-in failed  → AuthTransitions.Failed, record AuthEvent, Raise issue "auth:<id>"
     sign-in worked  → AuthTransitions.Succeeded, record AuthEvent, Resolve "auth:<id>"
  5. for each new document: DocumentFiler.File → DocumentStore.Add
        review? → pending ; else → run actions, store results
  6. Notify: documents filed / action results / failures
```

### 3.3 Assisted sign-in

`POST /api/accounts/{id}/assist` (from the UI or a notification link) sets the state
to *Signing in* and runs `AccountRunner.Run(full, interactive: true)` in the
background. The Playwright base class launches a headed browser with the account's
persistent profile, fills the credentials, then polls the site's `IsSignedIn` check
every 2 seconds for up to 10 minutes while the person completes the challenge. On
success the run continues straight into the document check.

For `yourBrowser` sites, `BrowserSession` instead starts the installed Chrome (or Edge) with its
own user-data folder next to the profile, no sync and no extensions, and a remote-debugging
port bound to `127.0.0.1`. It then attaches with `ConnectOverCDPAsync`, so the person passes the
site's human check in a real browser and the recipe drives the same window afterwards. The
window is closed when the run ends. `attended` / `unattended` decide whether a scheduled run may
open the window by itself (`SiteContext` interactive flag and the `NeedsPerson` / `OpensWindow`
properties on the fetcher). With `emailCode`, the fetcher asks `Mailbox` (IMAP, read-only) for
the newest matching message after the sign-in and types the code.

### 3.4 Shared logins

`Logins` groups enabled accounts by (site, credential). A login has one id, one browser profile
folder (taken over from an older per-account profile the first time), one auth state and one
"needs you" issue. When any account on a login is due, `TickRunner` runs its siblings in the
same browser session. Each downloaded document is matched to an account by `accountOption`
(plus `siteOptions.formerAccounts`) and skipped if it matches none.

### 3.5 Gaps and fill

`GapFinder.Find(dates, expectFrom, marks, quiet)` is pure. It derives the usual cycle (the
lower quartile of intervals, so long holes don't stretch it), lists expected slots between
documents and back to `expectFrom`, and applies the person's marks (`GetMyself`,
`NoStatement`) and a fill's findings (not on the site). With quiet months, slots without a
document aren't counted as missing. A fill run passes the open slots' date ranges to the
fetcher in `SiteContext`, which downloads only listed documents in those ranges. The results
are filed as `Backfilled`, so actions skip them unless asked (`ActionsRequested`).
`expectFrom`, the marks and the per-account quiet-months override live in
`schedule-state.json`.

### 3.6 Config changes

`ConfigEditor` rewrites only the lines it changes, keeping comments, writes
`config.yaml.bak`, and validates by loading the result first. `ConfigWatcher` (a file watcher
plus a slow poll) reloads the file after any change. `ConfigReload.Apply` copies the new values
into the live objects and swaps the account list, so a run already in progress finishes with
the settings it started with. Settings that are only read at startup (e.g. the UI port) are
logged as needing a restart. A file that doesn't load is logged and ignored.

## 4. Scheduling model

`CycleEstimator.Estimate(dates, postingDelays, options)` returns
`{ IntervalDays, SpreadDays, PostingDelayDays, NextExpected, WindowStart, WindowEnd }`
or `null` with fewer than 3 dates. It's a pure function, unit-tested with real
billing histories.

`SchedulePlanner.Decide(...)` is also pure: given the account's schedule config,
the estimate, `ScheduleState` (last full check, last sign-in check, overdue notices
sent for which expected date) and `now`, it returns one decision. Because the
estimate is always derived from the latest document, finding a document
automatically moves the window to the next cycle — there is no "cycle complete"
flag to keep in sync.

## 5. Site fetchers

```csharp
public interface ISiteFetcher
{
    string SiteId { get; }
    string DisplayName { get; }
    Task<SiteResult> RunAsync(SiteContext context, CancellationToken ct);
}
```

`PlaywrightSiteFetcher` (abstract) implements the shared parts:

- **Persistent profile** per account: `dataDir/profiles/<account-id>` via
  `LaunchPersistentContextAsync`, headless unless interactive.
- **Sign-in skeleton**: `IsSignedInAsync` → if not, `FillAndSubmitSignInAsync` →
  `ClassifySignInFailureAsync` (verification code / CAPTCHA / password rejected /
  site changed). In interactive mode it waits for the person instead of failing on a
  challenge.
- **Remembered-until**: max expiry of the cookies the site names as its sign-in
  cookies (or of all persistent cookies for the site's domain).
- **Downloads** into a temp folder; the core files them.
- **Diagnostics**: on any failure, a screenshot and HTML snapshot to
  `dataDir/diagnostics/<account-id>/<timestamp>/`.

Concrete sites supply only: sign-in URL and selectors, the signed-in check, how
to list documents, and how to parse a downloaded PDF (`IDocumentParser`).

**Site recipes.** Almost all sites supply those as data: a YAML recipe
([format](site-recipes.md)) run by `RecipeSiteFetcher`, with `RecipeParser` reading
the PDF and `RecipeRows` reading list rows (both pure functions, so each recipe's
`tests:` samples run in the unit tests). `SiteRegistry.All(localDir)` builds the site
list from code sites, then the built-in recipes (`sites/*.yaml`, embedded resources),
then `*.yaml` in the `sites` folder next to the config file; a later entry with the
same id replaces an earlier one. Recipes are never fetched at run time, because a
recipe decides where credentials are typed.

## 5a. Notification routing

`NotificationCenter` decides, when a notification is actually sent (immediately, after
quiet hours, as a reminder, or in the daily summary):

1. **Muted?** `MutedBecause(n)` checks `notifications.enabled`, the account's `notify`, and
   the group's `enabled`, using the live config (Settings changes apply without a
   restart). A muted notification is logged with `Skipped` and sent nowhere. The issue
   stays open.
2. **Group.** `GroupOf(n)` is `n.Group` (set for a group's daily summary) or the account's
   `group`. If `notifications.groups` lists addresses for it and the level's route includes
   an email channel, the notification is sent with `EmailTo` set to them.
3. **Channels.** The level's `routes` pick the channels. `EmailChannel` (an `IEmailChannel`)
   sends to `EmailTo` when set, else to its own `to`; other channels ignore `EmailTo`.

Digest items are grouped by `GroupOf`, giving one summary per group. The SMTP password is
a secret reference resolved per send (`keychain:` = Windows Credential Manager / macOS
Keychain), never stored in YAML. Settings edits `notifications.enabled`,
`notifications.groups` (rewritten as a block) and each account's `notify` through
`ConfigEditor`, keeping the rest of the file as written.

## 6. Persistence

All state is JSON in the per-user data folder (Windows `%LOCALAPPDATA%\statement-downloader`,
macOS `~/Library/Application Support/statement-downloader`), written atomically
(temp file + rename):

| File | Contents |
|---|---|
| `documents.json` | Every filed document per account: date, statement #, amount, path, hash, first seen, action results, review state. |
| `auth-state.json` | Current sign-in state per account. |
| `auth-events.json` | Sign-in history. |
| `schedule-state.json` | Last checks and overdue notices per account; gap marks, documents-start month and quiet-months override. |
| `notifications.json` | Open, resolved and dismissed issues, notification history, held notifications. |
| `profiles/` | Browser profiles (cookies). Treat as sensitive. |
| `diagnostics/` | Failure screenshots and HTML (and `--capture` page snapshots). |
| `run.lock` | Held during a tick, check, fill or review approval, so two never run at once. |
| `agent.log` | The background agent's log. |
| `ui-key` | The per-install key for state-changing UI requests. |

JSON files are adequate for one user with tens of accounts; the stores sit behind
interfaces so SQLite can replace them later.

## 7. Security

- No credentials in config, repo, logs, notifications or diagnostics. Credentials
  are fetched per run and held only in memory.
- The Bitwarden access token lives in the OS credential store; a machine account
  should be granted access only to the project holding these logins.
- The web UI binds to `127.0.0.1` only and requires a per-install random key
  (stored in the data folder, included in notification links) for state-changing
  requests.
- Browser profiles contain session cookies; they live in the per-user data folder
  and are never synced.

## 8. Platform specifics

| Concern | Windows | macOS |
|---|---|---|
| Start at sign-in | Per-user Task Scheduler task "At log on" running `serve --hidden` (no admin needed; window hidden, log in `agent.log`) | `~/Library/LaunchAgents/…plist` with `RunAtLoad` |
| Token store | Credential Manager (`CredReadW`/`CredWriteW`) | Keychain (`security` CLI) |
| Data folder | `%LOCALAPPDATA%\statement-downloader` | `~/Library/Application Support/statement-downloader` |
| Browser | Playwright Chromium (`playwright install chromium`) | same |

## 9. Extending

- **New site**: write a recipe in `sites/` with synthetic `tests:` samples
  ([how](site-recipes.md#writing-a-recipe)). Only when a recipe can't express the
  site, derive from `PlaywrightSiteFetcher` and add it to `SiteRegistry.CodeSites`.
- **New action**: implement `IDocumentAction` with a unique `Type` and register it.
- **New document type**: see the [receipts architecture](receipts/architecture.md) for how
  orders (rather than periodic documents) are added on the same sign-in pipeline.
- **New notification channel**: implement `INotificationChannel` (or `IEmailChannel`, to
  receive the group's addresses in `Notification.EmailTo`).

## 10. Open questions

1. ~~DeKalb Water post-sign-in navigation~~ — mapped: `#billTable` inside
   `iframe#iframe-BILLINQ`, PDFs from `/app/eBillViewerServlet`.
2. Cross-machine coordination when both a PC and a laptop run the agent — today each
   machine keeps its own state; server-side duplicate checks in actions prevent
   double-recording. A shared lock in the documents folder is a possible addition.
3. Daily digest timing and format.
