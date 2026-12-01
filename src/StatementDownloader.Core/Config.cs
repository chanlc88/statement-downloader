using System.Globalization;
using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace StatementDownloader.Core;

/// <summary>What an account downloads. <see cref="Receipt"/> accounts record orders (with their items) instead of periodic documents.</summary>
public enum DocumentKind { Bill, Invoice, Statement, Receipt }

public sealed class AppConfig
{
    /// <summary>Per-machine folder that account folders are relative to.</summary>
    public string DocumentsRoot { get; set; } = "";
    public UiConfig Ui { get; set; } = new();
    public SecretsConfig Secrets { get; set; } = new();
    public ScheduleDefaults Schedule { get; set; } = new();
    public NotificationConfig Notifications { get; set; } = new();
    /// <summary>Where sites email sign-in codes (optional; recipes with <c>signIn.emailCode</c> use it).</summary>
    public MailboxConfig? Mailbox { get; set; }
    /// <summary>How receipt items are classified (business or personal, entity, category).</summary>
    public ReceiptsConfig Receipts { get; set; } = new();
    public List<AccountConfig> Accounts { get; set; } = [];
}

/// <summary>The <c>receipts:</c> section: what items can be classified as, and the categorizer command.</summary>
public sealed class ReceiptsConfig
{
    /// <summary>The businesses an item can belong to. Empty: the groups that accounts use.</summary>
    public List<string> Entities { get; set; } = [];
    /// <summary>The business most items belong to, for the categorizer to use when nothing points elsewhere.</summary>
    public string? DefaultEntity { get; set; }
    /// <summary>The expense categories a business item can have; the categorizer chooses only from these.</summary>
    public List<string> Categories { get; set; } = [];
    /// <summary>The command that suggests classifications (optional; without it, rules and you decide).</summary>
    public CategorizeConfig? Categorize { get; set; }
    /// <summary>Items a rule matches are confirmed without review.</summary>
    public bool AutoConfirmRules { get; set; } = true;
    /// <summary>Categorizer suggestions this confident or more are confirmed without review (1.0: none are).</summary>
    public double ReviewBelow { get; set; } = 1.0;

    /// <summary>The configured entities, or the account groups when none are listed.</summary>
    public IReadOnlyList<string> EntitiesFor(AppConfig config) => Entities.Count > 0 ? Entities
        : config.Accounts.Select(a => a.Group).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();
}

public sealed class CategorizeConfig
{
    public string Command { get; set; } = "";
    public List<string> Args { get; set; } = [];
    public double TimeoutMinutes { get; set; } = 5;
    /// <summary>How many recently confirmed items are sent along as examples.</summary>
    public int Examples { get; set; } = 40;
}

public sealed class UiConfig
{
    public int Port { get; set; } = 5187;
}

public sealed class SecretsConfig
{
    public BitwardenConfig Bitwarden { get; set; } = new();
}

public sealed class BitwardenConfig
{
    public string ApiUrl { get; set; } = "https://api.bitwarden.com";
    public string IdentityUrl { get; set; } = "https://identity.bitwarden.com";
}

public sealed class ScheduleDefaults
{
    /// <summary>How many days before the window opens to do a sign-in-only check.</summary>
    public int PreflightDays { get; set; } = 3;
    /// <summary>Full checks per day while inside the window.</summary>
    public int ChecksPerDay { get; set; } = 2;
    /// <summary>Days after the window closes to keep checking daily before raising an issue.</summary>
    public int OverdueGraceDays { get; set; } = 7;
    public int MinSpreadDays { get; set; } = 2;
    public int MaxSpreadDays { get; set; } = 7;
    /// <summary>Sign-in-only check every N days outside windows to keep sessions alive (0 = off).</summary>
    public int KeepAliveDays { get; set; }
    /// <summary>Warn when a remembered sign-in lapses within this many days.</summary>
    public int ExpiryWarningDays { get; set; } = 5;
    /// <summary>Hours between reminders for open action-needed issues.</summary>
    public int ReminderHours { get; set; } = 24;

