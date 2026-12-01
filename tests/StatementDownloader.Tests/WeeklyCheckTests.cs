using Microsoft.Extensions.Logging.Abstractions;
using StatementDownloader.Core;

namespace StatementDownloader.Tests;

public class WeeklyScheduleTests
{
    private static readonly TimeZoneInfo Utc = TimeZoneInfo.Utc;
    private static readonly ScheduleDefaults Daily = new();
    private static readonly ScheduleDefaults Weekly = new() { CheckDay = "Saturday" };
    private static readonly AccountConfig Card = new() { Id = "card", FileName = "{date:yyyy-MM-dd}.pdf" };
    // Expected Wed Dec 16 2026, window Mon Dec 14 – Fri Dec 18: between two Saturdays (12th and 19th).
    private static readonly CycleEstimate Est = new(30, 2, 1, new(2026, 11, 16), new(2026, 12, 16), new(2026, 12, 14), new(2026, 12, 18));

    private static DateTimeOffset At(int month, int day, int hour = 3) => new(2026, month, day, hour, 0, 0, TimeSpan.Zero);
    private static ScheduleDecision Decide(ScheduleDefaults d, DateTimeOffset now, CycleEstimate? e = null, bool quiet = false) =>
        SchedulePlanner.Decide(Card, d, e ?? Est, new ScheduleState { AccountId = "card" }, now, Utc, quiet);

    [Fact]
    public void A_window_between_two_weekly_checks_is_checked_at_the_second()
    {
        Assert.Equal(PlannedRun.None, Decide(Weekly, At(12, 12)).Run);
        var d = Decide(Weekly, At(12, 19));
        Assert.Equal(PlannedRun.FullCheck, d.Run);
        Assert.Equal(SchedulePhase.InWindow, d.Phase);
        Assert.Equal(ScheduleNotice.None, d.Notice);
        // Checked each in its own window, the 19th is already late.
        Assert.Equal(SchedulePhase.Overdue, Decide(Daily, At(12, 19)).Phase);
    }

    [Fact]
    public void No_separate_sign_in_before_the_window()
    {
        Assert.Equal(PlannedRun.SignInOnly, Decide(Daily, At(12, 12)).Run);
        Assert.Equal(PlannedRun.None, Decide(Weekly, At(12, 12)).Run);
    }

    [Fact]
    public void Late_only_once_the_next_weekly_check_has_passed_too()
    {
        Assert.Equal(SchedulePhase.InWindow, Decide(Weekly, At(12, 24)).Phase);
        var late = Decide(Weekly, At(12, 26));
        Assert.Equal(SchedulePhase.Overdue, late.Phase);
        Assert.Equal(PlannedRun.FullCheck, late.Run);
        Assert.Equal(ScheduleNotice.Overdue, late.Notice);
    }

    [Fact]
    public void A_quiet_month_window_between_checks_is_still_checked()
    {
        // Rolled forward by the person's rule only once the next weekly check has passed it too.
        var rolled = SchedulePlanner.RollForward(Est, new(2026, 12, 19), SchedulePlanner.WeeklyGraceDays);
        Assert.Equal(Est, rolled);
        Assert.Equal(PlannedRun.FullCheck, Decide(Weekly, At(12, 19), rolled, quiet: true).Run);
        Assert.Equal(new DateOnly(2027, 1, 16), SchedulePlanner.RollForward(Est, new(2026, 12, 26), SchedulePlanner.WeeklyGraceDays).NextExpected);
    }

    [Fact]
    public void Runs_once_a_week_inside_the_check_hours()
    {
        var lastSat = At(12, 5, 2);
        Assert.True(SchedulePlanner.WeeklyCheckDue(Weekly, At(12, 12, 2), Utc, lastSat));
        Assert.True(SchedulePlanner.WeeklyCheckDue(Weekly, At(12, 12, 6), Utc, lastSat));
        // Not during the day, and not twice.
        Assert.False(SchedulePlanner.WeeklyCheckDue(Weekly, At(12, 12, 7), Utc, lastSat));
        Assert.False(SchedulePlanner.WeeklyCheckDue(Weekly, At(12, 12, 4), Utc, At(12, 12, 2)));
        Assert.False(SchedulePlanner.WeeklyCheckDue(Weekly, At(12, 10, 3), Utc, lastSat));
        Assert.False(SchedulePlanner.WeeklyCheckDue(Daily, At(12, 12, 3), Utc, lastSat));
    }

    [Fact]
    public void A_missed_week_checks_on_a_later_night_not_during_the_day()
    {
        var lastSat = At(12, 5, 2);
        Assert.False(SchedulePlanner.WeeklyCheckDue(Weekly, At(12, 13, 14), Utc, lastSat));
        Assert.True(SchedulePlanner.WeeklyCheckDue(Weekly, At(12, 14, 3), Utc, lastSat));
        Assert.Equal(At(12, 14, 2), SchedulePlanner.NextWeeklyCheck(Weekly, At(12, 13, 14), Utc, lastSat));
        Assert.Equal(At(12, 19, 2), SchedulePlanner.NextWeeklyCheck(Weekly, At(12, 14, 9), Utc, At(12, 14, 3)));
    }

    [Fact]
    public void Check_hours_may_run_past_midnight()
    {
        var late = new ScheduleDefaults { CheckDay = "saturday", CheckHours = "23:00-04:00" };
        Assert.True(SchedulePlanner.WeeklyCheckDue(late, At(12, 13, 1), Utc, At(12, 5, 23)));
        Assert.False(SchedulePlanner.WeeklyCheckDue(late, At(12, 12, 1), Utc, At(12, 5, 23)));
    }

