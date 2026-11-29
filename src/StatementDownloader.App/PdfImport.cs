using StatementDownloader.Core;
using StatementDownloader.Sites;
using StatementDownloader.Sites.Recipes;

namespace StatementDownloader.App;

/// <summary>What importing one PDF did: <c>filed</c>, <c>already</c> (on record), or <c>refused</c>.</summary>
public sealed record PdfImportResult(string Outcome, string Message, DateOnly? Date = null, string? Path = null, bool Backfilled = false, decimal? Amount = null);

/// <summary>
/// Imports a PDF the person brought for an account (downloaded themselves, or with Claude in their
/// browser). It's read with the account's recipe, checked against the account, then filed and
/// recorded like a downloaded one.
/// </summary>
public static class PdfImport
{
    public static Task<PdfImportResult> RunAsync(AppServices s, AccountConfig account, Stream pdf, CancellationToken ct = default, TimeSpan? lockWait = null) =>
        s.Ticks.UnderRunLockAsync(() => ImportAsync(s, account, pdf, ct), lockWait ?? TimeSpan.FromMinutes(15));

    private static async Task<PdfImportResult> ImportAsync(AppServices s, AccountConfig account, Stream pdf, CancellationToken ct)
    {
        var kind = account.KindWord;
        if (account.Kind == DocumentKind.Receipt) return Refused("Receipt accounts record orders, not PDFs.");
        if (s.Sites.GetValueOrDefault(account.Site) is not IHasDocumentParser { Parser: var parser } site)
            return Refused($"SD can't read {account.Site} PDFs.");

        Directory.CreateDirectory(s.Paths.WorkDir);
        var temp = Path.Combine(s.Paths.WorkDir, $"import-{account.Id}-{Guid.NewGuid():N}.pdf");
        await using (var file = File.Create(temp)) await pdf.CopyToAsync(file, ct);
        try
        {
            ParsedDocument? parsed;
            try { parsed = parser.Parse(PdfText.Extract(temp)); }
            catch (Exception) { return Refused("That isn't a readable PDF."); }
            if (parsed is null) return Refused($"That PDF doesn't read like a {account.Site} {kind} (its text didn't match the recipe).");

            // Several accounts on one login: never file another account's document under this one.
            if (site is RecipeSiteFetcher r && !r.Recipe.Parse.IsThisAccount(parsed.AccountNumber, account.SiteOptions))
                return Refused($"That {kind} is for account …{parsed.AccountNumber}, not {account.DisplayName}.");
            if (parsed.AccountNumber is { Length: > 0 } number)
            {
                var docs = await s.Documents.GetAsync(null, ct);
                var other = Logins.Siblings(s.Config, account)
                    .FirstOrDefault(x => docs.Any(d => d.AccountId == x.Id && d.VendorAccountNumber == number)
                                         && !docs.Any(d => d.AccountId == account.Id && d.VendorAccountNumber == number));
                if (other is not null) return Refused($"That {kind} is for account …{number}, which is {other.DisplayName}'s.");
            }

            var record = await s.Ticks.ImportAsync(account, new FoundDocument
            {
                TempPath = temp,
                DocumentDate = parsed.DocumentDate,
                StatementNumber = parsed.StatementNumber,
                Amount = parsed.Amount,
                VendorAccountNumber = parsed.AccountNumber,
            }, ct);
            if (record is null)
                return new("already", $"The {kind} dated {parsed.DocumentDate:yyyy-MM-dd} is already on record.", parsed.DocumentDate);
            return new("filed", $"Filed the {kind} dated {record.DocumentDate:yyyy-MM-dd} as {record.Path}.",
                record.DocumentDate, record.Path, record.Backfilled, record.Amount);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch (IOException) { }
        }
    }

    private static PdfImportResult Refused(string message) => new("refused", message);
}
