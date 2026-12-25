using System;
using System.Drawing;
using System.Windows.Forms;
using LanGroupCall.Shared;

namespace LanGroupCall.Client
{
    /// <summary>Cài đặt: chọn thiết bị, test mic/loa, độ nhạy, DNR. Lưu/Hủy luôn ở đáy.</summary>
    public sealed class SettingsForm : Form
    {
        readonly ClientConfig _cfg;

        readonly ComboBox _mic = new ComboBox();
        readonly ComboBox _spk = new ComboBox();
        readonly Button _rescan = new Button();
        readonly Button _testMic = new Button();
        readonly Button _testSpk = new Button();
        readonly ProgressBar _level = new ProgressBar();
        readonly TrackBar _sens = new TrackBar();
        readonly Label _sensVal = new Label();
        readonly CheckBox _dnr = new CheckBox();
        readonly Label _hint = new Label();

        AudioIo.Capture _test;
        Timer _testTimer;
        bool _inTest;

        public SettingsForm(ClientConfig cfg)
        {
            _cfg = cfg;
            Text = "Cài đặt";
            ClientSize = new Size(540, 372);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterParent;
            MaximizeBox = false;
            MinimizeBox = false;
            Font = new Font("Segoe UI", 9F);

            Controls.Add(new Label { Text = "Thiết bị thu (micro)", Location = new Point(14, 16), AutoSize = true });
            _mic.Location = new Point(14, 36);
            _mic.Width = 380;
            _mic.DropDownStyle = ComboBoxStyle.DropDownList;

            Controls.Add(new Label { Text = "Thiết bị phát (loa)", Location = new Point(14, 70), AutoSize = true });
            _spk.Location = new Point(14, 90);
            _spk.Width = 380;
            _spk.DropDownStyle = ComboBoxStyle.DropDownList;

            _rescan.Text = "Quét lại";
            _rescan.Location = new Point(406, 36);
            _rescan.Width = 116;
            _rescan.Height = 26;
            _rescan.Click += (s, e) => { StopTest(); LoadDevices(); };

            _testSpk.Text = "Test loa";
            _testSpk.Location = new Point(406, 90);
            _testSpk.Width = 116;
            _testSpk.Height = 26;
            _testSpk.Click += (s, e) => TestSpeaker();

            _testMic.Text = "Test mic";
            _testMic.Location = new Point(14, 128);
            _testMic.Width = 116;
            _testMic.Height = 26;
            _testMic.Click += (s, e) => TestMicrophone();

            _level.Location = new Point(146, 132);
            _level.Width = 248;
            _level.Height = 18;
            _level.Minimum = 0;
            _level.Maximum = 100;

            Controls.Add(new Label { Text = "Độ nhạy micro", Location = new Point(14, 172), AutoSize = true });
            _sens.Location = new Point(14, 192);
            _sens.Width = 380;
            _sens.Minimum = 0;
            _sens.Maximum = 100;
            _sens.TickFrequency = 10;
            _sens.Value = Math.Max(0, Math.Min(100, cfg.sensitivity));
            _sens.ValueChanged += (s, e) => _sensVal.Text = _sens.Value + "%  (cao = nhạy hơn)";

            _sensVal.Text = _sens.Value + "%  (cao = nhạy hơn)";
            _sensVal.Location = new Point(406, 200);
            _sensVal.AutoSize = true;

            _dnr.Text = "Khử nhiễu (DNR)";
            _dnr.Location = new Point(14, 246);
            _dnr.AutoSize = true;
            _dnr.Checked = cfg.dnr;

            _hint.Text = "Nếu không thấy thiết bị: cắm lại micro/loa rồi bấm Quét lại.";
            _hint.Location = new Point(14, 274);
            _hint.AutoSize = true;
            _hint.ForeColor = Color.DimGray;

            var bar = new Panel { Dock = DockStyle.Bottom, Height = 52, Padding = new Padding(0, 10, 14, 10) };
            var ok = new Button { Text = "Lưu", Dock = DockStyle.Right, Width = 96, DialogResult = DialogResult.OK };
            var cancel = new Button { Text = "Hủy", Dock = DockStyle.Right, Width = 96, DialogResult = DialogResult.Cancel };
            cancel.Margin = new Padding(8);
            bar.Controls.Add(ok);
            bar.Controls.Add(cancel);
            Controls.Add(bar);

            Controls.AddRange(new Control[] { _mic, _spk, _rescan, _testSpk, _testMic, _level, _sens, _sensVal, _dnr, _hint });

            AcceptButton = null;
            CancelButton = cancel;
            LoadDevices();

            ok.Click += (s, e) =>
            {
                var mic = _mic.SelectedItem as AudioDevice;
                var spk = _spk.SelectedItem as AudioDevice;
                if (mic == null || spk == null)
                {
                    DialogResult = DialogResult.None;
                    MessageBox.Show(this, "Phải chọn đủ micro và loa (hoặc bấm Quét lại nếu chưa thấy thiết bị).",
                        "Thiếu thiết bị", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                _cfg.micDeviceId = mic.Id;
                _cfg.micDevice = mic.Name;
                _cfg.speakerDeviceId = spk.Id;
                _cfg.speakerDevice = spk.Name;
                _cfg.sensitivity = _sens.Value;
                _cfg.dnr = _dnr.Checked;
            };

            FormClosed += (s, e) => StopTest();
        }

        void LoadDevices()
        {
            _mic.Items.Clear();
            _spk.Items.Clear();
            foreach (var d in AudioIo.Inputs()) _mic.Items.Add(d);
            foreach (var d in AudioIo.Outputs()) _spk.Items.Add(d);

            SelectDevice(_mic, _cfg.micDeviceId, _cfg.micDevice);
            SelectDevice(_spk, _cfg.speakerDeviceId, _cfg.speakerDevice);

            if (_mic.Items.Count == 0 || _spk.Items.Count == 0)
            {
                _hint.Text = "Không tìm thấy thiết bị âm thanh. Kiểm tra micro/loa rồi bấm Quét lại.";
                _hint.ForeColor = Color.Firebrick;
            }
            else
            {
                _hint.Text = "Nếu không thấy thiết bị: cắm lại micro/loa rồi bấm Quét lại.";
                _hint.ForeColor = Color.DimGray;
            }
        }

        static void SelectDevice(ComboBox cb, int id, string name)
        {
            for (int i = 0; i < cb.Items.Count; i++)
            {
                var d = (AudioDevice)cb.Items[i];
                if (!string.IsNullOrEmpty(name) && d.Name == name) { cb.SelectedIndex = i; return; }
            }
            for (int i = 0; i < cb.Items.Count; i++)
            {
                var d = (AudioDevice)cb.Items[i];
                if (d.Id == id) { cb.SelectedIndex = i; return; }
            }
            if (cb.Items.Count > 0) cb.SelectedIndex = 0;
        }

        void TestSpeaker()
        {
            var spk = _spk.SelectedItem as AudioDevice;
            if (spk == null) { MessageBox.Show(this, "Chưa chọn loa."); return; }
            try { AudioIo.PlayTone(spk.Id, 800); }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "Không phát được", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        }

        void TestMicrophone()
        {
            if (_inTest) { StopTest(); return; }
            var mic = _mic.SelectedItem as AudioDevice;
            if (mic == null) { MessageBox.Show(this, "Chưa chọn micro."); return; }

            try
            {
                _test = new AudioIo.Capture();
                _test.Frame += OnTestFrame;
                _test.Start(mic.Id);
            }
            catch (Exception ex)
            {
                StopTest();
                MessageBox.Show(this, "Không mở được micro: " + ex.Message, "Lỗi", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            _inTest = true;
            _testMic.Text = "Dừng test";
            _testTimer = new Timer { Interval = 3000 };
            _testTimer.Tick += (s, e) => StopTest();
            _testTimer.Start();
        }

        void OnTestFrame(short[] pcm)
        {
            int lvl = AudioIo.Level(pcm);
            if (!IsHandleCreated || IsDisposed) return;
            try { BeginInvoke(new Action(() => { if (_inTest) _level.Value = Math.Min(100, lvl); })); } catch { }
        }

        void StopTest()
        {
            _inTest = false;
            if (_testTimer != null) { try { _testTimer.Stop(); _testTimer.Dispose(); } catch { } _testTimer = null; }
            if (_test != null)
            {
                try { _test.Frame -= OnTestFrame; _test.Dispose(); } catch { }
                _test = null;
            }
            _testMic.Text = "Test mic";
            _level.Value = 0;
        }
    }
}
