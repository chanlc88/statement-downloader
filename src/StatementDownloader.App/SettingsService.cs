using System.Text.RegularExpressions;
using StatementDownloader.Core;
using StatementDownloader.Sites;
using StatementDownloader.Sites.Recipes;

namespace StatementDownloader.App;

/// <summary>A change the person (or an agent) asked for that can't be made; the message says why.</summary>
public sealed class SettingsProblem(string message) : Exception(message);

public sealed record SettingsChange(string? DocumentsRoot, List<AccountLocationChange>? Accounts, NotificationsChange? Notifications = null, GroupRename? RenameGroup = null, ScheduleChange? Schedule = null);
/// <param name="CheckDay">A day of the week for one weekly check of every account; empty: each account in its own window.</param>
public sealed record ScheduleChange(string? CheckDay, string? CheckHours);
public sealed record GroupRename(string? From, string? To);
public sealed record NotificationsChange(bool? Enabled, List<GroupNotificationsChange>? Groups);
public sealed record GroupNotificationsChange(string Name, List<string>? Email, bool? Enabled);
public sealed record NewAccount(string? Name, string? Site, string? Group, List<string>? Tags, Dictionary<string, string>? Options, string? Credential, string? Folder, string? FileName);
public sealed record AccountLocationChange(string Id, string? Folder, string? FileName, string? Group = null, List<string>? Tags = null, bool? Notify = null, bool? Manual = null);
public sealed record AddedAccount(string Id, int Imported, bool DryRun = false);

/// <summary>
/// The one place settings are changed: the Settings page and the command line (and so AI agents
/// driving it) both go through here, so they check the same things. Edits config.yaml in place,
/// keeping comments, and applies the change to the running <see cref="AppServices"/>.
/// </summary>
public static class SettingsService
{
    /// <summary>Held while config.yaml is read and changed, by settings edits and by <see cref="ConfigWatcher"/>.</summary>
    internal static readonly SemaphoreSlim ConfigLock = new(1, 1);

