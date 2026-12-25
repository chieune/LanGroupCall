using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using LanGroupCall.Shared;

namespace LanGroupCall.Client
{
    /// <summary>
    /// Âm thanh 1 máy: mic → VAD → (Opus|PCM) → UDP; UDP → jitter buffer → trộn → loa.
    /// Không dùng event qua UI: chỉ có <see cref="Level"/> để UI poll bằng timer.
    /// </summary>
    public sealed class AudioEngine : IDisposable
    {
        AudioIo.Capture _cap;
        AudioIo.Playback _play;
        UdpClient _udp;
        Thread _rx, _keep;
        volatile bool _run;
        volatile bool _opus;
        bool _dnr;
        int _sens = 50;

        uint _clientId;
        long _token;
        ushort _seq;

        readonly object _jlock = new object();
        readonly Dictionary<uint, JitterBuffer> _jitters = new Dictionary<uint, JitterBuffer>();
        readonly short[] _mix = new short[P.SamplesPerFrame];
        readonly byte[] _payload = new byte[P.MaxPayload];

        int _level;
        int _hangover;
        int _noise = 120;

        public int Level { get { return _level; } }
        public bool Running { get { return _run; } }
        public string Warning { get; private set; }
        public long Sent { get; private set; }
        public long Received { get; private set; }

        public bool Start(string host, int port, uint clientId, long token, int micId, int speakerId, int sens, bool dnr, out string err)
        {
            err = null;
            Warning = null;
            _clientId = clientId;
            _token = token;
            _sens = sens;
            _dnr = dnr;
            _opus = OpusCodec.Available;

            try
            {
                _udp = new UdpClient();
                _udp.Connect(host, port);
                _udp.Client.ReceiveTimeout = 500;
                _udp.Client.SendBufferSize = 1 << 16;
            }
            catch (Exception ex)
            {
                err = "Không mở được UDP tới " + host + ":" + port + " — " + ex.Message;
                return false;
            }

            _run = true;
            _rx = new Thread(RxLoop) { IsBackground = true, Name = "audio-rx" };
            _rx.Start();
            _keep = new Thread(KeepAliveLoop) { IsBackground = true, Name = "audio-keepalive" };
            _keep.Start();

            try
            {
                _play = new AudioIo.Playback(Produce);
                _play.Start(speakerId);
            }
            catch (Exception ex)
            {
                err = "Loa: " + ex.Message;
                Stop();
                return false;
            }

            try
            {
                _cap = new AudioIo.Capture();
                _cap.Frame += OnMicFrame;
                _cap.Start(micId);
            }
            catch (Exception ex)
            {
                _cap = null;
                Warning = "Micro không dùng được: " + ex.Message + "\r\nBạn vẫn nghe được nhưng không nói được — kiểm tra lại trong Cài đặt.";
            }
            return true;
        }

        public void SetSensitivity(int sens) { _sens = sens; }

        public void SetDnr(bool dnr) { _dnr = dnr; }

        public void Stop()
        {
            _run = false;
            try { if (_cap != null) { _cap.Dispose(); _cap = null; } } catch { }
            try { if (_play != null) { _play.Dispose(); _play = null; } } catch { }
            try { if (_udp != null) _udp.Close(); } catch { }
            try { if (_rx != null) _rx.Join(800); } catch { }
            try { if (_keep != null) _keep.Join(800); } catch { }
            lock (_jlock) _jitters.Clear();
            _level = 0;
        }

        // ---------------- Mic ----------------

        int Threshold() { return 100 + (100 - _sens) * 6; }

        void OnMicFrame(short[] pcm)
        {
            int raw = AudioIo.Rms(pcm);
            _level = AudioIo.Level(pcm);

            // Ước lượng nền nhiễu: bám xuống nhanh, bám lên rất chậm
            if (raw < _noise) _noise = (int)(_noise * 0.8 + raw * 0.2);
            else _noise = (int)(_noise * 0.995 + raw * 0.005);

            bool voice = raw >= Threshold();
            if (voice) _hangover = 4;                       // 80 ms giữ sau khi hết nói
            else if (_hangover > 0) _hangover--;

            if (!voice && _hangover == 0) return;           // im lặng: không gửi gói nào (VAD)

            if (_dnr)
            {
                // shortcut: noise gate theo nền nhiễu ước lượng (không phải lọc phổ), nâng cấp nếu cần chất lượng cao hơn
                int gate = Math.Max(_noise * 2, 80);
                if (raw < gate)
                {
                    for (int i = 0; i < pcm.Length; i++) pcm[i] = (short)(pcm[i] * 0.25f);
                }
            }

            byte codec; int len;
            if (!Encode(pcm, out codec, out len)) return;
            Send(codec, len);
        }

        bool Encode(short[] pcm, out byte codec, out int len)
        {
            codec = P.CodecPcm;
            len = 0;
            if (_opus)
            {
                int n = OpusCodec.Encode(pcm, P.SamplesPerFrame, _payload);
                if (n > 0) { codec = P.CodecOpus; len = n; return true; }
                _opus = false;    // opus.dll lỗi giữa chừng: lùi về PCM
            }
            Buffer.BlockCopy(pcm, 0, _payload, 0, P.PcmBytes);
            codec = P.CodecPcm;
            len = P.PcmBytes;
            return true;
        }

        void Send(byte codec, int len)
        {
            var pkt = AudioPacket.Build(codec, _seq++, _clientId, _token, _payload, len);
            try { _udp.Send(pkt, pkt.Length); Sent++; } catch { }
        }

        void KeepAliveLoop()
        {
            while (_run)
            {
                Thread.Sleep(1000);
                if (!_run) break;
                Send(0, 0);   // gói rỗng = giữ NAT/đăng ký endpoint, server không fan-out
            }
        }

        // ---------------- Nhận & trộn ----------------

        void RxLoop()
        {
            var ep = new IPEndPoint(IPAddress.Any, 0);
            while (_run)
            {
                byte[] data;
                try { data = _udp.Receive(ref ep); }
                catch (SocketException) { continue; }
                catch (ObjectDisposedException) { break; }
                catch (Exception) { continue; }

                byte codec; ushort seq; uint cid; long token;
                if (!AudioPacket.TryParse(data, data.Length, out codec, out seq, out cid, out token)) continue;
                if (token != _token || cid == _clientId) continue;
                if (data.Length <= P.AudioHeaderBytes) continue;

                var payload = new byte[data.Length - P.AudioHeaderBytes];
                Buffer.BlockCopy(data, P.AudioHeaderBytes, payload, 0, payload.Length);

                JitterBuffer j;
                lock (_jlock)
                {
                    if (!_jitters.TryGetValue(cid, out j)) { j = new JitterBuffer(); _jitters[cid] = j; }
                }
                j.Push(codec, seq, payload);
                Received++;
            }
        }

        short[] Produce()
        {
            Array.Clear(_mix, 0, _mix.Length);
            lock (_jlock)
            {
                foreach (var j in _jitters.Values) j.MixInto(_mix);
            }
            return _mix;
        }


        public void Dispose() { Stop(); }
    }
}
