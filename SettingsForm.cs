using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace POS_launcher;

public class SettingsForm : Form
{
    private readonly LauncherConfig _config;
    private readonly Action? _onSettingsSaved;
    private readonly ServerManager? _serverManager;
    private readonly OfflineStore? _offlineStore;
    private readonly OfflineSyncEngine? _syncEngine;

    // Mode controls
    private RadioButton _rbOffline;
    private RadioButton _rbOnline;
    private Label _lblModeHint;

    // URL controls
    private TextBox _txtOfflineUrl;
    private TextBox _txtOnlineUrl;

    // Server controls
    private GroupBox _grpServer;
    private TextBox _txtServerExe;
    private Button _btnBrowseExe;
    private TextBox _txtServerArgs;
    private NumericUpDown _numTimeout;
    private CheckBox _chkShowConsole;

    // Appearance controls
    private TextBox _txtAppTitle;
    private NumericUpDown _numZoom;
    private ComboBox _cmbPosition;
    private ComboBox _cmbIcon;
    private Button _btnBrowseIcon;
    private PictureBox _picIconPreview;
    private CheckBox _chkKiosk;
    private CheckBox _chkMaximized;

    // Printer routing controls
    private RadioButton _rbSinglePrinter;
    private RadioButton _rbMultiplePrinter;
    private ComboBox _cmbDefaultPrinter;
    private Label _lblPrinterHint;

    // Offline Sync controls (Online Mode)
    private GroupBox _grpOfflineSync;
    private CheckBox _chkEnableOfflineSync;
    private ComboBox _cmbPathDetectionMode;
    private NumericUpDown _numProxyPort;
    private NumericUpDown _numUpstreamTimeout;
    private TextBox _txtQueuePaths;
    private TextBox _txtIgnorePollPaths;
    private CheckBox _chkCacheCdn;
    private CheckBox _chkAutoPrintOffline;

