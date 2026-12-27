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
    public long AnchorTickMs { get; init; } = Environment.TickCount64;
    public DateTime AnchorUtc { get; init; } = DateTime.UtcNow;
    public byte[]? CoverBytes { get; init; }
    public string? CoverHash { get; init; }

    public double GetEstimatedPositionMs()
    {
        if (!HasSession) return 0;
        double pos = AnchorPositionMs;
        if (IsPlaying)
        {
            long elapsedMs = Math.Max(0, Environment.TickCount64 - AnchorTickMs);
            pos += elapsedMs;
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
    private readonly PlaybackClock _clock = new();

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
        }, null, 250, 300);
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
            _clock.Reset();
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
        // 清洗 Windows Apple Music SMTC 把 "歌手 — 专辑" 拼在一起的老毛病，确保歌词搜索精准命中！
        if (artist.Contains(" — "))
        {
            var parts = artist.Split(" — ", 2, StringSplitOptions.TrimEntries);
            artist = parts[0];
            if (string.IsNullOrWhiteSpace(album) && parts.Length > 1)
                album = parts[1];
        }
        string songKey = NormalizeSongKey(title, artist);
        bool trackSwitched = !string.IsNullOrEmpty(songKey) && !string.Equals(songKey, _lastSongKey, StringComparison.OrdinalIgnoreCase);

        var tl = _currentSession.GetTimelineProperties();
        double durMs = tl != null ? Math.Max(0, (tl.EndTime - tl.StartTime).TotalMilliseconds) : 0;
        double rawPosMs = tl != null ? Math.Max(0, (tl.Position - tl.StartTime).TotalMilliseconds) : 0;
        var lastUpdatedUtc = tl != null && tl.LastUpdatedTime != DateTimeOffset.MinValue
            ? tl.LastUpdatedTime.ToUniversalTime()
            : DateTimeOffset.MinValue;

        if (trackSwitched)
        {
            _lastSongKey = songKey;
            _coverResolvedForSong = false;
            _cachedCoverBytes = null;
            _cachedCoverHash = null;
            _clock.Reset(rawPosMs / 1000.0);
        }

        double livePosMs = _clock.Update(rawPosMs, durMs, lastUpdatedUtc, isPlaying, isApple);
        long nowTick = Environment.TickCount64;
        var nowUtc = DateTime.UtcNow;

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
            AnchorPositionMs = livePosMs,
            AnchorTickMs = nowTick,
            AnchorUtc = nowUtc,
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

    /// <summary>
    /// 高精度 SMTC 播放时钟（移植自 AppleMusicClock 区间交集算法）：
    /// - Apple Music 上报的是 floor(true_position) 整秒值，通过区间交集消除锯齿并补偿音频管线基线；
    /// - 网易云/Spotify/浏览器等播放器准确叠加 LastUpdatedTime 差值（无 15s 截断），使用单调时钟平滑推进。
    /// </summary>
    private sealed class PlaybackClock
    {
        private const int MaxBounds = 64;
        private const double BoundSlackSec = 0.012;
        private const double DiscontinuitySec = 1.6;
        private const double MaxPublishAgeSec = 2.5;
        private const double AppleMusicPipelineLeadSec = 0.15;

        private readonly List<(double Low, double High)> _bounds = [];
        private double _lastRawPosSec = -1;
        private DateTimeOffset _lastPublishUtc = DateTimeOffset.MinValue;
        private double _estimatedOffsetSec;
        private bool _hasEstimate;
        private double _pausedPosSec;
        private readonly long _epochTicks = Environment.TickCount64;

        private double NowMonoSec() => (Environment.TickCount64 - _epochTicks) / 1000.0;

        public void Reset(double initialPosSec = 0)
        {
            _bounds.Clear();
            _lastRawPosSec = -1;
            _lastPublishUtc = DateTimeOffset.MinValue;
            _hasEstimate = false;
            _pausedPosSec = double.IsFinite(initialPosSec) ? Math.Max(0, initialPosSec) : 0;
        }

        public double Update(double rawPosMs, double durationMs, DateTimeOffset lastUpdatedUtc, bool isPlaying, bool isAppleMusic)
        {
            if (!double.IsFinite(rawPosMs)) rawPosMs = 0;
            if (!double.IsFinite(durationMs)) durationMs = 0;

            double nowMono = NowMonoSec();
            double rawSec = Math.Max(0, rawPosMs / 1000.0);
            double durSec = Math.Max(0, durationMs / 1000.0);
            var nowUtc = DateTimeOffset.UtcNow;

            if (!isPlaying)
            {
                bool seekWhilePaused = _hasEstimate && Math.Abs(rawSec - _pausedPosSec) > 1.5;
                if (!_hasEstimate || seekWhilePaused)
                {
                    _pausedPosSec = rawSec;
                    _bounds.Clear();
                    _hasEstimate = true;
                }
                return Math.Clamp(_pausedPosSec * 1000.0, 0, durSec > 0 ? durationMs : double.MaxValue);
            }

            if (!isAppleMusic)
            {
                double elapsed = lastUpdatedUtc != DateTimeOffset.MinValue
                    ? Math.Clamp((nowUtc - lastUpdatedUtc).TotalSeconds, 0, 3600)
                    : 0;
                double est = rawSec + elapsed;
                _estimatedOffsetSec = est - nowMono;
                _hasEstimate = true;
                _pausedPosSec = est;
                return Math.Clamp(est * 1000.0, 0, durSec > 0 ? durationMs : double.MaxValue);
            }

            bool isFreshPublish = lastUpdatedUtc != DateTimeOffset.MinValue
                && (lastUpdatedUtc != _lastPublishUtc || Math.Abs(rawSec - _lastRawPosSec) > 0.01);
            double publishAgeSec = lastUpdatedUtc != DateTimeOffset.MinValue
                ? (nowUtc - lastUpdatedUtc).TotalSeconds
                : double.MaxValue;

            if (isFreshPublish && publishAgeSec >= -0.25 && publishAgeSec <= MaxPublishAgeSec)
            {
                _lastPublishUtc = lastUpdatedUtc;
                _lastRawPosSec = rawSec;

                double publishMono = nowMono - Math.Max(0, publishAgeSec);
                double newLow = rawSec + AppleMusicPipelineLeadSec - publishMono;
                double newHigh = rawSec + 1.0 + AppleMusicPipelineLeadSec - publishMono;

                bool isDiscontinuity = false;
                if (_hasEstimate)
                {
                    double currentEstAtPub = publishMono + _estimatedOffsetSec;
                    double expectedCenter = rawSec + 0.5 + AppleMusicPipelineLeadSec;
                    if (Math.Abs(expectedCenter - currentEstAtPub) > DiscontinuitySec)
                    {
                        _bounds.Clear();
                        isDiscontinuity = true;
                    }
                }

                _bounds.Add((newLow, newHigh));
                while (_bounds.Count > MaxBounds) _bounds.RemoveAt(0);
                while (_bounds.Count > 1)
                {
                    double maxLow = double.MinValue, minHigh = double.MaxValue;
                    foreach (var b in _bounds)
                    {
                        if (b.Low > maxLow) maxLow = b.Low;
                        if (b.High < minHigh) minHigh = b.High;
                    }
                    if (maxLow <= minHigh + BoundSlackSec) break;
                    _bounds.RemoveAt(0);
                }

                double finalLow = double.MinValue, finalHigh = double.MaxValue;
                foreach (var b in _bounds)
                {
                    if (b.Low > finalLow) finalLow = b.Low;
                    if (b.High < finalHigh) finalHigh = b.High;
                }
                double targetOffset = (finalLow + finalHigh) * 0.5;

                if (!_hasEstimate || isDiscontinuity)
                {
                    _estimatedOffsetSec = targetOffset;
                    _hasEstimate = true;
                }
                else
                {
                    double diff = targetOffset - _estimatedOffsetSec;
                    _estimatedOffsetSec += Math.Clamp(diff * 0.35, -0.08, 0.15);
                }
            }
            else if (!_hasEstimate)
            {
                double elapsed = publishAgeSec >= 0 && publishAgeSec <= 10.0 ? publishAgeSec : 0;
                double initPos = rawSec + 0.5 + AppleMusicPipelineLeadSec + elapsed;
                _estimatedOffsetSec = initPos - nowMono;
                _hasEstimate = true;
            }

            double liveSec = Math.Max(0, nowMono + _estimatedOffsetSec);
            if (durSec > 0 && liveSec > durSec) liveSec = durSec;
            _pausedPosSec = liveSec;
            return liveSec * 1000.0;
        }
    }
}