    /// <summary>
    /// e.g. "saturday": check every account together once a week, starting that day, instead of each
    /// one during its own window. What turns up comes in one summary, open issues included. Null or
    /// empty: each account is checked during its own window.
    /// </summary>
    public string? CheckDay { get; set; }
    /// <summary>
    /// e.g. "02:00-07:00": the hours a weekly check may start. A week whose check day passed without
    /// one (the computer was off) checks in these hours on a later day, never outside them.
    /// </summary>
    public string CheckHours { get; set; } = "02:00-07:00";

    /// <summary>The weekly check day, or null when accounts are checked in their own windows.</summary>
    public DayOfWeek? WeeklyDay => ParseDay(CheckDay);

    public static DayOfWeek? ParseDay(string? day) =>
        string.IsNullOrWhiteSpace(day) ? null
        : Enum.TryParse<DayOfWeek>(day.Trim(), ignoreCase: true, out var d) && Enum.IsDefined(d) ? d
        : throw new InvalidDataException($"schedule.checkDay: '{day}' isn't a day of the week (e.g. saturday).");

    /// <summary>The start and end of <see cref="CheckHours"/>.</summary>
    public (TimeOnly From, TimeOnly To) CheckSpan => ParseHours(CheckHours);

    public static (TimeOnly From, TimeOnly To) ParseHours(string? hours)
    {
        var m = System.Text.RegularExpressions.Regex.Match(hours ?? "", @"^\s*(\d{1,2}):(\d{2})\s*-\s*(\d{1,2}):(\d{2})\s*$");
        if (!m.Success || int.Parse(m.Groups[1].Value) > 23 || int.Parse(m.Groups[3].Value) > 23 || int.Parse(m.Groups[2].Value) > 59 || int.Parse(m.Groups[4].Value) > 59)
            throw new InvalidDataException($"schedule.checkHours: '{hours}' should look like 02:00-07:00.");
        var from = new TimeOnly(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value));
        var to = new TimeOnly(int.Parse(m.Groups[3].Value), int.Parse(m.Groups[4].Value));
        if (from == to) throw new InvalidDataException("schedule.checkHours: the start and end are the same.");
        return (from, to);
    }
}

public sealed class NotificationConfig
{
    /// <summary>False sends nothing on any channel; issues are still listed in the app.</summary>
    public bool Enabled { get; set; } = true;
    /// <summary>
    /// Per account group (the accounts' <c>group</c>): who email notifications go to, and whether
    /// that group's notifications are sent at all. Accounts in no listed group use the email
    /// channel's own <c>to</c>.
    /// </summary>
    public Dictionary<string, NotificationGroupConfig> Groups { get; set; } = [];
    /// <summary>Channel definitions. Each has <c>type</c> and <c>name</c> plus type-specific keys.</summary>
    public List<Dictionary<string, string>> Channels { get; set; } = [];
    /// <summary>Channel names per level: actionNeeded, headsUp, info.</summary>
    public Dictionary<string, List<string>> Routes { get; set; } = [];
    /// <summary>e.g. "22:00-07:00". Pushes are held until it ends.</summary>
    public string? QuietHours { get; set; }
    /// <summary>Collect info notifications into one message per day.</summary>
    public bool Digest { get; set; }
    /// <summary>Local hour the digest is sent.</summary>
    public int DigestHour { get; set; } = 18;

    /// <summary>The settings for <paramref name="group"/> (names compare ignoring case), if listed.</summary>
    public NotificationGroupConfig? Group(string? group) =>
        string.IsNullOrWhiteSpace(group) ? null
        : Groups.FirstOrDefault(g => string.Equals(g.Key.Trim(), group.Trim(), StringComparison.OrdinalIgnoreCase)).Value;
}

public sealed class NotificationGroupConfig
{
    /// <summary>Addresses that email notifications for this group's accounts go to (instead of the channel's <c>to</c>).</summary>
    public List<string> Email { get; set; } = [];
    /// <summary>False sends nothing for this group's accounts on any channel.</summary>
    public bool Enabled { get; set; } = true;
}

