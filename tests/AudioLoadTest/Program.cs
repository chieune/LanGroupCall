using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using LanGroupCall.Client;
using LanGroupCall.Server;
using LanGroupCall.Shared;

namespace LanGroupCall.AudioLoadTest
{
    /// <summary>Tham số dòng lệnh của bài đo tải audio.</summary>
    sealed class Options
    {
        public int Clients = 10;
        public int Seconds = 20;
        public int Rate = 50;
        public int SignalPort = 47900;
        public int AudioPort = 47901;
        public int TailMs = 1000;
        public int RecvBuf = 0;
        public bool Help;
    }

    /// <summary>
    /// Thống kê nhận của MỘT luồng (một sender → client này). Chỉ thread nhận của client ghi,
    /// main đọc sau khi thread dừng nên không cần lock.
    /// </summary>
    sealed class RecvStat
    {
        public readonly bool[] Seen;
        public int Received, Unique, Duplicates, Reordered, HighestSeq = -1;
        public long LastArrivalTicks;
        public double MaxGapMs, SumGapMs;
        public int GapSamples, GapOver60, GapOver100, GapOver200;
        public readonly List<double> LatencyMs = new List<double>();

        public RecvStat(int frames) { Seen = new bool[frames]; }

        public void Add(ushort seq, long nowTicks, long sentTicks, long freq)
        {
            int s = seq;
            if (s < 0 || s >= Seen.Length) return;

            if (Seen[s]) Duplicates++;
            else { Seen[s] = true; Unique++; }
            if (s < HighestSeq) Reordered++;
            if (s > HighestSeq) HighestSeq = s;
            Received++;

            double lat = (nowTicks - sentTicks) * 1000.0 / freq;
            if (lat < 0) lat = 0;
            LatencyMs.Add(lat);

            if (LastArrivalTicks > 0)
            {
                double gap = (nowTicks - LastArrivalTicks) * 1000.0 / freq;
                if (gap < 0) gap = 0;
                SumGapMs += gap;
                GapSamples++;
                if (gap > MaxGapMs) MaxGapMs = gap;
                if (gap > 60) GapOver60++;
                if (gap > 100) GapOver100++;
                if (gap > 200) GapOver200++;
            }
            LastArrivalTicks = nowTicks;
        }
    }

    /// <summary>
    /// Một client giả: kênh TCP là NetClient thật (login/call), kênh audio là UdpClient thô
    /// gửi đúng 20 ms/khung PCM 320 B và nhận/đo mọi gói về. Thread nhận tự tính latency/gap.
    /// </summary>
    sealed class FakeClient : IDisposable
    {
        public readonly int Index;
        public readonly string Name;
        public readonly NetClient Net = new NetClient();

        public uint ClientId;
        public long Token;
        public volatile int MemberCount;
        public volatile int ServerErrors;

        public UdpClient Udp;
        public RecvStat[] Streams;

        public long Sent;
        public int SendErrors;
        public Exception Error;

        public int ReceiveErrors, InvalidPackets, UnknownSender;
        public int ActualReceiveBuffer;

        readonly Dictionary<uint, int> _idIndex = new Dictionary<uint, int>();
        Thread _rxThread, _txThread;
        volatile bool _stopRx;
        int _frames, _rate;
        long _startTick;
        byte[] _pkt;
        IPEndPoint _server;

        public FakeClient(int index, string name)
        {
            Index = index;
            Name = name;
            Net.Message += OnMessage;
            Net.Closed += r => { };
        }

        void OnMessage(Msg m)
        {
            if (m == null) return;
            if (m.t == P.CallStart || m.t == P.CallAdd)
            {
                int cnt = m.members == null ? 0 : m.members.Length;
                if (cnt > MemberCount) MemberCount = cnt;
            }
            else if (m.t == P.Error) Interlocked.Increment(ref ServerErrors);
        }

        public bool Login(string host, int port, out string err)
        {
            err = null;
            if (!Net.Connect(host, port, 3000, out err)) return false;
            var r = Net.Login(Name, "123456", 5000);
            if (r == null) { err = "hết thời gian chờ loginOk"; return false; }
            if (r.t != P.LoginOk) { err = r.t + " " + (r.msg ?? ""); return false; }
            ClientId = (uint)r.clientId;
            Token = r.token;
            if (ClientId == 0 || Token == 0) { err = "server không cấp clientId/token"; return false; }
            return true;
        }

