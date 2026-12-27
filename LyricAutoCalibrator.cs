using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace HakimiPet;

/// <summary>
/// 纯本地零依赖 WASAPI Loopback 声纹-歌词自动延迟校准器（移植自 AudioLatencyAutoCalibrator）：
/// - 共享模式只读捕获 300Hz–3400Hz 中心声道人声包络（20ms 帧）；
/// - 将人声能量与 onset 攻击峰值对歌词歌唱区间在 [-3500ms, +3500ms]（50ms 步进）做互相关打分；
/// - 置信度 zScore >= 1.72 时自动纠偏并回调，伴奏过重则温和保持不动，零网络零上传。
/// </summary>
public sealed class LyricAutoCalibrator : IDisposable
{
    private const int FrameMs = 20;
    private const int MinLagMs = -3500;
    private const int MaxLagMs = 3500;
    private const int LagStepMs = 50;
    private const double MinZScore = 1.58;

    private readonly object _stateLock = new();
    private static readonly object _logLock = new();
    private static readonly string SyncLogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "HakimiMusicEdition", "sync_debug.log");
    private CancellationTokenSource? _cts;
    private volatile bool _disposed;

    private volatile bool _isPlaying;
    private double _anchorPosMs;
    private long _anchorTickMs;
    private int _globalOffsetMs;

    public event Action<string, int, double, int>? OffsetCalibrated; // songKey, appliedMs, confidence, endpointMs
    public event Action<string>? StatusChanged;

    public void UpdatePlaybackState(MusicPlaybackSnapshot snap, int globalOffsetMs = 0)
    {
        lock (_stateLock)
        {
            _isPlaying = snap.HasSession && snap.IsPlaying;
            _anchorPosMs = snap.AnchorPositionMs;
            _anchorTickMs = snap.AnchorTickMs;
            _globalOffsetMs = globalOffsetMs;
        }
    }

    public void StopSession()
    {
        CancellationTokenSource? old;
        lock (_stateLock)
        {
            old = _cts;
            _cts = null;
        }
        try { old?.Cancel(); } catch { }
        try { old?.Dispose(); } catch { }
    }

    public void StartForTrack(string songKey, MiniLyricDoc lyrics, bool manualTrigger, int existingOffsetMs)
    {
        if (_disposed || string.IsNullOrWhiteSpace(songKey) || lyrics.Lines.Count < 4) return;

        if (!manualTrigger && existingOffsetMs != 0)
        {
            PublishStatus($"已记忆 {(existingOffsetMs > 0 ? "+" : "")}{existingOffsetMs / 1000.0:0.0}s");
            return;
        }

        StopSession();
        var cts = new CancellationTokenSource();
        lock (_stateLock) { _cts = cts; }

        var intervals = lyrics.Lines
            .Where(l => !l.IsBg && !string.IsNullOrWhiteSpace(l.Text))
            .Select(l => (Start: l.StartMs, End: l.EndMs > l.StartMs ? l.EndMs : l.StartMs + 3500))
            .OrderBy(x => x.Start)
            .ToList();
        if (intervals.Count < 4) return;

        var token = cts.Token;
        var thread = new Thread(() => RunLoop(songKey, intervals, manualTrigger, token))
        {
            IsBackground = true,
            Name = "HakimiLyricAutoCalibrator"
        };
        try
        {
            thread.SetApartmentState(ApartmentState.MTA);
        }
        catch (Exception ex)
        {
            LogDiag($"SetApartmentState(MTA) failed: {ex.Message}");
        }
        thread.Start();
    }

    private void RunLoop(string songKey, List<(double Start, double End)> intervals, bool manualTrigger, CancellationToken ct)
    {
        int startGlobalOff;
        lock (_stateLock) { startGlobalOff = _globalOffsetMs; }
        try
        {
            PublishStatus("⚡校准中…");
            LogDiag($"START song='{songKey}' manual={manualTrigger} globalOffsetMs={startGlobalOff} intervals={intervals.Count} apt={Thread.CurrentThread.GetApartmentState()}");
            var frames = new List<(double SongPosMs, double VocalEnergy)>(1400);
            int maxSec = manualTrigger ? 22 : 26;
            var started = DateTime.UtcNow;

            bool ok = CaptureFrames(ct, maxSec, out int endpointMs, out string failReason, (pos, e) => frames.Add((pos, e)), () =>
            {
                if (frames.Count < 450) return false;
                if ((DateTime.UtcNow - started).TotalSeconds < 14) return false;
                return HasEnoughContrast(frames, intervals);
            });

            if (ct.IsCancellationRequested)
            {
                LogDiag($"CANCELLED song='{songKey}' frames={frames.Count}");
                return;
            }
            if (!ok)
            {
                PublishStatus("校准不可用");
                LogDiag($"FAIL song='{songKey}' endpointMs={endpointMs} frames={frames.Count} reason={failReason}");
                return;
            }
            if (frames.Count < 180 || !HasEnoughContrast(frames, intervals))
            {
                PublishStatus("样本不足");
                LogDiag($"LOW_CONTRAST song='{songKey}' endpointMs={endpointMs} frames={frames.Count}");
                return;
            }

            var (bestLag, zScore) = EstimateLag(frames, intervals);
            double conf = Math.Clamp((zScore - 1.0) / 2.2, 0.0, 0.99);
            if (zScore >= MinZScore)
            {
                int applied = Math.Abs(bestLag) <= 50 ? 0 : bestLag;
                PublishStatus(applied == 0 ? "⚡已对齐" : $"⚡{(applied > 0 ? "+" : "")}{applied / 1000.0:0.0}s");
                LogDiag($"APPLIED song='{songKey}' frames={frames.Count} endpointMs={endpointMs} bestLag={bestLag} applied={applied} zScore={zScore:0.00} globalOffsetMs={startGlobalOff}");
                OffsetCalibrated?.Invoke(songKey, applied, conf, endpointMs);
            }
            else
            {
                PublishStatus("置信度偏低");
                LogDiag($"LOW_CONF song='{songKey}' frames={frames.Count} endpointMs={endpointMs} bestLag={bestLag} zScore={zScore:0.00} globalOffsetMs={startGlobalOff}");
            }
        }
        catch (OperationCanceledException)
        {
            LogDiag($"CANCELLED_EX song='{songKey}'");
        }
        catch (Exception ex)
        {
            PublishStatus("校准不可用");
            LogDiag($"EXCEPTION song='{songKey}' err={ex.GetType().Name}: {ex.Message}");
        }
    }

    private double GetLiveBarePosMs(out bool isPlaying)
    {
        lock (_stateLock)
        {
            isPlaying = _isPlaying;
            if (!isPlaying) return Math.Max(0, _anchorPosMs + _globalOffsetMs);
            return Math.Max(0, _anchorPosMs + Math.Max(0, Environment.TickCount64 - _anchorTickMs) + _globalOffsetMs);
        }
    }

    private static void LogDiag(string message)
    {
        try
        {
            lock (_logLock)
            {
                string? dir = Path.GetDirectoryName(SyncLogPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.AppendAllText(SyncLogPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {message}{Environment.NewLine}");
            }
        }
        catch { }
    }

    private static bool HasEnoughContrast(List<(double SongPosMs, double VocalEnergy)> frames, List<(double Start, double End)> intervals)
    {
        int active = 0, silent = 0;
        for (int i = 0; i < frames.Count; i++)
        {
            if (Inside(frames[i].SongPosMs, intervals)) active++;
            else silent++;
        }
        return active >= 180 && silent >= 60;
    }

    private static (int LagMs, double ZScore) EstimateLag(List<(double SongPosMs, double VocalEnergy)> frames, List<(double Start, double End)> intervals)
    {
        int n = frames.Count;
        var env = new double[n];
        for (int i = 0; i < n; i++) env[i] = Math.Log(1.0 + frames[i].VocalEnergy * 80.0);

        var smooth = new double[n];
        double sum = 0;
        for (int i = 0; i < n; i++)
        {
            int lo = Math.Max(0, i - 2), hi = Math.Min(n - 1, i + 2);
            double acc = 0;
            for (int k = lo; k <= hi; k++) acc += env[k];
            smooth[i] = acc / (hi - lo + 1);
            sum += smooth[i];
        }
        double mean = sum / n;
        double varSum = 0;
        for (int i = 0; i < n; i++) { smooth[i] -= mean; varSum += smooth[i] * smooth[i]; }
        double std = Math.Sqrt(varSum / Math.Max(1, n));
        if (std < 1e-5) return (0, 0);

        var onset = new double[n];
        for (int i = 1; i < n; i++) onset[i] = Math.Max(0, smooth[i] - smooth[i - 1]);

        var onsets = new List<double>();
        for (int i = 0; i < intervals.Count; i++)
            if (i == 0 || intervals[i].Start - intervals[i - 1].End >= 350) onsets.Add(intervals[i].Start);

        var scores = new List<(int Lag, double Score)>();
        for (int lag = MinLagMs; lag <= MaxLagMs; lag += LagStepMs)
        {
            double corr = 0, onSum = 0;
            for (int i = 0; i < n; i++)
            {
                double lt = frames[i].SongPosMs + lag;
                corr += (smooth[i] / std) * (Inside(lt, intervals) ? 1.0 : -0.45);
                if (NearOnset(lt, onsets, 150)) onSum += onset[i] / std;
            }
            double prior = Math.Abs(lag) / 28000.0;
            scores.Add((lag, (corr / n) + 0.55 * (onSum / n) - prior));
        }
        double mS = scores.Average(x => x.Score);
        double sdS = Math.Sqrt(scores.Average(x => (x.Score - mS) * (x.Score - mS)));
        var best = scores.OrderByDescending(x => x.Score).First();
        return (best.Lag, sdS > 1e-6 ? (best.Score - mS) / sdS : 0);
    }

    private static bool Inside(double t, List<(double Start, double End)> list)
    {
        int lo = 0, hi = list.Count - 1;
        while (lo <= hi)
        {
            int mid = (lo + hi) >> 1;
            if (t < list[mid].Start) hi = mid - 1;
            else if (t > list[mid].End) lo = mid + 1;
            else return true;
        }
        return false;
    }

    private static bool NearOnset(double t, List<double> onsets, double halfWin)
    {
        for (int i = 0; i < onsets.Count; i++)
        {
            double d = t - onsets[i];
            if (d >= -halfWin && d <= halfWin) return true;
            if (onsets[i] > t + halfWin) break;
        }
        return false;
    }

    private void PublishStatus(string text)
    {
        try { StatusChanged?.Invoke(text); } catch { }
    }

    private bool CaptureFrames(CancellationToken ct, int maxSec, out int endpointMs, out string failReason, Action<double, double> onFrame, Func<bool> stopEarly)
    {
        endpointMs = 0;
        failReason = "";
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        IAudioClient? client = null;
        IAudioCaptureClient? cap = null;
        IntPtr fmtPtr = IntPtr.Zero;
        try
        {
            enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            int hr = enumerator.GetDefaultAudioEndpoint(0, 1, out device);
            if (hr != 0 || device == null) { failReason = $"GetDefaultAudioEndpoint hr=0x{hr:X8}"; return false; }
            Guid iidClient = typeof(IAudioClient).GUID;
            hr = device.Activate(ref iidClient, 0x17, IntPtr.Zero, out object cObj);
            if (hr != 0 || cObj is not IAudioClient ac) { failReason = $"Activate(IAudioClient) hr=0x{hr:X8}"; return false; }
            client = ac;
            hr = client.GetMixFormat(out fmtPtr);
            if (hr != 0 || fmtPtr == IntPtr.Zero) { failReason = $"GetMixFormat hr=0x{hr:X8}"; return false; }

            var wf = Marshal.PtrToStructure<WAVEFORMATEX>(fmtPtr);
            int sr = Math.Max(8000, (int)wf.nSamplesPerSec);
            int ch = Math.Max(1, (int)wf.nChannels);
            int bits = wf.wBitsPerSample;
            bool isFloat = wf.wFormatTag == 3 || (wf.wFormatTag == 0xFFFE && bits == 32);

            hr = client.Initialize(0, 0x00020000, 1_000_000, 0, fmtPtr, IntPtr.Zero);
            if (hr != 0) { failReason = $"Initialize hr=0x{hr:X8} fmt={wf.wFormatTag} sr={sr} ch={ch} bits={bits}"; return false; }
            if (client.GetStreamLatency(out long lat100ns) == 0 && lat100ns > 0)
                endpointMs = (int)Math.Round(lat100ns / 10_000.0);
            Guid iidCap = typeof(IAudioCaptureClient).GUID;
            hr = client.GetService(ref iidCap, out object capObj);
            if (hr != 0 || capObj is not IAudioCaptureClient cc) { failReason = $"GetService(IAudioCaptureClient) hr=0x{hr:X8}"; return false; }
            cap = cc;
            hr = client.Start();
            if (hr != 0) { failReason = $"Start hr=0x{hr:X8}"; return false; }

            var bp = new BiquadBp(sr, 1150.0, 0.72);
            int winSamples = Math.Max(1, sr * FrameMs / 1000);
            double accV = 0, accS = 0;
            int accN = 0;
            var deadline = DateTime.UtcNow.AddSeconds(maxSec);

            while (!ct.IsCancellationRequested && DateTime.UtcNow < deadline)
            {
                Thread.Sleep(15);
                while (!ct.IsCancellationRequested && cap.GetNextPacketSize(out uint pf) == 0 && pf > 0)
                {
                    if (cap.GetBuffer(out IntPtr ptr, out uint nFrames, out uint flags, out _, out _) != 0) break;
                    try
                    {
                        bool silent = (flags & 0x2) != 0;
                        double pos = GetLiveBarePosMs(out bool playing);
                        if (playing && !silent && ptr != IntPtr.Zero && nFrames > 0)
                        {
                            int total = (int)nFrames * ch;
                            if (isFloat && bits == 32)
                            {
                                var buf = new float[total];
                                Marshal.Copy(ptr, buf, 0, total);
                                for (int f = 0; f < nFrames; f++)
                                {
                                    int bi = f * ch;
                                    double l = buf[bi], r = ch >= 2 ? buf[bi + 1] : l;
                                    double v = bp.Process(0.5 * (l + r));
                                    double s = 0.5 * (l - r);
                                    accV += v * v; accS += s * s; accN++;
                                    if (accN >= winSamples)
                                    {
                                        double vRms = Math.Sqrt(accV / accN);
                                        double sRms = Math.Sqrt(accS / accN);
                                        double cb = vRms / (vRms + sRms * 0.45 + 1e-4);
                                        onFrame(pos, vRms * (0.65 + 0.35 * cb));
                                        accV = 0; accS = 0; accN = 0;
                                    }
                                }
                            }
                            else if (bits == 16)
                            {
                                var buf = new short[total];
                                Marshal.Copy(ptr, buf, 0, total);
                                for (int f = 0; f < nFrames; f++)
                                {
                                    int bi = f * ch;
                                    double l = buf[bi] / 32768.0, r = ch >= 2 ? buf[bi + 1] / 32768.0 : l;
                                    double v = bp.Process(0.5 * (l + r));
                                    accV += v * v; accN++;
                                    if (accN >= winSamples)
                                    {
                                        onFrame(pos, Math.Sqrt(accV / accN));
                                        accV = 0; accN = 0;
                                    }
                                }
                            }
                        }
                        else if (playing && silent)
                        {
                            int wc = Math.Max(1, (int)nFrames / winSamples);
                            for (int k = 0; k < wc; k++) onFrame(pos, 0.0);
                        }
                    }
                    finally { cap.ReleaseBuffer(nFrames); }
                }
                if (stopEarly()) break;
            }
            try { client.Stop(); } catch { }
            return true;
        }
        catch (Exception ex) { failReason = $"{ex.GetType().Name}: {ex.Message}"; return false; }
        finally
        {
            if (fmtPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(fmtPtr);
            if (cap != null) try { Marshal.ReleaseComObject(cap); } catch { }
            if (client != null) try { Marshal.ReleaseComObject(client); } catch { }
            if (device != null) try { Marshal.ReleaseComObject(device); } catch { }
            if (enumerator != null) try { Marshal.ReleaseComObject(enumerator); } catch { }
        }
    }

    private sealed class BiquadBp
    {
        private readonly double _b0, _b2, _a1, _a2;
        private double _x1, _x2, _y1, _y2;
        public BiquadBp(double sr, double fc, double q)
        {
            double w0 = 2.0 * Math.PI * fc / sr;
            double alpha = Math.Sin(w0) / (2.0 * q);
            double a0 = 1.0 + alpha;
            _b0 = alpha / a0; _b2 = -alpha / a0;
            _a1 = (-2.0 * Math.Cos(w0)) / a0; _a2 = (1.0 - alpha) / a0;
        }
        public double Process(double x)
        {
            double y = _b0 * x + _b2 * _x2 - _a1 * _y1 - _a2 * _y2;
            _x2 = _x1; _x1 = x; _y2 = _y1; _y1 = y;
            return y;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopSession();
    }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumeratorComObject { }

    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        int EnumAudioEndpoints(int dataFlow, int dwStateMask, out IntPtr ppDevices);
        int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppEndpoint);
    }

    [Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        int Activate(ref Guid iid, int dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
        int OpenPropertyStore(int stgmAccess, out IntPtr ppProperties);
        int GetId([MarshalAs(UnmanagedType.LPWStr)] out string ppstrId);
    }

    [Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        int Initialize(int shareMode, uint streamFlags, long hnsBufferDuration, long hnsPeriodicity, IntPtr pFormat, IntPtr audioSessionGuid);
        int GetBufferSize(out uint numBufferFrames);
        int GetStreamLatency(out long phnsLatency);
        int GetCurrentPadding(out uint numPaddingFrames);
        int IsFormatSupported(int shareMode, IntPtr pFormat, out IntPtr ppClosestMatch);
        int GetMixFormat(out IntPtr ppDeviceFormat);
        int GetDevicePeriod(out long phnsDefaultDevicePeriod, out long phnsMinimumDevicePeriod);
        int Start();
        int Stop();
        int Reset();
        int SetEventHandle(IntPtr eventHandle);
        int GetService(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
    }

    [Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioCaptureClient
    {
        int GetBuffer(out IntPtr ppData, out uint pNumFramesToRead, out uint pdwFlags, out ulong pu64DevicePosition, out ulong pu64QPCPosition);
        int ReleaseBuffer(uint numFramesRead);
        int GetNextPacketSize(out uint pNumFramesInNextPacket);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WAVEFORMATEX
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }
}
