using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Windows.Forms;
using RemoteTool.Common;
using RemoteTool.Controller;

namespace RemoteTool.ClientUI
{
    // Separate popup window for remote desktop + file management.
    // Supports multiple monitors: each monitor gets its own tab.
    internal class RemoteForm : Form
    {
        private readonly ControllerCore _core;
        private readonly TabControl _tabs;
        private readonly Panel _monitorBar;
        private readonly PictureBox _screenBox;
        private int _activeMonitor = 0;
        private readonly Dictionary<int, Button> _monitorBtns = new Dictionary<int, Button>();
        private readonly Dictionary<int, Image> _lastImgs = new Dictionary<int, Image>();

        // lock status overlay
        private Panel _lockOverlay;
        private Label _lockLabel;

        // file management - local
        private ListView _localList;
        private TextBox _localPathBox;
        private string _localPath = "";

        // file management - remote
        private ListView _remoteList;
        private TextBox _remotePathBox;
        private string _remotePath = "";

        // file management - shared
        private ProgressBar _progress;
        private Label _progressLabel;
        private Button _btnPause;
        private Button _btnCancel;
        private DateTime _transferStart;
        private bool _transferring;

        // clipboard sync
        private System.Windows.Forms.Timer _clipTimer;
        private string _lastClipboard = null;

        private readonly string _targetId;

