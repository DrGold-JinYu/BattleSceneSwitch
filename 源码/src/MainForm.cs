using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Text;
using System.Windows.Forms;

namespace BattleSceneSwitchHost
{
    internal static class Palette
    {
        public static readonly Color Background = Color.FromArgb(13, 15, 20);
        public static readonly Color Header = Color.FromArgb(9, 11, 15);
        public static readonly Color Surface = Color.FromArgb(23, 27, 35);
        public static readonly Color SurfaceAlt = Color.FromArgb(31, 36, 46);
        public static readonly Color Line = Color.FromArgb(47, 54, 68);
        public static readonly Color Code = Color.FromArgb(10, 12, 17);
        public static readonly Color Text = Color.FromArgb(232, 235, 242);
        public static readonly Color Muted = Color.FromArgb(148, 157, 174);
        public static readonly Color Gold = Color.FromArgb(222, 186, 106);
        public static readonly Color GoldDim = Color.FromArgb(98, 82, 48);
        public static readonly Color Green = Color.FromArgb(131, 198, 145);
        public static readonly Color Red = Color.FromArgb(232, 113, 113);
    }

    internal sealed class CardPanel : Panel
    {
        public CardPanel()
        {
            BackColor = Palette.Surface;
            DoubleBuffered = true;
            Padding = new Padding(16);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            using (Pen pen = new Pen(Palette.Line))
            {
                e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
            }
        }
    }

    public sealed class MainForm : Form
    {
        private readonly string _root, _configPath, _rulesPath, _runtimePath, _dllPath, _nativeLog, _loaderLog;
        private readonly string _shutdownRequestPath, _shutdownReadyPath;
        private readonly List<string> _startupMessages = new List<string>();
        private readonly Timer _timer = new Timer();
        private readonly List<Button> _navButtons = new List<Button>();
        private readonly List<Panel> _pages = new List<Panel>();

        private AppConfig _config = new AppConfig();
        private RuleDoc _doc;
        private DateTime _rulesStampUtc;
        private DateTime _logStampUtc;
        private long _logLength = -1;
        private DateTime _nextAutoInject = DateTime.MinValue;
        private int _initialPage;
        private bool _closing;
        private bool _exiting;
        private bool _trayHintShown;
        private int _warnedForeignModulePid;
        private bool _mapQueryBusy;
        private NotifyIcon _trayIcon;

        private Panel _host;
        private Label _lblProcessValue, _lblProcessSub, _lblInjectionValue, _lblInjectionSub;
        private Label _lblModeValue, _lblModeSub, _lblLast, _lblRulesStatus, _lblSettingsStatus;
        private Button _btnInject;
        private TextBox _txtLog, _txtRules;
        private ComboBox _cmbTemplates;
        private Label _lblTemplateHelp;
        private Panel _ruleHelpPage, _ruleTemplatePage;
        private Button _ruleHelpTab, _ruleTemplateTab;
        private CheckBox _chkEnable, _chkAutoInject, _chkReloadOnChange, _chkLogSkills, _chkMinimizeToTray;
        private NumericUpDown _numPoll, _numNativePoll, _numHold, _numFadeOut, _numFadeIn;
        private ToolStripStatusLabel _stripLabel;

        private sealed class TemplateItem
        {
            public string Label;
            public string Description;
            public string Json;
            public override string ToString() { return Label; }
        }

        private readonly List<TemplateItem> _templates = new List<TemplateItem>();

        public MainForm()
        {
            _root = AppDomain.CurrentDomain.BaseDirectory;
            _configPath = Path.Combine(_root, "config.json");
            _rulesPath = Path.Combine(_root, "rules.json");
            _runtimePath = Path.Combine(_root, "runtime_rules.tsv");
            _dllPath = Path.Combine(_root, "battlesceneswitch.dll");
            _nativeLog = Path.Combine(_root, "logs", "native.log");
            _loaderLog = Path.Combine(_root, "logs", "loader.log");
            _shutdownRequestPath = Path.Combine(_root, "shutdown.request");
            _shutdownReadyPath = Path.Combine(_root, "shutdown.ready");
            try
            {
                if (File.Exists(_shutdownRequestPath)) File.Delete(_shutdownRequestPath);
                if (File.Exists(_shutdownReadyPath)) File.Delete(_shutdownReadyPath);
            }
            catch { }

            Text = "BattleSceneSwitch 2.1.0 — 战斗背景切换控制台";
            Width = 1240;
            Height = 840;
            MinimumSize = new Size(1020, 690);
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Palette.Background;
            ForeColor = Palette.Text;
            Font = new Font("Microsoft YaHei UI", 9F);
            AutoScaleMode = AutoScaleMode.Dpi;
            DoubleBuffered = true;

            int envTab;
            if (int.TryParse(Environment.GetEnvironmentVariable("BSS_INITIAL_TAB") ?? "", out envTab) && envTab >= 0 && envTab <= 3)
                _initialPage = envTab;

            try { _config = SettingsStore.LoadOrCreate(_configPath); }
            catch (Exception ex)
            {
                _config = new AppConfig();
                _startupMessages.Add("config.json 无法解析，本次使用默认设置但不覆盖原文件。\r\n" + ex.Message);
            }

            BuildUi();
            SetupTray();
            PopulateTemplates();
            BindSettings();
            LoadRulesAtStartup();
            try
            {
                int n = SettingsStore.WriteRuntime(_runtimePath, _doc ?? new RuleDoc(), _config);
                AppendLoaderLog("UI 启动；已写入 runtime_rules.tsv（" + n.ToString() + " 条启用规则）");
            }
            catch (Exception ex) { _startupMessages.Add("写入 runtime_rules.tsv 失败：" + ex.Message); }

            _timer.Interval = Math.Max(100, _config.PollMs);
            _timer.Tick += Timer_Tick;
            FormClosing += MainForm_FormClosing;
            Shown += delegate
            {
                ShowPage(_initialPage);
                _timer.Start();
                UpdateStatusUi();
                RefreshLog();
                if (_startupMessages.Count > 0)
                    MessageBox.Show(this, string.Join("\r\n\r\n", _startupMessages.ToArray()), "BattleSceneSwitch 启动提示", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            };
            FormClosed += delegate
            {
                _closing = true; _timer.Stop(); _timer.Dispose();
                if (_trayIcon != null) { _trayIcon.Visible = false; _trayIcon.Dispose(); _trayIcon = null; }
            };
        }

        // ------------------------------------------------------------- tray ---

        private void SetupTray()
        {
            _trayIcon = new NotifyIcon();
            _trayIcon.Icon = SystemIcons.Application;
            _trayIcon.Text = "BattleSceneSwitch 2.1.0 · 后台运行";
            ContextMenuStrip menu = new ContextMenuStrip();
            menu.Items.Add("打开控制面板", null, delegate { RestoreFromTray(); });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("退出并卸载 DLL", null, delegate { ExitAndUnload(false); });
            _trayIcon.ContextMenuStrip = menu;
            _trayIcon.DoubleClick += delegate { RestoreFromTray(); };
            _trayIcon.Visible = true;
        }

        private void RestoreFromTray()
        {
            if (_closing || IsDisposed) return;
            Show();
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Activate();
            BringToFront();
            UpdateStatusUi();
            RefreshLog();
        }

        private void HideToTray()
        {
            Hide();
            if (!_trayHintShown && _trayIcon != null)
            {
                _trayHintShown = true;
                _trayIcon.ShowBalloonTip(2500, "BattleSceneSwitch 仍在后台运行",
                    "关闭窗口不会停止规则。双击托盘图标恢复窗口；右键托盘图标选择“退出并卸载 DLL”可完全退出。",
                    ToolTipIcon.Info);
            }
        }

        private void MainForm_FormClosing(object sender, FormClosingEventArgs e)
        {
            AppendLoaderLog("窗口关闭请求：reason=" + e.CloseReason.ToString() + "，minimize_to_tray=" + (_config.MinimizeToTray ? "true" : "false"));
            if (!_exiting && _config.MinimizeToTray &&
                e.CloseReason != CloseReason.WindowsShutDown && e.CloseReason != CloseReason.TaskManagerClosing)
            {
                e.Cancel = true;
                HideToTray();
                return;
            }
            if (!_exiting)
            {
                _exiting = true;
                _timer.Stop();
                TryUnloadManagedDll();
                if (_trayIcon != null) _trayIcon.Visible = false;
            }
        }

        private void ExitAndUnload(bool confirm)
        {
            if (_exiting) return;
            if (confirm)
            {
                DialogResult answer = MessageBox.Show(this,
                    "确定退出控制面板并卸载游戏内 DLL 吗？\r\n\r\n已注入的规则会停止；若当前有锁定中的背景，会先恢复原图再卸载。",
                    "退出并卸载 DLL", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
                if (answer != DialogResult.Yes) return;
            }
            _exiting = true;
            _timer.Stop();
            bool ok = TryUnloadManagedDll();
            if (!ok)
            {
                _exiting = false;
                _timer.Start();
                UpdateStatusUi();
                RefreshLog();
                MessageBox.Show(this,
                    "未能在 8 秒内确认 DLL 已卸载；控制面板保持打开。\r\n\r\n" +
                    "未处理的退出请求已撤回，插件仍会保持启用。\r\n" +
                    "请查看到达战斗帧后重试，或直接关闭游戏进程（游戏退出后 DLL 必然卸载）。\r\n\r\n" +
                    "详情见 logs\\loader.log 与 logs\\native.log。",
                    "退出并卸载 DLL", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
            Close();
        }

        private bool TryUnloadManagedDll()
        {
            int pid = NativeBridge.FindGamePid();
            if (pid == 0) { AppendLoaderLog("退出：未发现游戏进程，无需卸载 DLL"); return true; }
            string loadedPath = LoadedModulePath(pid);
            if (loadedPath.Length == 0)
            {
                AppendLoaderLog("退出：battlesceneswitch.dll 当前未加载，无需卸载");
                return true;
            }
            if (!IsOurLoadedModule(loadedPath))
            {
                AppendLoaderLog("退出：游戏内的是另一个副本的 DLL（" + loadedPath + "），本面板不能为它发送卸载请求；请直接退出游戏进程。");
                return false;
            }
            try
            {
                if (File.Exists(_shutdownReadyPath)) File.Delete(_shutdownReadyPath);
                File.WriteAllText(_shutdownRequestPath, "shutdown\n", new UTF8Encoding(false));
                AppendLoaderLog("退出：请求插件恢复原背景、解除钩子并卸载 DLL（PID " + pid.ToString() + "）");
                DateTime deadline = DateTime.UtcNow.AddSeconds(8);
                while (DateTime.UtcNow < deadline)
                {
                    if (File.Exists(_shutdownReadyPath)) break;
                    if (!NativeBridge.IsModuleLoaded(pid, "battlesceneswitch.dll")) break;
                    System.Threading.Thread.Sleep(50);
                }
                if (!File.Exists(_shutdownReadyPath) && NativeBridge.IsModuleLoaded(pid, "battlesceneswitch.dll"))
                {
                    try { if (File.Exists(_shutdownRequestPath)) File.Delete(_shutdownRequestPath); } catch { }
                    AppendLoaderLog("退出：等待插件解除钩子超时（8 秒），已撤回未处理的 shutdown.request；插件保持启用，DLL 保留加载。游戏不在战斗帧时可能无法处理退出请求；可直接退出游戏。");
                    return false;
                }
                try { if (File.Exists(_shutdownReadyPath)) File.Delete(_shutdownReadyPath); } catch { }
                try { if (File.Exists(_shutdownRequestPath)) File.Delete(_shutdownRequestPath); } catch { }
                string error;
                bool unloaded = NativeBridge.TryUnloadModule(pid, "battlesceneswitch.dll", out error);
                if (!unloaded)
                {
                    AppendLoaderLog("退出：FreeLibrary 卸载失败：" + (error ?? "unknown"));
                    return false;
                }
                AppendLoaderLog("退出：DLL 已从游戏进程卸载（PID " + pid.ToString() + "）");
                return true;
            }
            catch (Exception ex)
            {
                AppendLoaderLog("退出：卸载流程异常：" + ex.Message);
                try { if (File.Exists(_shutdownRequestPath)) File.Delete(_shutdownRequestPath); } catch { }
                return false;
            }
        }

        // ----------------------------------------------------------- chrome ---

        private void BuildUi()
        {
            TableLayoutPanel shell = new TableLayoutPanel
            {
                Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Margin = new Padding(0), BackColor = Palette.Background
            };
            shell.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            shell.RowStyles.Add(new RowStyle(SizeType.Absolute, 82));
            shell.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));
            shell.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            Panel header = new Panel { Dock = DockStyle.Fill, BackColor = Palette.Header, Margin = new Padding(0) };
            Label brand = new Label
            {
                Text = "BATTLESCENESWITCH", Font = new Font("Segoe UI", 20F, FontStyle.Bold), ForeColor = Palette.Gold,
                AutoSize = true, Location = new Point(26, 12)
            };
            Label tagline = new Label
            {
                Text = "LIMBUS COMPANY  ·  战斗背景切换控制台", Font = new Font(Font.FontFamily, 9F), ForeColor = Palette.Muted,
                AutoSize = true, Location = new Point(28, 51)
            };
            Label version = new Label
            {
                Text = "v2.1.0   /   LOCAL ONLY   /   2026-12-26", AutoSize = true, ForeColor = Palette.Muted,
                Font = new Font("Consolas", 9F)
            };
            Panel goldLine = new Panel { Dock = DockStyle.Bottom, Height = 2, BackColor = Palette.GoldDim };
            header.Controls.Add(brand); header.Controls.Add(tagline); header.Controls.Add(version); header.Controls.Add(goldLine);
            header.Resize += delegate { version.Location = new Point(Math.Max(400, header.ClientSize.Width - version.Width - 28), 30); };

            FlowLayoutPanel nav = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill, BackColor = Palette.Background, Margin = new Padding(0),
                Padding = new Padding(22, 5, 0, 0), WrapContents = false
            };
            AddNavButton(nav, "状态总览", 0);
            AddNavButton(nav, "规则工坊", 1);
            AddNavButton(nav, "运行设置", 2);
            AddNavButton(nav, "兼容与许可", 3);

            _host = new Panel { Dock = DockStyle.Fill, BackColor = Palette.Background, Padding = new Padding(26, 8, 26, 14), Margin = new Padding(0) };
            _pages.Add(BuildStatusPage());
            _pages.Add(BuildRulesPage());
            _pages.Add(BuildSettingsPage());
            _pages.Add(BuildAboutPage());
            foreach (Panel pg in _pages) { pg.Dock = DockStyle.Fill; pg.Visible = false; _host.Controls.Add(pg); }

            shell.Controls.Add(header, 0, 0);
            shell.Controls.Add(nav, 0, 1);
            shell.Controls.Add(_host, 0, 2);

            StatusStrip strip = new StatusStrip { BackColor = Palette.Header, SizingGrip = false };
            _stripLabel = new ToolStripStatusLabel("就绪") { ForeColor = Palette.Muted, Spring = true, TextAlign = ContentAlignment.MiddleLeft };
            strip.Items.Add(_stripLabel);

            Controls.Add(shell);
            Controls.Add(strip);
        }

        private void AddNavButton(FlowLayoutPanel nav, string text, int index)
        {
            Button b = new Button
            {
                Text = text, Width = 112, Height = 34, FlatStyle = FlatStyle.Flat, BackColor = Palette.Background,
                ForeColor = Palette.Muted, Font = new Font(Font.FontFamily, 9.5F), Margin = new Padding(0, 0, 7, 0),
                Cursor = Cursors.Hand, TabStop = false
            };
            b.FlatAppearance.BorderSize = 0;
            b.FlatAppearance.MouseOverBackColor = Palette.SurfaceAlt;
            b.Click += delegate { ShowPage(index); };
            nav.Controls.Add(b);
            _navButtons.Add(b);
        }

        private void ShowPage(int index)
        {
            if (index < 0 || index >= _pages.Count) return;
            for (int i = 0; i < _pages.Count; i++)
            {
                _pages[i].Visible = i == index;
                _navButtons[i].BackColor = i == index ? Palette.SurfaceAlt : Palette.Background;
                _navButtons[i].ForeColor = i == index ? Palette.Gold : Palette.Muted;
                _navButtons[i].Font = new Font(Font.FontFamily, i == index ? 9.8F : 9.5F, i == index ? FontStyle.Bold : FontStyle.Regular);
            }
        }

        private Button StyledButton(string text, EventHandler click, bool primary, int width)
        {
            Button b = new Button
            {
                Text = text, Width = width, Height = 30, FlatStyle = FlatStyle.Flat, Font = new Font(Font.FontFamily, 9F),
                Margin = new Padding(0, 0, 7, 0), Cursor = Cursors.Hand
            };
            if (primary) { b.BackColor = Palette.Gold; b.ForeColor = Color.FromArgb(20, 22, 26); b.FlatAppearance.BorderSize = 0; b.Font = new Font(Font.FontFamily, 9F, FontStyle.Bold); }
            else { b.BackColor = Palette.SurfaceAlt; b.ForeColor = Palette.Text; b.FlatAppearance.BorderSize = 1; b.FlatAppearance.BorderColor = Palette.Line; }
            b.FlatAppearance.MouseOverBackColor = primary ? Color.FromArgb(238, 204, 128) : Color.FromArgb(43, 49, 62);
            b.Click += click;
            return b;
        }

        private Label TextLabel(string text, float size, Color color, bool bold, bool autoSize)
        {
            return new Label
            {
                Text = text, Font = new Font(Font.FontFamily, size, bold ? FontStyle.Bold : FontStyle.Regular),
                ForeColor = color, AutoSize = autoSize, BackColor = Color.Transparent
            };
        }

        private TableLayoutPanel NewPageRoot(string title, string subtitle)
        {
            TableLayoutPanel root = new TableLayoutPanel
            {
                Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Margin = new Padding(0), BackColor = Palette.Background
            };
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 58));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            Panel head = new Panel { Dock = DockStyle.Fill, Margin = new Padding(0) };
            Label l1 = new Label
            {
                Text = title, Font = new Font(Font.FontFamily, 17F, FontStyle.Bold), ForeColor = Palette.Text,
                AutoSize = true, Location = new Point(0, 0)
            };
            Label l2 = new Label
            {
                Text = subtitle, Font = new Font(Font.FontFamily, 9F), ForeColor = Palette.Muted,
                AutoSize = true, Location = new Point(1, 33)
            };
            head.Controls.Add(l1); head.Controls.Add(l2);
            root.Controls.Add(head, 0, 0);
            return root;
        }

