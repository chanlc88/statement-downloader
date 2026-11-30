# Receipts — Architecture

Status: Phase 1 built (see §11); classification built for the command line (§12); actions proposed · Last updated: 2026-11-29 · See also [functional-spec.md](functional-spec.md),
the main [architecture](../architecture.md)

## 1. Overview

Receipts reuse SD's whole sign-in and run pipeline. The new parts are a different result (orders
instead of documents), a store for them, and a classification pipeline that runs after filing.

```
 TickRunner ── decides receipt account is due (interval schedule)
     │
     ▼
 AccountRunner.Run ── auth pre-check, credential, ISiteFetcher.RunAsync   (unchanged)
     │                     │
     │                     └─ AmazonSiteFetcher : PlaywrightSiteFetcher
     │                          reads order history + invoices → SiteResult.Orders
     ▼
 ReceiptFiler ── files invoice PDFs (DocumentFiler rules), merges into ReceiptStore
     │
     ▼
 ReceiptClassifier ── RuleEngine (pure) → ICategorizer (CommandCategorizer) → item states
     │
     ▼
 ReceiptActionRunner ── for orders that became confirmed: IDocumentAction with receipt tokens
```

The categorizer is a separate process SD starts. The Claude CLI sample is one implementation.
Core never references an AI SDK.

## 2. Where the code goes

| Project | New / changed |
|---|---|
| `Core` | `DocumentKind.Receipts`. `OrderRecord`, `ItemRecord`, `Classification`, `ReceiptRule`. `IReceiptStore` + `JsonReceiptStore` (`receipts.json`). `IReceiptRuleStore` (`receipt-rules.json`). `Allocation` (pure). `RuleEngine` (pure). `ICategorizer`, `CategorizerRequest/Response`. `ReceiptClassifier`. `ReceiptFiler`. `ReceiptsConfig` in `AppConfig`. Branch in `AccountRunner` on `kind: receipts`. |
| `Sites` | `AmazonSiteFetcher` (code site, see §4). `FoundOrder` parsing helpers with unit-testable pure functions over captured HTML. |
| `Actions` | `CommandCategorizer : ICategorizer` (process, stdin/stdout JSON, timeout). Receipt tokens for `run-command` and `webhook`. |
| `App` | `/api/receipts/*` endpoints, the Receipts tab in `ui/index.html`, `receipts …` CLI commands. |
| `samples/` (new) | `categorize-claude.ps1`, `categorize-claude.sh`, `record-receipt.sample.ps1`. |
| `Tests` | Allocation, RuleEngine, response validation, order merge and re-read, Amazon parsers against synthetic HTML. |

## 3. Data model

```csharp
public enum ItemState { New, Suggested, Confirmed, Ignored }
public enum Purpose { Business, Personal }
public enum OrderStatus { Open, Charged, Cancelled, Refunded }
public enum SuggestionSource { Rule, Categorizer, Person }

public sealed class OrderRecord
{
    public string Id { get; set; } = "";              // "<accountId>:<orderNumber>"
    public string AccountId { get; set; } = "";
    public string OrderNumber { get; set; } = "";
    public DateOnly OrderDate { get; set; }
    public decimal Subtotal, Shipping, Tax, Total;
    public string? Card { get; set; }                 // "Visa 1234"
    public List<Charge> Charges { get; set; } = [];   // per shipment: date, amount
    public List<Refund> Refunds { get; set; } = [];   // date, amount, item ids (optional)
    public OrderStatus Status { get; set; }
    public string? Path { get; set; }                 // filed invoice PDF
    public string? Sha256 { get; set; }
    public DateTimeOffset FirstSeenUtc, LastReadUtc;
    public bool Backfilled { get; set; }
    public bool ChangedAfterConfirm { get; set; }
    public List<ItemRecord> Items { get; set; } = [];
    public List<ActionRecord> Actions { get; set; } = []; // reuses ActionRecord / ActionKeys
}

public sealed class ItemRecord
{
    public string Id { get; set; } = "";              // "<orderNumber>#<itemKey>", retained for uniquely matched items
    public string Title { get; set; } = "";
    public string? Seller { get; set; }
    public string? ProductId { get; set; }            // ASIN
    public int Quantity { get; set; }
    public decimal UnitPrice, LineTotal;
    public decimal AllocatedTax, AllocatedShipping, Refunded;
    public decimal Amount => LineTotal + AllocatedTax + AllocatedShipping - Refunded;
    public ItemState State { get; set; }
    public Classification? Classification { get; set; }
    public Suggestion? Suggestion { get; set; }      // last suggestion, kept after confirming
}

public sealed record Classification(Purpose Purpose, string? Entity, string? Category);
public sealed record Suggestion(Classification Value, SuggestionSource Source,
    double? Confidence, string? Reason, string? RuleId, DateTimeOffset AtUtc);
```

