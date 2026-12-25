using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using LanGroupCall.Shared;

namespace LanGroupCall.Server
{
    /// <summary>
    /// Hàng đợi gói tin có giới hạn cho 1 peer. Đầy thì bỏ gói CŨ NHẤT (drop-old) để không bao giờ chặn thread nhận.
    /// </summary>
    public sealed class DropQueue
    {
        readonly byte[][] _data;
        readonly IPEndPoint[] _dest;
        int _head, _count;

        public long Dropped;

        public DropQueue(int capacity)
        {
            if (capacity < 1) capacity = 1;
            _data = new byte[capacity][];
            _dest = new IPEndPoint[capacity];
        }

        public int Capacity { get { return _data.Length; } }

        public int Count { get { lock (this) return _count; } }

        public void Push(byte[] data, IPEndPoint dest)
        {
            lock (this)
            {
                if (_count == _data.Length)
                {
                    _head = (_head + 1) % _data.Length;
                    _count--;
                    Dropped++;
                }
                int i = (_head + _count) % _data.Length;
                _data[i] = data;
                _dest[i] = dest;
                _count++;
            }
        }

        public bool TryPop(out byte[] data, out IPEndPoint dest)
        {
            lock (this)
            {
                if (_count == 0) { data = null; dest = null; return false; }
                data = _data[_head];
                dest = _dest[_head];
                _data[_head] = null;
                _dest[_head] = null;
                _head = (_head + 1) % _data.Length;
                _count--;
                return true;
            }
        }
    }

    sealed class Peer
    {
        public long Token;
        public uint[] Peers = new uint[0];   // copy-on-write: thread tx đọc mảng mà không cần lock
        public IPEndPoint EndPoint;          // endpoint học được từ gói (keepalive) đầu tiên
        public readonly DropQueue Queue;
        public Peer(int queueSize) { Queue = new DropQueue(queueSize); }
    }

    /// <summary>
    /// Kênh audio UDP: relay thuần (không decode). Nhận gói → kiểm tra token → đẩy 1 bản sao gói vào
    /// hàng đợi có giới hạn của từng peer trong cùng cuộc gọi; thread tx gửi đi.
    /// </summary>
    public sealed class AudioRelay
    {
        readonly int _port;
        readonly LogFile _log;
        readonly int _queueSize;
        readonly ConcurrentDictionary<uint, Peer> _peers = new ConcurrentDictionary<uint, Peer>();
        volatile Peer[] _snapshot = new Peer[0];

        UdpClient _sock;
        Thread _rx, _tx;
        volatile bool _run;

        public long In, Out, Dropped, Invalid, SendErrors;
        public long NoEndpointSkips, MissingTargetSkips;

        public AudioRelay(int port, LogFile log, int queueSize = 32)
        {
            _port = port;
            _log = log;
            _queueSize = queueSize;
        }

        public int Port { get { return _port; } }

        public int PeerCount { get { return _peers.Count; } }

        public int ReadyCount
        {
            get
            {
                int n = 0;
                var arr = _snapshot;
                for (int i = 0; i < arr.Length; i++) if (arr[i].EndPoint != null) n++;
                return n;
            }
        }

        public void Start()
        {
            _sock = new UdpClient(_port);
            _sock.Client.ReceiveTimeout = 500;
            _sock.Client.ReceiveBufferSize = 1 << 20;   // hấp thụ burst
            _sock.Client.SendBufferSize = 1 << 16;
            _run = true;
            _rx = new Thread(RxLoop) { IsBackground = true, Name = "audio-rx" };
            _tx = new Thread(TxLoop) { IsBackground = true, Name = "audio-tx" };
            _rx.Start();
            _tx.Start();
            _log.Write("Audio relay mở UDP cổng " + _port + " (queue " + _queueSize + " gói/peer, drop-old)");
        }

        public void Stop()
        {
            if (!_run) return;
            _run = false;
            try { _sock.Close(); } catch { }
            try { if (_rx != null) _rx.Join(1500); } catch { }
            try { if (_tx != null) _tx.Join(1500); } catch { }
            _log.Write("Audio relay dừng: nhận " + In + ", chuyển " + Out + ", bỏ " + Dropped + ", sai " + Invalid + ", lỗi gửi " + SendErrors);
        }

        public void Register(uint clientId, long token)
        {
            _peers[clientId] = new Peer(_queueSize) { Token = token };
            Rebuild();
        }

        public void Unregister(uint clientId)
        {
            Peer p;
            _peers.TryRemove(clientId, out p);
            Rebuild();
        }

        /// <summary>Danh sách client id cùng cuộc gọi (gọi lại mỗi khi phiên thay đổi).</summary>
        public void SetPeers(uint clientId, uint[] peers)
        {
            Peer p;
            if (_peers.TryGetValue(clientId, out p)) p.Peers = peers ?? new uint[0];
        }

        void Rebuild()
        {
            var arr = new Peer[_peers.Count];
            int i = 0;
            foreach (var kv in _peers) { if (i < arr.Length) arr[i++] = kv.Value; }
            _snapshot = arr;
        }

        void RxLoop()
        {
            var buf = new byte[P.AudioHeaderBytes + P.MaxPayload + 64];
            var remote = (EndPoint)new IPEndPoint(IPAddress.Any, 0);
            while (_run)
            {
                int n;
                try { n = _sock.Client.ReceiveFrom(buf, ref remote); }
                catch (SocketException) { continue; }        // timeout 500 ms hoặc ICMP
                catch (ObjectDisposedException) { break; }
                catch (Exception) { continue; }

                byte codec; ushort seq; uint cid; long token;
                if (!AudioPacket.TryParse(buf, n, out codec, out seq, out cid, out token)) { Invalid++; continue; }

                Peer peer;
                if (!_peers.TryGetValue(cid, out peer) || peer.Token != token) { Invalid++; continue; }

                var ep = (IPEndPoint)remote;
                peer.EndPoint = new IPEndPoint(ep.Address, ep.Port);   // học endpoint, kể cả gói keepalive
                if (n == P.AudioHeaderBytes) continue;                  // keepalive: không fan-out

                In++;
                var copy = new byte[n];
                Buffer.BlockCopy(buf, 0, copy, 0, n);

                var peers = peer.Peers;
                for (int i = 0; i < peers.Length; i++)
                {
                    if (peers[i] == cid) continue;
                    Peer target;
                    if (!_peers.TryGetValue(peers[i], out target)) { MissingTargetSkips++; continue; }
                    var dest = target.EndPoint;
                    if (dest == null) { NoEndpointSkips++; continue; }      // peer chưa gửi keepalive
                    target.Queue.Push(copy, dest);   // 1 mảng dùng chung cho mọi peer
                }
            }
        }

        void TxLoop()
        {
            while (_run)
            {
                var peers = _snapshot;
                bool sent = false;
                for (int i = 0; i < peers.Length; i++)
                {
                    var p = peers[i];
                    int guard = 16;
                    byte[] data; IPEndPoint dest;
                    while (guard-- > 0 && p.Queue.TryPop(out data, out dest))
                    {
                        try { _sock.Client.SendTo(data, 0, data.Length, SocketFlags.None, dest); Out++; sent = true; }
                        catch (SocketException) { SendErrors++; }
                        catch (ObjectDisposedException) { return; }
                    }
                }
                if (!sent) Thread.Sleep(1);
            }
        }
    }
}
