# Statement Downloader — Functional Specification

Status: current · Last updated: 2026-11-28 · See also [architecture.md](architecture.md),
[site-recipes.md](site-recipes.md), [agent-guide.md](agent-guide.md), and the planned
[receipts](receipts/functional-spec.md) feature

## 1. Purpose

Statement Downloader signs in to the websites you have accounts with (utilities,
vendors, banks, card issuers), downloads new bills, invoices and statements as
PDFs, files them in the folder you choose, and tells you clearly what happened —
especially when it needs you.

It runs on your own computer (Windows or macOS). Your logins stay in your password
manager; the app reads them only at the moment it signs in.

### Goals

1. **Configurable accounts** — any number of sites and accounts, each with its own
   destination folder and file-name pattern.
2. **Clear notifications** — every message says what happened, to which account,
   and what (if anything) you need to do.
3. **Smart scheduling** — check each account around the time its next document is
   expected, learned from the dates on past documents, instead of polling every site
   every day.
4. **Human-assisted sign-in** — when a site needs a verification code, a CAPTCHA, or
   a fresh "remember this device", the app asks you, opens the site for you, and
   finishes the job as soon as you're done.
5. **Actions after download** — optionally hand each new document to something else:
   call a webhook, or run a script (for example one that records it as an expense in
   your accounting system).

### Non-goals

- Bypassing CAPTCHAs, verification codes or any other bot protection. The app always
  hands those to a person.
- Paying bills.
- Running in the cloud. It is a local, per-user app.

## 2. Concepts

| Term | Meaning |
|---|---|
| **Site** | A website the app knows how to sign in to and download from (e.g. `dekalb-water`). Each site is described by a *site recipe* — a YAML file ([format](site-recipes.md)) — or, for unusual sites, implemented in code. You can add your own recipes without rebuilding the app. |
| **Account** | One of *your* accounts on a site. One site can have several accounts (e.g. two Georgia Power accounts). Configured in your config file. |
| **Login** | The accounts on one site that use the same credential (e.g. a checking account and a card under one Chase sign-in). They share one sign-in (§7.6). |
| **Document** | A downloaded bill, invoice or statement: a PDF plus what was read from it (document date, statement number, amount). |
| **Kind** | `bill`, `invoice` or `statement` — used in file names and notification wording. |
| **Cycle** | How often an account produces a new document, and how much the date varies. Learned from past document dates. |
| **Window** | The date range when the next document is expected. |
| **Gap** | A document that should be in an account's history but isn't (§5.4). |
| **Quiet months** | An account that only gets a statement in months with activity, so a month without one isn't missing (§5.4). |
| **Issue** | Something waiting on you (sign-in help, wrong password, overdue document). Open until resolved. |
| **Action** | Something done with a new document after it's filed (e.g. `webhook`, `run-command`). |

## 3. Configuration

One YAML file per user per machine, outside the repository:

- Windows: `%APPDATA%\statement-downloader\config.yaml`
- macOS: `~/Library/Application Support/statement-downloader/config.yaml`
- Override with `--config <path>`.

See [`config.sample.yaml`](../config.sample.yaml) for the full annotated example.

### 3.1 Per-machine settings

- `documentsRoot` — the folder account folders are relative to. It differs per
  machine (e.g. `G:/My Drive` on Windows, `~/Library/CloudStorage/GoogleDrive-…/My Drive`
  on macOS) so the same account list works on both.
- `ui.port` — port for the local web UI (default 5187, bound to `localhost` only).
- `mailbox` (optional) — where sites email one-time sign-in codes, for recipes with
  `signIn.emailCode`. Read over IMAP, read-only:

  ```yaml
  mailbox:
    host: imap.gmail.com        # the default; port 993 (TLS)
    username: me@gmail.com
    password: bitwarden:<id>    # for Gmail, an app password (myaccount.google.com/apppasswords)
  ```

  The app password opens the whole mailbox; a mailbox that only receives sign-in codes
  (e.g. by a forwarding filter) limits that. `statement-downloader mail recent <sender>`
  shows recent emails from a sender, for writing `emailCode` patterns.