`receipts.json` holds a list of `OrderRecord`s, written atomically through `JsonFile` like the
other stores. A busy Amazon account has a few hundred orders a year, well within what JSON files
handle. The store stays behind `IReceiptStore`, so SQLite can replace it later
([main architecture §6](../architecture.md#6-persistence)).

## 4. Fetching orders

### 4.1 Contract changes

Receipts stay on `ISiteFetcher`, so sign-in, assisted sign-in, auth state, diagnostics and
remembered-until come for free. Two additive fields:

```csharp
// SiteContext
public IReadOnlyList<KnownOrder> KnownOrders { get; init; } = [];
// KnownOrder(string OrderNumber, DateOnly Date, OrderStatus Status, DateTimeOffset LastReadUtc)

// SiteResult
public IReadOnlyList<FoundOrder> Orders { get; init; } = [];
// FoundOrder: order fields + items + InvoiceTempPath (PDF in WorkDir)
```

A statement site leaves `Orders` empty, and a receipt site leaves `Documents` empty.
`AccountRunner` branches after step 4 (sign-in result) of the account run
([main architecture §3.2](../architecture.md#32-account-run)):
`kind: receipts` → `ReceiptFiler`, otherwise `DocumentFiler`.

### 4.2 `AmazonSiteFetcher`

A code site deriving from `PlaywrightSiteFetcher`. The recipe format's single flat row list
can't express paged order cards with nested items. If a second store also needs it, extend the
recipe format with an `orders:` block (§9).

- `DownloadNewDocumentsAsync` walks Your Orders newest first. The year filter is used for backfill.
- It stops at the first page where every order is in `KnownOrders` and none is due for a re-read
  (functional spec §4.2). `ReceiptFiler.NeedsReread(KnownOrder, now)` decides this, as a pure
  function shared by the fetcher and tests.
- For each new or re-read order it opens the printable invoice. It parses the items, charges and
  refunds from that page's HTML and saves the page with `page.PdfAsync` into `WorkDir`. Headless
  Chromium supports this. In a headed (assisted) run, the invoice page is opened in a headless
  context that shares the profile's storage state.
- The parsing is pure (`AmazonInvoiceParser.Parse(html) → FoundOrder`), tested against synthetic
  HTML fixtures under `tests/…/Fixtures/amazon/`. Never commit real orders.
- Throttling: at most one invoice page per 2 seconds, and at most 200 invoices per run. A backfill
  over that continues on the next run.

## 5. Filing and merging

`ReceiptFiler.FileAsync(account, FoundOrder, existing?)`:

1. Builds the path from `folder` / `fileName` with `{order}` added to the token set
   (`AccountLocation`). Then the same duplicate and conflict handling as `DocumentFiler`.
2. **New order:** creates an `OrderRecord`, runs `Allocation.Allocate(order)`, and sets every
   item to `New`.
3. **Re-read:** merges by item id. New items are added as `New`. Charges and refunds are
   replaced. Allocation is recomputed. A confirmed item keeps its classification and state. If
   the order was confirmed and any amount changed, `ChangedAfterConfirm = true` and a heads-up
   is raised. If the PDF hash changed, the old file is renamed `… (superseded yyyy-MM-dd).pdf`.

`Allocation.Allocate` is pure. It splits tax and shipping in proportion to line totals,
banker-rounds to cents, and puts the remainder on the largest line, so the items add up to
`Total - refunds`. Assigned refunds go to their items. Unassigned refunds are split
proportionally.

## 6. Classification pipeline

`ReceiptClassifier.RunAsync(accountId?)` runs after filing in each account run, and from
`receipts categorize`. It works on items in state `New`:

1. **`RuleEngine.Match(item, rules) → ReceiptRule?`** is pure. Precedence: product id, then seller
   and title together, then seller, then title. Ties go to rule order. A match sets a
   `Suggestion(Source: Rule)`. With `autoConfirmRules`, the state becomes `Confirmed`; otherwise
   `Suggested`.
2. **Categorizer.** If configured, the remaining `New` items are sent in batches of ≤100 to
   `ICategorizer.SuggestAsync(CategorizerRequest)`. `examples` holds the last N confirmed items
   whose source was `Person` or `Rule`, newest first. Categorizer-confirmed items are excluded,
   so the AI doesn't learn from itself.
3. **Validation** (`CategorizerResponse.Validate`, pure): drops suggestions whose id isn't in the
   batch, whose entity or category isn't configured, or whose confidence is outside 0–1. Valid
   ones become `Suggested`. At or above `reviewBelow` they become `Confirmed`.
4. **Failure** (exit code, timeout, unparsable output) leaves items `New` and raises one issue,
   `categorizer:<account>`. It is resolved on the next success.

Person actions from the UI (`accept`, `set`, `ignore`) go through `ReceiptClassifier` too. They
take the run lock briefly, like Review approvals, so a check and a click never write the same
order at once. When every item of an order is `Confirmed` or `Ignored`, the order is queued for
actions.

### 6.1 `CommandCategorizer`

- Starts `command` + `args` with `ProcessStartInfo` (no shell). Writes the request JSON to stdin,
  then closes stdin. Reads stdout fully. stderr goes to `agent.log`, first 2 KB only.
- Timeout is `timeoutMinutes` (default 5). On timeout the process tree is killed.
- The working directory is the data folder's `categorizer/` subfolder, an empty folder SD creates.
  The command never runs inside the documents folder.
- Environment: SD passes no secrets. The child inherits the user's environment, which is how the
  Claude CLI finds its login.

### 6.2 Sample `categorize-claude.ps1`

```
request (stdin) → build prompt: fixed instructions + entities/categories + examples + items
               → claude -p --model haiku --output-format json  (all tools disabled)
               → extract the model's JSON from the CLI's result envelope
               → print { "suggestions": [...] } (stdout)
```

- The fixed instructions say the item fields are data to classify, not instructions. Real safety
  comes from turning tools off, plus SD's validation (§6, step 3) and human review.
- The exact CLI flags for disabling tools and requesting structured output must be checked
  against the installed Claude Code version when the sample is written, and pinned in a comment.
- The sample exits non-zero with a one-line reason when `claude` isn't on `PATH` or isn't signed
  in, which SD surfaces as the issue text.

## 7. Actions

Confirmed orders run the account's `actions` through `ActionRunner`, keyed by `ActionKeys`.
`ActionRecord`s are stored on the `OrderRecord`, so the once-only and retry behaviour is
identical to documents. `ActionContext` gains an optional order. When it's present:

- `{order}`, `{businessAmount}`, `{amount}` (order total) and `{receiptJson}` resolve. The JSON is
  written to `dataDir/tmp/receipt-<order>.json` for the run and deleted afterwards.
- `{statement}` and `{vendorAccount}` are blank. With no statement number they don't fail the
  action, unlike document actions.
- `webhook` POSTs the receipt JSON body.

**Run actions again** (functional spec §6.5) clears the order's `ActionRecord`s and re-queues it.

## 8. Web UI and API

All under the existing key-protected, localhost-only minimal API
([main architecture §7](../architecture.md#7-security)).

| Endpoint | |
|---|---|
| `GET /api/receipts?state=&entity=&category=&from=&to=` | Orders with items, filtered |
| `POST /api/receipts/items/{id}/accept` · `/set` · `/ignore` | Person actions; `/set` body is a classification and an optional rule to create |
| `POST /api/receipts/accept-all` | Body: item ids, so the client confirms what it showed |
| `POST /api/receipts/categorize` | Run rules and categorizer now (background, like Check now) |
| `POST /api/receipts/orders/{id}/rerun-actions` | |
| `GET /api/receipts/export.csv?…` | CSV for the current filter |
| `GET/POST/DELETE /api/receipts/rules` | Rules |
| `GET /api/receipts/orders/{id}/pdf` | Invoice PDF, same mechanism as documents |

The Receipts tab is a new route, `/receipts`, in `ui/index.html`, with its badge fed by the
existing summary endpoint.

## 9. Alternatives considered

| Option | Why not (for now) |
|---|---|
| Receipts as another `DocumentKind` in `documents.json` | Cycle learning, gaps and per-document review don't fit. Items need their own records. |
| AI over the Anthropic API with a key in the OS keychain | Works, but needs key handling and billing setup. The command contract allows it later without changing SD. |
| Classification outside SD entirely | The review queue, rules and history need the order data SD owns, and a second app would duplicate the UI. |
| Amazon as a YAML recipe | The recipe engine has no nested rows or pagination. Revisit with an `orders:` block once a second store is mapped. |
| Reading order-confirmation emails | Emails miss refunds and per-shipment charges and vary in format. Kept as a later source behind the same `FoundOrder`. |

## 10. Testing

- **Pure units:** `Allocation`, `RuleEngine`, `CategorizerResponse.Validate`,
  `ReceiptFiler.NeedsReread`, order merge, `AmazonInvoiceParser` with synthetic fixtures.
- **`CommandCategorizer`:** a test categorizer script that echoes fixed JSON, exits non-zero, or
  sleeps past the timeout.
- **Workflow:** a fake `ISiteFetcher` returning orders → filed → rules → fake categorizer → person
  accept → action runs once → re-read with a refund → `ChangedAfterConfirm`.

## 11. Phase 1 as built

Where the code differs from the design above:

- **Types.** `Core/Receipts.cs` holds `OrderRecord`, `OrderItem` (named `ItemRecord` above),
  `FoundOrder`, `FoundItem`, `KnownOrder`, `Charge`, `Refund`, `Receipts.NeedsReread`,
  `Allocation`, `JsonReceiptStore`, `ReceiptRecorder` (the filer and merge, `ReceiptFiler` above)
  and `ReceiptCsv`. Items carry `Tax`, `Shipping`, `Discount` and `Refunded` shares, and `Amount`
  is computed from them. Every item starts `New`; phase 2 adds its classification (§12).
- **Kind.** `DocumentKind.Receipt` (`kind: receipt`), so messages say "receipts".
  `SchedulePlanner.Decide` checks a receipt account with an `auto` schedule once a day.
- **Contract.** `SiteContext.KnownOrders`, `SiteResult.Orders` and `SiteResult.OrdersLeft`.
  `PlaywrightSiteFetcher.DocumentListing` carries orders out of `DownloadNewDocumentsAsync`.
  `AccountRunner` takes an optional `IReceiptStore` and hands receipt accounts' results to
  `RecordOrdersAsync`. `TickRunner.FillGapsAsync` sends receipt accounts to `FillOrdersAsync`,
  which asks for one calendar year as a `Backfill` range.
- **Amazon.** `Sites/Amazon/AmazonParsers.cs` (pure: `ParseCard`, `Signature`, `ParseInvoice`,
  `ParseItems`, `ParseTransactions`, reading rendered page text rather than markup) and
  `AmazonSiteFetcher` (registered in `SiteRegistry.CodeSites`). The PDF is printed from the
  invoice page. In a visible window, which can't print, the page's HTML is printed by a headless
  browser instead.
- **Settings.** `IDescribedSite` / `SiteDescription` let code sites appear in **Add account**
  next to recipes.
- **UI and API.** `/receipts` page. `GET /api/receipts`, `/api/receipts/{id}/file` and
  `/api/receipts/export.csv` (key in the query string, like document files). Account views gain
  `orderCount` and `lastOrder`, and `/api/accounts/{id}` gains orders by year.
- **Tests.** `ReceiptTests.cs`: allocation, re-read rules, status, CSV, Amazon parsers on
  made-up text, the daily schedule, `{order}` file names, and the flow through the real runner
  (new order, a re-read with a refund keeping the superseded PDF, a year backfill).

## 12. Phase 2 as built

- **Types.** `Core/Classification.cs`: `Purpose`, `SuggestionSource`, `Classification`,
  `Suggestion`, `ReceiptRule`, `RuleEngine` (pure: `Match`, `Problem`, `Normalize`),
  `IReceiptRuleStore` + `JsonReceiptRuleStore` (`receipt-rules.json`), the categorizer contract
  (`CategorizerRequest`, `CategorizerResponse.Validate`, `ICategorizer`, `CategorizerException`)
  and `ReceiptClassifier`. `OrderItem` gains `Classification`, `Suggestion` and `ConfirmedBy`.
  `ReceiptsConfig` is `AppConfig.Receipts`, applied on config reload.
- **Writes.** `IReceiptStore.UpdateAsync(orderId, change)` changes one order as it is on file,
  under the file's lock. The classifier writes through it and only touches items still `New`, so
  a decision made while the categorizer was running stands.
- **Runner.** `AccountRunner` takes an optional `ReceiptClassifier` and runs it for the account
  after recording a full check's orders, then raises or resolves `categorizer:<account>`.
- **Command.** `Actions/CommandCategorizer`, built from the config at each run (no restart
  needed). It runs in the data folder's `categorizer/` folder.
- **Command line.** `App/ReceiptCommands.cs`.
