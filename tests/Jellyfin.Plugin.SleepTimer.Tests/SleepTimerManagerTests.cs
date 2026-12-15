using MediaBrowser.Model.Session;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.SleepTimer.Tests;

/// <summary>
/// Lifecycle of the timer state machine, driven on a fake clock: the tests
/// advance time and call <see cref="SleepTimerManager.Tick"/> instead of
/// waiting for real seconds.
/// </summary>
public class SleepTimerManagerTests : IDisposable
{
    private static readonly TimeSpan Grace = SleepTimerManager.PlaybackResumeGrace;
    private static readonly TimeSpan JustOver = TimeSpan.FromMilliseconds(50);

    private readonly FakeSessionManager _fake = new();
    private readonly ManualClock _clock = new(DateTimeOffset.UtcNow);
    private static readonly TimerCaller Admin = new(Guid.NewGuid(), IsAdmin: true);
    private readonly List<SleepTimerManager> _managers = new();

    private SleepTimerManager CreateManager(int graceSeconds = 60, bool popup = true, bool fade = false)
    {
        var manager = new SleepTimerManager(_fake.Instance, NullLogger.Instance, _clock);
        manager.UpdateConfiguration(graceSeconds, popup, fade);
        _managers.Add(manager);
        return manager;
    }

    public void Dispose()
    {
        foreach (var manager in _managers)
        {
            manager.Dispose();
        }
    }

    private DateTime Now => _clock.GetUtcNow().UtcDateTime;

    [Fact]
    public void StartTimer_stores_a_running_timer_for_the_session()
    {
        var manager = CreateManager();

        var timer = manager.StartTimer("s1", Guid.NewGuid(), 30);

        Assert.NotNull(manager.GetTimer("s1"));
        Assert.Equal(SleepTimerState.Running, timer!.State);
        Assert.Equal(Now.AddMinutes(30), timer.EndTime);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(SleepTimerManager.MaxDurationMinutes + 1)]
    public void StartTimer_rejects_invalid_durations(int minutes)
    {
        var manager = CreateManager();

        Assert.Null(manager.StartTimer("s1", Guid.NewGuid(), minutes));
        Assert.Null(manager.GetTimer("s1"));
    }

    [Fact]
    public void StartTimer_replaces_an_existing_timer_for_the_same_session()
    {
        var manager = CreateManager();
        manager.StartTimer("s1", Guid.NewGuid(), 30);

        manager.StartTimer("s1", Guid.NewGuid(), 45);

        Assert.Equal(Now.AddMinutes(45), manager.GetTimer("s1")!.EndTime);
        Assert.Single(manager.GetAllTimers());
    }

    [Fact]
    public void CancelTimer_removes_the_timer()
    {
        var manager = CreateManager();
        manager.StartTimer("s1", Guid.NewGuid(), 30);

        manager.CancelTimer("s1", Admin);

        Assert.Null(manager.GetTimer("s1"));
        Assert.Empty(_fake.Commands);
    }

    [Fact]
    public void ExtendTimer_adds_minutes_and_reports_a_missing_or_invalid_timer()
    {
        var manager = CreateManager();
        manager.StartTimer("s1", Guid.NewGuid(), 30);
        var before = manager.GetTimer("s1")!.EndTime;

        Assert.NotNull(manager.ExtendTimer("s1", 5, Admin));
        Assert.Equal(before.AddMinutes(5), manager.GetTimer("s1")!.EndTime);
        Assert.Null(manager.ExtendTimer("unknown", 5, Admin));
        Assert.Null(manager.ExtendTimer("s1", 0, Admin));
    }

    [Fact]
    public void ExtendTimer_during_the_popup_returns_the_timer_to_running()
    {
        var manager = CreateManager();
        manager.StartTimer("s1", Guid.NewGuid(), 1);
        _clock.Advance(TimeSpan.FromMinutes(1) + JustOver);
        manager.Tick();
        Assert.Equal(SleepTimerState.PopupPending, manager.GetTimer("s1")!.State);

        Assert.NotNull(manager.ExtendTimer("s1", 5, Admin));

        var timer = manager.GetTimer("s1")!;
        Assert.Equal(SleepTimerState.Running, timer.State);
        Assert.Null(timer.PopupDeadline);
        Assert.False(timer.FadeEnabled);
    }

