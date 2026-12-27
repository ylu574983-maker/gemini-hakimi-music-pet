using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Windows.Media.Control;
using Windows.Storage.Streams;

namespace HakimiPet;

public sealed class MusicPlaybackSnapshot
{
    public bool HasSession { get; init; }
    public bool IsPlaying { get; init; }
    public bool IsAppleMusic { get; init; }
    public string SourceAppId { get; init; } = string.Empty;
    public string SourceLabel { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string Artist { get; init; } = string.Empty;
    public string Album { get; init; } = string.Empty;
    public string SongKey { get; init; } = string.Empty;
    public double DurationMs { get; init; }
    public double AnchorPositionMs { get; init; }
    public DateTime AnchorUtc { get; init; } = DateTime.UtcNow;
    public byte[]? CoverBytes { get; init; }
    public string? CoverHash { get; init; }

    public double GetEstimatedPositionMs()
    {
        if (!HasSession) return 0;
        double pos = AnchorPositionMs;
        if (IsPlaying)
        {
            pos += Math.Max(0, (DateTime.UtcNow - AnchorUtc).TotalMilliseconds);
        }
        return DurationMs > 0 ? Math.Clamp(pos, 0, DurationMs) : Math.Max(0, pos);
    }
}

/// <summary>
/// 原生 WinRT SMTC 多播放器监听与控制服务（零 NuGet 依赖）。
/// 智能优先级：正在播放的 Apple Music &gt; 任意正在播放的播放器 &gt; 暂停的 Apple Music &gt; 系统默认会话。
/// </summary>
public sealed class MusicSessionMonitor : IDisposable
{
    private GlobalSystemMediaTransportControlsSessionManager? _manager;
    private GlobalSystemMediaTransportControlsSession? _currentSession;
    private System.Threading.Timer? _pollTimer;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private volatile bool _disposed;
    private int _comFailCount;

    private string _lastSongKey = string.Empty;
    private byte[]? _cachedCoverBytes;
    private string? _cachedCoverHash;
    private bool _coverResolvedForSong;
    private double _lastRawPosMs = -1;
    private DateTime _lastAnchorUtc = DateTime.UtcNow;
    private double _anchoredPosMs;
    private bool _wasPlaying;

    public MusicPlaybackSnapshot Current { get; private set; } = new();
    public event Action<MusicPlaybackSnapshot>? SnapshotUpdated;
    public event Action<MusicPlaybackSnapshot>? TrackChanged;

    public async Task StartAsync()
    {
        if (_disposed) return;
        await AcquireManagerAsync();
        await RefreshAsync(forceEmit: true, forceCover: true);

        _pollTimer = new System.Threading.Timer(_ =>
        {
            if (_disposed) return;
            _ = SafePollAsync();
        }, null, 350, 450);
    }

    private async Task AcquireManagerAsync()
    {
        if (_disposed) return;
        try
        {
            DetachManager();
            _manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            if (_manager != null)
            {
                _manager.SessionsChanged += OnSessionsChanged;
                _manager.CurrentSessionChanged += OnCurrentSessionChanged;
                _comFailCount = 0;
            }
        }
        catch
        {
            _manager = null;
        }
    }

    private void DetachManager()
    {
        if (_manager == null) return;
        try
        {
            _manager.SessionsChanged -= OnSessionsChanged;
            _manager.CurrentSessionChanged -= OnCurrentSessionChanged;
        }
        catch { }
        _manager = null;
    }

    private void OnSessionsChanged(GlobalSystemMediaTransportControlsSessionManager s, SessionsChangedEventArgs e)
    {
        if (!_disposed) _ = Task.Run(() => RefreshAsync(true, true));
    }

    private void OnCurrentSessionChanged(GlobalSystemMediaTransportControlsSessionManager s, CurrentSessionChangedEventArgs e)
    {
        if (!_disposed) _ = Task.Run(() => RefreshAsync(true, true));
    }

    private async Task SafePollAsync()
    {
        if (_disposed) return;
        if (!await _lock.WaitAsync(0)) return;
        try
        {
            if (_manager == null || _comFailCount >= 3)
            {
                await AcquireManagerAsync();
                if (_manager == null) return;
            }
            SelectBestSessionCore();
            await EmitSnapshotCoreAsync(forceEmit: false, forceCover: false);
            _comFailCount = 0;
        }
        catch (COMException)
        {
            _comFailCount++;
            DetachSession(_currentSession);
            _currentSession = null;
            if (_comFailCount >= 3) DetachManager();
        }
        catch { }
        finally
        {
            try { _lock.Release(); } catch { }
        }
    }

    private async Task RefreshAsync(bool forceEmit, bool forceCover)
    {
        if (_disposed) return;
        bool acquired = false;
        try
        {
            await _lock.WaitAsync();
            acquired = true;
            if (_manager == null) await AcquireManagerAsync();
            SelectBestSessionCore();
            await EmitSnapshotCoreAsync(forceEmit, forceCover);
        }
        catch (COMException)
        {
            _comFailCount++;
            DetachSession(_currentSession);
            _currentSession = null;
        }
        catch { }
        finally
        {
            if (acquired) try { _lock.Release(); } catch { }
        }
    }

