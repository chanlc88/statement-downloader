using Microsoft.Extensions.Logging;
using StatementDownloader.Actions;
using StatementDownloader.Core;
using StatementDownloader.Secrets;
using StatementDownloader.Sites;

namespace StatementDownloader.App;

/// <summary>Composition root: wires config, stores, sites, actions and notifications.</summary>
public sealed class AppServices : IDisposable
{
    public required AppConfig Config { get; init; }
    public required AppPaths Paths { get; init; }
    public required ILoggerFactory Loggers { get; init; }
    public required SecretProvider Secrets { get; init; }
    public required ITokenStore Tokens { get; init; }
    public required IReadOnlyDictionary<string, ISiteFetcher> Sites { get; init; }
    public required IDocumentStore Documents { get; init; }
    public required IReceiptStore Receipts { get; init; }
    public required IReceiptRuleStore ReceiptRules { get; init; }
    public required ReceiptClassifier Classifier { get; init; }
    public required IAuthStateStore Auth { get; init; }
    public required IScheduleStateStore Schedule { get; init; }
    public required NotificationCenter Notify { get; init; }
    public required ActionRunner Actions { get; init; }
    public required TickRunner Ticks { get; init; }
    public required UiLinks Links { get; init; }
    public required string UiKey { get; init; }

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(90) };

    public static AppServices Build(AppPaths paths, ILoggerFactory loggers)
    {
        var config = ConfigLoader.Load(paths.ConfigFile);
        Directory.CreateDirectory(paths.DataDir);
        var clock = TimeProvider.System;
        var zone = TimeZoneInfo.Local;
        var tokens = TokenStores.ForCurrentOs();
        var secrets = new SecretProvider(config.Secrets.Bitwarden, paths, tokens);
        var links = new UiLinks($"http://localhost:{config.Ui.Port}");

        var sites = SiteRegistry.All(paths.SitesDir, loggers.CreateLogger("Sites")).ToDictionary(s => s.SiteId, StringComparer.OrdinalIgnoreCase);
        var actions = new IDocumentAction[] { new WebhookAction(Http), new RunCommandAction() }
            .ToDictionary(a => a.Type, StringComparer.OrdinalIgnoreCase);

        var documents = new JsonDocumentStore(paths);
        var receipts = new JsonReceiptStore(paths);
        var auth = new JsonAuthStateStore(paths);
        var schedule = new JsonScheduleStateStore(paths);
        var notify = new NotificationCenter(NotificationChannels.Create(config.Notifications.Channels, secrets, Http),
            config.Notifications, config.Schedule, paths, clock, zone, loggers.CreateLogger<NotificationCenter>(), () => config.Accounts);
        var actionRunner = new ActionRunner(actions, secrets, documents, schedule, notify, links, clock, loggers);
        var receiptRules = new JsonReceiptRuleStore(paths);
        // The categorizer is made from the config as it is at each run, so editing config.yaml takes effect without a restart.
        var classifier = new ReceiptClassifier(config, receipts, receiptRules,
            () => config.Receipts.Categorize is { } c ? new CommandCategorizer(c, paths.File("categorizer"), loggers.CreateLogger<CommandCategorizer>()) : null, clock);
        var runner = new AccountRunner(config, paths, sites, secrets, auth, documents, schedule, actionRunner, notify, links, clock, loggers, receipts, classifier);
        var ticks = new TickRunner(config, paths, runner, documents, schedule, auth, notify, links, clock, zone, loggers.CreateLogger<TickRunner>());

        foreach (var a in config.Accounts.Where(a => !sites.ContainsKey(a.Site)))
            loggers.CreateLogger<AppServices>().LogWarning("Account {Account} uses unknown site '{Site}'. Known: {Sites}", a.Id, a.Site, string.Join(", ", sites.Keys));

        return new AppServices
        {
            Config = config, Paths = paths, Loggers = loggers, Secrets = secrets, Tokens = tokens, Sites = sites,
            Documents = documents, Receipts = receipts, ReceiptRules = receiptRules, Classifier = classifier, Auth = auth, Schedule = schedule, Notify = notify, Actions = actionRunner, Ticks = ticks,
            Links = links, UiKey = LoadOrCreateUiKey(paths),
        };
    }

    public AccountConfig Account(string id) =>
        Config.Accounts.FirstOrDefault(a => a.Id.Equals(id, StringComparison.OrdinalIgnoreCase))
        ?? throw new ArgumentException($"No account '{id}'. Accounts: {string.Join(", ", Config.Accounts.Select(a => a.Id))}");

    /// <summary>Random per-install key required on state-changing UI requests.</summary>
    private static string LoadOrCreateUiKey(AppPaths paths)
    {
        var file = paths.File("ui-key");
        if (File.Exists(file)) return File.ReadAllText(file).Trim();
        var key = Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(24));
        File.WriteAllText(file, key);
        return key;
    }

    public void Dispose() => Secrets.Dispose();
}