        public RemoteForm(ControllerCore core, string targetId)
        {
            _core = core;
            _targetId = targetId;

            Text = "远程桌面 - ID " + targetId;
            try { Icon = IconHelper.LoadAppIcon(); } catch { }
            Width = 1000;
            Height = 640;
            StartPosition = FormStartPosition.CenterParent;
            Font = new Font("Segoe UI", 9F);
            DoubleBuffered = true;
            KeyPreview = true;

            _tabs = new TabControl { Dock = DockStyle.Fill };
            var tabDesktop = new TabPage("远程桌面");
            var tabFiles = new TabPage("文件管理");
            _tabs.TabPages.Add(tabDesktop);
            _tabs.TabPages.Add(tabFiles);
            Controls.Add(_tabs);

            // ---- desktop tab: monitor bar + hint + screen + lock overlay ----
            _monitorBar = new Panel
            {
                Dock = DockStyle.Top,
                Height = 36,
                BackColor = Color.FromArgb(230, 230, 230),
                Padding = new Padding(4, 4, 4, 4)
            };

            var hint = new Label
            {
                Text = "鼠标/键盘直接控制远端",
                Dock = DockStyle.Top,
                TextAlign = ContentAlignment.MiddleCenter,
                Height = 22,
                BackColor = Color.FromArgb(240, 240, 240)
            };

            _screenBox = new PictureBox
            {
                Dock = DockStyle.Fill,
                BackColor = Color.Black,
                SizeMode = PictureBoxSizeMode.Zoom,
                BorderStyle = BorderStyle.FixedSingle
            };
            _screenBox.MouseDown += Screen_MouseDown;
            _screenBox.MouseUp += Screen_MouseUp;
            _screenBox.MouseMove += Screen_MouseMove;
            _screenBox.MouseWheel += Screen_MouseWheel;
            _screenBox.MouseDoubleClick += Screen_MouseDoubleClick;
            _screenBox.MouseEnter += (s, e) => _screenBox.Focus();

            // Lock status banner (non-blocking, sits at top of screen area)
            _lockOverlay = new Panel
            {
                Dock = DockStyle.Top,
                Height = 26,
                BackColor = Color.FromArgb(200, 40, 40),
                Visible = false
            };
            _lockLabel = new Label
            {
                Text = "远程屏幕已锁定 - 可输入密码解锁",
                ForeColor = Color.White,
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleCenter,
                Font = new Font("Segoe UI", 9F, FontStyle.Bold)
            };
            _lockOverlay.Controls.Add(_lockLabel);

            // Add in order: Fill first (back), Top last (front).
            // WinForms docks non-Fill before Fill, so Top controls reserve space first.
            tabDesktop.Controls.Add(_screenBox);
            tabDesktop.Controls.Add(_lockOverlay);
            tabDesktop.Controls.Add(hint);
            tabDesktop.Controls.Add(_monitorBar);

            // Create default button for monitor 0.
            CreateMonitorTab(0);

            KeyDown += Form_KeyDown;
            KeyUp += Form_KeyUp;

            // ---- files tab: split view (local | transfer | remote) ----

            // Local panel (left side).
            var localPanel = new Panel { Dock = DockStyle.Left, Width = 430, Padding = new Padding(0) };
            var localTitle = new Label { Text = "本地", Dock = DockStyle.Top, Height = 22, TextAlign = ContentAlignment.MiddleLeft, ForeColor = Color.White, BackColor = Color.FromArgb(0, 120, 215), Padding = new Padding(6, 0, 0, 0) };
            var localTop = new Panel { Dock = DockStyle.Top, Height = 32 };
            var localUp = new Button { Text = "上级", Width = 50, Location = new Point(4, 4) };
            _localPathBox = new TextBox { ReadOnly = true, Location = new Point(58, 5), Width = 290 };
            var localRefresh = new Button { Text = "刷新", Width = 50, Location = new Point(352, 4) };
            localTop.Controls.Add(localUp); localTop.Controls.Add(_localPathBox); localTop.Controls.Add(localRefresh);
            _localList = CreateFileListView();
            _localList.Dock = DockStyle.Fill;
            localPanel.Controls.Add(_localList);
            localPanel.Controls.Add(localTop);
            localPanel.Controls.Add(localTitle);

            // Transfer panel (middle).
            var midPanel = new Panel { Dock = DockStyle.Left, Width = 56 };
            var btnUpload = new Button { Text = "\u2192", Width = 40, Height = 36, Location = new Point(8, 80), Font = new Font("Segoe UI", 14F, FontStyle.Bold) };
            var btnDownload = new Button { Text = "\u2190", Width = 40, Height = 36, Location = new Point(8, 124), Font = new Font("Segoe UI", 14F, FontStyle.Bold) };
            midPanel.Controls.Add(btnUpload);
            midPanel.Controls.Add(btnDownload);

            // Remote panel (right side, fills remaining).
            var remotePanel = new Panel { Dock = DockStyle.Fill };
            var remoteTitle = new Label { Text = "远程", Dock = DockStyle.Top, Height = 22, TextAlign = ContentAlignment.MiddleLeft, ForeColor = Color.White, BackColor = Color.FromArgb(0, 120, 215), Padding = new Padding(6, 0, 0, 0) };
            var remoteTop = new Panel { Dock = DockStyle.Top, Height = 32 };
            var remoteUp = new Button { Text = "上级", Width = 50, Location = new Point(4, 4) };
            _remotePathBox = new TextBox { ReadOnly = true, Location = new Point(58, 5), Width = 290 };
            var remoteRefresh = new Button { Text = "刷新", Width = 50, Location = new Point(352, 4) };
            var remoteMk = new Button { Text = "新建", Width = 50, Location = new Point(406, 4) };
            var remoteDel = new Button { Text = "删除", Width = 50, Location = new Point(460, 4) };
            remoteTop.Controls.Add(remoteUp); remoteTop.Controls.Add(_remotePathBox); remoteTop.Controls.Add(remoteRefresh);
            remoteTop.Controls.Add(remoteMk); remoteTop.Controls.Add(remoteDel);
            _remoteList = CreateFileListView();
            _remoteList.Dock = DockStyle.Fill;
            remotePanel.Controls.Add(_remoteList);
            remotePanel.Controls.Add(remoteTop);
            remotePanel.Controls.Add(remoteTitle);

            // Progress bar at bottom.
            var progPanel = new Panel { Dock = DockStyle.Bottom, Height = 30, Padding = new Padding(6, 5, 6, 5) };
            _progressLabel = new Label { Dock = DockStyle.Left, Width = 330, TextAlign = ContentAlignment.MiddleLeft, Text = "就绪" };
            _progress = new ProgressBar { Dock = DockStyle.Fill, Style = ProgressBarStyle.Continuous, Visible = false };
            _btnPause = new Button { Text = "暂停", Dock = DockStyle.Right, Width = 64, Enabled = false };
            _btnCancel = new Button { Text = "取消", Dock = DockStyle.Right, Width = 64, Enabled = false };
            progPanel.Controls.Add(_progress);
            progPanel.Controls.Add(_progressLabel);
            progPanel.Controls.Add(_btnPause);
            progPanel.Controls.Add(_btnCancel);

            // Add in correct docking order: Fill first (back), then Top/Bottom/Left (front).
            tabFiles.Controls.Add(remotePanel);
            tabFiles.Controls.Add(midPanel);
            tabFiles.Controls.Add(localPanel);
            tabFiles.Controls.Add(progPanel);
            remotePanel.BringToFront();

            // Events.
            localUp.Click += (s, e) => LocalGoParent();
            localRefresh.Click += (s, e) => RefreshLocalList();
            _localList.DoubleClick += (s, e) => LocalList_DoubleClick();
            _localList.KeyDown += (s, e) => { if (e.KeyCode == Keys.Enter) LocalList_DoubleClick(); };
            remoteUp.Click += (s, e) => RemoteGoParent();
            remoteRefresh.Click += (s, e) => RefreshRemoteList();
            remoteMk.Click += (s, e) => RemoteMkdir();
            remoteDel.Click += (s, e) => RemoteDelete();
            _remoteList.DoubleClick += (s, e) => RemoteList_DoubleClick();
            _remoteList.KeyDown += (s, e) => { if (e.KeyCode == Keys.Enter) RemoteList_DoubleClick(); };
            btnUpload.Click += (s, e) => UploadSelected();
            btnDownload.Click += (s, e) => DownloadSelected();
            _btnPause.Click += (s, e) => TogglePause();
            _btnCancel.Click += (s, e) => CancelTransfer();

            RefreshLocalList();

            // Clipboard sync: poll local clipboard every 1s, send if changed.
            _core.ClipboardReceived += OnClipboardReceived;
            _clipTimer = new System.Windows.Forms.Timer { Interval = 1000 };
            _clipTimer.Tick += ClipTimer_Tick;
            _clipTimer.Start();

            FormClosing += (s, e) =>
            {
                if (_clipTimer != null) { _clipTimer.Stop(); _clipTimer.Dispose(); _clipTimer = null; }
            };
        }

