using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using MguPlus.Core;

namespace MguPlus.UI
{
    /// <summary>
    /// MGU Plus window (port of gui.py, same layout as NBT Companion): header, state chips, page list on the left
    /// (Connection, SSH access, Coding, App Store), page in the middle, complete log at the bottom. Every action runs
    /// the same Tool actions as ssh_enable.py on a worker thread and shows its log, as from the command line.
    /// "Connect car" (action check) fills the pages and the chips: the car, whether root SSH answers, and the Store
    /// versions on the head unit compared with the newest published ones.
    /// </summary>
    public sealed class MainForm : Form
    {
        private const string Author = "DeathWalkeR";
        private const string StoreRepo = "robertnisipeanu/mgu-store";
        private static readonly string[] Arches = { FlashData.Id7, FlashData.Id8Bdc3, FlashData.Id8Bcp };

        // The flash contract MUST match the head unit (issue #47): no silent default, the user chooses.
        private static readonly (string code, string it, string en)[] VariantChoices =
        {
            (FlashData.Id7, "ID7  (software 030.xxx)", "ID7  (software 030.xxx)"),
            (FlashData.Id8Bdc3, "ID8 BDC3  (036.xxx, sperimentale)", "ID8 BDC3  (036.xxx, experimental)"),
            (FlashData.Id8Bcp, "ID8 BCP  (036.xxx, sperimentale)", "ID8 BCP  (036.xxx, experimental)"),
        };

        private readonly Settings _settings;
        private Translator _i18n;
        private readonly List<string> _history = new List<string>();
        private readonly List<Button> _actions = new List<Button>();
        private readonly Dictionary<string, Panel> _pages = new Dictionary<string, Panel>();
        private readonly List<NavItem> _nav = new List<NavItem>();
        private string _currentPage = "car";
        private volatile bool _busy;
        private CheckResult? _state;
        private bool _storeLoading;
        private string? _storeError;
        private volatile bool _stopBattery;
        private volatile string _gatewayText = "auto";

        // values kept across a language switch (the window is rebuilt)
        private string _vin = "";
        private string _gateway = "auto";
        private string _mguIp = "";
        private string _arch = "";
        private bool _disableDebug = true;
        private bool _uniqueKey;

        private Panel _host = null!;
        private LogView _log = null!;
        private BusyBar _busyBar = null!;
        private Chip _chipCar = null!;
        private Chip _chipSsh = null!;
        private Chip _chipCoding = null!;
        private Chip _chipStore = null!;
        private Chip _chipBatt = null!;
        private Chip _chipBusy = null!;
        private TextBox _tbGateway = null!;
        private TextBox _tbVin = null!;
        private TextBox _tbMguIp = null!;
        private ComboBox _variantBox = null!;
        private Label _carSerial = null!;
        private Label _carHardware = null!;
        private CheckBox _cbDisableDebug = null!;
        private CheckBox _cbUniqueKey = null!;
        private Label _codingInfo = null!;
        private Label _storeLine = null!;
        private ListView _tree = null!;
        private bool _filling;
        private readonly bool _compact;

        public MainForm()
        {
            _settings = Settings.Load();
            if (_settings.Language != "it" && _settings.Language != "en")
            {
                _settings.Language = "it";
            }
            L.English = _settings.Language == "en";
            _i18n = L.English ? Translator.English : Translator.Italian();
            Text = AppInfo.Name + " " + AppInfo.Version + " by " + Author;
            BackColor = Theme.Back;
            ForeColor = Theme.Text;
            Font = Theme.Body;
            // never larger than the screen: on a 15.6" laptop (1366x768, or 1920x1080 at 150%) the log stays in view
            Size screen = Screen.PrimaryScreen != null ? Screen.PrimaryScreen.WorkingArea.Size : new Size(1920, 1040);
            _compact = screen.Height < 840;
            MinimumSize = new Size(Math.Min(1100, screen.Width), Math.Min(_compact ? 640 : 760, screen.Height));
            Size = new Size(Math.Min(1280, screen.Width), _compact ? screen.Height : Math.Min(900, screen.Height - 80));
            StartPosition = FormStartPosition.CenterScreen;
            Theme.DarkTitleBar(this);
            try
            {
                if (Environment.ProcessPath != null)
                {
                    Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath);
                }
            }
            catch (Exception)
            {
                // default icon
            }
            Log.Line += OnLogLine;
            BuildUi();
            LegacyImport.Run();
            Shown += (s, e) =>
            {
                StartBatteryMonitor();
                // at start, without waiting for the car: the newest mgu-store versions from GitHub fill the table
                var t = new System.Windows.Forms.Timer { Interval = 400 };
                t.Tick += (s2, e2) =>
                {
                    t.Stop();
                    t.Dispose();
                    DoStoreLatest(true);
                };
                t.Start();
            };
            FormClosing += (s, e) =>
            {
                _stopBattery = true;
                Log.Line -= OnLogLine;
                try
                {
                    _settings.Save();
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    // the language stays the chosen one until closing
                }
            };
        }

        // ------------------------------------------------------------------ layout