public sealed class AccountConfig
{
    public string Id { get; set; } = "";
    public string? Name { get; set; }
    /// <summary>One category the account is listed under, e.g. the business it belongs to.</summary>
    public string? Group { get; set; }
    /// <summary>Any number of labels for filtering across groups, e.g. utility, bank.</summary>
    public List<string> Tags { get; set; } = [];
    public string Site { get; set; } = "";
    public DocumentKind Kind { get; set; } = DocumentKind.Bill;
    public string Credential { get; set; } = "";
    public Dictionary<string, string> SiteOptions { get; set; } = [];
    public string Folder { get; set; } = "";
    public string FileName { get; set; } = "";
    public ScheduleConfig Schedule { get; set; } = new();
    public bool Review { get; set; }
    /// <summary>Each entry has <c>type</c> plus action-specific keys.</summary>
    public List<Dictionary<string, string>> Actions { get; set; } = [];
    public bool Enabled { get; set; } = true;
    /// <summary>False sends no notifications for this account on any channel (issues still show in the app).</summary>
    public bool Notify { get; set; } = true;
    /// <summary>
    /// SD never signs in to this account: you bring its documents (for example with Claude in your own
    /// browser) and import them. SD still works out when each is due, tells you, and lists what's missing.
    /// </summary>
    public bool Manual { get; set; }

    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? Id : Name!;
    public string KindWord => Kind.ToString().ToLowerInvariant();
}

public enum ScheduleMode { Auto, Window, Interval }

/// <summary>
/// <c>schedule: auto</c> (or omitted), <c>schedule: { dayOfMonth: "15-22" }</c>, or <c>schedule: { every: 7d }</c>.
/// </summary>
public sealed class ScheduleConfig
{
    public string? DayOfMonth { get; set; }
    public string? Every { get; set; }

    public ScheduleMode Mode => DayOfMonth is not null ? ScheduleMode.Window : Every is not null ? ScheduleMode.Interval : ScheduleMode.Auto;

    public (int From, int To) DayRange
    {
        get
        {
            var m = Regex.Match(DayOfMonth ?? "", @"^\s*(\d{1,2})\s*-\s*(\d{1,2})\s*$");
            if (!m.Success) throw new FormatException($"dayOfMonth must look like \"15-22\" (got \"{DayOfMonth}\").");
            return (int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value));
        }
    }

    public TimeSpan Interval => Durations.Parse(Every ?? "1d");
}

public static class Durations
{
    /// <summary>Parses "7d", "12h", "90m", "30s".</summary>
    public static TimeSpan Parse(string text)
    {
        var m = Regex.Match(text.Trim(), @"^(\d+(?:\.\d+)?)\s*([dhms])$", RegexOptions.IgnoreCase);
        if (!m.Success) throw new FormatException($"Duration must look like 7d, 12h, 90m or 30s (got \"{text}\").");
        var n = double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        return char.ToLowerInvariant(m.Groups[2].Value[0]) switch
        {
            'd' => TimeSpan.FromDays(n),
            'h' => TimeSpan.FromHours(n),
            's' => TimeSpan.FromSeconds(n),
            _ => TimeSpan.FromMinutes(n),
        };
    }
}

public static class ConfigLoader
{
    public static AppConfig Load(string path)
    {
        if (!File.Exists(path)) throw new FileNotFoundException($"Config file not found: {path}. Run `statement-downloader settings init --documents-root <folder>`, or copy config.sample.yaml there, to start.", path);
        return Parse(File.ReadAllText(path));
    }

