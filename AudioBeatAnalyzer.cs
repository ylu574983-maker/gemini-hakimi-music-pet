using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace HakimiPet;

public readonly record struct AudioMetricsSnapshot(
    float[] Bands7,
    double Energy,
    double Bass,
    double BeatPulse,
    bool IsHype,
    double EstimatedBpm,
    bool IsCapturing,
    bool IsDemoMode);

/// <summary>
/// 纯原生零依赖 Windows WASAPI Loopback 实时音频频谱 & 节拍分析器。
/// - 静默时自动停止释放 COM，0% CPU；
/// - 7 段二阶 Biquad 带通滤波器 + 动态低频鼓点检测 + 施密特防抖 Hype/Chill 分类；
/// - 内置 128 BPM 演示波形合成器，没开播放器也能一键试玩 DJ 打碟台！
/// </summary>
public sealed class AudioBeatAnalyzer : IDisposable
{
    private static readonly double[] BandCentersHz = [70, 160, 360, 820, 1800, 3800, 7600];
    private static readonly double[] BandQs = [0.95, 1.05, 1.15, 1.15, 1.10, 1.00, 0.90];
    private static readonly double[] BandGains = [3.6, 3.3, 3.0, 2.8, 3.1, 3.6, 4.4];

    private readonly object _lock = new();
    private readonly float[] _bands = new float[7];
    private double _energy;
    private double _bass;
    private double _beatPulse;
    private bool _isHype;
    private double _estimatedBpm;
    private bool _isCapturing;

    private volatile bool _activeRequested;
    private volatile bool _demoEnabled;
    private volatile bool _demoHype;
    private volatile bool _disposed;
    private DateTime _inactiveSinceUtc = DateTime.UtcNow;

    private Thread? _worker;
    private CancellationTokenSource? _cts;
    private readonly AutoResetEvent _wake = new(false);

    // 节拍与情绪分类状态
    private double _bassAvg = 0.08;
    private double _lastBeatSec = -10.0;
    private readonly Queue<double> _beatTimes = new();
    private double _hypeScore;
    private double _hypeHoldSec;
    private double _chillHoldSec;
    private double _demoTimeSec;

    public AudioBeatAnalyzer()
    {
        _cts = new CancellationTokenSource();
        _worker = new Thread(WorkerLoop)
        {
            IsBackground = true,
            Name = "HakimiWasapiBeatAnalyzer"
        };
        _worker.SetApartmentState(ApartmentState.MTA);
        _worker.Start();
    }

    public void SetActive(bool active)
    {
        if (active)
        {
            _activeRequested = true;
            _wake.Set();
        }
        else if (_activeRequested)
        {
            _activeRequested = false;
            _inactiveSinceUtc = DateTime.UtcNow;
        }
    }

    public void SetDemoMode(bool enabled, bool hype)
    {
        _demoEnabled = enabled;
        _demoHype = hype;
        if (enabled)
        {
            lock (_lock)
            {
                _isHype = hype;
                _estimatedBpm = hype ? 128.0 : 78.0;
                _demoTimeSec = 0;
            }
            _wake.Set();
        }
        else
        {
            lock (_lock)
            {
                Array.Clear(_bands);
                _energy = 0;
                _bass = 0;
                _beatPulse = 0;
                _isHype = false;
                _estimatedBpm = 0;
            }
        }
    }

    public AudioMetricsSnapshot GetSnapshot(double decayDt = 0.016)
    {
        bool demo = _demoEnabled;
        if (demo)
        {
            return StepDemoSynth(decayDt, _demoHype);
        }

        lock (_lock)
        {
            // UI 线程渲染帧间做平滑衰减，避免 60fps 下的阶梯感
            double pulse = _beatPulse * Math.Pow(0.015, Math.Clamp(decayDt, 0.0, 0.1));
            _beatPulse = pulse < 0.005 ? 0 : pulse;

            var copy = new float[7];
            Array.Copy(_bands, copy, 7);
            return new AudioMetricsSnapshot(
                copy, _energy, _bass, _beatPulse, _isHype, _estimatedBpm, _isCapturing, false);
        }
    }