    [Fact]
    public async Task PopupResponse_stop_sends_a_stop_command_and_removes_the_timer()
    {
        var manager = CreateManager();
        manager.StartTimer("s1", Guid.NewGuid(), 1);
        _clock.Advance(TimeSpan.FromMinutes(1) + JustOver);
        manager.Tick();
        Assert.Equal(SleepTimerState.PopupPending, manager.GetTimer("s1")!.State);

        Assert.True(manager.HandlePopupResponse("s1", "stop", Admin));
        await Task.Delay(50);

        var command = Assert.Single(_fake.Commands);
        Assert.Equal("s1", command.SessionId);
        Assert.Equal(PlaystateCommand.Stop, command.Request.Command);
        Assert.Null(manager.GetTimer("s1"));
    }

    [Fact]
    public async Task PopupResponse_continue_cancels_without_a_stop_command()
    {
        var manager = CreateManager();
        manager.StartTimer("s1", Guid.NewGuid(), 1);
        _clock.Advance(TimeSpan.FromMinutes(1) + JustOver);
        manager.Tick();

        Assert.True(manager.HandlePopupResponse("s1", "continue", Admin));
        await Task.Delay(50);

        Assert.Null(manager.GetTimer("s1"));
        Assert.Empty(_fake.Commands);
    }

    [Fact]
    public void PopupResponse_is_refused_while_the_timer_is_running()
    {
        // "stop"/"continue" without a dialog behind them are a cancel and a remote stop;
        // the manager only accepts an answer while PopupPending.
        var manager = CreateManager();
        var session = _fake.AddSession(playing: true);
        manager.StartTimer(session.Id, Guid.NewGuid(), 30);

        Assert.False(manager.HandlePopupResponse(session.Id, "stop", Admin));
        Assert.False(manager.HandlePopupResponse(session.Id, "continue", Admin));
        Thread.Sleep(50);

        Assert.Empty(_fake.Commands);
        Assert.Equal(SleepTimerState.Running, manager.GetTimer(session.Id)!.State);
    }

    [Fact]
    public void A_popup_response_naming_a_replaced_timer_leaves_the_replacement_alone()
    {
        var manager = CreateManager(graceSeconds: 300);
        var userId = Guid.NewGuid();
        var first = manager.StartTimer("s1", userId, 1)!;
        _clock.Advance(TimeSpan.FromMinutes(1) + JustOver);
        manager.Tick(); // first timer's dialog is pending
        var second = manager.StartTimer("s1", userId, 1)!;
        _clock.Advance(TimeSpan.FromMinutes(1) + JustOver);
        manager.Tick(); // the replacement is PopupPending too, so only the id can tell them apart
        Assert.Equal(SleepTimerState.PopupPending, manager.GetTimer("s1")!.State);
        Assert.NotEqual(first.TimerId, second.TimerId);

        Assert.False(manager.HandlePopupResponse("s1", "stop", new TimerCaller(userId, false), first.TimerId));
        Assert.False(manager.CancelTimer("s1", new TimerCaller(userId, false), first.TimerId));
        Assert.Null(manager.ExtendTimer("s1", 5, new TimerCaller(userId, false), first.TimerId));

        // The current instance accepts the answer.
        Assert.True(manager.HandlePopupResponse("s1", "continue", new TimerCaller(userId, false), second.TimerId));
        Assert.Null(manager.GetTimer("s1"));
    }

    [Fact]
    public void An_owner_may_cancel_and_a_stranger_may_not()
    {
        var manager = CreateManager();
        var userId = Guid.NewGuid();
        manager.StartTimer("s1", userId, 30);

        Assert.False(manager.CancelTimer("s1", new TimerCaller(Guid.NewGuid(), false)));
        Assert.Null(manager.ExtendTimer("s1", 5, new TimerCaller(Guid.NewGuid(), false)));
        Assert.NotNull(manager.GetTimer("s1"));

        Assert.NotNull(manager.ExtendTimer("s1", 5, new TimerCaller(userId, false)));
        Assert.True(manager.CancelTimer("s1", new TimerCaller(userId, false)));
        Assert.Null(manager.GetTimer("s1"));
    }

