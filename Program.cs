using System.Diagnostics;
using System.Drawing;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Microsoft.Win32;

namespace PawstureWin;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        ApplicationConfiguration.Initialize();
        Application.Run(new FloatingCatForm());
    }
}

internal sealed class FloatingCatForm : Form
{
    private const int WM_NCLBUTTONDOWN = 0xA1;
    private const int WM_NCHITTEST = 0x84;
    private const int HTCAPTION = 0x2;
    private const int HTLEFT = 10, HTRIGHT = 11, HTTOP = 12, HTTOPLEFT = 13, HTTOPRIGHT = 14, HTBOTTOM = 15, HTBOTTOMLEFT = 16, HTBOTTOMRIGHT = 17;
    private bool _isResizable;
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AppRunName = "Pawsture";

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateRoundRectRgn(int left, int top, int right, int bottom, int widthEllipse, int heightEllipse);

    [StructLayout(LayoutKind.Sequential)]
    private struct LASTINPUTINFO
    {
        public uint cbSize;
        public uint dwTime;
    }

    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);

    private readonly WebView2 _webView = new() { Dock = DockStyle.Fill };
    private readonly NotifyIcon _trayIcon = new();
    private readonly ToolStripMenuItem _toggleItem;
    private readonly System.Windows.Forms.Timer _idleTimer = new() { Interval = 5000 };
    private readonly string _posFile;
    private readonly string _notesDirFile;
    private readonly string _notesPersistFile;
    private readonly string _driveTokenFile;
    private static readonly HttpClient _http = new();
    private bool _wasIdle;
    private bool _isReady;

    public FloatingCatForm()
    {
        Text = "Pawsture";
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        ShowInTaskbar = false;
        BackColor = Color.FromArgb(253, 248, 247);
        Size = new Size(148, 136);

        var dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Pawsture");
        Directory.CreateDirectory(dataDir);
        _posFile = Path.Combine(dataDir, "pos.txt");
        _notesDirFile = Path.Combine(dataDir, "notes_dir.txt");
        _notesPersistFile = Path.Combine(dataDir, "notes.json");
        _driveTokenFile = Path.Combine(dataDir, "drive_token.txt");

        Location = LoadOrDefaultLocation(Size);
        UpdateRoundedRegion();

        Controls.Add(_webView);

        _toggleItem = new ToolStripMenuItem("Hide Corner Cat", null, (_, _) => ToggleVisibility());
        SetupTrayIcon();

        Move += (_, _) => SaveLocation();
        Resize += (_, _) => UpdateRoundedRegion();
        Load += async (_, _) => await InitWebViewAsync(dataDir);

        _idleTimer.Tick += (_, _) => CheckIdle();
        _idleTimer.Start();
    }

    private void SetupTrayIcon()
    {
        var iconPath = Path.Combine(AppContext.BaseDirectory, "cat-face.png");
        if (File.Exists(iconPath))
        {
            using var bmp = new Bitmap(iconPath);
            using var resized = new Bitmap(bmp, new Size(32, 32));
            _trayIcon.Icon = Icon.FromHandle(resized.GetHicon());
        }
        else
        {
            _trayIcon.Icon = SystemIcons.Application;
        }

        _trayIcon.Text = "Pawsture — Desk Cat";
        _trayIcon.Visible = true;
        _trayIcon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left) ToggleVisibility();
        };

        var menu = new ContextMenuStrip();
        menu.Items.Add(_toggleItem);
        menu.Items.Add(new ToolStripMenuItem("Start / End Session", null, (_, _) => RunJs("window.pawstureToggleWork && window.pawstureToggleWork()")));
        menu.Items.Add(new ToolStripMenuItem("Take a Break Now", null, (_, _) =>
        {
            ShowPanel();
            RunJs("window.pawstureTriggerBreak && window.pawstureTriggerBreak()");
        }));
        menu.Items.Add(new ToolStripMenuItem("Settings…", null, (_, _) =>
        {
            ShowPanel();
            Activate();
            RunJs("window.pawstureOpenSettings && window.pawstureOpenSettings()");
        }));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("Snap to Top-Right Corner", null, (_, _) =>
        {
            Location = TopRightLocation(Size);
            SaveLocation();
            ShowPanel();
        }));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("Quit Pawsture", null, (_, _) =>
        {
            _trayIcon.Visible = false;
            Application.Exit();
        }));
        _trayIcon.ContextMenuStrip = menu;
    }

    private async Task InitWebViewAsync(string userDataFolder)
    {
        var env = await CoreWebView2Environment.CreateAsync(null, userDataFolder);
        await _webView.EnsureCoreWebView2Async(env);
        _webView.DefaultBackgroundColor = Color.Transparent;
        _webView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
        _webView.CoreWebView2.Settings.IsZoomControlEnabled = false;
        _webView.CoreWebView2.WebMessageReceived += OnWebMessage;
        _webView.CoreWebView2.NavigationCompleted += (_, _) =>
        {
            _isReady = true;
            var folder = LoadNotesFolder();
            var folderName = string.IsNullOrEmpty(folder) ? "" : Path.GetFileName(folder.TrimEnd('\\', '/'));
            var payload = new Dictionary<string, object?>
            {
                ["launchAtLogin"] = IsLaunchAtLoginEnabled(),
                ["notesFolderName"] = folderName
            };
            try
            {
                if (File.Exists(_notesPersistFile))
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(_notesPersistFile));
                    if (doc.RootElement.TryGetProperty("title", out var t)) payload["noteTitle"] = t.GetString();
                    if (doc.RootElement.TryGetProperty("html", out var h)) payload["noteHtml"] = h.GetString();
                }
            }
            catch { }
            RunJs($"window.pawstureSyncNative && window.pawstureSyncNative({JsonSerializer.Serialize(payload)})");
        };

        var uiPath = Path.Combine(AppContext.BaseDirectory, "ui.html");
        _webView.CoreWebView2.Navigate(new Uri(uiPath).AbsoluteUri);
    }

    private void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement;
            if (!root.TryGetProperty("type", out var typeEl)) return;
            var type = typeEl.GetString();

            switch (type)
            {
                case "resize":
                    if (root.TryGetProperty("width", out var wEl) && root.TryGetProperty("height", out var hEl))
                    {
                        var newW = Math.Max(90, (int)Math.Ceiling(wEl.GetDouble()));
                        var newH = Math.Max(26, (int)Math.Ceiling(hEl.GetDouble()));
                        ResizeAnchored(new Size(newW, newH));
                    }
                    break;

                case "status":
                    var txt = root.TryGetProperty("text", out var tEl) ? tEl.GetString() ?? "" : "";
                    _trayIcon.Text = string.IsNullOrEmpty(txt) ? "Pawsture — Desk Cat" : $"Pawsture · {txt}";
                    break;

                case "show":
                    ShowPanel();
                    break;

                case "hide":
                    HidePanel();
                    break;

                case "dragStart":
                    ReleaseCapture();
                    SendMessage(Handle, WM_NCLBUTTONDOWN, (IntPtr)HTCAPTION, IntPtr.Zero);
                    break;

                case "focus":
                    ShowPanel();
                    Activate();
                    break;

                case "openURL":
                    if (root.TryGetProperty("url", out var uEl))
                    {
                        var url = uEl.GetString();
                        if (!string.IsNullOrWhiteSpace(url))
                        {
                            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
                        }
                    }
                    break;

                case "startDriveAuth":
                    _ = StartDriveAuthFlowAsync();
                    break;

                case "disconnectDrive":
                    try { if (File.Exists(_driveTokenFile)) File.Delete(_driveTokenFile); } catch { }
                    break;

                case "setLaunchAtLogin":
                    if (root.TryGetProperty("enabled", out var enEl))
                    {
                        SetLaunchAtLogin(enEl.GetBoolean());
                    }
                    break;

                case "pickFolder":
                    PickNotesFolder();
                    break;

                case "saveNote":
                    var nTitle = root.TryGetProperty("title", out var ntEl) ? ntEl.GetString() ?? "Pawsture Note" : "Pawsture Note";
                    var nHtml = root.TryGetProperty("html", out var nhEl) ? nhEl.GetString() ?? "" : "";
                    PersistNoteToDisk(nTitle, nHtml);
                    SaveNoteFile(nTitle, nHtml);
                    break;

                case "persistNote":
                    var pTitle = root.TryGetProperty("title", out var ptEl) ? ptEl.GetString() ?? "Study Notes" : "Study Notes";
                    var pHtml = root.TryGetProperty("html", out var phEl) ? phEl.GetString() ?? "" : "";
                    PersistNoteToDisk(pTitle, pHtml);
                    break;

                case "setResizable":
                    if (root.TryGetProperty("enabled", out var resEl))
                    {
                        _isResizable = resEl.GetBoolean();
                    }
                    break;

                case "driveFetch":
                    var reqId = root.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
                    var urlStr = root.TryGetProperty("url", out var urlEl) ? urlEl.GetString() ?? "" : "";
                    var method = root.TryGetProperty("method", out var mEl) ? mEl.GetString() ?? "GET" : "GET";
                    var ct = root.TryGetProperty("contentType", out var ctEl) ? ctEl.GetString() ?? "" : "";
                    var bodyStr = root.TryGetProperty("body", out var bEl) ? bEl.GetString() ?? "" : "";
                    var rks = root.TryGetProperty("resourceKeys", out var rkEl) ? rkEl.GetString() ?? "" : "";
                    _ = DriveApiRequestAsync(reqId, urlStr, method, ct, bodyStr, rks);
                    break;
            }
        }
        catch { }
    }

    private void ResizeAnchored(Size newSize)
    {
        var screen = Screen.FromControl(this).WorkingArea;
        var anchorLeft = (Left + Width / 2) < (screen.Left + screen.Width / 2);
        var newX = anchorLeft ? Left : (Right - newSize.Width);
        var newY = Top;

        newX = Math.Clamp(newX, screen.Left + 8, screen.Right - newSize.Width - 8);
        newY = Math.Clamp(newY, screen.Top + 4, screen.Bottom - newSize.Height - 8);

        SetBounds(newX, newY, newSize.Width, newSize.Height);
        UpdateRoundedRegion();
    }

    private void UpdateRoundedRegion()
    {
        var radius = Height <= 40 ? Height : 32;
        Region = Region.FromHrgn(CreateRoundRectRgn(0, 0, Width + 1, Height + 1, radius, radius));
    }

    private void ToggleVisibility()
    {
        if (Visible) HidePanel();
        else ShowPanel();
    }

    private void ShowPanel()
    {
        Visible = true;
        TopMost = true;
        _toggleItem.Text = "Hide Corner Cat";
    }

    private void HidePanel()
    {
        Visible = false;
        _toggleItem.Text = "Show Corner Cat";
    }

    private Point TopRightLocation(Size size)
    {
        var area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
        return new Point(area.Right - size.Width - 14, area.Top + 12);
    }

    private Point LoadOrDefaultLocation(Size size)
    {
        try
        {
            if (File.Exists(_posFile))
            {
                var parts = File.ReadAllText(_posFile).Trim().Split(',');
                if (parts.Length == 2 && int.TryParse(parts[0], out var x) && int.TryParse(parts[1], out var y))
                {
                    var pt = new Point(x, y);
                    if (Screen.AllScreens.Any(s => Rectangle.Inflate(s.WorkingArea, 40, 40).Contains(pt)))
                        return pt;
                }
            }
        }
        catch { }
        return TopRightLocation(size);
    }

    private void SaveLocation()
    {
        try { File.WriteAllText(_posFile, $"{Left},{Top}"); } catch { }
    }

    private void PersistNoteToDisk(string title, string html)
    {
        try
        {
            var json = JsonSerializer.Serialize(new Dictionary<string, string> { ["title"] = title, ["html"] = html });
            File.WriteAllText(_notesPersistFile, json);
        }
        catch { }
    }

    private HttpListener? _authListener;

    private async Task StartDriveAuthFlowAsync()
    {
        try { _authListener?.Stop(); _authListener?.Close(); } catch { }
        try
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();

            var listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            listener.Start();
            _authListener = listener;

            Process.Start(new ProcessStartInfo($"https://pawstureapp.vercel.app/drive#connect=1&app=1&cb={port}") { UseShellExecute = true });

            var ctx = await listener.GetContextAsync();
            var query = ctx.Request.Url?.Query ?? "";
            var token = "";
            var refresh = "";
            foreach (var part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var kv = part.Split('=', 2);
                if (kv.Length == 2 && kv[0] == "token") token = Uri.UnescapeDataString(kv[1]);
                else if (kv.Length == 2 && kv[0] == "refresh") refresh = Uri.UnescapeDataString(kv[1]);
            }
            var ok = !string.IsNullOrEmpty(token);
            if (ok)
            {
                SaveDriveAuth(token, refresh);
                BeginInvoke(() =>
                {
                    ShowPanel();
                    Activate();
                    RunJs($"window.pawstureDriveTokenReceived && window.pawstureDriveTokenReceived({JsonSerializer.Serialize(token)})");
                });
            }
            var html = ok
                ? "<!doctype html><html><head><meta charset='utf-8'><title>Pawsture Connected</title></head><body style='font-family:Segoe UI,sans-serif;text-align:center;padding:48px;color:#3d3030;background:#fcf8f5;'><h2>Connected to Pawsture</h2><p>Uploading your note automatically — you can close this tab.</p><script>setTimeout(function(){window.close();},450);</script></body></html>"
                : "<!doctype html><html><body style='font-family:Segoe UI,sans-serif;text-align:center;padding:48px;'><h2>Pawsture Auth</h2><p>Missing token — please try Connect Google Drive again.</p></body></html>";
            var bytes = Encoding.UTF8.GetBytes(html);
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentType = "text/html; charset=utf-8";
            ctx.Response.ContentLength64 = bytes.Length;
            await ctx.Response.OutputStream.WriteAsync(bytes);
            ctx.Response.OutputStream.Close();
            listener.Stop();
            listener.Close();
        }
        catch
        {
            try { Process.Start(new ProcessStartInfo("https://pawstureapp.vercel.app/drive#connect=1&app=1") { UseShellExecute = true }); } catch { }
        }
    }

    private (string token, string refresh) LoadDriveAuth()
    {
        try
        {
            if (!File.Exists(_driveTokenFile)) return ("", "");
            var raw = File.ReadAllText(_driveTokenFile).Trim();
            if (raw.StartsWith("{"))
            {
                using var doc = JsonDocument.Parse(raw);
                var t = doc.RootElement.TryGetProperty("token", out var te) ? te.GetString() ?? "" : "";
                var r = doc.RootElement.TryGetProperty("refresh", out var re) ? re.GetString() ?? "" : "";
                return (t, r);
            }
            return (raw, "");
        }
        catch { return ("", ""); }
    }

    private void SaveDriveAuth(string token, string? refresh = null)
    {
        try
        {
            var existing = LoadDriveAuth().refresh;
            var finalRef = !string.IsNullOrEmpty(refresh) ? refresh : existing;
            var json = JsonSerializer.Serialize(new Dictionary<string, string> { ["token"] = token, ["refresh"] = finalRef });
            File.WriteAllText(_driveTokenFile, json);
        }
        catch { }
    }

    private async Task<string?> RefreshDriveTokenAsync()
    {
        var (_, refresh) = LoadDriveAuth();
        if (string.IsNullOrEmpty(refresh)) return null;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, "https://pawstureapp.vercel.app/api/drive-token");
            req.Content = new StringContent(JsonSerializer.Serialize(new Dictionary<string, string> { ["refresh_token"] = refresh }), Encoding.UTF8, "application/json");
            using var resp = await _http.SendAsync(req);
            if (!resp.IsSuccessStatusCode) return null;
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            var newTok = doc.RootElement.TryGetProperty("access_token", out var te) ? te.GetString() ?? "" : "";
            if (!string.IsNullOrEmpty(newTok)) { SaveDriveAuth(newTok, refresh); return newTok; }
        }
        catch { }
        return null;
    }

    private async Task DriveApiRequestAsync(string reqId, string urlStr, string method, string contentType, string bodyStr, string resourceKeys, bool retried = false)
    {
        try
        {
            var (token, refresh) = LoadDriveAuth();
            if (string.IsNullOrEmpty(token) && !retried && !string.IsNullOrEmpty(refresh))
            {
                token = await RefreshDriveTokenAsync() ?? "";
                retried = true;
            }
            if (string.IsNullOrEmpty(token) || string.IsNullOrEmpty(urlStr))
            {
                BeginInvoke(() => RunJs($"window.pawstureDriveResponse && window.pawstureDriveResponse({JsonSerializer.Serialize(reqId)}, 401, \"{{}}\")"));
                return;
            }
            using var req = new HttpRequestMessage(new HttpMethod(method), urlStr);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (!string.IsNullOrEmpty(resourceKeys))
                req.Headers.TryAddWithoutValidation("X-Goog-Drive-Resource-Keys", resourceKeys);
            if (!string.IsNullOrEmpty(bodyStr))
                req.Content = new StringContent(bodyStr, Encoding.UTF8, string.IsNullOrEmpty(contentType) ? "application/json" : contentType);

            using var resp = await _http.SendAsync(req);
            var status = (int)resp.StatusCode;
            if (status == 401 && !retried && !string.IsNullOrEmpty(refresh))
            {
                var refreshed = await RefreshDriveTokenAsync();
                if (!string.IsNullOrEmpty(refreshed))
                {
                    await DriveApiRequestAsync(reqId, urlStr, method, contentType, bodyStr, resourceKeys, true);
                    return;
                }
            }
            if (status == 401 && File.Exists(_driveTokenFile)) File.Delete(_driveTokenFile);
            var text = await resp.Content.ReadAsStringAsync();
            BeginInvoke(() => RunJs($"window.pawstureDriveResponse && window.pawstureDriveResponse({JsonSerializer.Serialize(reqId)}, {status}, {JsonSerializer.Serialize(text)})"));
        }
        catch
        {
            BeginInvoke(() => RunJs($"window.pawstureDriveResponse && window.pawstureDriveResponse({JsonSerializer.Serialize(reqId)}, 0, \"{{}}\")"));
        }
    }

    private string LoadNotesFolder()
    {
        try { return File.Exists(_notesDirFile) ? File.ReadAllText(_notesDirFile).Trim() : ""; }
        catch { return ""; }
    }

    private void PickNotesFolder()
    {
        using var dlg = new FolderBrowserDialog
        {
            Description = "Choose a Google Drive or local folder to save your Pawsture notes",
            UseDescriptionForTitle = true
        };
        if (dlg.ShowDialog(this) == DialogResult.OK && !string.IsNullOrWhiteSpace(dlg.SelectedPath))
        {
            try { File.WriteAllText(_notesDirFile, dlg.SelectedPath); } catch { }
            var name = Path.GetFileName(dlg.SelectedPath.TrimEnd('\\', '/'));
            RunJs($"window.pawstureSyncNative && window.pawstureSyncNative({{ notesFolderName: {JsonSerializer.Serialize(name)} }})");
        }
    }

    private void SaveNoteFile(string title, string htmlBody)
    {
        var folder = LoadNotesFolder();
        if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder))
        {
            PickNotesFolder();
            folder = LoadNotesFolder();
            if (string.IsNullOrEmpty(folder)) return;
        }
        var safeTitle = string.Concat(title.Trim().Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '-' : c));
        if (string.IsNullOrWhiteSpace(safeTitle)) safeTitle = "Pawsture-Note";
        var filename = $"{safeTitle}.doc";
        var dest = Path.Combine(folder, filename);
        var docHtml = $"<html xmlns:o=\"urn:schemas-microsoft-com:office:office\" xmlns:w=\"urn:schemas-microsoft-com:office:word\"><head><meta charset=\"utf-8\"><title>{safeTitle}</title><style>body{{font-family:Segoe UI,Arial,sans-serif;font-size:12pt;line-height:1.5;color:#231f20;}}</style></head><body><h2>{safeTitle}</h2>{htmlBody}</body></html>";
        try
        {
            File.WriteAllText(dest, docHtml);
            RunJs($"window.pawstureNoteSaved && window.pawstureNoteSaved({{ ok: true, filename: {JsonSerializer.Serialize(filename)} }})");
        }
        catch
        {
            RunJs("window.pawstureNoteSaved && window.pawstureNoteSaved({ ok: false })");
        }
    }

    private void CheckIdle()
    {
        if (!_isReady) return;
        var info = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
        if (!GetLastInputInfo(ref info)) return;
        var idleMs = unchecked((uint)Environment.TickCount - info.dwTime);
        var idleSec = idleMs / 1000.0;
        if (!_wasIdle && idleSec >= 180.0)
        {
            _wasIdle = true;
            RunJs("window.pawstureSetSystemIdle && window.pawstureSetSystemIdle(true)");
        }
        else if (_wasIdle && idleSec < 10.0)
        {
            _wasIdle = false;
            RunJs("window.pawstureSetSystemIdle && window.pawstureSetSystemIdle(false)");
        }
    }

    private static bool IsLaunchAtLoginEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, false);
        return key?.GetValue(AppRunName) is string;
    }

    private static void SetLaunchAtLogin(bool enabled)
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, true);
        if (key == null) return;
        if (enabled)
        {
            var exe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe)) key.SetValue(AppRunName, $"\"{exe}\"");
        }
        else
        {
            key.DeleteValue(AppRunName, false);
        }
    }

    private void RunJs(string script)
    {
        if (!_isReady || _webView.CoreWebView2 == null) return;
        try { _ = _webView.CoreWebView2.ExecuteScriptAsync(script); } catch { }
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_NCHITTEST && _isResizable)
        {
            var pt = PointToClient(Cursor.Position);
            const int edge = 10;
            bool left = pt.X <= edge, right = pt.X >= Width - edge;
            bool top = pt.Y <= edge, bottom = pt.Y >= Height - edge;
            if (top && left) { m.Result = (IntPtr)HTTOPLEFT; return; }
            if (top && right) { m.Result = (IntPtr)HTTOPRIGHT; return; }
            if (bottom && left) { m.Result = (IntPtr)HTBOTTOMLEFT; return; }
            if (bottom && right) { m.Result = (IntPtr)HTBOTTOMRIGHT; return; }
            if (left) { m.Result = (IntPtr)HTLEFT; return; }
            if (right) { m.Result = (IntPtr)HTRIGHT; return; }
            if (top) { m.Result = (IntPtr)HTTOP; return; }
            if (bottom) { m.Result = (IntPtr)HTBOTTOM; return; }
        }
        base.WndProc(ref m);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _idleTimer.Stop();
        _trayIcon.Visible = false;
        _trayIcon.Dispose();
        base.OnFormClosed(e);
    }
}
