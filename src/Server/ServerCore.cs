using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using LanGroupCall.Shared;

namespace LanGroupCall.Server
{
    /// <summary>Một kết nối TCP: reader thread (trong Serve) + writer thread có hàng đợi giới hạn.</summary>
    public sealed class ClientConn
    {
        public string Name;
        public string Role;
        public uint Id;
        public long Token;
        public IPAddress Remote;
        public TcpClient Tcp;
        public StreamWriter Writer;
        public StreamReader Reader;
        public string LastMic;
        public string LastSpeaker;

        public readonly BlockingCollection<string> Outbox = new BlockingCollection<string>(new ConcurrentQueue<string>(), 512);
        public long DroppedMessages;

        public void Post(Msg m) { PostRaw(Json.Write(m)); }

        public void PostRaw(string json)
        {
            // Hàng đợi đầy = client quá chậm: bỏ message, không chặn server.
            if (!Outbox.IsAddingCompleted && !Outbox.TryAdd(json)) Interlocked.Increment(ref DroppedMessages);
        }
    }

    public sealed class CallSession
    {
        public string Id;
        public readonly List<string> Members = new List<string>();
        public readonly DateTime Started = DateTime.Now;

        public string Describe()
        {
            return string.Join(", ", Members.ToArray());
        }
    }

    /// <summary>
    /// Signaling/presence/call/chat trên TCP. Mọi thao tác nặng (audio, chat file, log) nằm ngoài thread UI.
    /// </summary>
    public sealed class ServerCore : IDisposable
    {
        public UserStore Users { get; private set; }
        public ChatStore Chat { get; private set; }
        public LogFile Log { get; private set; }
        public AudioRelay Audio { get; private set; }

        public event Action StateChanged;

        public bool Running { get { return _run; } }
        public int OnlineCount { get { return _online.Count; } }
        public DateTime NextResetAt { get; private set; }

        public int CallCount
        {
            get { lock (_callsLock) return _calls.Count; }
        }

        readonly int _signPort, _audioPort;
        readonly ConcurrentDictionary<string, ClientConn> _online = new ConcurrentDictionary<string, ClientConn>(StringComparer.OrdinalIgnoreCase);
        readonly List<CallSession> _calls = new List<CallSession>();
        readonly object _callsLock = new object();

        TcpListener _listener;
        Thread _accept, _reset, _stats;
        int _nextClientId;
        volatile bool _run;
        volatile bool _resetting;

        public ServerCore(UserStore users, ChatStore chat, LogFile log)
        {
            Users = users;
            Chat = chat;
            Log = log;
            _signPort = users.Cfg.signalingPort;
            _audioPort = users.Cfg.audioPort;
        }

        public void Start()
        {
            if (_run) return;
            Audio = new AudioRelay(_audioPort, Log);
            try
            {
                Audio.Start();
                _listener = new TcpListener(IPAddress.Any, _signPort);
                _listener.Start();
            }
            catch
            {
                try { Audio.Stop(); } catch { }
                throw;
            }

            _run = true;
            _accept = new Thread(AcceptLoop) { IsBackground = true, Name = "sig-accept" };
            _accept.Start();
            _reset = new Thread(ResetLoop) { IsBackground = true, Name = "reset-7am" };
            _reset.Start();
            _stats = new Thread(StatsLoop) { IsBackground = true, Name = "audio-stats" };
            _stats.Start();

            Log.Write("Server khởi động: signaling TCP " + _signPort + ", audio UDP " + _audioPort + ", " + Users.Cfg.users.Count + " tài khoản");
            Notify();
        }

        public void Stop()
        {
            if (!_run) return;
            _run = false;
            try { _listener.Stop(); } catch { }

            foreach (var c in Snapshot())
            {
                try { c.Outbox.CompleteAdding(); } catch { }
                try { c.Tcp.Close(); } catch { }
            }
            _online.Clear();
            lock (_callsLock) _calls.Clear();
            try { if (Audio != null) Audio.Stop(); } catch { }
            Log.Write("Server dừng");
            Notify();
        }

