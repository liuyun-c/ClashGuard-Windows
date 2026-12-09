using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace ClashGuard
{
    /// <summary>What a migration backup holds.</summary>
    sealed class BackupContent
    {
        public string App = "", Created = "";
        public string Profile = "";                              // the Clash Verge profile in use (nodes and residentials)
        public List<string> DirectApps = new List<string>();      // the direct programs (paths)
        public string Plans = "";                                 // residential-expiry.txt: expiry dates and quotas
        public List<string> ConfirmedIps = new List<string>();    // Claude 闸门's confirmed exit IPs

        /// <summary>The profile read as ClashGuard reads one (Problem set when it is not one of ours).</summary>
        public ProfileEditor Editor() { return new ProfileEditor("backup.yaml", new UTF8Encoding(false).GetBytes(Profile ?? "")); }
    }

    /// <summary>
    /// 换机迁移: everything 管理节点 and the overview keep (the profile with the nodes, the direct
    /// programs, the residentials' dates and quotas, the confirmed exit IPs) in one file, encrypted
    /// with a password (PBKDF2-SHA256 → AES-256-CBC, then HMAC-SHA256 over it all). The setup wizard
    /// of another PC takes it in at step 3 (节点信息) instead of the share links.
    /// File: "CGBK", version 1, iterations (int32), salt (16), IV (16), ciphertext, HMAC (32).
    /// </summary>
    static class Backup
    {
        public const string Extension = ".cgbackup";
        public const int MinPassword = 8;
        static readonly byte[] Magic = Encoding.ASCII.GetBytes("CGBK");
        const byte Version = 1;
        const int Iterations = 200000;

        public static byte[] Encrypt(byte[] plain, string password)
        {
            byte[] salt = Random(16), iv = Random(16);
            byte[] enc, mac;
            Keys(password, salt, Iterations, out enc, out mac);
            byte[] cipher;
            using (var aes = new AesCryptoServiceProvider { Key = enc, IV = iv, Mode = CipherMode.CBC, Padding = PaddingMode.PKCS7 })
            using (ICryptoTransform t = aes.CreateEncryptor())
                cipher = t.TransformFinalBlock(plain, 0, plain.Length);
            var ms = new MemoryStream();
            ms.Write(Magic, 0, Magic.Length);
            ms.WriteByte(Version);
            ms.Write(BitConverter.GetBytes(Iterations), 0, 4);
            ms.Write(salt, 0, salt.Length);
            ms.Write(iv, 0, iv.Length);
            ms.Write(cipher, 0, cipher.Length);
            byte[] head = ms.ToArray();
            using (var h = new HMACSHA256(mac)) ms.Write(h.ComputeHash(head), 0, 32);
            return ms.ToArray();
        }

        /// <summary>The plain bytes; throws <see cref="InvalidDataException"/> with a message for the user.</summary>
        public static byte[] Decrypt(byte[] data, string password)
        {
            int head = Magic.Length + 1 + 4 + 16 + 16;
            if (data == null || data.Length < head + 16 + 32 || !data.Take(Magic.Length).SequenceEqual(Magic))
                throw new InvalidDataException(L.T("不是 ClashGuard 的迁移文件。", "This is not a ClashGuard migration file."));
            if (data[Magic.Length] != Version)
                throw new InvalidDataException(L.T("迁移文件来自更新的 ClashGuard 版本，请先更新本机的 ClashGuard。", "The migration file comes from a newer ClashGuard; update ClashGuard on this PC first."));
            int iterations = BitConverter.ToInt32(data, Magic.Length + 1);
            if (iterations < 10000 || iterations > 10000000) throw new InvalidDataException(L.T("迁移文件已损坏。", "The migration file is damaged."));
            byte[] salt = new byte[16], iv = new byte[16];
            Buffer.BlockCopy(data, Magic.Length + 5, salt, 0, 16);
            Buffer.BlockCopy(data, Magic.Length + 21, iv, 0, 16);
            byte[] enc, mac;
            Keys(password, salt, iterations, out enc, out mac);
            byte[] want;
            using (var h = new HMACSHA256(mac)) want = h.ComputeHash(data, 0, data.Length - 32);
            int diff = 0;
            for (int i = 0; i < 32; i++) diff |= want[i] ^ data[data.Length - 32 + i];
            if (diff != 0) throw new InvalidDataException(L.T("密码不正确，或迁移文件已损坏。", "The password is wrong, or the migration file is damaged."));
            using (var aes = new AesCryptoServiceProvider { Key = enc, IV = iv, Mode = CipherMode.CBC, Padding = PaddingMode.PKCS7 })
            using (ICryptoTransform t = aes.CreateDecryptor())
                return t.TransformFinalBlock(data, head, data.Length - head - 32);
        }

        static void Keys(string password, byte[] salt, int iterations, out byte[] enc, out byte[] mac)
        {
            using (var kdf = new Rfc2898DeriveBytes(Encoding.UTF8.GetBytes(password ?? ""), salt, iterations, HashAlgorithmName.SHA256))
            {
                byte[] k = kdf.GetBytes(64);
                enc = k.Take(32).ToArray();
                mac = k.Skip(32).ToArray();
            }
        }

        static byte[] Random(int n)
        {
            var b = new byte[n];
            using (var r = RandomNumberGenerator.Create()) r.GetBytes(b);
            return b;
        }

        public static byte[] Pack(BackupContent c)
        {
            var d = new Dictionary<string, object>
            {
                { "format", "ClashGuard migration 1" },
                { "app", c.App }, { "created", c.Created },
                { "profile", c.Profile ?? "" },
                { "directApps", (c.DirectApps ?? new List<string>()).ToArray() },
                { "plans", c.Plans ?? "" },
                { "confirmedIps", (c.ConfirmedIps ?? new List<string>()).ToArray() },
            };
            return new UTF8Encoding(false).GetBytes(new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Serialize(d));
        }

        public static BackupContent Unpack(byte[] plain)
        {
            var d = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.DeserializeObject(Encoding.UTF8.GetString(plain)) as Dictionary<string, object>;
            object f;
            if (d == null || !d.TryGetValue("format", out f) || !Convert.ToString(f).StartsWith("ClashGuard migration", StringComparison.Ordinal))
                throw new InvalidDataException(L.T("迁移文件的内容无法识别。", "The migration file's content is not recognized."));
            Func<string, string> s = k => { object v; return d.TryGetValue(k, out v) && v != null ? Convert.ToString(v) : ""; };
            Func<string, List<string>> list = k =>
            {
                object v;
                return d.TryGetValue(k, out v) && v is object[] ? ((object[])v).Select(Convert.ToString).Where(x => !string.IsNullOrWhiteSpace(x)).ToList() : new List<string>();
            };
            return new BackupContent
            {
                App = s("app"), Created = s("created"), Profile = s("profile"), Plans = s("plans"),
                DirectApps = list("directApps"), ConfirmedIps = list("confirmedIps"),
            };
        }

        /// <summary>This PC's: the current profile (it must be one ClashGuard can read) and the rest.</summary>
        public static BackupContent Collect()
        {
            string err;
            string path = ProfileEditor.CurrentProfilePath(out err);
            if (path == null || !File.Exists(path)) throw new InvalidOperationException(err ?? L.T("找不到 Clash Verge 当前使用的配置文件", "The profile Clash Verge uses was not found"));
            byte[] bytes = File.ReadAllBytes(path);
            ProfileEditor ed = new ProfileEditor(path, bytes);
            if (ed.Problem != null) throw new InvalidOperationException(L.T("当前配置无法导出：", "The profile in use cannot be exported: ") + ed.Problem);
            bool bom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
            return new BackupContent
            {
                App = App.Version,
                Created = DateTime.Now.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture),
                Profile = new UTF8Encoding(false).GetString(bytes, bom ? 3 : 0, bytes.Length - (bom ? 3 : 0)),
                DirectApps = DirectApps.Read(),
                Plans = Expiry.ExportText(),
                ConfirmedIps = ClaudeGate.ReadConfirmed(),
            };
        }

        /// <summary>A line on what a backup holds ("跳板 2 个，住宅 1 个 · 导出于 …").</summary>
        public static string Summary(BackupContent c)
        {
            ProfileEditor ed = c.Editor();
            string nodes = ed.Problem != null ? L.T("配置无法识别", "the profile is not recognized")
                : L.T("跳板 " + ed.Jumps.Count(j => j.IsProxy && !j.Dead) + " 个，住宅 " + ed.Exits.Count + " 个",
                      L.N("", ed.Jumps.Count(j => j.IsProxy && !j.Dead), "jump", "jumps") + ", " + L.N("", ed.Exits.Count, "residential", "residentials"));
            return nodes + (c.DirectApps.Count > 0 ? L.T("，直连程序 " + c.DirectApps.Count + " 个", ", " + L.N("", c.DirectApps.Count, "direct program", "direct programs")) : "") +
                   (c.Created.Length > 0 ? L.T(" · 导出于 ", " · exported ") + c.Created : "");
        }

        // ------------------------------------------------------------ the steps with the user

        /// <summary>Settings → 导出迁移文件: asks a password and where to save. Returns the path, or null.</summary>
        public static string ExportInteractive(IWin32Window owner)
        {
            BackupContent c;
            try { c = Collect(); }
            catch (Exception e) { Dialog.Show(owner, e.Message, L.T("ClashGuard · 无法导出", "ClashGuard · Cannot export"), MessageBoxButtons.OK, MessageBoxIcon.Warning); return null; }
            string pw = PasswordForm.Ask(owner, L.T("导出迁移文件", "Export a migration file"),
                L.T("迁移文件包含节点和住宅的账号密码，将使用此密码加密。在新电脑上导入时需要输入同一密码。", "The file holds the nodes' and residentials' credentials and is encrypted with this password. The new PC asks for the same password."), true);
            if (pw == null) return null;
            using (var d = new SaveFileDialog
            {
                Title = L.T("保存迁移文件", "Save the migration file"),
                Filter = L.T("ClashGuard 迁移文件", "ClashGuard migration file") + " (*" + Extension + ")|*" + Extension,
                FileName = "ClashGuard-" + DateTime.Now.ToString("yyyyMMdd") + Extension,
                InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                OverwritePrompt = true,
            })
            {
                if (d.ShowDialog(owner) != DialogResult.OK) return null;
                try
                {
                    File.WriteAllBytes(d.FileName, Encrypt(Pack(c), pw));
                    App.Log("migration file exported");
                }
                catch (Exception e) { Dialog.Show(owner, L.T("写入失败：", "Writing failed: ") + e.Message, "ClashGuard", MessageBoxButtons.OK, MessageBoxIcon.Warning); return null; }
                Dialog.Show(owner, L.T("已导出：", "Exported: ") + d.FileName + "\n" + Summary(c) + "\n\n" +
                    L.T("在新电脑上运行部署向导，于第 3 步「节点信息」点击「从迁移文件导入」。此文件包含账号密码（已加密），请妥善保管。", "On the new PC, run the setup wizard and click Import a migration file at step 3 (Nodes). The file holds credentials (encrypted): keep it safe."),
                    L.T("ClashGuard · 迁移文件已导出", "ClashGuard · Migration file exported"), MessageBoxButtons.OK, MessageBoxIcon.Information);
                return d.FileName;
            }
        }

        /// <summary>The wizard's 从迁移文件导入: asks for the file and its password. Null when cancelled.</summary>
        public static BackupContent ImportInteractive(IWin32Window owner)
        {
            string path;
            using (var d = new OpenFileDialog
            {
                Title = L.T("选择迁移文件", "Pick the migration file"),
                Filter = L.T("ClashGuard 迁移文件", "ClashGuard migration file") + " (*" + Extension + ")|*" + Extension,
                InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            })
            {
                if (d.ShowDialog(owner) != DialogResult.OK) return null;
                path = d.FileName;
            }
            byte[] data;
            try { data = File.ReadAllBytes(path); }
            catch (Exception e) { Dialog.Show(owner, e.Message, "ClashGuard", MessageBoxButtons.OK, MessageBoxIcon.Warning); return null; }
            while (true)
            {
                string pw = PasswordForm.Ask(owner, L.T("导入迁移文件", "Import a migration file"), Path.GetFileName(path), false);
                if (pw == null) return null;
                try
                {
                    BackupContent c = Unpack(Decrypt(data, pw));
                    ProfileEditor ed = c.Editor();
                    if (ed.Problem != null) throw new InvalidDataException(L.T("迁移文件中的配置无法识别：", "The profile in the migration file is not recognized: ") + ed.Problem);
                    App.Log("migration file read: " + ed.Exits.Count + " residentials, " + c.DirectApps.Count + " direct apps");
                    return c;
                }
                catch (InvalidDataException e)
                {
                    if (Dialog.Show(owner, e.Message, L.T("ClashGuard · 无法导入", "ClashGuard · Cannot import"), MessageBoxButtons.RetryCancel, MessageBoxIcon.Warning) != DialogResult.Retry) return null;
                }
                catch (Exception e)
                {
                    Dialog.Show(owner, L.T("无法读取迁移文件：", "Cannot read the migration file: ") + e.Message, "ClashGuard", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return null;
                }
            }
        }

        /// <summary>Takes in what this PC keeps outside the profile: the dates and quotas, the confirmed IPs.</summary>
        public static void RestoreData(BackupContent c)
        {
            try { Expiry.ImportText(c.Plans); } catch (Exception e) { App.Log("migration plans: " + e.Message); }
            try { ClaudeGate.ImportConfirmed(c.ConfirmedIps); } catch (Exception e) { App.Log("migration confirmed ips: " + e.Message); }
        }
    }

    /// <summary>A password, typed once (to open) or twice (to set), with the rule and mistakes shown under it.</summary>
    sealed class PasswordForm : Form
    {
        readonly InputBox _a, _b;
        readonly StatusLine _hint;
        readonly bool _twice;

        public string Password { get { return _a.Box.Text; } }

        PasswordForm(string title, string text, bool twice)
        {
            _twice = twice;
            Theme.Window(this);
            Text = "ClashGuard";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            ShowIcon = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            int pad = Ui.Px(24), width = Ui.Px(440), cw = width - pad * 2;
            var body = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, BackColor = Theme.Bg, Padding = new Padding(pad, pad, pad, Ui.Px(12)) };
            body.Controls.Add(new Label { Text = title, Font = Theme.H2, AutoSize = true, ForeColor = Theme.Text, UseMnemonic = false, Margin = Ui.Pad(0, 0, 0, 8) });
            if (!string.IsNullOrEmpty(text)) body.Controls.Add(Ui.Text(text, cw, Theme.Text2, Ui.Pad(0, 0, 0, 12)));
            _a = new InputBox(cw, twice ? L.T("密码（至少 " + Backup.MinPassword + " 位）", "Password (at least " + Backup.MinPassword + " characters)") : L.T("密码", "Password"), Theme.Body) { Margin = Ui.Pad(0, 0, 0, 8) };
            _a.Box.UseSystemPasswordChar = true;
            body.Controls.Add(_a);
            if (twice)
            {
                _b = new InputBox(cw, L.T("再次输入密码", "The password again"), Theme.Body) { Margin = Ui.Pad(0, 0, 0, 8) };
                _b.Box.UseSystemPasswordChar = true;
                body.Controls.Add(_b);
            }
            _hint = new StatusLine(cw) { AutoHide = false, MinHeight = 1, Margin = Padding.Empty };
            _hint.Set(null, "");
            body.Controls.Add(_hint);

            var bar = new Panel { Dock = DockStyle.Bottom, Height = Ui.Px(64), BackColor = Theme.Rail };
            var ok = new FlatButton(L.T("确定", "OK"), ButtonKind.Primary) { MinimumSize = new Size(Ui.Px(84), 0) };
            var cancel = new FlatButton(L.T("取消", "Cancel"), ButtonKind.Secondary) { MinimumSize = new Size(Ui.Px(84), 0) };
            ok.Size = ok.GetPreferredSize(Size.Empty);
            cancel.Size = cancel.GetPreferredSize(Size.Empty);
            cancel.Location = new Point(width - pad - cancel.Width, (bar.Height - cancel.Height) / 2);
            ok.Location = new Point(cancel.Left - Ui.Px(8) - ok.Width, cancel.Top);
            ok.Click += (s, e) => Submit();
            cancel.Click += (s, e) => { DialogResult = DialogResult.Cancel; Close(); };
            bar.Controls.Add(ok);
            bar.Controls.Add(cancel);
            AcceptButton = ok;
            CancelButton = cancel;
            Controls.Add(body);
            Controls.Add(bar);
            int h = body.Padding.Vertical;
            foreach (Control c in body.Controls) h += c.Height + c.Margin.Vertical;
            ClientSize = new Size(width, h + Ui.Px(8) + bar.Height);
        }

        void Submit()
        {
            string a = _a.Box.Text;
            if (_twice && a.Length < Backup.MinPassword) { _hint.Set(Mark.Warn, L.T("密码至少需要 " + Backup.MinPassword + " 位。", "The password needs at least " + Backup.MinPassword + " characters.")); return; }
            if (a.Length == 0) { _hint.Set(Mark.Warn, L.T("请输入密码。", "Type the password.")); return; }
            if (_twice && a != _b.Box.Text) { _hint.Set(Mark.Warn, L.T("两次输入的密码不一致。", "The two passwords differ.")); return; }
            DialogResult = DialogResult.OK;
            Close();
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            Activate();
            _a.Box.Focus();
        }

        /// <summary>The password typed, or null when cancelled.</summary>
        public static string Ask(IWin32Window owner, string title, string text, bool twice)
        {
            using (var f = new PasswordForm(title, text, twice))
            {
                Form of = owner as Form ?? (owner as Control != null ? ((Control)owner).FindForm() : null);
                if (of == null || !of.Visible) { f.StartPosition = FormStartPosition.CenterScreen; f.TopMost = true; f.ShowInTaskbar = true; }
                return f.ShowDialog(of) == DialogResult.OK ? f.Password : null;
            }
        }
    }
}