    [Fact]
    public void GetTimerByUser_leaves_other_users_timers_alone()
    {
        var manager = CreateManager(graceSeconds: 30);
        var alice = Guid.NewGuid();
        var bob = Guid.NewGuid();
        manager.StartTimer("alice-session", alice, 30);
        manager.StartTimer("bob-session", bob, 1);

        // The monitor never runs on its own with ManualClock: Bob's timer is already
        // PopupPending and only a read could notice that its deadline has passed.
        _clock.Advance(TimeSpan.FromMinutes(1) + JustOver);
        manager.Tick();
        _clock.Advance(TimeSpan.FromSeconds(31));

        var forAlice = manager.GetTimersForUser(alice);
        Thread.Sleep(50);

        Assert.Single(forAlice);
        Assert.Equal(alice, forAlice[0].UserId);
        Assert.Empty(_fake.Commands);
    }

    [Fact]
    public async Task A_popup_response_after_the_deadline_stops_and_is_not_accepted()
    {
        // The hard stop wins once the grace period is over: the answer is not honoured
        // (404), and playback is stopped exactly once.
        var manager = CreateManager(graceSeconds: 30);
        manager.StartTimer("s1", Guid.NewGuid(), 1);
        _clock.Advance(TimeSpan.FromMinutes(1) + JustOver);
        manager.Tick(); // PopupPending, deadline in 30 s
        _clock.Advance(TimeSpan.FromSeconds(31));

        Assert.False(manager.HandlePopupResponse("s1", "continue", Admin));
        await Task.Delay(50);

        Assert.Equal(PlaystateCommand.Stop, Assert.Single(_fake.Commands).Request.Command);
        Assert.Null(manager.GetTimer("s1"));
    }

    [Fact]
    public void Disposed_manager_unsubscribes_and_forgets_its_timers()
    {
        var manager = CreateManager();
        var session = _fake.AddSession(playing: true);
        manager.StartTimer(session.Id, Guid.NewGuid(), 30);

        manager.Dispose();

        // The timers went with it...
        Assert.Null(manager.GetTimer(session.Id));

        // ...and the session handlers are detached: a stop report after Dispose cannot
        // reach the manager. Start a fresh timer as a probe (the manager does not refuse
        // one) and raise the event — a still-attached handler would mark it Interrupted.
        manager.StartTimer(session.Id, Guid.NewGuid(), 30);
        _fake.RaisePlaybackStopped(session);
        Assert.Equal(SleepTimerState.Running, manager.GetTimer(session.Id)!.State);
    }

    [Fact]
    public void The_plugin_type_implements_IDisposable()
    {
        // A compile-time contract check: the plugin class exposes IDisposable so the host
        // can release the manager. Plugin.Dispose itself is a three-line forwarder; the
        // manager disposal it calls is covered by the test above.
        Assert.True(typeof(IDisposable).IsAssignableFrom(typeof(Plugin)));
    }

    [Fact]
    public async Task Monitor_stops_immediately_when_the_popup_is_disabled()
    {
        var manager = CreateManager(graceSeconds: 0, popup: false);
        manager.StartTimer("s1", Guid.NewGuid(), 1);
        _clock.Advance(TimeSpan.FromMinutes(1) + JustOver);

        manager.Tick();
        await Task.Delay(50);

        Assert.Equal(PlaystateCommand.Stop, Assert.Single(_fake.Commands).Request.Command);
        Assert.Null(manager.GetTimer("s1"));
    }

    [Fact]
    public async Task Monitor_shows_the_popup_then_hard_stops_after_the_grace_period()
    {
        var manager = CreateManager(graceSeconds: 30);
        manager.StartTimer("s1", Guid.NewGuid(), 1);
        _clock.Advance(TimeSpan.FromMinutes(1) + JustOver);

        manager.Tick();

        var timer = manager.GetTimer("s1");
        Assert.NotNull(timer);
        Assert.Equal(SleepTimerState.PopupPending, timer.State);
        Assert.Equal(Now.AddSeconds(30), timer.PopupDeadline);
        Assert.Empty(_fake.Commands);

        _clock.Advance(TimeSpan.FromSeconds(29));
        manager.Tick();
        Assert.Empty(_fake.Commands);

        _clock.Advance(TimeSpan.FromSeconds(2));
        manager.Tick();
        await Task.Delay(50);

        Assert.Equal(PlaystateCommand.Stop, Assert.Single(_fake.Commands).Request.Command);
        Assert.Null(manager.GetTimer("s1"));
    }

