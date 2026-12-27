using System.Globalization;

namespace RecurringTasks.Tests;

/// <summary>Berlin: on 31 March 2030 02:00 becomes 03:00, on 27 October 2030 03:00 becomes 02:00.</summary>
public sealed class ScheduleTests
{
    private static readonly TimeZoneInfo Berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");

    private static DateTimeOffset At(string text) => DateTimeOffset.Parse(text, CultureInfo.InvariantCulture);

    private static Schedule Hours(int every, string start) => new() { Kind = Schedule.Hours, Every = every, Start = start };

    private static Schedule Week(string time, params int[] days) => new() { Kind = Schedule.Week, Days = days, Time = time };

    private static Schedule Cron(string cron) => new() { Kind = Schedule.ByCron, Cron = cron };

    /// <summary>The next runs after a moment, with the local time and its offset.</summary>
    private static string[] Runs(Schedule schedule, string after, int count)
    {
        Assert.Null(schedule.Problem(At(after), Berlin));
        var (runs, at) = (new List<string>(), At(after));
        for (var i = 0; i < count; i++)
        {
            at = schedule.Next(at, Berlin)!.Value;
            runs.Add(TimeZoneInfo.ConvertTime(at, Berlin).ToString("MM-dd HH:mm zz", CultureInfo.InvariantCulture));
        }

        return [.. runs];
    }

    [Fact]
    public void Hours_count_from_the_start()
    {
        Assert.Equal(["01-10 09:00 +01", "01-10 14:00 +01"], Runs(Hours(5, "2030-01-10T09:00"), "2030-01-01T00:00+01:00", 2));
        Assert.Equal(["01-10 19:00 +01", "01-11 00:00 +01"], Runs(Hours(5, "2030-01-10T09:00"), "2030-01-10T14:00+01:00", 2)); // not the same moment again
    }

    [Fact]
    public void Hours_are_elapsed_time_over_a_change()
    {
        Assert.Equal(["03-31 10:00 +02", "04-01 10:00 +02"], Runs(Hours(24, "2030-03-30T09:00"), "2030-03-30T09:00+01:00", 2));
        Assert.Equal(["10-27 02:00 +02", "10-27 02:00 +01", "10-27 03:00 +01"], Runs(Hours(1, "2030-10-27T01:00"), "2030-10-27T01:00+02:00", 3));
    }

    [Fact]
    public void A_start_in_the_skipped_hour_is_the_end_of_the_gap_and_in_the_repeated_hour_the_first_one()
    {
        Assert.Equal(["03-31 03:00 +02"], Runs(Hours(24, "2030-03-31T02:30"), "2030-03-01T00:00+01:00", 1));
        Assert.Equal(["10-27 02:30 +02"], Runs(Hours(24, "2030-10-27T02:30"), "2030-10-01T00:00+02:00", 1));
    }

    [Fact]
    public void Days_of_the_week_begin_with_Monday()
    {
        // 7 January 2030 is a Monday
        Assert.Equal(["01-07 09:00 +01", "01-13 09:00 +01", "01-14 09:00 +01"], Runs(Week("09:00", 7, 1), "2030-01-06T09:00+01:00", 3));
    }

    [Fact]
    public void A_daily_time_stays_over_both_changes()
    {
        var daily = Week("09:00", 1, 2, 3, 4, 5, 6, 7);
        Assert.Equal(["03-30 09:00 +01", "03-31 09:00 +02", "04-01 09:00 +02"], Runs(daily, "2030-03-29T12:00+01:00", 3));
        Assert.Equal(["10-26 09:00 +02", "10-27 09:00 +01", "10-28 09:00 +01"], Runs(daily, "2030-10-25T12:00+02:00", 3));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_fixed_time_in_the_skipped_hour_runs_at_its_end_and_in_the_repeated_hour_once(bool cron)
    {
        var schedule = cron ? Cron("30 2 * * *") : Week("02:30", 1, 2, 3, 4, 5, 6, 7);
        Assert.Equal(["03-31 03:00 +02", "04-01 02:30 +02"], Runs(schedule, "2030-03-30T12:00+01:00", 2));
        Assert.Equal(["10-27 02:30 +02", "10-28 02:30 +01"], Runs(schedule, "2030-10-26T12:00+02:00", 2));
    }

    [Fact]
    public void An_interval_runs_in_both_hours_of_the_repeated_one()
    {
        Assert.Equal(["10-27 02:00 +02", "10-27 02:30 +02", "10-27 02:00 +01", "10-27 02:30 +01", "10-27 03:00 +01"],
            Runs(Cron("*/30 * * * *"), "2030-10-27T01:30+02:00", 5));
        Assert.Equal(["03-31 01:30 +01", "03-31 03:00 +02"], Runs(Cron("*/30 * * * *"), "2030-03-31T01:00+01:00", 2));
    }

    [Theory]
    [InlineData("0 9 * * MON-FRI", null)]
    [InlineData("0 9 * MAR THU", null)]
    [InlineData("  0   9 * * 1 ", null)]
    [InlineData("0 9 L * *", null)]
    [InlineData("", "cron")]
    [InlineData("0 9 * *", "cron")]
    [InlineData("0 0 9 * * 1", "cron")]
    [InlineData("61 9 * * *", "cron")]
    [InlineData("@daily", "cron")]
    [InlineData("H 9 * * *", "cron")]
    [InlineData("0 h(1-5) * * *", "cron")]
    [InlineData("0 9 30 2 *", "never")]
    public void A_cron_expression_has_five_fields_and_a_run(string cron, string? problem) =>
        Assert.Equal(problem, Cron(cron).Clean().Problem(At("2030-01-01T00:00Z"), Berlin));

    [Fact]
    public void A_wrong_field_is_named()
    {
        static string? Problem(Schedule schedule) => schedule.Problem(At("2030-01-01T00:00Z"), Berlin);
        Assert.Equal("every", Problem(Hours(0, "2030-01-10T09:00")));
        Assert.Equal("every", Problem(Hours(721, "2030-01-10T09:00")));
        Assert.Equal("start", Problem(Hours(5, "2030-02-30T09:00")));
        Assert.Equal("start", Problem(Hours(5, "0001-01-01T00:00")));
        Assert.Equal("start", Problem(new Schedule { Kind = Schedule.Hours, Every = 5 }));
        Assert.Equal("days", Problem(Week("09:00")));
        Assert.Equal("days", Problem(Week("09:00", 0)));
        Assert.Equal("time", Problem(Week("24:00", 1)));
        Assert.Equal("kind", Problem(new Schedule()));
    }

    [Fact]
    public void The_same_schedule_written_in_another_way_is_the_same()
    {
        Assert.True(Week("09:00", 5, 1, 5).Clean().Same(Week(" 09:00", 1, 5).Clean()));
        Assert.True(Cron(" 0  9 * * 1").Clean().Same((Cron("0 9 * * 1") with { Time = "10:00" }).Clean()));
        Assert.False(Week("09:00", 1).Clean().Same(Week("09:00", 2).Clean()));
    }
}
