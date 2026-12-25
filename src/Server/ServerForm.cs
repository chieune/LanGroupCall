using System;
using System.Drawing;
using System.IO;
using System.Windows.Forms;
using LanGroupCall.Shared;

namespace LanGroupCall.Server
{
    /// <summary>App Server: đúng 2 area — chạy server (log realtime) và quản lý user.</summary>
    public sealed class ServerForm : Form
    {
        readonly LogFile _log;
        readonly UserStore _users;
        readonly ChatStore _chat;

        ServerCore _core;

        readonly Button _start = new Button();
        readonly Label _state = new Label();
        readonly TextBox _logBox = new TextBox();
        readonly ListView _list = new ListView();
        readonly Button _add = new Button();
        readonly Button _edit = new Button();
        readonly Button _del = new Button();
        readonly ToolTip _tip = new ToolTip();
        readonly Timer _ui = new Timer { Interval = 1500 };
        int _ticks;

        public ServerForm()
        {
            _log = new LogFile(AppPaths.File("log.txt"));
            _users = new UserStore(AppPaths.File("server.json"));
            _chat = new ChatStore(AppPaths.File("chat.json"));

            Text = "LanGroupCall — App Server";
            ClientSize = new Size(900, 660);
            MinimumSize = new Size(720, 520);
            StartPosition = FormStartPosition.CenterScreen;
            Font = new Font("Segoe UI", 9F);

            var table = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Padding = new Padding(8) };
            table.RowStyles.Add(new RowStyle(SizeType.Percent, 60F));
            table.RowStyles.Add(new RowStyle(SizeType.Percent, 40F));
            table.Controls.Add(BuildServerBox(), 0, 0);
            table.Controls.Add(BuildUserBox(), 0, 1);
            Controls.Add(table);

            _start.Click += (s, e) => ToggleServer();
            _add.Click += (s, e) => AddUser();
            _edit.Click += (s, e) => EditUser();
            _del.Click += (s, e) => DeleteUser();
            _log.Line += OnLogLine;
            _ui.Tick += (s, e) => OnTick();
            FormClosing += OnClosing;

            _tip.SetToolTip(_start, "Bấm lần nữa để dừng server");
            _log.Write("App Server sẵn sàng. Cấu hình: " + _users.Path + " — log: " + _log.Path);
        }

        GroupBox BuildServerBox()
        {
            var box = new GroupBox { Text = "1. Chạy server", Dock = DockStyle.Fill };

            _logBox.Multiline = true;
            _logBox.ReadOnly = true;
            _logBox.ScrollBars = ScrollBars.Vertical;
            _logBox.Dock = DockStyle.Fill;
            _logBox.BackColor = Color.Black;
            _logBox.ForeColor = Color.Lime;
            _logBox.Font = new Font("Consolas", 9F);
            _logBox.WordWrap = false;

            var top = new Panel { Dock = DockStyle.Top, Height = 46, Padding = new Padding(6, 8, 6, 0) };

            _start.Text = "Bắt đầu";
            _start.Width = 330;
            _start.Height = 32;
            _start.Dock = DockStyle.Left;

            _state.Text = "Đã dừng";
            _state.Dock = DockStyle.Fill;
            _state.TextAlign = ContentAlignment.MiddleLeft;
            _state.Padding = new Padding(12, 0, 0, 0);

            top.Controls.Add(_state);
            top.Controls.Add(_start);

            box.Controls.Add(_logBox);
            box.Controls.Add(top);
            return box;
        }

        GroupBox BuildUserBox()
        {
            var box = new GroupBox { Text = "2. Quản lý user", Dock = DockStyle.Fill };

            _list.Dock = DockStyle.Fill;
            _list.View = View.Details;
            _list.FullRowSelect = true;
            _list.GridLines = true;
            _list.MultiSelect = false;
            _list.HideSelection = false;
            _list.Columns.Add("Tên", 200);
            _list.Columns.Add("Vai trò", 110);
            _list.Columns.Add("Trạng thái", 130);
            _list.Columns.Add("Mật khẩu (plain text)", 200);
            _list.DoubleClick += (s, e) => EditUser();

            var bar = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 42, Padding = new Padding(6, 8, 0, 0) };
            _add.Text = "Thêm";
            _edit.Text = "Sửa";
            _del.Text = "Xóa";
            foreach (var b in new[] { _add, _edit, _del })
            {
                b.Width = 90;
                b.Height = 28;
                bar.Controls.Add(b);
            }
            var hint = new Label
            {
                Text = "Mật khẩu lưu plain text (mạng nội bộ). Sửa user có hiệu lực từ lần đăng nhập sau.",
                AutoSize = true,
                Padding = new Padding(12, 8, 0, 0)
            };
            bar.Controls.Add(hint);

