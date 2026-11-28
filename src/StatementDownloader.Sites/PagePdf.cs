using Microsoft.Playwright;

namespace StatementDownloader.Sites;

/// <summary>
/// Saves a page as a PDF. Only a headless browser can print, so in a visible window (assisted
/// sign-in, or your own browser) the page is copied into a headless one and printed there.
/// </summary>
public sealed class PagePdf : IAsyncDisposable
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

    /// <summary>Prints a piece of HTML (e.g. a receipt shown in a panel) on its own.</summary>
    public async Task SaveHtmlAsync(string html, string path, string origin)
    {
        _playwright ??= await Playwright.CreateAsync();
        _headless ??= await _playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions { Headless = true });
        var page = await _headless.NewPageAsync(new BrowserNewPageOptions { JavaScriptEnabled = false });
        try
        {
            await page.SetContentAsync($"<!doctype html><html><head><meta charset=\"utf-8\"><base href=\"{origin}/\"></head><body style=\"margin:0\">{html}</body></html>",
                new PageSetContentOptions { WaitUntil = WaitUntilState.Load, Timeout = 30_000 });
            await page.PdfAsync(new PagePdfOptions { Path = path, Format = "Letter", PrintBackground = true, Margin = new() { Top = "0.5in", Bottom = "0.5in", Left = "0.5in", Right = "0.5in" } });
        }
        finally { await page.CloseAsync(); }
    }

    public async ValueTask DisposeAsync()
    {
        if (_headless is not null) await _headless.CloseAsync();
        _playwright?.Dispose();
    }
}
