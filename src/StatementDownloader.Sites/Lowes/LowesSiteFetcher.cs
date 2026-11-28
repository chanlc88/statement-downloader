using Microsoft.Extensions.Logging;
using Microsoft.Playwright;
using StatementDownloader.Core;

namespace StatementDownloader.Sites.Lowes;

/// <summary>
/// Lowe's receipts (MyLowe's Purchase History): store purchases made with your MyLowe's card,
/// phone number or a registered card, and online orders. Reads Purchase History (five purchases a
/// page, ?page=N), opens each new or changed purchase's Order Details, reads its items, totals and
/// card, and prints the page as the PDF. Signs in in your own Chrome window, as the site refuses
/// automated browsers, and never types the password by itself.
/// </summary>
public sealed class LowesSiteFetcher : PlaywrightSiteFetcher, IDescribedSite
{
    private const string Origin = "https://www.lowes.com";
    public override string SiteId => "lowes";
    public override string DisplayName => "Lowe's (receipts)";
    protected override string StartUrl => $"{Origin}/mylowes/orders";
    protected override IReadOnlyList<string> CookieUrls => [Origin];
    protected override bool YourBrowser => true;
    protected override bool Unattended => true;
    protected override bool TypesPasswordUnattended => false;

    public SiteDescription Description => new(SiteId, DisplayName, "receipt", Origin,
        "Reads Purchase History (MyLowe's Rewards: store purchases made with your MyLowe's card, phone number or a registered card, " +
        "and online orders) and saves each purchase's details as a PDF, with its items and card. Use {order} in the file name. " +
        "Signs in in a Chrome window.",
        new Dictionary<string, string>(), "window");

    public int MaxPerRun { get; init; } = 200;
    public TimeSpan Pause { get; init; } = TimeSpan.FromSeconds(2);
    private const int MaxPages = 120;
    /// <summary>A check reads at least this many pages (15 purchases), then goes on until a page has nothing new and nothing recent.</summary>
    private const int MinPages = 3;

    private const string DetailLinks = "a[href*='/mylowes/orders/details']";
    private const string UserField = ":is(input[type=email], input[autocomplete=username], input[name*=email i], input[id*=email i], input[id*=user i]):not([type=hidden]):visible";
    private const string PasswordField = "input[type=password]:visible";

    protected override async Task<bool> IsSignedInAsync(IPage page, CancellationToken ct) =>
        page.Url.Contains("/mylowes", StringComparison.OrdinalIgnoreCase) && !page.Url.Contains("/login", StringComparison.OrdinalIgnoreCase)
        && !await HasSignInFormAsync(page, ct);

