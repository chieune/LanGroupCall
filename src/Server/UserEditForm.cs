using System;
using System.Drawing;
using System.Windows.Forms;

namespace LanGroupCall.Server
{
    /// <summary>Hộp thoại thêm/sửa user (3 field).</summary>
    public sealed class UserEditForm : Form
    {
        readonly TextBox _name = new TextBox();
        readonly TextBox _pass = new TextBox();
        readonly ComboBox _role = new ComboBox();

        public UserRecord Record { get; private set; }

        public UserEditForm(UserRecord existing)
        {
            Record = new UserRecord();

            Text = existing == null ? "Thêm user" : "Sửa user";
            ClientSize = new Size(360, 190);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterParent;
            MaximizeBox = false;
            MinimizeBox = false;
            Font = new Font("Segoe UI", 9F);

            var lbl1 = new Label { Text = "Tên đăng nhập", Location = new Point(14, 18), AutoSize = true };
            _name.Location = new Point(140, 15);
            _name.Width = 200;

            var lbl2 = new Label { Text = "Mật khẩu", Location = new Point(14, 58), AutoSize = true };
            _pass.Location = new Point(140, 55);
            _pass.Width = 200;

            var lbl3 = new Label { Text = "Vai trò", Location = new Point(14, 98), AutoSize = true };
            _role.Location = new Point(140, 95);
            _role.Width = 200;
            _role.DropDownStyle = ComboBoxStyle.DropDownList;
            _role.Items.Add("Operator");
            _role.Items.Add("User");

            var ok = new Button { Text = "Lưu", DialogResult = DialogResult.OK, Location = new Point(170, 140), Width = 80 };
            var cancel = new Button { Text = "Hủy", DialogResult = DialogResult.Cancel, Location = new Point(260, 140), Width = 80 };
            AcceptButton = ok;
            CancelButton = cancel;

            Controls.AddRange(new Control[] { lbl1, _name, lbl2, _pass, lbl3, _role, ok, cancel });

            if (existing != null)
            {
                _name.Text = existing.name;
                _pass.Text = existing.password;
                _role.SelectedIndex = existing.role == UserStore.RoleOperator ? 0 : 1;
            }
            else
            {
                _role.SelectedIndex = 1;
            }

            ok.Click += (s, e) =>
            {
                if (string.IsNullOrWhiteSpace(_name.Text) || string.IsNullOrEmpty(_pass.Text))
                {
                    DialogResult = DialogResult.None;
                    MessageBox.Show(this, "Tên và mật khẩu không được trống.", "Thiếu thông tin");
                    return;
                }
                Record.name = _name.Text.Trim();
                Record.password = _pass.Text;
                Record.role = _role.SelectedIndex == 0 ? UserStore.RoleOperator : UserStore.RoleUser;
            };
        }
    }
}