        // Create a button for a specific monitor index.
        private void CreateMonitorTab(int index)
        {
            if (_monitorBtns.ContainsKey(index)) return;
            var btn = new Button
            {
                Text = "显示器 " + (index + 1),
                Width = 90,
                Height = 28,
                FlatStyle = FlatStyle.Flat,
                Font = new Font("Segoe UI", 9F, FontStyle.Bold),
                TextAlign = ContentAlignment.MiddleCenter,
                Tag = index
            };
            btn.FlatAppearance.BorderSize = 0;
            btn.Click += (s, e) => SwitchMonitor(index);
            _monitorBar.Controls.Add(btn);
            _monitorBtns[index] = btn;
            LayoutMonitorButtons();
            // Auto-select first monitor.
            if (_monitorBtns.Count == 1)
                SwitchMonitor(0);
        }

        private void LayoutMonitorButtons()
        {
            int x = 4;
            foreach (var kvp in _monitorBtns)
            {
                kvp.Value.Location = new Point(x, 4);
                x += kvp.Value.Width + 4;
            }
        }

        private void SwitchMonitor(int index)
        {
            _activeMonitor = index;
            foreach (var kvp in _monitorBtns)
            {
                bool active = kvp.Key == index;
                kvp.Value.BackColor = active ? Color.FromArgb(0, 120, 215) : Color.FromArgb(230, 230, 230);
                kvp.Value.ForeColor = active ? Color.White : Color.Black;
            }
            // Show stored image for this monitor.
            Image img;
            if (_lastImgs.TryGetValue(index, out img) && img != null)
                _screenBox.Image = img;
            else
                _screenBox.Image = null;
        }