        ClientConn[] Snapshot()
        {
            var arr = new ClientConn[_online.Count];
            int i = 0;
            foreach (var kv in _online) { if (i < arr.Length) arr[i++] = kv.Value; }
            return arr;
        }

        void Notify()
        {
            var h = StateChanged;
            if (h == null) return;
            try { h(); } catch { }
        }

        // ---------------- TCP ----------------

        void AcceptLoop()
        {
            while (_run)
            {
                TcpClient tcp;
                try { tcp = _listener.AcceptTcpClient(); }
                catch { if (!_run) break; continue; }

                var t = new Thread(() => Serve(tcp)) { IsBackground = true, Name = "sig-conn" };
                t.Start();
            }
        }

        void Serve(TcpClient tcp)
        {
            var conn = new ClientConn { Tcp = tcp, Remote = ((IPEndPoint)tcp.Client.RemoteEndPoint).Address };
            try
            {
                tcp.NoDelay = true;
                var ns = tcp.GetStream();
                conn.Reader = new StreamReader(ns, new UTF8Encoding(false));
                conn.Writer = new StreamWriter(ns, new UTF8Encoding(false)) { AutoFlush = true };
                new Thread(() => WriterLoop(conn)) { IsBackground = true, Name = "sig-writer" }.Start();

                string line;
                while (_run && (line = conn.Reader.ReadLine()) != null)
                {
                    if (line.Length == 0 || line.Length > 65536) continue;
                    var m = Json.Read<Msg>(line);
                    if (m == null || m.t == null) continue;
                    if (conn.Name == null && m.t != P.Login)
                    {
                        conn.Post(new Msg { t = P.Error, msg = "Chưa đăng nhập" });
                        continue;
                    }
                    try { Dispatch(conn, m); }
                    catch (Exception ex) { Log.Write("Lỗi xử lý '" + m.t + "' của " + (conn.Name ?? "?") + ": " + ex.Message); }
                }
            }
            catch (Exception ex)
            {
                Log.Write("Lỗi kết nối " + (conn.Name ?? conn.Remote.ToString()) + ": " + ex.Message);
            }
            finally
            {
                Disconnect(conn, null);
            }
        }

        void WriterLoop(ClientConn c)
        {
            try
            {
                foreach (var s in c.Outbox.GetConsumingEnumerable())
                {
                    c.Writer.WriteLine(s);
                    c.Writer.Flush();
                }
            }
            catch { }
        }

        void Disconnect(ClientConn c, string reason)
        {
            bool wasOnline = false;
            ClientConn cur;
            if (c.Name != null && _online.TryGetValue(c.Name, out cur) && ReferenceEquals(cur, c))
            {
                _online.TryRemove(c.Name, out cur);
                wasOnline = true;
            }

            try { c.Outbox.CompleteAdding(); } catch { }
            try { c.Tcp.Close(); } catch { }
            if (c.Id != 0 && Audio != null) Audio.Unregister(c.Id);

            if (c.Name != null) LeaveCalls(c.Name, c.Role, reason ?? "mất kết nối");

            if (c.Name != null)
                Log.Write((wasOnline ? "Đăng xuất: " : "Ngắt kết nối: ") + c.Name + " (" + c.Remote + ")" +
                          (reason != null ? " - " + reason : "") + (c.DroppedMessages > 0 ? ", bỏ " + c.DroppedMessages + " message" : ""));
            else
                Log.Write("Ngắt kết nối chưa đăng nhập từ " + c.Remote);

            if (wasOnline && !_resetting) BroadcastPresence();
            Notify();
        }

