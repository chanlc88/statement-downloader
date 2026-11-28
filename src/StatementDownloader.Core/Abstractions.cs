using Microsoft.Extensions.Logging;

namespace StatementDownloader.Core;

/// <summary>Username/password for a site, read from the secret store at run time only.</summary>
public sealed record SiteCredential(string Username, string Password)
{
    public override string ToString() => $"SiteCredential({Username}, ***)";
}

public interface ISecretProvider
{
    /// <summary>A username/password login, e.g. <c>bitwarden:&lt;id&gt;</c> or <c>env:NAME</c>.</summary>
    Task<SiteCredential> GetCredentialAsync(string reference, CancellationToken ct = default);
    /// <summary>A single secret value such as an API token.</summary>
    Task<string> GetValueAsync(string reference, CancellationToken ct = default);
}

public sealed record SiteContext
{
    public required AccountConfig Account { get; init; }
    public required SiteCredential Credential { get; init; }
    /// <summary>Persistent browser profile for this account on this machine.</summary>
    public required string ProfileDir { get; init; }
    /// <summary>Empty folder for this run's downloads.</summary>
    public required string WorkDir { get; init; }
    public required string DiagnosticsDir { get; init; }
    /// <summary>Documents already on record, so only new ones are downloaded.</summary>
    public IReadOnlyList<KnownDocument> Known { get; init; } = [];
    /// <summary>Receipt accounts: the orders already on record, so only new or changed ones are read.</summary>
    public IReadOnlyList<KnownOrder> KnownOrders { get; init; } = [];
    /// <summary>
    /// Filling gaps: download the listed documents dated in these ranges (that aren't on record)
    /// instead of the ones newer than the newest on record.
    /// </summary>
    public IReadOnlyList<DateRange>? Backfill { get; init; }
    /// <summary>Only confirm the sign-in works (pre-flight / keep-alive).</summary>
    public bool SignInOnly { get; init; }
    /// <summary>Assisted sign-in: show the browser and wait for the person.</summary>
    public bool Interactive { get; init; }
    /// <summary>Other accounts share this sign-in (and run right after this one in the same browser).</summary>
    public bool SharedLogin { get; init; }
    /// <summary>Save a snapshot of each page visited after sign-in (for mapping a new site).</summary>
    public bool Capture { get; init; }
    public TimeSpan AssistTimeout { get; init; } = TimeSpan.FromMinutes(10);
    /// <summary>The mailbox sign-in codes are emailed to, when one is configured.</summary>
    public Mailbox? Mailbox { get; init; }
    public required ILogger Log { get; init; }
}

public sealed record SiteResult
{
    public required bool SignedIn { get; init; }
    public AuthFailureReason Failure { get; init; }
    public string? FailureDetail { get; init; }
    public DateTimeOffset? RememberedUntilUtc { get; init; }
    public IReadOnlyList<FoundDocument> Documents { get; init; } = [];
    /// <summary>Receipt sites: the new and re-read orders, each with its invoice in the work folder.</summary>
    public IReadOnlyList<FoundOrder> Orders { get; init; } = [];
    /// <summary>Receipt sites: orders listed but not read this time (an invoice failed, or the per-run limit was reached). They're tried again next time.</summary>
    public int OrdersLeft { get; init; }
    /// <summary>The oldest date in the site's document list, when the list was read.</summary>
    public DateOnly? OldestListed { get; init; }
    /// <summary>Set when signed in but listing/downloading documents failed.</summary>
    public string? DocumentError { get; init; }
    public string? DiagnosticsPath { get; init; }

    public static SiteResult AuthFailed(AuthFailureReason reason, string? detail = null, string? diagnostics = null) =>
        new() { SignedIn = false, Failure = reason, FailureDetail = detail, DiagnosticsPath = diagnostics };
}

/// <summary>One implementation per website.</summary>
public interface ISiteFetcher
{
    string SiteId { get; }
    string DisplayName { get; }
    /// <summary>The site is only visited with the person present (assisted every time).</summary>
    bool NeedsPerson => false;
    /// <summary>The site emails a sign-in code that can be read from the configured mailbox.</summary>
    bool EmailsCode => false;
    /// <summary>Scheduled checks open a visible browser window by themselves (the site needs one, but not you).</summary>
    bool OpensWindow => false;
    /// <summary>The site only issues statements for periods with activity (Amex): a month without one is normal.</summary>
    bool QuietMonths => false;
    /// <summary>Reads the date, number and amount printed on a downloaded document; null when it can't.</summary>
    DocumentIdentity? Identify(string path) => null;
    Task<SiteResult> RunAsync(SiteContext context, CancellationToken ct = default);
}

public sealed record ActionContext
{
    public required AccountConfig Account { get; init; }
    public required DocumentRecord Document { get; init; }
    public required IReadOnlyDictionary<string, string> Settings { get; init; }
    public required ISecretProvider Secrets { get; init; }
    public required ILogger Log { get; init; }

    public string Require(string key) =>
        Settings.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v : throw new InvalidDataException($"Action '{Settings.GetValueOrDefault("type")}' on {Account.Id} needs '{key}'.");

    public string? Optional(string key) => Settings.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v : null;
}

public sealed record ActionResult(bool Succeeded, string Summary)
{
    public static ActionResult Ok(string summary) => new(true, summary);
    public static ActionResult Fail(string summary) => new(false, summary);
}

/// <summary>Something done with each new document (record an expense, call a webhook…).</summary>
public interface IDocumentAction
{
    string Type { get; }
    Task<ActionResult> RunAsync(ActionContext context, CancellationToken ct = default);
}

/// <summary>Builds links into the local UI for notifications.</summary>
public sealed record UiLinks(string BaseUrl)
{
    public string Dashboard => BaseUrl;
    public string Account(string id) => $"{BaseUrl}/accounts/{Uri.EscapeDataString(id)}";
    public string Assist(string id) => $"{BaseUrl}/accounts/{Uri.EscapeDataString(id)}?assist=1";
    public string Review => $"{BaseUrl}/review";
    public string Receipts => $"{BaseUrl}/receipts";
}
