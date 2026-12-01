namespace StatementDownloader.Core;

/// <summary>
/// Applies a newly loaded config to the one the running agent uses, so edits to config.yaml take
/// effect without a restart. Objects other parts hold on to (schedule defaults, notification
/// settings) are updated in place; accounts are swapped as a new list, so a check already going
/// through the old list finishes with the settings it started with.
/// </summary>
public static class ConfigReload
{
    /// <summary>
    /// Copies <paramref name="fresh"/> into <paramref name="live"/>. Returns the settings that
    /// changed but only take effect after a restart (they're wired up when the agent starts).
    /// </summary>
    public static IReadOnlyList<string> Apply(AppConfig live, AppConfig fresh)
    {
        var restart = new List<string>();
        if (live.Ui.Port != fresh.Ui.Port) restart.Add("ui.port");
        if (live.Secrets.Bitwarden.ApiUrl != fresh.Secrets.Bitwarden.ApiUrl
            || live.Secrets.Bitwarden.IdentityUrl != fresh.Secrets.Bitwarden.IdentityUrl) restart.Add("secrets");
        if (!SameMaps(live.Notifications.Channels, fresh.Notifications.Channels)) restart.Add("notifications.channels");

        live.DocumentsRoot = fresh.DocumentsRoot;
        live.Mailbox = fresh.Mailbox;
        live.Receipts = fresh.Receipts;

        var s = live.Schedule; var f = fresh.Schedule;
        s.PreflightDays = f.PreflightDays; s.ChecksPerDay = f.ChecksPerDay; s.OverdueGraceDays = f.OverdueGraceDays;
        s.MinSpreadDays = f.MinSpreadDays; s.MaxSpreadDays = f.MaxSpreadDays; s.KeepAliveDays = f.KeepAliveDays;
        s.ExpiryWarningDays = f.ExpiryWarningDays; s.ReminderHours = f.ReminderHours;
        s.CheckDay = f.CheckDay; s.CheckHours = f.CheckHours;

        var n = live.Notifications; var fn = fresh.Notifications;
        n.Enabled = fn.Enabled; n.Groups = fn.Groups; n.Routes = fn.Routes;
        n.QuietHours = fn.QuietHours; n.Digest = fn.Digest; n.DigestHour = fn.DigestHour;

        live.Accounts = fresh.Accounts;
        return restart;
    }

    private static bool SameMaps(List<Dictionary<string, string>> a, List<Dictionary<string, string>> b) =>
        a.Count == b.Count && a.Zip(b).All(p => p.First.Count == p.Second.Count
            && p.First.All(kv => p.Second.TryGetValue(kv.Key, out var v) && v == kv.Value));
}
