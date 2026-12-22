using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using Longhouse.Core;

namespace Longhouse.Butter;

/// <summary>Describes an audio input (microphone) device reported by the OS.</summary>
public sealed record AudioInputDevice(int Index, string Name);

/// <summary>
/// Streaming PCM playback session backed by Windows waveOut. Write raw signed 16-bit
/// little-endian mono PCM chunks as they arrive from a network/TTS stream without waiting
/// for the full utterance to finish synthesizing.
/// </summary>
public interface IPcmStreamPlayer : IDisposable
{
    bool IsActive { get; }
    int SampleRate { get; }
    int Channels { get; }
    float Volume { get; set; }
    float Pan { get; set; }
    void WritePcmChunk(ReadOnlySpan<byte> pcm16Bytes);
    void Stop();
}

/// <summary>
/// Shared microphone capture session backed by Windows <c>waveIn</c>.
/// Captures signed 16-bit little-endian PCM and can return either raw PCM bytes or a standard RIFF/WAVE buffer.
/// </summary>
public interface IMicrophoneCapture : IDisposable
{
    bool IsRecording { get; }
    void Start(int deviceIndex = -1, int sampleRate = 16000, int channels = 1);
    byte[] StopAndGetWav();
    byte[] StopAndGetPcm();
}

/// <summary>
/// Shared audio service in <c>Longhouse.Butter</c> providing Windows <c>waveOut</c> streaming
/// PCM playback, one-shot WAV playback, and <c>waveIn</c> microphone capture/enumeration so mods do not duplicate P/Invoke.
/// </summary>
public interface IAudioService : IDisposable
{
    IReadOnlyList<AudioInputDevice> GetInputDevices();
    IPcmStreamPlayer CreatePcmStream(int sampleRate = 24000, int channels = 1);
    IMicrophoneCapture CreateMicrophoneCapture();
    bool PlayWavBytes(byte[] wavBytes);
    void StopAllPlayback();
}

public sealed class WindowsAudioService : IAudioService
{
    public const int MaxInflightChunks = 64;

    private readonly ConcurrentDictionary<Guid, IPcmStreamPlayer> _activeStreams = new();
    private readonly object _wavLock = new();
    private GCHandle _pinnedWav;
    private bool _hasPinnedWav;
    private readonly ILogger? _logger;
    private bool _disposed;

    public WindowsAudioService(ILogger? logger = null)
    {
        _logger = logger;
    }

    /// <summary>
    /// Copies signed 16-bit little-endian PCM bytes and scales every sample by <paramref name="volume"/>
    /// (clamped to <c>0..1</c>) with saturation to <c>[-32768, 32767]</c>.
    /// </summary>
    public static byte[] ScalePcm16(ReadOnlySpan<byte> pcm16Bytes, float volume)
    {
        byte[] copy = pcm16Bytes.ToArray();
        float gain = float.IsFinite(volume) ? Math.Clamp(volume, 0f, 1f) : 1f;
        if (MathF.Abs(gain - 1f) < 0.0001f)
        {
            return copy;
        }

        if (gain <= 0.0001f)
        {
            Array.Clear(copy, 0, copy.Length);
            return copy;
        }

        int sampleBytes = copy.Length & ~1;
        Span<byte> span = copy.AsSpan(0, sampleBytes);
        for (int i = 0; i < sampleBytes; i += 2)
        {
            short sample = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(i, 2));
            int scaled = (int)MathF.Round(sample * gain);
            short clamped = (short)Math.Clamp(scaled, short.MinValue, short.MaxValue);
            BinaryPrimitives.WriteInt16LittleEndian(span.Slice(i, 2), clamped);
        }