### 3.2 Changing where documents are saved

The web UI's **Settings** page lists accounts by group (with a filter box) and edits
`documentsRoot` and each account's `group`, `tags`, `folder` and `fileName`, showing where the latest document would be saved as you type. Saving
rewrites only those lines of `config.yaml` (comments and layout are kept, the previous
file is kept as `config.yaml.bak`), validates the result first, and applies it to the
running agent without a restart. Documents already saved are not moved.

Editing `config.yaml` by hand, or with another program, also takes effect without a restart.
The agent watches the file and reloads it. A file that doesn't load is logged and the running
configuration is kept. A few settings (e.g. `ui.port`) still need a restart, and the log says
which.

The same edits are available on the command line (`accounts …`, `settings …`, §10), with JSON
output and `--dry-run`, so an AI agent can set the app up ([agent-guide.md](agent-guide.md)).

### 3.3 Accounts

| Field | Required | Description |
|---|---|---|
| `id` | yes | Short unique id, used in commands, URLs and notifications. |
| `name` | no | Display name. Defaults to `id`. |
| `group` | no | The section the account is listed under in the dashboard and Settings, e.g. the business it belongs to. Accounts without one are listed under "Other". |
| `tags` | no | Labels for filtering across groups, e.g. `[utility, gas]`. Stored lower-case. The dashboard shows a chip per tag; selecting chips shows accounts with any of them. |
| `site` | yes | Which site fetcher to use. `statement-downloader sites` lists them. |
| `kind` | no | `bill` (default), `invoice` or `statement`. |
| `credential` | yes | Secret reference for the login (see §6). |
| `siteOptions` | no | Site-specific settings, e.g. the account number when one login covers several accounts. `formerAccounts` lists earlier account numbers (comma-separated, e.g. before a replacement card) that this account's documents may still show. |
| `folder` | yes | Destination folder, relative to `documentsRoot` — no drive letter, leading slash or `..`; files can never be saved outside `documentsRoot`. Tokens: `{year}`, `{month}`, `{account}`, `{kind}`. |
| `fileName` | yes | File name pattern. Tokens: `{date:FORMAT}`, `{statement}`, `{kind}`, `{account}`. Must contain a `{date:…}` token so history can be read back from file names. |
| `schedule` | no | See §4. Default `auto`. |
| `review` | no | `true` = new documents wait in the review list before actions run. Default `false`. |
| `actions` | no | List of actions to run on each new document (§5). |
| `enabled` | no | Default `true`. |
| `notify` | no | `false` = send no notifications for this account on any channel (its issues still show in the UI). Default `true`. |

## 4. Scheduling

### 4.1 How the app runs

The app runs as a per-user background agent started at sign-in (Task Scheduler on
Windows, a LaunchAgent on macOS). It wakes every hour, decides which accounts are
due, and runs those. If the computer was asleep, the next wake-up catches up. It can
also be run once from the command line (`statement-downloader tick`), e.g. from any
other scheduler.

### 4.2 Schedule modes

| Mode | Config | Behaviour |
|---|---|---|
| **auto** (default) | `schedule: auto` (or omit) | Learns the cycle from past document dates (§4.3). Until it has 3 documents, checks once a day. |
| **window** | `schedule: { dayOfMonth: "15-22" }` | Checks only between those days of the month. Wraps across month end (e.g. `"28-4"`). |
| **interval** | `schedule: { every: 7d }` | Checks every N days/hours, for sites with no regular cycle. |

In every mode the account can also be run on demand from the UI or CLI.

### 4.3 Learning the cycle (auto mode)

From the sorted document dates of an account:

1. **Interval** — the median number of days between consecutive documents, using at
   most the last 12 intervals so recent behaviour counts most.
2. **Spread** — the largest difference between any actual interval and the median,
   rounded up, then clamped to between 2 and 7 days.
3. **Posting delay** — the median number of days between a document's date and the
   day the app first found it online (only for documents the app downloaded itself;
   1 day until known).
4. **Next expected date** = last document date + interval + posting delay.
5. **Window** = next expected date ± spread.

