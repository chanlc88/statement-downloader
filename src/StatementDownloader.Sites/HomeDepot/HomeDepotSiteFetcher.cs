using Microsoft.Extensions.Logging;
using Microsoft.Playwright;
using StatementDownloader.Core;

namespace StatementDownloader.Sites.HomeDepot;

/// <summary>
/// Home Depot receipts (Pro Xtra purchase history): in-store receipts and online orders, with their
/// items, PO/job name and card. Reads Purchase History (the last 25 months), opens each new or
/// changed purchase's Order Details, and saves its receipt (View Receipt; the page itself if no
/// receipt comes). Signs in in your own Chrome window, as the site refuses automated browsers, and
/// never types the password by itself.
/// </summary>
public sealed class HomeDepotSiteFetcher : PlaywrightSiteFetcher, IDescribedSite
{
    private const string Origin = "https://www.homedepot.com";
    public override string SiteId => "home-depot";
    public override string DisplayName => "The Home Depot (receipts)";
    protected override string StartUrl => $"{Origin}/myaccount/purchase-history";
    protected override IReadOnlyList<string> CookieUrls => [Origin];
    protected override bool YourBrowser => true;
    protected override bool Unattended => true;
    protected override bool TypesPasswordUnattended => false;

    public SiteDescription Description => new(SiteId, DisplayName, "receipt", Origin,
        "Reads Purchase History (Pro Xtra: in-store purchases made with your Pro Xtra ID or phone number, and online orders) " +
        "and saves each receipt as a PDF, with its items, PO/job name and card. Returns are recorded as their own receipts. " +
        "Use {order} in the file name. Signs in in a Chrome window; Home Depot often texts a code.",
        new Dictionary<string, string>(), "window");

    public int MaxPerRun { get; init; } = 200;
    public TimeSpan Pause { get; init; } = TimeSpan.FromSeconds(2);
    private const int MaxPages = 20;

    private const string OrderLinks = "a[href*='/myaccount/order-details']";
    private const string HistoryLoading = "[data-testid=tp-skeleton-loader]";
    private const string UserField = ":is(input[type=email], input[autocomplete=username], input[name*=email i], input[id*=email i], input[id*=user i]):not([type=hidden]):visible";
    private const string PasswordField = "input[type=password]:visible";

    protected override async Task<bool> IsSignedInAsync(IPage page, CancellationToken ct) =>
        page.Url.Contains("/myaccount", StringComparison.OrdinalIgnoreCase) && !page.Url.Contains("/auth/", StringComparison.OrdinalIgnoreCase)
        && !await HasSignInFormAsync(page, ct);