        void Dispatch(ClientConn c, Msg m)
        {
            switch (m.t)
            {
                case P.Login: HandleLogin(c, m); break;
                case P.ChatSend: HandleChat(c, m); break;
                case P.HistoryReq: HandleHistory(c, m); break;
                case P.Call: HandleCall(c, m); break;
                case P.Hangup: HandleHangup(c); break;
                case P.Ping: c.Post(new Msg { t = P.Pong }); break;
                case P.Settings: HandleSettings(c, m); break;
                default: c.Post(new Msg { t = P.Error, msg = "Lệnh không hỗ trợ: " + m.t }); break;
            }
        }

        // ---------------- Đăng nhập & presence ----------------

        void HandleLogin(ClientConn c, Msg m)
        {
            if (c.Name != null) { c.Post(new Msg { t = P.LoginErr, msg = "Phiên này đã đăng nhập" }); return; }

            var rec = Users.Find(m.name);
            if (rec == null || rec.password != (m.pass ?? ""))
            {
                c.Post(new Msg { t = P.LoginErr, msg = "Sai tài khoản hoặc mật khẩu" });
                Log.Write("Đăng nhập thất bại: '" + (m.name ?? "?") + "' từ " + c.Remote);
                return;
            }
            ClientConn exist;
            if (_online.TryGetValue(rec.name, out exist))
            {
                c.Post(new Msg { t = P.LoginErr, msg = "Tài khoản đang đăng nhập ở máy khác" });
                Log.Write("Đăng nhập trùng bị từ chối: " + rec.name + " từ " + c.Remote);
                return;
            }

            c.Name = rec.name;
            c.Role = rec.role;
            c.Id = (uint)Interlocked.Increment(ref _nextClientId);
            c.Token = NewToken();
            _online[c.Name] = c;
            if (Audio != null) Audio.Register(c.Id, c.Token);

            c.Post(new Msg
            {
                t = P.LoginOk,
                name = c.Name,
                role = c.Role,
                clientId = (int)c.Id,
                token = c.Token,
                port = _audioPort,
                users = PresenceList()
            });
            Log.Write("Đăng nhập: " + c.Name + " (" + c.Role + ") từ " + c.Remote);
            BroadcastPresence();
            Notify();
        }

        static long NewToken()
        {
            var buf = new byte[8];
            using (var rng = new RNGCryptoServiceProvider()) rng.GetBytes(buf);
            return BitConverter.ToInt64(buf, 0) & long.MaxValue;
        }

        public UserInfo[] PresenceList()
        {
            var list = new List<UserInfo>();
            foreach (var u in Users.Cfg.users)
            {
                list.Add(new UserInfo { name = u.name, role = u.role, online = _online.ContainsKey(u.name) });
            }
            return list.ToArray();
        }

        void BroadcastPresence()
        {
            string json = Json.Write(new Msg { t = P.Users, users = PresenceList() });
            foreach (var c in Snapshot()) c.PostRaw(json);
        }

        ClientConn Target(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            ClientConn c;
            return _online.TryGetValue(name, out c) ? c : null;
        }

        // ---------------- Chat ----------------

        string NormTarget(string to)
        {
            return string.IsNullOrEmpty(to) ? P.Group : to.Trim();
        }

        void HandleChat(ClientConn c, Msg m)
        {
            var to = NormTarget(m.to);
            var text = (m.text ?? "").Trim();
            if (text.Length == 0) return;
            if (text.Length > 2000) text = text.Substring(0, 2000);

            var item = new ChatItem { from = c.Name, to = to, text = text, ts = Proto.Now };
            Chat.Add(item);

            var outMsg = new Msg { t = P.ChatMsg, from = item.from, to = item.to, text = item.text, ts = item.ts };
            if (to == P.Group)
            {
                string json = Json.Write(outMsg);
                foreach (var conn in Snapshot()) conn.PostRaw(json);
            }
            else
            {
                var t = Target(to);
                if (t != null) t.Post(outMsg);
                c.Post(outMsg);   // echo cho người gửi
            }
        }

