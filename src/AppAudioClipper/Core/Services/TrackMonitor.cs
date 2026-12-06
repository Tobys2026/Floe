using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.Foundation;
using Windows.Media.Control;

namespace AppAudioClipper.Core.Services;

public sealed record TrackInfo(string Title, string Artist)
{
    public string DisplayName => string.IsNullOrWhiteSpace(Artist) ? Title : $"{Artist} - {Title}";
}

/// <summary>
/// Watches the Windows media session (SMTC) belonging to the captured app and raises
/// <see cref="TrackChanged"/> whenever the song title/artist changes. Works for anything that
/// publishes media info to Windows: Spotify, YouTube/other sites in Chrome/Edge, Apple Music, etc.
/// </summary>
public sealed class TrackMonitor : IDisposable
{
    // Windows change events trigger an immediate re-read; this slower poll only covers events that never arrive
    private const int SafetyPollMs = 500;

    // The app's media session must be gone this long before the track is considered over (avoids flapping)
    private const int SessionGoneGraceMs = 2000;

    // Firefox and its forks register with an opaque hash as their media id, so they can't be matched by name
    private static readonly string[] OpaqueIdApps = { "firefox", "waterfox", "librewolf", "floorp", "zen" };

    private readonly string _processName; // e.g. "spotify" (no .exe)
    private readonly SemaphoreSlim _wake = new(0);
    private GlobalSystemMediaTransportControlsSessionManager? _manager;
    private GlobalSystemMediaTransportControlsSession? _watched;
    private string? _watchedId;
    private CancellationTokenSource? _cts;
    private TrackInfo? _current;

    private readonly TypedEventHandler<GlobalSystemMediaTransportControlsSessionManager, SessionsChangedEventArgs> _onSessionsChanged;
    private readonly TypedEventHandler<GlobalSystemMediaTransportControlsSessionManager, CurrentSessionChangedEventArgs> _onCurrentSessionChanged;
    private readonly TypedEventHandler<GlobalSystemMediaTransportControlsSession, MediaPropertiesChangedEventArgs> _onMediaPropertiesChanged;
    private readonly TypedEventHandler<GlobalSystemMediaTransportControlsSession, PlaybackInfoChangedEventArgs> _onPlaybackInfoChanged;

    public TrackInfo? Current => _current;

    /// <summary>
    /// Raised on a thread-pool thread when a new, non-empty track is detected, or with null when the app's
    /// media session has gone away (the last track is over and no longer applies).
    /// </summary>
    public event EventHandler<TrackInfo?>? TrackChanged;

    public TrackMonitor(string processName)
    {
        _processName = processName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? processName[..^4]
            : processName;

        _onSessionsChanged = (_, _) => Wake();
        _onCurrentSessionChanged = (_, _) => Wake();
        _onMediaPropertiesChanged = (_, _) => Wake();
        _onPlaybackInfoChanged = (_, _) => Wake();
    }

    /// <summary>Returns false if Windows media sessions are unavailable (feature then simply stays off).</summary>
    public async Task<bool> StartAsync()
    {
        try
        {
            _manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            var session = PickSession();
            _current = session == null ? null : await ReadTrackAsync(session); // initial value, no event
        }
        catch
        {
            return false;
        }

        try
        {
            _manager.SessionsChanged += _onSessionsChanged;
            _manager.CurrentSessionChanged += _onCurrentSessionChanged;
        }
        catch { /* events unavailable: the safety poll still works */ }

        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _ = Task.Run(() => PollLoopAsync(token));
        return true;
    }

    private void Wake()
    {
        try
        {
            if (_wake.CurrentCount == 0) _wake.Release();
        }
        catch { }
    }

    private async Task PollLoopAsync(CancellationToken token)
    {
        var sinceSessionSeen = Stopwatch.StartNew();

        while (!token.IsCancellationRequested)
        {
            try
            {
                await _wake.WaitAsync(SafetyPollMs, token).ConfigureAwait(false);

                var session = PickSession();
                Watch(session);

                if (session == null)
                {
                    // The app closed its media session: stop labelling new clips with a song that has ended
                    if (_current != null && sinceSessionSeen.ElapsedMilliseconds >= SessionGoneGraceMs)
                    {
                        _current = null;
                        TrackChanged?.Invoke(this, null);
                    }
                    continue;
                }

                sinceSessionSeen.Restart();
                var track = await ReadTrackAsync(session).ConfigureAwait(false);

                // Empty titles are transient (app mid-switch); keep the last known track
                if (track != null)
                {
                    bool isNewSong = _current == null || !SameTrack(track, _current);
                    _current = track; // also picks up a late-arriving artist without splitting
                    if (isNewSong) TrackChanged?.Invoke(this, track);
                }
            }
            catch (OperationCanceledException) { break; }
            catch { /* session came and went; try again next tick */ }
        }

        Watch(null);
    }

