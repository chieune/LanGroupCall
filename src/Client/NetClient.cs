using System;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using LanGroupCall.Shared;

namespace LanGroupCall.Client
{
    /// <summary>Kênh TCP: gửi message (JSON 1 dòng), nhận trên thread riêng, không chặn UI.</summary>
    public sealed class NetClient : IDisposable
    {
        TcpClient _tcp;
        StreamReader _reader;
        StreamWriter _writer;
        readonly object _wlock = new object();

        ManualResetEventSlim _loginDone = new ManualResetEventSlim(false);
        Msg _loginReply;
        int _closed;

        public event Action<Msg> Message;
        public event Action<string> Closed;

        public bool Connected
        {
            get { var t = _tcp; return t != null && t.Connected; }
        }

        public bool Connect(string host, int port, int timeoutMs, out string err)
        {
            err = null;
            try
            {
                var tcp = new TcpClient();
                var ar = tcp.BeginConnect(host, port, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(timeoutMs))
                {
                    try { tcp.Close(); } catch { }
                    err = "Không kết nối được tới " + host + ":" + port + " (quá " + timeoutMs + " ms)";
                    return false;
                }
                tcp.EndConnect(ar);
                tcp.NoDelay = true;
                var ns = tcp.GetStream();
                _reader = new StreamReader(ns, new UTF8Encoding(false));
                _writer = new StreamWriter(ns, new UTF8Encoding(false)) { AutoFlush = true };
                _tcp = tcp;
                Interlocked.Exchange(ref _closed, 0);
                new Thread(ReadLoop) { IsBackground = true, Name = "tcp-read" }.Start();
                return true;
            }
            catch (Exception ex)
            {
                err = ex.Message;
                return false;
            }
        }

        /// <summary>Gửi login và chờ loginOk/loginErr (null nếu timeout).</summary>
        public Msg Login(string user, string pass, int timeoutMs)
        {
            _loginReply = null;
            _loginDone.Reset();
            Send(new Msg { t = P.Login, name = user, pass = pass });
            return _loginDone.Wait(timeoutMs) ? _loginReply : null;
        }

        void ReadLoop()
        {
            string reason = "mất kết nối";
            try
            {
                string line;
                while ((line = _reader.ReadLine()) != null)
                {
                    if (line.Length == 0 || line.Length > 262144) continue;
                    var m = Json.Read<Msg>(line);
                    if (m == null || m.t == null) continue;

                    if (m.t == P.LoginOk || m.t == P.LoginErr)
                    {
                        _loginReply = m;
                        _loginDone.Set();
                        continue;
                    }
                    var h = Message;
                    if (h != null) { try { h(m); } catch { } }
                }
            }
            catch (Exception ex) { reason = ex.Message; }

            if (Interlocked.Exchange(ref _closed, 1) == 0)
            {
                var h = Closed;
                if (h != null) { try { h(reason); } catch { } }
            }
        }

        public void Send(Msg m)
        {
            var w = _writer;
            if (w == null) return;
            try
            {
                lock (_wlock) { w.WriteLine(Json.Write(m)); w.Flush(); }
            }
            catch { }
        }

        public void Close()
        {
            try { if (_tcp != null) _tcp.Close(); } catch { }
        }

        public void Dispose()
        {
            Close();
            try { _loginDone.Dispose(); } catch { }
        }
    }
}
