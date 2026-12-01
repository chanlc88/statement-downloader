namespace StatementDownloader.Core;

/// <summary>When the next document is expected, learned from past document dates.</summary>
public sealed record CycleEstimate(
    int IntervalDays,
    int SpreadDays,
    int PostingDelayDays,
    DateOnly LastDocumentDate,
    DateOnly NextExpected,
    DateOnly WindowStart,
    DateOnly WindowEnd);

public static class CycleEstimator
{
    public const int MinimumDocuments = 3;

    /// <param name="documentDates">Dates printed on past documents.</param>
    /// <param name="postingDelays">Days between a document's date and the day it was first found online.</param>
    /// <param name="quietMonths">
    /// The account skips periods without activity: the cycle is the shortest usual interval (as for
    /// gaps), not the median, which the skipped months would stretch.
    /// </param>
    public static CycleEstimate? Estimate(IEnumerable<DateOnly> documentDates, IEnumerable<int> postingDelays, int minSpread = 2, int maxSpread = 7, bool quietMonths = false)
    {
        var dates = documentDates.Distinct().Order().ToList();
        if (dates.Count < MinimumDocuments) return null;

        // Recent behaviour matters most: use at most the last 12 intervals (a year of monthly bills).
        var intervals = dates.Zip(dates.Skip(1), (a, b) => b.DayNumber - a.DayNumber).TakeLast(12).ToList();
        var interval = quietMonths ? GapFinder.Cycle(dates, quiet: true) : (int)Math.Round(Median(intervals), MidpointRounding.AwayFromZero);
        if (interval <= 0) return null;
        // Skipped periods say nothing about how much a statement's date moves.
        if (quietMonths) intervals = intervals.Where(i => i < interval * 3 / 2).DefaultIfEmpty(interval).ToList();

        var deviation = intervals.Max(i => Math.Abs(i - interval));
        var spread = Math.Clamp(deviation, minSpread, maxSpread);

        var delays = postingDelays.Where(d => d >= 0).ToList();
        var delay = delays.Count > 0 ? (int)Math.Round(Median(delays), MidpointRounding.AwayFromZero) : 1;

        var last = dates[^1];
        var next = last.AddDays(interval + delay);
        return new(interval, spread, delay, last, next, next.AddDays(-spread), next.AddDays(spread));
    }

    /// <summary>
    /// How long each document took to appear online, from when it was found. Only documents found
    /// as they came out count: not the backlog fetched on the account's first day of downloads,
    /// and not older documents fetched together with a newer one (catching up after a gap).
    /// </summary>
    public static IEnumerable<int> PostingDelays(IEnumerable<(DateOnly Document, DateOnly Found)> found)
    {
        var list = found.ToList();
        if (list.Count == 0) return [];
        var firstDay = list.Min(f => f.Found);
        return list.Where(f => f.Found != firstDay)
            .GroupBy(f => f.Found)
            .Select(day => day.Max(f => f.Document))
            .Select(newest => list.First(f => f.Document == newest).Found.DayNumber - newest.DayNumber)
            .ToList();
    }

    private static double Median(IReadOnlyList<int> values)
    {
        var sorted = values.Order().ToList();
        var mid = sorted.Count / 2;
        return sorted.Count % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2.0;
    }
}

/// <summary>Per-account scheduling memory.</summary>
public sealed class ScheduleState
{
    public string AccountId { get; set; } = "";
    public DateTimeOffset? LastFullCheckUtc { get; set; }
    public DateTimeOffset? LastSignInAttemptUtc { get; set; }
    /// <summary>Expected date the overdue notice was sent for (so it's sent once per cycle).</summary>
    public DateOnly? OverdueNoticeFor { get; set; }
    public DateOnly? StaleNoticeFor { get; set; }
    /// <summary>
    /// When each configured action (by <see cref="ActionKeys"/>) was first seen. Actions only run on
    /// documents found after that, so adding one doesn't replay it over the whole history.
    /// Null until the first run with stable action keys.
    /// </summary>
    public Dictionary<string, DateTimeOffset>? ActionsSince { get; set; }
    /// <summary>The person says documents start here: months before the oldest on record count as missing.</summary>
    public DateOnly? ExpectFrom { get; set; }
    /// <summary>What's known about missing documents, by <see cref="GapSlot.Key"/>.</summary>
    public Dictionary<string, GapMark>? GapMarks { get; set; }
    /// <summary>What the last gap fill found, in words.</summary>
    public string? LastFill { get; set; }
    public DateTimeOffset? LastFillUtc { get; set; }
    /// <summary>The oldest document the site listed in the last fill.</summary>
    public DateOnly? OldestListed { get; set; }
    /// <summary>
    /// What the person said about whether the account only has statements in months with activity;
    /// null goes by the site's recipe.
    /// </summary>
    public bool? QuietMonths { get; set; }
}

