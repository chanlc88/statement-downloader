using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.Playwright;
using StatementDownloader.Core;

namespace StatementDownloader.Sites.Amazon;

/// <summary>
/// Amazon.com receipts: reads Your Orders newest first, and for each new or changed order opens its
/// printable invoice, reads the items, totals, card charges and refunds, and saves the invoice as a
/// PDF. Written in code rather than a recipe because the order list is paged cards with items inside.
/// See docs/receipts/functional-spec.md §4.6.
/// </summary>
public sealed class AmazonSiteFetcher : PlaywrightSiteFetcher, IDescribedSite
{
    private const string Origin = "https://www.amazon.com";
    public override string SiteId => "amazon";
    public override string DisplayName => "Amazon (order receipts)";
    protected override string StartUrl => $"{Origin}/your-orders/orders";
    public SiteDescription Description => new(SiteId, DisplayName, "receipt", Origin,
        "Reads Your Orders and saves each order's printable invoice as a PDF, with its items, charges and refunds. " +
        "Use a file name with {order} in it, e.g. {date:yyyy-MM-dd}-Amazon-{order}.pdf, since several orders can share a date. " +
        "Amazon often asks for a code at sign-in: choose Sign in now the first time and tick Keep me signed in.",
        new Dictionary<string, string>(), "background");
    protected override IReadOnlyList<string> CookieUrls => [Origin];
    /// <summary>Amazon's long-lived sign-in cookies ("Keep me signed in").</summary>
    protected override IReadOnlyCollection<string>? SignInCookieNames => ["x-main", "at-main", "sess-at-main"];
    /// <summary>
    /// Amazon met an unattended password with "Password reset required" in testing, so scheduled
    /// checks only use the remembered sign-in; when Amazon wants the password again, you're asked.
    /// </summary>
    protected override bool TypesPasswordUnattended => false;

    /// <summary>At most this many invoices per run; a long backfill carries on next time.</summary>
    public int MaxInvoicesPerRun { get; init; } = 200;
    /// <summary>Pause between invoice pages, to read at a person's pace.</summary>
    public TimeSpan InvoicePause { get; init; } = TimeSpan.FromSeconds(2);
    private const int PageSize = 10;
    private const int MaxPages = 60;

    // Visible fields only: Amazon's pages keep hidden copies of the email (already filled in) next
    // to the one you type in, and a "remember me" page shows only the password.
    private const string EmailField = ":is(#ap_email, #ap_email_login, input[name=email], input[type=email], input[autocomplete=username]):not([type=hidden]):visible";
    private const string PasswordField = ":is(#ap_password, input[type=password]):visible";
    private const string ContinueButton = ":is(input#continue, #continue-announce, button:has-text('Continue'), input[type=submit][aria-labelledby*=continue]):visible";
    private const string SignInButton = ":is(#signInSubmit, input#signInSubmit, button:has-text('Sign in'), input[type=submit][aria-labelledby*=signInSubmit]):visible";
    private const string OrderCards = ".order-card, .js-order-card, #ordersContainer > .order, .a-box-group.order";

    protected override async Task<bool> IsSignedInAsync(IPage page, CancellationToken ct)
    {
        var url = page.Url;
        if (url.Contains("/ap/", StringComparison.OrdinalIgnoreCase) || url.Contains("/ax/", StringComparison.OrdinalIgnoreCase)) return false;
        if (!url.Contains("/your-orders", StringComparison.OrdinalIgnoreCase) && !url.Contains("/order-history", StringComparison.OrdinalIgnoreCase)) return false;
        return !await HasSignInFormAsync(page, ct);
    }