    public SettingsForm(
        LauncherConfig config,
        Action? onSettingsSaved,
        ServerManager? serverManager = null,
        OfflineStore? offlineStore = null,
        OfflineSyncEngine? syncEngine = null)
    {
        _config = config;
        _onSettingsSaved = onSettingsSaved;
        _serverManager = serverManager;
        _offlineStore = offlineStore;
        _syncEngine = syncEngine;

        Text = "Launcher Settings (Offline & Online)";
        Width = 575;
        Height = 760;
        AutoScroll = true;
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        BackColor = Color.FromArgb(248, 249, 250);
        Font = new Font("Segoe UI", 9.25f, FontStyle.Regular);
        TopMost = true;

        int currentY = 15;
        const int leftLabel = 15;
        const int leftInput = 145;
        const int inputWidth = 360;

        // ════════════════════════════════════════════════════════════════════
        // 1. LAUNCHER MODE
        // ════════════════════════════════════════════════════════════════════
        var grpMode = new GroupBox
        {
            Text = "Launcher Mode",
            Left = 15,
            Top = currentY,
            Width = 515,
            Height = 85,
            Font = new Font("Segoe UI", 9.25f, FontStyle.Bold)
        };

        bool isCurrentlyOffline = _config.IsOffline;

        _rbOffline = new RadioButton
        {
            Text = "Offline Mode (Local PHP Desktop Server)",
            Left = 20,
            Top = 24,
            Width = 270,
            Checked = isCurrentlyOffline,
            Font = new Font("Segoe UI", 9.25f, FontStyle.Regular),
            Cursor = Cursors.Hand
        };

        _rbOnline = new RadioButton
        {
            Text = "Online Mode (Remote Web URL)",
            Left = 300,
            Top = 24,
            Width = 200,
            Checked = !isCurrentlyOffline,
            Font = new Font("Segoe UI", 9.25f, FontStyle.Regular),
            Cursor = Cursors.Hand
        };

        _lblModeHint = new Label
        {
            Left = 20,
            Top = 54,
            Width = 480,
            ForeColor = Color.FromArgb(100, 100, 100),
            Font = new Font("Segoe UI", 8.5f, FontStyle.Italic)
        };

        grpMode.Controls.Add(_rbOffline);
        grpMode.Controls.Add(_rbOnline);
        grpMode.Controls.Add(_lblModeHint);
        Controls.Add(grpMode);

        currentY += grpMode.Height + 10;

        // ════════════════════════════════════════════════════════════════════
        // 2. TARGET URLS
        // ════════════════════════════════════════════════════════════════════
        var grpUrls = new GroupBox
        {
            Text = "Target URLs",
            Left = 15,
            Top = currentY,
            Width = 515,
            Height = 95,
            Font = new Font("Segoe UI", 9.25f, FontStyle.Bold)
        };

        var lblOfflineUrl = new Label
        {
            Text = "Offline URL:",
            Left = leftLabel,
            Top = 25,
            Width = 120,
            Font = new Font("Segoe UI", 9.25f, FontStyle.Regular)
        };
        _txtOfflineUrl = new TextBox
        {
            Left = leftInput,
            Top = 22,
            Width = inputWidth,
            Text = !string.IsNullOrWhiteSpace(_config.OfflineUrl)
                ? _config.OfflineUrl
                : (!string.IsNullOrWhiteSpace(_config.StartUrl) && _config.StartUrl.Contains("127.0.0.1") ? _config.StartUrl : "http://127.0.0.1:8080/"),
            Font = new Font("Segoe UI", 9.25f, FontStyle.Regular)
        };

        var lblOnlineUrl = new Label
        {
            Text = "Online URL:",
            Left = leftLabel,
            Top = 58,
            Width = 120,
            Font = new Font("Segoe UI", 9.25f, FontStyle.Regular)
        };
        _txtOnlineUrl = new TextBox
        {
            Left = leftInput,
            Top = 55,
            Width = inputWidth,
            Text = !string.IsNullOrWhiteSpace(_config.OnlineUrl)
                ? _config.OnlineUrl
                : (!string.IsNullOrWhiteSpace(_config.StartUrl) && !_config.StartUrl.Contains("127.0.0.1") ? _config.StartUrl : "https://bonds.encodeunlimited.com/"),
            Font = new Font("Segoe UI", 9.25f, FontStyle.Regular)
        };

        grpUrls.Controls.Add(lblOfflineUrl);
        grpUrls.Controls.Add(_txtOfflineUrl);
        grpUrls.Controls.Add(lblOnlineUrl);
        grpUrls.Controls.Add(_txtOnlineUrl);
        Controls.Add(grpUrls);

        currentY += grpUrls.Height + 10;

        // ════════════════════════════════════════════════════════════════════
        // 3. OFFLINE PHP SERVER SETTINGS
        // ════════════════════════════════════════════════════════════════════
        _grpServer = new GroupBox
        {
            Text = "Offline Server Configuration (PHP Desktop)",
            Left = 15,
            Top = currentY,
            Width = 515,
            Height = 135,
            Font = new Font("Segoe UI", 9.25f, FontStyle.Bold)
        };

        var lblServerExe = new Label
        {
            Text = "Server Executable:",
            Left = leftLabel,
            Top = 26,
            Width = 125,
            Font = new Font("Segoe UI", 9.25f, FontStyle.Regular)
        };
        _txtServerExe = new TextBox
        {
            Left = leftInput,
            Top = 23,
            Width = inputWidth - 85,
            Text = _config.ServerExe ?? "php/php.exe",
            Font = new Font("Segoe UI", 9.25f, FontStyle.Regular)
        };
        _btnBrowseExe = new Button
        {
            Text = "Browse...",
            Left = leftInput + inputWidth - 80,
            Top = 22,
            Width = 80,
            Height = 26,
            Font = new Font("Segoe UI", 9f, FontStyle.Regular),
            Cursor = Cursors.Hand
        };

        var lblServerArgs = new Label
        {
            Text = "Server Arguments:",
            Left = leftLabel,
            Top = 60,
            Width = 125,
            Font = new Font("Segoe UI", 9.25f, FontStyle.Regular)
        };
        _txtServerArgs = new TextBox
        {
            Left = leftInput,
            Top = 57,
            Width = inputWidth,
            Text = _config.ServerArgs ?? "-S 127.0.0.1:8080 -t www www/index.php",
            Font = new Font("Segoe UI", 9.25f, FontStyle.Regular)
        };

        var lblTimeout = new Label
        {
            Text = "Timeout (seconds):",
            Left = leftLabel,
            Top = 95,
            Width = 125,
            Font = new Font("Segoe UI", 9.25f, FontStyle.Regular)
        };
        _numTimeout = new NumericUpDown
        {
            Left = leftInput,
            Top = 93,
            Width = 80,
            Minimum = 5,
            Maximum = 120,
            Value = Math.Clamp(_config.WaitTimeoutSeconds, 5, 120),
            Font = new Font("Segoe UI", 9.25f, FontStyle.Regular)
        };

        _chkShowConsole = new CheckBox
        {
            Text = "Show server console window (Debug)",
            Left = leftInput + 95,
            Top = 93,
            Width = 260,
            Checked = _config.ShowConsole,
            Font = new Font("Segoe UI", 9f, FontStyle.Regular)
        };

        _btnBrowseExe.Click += (s, e) =>
        {
            using var ofd = new OpenFileDialog
            {
                Title = "Select Server Executable (e.g. php.exe)",
                Filter = "Executables (*.exe)|*.exe|All Files (*.*)|*.*",
                InitialDirectory = AppContext.BaseDirectory
            };
            if (ofd.ShowDialog(this) == DialogResult.OK)
            {
                string rel = Path.GetRelativePath(AppContext.BaseDirectory, ofd.FileName);
                _txtServerExe.Text = rel.StartsWith("..") ? ofd.FileName : rel.Replace('\\', '/');
            }
        };

        _grpServer.Controls.Add(lblServerExe);
        _grpServer.Controls.Add(_txtServerExe);
        _grpServer.Controls.Add(_btnBrowseExe);
        _grpServer.Controls.Add(lblServerArgs);
        _grpServer.Controls.Add(_txtServerArgs);
        _grpServer.Controls.Add(lblTimeout);
        _grpServer.Controls.Add(_numTimeout);
        _grpServer.Controls.Add(_chkShowConsole);
        Controls.Add(_grpServer);

        currentY += _grpServer.Height + 10;

        // ════════════════════════════════════════════════════════════════════
        // 4. APPEARANCE & DISPLAY SETTINGS
        // ════════════════════════════════════════════════════════════════════
        var grpApp = new GroupBox
        {
            Text = "Window & Appearance",
            Left = 15,
            Top = currentY,
            Width = 515,
            Height = 160,
            Font = new Font("Segoe UI", 9.25f, FontStyle.Bold)
        };

        var lblAppTitle = new Label
        {
            Text = "Application Title:",
            Left = leftLabel,
            Top = 26,
            Width = 125,
            Font = new Font("Segoe UI", 9.25f, FontStyle.Regular)
        };
        _txtAppTitle = new TextBox
        {
            Left = leftInput,
            Top = 23,
            Width = inputWidth,
            Text = _config.AppTitle,
            Font = new Font("Segoe UI", 9.25f, FontStyle.Regular)
        };

        var lblPosition = new Label
        {
            Text = "Panel Position:",
            Left = leftLabel,
            Top = 58,
            Width = 125,
            Font = new Font("Segoe UI", 9.25f, FontStyle.Regular)
        };
        _cmbPosition = new ComboBox
        {
            Left = leftInput,
            Top = 55,
            Width = 110,
            DropDownStyle = ComboBoxStyle.DropDownList,
            Font = new Font("Segoe UI", 9.25f, FontStyle.Regular)
        };
        _cmbPosition.Items.AddRange(new object[] { "Top", "Bottom", "Left", "Right" });
        int selPosIdx = _cmbPosition.FindStringExact(_config.ControlPanelPosition);
        _cmbPosition.SelectedIndex = selPosIdx >= 0 ? selPosIdx : 3;

        var lblZoom = new Label
        {
            Text = "Default Zoom:",
            Left = 280,
            Top = 58,
            Width = 95,
            Font = new Font("Segoe UI", 9.25f, FontStyle.Regular)
        };
        _numZoom = new NumericUpDown
        {
            Left = 380,
            Top = 55,
            Width = 70,
            Minimum = 0.3m,
            Maximum = 3.0m,
            DecimalPlaces = 1,
            Increment = 0.1m,
            Value = Math.Clamp((decimal)_config.DefaultZoomLevel, 0.3m, 3.0m),
            Font = new Font("Segoe UI", 9.25f, FontStyle.Regular)
        };

        var lblIcon = new Label
        {
            Text = "Launcher Icon:",
            Left = leftLabel,
            Top = 92,
            Width = 125,
            Font = new Font("Segoe UI", 9.25f, FontStyle.Regular)
        };
        _cmbIcon = new ComboBox
        {
            Left = leftInput,
            Top = 89,
            Width = 190,
            DropDownStyle = ComboBoxStyle.DropDownList,
            Font = new Font("Segoe UI", 9.25f, FontStyle.Regular)
        };

        _btnBrowseIcon = new Button
        {
            Text = "Browse...",
            Left = leftInput + 200,
            Top = 88,
            Width = 75,
            Height = 26,
            Font = new Font("Segoe UI", 9f, FontStyle.Regular),
            Cursor = Cursors.Hand
        };

        _picIconPreview = new PictureBox
        {
            Left = leftInput + 285,
            Top = 87,
            Width = 28,
            Height = 28,
            SizeMode = PictureBoxSizeMode.Zoom
        };

        _chkKiosk = new CheckBox
        {
            Text = "Enable Kiosk Mode on Startup",
            Left = leftInput,
            Top = 124,
            Width = 200,
            Checked = _config.EnableKioskMode,
            Font = new Font("Segoe UI", 9f, FontStyle.Regular)
        };

        _chkMaximized = new CheckBox
        {
            Text = "Start Maximized",
            Left = leftInput + 210,
            Top = 124,
            Width = 150,
            Checked = _config.StartMaximized,
            Font = new Font("Segoe UI", 9f, FontStyle.Regular)
        };

        grpApp.Controls.Add(lblAppTitle);
        grpApp.Controls.Add(_txtAppTitle);
        grpApp.Controls.Add(lblPosition);
        grpApp.Controls.Add(_cmbPosition);
        grpApp.Controls.Add(lblZoom);
        grpApp.Controls.Add(_numZoom);
        grpApp.Controls.Add(lblIcon);
        grpApp.Controls.Add(_cmbIcon);
        grpApp.Controls.Add(_btnBrowseIcon);
        grpApp.Controls.Add(_picIconPreview);
        grpApp.Controls.Add(_chkKiosk);
        grpApp.Controls.Add(_chkMaximized);
        Controls.Add(grpApp);

        currentY += grpApp.Height + 10;

        // ════════════════════════════════════════════════════════════════════
        // 5. PRINTER ROUTING CONFIGURATION
        // ════════════════════════════════════════════════════════════════════
        var grpPrinter = new GroupBox
        {
            Text = "Printer Routing Configuration",
            Left = 15,
            Top = currentY,
            Width = 515,
            Height = 125,
            Font = new Font("Segoe UI", 9.25f, FontStyle.Bold)
        };

        bool isMultiplePrinter = _config.IsMultiplePrinterRoute;

        _rbSinglePrinter = new RadioButton
        {
            Text = "Default Single Printer",
            Left = 20,
            Top = 24,
            Width = 190,
            Checked = !isMultiplePrinter,
            Font = new Font("Segoe UI", 9.25f, FontStyle.Regular),
            Cursor = Cursors.Hand
        };

        _rbMultiplePrinter = new RadioButton
        {
            Text = "Multiple Printer Route (System Config)",
            Left = 220,
            Top = 24,
            Width = 280,
            Checked = isMultiplePrinter,
            Font = new Font("Segoe UI", 9.25f, FontStyle.Regular),
            Cursor = Cursors.Hand
        };

        var lblDefaultPrinter = new Label
        {
            Text = "Default Printer:",
            Left = leftLabel,
            Top = 58,
            Width = 120,
            Font = new Font("Segoe UI", 9.25f, FontStyle.Regular)
        };

        _cmbDefaultPrinter = new ComboBox
        {
            Left = leftInput,
            Top = 55,
            Width = inputWidth,
            DropDownStyle = ComboBoxStyle.DropDownList,
            Font = new Font("Segoe UI", 9.25f, FontStyle.Regular)
        };
        _cmbDefaultPrinter.Items.Add("(Windows Default Printer)");
        try
        {
            foreach (string p in System.Drawing.Printing.PrinterSettings.InstalledPrinters)
            {
                if (!string.IsNullOrWhiteSpace(p))
                    _cmbDefaultPrinter.Items.Add(p.Trim());
            }
        }
        catch { }

        if (!string.IsNullOrWhiteSpace(_config.DefaultPrinter))
        {
            int pIdx = _cmbDefaultPrinter.FindStringExact(_config.DefaultPrinter);
            if (pIdx < 0)
            {
                _cmbDefaultPrinter.Items.Add(_config.DefaultPrinter);
                pIdx = _cmbDefaultPrinter.Items.Count - 1;
            }
            _cmbDefaultPrinter.SelectedIndex = pIdx;
        }
        else
        {
            _cmbDefaultPrinter.SelectedIndex = 0;
        }

        _lblPrinterHint = new Label
        {
            Left = 20,
            Top = 90,
            Width = 480,
            Height = 28,
            ForeColor = Color.FromArgb(100, 100, 100),
            Font = new Font("Segoe UI", 8.25f, FontStyle.Italic)
        };

        grpPrinter.Controls.Add(_rbSinglePrinter);
        grpPrinter.Controls.Add(_rbMultiplePrinter);
        grpPrinter.Controls.Add(lblDefaultPrinter);
        grpPrinter.Controls.Add(_cmbDefaultPrinter);
        grpPrinter.Controls.Add(_lblPrinterHint);
        Controls.Add(grpPrinter);

        currentY += grpPrinter.Height + 10;

        // ════════════════════════════════════════════════════════════════════
        // 5b. OFFLINE SYNC & LOCAL CACHE (ONLINE MODE)
        // ════════════════════════════════════════════════════════════════════
        _grpOfflineSync = new GroupBox
        {
            Text = "Offline Sync & Local Cache (Online Mode)",
            Left = 15,
            Top = currentY,
            Width = 515,
            Height = 232,
            Font = new Font("Segoe UI", 9.25f, FontStyle.Bold)
        };

        _chkEnableOfflineSync = new CheckBox
        {
            Text = "Enable Offline Sync Proxy, Page Cache & Auto-Sync Queue",
            Left = leftLabel,
            Top = 24,
            Width = 480,
            Checked = _config.EnableOfflineSync,
            Font = new Font("Segoe UI", 9.25f, FontStyle.Regular)
        };

        var lblDetectionMode = new Label
        {
            Text = "Path Detection:",
            Left = leftLabel,
            Top = 55,
            Width = 120,
            Font = new Font("Segoe UI", 9.25f, FontStyle.Regular)
        };
        _cmbPathDetectionMode = new ComboBox
        {
            Left = leftInput,
            Top = 52,
            Width = inputWidth,
            DropDownStyle = ComboBoxStyle.DropDownList,
            Font = new Font("Segoe UI", 9.25f, FontStyle.Regular)
        };
        _cmbPathDetectionMode.Items.Add("Auto (Self-Learning + Heuristics)");
        _cmbPathDetectionMode.Items.Add("Manual (Listed Paths Only)");
        _cmbPathDetectionMode.SelectedIndex = _config.IsAutoPathDetection ? 0 : 1;

        var lblProxyPort = new Label
        {
            Text = "Proxy Port:",
            Left = leftLabel,
            Top = 86,
            Width = 120,
            Font = new Font("Segoe UI", 9.25f, FontStyle.Regular)
        };
        _numProxyPort = new NumericUpDown
        {
            Left = leftInput,
            Top = 83,
            Width = 90,
            Minimum = 1024,
            Maximum = 65535,
            Value = Math.Clamp(_config.OfflineProxyPort, 1024, 65535),
            Font = new Font("Segoe UI", 9.25f, FontStyle.Regular)
        };

        var lblUpTimeout = new Label
        {
            Text = "Upstream Timeout (s):",
            Left = 255,
            Top = 86,
            Width = 140,
            Font = new Font("Segoe UI", 9.25f, FontStyle.Regular)
        };
        _numUpstreamTimeout = new NumericUpDown
        {
            Left = 400,
            Top = 83,
            Width = 70,
            Minimum = 2,
            Maximum = 30,
            Value = Math.Clamp(_config.UpstreamTimeoutSeconds, 2, 30),
            Font = new Font("Segoe UI", 9.25f, FontStyle.Regular)
        };

        var lblQueuePaths = new Label
        {
            Text = "Queue POST Paths:",
            Left = leftLabel,
            Top = 117,
            Width = 125,
            Font = new Font("Segoe UI", 9.25f, FontStyle.Regular)
        };
        _txtQueuePaths = new TextBox
        {
            Left = leftInput,
            Top = 114,
            Width = inputWidth,
            Text = string.Join(", ", _config.OfflineQueuePaths ?? new List<string>()),
            Font = new Font("Segoe UI", 9f, FontStyle.Regular)
        };

        var lblIgnorePaths = new Label
        {
            Text = "Poll-Ignore Paths:",
            Left = leftLabel,
            Top = 146,
            Width = 125,
            Font = new Font("Segoe UI", 9.25f, FontStyle.Regular)
        };
        _txtIgnorePollPaths = new TextBox
        {
            Left = leftInput,
            Top = 143,
            Width = inputWidth,
            Text = string.Join(", ", _config.OfflineIgnorePollPaths ?? new List<string>()),
            Font = new Font("Segoe UI", 9f, FontStyle.Regular)
        };

        _chkCacheCdn = new CheckBox
        {
            Text = "Cache CDN Assets Locally",
            Left = leftInput,
            Top = 173,
            Width = 185,
            Checked = _config.OfflineCacheCdnAssets,
            Font = new Font("Segoe UI", 9f, FontStyle.Regular)
        };

        _chkAutoPrintOffline = new CheckBox
        {
            Text = "Auto-Print Offline Receipt",
            Left = leftInput + 190,
            Top = 173,
            Width = 185,
            Checked = _config.OfflineAutoPrintReceipt,
            Font = new Font("Segoe UI", 9f, FontStyle.Regular)
        };

        var btnViewQueue = new Button
        {
            Text = "View Offline Sync Queue...",
            Left = leftInput,
            Top = 198,
            Width = 200,
            Height = 26,
            BackColor = Color.FromArgb(241, 245, 249),
            ForeColor = Color.FromArgb(15, 23, 42),
            FlatStyle = FlatStyle.Flat,
            Font = new Font("Segoe UI", 8.75f, FontStyle.Bold),
            Cursor = Cursors.Hand
        };
        btnViewQueue.Click += (s, e) =>
        {
            if (_offlineStore != null)
            {
                using var qForm = new OfflineQueueForm(_offlineStore, _syncEngine);
                if (Icon != null) qForm.Icon = Icon;
                qForm.ShowDialog(this);
            }
            else
            {
                using var tempStore = new OfflineStore();
                using var qForm = new OfflineQueueForm(tempStore, null);
                if (Icon != null) qForm.Icon = Icon;
                qForm.ShowDialog(this);
            }
        };

        _grpOfflineSync.Controls.Add(_chkEnableOfflineSync);
        _grpOfflineSync.Controls.Add(lblDetectionMode);
        _grpOfflineSync.Controls.Add(_cmbPathDetectionMode);
        _grpOfflineSync.Controls.Add(lblProxyPort);
        _grpOfflineSync.Controls.Add(_numProxyPort);
        _grpOfflineSync.Controls.Add(lblUpTimeout);
        _grpOfflineSync.Controls.Add(_numUpstreamTimeout);
        _grpOfflineSync.Controls.Add(lblQueuePaths);
        _grpOfflineSync.Controls.Add(_txtQueuePaths);
        _grpOfflineSync.Controls.Add(lblIgnorePaths);
        _grpOfflineSync.Controls.Add(_txtIgnorePollPaths);
        _grpOfflineSync.Controls.Add(_chkCacheCdn);
        _grpOfflineSync.Controls.Add(_chkAutoPrintOffline);
        _grpOfflineSync.Controls.Add(btnViewQueue);
        Controls.Add(_grpOfflineSync);

        currentY += _grpOfflineSync.Height + 15;

        // ════════════════════════════════════════════════════════════════════
        // 6. ACTION BUTTONS
        // ════════════════════════════════════════════════════════════════════
        var btnSave = new Button
        {
            Text = "Save Settings",
            Left = 280,
            Top = currentY,
            Width = 120,
            Height = 34,
            BackColor = Color.FromArgb(0, 122, 204),
            ForeColor = Color.White,
            FlatStyle = FlatStyle.Flat,
            Font = new Font("Segoe UI", 9.5f, FontStyle.Bold),
            Cursor = Cursors.Hand
        };
        btnSave.FlatAppearance.BorderSize = 0;
        btnSave.Click += (s, e) => SaveSettings();

        var btnCancel = new Button
        {
            Text = "Cancel",
            Left = 410,
            Top = currentY,
            Width = 120,
            Height = 34,
            BackColor = Color.FromArgb(220, 220, 220),
            ForeColor = Color.FromArgb(30, 30, 30),
            FlatStyle = FlatStyle.Flat,
            Font = new Font("Segoe UI", 9.5f, FontStyle.Regular),
            Cursor = Cursors.Hand
        };
        btnCancel.FlatAppearance.BorderSize = 0;
        btnCancel.Click += (s, e) => Close();

        Controls.Add(btnSave);
        Controls.Add(btnCancel);

        // Populate available icons
        PopulateIcons();

        // Mode switch event handler
        void UpdateModeUI()
        {
            if (_rbOffline.Checked)
            {
                _lblModeHint.Text = "Offline Mode: Starts the local PHP server and loads the local offline URL.";
                _grpServer.Enabled = true;
                _grpOfflineSync.Enabled = false;
                _txtOfflineUrl.BackColor = Color.White;
                _txtOnlineUrl.BackColor = Color.FromArgb(245, 245, 245);
            }
            else
            {
                _lblModeHint.Text = "Online Mode: Navigates directly to the online web URL without starting local PHP.";
                _grpServer.Enabled = false;
                _grpOfflineSync.Enabled = true;
                _txtOnlineUrl.BackColor = Color.White;
                _txtOfflineUrl.BackColor = Color.FromArgb(245, 245, 245);
            }
        }

        _rbOffline.CheckedChanged += (s, e) => UpdateModeUI();
        _rbOnline.CheckedChanged += (s, e) => UpdateModeUI();
        UpdateModeUI();

        void UpdatePrinterUI()
        {
            if (_rbMultiplePrinter.Checked)
            {
                _cmbDefaultPrinter.Enabled = false;
                _lblPrinterHint.Text = "Multiple Route: Bypasses default printer and routes each slip directly to the POS system's configured printer.";
            }
            else
            {
                _cmbDefaultPrinter.Enabled = true;
                _lblPrinterHint.Text = "Single Mode: Sends all print jobs to the selected Default Printer (or Windows default).";
            }
        }

        _rbSinglePrinter.CheckedChanged += (s, e) => UpdatePrinterUI();
        _rbMultiplePrinter.CheckedChanged += (s, e) => UpdatePrinterUI();
        UpdatePrinterUI();

        FormClosed += (s, e) => _picIconPreview.Image?.Dispose();
    }

