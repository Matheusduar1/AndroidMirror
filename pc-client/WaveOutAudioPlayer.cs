using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace AndroidMirror
{
    /// <summary>
    /// Low-latency PCM audio player (48 kHz, 16-bit stereo) backed by Windows winmm.dll waveOut.
    /// Uses a pre-pinned ring of WAVEHDR slots polled via WHDR_DONE to avoid GC delegate issues.
    /// </summary>
    public sealed class WaveOutAudioPlayer : IDisposable
    {
        private const int SampleRate = 48000;
        private const int Channels = 2;
        private const int BitsPerSample = 16;
        private const int BlockAlign = Channels * (BitsPerSample / 8);
        private const int AvgBytesPerSec = SampleRate * BlockAlign;

        private const int RingCount = 16;
        private const int SlotCapacity = 8192;
        private const int MaxInFlightBuffers = 6; // ~128 ms ceiling at 4096 bytes/packet
        private const uint WhdrDone = 0x00000001;
        private const uint WhdrPrepared = 0x00000002;
        private const uint WaveMapper = 0xFFFFFFFF;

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

        [StructLayout(LayoutKind.Sequential)]
        private struct WAVEHDR
        {
            public IntPtr lpData;
            public uint dwBufferLength;
            public uint dwBytesRecorded;
            public IntPtr dwUser;
            public uint dwFlags;
            public uint dwLoops;
            public IntPtr lpNext;
            public IntPtr reserved;
        }

        [DllImport("winmm.dll")]
        private static extern uint waveOutGetNumDevs();

        [DllImport("winmm.dll")]
        private static extern int waveOutOpen(
            out IntPtr hWaveOut,
            uint uDeviceID,
            ref WAVEFORMATEX lpFormat,
            IntPtr dwCallback,
            IntPtr dwInstance,
            uint fdwOpen);

        [DllImport("winmm.dll")]
        private static extern int waveOutPrepareHeader(IntPtr hWaveOut, IntPtr lpWaveOutHdr, uint uSize);

        [DllImport("winmm.dll")]
        private static extern int waveOutUnprepareHeader(IntPtr hWaveOut, IntPtr lpWaveOutHdr, uint uSize);

        [DllImport("winmm.dll")]
        private static extern int waveOutWrite(IntPtr hWaveOut, IntPtr lpWaveOutHdr, uint uSize);

        [DllImport("winmm.dll")]
        private static extern int waveOutReset(IntPtr hWaveOut);

        [DllImport("winmm.dll")]
        private static extern int waveOutClose(IntPtr hWaveOut);

        private sealed class Slot
        {
            public readonly byte[] Buffer = new byte[SlotCapacity];
            public readonly GCHandle BufferHandle;
            public readonly IntPtr HeaderPtr;
            public bool Submitted;

            public Slot()
            {
                BufferHandle = GCHandle.Alloc(Buffer, GCHandleType.Pinned);
                HeaderPtr = Marshal.AllocHGlobal(Marshal.SizeOf<WAVEHDR>());
                var hdr = new WAVEHDR
                {
                    lpData = BufferHandle.AddrOfPinnedObject(),
                    dwBufferLength = SlotCapacity,
                    dwFlags = WhdrDone
                };
                Marshal.StructureToPtr(hdr, HeaderPtr, false);
            }

            public void Free()
            {
                if (BufferHandle.IsAllocated)
                {
                    BufferHandle.Free();
                }
                if (HeaderPtr != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(HeaderPtr);
                }
            }
        }

        private readonly object _sync = new object();
        private IntPtr _hWaveOut;
        private Slot[]? _slots;
        private int _cursor;
        private volatile float _volume = 1.0f;
        private volatile bool _muted;
        private volatile float _currentLevel;
        private bool _disposed;
        private long _retryOpenAtMs;
        private long _lastSubmitMs;

        public bool IsOpen { get; private set; }
        public string? LastError { get; private set; }

        public float Volume
        {
            get => _volume;
            set => _volume = Math.Clamp(value, 0.0f, 1.5f);
        }

        public bool Muted
        {
            get => _muted;
            set => _muted = value;
        }

        /// <summary>Nivel atual (0..1); zera sozinho quando o celular para de enviar audio.</summary>
        public float CurrentLevel =>
            Environment.TickCount64 - Interlocked.Read(ref _lastSubmitMs) > 400 ? 0f : _currentLevel;

        public static bool HasOutputDevice => waveOutGetNumDevs() > 0;

        public bool EnsureOpen()
        {
            lock (_sync)
            {
                if (_disposed)
                {
                    return false;
                }
                if (_hWaveOut != IntPtr.Zero)
                {
                    return true;
                }
                if (Environment.TickCount64 < _retryOpenAtMs)
                {
                    return false;
                }

                var format = new WAVEFORMATEX
                {
                    wFormatTag = 1, // WAVE_FORMAT_PCM
                    nChannels = Channels,
                    nSamplesPerSec = SampleRate,
                    nAvgBytesPerSec = AvgBytesPerSec,
                    nBlockAlign = BlockAlign,
                    wBitsPerSample = BitsPerSample,
                    cbSize = 0
                };

                int res = waveOutOpen(out IntPtr handle, WaveMapper, ref format, IntPtr.Zero, IntPtr.Zero, 0);
                if (res != 0)
                {
                    LastError = $"waveOutOpen falhou (codigo {res})";
                    IsOpen = false;
                    _retryOpenAtMs = Environment.TickCount64 + 1000;
                    return false;
                }

                _hWaveOut = handle;
                _slots = new Slot[RingCount];
                uint hdrSize = (uint)Marshal.SizeOf<WAVEHDR>();
                for (int i = 0; i < RingCount; i++)
                {
                    _slots[i] = new Slot();
                    waveOutPrepareHeader(_hWaveOut, _slots[i].HeaderPtr, hdrSize);
                    // Mark initially ready for writing
                    var hdr = Marshal.PtrToStructure<WAVEHDR>(_slots[i].HeaderPtr);
                    hdr.dwFlags |= WhdrDone;
                    Marshal.StructureToPtr(hdr, _slots[i].HeaderPtr, false);
                }
                _cursor = 0;
                IsOpen = true;
                LastError = null;
                return true;
            }
        }

        public void SubmitPcm(ReadOnlySpan<byte> pcmBytes)
        {
            if (pcmBytes.IsEmpty)
            {
                return;
            }

            lock (_sync)
            {
                if (_disposed || !EnsureOpen() || _slots == null)
                {
                    return;
                }

                uint hdrSize = (uint)Marshal.SizeOf<WAVEHDR>();
                int inFlight = 0;
                for (int i = 0; i < RingCount; i++)
                {
                    if (_slots[i].Submitted)
                    {
                        var h = Marshal.PtrToStructure<WAVEHDR>(_slots[i].HeaderPtr);
                        if ((h.dwFlags & WhdrDone) != 0)
                        {
                            _slots[i].Submitted = false;
                        }
                        else
                        {
                            inFlight++;
                        }
                    }
                }

                if (inFlight >= MaxInFlightBuffers)
                {
                    // Drop oldest/incoming excess to keep latency tight
                    return;
                }

                Slot? target = null;
                for (int i = 0; i < RingCount; i++)
                {
                    int idx = (_cursor + i) % RingCount;
                    if (!_slots[idx].Submitted)
                    {
                        target = _slots[idx];
                        _cursor = (idx + 1) % RingCount;
                        break;
                    }
                }

                if (target == null)
                {
                    return;
                }

                int copyLen = Math.Min(pcmBytes.Length, SlotCapacity);
                pcmBytes.Slice(0, copyLen).CopyTo(target.Buffer);

                bool muted = _muted;
                float vol = _volume;
                double sumSq = 0;
                int sampleCount = copyLen / 2;

                if (sampleCount > 0)
                {
                    var shorts = MemoryMarshal.Cast<byte, short>(target.Buffer.AsSpan(0, sampleCount * 2));
                    if (muted)
                    {
                        shorts.Clear();
                    }
                    else
                    {
                        bool scale = Math.Abs(vol - 1.0f) > 0.005f;
                        for (int i = 0; i < shorts.Length; i++)
                        {
                            int s = shorts[i];
                            if (scale)
                            {
                                s = Math.Clamp((int)(s * vol), short.MinValue, short.MaxValue);
                                shorts[i] = (short)s;
                            }
                            double norm = s / 32768.0;
                            sumSq += norm * norm;
                        }
                    }
                }

                float rms = sampleCount > 0 ? (float)Math.Sqrt(sumSq / sampleCount) : 0f;
                _currentLevel = muted ? 0f : Math.Clamp(rms * 2.4f, 0f, 1f);

                var hdr = Marshal.PtrToStructure<WAVEHDR>(target.HeaderPtr);
                if ((hdr.dwFlags & WhdrPrepared) == 0)
                {
                    waveOutPrepareHeader(_hWaveOut, target.HeaderPtr, hdrSize);
                    hdr = Marshal.PtrToStructure<WAVEHDR>(target.HeaderPtr);
                }
                hdr.dwBufferLength = (uint)copyLen;
                hdr.dwFlags &= ~WhdrDone;
                Marshal.StructureToPtr(hdr, target.HeaderPtr, false);

                target.Submitted = true;
                int writeRes = waveOutWrite(_hWaveOut, target.HeaderPtr, hdrSize);
                Interlocked.Exchange(ref _lastSubmitMs, Environment.TickCount64);
                if (writeRes != 0)
                {
                    // Placa de som removida ou trocada: fecha e reabre no proximo pacote.
                    target.Submitted = false;
                    LastError = $"waveOutWrite falhou (codigo {writeRes})";
                    CloseDevice();
                    _retryOpenAtMs = Environment.TickCount64 + 1000;
                }
            }
        }

        public void Reset()
        {
            lock (_sync)
            {
                _currentLevel = 0f;
                if (_hWaveOut != IntPtr.Zero)
                {
                    waveOutReset(_hWaveOut);
                }
                if (_slots != null)
                {
                    foreach (Slot slot in _slots)
                    {
                        slot.Submitted = false;
                        var hdr = Marshal.PtrToStructure<WAVEHDR>(slot.HeaderPtr);
                        hdr.dwFlags |= WhdrDone;
                        Marshal.StructureToPtr(hdr, slot.HeaderPtr, false);
                    }
                }
            }
        }

        public void Dispose()
        {
            lock (_sync)
            {
                if (_disposed)
                {
                    return;
                }
                _disposed = true;
                CloseDevice();
            }
        }

        // Chamar sempre com _sync adquirido.
        private void CloseDevice()
        {
            _currentLevel = 0f;
            IsOpen = false;
            if (_hWaveOut == IntPtr.Zero)
            {
                return;
            }

            waveOutReset(_hWaveOut);
            if (_slots != null)
            {
                uint hdrSize = (uint)Marshal.SizeOf<WAVEHDR>();
                foreach (Slot slot in _slots)
                {
                    waveOutUnprepareHeader(_hWaveOut, slot.HeaderPtr, hdrSize);
                    slot.Free();
                }
                _slots = null;
            }
            waveOutClose(_hWaveOut);
            _hWaveOut = IntPtr.Zero;
        }
    }
}