History is seeded when an account is added: the app reads the dates of PDFs already
in the account's folder from their file names, so an account with a year of bills
on disk has a good estimate from day one.

The UI shows the learned window for each account; when a fixed `dayOfMonth` window
is also configured, it shows both so disagreements are visible.

### 4.4 What happens when

| Phase | When | What the app does |
|---|---|---|
| Quiet | Before the pre-flight | Nothing (optionally a keep-alive sign-in every `keepAliveDays`). |
| **Pre-flight sign-in** | `preflightDays` (default 3) before the window opens | Signs in only. If it needs you, you find out days before the document arrives, not on the day. Done once per window. |
| **In window** | Window start → window end | Full check `checksPerDay` times (default 2) until a new document is found. |
| **Overdue** | Window end → + `overdueGraceDays` (default 7) | Sends one *overdue* notice, keeps checking once a day. |
| **Needs attention** | After the grace period | Raises an issue ("no new document for N days — check the site or the schedule") and drops to a weekly check. |
| Found | A new document arrives | The estimate moves to the next cycle; back to quiet. |

## 5. Documents and actions

### 5.1 Filing

For each document a site fetcher finds:

1. The target path is built from `folder` and `fileName`.
2. If a file with the same content is already there, it's skipped. If a *different*
   file has that name, the new one gets a ` (2)` suffix and an issue is raised.
3. The document is recorded in the app's history (date, statement number, amount,
   path, SHA-256, when it was first seen).

Site fetchers are given the statement numbers and dates already on record, so they
only download what's new.

### 5.2 Review (optional)

With `review: true`, new documents appear in the **Review** list in the UI with the
values read from them. Approve runs the actions; Reject leaves the file in place
and runs nothing.

### 5.3 Actions

Each action runs once per document. Its result is stored with the document so it is
never repeated, and failures are retried on the next run and reported. Actions are
remembered by identity, not position: an optional `id` setting (letters, digits, `-`, `_`),
or else the action's type (`webhook`, `webhook#2` for a second one). Give actions an `id`
when an account has two of the same type you may reorder. An action added to an account
later applies to documents found from then on; it isn't replayed over older ones.
Approving a document on the Review page runs its actions under the same lock as checks,
so an action never runs twice at once.

| Type | What it does |
|---|---|
| `webhook` | POSTs the document details (JSON) to a URL. Settings: `url`, optional `authorizationSecret`. |
| `run-command` | Runs a program. Settings: `command`, optional `args`, `workingDirectory`, `timeoutMinutes`. The first line it prints is shown as the result; a non-zero exit code is a failure, retried on the next run. |

`args` can use these tokens:

| Token | Value |
|---|---|
| `{path}`, `{fileName}` | The saved PDF's full path, and just its name |
| `{date}`, `{date:FORMAT}` | The document date as `yyyy-MM-dd`, or in any .NET date format |
| `{date-1M:FORMAT}`, `{date+7d:FORMAT}` | The date shifted by months (`M`) or days (`d`) — e.g. `{date-1M:MMMM yyyy}` for a bill issued the month after the usage it covers |
| `{year}`, `{month}` | From the document date |
| `{statement}`, `{amount}` | The statement or invoice number and the amount read from the PDF. If the document has none, the command isn't run and the action fails, so a missing amount can never be passed on as blank or zero. |
| `{vendorAccount}` | The account number read from the PDF (blank if none) |
| `{account}`, `{kind}` | The account id, and `bill` / `invoice` / `statement` |

The same details are in `SD_*` environment variables (`SD_PATH`, `SD_FILE_NAME`,
`SD_DATE`, `SD_STATEMENT`, `SD_AMOUNT`, `SD_VENDOR_ACCOUNT`, `SD_ACCOUNT_ID`, …).
A script that records documents somewhere should check for an existing record first and
treat "already there" as success, so a retry never creates a duplicate.

### 5.4 Missing documents (gaps)

The app compares an account's history with its usual cycle and lists the documents that should
be there but aren't. It looks between documents on record, and back to the month you say the
account's documents start (**Documents start** on the account page). Documents after the newest
one are the schedule's job (§4), not a gap.

