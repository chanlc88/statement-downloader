using Microsoft.Extensions.Logging.Abstractions;
using StatementDownloader.App;
using StatementDownloader.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace StatementDownloader.Tests;

/// <summary>Accounts SD doesn't sign in to (<c>manual: true</c>): the person brings the PDFs. Made-up numbers only.</summary>
public sealed class ManualAccountTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("sd-manual-").FullName;

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    /// <summary>Two cards on one Chase login; card-a is brought by the person.</summary>
    private AppServices Services(bool manual = true)
    {
        var config = Path.Combine(_dir, "config.yaml");
        File.WriteAllText(config, $$"""
            documentsRoot: "{{_dir.Replace(Path.DirectorySeparatorChar, '/')}}/docs"
            accounts:
              - id: card-a
                site: chase
                kind: statement
                credential: env:NONE
                folder: "Card A/{year}"
                fileName: "{date:yyyyMMdd}-card-a.pdf"
                manual: {{(manual ? "true" : "false")}}
              - id: card-b
                site: chase
                kind: statement
                credential: env:NONE
                folder: "Card B"
                fileName: "{date:yyyyMMdd}-card-b.pdf"
                manual: true
            """);
        return AppServices.Build(new AppPaths(config, Path.Combine(_dir, "data")), NullLoggerFactory.Instance);
    }

    /// <summary>A one-page PDF whose text reads like a Chase card statement.</summary>
    private static byte[] Statement(string closing, string last4, string balance)
    {
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(612, 792);
        var y = 700;
        foreach (var line in new[] { "chase.com", $"Opening/Closing Date 01/01/26 - {closing}", $"Account Number: XXXX XXXX XXXX {last4}", $"New Balance ${balance}" })
        {
            page.AddText(line, 11, new UglyToad.PdfPig.Core.PdfPoint(60, y), font);
            y -= 20;
        }
        return builder.Build();
    }

    private static Task<PdfImportResult> Import(AppServices s, string id, byte[] pdf) =>
        PdfImport.RunAsync(s, s.Account(id), new MemoryStream(pdf));

    [Fact]
    public void Manual_is_read_from_the_config()
    {
        using var s = Services();
        Assert.True(s.Account("card-a").Manual);
        Assert.True(ConfigEditor.SetAccountManual(File.ReadAllText(s.Paths.ConfigFile), "card-a", false) is var off && !ConfigEditor.Check(off).Accounts[0].Manual);
    }

    [Fact]
    public async Task Imports_files_and_records_a_brought_statement()
    {
        using var s = Services();
        var r = await Import(s, "card-a", Statement("02/14/26", "1111", "123.45"));
        Assert.Equal("filed", r.Outcome);
        Assert.Equal(new DateOnly(2026, 2, 14), r.Date);
        Assert.Equal(123.45m, r.Amount);
        Assert.True(File.Exists(r.Path));
        Assert.EndsWith(Path.Combine("Card A", "2026", "20260214-card-a.pdf"), r.Path);
        var doc = Assert.Single(await s.Documents.GetAsync("card-a"));
        Assert.Equal("1111", doc.VendorAccountNumber);
        Assert.False(doc.Backfilled);

        // The same statement again: already on record, nothing added.
        Assert.Equal("already", (await Import(s, "card-a", Statement("02/14/26", "1111", "123.45"))).Outcome);
        // An older one fills a gap quietly.
        var older = await Import(s, "card-a", Statement("01/14/26", "1111", "50.00"));
        Assert.Equal("filed", older.Outcome);
        Assert.True(older.Backfilled);
        Assert.Equal(2, (await s.Documents.GetAsync("card-a")).Count);
    }

    [Fact]
    public async Task Refuses_another_cards_statement_and_unreadable_files()
    {
        using var s = Services();
        Assert.Equal("filed", (await Import(s, "card-a", Statement("02/14/26", "1111", "1.00"))).Outcome);
        // Card A's number, brought for card B (same login): refused, not filed.
        var wrong = await Import(s, "card-b", Statement("03/14/26", "1111", "2.00"));
        Assert.Equal("refused", wrong.Outcome);
        Assert.Contains("card-a", wrong.Message);
        Assert.Empty(await s.Documents.GetAsync("card-b"));

        Assert.Equal("refused", (await Import(s, "card-b", "not a pdf"u8.ToArray())).Outcome);
        Assert.Equal("refused", (await Import(s, "card-b", OtherBank())).Outcome);
    }

    private static byte[] OtherBank()
    {
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        builder.AddPage(612, 792).AddText("Some Other Bank statement 02/14/26", 11, new UglyToad.PdfPig.Core.PdfPoint(60, 700), font);
        return builder.Build();
    }

    [Fact]
    public async Task SD_never_signs_in_to_a_manual_account()
    {
        using var s = Services();
        var a = s.Account("card-a");
        await Assert.ThrowsAsync<InvalidOperationException>(() => s.Ticks.RunNowAsync(a, interactive: false));
        await Assert.ThrowsAsync<InvalidOperationException>(() => s.Ticks.FillGapsAsync(a, null, interactive: false));
    }

    [Fact]
    public async Task A_fixed_window_reminds_until_the_document_is_imported()
    {
        using var s = Services();
        var today = DateOnly.FromDateTime(DateTime.Today);
        s.Account("card-a").Schedule.DayOfMonth = $"{today.Day}-{today.Day}";

        Assert.Empty(await s.Ticks.TickAsync());
        Assert.Contains(await s.Notify.OpenIssuesAsync(), i => i.Key == TickRunner.DueIssueKey("card-a"));

        var pdf = Statement(today.ToString("MM/dd/yy", System.Globalization.CultureInfo.InvariantCulture), "1111", "9.99");
        Assert.Equal("filed", (await Import(s, "card-a", pdf)).Outcome);
        Assert.Empty(await s.Ticks.TickAsync());
        Assert.DoesNotContain(await s.Notify.OpenIssuesAsync(), i => i.Key == TickRunner.DueIssueKey("card-a"));
    }

    [Theory]
    [InlineData("15-22", 11, 16, 11, 12, false)]
    [InlineData("15-22", 11, 16, 10, 12, true)]
    [InlineData("25-5", 12, 2, 11, 22, false)]
    [InlineData("25-5", 12, 2, 10, 22, true)]
    public void Fixed_window_accepts_a_statement_dated_before_it_opens(
        string window, int month, int day, int documentMonth, int documentDay, bool expectedReminder)
    {
        var account = new AccountConfig { Manual = true, Schedule = new() { DayOfMonth = window } };
        var now = new DateTimeOffset(2026, month, day, 12, 0, 0, TimeSpan.Zero);
        var decision = SchedulePlanner.Decide(account, new(), null, new(), now, TimeZoneInfo.Utc,
            lastDocumentDate: new DateOnly(2026, documentMonth, documentDay));

        Assert.Equal(expectedReminder ? PlannedRun.FullCheck : PlannedRun.None, decision.Run);
    }

    [Fact]
    public void An_interval_reminder_is_due_after_the_last_document_plus_the_interval()
    {
        using var s = Services();
        var a = s.Account("card-a");
        a.Schedule.Every = "7d";
        var last = new DateOnly(2026, 11, 1);
        var due = new DateTimeOffset(2026, 11, 8, 0, 0, 0, TimeSpan.Zero);

        Assert.Equal(PlannedRun.None, SchedulePlanner.Decide(a, s.Config.Schedule, null, new(), due.AddMinutes(-1),
            TimeZoneInfo.Utc, lastDocumentDate: last).Run);
        var decision = SchedulePlanner.Decide(a, s.Config.Schedule, null, new(), due, TimeZoneInfo.Utc, lastDocumentDate: last);
        Assert.Equal(PlannedRun.FullCheck, decision.Run);
        Assert.Equal(new DateOnly(2026, 11, 8), decision.Expected);
    }

    [Fact]
    public async Task A_due_statement_raises_a_notice_instead_of_a_check()
    {
        using var s = Services();
        // Monthly statements, the next one due about now.
        var today = DateOnly.FromDateTime(DateTime.Today);
        for (var k = 4; k >= 1; k--)
        {
            var date = today.AddMonths(-k);
            await s.Documents.AddAsync(new DocumentRecord
            {
                AccountId = "card-a", Kind = DocumentKind.Statement, DocumentDate = date, Path = $"{date:yyyyMMdd}.pdf",
                FirstSeenUtc = new DateTimeOffset(date.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero),
            });
        }

        var reports = await s.Ticks.TickAsync();
        Assert.Empty(reports);                                   // nothing ran
        Assert.Empty(await s.Auth.GetEventsAsync("card-a"));     // and no sign-in was tried
        var due = Assert.Single(await s.Notify.OpenIssuesAsync(), i => i.Key == TickRunner.DueIssueKey("card-a"));
        Assert.Contains("SD doesn't sign in", due.Message);

        // Bringing in the new statement resolves it.
        var r = await Import(s, "card-a", Statement(today.ToString("MM/dd/yy", System.Globalization.CultureInfo.InvariantCulture), "1111", "9.99"));
        Assert.Equal("filed", r.Outcome);
        Assert.DoesNotContain(await s.Notify.OpenIssuesAsync(), i => i.Key == TickRunner.DueIssueKey("card-a"));
    }
}
