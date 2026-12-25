using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using System.Drawing.Printing;
using System.IO;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace POS_launcher;

/// <summary>
/// The main application window — a frameless, maximizable Windows Form
/// hosting a WebView2 control that shows the web app.
/// </summary>
public class MainWindow : Form
{
    private readonly WebView2 _webView;
    private readonly WebView2 _printWebView;
    private readonly LauncherConfig _config;
    private readonly ServerManager? _serverManager;
    private readonly OfflineProxyServer? _offlineProxy;
    private readonly ConnectivityMonitor? _connectivityMonitor;
    private readonly OfflineSyncEngine? _syncEngine;
    private readonly OfflineStore? _offlineStore;
    private readonly string _startUrl;
    private readonly FlowLayoutPanel _overlayPanel;
    private readonly SemaphoreSlim _printLock = new SemaphoreSlim(1, 1);
    private bool _isClosing;

    private static readonly HashSet<string> CdnCacheHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "cdn.tailwindcss.com",
        "unpkg.com",
        "cdn.jsdelivr.net",
        "cdnjs.cloudflare.com",
        "fonts.googleapis.com",
        "fonts.gstatic.com"
    };
    private static readonly HttpClient CdnHttpClient = new() { Timeout = TimeSpan.FromSeconds(4) };

    public MainWindow(
        LauncherConfig config,
        ServerManager? serverManager,
        string startUrl,
        OfflineProxyServer? offlineProxy = null,
        ConnectivityMonitor? connectivityMonitor = null,
        OfflineSyncEngine? syncEngine = null,
        OfflineStore? offlineStore = null)
    {
        _config = config;
        _serverManager = serverManager;
        _offlineProxy = offlineProxy;
        _connectivityMonitor = connectivityMonitor;
        _syncEngine = syncEngine;
        _offlineStore = offlineStore;
        _startUrl = startUrl;

        // ── Window properties ──────────────────────────────────────────────
        Text = config.AppTitle;
        Width = config.WindowWidth;
        Height = config.WindowHeight;
        MinimumSize = new Size(800, 600);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.FromArgb(18, 18, 18);   // Dark bg while loading

        // ── Kiosk Mode properties ──────────────────────────────────────────
        void ApplyKioskMode(bool kiosk)
        {
            if (kiosk)
            {
                FormBorderStyle = FormBorderStyle.None;
                WindowState = FormWindowState.Maximized;
                TopMost = true;
            }
            else
            {
                FormBorderStyle = FormBorderStyle.Sizable;
                WindowState = _config.StartMaximized ? FormWindowState.Maximized : FormWindowState.Normal;
                TopMost = false;
            }
        }

        ApplyKioskMode(_config.EnableKioskMode);

        // ── Application Icon ──────────────────────────────────────────────
        ApplyApplicationIcon();

        // ── WebView2 control ───────────────────────────────────────────────
        _webView = new WebView2
        {
            Dock = DockStyle.Fill,
            Visible = false   // Hidden until page loads (avoids white flash)
        };
        Controls.Add(_webView);

        // Dedicated off-screen WebView2 for crash-free thermal receipt rendering (72mm printable width at 96 DPI = 272px)
        _printWebView = new WebView2
        {
            Width = 272,
            Height = 1200,
            Location = new Point(-32000, -32000),
            TabStop = false,
            Visible = true
        };
        Controls.Add(_printWebView);

        // ── Sliding Toolbar Panel ──────────────────────────────────────────
        _overlayPanel = new FlowLayoutPanel
        {
            BackColor = Color.FromArgb(40, 40, 40),
            WrapContents = false
        };

        Button CreateToolBtn(string text, Color backColor, EventHandler onClick)
        {
            var btn = new Button
            {
                Text = text,
                Width = 40,
                Height = 40,
                BackColor = backColor,
                ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat,
                Margin = new Padding(0, 0, 0, 10),
                Cursor = Cursors.Hand,
                Font = new Font("Segoe UI", 12, FontStyle.Bold)
            };
            btn.FlatAppearance.BorderSize = 0;
            btn.Click += onClick;
            return btn;
        }

        bool isKioskActive = _config.EnableKioskMode;

        _overlayPanel.Controls.Add(CreateToolBtn("✕", Color.FromArgb(200, 50, 50), (s, e) => Close()));
        _overlayPanel.Controls.Add(CreateToolBtn("_", Color.FromArgb(80, 80, 80), (s, e) => WindowState = FormWindowState.Minimized));
        
        var kioskBtn = CreateToolBtn("⛶", Color.FromArgb(80, 80, 80), (s, e) => 
        {
            isKioskActive = !isKioskActive;
            ApplyKioskMode(isKioskActive);
        });
        _overlayPanel.Controls.Add(kioskBtn);

        _overlayPanel.Controls.Add(CreateToolBtn("↻", Color.FromArgb(80, 80, 80), (s, e) => _webView.Reload()));
        _overlayPanel.Controls.Add(CreateToolBtn("+", Color.FromArgb(80, 80, 80), (s, e) => { if (_webView.ZoomFactor < 3.0) _webView.ZoomFactor += 0.1; }));
        _overlayPanel.Controls.Add(CreateToolBtn("-", Color.FromArgb(80, 80, 80), (s, e) => { if (_webView.ZoomFactor > 0.3) _webView.ZoomFactor -= 0.1; }));
        _overlayPanel.Controls.Add(CreateToolBtn("⚙", Color.FromArgb(80, 80, 80), (s, e) => 
        {
            using var settingsForm = new SettingsForm(_config, () => {
                _webView.ZoomFactor = _config.DefaultZoomLevel;
                Text = _config.AppTitle;
                UpdateControlPanelLayout();
                ApplyApplicationIcon();
            }, _serverManager, _offlineStore, _syncEngine);
            if (Icon != null)
                settingsForm.Icon = Icon;
            settingsForm.ShowDialog(this);
        }));

        Controls.Add(_overlayPanel);
        UpdateControlPanelLayout();

        var slideTimer = new System.Windows.Forms.Timer { Interval = 20 };
        slideTimer.Tick += (s, e) =>
        {
            if (WindowState == FormWindowState.Minimized || ClientSize.Width <= 0 || ClientSize.Height <= 0)
                return;

            var cursorPos = PointToClient(Cursor.Position);
            bool isHovering = _overlayPanel.Bounds.Contains(cursorPos);
            string pos = (_config.ControlPanelPosition ?? "Right").Trim().ToLowerInvariant();
            const int step = 20;

            if (pos == "left")
            {
                _overlayPanel.Top = (ClientSize.Height - _overlayPanel.Height) / 2;
                int targetX = isHovering ? 0 : (10 - _overlayPanel.Width);
                if (_overlayPanel.Left < targetX)
                    _overlayPanel.Left = Math.Min(_overlayPanel.Left + step, targetX);
                else if (_overlayPanel.Left > targetX)
                    _overlayPanel.Left = Math.Max(_overlayPanel.Left - step, targetX);
            }
            else if (pos == "top")
            {
                _overlayPanel.Left = (ClientSize.Width - _overlayPanel.Width) / 2;
                int targetY = isHovering ? 0 : (10 - _overlayPanel.Height);
                if (_overlayPanel.Top < targetY)
                    _overlayPanel.Top = Math.Min(_overlayPanel.Top + step, targetY);
                else if (_overlayPanel.Top > targetY)
                    _overlayPanel.Top = Math.Max(_overlayPanel.Top - step, targetY);
            }
            else if (pos == "bottom")
            {
                _overlayPanel.Left = (ClientSize.Width - _overlayPanel.Width) / 2;
                int targetY = isHovering ? (ClientSize.Height - _overlayPanel.Height) : (ClientSize.Height - 10);
                if (_overlayPanel.Top < targetY)
                    _overlayPanel.Top = Math.Min(_overlayPanel.Top + step, targetY);
                else if (_overlayPanel.Top > targetY)
                    _overlayPanel.Top = Math.Max(_overlayPanel.Top - step, targetY);
            }
            else // "right"
            {
                _overlayPanel.Top = (ClientSize.Height - _overlayPanel.Height) / 2;
                int targetX = isHovering ? (ClientSize.Width - _overlayPanel.Width) : (ClientSize.Width - 10);
                if (_overlayPanel.Left < targetX)
                    _overlayPanel.Left = Math.Min(_overlayPanel.Left + step, targetX);
                else if (_overlayPanel.Left > targetX)
                    _overlayPanel.Left = Math.Max(_overlayPanel.Left - step, targetX);
            }
        };
        slideTimer.Start();

        // ── Loading overlay (spinner while WebView2 initialises) ───────────
        var splash = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = Color.FromArgb(18, 18, 18)
        };
        string modeText = _config.IsOffline ? "Offline Mode" : "Online Mode";
        var loadLabel = new Label
        {
            Text = $"Starting {_config.AppTitle} ({modeText})...",
            ForeColor = Color.White,
            Font = new Font("Segoe UI", 14, FontStyle.Regular),
            AutoSize = true
        };
        splash.Controls.Add(loadLabel);
        splash.Paint += (s, e) =>
        {
            loadLabel.Left = (splash.Width - loadLabel.Width) / 2;
            loadLabel.Top = (splash.Height - loadLabel.Height) / 2;
        };
        Controls.Add(splash);
        splash.BringToFront();

        // ── Wire up events ─────────────────────────────────────────────────
        FormClosing += async (s, e) =>
        {
            if (_isClosing) return;
            _isClosing = true;

            if (_webView.CoreWebView2 != null)
            {
                e.Cancel = true;
                Hide();

                try
                {
                    await _webView.CoreWebView2.Profile.ClearBrowsingDataAsync(CoreWebView2BrowsingDataKinds.AllProfile);
                }
                catch { }

                try { _printWebView.Dispose(); } catch { }
                try { _webView.Dispose(); } catch { }

                await Task.Run(() => DeleteWebViewDataFolder());
                Close();
                return;
            }

            DeleteWebViewDataFolder();
        };

        FormClosed += (s, e) => 
        {
            try { _syncEngine?.Dispose(); } catch { }
            try { _offlineProxy?.Dispose(); } catch { }
            try { _connectivityMonitor?.Dispose(); } catch { }
            try { _offlineStore?.Dispose(); } catch { }
            try { _serverManager?.Dispose(); } catch { }
            try { _printWebView.Dispose(); } catch { }
            try { _webView.Dispose(); } catch { }
            Environment.Exit(0);
        };
        Load += async (s, e) =>
        {
            try
            {
                await InitWebViewAsync();
                splash.Visible = false;
                _webView.Visible = true;
            }
            catch (Exception ex) when (ex is WebView2RuntimeNotFoundException || ex is FileNotFoundException)
            {
                var result = MessageBox.Show(
                    "Microsoft Edge WebView2 Runtime is not installed or could not be found on this PC.\n\n" +
                    "Please install the Microsoft Edge WebView2 Runtime (Evergreen x64) and restart the application.\n\n" +
                    "Would you like to open the Microsoft WebView2 download page now?",
                    "WebView2 Runtime Required",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Error);

                if (result == DialogResult.Yes)
                {
                    try
                    {
                        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                        {
                            FileName = "https://developer.microsoft.com/en-us/microsoft-edge/webview2/",
                            UseShellExecute = true
                        });
                    }
                    catch { }
                }
                Close();
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    $"Failed to initialize the application view:\n\n{ex.Message}",
                    "Startup Error",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
                Close();
            }
        };

        Activated += (s, e) =>
        {
            if (_webView.Visible && _webView.CoreWebView2 != null)
            {
                BeginInvoke(new Action(() => {
                    _webView.Focus();
                    _webView.CoreWebView2.ExecuteScriptAsync("window.focus(); if (document.activeElement) document.activeElement.focus();");
                }));
            }
        };

        Resize += (s, e) =>
        {
            if (WindowState != FormWindowState.Minimized && ClientSize.Width > 0 && ClientSize.Height > 0)
            {
                var cursorPos = PointToClient(Cursor.Position);
                bool isHovering = _overlayPanel.Bounds.Contains(cursorPos);
                if (!isHovering)
                {
                    string pos = (_config.ControlPanelPosition ?? "Right").Trim().ToLowerInvariant();
                    if (pos == "right")
                    {
                        _overlayPanel.Left = ClientSize.Width - 10;
                        _overlayPanel.Top = (ClientSize.Height - _overlayPanel.Height) / 2;
                    }
                    else if (pos == "left")
                    {
                        _overlayPanel.Left = 10 - _overlayPanel.Width;
                        _overlayPanel.Top = (ClientSize.Height - _overlayPanel.Height) / 2;
                    }
                    else if (pos == "top")
                    {
                        _overlayPanel.Left = (ClientSize.Width - _overlayPanel.Width) / 2;
                        _overlayPanel.Top = 10 - _overlayPanel.Height;
                    }
                    else if (pos == "bottom")
                    {
                        _overlayPanel.Left = (ClientSize.Width - _overlayPanel.Width) / 2;
                        _overlayPanel.Top = ClientSize.Height - 10;
                    }
                }

                if (_webView.Visible && _webView.CoreWebView2 != null)
                {
                    BeginInvoke(new Action(() => {
                        _webView.Focus();
                        _webView.CoreWebView2.ExecuteScriptAsync("window.focus(); if (document.activeElement) document.activeElement.focus();");
                    }));
                }
            }
        };
    }

    private static void DeleteWebViewDataFolder()
    {
        string userDataFolder = Path.Combine(AppContext.BaseDirectory, "wv2data");
        if (!Directory.Exists(userDataFolder)) return;

        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                Directory.Delete(userDataFolder, recursive: true);
                return;
            }
            catch
            {
                Thread.Sleep(100);
            }
        }
    }

    private void UpdateControlPanelLayout()
    {
        string pos = (_config.ControlPanelPosition ?? "Right").Trim().ToLowerInvariant();
        bool isVertical = pos == "left" || pos == "right";

        if (isVertical)
        {
            _overlayPanel.FlowDirection = FlowDirection.TopDown;
            _overlayPanel.Size = new Size(60, 360);
            _overlayPanel.Padding = new Padding(10, 10, 10, 0);
            foreach (Control ctrl in _overlayPanel.Controls)
            {
                ctrl.Margin = new Padding(0, 0, 0, 10);
            }
            _overlayPanel.Top = (ClientSize.Height - _overlayPanel.Height) / 2;
            _overlayPanel.Left = pos == "left" ? (10 - _overlayPanel.Width) : (ClientSize.Width - 10);
        }
        else
        {
            _overlayPanel.FlowDirection = FlowDirection.LeftToRight;
            _overlayPanel.Size = new Size(360, 60);
            _overlayPanel.Padding = new Padding(10, 10, 0, 10);
            foreach (Control ctrl in _overlayPanel.Controls)
            {
                ctrl.Margin = new Padding(0, 0, 10, 0);
            }
            _overlayPanel.Left = (ClientSize.Width - _overlayPanel.Width) / 2;
            _overlayPanel.Top = pos == "top" ? (10 - _overlayPanel.Height) : (ClientSize.Height - 10);
        }

        _overlayPanel.BringToFront();
    }

    private void ApplyApplicationIcon()
    {
        try
        {
            string? iconPath = _config.IconPath;
            if (!string.IsNullOrWhiteSpace(iconPath))
            {
                string fullPath = Path.IsPathRooted(iconPath)
                    ? iconPath
                    : Path.Combine(AppContext.BaseDirectory, iconPath);

                if (!File.Exists(fullPath) && File.Exists(Path.Combine(Environment.CurrentDirectory, iconPath)))
                {
                    fullPath = Path.Combine(Environment.CurrentDirectory, iconPath);
                }

                if (File.Exists(fullPath))
                {
                    Icon = new Icon(fullPath);
                    return;
                }
            }

            // Fallback to embedded icon in exe
            if (Icon.ExtractAssociatedIcon(Application.ExecutablePath) is Icon appIcon)
            {
                Icon = appIcon;
            }
        }
        catch { /* Fallback to default WinForms icon if extraction fails */ }
    }

    private async Task InitWebViewAsync()
    {
        // Store WebView2 user data next to the exe
        string userDataFolder = Path.Combine(AppContext.BaseDirectory, "wv2data");
        var options = new CoreWebView2EnvironmentOptions();

        var env = await CoreWebView2Environment.CreateAsync(
            browserExecutableFolder: null,
            userDataFolder: userDataFolder,
            options: options);

        await _webView.EnsureCoreWebView2Async(env);
        await _printWebView.EnsureCoreWebView2Async(env);

        _webView.CoreWebView2.ProcessFailed += (s, e) =>
        {
            if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessExited ||
                e.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessUnresponsive)
            {
                BeginInvoke(new Action(() =>
                {
                    try { _webView.Reload(); } catch { }
                }));
            }
        };
        
        _webView.ZoomFactor = _config.DefaultZoomLevel;

        // ── Harden the WebView2 settings ──────────────────────────────────
        var settings = _webView.CoreWebView2.Settings;
        settings.IsStatusBarEnabled = false;
        settings.AreDefaultContextMenusEnabled = false;  // no right-click menu
        settings.IsZoomControlEnabled = false;
        settings.AreBrowserAcceleratorKeysEnabled = false; // disable F12, Ctrl+U etc.
        settings.IsSwipeNavigationEnabled = false;

        // Allow dev tools with Ctrl+Shift+I if needed for debugging
        // settings.AreDevToolsEnabled = true;

        // ── Local Printer Extraction & Injection ───────────────────────────
        var localPrinters = GetInstalledPrinters();
        string printersJson = System.Text.Json.JsonSerializer.Serialize(localPrinters);

        string routingMode = _config.IsMultiplePrinterRoute ? "Multiple" : "Single";
        string defaultPrinterJson = System.Text.Json.JsonSerializer.Serialize(_config.DefaultPrinter ?? "");

        // Inject window.localPcPrinters and dispatch event before any page script executes
        string injectScript = $@"