- **Fill.** `fill <account> [--year <yyyy>]`, or **Fill all gaps** / **Fill this year** on the
  account page, downloads the missing documents the site still lists. On sites that list one
  year at a time it works year by year. Filled documents are marked *backfilled*. Actions don't
  run on them unless you choose **Run actions** on that document.
- **Marking a gap.** *I'll get it myself* keeps it shown but no longer counted. *There was no
  statement* hides it. A fill that looked and didn't find it marks it *not on the site*.
- **Quiet months.** Some accounts only get a statement in months with activity (recipe
  `quietMonths`, e.g. American Express and Synchrony). On those, a month without a statement
  isn't missing or late. **Check for missed statements** reads the site's list and downloads
  any you don't have. Each account can override the recipe (**Statements come**: every month /
  only in months with activity) in its editor.

## 6. Credentials

- Logins are stored in **Bitwarden Secrets Manager**. A `credential` reference looks
  like `bitwarden:<secret-id>`. The secret's value is either JSON
  `{"username": "...", "password": "..."}`, or the password with the username on the
  first line of the secret's note.
- The app authenticates to Bitwarden with a machine-account access token kept in the
  operating system's credential store (Windows Credential Manager / macOS Keychain),
  set once with `statement-downloader secrets set-token`.
- For development: `env:<VARIABLE>` reads the same JSON from an environment variable.
- The app never writes logins to disk, logs or notifications.

## 7. Sign-in handling

### 7.1 Remembered sign-ins

Each account has its own browser profile on the machine, so cookies — including a
site's "remember this device" — persist between runs exactly as in a normal browser.
The app reads the expiry of the site's sign-in cookies to know how long the sign-in
is remembered.

### 7.2 Sign-in states

| State | Meaning |
|---|---|
| Unknown | Never signed in on this machine. |
| Healthy | Last sign-in worked. |
| Expiring soon | The remembered sign-in lapses within `expiryWarningDays` (default 5). |
| Needs you | Verification code, CAPTCHA, or remembered sign-in expired. |
| Signing in | An assisted sign-in window is open. |
| Broken | Wrong password, site changed, or site down — signing in again won't fix it. |

### 7.3 Failure reasons