    /// <summary>Subscribes to change events of the session we're following (and drops the previous one).</summary>
    private void Watch(GlobalSystemMediaTransportControlsSession? session)
    {
        string? id = session?.SourceAppUserModelId;
        if (_watched != null && id == _watchedId) return;

        if (_watched != null)
        {
            try
            {
                _watched.MediaPropertiesChanged -= _onMediaPropertiesChanged;
                _watched.PlaybackInfoChanged -= _onPlaybackInfoChanged;
            }
            catch { }
        }

        _watched = session;
        _watchedId = id;

        if (session != null)
        {
            try
            {
                session.MediaPropertiesChanged += _onMediaPropertiesChanged;
                session.PlaybackInfoChanged += _onPlaybackInfoChanged;
            }
            catch { }
        }
    }

    // An app that fills in the artist a moment after the title is still the same song
    private static bool SameTrack(TrackInfo a, TrackInfo b) =>
        a.Title == b.Title && (a.Artist == b.Artist || a.Artist.Length == 0 || b.Artist.Length == 0);

    /// <summary>
    /// AppUserModelIds look like "Spotify.exe", "Chrome", "MSEdge" or "SpotifyAB.SpotifyMusic_xxx!Spotify".
    /// Prefer an exact token match so short/generic names don't hit unrelated apps.
    /// </summary>
    private static bool AumidMatches(string aumid, string processName)
    {
        if (processName.Length < 3) return false;

        foreach (var token in aumid.Split(new[] { '.', '!', '_', '-', ' ' }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (token.Equals(processName, StringComparison.OrdinalIgnoreCase)) return true;
        }

        return processName.Length >= 5 && aumid.Contains(processName, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>An id that is just a hex hash (Firefox's style) and names no app.</summary>
    private static bool IsOpaqueId(string aumid) =>
        aumid.Length >= 8 && aumid.All(Uri.IsHexDigit);

    private static async Task<TrackInfo?> ReadTrackAsync(GlobalSystemMediaTransportControlsSession session)
    {
        var props = await session.TryGetMediaPropertiesAsync();
        string title = props.Title?.Trim() ?? string.Empty;
        if (title.Length == 0) return null;

        string artist = props.Artist?.Trim() ?? string.Empty;
        if (artist.EndsWith(" - Topic", StringComparison.OrdinalIgnoreCase)) // YouTube auto-generated channels
            artist = artist[..^8];

        return new TrackInfo(title, artist);
    }

    private GlobalSystemMediaTransportControlsSession? PickSession()
    {
        if (_manager == null) return null;

        var sessions = _manager.GetSessions();
        GlobalSystemMediaTransportControlsSession? match = null;
        GlobalSystemMediaTransportControlsSession? opaque = null;
        GlobalSystemMediaTransportControlsSession? opaquePlaying = null;
        int opaqueCount = 0, opaquePlayingCount = 0;

        foreach (var s in sessions)
        {
            bool playing = s.GetPlaybackInfo()?.PlaybackStatus ==
                           GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
            string id = s.SourceAppUserModelId ?? string.Empty;

            if (AumidMatches(id, _processName) && (match == null || playing))
            {
                match = s;
            }
            else if (IsOpaqueId(id))
            {
                opaqueCount++;
                opaque = s;
                if (playing)
                {
                    opaquePlayingCount++;
                    opaquePlaying = s;
                }
            }
        }

        if (match != null) return match;

        // Never borrow another identifiable app's track info (e.g. Spotify playing while a game is recorded).
        // Only an app known to use an opaque id may claim an unidentified session, and only an unambiguous one.
        if (!OpaqueIdApps.Contains(_processName, StringComparer.OrdinalIgnoreCase)) return null;
        if (opaqueCount == 1) return opaque;
        return opaquePlayingCount == 1 ? opaquePlaying : null;
    }

    public void Dispose()
    {
        if (_manager != null)
        {
            try
            {
                _manager.SessionsChanged -= _onSessionsChanged;
                _manager.CurrentSessionChanged -= _onCurrentSessionChanged;
            }
            catch { }
        }

        // The poll loop unsubscribes from the watched session itself as it exits
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
    }
}
