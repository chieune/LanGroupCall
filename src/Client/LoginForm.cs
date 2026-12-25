using System;
using System.Drawing;
using System.Threading.Tasks;
using System.Windows.Forms;
using LanGroupCall.Shared;

namespace LanGroupCall.Client
{
    /// <summary>Đăng nhập: nhớ username/password/IP/port trong client.json, tự đăng nhập khi mở lại.</summary>
    public sealed class LoginForm : Form
    {
        readonly ClientConfig _cfg;

        readonly TextBox _user = new TextBox();
        readonly TextBox _pass = new TextBox();
        readonly TextBox _host = new TextBox();
        readonly TextBox _port = new TextBox();
        readonly Button _login = new Button();
        readonly ProgressBar _bar = new ProgressBar();
        readonly Label _loading = new Label();

        bool _busy;

        public LoginForm()
        {
            _cfg = ClientConfig.Load();

            Text = "LanGroupCall — Đăng nhập";
            ClientSize = new Size(430, 330);
            FormBorderStyle = FormBorderStyle.FixedSingle;
            StartPosition = FormStartPosition.CenterScreen;
            MaximizeBox = false;
            Font = new Font("Segoe UI", 9F);

            var title = new Label
            {
                Text = "LanGroupCall",
                Location = new Point(18, 16),
                AutoSize = true,
                Font = new Font("Segoe UI", 16F, FontStyle.Bold)
            };
            var sub = new Label
            {
                Text = "Gọi nhóm trong mạng LAN",
                Location = new Point(21, 52),
                AutoSize = true,
                ForeColor = Color.DimGray
            };

            Controls.Add(new Label { Text = "Tên đăng nhập", Location = new Point(18, 88), AutoSize = true });
            _user.Location = new Point(150, 85);
            _user.Width = 250;

            Controls.Add(new Label { Text = "Mật khẩu", Location = new Point(18, 124), AutoSize = true });
            _pass.Location = new Point(150, 121);
            _pass.Width = 250;
            _pass.UseSystemPasswordChar = true;

            Controls.Add(new Label { Text = "IP server", Location = new Point(18, 160), AutoSize = true });
            _host.Location = new Point(150, 157);
            _host.Width = 250;

            Controls.Add(new Label { Text = "Cổng", Location = new Point(18, 196), AutoSize = true });
            _port.Location = new Point(150, 193);
            _port.Width = 250;

            _login.Text = "Đăng nhập";
            _login.Location = new Point(150, 236);
            _login.Width = 250;
            _login.Height = 34;
            _login.Click += (s, e) => DoLogin();

            _bar.Style = ProgressBarStyle.Marquee;
            _bar.MarqueeAnimationSpeed = 30;
            _bar.Location = new Point(18, 282);
            _bar.Width = 382;
            _bar.Height = 16;
            _bar.Visible = false;

            _loading.Location = new Point(18, 302);
            _loading.AutoSize = true;
            _loading.ForeColor = Color.DimGray;
            _loading.Visible = false;

            Controls.AddRange(new Control[] { title, sub, _user, _pass, _host, _port, _login, _bar, _loading });
            AcceptButton = _login;

            _user.Text = _cfg.username;
            _pass.Text = _cfg.password;
            _host.Text = _cfg.host;
            _port.Text = _cfg.port.ToString();
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            Native.KeepAwake();
            if (_cfg.HasLogin) BeginInvoke(new Action(DoLogin));   // đăng nhập lại tự động
        }

        ClientConfig ReadForm(out string err)
        {
            err = null;
            var cfg = new ClientConfig
            {
                username = _user.Text.Trim(),
                password = _pass.Text,
                host = _host.Text.Trim(),
                micDeviceId = _cfg.micDeviceId,
                micDevice = _cfg.micDevice,
                speakerDeviceId = _cfg.speakerDeviceId,
                speakerDevice = _cfg.speakerDevice,
                sensitivity = _cfg.sensitivity,
                dnr = _cfg.dnr
            };
            int port;
            if (!int.TryParse(_port.Text.Trim(), out port) || port < 1 || port > 65535)
            {
                err = "Cổng phải là số từ 1 đến 65535 (mặc định 47700).";
                return null;
            }
            cfg.port = port;
            if (cfg.username.Length == 0) { err = "Chưa nhập tên đăng nhập."; return null; }
            if (cfg.password.Length == 0) { err = "Chưa nhập mật khẩu."; return null; }
            if (cfg.host.Length == 0) { err = "Chưa nhập IP server."; return null; }
            return cfg;
        }

        async void DoLogin()
        {
            if (_busy) return;
            string err;
            var cfg = ReadForm(out err);
            if (cfg == null)
            {
                MessageBox.Show(this, err, "Thiếu thông tin", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            cfg.Save();

            SetBusy(true, "Đang đăng nhập vào hệ thống IP:" + cfg.host);
            Msg ok = null;
            NetClient net = null;
            await Task.Run(() =>
            {
                net = new NetClient();
                if (!net.Connect(cfg.host, cfg.port, 3000, out err)) { net.Dispose(); net = null; return; }
                ok = net.Login(cfg.username, cfg.password, 5000);
            });
            if (IsDisposed) return;

            if (net == null || ok == null || ok.t == P.LoginErr)
            {
                var msg = err ?? (ok != null ? (ok.msg ?? "Đăng nhập thất bại") : "Không nhận được phản hồi từ server");
                if (net != null) net.Dispose();
                SetBusy(false, null);
                MessageBox.Show(this, msg, "Đăng nhập thất bại", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            SetBusy(false, null);
            Hide();
            using (var main = new MainForm(cfg, net, ok)) main.ShowDialog();
            Close();
        }

        void SetBusy(bool busy, string text)
        {
            _busy = busy;
            _user.Enabled = _pass.Enabled = _host.Enabled = _port.Enabled = _login.Enabled = !busy;
            _bar.Visible = busy;
            _loading.Visible = busy;
            _loading.Text = text ?? "";
            _login.Text = busy ? "Đang đăng nhập..." : "Đăng nhập";
        }
    }
}
