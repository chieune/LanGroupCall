using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using LanGroupCall.Shared;

namespace LanGroupCall.Client
{
    /// <summary>Màn hình chính: operator gọi/thêm vào cuộc họp, user chờ gọi; chat ẩn mặc định.</summary>
    public sealed class MainForm : Form
    {
        readonly ClientConfig _cfg;
        NetClient _net;
        AudioEngine _audio;

        string _me = "";
        string _role = P.RoleUser;
        string _callId;
        uint _clientId;
        long _token;
        int _audioPort = P.AudioPort;
        readonly HashSet<string> _members = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        readonly List<UserRow> _rows = new List<UserRow>();

        readonly Label _title = new Label();
        readonly Label _notice = new Label();
        readonly Panel _loading = new Panel();
        readonly ProgressBar _bar = new ProgressBar();
        readonly Label _loadingText = new Label();
        readonly Button _btnSettings = new Button();
        readonly Button _btnChat = new Button();
        readonly Button _btnHangup = new Button();
        readonly Panel _userHost = new Panel();
        readonly Panel _chat = new Panel();
        readonly ComboBox _chatTo = new ComboBox();
        readonly RichTextBox _chatLog = new RichTextBox();
        readonly TextBox _chatInput = new TextBox();
        readonly Label _foot = new Label();

        readonly Timer _ui = new Timer { Interval = 500 };
        readonly Timer _connectWatch = new Timer { Interval = P.CallTimeoutMs };
        readonly Timer _ping = new Timer { Interval = 10000 };
        int _ticks;

        public MainForm(ClientConfig cfg, NetClient net, Msg ok)
        {
            _cfg = cfg;
            Text = "LanGroupCall — " + cfg.username;
            ClientSize = new Size(940, 640);
            MinimumSize = new Size(760, 500);
            StartPosition = FormStartPosition.CenterScreen;
            Font = new Font("Segoe UI", 9F);

            BuildUi();

            _ui.Tick += (s, e) => OnUiTick();
            _connectWatch.Tick += (s, e) => OnConnectTimeout();
            _ping.Tick += (s, e) => { if (_net != null) _net.Send(new Msg { t = P.Ping }); };
            FormClosing += OnClosing;

            Hook(net, ok);
        }

        void BuildUi()
        {
            var header = new Panel { Dock = DockStyle.Top, Height = 50, BackColor = Color.FromArgb(245, 246, 248), Padding = new Padding(8) };

            _title.Dock = DockStyle.Left;
            _title.Width = 420;
            _title.TextAlign = ContentAlignment.MiddleLeft;
            _title.Font = new Font("Segoe UI", 11F, FontStyle.Bold);
            _title.Text = "LanGroupCall";

            _btnSettings.Text = "Cài đặt";
            _btnSettings.Width = 86;
            _btnSettings.Height = 30;
            _btnSettings.Dock = DockStyle.Right;
            _btnSettings.Click += (s, e) => OpenSettings();

            _btnChat.Text = "Chat";
            _btnChat.Width = 70;
            _btnChat.Height = 30;
            _btnChat.Dock = DockStyle.Right;
            _btnChat.Click += (s, e) => ToggleChat();

            _btnHangup.Text = "Kết thúc";
            _btnHangup.Width = 90;
            _btnHangup.Height = 30;
            _btnHangup.Dock = DockStyle.Right;
            _btnHangup.Visible = false;
            _btnHangup.Click += (s, e) => Hangup();

            header.Controls.Add(_title);
            header.Controls.Add(_btnSettings);
            header.Controls.Add(_btnChat);
            header.Controls.Add(_btnHangup);

            _foot.Dock = DockStyle.Bottom;
            _foot.Height = 24;
            _foot.TextAlign = ContentAlignment.MiddleLeft;
            _foot.Padding = new Padding(10, 0, 0, 0);
            _foot.ForeColor = Color.DimGray;
            _foot.Text = "Chưa kết nối";

            var content = new Panel { Dock = DockStyle.Fill };

            _notice.Dock = DockStyle.Fill;
            _notice.TextAlign = ContentAlignment.MiddleLeft;
            _notice.Font = new Font("Segoe UI", 9.5F, FontStyle.Bold);
            _notice.Padding = new Padding(10, 0, 0, 0);
            var noticeBar = new Panel { Dock = DockStyle.Top, Height = 30, BackColor = Color.FromArgb(232, 240, 254) };
            noticeBar.Controls.Add(_notice);

            _bar.Style = ProgressBarStyle.Marquee;
            _bar.MarqueeAnimationSpeed = 30;
            _bar.Width = 240;
            _bar.Height = 18;
            _bar.Location = new Point(10, 11);
            _loadingText.AutoSize = true;
            _loadingText.Location = new Point(262, 13);
            _loading.Controls.Add(_bar);
            _loading.Controls.Add(_loadingText);
            _loading.Dock = DockStyle.Top;
            _loading.Height = 40;
            _loading.Visible = false;

            _userHost.Dock = DockStyle.Fill;
            _userHost.AutoScroll = true;
            _userHost.BackColor = Color.White;
            _userHost.SizeChanged += (s, e) => LayoutRows();

            BuildChat();

            content.Controls.Add(_userHost);
            content.Controls.Add(_chat);
            content.Controls.Add(_loading);
            content.Controls.Add(noticeBar);

            Controls.Add(content);
            Controls.Add(header);
            Controls.Add(_foot);
        }

