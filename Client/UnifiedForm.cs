using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;
using RemoteTool.Common;
using RemoteTool.Controlled;
using RemoteTool.Controller;

namespace RemoteTool.ClientUI
{
    // Compact main form: relay + ID/code (being controlled) + connect (controlling others).
    // Supports multiple simultaneous connections (分屏): each "连接" opens a separate
    // remote window. The remote desktop / file management window pops up on connect.
    internal class UnifiedForm : Form
    {
        private const int W = 504;
        private const int H_TOP = 44;
        private const int H_ID = 90;

        // ---- relay + controlled (being controlled) ----
        private readonly TextBox _relayBox;
        private readonly Button _onlineBtn;
        private readonly Label _idLabel;
        private readonly TextBox _codeBox;       // verification code (editable)
        private readonly Button _refreshCodeBtn;
        private readonly Label _controlledStatus;
        private ControlledCore _controlled;
        private bool _controlledRunning;
        private readonly Random _rnd = new Random();

        // ---- controller (controlling others) - supports multiple connections ----
        private readonly TextBox _targetIdBox;
        private readonly TextBox _targetCodeBox;
        private readonly Button _connectBtn;
        private readonly Button _disconnectAllBtn;
        private readonly Label _controllerStatus;
        private readonly List<ActiveConn> _conns = new List<ActiveConn>();

        private class ActiveConn
        {
            public ControllerCore Core;
            public RemoteForm Form;
            public string TargetId;
        }

        public UnifiedForm(string relay)
        {
            Text = "RemoteTool";
            try { Icon = IconHelper.LoadAppIcon(); } catch { }
            Width = 520;
            Height = 470;
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            Font = new Font("Segoe UI", 9F);

            int y = 0;

            // ---- row 1: relay address + online ----
            var lblRelay = new Label { Text = "中转:", AutoSize = true, Location = new Point(12, y + 14) };
            _relayBox = new TextBox
            {
                Text = string.IsNullOrEmpty(relay) ? "xqstudio.x3322.net:9900" : relay,
                Width = 200,
                Location = new Point(52, y + 11)
            };
            _onlineBtn = new Button { Text = "上线", Width = 75, Location = new Point(260, y + 9) };
            Controls.Add(lblRelay);
            Controls.Add(_relayBox);
            Controls.Add(_onlineBtn);

            y += H_TOP;

            // ---- row 2: dark panel with ID + verification code ----
            var idPanel = new Panel
            {
                Location = new Point(0, y),
                Size = new Size(W, H_ID),
                BackColor = Color.FromArgb(30, 40, 60)
            };
            var idHint = new Label
            {
                Text = "我的 ID (固定)",
                Location = new Point(10, 6),
                Size = new Size(200, 20),
                ForeColor = Color.LightGray,
                TextAlign = ContentAlignment.MiddleCenter
            };
            _idLabel = new Label
            {
                Text = "------",
                Location = new Point(10, 26),
                Size = new Size(200, 38),
                ForeColor = Color.White,
                TextAlign = ContentAlignment.MiddleCenter,
                Font = new Font("Consolas", 22F, FontStyle.Bold)
            };
            var codeHint = new Label
            {
                Text = "验证码",
                Location = new Point(240, 6),
                Size = new Size(120, 20),
                ForeColor = Color.White,
                TextAlign = ContentAlignment.MiddleCenter
            };
            _codeBox = new TextBox
            {
                Location = new Point(240, 28),
                Width = 72,
                Height = 30,
                Font = new Font("Consolas", 14F, FontStyle.Bold),
                TextAlign = HorizontalAlignment.Center,
                MaxLength = 10,
                ForeColor = Color.White,
                BackColor = Color.FromArgb(50, 60, 80),
                BorderStyle = BorderStyle.FixedSingle
            };
            _refreshCodeBtn = new Button
            {
                Text = "刷新",
                Width = 54,
                Height = 30,
                Location = new Point(318, 28),
                Font = new Font("Segoe UI", 11F, FontStyle.Bold),
                ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(50, 60, 80)
            };
            _refreshCodeBtn.FlatAppearance.BorderSize = 1;
            _refreshCodeBtn.FlatAppearance.BorderColor = Color.FromArgb(80, 90, 110);
            _controlledStatus = new Label
            {
                Text = "未上线",
                Location = new Point(0, 66),
                Size = new Size(W, 18),
                ForeColor = Color.LightGray,
                TextAlign = ContentAlignment.MiddleCenter
            };
            idPanel.Controls.Add(_controlledStatus);
            idPanel.Controls.Add(_refreshCodeBtn);
            idPanel.Controls.Add(_codeBox);
            idPanel.Controls.Add(codeHint);
            idPanel.Controls.Add(_idLabel);
            idPanel.Controls.Add(idHint);
            Controls.Add(idPanel);

            _codeBox.Text = GenerateCode();
            _refreshCodeBtn.Click += (s, e) => { _codeBox.Text = GenerateCode(); };

            y += H_ID;  // y = 134

            // ---- row 3: controller section ----
            var lblTarget = new Label
            {
                Text = "远程 ID",
                Font = new Font("Segoe UI", 11F, FontStyle.Bold),
                ForeColor = Color.FromArgb(60, 60, 60),
                Size = new Size(W, 24),
                Location = new Point(0, y + 8),
                TextAlign = ContentAlignment.MiddleCenter
            };
            _targetIdBox = new TextBox
            {
                Width = 280,
                Font = new Font("Consolas", 18F, FontStyle.Bold),
                TextAlign = HorizontalAlignment.Center,
                Location = new Point((W - 280) / 2, y + 36),
                Height = 34
            };
            var lblCode = new Label
            {
                Text = "验证码",
                Font = new Font("Segoe UI", 11F, FontStyle.Bold),
                ForeColor = Color.FromArgb(60, 60, 60),
                Size = new Size(W, 24),
                Location = new Point(0, y + 78),
                TextAlign = ContentAlignment.MiddleCenter
            };
            _targetCodeBox = new TextBox
            {
                Width = 160,
                Font = new Font("Consolas", 14F, FontStyle.Bold),
                TextAlign = HorizontalAlignment.Center,
                Location = new Point((W - 160) / 2, y + 106),
                Height = 30
            };
            // Two buttons side by side: 连接 + 全部断开
            _connectBtn = new Button
            {
                Text = "连  接",
                Width = 100,
                Height = 42,
                Font = new Font("Segoe UI", 13F, FontStyle.Bold),
                Location = new Point((W - 220) / 2, y + 148)
            };
            _disconnectAllBtn = new Button
            {
                Text = "全部断开",
                Width = 100,
                Height = 42,
                Font = new Font("Segoe UI", 10F),
                Location = new Point((W - 220) / 2 + 120, y + 148)
            };
            _controllerStatus = new Label
            {
                Text = "状态: 未连接",
                Font = new Font("Segoe UI", 9F),
                ForeColor = Color.Gray,
                Size = new Size(W, 20),
                Location = new Point(0, y + 200),
                TextAlign = ContentAlignment.MiddleCenter
            };
            Controls.Add(lblTarget);
            Controls.Add(_targetIdBox);
            Controls.Add(lblCode);
            Controls.Add(_targetCodeBox);
            Controls.Add(_connectBtn);
            Controls.Add(_disconnectAllBtn);
            Controls.Add(_controllerStatus);

            // ---- events ----
            _onlineBtn.Click += (s, e) => ToggleOnline();
            _connectBtn.Click += (s, e) => ConnectNew();
            _disconnectAllBtn.Click += (s, e) => DisconnectAll();

            FormClosing += (s, e) =>
            {
                DisconnectAll();
                if (_controlled != null) _controlled.Stop();
            };
        }