public enum PlannedRun { None, SignInOnly, FullCheck }

public enum ScheduleNotice { None, Overdue, Stale }

public enum SchedulePhase { Learning, Quiet, Preflight, InWindow, Overdue, Stale, Interval }

public sealed record ScheduleDecision(PlannedRun Run, SchedulePhase Phase, string Reason, ScheduleNotice Notice = ScheduleNotice.None, DateOnly? Expected = null);

/// <summary>Pure decision logic: what, if anything, to do for an account right now.</summary>
public static class SchedulePlanner
{
    /// <param name="quietMonths">
    /// The account skips periods without activity: once a window passes with nothing new, the next
    /// window is expected a cycle later, and nothing is late.
    /// </param>
    public static ScheduleDecision Decide(
        AccountConfig account,
        ScheduleDefaults defaults,
        CycleEstimate? estimate,
        ScheduleState state,
        DateTimeOffset now,
        TimeZoneInfo zone,
        bool quietMonths = false,
        DateOnly? lastDocumentDate = null)
    {
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        var checkGap = TimeSpan.FromHours(24.0 / Math.Max(1, defaults.ChecksPerDay));
        // Checked once a week, all together: a window that opened since the last weekly check still
        // counts, and anything not checked since yesterday is checked again.
        var weekly = defaults.WeeklyDay is not null;
        var extend = weekly ? WeeklyGraceDays : 0;

        bool FullDue(TimeSpan gap) => account.Manual || state.LastFullCheckUtc is not { } last || now - last >= (weekly ? TimeSpan.FromHours(20) : gap) - TimeSpan.FromMinutes(5);
        DateTimeOffset StartOf(DateOnly d) => new(d.ToDateTime(TimeOnly.MinValue), zone.GetUtcOffset(d.ToDateTime(TimeOnly.MinValue)));

        if (account.Manual && account.Schedule.Mode == ScheduleMode.Interval)
        {
            var due = lastDocumentDate is { } last ? StartOf(last) + account.Schedule.Interval : StartOf(today);
            var date = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(due, zone).DateTime);
            return now >= due
                ? new(PlannedRun.FullCheck, SchedulePhase.Interval, "document due", Expected: date)
                : new(PlannedRun.None, SchedulePhase.Interval, $"next document due {date:yyyy-MM-dd}", Expected: date);
        }

        // Orders don't come in cycles: with no schedule set, a receipt account is checked once a day.
        if (account.Kind == DocumentKind.Receipt && account.Schedule.Mode == ScheduleMode.Auto)
            return FullDue(TimeSpan.FromDays(1))
                ? new(PlannedRun.FullCheck, SchedulePhase.Interval, "receipts: daily check")
                : new(PlannedRun.None, SchedulePhase.Interval, "receipts: checked today");