(function() {{
    window.posLauncher = {{
        isLauncher: true,
        version: '1.0.0',
        printerRoutingMode: '{routingMode}',
        defaultPrinter: {defaultPrinterJson},
        printers: {printersJson}
    }};
    window.localPcPrinters = {printersJson};
    try {{
        window.dispatchEvent(new CustomEvent('pos-launcher-ready', {{
            detail: {{ printers: {printersJson}, printerRoutingMode: '{routingMode}' }}
        }}));
    }} catch(e) {{}}
}})();";

        await _webView.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(injectScript);

        // WebMessage handler for on-demand requests from the web app
        _webView.CoreWebView2.WebMessageReceived += async (s, e) =>
        {
            try
            {
                var msg = e.TryGetWebMessageAsString();
                if (msg == "get-printers" || msg == "refresh-printers")
                {
                    var updated = GetInstalledPrinters();
                    var json = System.Text.Json.JsonSerializer.Serialize(new { type = "printers-list", printers = updated });
                    _webView.CoreWebView2.PostWebMessageAsJson(json);
                }
                else if (!string.IsNullOrEmpty(msg) && msg.StartsWith("{"))
                {
                    using var doc = System.Text.Json.JsonDocument.Parse(msg);
                    var root = doc.RootElement;
                    if (root.TryGetProperty("action", out var actionProp))
                    {
                        string action = actionProp.GetString() ?? "";
                        if (action == "print-to-printer")
                        {
                            string requestedPrinter = root.TryGetProperty("printer", out var pProp) ? (pProp.GetString() ?? "") : "";
                            BeginInvoke(new Action(async () => await ExecutePrintJobAsync(requestedPrinter, null)));
                        }
                        else if (action == "print-jobs" && root.TryGetProperty("jobs", out var jobsProp) && jobsProp.ValueKind == System.Text.Json.JsonValueKind.Array)
                        {
                            var jobs = new List<(string Printer, string Html)>();
                            foreach (var j in jobsProp.EnumerateArray())
                            {
                                string p = j.TryGetProperty("printer", out var jp) ? (jp.GetString() ?? "") : "";
                                string h = j.TryGetProperty("html", out var jh) ? (jh.GetString() ?? "") : "";
                                jobs.Add((p, h));
                            }
                            BeginInvoke(new Action(async () => await ExecutePrintBatchAsync(jobs)));
                        }
                        else if (action == "open-sync-queue" && _offlineStore != null)
                        {
                            BeginInvoke(new Action(() =>
                            {
                                using var qForm = new OfflineQueueForm(_offlineStore, _syncEngine, _offlineProxy?.PathDetector);
                                if (Icon != null) qForm.Icon = Icon;
                                qForm.ShowDialog(this);
                            }));
                        }
                        else if (action == "sync-now" && _syncEngine != null)
                        {
                            _syncEngine.TriggerSync();
                        }
                    }
                }
            }
            catch { }
        };

        // Auto-sync printers to the web app backend whenever navigation completes
        _webView.CoreWebView2.NavigationCompleted += async (s, e) =>
        {
            if (e.IsSuccess && localPrinters.Count > 0)
            {
                string syncScript = $@"
(function() {{
    try {{
        fetch('/api/printers/sync', {{
            method: 'POST',
            headers: {{ 'Content-Type': 'application/json' }},
            body: JSON.stringify({{ printers: {printersJson} }})
        }}).catch(function(err) {{ }});
    }} catch(e) {{}}
}})();";
                try
                {
                    await _webView.CoreWebView2.ExecuteScriptAsync(syncScript);
                }
                catch { }
            }

            if (e.IsSuccess)
            {
                try
                {
                    await _webView.CoreWebView2.ExecuteScriptAsync("if (window.__ensurePosStatusPill) window.__ensurePosStatusPill();");
                }
                catch { }

                if (_syncEngine != null)
                {
                    PushSyncStatusToWebView(_syncEngine.GetSnapshot());
                }
            }
        };

        if (_offlineProxy != null)
        {
            await SetupOfflineSyncIntegrationAsync(env, userDataFolder);
        }

        await InjectLiveStatusPillAsync(_offlineProxy != null);

        // ── Navigate to the app ────────────────────────────────────────────
        _webView.CoreWebView2.Navigate(_startUrl);
    }

    private async Task SetupOfflineSyncIntegrationAsync(CoreWebView2Environment env, string userDataFolder)
    {
        if (_config.OfflineCacheCdnAssets)
        {
            string cdnCacheDir = Path.Combine(userDataFolder, "cdn_cache");
            Directory.CreateDirectory(cdnCacheDir);

            _webView.CoreWebView2.AddWebResourceRequestedFilter("https://*", CoreWebView2WebResourceContext.All);
            _webView.CoreWebView2.WebResourceRequested += async (s, e) =>
            {
                if (!Uri.TryCreate(e.Request.Uri, UriKind.Absolute, out var uri) ||
                    !CdnCacheHosts.Contains(uri.Host))
                {
                    return;
                }

                var deferral = e.GetDeferral();
                try
                {
                    string keyHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(uri.AbsoluteUri)));
                    string dataFile = Path.Combine(cdnCacheDir, keyHash + ".bin");
                    string metaFile = Path.Combine(cdnCacheDir, keyHash + ".meta");

                    if (_connectivityMonitor == null || _connectivityMonitor.IsOnline)
                    {
                        try
                        {
                            using var resp = await CdnHttpClient.GetAsync(uri);
                            if (resp.IsSuccessStatusCode)
                            {
                                byte[] bytes = await resp.Content.ReadAsByteArrayAsync();
                                string contentType = resp.Content.Headers.ContentType?.ToString() ?? "application/octet-stream";
                                try
                                {
                                    await File.WriteAllBytesAsync(dataFile, bytes);
                                    await File.WriteAllTextAsync(metaFile, contentType);
                                }
                                catch { }

                                string headers = $"Content-Type: {contentType}\r\nAccess-Control-Allow-Origin: *\r\n";
                                e.Response = env.CreateWebResourceResponse(new MemoryStream(bytes), 200, "OK", headers);
                                return;
                            }
                        }
                        catch { }
                    }

                    if (File.Exists(dataFile))
                    {
                        byte[] cached = await File.ReadAllBytesAsync(dataFile);
                        string ct = File.Exists(metaFile) ? await File.ReadAllTextAsync(metaFile) : "application/javascript";
                        string headers = $"Content-Type: {ct}\r\nAccess-Control-Allow-Origin: *\r\nX-Offline-CDN: HIT\r\n";
                        e.Response = env.CreateWebResourceResponse(new MemoryStream(cached), 200, "OK", headers);
                    }
                    else if (_connectivityMonitor != null && !_connectivityMonitor.IsOnline)
                    {
                        e.Response = env.CreateWebResourceResponse(new MemoryStream(Array.Empty<byte>()), 503, "Offline", "Content-Type: text/plain\r\n");
                    }
                }
                catch { }
                finally
                {
                    deferral.Complete();
                }
            };
        }

        if (_offlineProxy != null)
        {
            _offlineProxy.TransactionQueued += tx => _syncEngine?.NotifyQueueChanged();
        }
        if (_syncEngine != null)
        {
            _syncEngine.StatusChanged += PushSyncStatusToWebView;
        }
    }

    private async Task InjectLiveStatusPillAsync(bool hasOfflineSync)
    {
        string hasSyncFlag = hasOfflineSync ? "true" : "false";
        string statusPillScript = $@"
(function() {{
    try {{
        if (window.__posOfflinePillInit) return;
        window.__posOfflinePillInit = true;

        var hasOfflineSync = {hasSyncFlag};

        function ensureStyle() {{
            if (document.getElementById('pos-offline-sync-pill-style')) return;
            var parent = document.head || document.documentElement || document.body;
            if (!parent) return;

            var style = document.createElement('style');
            style.id = 'pos-offline-sync-pill-style';
            style.textContent =
                '@media print {{ #pos-offline-sync-pill {{ display: none !important; }} }}' +
                '@keyframes posDotBlink {{ 0%, 100% {{ opacity: 1; transform: scale(1); }} 50% {{ opacity: 0.42; transform: scale(0.86); }} }}' +
                '@keyframes posDotPulse {{ 0% {{ transform: scale(1); opacity: 0.78; }} 75%, 100% {{ transform: scale(2.35); opacity: 0; }} }}' +
                '#pos-offline-sync-pill {{' +
                    'position:fixed !important;top:6px;right:10px;z-index:2147483647 !important;' +
                    'display:inline-flex !important;align-items:center;gap:6px;' +
                    'padding:3px 10px 3px 8px;margin:0;border-radius:9999px;' +
                    'border:1px solid rgba(255,255,255,0.22);' +
                    'background:rgba(15,23,42,0.82);color:#f8fafc;' +
                    'font:600 11px/1.2 system-ui,-apple-system,""Segoe UI"",sans-serif;' +
                    'cursor:pointer;opacity:0.84;box-sizing:border-box;' +
                    'box-shadow:0 2px 10px rgba(0,0,0,0.22);' +
                    'backdrop-filter:blur(6px);user-select:none;' +
                    'transition:opacity 0.18s ease,background 0.2s ease;' +
                '}}' +
                '#pos-offline-sync-pill:hover {{ opacity:1; }}' +
                '#pos-sync-dot {{' +
                    'width:8px;height:8px;border-radius:9999px;' +
                    'position:relative;display:inline-block;flex-shrink:0;' +
                    'color:#22c55e;background:currentColor;' +
                    'animation:posDotBlink 1.4s ease-in-out infinite;' +
                '}}' +
                '#pos-sync-dot::after {{' +
                    'content:"""";position:absolute;inset:0;border-radius:9999px;' +
                    'background:currentColor;' +
                    'animation:posDotPulse 1.4s cubic-bezier(0,0,0.2,1) infinite;' +
                '}}';
            parent.appendChild(style);
        }}

        function applySavedPosition(el) {{
            try {{
                var raw = localStorage.getItem('posLauncherPillPos');
                if (!raw) return;
                var pos = JSON.parse(raw);
                if (typeof pos.top === 'number' && typeof pos.right === 'number') {{
                    el.style.top = Math.max(2, Math.min(window.innerHeight - 28, pos.top)) + 'px';
                    el.style.right = Math.max(2, Math.min(window.innerWidth - 60, pos.right)) + 'px';
                }}
            }} catch(e) {{}}
        }}

        function ensurePill() {{
            ensureStyle();
            var el = document.getElementById('pos-offline-sync-pill');
            if (el) return el;
            var root = document.body || document.documentElement;
            if (!root) return null;

            el = document.createElement('div');
            el.id = 'pos-offline-sync-pill';
            el.setAttribute('role', 'button');
            el.setAttribute('tabindex', '0');
            el.title = hasOfflineSync
                ? 'Click for Sync Queue • Drag to move • Double-click to reset'
                : 'Live connection status • Drag to move • Double-click to reset';
            el.innerHTML = '<span id=""pos-sync-dot""></span><span id=""pos-sync-label"">Online</span>';
            applySavedPosition(el);

            var dragState = {{ active: false, moved: false, startX: 0, startY: 0, origTop: 6, origRight: 10 }};
            el.addEventListener('pointerdown', function(ev) {{
                if (ev.button !== 0) return;
                dragState.active = true;
                dragState.moved = false;
                dragState.startX = ev.clientX;
                dragState.startY = ev.clientY;
                var rect = el.getBoundingClientRect();
                dragState.origTop = rect.top;
                dragState.origRight = Math.max(2, window.innerWidth - rect.right);
                try {{ el.setPointerCapture(ev.pointerId); }} catch(e) {{}}
            }});

            el.addEventListener('pointermove', function(ev) {{
                if (!dragState.active) return;
                var dx = ev.clientX - dragState.startX;
                var dy = ev.clientY - dragState.startY;
                if (!dragState.moved && (Math.abs(dx) > 4 || Math.abs(dy) > 4)) {{
                    dragState.moved = true;
                }}
                if (!dragState.moved) return;
                var newTop = Math.max(2, Math.min(window.innerHeight - 28, dragState.origTop + dy));
                var newRight = Math.max(2, Math.min(window.innerWidth - 60, dragState.origRight - dx));
                el.style.top = newTop + 'px';
                el.style.right = newRight + 'px';
            }});

            el.addEventListener('pointerup', function() {{
                if (!dragState.active) return;
                dragState.active = false;
                if (dragState.moved) {{
                    try {{
                        localStorage.setItem('posLauncherPillPos', JSON.stringify({{
                            top: parseFloat(el.style.top) || 6,
                            right: parseFloat(el.style.right) || 10
                        }}));
                    }} catch(e) {{}}
                }}
            }});

            el.addEventListener('dblclick', function(ev) {{
                ev.preventDefault();
                el.style.top = '6px';
                el.style.right = '10px';
                try {{ localStorage.removeItem('posLauncherPillPos'); }} catch(e) {{}}
            }});

            function openQueue() {{
                if (!hasOfflineSync) return;
                try {{
                    if (window.chrome && window.chrome.webview) {{
                        window.chrome.webview.postMessage(JSON.stringify({{ action: 'open-sync-queue' }}));
                    }}
                }} catch(e) {{}}
            }}

            el.addEventListener('click', function() {{
                if (dragState.moved) {{
                    dragState.moved = false;
                    return;
                }}
                openQueue();
            }});

            el.addEventListener('keydown', function(ev) {{
                if (ev.key === 'Enter' || ev.key === ' ') {{
                    ev.preventDefault();
                    openQueue();
                }}
            }});

            root.appendChild(el);
            return el;
        }}

        function applyStatus(data) {{
            var el = ensurePill();
            if (!el) return;
            var dot = document.getElementById('pos-sync-dot');
            var label = document.getElementById('pos-sync-label');
            if (!dot || !label) return;

            var pending = data.pendingCount || 0;
            var failed = data.failedCount || 0;
            if (data.loginRequired) {{
                dot.style.color = '#ef4444';
                label.textContent = 'Login to sync (' + pending + ')';
                el.style.background = 'rgba(127,29,29,0.9)';
            }} else if (data.isSyncing) {{
                dot.style.color = '#38bdf8';
                label.textContent = data.message || ('Syncing ' + pending + '...');
                el.style.background = 'rgba(12,74,110,0.9)';
            }} else if (!data.isOnline) {{
                dot.style.color = pending > 0 ? '#f59e0b' : '#ef4444';
                label.textContent = pending > 0 ? ('Offline • ' + pending + ' pending') : 'Offline';
                el.style.background = pending > 0 ? 'rgba(120,53,15,0.9)' : 'rgba(127,29,29,0.88)';
            }} else if (failed > 0) {{
                dot.style.color = '#ef4444';
                label.textContent = 'Online • ' + failed + ' failed';
                el.style.background = 'rgba(127,29,29,0.9)';
            }} else if (pending > 0) {{
                dot.style.color = '#38bdf8';
                label.textContent = 'Online • ' + pending + ' pending';
                el.style.background = 'rgba(15,23,42,0.86)';
            }} else {{
                dot.style.color = '#22c55e';
                label.textContent = 'Online';
                el.style.background = 'rgba(15,23,42,0.82)';
            }}
        }}

        function syncNavigatorStatus() {{
            if (hasOfflineSync && window.__lastSyncStatus) return;
            applyStatus({{ isOnline: navigator.onLine !== false, isSyncing: false, pendingCount: 0, failedCount: 0 }});
        }}

        window.__ensurePosStatusPill = function() {{
            ensurePill();
            if (hasOfflineSync && window.__lastSyncStatus) {{
                applyStatus(window.__lastSyncStatus);
            }} else {{
                syncNavigatorStatus();
            }}
        }};

        if (document.readyState === 'loading') {{
            document.addEventListener('DOMContentLoaded', window.__ensurePosStatusPill);
        }} else {{
            window.__ensurePosStatusPill();
        }}

        window.addEventListener('load', window.__ensurePosStatusPill);
        setTimeout(window.__ensurePosStatusPill, 300);

        window.addEventListener('online', syncNavigatorStatus);
        window.addEventListener('offline', syncNavigatorStatus);

        if (hasOfflineSync && window.chrome && window.chrome.webview) {{
            window.chrome.webview.addEventListener('message', function(ev) {{
                try {{
                    var data = typeof ev.data === 'string' ? JSON.parse(ev.data) : ev.data;
                    if (data && data.type === 'offline-sync-status') {{
                        window.__lastSyncStatus = data;
                        applyStatus(data);
                    }}
                }} catch(e) {{}}
            }});
        }}
    }} catch(e) {{}}
}})();";

        await _webView.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(statusPillScript);
    }

    private void PushSyncStatusToWebView(SyncStatusSnapshot snapshot)
    {
        if (IsDisposed || !IsHandleCreated) return;
        try
        {
            BeginInvoke(new Action(() =>
            {
                if (IsDisposed || _webView.CoreWebView2 == null) return;
                try
                {
                    string json = System.Text.Json.JsonSerializer.Serialize(new
                    {
                        type = "offline-sync-status",
                        isOnline = snapshot.IsOnline,
                        isSyncing = snapshot.IsSyncing,
                        pendingCount = snapshot.PendingCount,
                        failedCount = snapshot.FailedCount,
                        syncedCount = snapshot.SyncedCount,
                        loginRequired = snapshot.LoginRequired,
                        message = snapshot.Message
                    });
                    _webView.CoreWebView2.PostWebMessageAsJson(json);
                }
                catch { }
            }));
        }
        catch { }
    }

    private string ResolveTargetPrinter(string requestedPrinter)
    {
        if (_config.IsMultiplePrinterRoute)
        {
            // Multiple Printer Route: bypass default printer and use the system-configured printer
            if (TryParseIpPrinter(requestedPrinter, out _, out _))
                return requestedPrinter.Trim();
            return ResolveInstalledPrinter(requestedPrinter);
        }

        // Default Single Printer: use Launcher DefaultPrinter if set, otherwise Windows default
        if (!string.IsNullOrWhiteSpace(_config.DefaultPrinter))
        {
            if (TryParseIpPrinter(_config.DefaultPrinter, out _, out _))
                return _config.DefaultPrinter.Trim();
            return ResolveInstalledPrinter(_config.DefaultPrinter);
        }
        return "";
    }

    private async Task ExecutePrintBatchAsync(List<(string Printer, string Html)> jobs)
    {
        if (jobs.Count == 0 || _webView.CoreWebView2 == null)
            return;

        await _printLock.WaitAsync();
        try
        {
            foreach (var (printer, html) in jobs)
            {
                string effectiveHtml = html;
                if (string.IsNullOrWhiteSpace(effectiveHtml))
                {
                    effectiveHtml = await ExtractFallbackHtmlFromMainWebViewAsync();
                }

                if (!string.IsNullOrWhiteSpace(effectiveHtml))
                {
                    await PrintSingleHtmlInternalAsync(printer, effectiveHtml);
                    await Task.Delay(300);
                }
            }

            await _webView.CoreWebView2.ExecuteScriptAsync("var m = document.getElementById('print-mount'); if (m) m.innerHTML = '';");
        }
        catch { }
        finally
        {
            _printLock.Release();
        }
    }

    private async Task ExecutePrintJobAsync(string requestedPrinter, string? html)
    {
        if (_webView.CoreWebView2 == null)
            return;

        await _printLock.WaitAsync();
        try
        {
            string effectiveHtml = !string.IsNullOrWhiteSpace(html)
                ? html
                : await ExtractFallbackHtmlFromMainWebViewAsync();

            if (!string.IsNullOrWhiteSpace(effectiveHtml))
            {
                await PrintSingleHtmlInternalAsync(requestedPrinter, effectiveHtml);
            }
        }
        catch { }
        finally
        {
            _printLock.Release();
        }
    }

    private async Task<string> ExtractFallbackHtmlFromMainWebViewAsync()
    {
        if (_webView.CoreWebView2 == null)
            return "";

        string rawJson = await _webView.CoreWebView2.ExecuteScriptAsync(@"
(function() {
    var m = document.getElementById('print-mount');
    if (m && m.innerHTML.trim()) return m.innerHTML;
    var r = document.getElementById('printable-receipt') || document.getElementById('printable-day-end-report');
    if (r && r.innerHTML.trim()) return r.innerHTML;
    return document.body ? document.body.innerHTML : '';
})();");

        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<string>(rawJson) ?? "";
        }
        catch
        {
            return "";
        }
    }

    private async Task PrintSingleHtmlInternalAsync(string requestedPrinter, string html)
    {
        string targetPrinter = ResolveTargetPrinter(requestedPrinter);

        // 1. Network IP thermal printer (TCP 9100 raw ESC/POS)
        if (TryParseIpPrinter(targetPrinter, out string ipHost, out int ipPort))
        {
            SendEscPosToIpPrinter(ipHost, ipPort, ConvertHtmlToThermalText(html));
            return;
        }

        // 2. USB / Windows / Virtual printer: render via off-screen WebView2 screenshot + PrintDocument
        //    This completely avoids CoreWebView2.PrintAsync() STATUS_BREAKPOINT crashes on real thermal drivers.
        if (_printWebView.CoreWebView2 == null)
            return;

        string fullHtml = BuildThermalHtmlDocument(html);
        var navTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        void OnNavCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs args)
        {
            navTcs.TrySetResult(args.IsSuccess);
        }

        _printWebView.CoreWebView2.NavigationCompleted += OnNavCompleted;
        try
        {
            _printWebView.CoreWebView2.NavigateToString(fullHtml);
            await Task.WhenAny(navTcs.Task, Task.Delay(5000));
            await Task.Delay(120);

            string screenshotResultJson = await _printWebView.CoreWebView2.CallDevToolsProtocolMethodAsync(
                "Page.captureScreenshot",
                "{\"format\":\"png\",\"captureBeyondViewport\":true,\"fromSurface\":true}");

            using var doc = System.Text.Json.JsonDocument.Parse(screenshotResultJson);
            if (!doc.RootElement.TryGetProperty("data", out var dataProp))
                return;

            string? base64Png = dataProp.GetString();
            if (string.IsNullOrEmpty(base64Png))
                return;

            byte[] pngBytes = Convert.FromBase64String(base64Png);
            using var ms = new MemoryStream(pngBytes);
            using var rawImg = Image.FromStream(ms);
            using var bmp = TrimTrailingWhiteRows(new Bitmap(rawImg));

            PrintBitmapToWindowsPrinter(bmp, targetPrinter);
        }
        finally
        {
            _printWebView.CoreWebView2.NavigationCompleted -= OnNavCompleted;
        }
    }

    private static string BuildThermalHtmlDocument(string bodyHtml)
    {
        return $@"<!DOCTYPE html>
<html>
<head>
<meta charset=""utf-8"">
<style>
    * {{ box-sizing: border-box; }}
    html, body {{
        width: 272px;
        max-width: 272px;
        margin: 0;
        padding: 0;
        background: #ffffff;
        color: #000000;
        font-family: 'Consolas', 'Courier New', monospace;
        -webkit-print-color-adjust: exact;
        print-color-adjust: exact;
    }}
    .ticket-slip, #printable-day-end {{
        width: 272px !important;
        max-width: 272px !important;
        padding: 6px 4px 24px 4px !important;
        margin: 0 !important;
        border: none !important;
        box-shadow: none !important;
        border-radius: 0 !important;
        page-break-after: auto !important;
        break-after: auto !important;
    }}
    img {{ max-width: 100%; height: auto; }}
    table {{ width: 100%; border-collapse: collapse; }}
