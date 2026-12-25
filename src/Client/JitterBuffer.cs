using System;
using LanGroupCall.Shared;

namespace LanGroupCall.Client
{
    /// <summary>
    /// Jitter buffer 8 khe (160 ms ở 20 ms/gói) cho MỘT người nói, prefill 3 gói.
    /// Tự khoá trong Push/MixInto vì thread nhận UDP và thread phát gọi đồng thời.
    /// </summary>
    public sealed class JitterBuffer
    {
        public const int Slots = 8;
        public const int Prefill = 3;

        readonly object _sync = new object();
        readonly byte[][] _data = new byte[Slots][];
        readonly byte[] _codec = new byte[Slots];
        readonly bool[] _has = new bool[Slots];
        readonly short[] _pcm = new short[P.SamplesPerFrame];

        ushort _play;
        bool _started;
        int _fill;

        public void Push(byte codec, ushort seq, byte[] payload)
        {
            lock (_sync)
            {
                if (_fill == 0 && !_started) _play = seq;      // gói đầu: neo playhead

                int d = (short)(seq - _play);
                if (d < 0) return;                              // gói đến muộn: bỏ
                if (d >= Slots)
                {
                    if (_fill == 0)
                    {
                        _play = seq;                            // im lặng lâu: nhảy ngay, không chờ prefill
                        _started = true;
                        d = 0;
                    }
                    else
                    {
                        Clear();
                        _play = (ushort)(seq - Slots + 1);      // quá tải: bỏ gói cũ
                        d = Slots - 1;
                    }
                }

                int i = seq % Slots;
                _data[i] = payload;
                _codec[i] = codec;
                if (!_has[i]) _fill++;
                _has[i] = true;
                if (!_started && _fill >= Prefill) _started = true;
            }
        }

        void Clear()
        {
            for (int i = 0; i < Slots; i++) { _has[i] = false; _data[i] = null; }
            _fill = 0;
        }

        public void MixInto(short[] acc)
        {
            lock (_sync)
            {
                if (!_started || _fill == 0) return;
                int i = _play % Slots;
                if (_has[i])
                {
                    Decode(_codec[i], _data[i], acc);
                    _has[i] = false;
                    _data[i] = null;
                    if (_fill > 0) _fill--;
                }
                _play++;
            }
        }

        void Decode(byte codec, byte[] payload, short[] acc)
        {
            if (payload == null) return;
            if (codec == P.CodecOpus)
            {
                int n = OpusCodec.Decode(payload, payload.Length, _pcm, P.SamplesPerFrame);
                if (n <= 0) return;
                for (int i = 0; i < n && i < acc.Length; i++) Add(acc, i, _pcm[i]);
                return;
            }
            int count = Math.Min(payload.Length / 2, acc.Length);
            for (int i = 0; i < count; i++)
            {
                short s = (short)(payload[i * 2] | (payload[i * 2 + 1] << 8));
                Add(acc, i, s);
            }
        }

        static void Add(short[] acc, int i, short s)
        {
            int v = acc[i] + s;
            acc[i] = (short)(v > 32767 ? 32767 : (v < -32768 ? -32768 : v));
        }
    }
}