    protected override async Task WaitForPageReadyAsync(IPage page, CancellationToken ct)
    {
        try { await page.Locator($"{OrderLinks}, {UserField}, {PasswordField}, [data-testid=purchase-history-page-layout-header]").First.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible, Timeout = 25_000 }); }
        catch (TimeoutException) { /* the sign-in step works out what's showing */ }
    }

    protected override async Task<bool> HasSignInFormAsync(IPage page, CancellationToken ct) =>
        await page.Locator(UserField).First.IsVisibleAsync() || await page.Locator(PasswordField).First.IsVisibleAsync();

    protected override async Task SubmitSignInAsync(IPage page, SiteCredential credential, CancellationToken ct, bool submit = true)
    {
        var user = page.Locator(UserField).First;
        if (await user.IsVisibleAsync() && string.IsNullOrEmpty(await user.InputValueAsync())) await user.FillAsync(credential.Username);
        var password = page.Locator(PasswordField).First;
        if (await password.IsVisibleAsync()) await password.FillAsync(credential.Password);
        // You're there for every Home Depot sign-in (it isn't typed unattended): you press Sign in.
    }

    protected override async Task<DocumentListing> DownloadNewDocumentsAsync(IPage page, IBrowserContext browser, SiteContext ctx, CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        var now = DateTimeOffset.UtcNow;
        var known = ctx.KnownOrders.ToDictionary(k => k.OrderNumber, StringComparer.Ordinal);
        if (!page.Url.Contains("/myaccount/purchase-history", StringComparison.OrdinalIgnoreCase))
            await page.GotoAsync(StartUrl, new PageGotoOptions { WaitUntil = WaitUntilState.Load, Timeout = 60_000 });
        await WaitForPageReadyAsync(page, ct);
        await ReadSettledRowsAsync(page);
        if (!await GoToPageAsync(page, 1, ct)) throw new SiteLayoutException("Purchase History did not open.");

        var listed = new List<HdListed>();
        for (var n = 1; n <= MaxPages; n++)
        {
            ct.ThrowIfCancellationRequested();
            var rows = await ReadSettledRowsAsync(page);
            if (ctx.Capture) await SaveDiagnosticsAsync(page, ctx, $"capture-purchase-history-{n}");
            listed.AddRange(rows.Select(HomeDepotParsers.ParseRow).OfType<HdListed>().Select(l => l with { Page = n }));
            if (!await GoToPageAsync(page, n + 1, ct)) break;
        }
        if (listed.Count == 0 && !await page.Locator("[data-testid=purchase-history-page-layout-header]").First.IsVisibleAsync())
            throw new SiteLayoutException("The Purchase History page didn't show any purchases or its usual heading.");

        bool Wanted(HdListed l) => (ctx.Backfill is not { Count: > 0 } ranges || ranges.Any(r => r.Contains(l.Date)))
            && (!known.TryGetValue(l.Key, out var k) || Receipts.NeedsReread(k, l.Signature, today, now,
                retryPendingDetails: ctx.Interactive, watchForUpdates: l.Online));
        var wanted = HomeDepotParsers.Group(listed)
            .Select(l => l with { Key = HomeDepotParsers.RecordKey(l, ctx.KnownOrders) })
            .Where(Wanted).OrderByDescending(l => l.Date).ToList();

        await using var pdf = new PagePdf();
        var orders = new List<FoundOrder>();
        var errors = new Dictionary<bool, int>(); // Online and in-store details can fail independently.
        var left = 0;
        foreach (var l in wanted)
        {
            ct.ThrowIfCancellationRequested();
            if (orders.Count >= MaxPerRun) { left++; continue; }
            var summary = HomeDepotParsers.FromHistory(l);
            if (summary is null) { left++; continue; }
            var alreadyPending = known.TryGetValue(l.Key, out var prior) && prior.DetailsPending;
            FoundOrder? found = null;
            if ((!alreadyPending || ctx.Interactive) && errors.GetValueOrDefault(l.Online) < 2)
            {
                var detail = await ReadDetailsAsync(page, browser, pdf, ctx, l, recorded: known.ContainsKey(l.Key), ct);
                found = detail.Order;
                if (detail.PageError) errors[l.Online] = errors.GetValueOrDefault(l.Online) + 1;
                await Task.Delay(Pause, ct);
            }
            orders.Add(found ?? summary);
        }
        var pending = orders.Count(o => o.DetailsPending);
        if (pending > 0) ctx.Log.LogInformation("{Site}: {Pending} purchase(s) recorded from Purchase History; details pending an assisted check", SiteId, pending);
        if (left > 0) ctx.Log.LogInformation("{Site}: {Left} purchase(s) left for the next check", SiteId, left);
        return new DocumentListing([], listed.Count > 0 ? listed.Min(l => l.Date) : null) { Orders = orders, OrdersLeft = left };
    }

    /// <summary>Shows page <paramref name="n"/> of Purchase History; false when there's no such page.</summary>
    private static async Task<bool> GoToPageAsync(IPage page, int n, CancellationToken ct)
    {
        var current = page.Locator("button[aria-current=true][aria-label^='Page ']:visible").First;
        if (await current.IsVisibleAsync() && await current.GetAttributeAsync("aria-label") == $"Page {n}") return true;
        var button = page.Locator($"button[aria-label='Go to Page {n}']:visible").First;
        if (n == 1 && !await current.IsVisibleAsync() && !await button.IsVisibleAsync()) return true; // A single page has no pager.
        try { await button.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible, Timeout = 5_000 }); }
        catch (TimeoutException) { return false; }
        var before = (await ReadRowsAsync(page)).Select(r => r.Href).ToArray();
        await button.ClickAsync();
        // The page indicator can update before the purchase rows change.
        for (var i = 0; i < 40; i++)
        {
            await Task.Delay(500, ct);
            var shown = await ReadRowsAsync(page);
            if (shown.Length > 0 && !shown.Select(r => r.Href).SequenceEqual(before)
                && await current.IsVisibleAsync() && await current.GetAttributeAsync("aria-label") == $"Page {n}") return true;
        }
        throw new SiteLayoutException($"Purchase History did not switch to page {n}.");
    }

    /// <summary>
    /// Opens Order Details through the current row on its Purchase History page.
    /// </summary>
    private async Task OpenDetailsAsync(IPage page, HdListed listed, SiteContext ctx, CancellationToken ct)
    {
        if (!page.Url.Contains("/myaccount/purchase-history", StringComparison.OrdinalIgnoreCase))
        {
            await page.GotoAsync(StartUrl, new PageGotoOptions { WaitUntil = WaitUntilState.Load, Timeout = 60_000 });
            await WaitForPageReadyAsync(page, ct);
        }
        if (await HasSignInFormAsync(page, ct) || await HasHumanCheckAsync(page))
            throw new SiteLayoutException("Home Depot asked to sign in again. Choose Sign in now.");
        // Home Depot can restore the previously selected page after navigation. Wait for the
        // history to render before deciding whether a page switch is needed.
        await ReadSettledRowsAsync(page);
        if (!await GoToPageAsync(page, listed.Page, ct)) throw new SiteLayoutException($"Purchase History has no page {listed.Page} now.");
        var rows = await ReadSettledRowsAsync(page);
        if (ctx.Capture) await SaveDiagnosticsAsync(page, ctx, $"capture-list-page-{listed.Page}-for-{listed.Key}");
        var index = Array.FindIndex(rows, row => row.Href == listed.Href);
        if (index < 0) index = Array.FindIndex(rows, row => HomeDepotParsers.SameHistoryPurchase(listed.Href, row.Href));
        if (index < 0) index = Array.FindIndex(rows, row => HomeDepotParsers.MatchesHistoryCard(listed, row));
        if (index < 0)
            throw new SiteLayoutException("The purchase link changed since Purchase History was read.");
        await page.Locator($"{OrderLinks}:visible").Nth(index).PressAsync("Enter");
        await page.WaitForURLAsync("**/order-details**", new PageWaitForURLOptions { Timeout = 30_000 });
    }

    private static async Task<HdRow[]> ReadSettledRowsAsync(IPage page)
    {
        try
        {
            await page.Locator($"{OrderLinks}:visible").First.WaitForAsync(new LocatorWaitForOptions { Timeout = 15_000 });
            await page.Locator($"{HistoryLoading}:visible").First.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Hidden, Timeout = 15_000 });
        }
        catch (TimeoutException) { /* Keep rows that finished loading, including on a partly loaded page. */ }
        return await ReadRowsAsync(page);
    }

    private static async Task<HdRow[]> ReadRowsAsync(IPage page) =>
        System.Text.Json.JsonSerializer.Deserialize<HdRow[]>(await page.EvaluateAsync<string>($$"""
            () => {
              const visible = el => el.getClientRects().length > 0 && getComputedStyle(el).visibility !== 'hidden';
              return JSON.stringify([...document.querySelectorAll("{{OrderLinks}}")].filter(visible).map(a => {
                // The compact layout's anchor is the purchase card. Its grandparent contains
                // every purchase, so taking that text would give them all the last card's total.
                const row = a.closest('tr') ?? a.closest('.card-edits') ?? a;
                return { href: a.href, text: row.innerText,
                  loading: [...row.querySelectorAll("{{HistoryLoading}}")].some(visible) };
              }));
            }
            """), JsonFile.Options) ?? [];

    private static string? PrintedNumber(string pdfPath, DateOnly date)
    {
        try { return HomeDepotParsers.PrintedReceiptNumber(PdfText.Extract(pdfPath), date); }
        catch (Exception) { return null; }   // not readable as text: keep the listed number
    }

    private async Task<(FoundOrder? Order, bool PageError)> ReadDetailsAsync(IPage page, IBrowserContext browser, PagePdf pdf, SiteContext ctx, HdListed listed, bool recorded, CancellationToken ct)
    {
        // Capture only status codes from the merchant's own requests, with no URLs, tokens or headers.
        var statuses = new System.Collections.Concurrent.ConcurrentDictionary<int, int>();
        void OnResponse(object? sender, IResponse response)
        {
            if (response.Status >= 400 && Uri.TryCreate(response.Url, UriKind.Absolute, out var url)
                && url.GetLeftPart(UriPartial.Authority) == Origin && response.Request.ResourceType is "fetch" or "xhr")
                statuses.AddOrUpdate(response.Status, 1, (_, count) => count + 1);
        }
        page.Response += OnResponse;
        try
        {
            await OpenDetailsAsync(page, listed, ctx, ct);
            var content = page.Locator("[data-testid=order-total-value]:visible, [data-testid=lineitems]:visible").First;
            var error = page.GetByText(HomeDepotParsers.DetailsError).And(page.Locator(":visible")).First;
            try
            {
                await content.Or(error).Or(page.Locator($"{UserField}, {PasswordField}").First).First
                    .WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible, Timeout = 25_000 });
            }
            catch (TimeoutException) { }
            var pageError = await error.IsVisibleAsync() || await HasSignInFormAsync(page, ct) || await HasHumanCheckAsync(page);
            if (pageError || !await content.IsVisibleAsync())
            {
                ctx.Log.LogWarning("{Site}: Order Details didn't load after clicking a Purchase History link (same-origin failed requests: {Statuses}).",
                    SiteId, statuses.IsEmpty ? "none observed" : string.Join(", ", statuses.OrderBy(x => x.Key).Select(x => $"{x.Key} × {x.Value}")));
                await SaveDiagnosticsAsync(page, ctx, $"order-{listed.Key}");
                return (null, true);
            }
            if (ctx.Capture) await SaveDiagnosticsAsync(page, ctx, $"capture-order-{listed.Key}");

            var json = await page.EvaluateAsync<string>("""
                () => {
                  const t = e => (e?.innerText ?? '').trim();
                  const q = (s, r = document) => r.querySelector(s);
                  const label = re => [...document.querySelectorAll('p, span, dt, div')].find(e => e.children.length === 0 && re.test(t(e)));
                  const after = re => { const l = label(re); if (!l) return null; let box = l.parentElement; while (box && !box.nextElementSibling) box = box.parentElement; return t(box?.nextElementSibling) || t(l.nextElementSibling) || null; };
                  // Each item has a "Qty:" line; its block is the smallest one around it that also has a
                  // name and a price. Older items have no product link, just the name.
                  const money = s => /^-?\$\s?-?[\d,]+\.\d{2}$/.test(s);
                  const notTitle = s => /^Qty/i.test(s) || /\$/.test(s) || /^(Buy Again|Info & Guides|Save \d+%|View Receipt)$/i.test(s) || /^(Purchased|Delivered|Shipped|Returned|Picked up|Ordered)\b/i.test(s);
                  const linesOf = e => e.innerText.split('\n').map(s => s.trim()).filter(Boolean);
                  const items = [...document.querySelectorAll('[data-testid=lineitems] *')]
                    .filter(e => e.children.length === 0 && /^Qty:?\s*-?\d+/i.test(t(e)))
                    .map(q => {
                      let root = q.parentElement;
                      const done = r => linesOf(r).some(money) && linesOf(r).slice(0, linesOf(r).findIndex(s => /^Qty/i.test(s))).some(s => !notTitle(s));
                      while (root.parentElement && !done(root) && root.parentElement.closest('[data-testid=lineitems]')) root = root.parentElement;
                      const lines = linesOf(root);
                      const before = lines.slice(0, lines.findIndex(s => /^Qty/i.test(s))).filter(s => !notTitle(s));
                      const a = root.querySelector('a[href*="/p/"]');
                      return { title: (a && ([...a.querySelectorAll('span')].map(s => t(s)).join(' ') || t(a))) || before.join(' '),
                               href: a?.getAttribute('href') ?? null, quantity: t(q), prices: lines.filter(money) };
                    });
                  const sub = label(/^Sub ?total:?$/i);
                  let box = sub; while (box && !/(^|\n)Total:?(\n|$)/.test(box.innerText)) box = box.parentElement;
                  const pay = label(/^Payment:?$/i);
                  let payBox = pay?.parentElement; while (payBox && !payBox.nextElementSibling) payBox = payBox.parentElement;
                  const payEl = payBox?.nextElementSibling;
                  return JSON.stringify({
                    heading: t(q('h2')),
                    date: t(q('[data-testid=date-ordered-value]')) || after(/^Date (Ordered|Purchased):?$/i),
                    total: t(q('[data-testid=order-total-value]')) || null,
                    payment: payEl ? ((q('img', payEl)?.alt ?? '') + ' ' + t(payEl)).trim() : null,
                    job: after(/^PO\/Job Name:?$/i),
                    items,
                    summary: box ? box.innerText.split('\n').map(s => s.trim()).filter(Boolean) : [],
                    status: t(q('h3')),
                  });
                }
                """);
            var details = System.Text.Json.JsonSerializer.Deserialize<HdDetails>(json, JsonFile.Options)!;
            var found = HomeDepotParsers.ParseDetails(details, listed);
            if (found is null || found.Items.Count == 0 && !found.Cancelled)
            {
                ctx.Log.LogWarning("{Site}: couldn't read purchase {Order}", SiteId, listed.Key);
                await SaveDiagnosticsAsync(page, ctx, $"order-{listed.Key}");
                return (null, false);
            }
            if (found.Subtotal + found.Shipping - found.Discount + found.Tax != found.Total || found.Items.Count == 0
                || found.Items.Sum(i => i.UnitPrice * i.Quantity) != found.Subtotal)
            {
                ctx.Log.LogWarning("{Site}: purchase {Order}'s items, savings and tax don't add up to its total {Total}", SiteId, listed.Key, found.Total);
                await SaveDiagnosticsAsync(page, ctx, $"mismatch-{listed.Key}");
            }
            var path = Path.Combine(ctx.WorkDir, $"homedepot-{listed.Key}.pdf");
            if (!await TryDownloadReceiptAsync(page, path, ctx) && !await SaveReceiptAsync(page, browser, pdf, path, ctx))
                await pdf.SaveAsync(page, path, Origin);
            if (!PdfText.LooksLikePdf(await File.ReadAllBytesAsync(path, ct))) return (null, false);
            // A new store receipt is recorded under the number printed on it, which Home Depot's
            // pages can show rewritten. One already on record keeps its number.
            if (!recorded && !listed.Online && PrintedNumber(path, listed.Date) is { } printed && printed != listed.Key)
            {
                ctx.Log.LogInformation("{Site}: receipt {Listed} is printed as {Printed}; recorded as printed", SiteId, listed.Key, printed);
                found = found with { OrderNumber = printed };
            }
            return (found with { InvoiceTempPath = path }, false);
        }
        catch (Exception ex) when (ex is PlaywrightException or TimeoutException or System.Text.Json.JsonException or IOException or SiteLayoutException)
        {
            ctx.Log.LogWarning(ex, "{Site}: purchase {Order} failed", SiteId, listed.Key);
            return (null, ex is SiteLayoutException);
        }
        finally { page.Response -= OnResponse; }
    }

    private async Task<bool> TryDownloadReceiptAsync(IPage page, string path, SiteContext ctx)
    {
        var action = page.GetByText("Download receipt", new PageGetByTextOptions { Exact = true }).And(page.Locator(":visible")).First;
        if (!await action.IsVisibleAsync()) return false;
        try
        {
            var download = await page.RunAndWaitForDownloadAsync(() => action.ClickAsync(),
                new PageRunAndWaitForDownloadOptions { Timeout = 8_000 });
            await download.SaveAsAsync(path);
            return PdfText.LooksLikePdf(await File.ReadAllBytesAsync(path));
        }
        catch (Exception ex) when (ex is PlaywrightException or TimeoutException or IOException)
        {
            ctx.Log.LogDebug(ex, "{Site}: Download receipt did not return a PDF", SiteId);
            return false;
        }
    }

    /// <summary>
    /// The receipt itself, from View Receipt. A store receipt opens in a side panel (the till receipt
    /// as text): that is printed on its own. A download or a new window is saved as it comes.
    /// False when nothing comes (the page is printed instead).
    /// </summary>
    private async Task<bool> SaveReceiptAsync(IPage page, IBrowserContext browser, PagePdf pdf, string path, SiteContext ctx)
    {
        var link = page.Locator("[data-testid=view-receipt]").First;
        if (!await link.IsVisibleAsync()) return false;
        var panel = page.Locator("table:has(pre)").First;
        var download = page.WaitForDownloadAsync(new PageWaitForDownloadOptions { Timeout = 10_000 });
        var popup = browser.WaitForPageAsync(new BrowserContextWaitForPageOptions { Timeout = 10_000 });
        _ = download.ContinueWith(task => _ = task.Exception, TaskContinuationOptions.OnlyOnFaulted);
        _ = popup.ContinueWith(task => _ = task.Exception, TaskContinuationOptions.OnlyOnFaulted);
        try
        {
            await link.ClickAsync();
            await panel.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible, Timeout = 8_000 });
            if (ctx.Capture) await SaveDiagnosticsAsync(page, ctx, "capture-view-receipt-panel");
            await pdf.SaveHtmlAsync(await panel.EvaluateAsync<string>("e => e.outerHTML"), path, Origin);
            await page.Keyboard.PressAsync("Escape");
            return PdfText.LooksLikePdf(await File.ReadAllBytesAsync(path));
        }
        catch (TimeoutException) { /* no panel: a download or a window, below */ }
        catch (PlaywrightException ex) { ctx.Log.LogDebug(ex, "{Site}: receipt panel", SiteId); }
        try
        {
            var first = await Task.WhenAny(download, popup);
            if (first == download && download.IsCompletedSuccessfully)
            {
                await download.Result.SaveAsAsync(path);
                return PdfText.LooksLikePdf(await File.ReadAllBytesAsync(path));
            }
            if (first == popup && popup.IsCompletedSuccessfully)
            {
                var win = popup.Result;
                try
                {
                    await win.WaitForLoadStateAsync(LoadState.Load, new PageWaitForLoadStateOptions { Timeout = 20_000 });
                    if (ctx.Capture) await SaveDiagnosticsAsync(win, ctx, "capture-view-receipt");
                    if (win.Url.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                        && await DownloadPdfAsync(browser, win.Url, Path.GetDirectoryName(path)!, Path.GetFileName(path)) is not null) return true;
                    if (win.Url.StartsWith("blob:", StringComparison.Ordinal))
                    {
                        var base64 = await page.EvaluateAsync<string>(
                            """async url => { const b = await (await fetch(url)).blob(); return await new Promise(r => { const f = new FileReader(); f.onload = () => r(String(f.result).split(',')[1] ?? ''); f.readAsDataURL(b); }); }""",
                            win.Url);
                        await File.WriteAllBytesAsync(path, Convert.FromBase64String(base64));
                        return PdfText.LooksLikePdf(await File.ReadAllBytesAsync(path));
                    }
                    // A receipt drawn as a page: print that page.
                    await using var printer = new PagePdf();
                    await printer.SaveAsync(win, path, Origin);
                    return true;
                }
                finally { await win.CloseAsync(); }
            }
            // A panel on the same page: print the page with it open.
            if (ctx.Capture) await SaveDiagnosticsAsync(page, ctx, "capture-view-receipt-panel");
            return false;
        }
        catch (Exception ex) when (ex is PlaywrightException or TimeoutException)
        {
            ctx.Log.LogDebug(ex, "{Site}: View Receipt didn't give a file", SiteId);
            return false;
        }
    }
}