/// <summary>Seeds document history from PDFs already in an account's folder.</summary>
public static class HistoryImport
{
    /// <summary>
    /// Records the account's files already on disk, and corrects what SD already knows about them: a
    /// recorded file that was moved or renamed gets its new path, and an imported one (whose date came
    /// from the file, not the site) gets the date read now; an imported record whose file was replaced by
    /// another recorded one is dropped. Waits for any running check first (up to
    /// <paramref name="lockWait"/>, default 15 minutes): a check comparing against a half-imported
    /// history would download statements the import is about to record.
    /// </summary>
    public static Task<(int Added, int Skipped, int Updated)> RunAsync(AppServices s, AccountConfig account, CancellationToken ct = default, TimeSpan? lockWait = null) =>
        s.Ticks.UnderRunLockAsync(() => ImportAsync(s, account, ct), lockWait ?? TimeSpan.FromMinutes(15));

    private static async Task<(int Added, int Skipped, int Updated)> ImportAsync(AppServices s, AccountConfig account, CancellationToken ct)
    {
        var existing = (await s.Documents.GetAsync(account.Id, ct)).ToList();
        var parser = s.Sites.GetValueOrDefault(account.Site) is IHasDocumentParser p ? p.Parser : null;
        int added = 0, skipped = 0, updated = 0;
        var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, fileDate) in HistoryImporter.Scan(s.Config.DocumentsRoot, account).OrderBy(x => x.Date))
        {
            var hash = await DocumentFiler.HashAsync(path, ct);
            hashes[Full(path)] = hash;
            // The record of this very file (same content, here or moved from a path that's gone) comes
            // before one that only shares the name, which may describe a file this one replaced.
            var known = existing.FirstOrDefault(d => d.Sha256 == hash
                    && (Same(d.Path, path) || !File.Exists(d.Path)))
                ?? existing.FirstOrDefault(d => Same(d.Path, path));
            if (known is not null && !known.Imported && (Same(known.Path, path) || File.Exists(known.Path)))
            {
                skipped++;
                continue;
            }

            ParsedDocument? parsed = null;
            if (parser is not null)
                try { parsed = parser.Parse(PdfText.Extract(path)); } catch (Exception) { /* not readable; use the file name date */ }
            // The date printed on the document wins over the file name (they can differ).
            var date = parsed?.DocumentDate ?? fileDate;

            if (known is not null)
            {
                // A downloaded statement keeps the site's date; only a moved file's path changes.
                var changed = false;
                if (!Same(known.Path, path) && !File.Exists(known.Path)) { known.Path = path; changed = true; }
                if (known.Imported && known.Sha256 == hash && known.DocumentDate != date)
                {
                    known.DocumentDate = date;
                    known.Amount = parsed?.Amount ?? known.Amount;
                    known.StatementNumber = parsed?.StatementNumber ?? known.StatementNumber;
                    known.VendorAccountNumber = parsed?.AccountNumber ?? known.VendorAccountNumber;
                    changed = true;
                }
                if (changed) { await s.Documents.UpdateAsync(known, ct); updated++; } else skipped++;
                continue;
            }

            var record = new DocumentRecord
            {
                AccountId = account.Id,
                Kind = account.Kind,
                DocumentDate = date,
                StatementNumber = parsed?.StatementNumber,
                Amount = parsed?.Amount,
                VendorAccountNumber = parsed?.AccountNumber,
                Path = path,
                Sha256 = hash,
                Imported = true,
            };
            await s.Documents.AddAsync(record, ct);
            existing.Add(record);
            added++;
        }
        // An imported record whose file was replaced by another recorded file (e.g. a misnamed
        // statement moved onto its name) describes nothing on disk any more.
        foreach (var stale in existing.Where(d => d.Imported && hashes.TryGetValue(Full(d.Path), out var now) && now != d.Sha256
                     && existing.Any(o => o != d && o.Sha256 == now && Same(o.Path, d.Path))).ToList())
        {
            await s.Documents.RemoveAsync(stale.Id, ct);
            updated++;
        }
        return (added, skipped, updated);
    }

    private static string Full(string path) => Path.GetFullPath(path);
    private static bool Same(string a, string b) => string.Equals(Full(a), Full(b), StringComparison.OrdinalIgnoreCase);
}