    [Theory]
    [InlineData(60, true, 58)]
    [InlineData(3, true, 2)]
    [InlineData(1, true, 1)]
    [InlineData(60, false, 0)]
    public void Fade_length_is_captured_when_the_popup_opens(int graceSeconds, bool fade, int expectedFadeSeconds)
    {
        var manager = CreateManager(graceSeconds: graceSeconds, fade: fade);
        manager.StartTimer("s1", Guid.NewGuid(), 1);
        _clock.Advance(TimeSpan.FromMinutes(1) + JustOver);

        manager.Tick();

        var timer = manager.GetTimer("s1")!;
        Assert.Equal(expectedFadeSeconds, timer.FadeDurationSeconds);
        Assert.Equal(expectedFadeSeconds > 0, timer.FadeEnabled);
    }

    [Fact]
    public void Timer_survives_the_stop_report_that_precedes_the_next_episode()
    {
        // The web client reports Stopped for an ended episode and Playing for the next
        // one a moment later. A sleep timer must carry over that pair of reports.
        var manager = CreateManager();
        var session = _fake.AddSession(playing: true);
        var started = manager.StartTimer(session.Id, Guid.NewGuid(), 30);

        _fake.RaisePlaybackStopped(session);
        _clock.Advance(TimeSpan.FromSeconds(2));
        _fake.RaisePlaybackStart(session);
        _clock.Advance(Grace + TimeSpan.FromSeconds(1));
        manager.Tick();

        var timer = manager.GetTimer(session.Id);
        Assert.NotNull(timer);
        Assert.Equal(SleepTimerState.Running, timer.State);
        Assert.Null(timer.InterruptedAt);
        Assert.Equal(started!.EndTime, timer.EndTime);
    }

    [Fact]
    public void Timer_waits_for_the_resume_grace_period_after_a_stop_then_is_dropped()
    {
        var manager = CreateManager();
        var session = _fake.AddSession(playing: true);
        manager.StartTimer(session.Id, Guid.NewGuid(), 30);

        _fake.RaisePlaybackStopped(session);
        Assert.Equal(SleepTimerState.Interrupted, manager.GetTimer(session.Id)!.State);

        _clock.Advance(Grace - JustOver);
        manager.Tick();
        Assert.NotNull(manager.GetTimer(session.Id));

        _clock.Advance(TimeSpan.FromSeconds(1));
        manager.Tick();
        Assert.Null(manager.GetTimer(session.Id));
    }

    [Fact]
    public void Resumed_timer_whose_end_time_passed_while_stopped_opens_the_popup()
    {
        var manager = CreateManager(graceSeconds: 30);
        var session = _fake.AddSession(playing: true);
        manager.StartTimer(session.Id, Guid.NewGuid(), 1);

        _clock.Advance(TimeSpan.FromSeconds(59));
        _fake.RaisePlaybackStopped(session);
        _clock.Advance(TimeSpan.FromSeconds(11));
        _fake.RaisePlaybackStart(session);
        manager.Tick();

        var timer = manager.GetTimer(session.Id);
        Assert.NotNull(timer);
        Assert.Equal(SleepTimerState.PopupPending, timer.State);
    }

    [Fact]
    public void Session_end_drops_the_timer_immediately()
    {
        var manager = CreateManager();
        var running = _fake.AddSession(playing: true);
        var interrupted = _fake.AddSession(playing: true);
        manager.StartTimer(running.Id, Guid.NewGuid(), 30);
        manager.StartTimer(interrupted.Id, Guid.NewGuid(), 30);
        _fake.RaisePlaybackStopped(interrupted);

        _fake.RaiseSessionEnded(running);
        _fake.RaiseSessionEnded(interrupted);

        Assert.Null(manager.GetTimer(running.Id));
        Assert.Null(manager.GetTimer(interrupted.Id));
    }