            box.Controls.Add(_list);
            box.Controls.Add(bar);
            return box;
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            Native.KeepAwake();
            RefreshUsers();
            UpdateState();
            _ui.Start();
        }

        void OnTick()
        {
            if (++_ticks % 20 == 0) Native.KeepAwake();   // nhắc lại mỗi 30 s
            RefreshUsers();
            UpdateState();
        }

        void OnClosing(object sender, FormClosingEventArgs e)
        {
            if (_core != null) { try { _core.Stop(); } catch { } _core = null; }
            Native.AllowSleep();
        }

        void ToggleServer()
        {
            if (_core == null || !_core.Running)
            {
                var core = new ServerCore(_users, _chat, _log);
                core.StateChanged += OnCoreStateChanged;
                try { core.Start(); }
                catch (Exception ex)
                {
                    _log.Write("LỖI không mở được cổng: " + ex.Message);
                    MessageBox.Show(this,
                        "Không mở được cổng signaling " + _users.Cfg.signalingPort + " hoặc audio " + _users.Cfg.audioPort + ".\r\n" + ex.Message,
                        "Lỗi khởi động", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return;
                }
                _core = core;
                _start.Text = "LanGroupCall Server (" + Environment.MachineName + ") — cổng " + _users.Cfg.signalingPort;
            }
            else
            {
                _core.Stop();
                _core = null;
                _start.Text = "Bắt đầu";
            }
            RefreshUsers();
            UpdateState();
        }

        void OnCoreStateChanged()
        {
            if (IsDisposed || !IsHandleCreated) return;
            try { BeginInvoke(new Action(() => { RefreshUsers(); UpdateState(); })); } catch { }
        }

        void UpdateState()
        {
            if (_core == null || !_core.Running)
            {
                _state.Text = "Đã dừng";
                _state.ForeColor = Color.DimGray;
                return;
            }
            var next = _core.NextResetAt == default(DateTime) ? "-" : _core.NextResetAt.ToString("dd/MM HH:mm");
            _state.ForeColor = Color.ForestGreen;
            _state.Text = "Đang chạy | " + _core.OnlineCount + " client online | " + _core.CallCount + " cuộc gọi | " +
                          _core.StatsText() + " | reset kế tiếp " + next + " | chat 3 ngày: " + _chat.Count + " tin";
        }

        void RefreshUsers()
        {
            var selected = _list.SelectedItems.Count > 0 ? _list.SelectedItems[0].Text : null;
            UserInfo[] presence = _core != null ? _core.PresenceList() : null;

            _list.BeginUpdate();
            _list.Items.Clear();
            foreach (var u in _users.Cfg.users)
            {
                bool online = false;
                if (presence != null)
                {
                    foreach (var p in presence)
                    {
                        if (string.Equals(p.name, u.name, StringComparison.OrdinalIgnoreCase)) { online = p.online; break; }
                    }
                }
                var it = new ListViewItem(u.name);
                it.SubItems.Add(u.role == UserStore.RoleOperator ? "Operator" : "User");
                it.SubItems.Add(online ? "Online" : "Offline");
                it.SubItems.Add(u.password);
                it.ForeColor = online ? Color.ForestGreen : Color.DimGray;
                if (string.Equals(u.name, selected, StringComparison.OrdinalIgnoreCase)) it.Selected = true;
                _list.Items.Add(it);
            }
            _list.EndUpdate();
        }

        void AddUser()
        {
            using (var f = new UserEditForm(null))
            {
                if (f.ShowDialog(this) != DialogResult.OK) return;
                string err;
                if (!_users.Add(f.Record, out err))
                {
                    MessageBox.Show(this, err, "Không thêm được", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                _log.Write("Thêm user: " + f.Record.name + " (" + f.Record.role + ")");
                RefreshUsers();
            }
        }

        void EditUser()
        {
            if (_list.SelectedItems.Count == 0) { MessageBox.Show(this, "Chọn 1 user để sửa."); return; }
            var oldName = _list.SelectedItems[0].Text;
            var cur = _users.Find(oldName);
            if (cur == null) return;

            using (var f = new UserEditForm(cur))
            {
                if (f.ShowDialog(this) != DialogResult.OK) return;
                string err;
                if (!_users.Update(oldName, f.Record, out err))
                {
                    MessageBox.Show(this, err, "Không sửa được", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                _log.Write("Sửa user: " + oldName + " → " + f.Record.name + " (" + f.Record.role + ")");
                RefreshUsers();
            }
        }

        void DeleteUser()
        {
            if (_list.SelectedItems.Count == 0) { MessageBox.Show(this, "Chọn 1 user để xóa."); return; }
            var name = _list.SelectedItems[0].Text;
            if (MessageBox.Show(this, "Xóa user '" + name + "'?", "Xác nhận", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            if (_users.Remove(name)) _log.Write("Xóa user: " + name);
            RefreshUsers();
        }

        void OnLogLine(string line)
        {
            if (!IsHandleCreated || IsDisposed) return;
            try { BeginInvoke(new Action<string>(AppendLog), line); } catch { }
        }

        void AppendLog(string line)
        {
            if (_logBox.TextLength > 400000) _logBox.Text = _logBox.Text.Substring(_logBox.TextLength - 200000);
            _logBox.AppendText(line + "\r\n");
        }
    }
}