        private string GenerateCode()
        {
            return _rnd.Next(1000, 10000).ToString();
        }

        // ==================== controlled (being controlled) ====================
        private void ToggleOnline()
        {
            if (_controlledRunning)
            {
                if (_controlled != null) _controlled.Stop();
                _controlled = null;
                _controlledRunning = false;
                _onlineBtn.Text = "上线";
                _relayBox.Enabled = true;
                _codeBox.Enabled = true;
                _refreshCodeBtn.Enabled = true;
                _idLabel.Text = "------";
                SetControlledStatus("未上线");
                return;
            }

            string relay = _relayBox.Text.Trim();
            string host; int port;
            if (!ParseEndpoint(relay, out host, out port))
            {
                MessageBox.Show("请输入 中转地址:端口, 例如 1.2.3.4:9900");
                return;
            }

            string code = _codeBox.Text.Trim();
            if (string.IsNullOrEmpty(code))
            {
                code = GenerateCode();
                _codeBox.Text = code;
            }

            _controlledRunning = true;
            _onlineBtn.Text = "下线";
            _relayBox.Enabled = false;
            _codeBox.Enabled = false;
            _refreshCodeBtn.Enabled = false;
            _idLabel.Text = "------";
            SetControlledStatus("连接中...");

            _controlled = new ControlledCore(host, port, code);
            _controlled.IdAssigned += id => BeginInvoke((Action)(() =>
            {
                _idLabel.Text = id;
            }));
            _controlled.Status += s => BeginInvoke((Action)(() => SetControlledStatus(s)));
            _controlled.Disconnected += () => BeginInvoke((Action)(() =>
            {
                _controlledRunning = false;
                _onlineBtn.Text = "上线";
                _relayBox.Enabled = true;
                _codeBox.Enabled = true;
                _refreshCodeBtn.Enabled = true;
                _idLabel.Text = "------";
                SetControlledStatus("已下线");
            }));

            _controlled.RunAsync();
        }