        public void SetClientIds(uint[] ids)
        {
            _idIndex.Clear();
            for (int i = 0; i < ids.Length; i++) _idIndex[ids[i]] = i;
        }

        public void SetupAudio(int frames, int rate, IPEndPoint server, int recvBuf)
        {
            _frames = frames;
            _rate = rate;
            _server = server;

            Udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            Udp.Client.SendBufferSize = 1 << 16;
            Udp.Client.ReceiveTimeout = 200;
            if (recvBuf > 0) Udp.Client.ReceiveBufferSize = recvBuf;
            ActualReceiveBuffer = Udp.Client.ReceiveBufferSize;

            Streams = new RecvStat[_idIndex.Count];
            for (int i = 0; i < Streams.Length; i++)
                if (i != Index) Streams[i] = new RecvStat(frames);

            _pkt = new byte[P.AudioHeaderBytes + P.PcmBytes];
            for (int i = P.AudioHeaderBytes + 8; i < _pkt.Length; i++)
                _pkt[i] = (byte)((i * 37 + Index * 101) & 0xFF);
        }

        public void SendKeepAlive()
        {
            var ka = AudioPacket.Build(P.CodecPcm, 0, ClientId, Token, null, 0);
            Udp.Send(ka, ka.Length, _server);
        }

        public void BeginReceive()
        {
            _stopRx = false;
            _rxThread = new Thread(RxLoop) { IsBackground = true, Name = "load-rx-" + Name };
            _rxThread.Start();
        }

        void RxLoop()
        {
            var buf = new byte[P.AudioHeaderBytes + P.MaxPayload + 64];
            EndPoint remote = new IPEndPoint(IPAddress.Any, 0);
            while (!_stopRx)
            {
                int n;
                try { n = Udp.Client.ReceiveFrom(buf, ref remote); }
                catch (SocketException ex)
                {
                    if (ex.SocketErrorCode == SocketError.TimedOut ||
                        ex.SocketErrorCode == SocketError.WouldBlock ||
                        ex.SocketErrorCode == SocketError.ConnectionReset) continue;
                    if (_stopRx) break;
                    ReceiveErrors++;
                    continue;
                }
                catch (ObjectDisposedException) { break; }
                catch (Exception)
                {
                    if (_stopRx) break;
                    ReceiveErrors++;
                    continue;
                }

                long now = Stopwatch.GetTimestamp();

                if (n != P.AudioHeaderBytes + P.PcmBytes) { InvalidPackets++; continue; }
                byte codec; ushort seq; uint cid; long token;
                if (!AudioPacket.TryParse(buf, n, out codec, out seq, out cid, out token) || codec != P.CodecPcm)
                {
                    InvalidPackets++;
                    continue;
                }
                int si;
                if (!_idIndex.TryGetValue(cid, out si) || si == Index || Streams[si] == null)
                {
                    UnknownSender++;
                    continue;
                }

                long sentTicks = 0;
                for (int b = 0; b < 8; b++)
                    sentTicks |= (long)buf[P.AudioHeaderBytes + b] << (8 * b);

                Streams[si].Add(seq, now, sentTicks, Stopwatch.Frequency);
            }
        }

        public void BeginSend(long startTick)
        {
            _startTick = startTick;
            _txThread = new Thread(SendLoop) { IsBackground = true, Name = "load-tx-" + Name };
            _txThread.Start();
        }

        void SendLoop()
        {
            try
            {
                long freq = Stopwatch.Frequency;
                for (int i = 0; i < _frames; i++)
                {
                    long due = _startTick + (long)(i * (double)freq / _rate);
                    WaitUntil(due);

                    long ts = Stopwatch.GetTimestamp();
                    AudioPacket.WriteHeader(_pkt, P.CodecPcm, (ushort)i, ClientId, Token);
                    for (int b = 0; b < 8; b++)
                        _pkt[P.AudioHeaderBytes + b] = (byte)(ts >> (8 * b));

                    try { Udp.Send(_pkt, _pkt.Length, _server); Sent++; }
                    catch (Exception ex)
                    {
                        SendErrors++;
                        if (Error == null) Error = ex;
                    }
                }
            }
            catch (Exception ex) { if (Error == null) Error = ex; }
        }

