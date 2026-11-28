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

        var listed = new List<HdListed>();
        for (var n = 1; n <= MaxPages; n++)
        {
            ct.ThrowIfCancellationRequested();
            if (ctx.Capture) await SaveDiagnosticsAsync(page, ctx, $"capture-purchase-history-{n}");
            var rows = await ReadRowsAsync(page);
            listed.AddRange(rows.Select(HomeDepotParsers.ParseRow).OfType<HdListed>().Select(l => l with { Page = n }));
            if (!await GoToPageAsync(page, n + 1, ct)) break;
        }
        if (listed.Count == 0 && !await page.Locator("[data-testid=purchase-history-page-layout-header]").First.IsVisibleAsync())
            throw new SiteLayoutException("The Purchase History page didn't show any purchases or its usual heading.");

        // A backfill reads the year asked for. A check reads what's new or changed on page 1, where new
        // purchases appear: Order Details for purchases further back don't open in every session
        // (Home Depot shows its error page), so they're only tried when asked for.
        bool Wanted(HdListed l) => ctx.Backfill is { Count: > 0 } ranges
            ? ranges.Any(r => r.Contains(l.Date)) && (!known.TryGetValue(l.Key, out var k) || Receipts.NeedsReread(k, l.Signature, today, now))
            : l.Page == 1 && (!known.TryGetValue(l.Key, out var k2) || Receipts.NeedsReread(k2, l.Signature, today, now));
        var wanted = HomeDepotParsers.Group(listed).Where(Wanted).ToList();

        await using var pdf = new PagePdf();
        var orders = new List<FoundOrder>();
        var left = 0;
        foreach (var l in wanted)
        {
            ct.ThrowIfCancellationRequested();
            if (orders.Count >= MaxPerRun) { left++; continue; }
            var found = await ReadDetailsAsync(page, browser, pdf, ctx, l, ct);
            if (found is null) { left++; continue; }
            orders.Add(found);
            await Task.Delay(Pause, ct);
        }
        if (left > 0) ctx.Log.LogInformation("{Site}: {Left} purchase(s) left for the next check", SiteId, left);
        return new DocumentListing([], listed.Count > 0 ? listed.Min(l => l.Date) : null) { Orders = orders, OrdersLeft = left };
    }

    /// <summary>Shows page <paramref name="n"/> of Purchase History; false when there's no such page.</summary>
    private static async Task<bool> GoToPageAsync(IPage page, int n, CancellationToken ct)
    {
        var button = page.Locator($"button:is([aria-label='Go to Page {n}'], [aria-label='Page {n}'])").First;
        try { await button.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible, Timeout = 5_000 }); }
        catch (TimeoutException) { return false; }
        var first = (await ReadRowsAsync(page)).FirstOrDefault()?.Href;
        await button.ClickAsync();
        // The table is redrawn in place, empty while it loads: wait until it shows a different first row.
        for (var i = 0; i < 40; i++)
        {
            await Task.Delay(500, ct);
            var shown = await ReadRowsAsync(page);
            if (shown.Length > 0 && shown[0].Href != first) return true;
        }
        return true;
    }

    /// <summary>
    /// Opens a purchase's Order Details. A row's link counts from the top of its own page, so one on
    /// page 1 can be opened directly; one further on is clicked from its page of Purchase History.
    /// </summary>
    private async Task OpenDetailsAsync(IPage page, HdListed listed, SiteContext ctx, CancellationToken ct)
    {
        if (listed.Page <= 1)
        {
            await page.GotoAsync(listed.Href, new PageGotoOptions { WaitUntil = WaitUntilState.Load, Timeout = 60_000 });
            return;
        }
        await page.GotoAsync(StartUrl, new PageGotoOptions { WaitUntil = WaitUntilState.Load, Timeout = 60_000 });
        await WaitForPageReadyAsync(page, ct);
        for (var p = 2; p <= listed.Page; p++)
            if (!await GoToPageAsync(page, p, ct)) throw new SiteLayoutException($"Purchase History has no page {p} now.");
        // Let the page finish loading (its cells fill in after the rows appear) before opening a purchase from it.
        await SettleAsync(page);
        for (var i = 0; i < 30 && await page.Locator("[data-testid=tp-skeleton-loader]").First.IsVisibleAsync(); i++) await Task.Delay(500, ct);
        await Task.Delay(TimeSpan.FromSeconds(2), ct);
        if (ctx.Capture) await SaveDiagnosticsAsync(page, ctx, $"capture-list-page-{listed.Page}-for-{listed.Key}");
        var q = listed.Href[(listed.Href.IndexOf('?') + 1)..].Split('&');
        var number = q.FirstOrDefault(x => x.StartsWith("orderNumber=", StringComparison.Ordinal));
        var date = q.FirstOrDefault(x => x.StartsWith("salesDate=", StringComparison.Ordinal));
        var link = page.Locator($"a[href*='{number}&{date}']").First;
        if (!await link.IsVisibleAsync()) link = page.Locator($"a[href*='{number}']").First;
        ctx.Log.LogInformation("{Site}: opening {Order} from page {Page}: {Href}", SiteId, listed.Key, listed.Page, await link.GetAttributeAsync("href") is { } h ? h[..Math.Min(h.Length, 160)] : "(no link)");
        await link.ClickAsync();
        await page.WaitForURLAsync("**/order-details**", new PageWaitForURLOptions { Timeout = 30_000 });
    }

    private static async Task<HdRow[]> ReadRowsAsync(IPage page) =>
        System.Text.Json.JsonSerializer.Deserialize<HdRow[]>(await page.EvaluateAsync<string>($$"""
            () => JSON.stringify([...document.querySelectorAll("{{OrderLinks}}")]
              .map(a => ({ href: a.href, text: (a.closest('tr') ?? a.closest('li') ?? a.parentElement?.parentElement ?? a).innerText })))
            """), JsonFile.Options) ?? [];

    private async Task<FoundOrder?> ReadDetailsAsync(IPage page, IBrowserContext browser, PagePdf pdf, SiteContext ctx, HdListed listed, CancellationToken ct)
    {
        try
        {
            // Home Depot sometimes answers with "Oops!! Something went wrong. Please refresh page": wait and try again once.
            var shown = false;
            for (var attempt = 0; attempt < 2 && !shown; attempt++)
            {
                if (attempt > 0) await Task.Delay(TimeSpan.FromSeconds(8), ct);
                await OpenDetailsAsync(page, listed, ctx, ct);
                try
                {
                    await page.Locator("[data-testid=order-total-value], [data-testid=lineitems]")
                        .Or(page.GetByText(new System.Text.RegularExpressions.Regex("Something went wrong", System.Text.RegularExpressions.RegexOptions.IgnoreCase)))
                        .First.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible, Timeout = 25_000 });
                }
                catch (TimeoutException) { }
                shown = await page.Locator("[data-testid=order-total-value], [data-testid=lineitems]").First.IsVisibleAsync();
            }
            if (!shown && !await HasSignInFormAsync(page, ct))
            {
                ctx.Log.LogWarning("{Site}: purchase {Order} didn't show (Home Depot's error page); tried again next time", SiteId, listed.Key);
                await SaveDiagnosticsAsync(page, ctx, $"order-{listed.Key}");
                return null;
            }
            if (await HasSignInFormAsync(page, ct) || await HasHumanCheckAsync(page))
                throw new SiteLayoutException("Home Depot asked to sign in again (or to pass a check). Choose Sign in now.");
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
            if (found is null)
            {
                ctx.Log.LogWarning("{Site}: couldn't read purchase {Order}", SiteId, listed.Key);
                await SaveDiagnosticsAsync(page, ctx, $"order-{listed.Key}");
                return null;
            }
            if (found.Subtotal + found.Shipping - found.Discount + found.Tax != found.Total || found.Items.Count == 0
                || found.Items.Sum(i => i.UnitPrice * i.Quantity) != found.Subtotal)
            {
                ctx.Log.LogWarning("{Site}: purchase {Order}'s items, savings and tax don't add up to its total {Total}", SiteId, listed.Key, found.Total);
                await SaveDiagnosticsAsync(page, ctx, $"mismatch-{listed.Key}");
            }
            var path = Path.Combine(ctx.WorkDir, $"homedepot-{listed.Key}.pdf");
            if (!await SaveReceiptAsync(page, browser, pdf, path, ctx))
                await pdf.SaveAsync(page, path, Origin);
            return found with { InvoiceTempPath = path };
        }
        catch (Exception ex) when (ex is PlaywrightException or TimeoutException or System.Text.Json.JsonException)
        {
            ctx.Log.LogWarning(ex, "{Site}: purchase {Order} failed", SiteId, listed.Key);
            return null;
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
        var download = page.WaitForDownloadAsync(new PageWaitForDownloadOptions { Timeout = 10_000 });
        var popup = browser.WaitForPageAsync(new BrowserContextWaitForPageOptions { Timeout = 10_000 });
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
        finally
        {
            _ = download.ContinueWith(_ => { }, TaskScheduler.Default);
            _ = popup.ContinueWith(_ => { }, TaskScheduler.Default);
        }
    }
}