    private void SelectBestSessionCore()
    {
        if (_manager == null) return;
        GlobalSystemMediaTransportControlsSession? best = null;
        IReadOnlyList<GlobalSystemMediaTransportControlsSession>? sessions = null;
        try { sessions = _manager.GetSessions(); } catch (COMException) { throw; }

        if (sessions != null && sessions.Count > 0)
        {
            GlobalSystemMediaTransportControlsSession? applePlaying = null;
            GlobalSystemMediaTransportControlsSession? anyPlaying = null;
            GlobalSystemMediaTransportControlsSession? appleAny = null;
            foreach (var s in sessions)
            {
                string id = s.SourceAppUserModelId ?? string.Empty;
                bool isApple = IsAppleMusicAppId(id);
                bool isPlaying = false;
                try
                {
                    isPlaying = s.GetPlaybackInfo()?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
                }
                catch { }

                if (isApple && isPlaying) { applePlaying = s; break; }
                if (isPlaying && anyPlaying == null) anyPlaying = s;
                if (isApple && appleAny == null) appleAny = s;
            }
            best = applePlaying ?? anyPlaying ?? appleAny;
        }

        if (best == null)
        {
            try { best = _manager.GetCurrentSession(); } catch { }
        }

        if (!ReferenceEquals(_currentSession, best))
        {
            DetachSession(_currentSession);
            _currentSession = best;
            AttachSession(_currentSession);
            _lastRawPosMs = -1;
            _coverResolvedForSong = false;
            _cachedCoverBytes = null;
            _cachedCoverHash = null;
            if (_currentSession == null) _lastSongKey = string.Empty;
        }
    }

    private void AttachSession(GlobalSystemMediaTransportControlsSession? s)
    {
        if (s == null) return;
        try
        {
            s.MediaPropertiesChanged += OnMediaChanged;
            s.PlaybackInfoChanged += OnPlaybackChanged;
            s.TimelinePropertiesChanged += OnTimelineChanged;
        }
        catch { }
    }

    private void DetachSession(GlobalSystemMediaTransportControlsSession? s)
    {
        if (s == null) return;
        try
        {
            s.MediaPropertiesChanged -= OnMediaChanged;
            s.PlaybackInfoChanged -= OnPlaybackChanged;
            s.TimelinePropertiesChanged -= OnTimelineChanged;
        }
        catch { }
    }

    private void OnMediaChanged(GlobalSystemMediaTransportControlsSession s, MediaPropertiesChangedEventArgs e)
    {
        if (!_disposed) _ = Task.Run(() => RefreshAsync(true, true));
    }

    private void OnPlaybackChanged(GlobalSystemMediaTransportControlsSession s, PlaybackInfoChangedEventArgs e)
    {
        if (!_disposed) _ = Task.Run(() => RefreshAsync(true, false));
    }

    private void OnTimelineChanged(GlobalSystemMediaTransportControlsSession s, TimelinePropertiesChangedEventArgs e)
    {
        if (!_disposed) _ = Task.Run(() => RefreshAsync(false, false));
    }