    private AudioMetricsSnapshot StepDemoSynth(double dt, bool hype)
    {
        _demoTimeSec += Math.Clamp(dt, 0.0, 0.08);
        double bpm = hype ? 128.0 : 78.0;
        double beatPeriod = 60.0 / bpm;
        double phase = (_demoTimeSec % beatPeriod) / beatPeriod;
        double beat = Math.Exp(-phase * (hype ? 7.0 : 4.2));
        if (!hype) beat *= 0.42;

        var bands = new float[7];
        for (int i = 0; i < 7; i++)
        {
            double wave = 0.5 + 0.5 * Math.Sin(_demoTimeSec * (hype ? 5.2 + i * 1.4 : 1.7 + i * 0.45) + i * 0.9);
            double kick = i <= 1 ? beat * (hype ? 0.92 : 0.35) : (i <= 3 ? beat * 0.45 : beat * 0.28);
            double baseLvl = hype ? (0.28 + wave * 0.52) : (0.14 + wave * 0.28);
            bands[i] = (float)Math.Clamp(baseLvl + kick * 0.58, 0.04, 1.0);
        }
        double energy = hype ? Math.Clamp(0.58 + beat * 0.38, 0, 1) : Math.Clamp(0.28 + beat * 0.18, 0, 1);
        double bass = (bands[0] + bands[1]) * 0.5;
        return new AudioMetricsSnapshot(bands, energy, bass, beat, hype, bpm, true, true);
    }

    private void WorkerLoop()
    {
        var ct = _cts?.Token ?? CancellationToken.None;
        while (!ct.IsCancellationRequested && !_disposed)
        {
            if (!_activeRequested || _demoEnabled)
            {
                _wake.WaitOne(250);
                continue;
            }

            try
            {
                RunCaptureSession(ct);
            }
            catch
            {
                // 设备切换或驱动短暂失效：释放后延迟 1.5s 自动重连
            }

            lock (_lock) { _isCapturing = false; }
            if (!ct.IsCancellationRequested && !_disposed && _activeRequested && !_demoEnabled)
            {
                Thread.Sleep(1500);
            }
        }
    }

