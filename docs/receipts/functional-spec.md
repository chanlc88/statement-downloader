# Receipts — Functional Specification

Status: Phase 1 (capture) built, not yet run against the live site; phases 2–3 proposed · Last updated: 2026-11-28 · See also [architecture.md](architecture.md),
the main [functional spec](../functional-spec.md)

## 1. Purpose

Statement Downloader (SD) already downloads statements, bills and invoices. This feature adds
**receipts**: one record per purchase, with the items bought, from stores where you shop online.
Amazon comes first. It is the store most likely to mix business and personal purchases on one
login.

A receipt is only useful for bookkeeping once you know what each item was for. So SD also gives
each item a **suggested classification**: business or personal, which business (entity), and an
expense category. You confirm or change the suggestion, and only confirmed business items are
passed on to your accounting.

### Goals

1. **Capture every order**: a PDF of each order's invoice, filed like other documents, plus the
   order's items, tax, shipping, payment card and refunds as data.
2. **Classify per item, not per order.** One order can be part business and part personal.
3. **Suggest, don't decide.** Your rules are applied first, then an optional AI suggestion. The
   person confirms anything a rule didn't settle.
4. **Learn from corrections.** Each change you make can become a rule, and recent decisions are
   given to the AI as examples.
5. **No AI dependency in SD.** The AI suggestion is a command you configure, the same way
   `run-command` actions work. SD holds no AI keys. The sample command uses the Claude Code CLI
   you are already signed in to.
6. **Hand off confirmed business items** through the existing actions (webhook, run-command), and
   export them to CSV.

### Non-goals

- Tax advice. Categories are labels you define. SD does not judge deductibility.
- Paying, returning or changing orders. SD only reads.
- Reading receipts from email. It may be added later as another source (§12).
- Running AI in the cloud on SD's behalf. The categorizer runs on your machine, under your login.

## 2. Concepts

| Term | Meaning |
|---|---|
| **Receipt account** | An account with `kind: receipt` (§3.1). It signs in like any other account, but finds orders instead of statements. |
| **Order** | One purchase: order number, date, total, payment card, invoice PDF, items, charges and refunds. |
| **Item** | One line of an order: title, seller, quantity, price, and its share of tax and shipping (§6.4). This is what gets classified. |
| **Classification** | Purpose (`business` / `personal`), entity (e.g. "My Rental LLC") and category (e.g. "Repairs"). Personal items need only the purpose. |
| **Entity** | A business you keep books for. Defaults to your account `group`s, so notifications and receipts use the same names. |
| **Category** | An expense category from the list you configure (§3.2). |
| **Rule** | "Items matching X are classified as Y", e.g. seller *HD Supply* → business / My Rental LLC / Repairs. |
| **Suggestion** | A classification proposed by a rule or the categorizer, with a confidence and a short reason. |
| **Categorizer** | The command SD runs to get AI suggestions (§7). |
| **Item state** | `new` → `suggested` → `confirmed` (or `ignored`). See §6.1. |

## 3. Configuration

### 3.1 Receipt accounts

