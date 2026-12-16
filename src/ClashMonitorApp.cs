using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("Clash 实时分流监控台")]
[assembly: AssemblyDescription("独立运行的 Clash Verge / Mihomo 实时分流监控桌面应用")]
[assembly: AssemblyProduct("ClashMonitor")]
[assembly: AssemblyVersion("1.2.0.0")]
[assembly: AssemblyFileVersion("1.2.0.0")]

public static class AppLogger
{
    private static readonly object _lock = new object();
    private const long MaxLogBytes = 1024 * 1024; // 1 MB

    public static string LogPath
    {
        get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "monitor.log"); }
    }

    public static void Log(string msg)
    {
        try
        {
            lock (_lock)
            {
                string logPath = LogPath;
                if (File.Exists(logPath))
                {
                    FileInfo fi = new FileInfo(logPath);
                    if (fi.Length > MaxLogBytes)
                    {
                        string bakPath = logPath + ".old";
                        if (File.Exists(bakPath)) File.Delete(bakPath);
                        File.Move(logPath, bakPath);
                    }
                }
                string line = string.Format("[{0}] {1}{2}", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"), msg, Environment.NewLine);
                File.AppendAllText(logPath, line, Encoding.UTF8);
            }
        }
        catch { }
    }
}

public static class StartupHelper
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "ClashMonitor";

    public static bool IsAutoStartEnabled()
    {
        try
        {
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKeyPath, false))
            {
                if (key == null) return false;
                object val = key.GetValue(ValueName);
                return val != null && !string.IsNullOrEmpty(val.ToString());
            }
        }
        catch
        {
            return false;
        }
    }

    public static void SetAutoStart(bool enable)
    {
        using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKeyPath, true))
        {
            if (key == null) return;
            if (enable)
            {
                string exePath = Application.ExecutablePath;
                key.SetValue(ValueName, string.Format("\"{0}\" --autostart", exePath));
            }
            else
            {
                if (key.GetValue(ValueName) != null)
                {
                    key.DeleteValue(ValueName, false);
                }
            }
        }
    }
}

public class TrayAppContext : ApplicationContext
{
    private readonly int _port;
    private readonly string _preferredScriptName;
    private readonly string _baseDir;
    private readonly string _webRoot;
    private readonly string _clashDir;
    private ClashMonitorServer _server;
    private NotifyIcon _trayIcon;
    private ContextMenuStrip _trayMenu;
    private Font _boldMenuFont;
    private ToolStripMenuItem _autoStartItem;

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern bool DestroyIcon(IntPtr handle);

    public TrayAppContext(int port, string preferredScriptName, bool openBrowserOnStart)
    {
        _port = port;
        _preferredScriptName = preferredScriptName ?? "";
        _baseDir = AppDomain.CurrentDomain.BaseDirectory;
        _webRoot = Path.Combine(_baseDir, "web");
        _clashDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "io.github.clash-verge-rev.clash-verge-rev");

        InitTrayIcon();
        StartServer();

