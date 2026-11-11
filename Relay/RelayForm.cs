using System;
using System.Drawing;
using System.Windows.Forms;
using RemoteTool.Common;
using RemoteTool.Relay;

namespace RemoteTool.RelayUI
{
    internal class RelayForm : Form
    {
        private readonly TextBox _portBox;
        private readonly Button _toggleBtn;
        private readonly TextBox _log;
        private readonly Label _stats;
        private readonly System.Windows.Forms.Timer _statTimer;
        private RelayCore _core;

        // Tray icon
        private NotifyIcon _trayIcon;
        private ContextMenuStrip _trayMenu;
        private bool _reallyExit = false;
        private readonly int _port;

        public RelayForm(int port)
        {
            _port = port;
            Text = "RemoteTool - 中转服务器";
            try { Icon = IconHelper.LoadAppIcon(); } catch { }
            Width = 620;
            Height = 460;
            StartPosition = FormStartPosition.CenterScreen;
            Font = new Font("Segoe UI", 9F);

            var top = new Panel { Dock = DockStyle.Top, Height = 44, Padding = new Padding(10, 10, 10, 0) };
            var portLabel = new Label { Text = "端口:", AutoSize = true, Location = new Point(10, 14) };
            _portBox = new TextBox { Text = port.ToString(), Width = 70, Location = new Point(50, 11) };
            _toggleBtn = new Button { Text = "启动中转", Width = 100, Location = new Point(130, 9) };
            top.Controls.Add(portLabel);
            top.Controls.Add(_portBox);
            top.Controls.Add(_toggleBtn);
            Controls.Add(top);

            _stats = new Label
            {
                Dock = DockStyle.Top,
                Text = "状态: 未启动",
                Padding = new Padding(10, 4, 10, 4),
                ForeColor = Color.Gray,
                Height = 26
            };
            Controls.Add(_stats);

            _log = new TextBox
            {
                Dock = DockStyle.Fill,
                Multiline = true,
                ScrollBars = ScrollBars.Vertical,
                ReadOnly = true,
                BackColor = Color.FromArgb(245, 245, 245),
                Font = new Font("Consolas", 9F)
            };
            Controls.Add(_log);
            _log.BringToFront();

            _toggleBtn.Click += (s, e) => Toggle();
            _statTimer = new System.Windows.Forms.Timer { Interval = 1000 };
            _statTimer.Tick += (s, e) => UpdateStats();
            _statTimer.Start();

            // Tray icon setup.
            SetupTray();

            // Auto-start relay when form loads, keep window visible.
            Load += (s, e) => { Toggle(); };

            // Intercept close button: minimize to tray instead of exiting.
            FormClosing += (s, e) =>
            {
                if (!_reallyExit)
                {
                    e.Cancel = true;
                    HideToTray();
                    _trayIcon.ShowBalloonTip(2000, "RemoteTool 中转服务器", "服务器已最小化到系统托盘, 右键图标可操作.", ToolTipIcon.Info);
                }
                else
                {
                    if (_core != null) _core.Stop();
                    if (_trayIcon != null) _trayIcon.Visible = false;
                }
            };

            Resize += (s, e) =>
            {
                if (WindowState == FormWindowState.Minimized)
                    HideToTray();
            };
        }

        private void SetupTray()
        {
            _trayMenu = new ContextMenuStrip();

            var miShow = new ToolStripMenuItem("显示窗口");
            miShow.Click += (s, e) => ShowFromTray();
            _trayMenu.Items.Add(miShow);

            _trayMenu.Items.Add(new ToolStripSeparator());

            var miToggle = new ToolStripMenuItem("停止/启动中转");
            miToggle.Click += (s, e) => Toggle();
            _trayMenu.Items.Add(miToggle);

            _trayMenu.Items.Add(new ToolStripSeparator());

            var miExit = new ToolStripMenuItem("退出");
            miExit.Click += (s, e) => { _reallyExit = true; Close(); };
            _trayMenu.Items.Add(miExit);

            _trayIcon = new NotifyIcon();
            try { _trayIcon.Icon = IconHelper.LoadAppIcon(); } catch { _trayIcon.Icon = SystemIcons.Application; }
            _trayIcon.Text = "RemoteTool 中转服务器";
            _trayIcon.ContextMenuStrip = _trayMenu;
            _trayIcon.DoubleClick += (s, e) => ShowFromTray();
            _trayIcon.Visible = true;
        }

        private void HideToTray()
        {
            Hide();
        }

        private void ShowFromTray()
        {
            Show();
            WindowState = FormWindowState.Normal;
            BringToFront();
            Activate();
        }

        private void Toggle()
        {
            if (_core != null)
            {
                _core.Stop();
                _core = null;
                _toggleBtn.Text = "启动中转";
                _portBox.Enabled = true;
                return;
            }

            int p;
            if (!int.TryParse(_portBox.Text, out p) || p < 1 || p > 65535)
            {
                MessageBox.Show("端口无效");
                return;
            }
            try
            {
                _core = new RelayCore(p);
                _core.Log += msg => BeginInvoke((Action)(() =>
                {
                    _log.AppendText("[" + DateTime.Now.ToString("HH:mm:ss") + "] " + msg + Environment.NewLine);
                }));
                _core.Start();
                _toggleBtn.Text = "停止中转";
                _portBox.Enabled = false;
            }
            catch (Exception ex)
            {
                _core = null;
                MessageBox.Show("启动失败: " + ex.Message + "\n\n提示: 端口可能被占用, 请换一个端口, 或在防火墙放行。");
            }
        }

        private void UpdateStats()
        {
            if (_core == null)
            {
                _stats.Text = "状态: 未启动";
                return;
            }
            string s = string.Format("状态: 运行中   连接: {0}   活跃会话: {1}   累计配对: {2}",
                _core.Connections, _core.ActivePairs, _core.Pairings);
            _stats.Text = s;
            // Update tray tooltip with status (max 63 chars for NotifyIcon.Text).
            string tray = string.Format("中转服务器 - 运行中 | 连接:{0} 会话:{1}", _core.Connections, _core.ActivePairs);
            if (tray.Length > 63) tray = tray.Substring(0, 63);
            _trayIcon.Text = tray;
        }
    }
}
