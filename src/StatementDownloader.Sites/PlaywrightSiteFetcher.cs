using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Playwright;
using StatementDownloader.Core;

namespace StatementDownloader.Sites;

/// <summary>Thrown by a site when signed in but its pages don't look as expected.</summary>
public sealed class SiteLayoutException(string message) : Exception(message);

/// <summary>
/// Shared plumbing for browser-driven sites: a persistent profile per account (so "remember
/// this device" sticks), sign-in with failure classification, assisted sign-in that waits for
/// the person, remembered-until from cookies, and diagnostics on failure.
/// </summary>
public abstract class PlaywrightSiteFetcher : ISiteFetcher
{
    public abstract string SiteId { get; }
    public abstract string DisplayName { get; }
    protected abstract string StartUrl { get; }
    /// <summary>URLs whose cookies represent the sign-in (for remembered-until).</summary>
    protected virtual IReadOnlyList<string> CookieUrls => [StartUrl];
    /// <summary>Names of the sign-in cookies; null = all persistent cookies for <see cref="CookieUrls"/>.</summary>
    protected virtual IReadOnlyCollection<string>? SignInCookieNames => null;

    protected abstract Task<bool> IsSignedInAsync(IPage page, CancellationToken ct);
    /// <summary>Waits until the page has rendered either the sign-in form or the signed-in page (script-built pages).</summary>
    protected virtual Task WaitForPageReadyAsync(IPage page, CancellationToken ct) => Task.CompletedTask;
    /// <summary>True when a username/password form is showing.</summary>
    protected abstract Task<bool> HasSignInFormAsync(IPage page, CancellationToken ct);
    /// <summary>Fills the sign-in form and, unless <paramref name="submit"/> is false, sends it.</summary>
    protected abstract Task SubmitSignInAsync(IPage page, SiteCredential credential, CancellationToken ct, bool submit = true);
    /// <summary>The documents downloaded, and the oldest date the site's list showed.</summary>
    protected sealed record DocumentListing(IReadOnlyList<FoundDocument> Documents, DateOnly? OldestListed)
    {
        /// <summary>Receipt sites: the orders read, and how many listed ones are left for next time.</summary>
        public IReadOnlyList<FoundOrder> Orders { get; init; } = [];
        public int OrdersLeft { get; init; }
    }
    protected abstract Task<DocumentListing> DownloadNewDocumentsAsync(IPage page, IBrowserContext browser, SiteContext ctx, CancellationToken ct);

    /// <summary>The site refuses unattended browsers; only visit it in a visible window with the person present.</summary>
    protected virtual bool AttendedOnly => false;
    /// <summary>
    /// Sign-in happens in a regular browser window (Edge or Chrome, with its own profile) that the
    /// person signs in to; the app connects to it afterwards. For sites whose bot check refuses
    /// automated browsers even with the person present. Implies <see cref="AttendedOnly"/>.
    /// </summary>
    protected virtual bool YourBrowser => false;
    /// <summary>
    /// With <see cref="AttendedOnly"/> or <see cref="YourBrowser"/>: scheduled checks open the visible
    /// window by themselves and sign in once. If a human check doesn't pass, a code is asked for, or
    /// the sign-in fails, they stop and ask the person.
    /// </summary>
    protected virtual bool Unattended => false;
    /// <summary>
    /// False for sites that react badly to a password typed by an unattended browser (Amazon asks
    /// for a password reset): a scheduled check uses the remembered sign-in, and when the site wants
    /// the password again it asks the person instead of typing it.
    /// </summary>
    protected virtual bool TypesPasswordUnattended => true;
    private bool VisibleOnly => AttendedOnly || YourBrowser;
    public bool NeedsPerson => VisibleOnly && !Unattended;
    public bool OpensWindow => VisibleOnly && Unattended;
    public virtual bool EmailsCode => false;
    public virtual bool QuietMonths => false;
    public virtual DocumentIdentity? Identify(string path) => null;