        switch (account.Schedule.Mode)
        {
            case ScheduleMode.Interval:
                return FullDue(account.Schedule.Interval)
                    ? new(PlannedRun.FullCheck, SchedulePhase.Interval, $"every {account.Schedule.Every}")
                    : new(PlannedRun.None, SchedulePhase.Interval, "not due yet");

            case ScheduleMode.Window:
                {
                    var (start, end) = FixedWindow(account.Schedule.DayRange, today.AddDays(-extend));
                    if (account.Manual && today >= start && lastDocumentDate is { } last)
                    {
                        // The window describes availability. The statement may have closed before it opened.
                        var previousMonth = new DateOnly(start.Year, start.Month, 1).AddMonths(-1);
                        var (_, previousEnd) = WindowStartingInMonth(account.Schedule.DayRange, previousMonth);
                        if (last > previousEnd)
                            return new(PlannedRun.None, SchedulePhase.InWindow, "document already on record", Expected: start);
                    }
                    return InOrBeforeWindow(start, end, account.Manual ? start : null);
                }

            default:
                if (estimate is null)
                    return FullDue(TimeSpan.FromDays(1))
                        ? new(PlannedRun.FullCheck, SchedulePhase.Learning, $"learning the cycle (needs {CycleEstimator.MinimumDocuments} documents)")
                        : new(PlannedRun.None, SchedulePhase.Learning, "learning the cycle; checked today");

                if (quietMonths)
                {
                    var e = RollForward(estimate, today, extend);
                    return InOrBeforeWindow(e.WindowStart, e.WindowEnd, e.NextExpected);
                }

                if (today > estimate.WindowEnd.AddDays(extend + defaults.OverdueGraceDays))
                    return new(FullDue(TimeSpan.FromDays(7)) ? PlannedRun.FullCheck : PlannedRun.None, SchedulePhase.Stale,
                        $"no new {account.KindWord} since {estimate.LastDocumentDate:yyyy-MM-dd}; weekly check",
                        state.StaleNoticeFor == estimate.NextExpected ? ScheduleNotice.None : ScheduleNotice.Stale, estimate.NextExpected);

                if (today > estimate.WindowEnd.AddDays(extend))
                    return new(FullDue(TimeSpan.FromDays(1)) ? PlannedRun.FullCheck : PlannedRun.None, SchedulePhase.Overdue,
                        $"expected by {estimate.WindowEnd:yyyy-MM-dd}{(weekly ? "" : "; daily check")}",
                        state.OverdueNoticeFor == estimate.NextExpected ? ScheduleNotice.None : ScheduleNotice.Overdue, estimate.NextExpected);

                return InOrBeforeWindow(estimate.WindowStart, estimate.WindowEnd, estimate.NextExpected);
        }