A receipt account uses the same fields as any account ([main spec §3.3](../functional-spec.md#33-accounts)),
with these differences:

| Field | Receipts |
|---|---|
| `kind` | `receipt`. |
| `site` | A site that supports receipts, e.g. `amazon`. |
| `folder` | As before. Tokens: `{year}`, `{month}`, `{account}`. |
| `fileName` | Must contain `{date:…}`, and should contain `{order}` (the order number). Several orders can share a date, so the order number keeps file names unique. |
| `schedule` | Leave it as `auto` (or out): a receipt account is checked once a day, since orders have no cycle to learn. `{ every: … }` sets another interval. |
| `review` | Not used. Classification review (§6) replaces it. |
| `actions` | Run once per **confirmed order** (§8), not per downloaded PDF. Phase 3: until then, receipt accounts run no actions. |

```yaml
accounts:
  - id: amazon
    name: Amazon
    site: amazon
    kind: receipt
    credential: bitwarden:00000000-0000-0000-0000-000000000000
    folder: "Receipts/Amazon/{year}"
    fileName: "{date:yyyy-MM-dd}-Amazon-{order}.pdf"
    actions:
      - type: run-command
        command: pwsh
        args: ["-File", "C:/Scripts/record-receipt.ps1", "{receiptJson}"]
```

### 3.2 The `receipts` section

```yaml
receipts:
  entities: ["My Rental LLC", "Consulting"]   # default: the account groups that are used
  categories:                                  # your list; the AI chooses only from it
    - Repairs
    - Supplies
    - Cleaning and maintenance
    - Office
    - Tools and equipment
  categorize:                                  # optional; without it, rules and you decide
    command: pwsh
    args: ["-File", "C:/Scripts/categorize-claude.ps1"]
    timeoutMinutes: 5
    examples: 40              # recent confirmed items sent as examples
  autoConfirmRules: true      # items a rule matches are confirmed without review
  reviewBelow: 1.0            # AI suggestions are always reviewed (1.0); lower it to auto-confirm confident ones
```

Rules are saved in the data folder (`receipt-rules.json`) and edited on the Receipts page, not
in `config.yaml`, because they're mostly created by clicking "Make this a rule".

## 4. Capturing receipts

### 4.1 When

Each receipt account is checked once a day (or per its `schedule`), and on demand with
**Check now**. Sign-in, signing in ahead of time, assisted sign-in, remembered sign-ins and
sign-in issues work exactly as for statements ([main spec §7](../functional-spec.md#7-sign-in-handling)).

### 4.2 What's new

SD remembers every order number it has recorded. A check reads the order history from the
newest order back. It stops at the first page where every order is already on record and
nothing on it has changed.

An order is re-read when, since it was recorded:

- it was still **not yet charged**, e.g. not shipped. Its charges and invoice can change until
  everything has shipped.
- a **refund or return** appears on it.
- it is younger than 60 days. Late refunds are common.

A re-read updates the order's charges and refunds and replaces the PDF if the invoice changed.
The previous PDF is kept as `… (superseded 2026-11-28).pdf`. It never changes an item you
already confirmed. A change to a confirmed order marks the order "changed after confirmation"
and raises a heads-up.

### 4.3 What's recorded

| Order | Item |
|---|---|
| Order number, order date | Title, seller, quantity |
| Item subtotal, shipping, tax, total | Unit price, line total |
| Payment card (brand and last four digits) and each charge (date, amount) | Store's product id (e.g. ASIN), when shown |
| Refunds (date, amount, items) | Allocated tax and shipping (§6.4) |
| Status: open / charged / cancelled / refunded | Classification and its source |
| Invoice PDF path and SHA-256 | |

Cancelled orders with no charge are recorded but hidden by default and never sent to the
categorizer or to actions.

### 4.4 Filing

The invoice PDF is filed with the account's `folder` and `fileName`, with the same duplicate
checks as statements ([main spec §5.1](../functional-spec.md#51-filing)).

### 4.5 Backfill

`statement-downloader fill amazon --year 2026` (and **Fill this year** on the account page)
records every order the site still lists for that year. Backfilled orders are classified like
new ones. Actions run on them only when you ask, as with backfilled statements.

### 4.6 Amazon

- **Source.** Your Orders, then each order's printable invoice, which is saved as the PDF. All
  data is read from the order history and invoice pages. No Amazon reports or exports are used.
- **Charges.** Amazon charges each shipment separately. The recorded charges are the amounts you
  will see on your card statement, which makes later matching possible (§12).
- **Sign-in.** Amazon often asks for a one-time code or a CAPTCHA. As always, SD hands these to
  you (assisted sign-in) and never bypasses them. Expect assisted sign-ins more often than with
  banks.
- **One login, several stores.** Amazon Fresh, Whole Foods and digital orders appear in the
  same history. They are recorded like other orders, with their store as the seller where shown.
- **Responsible use.** Amazon's terms restrict automated access. As with every site, you are
  responsible for whether your use complies ([main spec §12](../functional-spec.md#12-responsible-use)).

## 5. Statements vs receipts

Receipts reuse SD's sign-in, secrets, folders, notifications and actions. They don't use cycle
learning, overdue notices or gap detection. A missing receipt can't be predicted, and the order
history is the complete list.

## 6. Classifying items

### 6.1 Item states

| State | Meaning | Shown under |
|---|---|---|
| `new` | Just recorded, not yet looked at. | Needs review |
| `suggested` | A rule or the categorizer proposed a classification. | Needs review |
| `confirmed` | You accepted it, or an auto-confirming rule matched (§3.2). | Business / Personal |
| `ignored` | Not an expense to track, e.g. a gift card bought and fully refunded. | Ignored |

An order is **confirmed** when all of its items are confirmed or ignored. Actions run then (§8).

### 6.2 Order of steps

For each new item:

1. **Rules.** The first matching rule sets the classification. With `autoConfirmRules`, the item
   is confirmed. Otherwise it is suggested.
2. **Categorizer.** Items no rule matched are sent to the categorizer, if one is configured, in a
   single batch per check (§7). Its suggestions are kept with their confidence and reason.
   Suggestions at or above `reviewBelow` are confirmed. With the default 1.0, none are.
3. **You.** Everything else waits under **Needs review** on the Receipts page.

If the categorizer isn't configured, fails or times out, the items stay `new`. They can still be
classified by hand, and the categorizer is tried again on the next check.

### 6.3 Rules

A rule matches on any of: seller (exact), title (contains, case-insensitive), product id, and
price range. It sets the purpose and, for business, the entity and category. Rules are tried
most specific first: product id, then seller and title together, then seller, then title.

When you change a suggestion, SD offers **Make this a rule** with a match prefilled from the
item, e.g. "seller is *X*" or "title contains *Y*", which you can edit.

### 6.4 Tax, shipping and refunds

Order-level tax and shipping are split across items in proportion to their line totals, rounded
to the cent. Any remaining cent goes to the largest item, so the items always add up to the
order total. A refund for an item reduces that item's amount. An unassigned refund is split the
same way as tax and shipping.

### 6.5 Changing a confirmed item

Confirmed items can be changed at any time. If the order's actions already ran, the change is
marked "changed after hand-off", and SD offers **Run actions again** for that order. Scripts must
treat a repeat as an update ([main spec §5.3](../functional-spec.md#53-actions)).

## 7. The categorizer command

### 7.1 Contract

SD runs the configured command once per batch of items. It writes a JSON request to the
command's **standard input** and reads a JSON response from its **standard output**. A non-zero
exit code, a timeout or a response that doesn't parse is a failure (§6.2).

Request:

```json
{
  "version": 1,
  "purposes": ["business", "personal"],
  "entities": ["My Rental LLC", "Consulting"],
  "categories": ["Repairs", "Supplies", "Cleaning and maintenance", "Office", "Tools and equipment"],
  "examples": [
    { "title": "Toilet flapper, universal", "seller": "Amazon.com", "price": 8.97,
      "purpose": "business", "entity": "My Rental LLC", "category": "Repairs" }
  ],
  "items": [
    { "id": "112-0000000-0000000#1", "title": "Cordless drill, 20V", "seller": "Amazon.com",
      "quantity": 1, "price": 89.00, "orderDate": "2026-11-20" }
  ]
}
```

Response:

```json
{
  "suggestions": [
    { "id": "112-0000000-0000000#1", "purpose": "business", "entity": "My Rental LLC",
      "category": "Tools and equipment", "confidence": 0.72,
      "reason": "Power tool; similar to past rental maintenance purchases" }
  ]
}
```

- Only item titles, sellers, quantities, prices and dates are sent. Addresses, names, card
  numbers and order totals are never in the request.
- A suggestion with an entity or category that isn't on the lists is ignored, and that item
  stays `new`.
- Items missing from the response stay `new`.
- At most 100 items are sent per call. Larger backlogs, such as a backfill, are sent in several
  calls.

### 7.2 Sample: Claude Code CLI

The repository ships `samples/categorize-claude.ps1` (and a `.sh` for macOS). It reads the
request, calls the Claude Code CLI in non-interactive mode with a fixed instruction prompt, and
prints the response:

```
claude -p --model haiku --output-format json   # with every tool turned off
```

- It uses the Claude login already on the machine, so there is no API key to store. Calls count
  against that login's usage. One call per daily check is typical.
- **Tools are turned off** for this call. Product titles come from the store, so they are
  untrusted text. With no tools, a title written to manipulate the model can at worst produce a
  wrong suggestion, which a person still reviews.
- SD's background agent runs as you, so it can use your Claude login. If the CLI is missing or
  signed out, the call fails, items stay `new`, and SD raises an issue: "Couldn't get category
  suggestions".

Any other command that follows the contract works: a script calling an AI API, a local model, or
a fixed lookup.

## 8. Actions on confirmed orders

When an order becomes confirmed (§6.1), the account's actions run once for that order, with the
same retry and once-only rules as document actions ([main spec §5.3](../functional-spec.md#53-actions)).
Actions run for every confirmed order, including all-personal ones. The action decides what to
do with each item.

New tokens and environment variables, in addition to the existing `{path}`, `{date…}`,
`{account}`:

| Token | Env var | Value |
|---|---|---|
| `{order}` | `SD_ORDER` | Order number |
| `{receiptJson}` | `SD_RECEIPT_JSON` | Path to a JSON file with the order, its items, their classifications and allocated amounts |
| `{businessAmount}` | `SD_BUSINESS_AMOUNT` | Total of the business items, after tax, shipping and refunds |
| `{amount}` | `SD_AMOUNT` | Order total |

A webhook action POSTs the same JSON.

## 9. User interface

A new **Receipts** tab, between Review and Issues, with a badge for items needing review.

- **Needs review** (default view): one row per order, newest first, with date, store, total and
  an *Open* link for the PDF. Under it, its items, each with a suggested classification chip
  (e.g. "Business · My Rental LLC · Repairs"), its source (rule / AI with confidence and reason)
  and these buttons:
  - *Accept*.
  - *Personal*.
  - *Change…*: entity and category pickers, plus *Make this a rule*.
  - *Ignore*.

  *Accept all on this order* and *Accept all suggestions* (with a confirmation that names the
  count) handle the usual case.
- **Business** / **Personal** / **Ignored**: confirmed items, filtered by entity, category and
  month, with totals per entity and category for the filtered range.
- **Export CSV** for the current filter: one row per item with order number, date, store, title,
  amount (after allocation), purpose, entity and category.
- **Rules**: the list of rules with what each matches and sets and how many items it has
  matched. You can edit, delete or reorder them.

The receipt account itself appears on the Accounts dashboard like other accounts, with sign-in
status, last check and "N orders to review". Its account page lists orders by month instead of
documents by year.

## 10. Command line

| Command | Purpose |
|---|---|
| `check amazon` / `assist amazon` | As for any account. |
| `fill amazon [--year <yyyy>]` | Backfill orders (§4.5). |
| `receipts list [--state new\|suggested\|confirmed] [--json]` | List items. |
| `receipts categorize [--dry-run]` | Run rules and the categorizer on unconfirmed items now. `--dry-run` prints suggestions without saving them. |
| `receipts export --from <date> --to <date> [--entity <name>]` | Write the CSV (§9). |
| `receipts rules list\|add\|remove` | Manage rules. |

## 11. Notifications

| Event | Level |
|---|---|
| New orders recorded, with N items needing review | info, daily-summary friendly |
| Items waiting for review for more than 7 days | heads-up, reminded weekly |
| Categorizer failed | heads-up, one open issue until it next succeeds |
| A confirmed order changed (refund, new charge) | heads-up |
| Sign-in problems | as for any account |

Receipt notifications go to the receipt account's group.

## 12. Phases

| Phase | Scope |
|---|---|
| **1. Capture** (built) | Amazon receipt account, order and item records, invoice PDFs, re-reads and refunds, backfill, Receipts tab with read-only lists, CSV export of everything. See §14. |
| **2. Classify** (built) | Item states, rules, the categorizer contract and Claude sample, review actions, Make this a rule, notifications. See §15. |
| **3. Hand-off** | Actions on confirmed orders, the new tokens, changed-after-hand-off handling. |
| Later | Matching orders to card-statement transactions SD already downloads. More stores. Receipts read from order-confirmation emails. |

## 13. Decisions

1. **Category list.** No defaults: you list your own categories (for example the ones your
   accounting system uses), and with none listed nothing is suggested.
2. **Entities.** They default to the account groups, and `receipts.entities` replaces them,
   since a group such as "Personal" isn't a business. `defaultEntity` names the business most
   items belong to.
3. **Personal items** have only the purpose.
4. **Auto-confirm.** Items a rule matches are confirmed without review (`autoConfirmRules: true`).

## 14. Phase 1 as built

- **Account.** `site: amazon`, `kind: receipt`. Amazon appears under **Add account** on the Settings
  page and in `accounts add`, like recipe sites.
- **Check.** Once a day, Your Orders filtered to the last three months
  (`/your-orders/orders?timeFilter=months-3`), page by page, until a page has nothing new or
  changed and every order on it is older than 60 days. A backfill (`fill amazon --year 2025`, or
  **Read orders** on the account page, or **Read all 2025 orders** on the Receipts tab) reads every
  page of `timeFilter=year-2025`.
- **Invoices.** Each new or changed order's printable invoice
  (`/gp/css/summary/print.html?orderID=…`) is read for items, totals, card, charges and refunds,
  and saved as a PDF. At most 200 invoices per run, 2 seconds apart. A long backfill carries on
  at the next check. An invoice that can't be read is saved to diagnostics and tried next time.
- **Cancelled orders** with no charge are recorded from the list, with no invoice.
- **Notifications.** One info notification per check that found new orders ("3 new orders from
  Amazon"), none for a backfill.
- **Receipts tab.** Orders by year and month, an account filter when there's more than one, a
  search over items, sellers and order numbers, totals, **Export CSV**, and **Check now** /
  **Read all <year> orders**. Each order shows its items with their allocated amounts, its status
  (not charged yet, cancelled, refunded), card, charges and **Open** for the PDF.
- **Commands.** `receipts list [--account] [--year] [--month] [--json]` and
  `receipts export [...] [--out file.csv]`.
- **Not yet verified live.** The parsers follow Amazon's pages as they're known to look, but have
  only been tested on made-up samples. The first real run should be
  `assist amazon --capture`, which saves each page visited to diagnostics for checking.

## 15. Phase 2 as built

- **When.** After each receipt account's full check records its orders, its items still `new`
  go through rules and then the categorizer. `receipts categorize` does the same on demand.
- **What the categorizer is told**, beyond §7.1: `defaultEntity`, and for each item its `store`
  (the account's name) and `storeEntity` (the account's group, when that's one of the listed
  entities: a store used for one business). The Claude sample treats such items as that
  business's unless they're clearly personal.
- **Examples** are the newest items a person or a rule confirmed. Suggestions the categorizer
  confirmed on its own (`reviewBelow` below 1.0) aren't sent back to it.
- **Items** carry `classification`, `suggestion` and `confirmedBy` (`person`, `rule` or
  `categorizer`). Rules are in `receipt-rules.json` with how many items each has matched.
- **Notifications.** The new-orders message says how many items wait for review. A failing
  categorizer raises one heads-up per account (`categorizer:<account>`), resolved when it next
  answers.
- **Command line.** `receipts categorize [--dry-run]`, `receipts review [--state …]`,
  `receipts accept <item>… | --all`, `receipts set <item> --personal | --entity … --category …
  [--rule seller|title[=text]|product]` (Make this a rule), `receipts ignore`, `receipts reset`,
  `receipts rules list|add|remove`. Items are named `<account>:<order>#<line>`.
- **CSV** gains Review, Purpose, Entity and Category columns (the confirmed classification, or the
  suggestion waiting for review).
- **Sample.** `samples/categorize-claude.ps1` runs `claude -p` with all tools off and a JSON
  schema for the answer; `-Guidance <file>` adds your own notes and `-Model` picks the model.
- **Receipts page.** A **Show** picker: *To review* (the default while anything waits, across all
  years), *Business* (with business and category filters and totals per business and category),
  *Personal*, *Ignored* and *All items*. Each item shows its suggestion (rule, or AI with its
  confidence and reason; under 70% has a dashed outline) with **Accept**, **Personal**,
  **Change…** (purpose, business, category, and *Just this item* or a rule: every item sold by
  this seller, whose title contains some text, or this product) and **Ignore**; confirmed and
  ignored items have **Change…** and **Undo**. **Accept all N** on an order, **Accept all
  suggestions shown** (after search, with a confirmation naming the count), **Get suggestions**
  for new items, and the rules list with **Remove**.
- **A new rule** (page or command line) also classifies the items still waiting for review that
  it matches. Confirmed and ignored items keep their classification.
- **Not yet.** The weekly "waiting for review" reminder and the "changed after confirmation" mark.