        void BuildChat()
        {
            _chat.Dock = DockStyle.Right;
            _chat.Width = 350;
            _chat.Visible = false;
            _chat.BackColor = Color.FromArgb(250, 250, 250);
            _chat.Padding = new Padding(6);

            _chatTo.Dock = DockStyle.Top;
            _chatTo.DropDownStyle = ComboBoxStyle.DropDownList;
            _chatTo.Height = 26;
            _chatTo.SelectedIndexChanged += (s, e) => RequestHistory();

            _chatLog.Dock = DockStyle.Fill;
            _chatLog.ReadOnly = true;
            _chatLog.BackColor = Color.White;
            _chatLog.BorderStyle = BorderStyle.FixedSingle;
            _chatLog.Font = new Font("Segoe UI", 9F);

            var bottom = new Panel { Dock = DockStyle.Bottom, Height = 58 };
            _chatInput.Multiline = true;
            _chatInput.Dock = DockStyle.Fill;
            _chatInput.ScrollBars = ScrollBars.Vertical;
            _chatInput.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Enter && e.Control) { SendChat(); e.SuppressKeyPress = true; }
            };
            var send = new Button { Text = "Gửi", Dock = DockStyle.Right, Width = 64 };
            send.Click += (s, e) => SendChat();
            bottom.Controls.Add(_chatInput);
            bottom.Controls.Add(send);

            var hint = new Label
            {
                Text = "Ctrl+Enter để gửi  ·  lịch sử 3 ngày",
                Dock = DockStyle.Bottom,
                Height = 18,
                ForeColor = Color.DimGray
            };