Each failed sign-in is classified: `verification-code`, `captcha`,
`session-expired`, `password-rejected`, `site-changed`, `site-unavailable`,
`credential-unavailable` (the login couldn't be read from the password manager),
`assist-abandoned`. The
reason decides the state, the notification wording, and the suggested fix. On every
failure the app saves a screenshot and the page HTML to the account's diagnostics
folder (never the password) so a changed site can be fixed quickly.

### 7.4 Assisted sign-in

1. You choose **Sign in now** (from a notification link or the UI).
2. The app opens a visible browser window with that account's profile and fills in
   the username and password.
3. You enter the code / solve the CAPTCHA / tick "remember me". The app waits (up to
   10 minutes) until it sees the signed-in page.
4. It records the sign-in and how long it's remembered, resolves the issue, and
   **immediately runs the check that was waiting**, catching up on anything missed.

An assisted sign-in must happen on the machine whose profile is used. While
travelling, either wait (documents keep), connect to that machine remotely, or sign
in on the other machine, which keeps its own profile.

### 7.5 Sign-in windows

Most sites sign in in the background. Some refuse automated browsers, and their recipes say so
([site-recipes.md](site-recipes.md)):

| Recipe setting | How the app signs in |
|---|---|
| (none) | In the background, in its own browser. |
| `attended` | Never in the background. When a check is due it asks you to choose **Sign in now**, then signs in and downloads in a visible window. |
| `yourBrowser` | Opens a regular Chrome window (Edge when Chrome isn't installed) with the account's own profile, without sync or extensions. You pass the site's human check, then the app connects to the window and does the rest. |
| `unattended` (with either of the above) | Once the site remembers the computer, scheduled checks open the window on their own, sign in, download and close it. If a code is asked for or the check fails, they stop and ask you. Nothing is retried until you choose **Sign in now**. |
| `emailCode` | For sites that email a one-time code. With a `mailbox` configured (§3.1), the app reads the newest matching email and enters the code; otherwise you enter it. |

Each account's card shows how it signs in (in the background, opens a window, or needs you).

### 7.6 Shared logins

Accounts on the same site with the same `credential` are one **login**. They share one browser
profile, one sign-in, one verification code and one "needs you" prompt, and are checked
together. Each downloaded document is filed under the account whose number it shows
(`accountOption` in the recipe, plus `formerAccounts`). A document for another account on the
same login is never filed under the wrong one.

### 7.7 History

Every sign-in attempt is recorded: account, time, machine, result, reason, whether a
person helped, and remembered-until. The UI shows each account's history and when it
is next likely to need you.

## 8. Notifications

### 8.1 Levels

| Level | Examples | Delivery |
|---|---|---|
| **Action needed** | Sign-in help needed; password rejected; site changed; document overdue past grace; file-name clash; action failed | Immediately, with a link. Reminder every `reminderHours` (default 24) while open. |
| **Heads-up** | Sign-in expiring soon; document overdue (within grace) | Immediately. |
| **Info** | New document filed (kind, account, date, amount); action completed ("recorded as expense 9974"); issue resolved | Immediately or in a daily digest (`digest: true`). |

Every message states **what happened**, **which account**, and **what to do**.
Example: *"DeKalb Water needs you to sign in — the site asked for a verification
code. Open Statement Downloader → Sign in now. The waiting bill will be fetched right
after."*

### 8.2 Channels

| Channel | Use |
|---|---|
| `ntfy` | Phone/desktop push via ntfy.sh or a self-hosted ntfy server. |
| `email` | SMTP. |
| `log` | Written to the app log only (always on). |

Each level is routed to one or more channels (e.g. action-needed → phone, info →
email digest). Quiet hours hold pushes until they end.

The `email` channel's settings are `smtpHost`, `smtpPort` (default 587), `from`, `to`
(optional, comma-separated), `username`, `passwordSecret` and `ssl` (default `true`). The
password is a secret reference, never the password itself: for example
`keychain:smtp-password` after `statement-downloader secrets set-token smtp-password`
(Windows Credential Manager / macOS Keychain), or `bitwarden:<secret-id>`. For Gmail use
`smtp.gmail.com`, port 587 and an app password.

### 8.3 Who gets emails: groups

Every notification belongs to an account (the daily summary belongs to a group), so it
can go to the people responsible for that account. Recipients are set per account
**group** (the account's `group`, §3.3), under `notifications.groups`:

```yaml
notifications:
  enabled: true                  # false = nothing is sent on any channel
  groups:
    "Maple Street Rentals":
      email: [rentals@example.com]
    Personal:
      email: [me@example.com, partner@example.com]
    "Old Business":
      enabled: false             # nothing is sent for this group's accounts
```

- An email for an account goes to its group's `email` addresses instead of the email
  channel's `to`. Group names compare ignoring case.
- Accounts with no group, and groups with no addresses, use the channel's `to`; if it has
  none, the email fails and the Activity list says why.
- This covers **every** notification: problems, sign-ins, reminders, new documents,
  documents waiting for review, action results and "resolved" notices. Which levels are
  emailed at all is still set by `routes`. To email everything, list the email channel for
  `actionNeeded`, `headsUp` and `info`.
- Other channels (e.g. `ntfy`) aren't affected by the addresses; they follow `routes`.
- With `digest: true`, the daily summary is one email per group, listing only that
  group's accounts.
- **Switches.** Notifications can be turned off at three levels: everything
  (`notifications.enabled: false`), a group (`enabled: false` under it), or one account
  (`notify: false`). Nothing is then sent on any channel. Issues still open and show
  under *Needs you*, and *Activity* lists each notification as "not sent" with the reason.
  The switches are checked when a notification is actually sent, so reminders and held
  notifications follow the current settings.
- **Send test** sends one test per channel, and one email per group with addresses, so
  each recipient can confirm it arrives.

All of this can be changed on the Settings page (§9).

### 8.4 Issues

Action-needed and heads-up notifications open an **issue** keyed to its cause (e.g.
the account's sign-in). While it is open the same cause doesn't produce new
notifications — only the scheduled reminder. When the cause clears, the issue is
resolved and an info notification says so. The UI lists open and recent issues.
Any issue can be dismissed (one at a time or all at once), and the notification history can be
cleared. A dismissed issue opens again only if its cause happens again. Held notifications whose
issue has resolved are dropped instead of sent.

## 9. User interface

A local web UI at `http://localhost:5187` (localhost only):

- **Accounts (dashboard)** — a search box (name, group, tag, site), then a summary (accounts that need you, documents waiting for review,
  new documents this week, with the accounts needing attention listed on top), then one row
  per account: its status in plain words, when it was last checked, the latest document
  (*Open* shows the PDF), and the one action it needs now — *Sign in*, *Review* or
  *Check now*. Everything else (*Sign in now*, open the latest document, show it in its
  folder, *Edit account*, details) is in the row's ⋯ menu. *Edit account* opens the account's
  Settings editor in a panel on the right, without leaving the page.
- **Review** — documents waiting for approval, each with *Open PDF*; when nothing is waiting,
  which accounts wait for review and why; and the latest decisions with what ran.
- **Settings** — the base folder, and each account's group, tags, folder and file name (with a
  live preview, token buttons that insert at the cursor, and Save / Cancel that stay on screen).
  **Notifications** turns all notifications on or off and, for each group, sets the email
  addresses its notifications go to and whether they're sent; it also says which levels are
  emailed and has *Send test*. Each account's editor has *Send notifications for this
  account* and *Statements come* (every month / only with activity / as the site says). **Add account** adds one from a form: the site (its options appear), a name, the login (a
  Bitwarden secret id, or a reference such as `keychain:name`), group, tags, folder and file
  name. The app checks that the login can be read, adds the account to `config.yaml`, and
  records the documents already in its folder; the first sign-in is then *Sign in now*.
- **Issues** — *Needs you* (each issue with a short reason, the button that fixes its cause
  — *Sign in*, *Check now*, *Open PDF* — and any automation log collapsed under *Technical
  details*), *Worth knowing* (heads-ups), and *Activity*: every notification, including ones
  held for quiet hours or the daily summary, with where it went (including the email
  addresses) or when it will be sent, or why it wasn't sent (notifications off).
- **Account** — status, when it was last checked, how it signs in; when its documents come
  and how SD checks for them, in words; documents by year (the newest open, each with *Open*
  and *Show in folder*), with missing documents shown in place and *Fill* / mark buttons (§5.4);
  *Documents start*; *Edit account*; recent sign-ins.

## 10. Command line

| Command | Purpose |
|---|---|
| `statement-downloader serve` | Run the background agent and the web UI (what the OS starts at sign-in). |
| `statement-downloader tick` | Run whatever is due now, once, then exit. |
| `statement-downloader check <account>` | Full check now, regardless of schedule. |
| `statement-downloader assist <account>` | Assisted sign-in, then a full check. |
| `statement-downloader status` | Print accounts, states, next windows. |
| `statement-downloader history import <account>` | Seed history from files already in the account's folder. |
| `statement-downloader secrets set-token` | Store the Bitwarden access token in the OS credential store. |
| `statement-downloader sites` | List supported sites (built-in and your own recipes) and where your recipes go. |
| `statement-downloader install` / `uninstall` | Register / remove the agent at sign-in (Task Scheduler / LaunchAgent). |
| `statement-downloader setup-browser` | Download the Chromium build Playwright uses. |
| `statement-downloader secrets test <reference>` | Check a secret reference resolves (prints no secret). |
| `statement-downloader pdf-text <file>` | Print a PDF's text as recipes see it (for writing `parse` patterns). |
| `statement-downloader paths` | Show the config and data locations. |
| `statement-downloader gaps <account>` | List the documents missing from an account's history (§5.4). |
| `statement-downloader fill <account> [--year <yyyy>]` | Download the missing documents the site still lists. |
| `statement-downloader check\|assist <account> --capture` | Also save each page visited, for mapping a new site. |
| `statement-downloader mail recent <sender>` | Show recent emails from a sender, for writing `emailCode` patterns. |
| `statement-downloader test-notify` | Send a test to every channel (and to each group's addresses). |
| `statement-downloader accounts list\|add\|set\|preview` | The Settings page's account edits, with JSON output and `--dry-run`. |
| `statement-downloader settings show\|set\|folders\|check\|init` | The rest of Settings (base folder, notifications, groups). `init` writes a starter config. |
| `statement-downloader receipts list\|export` | Orders on record from receipt accounts, or the same as CSV, one row per item ([receipts](receipts/functional-spec.md#14-phase-1-as-built)). |
| `statement-downloader agent-guide [--write]` | Print the guide for an AI agent setting the app up, or write it as `AGENTS.md` next to the config. |

All commands accept `--config <path>` and `--data <folder>` (use a separate data folder for testing).

## 11. Supported sites

Each is a recipe in [`sites/`](../sites/). The recipe's `notes` say what to put in `siteOptions`.

| Site id | Site | Kind | Signs in |
|---|---|---|---|
| `american-express` | American Express (personal cards) | statement | Your browser, unattended once remembered; quiet months |
| `bank-of-america` | Bank of America (bank, credit cards, mortgages) | statement | Your browser, unattended once remembered |
| `capital-one` | Capital One (credit cards) | statement | Your browser, unattended once remembered |
| `chase` | Chase (bank and credit cards) | statement | Visible window, unattended once remembered |
| `citi` | Citi (credit cards; picks the card when a login has several) | statement | Your browser, unattended once remembered |
| `synchrony` | Synchrony (store credit cards) | statement | Your browser, unattended once remembered; quiet months |
| `us-bank` | U.S. Bank (credit cards) | statement | Your browser, unattended once remembered |
| `dekalb-water` | DeKalb County, GA water & sewer | bill | Background |
| `georgia-power` | Georgia Power (GA electric) | bill | Your browser, unattended once remembered |
| `scana-energy` | SCANA Energy (GA natural gas) | bill | Background |
| `republic-services` | Republic Services (waste and recycling) | bill | Your browser, unattended once remembered |
| `westfield` | Westfield Insurance (policy bills) | bill | Background, emailed code |
| `amazon` | Amazon.com order receipts (code site, see [receipts](receipts/functional-spec.md)) | receipt | Background, after a first assisted sign-in |

Your own recipes go in a `sites` folder next to the config (`statement-downloader sites` shows
where). A recipe there replaces a built-in recipe with the same id.

## 12. Responsible use

Automating access may be restricted by some sites' terms of service. You are
responsible for checking that your use complies. The app never bypasses
verification or bot-protection measures; it asks a person.

## 13. Planned

- **Receipts**: per-order receipts (Amazon first). Phase 1, capturing orders with their items,
  invoices, charges and refunds, is built, with a **Receipts** tab and CSV export. Next, each item is classified as business or
  personal and by category. Suggestions come from your rules and an optional AI command. See
  [receipts/functional-spec.md](receipts/functional-spec.md).

## Accounts you bring documents for

Some sites object to any browser SD drives (for example, a bank that flags it as
automated). An account with `manual: true` (in the account editor: *I bring its
statements; SD doesn't sign in*) is never signed in to, checked or filled by SD:

- SD still learns its schedule from the documents on record. When one is due (its
  window is open, or it's late), one heads-up says so; bringing in the new document
  resolves it. A fixed monthly window treats a document dated after the
  previous window closed as current, even if it predates the opening day. An interval is measured from the
  newest document date, or is due immediately if there is no history. Missing
  documents are listed as usual, without Fill buttons.
- **Import a PDF** on the account's page (or `POST /api/accounts/{id}/import-pdf` with
  the PDF as the body) reads it with the account's recipe, refuses one that isn't that
  site's, or whose account number belongs to another account on the same login, then
  names, files and records it like a download. One newer than everything on record
  counts as new (notice, review, actions); an older one fills a gap quietly. The same
  statement twice is reported as already on record.
- The person downloads the PDFs themselves. Don't have an automated tool or a
  browser assistant use the site for them: a site that flags SD's browser can also
  flag that activity after a normal sign-in and lock the account.