    /// <summary>
    /// Adds an account to config.yaml, checks its login can be read, and imports the documents
    /// already in its folder. The first sign-in is left to the person. With <paramref name="dryRun"/>
    /// everything is checked but nothing is saved or imported.
    /// </summary>
    public static async Task<AddedAccount> AddAccountAsync(AppServices s, NewAccount n, bool dryRun = false, CancellationToken ct = default)
    {
        await ConfigLock.WaitAsync(ct);
        AccountConfig added;
        try
        {
            if (string.IsNullOrWhiteSpace(n.Name)) throw new SettingsProblem("Give the account a name.");
            if (s.Sites.GetValueOrDefault(n.Site ?? "") is not IDescribedSite { Description: var site })
                throw new SettingsProblem($"Choose a site. Known sites: {string.Join(", ", s.Sites.Keys.Order(StringComparer.OrdinalIgnoreCase))}.");
            var credential = (n.Credential ?? "").Trim();
            if (credential.Length == 0) throw new SettingsProblem("Enter the login: a Bitwarden secret id, or a reference such as keychain:name.");
            if (Guid.TryParse(credential, out _)) credential = "bitwarden:" + credential;
            var folder = CleanFolder(n.Folder ?? "");
            var fileName = (n.FileName ?? "").Trim();
            if ((AccountLocation.FolderProblem(folder) ?? AccountLocation.FileNameProblem(fileName)) is { } problem) throw new SettingsProblem(problem);
            var unknown = (n.Options ?? []).Keys.Where(k => !site.Options.ContainsKey(k)
                && !(k == ParseRecipe.FormerAccounts && site.AcceptsFormerAccounts)).ToList();
            if (unknown.Count > 0)
                throw new SettingsProblem($"{site.Name} has no option {string.Join(", ", unknown)}." +
                    (site.Options.Count > 0 ? $" Its options: {string.Join(", ", site.Options.Keys)}." : " It takes no options."));
            try { await s.Secrets.GetCredentialAsync(credential, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new SettingsProblem($"Couldn't read that login: {ex.Message}");
            }

            var slug = Regex.Replace(n.Name.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
            if (slug.Length == 0) slug = site.Id;
            var id = slug;
            for (var i = 2; s.Config.Accounts.Any(a => a.Id == id); i++) id = $"{slug}-{i}";

            var options = (n.Options ?? []).Where(kv => !string.IsNullOrWhiteSpace(kv.Value)).ToDictionary(kv => kv.Key, kv => kv.Value.Trim());
            var tags = ConfigEditor.NormalizeTags(n.Tags ?? []);
            var q = ConfigEditor.QuoteValue;
            var entries = new List<(string, string)> { ("id", id), ("name", q(n.Name.Trim())) };
            if (!string.IsNullOrWhiteSpace(n.Group)) entries.Add(("group", q(n.Group.Trim())));
            if (tags.Count > 0) entries.Add(("tags", "[" + string.Join(", ", tags.Select(q)) + "]"));
            entries.Add(("site", site.Id));
            entries.Add(("kind", site.Kind));
            if (options.Count > 0) entries.Add(("siteOptions", "{ " + string.Join(", ", options.Select(kv => $"{kv.Key}: {q(kv.Value)}")) + " }"));
            entries.Add(("credential", credential));
            entries.Add(("folder", q(folder)));
            entries.Add(("fileName", q(fileName)));
            entries.Add(("schedule", "auto"));

            var path = s.Paths.ConfigFile;
            var yaml = ConfigEditor.AddAccount(await File.ReadAllTextAsync(path, ct), entries);
            var saved = Check(yaml);
            if (dryRun) return new AddedAccount(id, 0, DryRun: true);
            ConfigEditor.Save(path, yaml);
            added = saved.Accounts.Single(a => a.Id == id);
            // A new list rather than Add: a check may be going through the old one.
            s.Config.Accounts = [.. s.Config.Accounts, added];
        }
        finally { ConfigLock.Release(); }

        var (imported, _, _) = await HistoryImport.RunAsync(s, added, ct);
        return new AddedAccount(added.Id, imported);
    }

    /// <summary>Applies a change to the base folder, accounts' locations, groups, tags and notifications.</summary>
    public static async Task<object> ApplyAsync(AppServices s, SettingsChange change, bool dryRun = false, CancellationToken ct = default)
    {
        await ConfigLock.WaitAsync(ct);
        try
        {
            var path = s.Paths.ConfigFile;
            var yaml = await File.ReadAllTextAsync(path, ct);
            if (change.RenameGroup is { } rename)
            {
                if (change.DocumentsRoot is not null || change.Accounts is not null || change.Notifications is not null || change.Schedule is not null)
                    throw new SettingsProblem("Rename a group separately from other settings changes.");
                yaml = RenameGroup(yaml, rename);
            }
            var root = change.DocumentsRoot?.Trim();
            if (root is not null)
            {
                if (root.Length == 0) throw new SettingsProblem("The base folder is required.");
                yaml = ConfigEditor.SetDocumentsRoot(yaml, root.Replace('\\', '/'));
            }
            foreach (var a in change.Accounts ?? [])
            {
                var account = s.Config.Accounts.FirstOrDefault(x => x.Id.Equals(a.Id, StringComparison.OrdinalIgnoreCase))
                    ?? throw new SettingsProblem($"No account '{a.Id}'. Accounts: {string.Join(", ", s.Config.Accounts.Select(x => x.Id))}");
                var folder = CleanFolder(a.Folder ?? account.Folder);
                var fileName = (a.FileName ?? account.FileName).Trim();
                if ((AccountLocation.FolderProblem(folder) ?? AccountLocation.FileNameProblem(fileName)) is { } problem)
                    throw new SettingsProblem($"{account.DisplayName}: {problem}");
                if (folder != account.Folder) yaml = ConfigEditor.SetAccountValue(yaml, account.Id, "folder", folder);
                if (fileName != account.FileName) yaml = ConfigEditor.SetAccountValue(yaml, account.Id, "fileName", fileName);
                if (a.Group is { } group && group.Trim() != (account.Group ?? "")) yaml = ConfigEditor.SetAccountGroup(yaml, account.Id, group);
                if (a.Tags is { } tags && !ConfigEditor.NormalizeTags(tags).SequenceEqual(account.Tags)) yaml = ConfigEditor.SetAccountTags(yaml, account.Id, tags);
                if (a.Notify is { } notify && notify != account.Notify) yaml = ConfigEditor.SetAccountNotify(yaml, account.Id, notify);
                if (a.Manual is { } manual && manual != account.Manual) yaml = ConfigEditor.SetAccountManual(yaml, account.Id, manual);
            }
            if (change.Notifications is { } nc)
            {
                if (nc.Enabled is { } on && on != s.Config.Notifications.Enabled) yaml = ConfigEditor.SetNotificationsEnabled(yaml, on);
                if (nc.Groups is { } groups)
                {
                    var list = new List<(string, IReadOnlyList<string>, bool)>();
                    foreach (var g in groups.Where(g => !string.IsNullOrWhiteSpace(g.Name)))
                    {
                        var email = SplitAddresses(g.Email ?? []);
                        if (email.Select(ConfigLoader.EmailProblem).OfType<string>().FirstOrDefault() is { } bad) throw new SettingsProblem($"{g.Name.Trim()}: {bad}");
                        // A group with no addresses and notifications on needs no entry: it uses the channel's own 'to'.
                        if (email.Count > 0 || g.Enabled == false) list.Add((g.Name.Trim(), email, g.Enabled != false));
                    }
                    yaml = ConfigEditor.SetNotificationGroups(yaml, list);
                }
            }
            if (change.Schedule is { } sc)
            {
                if (sc.CheckDay is { } dayText)
                {
                    try { ScheduleDefaults.ParseDay(dayText); } catch (InvalidDataException ex) { throw new SettingsProblem(ex.Message); }
                    var day = dayText.Trim().ToLowerInvariant();
                    if (day != (s.Config.Schedule.CheckDay?.Trim().ToLowerInvariant() ?? ""))
                        yaml = ConfigEditor.SetScheduleEntry(yaml, "checkDay", day.Length == 0 ? null : day);
                }
                if (sc.CheckHours is { } hours && hours.Trim() != s.Config.Schedule.CheckHours)
                {
                    try { ScheduleDefaults.ParseHours(hours); } catch (InvalidDataException ex) { throw new SettingsProblem(ex.Message); }
                    yaml = ConfigEditor.SetScheduleEntry(yaml, "checkHours", $"\"{hours.Trim()}\"");
                }
            }

            var saved = Check(yaml);
            if (dryRun) return new { dryRun = true, ok = true };
            ConfigEditor.Save(path, yaml);

            // Apply to the running agent.
            s.Config.DocumentsRoot = saved.DocumentsRoot;
            foreach (var a in s.Config.Accounts)
                if (saved.Accounts.FirstOrDefault(x => x.Id == a.Id) is { } n) { a.Folder = n.Folder; a.FileName = n.FileName; a.Group = n.Group; a.Tags = n.Tags; a.Notify = n.Notify; a.Manual = n.Manual; }
            s.Config.Notifications.Enabled = saved.Notifications.Enabled;
            s.Config.Notifications.Groups = saved.Notifications.Groups;
            var wasWeekly = s.Config.Schedule.WeeklyDay is not null;
            s.Config.Schedule.CheckDay = saved.Schedule.CheckDay;
            s.Config.Schedule.CheckHours = saved.Schedule.CheckHours;
            // Turned on: the first weekly check is on the coming check day, not tonight.
            if (!wasWeekly && saved.Schedule.WeeklyDay is not null) await s.Ticks.StartWeeklyAsync(ct);
        }
        catch (InvalidDataException ex) { throw new SettingsProblem(ex.Message); }
        finally { ConfigLock.Release(); }
        return await ViewAsync(s, ct);
    }

    private static string RenameGroup(string yaml, GroupRename rename)
    {
        var from = rename.From?.Trim();
        var to = rename.To?.Trim();
        if (string.IsNullOrEmpty(from) || string.IsNullOrEmpty(to))
            throw new SettingsProblem("Both group names are required.");

        var config = Check(yaml);
        var names = config.Accounts.Select(a => a.Group).Concat(config.Notifications.Groups.Keys).OfType<string>();
        var comparer = StringComparer.OrdinalIgnoreCase;
        if (!names.Contains(from, comparer)) throw new SettingsProblem($"No group named '{from}'.");
        if (names.Any(name => comparer.Equals(name, to) && !comparer.Equals(name, from)))
            throw new SettingsProblem($"A group named '{to}' already exists. Use Move to group to move its accounts.");
        foreach (var account in config.Accounts.Where(a => comparer.Equals(a.Group, from)))
            yaml = ConfigEditor.SetAccountGroup(yaml, account.Id, to);
        return ConfigEditor.RenameNotificationGroup(yaml, from, to);
    }

    /// <summary>Addresses from a list whose items may themselves be comma, semicolon or space separated.</summary>
    public static List<string> SplitAddresses(IEnumerable<string> items) =>
        items.SelectMany(e => e.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    private static string CleanFolder(string folder) => folder.Trim().Replace('\\', '/').Trim('/');

    private static AppConfig Check(string yaml)
    {
        try { return ConfigEditor.Check(yaml); }
        catch (Exception ex) when (ex is InvalidDataException or YamlDotNet.Core.YamlException) { throw new SettingsProblem(ex.Message); }
    }

    // ---- views

    public static async Task<object> ViewAsync(AppServices s, CancellationToken ct = default)
    {
        var accounts = new List<object>();
        foreach (var a in s.Config.Accounts)
        {
            var example = await ExamplePathAsync(s, a, s.Config.DocumentsRoot, a.Folder, a.FileName, ct);
            var sched = await s.Schedule.GetAsync(a.Id, ct);
            accounts.Add(new
            {
                a.Id, name = a.DisplayName, a.Site, group = a.Group, tags = a.Tags, notify = a.Notify, manual = a.Manual, sharesSignInWith = Logins.Siblings(s.Config, a).Select(x => x.DisplayName), a.Folder, a.FileName, example, relative = Relative(s.Config.DocumentsRoot, example),
                // Whether it only has statements in months with activity, and what the site's recipe says.
                quietMonths = s.Ticks.QuietMonths(a, sched), quietBySite = s.Ticks.QuietMonthsBySite(a),
            });
        }
        return new
        {
            configFile = s.Paths.ConfigFile,
            documentsRoot = s.Config.DocumentsRoot,
            documentsRootExists = Directory.Exists(s.Config.DocumentsRoot),
            groups = s.Config.Accounts.Select(a => a.Group).OfType<string>().Where(g => g.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase),
            tags = s.Config.Accounts.SelectMany(a => a.Tags).Distinct().Order(StringComparer.OrdinalIgnoreCase),
            accounts,
            notifications = NotificationsView(s),
            schedule = new { checkDay = s.Config.Schedule.WeeklyDay?.ToString().ToLowerInvariant() ?? "", checkHours = s.Config.Schedule.CheckHours },
        };
    }

    /// <summary>Who gets which notifications: the on/off switch, each group's addresses, and the email channels.</summary>
    private static object NotificationsView(AppServices s)
    {
        var n = s.Config.Notifications;
        var emailChannels = n.Channels.Where(c => c.GetValueOrDefault("type") == "email").ToList();
        var emailNames = emailChannels.Select(c => c.GetValueOrDefault("name") ?? "email").ToHashSet(StringComparer.OrdinalIgnoreCase);
        var routedChannels = n.Routes.Values.SelectMany(x => x).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var levels = new[] { ("actionNeeded", "action needed"), ("headsUp", "heads-ups"), ("info", "info (new documents, approvals waiting)") };
        var groupNames = s.Config.Accounts.Select(a => a.Group).OfType<string>().Concat(n.Groups.Keys)
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase);
        return new
        {
            enabled = n.Enabled,
            channels = n.Channels.Select(c => new { type = c.GetValueOrDefault("type"), name = c.GetValueOrDefault("name") ?? c.GetValueOrDefault("type") }),
            emailChannels = emailNames,
            // Which levels go by email at all (routes), so the page can say what recipients will get.
            emailedLevels = levels.Where(l => n.Routes.GetValueOrDefault(l.Item1)?.Any(emailNames.Contains) == true).Select(l => l.Item2),
            defaultTo = emailChannels.Select(c => c.GetValueOrDefault("to")).OfType<string>().FirstOrDefault(),
            defaultEmailRecipients = SplitAddresses(emailChannels
                .Where(c => routedChannels.Contains(c.GetValueOrDefault("name") ?? "email"))
                .Select(c => c.GetValueOrDefault("to")).OfType<string>()),
            groups = groupNames.Select(g => new
            {
                name = g,
                email = n.Group(g)?.Email ?? [],
                enabled = n.Group(g)?.Enabled ?? true,
                accounts = s.Config.Accounts.Count(a => string.Equals(a.Group, g, StringComparison.OrdinalIgnoreCase)),
            }),
            ungrouped = s.Config.Accounts.Count(a => a.Group is null),
        };
    }

    /// <summary>The sites accounts can be added for, with what each needs.</summary>
    public static IEnumerable<object> SitesView(IEnumerable<StatementDownloader.Core.ISiteFetcher> sites) => sites
        .Select(x => (x as IDescribedSite)?.Description)
        .OfType<SiteDescription>()
        .OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
        .Select(r => new { r.Id, r.Name, r.Kind, r.Website, r.Notes, options = r.Options, signIn = r.SignIn });

    /// <summary>Where a document would be saved with these settings, or what's wrong with them.</summary>
    public static async Task<object> PreviewAsync(AppServices s, string account, string? folder, string? fileName, string? root, CancellationToken ct = default)
    {
        // A new account (not saved yet) has no entry: preview it under the id it will get.
        var a = s.Config.Accounts.FirstOrDefault(x => x.Id == account) ?? new AccountConfig { Id = string.IsNullOrWhiteSpace(account) ? "new-account" : account };
        folder ??= a.Folder; fileName ??= a.FileName; root = string.IsNullOrWhiteSpace(root) ? s.Config.DocumentsRoot : ConfigLoader.ExpandHome(root.Trim());
        if (AccountLocation.FolderProblem(folder) is { } folderProblem)
            return new { problem = folderProblem, field = "folder" };
        if (AccountLocation.FileNameProblem(fileName) is { } fileNameProblem)
            return new { problem = fileNameProblem, field = "fileName" };
        var path = await ExamplePathAsync(s, a, root, folder, fileName, ct);
        return new { path, relative = Relative(root, path) };
    }

    /// <summary>Existing subfolders of the base folder, for suggestions while choosing a folder.</summary>
    public static IReadOnlyList<string> Folders(AppServices s, string? under)
    {
        var rel = (under ?? "").Replace('\\', '/').Trim('/');
        if (rel.Split('/').Any(p => p == "..") || Path.IsPathRooted(rel)) throw new SettingsProblem("The folder must be inside the base folder.");
        var dir = Path.Combine(s.Config.DocumentsRoot, rel);
        if (!Directory.Exists(dir)) return [];
        try
        {
            return new DirectoryInfo(dir).EnumerateDirectories()
                .Where(d => !d.Name.StartsWith('.') && !d.Attributes.HasFlag(FileAttributes.Hidden))
                .Select(d => rel.Length == 0 ? d.Name : rel + "/" + d.Name)
                .Order(StringComparer.OrdinalIgnoreCase).Take(300).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    private static string Relative(string root, string path)
    {
        var r = Path.GetRelativePath(Path.GetFullPath(root), path);
        return r.StartsWith("..", StringComparison.Ordinal) ? path : r.Replace('\\', '/');
    }

    /// <summary>Where the newest document on record would be saved with these settings (or a made-up one dated today).</summary>
    private static async Task<string> ExamplePathAsync(AppServices s, AccountConfig a, string root, string folder, string fileName, CancellationToken ct)
    {
        var last = (await s.Documents.GetAsync(a.Id, ct)).OrderByDescending(d => d.DocumentDate).FirstOrDefault();
        var date = last?.DocumentDate ?? DateOnly.FromDateTime(DateTime.Today);
        var statement = last?.StatementNumber ?? "12345678";
        return Path.GetFullPath(Path.Combine(root,
            FileNameTemplate.Render(folder, a, date, statement),
            FileNameTemplate.Render(fileName, a, date, statement)));
    }
}