        return copy;
    }

    /// <summary>
    /// Converts mono signed 16-bit little-endian PCM into interleaved stereo PCM16 using
    /// equal-power stereo panning (<c>theta = (pan + 1) * pi / 4</c>, <c>L = cos(theta) * vol</c>,
    /// <c>R = sin(theta) * vol</c>) with saturation to <c>[-32768, 32767]</c>.
    /// </summary>
    public static byte[] ScaleAndPanMonoToStereoPcm16(ReadOnlySpan<byte> monoPcm16, float volume, float pan)
    {
        int sampleCount = monoPcm16.Length / 2;
        if (sampleCount == 0)
        {
            return Array.Empty<byte>();
        }

        float gain = float.IsFinite(volume) ? Math.Clamp(volume, 0f, 1f) : 1f;
        float clampedPan = float.IsFinite(pan) ? Math.Clamp(pan, -1f, 1f) : 0f;
        byte[] stereo = new byte[sampleCount * 4];
        if (gain <= 0.0001f)
        {
            return stereo;
        }

        float theta = (clampedPan + 1f) * (MathF.PI * 0.25f);
        float leftGain = MathF.Cos(theta) * gain;
        float rightGain = MathF.Sin(theta) * gain;

        Span<byte> dst = stereo;
        for (int i = 0; i < sampleCount; i++)
        {
            short sample = BinaryPrimitives.ReadInt16LittleEndian(monoPcm16.Slice(i * 2, 2));
            short left = (short)Math.Clamp((int)MathF.Round(sample * leftGain), short.MinValue, short.MaxValue);
            short right = (short)Math.Clamp((int)MathF.Round(sample * rightGain), short.MinValue, short.MaxValue);
            BinaryPrimitives.WriteInt16LittleEndian(dst.Slice(i * 4, 2), left);
            BinaryPrimitives.WriteInt16LittleEndian(dst.Slice(i * 4 + 2, 2), right);
        }

        return stereo;
    }

    private static byte[] ScaleStereoPcm16(ReadOnlySpan<byte> stereoPcm16, float volume, float pan)
    {
        byte[] copy = stereoPcm16.ToArray();
        float gain = float.IsFinite(volume) ? Math.Clamp(volume, 0f, 1f) : 1f;
        float clampedPan = float.IsFinite(pan) ? Math.Clamp(pan, -1f, 1f) : 0f;
        if (gain <= 0.0001f)
        {
            Array.Clear(copy, 0, copy.Length);
            return copy;
        }

        float theta = (clampedPan + 1f) * (MathF.PI * 0.25f);
        float leftGain = MathF.Cos(theta) * gain;
        float rightGain = MathF.Sin(theta) * gain;

        int frameBytes = copy.Length & ~3;
        Span<byte> span = copy.AsSpan(0, frameBytes);
        for (int i = 0; i < frameBytes; i += 4)
        {
            short leftIn = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(i, 2));
            short rightIn = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(i + 2, 2));
            short leftOut = (short)Math.Clamp((int)MathF.Round(leftIn * leftGain), short.MinValue, short.MaxValue);
            short rightOut = (short)Math.Clamp((int)MathF.Round(rightIn * rightGain), short.MinValue, short.MaxValue);
            BinaryPrimitives.WriteInt16LittleEndian(span.Slice(i, 2), leftOut);
            BinaryPrimitives.WriteInt16LittleEndian(span.Slice(i + 2, 2), rightOut);
        }

        return copy;
    }

    public IReadOnlyList<AudioInputDevice> GetInputDevices()
    {
        if (!OperatingSystem.IsWindows())
        {
            return Array.Empty<AudioInputDevice>();
        }

        var devices = new List<AudioInputDevice>();
        try
        {
            uint count = WinMm.waveInGetNumDevs();
            for (uint i = 0; i < count; i++)
            {
                if (WinMm.waveInGetDevCapsW((nint)i, out var caps, (uint)Marshal.SizeOf<WinMm.WAVEINCAPSW>()) == 0)
                {
                    devices.Add(new AudioInputDevice((int)i, caps.szPname ?? $"Device {i}"));
                }
            }
        }
        catch
        {
            // Return whatever was discovered.
        }

        return devices;
    }

    public IPcmStreamPlayer CreatePcmStream(int sampleRate = 24000, int channels = 1)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var id = Guid.NewGuid();
        var player = new WaveOutPcmStreamPlayer(sampleRate, channels, _logger, () => _activeStreams.TryRemove(id, out _));
        _activeStreams[id] = player;
        return player;
    }

    public IMicrophoneCapture CreateMicrophoneCapture()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return new WaveInMicrophoneCapture(_logger);
    }

    public bool PlayWavBytes(byte[] wavBytes)
    {
        if (_disposed || !OperatingSystem.IsWindows() || wavBytes == null || wavBytes.Length < 44)
        {
            return false;
        }

        lock (_wavLock)
        {
            if (_disposed)
            {
                return false;
            }

            try
            {
                StopWavPlaybackLocked();
                _pinnedWav = GCHandle.Alloc(wavBytes, GCHandleType.Pinned);
                _hasPinnedWav = true;

                bool ok = WinMm.PlaySoundW(
                    _pinnedWav.AddrOfPinnedObject(),
                    0,
                    WinMm.SND_MEMORY | WinMm.SND_ASYNC | WinMm.SND_NODEFAULT);
                if (!ok)
                {
                    _logger?.Warn($"[AudioService] PlaySoundW returned false for WAV buffer ({wavBytes.Length} bytes).");
                    ReleasePinnedWavLocked();
                }

                return ok;
            }
            catch (Exception ex)
            {
                _logger?.Warn($"[AudioService] PlayWavBytes failed: {ex.Message}");
                ReleasePinnedWavLocked();
                return false;
            }
        }
    }

    public void StopAllPlayback()
    {
        lock (_wavLock)
        {
            StopWavPlaybackLocked();
        }

        foreach (var (_, player) in _activeStreams.ToArray())
        {
            try
            {
                player.Stop();
            }
            catch
            {
                // Ignore shutdown errors.
            }
        }
    }

    private void StopWavPlaybackLocked()
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                _ = WinMm.PlaySoundW(0, 0, 0);
            }
            catch
            {
                // Ignore WinMM stop failures.
            }
        }

        ReleasePinnedWavLocked();
    }

    private void ReleasePinnedWavLocked()
    {
        if (_hasPinnedWav)
        {
            if (_pinnedWav.IsAllocated)
            {
                _pinnedWav.Free();
            }

            _hasPinnedWav = false;
        }
    }

    /// <summary>
    /// Wraps raw signed 16-bit little-endian PCM bytes in a standard RIFF/WAVE header.
    /// </summary>
    public static byte[] BuildWavBytes(byte[] pcmData, int sampleRate = 16000, int channels = 1)
    {
        if (pcmData == null || pcmData.Length == 0)
        {
            return Array.Empty<byte>();
        }

        short ch = (short)Math.Clamp(channels, 1, 2);
        int sr = Math.Clamp(sampleRate, 8000, 96000);
        const short bitsPerSample = 16;
        short blockAlign = (short)(ch * (bitsPerSample / 8));
        int avgBytesPerSec = sr * blockAlign;

        using var ms = new MemoryStream(44 + pcmData.Length);
        using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);

        bw.Write(Encoding.ASCII.GetBytes("RIFF"));
        bw.Write(36 + pcmData.Length);
        bw.Write(Encoding.ASCII.GetBytes("WAVE"));
        bw.Write(Encoding.ASCII.GetBytes("fmt "));
        bw.Write(16);
        bw.Write((short)1); // AudioFormat = PCM
        bw.Write(ch);
        bw.Write(sr);
        bw.Write(avgBytesPerSec);
        bw.Write(blockAlign);
        bw.Write(bitsPerSample);
        bw.Write(Encoding.ASCII.GetBytes("data"));
        bw.Write(pcmData.Length);
        bw.Write(pcmData);

        return ms.ToArray();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        lock (_wavLock)
        {
            StopWavPlaybackLocked();
        }

        foreach (var (_, player) in _activeStreams.ToArray())
        {
            try
            {
                player.Dispose();
            }
            catch
            {
                // Ignore shutdown errors.
            }
        }

        _activeStreams.Clear();
    }

    private sealed class WaveOutPcmStreamPlayer : IPcmStreamPlayer
    {
        private readonly object _lock = new();
        private readonly Action _onDisposed;
        private readonly ILogger? _logger;
        private readonly List<(GCHandle DataHandle, GCHandle HeaderHandle, nint HeaderPtr)> _inflight = new();
        private nint _hWaveOut;
        private float _volume = 1f;
        private float _pan;
        private bool _disposed;

        public int SampleRate { get; }
        public int Channels { get; }
        public bool IsActive => _hWaveOut != 0 && !_disposed;

        public float Volume
        {
            get => Volatile.Read(ref _volume);
            set => Volatile.Write(ref _volume, float.IsFinite(value) ? Math.Clamp(value, 0f, 1f) : 1f);
        }

        public float Pan
        {
            get => Volatile.Read(ref _pan);
            set => Volatile.Write(ref _pan, float.IsFinite(value) ? Math.Clamp(value, -1f, 1f) : 0f);
        }

        public WaveOutPcmStreamPlayer(int sampleRate, int channels, ILogger? logger, Action onDisposed)
        {
            SampleRate = Math.Clamp(sampleRate, 8000, 96000);
            Channels = Math.Clamp(channels, 1, 2);
            _logger = logger;
            _onDisposed = onDisposed;

            if (!OperatingSystem.IsWindows())
            {
                return;
            }

            var format = new WinMm.WAVEFORMATEX
            {
                wFormatTag = 1, // WAVE_FORMAT_PCM
                nChannels = (ushort)Channels,
                nSamplesPerSec = (uint)SampleRate,
                wBitsPerSample = 16,
                nBlockAlign = (ushort)(Channels * 2),
                nAvgBytesPerSec = (uint)(SampleRate * Channels * 2),
                cbSize = 0
            };

            int mm = WinMm.waveOutOpen(out _hWaveOut, WinMm.WAVE_MAPPER, ref format, 0, 0, WinMm.CALLBACK_NULL);
            if (mm != 0)
            {
                _hWaveOut = 0;
                _logger?.Error($"[AudioService] waveOutOpen failed with MMRESULT={mm} (sampleRate={SampleRate}, channels={Channels}).");
            }
        }

        public void WritePcmChunk(ReadOnlySpan<byte> pcm16Bytes)
        {
            if (pcm16Bytes.IsEmpty || !OperatingSystem.IsWindows())
            {
                return;
            }

            lock (_lock)
            {
                if (_disposed || _hWaveOut == 0)
                {
                    return;
                }

                ReclaimCompletedBuffersLocked();
                if (_inflight.Count >= MaxInflightChunks)
                {
                    _logger?.Warn($"[AudioService] Dropping PCM chunk: inflight buffer limit ({MaxInflightChunks}) reached.");
                    return;
                }

                byte[] copy = Channels == 2
                    ? ScaleStereoPcm16(pcm16Bytes, Volume, Pan)
                    : ScalePcm16(pcm16Bytes, Volume);
                var dataHandle = GCHandle.Alloc(copy, GCHandleType.Pinned);
                var header = new WinMm.WAVEHDR
                {
                    lpData = dataHandle.AddrOfPinnedObject(),
                    dwBufferLength = (uint)copy.Length,
                    dwFlags = 0
                };

                var headerHandle = GCHandle.Alloc(header, GCHandleType.Pinned);
                nint headerPtr = headerHandle.AddrOfPinnedObject();
                uint hdrSize = (uint)Marshal.SizeOf<WinMm.WAVEHDR>();

                if (WinMm.waveOutPrepareHeader(_hWaveOut, headerPtr, hdrSize) != 0)
                {
                    headerHandle.Free();
                    dataHandle.Free();
                    return;
                }

                if (WinMm.waveOutWrite(_hWaveOut, headerPtr, hdrSize) != 0)
                {
                    WinMm.waveOutUnprepareHeader(_hWaveOut, headerPtr, hdrSize);
                    headerHandle.Free();
                    dataHandle.Free();
                    return;
                }

                _inflight.Add((dataHandle, headerHandle, headerPtr));
            }
        }

        public void Stop()
        {
            if (!OperatingSystem.IsWindows())
            {
                return;
            }

            lock (_lock)
            {
                if (_hWaveOut != 0)
                {
                    WinMm.waveOutReset(_hWaveOut);
                }

                FreeAllBuffersLocked();
            }
        }

        public void Dispose()
        {
            lock (_lock)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                if (OperatingSystem.IsWindows() && _hWaveOut != 0)
                {
                    WinMm.waveOutReset(_hWaveOut);
                    FreeAllBuffersLocked();
                    WinMm.waveOutClose(_hWaveOut);
                    _hWaveOut = 0;
                }
            }

            _onDisposed();
        }

        private void ReclaimCompletedBuffersLocked()
        {
            const uint WHDR_DONE = 0x00000001;
            uint hdrSize = (uint)Marshal.SizeOf<WinMm.WAVEHDR>();
            for (int i = _inflight.Count - 1; i >= 0; i--)
            {
                var entry = _inflight[i];
                var hdr = Marshal.PtrToStructure<WinMm.WAVEHDR>(entry.HeaderPtr);
                if ((hdr.dwFlags & WHDR_DONE) != 0)
                {
                    WinMm.waveOutUnprepareHeader(_hWaveOut, entry.HeaderPtr, hdrSize);
                    entry.HeaderHandle.Free();
                    entry.DataHandle.Free();
                    _inflight.RemoveAt(i);
                }
            }
        }

        private void FreeAllBuffersLocked()
        {
            uint hdrSize = (uint)Marshal.SizeOf<WinMm.WAVEHDR>();
            foreach (var entry in _inflight)
            {
                if (_hWaveOut != 0)
                {
                    WinMm.waveOutUnprepareHeader(_hWaveOut, entry.HeaderPtr, hdrSize);
                }

                if (entry.HeaderHandle.IsAllocated) entry.HeaderHandle.Free();
                if (entry.DataHandle.IsAllocated) entry.DataHandle.Free();
            }

            _inflight.Clear();
        }
    }

    private sealed class WaveInMicrophoneCapture : IMicrophoneCapture
    {
        private const int BufferCount = 4;
        private const int CallbackDrainTimeoutMs = 1000;
        private const int MaxRecordingSeconds = 60;

        private sealed class PinnedAudioBuffer
        {
            public byte[] Data { get; }
            public GCHandle DataHandle { get; private set; }
            public nint HeaderPtr { get; private set; }

            public PinnedAudioBuffer(int size)
            {
                Data = new byte[size];
                DataHandle = GCHandle.Alloc(Data, GCHandleType.Pinned);
                HeaderPtr = Marshal.AllocHGlobal(Marshal.SizeOf<WinMm.WAVEHDR>());

                var hdr = new WinMm.WAVEHDR
                {
                    lpData = DataHandle.AddrOfPinnedObject(),
                    dwBufferLength = (uint)size
                };
                Marshal.StructureToPtr(hdr, HeaderPtr, fDeleteOld: false);
            }

            public void Free()
            {
                if (HeaderPtr != 0)
                {
                    Marshal.FreeHGlobal(HeaderPtr);
                    HeaderPtr = 0;
                }

                if (DataHandle.IsAllocated)
                {
                    DataHandle.Free();
                }
            }
        }

        private readonly ILogger? _logger;
        private readonly object _sync = new();
        private readonly MemoryStream _pcmBuffer = new();
        private readonly List<PinnedAudioBuffer> _buffers = new(BufferCount);
        private readonly ManualResetEventSlim _noActiveCallbacks = new(initialState: true);

        private WinMm.WaveInProcDelegate? _waveInCallback;
        private nint _hWaveIn;
        private int _sampleRate = 16000;
        private int _channels = 1;
        private int _maxRecordingBytes = 16000 * 2 * MaxRecordingSeconds;
        private int _activeCallbacks;
        private volatile bool _isRecording;
        private volatile bool _disposed;

        public bool IsRecording => _isRecording;

        public WaveInMicrophoneCapture(ILogger? logger)
        {
            _logger = logger;
        }

        public void Start(int deviceIndex = -1, int sampleRate = 16000, int channels = 1)
        {
            if (_disposed || !OperatingSystem.IsWindows())
            {
                return;
            }

            nint failedHandle = 0;
            PinnedAudioBuffer[]? failedBuffers = null;

            lock (_sync)
            {
                if (_isRecording || _disposed || _hWaveIn != 0)
                {
                    return;
                }

                int sr = Math.Clamp(sampleRate, 8000, 96000);
                int ch = Math.Clamp(channels, 1, 2);
                int blockAlign = ch * 2;
                int avgBytesPerSec = sr * blockAlign;
                int bufferSizeBytes = Math.Max(1024, avgBytesPerSec / 5); // ~200ms

                _sampleRate = sr;
                _channels = ch;
                _maxRecordingBytes = avgBytesPerSec * MaxRecordingSeconds;

                try
                {
                    _pcmBuffer.SetLength(0);
                    _waveInCallback = OnWaveInMessage;

                    var format = new WinMm.WAVEFORMATEX
                    {
                        wFormatTag = 1,
                        nChannels = (ushort)ch,
                        nSamplesPerSec = (uint)sr,
                        nAvgBytesPerSec = (uint)avgBytesPerSec,
                        nBlockAlign = (ushort)blockAlign,
                        wBitsPerSample = 16,
                        cbSize = 0
                    };

                    uint deviceId = deviceIndex < 0 ? WinMm.WAVE_MAPPER : (uint)deviceIndex;
                    int openRes = WinMm.waveInOpen(out _hWaveIn, deviceId, ref format, _waveInCallback, 0, WinMm.CALLBACK_FUNCTION);
                    if (openRes != 0 || _hWaveIn == 0)
                    {
                        _logger?.Warn($"[AudioService] waveInOpen(device={deviceIndex}) failed with MMRESULT={openRes}.");
                        _hWaveIn = 0;
                        _waveInCallback = null;
                        return;
                    }

                    int hdrSize = Marshal.SizeOf<WinMm.WAVEHDR>();
                    for (int i = 0; i < BufferCount; i++)
                    {
                        var buf = new PinnedAudioBuffer(bufferSizeBytes);
                        _buffers.Add(buf);

                        int prepRes = WinMm.waveInPrepareHeader(_hWaveIn, buf.HeaderPtr, hdrSize);
                        if (prepRes != 0)
                        {
                            _logger?.Warn($"[AudioService] waveInPrepareHeader failed with MMRESULT={prepRes}.");
                            failedHandle = _hWaveIn;
                            failedBuffers = _buffers.ToArray();
                            _hWaveIn = 0;
                            _buffers.Clear();
                            _waveInCallback = null;
                            break;
                        }

                        int addRes = WinMm.waveInAddBuffer(_hWaveIn, buf.HeaderPtr, hdrSize);
                        if (addRes != 0)
                        {
                            _logger?.Warn($"[AudioService] waveInAddBuffer failed with MMRESULT={addRes}.");
                            failedHandle = _hWaveIn;
                            failedBuffers = _buffers.ToArray();
                            _hWaveIn = 0;
                            _buffers.Clear();
                            _waveInCallback = null;
                            break;
                        }
                    }

                    if (failedHandle == 0)
                    {
                        _isRecording = true;
                        int startRes = WinMm.waveInStart(_hWaveIn);
                        if (startRes != 0)
                        {
                            _logger?.Warn($"[AudioService] waveInStart failed with MMRESULT={startRes}.");
                            _isRecording = false;
                            failedHandle = _hWaveIn;
                            failedBuffers = _buffers.ToArray();
                            _hWaveIn = 0;
                            _buffers.Clear();
                            _waveInCallback = null;
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger?.Warn($"[AudioService] Microphone start failed: {ex.Message}");
                    _isRecording = false;
                    failedHandle = _hWaveIn;
                    failedBuffers = _buffers.ToArray();
                    _hWaveIn = 0;
                    _buffers.Clear();
                    _waveInCallback = null;
                }
            }

            if (failedHandle != 0 || failedBuffers != null)
            {
                TeardownOutsideLock(failedHandle, failedBuffers ?? Array.Empty<PinnedAudioBuffer>(), null);
            }
        }

        public byte[] StopAndGetPcm()
        {
            if (!OperatingSystem.IsWindows())
            {
                return Array.Empty<byte>();
            }

            nint hWaveIn;
            PinnedAudioBuffer[] buffers;
            WinMm.WaveInProcDelegate? callbackRef;

            lock (_sync)
            {
                if (!_isRecording && _hWaveIn == 0)
                {
                    return Array.Empty<byte>();
                }

                _isRecording = false;
                hWaveIn = _hWaveIn;
                buffers = _buffers.ToArray();
                callbackRef = _waveInCallback;
                _hWaveIn = 0;
                _buffers.Clear();
            }

            TeardownOutsideLock(hWaveIn, buffers, callbackRef);

            lock (_sync)
            {
                _waveInCallback = null;
                byte[] pcm = _pcmBuffer.ToArray();
                _pcmBuffer.SetLength(0);
                return pcm;
            }
        }

        public byte[] StopAndGetWav()
        {
            byte[] pcm = StopAndGetPcm();
            if (pcm.Length == 0)
            {
                return Array.Empty<byte>();
            }

            return BuildWavBytes(pcm, _sampleRate, _channels);
        }

        private void OnWaveInMessage(nint hwi, uint uMsg, nuint dwInstance, nint dwParam1, nint dwParam2)
        {
            if (_disposed || uMsg != WinMm.WIM_DATA || dwParam1 == 0)
            {
                return;
            }

            try
            {
                if (Interlocked.Increment(ref _activeCallbacks) == 1)
                {
                    try { _noActiveCallbacks.Reset(); } catch (ObjectDisposedException) { }
                }

                var hdr = Marshal.PtrToStructure<WinMm.WAVEHDR>(dwParam1);
                int recorded = (int)hdr.dwBytesRecorded;
                if (recorded > 0 && hdr.lpData != 0)
                {
                    byte[] chunk = new byte[recorded];
                    Marshal.Copy(hdr.lpData, chunk, 0, recorded);

                    lock (_sync)
                    {
                        if (_isRecording && _pcmBuffer.Length + recorded <= _maxRecordingBytes)
                        {
                            _pcmBuffer.Write(chunk, 0, recorded);
                        }
                    }
                }

                if (_isRecording && !_disposed && hwi != 0)
                {
                    _ = WinMm.waveInAddBuffer(hwi, dwParam1, Marshal.SizeOf<WinMm.WAVEHDR>());
                }
            }
            catch
            {
                // Never throw inside WinMM callback thread.
            }
            finally
            {
                if (Interlocked.Decrement(ref _activeCallbacks) == 0)
                {
                    try { _noActiveCallbacks.Set(); } catch (ObjectDisposedException) { }
                }
            }
        }

        private void TeardownOutsideLock(nint hWaveIn, PinnedAudioBuffer[] buffers, WinMm.WaveInProcDelegate? keepCallback)
        {
            if (hWaveIn != 0)
            {
                try
                {
                    _ = WinMm.waveInStop(hWaveIn);
                    _ = WinMm.waveInReset(hWaveIn);
                }
                catch (Exception ex)
                {
                    _logger?.Warn($"[AudioService] Error stopping waveIn: {ex.Message}");
                }

                _noActiveCallbacks.Wait(CallbackDrainTimeoutMs);

                int hdrSize = Marshal.SizeOf<WinMm.WAVEHDR>();
                foreach (var buf in buffers)
                {
                    try { _ = WinMm.waveInUnprepareHeader(hWaveIn, buf.HeaderPtr, hdrSize); } catch { }
                }

                try { _ = WinMm.waveInClose(hWaveIn); } catch { }
            }

            foreach (var buf in buffers)
            {
                try { buf.Free(); } catch { }
            }

            GC.KeepAlive(keepCallback);
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _isRecording = false;

            nint hWaveIn;
            PinnedAudioBuffer[] buffers;
            WinMm.WaveInProcDelegate? callbackRef;

            lock (_sync)
            {
                hWaveIn = _hWaveIn;
                buffers = _buffers.ToArray();
                callbackRef = _waveInCallback;
                _hWaveIn = 0;
                _buffers.Clear();
            }

            TeardownOutsideLock(hWaveIn, buffers, callbackRef);

            lock (_sync)
            {
                _waveInCallback = null;
                _pcmBuffer.Dispose();
            }

            _noActiveCallbacks.Dispose();
        }
    }

    private static class WinMm
    {
        public const uint WAVE_MAPPER = 0xFFFFFFFF;
        public const uint CALLBACK_NULL = 0x00000000;
        public const uint CALLBACK_FUNCTION = 0x00030000;
        public const uint WIM_DATA = 0x000003C0;
        public const uint SND_ASYNC = 0x0001;
        public const uint SND_NODEFAULT = 0x0002;
        public const uint SND_MEMORY = 0x0004;

        public delegate void WaveInProcDelegate(
            nint hwi,
            uint uMsg,
            nuint dwInstance,
            nint dwParam1,
            nint dwParam2);

        [StructLayout(LayoutKind.Sequential)]
        public struct WAVEFORMATEX
        {
            public ushort wFormatTag;
            public ushort nChannels;
            public uint nSamplesPerSec;
            public uint nAvgBytesPerSec;
            public ushort nBlockAlign;
            public ushort wBitsPerSample;
            public ushort cbSize;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct WAVEHDR
        {
            public nint lpData;
            public uint dwBufferLength;
            public uint dwBytesRecorded;
            public nint dwUser;
            public uint dwFlags;
            public uint dwLoops;
            public nint lpNext;
            public nint reserved;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct WAVEINCAPSW
        {
            public ushort wMid;
            public ushort wPid;
            public uint vDriverVersion;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string szPname;
            public uint dwFormats;
            public ushort wChannels;
            public ushort wReserved1;
        }

        [DllImport("winmm.dll")]
        public static extern uint waveInGetNumDevs();

        [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
        public static extern int waveInGetDevCapsW(nint uDeviceID, out WAVEINCAPSW pwic, uint cbwic);

        [DllImport("winmm.dll")]
        public static extern int waveOutOpen(out nint phwo, uint uDeviceID, ref WAVEFORMATEX pwfx, nint dwCallback, nint dwInstance, uint fdwOpen);

        [DllImport("winmm.dll")]
        public static extern int waveOutPrepareHeader(nint hwo, nint pwh, uint cbwh);

        [DllImport("winmm.dll")]
        public static extern int waveOutUnprepareHeader(nint hwo, nint pwh, uint cbwh);

        [DllImport("winmm.dll")]
        public static extern int waveOutWrite(nint hwo, nint pwh, uint cbwh);

        [DllImport("winmm.dll")]
        public static extern int waveOutReset(nint hwo);

        [DllImport("winmm.dll")]
        public static extern int waveOutClose(nint hwo);

        [DllImport("winmm.dll")]
        public static extern int waveInOpen(
            out nint phwi,
            uint uDeviceID,
            ref WAVEFORMATEX pwfx,
            WaveInProcDelegate dwCallback,
            nuint dwInstance,
            uint fdwOpen);

        [DllImport("winmm.dll")]
        public static extern int waveInPrepareHeader(nint hwi, nint pwh, int cbwh);

        [DllImport("winmm.dll")]
        public static extern int waveInAddBuffer(nint hwi, nint pwh, int cbwh);

        [DllImport("winmm.dll")]
        public static extern int waveInStart(nint hwi);

        [DllImport("winmm.dll")]
        public static extern int waveInStop(nint hwi);

        [DllImport("winmm.dll")]
        public static extern int waveInReset(nint hwi);

        [DllImport("winmm.dll")]
        public static extern int waveInUnprepareHeader(nint hwi, nint pwh, int cbwh);

        [DllImport("winmm.dll")]
        public static extern int waveInClose(nint hwi);

        [DllImport("winmm.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool PlaySoundW(nint pszSound, nint hmod, uint fdwSound);
    }
}
