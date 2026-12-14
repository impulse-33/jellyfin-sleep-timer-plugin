using MediaBrowser.Model.Session;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.SleepTimer.Tests;

public class SleepTimerManagerTests
{
    private static SleepTimerManager CreateManager(FakeSessionManager fake, int graceSeconds = 60, bool popup = true)
    {
        var manager = new SleepTimerManager(fake.Instance, NullLogger.Instance);
        manager.UpdateConfiguration(graceSeconds, popup, enableVolumeFade: false);
        return manager;
    }

    [Fact]
    public void StartTimer_stores_a_running_timer_for_the_session()
    {
        var fake = new FakeSessionManager();
        var manager = CreateManager(fake);

        manager.StartTimer("s1", Guid.NewGuid(), 30);
        var timer = manager.GetTimer("s1");

        Assert.NotNull(timer);
        Assert.Equal(SleepTimerState.Running, timer.State);
        Assert.Equal(30, timer.DurationMinutes);
        Assert.InRange(timer.Remaining.TotalMinutes, 29.9, 30.0);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(1441)]
    public void StartTimer_ignores_invalid_durations(int minutes)
    {
        var fake = new FakeSessionManager();
        var manager = CreateManager(fake);

        manager.StartTimer("s1", Guid.NewGuid(), minutes);

        Assert.Null(manager.GetTimer("s1"));
    }

    [Fact]
    public void StartTimer_replaces_an_existing_timer_for_the_same_session()
    {
        var fake = new FakeSessionManager();
        var manager = CreateManager(fake);

        manager.StartTimer("s1", Guid.NewGuid(), 30);
        manager.StartTimer("s1", Guid.NewGuid(), 45);

        Assert.Equal(45, manager.GetTimer("s1")!.DurationMinutes);
        Assert.Single(manager.GetAllTimers());
    }

    [Fact]
    public void CancelTimer_removes_the_timer()
    {
        var fake = new FakeSessionManager();
        var manager = CreateManager(fake);
        manager.StartTimer("s1", Guid.NewGuid(), 30);

        manager.CancelTimer("s1");

        Assert.Null(manager.GetTimer("s1"));
        Assert.Empty(fake.Commands);
    }

    [Fact]
    public void ExtendTimer_adds_minutes_and_reports_a_missing_timer()
    {
        var fake = new FakeSessionManager();
        var manager = CreateManager(fake);
        manager.StartTimer("s1", Guid.NewGuid(), 30);
        var before = manager.GetTimer("s1")!.EndTime;

        Assert.True(manager.ExtendTimer("s1", 5));
        Assert.Equal(before.AddMinutes(5), manager.GetTimer("s1")!.EndTime);
        Assert.False(manager.ExtendTimer("unknown", 5));
        Assert.False(manager.ExtendTimer("s1", 0));
    }

    [Fact]
    public async Task PopupResponse_stop_sends_a_stop_command_and_removes_the_timer()
    {
        var fake = new FakeSessionManager();
        var manager = CreateManager(fake);
        manager.StartTimer("s1", Guid.NewGuid(), 30);

        manager.HandlePopupResponse("s1", "stop");
        await Task.Delay(50);

        var command = Assert.Single(fake.Commands);
        Assert.Equal("s1", command.SessionId);
        Assert.Equal(MediaBrowser.Model.Session.PlaystateCommand.Stop, command.Request.Command);
        Assert.Null(manager.GetTimer("s1"));
    }

    [Fact]
    public async Task PopupResponse_continue_cancels_without_a_stop_command()
    {
        var fake = new FakeSessionManager();
        var manager = CreateManager(fake);
        manager.StartTimer("s1", Guid.NewGuid(), 30);

        manager.HandlePopupResponse("s1", "continue");
        await Task.Delay(50);

        Assert.Null(manager.GetTimer("s1"));
        Assert.Empty(fake.Commands);
    }

    [Fact]
    public async Task Monitor_stops_immediately_when_the_popup_is_disabled()
    {
        var fake = new FakeSessionManager();
        var manager = CreateManager(fake, graceSeconds: 0, popup: false);
        manager.StartTimer("s1", Guid.NewGuid(), 1);
        // Force the deadline into the past the way elapsed time would.
        manager.GetTimer("s1")!.EndTime = DateTime.UtcNow.AddSeconds(-1);

        manager.MonitorAllTimersCore();
        await Task.Delay(50);

        Assert.Equal(MediaBrowser.Model.Session.PlaystateCommand.Stop, Assert.Single(fake.Commands).Request.Command);
        Assert.Null(manager.GetTimer("s1"));
    }

    [Fact]
    public async Task Monitor_shows_the_popup_then_hard_stops_after_the_grace_period()
    {
        var fake = new FakeSessionManager();
        var manager = CreateManager(fake, graceSeconds: 1, popup: true);
        manager.StartTimer("s1", Guid.NewGuid(), 1);
        manager.GetTimer("s1")!.EndTime = DateTime.UtcNow.AddSeconds(-1);

        manager.MonitorAllTimersCore();

        var timer = manager.GetTimer("s1");
        Assert.NotNull(timer);
        Assert.Equal(SleepTimerState.PopupPending, timer.State);
        Assert.NotNull(timer.PopupDeadline);
        Assert.Empty(fake.Commands);

        await Task.Delay(1300);
        manager.MonitorAllTimersCore();
        await Task.Delay(50);

        Assert.Equal(MediaBrowser.Model.Session.PlaystateCommand.Stop, Assert.Single(fake.Commands).Request.Command);
        Assert.Null(manager.GetTimer("s1"));
    }
}