    public static AppConfig Parse(string yaml)
    {
        var deserializer = new DeserializerBuilder()
            .WithNamingConvention(CamelCaseNamingConvention.Instance)
            .WithTypeConverter(new ScheduleConfigConverter())
            .Build();
        var config = deserializer.Deserialize<AppConfig>(yaml) ?? new AppConfig();
        config.DocumentsRoot = ExpandHome(config.DocumentsRoot);
        config.Notifications ??= new();
        config.Notifications.Groups ??= [];
        config.Receipts ??= new();
        config.Receipts.Entities = (config.Receipts.Entities ?? []).Select(e => e.Trim()).Where(e => e.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        config.Receipts.Categories = (config.Receipts.Categories ?? []).Select(c => c.Trim()).Where(c => c.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        config.Receipts.DefaultEntity = string.IsNullOrWhiteSpace(config.Receipts.DefaultEntity) ? null : config.Receipts.DefaultEntity.Trim();
        if (config.Receipts.Categorize is { } cat) cat.Args ??= [];
        foreach (var key in config.Notifications.Groups.Keys.ToList())
        {
            var g = config.Notifications.Groups[key] ??= new();
            g.Email = (g.Email ?? []).Select(e => e.Trim()).Where(e => e.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }
        foreach (var account in config.Accounts)
        {
            account.Tags = ConfigEditor.NormalizeTags(account.Tags ?? []);
            account.Group = string.IsNullOrWhiteSpace(account.Group) ? null : account.Group.Trim();
        }
        Validate(config);
        return config;
    }

    public static string ExpandHome(string path) =>
        path.StartsWith('~') ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path[1..].TrimStart('/', '\\')) : path;

    public static void Validate(AppConfig config)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(config.DocumentsRoot)) errors.Add("documentsRoot is required.");
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in config.Accounts)
        {
            var at = string.IsNullOrWhiteSpace(a.Id) ? "(account without id)" : a.Id;
            if (string.IsNullOrWhiteSpace(a.Id)) errors.Add("Every account needs an id.");
            else if (!Regex.IsMatch(a.Id, "^[a-z0-9][a-z0-9-]*$")) errors.Add($"{at}: id may contain only lowercase letters, digits and dashes.");
            else if (!ids.Add(a.Id)) errors.Add($"{at}: duplicate id.");
            if (string.IsNullOrWhiteSpace(a.Site)) errors.Add($"{at}: site is required.");
            if (string.IsNullOrWhiteSpace(a.Credential)) errors.Add($"{at}: credential is required.");
            if (AccountLocation.FolderProblem(a.Folder) is { } folderProblem) errors.Add($"{at}: {folderProblem}");
            if (AccountLocation.FileNameProblem(a.FileName) is { } fileProblem) errors.Add($"{at}: {fileProblem}");
            try
            {
                _ = a.Schedule.Mode switch { ScheduleMode.Window => (object)a.Schedule.DayRange, ScheduleMode.Interval => a.Schedule.Interval, _ => 0 };
            }
            catch (FormatException ex) { errors.Add($"{at}: {ex.Message}"); }
            foreach (var act in a.Actions)
                if (!act.ContainsKey("type")) errors.Add($"{at}: every action needs a type.");
            errors.AddRange(ActionKeys.Problems(a).Select(p => $"{at}: {p}"));
        }
        foreach (var (name, g) in config.Notifications.Groups)
        {
            if (string.IsNullOrWhiteSpace(name)) errors.Add("notifications.groups: every group needs a name.");
            foreach (var address in g?.Email ?? [])
                if (EmailProblem(address) is { } p) errors.Add($"notifications.groups.{name}: {p}");
        }
        if (config.Notifications.Groups.Keys.GroupBy(k => k.Trim(), StringComparer.OrdinalIgnoreCase).FirstOrDefault(x => x.Count() > 1) is { } dup)
            errors.Add($"notifications.groups: '{dup.Key}' is listed more than once.");
        try { _ = config.Schedule.WeeklyDay; _ = config.Schedule.CheckSpan; }
        catch (InvalidDataException ex) { errors.Add(ex.Message); }
        var r = config.Receipts;
        if (r.DefaultEntity is { } de && !r.EntitiesFor(config).Contains(de, StringComparer.OrdinalIgnoreCase))
            errors.Add($"receipts.defaultEntity: '{de}' isn't one of the entities ({string.Join(", ", r.EntitiesFor(config))}).");
        if (r.ReviewBelow is < 0 or > 1) errors.Add("receipts.reviewBelow must be between 0 and 1.");
        if (r.Categorize is { } c)
        {
            if (string.IsNullOrWhiteSpace(c.Command)) errors.Add("receipts.categorize.command is required.");
            if (c.TimeoutMinutes <= 0) errors.Add("receipts.categorize.timeoutMinutes must be more than 0.");
            if (c.Examples < 0) errors.Add("receipts.categorize.examples can't be negative.");
        }
        if (errors.Count > 0) throw new InvalidDataException("Config is not valid:\n  - " + string.Join("\n  - ", errors));
    }

    /// <summary>Why <paramref name="address"/> isn't usable as an email address, or null.</summary>
    public static string? EmailProblem(string? address) =>
        Regex.IsMatch(address ?? "", @"^[^@\s,;<>""]+@[^@\s,;<>""]+\.[^@\s,;<>""]+$") ? null : $"'{address}' isn't an email address.";

    /// <summary>Lets <c>schedule: auto</c> be written as a plain scalar.</summary>
    private sealed class ScheduleConfigConverter : IYamlTypeConverter
    {
        public bool Accepts(Type type) => type == typeof(ScheduleConfig);

        public object? ReadYaml(IParser parser, Type type, ObjectDeserializer rootDeserializer)
        {
            if (parser.TryConsume<Scalar>(out var scalar))
            {
                if (string.IsNullOrWhiteSpace(scalar.Value) || scalar.Value.Equals("auto", StringComparison.OrdinalIgnoreCase)) return new ScheduleConfig();
                throw new YamlException(scalar.Start, scalar.End, $"schedule must be 'auto' or a mapping (got '{scalar.Value}').");
            }
            var result = new ScheduleConfig();
            parser.Consume<MappingStart>();
            while (!parser.TryConsume<MappingEnd>(out _))
            {
                var key = parser.Consume<Scalar>().Value;
                var value = parser.Consume<Scalar>().Value;
                switch (key)
                {
                    case "dayOfMonth": result.DayOfMonth = value; break;
                    case "every": result.Every = value; break;
                    case "mode" when value.Equals("auto", StringComparison.OrdinalIgnoreCase): break;
                    default: throw new YamlException($"Unknown schedule key '{key}'. Use dayOfMonth or every.");
                }
            }
            return result;
        }

        public void WriteYaml(IEmitter emitter, object? value, Type type, ObjectSerializer serializer) =>
            throw new NotSupportedException();
    }
}

