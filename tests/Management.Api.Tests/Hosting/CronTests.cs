using Management.Api.Plugins.Loading;
using Management.Api.Plugins.Sources;
using Management.Api.Tests.Runtime;
using static Management.Api.Tests.Loading.LoadingHelpers;

namespace Management.Api.Tests.Hosting;

public class CronScheduleTests
{
    private static readonly TimeZoneInfo Berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");

    private static CronSchedule Parse(string text)
    {
        var schedule = CronSchedule.Parse(text, out var error);
        Assert.True(schedule is not null, error);
        return schedule!;
    }

    [Fact]
    public void Runs_in_the_given_time_zone()
    {
        // 03:15 in Berlin is 02:15 UTC in winter
        var next = Parse("15 3 * * *").Next(new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero), Berlin);

        Assert.Equal(new DateTimeOffset(2026, 12, 9, 2, 15, 0, TimeSpan.Zero), next);
        Assert.Equal(TimeSpan.Zero, next!.Value.Offset); // the database only stores UTC
    }

    [Fact]
    public void A_time_skipped_by_daylight_saving_runs_once_right_after()
    {
        // 29 March 2026: Berlin jumps from 02:00 to 03:00, so 02:30 doesn't exist that night
        var next = Parse("30 2 * * *").Next(new DateTimeOffset(2026, 3, 28, 12, 0, 0, TimeSpan.Zero), Berlin);

        Assert.Equal(new DateTimeOffset(2026, 3, 29, 1, 0, 0, TimeSpan.Zero), next);
    }

    [Fact]
    public void A_time_that_exists_twice_runs_once()
    {
        // 25 October 2026: Berlin goes back from 03:00 to 02:00, so 02:30 happens twice
        var schedule = Parse("30 2 * * *");
        var first = schedule.Next(new DateTimeOffset(2026, 10, 24, 12, 0, 0, TimeSpan.Zero), Berlin);

        Assert.Equal(new DateTimeOffset(2026, 10, 25, 0, 30, 0, TimeSpan.Zero), first);
        Assert.Equal(new DateTimeOffset(2026, 10, 26, 1, 30, 0, TimeSpan.Zero), schedule.Next(first!.Value, Berlin));
    }

    [Fact]
    public void Seconds_and_macros()
    {
        var start = new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);

        Assert.Equal(start.AddSeconds(30), Parse("*/30 * * * * *").Next(start, TimeZoneInfo.Utc));
        Assert.Equal(start.AddHours(12), Parse("@daily").Next(start, TimeZoneInfo.Utc));
        Assert.Equal(start.AddHours(1), Parse("@hourly").Next(start, TimeZoneInfo.Utc));
    }

    [Theory]
    [InlineData("0 8 * *", "has 4 fields")]
    [InlineData("", "has 0 fields")]
    [InlineData("0 25 * * *", "isn't a valid cron schedule")]
    [InlineData("@sometimes", "isn't a valid cron schedule")]
    public void Explains_invalid_schedules(string text, string message)
    {
        Assert.Null(CronSchedule.Parse(text, out var error));
        Assert.Contains(message, error);
    }
}

public class CronCompilerTests
{
    [Fact]
    public void Each_output_has_its_own_schedule()
    {
        var plugin = Ok(Compile("""
            sources:
              clock:
                type: cron
                emits:
                  morning: { cron: "0 8 * * *" }
                  weekly:
                    cron: "@weekly"
            events:
              report: info on clock.morning, clock.weekly message "Report"
            """));

        var outputs = plugin.Sources["clock"].Outputs;
        Assert.Equal("0 8 * * *", outputs["morning"].Settings["cron"].Text);
        Assert.Equal("@weekly", outputs["weekly"].Settings["cron"].Text);
    }

    [Fact]
    public void The_spec_example_compiles()
    {
        Ok(Compile("""
            sources:
              clock:
                type: cron
                emits:
                  morning: { cron: "0 8 * * *" }
                  appdata: { cron: "0 9 * * *", key: '"appdata"' }
              backrest:
                type: webhook
                token: secret
                emits:
                  backup:
                    key: plan
                    data:
                      plan: request.body.plan

            events:
              backup_done: debug on backrest.backup -> *
              backup_report: |
                info on clock.morning
                message "{{ count(-24h, backup_done) }} backups in the last 24 h"
              appdata_missing: |
                warning on clock.appdata if !within(-26h, backup_done)
                message "No {{ key }} backup in 26 h"
            """));
    }