        // Called by UnifiedForm when HELLO is received (screen dimensions known).
        public void OnHello()
        {
            Text = "远程桌面 - ID " + _targetId + "  " + (_core.MachineName ?? "") + "  " + _core.MonitorCount + "台显示器";
            // Create additional monitor buttons if needed.
            for (int i = 1; i < _core.MonitorCount; i++)
                CreateMonitorTab(i);
            // Hide monitor bar if only one monitor.
            _monitorBar.Visible = _core.MonitorCount > 1;
            _tabs.SelectedIndex = 0;
            _screenBox.Focus();
            RefreshRemoteList();
        }

        // Called by UnifiedForm on each screen frame.
        public void ShowFrame(int monitorIdx, byte[] jpg)
        {
            if (_screenBox == null || _screenBox.IsDisposed) return;
            // Auto-create monitor button if receiving frames for an unknown monitor.
            if (monitorIdx > 0 && !_monitorBtns.ContainsKey(monitorIdx))
            {
                CreateMonitorTab(monitorIdx);
                _monitorBar.Visible = _monitorBtns.Count > 1;
            }
            try
            {
                var ms = new MemoryStream(jpg);
                var img = Image.FromStream(ms);
                Image old;
                _lastImgs.TryGetValue(monitorIdx, out old);
                _lastImgs[monitorIdx] = img;
                // Dispose old image only if not currently displayed.
                if (old != null && old != _screenBox.Image) try { old.Dispose(); } catch { }
                // Only update display if this is the active monitor.
                if (monitorIdx == _activeMonitor)
                    _screenBox.Image = img;
            }
            catch { }
        }

        // Called by UnifiedForm when lock status changes on the remote machine.
        public void OnLockStatusChanged(bool locked, string msg)
        {
            if (_lockOverlay == null || _lockOverlay.IsDisposed) return;
            if (locked)
            {
                _lockOverlay.Visible = true;
                Text = "远程桌面 - ID " + _targetId + "  [已锁定]";
            }
            else
            {
                _lockOverlay.Visible = false;
                Text = "远程桌面 - ID " + _targetId + "  " + (_core.MachineName ?? "") + "  " + _core.MonitorCount + "台显示器";
            }
        }

        // Clipboard sync: poll local clipboard and send to remote when changed.
        private void ClipTimer_Tick(object sender, EventArgs e)
        {
            try
            {
                string clip = ClipboardHelper.GetText();
                if (clip != _lastClipboard)
                {
                    _lastClipboard = clip;
                    _core.SendClipboard(clip ?? "");
                }
            }
            catch { }
        }

        // Clipboard sync: received text from remote, set local clipboard.
        private void OnClipboardReceived(string text)
        {
            BeginInvoke((Action)(() =>
            {
                _lastClipboard = text;  // prevent feedback loop
                try { ClipboardHelper.SetText(text); } catch { }
            }));
        }

        public void UpdateProgress(long done, long total)
        {
            if (total <= 0)
            {
                _progress.Style = ProgressBarStyle.Marquee;
                _progressLabel.Text = _transferName + "  " + FormatSize(done);
                return;
            }

            _progress.Style = ProgressBarStyle.Continuous;
            int pct = (int)Math.Min(100, done * 100 / total);
            if (_progress.Value != pct) _progress.Value = pct;

            double sec = (DateTime.Now - _transferStart).TotalSeconds;
            double speed = sec > 0.2 ? done / sec : 0;
            string eta = "";
            if (speed > 1024 && done < total)
                eta = "  剩余 " + FormatTime((long)((total - done) / speed));

            _progressLabel.Text = string.Format("{0}  {1}%  {2}/{3}  {4}/s{5}",
                _transferName, pct, FormatSize(done), FormatSize(total), FormatSize((long)speed), eta);

            if (done >= total)
            {
                _progressLabel.Text = string.Format("{0}  已完成  {1}  用时 {2}",
                    _transferName, FormatSize(total), FormatTime((long)sec));
            }
        }

        private string _transferName = "";

