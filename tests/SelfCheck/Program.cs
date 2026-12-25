using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using LanGroupCall.Client;
using LanGroupCall.Server;
using LanGroupCall.Shared;

namespace LanGroupCall.SelfCheck
{
    /// <summary>
    /// Test tự động chạy trong 1 tiến trình: dựng ServerCore thật trên loopback, đăng nhập bằng NetClient thật,
    /// kiểm tra protocol/call/chat/relay UDP/reset 07:00. In PASS/FAIL, exit code != 0 nếu có FAIL.
    /// </summary>
    static class Program
    {
        static int _fail;
        static int _pass;

        const int SignalPort = 47800;
        const int AudioPort = 47801;

        static void Check(bool ok, string name)
        {
            if (ok) { _pass++; Console.WriteLine("PASS  " + name); }
            else { _fail++; Console.WriteLine("FAIL  " + name); }
        }

        static void Main()
        {
            var dir = Path.Combine(Path.GetTempPath(), "lgc-selfcheck-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(dir);
            Console.WriteLine("Thu muc test: " + dir);
            Console.WriteLine();

            TestAudioPacket();
            TestDropQueue();
            TestDropQueueStress();
            TestJitter();
            TestLogRotation(dir);
            TestNextSeven();
            TestChatStore(dir);
            TestUserStore(dir);

            try { TestServerIntegration(dir); }
            catch (Exception ex) { _fail++; Console.WriteLine("FAIL  ngoại lệ khi test tích hợp: " + ex); }

            Console.WriteLine();
            Console.WriteLine("Kết quả: " + _pass + " PASS, " + _fail + " FAIL");
            Environment.ExitCode = _fail == 0 ? 0 : 1;
        }

        // ---------------- Unit ----------------

        static void TestAudioPacket()
        {
            var payload = new byte[P.PcmBytes];
            for (int i = 0; i < payload.Length; i++) payload[i] = (byte)(i * 7);

            var pkt = AudioPacket.Build(P.CodecPcm, 1234, 4242, 9007199254740993L, payload, payload.Length);
            Check(pkt.Length == P.AudioHeaderBytes + P.PcmBytes, "AudioPacket: độ dài gói = 16 + payload");

            byte codec; ushort seq; uint cid; long token;
            bool ok = AudioPacket.TryParse(pkt, pkt.Length, out codec, out seq, out cid, out token);
            Check(ok && codec == P.CodecPcm && seq == 1234 && cid == 4242 && token == 9007199254740993L,
                "AudioPacket: header round-trip (codec/seq/clientId/token)");

            bool samePayload = true;
            for (int i = 0; i < payload.Length; i++) if (pkt[P.AudioHeaderBytes + i] != payload[i]) { samePayload = false; break; }
            Check(samePayload, "AudioPacket: payload giữ nguyên byte");

            Check(!AudioPacket.TryParse(pkt, 8, out codec, out seq, out cid, out token), "AudioPacket: gói ngắn hơn 16 byte bị từ chối");

            var bad = new byte[P.AudioHeaderBytes];
            bad[0] = 99;
            Check(!AudioPacket.TryParse(bad, bad.Length, out codec, out seq, out cid, out token), "AudioPacket: sai version bị từ chối");
        }

        static void TestDropQueue()
        {
            var q = new DropQueue(4);
            var ep = new IPEndPoint(IPAddress.Loopback, 1000);

            for (int i = 0; i < 4; i++) q.Push(new byte[] { (byte)i }, ep);
            Check(q.Count == 4, "DropQueue: chứa đủ 4 gói");

            q.Push(new byte[] { 4 }, ep);
            Check(q.Count == 4 && q.Dropped == 1, "DropQueue: đầy thì bỏ gói cũ nhất (không chặn)");

            byte[] data; IPEndPoint dest;
            q.TryPop(out data, out dest);
            Check(data[0] == 1, "DropQueue: gói cũ nhất (0) đã bị bỏ, gói kế tiếp là 1");

            int n = 1;
            while (q.TryPop(out data, out dest)) n++;
            Check(n == 4, "DropQueue: sau khi bỏ 1 gói cũ, còn đúng 4 gói mới (1,2,3,4)");
        }

        static byte[] Pcm(params short[] samples)
        {
            var b = new byte[samples.Length * 2];
            for (int i = 0; i < samples.Length; i++)
            {
                b[i * 2] = (byte)samples[i];
                b[i * 2 + 1] = (byte)(samples[i] >> 8);
            }
            return b;
        }

        static short FirstOf(JitterBuffer j)
        {
            var acc = new short[P.SamplesPerFrame];
            j.MixInto(acc);
            return acc[0];
        }

        static void TestJitter()
        {
            var j = new JitterBuffer();
            j.Push(P.CodecPcm, 0, Pcm(100));
            j.Push(P.CodecPcm, 1, Pcm(200));
            Check(FirstOf(j) == 0, "Jitter: chưa đủ prefill 3 gói thì chưa phát");

            j.Push(P.CodecPcm, 2, Pcm(300));
            Check(FirstOf(j) == 100 && FirstOf(j) == 200 && FirstOf(j) == 300,
                "Jitter: prefill xong phát đúng thứ tự");

            j = new JitterBuffer();
            j.Push(P.CodecPcm, 0, Pcm(100));
            j.Push(P.CodecPcm, 2, Pcm(300));
            j.Push(P.CodecPcm, 1, Pcm(200));
            Check(FirstOf(j) == 100 && FirstOf(j) == 200 && FirstOf(j) == 300,
                "Jitter: gói đến đảo thứ tự vẫn phát đúng");

            j.Push(P.CodecPcm, 2, Pcm(999));
            Check(FirstOf(j) == 0, "Jitter: gói đến muộn (seq đã phát) bị bỏ");

            j = new JitterBuffer();
            j.Push(P.CodecPcm, 5, Pcm(100));
            j.Push(P.CodecPcm, 5, Pcm(100));
            j.Push(P.CodecPcm, 6, Pcm(200));
            Check(FirstOf(j) == 0, "Jitter: gói trùng không được tính là đủ prefill");
            j.Push(P.CodecPcm, 7, Pcm(300));
            Check(FirstOf(j) == 100, "Jitter: sau gói thứ 3 (không trùng) mới bắt đầu phát");

            j = new JitterBuffer();
            j.Push(P.CodecPcm, 10, Pcm(10));
            j.Push(P.CodecPcm, 11, Pcm(11));
            j.Push(P.CodecPcm, 12, Pcm(12));
            FirstOf(j); FirstOf(j); FirstOf(j);
            for (int i = 0; i < 20; i++) FirstOf(j);
            j.Push(P.CodecPcm, 13, Pcm(13));
            Check(FirstOf(j) == 13, "Jitter: im lặng không đẩy playhead (gói kế vẫn nhận)");

            j = new JitterBuffer();
            j.Push(P.CodecPcm, 3, Pcm(3));
            j.Push(P.CodecPcm, 4, Pcm(4));
            j.Push(P.CodecPcm, 5, Pcm(5));
            FirstOf(j); FirstOf(j); FirstOf(j);
            j.Push(P.CodecPcm, 100, Pcm(777));
            Check(FirstOf(j) == 777, "Jitter: khoảng lặng > 160 ms thì nhảy tới gói mới");

            j = new JitterBuffer();
            for (ushort s = 0; s < 8; s++) j.Push(P.CodecPcm, s, Pcm((short)(10 + s * 10)));
            j.Push(P.CodecPcm, 8, Pcm(888));
            int played = 0; short last = 0;
            for (int i = 0; i < 8; i++) { last = FirstOf(j); if (last != 0) played++; }
            Check(played == 1 && last == 888,
                "Jitter: quá 8 gói thì bỏ gói cũ, phát gói mới nhất sau 7 khung im lặng");

            j = new JitterBuffer();
            j.Push(P.CodecPcm, 65534, Pcm(11));
            j.Push(P.CodecPcm, 65535, Pcm(22));
            j.Push(P.CodecPcm, 0, Pcm(33));
            Check(FirstOf(j) == 11 && FirstOf(j) == 22 && FirstOf(j) == 33,
                "Jitter: seq quay vòng 65535 → 0 vẫn đúng");

            j = new JitterBuffer();
            j.Push(P.CodecPcm, 0, Pcm(30000));
            j.Push(P.CodecPcm, 1, Pcm(0));
            j.Push(P.CodecPcm, 2, Pcm(0));
            var acc = new short[P.SamplesPerFrame];
            acc[0] = 30000;
            j.MixInto(acc);
            Check(acc[0] == 32767, "Jitter: trộn bão hoà dương ở 32767");

            j = new JitterBuffer();
            j.Push(P.CodecPcm, 0, Pcm(-30000));
            j.Push(P.CodecPcm, 1, Pcm(0));
            j.Push(P.CodecPcm, 2, Pcm(0));
            acc = new short[P.SamplesPerFrame];
            acc[0] = -30000;
            j.MixInto(acc);
            Check(acc[0] == -32768, "Jitter: trộn bão hoà âm ở -32768");

            j = new JitterBuffer();
            j.Push(P.CodecPcm, 0, Pcm(0x1234));
            j.Push(P.CodecPcm, 1, Pcm(0));
            j.Push(P.CodecPcm, 2, Pcm(0));
            Check(FirstOf(j) == 0x1234, "Jitter: PCM đọc little-endian");

            var jc = new JitterBuffer();
            Exception err = null;
            var producer = new Thread(() =>
            {
                try { for (int i = 0; i < 20000; i++) jc.Push(P.CodecPcm, (ushort)i, Pcm((short)(i % 32000))); }
                catch (Exception ex) { err = ex; }
            });
            producer.Start();
            int mixed = 0;
            var acc2 = new short[P.SamplesPerFrame];
            while (producer.IsAlive)
            {
                Array.Clear(acc2, 0, acc2.Length);
                jc.MixInto(acc2);
                if (acc2[0] != 0) mixed++;
            }
            producer.Join(5000);
            for (int i = 0; i < 8 && mixed == 0; i++)
            {
                Array.Clear(acc2, 0, acc2.Length);
                jc.MixInto(acc2);
                if (acc2[0] != 0) mixed++;
            }
            Check(err == null && !producer.IsAlive && mixed > 0,
                "Jitter: Push/Mix đồng thời không lỗi, không deadlock");
        }

        static void TestDropQueueStress()
        {
            const int total = 100000;
            var q = new DropQueue(8);
            var ep = new IPEndPoint(IPAddress.Loopback, 1000);
            Exception err = null;
            var producer = new Thread(() =>
            {
                try { for (int i = 0; i < total; i++) q.Push(new byte[] { 1 }, ep); }
                catch (Exception ex) { err = ex; }
            });
            producer.Start();
            long got = 0;
            byte[] data; IPEndPoint dest;
            while (producer.IsAlive)
            {
                while (q.TryPop(out data, out dest)) got++;
            }
            producer.Join(5000);
            while (q.TryPop(out data, out dest)) got++;
            Check(err == null && !producer.IsAlive, "DropQueue: 100k gói đồng thời không lỗi");
            Check(got > 0 && got + q.Dropped == total,
                "DropQueue: mọi gói hoặc được lấy hoặc bị drop-old (không mất gói)");
        }

        static void TestLogRotation(string dir)
        {
            var path = Path.Combine(dir, "log-rotate.txt");
            var log = new LogFile(path);
            log.MaxBytes = 200;
            int events = 0;
            log.Line += line => events++;
            for (int i = 0; i < 12; i++) log.Write("dong thu nghiem " + i);
            Check(File.Exists(path), "LogFile: log.txt được tạo");
            Check(File.Exists(path + ".old"), "LogFile: vượt MaxBytes thì xoay vòng sang log.txt.old");
            Check(new FileInfo(path).Length <= log.MaxBytes + 100, "LogFile: file hiện tại bị giới hạn sau xoay vòng");
            Check(events == 12, "LogFile: sự kiện Line vẫn phát cho UI realtime");
        }

        static void TestNextSeven()
        {
            var at6 = new DateTime(2026, 12, 24, 6, 30, 0);
            Check(Proto.NextSevenAm(at6) == new DateTime(2026, 12, 24, 7, 0, 0), "NextSevenAm: 06:30 → 07:00 cùng ngày");

            var at7 = new DateTime(2026, 12, 24, 7, 0, 0);
            Check(Proto.NextSevenAm(at7) == new DateTime(2026, 12, 25, 7, 0, 0), "NextSevenAm: đúng 07:00 → 07:00 hôm sau");

            var at23 = new DateTime(2026, 12, 24, 23, 59, 0);
            Check(Proto.NextSevenAm(at23) == new DateTime(2026, 12, 25, 7, 0, 0), "NextSevenAm: 23:59 → 07:00 hôm sau");
        }

        static void TestChatStore(string dir)
        {
            var store = new ChatStore(Path.Combine(dir, "chat-test.json"));
            long now = Proto.Now;

            store.Add(new ChatItem { from = "admin", to = P.Group, text = "chao ca nha", ts = now });
            store.Add(new ChatItem { from = "user1", to = P.Group, text = "chao sep", ts = now });
            store.Add(new ChatItem { from = "user1", to = "user2", text = "rieng tu", ts = now });
            store.Add(new ChatItem { from = "user2", to = "user1", text = "tra loi", ts = now });
            store.Add(new ChatItem { from = "admin", to = P.Group, text = "qua cu", ts = now - 4 * 86400L });

            Check(store.Conversation("user1", P.Group).Count == 2, "ChatStore: chat nhóm chỉ lấy tin gửi cho nhóm (bỏ tin 4 ngày)");
            Check(store.Conversation("user1", "user2").Count == 2, "ChatStore: chat riêng thấy cả 2 chiều");

            store.Purge();
            Check(store.Count == 4, "ChatStore: purge bỏ tin cũ hơn 3 ngày");

            Check(store.Conversation("admin", "user1").Count == 0, "ChatStore: không lẫn tin của cặp khác");
        }

        static void TestUserStore(string dir)
        {
            var path = Path.Combine(dir, "server-test.json");
            var store = new UserStore(path);
            Check(store.Cfg.users.Count == 2, "UserStore: lần đầu tạo 2 user mặc định (admin/user1)");
            Check(store.Cfg.users[0].role == UserStore.RoleOperator, "UserStore: user đầu là operator");

            string err;
            Check(store.Add(new UserRecord { name = "user2", password = "abc", role = "user" }, out err), "UserStore: thêm user2");
            Check(!store.Add(new UserRecord { name = "user2", password = "x" }, out err), "UserStore: không thêm trùng tên");

            Check(store.Update("user2", new UserRecord { name = "user2", password = "def", role = "user" }, out err), "UserStore: sửa mật khẩu user2");
            Check(store.Find("user2").password == "def", "UserStore: mật khẩu mới đã lưu");

            var reload = new UserStore(path);
            Check(reload.Find("user2") != null, "UserStore: ghi ra file và đọc lại được");

            Check(store.Remove("user2") && store.Find("user2") == null, "UserStore: xóa user2");
        }

        // ---------------- Tích hợp ----------------

        sealed class Client
        {
            public readonly NetClient Net = new NetClient();
            public readonly List<Msg> Inbox = new List<Msg>();
            public Msg Ok;
            public bool Closed;
            public string Name;

            public Client()
            {
                Net.Message += m => { lock (Inbox) Inbox.Add(m); };
                Net.Closed += r => Closed = true;
            }

            public bool Connect(string user, string pass)
            {
                Name = user;
                string err;
                if (!Net.Connect("127.0.0.1", SignalPort, 3000, out err)) { Console.WriteLine("      connect lỗi: " + err); return false; }
                Ok = Net.Login(user, pass, 5000);
                return Ok != null && Ok.t == P.LoginOk;
            }

            public Msg Take(string type, int ms = 2500)
            {
                long until = Environment.TickCount + ms;
                while (true)
                {
                    lock (Inbox)
                    {
                        for (int i = 0; i < Inbox.Count; i++)
                        {
                            if (Inbox[i].t == type)
                            {
                                var m = Inbox[i];
                                Inbox.RemoveAt(i);
                                return m;
                            }
                        }
                    }
                    if (Environment.TickCount > until) return null;
                    Thread.Sleep(10);
                }
            }

            public void Send(Msg m) { Net.Send(m); }
        }

        static void TestServerIntegration(string dir)
        {
            var users = new UserStore(Path.Combine(dir, "server.json"));
            users.Cfg.signalingPort = SignalPort;
            users.Cfg.audioPort = AudioPort;
            string err2;
            users.Add(new UserRecord { name = "user2", password = "123456", role = "user" }, out err2);
            users.Save();

            var chat = new ChatStore(Path.Combine(dir, "chat.json"));
            var log = new LogFile(Path.Combine(dir, "log.txt"));
            var core = new ServerCore(users, chat, log);

            try { core.Start(); }
            catch (Exception ex)
            {
                Check(false, "Server khởi động trên cổng " + SignalPort + "/" + AudioPort + " — " + ex.Message);
                return;
            }
            Check(core.Running, "Server: khởi động, cổng " + SignalPort + " (TCP) / " + AudioPort + " (UDP)");

            try
            {
                // 1. Đăng nhập
                var admin = new Client();
                Check(admin.Connect("admin", "123456"), "Login: admin đăng nhập OK");
                Check(admin.Ok != null && admin.Ok.role == P.RoleOperator, "Login: admin nhận role operator");
                Check(admin.Ok != null && admin.Ok.clientId > 0 && admin.Ok.token > 0, "Login: server cấp clientId + token cho audio");
                Check(admin.Ok != null && admin.Ok.port == AudioPort, "Login: server trả cổng audio");

                var bad = new Client();
                bad.Net.Connect("127.0.0.1", SignalPort, 3000, out err2);
                var badReply = bad.Net.Login("admin", "sai-mat-khau", 3000);
                Check(badReply != null && badReply.t == P.LoginErr, "Login: sai mật khẩu bị từ chối");
                bad.Net.Dispose();

                var u1 = new Client();
                Check(u1.Connect("user1", "123456"), "Login: user1 đăng nhập OK");
                Check(u1.Ok != null && u1.Ok.role == P.RoleUser, "Login: user1 nhận role user");

                var presence = admin.Take(P.Users);
                // bỏ các bản tin presence cũ (từ lúc admin vừa đăng nhập)
                while (presence != null && !HasOnline(presence.users, "user1")) presence = admin.Take(P.Users, 500);
                Check(presence != null && HasOnline(presence.users, "user1"), "Presence: admin thấy user1 online");

                var u2 = new Client();
                Check(u2.Connect("user2", "123456"), "Login: user2 đăng nhập OK");

                // 2. Gọi 1-1
                admin.Send(new Msg { t = P.Call, to = "user1" });
                var startA = admin.Take(P.CallStart);
                var startU = u1.Take(P.CallStart);
                Check(startA != null && startU != null, "Call: operator gọi user1 → cả 2 nhận callStart");
                Check(startU != null && startU.members != null && startU.members.Length == 2, "Call: user1 thấy 2 thành viên");
                Check(startU != null && startU.from == "admin", "Call: user1 biết người gọi là admin");
                string callId = startA != null ? startA.callId : null;
                Check(!string.IsNullOrEmpty(callId), "Call: có callId");

                // 3. Thêm vào cuộc họp
                admin.Send(new Msg { t = P.Call, to = "user2" });
                var addA = admin.Take(P.CallAdd);
                var addU2 = u2.Take(P.CallAdd);
                Check(addA != null && addU2 != null, "Call: gọi user2 khi đang gọi → callAdd (Thêm vào cuộc họp)");
                Check(addU2 != null && addU2.members != null && addU2.members.Length == 3, "Call: cuộc họp có 3 thành viên");

                // 4. User không được gọi
                u1.Send(new Msg { t = P.Call, to = "user2" });
                var deny = u1.Take(P.Error);
                Check(deny != null, "Call: user thường không được gọi (nhận error)");

                // 5. Relay audio
                var sockA = new UdpClient(0);
                var sockU1 = new UdpClient(0);
                var sockU2 = new UdpClient(0);
                sockU1.Client.ReceiveTimeout = 1500;
                sockU2.Client.ReceiveTimeout = 900;
                var srv = new IPEndPoint(IPAddress.Loopback, AudioPort);

                var kaU1 = AudioPacket.Build(0, 0, (uint)u1.Ok.clientId, u1.Ok.token, null, 0);
                var kaU2 = AudioPacket.Build(0, 0, (uint)u2.Ok.clientId, u2.Ok.token, null, 0);
                sockU1.Send(kaU1, kaU1.Length, srv);   // keepalive hợp lệ để server học endpoint
                sockU2.Send(kaU2, kaU2.Length, srv);
                Thread.Sleep(120);

                var payload = new byte[P.PcmBytes];
                for (int i = 0; i < payload.Length; i++) payload[i] = (byte)(i % 251);

                for (ushort s = 0; s < 5; s++)
                {
                    var pkt = AudioPacket.Build(P.CodecPcm, s, (uint)admin.Ok.clientId, admin.Ok.token, payload, payload.Length);
                    sockA.Send(pkt, pkt.Length, srv);
                }

                int got = 0;
                byte[] last = null;
                var ep = new IPEndPoint(IPAddress.Any, 0);
                for (int i = 0; i < 5; i++)
                {
                    try
                    {
                        last = sockU1.Receive(ref ep);
                        got++;
                    }
                    catch (SocketException) { break; }
                }
                Check(got == 5, "Audio: server chuyển tiếp 5 gói của admin tới user1 (nhận " + got + ")");
                byte codec; ushort seq; uint cid; long token;
                Check(last != null && AudioPacket.TryParse(last, last.Length, out codec, out seq, out cid, out token) &&
                      cid == (uint)admin.Ok.clientId && last.Length == P.AudioHeaderBytes + P.PcmBytes,
                      "Audio: gói tới user1 giữ nguyên clientId gốc + payload");

                // cả user2 cũng phải nhận 5 gói (fan-out cho mọi thành viên)
                sockU2.Client.ReceiveTimeout = 1500;
                int got2 = 0;
                for (int i = 0; i < 5; i++)
                {
                    try { sockU2.Receive(ref ep); got2++; } catch (SocketException) { break; }
                }
                Check(got2 == 5, "Audio: server chuyển tiếp 5 gói tới user2 (nhận " + got2 + ")");

                // 6. Keepalive không bị fan-out
                Thread.Sleep(150);
                long invalidBefore = core.Audio.Invalid;
                sockU1.Send(kaU1, kaU1.Length, srv);
                Thread.Sleep(100);
                bool leaked = false;
                try
                {
                    sockU2.Client.ReceiveTimeout = 600;
                    sockU2.Receive(ref ep);
                    leaked = true;
                }
                catch (SocketException) { }
                Check(!leaked, "Audio: gói keepalive (payload rỗng) không bị chuyển tiếp");

                // 7. Gói sai token bị loại
                var forged = AudioPacket.Build(P.CodecPcm, 1, (uint)admin.Ok.clientId, admin.Ok.token ^ 0x55, payload, payload.Length);
                sockU2.Send(forged, forged.Length, srv);
                Thread.Sleep(150);
                Check(core.Audio.Invalid > invalidBefore, "Audio: gói sai token bị server loại");

                // 8. Chat
                admin.Send(new Msg { t = P.ChatSend, to = P.Group, text = "hop luc 9h" });
                var chatA = u1.Take(P.ChatMsg);
                var chatB = u2.Take(P.ChatMsg);
                Check(chatA != null && chatA.to == P.Group && chatA.text == "hop luc 9h", "Chat: tin nhóm tới user1");
                Check(chatB != null, "Chat: tin nhóm tới user2");
                Check(admin.Take(P.ChatMsg) != null, "Chat: người gửi cũng nhận lại tin của mình");

                u1.Send(new Msg { t = P.ChatSend, to = "user2", text = "rieng nhe" });
                var pv = u2.Take(P.ChatMsg);
                Check(pv != null && pv.to == "user2" && pv.text == "rieng nhe", "Chat: tin riêng tới user2");
                Check(admin.Take(P.ChatMsg, 400) == null, "Chat: tin riêng không lộ sang admin");

                u1.Send(new Msg { t = P.HistoryReq, to = P.Group });
                var hist = u1.Take(P.History);
                Check(hist != null && hist.items != null && hist.items.Length >= 1, "Chat: lịch sử nhóm trả về từ server");

                // 9. Kết thúc cuộc gọi
                admin.Send(new Msg { t = P.Hangup });
                var endA = admin.Take(P.CallEnd);
                var endU = u1.Take(P.CallEnd);
                Check(endA != null && endU != null, "Call: hangup → cả 2 nhận callEnd");
                Check(core.CallCount == 0, "Call: không còn phiên nào sau khi kết thúc");

                // 10. Reset 07:00
                Check(core.NextResetAt > DateTime.Now, "Reset: NextResetAt ở tương lai (" + core.NextResetAt.ToString("dd/MM HH:mm") + ")");
                core.ResetSessions("test reset");
                Check(u1.Take(P.SessionReset) != null, "Reset: client nhận sessionReset");
                Check(u2.Closed || u1.Closed || admin.Take(P.SessionReset) != null, "Reset: server đóng phiên");
                Check(core.OnlineCount == 0, "Reset: không còn ai online");

                sockA.Close();
                sockU1.Close();
                sockU2.Close();
                admin.Net.Dispose();
                u1.Net.Dispose();
                u2.Net.Dispose();
            }
            finally
            {
                core.Stop();
                Check(!core.Running, "Server: dừng sạch");
            }
        }

        static bool HasOnline(UserInfo[] users, string name)
        {
            if (users == null) return false;
            foreach (var u in users) if (u.name == name && u.online) return true;
            return false;
        }
    }
}
