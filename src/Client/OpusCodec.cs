using System;
using System.Runtime.InteropServices;

namespace LanGroupCall.Client
{
    /// <summary>
    /// Opus tuỳ chọn: nếu có opus.dll (bản x86) cạnh exe thì dùng, không thì app tự lùi về PCM16.
    /// 8 kHz mono, khung 20 ms.
    /// </summary>
    public static class OpusCodec
    {
        const int OpusApplicationVoip = 2048;
        const int OpusSetBitrate = 4002;
        const int OpusSetComplexity = 4010;

        static readonly IntPtr Enc;
        static readonly IntPtr Dec;

        public static readonly bool Available;

        [DllImport("opus", CallingConvention = CallingConvention.Cdecl)]
        static extern IntPtr opus_encoder_create(int fs, int channels, int application, out int error);

        [DllImport("opus", CallingConvention = CallingConvention.Cdecl)]
        static extern int opus_encode(IntPtr st, short[] pcm, int frameSize, byte[] data, int maxData);

        [DllImport("opus", CallingConvention = CallingConvention.Cdecl)]
        static extern IntPtr opus_decoder_create(int fs, int channels, out int error);

        [DllImport("opus", CallingConvention = CallingConvention.Cdecl)]
        static extern int opus_decode(IntPtr st, byte[] data, int len, short[] pcm, int frameSize, int fec);

        [DllImport("opus", CallingConvention = CallingConvention.Cdecl)]
        static extern int opus_encoder_ctl(IntPtr st, int request, int value);

        static OpusCodec()
        {
            try
            {
                int err;
                Enc = opus_encoder_create(8000, 1, OpusApplicationVoip, out err);
                Dec = opus_decoder_create(8000, 1, out err);
                if (Enc == IntPtr.Zero || Dec == IntPtr.Zero) return;
                opus_encoder_ctl(Enc, OpusSetBitrate, 16000);
                opus_encoder_ctl(Enc, OpusSetComplexity, 3);
                Available = true;
            }
            catch
            {
                Enc = IntPtr.Zero;
                Dec = IntPtr.Zero;
                Available = false;
            }
        }

        /// <summary>Trả về số byte đã mã hoá, hoặc -1 nếu lỗi.</summary>
        public static int Encode(short[] pcm, int samples, byte[] output)
        {
            if (Enc == IntPtr.Zero) return -1;
            try { return opus_encode(Enc, pcm, samples, output, output.Length); }
            catch { return -1; }
        }

        /// <summary>Giải mã vào <paramref name="pcm"/>; trả về số mẫu, -1 nếu lỗi.</summary>
        public static int Decode(byte[] data, int len, short[] pcm, int samples)
        {
            if (Dec == IntPtr.Zero) return -1;
            try { return opus_decode(Dec, data, len, pcm, samples, 0); }
            catch { return -1; }
        }
    }
}