        private void BeginTransfer(string name, string action)
        {
            _transferName = name;
            _transferStart = DateTime.Now;
            _transferring = true;
            _progress.Visible = true;
            _progress.Style = ProgressBarStyle.Continuous;
            _progress.Value = 0;
            _progressLabel.Text = action + " " + name + " ...";
            _btnPause.Text = "暂停";
            _btnPause.Enabled = true;
            _btnCancel.Enabled = true;
        }

        private void EndTransfer()
        {
            _transferring = false;
            _progress.Visible = false;
            _btnPause.Text = "暂停";
            _btnPause.Enabled = false;
            _btnCancel.Enabled = false;
        }

        private void TogglePause()
        {
            if (_core == null || !_transferring) return;
            if (_btnPause.Text == "继续")
            {
                _core.ResumeTransfer();
                _btnPause.Text = "暂停";
                _progressLabel.Text = "已继续  " + _transferName;
            }
            else
            {
                _core.PauseTransfer();
                _btnPause.Text = "继续";
                _progressLabel.Text = "已暂停  " + _transferName + "  (点「继续」恢复)";
            }
        }

        private void CancelTransfer()
        {
            if (_core == null || !_transferring) return;
            if (MessageBox.Show("确定取消本次传输吗？未完成的文件将被删除。", "取消传输",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            _core.CancelTransfer();
            _btnPause.Text = "暂停";
            _btnPause.Enabled = false;
            _btnCancel.Enabled = false;
            _progress.Value = 0;
            _progressLabel.Text = "已取消  " + _transferName + " (未完成文件已删除)";
        }

        private static string FormatTime(long sec)
        {
            if (sec < 60) return sec + " 秒";
            return (sec / 60) + " 分 " + (sec % 60) + " 秒";
        }

        // ---- desktop input ----
        private int ActiveMonitor { get { return _activeMonitor; } }

        private void GetMonitorSize(int mon, out int w, out int h)
        {
            w = _core.ScreenW;
            h = _core.ScreenH;
            if (_core.MonitorW != null && mon >= 0 && mon < _core.MonitorW.Length)
            {
                w = _core.MonitorW[mon] > 0 ? _core.MonitorW[mon] : w;
                h = _core.MonitorH[mon] > 0 ? _core.MonitorH[mon] : h;
            }
        }

        private void MapMouse(MouseEventArgs e, out int x, out int y)
        {
            x = y = 0;
            int mon = ActiveMonitor;
            int iw, ih;
            GetMonitorSize(mon, out iw, out ih);
            if (iw <= 0) return;
            int bw = _screenBox.ClientSize.Width, bh = _screenBox.ClientSize.Height;
            if (bw <= 0 || bh <= 0) return;
            double r = Math.Min((double)bw / iw, (double)bh / ih);
            double dw = iw * r, dh = ih * r;
            double ox = (bw - dw) / 2.0, oy = (bh - dh) / 2.0;
            double ix = (e.X - ox) / r, iyy = (e.Y - oy) / r;
            x = (int)Math.Round(ix); y = (int)Math.Round(iyy);
            if (x < 0) x = 0; if (y < 0) y = 0;
            if (x >= iw) x = iw - 1; if (y >= ih) y = ih - 1;
        }

        private void Screen_MouseMove(object s, MouseEventArgs e) { if (_core == null) return; int x, y; MapMouse(e, out x, out y); _core.SendMouse("move", x, y, Btn(e), 0, ActiveMonitor); }
        private void Screen_MouseDown(object s, MouseEventArgs e) { if (_core == null) return; int x, y; MapMouse(e, out x, out y); _core.SendMouse("down", x, y, Btn(e), 0, ActiveMonitor); }
        private void Screen_MouseUp(object s, MouseEventArgs e) { if (_core == null) return; int x, y; MapMouse(e, out x, out y); _core.SendMouse("up", x, y, Btn(e), 0, ActiveMonitor); }
        private void Screen_MouseDoubleClick(object s, MouseEventArgs e) { if (_core == null) return; int x, y; MapMouse(e, out x, out y); _core.SendMouse("dblclick", x, y, Btn(e), 0, ActiveMonitor); }
        private void Screen_MouseWheel(object s, MouseEventArgs e) { if (_core == null) return; int x, y; MapMouse(e, out x, out y); _core.SendMouse("wheel", x, y, Btn(e), e.Delta / 120, ActiveMonitor); }

        private static string Btn(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Right) return "right";
            if (e.Button == MouseButtons.Middle) return "middle";
            return "left";
        }

        private void Form_KeyDown(object s, KeyEventArgs e)
        {
            if (_tabs.SelectedIndex != 0) return;
            _core.SendKey("down", null, null, (int)e.KeyCode);
            if (IsNavKey(e.KeyCode)) e.SuppressKeyPress = true;
        }
        private void Form_KeyUp(object s, KeyEventArgs e)
        {
            if (_tabs.SelectedIndex != 0) return;
            _core.SendKey("up", null, null, (int)e.KeyCode);
        }
        private static bool IsNavKey(Keys k)
        {
            return k == Keys.Left || k == Keys.Right || k == Keys.Up || k == Keys.Down
                || k == Keys.PageUp || k == Keys.PageDown || k == Keys.Home || k == Keys.End
                || k == Keys.Tab || k == Keys.Enter || k == Keys.Back || k == Keys.Space;
        }

        // ---- file manager: shared helper ----
        private static ListView CreateFileListView()
        {
            var lv = new ListView
            {
                View = View.Details,
                FullRowSelect = true,
                GridLines = true,
                HideSelection = false
            };
            lv.Columns.Add("名称", 240);
            lv.Columns.Add("大小", 90, HorizontalAlignment.Right);
            lv.Columns.Add("修改时间", 130);
            return lv;
        }

        // ---- file manager: local side ----
        private void RefreshLocalList()
        {
            _localList.Items.Clear();
            _localPathBox.Text = string.IsNullOrEmpty(_localPath) ? "（我的电脑）" : _localPath;
            try
            {
                if (string.IsNullOrEmpty(_localPath))
                {
                    foreach (var drive in DriveInfo.GetDrives())
                    {
                        if (!drive.IsReady) continue;
                        var lvi = new ListViewItem(drive.Name);
                        lvi.SubItems.Add("");
                        lvi.SubItems.Add("驱动器");
                        lvi.Tag = MakeTag(drive.Name, true, true, 0);
                        _localList.Items.Add(lvi);
                    }
                }
                else
                {
                    _localList.Items.Add(MakeLvi("..", "", "上级目录", MakeTag("..", true, false, 0)));
                    foreach (var dir in Directory.GetDirectories(_localPath))
                    {
                        var info = new DirectoryInfo(dir);
                        var lvi = new ListViewItem(info.Name);
                        lvi.SubItems.Add("");
                        lvi.SubItems.Add(info.LastWriteTime.ToString("yyyy-MM-dd HH:mm"));
                        lvi.Tag = MakeTag(info.Name, true, false, 0);
                        _localList.Items.Add(lvi);
                    }
                    foreach (var file in Directory.GetFiles(_localPath))
                    {
                        var info = new FileInfo(file);
                        var lvi = new ListViewItem(info.Name);
                        lvi.SubItems.Add(FormatSize(info.Length));
                        lvi.SubItems.Add(info.LastWriteTime.ToString("yyyy-MM-dd HH:mm"));
                        lvi.Tag = MakeTag(info.Name, false, false, info.Length);
                        _localList.Items.Add(lvi);
                    }
                }
            }
            catch (Exception ex) { MessageBox.Show("读取本地文件失败: " + ex.Message); }
        }

        private void LocalList_DoubleClick()
        {
            if (_localList.SelectedItems.Count == 0) return;
            var d = _localList.SelectedItems[0].Tag as Dictionary<string, object>;
            if (d == null || !JsonValue.GetBool(d, "isDir")) return;
            string name = JsonValue.GetString(d, "name");
            if (name == "..") { LocalGoParent(); return; }
            if (JsonValue.GetBool(d, "drive"))
                _localPath = name;
            else
                _localPath = Path.Combine(_localPath, name);
            RefreshLocalList();
        }

        private void LocalGoParent()
        {
            if (string.IsNullOrEmpty(_localPath)) return;
            if (_localPath.Length == 3 && _localPath.EndsWith(":\\"))
                _localPath = "";
            else
            {
                try { _localPath = Path.GetDirectoryName(_localPath.TrimEnd('\\')) ?? ""; }
                catch { _localPath = ""; }
            }
            RefreshLocalList();
        }

        // ---- file manager: remote side ----
        private async void RefreshRemoteList()
        {
            if (_core == null) return;
            _remoteList.Items.Clear();
            _remotePathBox.Text = string.IsNullOrEmpty(_remotePath) ? "（我的电脑）" : _remotePath;
            var res = await _core.ListAsync(_remotePath);
            if (res == null || !JsonValue.GetBool(res, "ok"))
            {
                MessageBox.Show("读取失败: " + (res == null ? "无响应" : JsonValue.GetString(res, "msg")));
                return;
            }
            object entriesObj;
            if (!res.TryGetValue("entries", out entriesObj) || entriesObj == null) return;
            foreach (var o in (System.Collections.IEnumerable)entriesObj)
            {
                var d = o as Dictionary<string, object>;
                if (d == null) continue;
                string name = JsonValue.GetString(d, "name");
                bool isDir = JsonValue.GetBool(d, "isDir");
                long size = JsonValue.GetLong(d, "size");
                string modified = JsonValue.GetString(d, "modified");
                var lvi = new ListViewItem(name);
                lvi.SubItems.Add(isDir ? "" : FormatSize(size));
                lvi.SubItems.Add(modified);
                lvi.Tag = d;
                _remoteList.Items.Add(lvi);
            }
        }

        private void RemoteList_DoubleClick()
        {
            if (_remoteList.SelectedItems.Count == 0) return;
            var d = _remoteList.SelectedItems[0].Tag as Dictionary<string, object>;
            if (d == null) return;
            if (!JsonValue.GetBool(d, "isDir")) { DownloadSelected(); return; }
            string name = JsonValue.GetString(d, "name");
            if (name == "..") { RemoteGoParent(); return; }
            if (JsonValue.GetBool(d, "drive"))
                _remotePath = name;
            else
                _remotePath = Path.Combine(_remotePath, name);
            RefreshRemoteList();
        }

        private void RemoteGoParent()
        {
            if (string.IsNullOrEmpty(_remotePath)) return;
            if (_remotePath.Length == 3 && _remotePath.EndsWith(":\\"))
                _remotePath = "";
            else
            {
                try { _remotePath = Path.GetDirectoryName(_remotePath.TrimEnd('\\')) ?? ""; }
                catch { _remotePath = ""; }
            }
            RefreshRemoteList();
        }

        private async void RemoteDelete()
        {
            if (_remoteList.SelectedItems.Count == 0) return;
            var d = _remoteList.SelectedItems[0].Tag as Dictionary<string, object>;
            if (d == null) return;
            string name = JsonValue.GetString(d, "name");
            if (name == "..") return;
            string remote = Path.Combine(_remotePath, name);
            if (MessageBox.Show("确定删除 " + name + " ?", "确认", MessageBoxButtons.YesNo) != DialogResult.Yes) return;
            await _core.DeleteAsync(remote);
            RefreshRemoteList();
        }

        private async void RemoteMkdir()
        {
            if (_core == null) return;
            string name = InputDialog.Show("文件夹名称:", "新建文件夹", "新建文件夹");
            if (string.IsNullOrEmpty(name)) return;
            string remote = Path.Combine(_remotePath, name);
            await _core.MkdirAsync(remote);
            RefreshRemoteList();
        }

        // ---- file manager: transfer ----
        private async void UploadSelected()
        {
            if (_core == null) return;
            if (_transferring) { MessageBox.Show("正在传输中，请稍候"); return; }
            if (_localList.SelectedItems.Count == 0) { MessageBox.Show("请先在本地选择一个文件"); return; }
            var d = _localList.SelectedItems[0].Tag as Dictionary<string, object>;
            if (d == null) return;
            if (JsonValue.GetBool(d, "isDir")) { MessageBox.Show("暂不支持上传文件夹"); return; }
            string name = JsonValue.GetString(d, "name");
            string localFile = string.IsNullOrEmpty(_localPath) ? name : Path.Combine(_localPath, name);
            if (!File.Exists(localFile)) { MessageBox.Show("文件不存在: " + localFile); return; }
            string remote = Path.Combine(_remotePath, name);

            BeginTransfer(name, "正在上传");
            try
            {
                await _core.UploadAsync(localFile, remote);
                RefreshRemoteList();
            }
            catch (Exception ex)
            {
                _progressLabel.Text = "上传失败: " + ex.Message;
                MessageBox.Show("上传失败: " + ex.Message);
            }
            finally { EndTransfer(); }
        }

        private async void DownloadSelected()
        {
            if (_core == null) return;
            if (_transferring) { MessageBox.Show("正在传输中，请稍候"); return; }
            if (_remoteList.SelectedItems.Count == 0) { MessageBox.Show("请先在远程选择一个文件"); return; }
            var d = _remoteList.SelectedItems[0].Tag as Dictionary<string, object>;
            if (d == null || JsonValue.GetBool(d, "isDir")) { MessageBox.Show("暂不支持下载文件夹"); return; }
            string name = JsonValue.GetString(d, "name");
            string remote = Path.Combine(_remotePath, name);
            string localFile = string.IsNullOrEmpty(_localPath) ? name : Path.Combine(_localPath, name);

            BeginTransfer(name, "正在下载");
            try
            {
                await _core.DownloadAsync(remote, localFile);
                RefreshLocalList();
            }
            catch (Exception ex)
            {
                _progressLabel.Text = "下载失败: " + ex.Message;
                MessageBox.Show("下载失败: " + ex.Message);
            }
            finally { EndTransfer(); }
        }

        // ---- file manager: helpers ----
        private static Dictionary<string, object> MakeTag(string name, bool isDir, bool drive, long size)
        {
            return new Dictionary<string, object> { { "name", name }, { "isDir", isDir }, { "drive", drive }, { "size", size } };
        }

        private static ListViewItem MakeLvi(string name, string size, string modified, object tag)
        {
            var lvi = new ListViewItem(name);
            lvi.SubItems.Add(size);
            lvi.SubItems.Add(modified);
            lvi.Tag = tag;
            return lvi;
        }

        private static string FormatSize(long n)
        {
            if (n < 1024) return n + " B";
            if (n < 1024 * 1024) return (n / 1024.0).ToString("F1") + " KB";
            if (n < 1024L * 1024 * 1024) return (n / 1024.0 / 1024).ToString("F1") + " MB";
            return (n / 1024.0 / 1024 / 1024).ToString("F2") + " GB";
        }
    }

    internal static class InputDialog
    {
        public static string Show(string label, string title, string defaultValue)
        {
            string result = null;
            using (var f = new Form
            {
                Text = title,
                Width = 360,
                Height = 160,
                StartPosition = FormStartPosition.CenterParent,
                FormBorderStyle = FormBorderStyle.FixedSingle,
                MaximizeBox = false
            })
            {
                var l = new Label { Text = label, Left = 12, Top = 14, Width = 320 };
                var t = new TextBox { Text = defaultValue ?? "", Left = 12, Top = 38, Width = 324 };
                var ok = new Button { Text = "确定", DialogResult = DialogResult.OK, Left = 180, Top = 74, Width = 75 };
                var cancel = new Button { Text = "取消", DialogResult = DialogResult.Cancel, Left = 261, Top = 74, Width = 75 };
                f.Controls.Add(l); f.Controls.Add(t); f.Controls.Add(ok); f.Controls.Add(cancel);
                f.AcceptButton = ok; f.CancelButton = cancel;
                if (f.ShowDialog() == DialogResult.OK) result = t.Text;
            }
            return result;
        }
    }
}