        if (openBrowserOnStart)
        {
            OpenDashboard();
        }
    }

    private Icon LoadOrCreateIcon()
    {
        try
        {
            string icoPath = Path.Combine(_baseDir, "app.ico");
            if (File.Exists(icoPath))
            {
                return new Icon(icoPath);
            }
        }
        catch { }

        using (Bitmap bmp = new Bitmap(32, 32))
        using (Graphics g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using (SolidBrush bg = new SolidBrush(Color.FromArgb(217, 119, 87)))
            {
                g.FillEllipse(bg, 1, 1, 30, 30);
            }
            using (Pen pen = new Pen(Color.White, 2.2f))
            {
                pen.LineJoin = LineJoin.Round;
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                g.DrawPolygon(pen, new PointF[] {
                    new PointF(16, 7),
                    new PointF(24, 11.5f),
                    new PointF(16, 16),
                    new PointF(8, 11.5f)
                });
                g.DrawLines(pen, new PointF[] {
                    new PointF(8, 16.5f),
                    new PointF(16, 21),
                    new PointF(24, 16.5f)
                });
                g.DrawLines(pen, new PointF[] {
                    new PointF(8, 21.5f),
                    new PointF(16, 25.5f),
                    new PointF(24, 21.5f)
                });
            }
            IntPtr hIcon = bmp.GetHicon();
            try
            {
                return (Icon)Icon.FromHandle(hIcon).Clone();
            }
            finally
            {
                DestroyIcon(hIcon);
            }
        }
    }

    private void InitTrayIcon()
    {
        _trayMenu = new ContextMenuStrip();

        ToolStripMenuItem openItem = new ToolStripMenuItem(string.Format("打开监控台 (127.0.0.1:{0})", _port));
        _boldMenuFont = new Font(openItem.Font, FontStyle.Bold);
        openItem.Font = _boldMenuFont;
        openItem.Click += delegate { OpenDashboard(); };

        _autoStartItem = new ToolStripMenuItem("开机自动启动");
        _autoStartItem.CheckOnClick = false;
        _autoStartItem.Checked = StartupHelper.IsAutoStartEnabled();
        _autoStartItem.Click += delegate { ToggleAutoStart(); };

        ToolStripMenuItem openDirItem = new ToolStripMenuItem("打开安装目录");
        openDirItem.Click += delegate
        {
            try { Process.Start("explorer.exe", _baseDir); } catch { }
        };

        ToolStripMenuItem openLogItem = new ToolStripMenuItem("查看运行日志");
        openLogItem.Click += delegate
        {
            try
            {
                if (!File.Exists(AppLogger.LogPath)) AppLogger.Log("Log file created.");
                Process.Start("notepad.exe", AppLogger.LogPath);
            }
            catch { }
        };

        ToolStripMenuItem restartItem = new ToolStripMenuItem("重启监控服务");
        restartItem.Click += delegate { RestartServer(); };

        ToolStripMenuItem exitItem = new ToolStripMenuItem("退出 Clash 监控");
        exitItem.Click += delegate { ExitApp(); };

        _trayMenu.Items.Add(openItem);
        _trayMenu.Items.Add(new ToolStripSeparator());
        _trayMenu.Items.Add(_autoStartItem);
        _trayMenu.Items.Add(openDirItem);
        _trayMenu.Items.Add(openLogItem);
        _trayMenu.Items.Add(restartItem);
        _trayMenu.Items.Add(new ToolStripSeparator());
        _trayMenu.Items.Add(exitItem);

        _trayIcon = new NotifyIcon();
        _trayIcon.Icon = LoadOrCreateIcon();
        _trayIcon.Text = string.Format("Clash 实时分流监控台 (:{0})", _port);
        _trayIcon.ContextMenuStrip = _trayMenu;
        _trayIcon.Visible = true;
        _trayIcon.DoubleClick += delegate { OpenDashboard(); };
    }

    private void StartServer()
    {
        try
        {
            _server = new ClashMonitorServer(_port, _webRoot, _clashDir, _preferredScriptName, AppLogger.Log);
            _server.StartBackground();
            AppLogger.Log("Server started on http://127.0.0.1:" + _port + "/ (script: " + _server.ResolveScriptPath() + ")");
        }
        catch (Exception ex)
        {
            AppLogger.Log("StartServer error: " + ex.Message);
            MessageBox.Show(
                "启动监控服务失败（端口 " + _port + " 可能已被占用）：\n" + ex.Message,
                "Clash 监控台",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error
            );
        }
    }

    private void RestartServer()
    {
        try
        {
            if (_server != null) _server.Stop();
            StartServer();
            _trayIcon.ShowBalloonTip(2000, "Clash 监控台", "监控服务已重启运行", ToolTipIcon.Info);
        }
        catch (Exception ex)
        {
            AppLogger.Log("RestartServer error: " + ex.Message);
        }
    }

    private void ToggleAutoStart()
    {
        try
        {
            bool next = !_autoStartItem.Checked;
            StartupHelper.SetAutoStart(next);
            _autoStartItem.Checked = StartupHelper.IsAutoStartEnabled();
            _trayIcon.ShowBalloonTip(
                2000,
                "Clash 监控台",
                _autoStartItem.Checked ? "已开启开机自动启动" : "已关闭开机自动启动",
                ToolTipIcon.Info
            );
        }
        catch (Exception ex)
        {
            MessageBox.Show("修改开机自启失败：\n" + ex.Message, "Clash 监控台", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void OpenDashboard()
    {
        try
        {
            Process.Start(string.Format("http://127.0.0.1:{0}/", _port));
        }
        catch (Exception ex)
        {
            AppLogger.Log("OpenDashboard error: " + ex.Message);
        }
    }

    private void ExitApp()
    {
        try
        {
            if (_server != null) _server.Stop();
        }
        catch { }

        if (_trayIcon != null)
        {
            _trayIcon.Visible = false;
            Icon ic = _trayIcon.Icon;
            _trayIcon.Dispose();
            if (ic != null) ic.Dispose();
        }
        if (_trayMenu != null)
        {
            _trayMenu.Dispose();
        }
        if (_boldMenuFont != null)
        {
            _boldMenuFont.Dispose();
        }
        AppLogger.Log("Application exited.");
        ExitThread();
    }
}

public static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        int port = 17890;
        string scriptName = "";
        bool isAutoStart = false;
        bool noBrowser = false;

        if (args != null)
        {
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (a.Equals("--autostart", StringComparison.OrdinalIgnoreCase))
                {
                    isAutoStart = true;
                }
                else if (a.Equals("--no-browser", StringComparison.OrdinalIgnoreCase))
                {
                    noBrowser = true;
                }
                else if (a.Equals("--port", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    int p;
                    if (int.TryParse(args[i + 1], out p) && p > 0 && p < 65536) port = p;
                    i++;
                }
                else if (a.Equals("--script", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    scriptName = args[i + 1];
                    i++;
                }
            }
        }

        bool createdNew;
        using (Mutex mutex = new Mutex(true, "Local\\ClashMonitorTrayApp_" + port, out createdNew))
        {
            if (!createdNew)
            {
                // 已在后台运行：手动点击时直接打开监控网页
                if (!isAutoStart && !noBrowser)
                {
                    try { Process.Start(string.Format("http://127.0.0.1:{0}/", port)); } catch { }
                }
                return;
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new TrayAppContext(port, scriptName, !isAutoStart && !noBrowser));
        }
    }
}