    private void PopulateIcons()
    {
        var iconFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string exeDir = AppContext.BaseDirectory;
        if (Directory.Exists(exeDir))
        {
            foreach (var f in Directory.GetFiles(exeDir, "*.ico"))
                iconFiles.Add(Path.GetFileName(f));
        }

        string currentDir = Environment.CurrentDirectory;
        if (Directory.Exists(currentDir) && !currentDir.Equals(exeDir, StringComparison.OrdinalIgnoreCase))
        {
            foreach (var f in Directory.GetFiles(currentDir, "*.ico"))
                iconFiles.Add(Path.GetFileName(f));
        }

        if (!string.IsNullOrWhiteSpace(_config.IconPath))
        {
            iconFiles.Add(_config.IconPath);
        }

        foreach (var ico in iconFiles)
        {
            _cmbIcon.Items.Add(ico);
        }

        if (!string.IsNullOrWhiteSpace(_config.IconPath))
        {
            int idx = _cmbIcon.FindStringExact(_config.IconPath);
            if (idx >= 0)
                _cmbIcon.SelectedIndex = idx;
            else if (_cmbIcon.Items.Count > 0)
                _cmbIcon.SelectedIndex = 0;
        }
        else if (_cmbIcon.Items.Count > 0)
        {
            _cmbIcon.SelectedIndex = 0;
        }

        void UpdateIconPreview()
        {
            try
            {
                string? selected = _cmbIcon.SelectedItem?.ToString();
                if (!string.IsNullOrWhiteSpace(selected))
                {
                    string fullPath = Path.IsPathRooted(selected)
                        ? selected
                        : Path.Combine(AppContext.BaseDirectory, selected);

                    if (!File.Exists(fullPath) && File.Exists(Path.Combine(Environment.CurrentDirectory, selected)))
                    {
                        fullPath = Path.Combine(Environment.CurrentDirectory, selected);
                    }

                    if (File.Exists(fullPath))
                    {
                        using var ico = new Icon(fullPath, 32, 32);
                        _picIconPreview.Image?.Dispose();
                        _picIconPreview.Image = ico.ToBitmap();
                        return;
                    }
                }

                if (Icon.ExtractAssociatedIcon(Application.ExecutablePath) is Icon appIcon)
                {
                    _picIconPreview.Image?.Dispose();
                    _picIconPreview.Image = appIcon.ToBitmap();
                }
            }
            catch
            {
                _picIconPreview.Image?.Dispose();
                _picIconPreview.Image = null;
            }
        }

        _cmbIcon.SelectedIndexChanged += (s, e) => UpdateIconPreview();
        UpdateIconPreview();

        _btnBrowseIcon.Click += (s, e) =>
        {
            using var ofd = new OpenFileDialog
            {
                Title = "Select Application Icon",
                Filter = "Icon Files (*.ico)|*.ico|All Files (*.*)|*.*",
                InitialDirectory = AppContext.BaseDirectory
            };

            if (ofd.ShowDialog(this) == DialogResult.OK && File.Exists(ofd.FileName))
            {
                string selectedFile = ofd.FileName;
                string fileName = Path.GetFileName(selectedFile);
                string targetPath = Path.Combine(AppContext.BaseDirectory, fileName);

                try
                {
                    if (!selectedFile.Equals(targetPath, StringComparison.OrdinalIgnoreCase))
                    {
                        File.Copy(selectedFile, targetPath, overwrite: true);
                    }
                    if (!_cmbIcon.Items.Contains(fileName))
                    {
                        _cmbIcon.Items.Add(fileName);
                    }
                    _cmbIcon.SelectedItem = fileName;
                }
                catch
                {
                    if (!_cmbIcon.Items.Contains(selectedFile))
                    {
                        _cmbIcon.Items.Add(selectedFile);
                    }
                    _cmbIcon.SelectedItem = selectedFile;
                }
            }
        };
    }