    private void RunCaptureSession(CancellationToken ct)
    {
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        IAudioClient? audioClient = null;
        IAudioCaptureClient? captureClient = null;
        IntPtr mixFormatPtr = IntPtr.Zero;

        try
        {
            enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            if (enumerator.GetDefaultAudioEndpoint(0 /* eRender */, 1 /* eMultimedia */, out device) != 0 || device is null)
                return;

            Guid iidAudioClient = typeof(IAudioClient).GUID;
            if (device.Activate(ref iidAudioClient, 0x17 /* CLSCTX_ALL */, IntPtr.Zero, out object clientObj) != 0
                || clientObj is not IAudioClient ac)
                return;
            audioClient = ac;

            if (audioClient.GetMixFormat(out mixFormatPtr) != 0 || mixFormatPtr == IntPtr.Zero)
                return;

            var wf = Marshal.PtrToStructure<WAVEFORMATEX>(mixFormatPtr);
            int sampleRate = Math.Max(8000, (int)wf.nSamplesPerSec);
            int channels = Math.Max(1, (int)wf.nChannels);
            int bitsPerSample = wf.wBitsPerSample;
            bool isFloat = wf.wFormatTag == 3 || (wf.wFormatTag == 0xFFFE && bitsPerSample == 32);

            const uint AUDCLNT_STREAMFLAGS_LOOPBACK = 0x00020000;
            if (audioClient.Initialize(0, AUDCLNT_STREAMFLAGS_LOOPBACK, 1_000_000, 0, mixFormatPtr, IntPtr.Zero) != 0)
                return;

            Guid iidCapture = typeof(IAudioCaptureClient).GUID;
            if (audioClient.GetService(ref iidCapture, out object capObj) != 0 || capObj is not IAudioCaptureClient cap)
                return;
            captureClient = cap;

            if (audioClient.Start() != 0) return;
            lock (_lock) { _isCapturing = true; }

            var filters = new BiquadBandpass[7];
            for (int i = 0; i < 7; i++)
                filters[i] = new BiquadBandpass(sampleRate, BandCentersHz[i], BandQs[i]);

            int winSamples = Math.Max(1, sampleRate * 20 / 1000); // ~20ms 分析窗
            var accSq = new double[7];
            double accTotalSq = 0;
            int accCount = 0;
            double sessionSec = 0;

            while (!ct.IsCancellationRequested && !_disposed && !_demoEnabled)
            {
                if (!_activeRequested && (DateTime.UtcNow - _inactiveSinceUtc).TotalSeconds > 3.0)
                    break;

                Thread.Sleep(12);

                while (!ct.IsCancellationRequested
                    && captureClient.GetNextPacketSize(out uint packetFrames) == 0
                    && packetFrames > 0)
                {
                    int hr = captureClient.GetBuffer(out IntPtr dataPtr, out uint numFrames, out uint flags, out _, out _);
                    if (hr != 0)
                    {
                        // 设备失效等错误直接退出触发外层重连
                        if (hr == unchecked((int)0x88890004)) return;
                        break;
                    }

                    try
                    {
                        bool silent = (flags & 0x2) != 0;
                        if (silent || dataPtr == IntPtr.Zero || numFrames == 0)
                        {
                            double dtSil = numFrames / (double)sampleRate;
                            sessionSec += dtSil;
                            DecaySilent(dtSil);
                            continue;
                        }

                        int totalSamples = (int)numFrames * channels;
                        if (isFloat && bitsPerSample == 32)
                        {
                            var buf = new float[totalSamples];
                            Marshal.Copy(dataPtr, buf, 0, totalSamples);
                            for (int f = 0; f < numFrames; f++)
                            {
                                int bi = f * channels;
                                double mono = channels >= 2 ? 0.5 * (buf[bi] + buf[bi + 1]) : buf[bi];
                                accTotalSq += mono * mono;
                                for (int b = 0; b < 7; b++)
                                {
                                    double y = filters[b].Process(mono);
                                    accSq[b] += y * y;
                                }
                                accCount++;
                                if (accCount >= winSamples)
                                {
                                    double dtWin = accCount / (double)sampleRate;
                                    sessionSec += dtWin;
                                    CommitWindow(accSq, accTotalSq, accCount, dtWin, sessionSec);
                                    Array.Clear(accSq);
                                    accTotalSq = 0;
                                    accCount = 0;
                                }
                            }
                        }
                        else if (bitsPerSample == 16)
                        {
                            var buf = new short[totalSamples];
                            Marshal.Copy(dataPtr, buf, 0, totalSamples);
                            for (int f = 0; f < numFrames; f++)
                            {
                                int bi = f * channels;
                                double mono = (channels >= 2 ? 0.5 * (buf[bi] + buf[bi + 1]) : buf[bi]) / 32768.0;
                                accTotalSq += mono * mono;
                                for (int b = 0; b < 7; b++)
                                {
                                    double y = filters[b].Process(mono);
                                    accSq[b] += y * y;
                                }
                                accCount++;
                                if (accCount >= winSamples)
                                {
                                    double dtWin = accCount / (double)sampleRate;
                                    sessionSec += dtWin;
                                    CommitWindow(accSq, accTotalSq, accCount, dtWin, sessionSec);
                                    Array.Clear(accSq);
                                    accTotalSq = 0;
                                    accCount = 0;
                                }
                            }
                        }
                    }
                    finally
                    {
                        captureClient.ReleaseBuffer(numFrames);
                    }
                }
            }

            try { audioClient.Stop(); } catch { }
        }
        finally
        {
            if (mixFormatPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(mixFormatPtr);
            if (captureClient is not null) try { Marshal.ReleaseComObject(captureClient); } catch { }
            if (audioClient is not null) try { Marshal.ReleaseComObject(audioClient); } catch { }
            if (device is not null) try { Marshal.ReleaseComObject(device); } catch { }
            if (enumerator is not null) try { Marshal.ReleaseComObject(enumerator); } catch { }
            lock (_lock) { _isCapturing = false; }
        }
    }

    private void CommitWindow(double[] accSq, double accTotalSq, int count, double dtWin, double nowSec)
    {
        var raw = new float[7];
        for (int i = 0; i < 7; i++)
        {
            double rms = Math.Sqrt(accSq[i] / count);
            // 对数压缩映射，既保留轻音乐微动又避免响度爆表
            raw[i] = (float)Math.Clamp(Math.Sqrt(rms * BandGains[i]) * 1.18, 0.0, 1.0);
        }
        double totalRms = Math.Sqrt(accTotalSq / count);
        double energy = Math.Clamp(Math.Sqrt(totalRms * 3.8) * 1.15, 0.0, 1.0);
        double bass = (raw[0] * 0.58 + raw[1] * 0.42);

        // 动态移动平均阈值检测低频重鼓点
        double avgAlpha = Math.Clamp(dtWin / 0.85, 0.01, 0.15);
        _bassAvg = _bassAvg * (1.0 - avgAlpha) + bass * avgAlpha;
        bool triggered = bass > Math.Max(0.26, _bassAvg * 1.32) && (nowSec - _lastBeatSec) >= 0.19;
        if (triggered)
        {
            _lastBeatSec = nowSec;
            _beatTimes.Enqueue(nowSec);
        }
        while (_beatTimes.Count > 0 && (nowSec - _beatTimes.Peek()) > 4.5)
            _beatTimes.Dequeue();

        double beatsPerSec = _beatTimes.Count / 4.5;
        double estBpm = Math.Clamp(beatsPerSec * 60.0, 0, 200);
        if (estBpm < 45) estBpm = 0;

        // 活跃度评分 + 施密特触发器防抖（避免同一首歌里墨镜/DJ台闪烁）
        double instantHype = bass * 0.44 + energy * 0.34 + Math.Clamp(beatsPerSec / 2.4, 0.0, 1.0) * 0.22;
        double hAlpha = Math.Clamp(dtWin / 1.8, 0.01, 0.12);
        _hypeScore = _hypeScore * (1.0 - hAlpha) + instantHype * hAlpha;

        lock (_lock)
        {
            for (int i = 0; i < 7; i++)
            {
                double k = raw[i] > _bands[i] ? 0.62 : 0.26;
                _bands[i] = (float)(_bands[i] + (raw[i] - _bands[i]) * k);
            }
            _energy = _energy * 0.72 + energy * 0.28;
            _bass = bass;
            if (triggered)
            {
                _beatPulse = Math.Clamp(0.68 + (bass - _bassAvg) * 1.6, 0.68, 1.0);
            }
            _estimatedBpm = estBpm;

            if (!_isHype)
            {
                if (_hypeScore >= 0.54)
                {
                    _hypeHoldSec += dtWin;
                    if (_hypeHoldSec >= 2.2) { _isHype = true; _hypeHoldSec = 0; _chillHoldSec = 0; }
                }
                else _hypeHoldSec = Math.Max(0, _hypeHoldSec - dtWin);
            }
            else
            {
                if (_hypeScore <= 0.37)
                {
                    _chillHoldSec += dtWin;
                    if (_chillHoldSec >= 3.8) { _isHype = false; _chillHoldSec = 0; _hypeHoldSec = 0; }
                }
                else _chillHoldSec = Math.Max(0, _chillHoldSec - dtWin);
            }
        }
    }

    private void DecaySilent(double dt)
    {
        double k = Math.Pow(0.08, Math.Clamp(dt, 0.0, 0.2));
        lock (_lock)
        {
            for (int i = 0; i < 7; i++) _bands[i] = (float)(_bands[i] * k);
            _energy *= k;
            _bass *= k;
            _beatPulse *= k;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _activeRequested = false;
        try { _cts?.Cancel(); } catch { }
        _wake.Set();
        try { _cts?.Dispose(); } catch { }
        try { _wake.Dispose(); } catch { }
    }

    private sealed class BiquadBandpass
    {
        private readonly double _b0, _b1, _b2, _a1, _a2;
        private double _x1, _x2, _y1, _y2;

        public BiquadBandpass(double sampleRate, double centerHz, double q)
        {
            double clamped = Math.Clamp(centerHz, 25.0, sampleRate * 0.45);
            double w0 = 2.0 * Math.PI * clamped / sampleRate;
            double alpha = Math.Sin(w0) / (2.0 * q);
            double a0 = 1.0 + alpha;
            _b0 = alpha / a0;
            _b1 = 0.0;
            _b2 = -alpha / a0;
            _a1 = (-2.0 * Math.Cos(w0)) / a0;
            _a2 = (1.0 - alpha) / a0;
        }

        public double Process(double x)
        {
            double y = _b0 * x + _b1 * _x1 + _b2 * _x2 - _a1 * _y1 - _a2 * _y2;
            _x2 = _x1; _x1 = x;
            _y2 = _y1; _y1 = y;
            return y;
        }
    }

    // ==================== 原生 Core Audio COM Interop ====================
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