        static void WaitUntil(long due)
        {
            while (true)
            {
                long now = Stopwatch.GetTimestamp();
                if (now >= due) return;
                double ms = (due - now) * 1000.0 / Stopwatch.Frequency;
                if (ms > 1.5) Thread.Sleep(1);
                else Thread.SpinWait(30);
            }
        }

        public void WaitSender(int ms)
        {
            if (_txThread != null) _txThread.Join(ms);
        }

        public bool SenderFinished
        {
            get { return _txThread == null || !_txThread.IsAlive; }
        }

        public void StopReceive()
        {
            _stopRx = true;
            try { Udp.Close(); } catch { }
            try { if (_rxThread != null) _rxThread.Join(2000); } catch { }
        }

        public void Dispose()
        {
            _stopRx = true;
            try { if (Udp != null) Udp.Close(); } catch { }
            try { Net.Dispose(); } catch { }
        }
    }

    static class Program
    {
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
        static extern uint TimeBeginPeriod(uint ms);
        [DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
        static extern uint TimeEndPeriod(uint ms);

        static int Main(string[] args)
        {
            try { Console.OutputEncoding = new UTF8Encoding(false); } catch { }
            Options o;
            if (!ParseArgs(args, out o))
            {
                PrintUsage();
                return 2;
            }
            if (o.Help) { PrintUsage(); return 0; }
            try { return Run(o); }
            catch (Exception ex)
            {
                Console.WriteLine("LỖI: " + ex);
                return 1;
            }
        }

        static void PrintUsage()
        {
            Console.WriteLine("Cách dùng: LanGroupCall.AudioLoadTest.exe [--clients N] [--seconds S] [--rate P]");
            Console.WriteLine("           [--signal-port P] [--audio-port P] [--tail-ms N] [--recv-buf N]");
            Console.WriteLine("  --clients N     số client giả (2..32; spec sản phẩm ≤16), mặc định 10");
            Console.WriteLine("  --seconds S     thời gian gửi liên tục, mặc định 20");
            Console.WriteLine("  --rate P        gói/giây/client (20 ms/khung → 50), mặc định 50");
            Console.WriteLine("  --signal-port   TCP signaling loopback, mặc định 47900");
            Console.WriteLine("  --audio-port    UDP audio loopback, mặc định 47901");
            Console.WriteLine("  --tail-ms N     thời gian chờ rút hàng đợi sau khi gửi xong, mặc định 1000");
            Console.WriteLine("  --recv-buf N    SO_RCVBUF mỗi client giả (0 = mặc định OS)");
        }

        static bool ParseArgs(string[] args, out Options o)
        {
            o = new Options();
            for (int i = 0; i < args.Length; i++)
            {
                string arg = args[i];
                string k = arg.TrimStart('-').ToLowerInvariant();
                if (k == "help" || k == "h" || k == "?") { o.Help = true; return true; }
                if (i + 1 >= args.Length)
                {
                    Console.WriteLine("Thiếu giá trị cho " + arg);
                    return false;
                }
                int v;
                if (!int.TryParse(args[i + 1], NumberStyles.Integer, Inv, out v))
                {
                    Console.WriteLine("Giá trị không phải số cho " + arg + ": " + args[i + 1]);
                    return false;
                }
                i++;
                if (k == "clients") o.Clients = v;
                else if (k == "seconds") o.Seconds = v;
                else if (k == "rate") o.Rate = v;
                else if (k == "signal-port") o.SignalPort = v;
                else if (k == "audio-port") o.AudioPort = v;
                else if (k == "tail-ms") o.TailMs = v;
                else if (k == "recv-buf") o.RecvBuf = v;
                else
                {
                    Console.WriteLine("Tham số lạ: " + arg);
                    return false;
                }
            }

            if (o.Clients < 2 || o.Clients > 32) { Console.WriteLine("--clients phải trong khoảng 2..32 (spec sản phẩm ≤16)"); return false; }
            if (o.Seconds < 1 || o.Seconds > 600) { Console.WriteLine("--seconds phải trong khoảng 1..600"); return false; }
            if (o.Rate < 1 || o.Rate > 1000) { Console.WriteLine("--rate phải trong khoảng 1..1000"); return false; }
            if ((long)o.Seconds * o.Rate > 65535) { Console.WriteLine("seconds*rate quá lớn: seq 16-bit chỉ chứa tối đa 65535 khung"); return false; }
            if (o.SignalPort < 1024 || o.SignalPort > 65535 || o.AudioPort < 1024 || o.AudioPort > 65535 || o.SignalPort == o.AudioPort)
            {
                Console.WriteLine("Cổng phải trong 1024..65535 và TCP/UDP phải khác nhau");
                return false;
            }
            if (o.TailMs < 100 || o.TailMs > 10000) { Console.WriteLine("--tail-ms phải trong khoảng 100..10000"); return false; }
            if (o.RecvBuf != 0 && (o.RecvBuf < 4096 || o.RecvBuf > 16777216)) { Console.WriteLine("--recv-buf 0 hoặc 4096..16777216"); return false; }
            return true;
        }

        static double Pct(double p, double[] sorted)
        {
            if (sorted.Length == 0) return 0;
            int idx = (int)Math.Ceiling(p * sorted.Length) - 1;
            if (idx < 0) idx = 0;
            if (idx >= sorted.Length) idx = sorted.Length - 1;
            return sorted[idx];
        }

        static double PercentOf(long part, long total)
        {
            return total <= 0 ? 0 : part * 100.0 / total;
        }

        static string N1(double v) { return v.ToString("0.0", Inv); }
        static string N2(double v) { return v.ToString("0.00", Inv); }
        static string N3(double v) { return v.ToString("0.000", Inv); }

        static int Run(Options o)
        {
            string dir = Path.Combine(Path.GetTempPath(), "lgc-audioload-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            ServerCore core = null;
            FakeClient[] clients = null;
            bool timerSet = false;

            try
            {
                Directory.CreateDirectory(dir);
                int n = o.Clients;
                int frames = o.Rate * o.Seconds;
                long expectedPerClient = (long)(n - 1) * frames;
                long totalExpected = expectedPerClient * n;

                Console.WriteLine("=== LanGroupCall AudioLoadTest ===");
                Console.WriteLine("Client giả: " + n + " | " + o.Rate + " gói/s/client (20 ms/gói, PCM16 320 B) | " + o.Seconds + " s = " + frames + " khung/sender");
                Console.WriteLine("Loopback: TCP " + o.SignalPort + ", UDP " + o.AudioPort + " | " + Environment.ProcessorCount + " CPU | tiến trình " + (IntPtr.Size * 8) + "-bit");
                Console.WriteLine("Server: ServerCore thật (cùng tiến trình); signaling dùng NetClient thật; audio dùng UDP thô giả lập.");
                if (n > 16) Console.WriteLine("CHÚ Ý: " + n + " > 16 (mức tối đa của sản phẩm) — đây là phép thử vượt tải.");

                var users = new UserStore(Path.Combine(dir, "server.json"));
                users.Cfg.signalingPort = o.SignalPort;
                users.Cfg.audioPort = o.AudioPort;
                for (int i = 2; i < n; i++)
                {
                    string err;
                    if (!users.Add(new UserRecord { name = "user" + i, password = "123456", role = UserStore.RoleUser }, out err))
                    {
                        Console.WriteLine("LỖI tạo user" + i + ": " + err);
                        return 1;
                    }
                }
                users.Save();
                core = new ServerCore(users, new ChatStore(Path.Combine(dir, "chat.json")), new LogFile(Path.Combine(dir, "log.txt")));
                try { core.Start(); }
                catch (Exception ex)
                {
                    Console.WriteLine("LỖI không mở được ServerCore trên cổng " + o.SignalPort + "/" + o.AudioPort + ": " + ex.Message);
                    return 1;
                }
                Console.WriteLine("ServerCore: ĐANG CHẠY.");

                clients = new FakeClient[n];
                for (int i = 0; i < n; i++)
                    clients[i] = new FakeClient(i, i == 0 ? "admin" : "user" + i);

                for (int i = 0; i < n; i++)
                {
                    string err;
                    if (!clients[i].Login("127.0.0.1", o.SignalPort, out err))
                    {
                        Console.WriteLine("LỖI đăng nhập " + clients[i].Name + ": " + err);
                        return 1;
                    }
                }
                Console.WriteLine("Đăng nhập: " + n + "/" + n + " (NetClient thật trên TCP).");

                var ids = new uint[n];
                for (int i = 0; i < n; i++) ids[i] = clients[i].ClientId;
                for (int i = 0; i < n; i++) clients[i].SetClientIds(ids);

                clients[0].Net.Send(new Msg { t = P.Call, to = clients[1].Name });
                for (int i = 2; i < n; i++)
                {
                    clients[0].Net.Send(new Msg { t = P.Call, to = clients[i].Name });
                    Thread.Sleep(10);
                }
                int waited = 0;
                while (waited < 5000)
                {
                    bool all = true;
                    for (int i = 0; i < n; i++) if (clients[i].MemberCount < n) all = false;
                    if (all) break;
                    Thread.Sleep(20);
                    waited += 20;
                }
                for (int i = 0; i < n; i++)
                {
                    if (clients[i].MemberCount < n)
                    {
                        Console.WriteLine("LỖI: " + clients[i].Name + " mới thấy cuộc gọi " + clients[i].MemberCount + "/" + n + " thành viên sau " + waited + " ms");
                        return 1;
                    }
                }
                Console.WriteLine("Cuộc gọi nhóm: " + n + " thành viên (admin gọi lần lượt user1..user" + (n - 1) + "), tất cả đã nhận danh sách đủ.");

                var serverEp = new IPEndPoint(IPAddress.Loopback, o.AudioPort);
                var bufferSizes = new List<int>();
                for (int i = 0; i < n; i++)
                {
                    clients[i].SetupAudio(frames, o.Rate, serverEp, o.RecvBuf);
                    if (!bufferSizes.Contains(clients[i].ActualReceiveBuffer)) bufferSizes.Add(clients[i].ActualReceiveBuffer);
                    clients[i].SendKeepAlive();
                }
                Thread.Sleep(500);
                Console.WriteLine("UDP: " + n + " socket, đã gửi keepalive để server học endpoint; SO_RCVBUF=" +
                    string.Join(",", bufferSizes.ConvertAll(x => x.ToString(Inv)).ToArray()) + " B; server học được " + core.Audio.ReadyCount + "/" + n + " endpoint.");

                // Đồng hồ hi-res (timeBeginPeriod) để thread gửi bám lịch 20 ms.
                try { TimeBeginPeriod(1); timerSet = true; } catch { }

                foreach (var c in clients) c.BeginReceive();
                long startTick = Stopwatch.GetTimestamp() + (long)(0.6 * Stopwatch.Frequency);
                foreach (var c in clients) c.BeginSend(startTick);
                var proc = Process.GetCurrentProcess();
                TimeSpan cpu0 = proc.TotalProcessorTime;
                long t0 = Stopwatch.GetTimestamp();
                Console.WriteLine("Đang gửi liên tục " + o.Seconds + " s ...");

                foreach (var c in clients) c.WaitSender(o.Seconds * 1000 + 20000);
                long sendEnd = Stopwatch.GetTimestamp();
                bool allDone = true;
                foreach (var c in clients) if (!c.SenderFinished) allDone = false;
                Console.WriteLine(allDone ? "Đã gửi xong; chờ rút hàng đợi..." : "HẾT GIỜ chờ sender (một số thread chưa xong) — vẫn thu thống kê.");

                long totalSendExpected = (long)n * frames;
                long totalFanoutExpected = totalSendExpected * (n - 1);
                long drainDeadline = Stopwatch.GetTimestamp() + (long)((o.TailMs + 5000) * Stopwatch.Frequency / 1000.0);
                bool allSentByServer = false;
                while (Stopwatch.GetTimestamp() < drainDeadline)
                {
                    Thread.Sleep(50);
                    if (core.Audio.In >= totalSendExpected && core.Audio.Out >= totalFanoutExpected) { allSentByServer = true; break; }
                }
                if (allSentByServer)
                {
                    // Out đã đủ fan-out; chờ thêm để receiver rút nốt dữ liệu trong buffer OS trước khi đóng socket.
                    Thread.Sleep(500);
                }
                else
                {
                    Console.WriteLine("Hết thời gian chờ rút hàng đợi (In=" + core.Audio.In + "/" + totalSendExpected + ", Out=" + core.Audio.Out + "/" + totalFanoutExpected + ").");
                    Thread.Sleep(1000);
                }

                long serverIn = core.Audio.In;
                long serverOut = core.Audio.Out;
                long serverDropped = core.Audio.Dropped;
                long serverInvalid = core.Audio.Invalid;
                long serverSendErrors = core.Audio.SendErrors;
                long serverNoEndpointSkips = core.Audio.NoEndpointSkips;
                long serverMissingTargetSkips = core.Audio.MissingTargetSkips;

                foreach (var c in clients) c.StopReceive();
                TimeSpan cpu1 = proc.TotalProcessorTime;
                long endAll = Stopwatch.GetTimestamp();

                double durationSec = (sendEnd - startTick) / (double)Stopwatch.Frequency;
                double cpuMs = (cpu1 - cpu0).TotalMilliseconds;
                double wallMs = (endAll - t0) * 1000.0 / Stopwatch.Frequency;
                double cpuOne = wallMs > 0 ? cpuMs / wallMs * 100.0 : 0;

                long totalSent = 0, sendErrors = 0;
                int rxErrors = 0, invalidPkts = 0, unknownSender = 0;
                foreach (var c in clients)
                {
                    totalSent += c.Sent;
                    sendErrors += c.SendErrors;
                    rxErrors += c.ReceiveErrors;
                    invalidPkts += c.InvalidPackets;
                    unknownSender += c.UnknownSender;
                }

                long totalUnique = 0, totalReceived = 0, totalDup = 0, totalReo = 0;
                long gap60 = 0, gap100 = 0, gap200 = 0, gapSamples = 0;
                double gapSum = 0, maxGap = 0;
                var allLat = new List<double>();
                var perUnique = new long[n];
                var perDup = new long[n];
                var perReo = new long[n];
                var perMissing = new long[n];
                var perP99 = new double[n];
                var perMaxGap = new double[n];

                for (int ci = 0; ci < n; ci++)
                {
                    var c = clients[ci];
                    long unique = 0, dup = 0, reo = 0;
                    var thisLat = new List<double>();
                    double thisMaxGap = 0;
                    for (int si = 0; si < n; si++)
                    {
                        if (si == ci) continue;
                        var st = c.Streams[si];
                        if (st == null) continue;
                        unique += st.Unique;
                        dup += st.Duplicates;
                        reo += st.Reordered;
                        if (st.LatencyMs.Count > 0) thisLat.AddRange(st.LatencyMs);
                        if (st.MaxGapMs > thisMaxGap) thisMaxGap = st.MaxGapMs;
                        gap60 += st.GapOver60;
                        gap100 += st.GapOver100;
                        gap200 += st.GapOver200;
                        gapSamples += st.GapSamples;
                        gapSum += st.SumGapMs;
                        if (st.MaxGapMs > maxGap) maxGap = st.MaxGapMs;
                    }
                    perUnique[ci] = unique;
                    perDup[ci] = dup;
                    perReo[ci] = reo;
                    perMissing[ci] = expectedPerClient - unique;
                    var sorted = thisLat.ToArray();
                    Array.Sort(sorted);
                    perP99[ci] = Pct(0.99, sorted);
                    perMaxGap[ci] = thisMaxGap;
                    allLat.AddRange(thisLat);
                    totalUnique += unique;
                    totalReceived += unique + dup;
                    totalDup += dup;
                    totalReo += reo;
                }
                long totalMissing = totalExpected - totalUnique;
                if (totalMissing < 0) totalMissing = 0;

                allLat.Sort();
                double latSum = 0;
                for (int k = 0; k < allLat.Count; k++) latSum += allLat[k];
                double latAvg = allLat.Count > 0 ? latSum / allLat.Count : 0;
                double p50All = Pct(0.5, allLat.ToArray());
                double p95All = Pct(0.95, allLat.ToArray());
                double p99All = Pct(0.99, allLat.ToArray());
                double maxLatAll = allLat.Count > 0 ? allLat[allLat.Count - 1] : 0;

                Console.WriteLine();
                Console.WriteLine("--- KẾT QUẢ ĐO TẠI CLIENT ---");
                Console.WriteLine("Gửi lên server: " + totalSent + "/" + ((long)n * frames) + " gói (lỗi gửi: " + sendErrors + "; lỗi nhận socket: " + rxErrors + "; gói lạ: " + invalidPkts + "; sender lạ: " + unknownSender + ")");
                Console.WriteLine("Server AudioRelay: In=" + serverIn + ", Out=" + serverOut + ", Dropped=" + serverDropped + ", Invalid=" + serverInvalid + ", SendErrors=" + serverSendErrors + " (fan-out tối đa " + (serverIn * (n - 1)) + ")");
                if (serverNoEndpointSkips > 0 || serverMissingTargetSkips > 0)
                    Console.WriteLine("=> Server bỏ qua lúc fan-out: noEndpoint=" + serverNoEndpointSkips + ", missingTarget=" + serverMissingTargetSkips);
                Console.WriteLine("Client nhận unique: " + totalUnique + "/" + totalExpected + " = " + N3(PercentOf(totalUnique, totalExpected)) + "% | MẤT " + totalMissing + " (" + N3(PercentOf(totalMissing, totalExpected)) + "%)");
                Console.WriteLine("Trùng: " + totalDup + " | Đảo thứ tự: " + totalReo + " | Tổng gói nhận (kể cả trùng): " + totalReceived);
                long serverOutMax = serverIn * (n - 1);
                if (serverOut < serverOutMax)
                    Console.WriteLine("=> Server chỉ chuyển " + serverOut + "/" + serverOutMax + " gói: hụt " + (serverOutMax - serverOut) + " (SendErrors=" + serverSendErrors + ", Dropped=" + serverDropped + "). Phần hụt này CHƯA tới client nên không phải do buffer nhận của client.");
                else if (totalUnique < serverOut)
                    Console.WriteLine("=> Server đã chuyển đủ " + serverOut + " gói nhưng client chỉ nhận " + totalUnique + ": hụt " + (serverOut - totalUnique) + " ở phía nhận client (OS buffer/socket).");
                Console.WriteLine("Độ trễ 1 chiều tại client (ms, n=" + allLat.Count + "): avg " + N2(latAvg) + " | p50 " + N2(p50All) + " | p95 " + N2(p95All) + " | p99 " + N2(p99All) + " | max " + N2(maxLatAll));
                Console.WriteLine("Khoảng hở giữa 2 gói kế tiếp cùng luồng (ms): avg " + (gapSamples > 0 ? N2(gapSum / gapSamples) : "0") + " | max " + N2(maxGap) + " | >60ms " + gap60 + " | >100ms " + gap100 + " | >200ms " + gap200);
                Console.WriteLine("Thời gian gửi thực: " + N2(durationSec) + " s | CPU tiến trình (ServerCore + client giả): " + N1(cpuOne) + "% của 1 nhân");
                Console.WriteLine();
                Console.WriteLine("Từng client (nhận unique / kỳ vọng | mất | trùng | đảo | p99 ms | max gap ms):");
                for (int i = 0; i < n; i++)
                {
                    Console.WriteLine("  " + clients[i].Name.PadRight(7) + " " + perUnique[i].ToString().PadLeft(7) + "/" + expectedPerClient +
                        " | " + perMissing[i].ToString().PadLeft(6) + " | " + perDup[i].ToString().PadLeft(4) + " | " + perReo[i].ToString().PadLeft(4) +
                        " | " + N2(perP99[i]).PadLeft(7) + " | " + N2(perMaxGap[i]).PadLeft(7));
                }

                bool warn = totalMissing > 0 || totalDup > 0 || totalReo > 0 || serverDropped > 0 || serverSendErrors > 0 || serverOut < serverOutMax || p99All > 100 || maxGap > 150;
                Console.WriteLine();
                if (warn)
                {
                    Console.WriteLine("KẾT LUẬN: CÓ DẤU HIỆU NGHẼN — mất " + totalMissing + ", trùng " + totalDup + ", đảo " + totalReo +
                        ", server Out " + serverOut + "/" + serverOutMax + " (Dropped " + serverDropped + ", SendErrors " + serverSendErrors +
                        "), p99 " + N2(p99All) + " ms, gap tối đa " + N2(maxGap) + " ms.");
                }
                else
                {
                    Console.WriteLine("KẾT LUẬN: KHÔNG THẤY NGHẼN — 0 mất, 0 trùng, 0 đảo; p99 " + N2(p99All) + " ms; gap tối đa " + N2(maxGap) + " ms; server Out " + serverOut + "/" + serverOutMax + ".");
                }
                Console.WriteLine("Tiêu chí cảnh báo: mất>0 hoặc trùng>0 hoặc đảo thứ tự>0 hoặc server Dropped>0 hoặc server Out<fan-out tối đa hoặc p99>100 ms hoặc gap>150 ms.");
                Console.WriteLine("Đây là đo trên loopback cùng tiến trình, không thay thế phép đo 2 máy LAN thật.");
                return 0;
            }
            finally
            {
                if (clients != null)
                    foreach (var c in clients) { try { c.Dispose(); } catch { } }
                if (core != null) { try { core.Stop(); } catch { } }
                if (timerSet) { try { TimeEndPeriod(1); } catch { } }
                try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
            }
        }
    }
}
