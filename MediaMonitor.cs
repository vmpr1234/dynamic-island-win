using Windows.Media.Control;
using Windows.Storage.Streams;

namespace app_one;

public sealed record MediaSnapshot(
    string Artist,
    string Title,
    TimeSpan Position,       // position at FetchedAt
    TimeSpan Duration,       // zero when the app doesn't report a length
    bool Playing,
    IRandomAccessStreamReference? Thumbnail,
    DateTimeOffset FetchedAt)
{
    public string Key => Artist + "\u0001" + Title;
}

/// <summary>
/// Reads whatever media is playing system-wide (Spotify, SoundCloud / YouTube in a browser, etc.)
/// through Windows' System Media Transport Controls.
/// </summary>
public sealed class MediaMonitor
{
    private GlobalSystemMediaTransportControlsSessionManager? _manager;
    private GlobalSystemMediaTransportControlsSession? _session;

    public bool Ready => _manager is not null;

    public async Task InitAsync()
    {
        try { _manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync(); }
        catch { _manager = null; }
    }

    /// <summary>The most relevant session: one that is playing, otherwise the system's current one.</summary>
    private GlobalSystemMediaTransportControlsSession? PickSession()
    {
        if (_manager is null) return null;
        foreach (var s in _manager.GetSessions())
            if (s.GetPlaybackInfo().PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
                return s;
        return _manager.GetCurrentSession();
    }

    public async Task<MediaSnapshot?> RefreshAsync()
    {
        try
        {
            _session = PickSession();
            if (_session is null) return null;

            var props = await _session.TryGetMediaPropertiesAsync();
            if (string.IsNullOrWhiteSpace(props.Title) && string.IsNullOrWhiteSpace(props.Artist)) return null;

            var timeline = _session.GetTimelineProperties();
            bool playing = _session.GetPlaybackInfo().PlaybackStatus ==
                           GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;

            var duration = timeline.EndTime - timeline.StartTime;
            if (duration < TimeSpan.Zero) duration = TimeSpan.Zero;
            var position = timeline.Position;
            if (playing)
            {
                var drift = DateTimeOffset.Now - timeline.LastUpdatedTime;
                if (drift > TimeSpan.Zero && drift < TimeSpan.FromHours(1)) position += drift;
            }
            if (duration > TimeSpan.Zero && position > duration) position = duration;
            if (position < TimeSpan.Zero) position = TimeSpan.Zero;

            return new MediaSnapshot(props.Artist ?? "", props.Title ?? "", position, duration,
                                     playing, props.Thumbnail, DateTimeOffset.UtcNow);
        }
        catch
        {
            return null;
        }
    }

    public async Task TogglePlayPauseAsync() { try { if (_session is not null) await _session.TryTogglePlayPauseAsync(); } catch { } }
    public async Task NextAsync() { try { if (_session is not null) await _session.TrySkipNextAsync(); } catch { } }
    public async Task PreviousAsync() { try { if (_session is not null) await _session.TrySkipPreviousAsync(); } catch { } }
}