        private void BuildUi()
        {
            SuspendLayout();
            Controls.Clear();
            _actions.Clear();
            _pages.Clear();
            _nav.Clear();

            var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 5, BackColor = Theme.Back, Padding = new Padding(0) };
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 262));
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 64));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 3));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 46));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 200));
            // short window: the page keeps the height it needs, the log gives up the rest down to 120
            root.Resize += (s, e) => root.RowStyles[4].Height = Math.Clamp(root.Height - 113 - 310, 120, 200);

            // header: logo, name, version, author, subtitle, buttons on the right
            var header = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Panel, Margin = new Padding(0) };
            header.Controls.Add(new PictureBox { Size = new Size(46, 46), Location = new Point(14, 9), SizeMode = PictureBoxSizeMode.Zoom, Image = Logo() });
            var title = Theme.Label(AppInfo.Name, Theme.Heading);
            title.Location = new Point(68, 9);
            header.Controls.Add(title);
            var version = Theme.Label(AppInfo.Version + "  by " + Author, Theme.Small, Theme.Dim);
            version.Location = new Point(70, 37);
            header.Controls.Add(version);
            var sub = Theme.Label(L.T("BMW MGU iDrive 7 (iDrive 8 sperimentale) - root SSH e App Store via cavo ENET",
                "BMW MGU iDrive 7 (iDrive 8 experimental) - root SSH and App Store over the ENET cable"), Theme.Small, Theme.Dim);
            sub.Location = new Point(68 + Math.Max(title.PreferredWidth, version.PreferredWidth) + 34, 23);
            header.Controls.Add(sub);
            Button lang = Theme.Button(L.English ? "Italiano" : "English");
            lang.MinimumSize = new Size(100, 34);
            lang.Click += (s, e) => ToggleLanguage();
            header.Controls.Add(lang);
            _actions.Add(lang);
            Button upd = Theme.Button(L.T("Aggiornamenti", "Updates"));
            upd.MinimumSize = new Size(130, 34);
            upd.Click += (s, e) => DoProgramUpdate();
            header.Controls.Add(upd);
            _actions.Add(upd);
            header.Resize += (s, e) =>
            {
                lang.Location = new Point(header.Width - lang.Width - 18, 15);
                upd.Location = new Point(lang.Left - upd.Width - 10, 15);
            };
            root.Controls.Add(header, 0, 0);
            root.SetColumnSpan(header, 2);

            _busyBar = new BusyBar { Dock = DockStyle.Fill, Margin = new Padding(0) };
            root.Controls.Add(_busyBar, 0, 1);
            root.SetColumnSpan(_busyBar, 2);

            var chips = new FlowLayoutPanel { Dock = DockStyle.Fill, BackColor = Theme.Back, Padding = new Padding(16, 10, 0, 0), WrapContents = false, Margin = new Padding(0) };
            _chipCar = new Chip();
            _chipSsh = new Chip();
            _chipCoding = new Chip();
            _chipStore = new Chip();
            _chipBatt = new Chip();
            _chipBusy = new Chip { Visible = false, ForeColor = Theme.Accent };
            chips.Controls.AddRange(new Control[] { _chipCar, _chipSsh, _chipCoding, _chipStore, _chipBatt, _chipBusy });
            root.Controls.Add(chips, 0, 2);
            root.SetColumnSpan(chips, 2);

            var nav = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                FlowDirection = FlowDirection.TopDown,
                WrapContents = false,
                BackColor = Theme.Panel,
                Padding = new Padding(10, 12, 10, 10),
                Margin = new Padding(0),
            };
            AddNav(nav, "car", "1", L.T("Collegamento", "Connection"));
            AddNav(nav, "ssh", "2", L.T("Accesso SSH", "SSH access"));
            AddNav(nav, "coding", "3", L.T("Codifica", "Coding"));
            AddNav(nav, "store", "4", "App Store");
            root.Controls.Add(nav, 0, 3);

            _host = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Back, Padding = new Padding(20, 6, 20, 8), Margin = new Padding(0) };
            root.Controls.Add(_host, 1, 3);

            var logOuter = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Back, Padding = new Padding(16, 6, 16, 14), Margin = new Padding(0) };
            var logCard = new Card { Dock = DockStyle.Fill, Padding = new Padding(14, 8, 14, 12) };
            _log = new LogView { Dock = DockStyle.Fill };
            var logBar = new TableLayoutPanel { Dock = DockStyle.Top, Height = 46, ColumnCount = 2, BackColor = Theme.Panel };
            logBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            logBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            Label logTitle = Theme.Label(L.T("Log completo", "Complete log"), Theme.Bold, Theme.Dim);
            logTitle.Anchor = AnchorStyles.Left;
            logBar.Controls.Add(logTitle, 0, 0);
            Button openLog = Theme.Button(L.T("Apri cartella dei log", "Open log folder"));
            openLog.Click += (s, e) => OpenFolder(AppPaths.Logs);
            Button clear = Theme.Button(L.T("Pulisci finestra", "Clear window"));
            clear.Click += (s, e) =>
            {
                _history.Clear();
                _log.ClearLines();
            };
            var logButtons = new FlowLayoutPanel { AutoSize = true, WrapContents = false, BackColor = Theme.Panel, Margin = new Padding(0, 2, 0, 0) };
            logButtons.Controls.Add(openLog);
            logButtons.Controls.Add(clear);
            logBar.Controls.Add(logButtons, 1, 0);
            logCard.Controls.Add(new Frame(_log) { Dock = DockStyle.Fill });
            logCard.Controls.Add(logBar);
            logOuter.Controls.Add(logCard);
            root.Controls.Add(logOuter, 0, 4);
            root.SetColumnSpan(logOuter, 2);

            Controls.Add(root);

            _pages["car"] = PageCar();
            _pages["ssh"] = PageSsh();
            _pages["coding"] = PageCoding();
            _pages["store"] = PageStore();
            ShowPage(_currentPage);
            RefreshState();
            ResumeLayout(true);
        }

        private static Image? Logo()
        {
            using Stream? s = typeof(MainForm).Assembly.GetManifestResourceStream("MguPlus.png");
            if (s == null)
            {
                return null;
            }
            using var src = Image.FromStream(s);
            return new Bitmap(src);
        }

        private void AddNav(FlowLayoutPanel nav, string key, string number, string text)
        {
            var b = new NavItem { Text = text, Number = number, Tag = key, Width = 242, Margin = new Padding(0, 0, 0, 4), AccessibleName = text, AccessibleRole = AccessibleRole.PushButton };
            b.Click += (s, e) => ShowPage(key);
            nav.Controls.Add(b);
            _nav.Add(b);
        }

        private void ShowPage(string key)
        {
            _currentPage = key;
            _host.Controls.Clear();
            _host.Controls.Add(_pages[key]);
            foreach (NavItem b in _nav)
            {
                b.Selected = (string?)b.Tag == key;
            }
        }

        /// <summary>A page, always the same: title, description, content in the card, buttons at the bottom left (main one first).</summary>
        private Panel Page(string title, string description, Control content, params Button[] actions)
        {
            var t = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, BackColor = Theme.Back };
            t.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            t.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            t.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            t.RowStyles.Add(new RowStyle(SizeType.Absolute, 56));
            Label head = Theme.Label(title, Theme.Heading);
            head.Margin = new Padding(0, 0, 0, 2);
            t.Controls.Add(head, 0, 0);
            Label desc = Theme.Label(description, Theme.Body, Theme.Dim);
            desc.MaximumSize = new Size(920, 0);
            desc.Margin = new Padding(0, 0, 0, 10);
            t.Controls.Add(desc, 0, 1);
            var card = new Card { Dock = DockStyle.Fill, Margin = new Padding(0) };
            content.Dock = DockStyle.Fill;
            card.Controls.Add(content);
            t.Controls.Add(card, 0, 2);
            var bar = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, Padding = new Padding(0, 12, 0, 0), BackColor = Theme.Back };
            foreach (Button b in actions)
            {
                bar.Controls.Add(b);
                _actions.Add(b);
            }
            t.Controls.Add(bar, 0, 3);
            var p = new Panel { Dock = DockStyle.Fill };
            p.Controls.Add(t);
            return p;
        }

        private static Button Action(string text, string kind, Action click)
        {
            Button b = Theme.Button(text, kind == "primary");
            if (kind == "danger" && b is RoundButton rb)
            {
                rb.Danger = true;
            }
            b.Click += (s, e) => click();
            return b;
        }

        private static Label FormLabel(string text)
        {
            Label l = Theme.Label(text, Theme.Bold, Theme.Dim);
            l.Anchor = AnchorStyles.Left;
            l.Margin = new Padding(0, 0, 18, 8);
            return l;
        }

        private static Control Entry(TextBox box)
        {
            box.Width = 260;
            return new Frame(box) { Margin = new Padding(0, 0, 0, 8), Anchor = AnchorStyles.Left };
        }

        private static Label Value()
        {
            Label l = Theme.Label("—", Theme.Mono, Theme.Text);
            l.Anchor = AnchorStyles.Left;
            l.Margin = new Padding(0, 0, 0, 8);
            return l;
        }

        private static TableLayoutPanel Form2()
        {
            var form = new TableLayoutPanel { AutoSize = true, ColumnCount = 2, BackColor = Theme.Panel, Dock = DockStyle.Top, Margin = new Padding(0) };
            form.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            form.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            return form;
        }

        private static Label Note(string text, Color color, Font? font = null)
        {
            Label l = Theme.Label(text, font ?? Theme.Body, color);
            l.MaximumSize = new Size(880, 0);
            l.Dock = DockStyle.Top;
            l.Margin = new Padding(0, 12, 0, 0);
            return l;
        }

        private Panel PageCar()
        {
            TableLayoutPanel form = Form2();
            _tbGateway = Theme.TextBox();
            _tbGateway.Text = _gateway;
            _tbGateway.TextChanged += (s, e) =>
            {
                _gateway = _tbGateway.Text;
                _gatewayText = _gateway;
            };
            _tbVin = Theme.TextBox();
            _tbVin.Text = _vin;
            _tbVin.TextChanged += (s, e) =>
            {
                _vin = _tbVin.Text;
                if (!_filling)
                {
                    RefreshState();
                }
            };
            _tbMguIp = Theme.TextBox();
            _tbMguIp.Text = _mguIp;
            _tbMguIp.TextChanged += (s, e) => _mguIp = _tbMguIp.Text;
            _variantBox = Theme.Combo();
            _variantBox.Width = 300;
            _variantBox.Items.Add(L.T("— scegli —", "— choose —"));
            foreach ((string code, string it, string en) v in VariantChoices)
            {
                _variantBox.Items.Add(L.T(v.it, v.en));
            }
            int idx = Array.IndexOf(Arches, _arch);
            _variantBox.SelectedIndex = idx >= 0 ? idx + 1 : 0;
            _variantBox.SelectedIndexChanged += (s, e) =>
            {
                int i = _variantBox.SelectedIndex;
                _arch = i >= 1 && i <= Arches.Length ? Arches[i - 1] : "";
            };
            _variantBox.Margin = new Padding(0, 0, 0, 8);
            _variantBox.Anchor = AnchorStyles.Left;
            _carSerial = Value();
            _carHardware = Value();
            Control[] fields =
            {
                FormLabel("Gateway"), Entry(_tbGateway),
                FormLabel("VIN"), Entry(_tbVin),
                FormLabel(L.T("IP MGU", "MGU IP")), Entry(_tbMguIp),
                FormLabel(L.T("Tipo MGU", "MGU type")), _variantBox,
                FormLabel(L.T("Seriale MGU", "MGU serial")), _carSerial,
                FormLabel(L.T("Hardware MGU", "MGU hardware")), _carHardware,
            };
            if (_compact)
            {
                // short screen: the last three fields beside the first three
                form.ColumnCount = 4;
                form.ColumnStyles.Clear();
                form.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
                form.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
                form.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
                form.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            }
            for (int i = 0; i < fields.Length; i += 2)
            {
                int n = i / 2;
                int column = _compact && n >= 3 ? 2 : 0;
                int row = _compact ? n % 3 : n;
                form.Controls.Add(fields[i], column, row);
                form.Controls.Add(fields[i + 1], column + 1, row);
            }
            var body = new Panel { BackColor = Theme.Panel };
            body.Controls.Add(form);
            return Page(L.T("Collegamento", "Connection"),
                L.T("Cavo ENET nella presa OBD, quadro in modalità diagnosi (3 pressioni rapide di Start/Stop). "
                    + "Con l'hotspot Wi-Fi dell'auto solo le operazioni su SSH già attivo.",
                    "ENET cable in the OBD port, dashboard in diagnostic mode (press Start/Stop 3 times "
                    + "quickly). Over the car's Wi-Fi hotspot only the operations on an already active SSH."),
                body,
                Action(L.T("Connetti vettura", "Connect car"), "primary", DoCheck),
                Action(L.T("Leggi solo VIN", "Read VIN only"), "secondary", DetectVin),
                Action(L.T("Diagnostica completa", "Full diagnostics"), "secondary", DoDiagnose));
        }

        private Panel PageSsh()
        {
            _cbDisableDebug = Theme.Check(L.T("SSH persistente con modalità debug spenta (consigliato)", "Persistent SSH with debug mode off (recommended)"), _disableDebug);
            _cbDisableDebug.CheckedChanged += (s, e) => _disableDebug = _cbDisableDebug.Checked;
            _cbDisableDebug.Dock = DockStyle.Top;
            _cbUniqueKey = Theme.Check(L.T("Chiave unica per l'auto (avanzato)", "Unique key for the car (advanced)"), _uniqueKey);
            _cbUniqueKey.CheckedChanged += (s, e) => _uniqueKey = _cbUniqueKey.Checked;
            _cbUniqueKey.Dock = DockStyle.Top;
            Label warn = Note(L.T("Il flash cancella la codifica e gli abbinamenti Digital Key: prima il backup "
                    + "(il programma lo propone da solo), dopo il ripristino. Il ripristino è "
                    + "sperimentale: tieni a portata E-Sys e il file .ncd del backup.",
                    "The flash erases the coding and the Digital Key pairings: backup first (the "
                    + "program offers it by itself), restore afterwards. The restore is experimental: "
                    + "keep E-Sys and the backup's .ncd file at hand."), Theme.Warn);
            var body = new Panel { BackColor = Theme.Panel };
            body.Controls.Add(warn);
            body.Controls.Add(_cbUniqueKey);
            body.Controls.Add(_cbDisableDebug);
            return Page(L.T("Accesso SSH MGU", "MGU SSH access"),
                L.T("Flash dell'immagine di debug e accesso root via SSH alla MGU.", "Flash of the debug image and root SSH access to the MGU."),
                body,
                Action(L.T("Flash + Apri SSH", "Flash + Open SSH"), "primary", DoFlash),
                Action(L.T("Apri SSH", "Open SSH"), "secondary", DoEnable),
                Action(L.T("Correggi chiave", "Fix key"), "secondary", DoFixKey),
                Action(L.T("Esci da programmazione", "Exit programming"), "secondary", DoExitProg),
                Action(L.T("Disattiva SSH", "Disable SSH"), "danger", DoDisable));
        }

        private Panel PageCoding()
        {
            TableLayoutPanel form = Form2();
            _codingInfo = Theme.Label("", Theme.Body, Theme.Dim);
            _codingInfo.Anchor = AnchorStyles.Left;
            _codingInfo.Margin = new Padding(0, 0, 0, 8);
            form.Controls.Add(FormLabel("Backup"), 0, 0);
            form.Controls.Add(_codingInfo, 1, 0);
            Label warn = Note(L.T("Il ripristino è sperimentale: tieni a portata E-Sys e il file .ncd che il backup salva nella sua cartella.",
                "The restore is experimental: keep E-Sys and the .ncd file the backup saves in its folder at hand."), Theme.Warn);
            var body = new Panel { BackColor = Theme.Panel };
            body.Controls.Add(warn);
            body.Controls.Add(form);
            return Page(L.T("Codifica", "Coding"),
                L.T("Backup della codifica della MGU prima del flash e ripristino dopo.", "Backup of the MGU coding before the flash and restore afterwards."),
                body,
                Action(L.T("Backup codifica", "Back up coding"), "primary", DoBackup),
                Action(L.T("Ripristina (sperimentale)", "Restore (experimental)"), "secondary", DoRestore));
        }

        private Panel PageStore()
        {
            _storeLine = Theme.Label("", Theme.Bold, Theme.Text);
            _storeLine.MaximumSize = new Size(880, 0);
            _storeLine.Dock = DockStyle.Top;
            _storeLine.Margin = new Padding(0, 0, 0, 8);
            _tree = Theme.List();
            _tree.Columns.Add(L.T("Componente", "Component"), 260);
            _tree.Columns.Add(L.T("Installata", "Installed"), 110);
            _tree.Columns.Add(L.T("Ultima", "Latest"), 110);
            _tree.Columns.Add(L.T("Stato", "State"), 240);
            var table = new Frame(_tree) { Dock = DockStyle.Fill };
            var spacer = new Panel { Dock = DockStyle.Top, Height = 8, BackColor = Theme.Panel };
            var body = new Panel { BackColor = Theme.Panel };
            body.Controls.Add(table);
            body.Controls.Add(spacer);
            body.Controls.Add(_storeLine);
            return Page(L.T("Applicazioni MGU (App Store)", "MGU applications (App Store)"),
                L.T("Con internet in auto lo Store si aggiorna anche da solo, dalla sua pagina Installed.",
                    "With internet in the car the Store also updates by itself, from its Installed page."),
                body,
                Action(L.T("Installa / Aggiorna", "Install / Update"), "primary", DoStore),
                Action(L.T("Verifica app installate", "Check installed apps"), "secondary", DoCheck),
                Action(L.T("Controlla aggiornamenti GitHub", "Check GitHub updates"), "secondary", () => DoStoreLatest(false)),
                Action(L.T("Riavvia MGU", "Restart MGU"), "secondary", DoRestart),
                Action(L.T("Rimuovi Store", "Remove Store"), "danger", DoRemove));
        }

        private void ToggleLanguage()
        {
            if (_busy)
            {
                return;
            }
            L.English = !L.English;
            _settings.Language = L.English ? "en" : "it";
            try
            {
                _settings.Save();
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                // the language stays the chosen one until closing
            }
            _i18n = L.English ? Translator.English : Translator.Italian();
            BuildUi();
            var history = new List<string>(_history);
            _history.Clear();
            _log.ClearLines();
            foreach (string text in history)
            {
                Append(text);
            }
        }

        // ------------------------------------------------------------------ log

        /// <summary>A line written by the actions (English original): stamped, kept, shown in the chosen language.</summary>
        private void OnLogLine(string line)
        {
            if (IsDisposed)
            {
                return;
            }
            string stamp = "[" + DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + "] ";
            string text = string.Join("\n", line.Split('\n').Select(l => stamp + l)) + "\n";
            if (InvokeRequired)
            {
                try
                {
                    BeginInvoke(new Action<string>(Append), text);
                }
                catch (InvalidOperationException)
                {
                    // window closing
                }
                return;
            }
            Append(text);
        }

        /// <summary>gui.py _append: kept in the history in English, shown translated, coloured line by line.</summary>
        private void Append(string text)
        {
            if (_log == null || _log.IsDisposed)
            {
                return;
            }
            _history.Add(text);
            string shown = _i18n.Log(text);
            _log.BeginUpdate();
            string body = shown.Replace("\r\n", "\n");
            if (body.EndsWith("\n", StringComparison.Ordinal))
            {
                body = body.Substring(0, body.Length - 1);
            }
            foreach (string line in body.Split('\n'))
            {
                _log.AddLine(line, LineColor(line));
            }
            _log.EndUpdate();
        }

        private static readonly string[] OkStarts = { "FATTO", "DONE", "SSH OK", "Root SSH OK", "Installer verificato", "Installazione completata" };
        private static readonly string[] BadStarts = { "NON RIUSCITO", "FAILED", "ERRORE", "ERROR", "FERMO", "STOPPED",
            "Installazione dello Store non riuscita", "Connessione SSH non riuscita", "Rimozione dello Store" };
        private static readonly string[] WarnStarts = { "ATTENZIONE", "WARNING", "NOTA", "NOTE" };

        private static Color LineColor(string line)
        {
            string body = line;
            int cut = line.Length > 12 ? line.Substring(0, 12).IndexOf("] ", StringComparison.Ordinal) : line.IndexOf("] ", StringComparison.Ordinal);
            if (line.StartsWith("[", StringComparison.Ordinal) && cut >= 0)
            {
                body = line.Substring(cut + 2);
            }
            if (body.StartsWith("$ ", StringComparison.Ordinal))
            {
                return Theme.Accent;
            }
            if (OkStarts.Any(p => body.StartsWith(p, StringComparison.Ordinal)))
            {
                return Theme.Good;
            }
            if (BadStarts.Any(p => body.StartsWith(p, StringComparison.Ordinal)))
            {
                return Theme.Bad;
            }
            if (WarnStarts.Any(p => body.StartsWith(p, StringComparison.Ordinal)))
            {
                return Theme.Warn;
            }
            return Theme.Text;
        }

        private void AppendLater(string text)
        {
            if (IsDisposed)
            {
                return;
            }
            if (InvokeRequired)
            {
                try
                {
                    BeginInvoke(new Action<string>(Append), text);
                }
                catch (InvalidOperationException)
                {
                    // window closing
                }
                return;
            }
            Append(text);
        }

        private static void OpenFolder(string folder)
        {
            try
            {
                Directory.CreateDirectory(folder);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                // shown below
            }
            try
            {
                Process.Start(new ProcessStartInfo("explorer.exe", "\"" + folder + "\"") { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                MessageBox.Show(L.T("La cartella è:\n", "The folder is:\n") + folder + "\n\n(" + ex.Message + ")", L.T("Cartella", "Folder"));
            }
        }

        // ------------------------------------------------------------------ state

        private static string F1(double v)
        {
            return v.ToString("0.0", CultureInfo.InvariantCulture);
        }

        private void SetBatteryChip(double? volts)
        {
            string level = Diag.BatteryLevel(volts);
            Color colour = level == "charger" || level == "ok" ? Theme.Good : level == "low" ? Theme.Warn : level == "verylow" ? Theme.Bad : Theme.Dim;
            string text;
            if (volts == null)
            {
                text = L.T("Batteria: non letta", "Battery: not read");
            }
            else
            {
                string tail = level == "charger" ? L.T(" (caricabatterie)", " (charger)") : level == "verylow" ? L.T(" (molto bassa)", " (very low)")
                    : level == "low" ? L.T(" (bassa)", " (low)") : "";
                text = L.T("Batteria: ", "Battery: ") + F1(volts.Value) + " V" + tail;
            }
            _chipBatt.Text = text;
            _chipBatt.ForeColor = colour;
        }

        private List<BackupInfo> Backups()
        {
            string vin = _vin.Trim();
            if (vin.Length == 0)
            {
                return new List<BackupInfo>();
            }
            return Coding.FindBackups(AppPaths.Preflight, vin);
        }

        private bool HasVerifiedBackup()
        {
            return Backups().Any(b => b.Verified);
        }

        private string RowTitle(StoreRow row)
        {
            string lang = L.English ? "en" : "it";
            if (row.Titles.TryGetValue(lang, out string? t) && !string.IsNullOrEmpty(t))
            {
                return t;
            }
            if (row.Titles.TryGetValue("en", out string? en) && !string.IsNullOrEmpty(en))
            {
                return en;
            }
            return row.Id;
        }

        private static (string it, string en, Color colour)? RowText(string? state)
        {
            switch (state)
            {
                case Store.RowCurrent:
                    return ("Aggiornato", "Up to date", Theme.Good);
                case Store.RowUpdate:
                    return ("Aggiornamento disponibile", "Update available", Theme.Warn);
                case Store.RowMissing:
                    return ("Non installato", "Not installed", Theme.Accent);
                case Store.RowNewer:
                    return ("Più recente di quella pubblicata", "Newer than the published one", Theme.Dim);
                case Store.RowOther:
                    return ("Installato (altra fonte)", "Installed (other source)", Theme.Dim);
                default:
                    return null;
            }
        }

        /// <summary>Fills the pages, the table and the chips from the state of the last check (gui.py _refresh).</summary>
        private void RefreshState()
        {
            CheckResult? s = _state;
            CheckResult.CarInfo? car = s?.Car;
            CheckResult.RootInfo? root = s?.Root;
            CheckResult.StoreInfo? store = s?.Store;
            CheckResult.CatalogInfo? catalog = s?.Catalog;
            SetBatteryChip(car?.Battery);

            if (car == null)
            {
                SetChip(_chipCar, L.T("Vettura: non collegata", "Car: not connected"), Theme.Dim);
            }
            else if (!string.IsNullOrEmpty(car.Error))
            {
                SetChip(_chipCar, L.T("Vettura: non trovata", "Car: not found"), Theme.Bad);
            }
            else
            {
                string via = car.Via == "hotspot" ? "hotspot" : "ENET";
                SetChip(_chipCar, L.T("Vettura: collegata via ", "Car: connected via ") + via + ", MGU " + (string.IsNullOrEmpty(car.MguIp) ? "?" : car.MguIp), Theme.Good);
            }
            string missing = L.T("Non disponibile", "Not available");
            _carSerial.Text = string.IsNullOrEmpty(car?.Serial) ? missing : car!.Serial!;
            string hardware = (string.IsNullOrEmpty(car?.Hardware) ? missing : car!.Hardware!).Split(',')[0];
            _carHardware.Text = hardware.StartsWith("HWEL ", StringComparison.Ordinal) ? hardware.Substring(5) : hardware;

            if (root == null)
            {
                SetChip(_chipSsh, L.T("SSH: da verificare", "SSH: to be checked"), Theme.Dim);
            }
            else if (root.Active)
            {
                SetChip(_chipSsh, L.T("SSH: root attivo", "SSH: root active"), Theme.Good);
            }
            else if (root.Reason == "login-refused" || root.Reason == "key-unreadable")
            {
                SetChip(_chipSsh, L.T("SSH: chiave rifiutata", "SSH: key refused"), Theme.Bad);
            }
            else
            {
                SetChip(_chipSsh, L.T("SSH: non attivo", "SSH: not active"), Theme.Warn);
            }

            List<BackupInfo> backups = Backups();
            if (backups.Count > 0)
            {
                BackupInfo b = backups[0];
                _codingInfo.Text = L.T("backup del ", "backup of ") + b.Taken + " UTC, " + b.Blocks + L.T(" blocchi", " blocks")
                    + (b.Verified ? "" : L.T(" (NON verificato)", " (NOT verified)"));
                _codingInfo.ForeColor = b.Verified ? Theme.Text : Theme.Warn;
                SetChip(_chipCoding, L.T("Codifica: backup del ", "Coding: backup of ") + b.Taken + " UTC" + (b.Verified ? "" : L.T(", non verificato", ", not verified")),
                    b.Verified ? Theme.Good : Theme.Warn);
            }
            else
            {
                _codingInfo.Text = L.T("nessun backup per questo VIN", "no backup for this VIN");
                _codingInfo.ForeColor = Theme.Dim;
                SetChip(_chipCoding, L.T("Codifica: nessun backup", "Coding: no backup"), Theme.Dim);
            }

            _tree.BeginUpdate();
            _tree.Items.Clear();
            List<StoreRow> rows = store?.Rows != null && store.Rows.Count > 0 ? store.Rows : catalog?.Rows ?? new List<StoreRow>();
            foreach (StoreRow row in rows)
            {
                (string it, string en, Color colour)? rt = RowText(row.State);
                string text = rt != null ? L.T(rt.Value.it, rt.Value.en) : L.T("Da confrontare con la MGU", "To be compared with the MGU");
                var item = new ListViewItem(new[]
                {
                    RowTitle(row),
                    string.IsNullOrEmpty(row.Installed) ? "—" : row.Installed!,
                    string.IsNullOrEmpty(row.Latest) ? "—" : row.Latest!,
                    text,
                });
                if (rt != null)
                {
                    item.ForeColor = rt.Value.colour;
                }
                _tree.Items.Add(item);
            }
            _tree.EndUpdate();

            string? latest = rows.FirstOrDefault(r => r.Id == "robertn_store")?.Latest;
            bool offline = catalog != null && !catalog.Online;
            string suffix = offline ? L.T("  (versioni dell'ultimo controllo, senza internet)", "  (versions of the last check, no internet)") : "";
            StoreSummary summary = store?.Summary ?? new StoreSummary();
            int pending = summary.Updates + summary.Missing;
            string installed = summary.Store ?? "?";
            string line;
            Color colour;
            if (store != null && !string.IsNullOrEmpty(store.Error))
            {
                SetChip(_chipStore, L.T("Store: verifica non riuscita", "Store: check failed"), Theme.Bad);
                line = L.T("Lettura delle versioni installate non riuscita: vedi il registro.", "Reading the installed versions failed: see the log.");
                colour = Theme.Bad;
            }
            else if (store != null && !summary.Installed)
            {
                SetChip(_chipStore, L.T("Store: non installato", "Store: not installed"), Theme.Accent);
                line = L.T("Lo Store non è installato su questa MGU.", "The Store is not installed on this MGU.") + suffix;
                colour = Theme.Text;
            }
            else if (store != null && pending > 0)
            {
                if (pending == 1)
                {
                    SetChip(_chipStore, L.T("Store: 1 aggiornamento", "Store: 1 update"), Theme.Warn);
                    line = L.T("Store " + installed + " installato: 1 aggiornamento disponibile.", "Store " + installed + " installed: 1 update available.");
                }
                else
                {
                    SetChip(_chipStore, L.T("Store: " + pending + " aggiornamenti", "Store: " + pending + " updates"), Theme.Warn);
                    line = L.T("Store " + installed + " installato: " + pending + " aggiornamenti disponibili.", "Store " + installed + " installed: " + pending + " updates available.");
                }
                line += suffix;
                colour = Theme.Warn;
            }
            else if (store != null)
            {
                SetChip(_chipStore, L.T("Store: aggiornato", "Store: up to date"), Theme.Good);
                line = L.T("Store " + installed + " installato: è tutto aggiornato.", "Store " + installed + " installed: everything is up to date.") + suffix;
                colour = Theme.Good;
            }
            else
            {
                SetChip(_chipStore, L.T("Store: da verificare", "Store: to be checked"), Theme.Dim);
                if (_storeLoading)
                {
                    line = L.T("Lettura delle ultime versioni di mgu-store da GitHub…", "Reading the latest mgu-store versions from GitHub…");
                    colour = Theme.Dim;
                }
                else if (_storeError != null)
                {
                    line = L.T("Versioni da GitHub non lette (" + _storeError + "). Premi “Controlla aggiornamenti GitHub” per riprovare.",
                        "Versions from GitHub not read (" + _storeError + "). Press “Check GitHub updates” to try again.");
                    colour = Theme.Warn;
                }
                else if (!string.IsNullOrEmpty(latest))
                {
                    line = L.T("Ultimo Store pubblicato: " + latest + ". Collega la vettura per confrontarlo con la MGU.",
                        "Latest published Store: " + latest + ". Connect the car to compare it with the MGU.") + suffix;
                    colour = Theme.Text;
                }
                else
                {
                    line = L.T("Premi “Connetti vettura” per leggere le versioni.", "Press “Connect car” to read the versions.");
                    colour = Theme.Dim;
                }
            }
            _storeLine.Text = line;
            _storeLine.ForeColor = colour;
        }

        private static void SetChip(Chip chip, string text, Color colour)
        {
            chip.Text = text;
            chip.ForeColor = colour;
        }

        /// <summary>After "Connect car": the fields from what was read, the variant when it is certain.</summary>
        private void LoadState(CheckResult? state)
        {
            _state = state;
            CheckResult.CarInfo? car = state?.Car;
            _filling = true;
            if (car != null && !string.IsNullOrEmpty(car.Vin) && _tbVin.Text.Trim().Length == 0)
            {
                _tbVin.Text = car.Vin;
            }
            if (car != null && !string.IsNullOrEmpty(car.MguIp))
            {
                _tbMguIp.Text = car.MguIp;
            }
            if (car != null && car.Via == "hotspot")
            {
                _tbGateway.Text = "hotspot";
            }
            _filling = false;
            ApplyDetectedVariant(car?.Variant);
            RefreshState();
        }

        /// <summary>Sets the variant by itself only when it is certain (ID7); for ID8 the user picks BDC3/BCP. Never over a choice already made.</summary>
        private void ApplyDetectedVariant(Variant? variant)
        {
            if (variant == null || Arches.Contains(_arch))
            {
                return;
            }
            string msg = L.English ? variant.En : variant.It;
            int idx = variant.Code != null ? Array.IndexOf(Arches, variant.Code) : -1;
            if (idx >= 0)
            {
                _variantBox.SelectedIndex = idx + 1;
                _arch = Arches[idx];
            }
            if (msg.Length > 0)
            {
                Append(L.T("Riconoscimento: ", "Detected: ") + msg + "\n");
            }
        }

        // ------------------------------------------------------------------ battery monitor

        /// <summary>
        /// Idle and connected: reads the voltage every ~10 s on a short connection and updates the chip. NEVER while
        /// an operation runs (no second connection while flashing). Same gateway rule as MGU Plus 1.x: empty or
        /// "hotspot" -> discovery, otherwise the address in the field ("auto" is not an address: nothing is read).
        /// </summary>
        private void StartBatteryMonitor()
        {
            var t = new Thread(BatteryLoop) { IsBackground = true, Name = "battery" };
            t.Start();
        }

        private void BatteryLoop()
        {
            while (!_stopBattery)
            {
                if (_state != null && !_busy)
                {
                    string? gw = _gatewayText.Trim();
                    try
                    {
                        if (gw.Length == 0 || gw == "hotspot")
                        {
                            List<GatewayInfo> gws = Discovery.Discover();
                            gw = gws.Count > 0 ? gws[0].Ip : null;
                        }
                        if (!string.IsNullOrEmpty(gw) && gw != "hotspot" && gw != "auto")
                        {
                            var client = new EnetClient(gw);
                            double? volts;
                            client.Connect();
                            try
                            {
                                volts = Diag.ReadBattery(client);
                            }
                            finally
                            {
                                client.Close();
                            }
                            if (volts != null && !IsDisposed)
                            {
                                BeginInvoke(new Action(() => BatteryTick(volts.Value)));
                            }
                        }
                    }
                    catch (Exception)
                    {
                        // best effort, never disturbs
                    }
                }
                for (int i = 0; i < 100; i++)
                {
                    if (_stopBattery)
                    {
                        return;
                    }
                    Thread.Sleep(100);
                }
            }
        }

        private void BatteryTick(double volts)
        {
            if (_state == null)
            {
                return;
            }
            _state.Car ??= new CheckResult.CarInfo();
            _state.Car.Battery = volts;
            SetBatteryChip(volts);
        }

        // ------------------------------------------------------------------ running

        private void Busy(bool on, string? text = null)
        {
            _busy = on;
            foreach (Button b in _actions)
            {
                b.Enabled = !on;
            }
            _busyBar.Running = on;
            if (on)
            {
                _chipBusy.Text = text ?? L.T("Operazione in corso: non scollegare il cavo e non spegnere l'auto…",
                    "Operation running: do not unplug the cable and do not switch the car off…");
                _chipBusy.Visible = true;
                UseWaitCursor = true;
            }
            else
            {
                _chipBusy.Visible = false;
                UseWaitCursor = false;
                RefreshState();
            }
        }

        private List<string> CommonArgs()
        {
            var args = new List<string> { "--yes" };
            if (_vin.Trim().Length > 0)
            {
                args.Add("--vin");
                args.Add(_vin.Trim());
            }
            if (_gateway.Trim().Length > 0)
            {
                args.Add("--gateway");
                args.Add(_gateway.Trim());
            }
            if (_mguIp.Trim().Length > 0)
            {
                args.Add("--mgu-ip");
                args.Add(_mguIp.Trim());
            }
            if (Arches.Contains(_arch))
            {
                args.Add("--arch");
                args.Add(_arch);
            }
            return args;
        }

        private List<string> PersistArgs()
        {
            var args = new List<string> { "--persist" };
            if (!_disableDebug)
            {
                args.Add("--keep-debug");
            }
            args.Add(_uniqueKey ? "--unique-key" : "--no-unique-key");
            return args;
        }

        private static List<string> Argv(string action, params List<string>[] parts)
        {
            var a = new List<string> { action };
            foreach (List<string> p in parts)
            {
                a.AddRange(p);
            }
            return a;
        }

        /// <summary>Runs one Tool action on a thread; onDone(rc) runs on the window thread when it has finished.</summary>
        private void Run(List<string> argv, string label, Action<int, CheckResult?>? onDone = null, string? text = null)
        {
            if (_busy)
            {
                return;
            }
            Busy(true, text);
            Append("\n$ ssh_enable " + string.Join(" ", argv) + "\n");
            Task.Run(() =>
            {
                int rc = 1;
                CheckResult? state = null;
                try
                {
                    var tool = new Tool(ToolArgs.Parse(argv));
                    rc = tool.Run();
                    state = tool.State;
                }
                catch (Exception e)
                {
                    AppendLater("\nERROR: " + e.Message + "\n");
                }
                AppendLater("\n[" + label + " finished, exit " + rc + "]\n");
                try
                {
                    BeginInvoke(new Action(() =>
                    {
                        Busy(false);
                        onDone?.Invoke(rc, state);
                    }));
                }
                catch (InvalidOperationException)
                {
                    // window closed
                }
            });
        }

        private bool Ask(string title, string text, bool warning = false)
        {
            return MessageBox.Show(this, text, title, MessageBoxButtons.YesNo, warning ? MessageBoxIcon.Warning : MessageBoxIcon.Question) == DialogResult.Yes;
        }

        private void Info(string title, string text)
        {
            MessageBox.Show(this, text, title, MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private void WarnBox(string title, string text)
        {
            MessageBox.Show(this, text, title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        private void ErrorBox(string title, string text)
        {
            MessageBox.Show(this, text, title, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }

        private bool RequireVariant()
        {
            if (Arches.Contains(_arch))
            {
                return true;
            }
            ErrorBox(L.T("Scegli il tipo di MGU", "Choose the MGU type"),
                L.T("Prima del flash scegli il tipo di MGU (ID7, ID8 BDC3 o ID8 BCP) in “Collegamento”.\n\n"
                    + "Non c'è un valore predefinito apposta: flashare la variante sbagliata scrive in parte "
                    + "l'immagine sbagliata e può lasciare l'unità bloccata in modalità di programmazione.",
                    "Before the flash choose the MGU type (ID7, ID8 BDC3 or ID8 BCP) in “Connection”.\n\n"
                    + "There is no default on purpose: flashing the wrong variant partly writes the wrong image and "
                    + "can leave the unit stuck in programming mode."));
            return false;
        }

        private bool RequireVin()
        {
            if (_vin.Trim().Length > 0)
            {
                return true;
            }
            ErrorBox(L.T("VIN obbligatorio", "VIN required"),
                L.T("Il flash scrive il VIN sull'unità, quindi è obbligatorio.\nPremi prima “Connetti vettura” o “Leggi solo VIN”.",
                    "The flash writes the VIN to the unit, so it is required.\nPress “Connect car” or “Read VIN only” first."));
            return false;
        }

        /// <summary>Low-voltage warning before an operation: warns but lets the user go on. True = go, false = cancel.</summary>
        private bool BatteryOkToProceed(string whatIt, string whatEn)
        {
            double? volts = _state?.Car?.Battery;
            if (volts == null || volts >= Diag.BatteryFlashMinV)
            {
                return true;
            }
            string v = F1(volts.Value);
            string min = F1(Diag.BatteryFlashMinV);
            return Ask(L.T("Tensione batteria bassa", "Low battery voltage"),
                L.T("La batteria è a " + v + " V, sotto i " + min + " V consigliati.\n\n"
                    + "Fare " + whatIt + " con la tensione bassa è rischioso: collega un caricabatterie prima.\n\n"
                    + "Procedere comunque?",
                    "The battery is at " + v + " V, below the recommended " + min + " V.\n\n"
                    + "Doing " + whatEn + " with low voltage is risky: connect a charger first.\n\n"
                    + "Proceed anyway?"), true);
        }

        /// <summary>Before the first flash: a bootloader already seen refusing the debug mode. True = go, false = cancel.</summary>
        private bool BootloaderOkToProceed()
        {
            string? sw = _state?.Car?.Variant?.Software;
            if (!Diag.RefusedBootloader(sw, _state?.Car?.Hardware))
            {
                return true;
            }
            return Ask(L.T("Bootloader a rischio", "Bootloader at risk"),
                L.T("Questa MGU ha il bootloader " + sw + ".\n\n"
                    + "Su altre auto con questa versione il flash è finito bene, ma la MGU ha rifiutato la modalità debug: "
                    + "SSH non si è aperto e la codifica, cancellata dal flash, era da ripristinare. Gli abbinamenti Digital Key "
                    + "si perdono comunque.\n\n"
                    + "Non è certo: su alcune auto con 030.016.006 SSH si è aperto. Aggiornare l'I-Step non risolve e può peggiorare.\n\n"
                    + "Procedere comunque?",
                    "This MGU has bootloader " + sw + ".\n\n"
                    + "On other cars with this version the flash completed, but the MGU refused the debug mode: SSH did not open "
                    + "and the coding, erased by the flash, had to be restored. The Digital Key pairings are lost anyway.\n\n"
                    + "It is not certain: on some cars with 030.016.006 SSH opened. Updating the I-Step does not fix it and can make it worse.\n\n"
                    + "Proceed anyway?"), true);
        }

        // ------------------------------------------------------------------ actions

        private void DoCheck()
        {
            Run(Argv("check", CommonArgs()), "check", (rc, state) => LoadState(state),
                L.T("Lettura della vettura e delle versioni in corso…", "Reading the car and the versions…"));
        }

        private void DoEnable()
        {
            Run(Argv("enable", PersistArgs(), CommonArgs()), "enable", (rc, s) => DoCheck());
        }

        private void DoFlash()
        {
            if (!RequireVariant() || !RequireVin())
            {
                return;
            }
            if (!BatteryOkToProceed("il flash", "the flash"))
            {
                return;
            }
            if (!BootloaderOkToProceed())
            {
                return;
            }
            string vin = _vin.Trim();
            if (!Ask(L.T("Prima predisposizione MGU", "First MGU setup"),
                L.T("La head unit entra in modalità di programmazione e si riavvia.\n\n"
                    + "Sull'unità verrà scritto il VIN " + vin + ".\n\n"
                    + "Il flash cancella la codifica (CAFD), alcune impostazioni e gli abbinamenti Digital Key. "
                    + "Hai fatto il backup della codifica?\n\n"
                    + "Auto con impianto Harman Kardon o Bowers & Wilkins: la configurazione audio sta nella codifica. "
                    + "Se dopo il flash la codifica non torna completa, il suono peggiora e compaiono gli errori B7F87B "
                    + "(configurazione audio incoerente) e B7F500 (microfono non calibrato, si risolve solo con ISTA).\n\nContinuare?",
                    "The head unit enters programming mode and restarts.\n\n"
                    + "The VIN " + vin + " will be written to the unit.\n\n"
                    + "The flash erases the coding (CAFD), some settings and the Digital Key pairings. "
                    + "Did you back up the coding?\n\n"
                    + "Cars with Harman Kardon or Bowers & Wilkins audio: the audio configuration lives in the coding. "
                    + "If the coding does not come back complete after the flash, the sound gets worse and the faults B7F87B "
                    + "(audio configuration inconsistent) and B7F500 (microphone not calibrated, fixed only with ISTA) appear.\n\nContinue?"), true))
            {
                return;
            }
            if (!HasVerifiedBackup())
            {
                DialogResult answer = MessageBox.Show(this,
                    L.T("Per il VIN " + vin + " non c'è ancora un backup verificato della codifica.\n\n"
                        + "Sì = fai prima il backup (consigliato), poi il flash.\n"
                        + "No = flash senza backup.\nAnnulla = non fare nulla.",
                        "There is no verified coding backup for VIN " + vin + " yet.\n\n"
                        + "Yes = back up first (recommended), then flash.\n"
                        + "No = flash without a backup.\nCancel = do nothing."),
                    L.T("Backup della codifica", "Coding backup"), MessageBoxButtons.YesNoCancel, MessageBoxIcon.Warning);
                if (answer == DialogResult.Cancel)
                {
                    return;
                }
                if (answer == DialogResult.Yes)
                {
                    Run(Argv("preflight", CommonArgs()), "preflight", (rc, s) => FlashAfterBackup(rc),
                        L.T("Backup della codifica in corso (sola lettura)…", "Coding backup running (read only)…"));
                    return;
                }
            }
            StartFlash();
        }

        private void FlashAfterBackup(int rc)
        {
            if (rc == 0 && HasVerifiedBackup())
            {
                StartFlash();
            }
            else
            {
                ErrorBox(L.T("Backup codifica", "Coding backup"),
                    L.T("Il backup non è riuscito o non è verificato: il flash NON è partito. Il motivo è nel registro.",
                        "The backup failed or is not verified: the flash did NOT start. The reason is in the log."));
            }
        }

        private void StartFlash()
        {
            Run(Argv("flash", PersistArgs(), CommonArgs()), "flash", (rc, s) => FlashDone(rc),
                L.T("Flash in corso: non scollegare il PC e non avviare altre operazioni…", "Flash running: do not unplug the PC and do not start other operations…"));
        }

        /// <summary>After a successful flash the coding is erased: say what comes before the Store.</summary>
        private void FlashDone(int rc)
        {
            if (rc == 0 && HasVerifiedBackup())
            {
                if (Ask(L.T("Accesso SSH completato", "SSH access done"),
                    L.T("Root SSH attivo. Il flash ha cancellato la codifica della head unit.\n\n"
                        + "Ripristinarla adesso dal backup (sperimentale)?\n\n"
                        + "No = la ripristini tu con E-Sys (inserisci la CAFD del backup, poi scrivi il file .ncd: vedi RESTORE.txt).",
                        "Root SSH active. The flash erased the head unit coding.\n\n"
                        + "Restore it now from the backup (experimental)?\n\n"
                        + "No = you restore it yourself with E-Sys (inject the backup's CAFD, then write the .ncd file: see RESTORE.txt).")))
                {
                    Run(Argv("coding-restore", CommonArgs()), "coding-restore", (r, s) => RestoreDone(r),
                        L.T("Ripristino della codifica in corso: non scollegare il cavo e non spegnere l'auto…",
                            "Coding restore running: do not unplug the cable and do not switch the car off…"));
                    return;
                }
            }
            else if (rc == 0)
            {
                Info(L.T("Accesso SSH completato", "SSH access done"),
                    L.T("Root SSH attivo.\n\nIl flash ha cancellato la codifica della head unit: ripristinala adesso con "
                        + "E-Sys (CAFD del backup, poi file .ncd) e riavvia la head unit.\n\n"
                        + "Quando la MGU è di nuovo accesa, premi “Installa / Aggiorna”.",
                        "Root SSH active.\n\nThe flash erased the head unit coding: restore it now with "
                        + "E-Sys (the backup's CAFD, then the .ncd file) and restart the head unit.\n\n"
                        + "When the MGU is on again, press “Install / Update”."));
            }
            DoCheck();
        }

        private void DoFixKey()
        {
            if (!RequireVariant() || !RequireVin())
            {
                return;
            }
            string vin = _vin.Trim();
            if (!Ask(L.T("Correggere la chiave SSH rifiutata?", "Fix the refused SSH key?"),
                L.T("Per le unità in cui flash e registrazione riescono e la porta 22 si apre, ma l'accesso root "
                    + "viene rifiutato perché la loro chiave originale è diversa.\n\n"
                    + "Da usare SOLO se dopo \"Flash + Apri SSH\" la porta 22 si è aperta. Come primo flash la MGU "
                    + "rifiuta SSH e la codifica si cancella per niente.\n\n"
                    + "Rifà il flash dell'immagine di debug con la nostra chiave nell'unica regione non firmata. "
                    + "Nel caso peggiore la chiave non resta, nessun blocco. La head unit si riavvia e, come ogni "
                    + "flash, la codifica CAFD si cancella: ripristinala dal backup.\n\n"
                    + "Sull'unità verrà scritto il VIN " + vin + ".\n\nContinuare?",
                    "For units where flash and enrollment succeed and port 22 opens, but root login is refused "
                    + "because their original key is different.\n\n"
                    + "Use it ONLY if port 22 opened after \"Flash + Open SSH\". As the first flash the MGU refuses "
                    + "SSH and the coding is erased for nothing.\n\n"
                    + "It flashes the debug image again with our key in the only unsigned region. "
                    + "In the worst case the key does not stay, no brick. The head unit restarts and, like every "
                    + "flash, the CAFD coding is erased: restore it from the backup.\n\n"
                    + "The VIN " + vin + " will be written to the unit.\n\nContinue?"), true))
            {
                return;
            }
            Run(Argv("fix-key", PersistArgs(), CommonArgs()), "fix-key", (rc, s) => DoCheck());
        }

        private void DoRestore()
        {
            if (!RequireVin())
            {
                return;
            }
            if (!BatteryOkToProceed("il ripristino", "the restore"))
            {
                return;
            }
            if (!HasVerifiedBackup())
            {
                ErrorBox(L.T("Ripristino codifica", "Coding restore"),
                    L.T("Non c'è un backup verificato della codifica per il VIN " + _vin.Trim() + ".\n\n"
                        + "Il backup va fatto PRIMA del flash con “Backup codifica”.",
                        "There is no verified coding backup for VIN " + _vin.Trim() + ".\n\n"
                        + "The backup has to be made BEFORE the flash with “Back up coding”."));
                return;
            }
            if (!Ask(L.T("Ripristino codifica (sperimentale)", "Coding restore (experimental)"),
                L.T("Riscrive sulla MGU la codifica dell'ultimo backup di questo VIN, blocco per blocco, rileggendo "
                    + "ogni blocco, poi la finalizza, abbina il VIN e la riavvia. Dopo il riavvio rilegge i blocchi e "
                    + "cancella gli errori della MGU. Si ferma al primo rifiuto senza ripetere la scrittura.\n\n"
                    + "È SPERIMENTALE: tieni a portata E-Sys e il file .ncd del backup. Nel caso peggiore la MGU resta senza "
                    + "codifica, come dopo il flash.\n\nContinuare?",
                    "Writes the coding of the latest backup of this VIN back to the MGU, block by block, reading "
                    + "every block back, then finalizes it, pairs the VIN and restarts it. After the restart it reads the "
                    + "blocks back and clears the MGU's faults. It stops at the first refusal without repeating the write.\n\n"
                    + "It is EXPERIMENTAL: keep E-Sys and the backup's .ncd file at hand. In the worst case the MGU stays without "
                    + "coding, as after the flash.\n\nContinue?"), true))
            {
                return;
            }
            Run(Argv("coding-restore", CommonArgs()), "coding-restore", (rc, s) => RestoreDone(rc),
                L.T("Ripristino della codifica in corso: non scollegare il cavo e non spegnere l'auto…",
                    "Coding restore running: do not unplug the cable and do not switch the car off…"));
        }

        private void RestoreDone(int rc)
        {
            string title = L.T("Ripristino codifica", "Coding restore");
            if (rc == 0)
            {
                Info(title, L.T("Codifica ripristinata: la MGU riporta di nuovo la sua CAFD e i blocchi riletti dopo il riavvio "
                    + "sono identici al backup.\n\n"
                    + "Quando la MGU è riaccesa controlla lingua, retrocamera e menu, poi premi “Installa / Aggiorna”.",
                    "Coding restored: the MGU reports its CAFD again and the blocks read after the restart are identical "
                    + "to the backup.\n\n"
                    + "When the MGU is on again check language, reverse camera and menus, then press “Install / Update”."));
            }
            else if (rc == Tool.ExitCodingPartial)
            {
                WarnBox(title, L.T("I blocchi sono stati scritti, ma la MGU non riporta ancora la sua CAFD o i blocchi riletti "
                    + "dopo il riavvio non coincidono col backup.\n\n"
                    + "Completa con E-Sys (inserisci la CAFD del backup, poi scrivi il file .ncd: vedi RESTORE.txt) e conserva il registro in data\\logs: serve a migliorare il ripristino.",
                    "The blocks were written, but the MGU does not report its CAFD yet or the blocks read after the restart "
                    + "differ from the backup.\n\n"
                    + "Finish with E-Sys (inject the backup's CAFD, then write the .ncd file: see RESTORE.txt) and keep the log in data\\logs: it helps to improve the restore."));
            }
            else
            {
                ErrorBox(title, L.T("Il ripristino si è fermato: il motivo è nel registro.\n\n"
                    + "Ripristina con E-Sys (inserisci la CAFD del backup, poi scrivi il file .ncd: vedi RESTORE.txt) e conserva il registro in data\\logs.",
                    "The restore stopped: the reason is in the log.\n\n"
                    + "Restore with E-Sys (inject the backup's CAFD, then write the .ncd file: see RESTORE.txt) and keep the log in data\\logs."));
            }
            DoCheck();
        }

        private void DoBackup()
        {
            Run(Argv("preflight", CommonArgs()), "preflight", (rc, s) => BackupDone(rc),
                L.T("Backup della codifica in corso (sola lettura)…", "Coding backup running (read only)…"));
        }

        private void BackupDone(int rc)
        {
            string folder = AppPaths.Preflight;
            if (rc == 0)
            {
                Info(L.T("Backup codifica", "Coding backup"),
                    L.T("Backup della codifica salvato e verificato in:\n" + folder + "\n\nCopialo anche fuori da questo PC prima del flash.",
                        "Coding backup saved and verified in:\n" + folder + "\n\nCopy it outside this PC too before the flash."));
                OpenFolder(folder);
            }
            else
            {
                WarnBox(L.T("Backup codifica", "Coding backup"),
                    L.T("Il backup non è completo o non è verificato: non farci affidamento come unico backup. Il motivo è nel registro.",
                        "The backup is not complete or not verified: do not rely on it as the only backup. The reason is in the log."));
            }
        }

        private void DoDisable()
        {
            if (!Ask(L.T("Disattivare SSH?", "Disable SSH?"),
                L.T("Riportare SSH allo stato originale e spegnere la modalità debug sulla head unit?\n\n"
                    + "Lo Store installato resta, ma senza SSH non si aggiorna da qui.",
                    "Put SSH back to its original state and switch debug mode off on the head unit?\n\n"
                    + "The installed Store stays, but without SSH it cannot be updated from here.")))
            {
                return;
            }
            Run(Argv("disable", CommonArgs()), "disable", (rc, s) => DoCheck());
        }

        /// <summary>Recovery for a unit stuck on the blue programming screen after a failed flash (exit-prog).</summary>
        private void DoExitProg()
        {
            if (!Ask(L.T("Uscire dalla modalità di programmazione?", "Exit programming mode?"),
                L.T("Da usare se la head unit è rimasta sullo schermo blu di programmazione dopo un flash non riuscito.\n\n"
                    + "Manda la chiusura della programmazione (31 01 0F 0C 00), la routine di fine programmazione (31 01 10 0F) "
                    + "e il riavvio (11 01), come alla fine di un flash. Non scrive nulla. La head unit torna dopo circa 30 secondi.\n\n"
                    + "Se resta sullo schermo blu, il flash si è fermato dopo aver cancellato il software: questa funzione non basta, "
                    + "il software va riscritto con E-Sys. Non cancella la modalità trasporto (errore 026300): quella si cancella con ISTA.\n\n"
                    + "Continuare?",
                    "Use it if the head unit stayed on the blue programming screen after a failed flash.\n\n"
                    + "Sends the end of programming (31 01 0F 0C 00), the finish-programming routine (31 01 10 0F) and the "
                    + "restart (11 01), as at the end of a flash. It writes nothing. The head unit comes back after about 30 seconds.\n\n"
                    + "If it stays on the blue screen, the flash stopped after the software was erased: this function is not enough, "
                    + "the software has to be written again with E-Sys. It does not clear transport mode (fault 026300): clear that with ISTA.\n\n"
                    + "Continue?")))
            {
                return;
            }
            Run(Argv("exit-prog", CommonArgs()), "exit-prog", (rc, s) => DoCheck());
        }

        private void DoStore()
        {
            if (!BatteryOkToProceed("l'installazione", "the install"))
            {
                return;
            }
            if (!Ask(L.T("Installare / aggiornare lo Store?", "Install / update the Store?"),
                L.T("Installa mgu-store sulla head unit tramite root SSH, o lo aggiorna all'ultima versione.\n\n"
                    + "Tieni l'auto sveglia e con alimentazione stabile (motore acceso o caricabatterie) fino alla "
                    + "fine, e questo PC collegato a internet.\n\nContinuare?",
                    "Installs mgu-store on the head unit over root SSH, or updates it to the latest version.\n\n"
                    + "Keep the car awake with a stable power supply (engine running or battery charger) until the "
                    + "end, and this PC connected to the internet.\n\nContinue?")))
            {
                return;
            }
            Run(Argv("store", CommonArgs()), "store", (rc, s) => StoreDone(rc), L.T("Installazione dello Store in corso…", "Store installation running…"));
        }

        private bool AskRestart(string message)
        {
            if (Ask(L.T("Riavviare la MGU?", "Restart the MGU?"), message))
            {
                Run(Argv("store-restart", CommonArgs()), "store-restart", null, L.T("Riavvio della MGU in corso…", "MGU restart running…"));
                return true;
            }
            return false;
        }

        private void StoreDone(int rc)
        {
            if (rc == Store.ExitRestartNeeded)
            {
                if (AskRestart(L.T("Lo Store è installato.\n\nRiavviare ora la MGU per rendere effettiva la modifica?",
                    "The Store is installed.\n\nRestart the MGU now to apply the change?")))
                {
                    return;
                }
            }
            else if (rc == Store.ExitDone)
            {
                Info(L.T("Store installato", "Store installed"), L.T("Lo Store è installato: la sua icona è tra le app dell'auto.",
                    "The Store is installed: its icon is among the car's apps."));
            }
            else if (rc == Store.ExitRefused)
            {
                WarnBox(L.T("Store non installato", "Store not installed"),
                    L.T("L'installer si è fermato prima di cambiare qualsiasi cosa.\n\n"
                        + "Se il registro dice che manca la codifica (normale dopo un flash): ripristinala (Codifica > "
                        + "Ripristina, oppure E-Sys: CAFD del backup e poi file .ncd), poi spegni il quadro, aspetta che lo schermo si spenga, "
                        + "riaccendi e premi di nuovo “Installa / Aggiorna”.",
                        "The installer stopped before changing anything.\n\n"
                        + "If the log says the coding is missing (normal after a flash): restore it (Coding > Restore, or "
                        + "E-Sys: the backup's CAFD, then the .ncd file), then switch the ignition off, wait for the screen to go dark, switch it "
                        + "on and press “Install / Update” again."));
            }
            else
            {
                ErrorBox(L.T("Store non installato", "Store not installed"),
                    L.T("L'installazione non è terminata. Il motivo è nel registro.", "The installation did not finish. The reason is in the log."));
            }
            DoCheck();
        }

        private void DoRemove()
        {
            if (!Ask(L.T("Rimuovere lo Store?", "Remove the Store?"),
                L.T("Toglie dalla head unit tutto quello che l'installazione dello Store ha messo: app, strumenti, "
                    + "sorgenti e token.\n\nL'accesso SSH resta.\n\nContinuare?",
                    "Removes from the head unit everything the Store installation put there: apps, tools, "
                    + "sources and tokens.\n\nSSH access stays.\n\nContinue?"), true))
            {
                return;
            }
            Run(Argv("store-remove", CommonArgs()), "store-remove", (rc, s) => RemoveDone(rc), L.T("Rimozione dello Store in corso…", "Store removal running…"));
        }

        private void RemoveDone(int rc)
        {
            if (rc == Store.ExitRestartNeeded)
            {
                if (AskRestart(L.T("Lo Store è stato rimosso.\n\nRiavviare ora la MGU per completare la rimozione?",
                    "The Store was removed.\n\nRestart the MGU now to complete the removal?")))
                {
                    return;
                }
            }
            else if (rc == Store.ExitDone)
            {
                Info(L.T("Store rimosso", "Store removed"), L.T("Lo Store è stato rimosso dalla head unit.", "The Store was removed from the head unit."));
            }
            else
            {
                ErrorBox(L.T("Rimozione non completata", "Removal not completed"),
                    L.T("La rimozione non è terminata. Il motivo è nel registro.", "The removal did not finish. The reason is in the log."));
            }
            DoCheck();
        }

        private void DoRestart()
        {
            if (!Ask(L.T("Riavviare la MGU?", "Restart the MGU?"),
                L.T("Riavviare adesso la head unit? Torna attiva dopo circa un minuto.", "Restart the head unit now? It is back after about a minute.")))
            {
                return;
            }
            Run(Argv("store-restart", CommonArgs()), "store-restart", null, L.T("Riavvio della MGU in corso…", "MGU restart running…"));
        }

        private void DetectVin()
        {
            if (_busy)
            {
                return;
            }
            Busy(true, L.T("Ricerca del gateway ENET…", "Looking for the ENET gateway…"));
            Append("\nScanning for an ENET gateway (UDP 6811)…\n");
            Task.Run(() =>
            {
                List<GatewayInfo> gws;
                try
                {
                    gws = Discovery.Discover(log: m => AppendLater(m + "\n"));
                }
                catch (Exception e)
                {
                    gws = new List<GatewayInfo>();
                    AppendLater("Discovery failed: " + e.Message + "\n");
                }
                List<string> hints = gws.Count == 0 ? Discovery.AdapterHints(L.English) : new List<string>();
                BeginInvoke(new Action(() =>
                {
                    if (gws.Count > 0)
                    {
                        GatewayInfo g = gws[0];
                        if (g.Vin.Length > 0)
                        {
                            _tbVin.Text = g.Vin;
                        }
                        _tbGateway.Text = g.Ip;
                        Append("Found gateway " + g.Ip + " | VIN: " + (g.Vin.Length > 0 ? g.Vin : "not reported") + "\n");
                        if (gws.Count > 1)
                        {
                            Append("(" + gws.Count + " gateways responded; using the first)\n");
                        }
                    }
                    else
                    {
                        Append("No ENET gateway responded. Check the cable/adapter and that the car is awake.\n");
                        foreach (string h in hints)
                        {
                            Append(h + "\n");
                        }
                    }
                    Busy(false);
                }));
            });
        }

        /// <summary>Reads EVERYTHING from the car, read only (variant, software, CAFD, serial, part numbers, errors), and saves a report.</summary>
        private void DoDiagnose()
        {
            if (_busy)
            {
                return;
            }
            Busy(true, L.T("Diagnostica completa in corso (sola lettura)…", "Full diagnostics running (read only)…"));
            string gw = _gateway.Trim().Length > 0 ? _gateway.Trim() : "auto";
            Append("\n$ diagnostica (sola lettura)\n");
            Task.Run(() =>
            {
                Diagnose.Outcome? outcome = null;
                string? error = null;
                try
                {
                    outcome = Diagnose.Run(gw);
                }
                catch (Exception e)
                {
                    error = e.Message;
                }
                BeginInvoke(new Action(() => DiagnoseDone(outcome, error)));
            });
        }

        private void DiagnoseDone(Diagnose.Outcome? outcome, string? error)
        {
            Busy(false);
            if (error != null || outcome == null)
            {
                Append("ERRORE: " + error + "\n");
                ErrorBox(L.T("Diagnostica", "Diagnostics"), L.T("Non riuscita:\n", "Failed:\n") + error);
                return;
            }
            Append(L.T("Report salvato: ", "Report saved: ") + outcome.Path + "\n");
            OpenFolder(Path.GetDirectoryName(outcome.Path) ?? AppPaths.Diagnostics);
            if (outcome.Code == 0)
            {
                Info(L.T("Diagnostica completa", "Full diagnostics"),
                    L.T("Letto tutto dalla vettura. Il report è in data\\diagnostica\\.\n\nPuoi inviarmelo: è solo lettura, nessuna modifica all'auto.",
                        "Everything read from the car. The report is in data\\diagnostica\\.\n\nYou can send it to me: read-only, no change to the car."));
            }
            else
            {
                WarnBox(L.T("Diagnostica", "Diagnostics"), L.T("Collegamento non riuscito: vedi il report in data\\diagnostica\\.",
                    "Connection failed: see the report in data\\diagnostica\\."));
            }
        }

        /// <summary>
        /// Reads from GitHub the newest published mgu-store versions (release "catalog") and compares them with the
        /// ones read from the MGU at the last connection. Does not touch the car. quiet (at start): table and log only.
        /// </summary>
        private void DoStoreLatest(bool quiet)
        {
            if (_busy)
            {
                return;
            }
            _storeLoading = true;
            _storeError = null;
            Busy(true, L.T("Lettura delle ultime versioni di mgu-store da GitHub…", "Reading the latest mgu-store versions from GitHub…"));
            RefreshState();
            Append("\n$ GitHub " + StoreRepo + ": catalog\n");
            Task.Run(() =>
            {
                List<StoreRow>? rows = null;
                bool online = false;
                string? commit = null;
                string? error = null;
                try
                {
                    (System.Text.Json.Nodes.JsonObject catalog, bool on) = Store.FetchCatalog(Log.Write);
                    rows = Store.CatalogRows(catalog);
                    online = on;
                    commit = catalog["commit"]?.ToString();
                }
                catch (StoreError e)
                {
                    Log.Write("Could not read the latest Store versions: " + e.Message);
                    error = e.Message;
                }
                catch (Exception e)
                {
                    Log.Write("Could not read the latest Store versions: " + e.Message);
                    error = e.Message;
                }
                try
                {
                    BeginInvoke(new Action(() => StoreLatestDone(rows, online, commit, error, quiet)));
                }
                catch (InvalidOperationException)
                {
                    // window closed
                }
            });
        }

        private void StoreLatestDone(List<StoreRow>? rows, bool online, string? commit, string? error, bool quiet)
        {
            _storeLoading = false;
            _storeError = rows == null ? error : null;
            Busy(false);
            string title = L.T("Aggiornamenti mgu-store", "mgu-store updates");
            if (rows == null)
            {
                if (!quiet)
                {
                    WarnBox(title, L.T("Impossibile leggere le versioni da GitHub:\n", "Cannot read the versions from GitHub:\n") + error);
                }
                return;
            }
            CheckResult state = _state ?? new CheckResult();
            state.Catalog = new CheckResult.CatalogInfo { Online = online, Commit = commit, Rows = rows };
            if (state.Store != null && state.Store.Rows != null)
            {
                StoreInstalled? installed = state.Store.Installed;
                List<StoreRow> compared = Store.Compare(rows, installed);
                state.Store = new CheckResult.StoreInfo { Installed = installed, Rows = compared, Summary = Store.Summarize(compared, installed) };
            }
            _state = state;
            RefreshState();
            string latest = rows.FirstOrDefault(r => r.Id == "robertn_store")?.Latest ?? "?";
            Append("[" + DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + "] Latest Store version: " + latest + "\n");
            if (quiet)
            {
                return;
            }
            string offline = online ? "" : L.T("\n\n(Senza internet: sono le versioni dell'ultimo controllo.)", "\n\n(No internet: these are the versions of the last check.)");
            StoreSummary? summary = state.Store?.Summary;
            if (summary != null && summary.Installed)
            {
                int pending = summary.Updates + summary.Missing;
                if (pending > 0)
                {
                    Info(title, L.T("Ultima versione dello Store: " + latest + " (sulla MGU: " + (summary.Store ?? "?") + ").\n\nComponenti da aggiornare o installare: " + pending + ".\n"
                        + "Collega la vettura e premi “Installa / Aggiorna”." + offline,
                        "Latest Store version: " + latest + " (on the MGU: " + (summary.Store ?? "?") + ").\n\nComponents to update or install: " + pending + ".\n"
                        + "Connect the car and press “Install / Update”." + offline));
                }
                else
                {
                    Info(title, L.T("La MGU ha già l'ultima versione dello Store (" + latest + ")." + offline,
                        "The MGU already has the latest Store version (" + latest + ")." + offline));
                }
            }
            else
            {
                Info(title, L.T("Ultima versione pubblicata dello Store: " + latest + ".\n\nPremi “Connetti vettura” per confrontarla con quella sulla MGU." + offline,
                    "Latest published Store version: " + latest + ".\n\nPress “Connect car” to compare it with the one on the MGU." + offline));
            }
        }

        /// <summary>Compares this version of MGU Plus with the newest one published on GitHub, pre-releases (beta) included.</summary>
        private void DoProgramUpdate()
        {
            if (_busy)
            {
                return;
            }
            Busy(true, L.T("Controllo degli aggiornamenti di MGU Plus…", "Checking for MGU Plus updates…"));
            Task.Run(() =>
            {
                SelfUpdate.Available? up = null;
                string? error = null;
                try
                {
                    up = SelfUpdate.Check();
                }
                catch (Exception e)
                {
                    error = e.Message;
                }
                BeginInvoke(new Action(() => ProgramUpdateDone(up, error)));
            });
        }

        private void ProgramUpdateDone(SelfUpdate.Available? up, string? error)
        {
            Busy(false);
            if (error != null)
            {
                WarnBox(L.T("Controllo non riuscito", "Check failed"), L.T("Impossibile controllare gli aggiornamenti:\n", "Cannot check for updates:\n") + error);
                return;
            }
            if (up == null)
            {
                Info(L.T("Nessun aggiornamento", "No update"),
                    L.T("Hai già l'ultima versione di MGU Plus (", "You already have the latest version of MGU Plus (") + AppInfo.Version + (SelfUpdate.CurrentIsBeta ? ", beta" : "") + ").");
                return;
            }
            string label = up.Beta ? L.T(up.Version + " (beta da provare)", up.Version + " (beta to be tested)") : up.Version.ToString();
            Append("MGU Plus " + label + " is available (this is " + AppInfo.Version + ").\n");
            string text = L.T("È disponibile MGU Plus " + label + " (questa è la " + AppInfo.Version + ").", "MGU Plus " + label + " is available (this is " + AppInfo.Version + ").");
            if (up.Beta)
            {
                text += L.T("\n\nATTENZIONE: è una versione BETA, non ancora provata in auto. Usala solo se puoi "
                    + "rimediare da solo (E-Sys) se qualcosa va storto.",
                    "\n\nWARNING: this is a BETA version, not yet tested in a car. Use it only if you can "
                    + "fix things yourself (E-Sys) if something goes wrong.");
            }
            if (!Ask(L.T("Aggiornamento disponibile", "Update available"),
                text + L.T("\n\nScarico, controllo lo SHA-256 e riavvio il programma aggiornato?", "\n\nDownload, check the SHA-256 and restart the updated program?"), up.Beta))
            {
                return;
            }
            Busy(true, L.T("Aggiornamento di MGU Plus in corso…", "Updating MGU Plus…"));
            Task.Run(() =>
            {
                string? failed = null;
                try
                {
                    SelfUpdate.Apply(up);
                }
                catch (Exception e)
                {
                    failed = e.Message;
                }
                BeginInvoke(new Action(() =>
                {
                    Busy(false);
                    if (failed != null)
                    {
                        ErrorBox(L.T("Aggiornamento non riuscito", "Update failed"), failed);
                        return;
                    }
                    Close();
                }));
            });
        }
    }
}