    public async Task<SiteResult> RunAsync(SiteContext ctx, CancellationToken ct = default)
    {
        // Don't keep knocking on a site that blocks unattended browsers: ask the person instead.
        if (NeedsPerson && !ctx.Interactive)
            return SiteResult.AuthFailed(AuthFailureReason.AttendedOnly, null);

        using var playwright = await Playwright.CreateAsync();
        Directory.CreateDirectory(ctx.ProfileDir);
        BrowserSession session;
        try
        {
            session = YourBrowser
                ? await BrowserSession.YoursAsync(playwright, ctx.ProfileDir, StartUrl, keepOpen: ctx.SharedLogin, ct)
                : await BrowserSession.AutomatedAsync(playwright, ctx.ProfileDir, headless: !ctx.Interactive && !VisibleOnly);
        }
        catch (Exception ex) when (ex is PlaywrightException or TimeoutException or InvalidOperationException)
        {
            return SiteResult.AuthFailed(AuthFailureReason.SiteUnavailable, ex.Message);
        }
        await using var _ = session;
        var browser = session.Context;
        var page = session.Page;

        try
        {
            // "Load", not "NetworkIdle": chat widgets and analytics keep many sites from ever going idle.
            // Your own browser was opened on the start page already; reloading would restart its bot check.
            if (!YourBrowser) await page.GotoAsync(StartUrl, new PageGotoOptions { WaitUntil = WaitUntilState.Load, Timeout = 60_000 });
            await SettleAsync(page);
            await WaitForPageReadyAsync(page, ct);
        }
        catch (Exception ex) when (ex is PlaywrightException or TimeoutException)
        {
            if (ctx.Interactive && page.IsClosed) return SiteResult.AuthFailed(AuthFailureReason.AssistAbandoned, "The browser window was closed.");
            return SiteResult.AuthFailed(AuthFailureReason.SiteUnavailable, ex.Message, await SaveDiagnosticsAsync(page, ctx, "unreachable"));
        }

        var signIn = await SignInAsync(page, ctx, ct);
        if (signIn is not null) return signIn;

        var remembered = await RememberedUntilAsync(browser);
        if (ctx.Capture) await SaveDiagnosticsAsync(page, ctx, "capture-signed-in");
        if (ctx.SignInOnly) return new SiteResult { SignedIn = true, RememberedUntilUtc = remembered };

        try
        {
            var listing = await DownloadNewDocumentsAsync(page, browser, ctx, ct);
            return new SiteResult { SignedIn = true, RememberedUntilUtc = remembered, Documents = listing.Documents, OldestListed = listing.OldestListed, Orders = listing.Orders, OrdersLeft = listing.OrdersLeft };
        }
        catch (Exception ex) when (ex is SiteLayoutException or PlaywrightException or TimeoutException)
        {
            // The window went away (closed by the person, or the browser restarted itself): nothing
            // is wrong with the site, the check just didn't finish.
            if (ctx.Interactive && page.IsClosed)
                return SiteResult.AuthFailed(AuthFailureReason.AssistAbandoned, "The browser window was closed before the check finished.");
            ctx.Log.LogWarning(ex, "{Site}: signed in but getting documents failed", SiteId);
            return new SiteResult { SignedIn = true, RememberedUntilUtc = remembered, DocumentError = ex.Message, DiagnosticsPath = await SaveDiagnosticsAsync(page, ctx, "documents") };
        }
    }