    private void SaveSettings()
    {
        string oldMode = _config.IsOffline ? "Offline" : "Online";
        string oldServerExe = _config.ServerExe ?? "";
        string oldServerArgs = _config.ServerArgs ?? "";
        string oldUrl = _config.GetEffectiveStartUrl();
        bool oldShowConsole = _config.ShowConsole;
        bool oldEnableOfflineSync = _config.EnableOfflineSync;
        int oldProxyPort = _config.OfflineProxyPort;

        bool newIsOffline = _rbOffline.Checked;
        string newMode = newIsOffline ? "Offline" : "Online";
        string newOfflineUrl = _txtOfflineUrl.Text.Trim();
        string newOnlineUrl = _txtOnlineUrl.Text.Trim();
        string newServerExe = _txtServerExe.Text.Trim();
        string newServerArgs = _txtServerArgs.Text.Trim();
        bool newShowConsole = _chkShowConsole.Checked;

        _config.Mode = newMode;
        _config.OfflineUrl = newOfflineUrl;
        _config.OnlineUrl = newOnlineUrl;
        _config.StartUrl = newIsOffline ? newOfflineUrl : newOnlineUrl;
        _config.ServerExe = newServerExe;
        _config.ServerArgs = newServerArgs;
        _config.WaitTimeoutSeconds = (int)_numTimeout.Value;
        _config.ShowConsole = newShowConsole;

        _config.AppTitle = _txtAppTitle.Text.Trim();
        _config.DefaultZoomLevel = (double)_numZoom.Value;
        _config.ControlPanelPosition = _cmbPosition.SelectedItem?.ToString() ?? "Right";
        _config.IconPath = _cmbIcon.SelectedItem?.ToString();
        _config.EnableKioskMode = _chkKiosk.Checked;
        _config.StartMaximized = _chkMaximized.Checked;
        _config.PrinterRoutingMode = _rbMultiplePrinter.Checked ? "Multiple" : "Single";
        _config.DefaultPrinter = _cmbDefaultPrinter.SelectedIndex > 0
            ? (_cmbDefaultPrinter.SelectedItem?.ToString() ?? "")
            : "";

        _config.EnableOfflineSync = _chkEnableOfflineSync.Checked;
        _config.OfflinePathDetectionMode = _cmbPathDetectionMode.SelectedIndex == 1 ? "Manual" : "Auto";
        _config.OfflineProxyPort = (int)_numProxyPort.Value;
        _config.UpstreamTimeoutSeconds = (int)_numUpstreamTimeout.Value;
        _config.OfflineQueuePaths = ParseCsvPaths(_txtQueuePaths.Text);
        _config.OfflineIgnorePollPaths = ParseCsvPaths(_txtIgnorePollPaths.Text);
        _config.OfflineCacheCdnAssets = _chkCacheCdn.Checked;
        _config.OfflineAutoPrintReceipt = _chkAutoPrintOffline.Checked;

        try
        {
            _config.Save();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Failed to save settings: {ex.Message}", "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        string newUrl = _config.GetEffectiveStartUrl();
        bool modeChanged = !string.Equals(oldMode, newMode, StringComparison.OrdinalIgnoreCase);
        bool serverChanged = !string.Equals(oldServerExe, newServerExe, StringComparison.OrdinalIgnoreCase) ||
                             !string.Equals(oldServerArgs, newServerArgs, StringComparison.OrdinalIgnoreCase) ||
                             oldShowConsole != newShowConsole;
        bool urlChanged = !string.Equals(oldUrl, newUrl, StringComparison.OrdinalIgnoreCase);
        bool offlineSyncChanged = oldEnableOfflineSync != _config.EnableOfflineSync ||
                                  oldProxyPort != _config.OfflineProxyPort;

        if (modeChanged || serverChanged || urlChanged || offlineSyncChanged)
        {
            var res = MessageBox.Show(
                "Settings saved successfully!\n\nMode, Server, URL, or Offline Sync settings have changed. Would you like to restart the launcher now to apply these changes?",
                "Restart Required",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question);

            if (res == DialogResult.Yes)
            {
                try { _serverManager?.Kill(); } catch { }
                Program.RestartApplication();
                return;
            }
        }
        else
        {
            MessageBox.Show("Settings saved successfully.", "Success", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        _onSettingsSaved?.Invoke();
        Close();
    }

    private static List<string> ParseCsvPaths(string raw)
    {
        return raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                  .Where(s => !string.IsNullOrWhiteSpace(s))
                  .Select(s => s.StartsWith("/") ? s : "/" + s)
                  .Distinct(StringComparer.OrdinalIgnoreCase)
                  .ToList();
    }
}
