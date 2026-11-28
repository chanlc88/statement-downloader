using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using StatementDownloader.Core;

namespace StatementDownloader.Sites;

/// <summary>
/// Mapping a new site: opens a regular browser window with the account's profile and saves a
/// snapshot (HTML, text, screenshot, address) of each page the person visits, until they close the
/// window. The person signs in and clicks through; SD fills the login into a sign-in form it sees
/// but never sends it. The snapshots stay on this computer, in the account's diagnostics folder.
/// </summary>
public static class PageRecorder
{
    private const int MaxSnapshots = 300;
    private static readonly TimeSpan Poll = TimeSpan.FromSeconds(3);

    private const string UserField = ":is(input[type=email], input[autocomplete=username], input[name*=user i], input[name*=email i], input[id*=user i], input[id*=email i], input[name*=login i]):not([type=hidden]):not([type=password]):visible";
    private const string PasswordField = "input[type=password]:visible";

    /// <returns>The number of pages saved.</returns>
    public static async Task<int> RecordAsync(string profileDir, string url, string outDir, SiteCredential? credential, TimeSpan max, Action<string> log, CancellationToken ct = default)
    {
        Directory.CreateDirectory(outDir);
        using var playwright = await Playwright.CreateAsync();
        await using var session = await BrowserSession.YoursAsync(playwright, profileDir, url, keepOpen: false, ct);
        var context = session.Context;
        var seen = new Dictionary<IPage, (string Url, int Length, string Hash)>();
        var count = 0;
        var deadline = DateTime.UtcNow + max;

        while (DateTime.UtcNow < deadline && count < MaxSnapshots)
        {
            ct.ThrowIfCancellationRequested();
            if (context.Browser is { IsConnected: false }) break;
            var pages = context.Pages.Where(p => !p.IsClosed && p.Url.StartsWith("http", StringComparison.OrdinalIgnoreCase)).ToList();
            if (context.Pages.All(p => p.IsClosed) || context.Pages.Count == 0) break;
            foreach (var page in pages)
            {
                try
                {
                    if (credential is not null) await FillSignInAsync(page, credential);
                    var text = await page.EvaluateAsync<string>("() => document.body ? document.body.innerText : ''");
                    var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..12];
                    var changed = !seen.TryGetValue(page, out var last) || last.Url != page.Url
                        // Same address, different content (a receipt opened in a panel): a real change, not a ticking clock.
                        || last.Hash != hash && Math.Abs(text.Length - last.Length) > Math.Max(200, last.Length / 10);
                    if (!changed) continue;
                    seen[page] = (page.Url, text.Length, hash);
                    await Task.Delay(1500, ct);   // let it finish drawing
                    if (page.IsClosed) continue;
                    count++;
                    var dir = Path.Combine(outDir, $"{count:000}-{Slug(page.Url)}");
                    Directory.CreateDirectory(dir);
                    await File.WriteAllTextAsync(Path.Combine(dir, "url.txt"), page.Url, ct);
                    await File.WriteAllTextAsync(Path.Combine(dir, "page.html"), await page.ContentAsync(), ct);
                    await File.WriteAllTextAsync(Path.Combine(dir, "page.txt"), await page.EvaluateAsync<string>("() => document.body ? document.body.innerText : ''"), ct);
                    try { await page.ScreenshotAsync(new PageScreenshotOptions { Path = Path.Combine(dir, "page.png"), FullPage = true, Timeout = 15_000 }); }
                    catch (Exception ex) when (ex is PlaywrightException or TimeoutException) { /* the text and HTML are enough */ }
                    log($"Saved page {count}: {Shorten(page.Url)}");
                }
                catch (PlaywrightException) { /* navigating, or closed: next round */ }
            }
            await Task.Delay(Poll, ct);
        }
        return count;
    }

    /// <summary>Fills the login into a sign-in form that's showing and empty. Never sends it: the person does.</summary>
    private static async Task FillSignInAsync(IPage page, SiteCredential credential)
    {
        var password = page.Locator(PasswordField).First;
        var user = page.Locator(UserField).First;
        if (await user.IsVisibleAsync() && string.IsNullOrEmpty(await user.InputValueAsync(new LocatorInputValueOptions { Timeout = 1000 })))
            await user.FillAsync(credential.Username, new LocatorFillOptions { Timeout = 2000 });
        if (await password.IsVisibleAsync() && string.IsNullOrEmpty(await password.InputValueAsync(new LocatorInputValueOptions { Timeout = 1000 })))
            await password.FillAsync(credential.Password, new LocatorFillOptions { Timeout = 2000 });
    }

    private static string Slug(string url)
    {
        var u = new Uri(url);
        var s = Regex.Replace(u.Host.Replace("www.", "") + u.AbsolutePath, "[^A-Za-z0-9]+", "-").Trim('-');
        return s.Length > 60 ? s[..60] : s;
    }

    private static string Shorten(string url) => url.Length > 100 ? url[..100] + "…" : url;
}