/// <summary>Per-user locations for config and state.</summary>
public sealed record AppPaths(string ConfigFile, string DataDir)
{
    public static AppPaths Default(string? configOverride = null)
    {
        string configDir, dataDir;
        if (OperatingSystem.IsWindows())
        {
            configDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "statement-downloader");
            dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "statement-downloader");
        }
        else if (OperatingSystem.IsMacOS())
        {
            configDir = dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support", "statement-downloader");
        }
        else
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            configDir = Path.Combine(Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") ?? Path.Combine(home, ".config"), "statement-downloader");
            dataDir = Path.Combine(Environment.GetEnvironmentVariable("XDG_DATA_HOME") ?? Path.Combine(home, ".local", "share"), "statement-downloader");
        }
        var dataOverride = Environment.GetEnvironmentVariable("STATEMENT_DOWNLOADER_DATA");
        return new(configOverride ?? Path.Combine(configDir, "config.yaml"), dataOverride ?? dataDir);
    }

    public string ProfileDir(string accountId) => Path.Combine(DataDir, "profiles", accountId);
    public string DiagnosticsDir(string accountId) => Path.Combine(DataDir, "diagnostics", accountId);
    public string WorkDir => Path.Combine(DataDir, "work");
    /// <summary>Your own site recipes: a <c>sites</c> folder next to the config file.</summary>
    public string SitesDir => Path.Combine(Path.GetDirectoryName(ConfigFile) ?? ".", "sites");
    public string File(string name) => Path.Combine(DataDir, name);
}