    [Fact]
    public void Reading_a_timer_past_its_end_time_already_reports_the_popup()
    {
        // The client asks once when its own countdown reaches zero, which can land
        // before the monitor's next tick. The read itself must move the state on.
        var manager = CreateManager();
        manager.StartTimer("s1", Guid.NewGuid(), 1);
        _clock.Advance(TimeSpan.FromMinutes(1) + JustOver);

        var timer = manager.GetTimer("s1");

        Assert.NotNull(timer);
        Assert.Equal(SleepTimerState.PopupPending, timer.State);
        Assert.Equal(Now.AddSeconds(60), timer.PopupDeadline);
    }

    [Fact]
    public async Task Reading_past_the_popup_deadline_stops_playback_like_the_monitor()
    {
        var manager = CreateManager(graceSeconds: 30);
        manager.StartTimer("s1", Guid.NewGuid(), 1);
        _clock.Advance(TimeSpan.FromMinutes(1) + JustOver);
        manager.Tick();
        Assert.Equal(SleepTimerState.PopupPending, manager.GetTimer("s1")!.State);

        _clock.Advance(TimeSpan.FromSeconds(30) + JustOver);

        Assert.Null(manager.GetTimer("s1"));
        await Task.Delay(50);
        Assert.Equal(PlaystateCommand.Stop, Assert.Single(_fake.Commands).Request.Command);
    }

    [Fact]
    public void A_timer_found_long_after_its_end_time_gets_its_grace_period_from_detection()
    {
        // Same rule as the monitor: the grace period starts when expiry is first seen,
        // so a client that reads the state late still gets the full dialog.
        var manager = CreateManager(graceSeconds: 30);
        manager.StartTimer("s1", Guid.NewGuid(), 1);
        _clock.Advance(TimeSpan.FromMinutes(5));

        var timer = manager.GetTimer("s1");

        Assert.NotNull(timer);
        Assert.Equal(SleepTimerState.PopupPending, timer.State);
        Assert.Equal(Now.AddSeconds(30), timer.PopupDeadline);
        Assert.Empty(_fake.Commands);
    }

    [Fact]
    public async Task A_stop_during_the_popup_keeps_the_deadline_instead_of_restarting_the_grace()
    {
        // Auto-advance in the middle of the "Are you still watching?" window: the
        // timer has already fired, so the stop/start pair must not hand it a second
        // grace period the client has no dialog left to show.
        var manager = CreateManager(graceSeconds: 30);
        var session = _fake.AddSession(playing: true);
        manager.StartTimer(session.Id, Guid.NewGuid(), 1);
        _clock.Advance(TimeSpan.FromMinutes(1) + JustOver);
        manager.Tick();

        var fired = manager.GetTimer(session.Id)!;
        Assert.Equal(SleepTimerState.PopupPending, fired.State);
        var deadline = fired.PopupDeadline;

        _clock.Advance(TimeSpan.FromSeconds(5));
        _fake.RaisePlaybackStopped(session);
        _clock.Advance(TimeSpan.FromSeconds(2));
        _fake.RaisePlaybackStart(session);
        manager.Tick();

        var after = manager.GetTimer(session.Id)!;
        Assert.Equal(SleepTimerState.PopupPending, after.State);
        Assert.Equal(deadline, after.PopupDeadline);

        _clock.Advance(TimeSpan.FromSeconds(25));
        manager.Tick();
        await Task.Delay(50);

        Assert.Single(_fake.Commands);
        Assert.Null(manager.GetTimer(session.Id));
    }

    [Fact]
    public void An_interrupted_timer_past_its_grace_is_dropped_on_a_read_too()
    {
        // The monitor drops it within a second anyway; a read in that window must not
        // advertise a countdown that will never be honoured.
        var manager = CreateManager();
        var session = _fake.AddSession(playing: true);
        manager.StartTimer(session.Id, Guid.NewGuid(), 30);
        _fake.RaisePlaybackStopped(session);

        _clock.Advance(Grace + TimeSpan.FromSeconds(1));

        Assert.Null(manager.GetTimer(session.Id));
    }

    [Fact]
    public async Task Concurrent_reads_at_the_popup_deadline_send_one_stop()
    {
        // The client asks on every OSD rebuild, and those requests land on their own
        // threads. One expiry, one Stop command.
        var manager = CreateManager(graceSeconds: 30);
        manager.StartTimer("s1", Guid.NewGuid(), 1);
        _clock.Advance(TimeSpan.FromMinutes(1) + JustOver);
        manager.Tick();
        _clock.Advance(TimeSpan.FromSeconds(30) + JustOver);

        var readers = Enumerable.Range(0, 8).Select(_ => Task.Run(() => manager.GetTimer("s1"))).ToArray();
        await Task.WhenAll(readers);
        await Task.Delay(100);

        Assert.Single(_fake.Commands);
    }