    protected override async Task WaitForPageReadyAsync(IPage page, CancellationToken ct)
    {
        try
        {
            await page.Locator($"{OrderCards}, {EmailField}, {PasswordField}, .your-orders-content-container, #yourOrders")
                .First.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible, Timeout = 20_000 });
        }
        catch (TimeoutException) { /* bot check or an empty history: the sign-in step works out which */ }
    }

    /// <summary>The "Switch accounts" page Amazon shows when it remembers who you are: one tile per account.</summary>
    private const string AccountTiles = "a[data-name=switch_account_request]:visible";

    protected override async Task<bool> HasSignInFormAsync(IPage page, CancellationToken ct) =>
        await page.Locator(EmailField).First.IsVisibleAsync() || await page.Locator(PasswordField).First.IsVisibleAsync()
        || await page.Locator(AccountTiles).First.IsVisibleAsync();

    /// <summary>
    /// Amazon asks for the email, then the password on a second page; "Keep me signed in" is ticked.
    /// When it remembers the account it starts with "Switch accounts": the login's own tile is chosen.
    /// </summary>
    protected override async Task SubmitSignInAsync(IPage page, SiteCredential credential, CancellationToken ct, bool submit = true)
    {
        var tiles = page.Locator(AccountTiles);
        if (await tiles.First.IsVisibleAsync())
        {
            var mine = tiles.Filter(new LocatorFilterOptions { HasTextString = credential.Username });
            var tile = await mine.CountAsync() > 0 ? mine.First : await tiles.CountAsync() == 1 ? tiles.First : null;
            if (tile is null) return;   // several accounts, none of them this login: the person chooses
            await tile.ClickAsync();
            try { await page.Locator($"{PasswordField}, {EmailField}").First.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible, Timeout = 20_000 }); }
            catch (TimeoutException) { return; }
        }
        var email = page.Locator(EmailField).First;
        var emailShown = await email.IsVisibleAsync();
        if (emailShown) await email.FillAsync(credential.Username);
        var password = page.Locator(PasswordField).First;
        if (!submit)
        {
            if (await password.IsVisibleAsync()) { await password.FillAsync(credential.Password); await KeepSignedInAsync(page); }
            return;
        }
        // The email page: continue to the password page (only after filling the email).
        if (!await password.IsVisibleAsync() && emailShown && await page.Locator(ContinueButton).First.IsVisibleAsync())
        {
            await page.Locator(ContinueButton).First.ClickAsync();
            try { await password.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible, Timeout = 20_000 }); }
            catch (TimeoutException) { return; }   // a code or a check came instead: the sign-in step classifies it
        }
        if (!await password.IsVisibleAsync()) return;   // neither page: the sign-in step works out what it is
        await password.FillAsync(credential.Password);
        await KeepSignedInAsync(page);
        await page.Locator(SignInButton).First.ClickAsync();
    }

    private static async Task KeepSignedInAsync(IPage page)
    {
        var box = page.Locator("input[name=rememberMe]").First;
        try { if (await box.IsVisibleAsync() && !await box.IsCheckedAsync()) await box.CheckAsync(new LocatorCheckOptions { Timeout = 3000 }); }
        catch (PlaywrightException) { /* optional */ }
    }

    protected override async Task<DocumentListing> DownloadNewDocumentsAsync(IPage page, IBrowserContext browser, SiteContext ctx, CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        var now = DateTimeOffset.UtcNow;
        var known = ctx.KnownOrders.ToDictionary(k => k.OrderNumber, StringComparer.Ordinal);
        // A regular check looks at the last three months; a backfill at each year it was asked for.
        var filters = ctx.Backfill is { Count: > 0 } ranges
            ? ranges.SelectMany(r => Enumerable.Range(r.From.Year, r.To.Year - r.From.Year + 1)).Distinct().OrderDescending().Select(y => $"year-{y}").ToList()
            : ["months-3"];

        var wanted = new List<ListedOrder>();
        foreach (var filter in filters)
            wanted.AddRange(await ListAsync(page, ctx, filter, known, today, now, backfill: ctx.Backfill is not null, ct));

        await using var renderer = new PdfRenderer();
        var orders = new List<FoundOrder>();
        var left = 0;
        IPage? invoicePage = null;
        try
        {
            foreach (var listed in wanted.DistinctBy(o => o.OrderNumber))
            {
                ct.ThrowIfCancellationRequested();
                if (orders.Count >= MaxInvoicesPerRun) { left++; continue; }
                if (listed.Cancelled && listed.Total is null or 0)
                {
                    // Cancelled before it was charged: nothing to read, but it's recorded as cancelled.
                    orders.Add(new FoundOrder { OrderNumber = listed.OrderNumber, OrderDate = listed.OrderDate, Cancelled = true, ListSignature = listed.Signature });
                    continue;
                }
                invoicePage ??= await browser.NewPageAsync();
                var found = await ReadInvoiceAsync(invoicePage, renderer, ctx, listed, ct);
                if (found is null) { left++; continue; }
                orders.Add(found);
                await Task.Delay(InvoicePause, ct);
            }
        }
        finally
        {
            if (invoicePage is not null) await invoicePage.CloseAsync();
        }
        if (left > 0) ctx.Log.LogInformation("{Site}: {Left} order(s) left for the next check", SiteId, left);
        return new DocumentListing([], wanted.Count > 0 ? wanted.Min(o => o.OrderDate) : null) { Orders = orders, OrdersLeft = left };
    }

    /// <summary>
    /// The orders on the list that need reading: new ones, and ones on record that changed. Every
    /// page of the filter is read (three months is a few pages), so an order left over from an
    /// earlier check, however far down the list, is picked up.
    /// </summary>
    private async Task<List<ListedOrder>> ListAsync(IPage page, SiteContext ctx, string filter, IReadOnlyDictionary<string, KnownOrder> known,
        DateOnly today, DateTimeOffset now, bool backfill, CancellationToken ct)
    {
        var wanted = new List<ListedOrder>();
        for (var n = 0; n < MaxPages; n++)
        {
            ct.ThrowIfCancellationRequested();
            await page.GotoAsync($"{Origin}/your-orders/orders?timeFilter={filter}&startIndex={n * PageSize}", new PageGotoOptions { WaitUntil = WaitUntilState.Load, Timeout = 60_000 });
            await WaitForPageReadyAsync(page, ct);
            if (await HasSignInFormAsync(page, ct) || await HasHumanCheckAsync(page))
                throw new SiteLayoutException("Amazon asked to sign in again (or to pass a check) while listing orders. Choose Sign in now.");
            if (ctx.Capture && n == 0) await SaveDiagnosticsAsync(page, ctx, $"capture-orders-{filter}");

            var cards = await page.Locator(OrderCards).AllInnerTextsAsync();
            var listed = cards.Select(AmazonParsers.ParseCard).OfType<ListedOrder>().ToList();
            if (listed.Count == 0)
            {
                if (n == 0 && cards.Count > 0)
                    throw new SiteLayoutException($"The Your Orders page showed {cards.Count} order(s) SD couldn't read.");
                break;
            }
            var needed = listed.Where(o => !known.TryGetValue(o.OrderNumber, out var k) || Receipts.NeedsReread(k, o.Signature, today, now)).ToList();
            wanted.AddRange(needed);
            if (listed.Count < PageSize) break;
        }
        return wanted;
    }

    /// <summary>Opens the order's printable invoice, reads it and saves it as a PDF. Null when it can't be read (tried again next time).</summary>
    private async Task<FoundOrder?> ReadInvoiceAsync(IPage page, PdfRenderer renderer, SiteContext ctx, ListedOrder listed, CancellationToken ct)
    {
        var url = $"{Origin}/gp/css/summary/print.html?orderID={Uri.EscapeDataString(listed.OrderNumber)}";
        try
        {
            await page.GotoAsync(url, new PageGotoOptions { WaitUntil = WaitUntilState.Load, Timeout = 60_000 });
            await SettleAsync(page);
            if (await HasSignInFormAsync(page, ct) || await HasHumanCheckAsync(page))
                throw new SiteLayoutException("Amazon asked to sign in again (or to pass a check) to show an invoice. Choose Sign in now.");
            var data = await ReadInvoiceDataAsync(page);
            var found = data is null ? null : AmazonParsers.ParseInvoiceData(data, listed.OrderNumber, listed);
            // The older printable invoice ("Final Details for Order #…"), read from its text.
            found ??= AmazonParsers.ParseInvoice(await BodyTextAsync(page), listed.OrderNumber, listed);
            if (ctx.Capture) await SaveDiagnosticsAsync(page, ctx, $"capture-invoice-{listed.OrderNumber}");
            if (found is null || found.Items.Count == 0 && !found.Cancelled)
            {
                ctx.Log.LogWarning("{Site}: couldn't read the invoice for order {Order}", SiteId, listed.OrderNumber);
                await SaveDiagnosticsAsync(page, ctx, $"invoice-{listed.OrderNumber}");
                return null;
            }
            // Read, but the parts don't add up to the total: keep the order, and the page to see why.
            if (!found.Cancelled && found.Subtotal + found.Shipping - found.Discount + found.Tax != found.Total)
            {
                ctx.Log.LogWarning("{Site}: order {Order}'s items, shipping, discounts and tax don't add up to its total {Total}", SiteId, listed.OrderNumber, found.Total);
                await SaveDiagnosticsAsync(page, ctx, $"mismatch-{listed.OrderNumber}");
            }
            var pdf = Path.Combine(ctx.WorkDir, $"amazon-{listed.OrderNumber}.pdf");
            await renderer.SaveAsync(page, pdf, Origin);
            return found with { InvoiceTempPath = pdf };
        }
        catch (Exception ex) when (ex is PlaywrightException or TimeoutException)
        {
            ctx.Log.LogWarning(ex, "{Site}: invoice for order {Order} failed", SiteId, listed.OrderNumber);
            return null;
        }
    }

    /// <summary>The order summary page's labelled parts, as text; null when the page doesn't have them.</summary>
    private static async Task<InvoiceData?> ReadInvoiceDataAsync(IPage page)
    {
        const string script = """
            () => {
              const t = e => (e?.innerText ?? e?.textContent ?? '').replace(/\s+/g, ' ').trim();
              const q = (s, r = document) => r.querySelector(s);
              if (!q('[data-component=chargeSummary]') && !q('[data-component=itemTitle]')) return null;
              const summary = [...document.querySelectorAll('[data-component=chargeSummary] .od-line-item-row')]
                .map(r => ({ label: t(q('.od-line-item-row-label', r)), amount: t(q('.od-line-item-row-content', r)) }));
              const items = [...document.querySelectorAll('[data-component=itemTitle]')].map(title => {
                const row = title.closest('.a-fixed-left-grid') ?? title.parentElement;
                const box = title.closest('.a-box');
                return {
                  title: t(title),
                  href: q('a', title)?.getAttribute('href') ?? null,
                  seller: t(q('[data-component=orderedMerchant]', row)) || null,
                  quantity: t(q('.od-item-view-qty', row)) || null,
                  price: t(q('[data-component=unitPrice] .a-offscreen', row)) || t(q('[data-component=unitPrice]', row)) || null,
                  status: t(box && q('[data-component=shipmentStatus]', box)) || null,
                };
              });
              return JSON.stringify({
                orderId: t(q('[data-component=orderId]')) || null,
                orderDate: t(q('[data-component=orderDate]')) || null,
                summary,
                payment: t(q('[data-component=viewPaymentPlanSummaryWidget]')) || null,
                items,
                cancelled: t(q('[data-component=cancelled]')) || null,
              });
            }
            """;
        var json = await page.EvaluateAsync<string?>(script);
        return json is null ? null : System.Text.Json.JsonSerializer.Deserialize<InvoiceData>(json, JsonFile.Options);
    }

    /// <summary>
    /// Saves a page as a PDF. Only a headless browser can print, so in a visible window (assisted
    /// sign-in, or your own browser) the page is copied into a headless one and printed there.
    /// </summary>
    private sealed class PdfRenderer : IAsyncDisposable
    {
        private IPlaywright? _playwright;
        private IBrowser? _headless;

        public async Task SaveAsync(IPage page, string path, string origin)
        {
            var options = new PagePdfOptions { Path = path, Format = "Letter", PrintBackground = true, Margin = new() { Top = "0.4in", Bottom = "0.4in", Left = "0.4in", Right = "0.4in" } };
            try { await page.PdfAsync(options); return; }
            catch (PlaywrightException) { /* a visible window can't print */ }
            var html = await page.ContentAsync();
            if (!html.Contains("<base", StringComparison.OrdinalIgnoreCase))
                html = html.Replace("<head>", $"<head><base href=\"{origin}/\">", StringComparison.OrdinalIgnoreCase);
            _playwright ??= await Playwright.CreateAsync();
            _headless ??= await _playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions { Headless = true });
            var copy = await _headless.NewPageAsync(new BrowserNewPageOptions { JavaScriptEnabled = false });
            try
            {
                await copy.SetContentAsync(html, new PageSetContentOptions { WaitUntil = WaitUntilState.Load, Timeout = 30_000 });
                await copy.PdfAsync(options);
            }
            finally { await copy.CloseAsync(); }
        }

        public async ValueTask DisposeAsync()
        {
            if (_headless is not null) await _headless.CloseAsync();
            _playwright?.Dispose();
        }
    }
}