            _chat.Controls.Add(_chatLog);
            _chat.Controls.Add(bottom);
            _chat.Controls.Add(_chatTo);
            _chat.Controls.Add(hint);
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            Native.KeepAwake();
            _ui.Start();
            _ping.Start();
        }

        void OnClosing(object sender, FormClosingEventArgs e)
        {
            _ui.Stop();
            _ping.Stop();
            _connectWatch.Stop();
            StopAudio();
            if (_net != null) { try { _net.Dispose(); } catch { } _net = null; }
            Native.AllowSleep();
        }

        // ---------------- Đăng nhập / kết nối lại ----------------

        void Hook(NetClient net, Msg ok)
        {
            if (_net != null) { try { _net.Dispose(); } catch { } }
            _net = net;
            _clientId = (uint)ok.clientId;
            _token = ok.token;
            _audioPort = ok.port > 0 ? ok.port : P.AudioPort;
            _me = ok.name ?? _cfg.username;
            _role = ok.role ?? P.RoleUser;

            net.Message += OnMessage;
            net.Closed += OnClosed;

            Text = "LanGroupCall — " + _me + " (" + (_role == P.RoleOperator ? "Operator" : "User") + ")";
            _title.Text = _me + "  ·  " + (_role == P.RoleOperator ? "Operator" : "User");
            _foot.Text = "Đã kết nối " + _cfg.host + ":" + _cfg.port + "  ·  audio UDP " + _audioPort;
            ApplyUsers(ok.users);
            if (_role == P.RoleOperator) _notice.Text = "Chọn một user đang online rồi bấm Gọi.";
            else _notice.Text = "Đang chờ Operator gọi...";
            RefreshButtons();
        }

        void OnClosed(string reason)
        {
            if (!IsHandleCreated || IsDisposed) return;
            try { BeginInvoke(new Action(() => OnConnectionLost(reason))); } catch { }
        }

        async void OnConnectionLost(string reason)
        {
            if (IsDisposed) return;
            StopAudio();
            _callId = null;
            _members.Clear();
            _btnHangup.Visible = false;
            RefreshButtons();

            _notice.Text = "Mất kết nối: " + reason + " — đang kết nối lại...";
            ShowLoading(true, "Mất kết nối tới " + _cfg.host + " — đang kết nối lại mỗi 3 giây...");

            while (!IsDisposed)
            {
                var cfg = _cfg;
                string err = null;
                Msg ok = null;
                NetClient net = null;
                await Task.Run(() =>
                {
                    net = new NetClient();
                    if (!net.Connect(cfg.host, cfg.port, 3000, out err)) { net.Dispose(); net = null; return; }
                    ok = net.Login(cfg.username, cfg.password, 5000);
                });
                if (IsDisposed) return;

                if (net != null && ok != null && ok.t == P.LoginOk)
                {
                    Hook(net, ok);
                    ShowLoading(false, null);
                    _notice.Text = "Đã kết nối lại hệ thống.";
                    return;
                }
                if (net != null) net.Dispose();
                await Task.Delay(3000);
                if (IsDisposed) return;
                ShowLoading(true, "Đang kết nối lại tới " + _cfg.host + "...");
            }
        }

        void OnMessage(Msg m)
        {
            if (!IsHandleCreated || IsDisposed) return;
            try { BeginInvoke(new Action<Msg>(HandleMessage), m); } catch { }
        }

        void HandleMessage(Msg m)
        {
            switch (m.t)
            {
                case P.Users: ApplyUsers(m.users); break;
                case P.CallStart: OnCallStart(m); break;
                case P.CallAdd: OnCallAdd(m); break;
                case P.CallEnd: OnCallEnd(m); break;
                case P.ChatMsg: OnChatMsg(m); break;
                case P.History: OnHistory(m); break;
                case P.SessionReset:
                    StopAudio();
                    _callId = null;
                    _members.Clear();
                    _btnHangup.Visible = false;
                    RefreshButtons();
                    _notice.Text = m.msg ?? "Phiên đăng nhập đã được reset lúc 07:00.";
                    break;
                case P.Error:
                    _notice.Text = m.msg ?? "Lỗi";
                    break;
            }
        }

        // ---------------- Danh sách user ----------------

        void ApplyUsers(UserInfo[] list)
        {
            _userHost.SuspendLayout();
            foreach (var r in _rows) { _userHost.Controls.Remove(r); r.Dispose(); }
            _rows.Clear();

            if (list != null)
            {
                foreach (var u in list.OrderBy(x => x.role == P.RoleOperator ? 0 : 1).ThenBy(x => x.name))
                {
                    var name = u.name;
                    var row = new UserRow(name, () => CallUser(name));
                    row.SetOnline(u.online);
                    if (_role != P.RoleOperator) row.HideButton();
                    _userHost.Controls.Add(row);
                    _rows.Add(row);
                }
            }
            LayoutRows();
            _userHost.ResumeLayout();

            RefreshChatTargets();
            RefreshButtons();
        }

        void LayoutRows()
        {
            int y = 8;
            int w = Math.Max(280, _userHost.ClientSize.Width - 22);
            foreach (var r in _rows)
            {
                r.Width = w;
                r.Location = new Point(10, y);
                r.LayoutRow();
                y += 40;
            }
        }

        void RefreshButtons()
        {
            if (_role != P.RoleOperator) return;
            foreach (var r in _rows)
            {
                if (!r.Online) { r.SetButton("Gọi", false); continue; }
                if (_callId == null) { r.SetButton("Gọi", true); continue; }
                if (_members.Contains(r.User)) r.SetButton("Đang trong cuộc họp", false);
                else r.SetButton("Thêm vào cuộc họp", true);
            }
        }

        // ---------------- Cuộc gọi ----------------

        void CallUser(string name)
        {
            if (_net == null) return;
            if (_role != P.RoleOperator) return;
            if (_callId != null) return;
            if (!CheckAudioDevices()) return;

            ShowLoading(true, "Đang kết nối cuộc gọi tới " + name + "...");
            _notice.Text = "Đang gọi " + name + "...";
            _connectWatch.Stop();
            _connectWatch.Start();
            _net.Send(new Msg { t = P.Call, to = name });
        }

        bool CheckAudioDevices()
        {
            if (_cfg.HasAudioDevices) return true;
            MessageBox.Show(this,
                "Chưa chọn thiết bị micro/loa.\r\nVào Cài đặt để chọn thiết bị trước khi gọi.",
                "Thiếu thiết bị âm thanh", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }

        void OnConnectTimeout()
        {
            _connectWatch.Stop();
            if (_callId != null) return;
            ShowLoading(false, null);
            if (_net != null) _net.Send(new Msg { t = P.Hangup });
            _notice.Text = "Không kết nối được trong 0,5 giây.";
            MessageBox.Show(this,
                "Kết nối cuộc gọi quá 0,5 giây.\r\nKiểm tra mạng LAN và thiết bị âm thanh trong Cài đặt.",
                "Không kết nối được", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            RefreshButtons();
        }

        void OnCallStart(Msg m)
        {
            _connectWatch.Stop();
            _callId = m.callId;
            _members.Clear();
            if (m.members != null) foreach (var n in m.members) _members.Add(n);

            ShowLoading(true, "Đang kết nối cuộc gọi...");
            Refresh();                                       // vẽ hiệu ứng loading trước khi mở thiết bị âm thanh
            if (!StartAudio()) { ShowLoading(false, null); return; }

            ShowLoading(false, null);
            OpenChat(true);

            var others = string.Join(", ", _members.Where(x => !string.Equals(x, _me, StringComparison.OrdinalIgnoreCase)).ToArray());
            _notice.Text = _role == P.RoleOperator
                ? "Đang trong cuộc gọi: " + others
                : "Đang trong cuộc gọi với Operator " + (m.from ?? "?");
            _btnHangup.Visible = _role == P.RoleOperator;
            RefreshButtons();
            SelectChatTarget(P.Group);
        }

        void OnCallAdd(Msg m)
        {
            if (_callId != null && m.callId != _callId) return;
            if (_callId == null)
            {
                _callId = m.callId;                         // user vừa được thêm vào cuộc họp
                _btnHangup.Visible = _role == P.RoleOperator;
            }
            _members.Clear();
            if (m.members != null) foreach (var n in m.members) _members.Add(n);

            if (m.reason == "left")
            {
                _notice.Text = (m.name ?? "?") + " đã rời cuộc gọi";
            }
            else
            {
                var who = string.Equals(m.name, _me, StringComparison.OrdinalIgnoreCase) ? "Bạn" : (m.name ?? "?");
                _notice.Text = who + " đã được thêm vào cuộc họp";
                if (_audio == null) { StartAudio(); OpenChat(true); }
            }
            RefreshButtons();
        }

        void OnCallEnd(Msg m)
        {
            StopAudio();
            _callId = null;
            _members.Clear();
            _btnHangup.Visible = false;
            _notice.Text = "Cuộc gọi đã kết thúc" + (string.IsNullOrEmpty(m.reason) ? "." : " (" + m.reason + ")");
            RefreshButtons();
        }

        void Hangup()
        {
            if (_net != null) _net.Send(new Msg { t = P.Hangup });
        }

        bool StartAudio()
        {
            StopAudio();
            if (!_cfg.HasAudioDevices)
            {
                MessageBox.Show(this,
                    "Chưa chọn thiết bị micro/loa — bạn sẽ không nghe/nói được.\r\nVào Cài đặt để chọn thiết bị.",
                    "Thiếu thiết bị âm thanh", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return true;   // vẫn vào cuộc gọi, chỉ không có audio
            }

            var eng = new AudioEngine();
            string err;
            if (!eng.Start(_cfg.host, _audioPort, _clientId, _token, _cfg.micDeviceId, _cfg.speakerDeviceId, _cfg.sensitivity, _cfg.dnr, out err))
            {
                eng.Dispose();
                MessageBox.Show(this, err + "\r\nVào Cài đặt kiểm tra lại thiết bị âm thanh.", "Lỗi âm thanh", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return true;   // vẫn ở trong cuộc gọi để còn nghe thông báo
            }
            if (eng.Warning != null)
                MessageBox.Show(this, eng.Warning, "Cảnh báo âm thanh", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            _audio = eng;
            return true;
        }

        void StopAudio()
        {
            if (_audio != null) { try { _audio.Dispose(); } catch { } _audio = null; }
        }

        // ---------------- Chat ----------------

        void ToggleChat() { OpenChat(!_chat.Visible); }

        void OpenChat(bool open)
        {
            _chat.Visible = open;
            _btnChat.Text = open ? "Ẩn chat" : "Chat";
            if (open) RequestHistory();
        }

        void RefreshChatTargets()
        {
            var cur = CurrentChatTo();
            _chatTo.Items.Clear();
            _chatTo.Items.Add("Nhóm (tất cả)");
            foreach (var r in _rows) _chatTo.Items.Add(r.User);

            int idx = 0;
            if (cur != P.Group)
            {
                for (int i = 1; i < _chatTo.Items.Count; i++)
                {
                    if (string.Equals((string)_chatTo.Items[i], cur, StringComparison.OrdinalIgnoreCase)) { idx = i; break; }
                }
            }
            if (_chatTo.Items.Count > 0) _chatTo.SelectedIndex = idx;
        }

        void SelectChatTarget(string to)
        {
            if (to == P.Group) { _chatTo.SelectedIndex = 0; return; }
            for (int i = 1; i < _chatTo.Items.Count; i++)
            {
                if (string.Equals((string)_chatTo.Items[i], to, StringComparison.OrdinalIgnoreCase)) { _chatTo.SelectedIndex = i; return; }
            }
        }

        string CurrentChatTo()
        {
            if (_chatTo.SelectedIndex <= 0) return P.Group;
            var s = _chatTo.SelectedItem as string;
            return string.IsNullOrEmpty(s) ? P.Group : s;
        }

        void RequestHistory()
        {
            if (_net == null) return;
            _net.Send(new Msg { t = P.HistoryReq, to = CurrentChatTo() });
        }

        void SendChat()
        {
            if (_net == null) return;
            var text = _chatInput.Text.Trim();
            if (text.Length == 0) return;
            _net.Send(new Msg { t = P.ChatSend, to = CurrentChatTo(), text = text });
            _chatInput.Clear();
            _chatInput.Focus();
        }

        void OnChatMsg(Msg m)
        {
            var to = m.to ?? P.Group;
            var cur = CurrentChatTo();
            if (to == P.Group)
            {
                if (cur != P.Group) return;
            }
            else
            {
                bool mine = string.Equals(m.from, _me, StringComparison.OrdinalIgnoreCase);
                bool forMe = string.Equals(to, _me, StringComparison.OrdinalIgnoreCase);
                if (!mine && !forMe) return;
                var other = mine ? to : m.from;
                if (!string.Equals(other, cur, StringComparison.OrdinalIgnoreCase)) return;
            }
            AppendLine(new ChatItem { from = m.from, to = to, text = m.text, ts = m.ts });
        }

        void OnHistory(Msg m)
        {
            if ((m.to ?? P.Group) != CurrentChatTo()) return;
            _chatLog.Clear();
            if (m.items != null) foreach (var it in m.items) AppendLine(it);
        }

        void AppendLine(ChatItem it)
        {
            var time = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(it.ts).ToLocalTime().ToString("HH:mm:ss");
            _chatLog.SelectionStart = _chatLog.TextLength;
            _chatLog.SelectionColor = string.Equals(it.from, _me, StringComparison.OrdinalIgnoreCase) ? Color.SteelBlue : Color.Black;
            _chatLog.AppendText(time + "  " + it.from + ": " + it.text + "\n");
            _chatLog.SelectionStart = _chatLog.TextLength;
            _chatLog.ScrollToCaret();
        }

        // ---------------- Khác ----------------

        void OpenSettings()
        {
            using (var f = new SettingsForm(_cfg))
            {
                if (f.ShowDialog(this) != DialogResult.OK) return;
                _cfg.Save();
                if (_audio != null) { _audio.SetSensitivity(_cfg.sensitivity); _audio.SetDnr(_cfg.dnr); }
                if (_net != null) _net.Send(new Msg { t = P.Settings, mic = _cfg.micDevice, speaker = _cfg.speakerDevice });
                UpdateFoot();
            }
        }

        void ShowLoading(bool on, string text)
        {
            _loading.Visible = on;
            if (on)
            {
                _bar.Style = ProgressBarStyle.Marquee;
                _bar.MarqueeAnimationSpeed = 30;
                _loadingText.Text = text ?? "";
            }
        }

        void OnUiTick()
        {
            _ticks++;
            if (_ticks % 60 == 0) Native.KeepAwake();
            if (_ticks % 4 == 0) UpdateFoot();
        }

        void UpdateFoot()
        {
            var s = _net == null
                ? "Chưa kết nối"
                : "Đã kết nối " + _cfg.host + ":" + _cfg.port + "  ·  audio UDP " + _audioPort;
            var a = _audio;
            if (a != null) s += "  ·  mic " + a.Level + "%  ·  gửi " + a.Sent + " / nhận " + a.Received + " gói";
            _foot.Text = s;
        }
    }

    /// <summary>Một dòng user: chấm online/offline + tên + nút Gọi / Thêm vào cuộc họp.</summary>
    sealed class UserRow : Panel
    {
        readonly Label _dot = new Label();
        readonly Label _name = new Label();
        public readonly Button Btn = new Button();
        public readonly string User;

        public bool Online { get; private set; }

        public UserRow(string name, Action onCall)
        {
            User = name;
            Height = 36;
            BackColor = Color.White;
            BorderStyle = BorderStyle.FixedSingle;

            _dot.AutoSize = false;
            _dot.Width = 18;
            _dot.Height = 18;
            _dot.Location = new Point(8, 9);
            _dot.Text = "●";
            _dot.ForeColor = Color.Gray;

            _name.AutoSize = true;
            _name.Location = new Point(30, 9);
            _name.Font = new Font("Segoe UI", 10F);
            _name.Text = name;

            Btn.Width = 200;
            Btn.Height = 26;
            Btn.Text = "Gọi";
            Btn.Click += (s, e) => onCall();

            Controls.Add(_dot);
            Controls.Add(_name);
            Controls.Add(Btn);
        }

        public void SetOnline(bool online)
        {
            Online = online;
            _dot.ForeColor = online ? Color.LimeGreen : Color.Gray;
            _name.ForeColor = online ? Color.Black : Color.DimGray;
        }

        public void SetButton(string text, bool enabled)
        {
            Btn.Text = text;
            Btn.Enabled = enabled;
        }

        public void HideButton() { Btn.Visible = false; }

        public void LayoutRow() { Btn.Left = ClientSize.Width - Btn.Width - 8; Btn.Top = 4; }
    }
}
