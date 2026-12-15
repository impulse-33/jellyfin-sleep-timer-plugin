namespace Jellyfin.Plugin.SleepTimer.Tests;

/// <summary>
/// A clock the test moves by hand whose <see cref="CreateTimer"/> never fires. The
/// manager then does only what a test asks for: time moves, and the monitor pass runs
/// when <see cref="SleepTimerManager.Tick"/> is called, not behind the test's back.
/// </summary>
internal sealed class ManualClock : TimeProvider
{
    private DateTimeOffset _now;

    public ManualClock(DateTimeOffset start) => _now = start;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        => new InertTimer();

    private sealed class InertTimer : ITimer
    {
        public bool Change(TimeSpan dueTime, TimeSpan period) => true;

        public void Dispose()
        {
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
