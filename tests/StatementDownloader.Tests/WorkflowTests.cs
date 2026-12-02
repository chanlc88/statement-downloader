using Microsoft.Extensions.Logging.Abstractions;
using StatementDownloader.App;
using StatementDownloader.Core;

namespace StatementDownloader.Tests;

/// <summary>Approval, action identity and the shared run lock, through the real services.</summary>
public sealed class WorkflowTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("sd-flow-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    /// <summary>An action that prints a line naming itself, so its result says which one ran.</summary>
    private static string Echo(string text, string? id = null)
    {
        var (command, args) = OperatingSystem.IsWindows() ? ("cmd", $"/c echo {text}") : ("sh", $"-c \"echo {text}\"");
        return $"""
                  - type: run-command
            {(id is null ? "" : $"        id: {id}\n")}        command: {command}
                    args: '{args}'

            """;
    }

    /// <summary>Services over a shared data folder, with the given actions configured (config can change between calls).</summary>
    private AppServices Services(params string[] actions)
    {
        var config = Path.Combine(_dir, "config.yaml");
        File.WriteAllText(config, $$"""
            documentsRoot: "{{_dir.Replace(Path.DirectorySeparatorChar, '/')}}/docs"
            accounts:
              - id: water
                site: dekalb-water
                credential: env:NONE
                folder: Bills
                fileName: "{date:yyyy-MM-dd}-Water.pdf"
                actions:

            """ + string.Concat(actions));
        return AppServices.Build(new AppPaths(config, Path.Combine(_dir, "data")), NullLoggerFactory.Instance);
    }

    private static async Task<DocumentRecord> AddDoc(AppServices s, ReviewState review = ReviewState.None, DateTimeOffset? seen = null, params ActionRecord[] done)
    {
        var doc = new DocumentRecord
        {
            AccountId = "water", DocumentDate = new(2026, 11, 18), Amount = 73.21m, Path = "bill.pdf",
            Review = review, FirstSeenUtc = seen ?? DateTimeOffset.UtcNow, Actions = [.. done],
        };
        await s.Documents.AddAsync(doc);
        return doc;
    }

    private static async Task<DocumentRecord> Reload(AppServices s, DocumentRecord doc) => (await s.Documents.GetAsync("water")).Single(d => d.Id == doc.Id);

    [Fact]
    public async Task New_action_runs_on_the_first_import_after_it_is_configured()
    {
        using var s = Services(Echo("existing", "existing"));
        var account = s.Account("water");
        var prior = await AddDoc(s);
        await s.Actions.RunPendingAsync(account);

        using var changed = Services(Echo("existing", "existing"), Echo("added", "added"));
        var temp = Path.Combine(_dir, "incoming.pdf");
        await File.WriteAllTextAsync(temp, "new statement");
        var result = await changed.Ticks.UnderRunLockAsync(() => changed.Ticks.ImportAsync(changed.Account("water"),
            new FoundDocument { TempPath = temp, DocumentDate = prior.DocumentDate.AddMonths(1) }), TimeSpan.Zero);

        Assert.NotNull(result);
        Assert.DoesNotContain((await Reload(changed, prior)).Actions, a => a.Key == "id:added");
        var added = Assert.Single((await Reload(changed, result)).Actions, a => a.Key == "id:added");
        Assert.True(added.Succeeded);
    }

    // ---- approval goes through the run lock

    [Fact]
    public async Task Approving_runs_the_actions_once()
    {
        var s = Services(Echo("recorded {amount}"));
        var doc = await AddDoc(s, ReviewState.Pending);
        Assert.Equal(0, await s.Ticks.ReviewAsync(doc.Id, approve: true));
        var after = await Reload(s, doc);
        Assert.Equal(ReviewState.Approved, after.Review);
        Assert.Equal("recorded 73.21", Assert.Single(after.Actions).Summary);
        // A second approval finds nothing waiting and runs nothing.
        Assert.Null(await s.Ticks.ReviewAsync(doc.Id, approve: true));
        Assert.Equal(1, Assert.Single((await Reload(s, doc)).Actions).Attempts);
    }

    [Fact]
    public async Task Rejecting_runs_nothing()
    {
        var s = Services(Echo("recorded"));
        var doc = await AddDoc(s, ReviewState.Pending);
        Assert.Equal(0, await s.Ticks.ReviewAsync(doc.Id, approve: false));
        var after = await Reload(s, doc);
        Assert.Equal(ReviewState.Rejected, after.Review);
        Assert.Empty(after.Actions);
    }

    [Fact]
    public async Task Approval_waits_for_a_running_check()
    {
        var s = Services(Echo("recorded"));
        var doc = await AddDoc(s, ReviewState.Pending);
        // Another run (scheduled, Check now, or another process) holds the run lock.
        using (new FileStream(s.Paths.File("run.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            await Assert.ThrowsAsync<InvalidOperationException>(() => s.Ticks.ReviewAsync(doc.Id, approve: true, lockWait: TimeSpan.Zero));
        var after = await Reload(s, doc);
        Assert.Equal(ReviewState.Pending, after.Review);
        Assert.Empty(after.Actions);
    }

    [Fact]
    public async Task History_import_waits_for_a_running_check()
    {
        var s = Services(Echo("recorded"));
        using (new FileStream(s.Paths.File("run.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            await Assert.ThrowsAsync<InvalidOperationException>(() => HistoryImport.RunAsync(s, s.Account("water"), lockWait: TimeSpan.Zero));
        // Once the check is done, the import runs.
        Assert.Equal((0, 0, 0), await HistoryImport.RunAsync(s, s.Account("water"), lockWait: TimeSpan.Zero));
    }

    [Fact]
    public async Task History_import_corrects_a_moved_and_misdated_import()
    {
        var s = Services(Echo("recorded"));
        var file = Path.Combine(_dir, "docs", "Bills", "2023-04-13-Water.pdf");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        await File.WriteAllTextAsync(file, "not a real pdf");
        var doc = new DocumentRecord
        {
            AccountId = "water", DocumentDate = new(2026, 4, 13), Imported = true,
            Path = Path.Combine(_dir, "docs", "old name.pdf"), Sha256 = await DocumentFiler.HashAsync(file),
        };
        await s.Documents.AddAsync(doc);

        Assert.Equal((0, 0, 1), await HistoryImport.RunAsync(s, s.Account("water")));
        var after = await Reload(s, doc);
        Assert.Equal((new DateOnly(2023, 4, 13), file), (after.DocumentDate, Path.GetFullPath(after.Path)));
        // Nothing left to correct the second time.
        Assert.Equal((0, 1, 0), await HistoryImport.RunAsync(s, s.Account("water")));
    }

    [Fact]
    public async Task History_import_keeps_a_downloaded_statement_date_but_follows_its_move()
    {
        var s = Services(Echo("recorded"));
        var file = Path.Combine(_dir, "docs", "Bills", "2026-05-01-Water.pdf");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        await File.WriteAllTextAsync(file, "not a real pdf");
        var doc = new DocumentRecord
        {
            AccountId = "water", DocumentDate = new(2026, 4, 30),
            Path = Path.Combine(_dir, "docs", "gone.pdf"), Sha256 = await DocumentFiler.HashAsync(file),
        };
        await s.Documents.AddAsync(doc);

        Assert.Equal((0, 0, 1), await HistoryImport.RunAsync(s, s.Account("water")));
        var after = await Reload(s, doc);
        Assert.Equal((new DateOnly(2026, 4, 30), file), (after.DocumentDate, Path.GetFullPath(after.Path)));
    }

    [Fact]
    public async Task History_import_follows_a_misnamed_file_moved_onto_a_wrong_copy()
    {
        var s = Services(Echo("recorded"));
        var bills = Path.Combine(_dir, "docs", "Bills");
        Directory.CreateDirectory(bills);
        // "June" held a copy of September; the real June was misnamed as April and is now moved onto June.
        var june = Path.Combine(bills, "2026-06-20-Water.pdf");
        await File.WriteAllTextAsync(june, "june statement");
        var wrongCopy = new DocumentRecord { AccountId = "water", DocumentDate = new(2026, 9, 20), Imported = true, Path = june, Sha256 = "september" };
        var real = new DocumentRecord
        {
            AccountId = "water", DocumentDate = new(2026, 6, 20), Imported = true,
            Path = Path.Combine(bills, "2026-04-20-Water.pdf"), Sha256 = await DocumentFiler.HashAsync(june),
        };
        await s.Documents.AddAsync(wrongCopy);
        await s.Documents.AddAsync(real);

        Assert.Equal((0, 0, 2), await HistoryImport.RunAsync(s, s.Account("water")));
        var left = Assert.Single(await s.Documents.GetAsync("water"));
        Assert.Equal((real.Id, new DateOnly(2026, 6, 20), june), (left.Id, left.DocumentDate, Path.GetFullPath(left.Path)));
    }

    // ---- a re-download of a statement already in the folder

    private (DocumentFiler Filer, AccountConfig Account, string Target, FoundDocument Download) Regenerated(decimal amount)
    {
        var account = new AccountConfig { Id = "bank", Folder = "Bank", FileName = "eStmt_{date:yyyy-MM-dd}.pdf" };
        var target = Path.Combine(_dir, "docs", "Bank", "eStmt_2026-07-10.pdf");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.WriteAllText(target, "the statement as saved before");
        var temp = Path.Combine(_dir, "download.pdf");
        File.WriteAllText(temp, "the same statement, regenerated");
        return (new DocumentFiler(Path.Combine(_dir, "docs")), account, target,
            new FoundDocument { TempPath = temp, DocumentDate = new(2026, 7, 10), Amount = amount });
    }

    private static DocumentIdentity? OnDisk(string _) => new(new(2026, 7, 10), null, 6452.41m);

    [Fact]
    public async Task Same_statement_already_in_the_folder_is_not_saved_again()
    {
        var (filer, account, target, download) = Regenerated(6452.41m);
        var filed = await filer.FileAsync(account, download, identify: OnDisk);
        Assert.Equal(FileOutcome.AlreadyOnDisk, filed.Outcome);
        Assert.Equal(target, filed.Path);
        Assert.Equal(await DocumentFiler.HashAsync(target), filed.Sha256);
        Assert.Equal("the statement as saved before", File.ReadAllText(target));
        Assert.False(File.Exists(download.TempPath));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(target)!));
    }

    [Fact]
    public async Task A_different_statement_with_the_same_name_is_kept_beside_it()
    {
        var (filer, account, target, download) = Regenerated(99.99m);
        var filed = await filer.FileAsync(account, download, identify: OnDisk);
        Assert.Equal(FileOutcome.NameClash, filed.Outcome);
        Assert.EndsWith("eStmt_2026-07-10 (2).pdf", filed.Path);
        Assert.Equal("the statement as saved before", File.ReadAllText(target));
    }

    // ---- actions are remembered by identity, not position

    [Fact]
    public async Task Reordering_actions_reruns_nothing()
    {
        var s = Services(Echo("first", id: "a"), Echo("second", id: "b"));
        var doc = await AddDoc(s);
        await s.Actions.RunPendingAsync(s.Config.Accounts[0]);
        Assert.Equal(2, (await Reload(s, doc)).Actions.Count(a => a.Succeeded));

        s = Services(Echo("second", id: "b"), Echo("first", id: "a"));
        Assert.Equal(0, await s.Actions.RunPendingAsync(s.Config.Accounts[0]));
        var after = await Reload(s, doc);
        Assert.All(after.Actions, a => Assert.Equal(1, a.Attempts));
        Assert.Equal("first", after.Actions.Single(a => a.Key == "id:a").Summary);
    }

    [Fact]
    public async Task A_new_action_only_applies_to_documents_found_after_it_was_added()
    {
        var s = Services(Echo("first"));
        var old = await AddDoc(s, seen: DateTimeOffset.UtcNow.AddDays(-30));
        await s.Actions.RunPendingAsync(s.Config.Accounts[0]);

        s = Services(Echo("first"), Echo("added", id: "new"));
        await s.Actions.RunPendingAsync(s.Config.Accounts[0]);
        Assert.DoesNotContain((await Reload(s, old)).Actions, a => a.Key == "id:new");

        var fresh = await AddDoc(s);
        await s.Actions.RunPendingAsync(s.Config.Accounts[0]);
        Assert.Equal(["added", "first"], (await Reload(s, fresh)).Actions.Select(a => a.Summary).Order());
    }

    [Fact]
    public async Task Records_from_before_stable_keys_are_adopted_when_the_type_matches()
    {
        var s = Services(Echo("again"));
        var doc = await AddDoc(s, seen: DateTimeOffset.UtcNow.AddDays(-30),
            done: new ActionRecord { Index = 0, Type = "run-command", Succeeded = true, Attempts = 1, Summary = "earlier" });
        Assert.Equal(0, await s.Actions.RunPendingAsync(s.Config.Accounts[0]));
        var rec = Assert.Single((await Reload(s, doc)).Actions);
        Assert.Equal("earlier", rec.Summary);
        Assert.Equal(1, rec.Attempts);
    }

    [Fact]
    public void Keys_use_the_id_or_the_type_numbered_by_repeats()
    {
        var account = new AccountConfig
        {
            Actions = [new() { ["type"] = "webhook" }, new() { ["type"] = "run-command" }, new() { ["type"] = "webhook" }, new() { ["type"] = "webhook", ["id"] = "audit" }],
        };
        Assert.Equal(["webhook", "run-command", "webhook#2", "id:audit"], ActionKeys.For(account));
    }

    [Fact]
    public void Duplicate_action_ids_are_a_config_error()
    {
        var ex = Assert.Throws<InvalidDataException>(() => Services(Echo("x", id: "same"), Echo("y", id: "same")));
        Assert.Contains("used twice", ex.Message);
    }
}