        ScheduleDecision InOrBeforeWindow(DateOnly start, DateOnly end, DateOnly? expected)
        {
            if (today >= start && today <= end.AddDays(extend))
                return FullDue(checkGap)
                    ? new(PlannedRun.FullCheck, SchedulePhase.InWindow, $"in window {start:MM-dd}–{end:MM-dd}", Expected: expected)
                    : new(PlannedRun.None, SchedulePhase.InWindow, "in window; checked recently", Expected: expected);

            if (account.Manual)
                return new(PlannedRun.None, SchedulePhase.Quiet, $"next window {start:MM-dd}–{end:MM-dd}", Expected: expected);

            var preflight = start.AddDays(-defaults.PreflightDays);
            // A weekly check finds sign-in trouble along with everything else: no separate sign-in first.
            if (!weekly && today >= preflight && today < start)
                return state.LastSignInAttemptUtc is { } s && s >= StartOf(preflight)
                    ? new(PlannedRun.None, SchedulePhase.Preflight, "pre-flight sign-in done", Expected: expected)
                    : new(PlannedRun.SignInOnly, SchedulePhase.Preflight, $"pre-flight sign-in before window opens {start:yyyy-MM-dd}", Expected: expected);

            if (defaults.KeepAliveDays > 0 && (state.LastSignInAttemptUtc is not { } k || now - k >= TimeSpan.FromDays(defaults.KeepAliveDays)))
                return new(PlannedRun.SignInOnly, SchedulePhase.Quiet, "keep-alive sign-in", Expected: expected);

            return new(PlannedRun.None, SchedulePhase.Quiet, $"next window {start:yyyy-MM-dd}–{end:yyyy-MM-dd}", Expected: expected);
        }
    }

    /// <summary>
    /// When the weekly check is set: the start of the week's check (the check day at the start of the
    /// check hours) at or before <paramref name="now"/>.
    /// </summary>
    public static DateTimeOffset WeeklySlot(ScheduleDefaults d, DateTimeOffset now, TimeZoneInfo zone)
    {
        var day = d.WeeklyDay ?? throw new InvalidOperationException("No weekly check day is set.");
        var local = TimeZoneInfo.ConvertTime(now, zone);
        var date = DateOnly.FromDateTime(local.DateTime);
        while (date.DayOfWeek != day) date = date.AddDays(-1);
        var at = date.ToDateTime(d.CheckSpan.From);
        if (at > local.DateTime) at = at.AddDays(-7);
        return new DateTimeOffset(at, zone.GetUtcOffset(at));
    }

    /// <summary>Whether <paramref name="now"/> is inside the check hours.</summary>
    public static bool InCheckHours(ScheduleDefaults d, DateTimeOffset now, TimeZoneInfo zone)
    {
        var (from, to) = d.CheckSpan;
        var t = TimeOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        return from < to ? t >= from && t < to : t >= from || t < to;
    }

    /// <summary>
    /// Whether the weekly check should run now: inside the check hours, and none has run since this
    /// week's check day began (so a missed one runs in the check hours of a later day).
    /// </summary>
    public static bool WeeklyCheckDue(ScheduleDefaults d, DateTimeOffset now, TimeZoneInfo zone, DateTimeOffset? lastRun) =>
        d.WeeklyDay is not null && InCheckHours(d, now, zone) && (lastRun is not { } last || last < WeeklySlot(d, now, zone));

    /// <summary>When the next weekly check can start: now's slot if it hasn't run yet, otherwise next week's.</summary>
    public static DateTimeOffset NextWeeklyCheck(ScheduleDefaults d, DateTimeOffset now, TimeZoneInfo zone, DateTimeOffset? lastRun)
    {
        var slot = WeeklySlot(d, now, zone);
        if (lastRun is { } last && last >= slot) return slot.AddDays(7);
        if (InCheckHours(d, now, zone)) return now;
        // Missed: the next time the check hours begin.
        var local = TimeZoneInfo.ConvertTime(now, zone);
        var at = DateOnly.FromDateTime(local.DateTime).ToDateTime(d.CheckSpan.From);
        if (at <= local.DateTime) at = at.AddDays(1);
        return new DateTimeOffset(at, zone.GetUtcOffset(at));
    }

    /// <summary>
    /// When accounts are checked once a week: how many days after a window ends it still counts as
    /// open, so a window that falls between two weekly checks is checked at the second.
    /// </summary>
    public const int WeeklyGraceDays = 6;

    /// <summary>The estimate's window moved on by whole cycles until it ends (plus <paramref name="graceDays"/>) today or later.</summary>
    public static CycleEstimate RollForward(CycleEstimate e, DateOnly today, int graceDays = 0)
    {
        var monthly = e.IntervalDays is >= 26 and <= 34;
        for (var i = 1; e.WindowEnd.AddDays(graceDays) < today && i < 1000; i++)
        {
            var next = monthly ? e.NextExpected.AddMonths(1) : e.NextExpected.AddDays(e.IntervalDays);
            e = e with { NextExpected = next, WindowStart = next.AddDays(-e.SpreadDays), WindowEnd = next.AddDays(e.SpreadDays) };
        }
        return e;
    }

    /// <summary>The fixed day-of-month window containing <paramref name="today"/>, or the next one.</summary>
    public static (DateOnly Start, DateOnly End) FixedWindow((int From, int To) days, DateOnly today)
    {
        var thisMonth = new DateOnly(today.Year, today.Month, 1);
        foreach (var monthStart in new[] { thisMonth.AddMonths(-1), thisMonth, thisMonth.AddMonths(1) })
        {
            var (start, end) = WindowStartingInMonth(days, monthStart);
            if (today <= end) return (start, end);
        }
        throw new InvalidOperationException("unreachable");
    }
    private static (DateOnly Start, DateOnly End) WindowStartingInMonth((int From, int To) days, DateOnly month)
    {
        static DateOnly Day(DateOnly month, int day) => new(month.Year, month.Month, Math.Min(day, DateTime.DaysInMonth(month.Year, month.Month)));
        var endMonth = days.To >= days.From ? month : month.AddMonths(1);
        return (Day(month, days.From), Day(endMonth, days.To));
    }
}

public interface IScheduleStateStore
{
    Task<ScheduleState> GetAsync(string accountId, CancellationToken ct = default);
    Task SaveAsync(ScheduleState state, CancellationToken ct = default);
}

public sealed class JsonScheduleStateStore(AppPaths paths) : IScheduleStateStore
{
    private string FilePath => paths.File("schedule-state.json");

    public async Task<ScheduleState> GetAsync(string accountId, CancellationToken ct = default) =>
        (await JsonFile.ReadAsync<List<ScheduleState>>(FilePath, ct))?.FirstOrDefault(s => s.AccountId == accountId)
        ?? new ScheduleState { AccountId = accountId };

    public Task SaveAsync(ScheduleState state, CancellationToken ct = default) =>
        JsonFile.UpdateAsync<List<ScheduleState>>(FilePath, all =>
        {
            all.RemoveAll(s => s.AccountId == state.AccountId);
            all.Add(state);
        }, ct);
}
