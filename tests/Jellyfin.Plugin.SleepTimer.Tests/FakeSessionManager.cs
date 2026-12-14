using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Jellyfin.Plugin.SleepTimer.Tests;

/// <summary>
/// Stand-in for Jellyfin's <see cref="ISessionManager"/>: a mutable session list,
/// raisers for the events the manager subscribes to, and a record of every
/// playstate command the plugin sends.
/// </summary>
internal sealed class FakeSessionManager
{
    private readonly List<SessionInfo> _sessions = new();

    /// <summary>
    /// Every playstate command the plugin sent, in order.
    /// </summary>
    public List<(string SessionId, PlaystateRequest Request)> Commands { get; } = new();

    /// <summary>
    /// The substitute handed to the code under test.
    /// </summary>
    public ISessionManager Instance { get; }

    public FakeSessionManager()
    {
        Instance = Substitute.For<ISessionManager>();
        Instance.Sessions.Returns(_ => _sessions.ToList());

        Instance
            .SendPlaystateCommand(default!, default!, default!, default!)
            .ReturnsForAnyArgs(ci =>
            {
                Commands.Add((ci.ArgAt<string>(1), ci.ArgAt<PlaystateRequest>(2)));
                return Task.CompletedTask;
            });
    }

    /// <summary>
    /// Adds a session. <paramref name="playing"/> gives it a NowPlayingItem, the way
    /// a session that is mid-playback looks to the manager.
    /// </summary>
    public SessionInfo AddSession(
        string? id = null,
        Guid? userId = null,
        string deviceId = "device-1",
        bool playing = false,
        DateTime? lastActivity = null)
    {
        var session = new SessionInfo(Instance, NullLogger.Instance)
        {
            Id = id ?? Guid.NewGuid().ToString("N"),
            UserId = userId ?? Guid.NewGuid(),
            DeviceId = deviceId,
            LastActivityDate = lastActivity ?? DateTime.UtcNow,
            NowPlayingItem = playing ? new BaseItemDto { Id = Guid.NewGuid(), Name = "Item" } : null
        };

        _sessions.Add(session);
        return session;
    }

    public void RaisePlaybackStopped(SessionInfo session)
        => Instance.PlaybackStopped += Raise.Event<EventHandler<PlaybackStopEventArgs>>(new PlaybackStopEventArgs { Session = session });

    public void RaisePlaybackStart(SessionInfo session)
        => Instance.PlaybackStart += Raise.Event<EventHandler<PlaybackProgressEventArgs>>(new PlaybackProgressEventArgs { Session = session });

    public void RaiseSessionEnded(SessionInfo session)
        => Instance.SessionEnded += Raise.Event<EventHandler<SessionEventArgs>>(new SessionEventArgs { SessionInfo = session });
}