</style>
</head>
<body>{bodyHtml}</body>
</html>";
    }

    private static Bitmap TrimTrailingWhiteRows(Bitmap source)
    {
        int bottom = source.Height - 1;
        while (bottom > 20)
        {
            bool rowHasInk = false;
            for (int x = 0; x < source.Width; x += 4)
            {
                Color c = source.GetPixel(x, bottom);
                if (c.R < 245 || c.G < 245 || c.B < 245)
                {
                    rowHasInk = true;
                    break;
                }
            }
            if (rowHasInk) break;
            bottom--;
        }

        int trimmedHeight = Math.Min(source.Height, bottom + 24);
        if (trimmedHeight >= source.Height - 8)
            return source;

        var cropped = new Bitmap(source.Width, trimmedHeight);
        using (var g = Graphics.FromImage(cropped))
        {
            g.Clear(Color.White);
            g.DrawImage(source, new Rectangle(0, 0, source.Width, trimmedHeight), new Rectangle(0, 0, source.Width, trimmedHeight), GraphicsUnit.Pixel);
        }
        source.Dispose();
        return cropped;
    }

    private static void PrintBitmapToWindowsPrinter(Bitmap bmp, string targetPrinter)
    {
        using var pd = new PrintDocument();
        pd.PrintController = new StandardPrintController();
        pd.OriginAtMargins = false;
        pd.DefaultPageSettings.Margins = new Margins(0, 0, 0, 0);

        if (!string.IsNullOrWhiteSpace(targetPrinter))
        {
            pd.PrinterSettings.PrinterName = targetPrinter;
        }

        int sourceY = 0;
        pd.PrintPage += (s, e) =>
        {
            if (e.Graphics == null)
            {
                e.HasMorePages = false;
                return;
            }

            int pageWidth = e.PageBounds.Width > 0 ? e.PageBounds.Width : 280;
            if (e.Graphics.VisibleClipBounds.Width > 100 && e.Graphics.VisibleClipBounds.Width < pageWidth)
            {
                pageWidth = (int)Math.Floor(e.Graphics.VisibleClipBounds.Width);
            }
            int pageHeight = e.PageBounds.Height > 0 ? e.PageBounds.Height : 1100;

            double scale = (double)pageWidth / bmp.Width;
            int sliceSourceHeight = Math.Max(1, (int)Math.Floor(pageHeight / scale));
            int remaining = bmp.Height - sourceY;
            int drawSourceHeight = Math.Min(sliceSourceHeight, remaining);
            int destHeight = (int)Math.Ceiling(drawSourceHeight * scale);

            e.Graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
            e.Graphics.DrawImage(
                bmp,
                new Rectangle(0, 0, pageWidth, destHeight),
                new Rectangle(0, sourceY, bmp.Width, drawSourceHeight),
                GraphicsUnit.Pixel);

            sourceY += drawSourceHeight;
            e.HasMorePages = sourceY < bmp.Height;
        };

        pd.Print();
    }

    private static bool TryParseIpPrinter(string? target, out string host, out int port)
    {
        host = "";
        port = 9100;
        if (string.IsNullOrWhiteSpace(target))
            return false;

        string trimmed = target.Trim();
        if (trimmed.StartsWith("tcp://", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed.Substring(6);

        var match = Regex.Match(trimmed, @"^(\d{1,3}(?:\.\d{1,3}){3})(?::(\d{1,5}))?$");
        if (!match.Success)
            return false;

        if (!System.Net.IPAddress.TryParse(match.Groups[1].Value, out _))
            return false;

        if (match.Groups[2].Success && (!int.TryParse(match.Groups[2].Value, out port) || port <= 0 || port > 65535))
            return false;

        host = match.Groups[1].Value;
        return true;
    }

    private static void SendEscPosToIpPrinter(string host, int port, string text)
    {
        using var client = new TcpClient();
        if (!client.ConnectAsync(host, port).Wait(3000))
            return;

        using var stream = client.GetStream();
        var init = new byte[] { 0x1B, 0x40 };
        var body = Encoding.UTF8.GetBytes(text + "\r\n\r\n\r\n");
        var cut = new byte[] { 0x1D, 0x56, 0x42, 0x00 };

        stream.Write(init, 0, init.Length);
        stream.Write(body, 0, body.Length);
        stream.Write(cut, 0, cut.Length);
        stream.Flush();
    }

    private static string ConvertHtmlToThermalText(string html)
    {
        if (string.IsNullOrWhiteSpace(html))
            return "";

        string s = Regex.Replace(html, @"<\s*(br|hr|/p|/div|/tr|/li|/h[1-6])\b[^>]*>", "\r\n", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"<\s*/td\b[^>]*>", "  ", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"<[^>]+>", "");
        s = System.Net.WebUtility.HtmlDecode(s);
        s = Regex.Replace(s, @"[ \t]{3,}", "  ");
        s = Regex.Replace(s, @"(\r?\n){3,}", "\r\n\r\n");
        return s.Trim() + "\r\n";
    }

    [System.Runtime.InteropServices.DllImport("winspool.drv", CharSet = System.Runtime.InteropServices.CharSet.Auto, SetLastError = true)]
    private static extern bool SetDefaultPrinter(string pszPrinter);

    private static string ResolveInstalledPrinter(string requested)
    {
        if (string.IsNullOrWhiteSpace(requested))
            return "";

        string trimmed = requested.Trim();
        var installed = GetInstalledPrinters();

        foreach (var p in installed)
        {
            if (string.Equals(p, trimmed, StringComparison.OrdinalIgnoreCase))
                return p;
        }
        foreach (var p in installed)
        {
            if (p.Contains(trimmed, StringComparison.OrdinalIgnoreCase))
                return p;
        }
        return trimmed;
    }

    private static List<string> GetInstalledPrinters()
    {
        var list = new List<string>();
        try
        {
            foreach (string p in System.Drawing.Printing.PrinterSettings.InstalledPrinters)
            {
                if (!string.IsNullOrWhiteSpace(p))
                {
                    list.Add(p.Trim());
                }
            }
        }
        catch { }
        return list;
    }
}