        // ==================== controller (controlling others) ====================
        private async void ConnectNew()
        {
            string relay = _relayBox.Text.Trim();
            string id = _targetIdBox.Text.Trim();
            string code = _targetCodeBox.Text.Trim();
            string host; int port;
            if (!ParseEndpoint(relay, out host, out port)) { MessageBox.Show("中转地址格式应为 host:port"); return; }
            if (string.IsNullOrEmpty(id)) { MessageBox.Show("请输入远程 ID"); return; }
            if (string.IsNullOrEmpty(code)) { MessageBox.Show("请输入验证码"); return; }

            // Close any existing connection to the same ID, then reconnect.
            // This allows the user to force-reconnect after a dead connection
            // (e.g. remote machine slept and the old TCP hasn't been detected yet).
            for (int i = _conns.Count - 1; i >= 0; i--)
            {
                if (_conns[i].TargetId == id)
                {
                    try { _conns[i].Core.Close(); } catch { }
                    if (!_conns[i].Form.IsDisposed) _conns[i].Form.Close();
                    _conns.RemoveAt(i);
                    UpdateConnStatus();
                }
            }

            _connectBtn.Enabled = false;
            _connectBtn.Text = "连接中...";
            SetControllerStatus("状态: 连接 ID " + id + "...");

            var core = new ControllerCore();
            var form = new RemoteForm(core, id);
            var conn = new ActiveConn { Core = core, Form = form, TargetId = id };

            // When the remote form is closed, disconnect and remove from list.
            form.FormClosed += (s, e) => BeginInvoke((Action)(() =>
            {
                try { core.Close(); } catch { }
                _conns.Remove(conn);
                UpdateConnStatus();
            }));

            core.Status += s => BeginInvoke((Action)(() =>
            {
                if (!form.IsDisposed) SetControllerStatus("ID " + id + ": " + s);
            }));
            core.HelloReceived += () => BeginInvoke((Action)(() =>
            {
                if (!form.IsDisposed)
                {
                    SetControllerStatus("ID " + id + " 已连接: " + (core.MachineName ?? "") + "  " + core.ScreenW + "x" + core.ScreenH);
                    form.OnHello();
                }
            }));
            core.ScreenReceived += (monIdx, jpg) => BeginInvoke((Action)(() =>
            {
                if (!form.IsDisposed) form.ShowFrame(monIdx, jpg);
            }));
            core.Disconnected += () => BeginInvoke((Action)(() =>
            {
                if (!form.IsDisposed) form.Close();
                _conns.Remove(conn);
                UpdateConnStatus();
            }));
            core.DownloadProgress += (got, total) => BeginInvoke((Action)(() =>
            {
                if (!form.IsDisposed) form.UpdateProgress(got, total);
            }));
            core.UploadProgress += (sent, total) => BeginInvoke((Action)(() =>
            {
                if (!form.IsDisposed) form.UpdateProgress(sent, total);
            }));
            core.LockStatusChanged += (locked, msg) => BeginInvoke((Action)(() =>
            {
                if (!form.IsDisposed) form.OnLockStatusChanged(locked, msg);
                SetControllerStatus("ID " + id + ": " + msg);
            }));

            bool ok = await core.ConnectAsync(host, port, id, code);
            _connectBtn.Enabled = true;
            _connectBtn.Text = "连  接";

            if (ok)
            {
                _conns.Add(conn);
                form.Show();
                // Cascade multiple windows
                int offset = _conns.Count * 30;
                form.Location = new Point(form.Location.X + offset, form.Location.Y + offset);
                UpdateConnStatus();
            }
            else
            {
                if (!form.IsDisposed) form.Dispose();
                UpdateConnStatus();
            }
        }

        private void DisconnectAll()
        {
            foreach (var c in _conns)
            {
                try { c.Core.Close(); } catch { }
                if (!c.Form.IsDisposed) c.Form.Close();
            }
            _conns.Clear();
            UpdateConnStatus();
        }

        private void UpdateConnStatus()
        {
            if (_conns.Count == 0)
                SetControllerStatus("状态: 未连接");
            else
            {
                var ids = new List<string>();
                foreach (var c in _conns) ids.Add(c.TargetId);
                SetControllerStatus("状态: 已连接 " + _conns.Count + " 台 (" + string.Join(", ", ids.ToArray()) + ")");
            }
        }

        // ==================== helpers ====================
        private void SetControlledStatus(string s) { _controlledStatus.Text = s; }
        private void SetControllerStatus(string s) { _controllerStatus.Text = s; }

        internal static bool ParseEndpoint(string s, out string host, out int port)
        {
            host = null; port = 0;
            if (string.IsNullOrWhiteSpace(s)) return false;
            int idx = s.LastIndexOf(':');
            if (idx <= 0) return false;
            host = s.Substring(0, idx).Trim();
            if (host == "") return false;
            if (!int.TryParse(s.Substring(idx + 1).Trim(), out port)) return false;
            return port >= 1 && port <= 65535;
        }
    }
}