    [Fact]
    public void StartTimer_records_the_calling_device()
    {
        var manager = CreateManager();

        var started = manager.StartTimer("s1", Guid.NewGuid(), 30, "phone");

        Assert.Equal("phone", started!.DeviceId);
        Assert.Equal("phone", manager.GetTimer("s1")!.DeviceId);
    }

    [Fact]
    public void Extending_a_fired_timer_counts_from_now_not_from_its_past_end_time()
    {
        // The popup is up, so EndTime is already behind the clock. "+5m" must mean five
        // minutes from now, not an instant that is still past — which the next pass would
        // read as "expired again" and re-open the popup.
        var manager = CreateManager(graceSeconds: 300);
        manager.StartTimer("s1", Guid.NewGuid(), 1);
        _clock.Advance(TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(200));
        Assert.Equal(SleepTimerState.PopupPending, manager.GetTimer("s1")!.State);

        Assert.NotNull(manager.ExtendTimer("s1", 5, Admin));

        var timer = manager.GetTimer("s1")!;
        Assert.Equal(SleepTimerState.Running, timer.State);
        Assert.Equal(Now.AddMinutes(5), timer.EndTime);

        manager.Tick();
        Assert.Equal(SleepTimerState.Running, manager.GetTimer("s1")!.State);
    }

    [Fact]
    public async Task Extending_a_timer_whose_deadline_already_passed_stops_it_instead()
    {
        // With the popup disabled there is no pending state to catch: a deadline that
        // passed between monitor ticks means the timer has ended. Reviving it would hand
        // back minutes the viewer never asked to keep.
        var manager = CreateManager(graceSeconds: 0, popup: false);
        manager.StartTimer("s1", Guid.NewGuid(), 1);
        _clock.Advance(TimeSpan.FromMinutes(1) + JustOver);

        Assert.Null(manager.ExtendTimer("s1", 5, Admin));
        await Task.Delay(50);

        Assert.Single(_fake.Commands);
        Assert.Null(manager.GetTimer("s1"));
    }

    [Fact]
    public void Extend_is_capped_at_the_maximum_duration_from_now()
    {
        // Repeated "+30m" taps must not walk a timer days into the future; the same
        // policy limit that bounds a start bounds the result.
        var manager = CreateManager();
        manager.StartTimer("s1", Guid.NewGuid(), 30);

        Assert.NotNull(manager.ExtendTimer("s1", SleepTimerManager.MaxDurationMinutes, Admin));

        Assert.Equal(Now.AddMinutes(SleepTimerManager.MaxDurationMinutes), manager.GetTimer("s1")!.EndTime);
    }

    [Fact]
    public async Task Concurrent_extends_all_land()
    {
        // Two "+5m" taps arrive on separate requests, each with its own controller
        // instance. A lost update shows up as the client and server drifting apart.
        var manager = CreateManager();
        manager.StartTimer("s1", Guid.NewGuid(), 30);
        var before = manager.GetTimer("s1")!.EndTime;

        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => manager.ExtendTimer("s1", 5, Admin))));

        Assert.Equal(before.AddMinutes(40), manager.GetTimer("s1")!.EndTime);
    }

    [Fact]
    public void A_snapshot_cannot_be_used_to_mutate_the_stored_timer()
    {
        // Reads hand out copies: the API serialises them outside the manager's lock,
        // and one caller's mutation must not leak into the next reader.
        var manager = CreateManager();
        manager.StartTimer("s1", Guid.NewGuid(), 30);
        var end = manager.GetTimer("s1")!.EndTime;

        var snapshot = manager.GetTimer("s1")!;
        snapshot.EndTime = end.AddHours(5);
        snapshot.State = SleepTimerState.Interrupted;

        var reread = manager.GetTimer("s1")!;
        Assert.Equal(end, reread.EndTime);
        Assert.Equal(SleepTimerState.Running, reread.State);
    }
}