    protected override async Task WaitForPageReadyAsync(IPage page, CancellationToken ct)
    {
        try
        {
            await page.Locator($"{DetailLinks}, {UserField}, {PasswordField}")
                .Or(page.GetByText("Purchase History", new PageGetByTextOptions { Exact = true }))
                .First.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible, Timeout = 25_000 });
        }
        catch (TimeoutException) { /* the sign-in step works out what's showing */ }
    }

    /// <summary>
    /// A password field, or an email field on Lowe's login page. Signed-in pages have email boxes too
    /// (the footer's email sign-up), so an email field alone elsewhere isn't a sign-in form.
    /// </summary>
    protected override async Task<bool> HasSignInFormAsync(IPage page, CancellationToken ct) =>
        await HasRealPasswordFieldAsync(page)
        || page.Url.Contains("/login", StringComparison.OrdinalIgnoreCase) && await page.Locator(UserField).First.IsVisibleAsync();

    /// <summary>
    /// A password field you could type in. Signed-in Lowe's pages keep a zero-size one (for
    /// password managers) that a visibility check still counts.
    /// </summary>
    private static async Task<bool> HasRealPasswordFieldAsync(IPage page)
    {
        try
        {
            return await page.EvaluateAsync<bool>("""
                () => [...document.querySelectorAll('input[type=password]')].some(e => {
                  const r = e.getBoundingClientRect(), s = getComputedStyle(e);
                  return r.width > 20 && r.height > 10 && s.visibility !== 'hidden' && s.display !== 'none' && s.opacity !== '0';
                })
                """);
        }
        catch (PlaywrightException) { return false; }   // navigating
    }

    protected override async Task SubmitSignInAsync(IPage page, SiteCredential credential, CancellationToken ct, bool submit = true)
    {
        var user = page.Locator(UserField).First;
        if (await user.IsVisibleAsync() && string.IsNullOrEmpty(await user.InputValueAsync())) await user.FillAsync(credential.Username);
        var password = page.Locator(PasswordField).First;
        if (await password.IsVisibleAsync()) await password.FillAsync(credential.Password);
        // You're there for every Lowe's sign-in (it isn't typed unattended): you press Sign in.
    }

    protected override async Task<DocumentListing> DownloadNewDocumentsAsync(IPage page, IBrowserContext browser, SiteContext ctx, CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        var now = DateTimeOffset.UtcNow;
        var known = ctx.KnownOrders.ToDictionary(k => k.OrderNumber, StringComparer.Ordinal);
        var backfill = ctx.Backfill is { Count: > 0 } ? ctx.Backfill : null;
        var from = backfill?.Min(r => r.From);

        bool Wanted(LwListed l) => (backfill is null || backfill.Any(r => r.Contains(l.Date)))
            && (!known.TryGetValue(l.Number, out var k) || Receipts.NeedsReread(k, l.Signature, today, now));

        var listed = new List<LwListed>();
        for (var n = 1; n <= MaxPages; n++)
        {
            ct.ThrowIfCancellationRequested();
            await page.GotoAsync(n == 1 ? StartUrl : $"{StartUrl}?page={n}", new PageGotoOptions { WaitUntil = WaitUntilState.Load, Timeout = 60_000 });
            await WaitForPageReadyAsync(page, ct);
            if (await HasSignInFormAsync(page, ct) || await HasHumanCheckAsync(page))
                throw new SiteLayoutException("Lowe's asked to sign in again (or to pass a check) while listing purchases. Choose Sign in now.");
            if (ctx.Capture && n <= 2) await SaveDiagnosticsAsync(page, ctx, $"capture-purchases-{n}");
            var rows = (await ReadRowsAsync(page)).Select(LowesParsers.ParseRow).OfType<LwListed>().ToList();
            if (rows.Count == 0)
            {
                if (n == 1 && await page.Locator(DetailLinks).CountAsync() > 0)
                    throw new SiteLayoutException("Purchase History showed purchases SD couldn't read.");
                break;
            }
            listed.AddRange(rows);
            var oldest = rows.Min(r => r.Date);
            // A backfill pages back past the start of its range; a check stops once a page has nothing
            // new or recent (after a few pages, so leftovers from an earlier check are picked up).
            if (from is { } f ? oldest < f : n >= MinPages && !rows.Any(Wanted) && today.DayNumber - oldest.DayNumber > Receipts.RecentDays) break;
        }

        var wanted = listed.DistinctBy(l => l.Number).Where(Wanted).ToList();
        await using var pdf = new PagePdf();
        var orders = new List<FoundOrder>();
        var left = 0;
        foreach (var l in wanted)
        {
            ct.ThrowIfCancellationRequested();
            if (orders.Count >= MaxPerRun) { left++; continue; }
            var found = await ReadDetailsAsync(page, pdf, ctx, l, ct);
            if (found is null) { left++; continue; }
            orders.Add(found);
            await Task.Delay(Pause, ct);
        }
        if (left > 0) ctx.Log.LogInformation("{Site}: {Left} purchase(s) left for the next check", SiteId, left);
        return new DocumentListing([], listed.Count > 0 ? listed.Min(l => l.Date) : null) { Orders = orders, OrdersLeft = left };
    }

    private static async Task<LwRow[]> ReadRowsAsync(IPage page) =>
        System.Text.Json.JsonSerializer.Deserialize<LwRow[]>(await page.EvaluateAsync<string>($$"""
            () => JSON.stringify([...document.querySelectorAll("{{DetailLinks}}")].map(a => {
              // The purchase's block: the smallest one around the link that has its date.
              let box = a.parentElement;
              while (box && !/Order Date:/.test(box.innerText)) box = box.parentElement;
              return { href: a.href, text: box ? box.innerText : a.innerText };
            }))
            """), JsonFile.Options) ?? [];

    private async Task<FoundOrder?> ReadDetailsAsync(IPage page, PagePdf pdf, SiteContext ctx, LwListed listed, CancellationToken ct)
    {
        try
        {
            await page.GotoAsync(listed.Href, new PageGotoOptions { WaitUntil = WaitUntilState.Load, Timeout = 60_000 });
            try
            {
                await page.GetByText("Order Summary", new PageGetByTextOptions { Exact = true })
                    .Or(page.GetByText(new System.Text.RegularExpressions.Regex("something went wrong|try again later", System.Text.RegularExpressions.RegexOptions.IgnoreCase)))
                    .First.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible, Timeout = 25_000 });
            }
            catch (TimeoutException) { }
            if (await HasSignInFormAsync(page, ct) || await HasHumanCheckAsync(page))
                throw new SiteLayoutException("Lowe's asked to sign in again (or to pass a check). Choose Sign in now.");
            if (ctx.Capture) await SaveDiagnosticsAsync(page, ctx, $"capture-order-{listed.Number}");

            var text = await BodyTextAsync(page);
            var found = LowesParsers.ParseDetails(text, listed);
            if (found is null || found.Items.Count == 0)
            {
                ctx.Log.LogWarning("{Site}: couldn't read purchase {Order}; tried again next time", SiteId, listed.Number);
                await SaveDiagnosticsAsync(page, ctx, $"order-{listed.Number}");
                return null;
            }
            if (found.Subtotal + found.Shipping - found.Discount + found.Tax != found.Total
                || found.Items.Sum(i => i.UnitPrice * i.Quantity) != found.Subtotal)
            {
                ctx.Log.LogWarning("{Site}: purchase {Order}'s items, tax and total don't add up ({Total})", SiteId, listed.Number, found.Total);
                // The text as read, beside the page: what the reader saw is what needs fixing.
                if (await SaveDiagnosticsAsync(page, ctx, $"mismatch-{listed.Number}") is { } diag)
                    await File.WriteAllTextAsync(Path.Combine(diag, "page.txt"), text, ct);
            }
            var path = Path.Combine(ctx.WorkDir, $"lowes-{listed.Number}.pdf");
            await pdf.SaveAsync(page, path, Origin);
            return found with { InvoiceTempPath = path };
        }
        catch (Exception ex) when (ex is PlaywrightException or TimeoutException)
        {
            ctx.Log.LogWarning(ex, "{Site}: purchase {Order} failed", SiteId, listed.Number);
            return null;
        }
    }
}