    [Fact]
    public void Bad_settings_are_rejected()
    {
        Assert.Throws<InvalidDataException>(() => ScheduleDefaults.ParseDay("someday"));
        Assert.Throws<InvalidDataException>(() => ScheduleDefaults.ParseHours("2am-7am"));
        Assert.Null(ScheduleDefaults.ParseDay(" "));
        Assert.Equal(DayOfWeek.Sunday, ScheduleDefaults.ParseDay("SUNDAY"));
    }

    [Fact]
    public void Settings_can_add_and_remove_the_check_day()
    {
        const string yaml = "documentsRoot: C:/docs\n\naccounts:\n  - id: a\n    site: s\n    credential: c\n    folder: a\n    fileName: \"{date:yyyy-MM-dd}.pdf\"\n";
        var on = ConfigEditor.SetScheduleEntry(ConfigEditor.SetScheduleEntry(yaml, "checkDay", "saturday"), "checkHours", "\"01:00-05:00\"");
        var config = ConfigLoader.Parse(on);
        Assert.Equal(DayOfWeek.Saturday, config.Schedule.WeeklyDay);
        Assert.Equal("01:00-05:00", config.Schedule.CheckHours);
        var off = ConfigEditor.SetScheduleEntry(on, "checkDay", null);
        Assert.Null(ConfigLoader.Parse(off).Schedule.WeeklyDay);
    }
}

public sealed class WeeklySummaryTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("sd-weekly-").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Phone : INotificationChannel
    {
        public List<Notification> Sent { get; } = [];
        public string Name => "phone";
        public Task SendAsync(Notification n, CancellationToken ct = default) { Sent.Add(n); return Task.CompletedTask; }
    }

    private (NotificationCenter, Phone, Clock) Center(DateTimeOffset now)
    {
        var phone = new Phone();
        var clock = new Clock(now);
        var config = new NotificationConfig
        {
            QuietHours = "22:00-07:00",
            Routes = new() { ["actionNeeded"] = ["phone"], ["headsUp"] = ["phone"], ["info"] = ["phone"] },
        };
        var center = new NotificationCenter([phone], config, new ScheduleDefaults { CheckDay = "saturday" }, new AppPaths(Path.Combine(_dir, "config.yaml"), _dir),
            clock, TimeZoneInfo.Utc, NullLogger<NotificationCenter>.Instance);
        return (center, phone, clock);
    }

    private static Notification N(NotificationLevel level, string title) => new() { Level = level, Title = title, Message = "details" };

    [Fact]
    public async Task Everything_from_the_check_comes_in_one_summary_after_quiet_hours()
    {
        var (center, phone, clock) = Center(new DateTimeOffset(2026, 12, 5, 12, 0, 0, TimeSpan.Zero));
        await center.RaiseAsync("auth:old", N(NotificationLevel.ActionNeeded, "Old: can't sign in"));
        phone.Sent.Clear();

        clock.Now = new DateTimeOffset(2026, 12, 12, 3, 0, 0, TimeSpan.Zero);
        center.BeginBatch();
        await center.RaiseAsync("auth:bank", N(NotificationLevel.ActionNeeded, "Bank: needs you to sign in"));
        await center.RaiseAsync("overdue:card", N(NotificationLevel.HeadsUp, "Card: statement is late"));
        await center.NotifyAsync(N(NotificationLevel.Info, "Water: new bill"));
        await center.RaiseAsync("documents:gone", N(NotificationLevel.ActionNeeded, "Gone: failed"));
        await center.ResolveAsync("documents:gone");
        await center.FlushBatchAsync("http://localhost");
        Assert.Empty(phone.Sent);   // quiet hours

        clock.Now = new DateTimeOffset(2026, 12, 12, 7, 0, 0, TimeSpan.Zero);
        await center.SendDueAsync();
        var summary = Assert.Single(phone.Sent);
        Assert.Equal(NotificationLevel.ActionNeeded, summary.Level);
        Assert.StartsWith("Weekly check: 2 need you, 1 heads-up, 1 update", summary.Title);
        Assert.Contains("Bank: needs you to sign in", summary.Message);
        Assert.Contains("Still open: Old: can't sign in", summary.Message);
        Assert.Contains("Card: statement is late", summary.Message);
        Assert.Contains("Water: new bill", summary.Message);
        Assert.DoesNotContain("Gone", summary.Message);
    }

    [Fact]
    public async Task No_daily_reminders_between_weekly_checks()
    {
        var (center, phone, clock) = Center(new DateTimeOffset(2026, 12, 5, 12, 0, 0, TimeSpan.Zero));
        await center.RaiseAsync("auth:bank", N(NotificationLevel.ActionNeeded, "Bank: needs you"));
        phone.Sent.Clear();
        clock.Now = clock.Now.AddDays(3);
        await center.SendDueAsync();
        Assert.Empty(phone.Sent);
    }

    [Fact]
    public async Task Nothing_new_and_nothing_open_sends_nothing()
    {
        var (center, phone, _) = Center(new DateTimeOffset(2026, 12, 12, 8, 0, 0, TimeSpan.Zero));
        center.BeginBatch();
        await center.FlushBatchAsync();
        Assert.Empty(phone.Sent);
    }
}
