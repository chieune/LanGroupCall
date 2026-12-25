using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using LanGroupCall.Shared;

namespace LanGroupCall.Client
{
    public sealed class AudioDevice
    {
        public int Id { get; set; }
        public string Name { get; set; }
        public override string ToString() { return Name; }
    }

    /// <summary>winmm: waveIn/waveOut 8 kHz mono PCM16 — có sẵn trên Win7/8/10/11, không cần DLL ngoài.</summary>
    internal static class Winmm
    {
        public const int CALLBACK_FUNCTION = 0x00030000;
        public const int WIM_DATA = 0x3C0;
        public const int WOM_DONE = 0x3BD;
        public const int WHDR_DONE = 0x1;
        public const int WAVE_MAPPER = -1;

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        public delegate void WaveCallback(IntPtr hwo, int msg, IntPtr inst, IntPtr p1, IntPtr p2);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Pack = 1)]
        public struct WaveFormatEx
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
        public struct WaveHdr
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

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct WaveInCaps
        {
            public ushort wMid;
            public ushort wPid;
            public uint vDriverVersion;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szPname;
            public uint dwFormats;
            public ushort wChannels;
            public ushort wReserved1;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct WaveOutCaps
        {
            public ushort wMid;
            public ushort wPid;
            public uint vDriverVersion;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szPname;
            public uint dwFormats;
            public ushort wChannels;
            public ushort wReserved1;
            public uint dwSupport;
        }

        [DllImport("winmm.dll")] public static extern int waveInGetNumDevs();
        [DllImport("winmm.dll")] public static extern int waveOutGetNumDevs();
        [DllImport("winmm.dll")] public static extern int waveInGetDevCaps(int id, ref WaveInCaps caps, int size);
        [DllImport("winmm.dll")] public static extern int waveOutGetDevCaps(int id, ref WaveOutCaps caps, int size);

        [DllImport("winmm.dll")] public static extern int waveInOpen(out IntPtr h, int id, ref WaveFormatEx fmt, IntPtr callback, IntPtr inst, int flags);
        [DllImport("winmm.dll")] public static extern int waveInPrepareHeader(IntPtr h, IntPtr hdr, int size);
        [DllImport("winmm.dll")] public static extern int waveInUnprepareHeader(IntPtr h, IntPtr hdr, int size);
        [DllImport("winmm.dll")] public static extern int waveInAddBuffer(IntPtr h, IntPtr hdr, int size);
        [DllImport("winmm.dll")] public static extern int waveInStart(IntPtr h);
        [DllImport("winmm.dll")] public static extern int waveInStop(IntPtr h);
        [DllImport("winmm.dll")] public static extern int waveInReset(IntPtr h);
        [DllImport("winmm.dll")] public static extern int waveInClose(IntPtr h);

        [DllImport("winmm.dll")] public static extern int waveOutOpen(out IntPtr h, int id, ref WaveFormatEx fmt, IntPtr callback, IntPtr inst, int flags);
        [DllImport("winmm.dll")] public static extern int waveOutPrepareHeader(IntPtr h, IntPtr hdr, int size);
        [DllImport("winmm.dll")] public static extern int waveOutUnprepareHeader(IntPtr h, IntPtr hdr, int size);
        [DllImport("winmm.dll")] public static extern int waveOutWrite(IntPtr h, IntPtr hdr, int size);
        [DllImport("winmm.dll")] public static extern int waveOutReset(IntPtr h);
        [DllImport("winmm.dll")] public static extern int waveOutClose(IntPtr h);
    }

    public static class AudioIo
    {
        internal static Winmm.WaveFormatEx PcmFormat()
        {
            return new Winmm.WaveFormatEx
            {
                wFormatTag = 1,   // WAVE_FORMAT_PCM
                nChannels = 1,
                nSamplesPerSec = (uint)P.SampleRate,
                nAvgBytesPerSec = (uint)(P.SampleRate * 2),
                nBlockAlign = 2,
                wBitsPerSample = 16,
                cbSize = 0
            };
        }

        public static List<AudioDevice> Inputs()
        {
            var list = new List<AudioDevice>();
            int n = Winmm.waveInGetNumDevs();
            for (int i = 0; i < n; i++)
            {
                var caps = new Winmm.WaveInCaps();
                if (Winmm.waveInGetDevCaps(i, ref caps, Marshal.SizeOf(typeof(Winmm.WaveInCaps))) == 0)
                {
                    var name = (caps.szPname ?? "").Trim();
                    if (name.Length == 0) name = "Micro " + i;
                    list.Add(new AudioDevice { Id = i, Name = name });
                }
            }
            return list;
        }

        public static List<AudioDevice> Outputs()
        {
            var list = new List<AudioDevice>();
            int n = Winmm.waveOutGetNumDevs();
            for (int i = 0; i < n; i++)
            {
                var caps = new Winmm.WaveOutCaps();
                if (Winmm.waveOutGetDevCaps(i, ref caps, Marshal.SizeOf(typeof(Winmm.WaveOutCaps))) == 0)
                {
                    var name = (caps.szPname ?? "").Trim();
                    if (name.Length == 0) name = "Loa " + i;
                    list.Add(new AudioDevice { Id = i, Name = name });
                }
            }
            return list;
        }

        /// <summary>RMS thô của khung PCM16 (0..32767) — dùng cho ngưỡng VAD.</summary>
        public static int Rms(short[] pcm)
        {
            long sum = 0;
            for (int i = 0; i < pcm.Length; i++) sum += (long)pcm[i] * pcm[i];
            return (int)Math.Sqrt(sum / (double)pcm.Length);
        }

        /// <summary>Mức 0..100 để hiển thị cho người dùng.</summary>
        public static int Level(short[] pcm)
        {
            int l = Rms(pcm) / 60;
            return l > 100 ? 100 : l;
        }

        /// <summary>Phát 1 kHz 0,8 s để test loa (chặn trong lúc phát).</summary>
        public static void PlayTone(int deviceId, int ms)
        {
            var fmt = PcmFormat();
            Winmm.WaveCallback proc = delegate { };
            var cb = Marshal.GetFunctionPointerForDelegate(proc);

            IntPtr h;
            int rc = Winmm.waveOutOpen(out h, deviceId, ref fmt, cb, IntPtr.Zero, Winmm.CALLBACK_FUNCTION);
            if (rc != 0) throw new InvalidOperationException("Không mở được loa (mã " + rc + ")");

            int samples = P.SampleRate * ms / 1000;
            var bytes = new byte[samples * 2];
            double step = 2 * Math.PI * 1000 / P.SampleRate;
            for (int i = 0; i < samples; i++)
            {
                short v = (short)(Math.Sin(i * step) * 8000);
                bytes[i * 2] = (byte)(v & 0xFF);
                bytes[i * 2 + 1] = (byte)((v >> 8) & 0xFF);
            }

            var buf = Marshal.AllocHGlobal(bytes.Length);
            var hdrPtr = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(Winmm.WaveHdr)));
            try
            {
                Marshal.Copy(bytes, 0, buf, bytes.Length);
                var hdr = new Winmm.WaveHdr { lpData = buf, dwBufferLength = (uint)bytes.Length };
                Marshal.StructureToPtr(hdr, hdrPtr, false);

                Winmm.waveOutPrepareHeader(h, hdrPtr, Marshal.SizeOf(typeof(Winmm.WaveHdr)));
                Winmm.waveOutWrite(h, hdrPtr, Marshal.SizeOf(typeof(Winmm.WaveHdr)));
                Thread.Sleep(ms + 150);
                Winmm.waveOutReset(h);
                Winmm.waveOutUnprepareHeader(h, hdrPtr, Marshal.SizeOf(typeof(Winmm.WaveHdr)));
            }
            finally
            {
                Winmm.waveOutClose(h);
                Marshal.FreeHGlobal(hdrPtr);
                Marshal.FreeHGlobal(buf);
                GC.KeepAlive(proc);
            }
        }

        /// <summary>Thu micro, đẩy từng khung 160 mẫu cho consumer (chạy trên thread riêng).</summary>
        public sealed class Capture : IDisposable
        {
            const int Bufs = 3;

            readonly IntPtr[] _hdr = new IntPtr[Bufs];
            readonly IntPtr[] _buf = new IntPtr[Bufs];
            readonly short[][] _pcm = new short[Bufs][];
            readonly ConcurrentQueue<int> _done = new ConcurrentQueue<int>();
            readonly AutoResetEvent _wake = new AutoResetEvent(false);

            Winmm.WaveCallback _proc;
            IntPtr _h;
            Thread _thread;
            volatile bool _run;

            public event Action<short[]> Frame;

            public void Start(int deviceId)
            {
                var fmt = PcmFormat();
                _proc = OnCallback;
                int rc = Winmm.waveInOpen(out _h, deviceId, ref fmt, Marshal.GetFunctionPointerForDelegate(_proc), IntPtr.Zero, Winmm.CALLBACK_FUNCTION);
                if (rc != 0) throw new InvalidOperationException("Không mở được micro (mã " + rc + ")");

                int size = Marshal.SizeOf(typeof(Winmm.WaveHdr));
                for (int i = 0; i < Bufs; i++)
                {
                    _buf[i] = Marshal.AllocHGlobal(P.PcmBytes);
                    _pcm[i] = new short[P.SamplesPerFrame];
                    _hdr[i] = Marshal.AllocHGlobal(size);
                    var hdr = new Winmm.WaveHdr { lpData = _buf[i], dwBufferLength = (uint)P.PcmBytes, dwUser = (IntPtr)i };
                    Marshal.StructureToPtr(hdr, _hdr[i], false);
                    rc = Winmm.waveInPrepareHeader(_h, _hdr[i], size);
                    if (rc != 0) throw new InvalidOperationException("waveInPrepareHeader lỗi " + rc);
                    rc = Winmm.waveInAddBuffer(_h, _hdr[i], size);
                    if (rc != 0) throw new InvalidOperationException("waveInAddBuffer lỗi " + rc);
                }

                _run = true;
                rc = Winmm.waveInStart(_h);
                if (rc != 0) throw new InvalidOperationException("waveInStart lỗi " + rc);

                _thread = new Thread(Loop) { IsBackground = true, Name = "mic-frames" };
                _thread.Start();
            }

            void OnCallback(IntPtr h, int msg, IntPtr inst, IntPtr p1, IntPtr p2)
            {
                if (msg != Winmm.WIM_DATA) return;
                int idx = 0;
                try
                {
                    var hdr = (Winmm.WaveHdr)Marshal.PtrToStructure(p1, typeof(Winmm.WaveHdr));
                    idx = hdr.dwUser.ToInt32();
                }
                catch { return; }
                _done.Enqueue(idx);
                _wake.Set();
            }

            void Loop()
            {
                int size = Marshal.SizeOf(typeof(Winmm.WaveHdr));
                while (_run)
                {
                    _wake.WaitOne(200);
                    int idx;
                    while (_done.TryDequeue(out idx))
                    {
                        if (!_run) return;
                        var hdr = (Winmm.WaveHdr)Marshal.PtrToStructure(_hdr[idx], typeof(Winmm.WaveHdr));
                        if ((hdr.dwFlags & Winmm.WHDR_DONE) != 0 && hdr.dwBytesRecorded >= P.PcmBytes)
                        {
                            var pcm = _pcm[idx];
                            Marshal.Copy(_buf[idx], pcm, 0, P.SamplesPerFrame);
                            var h = Frame;
                            if (h != null) { try { h(pcm); } catch { } }
                        }
                        if (!_run) return;

                        hdr.dwBytesRecorded = 0;
                        hdr.dwFlags &= ~(uint)Winmm.WHDR_DONE;
                        Marshal.StructureToPtr(hdr, _hdr[idx], false);
                        Winmm.waveInAddBuffer(_h, _hdr[idx], size);
                    }
                }
            }

            public void Dispose()
            {
                _run = false;
                try { if (_h != IntPtr.Zero) { Winmm.waveInReset(_h); Winmm.waveInStop(_h); } } catch { }
                try { if (_thread != null) _thread.Join(500); } catch { }

                int size = Marshal.SizeOf(typeof(Winmm.WaveHdr));
                for (int i = 0; i < Bufs; i++)
                {
                    try { if (_h != IntPtr.Zero) Winmm.waveInUnprepareHeader(_h, _hdr[i], size); } catch { }
                    if (_hdr[i] != IntPtr.Zero) { Marshal.FreeHGlobal(_hdr[i]); _hdr[i] = IntPtr.Zero; }
                    if (_buf[i] != IntPtr.Zero) { Marshal.FreeHGlobal(_buf[i]); _buf[i] = IntPtr.Zero; }
                }
                try { if (_h != IntPtr.Zero) Winmm.waveInClose(_h); } catch { }
                _h = IntPtr.Zero;
                _wake.Dispose();
            }
        }

        /// <summary>Phát liên tục: mỗi khi 1 buffer xong thì lấy khung mới từ producer.</summary>
        public sealed class Playback : IDisposable
        {
            const int Bufs = 3;

            readonly Func<short[]> _producer;
            readonly IntPtr[] _hdr = new IntPtr[Bufs];
            readonly IntPtr[] _buf = new IntPtr[Bufs];
            readonly ConcurrentQueue<int> _done = new ConcurrentQueue<int>();
            readonly AutoResetEvent _wake = new AutoResetEvent(false);
            readonly short[] _silence = new short[P.SamplesPerFrame];

            Winmm.WaveCallback _proc;
            IntPtr _h;
            Thread _thread;
            volatile bool _run;

            public Playback(Func<short[]> producer) { _producer = producer; }

            public void Start(int deviceId)
            {
                var fmt = PcmFormat();
                _proc = OnCallback;
                int rc = Winmm.waveOutOpen(out _h, deviceId, ref fmt, Marshal.GetFunctionPointerForDelegate(_proc), IntPtr.Zero, Winmm.CALLBACK_FUNCTION);
                if (rc != 0) throw new InvalidOperationException("Không mở được loa (mã " + rc + ")");

                int size = Marshal.SizeOf(typeof(Winmm.WaveHdr));
                for (int i = 0; i < Bufs; i++)
                {
                    _buf[i] = Marshal.AllocHGlobal(P.PcmBytes);
                    _hdr[i] = Marshal.AllocHGlobal(size);
                    var hdr = new Winmm.WaveHdr { lpData = _buf[i], dwBufferLength = (uint)P.PcmBytes, dwUser = (IntPtr)i };
                    Marshal.StructureToPtr(hdr, _hdr[i], false);
                    rc = Winmm.waveOutPrepareHeader(_h, _hdr[i], size);
                    if (rc != 0) throw new InvalidOperationException("waveOutPrepareHeader lỗi " + rc);
                }

                _run = true;
                _thread = new Thread(Loop) { IsBackground = true, Name = "spk-frames" };
                _thread.Start();

                for (int i = 0; i < Bufs; i++) Write(i, _silence);   // mồi 3 buffer = 60 ms
            }

            void OnCallback(IntPtr h, int msg, IntPtr inst, IntPtr p1, IntPtr p2)
            {
                if (msg != Winmm.WOM_DONE) return;
                int idx = 0;
                try
                {
                    var hdr = (Winmm.WaveHdr)Marshal.PtrToStructure(p1, typeof(Winmm.WaveHdr));
                    idx = hdr.dwUser.ToInt32();
                }
                catch { return; }
                _done.Enqueue(idx);
                _wake.Set();
            }

            void Loop()
            {
                while (_run)
                {
                    _wake.WaitOne(200);
                    int idx;
                    while (_done.TryDequeue(out idx))
                    {
                        if (!_run) return;
                        short[] frame = null;
                        if (_producer != null) { try { frame = _producer(); } catch { } }
                        Write(idx, frame ?? _silence);
                    }
                }
            }

            void Write(int idx, short[] frame)
            {
                var hdr = (Winmm.WaveHdr)Marshal.PtrToStructure(_hdr[idx], typeof(Winmm.WaveHdr));
                hdr.dwBytesRecorded = 0;
                hdr.dwFlags &= ~(uint)Winmm.WHDR_DONE;
                Marshal.StructureToPtr(hdr, _hdr[idx], false);
                Marshal.Copy(frame, 0, _buf[idx], P.SamplesPerFrame);
                Winmm.waveOutWrite(_h, _hdr[idx], Marshal.SizeOf(typeof(Winmm.WaveHdr)));
            }

            public void Dispose()
            {
                _run = false;
                try { if (_h != IntPtr.Zero) Winmm.waveOutReset(_h); } catch { }
                try { if (_thread != null) _thread.Join(500); } catch { }

                int size = Marshal.SizeOf(typeof(Winmm.WaveHdr));
                for (int i = 0; i < Bufs; i++)
                {
                    try { if (_h != IntPtr.Zero) Winmm.waveOutUnprepareHeader(_h, _hdr[i], size); } catch { }
                    if (_hdr[i] != IntPtr.Zero) { Marshal.FreeHGlobal(_hdr[i]); _hdr[i] = IntPtr.Zero; }
                    if (_buf[i] != IntPtr.Zero) { Marshal.FreeHGlobal(_buf[i]); _buf[i] = IntPtr.Zero; }
                }
                try { if (_h != IntPtr.Zero) Winmm.waveOutClose(_h); } catch { }
                _h = IntPtr.Zero;
                _wake.Dispose();
            }
        }
    }
}