        void HandleHistory(ClientConn c, Msg m)
        {
            var to = NormTarget(m.to);
            var items = Chat.Conversation(c.Name, to).ToArray();
            c.Post(new Msg { t = P.History, to = to, items = items });
        }

        // ---------------- Cuộc gọi ----------------

        void HandleCall(ClientConn c, Msg m)
        {
            if (c.Role != UserStore.RoleOperator)
            {
                c.Post(new Msg { t = P.Error, msg = "Chỉ Operator được gọi" });
                return;
            }
            var target = Target(m.to);
            if (target == null)
            {
                c.Post(new Msg { t = P.Error, msg = "Người dùng " + m.to + " không online" });
                return;
            }
            if (ReferenceEquals(target, c)) return;

            CallSession call;
            bool isNew = false;
            lock (_callsLock)
            {
                call = _calls.Find(x => x.Members.Contains(c.Name));
                if (call == null)
                {
                    isNew = true;
                    call = new CallSession { Id = Guid.NewGuid().ToString("N").Substring(0, 8) };
                    call.Members.Add(c.Name);
                    call.Members.Add(target.Name);
                    _calls.Add(call);
                }
                else
                {
                    if (call.Members.Contains(target.Name))
                    {
                        c.Post(new Msg { t = P.Error, msg = target.Name + " đã trong cuộc họp" });
                        return;
                    }
                    call.Members.Add(target.Name);
                }
            }

            var msg = new Msg
            {
                t = isNew ? P.CallStart : P.CallAdd,
                callId = call.Id,
                from = c.Name,
                name = target.Name,
                members = call.Members.ToArray(),
                port = _audioPort
            };
            foreach (var n in call.Members.ToArray())
            {
                var cc = Target(n);
                if (cc != null) cc.Post(msg);
            }
            UpdatePeers(call);

            if (isNew) Log.Write("Gọi: " + c.Name + " → " + target.Name + " (phiên " + call.Id + ", " + call.Describe() + ")");
            else Log.Write("Thêm vào cuộc họp: " + c.Name + " thêm " + target.Name + " (phiên " + call.Id + ", " + call.Describe() + ")");
            Notify();
        }

        void HandleHangup(ClientConn c)
        {
            CallSession call;
            lock (_callsLock) call = _calls.Find(x => x.Members.Contains(c.Name));
            if (call == null) return;
            EndCall(call, "Operator " + c.Name + " kết thúc cuộc gọi");
        }

        void EndCall(CallSession call, string reason)
        {
            bool removed;
            lock (_callsLock) removed = _calls.Remove(call);
            if (!removed) return;

            var end = new Msg { t = P.CallEnd, callId = call.Id, reason = reason };
            foreach (var n in call.Members.ToArray())
            {
                var cc = Target(n);
                if (cc == null) continue;
                cc.Post(end);
                if (Audio != null) Audio.SetPeers(cc.Id, new uint[0]);
            }
            Log.Write("Kết thúc phiên " + call.Id + ": " + reason);
            Notify();
        }

        void LeaveCalls(string name, string role, string reason)
        {
            List<CallSession> affected;
            lock (_callsLock) affected = _calls.FindAll(x => x.Members.Contains(name));

            foreach (var call in affected)
            {
                if (role == UserStore.RoleOperator || call.Members.Count <= 2)
                {
                    EndCall(call, name + " đã rời cuộc gọi (" + reason + ")");
                }
                else
                {
                    lock (_callsLock) call.Members.Remove(name);
                    var msg = new Msg
                    {
                        t = P.CallAdd,
                        callId = call.Id,
                        name = name,
                        reason = "left",
                        members = call.Members.ToArray()
                    };
                    foreach (var n in call.Members.ToArray())
                    {
                        var cc = Target(n);
                        if (cc != null) cc.Post(msg);
                    }
                    UpdatePeers(call);
                    Log.Write("Rời cuộc họp: " + name + " (phiên " + call.Id + ", còn " + call.Describe() + ")");
                }
            }
        }

