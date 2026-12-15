using Jellyfin.Plugin.SleepTimer.Services;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.SleepTimer.Tests;

public class SleepTimerServiceTests : IDisposable
{
    private readonly Guid _alice = Guid.NewGuid();
    private readonly Guid _bob = Guid.NewGuid();
    private readonly FakeSessionManager _fake = new();
    private readonly ManualClock _clock = new(DateTimeOffset.UtcNow);
    private readonly List<SleepTimerManager> _managers = new();
    private readonly SleepTimerManager _manager;

    public SleepTimerServiceTests()
    {
        _manager = NewManager();
    }

    private SleepTimerManager NewManager(int graceSeconds = 60, bool enablePopup = true)
    {
        var manager = new SleepTimerManager(_fake.Instance, NullLogger.Instance, _clock);
        manager.UpdateConfiguration(graceSeconds, enablePopup, enableVolumeFade: false);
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

    /// <summary>
    /// Moves the clock. The monitor timer never fires on its own with ManualClock, so a
    /// test can make a timer overdue and see which code path (a read, an action) notices
    /// it first.
    /// </summary>
    private void SetClockAhead(TimeSpan delta) => _clock.Advance(delta);

    private SleepTimerService Create(Guid caller, bool admin = false, string deviceId = "device-caller")
        => ControllerTestExtensions.CreateService(_manager, _fake, ControllerTestExtensions.Caller(caller, admin, deviceId));

    private static Services.StartTimerRequest Start(int minutes, string? sessionId = null) => new() { DurationMinutes = minutes, SessionId = sessionId };

    [Fact]
    public void Request_without_a_user_identity_is_rejected()
    {
        var service = ControllerTestExtensions.CreateService(_manager, _fake);

        Assert.Equal(401, service.GetTimer("s1").Status());
        Assert.Equal(401, service.StartTimer(Start(30)).Status());
        Assert.Equal(401, service.CancelTimer("s1").Status());
        Assert.Equal(401, service.GetTimerByUser(_alice.ToString()).Status());
    }

    [Fact]
    public void Timer_list_is_for_administrators_only()
    {
        var session = _fake.AddSession(userId: _alice, playing: true);
        Create(_alice).StartTimer(Start(30, session.Id));

        Assert.Equal(403, Create(_bob).GetTimers().Status());
        Assert.Equal(403, Create(_alice).GetTimers().Status());

        var list = Create(_alice, admin: true).GetTimers();
        Assert.Equal(200, list.Status());
        Assert.Single(list.Body<System.Collections.IEnumerable>());
    }

    [Fact]
    public void Start_binds_to_the_callers_most_recently_active_playing_session()
    {
        _fake.AddSession(userId: _alice, deviceId: "old", playing: true, lastActivity: DateTime.UtcNow.AddMinutes(-10));
        var recent = _fake.AddSession(userId: _alice, deviceId: "recent", playing: true);
        _fake.AddSession(userId: _bob, playing: true);

        var result = Create(_alice).StartTimer(Start(30));

        Assert.Equal(200, result.Status());
        Assert.Equal(recent.Id, result.Fields()["sessionId"]);

        // The newest session of all is idle: recency must not outrank "is playing".
        _fake.AddSession(userId: _alice, deviceId: "idle", playing: false, lastActivity: DateTime.UtcNow.AddMinutes(5));
        Assert.Equal(recent.Id, Create(_alice).StartTimer(Start(30)).Fields()["sessionId"]);
    }

    [Fact]
    public void Administrators_may_read_and_cancel_another_users_timer()
    {
        var session = _fake.AddSession(userId: _alice, playing: true);
        Create(_alice).StartTimer(Start(30, session.Id));
        var admin = Create(_bob, admin: true);

        Assert.Equal(200, admin.GetTimer(session.Id).Status());
        Assert.Equal(200, admin.GetTimerByUser(_alice.ToString()).Status());
        Assert.Equal(200, admin.CancelTimer(session.Id).Status());
        Assert.Equal(404, Create(_alice).GetTimer(session.Id).Status());
    }

    [Fact]
    public void Timer_list_names_every_session_and_owner_for_the_administrator()
    {
        var a = _fake.AddSession(userId: _alice, playing: true);
        var b = _fake.AddSession(userId: _bob, playing: true);
        Create(_alice).StartTimer(Start(30, a.Id));
        Create(_bob).StartTimer(Start(15, b.Id));

        var result = Create(_alice, admin: true).GetTimers();
        var json = System.Text.Json.JsonSerializer.Serialize(result.Body<System.Collections.IEnumerable>());

        Assert.Equal(200, result.Status());
        Assert.Contains(a.Id, json);
        Assert.Contains(b.Id, json);
        Assert.Contains(_alice.ToString(), json);
        Assert.Contains(_bob.ToString(), json);
    }

    [Fact]
    public void Start_without_a_playing_session_is_a_client_error()
    {
        Assert.Equal(400, Create(_alice).StartTimer(Start(30)).Status());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(1441)]
    public void Start_rejects_out_of_range_durations(int minutes)
    {
        _fake.AddSession(userId: _alice, playing: true);

        Assert.Equal(400, Create(_alice).StartTimer(Start(minutes)).Status());
    }

    [Fact]
    public void Start_with_another_users_session_does_not_confirm_it_exists()
    {
        var bobs = _fake.AddSession(userId: _bob, playing: true);

        Assert.Equal(404, Create(_alice).StartTimer(Start(30, bobs.Id)).Status());
        Assert.Equal(404, Create(_alice).StartTimer(Start(30, "missing")).Status());
    }

    [Fact]
    public void Another_users_timer_is_not_found_for_read_cancel_and_extend()
    {
        var session = _fake.AddSession(userId: _alice, playing: true);
        Create(_alice).StartTimer(Start(30, session.Id));

        var bob = Create(_bob);
        Assert.Equal(404, bob.GetTimer(session.Id).Status());
        Assert.Equal(404, bob.GetTimerByUser(_alice.ToString()).Status());
        Assert.Equal(404, bob.CancelTimer(session.Id).Status());
        Assert.Equal(404, bob.ExtendTimer(new Services.ExtendTimerRequest { SessionId = session.Id, AdditionalMinutes = 5 }).Status());
        Assert.Equal(404, bob.PopupResponse(new Services.PopupResponseRequest { SessionId = session.Id, Action = "stop" }).Status());

        // Alice's own timer survived Bob's attempts.
        Assert.Equal(200, Create(_alice).GetTimer(session.Id).Status());
    }

    [Fact]
    public void TimerByUser_returns_the_callers_own_timer_only()
    {
        var session = _fake.AddSession(userId: _alice, playing: true);
        Create(_alice).StartTimer(Start(30, session.Id));

        var own = Create(_alice).GetTimerByUser(_alice.ToString());
        Assert.Equal(200, own.Status());
        Assert.Equal("Running", own.Fields()["State"]);

        Assert.Equal(400, Create(_alice).GetTimerByUser("not-a-guid").Status());
        Assert.Equal(404, Create(_bob).GetTimerByUser(_bob.ToString()).Status());
    }

    [Fact]
    public void Extend_and_cancel_change_the_server_timer_and_report_it()
    {
        var session = _fake.AddSession(userId: _alice, playing: true);
        var service = Create(_alice);
        service.StartTimer(Start(30, session.Id));
        var before = service.GetTimer(session.Id).Fields();

        Assert.Equal(200, service.ExtendTimer(new Services.ExtendTimerRequest { AdditionalMinutes = 15 }).Status());
        var after = service.GetTimer(session.Id).Fields();
        Assert.Equal(15, DateTimeOffset.Parse((string)after["EndTime"]!).Subtract(DateTimeOffset.Parse((string)before["EndTime"]!)).TotalMinutes, 0);

        Assert.Equal(200, service.CancelTimer(session.Id).Status());
        Assert.Equal(404, service.GetTimer(session.Id).Status());
        Assert.Equal(404, service.CancelTimer(session.Id).Status());
    }

    [Fact]
    public void PopupResponse_validates_the_action()
    {
        var session = _fake.AddSession(userId: _alice, playing: true);
        Create(_alice).StartTimer(Start(30, session.Id));

        Assert.Equal(400, Create(_alice).PopupResponse(new Services.PopupResponseRequest { SessionId = session.Id, Action = "later" }).Status());
    }

    [Fact]
    public void Start_response_reports_the_managers_end_time()
    {
        var session = _fake.AddSession(userId: _alice, playing: true);
        var result = Create(_alice).StartTimer(Start(30, session.Id));

        var end = DateTimeOffset.Parse((string)result.Fields()["endTime"]!);
        Assert.Equal(_manager.GetTimer(session.Id)!.EndTime, end.UtcDateTime, TimeSpan.FromSeconds(1));
    }

    [Fact]
    public void Start_prefers_the_session_on_the_callers_own_device()
    {
        // A phone and a TV, both playing for the same user, the TV touched last.
        var phone = _fake.AddSession(userId: _alice, deviceId: "phone", playing: true, lastActivity: DateTime.UtcNow.AddMinutes(-10));
        _fake.AddSession(userId: _alice, deviceId: "tv", playing: true);

        var result = Create(_alice, deviceId: "phone").StartTimer(Start(30));

        Assert.Equal(200, result.Status());
        Assert.Equal(phone.Id, result.Fields()["sessionId"]);
    }

    [Fact]
    public void Start_falls_back_to_the_most_recent_session_when_the_device_is_not_playing()
    {
        _fake.AddSession(userId: _alice, deviceId: "tv", playing: true, lastActivity: DateTime.UtcNow.AddMinutes(-5));
        var recent = _fake.AddSession(userId: _alice, deviceId: "tablet", playing: true);

        var result = Create(_alice, deviceId: "phone").StartTimer(Start(30));

        Assert.Equal(recent.Id, result.Fields()["sessionId"]);
    }

    [Fact]
    public void TimerByUser_prefers_the_timer_for_the_callers_device()
    {
        var phone = _fake.AddSession(userId: _alice, deviceId: "phone", playing: true);
        var tv = _fake.AddSession(userId: _alice, deviceId: "tv", playing: true);
        Create(_alice, deviceId: "tv").StartTimer(Start(45, tv.Id));
        SetClockAhead(TimeSpan.FromSeconds(1)); // the phone's timer is the newer one
        Create(_alice, deviceId: "phone").StartTimer(Start(15, phone.Id));

        Assert.Equal(phone.Id, Create(_alice, deviceId: "phone").GetTimerByUser(_alice.ToString()).Fields()["SessionId"]);
        Assert.Equal(tv.Id, Create(_alice, deviceId: "tv").GetTimerByUser(_alice.ToString()).Fields()["SessionId"]);

        // A device with no timer of its own still gets one back: the newest.
        Assert.Equal(phone.Id, Create(_alice, deviceId: "tablet").GetTimerByUser(_alice.ToString()).Fields()["SessionId"]);
    }

    [Fact]
    public void The_timer_dto_reports_the_device_it_was_started_from()
    {
        var session = _fake.AddSession(userId: _alice, deviceId: "phone", playing: true);
        Create(_alice, deviceId: "phone").StartTimer(Start(15, session.Id));

        Assert.Equal("phone", Create(_alice, deviceId: "phone").GetTimer(session.Id).Fields()["DeviceId"]);
        Assert.Equal("phone", Create(_alice, deviceId: "phone").GetTimerByUser(_alice.ToString()).Fields()["DeviceId"]);
    }

    [Fact]
    public void Extend_response_carries_the_capped_end_time()
    {
        // The client follows this value instead of adding the minutes itself; without
        // it a capped extend leaves the countdown showing more time than the server has.
        var session = _fake.AddSession(userId: _alice, playing: true);
        var service = Create(_alice);
        service.StartTimer(Start(30, session.Id));

        var result = service.ExtendTimer(new Services.ExtendTimerRequest { AdditionalMinutes = SleepTimerManager.MaxDurationMinutes });

        Assert.Equal(200, result.Status());
        var end = DateTimeOffset.Parse((string)result.Fields()["endTime"]!);
        Assert.Equal(_manager.GetTimer(session.Id)!.EndTime, end.UtcDateTime, TimeSpan.FromSeconds(1));
        Assert.True(end.UtcDateTime <= DateTime.UtcNow.AddMinutes(SleepTimerManager.MaxDurationMinutes).AddSeconds(1));
    }

    [Fact]
    public void Start_on_another_users_session_records_that_sessions_device()
    {
        // The admin is on admin-pc, but the timer belongs to the TV session: the viewer's
        // own player has to be the device that finds it again.
        var tv = _fake.AddSession(userId: _alice, deviceId: "tv", playing: true);
        Assert.Equal(200, Create(_bob, admin: true, deviceId: "admin-pc").StartTimer(Start(30, tv.Id)).Status());

        var onTv = Create(_alice, deviceId: "tv").GetTimerByUser(_alice.ToString());
        Assert.Equal("tv", onTv.Fields()["DeviceId"]);
        Assert.Equal(tv.Id, onTv.Fields()["SessionId"]);
    }

    [Fact]
    public void A_caller_without_a_device_claim_still_gets_the_most_recent_session()
    {
        _fake.AddSession(userId: _alice, deviceId: "tv", playing: true, lastActivity: DateTime.UtcNow.AddMinutes(-5));
        var recent = _fake.AddSession(userId: _alice, deviceId: "tablet", playing: true);

        var result = Create(_alice, deviceId: string.Empty).StartTimer(Start(30));

        Assert.Equal(200, result.Status());
        Assert.Equal(recent.Id, result.Fields()["sessionId"]);

        // The device is taken from the session, not from the missing claim.
        Assert.Equal("tablet", Create(_alice, deviceId: string.Empty).GetTimer(recent.Id).Fields()["DeviceId"]);
    }

    [Fact]
    public void A_timer_an_administrator_starts_on_a_users_session_belongs_to_that_user()
    {
        // Otherwise the viewer on that session cannot see or cancel the timer that is
        // about to stop their playback, and only the administrator who set it can.
        var session = _fake.AddSession(userId: _alice, deviceId: "tv", playing: true);

        Assert.Equal(200, Create(_bob, admin: true, deviceId: "admin-pc").StartTimer(Start(30, session.Id)).Status());

        Assert.Equal(200, Create(_alice, deviceId: "tv").GetTimer(session.Id).Status());
        Assert.Equal(200, Create(_alice, deviceId: "tv").GetTimerByUser(_alice.ToString()).Status());
        Assert.Equal(200, Create(_alice, deviceId: "tv").CancelTimer(session.Id).Status());
    }

    [Fact]
    public void PopupResponse_is_only_accepted_while_the_dialog_is_pending()
    {
        // A running timer has no dialog to answer; accepting "stop" there made the
        // endpoint a second, un-ordered stop primitive that any stale dialog could call.
        var session = _fake.AddSession(userId: _alice, playing: true);
        Create(_alice).StartTimer(Start(30, session.Id));

        var result = Create(_alice).PopupResponse(new Services.PopupResponseRequest { SessionId = session.Id, Action = "stop" });

        Assert.Equal(404, result.Status());
        Assert.Equal(200, Create(_alice).GetTimer(session.Id).Status());
    }

    [Fact]
    public void Remaining_seconds_round_up_so_a_live_timer_is_never_reported_at_zero()
    {
        // A timer 0.4 s from its end must not be answered as Running + 0: the client
        // filters on "time left" and would drop it silently.
        var session = _fake.AddSession(userId: _alice, playing: true);
        Create(_alice).StartTimer(Start(1, session.Id));
        SetClockAhead(TimeSpan.FromSeconds(59.6));

        var fields = Create(_alice).GetTimer(session.Id).Fields();

        Assert.Equal("Running", fields["State"]);
        Assert.Equal(1, Convert.ToInt32(fields["RemainingSeconds"]));
    }

    [Fact]
    public void Popup_remaining_seconds_round_up_too()
    {
        var session = _fake.AddSession(userId: _alice, playing: true);
        Create(_alice).StartTimer(Start(1, session.Id));
        SetClockAhead(TimeSpan.FromSeconds(60) + TimeSpan.FromMilliseconds(100));
        _manager.Tick();
        SetClockAhead(TimeSpan.FromSeconds(59.6));

        var fields = Create(_alice).GetTimer(session.Id).Fields();

        Assert.Equal("PopupPending", fields["State"]);
        Assert.Equal(1, Convert.ToInt32(fields["PopupRemainingSeconds"]));
    }

    [Fact]
    public async Task TimerByUser_does_not_advance_another_users_timer()
    {
        // A read for Alice must not run the monitor's work for Bob: before this, the
        // GET advanced every timer on the server and could emit a Stop for someone else.
        var aliceSession = _fake.AddSession(userId: _alice, playing: true);
        var bobSession = _fake.AddSession(userId: _bob, playing: true);
        Create(_alice).StartTimer(Start(30, aliceSession.Id));
        Create(_bob).StartTimer(Start(1, bobSession.Id));

        SetClockAhead(TimeSpan.FromMinutes(1) + TimeSpan.FromMilliseconds(50));
        _manager.Tick(); // Bob's timer is PopupPending with a 60 s deadline
        SetClockAhead(TimeSpan.FromSeconds(61)); // past that deadline, monitor not run

        var result = Create(_alice).GetTimerByUser(_alice.ToString());
        await Task.Delay(50);

        Assert.Equal(200, result.Status());
        Assert.Empty(_fake.Commands);
    }

    [Fact]
    public void Start_on_a_session_without_an_owner_is_rejected()
    {
        // A session with no user (an anonymous/DLNA style session) would otherwise get a
        // timer owned by Guid.Empty that no viewer can see or cancel.
        var orphan = _fake.AddSession(userId: Guid.Empty, playing: true);

        var result = Create(_bob, admin: true, deviceId: "admin-pc").StartTimer(Start(30, orphan.Id));

        Assert.Equal(404, result.Status());
    }

    [Fact]
    public void A_stale_popup_stop_does_not_stop_a_new_timer_on_the_same_session()
    {
        // Dialog for the 1-minute timer is up; a new timer replaces it on the same
        // session; the stale "Stop Now" must not stop playback or cancel the new timer.
        var session = _fake.AddSession(userId: _alice, playing: true);
        Create(_alice).StartTimer(Start(1, session.Id));
        SetClockAhead(TimeSpan.FromMinutes(1) + TimeSpan.FromMilliseconds(50));
        _manager.Tick();

        Assert.Equal(200, Create(_alice).StartTimer(Start(30, session.Id)).Status());
        var stale = Create(_alice).PopupResponse(new Services.PopupResponseRequest { SessionId = session.Id, Action = "stop" });

        Assert.Equal(404, stale.Status());
        Assert.Equal(200, Create(_alice).GetTimer(session.Id).Status());
    }

    [Fact]
    public void A_stale_popup_response_carrying_an_old_timer_id_is_rejected()
    {
        var session = _fake.AddSession(userId: _alice, playing: true);
        Create(_alice).StartTimer(Start(1, session.Id));
        SetClockAhead(TimeSpan.FromMinutes(1) + TimeSpan.FromMilliseconds(50));
        _manager.Tick();
        var oldId = (string)Create(_alice).GetTimer(session.Id).Fields()["TimerId"]!;

        // The replacement is PopupPending as well, so only the TimerId tells the two
        // dialogs apart — a Running replacement would be refused by the state guard anyway.
        Create(_alice).StartTimer(Start(1, session.Id));
        SetClockAhead(TimeSpan.FromMinutes(1) + TimeSpan.FromMilliseconds(50));
        _manager.Tick();
        var replacement = Create(_alice).GetTimer(session.Id);
        Assert.Equal("PopupPending", replacement.Fields()["State"]);

        var stale = Create(_alice).PopupResponse(new Services.PopupResponseRequest
        {
            SessionId = session.Id,
            Action = "stop",
            TimerId = oldId
        });

        Assert.Equal(404, stale.Status());
        Assert.Equal(200, Create(_alice).GetTimer(session.Id).Status());

        // The replacement's own id is accepted.
        var current = Create(_alice).PopupResponse(new Services.PopupResponseRequest
        {
            SessionId = session.Id,
            Action = "continue",
            TimerId = (string)replacement.Fields()["TimerId"]!
        });
        Assert.Equal(200, current.Status());
        Assert.Equal(404, Create(_alice).GetTimer(session.Id).Status());
    }

    [Fact]
    public void Cancel_and_extend_refuse_a_superseded_timer_id_and_accept_the_current_one()
    {
        var session = _fake.AddSession(userId: _alice, playing: true);
        Create(_alice).StartTimer(Start(30, session.Id));
        var first = (string)Create(_alice).GetTimer(session.Id).Fields()["TimerId"]!;
        SetClockAhead(TimeSpan.FromSeconds(1));
        Create(_alice).StartTimer(Start(45, session.Id));
        var second = (string)Create(_alice).GetTimer(session.Id).Fields()["TimerId"]!;
        Assert.NotEqual(first, second);

        Assert.Equal(404, Create(_alice).CancelTimer(session.Id, first).Status());
        Assert.Equal(200, Create(_alice).GetTimer(session.Id).Status());
        Assert.Equal(404, Create(_alice).ExtendTimer(new Services.ExtendTimerRequest
        {
            SessionId = session.Id,
            AdditionalMinutes = 5,
            TimerId = first
        }).Status());

        Assert.Equal(200, Create(_alice).ExtendTimer(new Services.ExtendTimerRequest
        {
            SessionId = session.Id,
            AdditionalMinutes = 5,
            TimerId = second
        }).Status());
        Assert.Equal(200, Create(_alice).CancelTimer(session.Id, second).Status());
        Assert.Equal(404, Create(_alice).GetTimer(session.Id).Status());
    }

    [Fact]
    public void Start_returns_the_timer_id_the_timer_reads_carry()
    {
        var session = _fake.AddSession(userId: _alice, playing: true);

        var started = Create(_alice).StartTimer(Start(30, session.Id));

        var id = (string)started.Fields()["timerId"]!;
        Assert.NotEqual(string.Empty, id);
        Assert.Equal(id, (string)Create(_alice).GetTimer(session.Id).Fields()["TimerId"]!);
        Assert.Equal(id, (string)Create(_alice).GetTimerByUser(_alice.ToString()).Fields()["TimerId"]!);
    }

    [Fact]
    public void Legacy_requests_without_a_timer_id_still_work()
    {
        // An older client that never learned about TimerId keeps working: no id means
        // "whichever timer is there", gated by ownership and state.
        var session = _fake.AddSession(userId: _alice, playing: true);
        Create(_alice).StartTimer(Start(1, session.Id));
        SetClockAhead(TimeSpan.FromMinutes(1) + TimeSpan.FromMilliseconds(50));
        _manager.Tick();

        Assert.Equal(200, Create(_alice).PopupResponse(new Services.PopupResponseRequest { SessionId = session.Id, Action = "continue" }).Status());
        Assert.Equal(404, Create(_alice).GetTimer(session.Id).Status());

        Create(_alice).StartTimer(Start(30, session.Id));
        Assert.Equal(200, Create(_alice).ExtendTimer(new Services.ExtendTimerRequest { SessionId = session.Id, AdditionalMinutes = 5 }).Status());
        Assert.Equal(200, Create(_alice).CancelTimer(session.Id).Status());
    }
}