        private CardPanel MakeCard(Padding margin, Padding padding)
        {
            return new CardPanel { Dock = DockStyle.Fill, Margin = margin, Padding = padding };
        }

        // ---------------------------------------------------------- status ---

        private Panel BuildStatusPage()
        {
            TableLayoutPanel root = NewPageRoot("状态总览", "连接状态、规则模式与原生插件实时日志");
            TableLayoutPanel content = new TableLayoutPanel
            {
                Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Margin = new Padding(0), BackColor = Palette.Background
            };
            content.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            content.RowStyles.Add(new RowStyle(SizeType.Absolute, 120));
            content.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));
            content.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            TableLayoutPanel cards = new TableLayoutPanel
            {
                Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1, Margin = new Padding(0), BackColor = Palette.Background
            };
            cards.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.33F));
            cards.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.33F));
            cards.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.34F));
            cards.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            cards.Controls.Add(MakeStatCard("游戏进程", "等待游戏", "请启动 LimbusCompany.exe", 0, out _lblProcessValue, out _lblProcessSub), 0, 0);
            cards.Controls.Add(MakeStatCard("原生模块", "未注入", "battlesceneswitch.dll", 1, out _lblInjectionValue, out _lblInjectionSub), 1, 0);
            cards.Controls.Add(MakeStatCard("运行模式", "检查中", "", 2, out _lblModeValue, out _lblModeSub), 2, 0);
            content.Controls.Add(cards, 0, 0);

            TableLayoutPanel actionRow = new TableLayoutPanel
            {
                Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = new Padding(0), BackColor = Palette.Background
            };
            actionRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            actionRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            _lblLast = new Label
            {
                Text = "最近事件：—", ForeColor = Palette.Muted, Font = new Font(Font.FontFamily, 9F),
                AutoSize = false, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true
            };
            FlowLayoutPanel actions = new FlowLayoutPanel
            {
                AutoSize = true, Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft, WrapContents = false,
                BackColor = Palette.Background, Margin = new Padding(0)
            };
            _btnInject = StyledButton("立即注入 / 重新连接", BtnInject_Click, true, 168);
            Button openLogs = StyledButton("打开日志目录", delegate { OpenPath(Path.Combine(_root, "logs")); }, false, 112);
            actions.Controls.Add(_btnInject);
            actions.Controls.Add(openLogs);
            actionRow.Controls.Add(_lblLast, 0, 0);
            actionRow.Controls.Add(actions, 1, 0);
            content.Controls.Add(actionRow, 0, 1);

            CardPanel logCard = MakeCard(new Padding(0, 0, 0, 0), new Padding(14, 11, 14, 12));
            TableLayoutPanel logLayout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Margin = new Padding(0), BackColor = Palette.Surface
            };
            logLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            logLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 32));
            logLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            TableLayoutPanel logHeader = new TableLayoutPanel
            {
                Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = new Padding(0), BackColor = Palette.Surface
            };
            logHeader.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            logHeader.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            Label logTitle = new Label
            {
                Text = "实时诊断日志   ·   logs/native.log", ForeColor = Palette.Muted,
                Font = new Font(Font.FontFamily, 8.5F, FontStyle.Bold), Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft
            };
            Button queryMap = StyledButton("查询当前地图", BtnQueryMap_Click, false, 112);
            queryMap.Dock = DockStyle.Fill;
            queryMap.Margin = new Padding(0);
            logHeader.Controls.Add(logTitle, 0, 0);
            logHeader.Controls.Add(queryMap, 1, 0);
            _txtLog = new TextBox
            {
                Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false, BorderStyle = BorderStyle.None,
                Font = new Font("Consolas", 9.5F), BackColor = Palette.Code, ForeColor = Color.FromArgb(191, 199, 213),
                Dock = DockStyle.Fill, Margin = new Padding(0)
            };
            logLayout.Controls.Add(logHeader, 0, 0);
            logLayout.Controls.Add(_txtLog, 0, 1);
            logCard.Controls.Add(logLayout);
            content.Controls.Add(logCard, 0, 2);

            root.Controls.Add(content, 0, 1);
            return root;
        }

        private CardPanel MakeStatCard(string caption, string initialValue, string initialSub, int slot, out Label value, out Label sub)
        {
            Padding pm = new Padding(slot == 0 ? 0 : 7, 0, slot == 2 ? 0 : 7, 0);
            CardPanel card = MakeCard(pm, new Padding(17, 12, 17, 11));
            TableLayoutPanel tl = new TableLayoutPanel
            {
                Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Margin = new Padding(0), BackColor = Palette.Surface
            };
            tl.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            tl.RowStyles.Add(new RowStyle(SizeType.Absolute, 22));
            tl.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            tl.RowStyles.Add(new RowStyle(SizeType.Absolute, 22));
            Label cap = new Label
            {
                Text = caption, ForeColor = Palette.Muted, Font = new Font(Font.FontFamily, 8.5F, FontStyle.Bold),
                Dock = DockStyle.Fill, TextAlign = ContentAlignment.BottomLeft, Margin = new Padding(0)
            };
            value = new Label
            {
                Text = initialValue, ForeColor = Palette.Text, Font = new Font(Font.FontFamily, 15.5F, FontStyle.Bold),
                Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true, Margin = new Padding(0)
            };
            sub = new Label
            {
                Text = initialSub, ForeColor = Palette.Muted, Font = new Font(Font.FontFamily, 8.5F),
                Dock = DockStyle.Fill, TextAlign = ContentAlignment.TopLeft, AutoEllipsis = true, Margin = new Padding(0)
            };
            tl.Controls.Add(cap, 0, 0); tl.Controls.Add(value, 0, 1); tl.Controls.Add(sub, 0, 2);
            card.Controls.Add(tl);
            return card;
        }

        // ----------------------------------------------------------- rules ---

        private Panel BuildRulesPage()
        {
            TableLayoutPanel root = NewPageRoot("规则工坊",
                "条件规则 · priority 大者优先 · 条件失效满 release_hold_ms 后交接下一规则或恢复原地图 · personality_id=0 表示任意友方 · keyword 用枚举名");
            TableLayoutPanel content = new TableLayoutPanel
            {
                Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = new Padding(0), BackColor = Palette.Background
            };
            content.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            content.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 430));
            content.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            CardPanel editorCard = MakeCard(new Padding(0, 0, 10, 0), new Padding(14, 12, 14, 14));
            TableLayoutPanel editorLayout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Margin = new Padding(0), BackColor = Palette.Surface
            };
            editorLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            editorLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));
            editorLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
            editorLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            FlowLayoutPanel toolbar = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill, WrapContents = false, BackColor = Palette.Surface, Margin = new Padding(0), Padding = new Padding(0)
            };
            Button bValidate = StyledButton("校验", delegate { ValidateRulesAndShow(); }, false, 54);
            Button bFormat = StyledButton("校验并格式化", BtnFormatRules_Click, false, 102);
            Button bSave = StyledButton("保存并应用", BtnSaveRules_Click, true, 100);
            Button bReload = StyledButton("从磁盘重载", delegate { LoadRulesFromDisk(true); }, false, 100);
            Button bImportBg = StyledButton("导入自定义背景", BtnImportCustomBackground_Click, false, 124);
            toolbar.Controls.Add(bValidate); toolbar.Controls.Add(bFormat); toolbar.Controls.Add(bSave); toolbar.Controls.Add(bReload); toolbar.Controls.Add(bImportBg);
            editorLayout.Controls.Add(toolbar, 0, 0);
            _lblRulesStatus = new Label
            {
                Text = "尚未校验。", ForeColor = Palette.Muted, Font = new Font(Font.FontFamily, 8.8F),
                Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true, Margin = new Padding(0)
            };
            editorLayout.Controls.Add(_lblRulesStatus, 0, 1);
            _txtRules = new TextBox
            {
                Multiline = true, AcceptsReturn = true, AcceptsTab = true, WordWrap = false, ScrollBars = ScrollBars.Both,
                BorderStyle = BorderStyle.None, Font = new Font("Consolas", 10F), BackColor = Palette.Code,
                ForeColor = Color.FromArgb(208, 214, 225), Dock = DockStyle.Fill, Margin = new Padding(0)
            };
            editorLayout.Controls.Add(_txtRules, 0, 2);
            editorCard.Controls.Add(editorLayout);
            content.Controls.Add(editorCard, 0, 0);

            TableLayoutPanel side = new TableLayoutPanel
            {
                Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Margin = new Padding(0), BackColor = Palette.Background
            };
            side.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            side.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
            side.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            FlowLayoutPanel sideTabs = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill, Margin = new Padding(0), Padding = new Padding(0), BackColor = Palette.Background, WrapContents = false
            };
            _ruleHelpTab = StyledButton("条件速查", delegate { ShowRuleSide(0); }, false, 118);
            _ruleTemplateTab = StyledButton("插入条件模板", delegate { ShowRuleSide(1); }, false, 132);
            _ruleHelpTab.FlatAppearance.BorderSize = 0;
            _ruleTemplateTab.FlatAppearance.BorderSize = 0;
            _ruleHelpTab.Margin = new Padding(0, 0, 6, 0);
            _ruleTemplateTab.Margin = new Padding(0);
            sideTabs.Controls.Add(_ruleHelpTab);
            sideTabs.Controls.Add(_ruleTemplateTab);
            side.Controls.Add(sideTabs, 0, 0);

            Panel sideBody = new Panel { Dock = DockStyle.Fill, Margin = new Padding(0), BackColor = Palette.Surface };

            CardPanel helpCard = MakeCard(new Padding(0), new Padding(15, 12, 15, 12));
            helpCard.Margin = new Padding(0);
            TableLayoutPanel helpLayout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Margin = new Padding(0), BackColor = Palette.Surface
            };
            helpLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            helpLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 25));
            helpLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            Label helpTitle = new Label
            {
                Text = "条件速查（condition.type）", Font = new Font(Font.FontFamily, 9.5F, FontStyle.Bold), ForeColor = Palette.Gold,
                Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft
            };
            Panel helpScroll = new Panel
            {
                Dock = DockStyle.Fill, AutoScroll = true, Margin = new Padding(0), BackColor = Palette.Surface
            };
            TableLayoutPanel conditionList = new TableLayoutPanel
            {
                Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 1,
                Margin = new Padding(0), BackColor = Palette.Surface
            };
            conditionList.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            string[,] conditionHelp = new string[,]
            {
                { "always", "成立：进入战斗后始终成立。释放：离开战斗或总开关关闭。" },
                { "has_active_buff", "成立：存在人格匹配的友方拥有 keyword 激活 Buff。释放：不再有任何匹配友方拥有该 Buff 后，经 release_hold_ms 释放。可写 display_name。" },
                { "round_start_buff_stack_equals", "成立：回合开始时，存在人格匹配的友方 keyword 层数 == stack（0–999）。释放：本回合内不再有匹配友方满足该层数后，经 release_hold_ms 释放；下一回合重新判定。" },
                { "round_start_without_buff", "成立：回合开始时，存在人格匹配的友方没有 keyword Buff。释放：本回合内不再有匹配友方缺少该 Buff 后，经 release_hold_ms 释放；下一回合重新判定。" },
                { "round_end_buff_transition", "成立：本回合内出现过 from_keyword，回合结束同单位仍有 keyword。释放：不再有任何匹配友方拥有 keyword 后，经 release_hold_ms 释放。" },
                { "skill_use", "成立：人格匹配的友方使用 skill_id 技能。释放：skill_only 到整段技能结束、coin_only 到指定硬币结束，再经 release_hold_ms；battle 保持到本场战斗结束。coin_index 0 起（0=第1枚，省略或 -1=不限）。" }
            };
            int conditionRow = 0;
            for (int h = 0; h < conditionHelp.GetLength(0); h++)
            {
                Label nameLabel = new Label
                {
                    Text = conditionHelp[h, 0], AutoSize = true, Font = new Font(Font.FontFamily, 8.8F, FontStyle.Bold),
                    ForeColor = Palette.Gold, Margin = new Padding(0, 2, 0, 0), BackColor = Palette.Surface
                };
                Label descLabel = new Label
                {
                    Text = conditionHelp[h, 1], AutoSize = true, MaximumSize = new Size(408, 0),
                    Font = new Font(Font.FontFamily, 8.5F), ForeColor = Palette.Muted, Margin = new Padding(0),
                    BackColor = Palette.Surface
                };
                conditionList.Controls.Add(nameLabel, 0, conditionRow++);
                conditionList.Controls.Add(descLabel, 0, conditionRow++);
            }
            helpScroll.Controls.Add(conditionList);
            helpLayout.Controls.Add(helpTitle, 0, 0);
            helpLayout.Controls.Add(helpScroll, 0, 1);
            helpCard.Controls.Add(helpLayout);

            CardPanel templateCard = MakeCard(new Padding(0), new Padding(15, 12, 15, 12));
            templateCard.Margin = new Padding(0);
            TableLayoutPanel templateLayout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5, Margin = new Padding(0), BackColor = Palette.Surface
            };
            templateLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            templateLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 24));
            templateLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
            templateLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            templateLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));
            templateLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            templateLayout.Controls.Add(new Label
            {
                Text = "插入条件模板", Font = new Font(Font.FontFamily, 9.5F, FontStyle.Bold), ForeColor = Palette.Gold,
                Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft
            }, 0, 0);
            _cmbTemplates = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList, FlatStyle = FlatStyle.Flat, BackColor = Palette.SurfaceAlt,
                ForeColor = Palette.Text, Font = new Font(Font.FontFamily, 8.8F), Dock = DockStyle.Fill,
                DropDownHeight = 320
            };
            _cmbTemplates.SelectedIndexChanged += delegate { UpdateTemplateDescription(); };
            templateLayout.Controls.Add(_cmbTemplates, 0, 1);
            _lblTemplateHelp = new Label
            {
                Text = "请选择一个模板查看说明。", ForeColor = Palette.Text, Font = new Font(Font.FontFamily, 8.6F),
                Dock = DockStyle.Top, Margin = new Padding(0), AutoSize = true, MaximumSize = new Size(408, 0)
            };
            templateLayout.Controls.Add(_lblTemplateHelp, 0, 2);
            Button bInsert = StyledButton("追加模板规则到 JSON", BtnInsertTemplate_Click, false, 280);
            bInsert.Dock = DockStyle.Fill;
            templateLayout.Controls.Add(bInsert, 0, 3);
            templateCard.Controls.Add(templateLayout);

            _ruleHelpPage = helpCard;
            _ruleTemplatePage = templateCard;
            sideBody.Controls.Add(templateCard);
            sideBody.Controls.Add(helpCard);
            side.Controls.Add(sideBody, 0, 1);
            content.Controls.Add(side, 1, 0);
            ShowRuleSide(0);
            root.Controls.Add(content, 0, 1);
            return root;
        }

        // -------------------------------------------------------- settings ---

        private void ShowRuleSide(int index)
        {
            if (_ruleHelpPage == null || _ruleTemplatePage == null) return;
            _ruleHelpPage.Visible = index == 0;
            _ruleTemplatePage.Visible = index == 1;
            _ruleHelpTab.BackColor = index == 0 ? Palette.SurfaceAlt : Palette.Background;
            _ruleHelpTab.ForeColor = index == 0 ? Palette.Gold : Palette.Muted;
            _ruleTemplateTab.BackColor = index == 1 ? Palette.SurfaceAlt : Palette.Background;
            _ruleTemplateTab.ForeColor = index == 1 ? Palette.Gold : Palette.Muted;
            _ruleHelpTab.Font = new Font(Font.FontFamily, 9F, index == 0 ? FontStyle.Bold : FontStyle.Regular);
            _ruleTemplateTab.Font = new Font(Font.FontFamily, 9F, index == 1 ? FontStyle.Bold : FontStyle.Regular);
        }

        private Panel BuildSettingsPage()
        {
            TableLayoutPanel root = NewPageRoot("运行设置", "总开关、自动注入、切换淡化与原生轮询节奏；保存后立即生效");
            TableLayoutPanel content = new TableLayoutPanel
            {
                Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, Margin = new Padding(0), BackColor = Palette.Background
            };
            content.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            content.RowStyles.Add(new RowStyle(SizeType.Absolute, 152));
            content.RowStyles.Add(new RowStyle(SizeType.Absolute, 188));
            content.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));
            content.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            CardPanel autoCard = MakeCard(new Padding(0, 0, 0, 8), new Padding(16, 12, 16, 12));
            TableLayoutPanel autoLayout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 4, Margin = new Padding(0), BackColor = Palette.Surface
            };
            autoLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50)); autoLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            autoLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 28));
            autoLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 33)); autoLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 33)); autoLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 34));
            Label autoTitle = new Label
            {
                Text = "自动化与连接", Font = new Font(Font.FontFamily, 9.5F, FontStyle.Bold), ForeColor = Palette.Gold,
                Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft
            };
            _chkEnable = MakeCheck("启用插件（总开关）");
            _chkAutoInject = MakeCheck("检测到游戏后自动注入");
            _chkReloadOnChange = MakeCheck("rules.json 外部变化时自动校验并应用");
            _chkLogSkills = MakeCheck("记录每次技能释放（便于查找技能 ID）");
            _chkMinimizeToTray = MakeCheck("关闭窗口时最小化到系统托盘（后台运行）");
            autoLayout.Controls.Add(autoTitle, 0, 0); autoLayout.SetColumnSpan(autoTitle, 2);
            autoLayout.Controls.Add(_chkEnable, 0, 1); autoLayout.Controls.Add(_chkAutoInject, 1, 1);
            autoLayout.Controls.Add(_chkReloadOnChange, 0, 2); autoLayout.Controls.Add(_chkLogSkills, 1, 2);
            autoLayout.Controls.Add(_chkMinimizeToTray, 0, 3);
            FlowLayoutPanel fadePanel = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill, FlowDirection = FlowDirection.LeftToRight, WrapContents = false,
                BackColor = Palette.Surface, Margin = new Padding(0), Padding = new Padding(0)
            };
            fadePanel.Controls.Add(new Label
            {
                Text = "背景切换：旧背景淡出", AutoSize = true, ForeColor = Palette.Text,
                Font = new Font(Font.FontFamily, 9F), Margin = new Padding(0, 6, 4, 0), BackColor = Palette.Surface
            });
            _numFadeOut = MakeNumber(); _numFadeOut.Width = 58; _numFadeOut.Margin = new Padding(0, 4, 4, 0);
            fadePanel.Controls.Add(_numFadeOut);
            fadePanel.Controls.Add(new Label
            {
                Text = "ms  新背景淡入", AutoSize = true, ForeColor = Palette.Text,
                Font = new Font(Font.FontFamily, 9F), Margin = new Padding(0, 6, 4, 0), BackColor = Palette.Surface
            });
            _numFadeIn = MakeNumber(); _numFadeIn.Width = 58; _numFadeIn.Margin = new Padding(0, 4, 4, 0);
            fadePanel.Controls.Add(_numFadeIn);
            fadePanel.Controls.Add(new Label
            {
                Text = "ms（0–5000，0=无淡化）", AutoSize = true, ForeColor = Palette.Muted,
                Font = new Font(Font.FontFamily, 8.4F), Margin = new Padding(0, 6, 0, 0), BackColor = Palette.Surface
            });
            autoLayout.Controls.Add(fadePanel, 1, 3);
            autoCard.Controls.Add(autoLayout);
            content.Controls.Add(autoCard, 0, 0);

            CardPanel timingCard = MakeCard(new Padding(0, 0, 0, 8), new Padding(16, 12, 16, 12));
            TableLayoutPanel timingLayout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 4, Margin = new Padding(0), BackColor = Palette.Surface
            };
            timingLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 310));
            timingLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 110));
            timingLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            timingLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 28));
            timingLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 33)); timingLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 33)); timingLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 34));
            Label timingTitle = new Label
            {
                Text = "轮询与释放", Font = new Font(Font.FontFamily, 9.5F, FontStyle.Bold), ForeColor = Palette.Gold,
                Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft
            };
            timingLayout.Controls.Add(timingTitle, 0, 0); timingLayout.SetColumnSpan(timingTitle, 3);
            _numPoll = MakeNumber();
            _numNativePoll = MakeNumber();
            _numHold = MakeNumber();
            AddSettingRow(timingLayout, 1, "加载器轮询游戏进程间隔", _numPoll, "ms  (200–5000)", "发现游戏后自动注入的检查节奏");
            AddSettingRow(timingLayout, 2, "原生插件条件轮询间隔", _numNativePoll, "ms  (0–5000)", "0 = 每个游戏帧检测，不再等待轮询间隔；越小触发越快，CPU 占用略增");
            AddSettingRow(timingLayout, 3, "条件失效后的等待（释放或交接）", _numHold, "ms  (0–10000)", "防抖：条件持续不满足这么久才交接下一规则或恢复原背景");
            timingCard.Controls.Add(timingLayout);
            content.Controls.Add(timingCard, 0, 1);

            TableLayoutPanel saveRow = new TableLayoutPanel
            {
                Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = new Padding(0), BackColor = Palette.Background
            };
            saveRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize)); saveRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            Button save = StyledButton("保存设置并应用", BtnSaveSettings_Click, true, 154);
            save.Height = 32; save.Margin = new Padding(0, 5, 14, 0);
            _lblSettingsStatus = new Label
            {
                ForeColor = Palette.Muted, Font = new Font(Font.FontFamily, 8.8F), Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleLeft, Text = "修改后点击保存；已加载的插件约 0.5 秒内重载运行时文件。"
            };
            saveRow.Controls.Add(save, 0, 0); saveRow.Controls.Add(_lblSettingsStatus, 1, 0);
            content.Controls.Add(saveRow, 0, 2);

            CardPanel noteCard = MakeCard(new Padding(0, 0, 0, 0), new Padding(16, 12, 16, 12));
            noteCard.Dock = DockStyle.Top; noteCard.Height = 205;
            noteCard.Controls.Add(new TextBox
            {
                Multiline = true, ReadOnly = true, BorderStyle = BorderStyle.None, ScrollBars = ScrollBars.Vertical, BackColor = Palette.Surface, ForeColor = Palette.Muted,
                Font = new Font(Font.FontFamily, 8.8F), Dock = DockStyle.Fill, TabStop = false,
                Text = "行为说明\r\n• 条件成立时锁定目标背景；失效满 release_hold_ms 后，有仍成立的规则就按优先级直接交接，全部失效才恢复锁定前的地图。\r\n• 多条规则同时成立时取 priority 较大者；更高优先级规则可覆盖当前规则。\r\n• 持续保持型候选（always、Buff/回合类条件、skill_use 的 battle 模式）成为最佳候选时先暂缓 0.25 秒；等待期间 skill_only / coin_only 等临时条件仍可立即切换。\r\n• 淡出=旧层渐隐，淡入=新层渐显；两者各可填 0–5000 毫秒并同时独立计时（较长者结束后收尾，0=该方向无淡化）。官方→自定义只用淡入，自定义→官方只用淡出；官方↔官方、自定义↔自定义两侧都用。\r\n• 总开关关闭会写入 enabled=0 并释放当前覆盖，但不会卸载已注入 DLL；退出游戏或“退出并卸载 DLL”时卸载。\r\n• 关闭窗口（X）默认最小化到系统托盘并在后台继续运行；双击托盘图标恢复窗口。\r\n• 右键托盘图标→“退出并卸载 DLL”，或“兼容与许可”页的“退出并卸载 DLL”，会先恢复当前背景、解除钩子并卸载 DLL。\r\n• 取消勾选“关闭窗口时最小化到系统托盘”，关闭窗口即执行退出并卸载。\r\n• 不修改游戏文件、存档、伤害、掉落或网络数据；客户端修改风险请见 README 的“合规与风险”。"
            });
            content.Controls.Add(noteCard, 0, 3);
            root.Controls.Add(content, 0, 1);
            return root;
        }

        private CheckBox MakeCheck(string text)
        {
            return new CheckBox
            {
                Text = text, AutoSize = true, ForeColor = Palette.Text, BackColor = Palette.Surface,
                Font = new Font(Font.FontFamily, 9F), FlatStyle = FlatStyle.Flat, Margin = new Padding(0, 2, 10, 2)
            };
        }

        private NumericUpDown MakeNumber()
        {
            return new NumericUpDown
            {
                BackColor = Palette.SurfaceAlt, ForeColor = Palette.Text, BorderStyle = BorderStyle.FixedSingle,
                Width = 96, Font = new Font("Consolas", 9.5F), Margin = new Padding(0, 2, 12, 2)
            };
        }

        private void AddSettingRow(TableLayoutPanel grid, int row, string label, NumericUpDown number, string unit, string hint)
        {
            grid.Controls.Add(new Label
            {
                Text = label, ForeColor = Palette.Text, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true
            }, 0, row);
            grid.Controls.Add(number, 1, row);
            grid.Controls.Add(new Label
            {
                Text = unit + "    " + hint, ForeColor = Palette.Muted, Font = new Font(Font.FontFamily, 8.5F),
                Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true
            }, 2, row);
        }

        // ----------------------------------------------------------- about ---

        private Panel BuildAboutPage()
        {
            TableLayoutPanel root = NewPageRoot("兼容与许可", "版本、安全边界、第三方署名与文档入口");
            TableLayoutPanel content = new TableLayoutPanel
            {
                Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Margin = new Padding(0), BackColor = Palette.Background
            };
            content.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            content.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            content.RowStyles.Add(new RowStyle(SizeType.Absolute, 46));
            CardPanel card = MakeCard(new Padding(0, 0, 0, 10), new Padding(16, 14, 16, 12));
            card.Controls.Add(new TextBox
            {
                Multiline = true, ReadOnly = true, BorderStyle = BorderStyle.None, ScrollBars = ScrollBars.Vertical, TabStop = false,
                BackColor = Palette.Surface, ForeColor = Color.FromArgb(198, 205, 218), Font = new Font(Font.FontFamily, 9.2F), Dock = DockStyle.Fill,
                Text = "BattleSceneSwitch 2.1.0   |   作者：DrGold金玉   |   2026-12-26   |   非官方本地插件\r\n\r\n" +
                       "适配环境：Limbus Company / Unity 6000.3.12f1 / IL2CPP metadata v39\r\n" +
                       "验证构建：GameAssembly.dll 2026-12-24 · SHA-256 B3CEB74B…5EA59A1\r\n\r\n" +
                       "2.1.0 更新\r\n" +
                       "• 适配 2026-12-24 游戏更新：启动时从 UnityPlayer.LoadIl2CPP 恢复 234 个混淆的 IL2CPP API 导出映射。\r\n" +
                       "• 淡出/淡入分别控制旧层渐隐 / 新层渐显；各可填 0–5000 整数毫秒并独立计时（不再限于六档，0=该方向无淡化）。\r\n\r\n" +
                       "安全边界\r\n" +
                       "• 本插件在本地进程中读取 IL2CPP 元数据，并调用游戏自己的 BattleMapManager、StageController、BattleSkillViewer 接口。\r\n" +
                       "• 不修改游戏文件、资源包、存档、数值、掉落或网络数据；不隐藏模块，不绕过或修改反作弊。\r\n" +
                       "• 客户端修改仍可能违反服务条款，不能保证账号绝对安全。建议只在离线/单人普通内容中自担风险使用。\r\n\r\n" +
                       "后台运行与退出\r\n" +
                       "• 关闭窗口（X）会最小化到系统托盘，插件继续在后台运行；双击托盘图标恢复窗口。\r\n" +
                       "• 托盘右键→“退出并卸载 DLL”或本页按钮：先恢复当前背景、解除钩子，再由宿主卸载 DLL。\r\n" +
                       "• 在“运行设置”可取消“关闭窗口时最小化到系统托盘”，取消后关闭窗口即退出并卸载。\r\n\r\n" +
                       "原生钩子点\r\n" +
                       "• BattleMapManager.LateUpdate：主轮询、锁定 / 释放裁决\r\n" +
                       "• StageController.OnEndRound：回合结束时的 Buff 转化检查\r\n" +
                       "• BattleSkillViewer.StartSkillAction / EndSkillAction / EndViewer：skill_use 条件\r\n• GlobalGameManager.FixedUpdate：非战斗菜单的退出 / 卸载请求检查\r\n\r\n" +
                       "署名与许可\r\n" +
                       "• BattleSceneSwitch 作者 DrGold金玉，原创代码以 MIT License 发布（见 LICENSE）。\r\n" +
                       "• MinHook / Hacker Disassembler Engine：BSD-2-Clause，Copyright (C) 2009-2017 Tsuda Kageyu 等（见 THIRD_PARTY_LICENSES.txt）。\r\n" +
                       "• 条件模型与部分示例 Buff 词条参考 BattleBGMExtend（枫海千叶，GPL-3.0-only）；未复制其源码。\r\n" +
                       "• IL2CPP 导出名映射参考 myosotis（yuvlian，MIT）；许可文本见 THIRD_PARTY_LICENSES.txt。\r\n" +
                       "• Limbus Company / Project Moon 资产与商标归其权利人所有；本包不包含游戏资源。\r\n\r\n" +
                       "当前目录\r\n" + _root
            });
            content.Controls.Add(card, 0, 0);
            FlowLayoutPanel links = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill, BackColor = Palette.Background, Margin = new Padding(0), Padding = new Padding(0, 6, 0, 0)
            };
            links.Controls.Add(StyledButton("打开使用说明", delegate { OpenPath(Path.Combine(_root, "README_使用说明.md")); }, false, 110));
            links.Controls.Add(StyledButton("打开参考与致谢", delegate { OpenPath(Path.Combine(_root, "文档", "参考与致谢.md")); }, false, 124));
            links.Controls.Add(StyledButton("退出并卸载 DLL", delegate { ExitAndUnload(true); }, true, 132));
            content.Controls.Add(links, 0, 1);
            root.Controls.Add(content, 0, 1);
            return root;
        }

        // --------------------------------------------------------- templates ---

        private void PopulateTemplates()
        {
            _templates.Add(new TemplateItem
            {
                Label = "always — 始终成立",
                Description = "成立：进入战斗可操作阶段后始终成立。\r\n释放：离开战斗或总开关关闭。\r\n需填写：target_map；personality_id 不影响 always。",
                Json = "{\"id\":\"template_always\",\"enabled\":true,\"priority\":100,\"personality_id\":0,\"personality_name\":\"请填写：我方角色 origin ID（0=任意友方）\",\"condition\":{\"type\":\"always\"},\"target_map\":\"请填写：目标地图 preset 名或 !custom_ 背景名（不要带 BattleMapPreset_ 前缀）\",\"map_size\":0,\"preserve_camera\":true}"
            });
            _templates.Add(new TemplateItem
            {
                Label = "has_active_buff — 拥有 Buff",
                Description = "成立：存在人格匹配的友方拥有 keyword 的激活 Buff。\r\n释放：不再有任何匹配友方拥有该 Buff 后，经 release_hold_ms 释放。\r\n需填写：personality_id、keyword、target_map（display_name 可选）。",
                Json = "{\"id\":\"template_buff\",\"enabled\":true,\"priority\":100,\"personality_id\":0,\"personality_name\":\"请填写：我方角色 origin ID（0=任意友方）\",\"condition\":{\"type\":\"has_active_buff\",\"keyword\":\"请填写：BUFF_UNIQUE_KEYWORD 枚举名（区分大小写）\",\"display_name\":\"请填写：此规则的简短显示名（可留空）\"},\"target_map\":\"请填写：目标地图 preset 名或 !custom_ 背景名（不要带 BattleMapPreset_ 前缀）\",\"map_size\":0,\"preserve_camera\":true}"
            });
            _templates.Add(new TemplateItem
            {
                Label = "round_start_buff_stack_equals — 层数等于",
                Description = "成立：回合开始时，存在人格匹配的友方 keyword 层数 == stack（0–999）。\r\n释放：本回合内不再有匹配友方满足该层数后，经 release_hold_ms 释放；下一回合重新判定。\r\n需填写：personality_id、keyword、stack、target_map。",
                Json = "{\"id\":\"template_stack_eq\",\"enabled\":true,\"priority\":100,\"personality_id\":0,\"personality_name\":\"请填写：我方角色 origin ID（0=任意友方）\",\"condition\":{\"type\":\"round_start_buff_stack_equals\",\"keyword\":\"请填写：BUFF_UNIQUE_KEYWORD 枚举名（区分大小写）\",\"display_name\":\"请填写：此规则的简短显示名（可留空）\",\"stack\":0},\"target_map\":\"请填写：目标地图 preset 名或 !custom_ 背景名（不要带 BattleMapPreset_ 前缀）\",\"map_size\":0,\"preserve_camera\":true}"
            });
            _templates.Add(new TemplateItem
            {
                Label = "round_start_without_buff — 没有 Buff",
                Description = "成立：回合开始时，存在人格匹配的友方没有 keyword Buff。\r\n释放：本回合内不再有匹配友方缺少该 Buff 后，经 release_hold_ms 释放；下一回合重新判定。\r\n需填写：personality_id、keyword、target_map。",
                Json = "{\"id\":\"template_no_buff\",\"enabled\":true,\"priority\":100,\"personality_id\":0,\"personality_name\":\"请填写：我方角色 origin ID（0=任意友方）\",\"condition\":{\"type\":\"round_start_without_buff\",\"keyword\":\"请填写：BUFF_UNIQUE_KEYWORD 枚举名（区分大小写）\"},\"target_map\":\"请填写：目标地图 preset 名或 !custom_ 背景名（不要带 BattleMapPreset_ 前缀）\",\"map_size\":0,\"preserve_camera\":true}"
            });
            _templates.Add(new TemplateItem
            {
                Label = "round_end_buff_transition — 回合内转化",
                Description = "成立：本回合内出现过 from_keyword，回合结束同单位仍有 keyword。\r\n释放：不再有任何匹配友方拥有 keyword 后，经 release_hold_ms 释放。\r\n需填写：personality_id、from_keyword、keyword、target_map（display_name 可选）。",
                Json = "{\"id\":\"template_transition\",\"enabled\":true,\"priority\":100,\"personality_id\":0,\"personality_name\":\"请填写：我方角色 origin ID（0=任意友方）\",\"condition\":{\"type\":\"round_end_buff_transition\",\"from_keyword\":\"请填写：本回合开始时有的 Buff 枚举名\",\"keyword\":\"请填写：回合结束时有的 Buff 枚举名\"},\"target_map\":\"请填写：目标地图 preset 名或 !custom_ 背景名（不要带 BattleMapPreset_ 前缀）\",\"map_size\":0,\"preserve_camera\":true}"
            });
            _templates.Add(new TemplateItem
            {
                Label = "skill_use · skill_only — 到技能结束",
                Description = "成立：人格匹配的友方开始使用 skill_id 技能（从第 1 枚硬币起）。\r\n释放：整段技能结束后，经 release_hold_ms 释放。\r\n需填写：personality_id、skill_id、target_map。",
                Json = "{\"id\":\"template_skill_only\",\"enabled\":true,\"priority\":100,\"personality_id\":0,\"personality_name\":\"请填写：我方角色 origin ID（0=任意友方）\",\"condition\":{\"type\":\"skill_use\",\"skill_id\":0,\"mode\":\"skill_only\",\"skill_name\":\"请填写：技能 ID 对应的数字（见 native.log）\"},\"target_map\":\"请填写：目标地图 preset 名或 !custom_ 背景名（不要带 BattleMapPreset_ 前缀）\",\"map_size\":0,\"preserve_camera\":true}"
            });
            _templates.Add(new TemplateItem
            {
                Label = "skill_use · battle — 本场保持",
                Description = "成立：人格匹配的友方使用 skill_id 技能触发。\r\n释放：本场战斗结束、重载规则或关闭总开关；技能结束 / 新回合不会释放。\r\n需填写：personality_id、skill_id、target_map。",
                Json = "{\"id\":\"template_skill_battle\",\"enabled\":true,\"priority\":100,\"personality_id\":0,\"personality_name\":\"请填写：我方角色 origin ID（0=任意友方）\",\"condition\":{\"type\":\"skill_use\",\"skill_id\":0,\"mode\":\"battle\",\"skill_name\":\"请填写：技能 ID 对应的数字（见 native.log）\"},\"target_map\":\"请填写：目标地图 preset 名或 !custom_ 背景名（不要带 BattleMapPreset_ 前缀）\",\"map_size\":0,\"preserve_camera\":true}"
            });
            _templates.Add(new TemplateItem
            {
                Label = "skill_use + coin_index · skill_only",
                Description = "成立：人格匹配的友方使用 skill_id 技能，指定 coin_index 开始（0 起，0=第1枚，省略或 -1=不限）。\r\n释放：skill_only 从该硬币开始保持到整段技能结束，再经 release_hold_ms 释放。\r\n需填写：personality_id、skill_id、coin_index、target_map。",
                Json = "{\"id\":\"template_skill_coin\",\"enabled\":true,\"priority\":100,\"personality_id\":0,\"personality_name\":\"请填写：我方角色 origin ID（0=任意友方）\",\"condition\":{\"type\":\"skill_use\",\"skill_id\":0,\"mode\":\"skill_only\",\"coin_index\":0,\"skill_name\":\"请填写：技能 ID 对应的数字（见 native.log）\"},\"target_map\":\"请填写：目标地图 preset 名或 !custom_ 背景名（不要带 BattleMapPreset_ 前缀）\",\"map_size\":0,\"preserve_camera\":true}"
            });
            _templates.Add(new TemplateItem
            {
                Label = "skill_use + coin_index · battle",
                Description = "成立：人格匹配的友方使用 skill_id 技能，指定 coin_index 开始（0 起，0=第1枚）。\r\n释放：battle 在本场战斗一直保持（技能结束 / 新回合都不释放），直到本场战斗结束、重载或关闭总开关。\r\n需填写：personality_id、skill_id、coin_index、target_map。",
                Json = "{\"id\":\"template_skill_coin_battle\",\"enabled\":true,\"priority\":100,\"personality_id\":0,\"personality_name\":\"请填写：我方角色 origin ID（0=任意友方）\",\"condition\":{\"type\":\"skill_use\",\"skill_id\":0,\"mode\":\"battle\",\"coin_index\":0,\"skill_name\":\"请填写：技能 ID 对应的数字（见 native.log）\"},\"target_map\":\"请填写：目标地图 preset 名或 !custom_ 背景名（不要带 BattleMapPreset_ 前缀）\",\"map_size\":0,\"preserve_camera\":true}"
            });
            _templates.Add(new TemplateItem
            {
                Label = "skill_use + coin_index · coin_only",
                Description = "成立：人格匹配的友方使用 skill_id 技能，指定 coin_index 正在进行（0 起，0=第1枚）。\r\n释放：该硬币 EndSkillAction 时清除条件，经 release_hold_ms 释放；不保持到下一枚。\r\n需填写：personality_id、skill_id、coin_index、target_map。",
                Json = "{\"id\":\"template_skill_coin_only\",\"enabled\":true,\"priority\":100,\"personality_id\":0,\"personality_name\":\"请填写：我方角色 origin ID（0=任意友方）\",\"condition\":{\"type\":\"skill_use\",\"skill_id\":0,\"mode\":\"coin_only\",\"coin_index\":0,\"skill_name\":\"请填写：技能 ID 对应的数字（见 native.log）\"},\"target_map\":\"请填写：目标地图 preset 名或 !custom_ 背景名（不要带 BattleMapPreset_ 前缀）\",\"map_size\":0,\"preserve_camera\":true}"
            });
            foreach (TemplateItem t in _templates) _cmbTemplates.Items.Add(t);
            if (_cmbTemplates.Items.Count > 0) _cmbTemplates.SelectedIndex = 0;
            UpdateTemplateDescription();
        }

        private void UpdateTemplateDescription()
        {
            if (_lblTemplateHelp == null || _cmbTemplates == null) return;
            int i = _cmbTemplates.SelectedIndex;
            _lblTemplateHelp.Text = (i >= 0 && i < _templates.Count)
                ? _templates[i].Description + "\r\n通用字段已预填：enabled=true、priority=100、map_size=0、preserve_camera=true（可改）。\r\n所有“请填写…”都需替换后才能校验/保存。"
                : "请选择一个模板查看说明。";
        }

        // ----------------------------------------------------------- loading ---

        private void LoadRulesAtStartup()
        {
            try
            {
                if (!File.Exists(_rulesPath)) { GenerateDefaultRules("文件缺失", false); return; }
                string text = File.ReadAllText(_rulesPath);
                _txtRules.Text = NormalizeNewlines(text);
                _rulesStampUtc = File.GetLastWriteTimeUtc(_rulesPath);
                try
                {
                    RuleDoc d = RuleDoc.FromJson(text);
                    _doc = d;
                    int en = 0; foreach (SwitchRule r in d.Rules) if (r.Enabled) en++;
                    _lblRulesStatus.Text = string.Format("启动载入通过：共 {0} 条，启用 {1} 条。", d.Rules.Count, en);
                    _lblRulesStatus.ForeColor = Palette.Green;
                }
                catch (Exception ex)
                {
                    if (SameRulesText(text, RuleDoc.CreateDefaultRulesJson()))
                    {
                        SetPlaceholderRulesState();
                        return;
                    }
                    GenerateDefaultRules("校验失败：" + ex.Message, false);
                }
            }
            catch (Exception ex)
            {
                _doc = null;
                _lblRulesStatus.Text = "rules.json 校验失败：" + ex.Message;
                _lblRulesStatus.ForeColor = Palette.Red;
                if (_txtRules.TextLength == 0) _txtRules.Text = NormalizeNewlines(RuleDoc.CreateDefaultRulesJson());
            }
        }

        private static bool SameRulesText(string a, string b)
        {
            return string.Equals(NormalizeNewlines(a).TrimEnd(), NormalizeNewlines(b).TrimEnd(), StringComparison.Ordinal);
        }

        private void SetPlaceholderRulesState()
        {
            _doc = null;
            _txtRules.Text = NormalizeNewlines(RuleDoc.CreateDefaultRulesJson());
            _lblRulesStatus.Text = "当前是默认占位规则（1 条）：请按“请填写…”提示补齐角色、技能和地图，再点“校验”“保存并应用”。";
            _lblRulesStatus.ForeColor = Palette.Gold;
            AppendLoaderLog("rules.json 为默认占位规则（1 条），等待用户填写");
        }

        private void GenerateDefaultRules(string reason, bool announce)
        {
            try
            {
                if (File.Exists(_rulesPath)) { try { File.Copy(_rulesPath, _rulesPath + ".invalid.bak", true); } catch { } }
                string def = NormalizeNewlines(RuleDoc.CreateDefaultRulesJson());
                SettingsStore.WriteAtomic(_rulesPath, def);
                _rulesStampUtc = File.GetLastWriteTimeUtc(_rulesPath);
                _doc = null;
                _txtRules.Text = def;
                _lblRulesStatus.Text = "rules.json 缺失或无效，已生成默认占位规则（1 条）。请按“请填写…”提示填写后点“校验”“保存并应用”。";
                _lblRulesStatus.ForeColor = Palette.Gold;
                AppendLoaderLog("rules.json " + reason + "；已生成默认占位规则（1 条）");
                try { SettingsStore.WriteRuntime(_runtimePath, new RuleDoc(), _config); } catch { }
                _startupMessages.Add("rules.json 缺失或无效，已生成一条默认占位规则。请到“规则工坊”按“请填写…”提示填写。");
                if (announce) MessageBox.Show(this, "rules.json 缺失或无效，已生成一条默认占位规则。\r\n请按“请填写…”提示填写角色、技能、地图，然后点“校验”“保存并应用”。", "已生成默认占位规则", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                _lblRulesStatus.Text = "无法生成默认规则：" + ex.Message;
                _lblRulesStatus.ForeColor = Palette.Red;
                if (announce) MessageBox.Show(this, _lblRulesStatus.Text, "rules.json", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private static string NormalizeNewlines(string text)
        {
            return (text ?? "").Replace("\r\n", "\n").Replace("\r", "\n").Replace("\n", "\r\n");
        }

        private bool ParseEditor(out RuleDoc doc, out JVal root)
        {
            doc = null; root = null;
            try { root = JVal.Parse(_txtRules.Text); doc = RuleDoc.FromRoot(root); return true; }
            catch (Exception ex) { _lblRulesStatus.Text = "校验失败：" + ex.Message; _lblRulesStatus.ForeColor = Palette.Red; return false; }
        }

        private bool ValidateRulesAndShow()
        {
            RuleDoc doc; JVal root;
            if (!ParseEditor(out doc, out root)) return false;
            _doc = doc;
            int en = 0; foreach (SwitchRule r in doc.Rules) if (r.Enabled) en++;
            _lblRulesStatus.Text = string.Format("校验通过：共 {0} 条，启用 {1} 条（优先级高者先命中；同优先级取文件顺序）。", doc.Rules.Count, en);
            _lblRulesStatus.ForeColor = Palette.Green;
            return true;
        }

        private void LoadRulesFromDisk(bool announce)
        {
            try
            {
                if (!File.Exists(_rulesPath)) { GenerateDefaultRules("文件缺失", announce); return; }
                DateTime stamp = File.GetLastWriteTimeUtc(_rulesPath);
                string text = File.ReadAllText(_rulesPath);
                _rulesStampUtc = stamp;
                try
                {
                    RuleDoc doc = RuleDoc.FromJson(text);
                    _txtRules.Text = NormalizeNewlines(text);
                    _doc = doc;
                    int n = SettingsStore.WriteRuntime(_runtimePath, _doc, _config);
                    AppendLoaderLog("从磁盘重新载入 rules.json，启用规则 " + n.ToString() + " 条");
                    int en = 0; foreach (SwitchRule r in _doc.Rules) if (r.Enabled) en++;
                    _lblRulesStatus.Text = string.Format("已从磁盘载入并应用：共 {0} 条，启用 {1} 条。", _doc.Rules.Count, en);
                    _lblRulesStatus.ForeColor = Palette.Green;
                    if (announce) _stripLabel.Text = "规则已从磁盘重新载入并应用";
                }
                catch (Exception ex)
                {
                    if (SameRulesText(text, RuleDoc.CreateDefaultRulesJson()))
                    {
                        _txtRules.Text = NormalizeNewlines(text);
                        _rulesStampUtc = stamp;
                        SetPlaceholderRulesState();
                        try { SettingsStore.WriteRuntime(_runtimePath, new RuleDoc(), _config); } catch { }
                        if (announce) MessageBox.Show(this, "当前是默认占位规则（1 条），请按“请填写…”提示填写后再保存。", "规则校验", MessageBoxButtons.OK, MessageBoxIcon.Information);
                        return;
                    }
                    GenerateDefaultRules("校验失败：" + ex.Message, announce);
                }
            }
            catch (Exception ex)
            {
                _lblRulesStatus.Text = "载入失败：" + ex.Message;
                _lblRulesStatus.ForeColor = Palette.Red;
                if (announce) MessageBox.Show(this, _lblRulesStatus.Text, "规则校验", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        // ------------------------------------------------------------ actions ---

        private void BindSettings()
        {
            _chkEnable.Checked = _config.Enable;
            _chkAutoInject.Checked = _config.AutoInject;
            _chkReloadOnChange.Checked = _config.ReloadOnChange;
            _chkLogSkills.Checked = _config.LogSkills;
            _chkMinimizeToTray.Checked = _config.MinimizeToTray;
            SetNumber(_numPoll, _config.PollMs, 200, 5000);
            SetNumber(_numNativePoll, _config.NativePollMs, 0, 5000);
            SetNumber(_numHold, _config.ReleaseHoldMs, 0, 10000);
            SetNumber(_numFadeOut, _config.FadeOutMs, 0, 5000);
            SetNumber(_numFadeIn, _config.FadeInMs, 0, 5000);
            _numPoll.Increment = 100; _numNativePoll.Increment = 10; _numHold.Increment = 100;
            _numFadeOut.Increment = 10; _numFadeIn.Increment = 10;
        }

        private static void SetNumber(NumericUpDown number, int value, int min, int max)
        {
            number.Minimum = min; number.Maximum = max;
            number.Value = Math.Max(min, Math.Min(max, value));
        }

        private void BtnSaveSettings_Click(object sender, EventArgs e)
        {
            RuleDoc doc; JVal root;
            if (!ParseEditor(out doc, out root)) { MessageBox.Show(this, _lblRulesStatus.Text + "\r\n\r\n请先修正 rules.json 再保存设置。", "规则校验", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
            AppConfig c = new AppConfig
            {
                Enable = _chkEnable.Checked, AutoInject = _chkAutoInject.Checked, ReloadOnChange = _chkReloadOnChange.Checked,
                LogSkills = _chkLogSkills.Checked, PollMs = (int)_numPoll.Value, NativePollMs = (int)_numNativePoll.Value,
                ReleaseHoldMs = (int)_numHold.Value, FadeOutMs = (int)_numFadeOut.Value, FadeInMs = (int)_numFadeIn.Value,
                MinimizeToTray = _chkMinimizeToTray.Checked
            };
            try
            {
                SettingsStore.Save(_configPath, c);
                _config = c;
                _timer.Interval = Math.Max(100, _config.PollMs);
                int n = SettingsStore.WriteRuntime(_runtimePath, doc, _config);
                _doc = doc;
                AppendLoaderLog("保存设置；运行时已更新（启用规则 " + n.ToString() + " 条）");
                _lblSettingsStatus.Text = "已保存并应用。原生插件最迟约 0.5 秒后重载运行时文件。";
                _lblSettingsStatus.ForeColor = Palette.Green;
                _stripLabel.Text = "设置已保存并应用";
            }
            catch (Exception ex)
            {
                _lblSettingsStatus.Text = "保存失败：" + ex.Message;
                _lblSettingsStatus.ForeColor = Palette.Red;
                MessageBox.Show(this, _lblSettingsStatus.Text, "保存失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void BtnInject_Click(object sender, EventArgs e)
        {
            int pid = NativeBridge.FindGamePid();
            if (pid == 0) { MessageBox.Show(this, "未发现 LimbusCompany.exe。请先启动游戏并进入一场普通战斗。", "注入", MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
            if (!_config.Enable) { MessageBox.Show(this, "总开关当前为关闭状态。请先到“运行设置”勾选“启用插件”并保存，再注入。", "注入", MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
            TryInject(pid, true);
            UpdateStatusUi();
        }

        private bool TryInject(int pid, bool manual)
        {
            if (NativeBridge.IsModuleLoaded(pid, "battlesceneswitch.dll"))
            {
                if (manual) _stripLabel.Text = "该游戏进程已经加载过 battlesceneswitch.dll";
                return true;
            }
            try
            {
                if (!File.Exists(_dllPath)) throw new FileNotFoundException("找不到 " + _dllPath);
                AppendLoaderLog("尝试注入 PID " + pid.ToString());
                _stripLabel.Text = "正在注入 PID " + pid.ToString() + " ...";
                Application.DoEvents();
                NativeBridge.Inject(pid, _dllPath);
                System.Threading.Thread.Sleep(900);
                bool loaded = NativeBridge.IsModuleLoaded(pid, "battlesceneswitch.dll");
                AppendLoaderLog(loaded ? "注入成功 PID " + pid.ToString() : "注入调用完成但未发现模块");
                _stripLabel.Text = loaded ? "注入成功 PID " + pid.ToString() : "注入调用完成，但未发现插件模块";
                if (manual) MessageBox.Show(this, loaded ? "注入成功。请查看“状态总览”的原生日志。" : "注入调用完成，但未在进程模块中找到 battlesceneswitch.dll。\r\n请查看 logs\\native.log 与 logs\\loader.log。", "注入", MessageBoxButtons.OK, loaded ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
                return loaded;
            }
            catch (Exception ex)
            {
                AppendLoaderLog("注入失败：" + ex.Message);
                _stripLabel.Text = "注入失败：" + ex.Message;
                if (manual) MessageBox.Show(this, "注入失败：" + ex.Message, "注入", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return false;
            }
        }

        private void BtnQueryMap_Click(object sender, EventArgs e)
        {
            if (_mapQueryBusy) return;
            int pid = NativeBridge.FindGamePid();
            if (pid == 0)
            {
                MessageBox.Show(this, "未发现 LimbusCompany.exe。请先启动游戏并进入一场普通战斗。", "查询当前地图", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (!NativeBridge.IsModuleLoaded(pid, "battlesceneswitch.dll"))
            {
                MessageBox.Show(this, "battlesceneswitch.dll 当前未注入。\r\n请先点“立即注入 / 重新连接”，进入战斗后再查询当前地图。", "查询当前地图", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            _mapQueryBusy = true;
            System.Windows.Forms.Cursor oldCursor = Cursor;
            try
            {
                Cursor = Cursors.WaitCursor;
                string request = Path.Combine(_root, "map_query.request");
                string result = Path.Combine(_root, "map_query.result");
                try
                {
                    if (File.Exists(request)) File.Delete(request);
                    if (File.Exists(result)) File.Delete(result);
                }
                catch { }
                File.WriteAllText(request, "query\n", new UTF8Encoding(false));
                DateTime deadline = DateTime.UtcNow.AddSeconds(2.5);
                while (DateTime.UtcNow < deadline && !File.Exists(result))
                {
                    Application.DoEvents();
                    System.Threading.Thread.Sleep(30);
                }
                if (!File.Exists(result))
                {
                    MessageBox.Show(this, "已向插件发出查询，但 2.5 秒内没有收到回应。\r\n请确认已成功注入、原生模块初始化完成并进入战斗后再试。", "查询当前地图", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                string reply = File.ReadAllText(result);
                try { File.Delete(result); } catch { }
                string status = "", map = "";
                foreach (string raw in reply.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
                {
                    string line = raw.Trim();
                    if (line.StartsWith("status=")) status = line.Substring(7);
                    else if (line.StartsWith("map=")) map = line.Substring(4);
                }
                if (status == "ok" && map.Length > 0)
                {
                    string copied;
                    try { Clipboard.SetText(map); copied = "地图名称已复制到剪贴板。\r\n"; }
                    catch { copied = "剪贴板暂不可用，请手动复制下方名称。\r\n"; }
                    AppendLoaderLog("查询当前地图：" + map);
                    _stripLabel.Text = "当前地图：" + map;
                    MessageBox.Show(this, "当前战斗背景的 preset 名称（可直接填到 target_map）：\r\n\r\n" + map +
                        "\r\n\r\n" + copied + "填写时不要带 BattleMapPreset_ 前缀。", "查询当前地图", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                else if (status == "no_battle")
                    MessageBox.Show(this, "插件当前没有处于战斗场景，未读取到地图名称。\r\n请进入一场战斗，到达可操作界面后再点“查询当前地图”。", "查询当前地图", MessageBoxButtons.OK, MessageBoxIcon.Information);
                else if (status == "no_map")
                    MessageBox.Show(this, "当前战斗场景没有可读的地图名称。", "查询当前地图", MessageBoxButtons.OK, MessageBoxIcon.Information);
                else
                    MessageBox.Show(this, "插件返回了无法识别的查询结果。\r\n" + reply, "查询当前地图", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "查询当前地图失败：\r\n" + ex.Message, "查询当前地图", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                _mapQueryBusy = false;
                Cursor = oldCursor;
            }
        }

        private void BtnImportCustomBackground_Click(object sender, EventArgs e)
        {
            DialogResult consent = MessageBox.Show(this,
                "自定义背景由本插件在游戏客户端本地加载并绘制，不依赖私服或模组加载器。\r\n" +
                "这是客户端修改：请确认素材来源与授权，仅建议在离线/单人剧情和测试账号中使用；本插件不能保证不会被处罚。\r\n" +
                "导入只会把你的地图 JSON 与引用的图片复制到本插件目录并生成本地数据，不联网、不上传。\r\n\r\n是否继续？",
                "导入自定义背景", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
            if (consent != DialogResult.Yes) return;

            string sourceFolder;
            using (FolderBrowserDialog pick = new FolderBrowserDialog())
            {
                pick.Description = "选择自定义背景文件夹（里面应包含一个地图 JSON 和它引用的图片）";
                string defaultDir = Path.Combine(_root, "导入背景");
                if (Directory.Exists(defaultDir)) pick.SelectedPath = defaultDir;
                if (pick.ShowDialog(this) != DialogResult.OK) return;
                sourceFolder = pick.SelectedPath;
            }

            CustomMapInfo info;
            try { info = CustomMapPackage.Inspect(sourceFolder); }
            catch (Exception ex)
            {
                MessageBox.Show(this, "无法导入该自定义背景：\r\n\r\n" + ex.Message, "导入自定义背景", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            string dest = CustomMapPackage.DestinationFolder(info, _root);
            if (Directory.Exists(dest) && MessageBox.Show(this,
                "目标文件夹已存在：\r\n" + dest + "\r\n\r\n继续会覆盖其中的同名 JSON 与引用图片（不会删除其他文件）。是否继续？",
                "导入自定义背景", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;

            try
            {
                CustomMapPackage.Import(info, _root);
                AppendLoaderLog("导入自定义背景 " + info.Name + " -> " + dest);
                try { Clipboard.SetText(info.Name); } catch { }
                MessageBox.Show(this,
                    "已导入自定义背景：\r\n\r\n" + info.Name +
                    "\r\n\r\n位置：" + dest +
                    "\r\n\r\n规则里 target_map 填 " + info.Name + "（已复制到剪贴板，不要加引号）；校验并保存后，下次满足条件时由本插件在客户端本地绘制。",
                    "导入自定义背景", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "导入自定义背景失败：\r\n" + ex.Message, "导入自定义背景", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void BtnFormatRules_Click(object sender, EventArgs e)
        {
            try
            {
                JVal parsed = JVal.Parse(_txtRules.Text);
                _txtRules.Text = parsed.Pretty() + "\r\n";
                ValidateRulesAndShow();
                _stripLabel.Text = "规则 JSON 已校验并格式化";
            }
            catch (Exception ex)
            {
                _lblRulesStatus.Text = "校验失败：" + ex.Message; _lblRulesStatus.ForeColor = Palette.Red;
                MessageBox.Show(this, _lblRulesStatus.Text, "校验失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void BtnSaveRules_Click(object sender, EventArgs e)
        {
            RuleDoc doc; JVal root;
            if (!ParseEditor(out doc, out root)) { MessageBox.Show(this, _lblRulesStatus.Text, "校验失败", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
            try
            {
                string normalized = root.Pretty() + "\r\n";
                SettingsStore.WriteAtomic(_rulesPath, normalized);
                _txtRules.Text = normalized;
                _doc = doc;
                _rulesStampUtc = File.GetLastWriteTimeUtc(_rulesPath);
                int n = SettingsStore.WriteRuntime(_runtimePath, _doc, _config);
                AppendLoaderLog("保存 rules.json；启用规则 " + n.ToString() + " 条");
                int en = 0; foreach (SwitchRule r in _doc.Rules) if (r.Enabled) en++;
                _lblRulesStatus.Text = string.Format("校验通过并已保存/应用：共 {0} 条，启用 {1} 条。", _doc.Rules.Count, en);
                _lblRulesStatus.ForeColor = Palette.Green;
                _stripLabel.Text = "规则已保存并写入运行时文件";
            }
            catch (Exception ex)
            {
                _lblRulesStatus.Text = "保存失败：" + ex.Message; _lblRulesStatus.ForeColor = Palette.Red;
                MessageBox.Show(this, _lblRulesStatus.Text, "保存失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void BtnInsertTemplate_Click(object sender, EventArgs e)
        {
            if (_cmbTemplates.SelectedIndex < 0) return;
            RuleDoc doc; JVal root;
            if (!ParseEditor(out doc, out root)) { MessageBox.Show(this, "当前规则 JSON 无法解析，不能追加模板。", "追加模板", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
            try
            {
                JVal template = JVal.Parse(_templates[_cmbTemplates.SelectedIndex].Json);
                HashSet<string> ids = new HashSet<string>(StringComparer.Ordinal);
                foreach (SwitchRule rr in doc.Rules) ids.Add(rr.Id);
                int suffix = 1; string newId;
                do { newId = "new_rule_" + suffix.ToString(); suffix++; } while (ids.Contains(newId));
                template.Set("id", JVal.Str(newId));
                root.Get("rules").Add(template);
                _txtRules.Text = root.Pretty() + "\r\n";
                _lblRulesStatus.Text = "已追加占位模板 " + newId + "：请按中文提示替换“请填写…”占位符，再点“校验”“保存并应用”。";
                _lblRulesStatus.ForeColor = Palette.Gold;
                _stripLabel.Text = "已追加占位模板 " + newId + "（尚未保存）";
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "追加模板失败：" + ex.Message, "追加模板", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private static bool IsGameReadyForAutoInject(int pid)
        {
            if (pid == 0) return false;
            try
            {
                using (Process p = Process.GetProcessById(pid))
                {
                    if (p.HasExited) return false;
                    bool windowReady = p.MainWindowHandle != IntPtr.Zero;
                    bool graceElapsed = false;
                    try { graceElapsed = (DateTime.Now - p.StartTime).TotalSeconds >= 20; } catch { }
                    if (!windowReady && !graceElapsed) return false;
                    return NativeBridge.IsModuleLoaded(pid, "GameAssembly.dll");
                }
            }
            catch { return false; }
        }

        private bool IsOurLoadedModule(string loadedPath)
        {
            try
            {
                return !string.IsNullOrEmpty(loadedPath) &&
                    string.Equals(Path.GetFullPath(loadedPath), Path.GetFullPath(_dllPath), StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        private string LoadedModulePath(int pid)
        {
            return pid == 0 ? "" : NativeBridge.GetModulePath(pid, "battlesceneswitch.dll");
        }

        private void Timer_Tick(object sender, EventArgs e)
        {
            if (_closing) return;
            try
            {
                int pid = NativeBridge.FindGamePid();
                string loadedPath = LoadedModulePath(pid);
                bool loaded = loadedPath.Length > 0;
                bool ownLoaded = loaded && IsOurLoadedModule(loadedPath);
                if (loaded && !ownLoaded && _warnedForeignModulePid != pid)
                {
                    _warnedForeignModulePid = pid;
                    AppendLoaderLog("警告：游戏内加载的是另一个副本的 battlesceneswitch.dll：" + loadedPath +
                        "。本控制面板的规则/运行时对这份副本无效；请退出游戏后在单一副本中重新开始。");
                }
                DateTime now = DateTime.Now;
                bool readyForInject = pid != 0 && !loaded && IsGameReadyForAutoInject(pid);
                if (_config.Enable && _config.AutoInject && readyForInject && now >= _nextAutoInject)
                {
                    _nextAutoInject = now.AddSeconds(6);
                    TryInject(pid, false);
                }
                UpdateStatusUi();
                if (_config.ReloadOnChange)
                {
                    DateTime stamp = File.Exists(_rulesPath) ? File.GetLastWriteTimeUtc(_rulesPath) : DateTime.MinValue;
                    if (stamp != _rulesStampUtc)
                    {
                        _rulesStampUtc = stamp;
                        LoadRulesFromDisk(false);
                    }
                }
                RefreshLog();
            }
            catch (Exception ex) { _stripLabel.Text = "界面刷新异常：" + ex.Message; }
        }

        private void UpdateStatusUi()
        {
            int pid = NativeBridge.FindGamePid();
            string loadedPath = LoadedModulePath(pid);
            bool loaded = loadedPath.Length > 0;
            bool ownLoaded = loaded && IsOurLoadedModule(loadedPath);
            bool foreignLoaded = loaded && !ownLoaded;
            bool readyForInject = pid != 0 && !loaded && IsGameReadyForAutoInject(pid);
            _lblProcessValue.Text = pid == 0 ? "未发现游戏" : "PID " + pid.ToString();
            _lblProcessSub.Text = pid == 0 ? "请先启动 LimbusCompany.exe" : (readyForInject ? "LimbusCompany.exe 正在运行" : "游戏正在启动，等待初始化完成…");
            _lblInjectionValue.Text = ownLoaded ? "已连接" : (foreignLoaded ? "其他副本" : "未注入");
            _lblInjectionValue.ForeColor = ownLoaded ? Palette.Green : (foreignLoaded ? Palette.Red : Palette.Text);
            _lblInjectionSub.Text = ownLoaded ? "battlesceneswitch.dll 已加载" :
                (foreignLoaded ? "其他目录的 DLL 已加载；本面板规则对它无效，请重启后用单一副本" :
                (readyForInject ? "等待自动注入或点击右侧按钮" : "等待游戏初始化完成后自动注入"));
            _lblModeValue.Text = _config.Enable ? "运行中" : "已暂停";
            _lblModeValue.ForeColor = _config.Enable ? Palette.Gold : Palette.Red;
            int en = 0; if (_doc != null) foreach (SwitchRule r in _doc.Rules) if (r.Enabled) en++;
            _lblModeSub.Text = "规则 " + en.ToString() + " 条 · 轮询 " + _config.NativePollMs.ToString() + " ms · 释放延迟 " + _config.ReleaseHoldMs.ToString() + " ms · 自动注入 " + (_config.AutoInject ? "开" : "关");
            string last = FindLastEventLine();
            _lblLast.Text = "最近事件：" + (string.IsNullOrEmpty(last) ? "—（等待注入或条件命中）" : DescribeEvent(last));
            _stripLabel.Text = ownLoaded ? "已连接 · PID " + pid.ToString() :
                (foreignLoaded ? "检测到其他副本的 DLL · 请退出游戏后用单一副本" :
                (pid == 0 ? "等待 LimbusCompany.exe（可以先开本面板）" : (readyForInject ? "等待注入或手动点击“立即注入 / 重新连接”" : "游戏正在启动，等待初始化完成")));
        }

        private string FindLastEventLine()
        {
            try
            {
                if (!File.Exists(_nativeLog)) return "";
                string[] lines = NativeBridge.ReadTail(_nativeLog, 24000).Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
                for (int i = lines.Length - 1; i >= 0; i--)
                {
                    string s = lines[i];
                    if (s.Contains("SWITCHED") || s.Contains("RELEASED") || s.Contains("LOCKED") || s.Contains("battle ready") || s.Contains("failed") ||
                        s.Contains("runtime reload") || s.Contains("rules reloaded") || s.Contains("new battle") || s.Contains("new round") ||
                        s.Contains("skill observed") || s.Contains("skill_use matched") || s.Contains("skill view ended") || s.Contains("skill coin ended"))
                        return s;
                }
            }
            catch { }
            return "";
        }

        private static string AfterToken(string text, string token)
        {
            int i = text.IndexOf(token, StringComparison.Ordinal);
            if (i < 0) return "";
            i += token.Length;
            int j = text.IndexOf(' ', i);
            if (j < 0) j = text.Length;
            return text.Substring(i, j - i).Trim();
        }

        /// <summary>Turn the most recent raw diagnostic line into a one-line Chinese summary.</summary>
        private static string DescribeEvent(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            if (raw.Contains("RELEASED"))
            {
                int i = raw.IndexOf(" -> base map ", StringComparison.Ordinal);
                if (i >= 0)
                {
                    string rest = raw.Substring(i + 13);
                    int j = rest.IndexOf(" (reason", StringComparison.Ordinal);
                    if (j >= 0) rest = rest.Substring(0, j);
                    return "已恢复原背景：" + rest;
                }
                return "已解除锁定（已恢复原背景）";
            }
            if (raw.Contains("LOCKED"))
                return "已切换并锁定目标背景：" + AfterToken(raw, "target_map=");
            if (raw.Contains("skill_use matched"))
                return "技能条件命中：技能 " + AfterToken(raw, "skillID=") + "，硬币索引 " + AfterToken(raw, "coinIndex=");
            if (raw.Contains("skill observed"))
                return "检测到技能开始：角色 " + AfterToken(raw, "actorOrigin=") + "，技能 " + AfterToken(raw, "skillID=") + "，硬币索引 " + AfterToken(raw, "coinIndex=");
            if (raw.Contains("skill view ended"))
                return "技能最后一枚硬币结束，等待释放延迟后恢复原背景";
            if (raw.Contains("skill coin ended"))
                return "技能中间硬币结束（索引 " + AfterToken(raw, "coinIndex=") + "），条件保持";
            if (raw.Contains("SWITCHED"))
                return "正在切换到目标背景：" + AfterToken(raw, "map=");
            if (raw.Contains("RESTORE"))
                return "正在恢复原背景：" + AfterToken(raw, "map=");
            if (raw.Contains("runtime reload") || raw.Contains("rules reloaded"))
                return "已热重载规则（下次判断使用新规则）";
            if (raw.Contains("battle ready"))
                return "已进入可操作阶段（phase=11），开始判断规则";
            if (raw.Contains("new battle"))
                return "检测到新战斗，等待进入可操作阶段";
            if (raw.Contains("new round"))
                return "进入下一回合，重新计算回合开始条件";
            if (raw.Contains("failed"))
                return "出现失败日志：" + raw;
            return raw.Length > 180 ? raw.Substring(0, 180) : raw;
        }

        private void RefreshLog()
        {
            try
            {
                if (!File.Exists(_nativeLog))
                {
                    if (_logLength != -2) { _txtLog.Text = "(原生日志尚未生成；DLL 注入并初始化后会出现)"; _logLength = -2; }
                    return;
                }
                FileInfo fi = new FileInfo(_nativeLog);
                DateTime stamp = File.GetLastWriteTimeUtc(_nativeLog);
                if (stamp == _logStampUtc && fi.Length == _logLength) return;
                _logStampUtc = stamp; _logLength = fi.Length;
                _txtLog.Text = NormalizeNewlines(NativeBridge.ReadTail(_nativeLog, 48000));
                _txtLog.SelectionStart = _txtLog.TextLength;
                _txtLog.ScrollToCaret();
            }
            catch { }
        }

        private void AppendLoaderLog(string text) { NativeBridge.AppendLoaderLog(_root, text); }

        private static void OpenPath(string path)
        {
            try { Process.Start(path); }
            catch (Exception ex) { MessageBox.Show("无法打开：" + path + "\r\n" + ex.Message); }
        }
    }
}