        void UpdatePeers(CallSession call)
        {
            if (Audio == null) return;
            var ids = new List<uint>();
            foreach (var n in call.Members.ToArray())
            {
                var cc = Target(n);
                if (cc != null) ids.Add(cc.Id);
            }
            var arr = ids.ToArray();
            foreach (var n in call.Members.ToArray())
            {
                var cc = Target(n);
                if (cc != null) Audio.SetPeers(cc.Id, arr);
            }
        }

        public void EndAllCalls(string reason)
        {
            List<CallSession> calls;
            lock (_callsLock) calls = new List<CallSession>(_calls);
            foreach (var call in calls) EndCall(call, reason);
        }

        // ---------------- Thiết bị (log thao tác) ----------------

        void HandleSettings(ClientConn c, Msg m)
        {
            var mic = m.mic ?? "";
            var spk = m.speaker ?? "";
            var changes = new List<string>();
            if (!string.Equals(c.LastMic, mic, StringComparison.Ordinal))
            {
                changes.Add("mic từ '" + (c.LastMic ?? "(chưa chọn)") + "' sang '" + (mic.Length == 0 ? "(chưa chọn)" : mic) + "'");
                c.LastMic = mic;
            }
            if (!string.Equals(c.LastSpeaker, spk, StringComparison.Ordinal))
            {
                changes.Add("loa từ '" + (c.LastSpeaker ?? "(chưa chọn)") + "' sang '" + (spk.Length == 0 ? "(chưa chọn)" : spk) + "'");
                c.LastSpeaker = spk;
            }
            if (changes.Count == 0) return;
            Log.Write(c.Name + " đổi thiết bị: " + string.Join("; ", changes.ToArray()));
        }

        // ---------------- Reset 07:00 ----------------

        void ResetLoop()
        {
            while (_run)
            {
                var next = Proto.NextSevenAm(DateTime.Now);
                NextResetAt = next;
                Notify();
                while (_run && DateTime.Now < next) Thread.Sleep(1000);
                if (!_run) break;
                ResetSessions("Reset phiên đăng nhập tự động lúc 07:00");
            }
        }

        /// <summary>Ngắt toàn bộ phiên (gọi tự động lúc 07:00, hoặc từ test).</summary>
        public void ResetSessions(string reason)
        {
            _resetting = true;
            var conns = Snapshot();
            EndAllCalls(reason);

            foreach (var c in conns)
            {
                c.Post(new Msg { t = P.SessionReset, msg = reason });
                // shortcut: chờ writer kịp đẩy message rồi mới đóng socket (LAN nên 20 ms là đủ)
                Thread.Sleep(20);
                try { c.Tcp.Client.Shutdown(SocketShutdown.Both); } catch { }
                Disconnect(c, "reset phiên 07:00");
            }
            _online.Clear();

            Chat.Purge();
            Chat.Save();

            Log.Write("RESET PHIÊN 07:00: ngắt " + conns.Length + " phiên");
            _resetting = false;
            Notify();
        }

        // ---------------- Thống kê ----------------

        void StatsLoop()
        {
            while (_run)
            {
                Thread.Sleep(60000);
                if (!_run || Audio == null) break;
                if (Audio.In == 0 && Audio.Out == 0) continue;
                Log.Write("Audio 60s: nhận " + Audio.In + " gói, chuyển " + Audio.Out + ", bỏ " + Audio.Dropped +
                          ", sai " + Audio.Invalid + " | " + OnlineCount + " client, " + CallCount + " phiên");
            }
        }

        public string StatsText()
        {
            var a = Audio;
            if (a == null) return "audio: chưa chạy";
            return "nhận " + a.In + " / chuyển " + a.Out + " / bỏ " + a.Dropped + " gói";
        }

        public void Dispose()
        {
            Stop();
        }
    }
}