    public static TheoryData<string, string> Mistakes => new()
    {
        { "daily: {}", "output 'daily' needs a schedule, e.g. cron: \"0 8 * * *\"" },
        { "daily: { cron: \"0 8 * *\" }", "'0 8 * *' has 4 fields" },
        { "daily: { cron: \"0 99 * * *\" }", "isn't a valid cron schedule" },
        { "daily: { cron: \"0 8 * * *\", data: { x: 1 } }", "a cron source has no data to map" },
        { "daily: { cron: \"0 8 * * *\", every: 1d }", "a cron output has 'cron', not 'every'" },
    };

    [Theory]
    [MemberData(nameof(Mistakes))]
    public void Reports_mistakes(string output, string message)
    {
        SingleError(Compile($"sources:\n  clock:\n    type: cron\n    emits:\n      {output}\nevents: {{}}"), message);
    }
}

public sealed class CronHostTests : IAsyncLifetime
{
    private const string Clock = """
        sources:
          clock:
            type: cron
            emits:
              daily: { cron: "0 13 * * *" }
        events:
          report: info on clock.daily message "Daily report"
        """;

    // Starts at EngineHarness.Start, 12:00 UTC (the harness runs in UTC)
    private readonly HostHarness _h = new();

    public async Task InitializeAsync()
    {
        _h.Write("clock.yaml", Clock);
        await _h.StartAsync();
    }

    public async Task DisposeAsync()
    {
        await _h.DisposeAsync();
        _h.DeleteFolder();
    }

    private static readonly DateTimeOffset Today13 = EngineHarness.Start.AddHours(1);

    private DateTimeOffset? NextRun() =>
        _h.Host.Status().Single(p => p.Id == "clock").NextRuns["clock.daily"];

    [Fact]
    public async Task Fires_at_the_scheduled_time_with_that_time()
    {
        Assert.Equal(Today13, NextRun());

        await _h.AdvanceAsync(TimeSpan.FromMinutes(59));
        Assert.Empty(_h.Stored("clock", "report"));

        await _h.AdvanceAsync(TimeSpan.FromSeconds(60.4));
        var report = Assert.Single(_h.Stored("clock", "report"));
        Assert.Equal(Today13, report.Time);
        Assert.Equal("Daily report", report.Message);
        Assert.Equal(Today13.AddDays(1), NextRun());

        // Further ticks don't fire it again
        await _h.AdvanceAsync(TimeSpan.FromSeconds(1));
        Assert.Single(_h.Stored("clock", "report"));
    }

    [Fact]
    public async Task Runs_missed_by_more_than_a_minute_are_skipped()
    {
        // As if the API had hung for two days
        await _h.AdvanceAsync(TimeSpan.FromDays(2));
        Assert.Empty(_h.Stored("clock", "report"));
        Assert.Equal(Today13.AddDays(2), NextRun());

        await _h.AdvanceAsync(TimeSpan.FromHours(1));
        var report = Assert.Single(_h.Stored("clock", "report"));
        Assert.Equal(Today13.AddDays(2), report.Time);
    }

    [Fact]
    public async Task A_reload_keeps_the_next_run_unless_the_schedule_changed()
    {
        _h.Write("clock.yaml", Clock.Replace("Daily report", "Report of the day"));
        await _h.ReloadAsync();
        Assert.Equal(Today13, NextRun());

        _h.Write("clock.yaml", Clock.Replace("0 13 * * *", "30 12 * * *"));
        await _h.ReloadAsync();
        Assert.Equal(EngineHarness.Start.AddMinutes(30), NextRun());

        await _h.AdvanceAsync(TimeSpan.FromMinutes(30));
        Assert.Single(_h.Stored("clock", "report"));
    }

    [Fact]
    public async Task Starting_after_a_run_was_due_doesnt_fire_it()
    {
        // A second API instance on the same store, started at 13:00:30: the 13:00 run is past
        var later = new HostHarness(_h.Store, new ManualTime(Today13.AddSeconds(30)));
        try
        {
            later.Write("clock.yaml", Clock);
            await later.StartAsync();
            await later.AdvanceAsync(TimeSpan.FromSeconds(1));

            Assert.Empty(later.Stored("clock", "report"));
            Assert.Equal(Today13.AddDays(1), later.Host.Status().Single(p => p.Id == "clock").NextRuns["clock.daily"]);
        }
        finally
        {
            await later.DisposeAsync();
            later.DeleteFolder();
        }
    }
}