    private async Task EmitSnapshotCoreAsync(bool forceEmit, bool forceCover)
    {
        if (_currentSession == null)
        {
            if (Current.HasSession || forceEmit)
            {
                Current = new MusicPlaybackSnapshot();
                try { SnapshotUpdated?.Invoke(Current); } catch { }
            }
            return;
        }

        string appId = _currentSession.SourceAppUserModelId ?? string.Empty;
        bool isApple = IsAppleMusicAppId(appId);
        var info = _currentSession.GetPlaybackInfo();
        bool isPlaying = info?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
        var props = await _currentSession.TryGetMediaPropertiesAsync();
        string title = (props?.Title ?? string.Empty).Trim();
        string artist = (props?.Artist ?? string.Empty).Trim();
        string album = (props?.AlbumTitle ?? string.Empty).Trim();
        string songKey = NormalizeSongKey(title, artist);
        bool trackSwitched = !string.IsNullOrEmpty(songKey) && !string.Equals(songKey, _lastSongKey, StringComparison.OrdinalIgnoreCase);

        if (trackSwitched)
        {
            _lastSongKey = songKey;
            _coverResolvedForSong = false;
            _cachedCoverBytes = null;
            _cachedCoverHash = null;
            _lastRawPosMs = -1;
        }

        // 时间轴平滑锚点（避免 SMTC 停滞上报造成进度来回跳）
        var tl = _currentSession.GetTimelineProperties();
        double rawPosMs = Math.Max(0, tl.Position.TotalMilliseconds);
        double durMs = Math.Max(0, tl.EndTime.TotalMilliseconds);
        var nowUtc = DateTime.UtcNow;

        double predictedMs = _anchoredPosMs + (_wasPlaying ? (nowUtc - _lastAnchorUtc).TotalMilliseconds : 0);
        bool posJumped = _lastRawPosMs < 0
            || trackSwitched
            || isPlaying != _wasPlaying
            || Math.Abs(rawPosMs - _lastRawPosMs) > 250 && Math.Abs(rawPosMs - predictedMs) > 1200;

        if (posJumped)
        {
            _anchoredPosMs = rawPosMs;
            _lastAnchorUtc = nowUtc;
        }
        else if (isPlaying && tl.LastUpdatedTime != DateTimeOffset.MinValue)
        {
            // 若 SMTC 有更新的时间戳，校准微小漂移
            double ageMs = Math.Clamp((nowUtc - tl.LastUpdatedTime.UtcDateTime).TotalMilliseconds, 0, 15000);
            double freshPos = rawPosMs + ageMs;
            if (durMs > 0) freshPos = Math.Clamp(freshPos, 0, durMs);
            if (Math.Abs(freshPos - predictedMs) > 850)
            {
                _anchoredPosMs = freshPos;
                _lastAnchorUtc = nowUtc;
            }
        }
        _lastRawPosMs = rawPosMs;
        _wasPlaying = isPlaying;

        // 异步读取专辑封面（去重防抖）
        if ((forceCover || trackSwitched || !_coverResolvedForSong) && props?.Thumbnail != null)
        {
            try
            {
                using var stream = await props.Thumbnail.OpenReadAsync();
                if (stream.Size > 0 && stream.Size < 6 * 1024 * 1024)
                {
                    using var netStream = stream.AsStreamForRead();
                    using var ms = new MemoryStream();
                    await netStream.CopyToAsync(ms);
                    var bytes = ms.ToArray();
                    string hash = Convert.ToHexString(SHA256.HashData(bytes))[..16];
                    _cachedCoverBytes = bytes;
                    _cachedCoverHash = hash;
                    _coverResolvedForSong = true;
                }
            }
            catch { }
        }

        var snap = new MusicPlaybackSnapshot
        {
            HasSession = !string.IsNullOrEmpty(title),
            IsPlaying = isPlaying,
            IsAppleMusic = isApple,
            SourceAppId = appId,
            SourceLabel = FriendlySourceLabel(appId),
            Title = title,
            Artist = artist,
            Album = album,
            SongKey = songKey,
            DurationMs = durMs,
            AnchorPositionMs = _anchoredPosMs,
            AnchorUtc = _lastAnchorUtc,
            CoverBytes = _cachedCoverBytes,
            CoverHash = _cachedCoverHash
        };

        Current = snap;
        try { SnapshotUpdated?.Invoke(snap); } catch { }
        if (trackSwitched && snap.HasSession)
        {
            try { TrackChanged?.Invoke(snap); } catch { }
        }
    }

    public async Task TogglePlayPauseAsync()
    {
        try
        {
            var s = _currentSession;
            if (s != null)
            {
                await s.TryTogglePlayPauseAsync();
                await Task.Delay(120);
                await RefreshAsync(true, false);
            }
        }
        catch { }
    }

    public async Task NextTrackAsync()
    {
        try
        {
            var s = _currentSession;
            if (s != null)
            {
                await s.TrySkipNextAsync();
                await Task.Delay(250);
                await RefreshAsync(true, true);
            }
        }
        catch { }
    }

    public async Task PreviousTrackAsync()
    {
        try
        {
            var s = _currentSession;
            if (s != null)
            {
                await s.TrySkipPreviousAsync();
                await Task.Delay(250);
                await RefreshAsync(true, true);
            }
        }
        catch { }
    }

    private static bool IsAppleMusicAppId(string id) =>
        id.Contains("AppleInc.AppleMusic", StringComparison.OrdinalIgnoreCase)
        || id.Contains("AppleMusic", StringComparison.OrdinalIgnoreCase);

    private static string FriendlySourceLabel(string id)
    {
        if (IsAppleMusicAppId(id)) return "Apple Music";
        if (id.Contains("cloudmusic", StringComparison.OrdinalIgnoreCase)) return "网易云音乐";
        if (id.Contains("qqmusic", StringComparison.OrdinalIgnoreCase)) return "QQ 音乐";
        if (id.Contains("spotify", StringComparison.OrdinalIgnoreCase)) return "Spotify";
        if (id.Contains("kugou", StringComparison.OrdinalIgnoreCase)) return "酷狗音乐";
        if (id.Contains("potplayer", StringComparison.OrdinalIgnoreCase)) return "PotPlayer";
        if (id.Contains("msedge", StringComparison.OrdinalIgnoreCase) || id.Contains("chrome", StringComparison.OrdinalIgnoreCase)) return "浏览器媒体";
        return "系统媒体";
    }

    public static string NormalizeSongKey(string title, string artist)
    {
        string t = title.Trim().ToLowerInvariant();
        string a = artist.Trim().ToLowerInvariant();
        return string.IsNullOrEmpty(t) ? string.Empty : $"{t}|{a}";
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _pollTimer?.Dispose(); } catch { }
        DetachSession(_currentSession);
        DetachManager();
        try { _lock.Dispose(); } catch { }
    }
}