    /// <summary>Returns null when signed in, otherwise the failure.</summary>
    private async Task<SiteResult?> SignInAsync(IPage page, SiteContext ctx, CancellationToken ct)
    {
        if (await IsSignedInAsync(page, ct)) return null;
        if (!ctx.Interactive && !TypesPasswordUnattended && await HasSignInFormAsync(page, ct))
            return SiteResult.AuthFailed(AuthFailureReason.SessionExpired,
                "The site wants the password again. SD only types it with you there.", await SaveDiagnosticsAsync(page, ctx, "sign-in"));

        // Sign in once by itself. A human check on the form often passes on its own in a regular
        // browser: wait a little for that. If it doesn't, and someone is there, fill the form and
        // leave the check and the sign-in click to them (sending it would only fail the check).
        // After this one attempt the form is never sent again, so a failing sign-in can't loop.
        var personSubmits = false;
        var signInSent = DateTimeOffset.Now;
        if (await HasSignInFormAsync(page, ct))
        {
            var checkPending = await HasHumanCheckAsync(page) && !await HumanCheckPassesAsync(page, TimeSpan.FromSeconds(15), ct);
            // Nobody there to pass it: sending the form would only fail the check. Ask the person.
            if (checkPending && !ctx.Interactive)
                return SiteResult.AuthFailed(AuthFailureReason.Captcha, "The human check didn't pass by itself.", await SaveDiagnosticsAsync(page, ctx, "sign-in"));
            personSubmits = checkPending;
            // Mapping a site: keep the form as it was before anything was typed (no password in it).
            if (ctx.Capture) await SaveDiagnosticsAsync(page, ctx, "capture-sign-in-form");
            await SubmitSignInAsync(page, ctx.Credential, ct, submit: !personSubmits);
            if (!personSubmits)
            {
                await SettleAsync(page);
                await WaitForSignedInAsync(page, TimeSpan.FromSeconds(20), ct);
                if (await IsSignedInAsync(page, ct)) return null;
                if (await EnterEmailedCodeAsync(page, ctx, signInSent, TimeSpan.FromSeconds(10), ct))
                {
                    await SettleAsync(page);
                    await WaitForSignedInAsync(page, TimeSpan.FromSeconds(30), ct);
                    if (await IsSignedInAsync(page, ct)) return null;
                }
            }
        }
        var codeTried = !personSubmits;

        if (!ctx.Interactive)
        {
            var reason = await ClassifyAsync(page, ct);
            return SiteResult.AuthFailed(reason, null, await SaveDiagnosticsAsync(page, ctx, "sign-in"));
        }

        // Assisted: the person finishes whatever the site asks (code, CAPTCHA, remember me).
        ctx.Log.LogInformation("{Site}: waiting up to {Minutes} minutes for the person to finish signing in", SiteId, ctx.AssistTimeout.TotalMinutes);
        var deadline = DateTime.UtcNow + ctx.AssistTimeout;
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (page.IsClosed) return SiteResult.AuthFailed(AuthFailureReason.AssistAbandoned, "The browser window was closed.");
            try
            {
                if (await IsSignedInAsync(page, ct)) return null;
                // The person sent the form and the site now asks for its emailed code: fetch it once.
                if (!codeTried && await EnterEmailedCodeAsync(page, ctx, signInSent, TimeSpan.Zero, ct)) codeTried = true;
                // If the site returned to a clean sign-in form, fill it again for the person, who
                // signs in (sending it again here could loop on a check that keeps failing).
                if (await HasSignInFormAsync(page, ct) && await PasswordFieldEmptyAsync(page))
                    await SubmitSignInAsync(page, ctx.Credential, ct, submit: false);
            }
            catch (PlaywrightException) when (page.IsClosed)
            {
                return SiteResult.AuthFailed(AuthFailureReason.AssistAbandoned, "The browser window was closed.");
            }
            catch (PlaywrightException) { /* page navigating; try again */ }
            await Task.Delay(2000, ct);
        }
        return SiteResult.AuthFailed(AuthFailureReason.AssistAbandoned, $"Not signed in after {ctx.AssistTimeout.TotalMinutes:0} minutes.", await SaveDiagnosticsAsync(page, ctx, "assist-timeout"));
    }

    /// <summary>
    /// When the site asks for a code it emailed, reads it from the configured mailbox and enters it.
    /// False when the site has no emailed code, no mailbox is set up, the page doesn't ask within
    /// <paramref name="appear"/>, or the email doesn't come — the person can then enter it.
    /// </summary>
    protected virtual Task<bool> EnterEmailedCodeAsync(IPage page, SiteContext ctx, DateTimeOffset since, TimeSpan appear, CancellationToken ct) =>
        Task.FromResult(false);

    /// <summary>Polls the signed-in check for a while (sites that redirect a few times after sign-in).</summary>
    private async Task WaitForSignedInAsync(IPage page, TimeSpan max, CancellationToken ct)
    {
        var until = DateTime.UtcNow + max;
        while (DateTime.UtcNow < until)
        {
            try { if (await IsSignedInAsync(page, ct)) return; }
            catch (PlaywrightException) { /* navigating */ }
            await Task.Delay(1000, ct);
        }
    }

    /// <summary>A CAPTCHA or "verify you are human" check on the page (or in one of its frames).</summary>
    protected static async Task<bool> HasHumanCheckAsync(IPage page)
    {
        try
        {
            if (await page.Locator(CaptchaSelector).CountAsync() > 0) return true;
            if (page.Frames.Any(f => IsBotWallUrl(f.Url) || f.Url.Contains("turnstile", StringComparison.OrdinalIgnoreCase))) return true;
            return IsBotWallText(await BodyTextAsync(page));
        }
        catch (PlaywrightException) { return false; }
    }

    /// <summary>
    /// Waits for a human check to pass by itself: its widget fills in its response token (Auth0
    /// sign-in pages keep it in a hidden "captcha" field).
    /// </summary>
    private static async Task<bool> HumanCheckPassesAsync(IPage page, TimeSpan max, CancellationToken ct)
    {
        var until = DateTime.UtcNow + max;
        while (DateTime.UtcNow < until)
        {
            try
            {
                if (await page.EvaluateAsync<bool>(
                        "() => [...document.querySelectorAll('[name=\"cf-turnstile-response\"],[name=\"g-recaptcha-response\"],[name=\"h-captcha-response\"],input[type=hidden][name=\"captcha\"]')].some(e => e.value)"))
                    return true;
            }
            catch (PlaywrightException) { /* navigating */ }
            await Task.Delay(1000, ct);
        }
        return false;
    }

    private const string CaptchaSelector = "iframe[src*='recaptcha'], iframe[src*='hcaptcha'], iframe[src*='turnstile'], .g-recaptcha, .cf-turnstile, [data-sitekey]";

    /// <summary>Works out why an unattended sign-in didn't succeed.</summary>
    protected virtual async Task<AuthFailureReason> ClassifyAsync(IPage page, CancellationToken ct)
    {
        var captcha = await page.Locator(CaptchaSelector).CountAsync();
        if (captcha > 0) return AuthFailureReason.Captcha;
        // Bot walls (Imperva/Incapsula, Cloudflare, Akamai…) often put the CAPTCHA in a nested frame.
        if (page.Frames.Any(f => IsBotWallUrl(f.Url))) return AuthFailureReason.Captcha;

        var text = await BodyTextAsync(page);
        if (IsBotWallText(text)) return AuthFailureReason.Captcha;
        // The site wants a new password before anyone signs in: the person changes it (and the saved login).
        if (Regex.IsMatch(text, @"Password reset required|set a new password|reset your password to continue", RegexOptions.IgnoreCase))
            return AuthFailureReason.PasswordRejected;
        if (Regex.IsMatch(text, @"verification code|security code|one[- ]time (pass)?code|passcode|we (sent|texted)|enter the code|two[- ]step|2fa|multi[- ]factor", RegexOptions.IgnoreCase))
            return AuthFailureReason.VerificationCode;
        if (await HasSignInFormAsync(page, ct) &&
            Regex.IsMatch(text, @"invalid|incorrect|not (be )?recogni[sz]ed|does not match|unable to (log|sign) ?in|failed", RegexOptions.IgnoreCase))
            return AuthFailureReason.PasswordRejected;
        if (await HasSignInFormAsync(page, ct)) return AuthFailureReason.SessionExpired;
        return AuthFailureReason.SiteChanged;
    }

    /// <summary>A frame URL that belongs to a bot-check service rather than the site.</summary>
    public static bool IsBotWallUrl(string url) =>
        Regex.IsMatch(url, @"_Incapsula_Resource|hcaptcha\.com|recaptcha|challenges\.cloudflare\.com|/cdn-cgi/challenge-platform|captcha-delivery\.com|perimeterx|px-captcha", RegexOptions.IgnoreCase);

    /// <summary>Page text of a bot-check interstitial ("Additional security check is required", "Just a moment…").</summary>
    public static bool IsBotWallText(string text) =>
        Regex.IsMatch(text, @"Incapsula incident|Additional security check is required|verify (that )?you are (a )?human|I am human|Checking (if the site connection is secure|your browser)|Just a moment\.\.\.|Press (and|&) hold|Access Denied.{0,200}Reference #", RegexOptions.IgnoreCase | RegexOptions.Singleline);

    protected static async Task<string> BodyTextAsync(IPage page)
    {
        try { return await page.InnerTextAsync("body", new PageInnerTextOptions { Timeout = 5000 }); }
        catch (PlaywrightException) { return ""; }
    }

    protected static async Task SettleAsync(IPage page)
    {
        try { await page.WaitForLoadStateAsync(LoadState.NetworkIdle, new PageWaitForLoadStateOptions { Timeout = 10_000 }); }
        catch (TimeoutException) { }
    }

    private static async Task<bool> PasswordFieldEmptyAsync(IPage page)
    {
        var field = page.Locator("input[type=password]").First;
        return await field.CountAsync() > 0 && string.IsNullOrEmpty(await field.InputValueAsync(new LocatorInputValueOptions { Timeout = 2000 }));
    }

    private async Task<DateTimeOffset?> RememberedUntilAsync(IBrowserContext browser)
    {
        var cookies = await browser.CookiesAsync(CookieUrls);
        var expiries = cookies
            .Where(c => c.Expires > 0 && (SignInCookieNames is null || SignInCookieNames.Contains(c.Name)))
            .Select(c => DateTimeOffset.FromUnixTimeSeconds((long)c.Expires))
            .ToList();
        // No persistent sign-in cookie means the session ends with the browser: remembered for ~0.
        return expiries.Count == 0 ? null : expiries.Max();
    }

    /// <summary>Downloads a URL with the browser's cookies. Returns null if it isn't a PDF.</summary>
    protected static async Task<string?> DownloadPdfAsync(IBrowserContext browser, string url, string workDir, string name)
    {
        var resp = await browser.APIRequest.GetAsync(url);
        if (!resp.Ok) return null;
        var bytes = await resp.BodyAsync();
        if (!PdfText.LooksLikePdf(bytes)) return null;
        var path = Path.Combine(workDir, name);
        await File.WriteAllBytesAsync(path, bytes);
        return path;
    }

    /// <summary>Clicks something that triggers a file download and saves it.</summary>
    /// <param name="confirm">Clicked after <paramref name="target"/> when that opens a dialog whose button starts the download.</param>
    /// <param name="settle">How long to wait between the two clicks, for the chosen document to load.</param>
    protected static async Task<string?> DownloadByClickAsync(IPage page, ILocator target, string workDir, string name, string? confirm = null, TimeSpan? settle = null)
    {
        var download = await page.RunAndWaitForDownloadAsync(async () =>
        {
            await target.ClickAsync();
            if (settle is { } wait) await Task.Delay(wait);
            if (confirm is not null) await page.Locator(confirm).First.ClickAsync(new LocatorClickOptions { Timeout = 15_000 });
        }, new PageRunAndWaitForDownloadOptions { Timeout = 60_000 });
        var path = Path.Combine(workDir, name);
        await download.SaveAsAsync(path);
        return PdfText.LooksLikePdf(await File.ReadAllBytesAsync(path)) ? path : null;
    }

    /// <summary>
    /// Clicks something that opens the PDF in a new window and saves it. Handles a window that
    /// downloads, one pointed at a normal URL, and one pointed at a <c>blob:</c> URL made by the page.
    /// A window that first shows a "retrieving your document" page is watched until it moves on to the PDF.
    /// </summary>
    /// <param name="headers">Sent with the page's own request for the PDF; see <c>documents.requestHeaders</c>.</param>
    protected static async Task<string?> DownloadByPopupAsync(IPage page, IBrowserContext browser, ILocator target, string workDir, string name,
        IReadOnlyDictionary<string, string>? headers = null)
    {
        var path = Path.Combine(workDir, name);
        var popup = await page.RunAndWaitForPopupAsync(() => target.ClickAsync(), new PageRunAndWaitForPopupOptions { Timeout = 60_000 });
        var downloaded = new TaskCompletionSource<IDownload>(TaskCreationOptions.RunContinuationsAsynchronously);
        popup.Download += (_, dl) => downloaded.TrySetResult(dl);
        try
        {
            // The page usually opens an empty window first and points it at the PDF once it's fetched.
            var deadline = DateTime.UtcNow.AddSeconds(60);
            string? tried = null;
            while (true)
            {
                while (!downloaded.Task.IsCompleted && (popup.Url is "" or "about:blank" || popup.Url == tried))
                {
                    if (DateTime.UtcNow >= deadline) return null;
                    await Task.Delay(500);
                }
                if (downloaded.Task.IsCompleted) { await (await downloaded.Task).SaveAsAsync(path); break; }
                // A blob URL can be read from the page that made it.
                if (popup.Url.StartsWith("blob:", StringComparison.Ordinal))
                {
                    await File.WriteAllBytesAsync(path, await FetchInPageAsync(page, popup.Url) ?? []);
                    break;
                }
                if (!popup.Url.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return null;
                tried = popup.Url;
                // Ask the page that opened the window first: in a browser the person signed in to, its
                // own request carries the site's cookies, plus any headers the recipe names (SmartHub's
                // bill links need the token its script adds to its calls).
                if (await FetchInPageAsync(page, tried, headers) is { } bytes && PdfText.LooksLikePdf(bytes))
                {
                    await File.WriteAllBytesAsync(path, bytes);
                    break;
                }
                if (await DownloadPdfAsync(browser, tried, workDir, name) is { } saved) return saved;
                // Not a PDF: a page that fetches the document and then moves the window on to it
                // (Merrill's "Retrieving Data..."). Wait for the window's next address.
            }
        }
        finally { await popup.CloseAsync(); }
        return PdfText.LooksLikePdf(await File.ReadAllBytesAsync(path)) ? path : null;
    }

    /// <summary>Fetches a URL from inside the page, with its cookies; null when the page can't (e.g. another site's URL).</summary>
    private static async Task<byte[]?> FetchInPageAsync(IPage page, string url, IReadOnlyDictionary<string, string>? headers = null)
    {
        try
        {
            // Header values may name local storage: {localStorage:key} or {localStorage:key.field} for a JSON value's field.
            var base64 = await page.EvaluateAsync<string?>(
                """
                async ([url, templates]) => {
                  // Keys may contain dots themselves: the longest leading part that is a key, then a JSON path.
                  const fromStorage = ref => {
                    const parts = ref.split('.');
                    for (let i = parts.length; i > 0; i--) {
                      const raw = localStorage.getItem(parts.slice(0, i).join('.'));
                      if (raw === null) continue;
                      if (i === parts.length) return raw;
                      try { let v = JSON.parse(raw); for (const p of parts.slice(i)) v = v?.[p]; return v == null ? '' : String(v); }
                      catch { return ''; }
                    }
                    return '';
                  };
                  const headers = {};
                  for (const [k, t] of Object.entries(templates)) headers[k] = t.replace(/\{localStorage:([^}]+)\}/g, (_, ref) => fromStorage(ref));
                  const r = await fetch(url, { credentials: 'include', headers });
                  if (!r.ok) return null;
                  const b = await r.blob();
                  return await new Promise(res => { const f = new FileReader(); f.onload = () => res(String(f.result).split(',')[1] ?? ''); f.readAsDataURL(b); });
                }
                """,
                new object[] { url, headers ?? new Dictionary<string, string>() });
            return base64 is null ? null : Convert.FromBase64String(base64);
        }
        catch (PlaywrightException) { return null; }
    }

    /// <summary>Saves a screenshot and the page HTML (no passwords: typed values aren't in the HTML).</summary>
    protected async Task<string?> SaveDiagnosticsAsync(IPage page, SiteContext ctx, string label)
    {
        try
        {
            var dir = Path.Combine(ctx.DiagnosticsDir, DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + label);
            Directory.CreateDirectory(dir);
            await page.ScreenshotAsync(new PageScreenshotOptions { Path = Path.Combine(dir, "page.png"), FullPage = true });
            await File.WriteAllTextAsync(Path.Combine(dir, "page.html"), await page.ContentAsync());
            await File.WriteAllTextAsync(Path.Combine(dir, "url.txt"), page.Url);
            return dir;
        }
        catch (Exception ex) when (ex is PlaywrightException or IOException)
        {
            ctx.Log.LogDebug(ex, "Could not save diagnostics");
            return null;
        }
    }
}
