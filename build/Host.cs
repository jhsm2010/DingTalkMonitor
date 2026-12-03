using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using System.Web.Script.Serialization;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

static class Program
{
    const string AppTitle = "钉钉消息监测";
    const string Version = "1.4.3";
    const string GuardTaskName = "DingTalkMonitorGuard";
    const string BootTaskName = "DingTalkMonitorBoot";
    const string HostMutexName = "Global\\DingTalkMonitorHost";

    static string baseDir;
    static string scriptDir;
    static string hostLog;
    static Mutex appMutex;
    static EventWaitHandle showEvent;
    static bool stopping;
    static Process childProc;

    static NotifyIcon tray;
    static Form mainForm;
    static WebView2 webView;
    static bool uiReady;
    static string pendingLoginCode;
    static string pendingLoginUrl;
    static Process loginProc;
    static string loginBuffer = "";
    static string lastAuthJson = "";
    static string lastLoginState = "";

    static System.Threading.Timer authTimer;

    // ---------- entry ----------
    [STAThread]
    static void Main(string[] args)
    {
        AppDomain.CurrentDomain.AssemblyResolve += ResolveManaged;

        baseDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DingTalkMonitor");
        scriptDir = Path.Combine(baseDir, "scripts");
        try { ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072; }
        catch { }
        hostLog = Path.Combine(baseDir, "host.log");

        try { Directory.CreateDirectory(baseDir); Directory.CreateDirectory(scriptDir); } catch { }

        if (args.Length > 0 && args[0].ToLower() == "stop") { StopHost(); return; }

        // Boot mode: the machine has started but nobody has logged in yet, so there is no desktop
        // to draw a window on. Watch, download and print in the background, then step aside the
        // moment the tray app appears in a real session.
        if (args.Length > 0 && args[0].ToLower() == "headless") { RunHeadless(args); return; }

        bool created;
        appMutex = new Mutex(true, HostMutexName, out created);
        if (!created)
        {
            // Another copy is alive: ask it to show its window, then leave.
            try
            {
                EventWaitHandle ev = EventWaitHandle.OpenExisting("DingTalkMonitorShow");
                ev.Set();
            }
            catch { }
            return;
        }

        showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, "DingTalkMonitorShow");
        Thread showWatcher = new Thread(delegate()
        {
            while (true)
            {
                showEvent.WaitOne();
                if (stopping) break;
                try
                {
                    if (mainForm != null) mainForm.BeginInvoke((MethodInvoker)delegate { ShowMain(); });
                }
                catch { }
            }
        });
        showWatcher.IsBackground = true;
        showWatcher.Start();

        InitEnvironment();

        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += delegate(object s, ThreadExceptionEventArgs e)
        {
            Log("ui exception: " + e.Exception.GetType().Name + " " + e.Exception.Message + "\r\n" + e.Exception.StackTrace);
        };
        AppDomain.CurrentDomain.UnhandledException += delegate(object s, UnhandledExceptionEventArgs e)
        {
            Exception ex = e.ExceptionObject as Exception;
            Log("fatal: " + (ex == null ? "?" : ex.GetType().Name + " " + ex.Message + "\r\n" + ex.StackTrace));
        };

        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        try { BuildShell(); }
        catch (Exception ex) { Log("build shell failed: " + ex.GetType().Name + " " + ex.Message + "\r\n" + ex.StackTrace); }

        Thread authLoop = new Thread(AuthWatchLoop);
        authLoop.IsBackground = true;
        authLoop.Start();
        StartAutoTargetsTimer();

        bool startHidden = args.Length > 0 && args[0].ToLower() == "hidden";
        if (startHidden)
        {
            mainForm.ShowInTaskbar = false;
            mainForm.WindowState = FormWindowState.Minimized;
        }
        uiReady = true;

        Application.Run(mainForm);
    }

    static Assembly ResolveManaged(object sender, ResolveEventArgs args)
    {
        string name = new AssemblyName(args.Name).Name;
        if (name != "Microsoft.Web.WebView2.Core" && name != "Microsoft.Web.WebView2.WinForms") return null;
        string dir = string.IsNullOrEmpty(baseDir)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DingTalkMonitor", "bin")
            : Path.Combine(baseDir, "bin");
        string file = Path.Combine(dir, name + ".dll");
        if (File.Exists(file)) return Assembly.LoadFrom(file);
        return null;
    }

    static byte[] ReadResource(string name)
    {
        Assembly asm = Assembly.GetExecutingAssembly();
        using (Stream s = asm.GetManifestResourceStream(name))
        {
            if (s == null) return null;
            byte[] buf = new byte[s.Length];
            s.Read(buf, 0, buf.Length);
            return buf;
        }
    }

    // ---------- setup ----------
    static void InitEnvironment() { InitEnvironment(true); }

    static void InitEnvironment(bool withUi)
    {
        string uiDir = Path.Combine(baseDir, "ui");
        Directory.CreateDirectory(uiDir);
        Directory.CreateDirectory(Path.Combine(baseDir, "bin"));
        Directory.CreateDirectory(Path.Combine(baseDir, "downloads"));

        string uiFile = Path.Combine(uiDir, "index.html");
        byte[] ui = ReadResource("ui.html");
        if (ui != null) File.WriteAllBytes(uiFile, ui);

        string[] scripts = { "monitor.ps1", "print-pdf.ps1", "print-image.ps1", "print-office.ps1", "sync-targets.ps1" };
        foreach (string s in scripts)
        {
            byte[] raw = ReadResource(s);
            if (raw != null) File.WriteAllBytes(Path.Combine(scriptDir, s), raw);
        }

        byte[] dwsBytes = ReadResource("dws.exe");
        if (dwsBytes != null)
        {
            string dwsPath = Path.Combine(baseDir, "bin", "dws.exe");
            bool need = true;
            try
            {
                if (File.Exists(dwsPath) && new FileInfo(dwsPath).Length == dwsBytes.Length) need = false;
            }
            catch { }
            if (need) { try { File.WriteAllBytes(dwsPath, dwsBytes); } catch { } }
        }

        byte[] coreDll = ReadResource("Microsoft.Web.WebView2.Core.dll");
        if (coreDll != null) { try { File.WriteAllBytes(Path.Combine(baseDir, "bin", "Microsoft.Web.WebView2.Core.dll"), coreDll); } catch { } }
        byte[] winDll = ReadResource("Microsoft.Web.WebView2.WinForms.dll");
        if (winDll != null) { try { File.WriteAllBytes(Path.Combine(baseDir, "bin", "Microsoft.Web.WebView2.WinForms.dll"), winDll); } catch { } }

        string loader = Path.Combine(baseDir, "bin", "WebView2Loader.dll");
        byte[] ld = ReadResource("WebView2Loader.dll");
        if (ld != null) { try { File.WriteAllBytes(loader, ld); } catch { } }
        if (withUi)
        {
            // WebView2 cannot come up without an interactive desktop, so boot mode stops here.
            try { SetDllDirectory(Path.Combine(baseDir, "bin")); } catch { }
            try
            {
                IntPtr h = LoadLibrary(loader);
                Log("webview loader handle=" + h.ToInt64());
            }
            catch (Exception ex) { Log("load library failed: " + ex.Message); }

            try
            {
                Assembly.LoadFrom(Path.Combine(baseDir, "bin", "Microsoft.Web.WebView2.Core.dll"));
                Assembly.LoadFrom(Path.Combine(baseDir, "bin", "Microsoft.Web.WebView2.WinForms.dll"));
                Log("webview assemblies preloaded");
            }
            catch (Exception ex) { Log("webview preload failed: " + ex.Message); }
        }

        EnsureSettings();
        Log((withUi ? "host started, version " : "headless started, version ") + Version);
        if (withUi) StartChild();
    }

    // Boot mode: no window, no tray, no WebView2 - just keep the monitor child alive so files keep
    // being downloaded and printed while the PC sits at the logon screen. As soon as the tray app
    // starts in a user session it owns the work, so this one kills its child and exits rather than
    // double-printing.
    static Mutex headlessMutex;

    // A live boot instance holds this named mutex, so the tray app can tell the user whether the
    // background half is actually running right now.
    static bool HeadlessRunning
    {
        get
        {
            try { using (Mutex m = Mutex.OpenExisting("Global\\DingTalkMonitorHeadless")) { } return true; }
            catch { return false; }
        }
    }

    static void RunHeadless(string[] args)
    {
        // The boot task hands over both paths, because a task token may not resolve them itself.
        if (args.Length > 1 && Directory.Exists(args[1]))
        {
            baseDir = args[1];
            scriptDir = Path.Combine(baseDir, "scripts");
            hostLog = Path.Combine(baseDir, "host.log");
        }
        if (args.Length > 2 && Directory.Exists(args[2]))
        {
            try
            {
                Environment.SetEnvironmentVariable("USERPROFILE", args[2]);
                Environment.SetEnvironmentVariable("HOMEDRIVE", Path.GetPathRoot(args[2]).TrimEnd('\\'));
                Environment.SetEnvironmentVariable("HOMEPATH", args[2].Substring(Path.GetPathRoot(args[2]).Length - 1));
                Environment.SetEnvironmentVariable("APPDATA", Path.Combine(args[2], "AppData", "Roaming"));
                Environment.SetEnvironmentVariable("LOCALAPPDATA", Path.Combine(args[2], "AppData", "Local"));
            }
            catch (Exception ex) { Log("headless env: " + ex.Message); }
        }
        Log("headless pid=" + Process.GetCurrentProcess().Id + " session=" + Process.GetCurrentProcess().SessionId);
        bool createdHeadless;
        headlessMutex = new Mutex(true, "Global\\DingTalkMonitorHeadless", out createdHeadless);
        if (!createdHeadless) { Log("headless already running, exit"); return; }
        InitEnvironment(false);
        Thread exitWatch = new Thread(delegate()
        {
            while (true)
            {
                Thread.Sleep(10000);
                bool trayAlive = false;
                try
                {
                    using (Mutex m = Mutex.OpenExisting(HostMutexName)) { trayAlive = true; }
                }
                catch (WaitHandleCannotBeOpenedException) { }
                catch (Exception ex) { Log("headless watch: " + ex.Message); }

                if (trayAlive)
                {
                    Log("headless handing over to tray app");
                    try
                    {
                        // Only stop our own child: the tray app already started a fresh monitor,
                        // and killing every monitor.ps1 would take that one down too.
                        if (childProc != null && !childProc.HasExited) childProc.Kill();
                    }
                    catch { }
                    Environment.Exit(0);
                }
                try
                {
                    if (childProc == null || childProc.HasExited)
                    {
                        Log("headless child gone, restarting");
                        StartChild();
                    }
                }
                catch (Exception ex) { Log("headless restart: " + ex.Message); }
            }
        });
        exitWatch.IsBackground = true;
        exitWatch.Start();
        Thread.Sleep(Timeout.Infinite);
    }

    static void EnsureSettings()
    {
        string f = Path.Combine(scriptDir, "settings.json");
        if (File.Exists(f)) return;
        string json = "{\"printer\":\"\",\"printExt\":" + DefaultPrintExtJson() + ",\"targets\":[],\"theme\":\"auto\",\"minimizeToTray\":true,\"capabilities\":{\"messages\":true,\"files\":true,\"contacts\":true,\"calendar\":true,\"docs\":true,\"chats\":true}}";
        File.WriteAllText(f, json, new UTF8Encoding(false));
    }

    static string DefaultPrintExtJson()
    {
        string[] all = { ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".xlsm", ".ppt", ".pptx", ".wps", ".et", ".dps", ".rtf", ".csv", ".txt", ".jpg", ".jpeg", ".png", ".bmp", ".gif", ".tif", ".tiff", ".webp" };
        StringBuilder sb = new StringBuilder("[");
        for (int i = 0; i < all.Length; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append('"').Append(all[i]).Append('"');
        }
        return sb.Append(']').ToString();
    }

    static void Log(string msg)
    {
        try
        {
            File.AppendAllText(hostLog, "[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "] " + msg + "\r\n", new UTF8Encoding(false));
        }
        catch { }
    }

    // ---------- child process ----------
    static void StartChild()
    {
        try
        {
            string ps = Path.Combine(scriptDir, "monitor.ps1");
            if (!File.Exists(ps)) return;
            ProcessStartInfo psi = new ProcessStartInfo("powershell.exe",
                "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"" + ps + "\"");
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.WorkingDirectory = scriptDir;
            string path = Environment.GetEnvironmentVariable("PATH");
            psi.EnvironmentVariables["PATH"] = Path.Combine(baseDir, "bin") + ";" + path;
            Process p = Process.Start(psi);
            childProc = p;
            Log("monitor started, pid=" + p.Id);
        }
        catch (Exception ex) { Log("monitor start failed: " + ex.Message); }
    }

    static void StopChild()
    {
        try
        {
            ProcessStartInfo psi = new ProcessStartInfo("powershell.exe",
                "-NoProfile -ExecutionPolicy Bypass -Command \"Get-CimInstance Win32_Process -Filter \\\"Name='powershell.exe'\\\" | Where-Object { $_.CommandLine -like '*monitor.ps1*' } | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }\"");
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.WindowStyle = ProcessWindowStyle.Hidden;
            Process p = Process.Start(psi);
            p.WaitForExit(8000);
        }
        catch { }
    }

    static void RestartChild() { StopChild(); Thread.Sleep(600); StartChild(); }

    static void StopHost()
    {
        stopping = true;
        StopChild();
        try
        {
            EventWaitHandle ev = EventWaitHandle.OpenExisting("DingTalkMonitorShow");
            ev.Set();
        }
        catch { }
        Log("host stopped by command");
        Environment.Exit(0);
    }

    // ---------- window ----------
    static void BuildShell()
    {
        mainForm = new Form();
        mainForm.Text = AppTitle;
        mainForm.FormBorderStyle = FormBorderStyle.None;
        mainForm.StartPosition = FormStartPosition.CenterScreen;
        mainForm.Size = new Size(1180, 780);
        mainForm.MinimumSize = new Size(980, 640);
        mainForm.BackColor = Color.FromArgb(13, 16, 21);
        mainForm.Icon = LoadIcon();
        mainForm.ShowInTaskbar = true;

        webView = new WebView2();
        webView.Dock = DockStyle.Fill;
        webView.DefaultBackgroundColor = Color.FromArgb(13, 16, 21);
        mainForm.Controls.Add(webView);

        mainForm.FormClosing += delegate(object s, FormClosingEventArgs e)
        {
            if (!stopping && ReadBoolSetting("minimizeToTray", true))
            {
                e.Cancel = true;
                mainForm.Hide();
            }
        };

        webView.CoreWebView2InitializationCompleted += delegate(object s, CoreWebView2InitializationCompletedEventArgs e)
        {
            if (!e.IsSuccess)
            {
                Log("webview init failed: " + (e.InitializationException == null ? "?" : e.InitializationException.Message));
                return;
            }
            try
            {
                string uiDir = Path.Combine(baseDir, "ui");
                webView.CoreWebView2.SetVirtualHostNameToFolderMapping("app.local", uiDir, CoreWebView2HostResourceAccessKind.Allow);
                webView.CoreWebView2.Settings.AreDevToolsEnabled = false;
                webView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
                webView.CoreWebView2.Settings.IsStatusBarEnabled = false;
                webView.CoreWebView2.WebMessageReceived += OnWebMessage;
                webView.CoreWebView2.Navigate("https://app.local/index.html");
            }
            catch (Exception ex) { Log("webview setup failed: " + ex.Message); }
        };

        string userData = Path.Combine(baseDir, "webview2");
        try { Directory.CreateDirectory(userData); } catch { }
        mainForm.Load += delegate
        {
            Log("webview init requested");
            CoreWebView2Environment.CreateAsync(null, userData, null).ContinueWith(delegate(System.Threading.Tasks.Task<CoreWebView2Environment> t)
            {
                if (t.IsFaulted)
                {
                    Log("webview env failed: " + t.Exception.GetBaseException().Message);
                    return;
                }
                try
                {
                    mainForm.BeginInvoke((MethodInvoker)delegate
                    {
                        try
                        {
                            env = t.Result;
                            webView.EnsureCoreWebView2Async(t.Result);
                            Log("ensure webview called");
                        }
                        catch (Exception ex) { Log("ensure webview failed: " + ex.Message); }
                    });
                }
                catch (Exception ex) { Log("begininvoke failed: " + ex.Message); }
            });
        };

        BuildTray();

        authTimer = new System.Threading.Timer(delegate(object o)
        {
            try { PushAuthState(false); } catch { }
        }, null, 5000, 300000);
    }

    static Icon LoadIcon()
    {
        try { return Icon.ExtractAssociatedIcon(Application.ExecutablePath); }
        catch { return SystemIcons.Application; }
    }

    static void ShowMain()
    {
        if (mainForm == null) return;
        mainForm.Show();
        if (mainForm.WindowState == FormWindowState.Minimized) mainForm.WindowState = FormWindowState.Normal;
        mainForm.Activate();
        mainForm.BringToFront();
        uiReady = true;
        PushState();
    }

    static void BuildTray()
    {
        tray = new NotifyIcon();
        tray.Text = AppTitle;
        tray.Icon = LoadIcon();
        tray.Visible = true;
        ContextMenu menu = new ContextMenu();
        menu.MenuItems.Add("显示主界面", delegate { ShowMain(); });
        menu.MenuItems.Add("-");
        menu.MenuItems.Add("打开日志", delegate { OpenPath(LogFilePath()); });
        menu.MenuItems.Add("打开下载文件夹", delegate { OpenPath(Path.Combine(baseDir, "downloads")); });
        menu.MenuItems.Add("重启监测", delegate { RestartChild(); Notify("监测已重启"); });
        menu.MenuItems.Add("-");
        menu.MenuItems.Add("退出", delegate { stopping = true; StopChild(); tray.Visible = false; Application.Exit(); });
        tray.ContextMenu = menu;
        tray.DoubleClick += delegate { ShowMain(); };
        tray.BalloonTipClicked += delegate { ShowMain(); };
    }

    static void Notify(string text)
    {
        try
        {
            tray.ShowBalloonTip(3000, AppTitle, text, ToolTipIcon.Info);
        }
        catch { }
    }

    static void OpenPath(string path)
    {
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); } catch { }
    }

    // ---------- settings ----------
    static string SettingsPath() { return Path.Combine(scriptDir, "settings.json"); }

    // Per-account runtime log: watch-<slug>.log. Switching accounts switches the file, so one
    // account's conversation activity is never shown under another account.
    static string AccountSlug()
    {
        try
        {
            Dictionary<string, object> s = ReadSettings();
            string acct = s.ContainsKey("account") && s["account"] != null ? Convert.ToString(s["account"]) : "";
            StringBuilder sb = new StringBuilder();
            foreach (char ch in acct)
            {
                if (char.IsLetterOrDigit(ch) || ch == '_') sb.Append(ch);
                if (sb.Length >= 24) break;
            }
            return sb.ToString();
        }
        catch { return ""; }
    }

    static string LogFilePath()
    {
        string slug = AccountSlug();
        if (string.IsNullOrEmpty(slug)) return Path.Combine(scriptDir, "watch.log");
        return Path.Combine(scriptDir, "watch-" + slug + ".log");
    }

    static Dictionary<string, object> ReadSettings()
    {
        try
        {
            if (!File.Exists(SettingsPath())) return new Dictionary<string, object>();
            string json = File.ReadAllText(SettingsPath(), Encoding.UTF8);
            JavaScriptSerializer ser = new JavaScriptSerializer();
            ser.MaxJsonLength = 8 * 1024 * 1024;
            Dictionary<string, object> d = ser.Deserialize<Dictionary<string, object>>(json);
            return d ?? new Dictionary<string, object>();
        }
        catch { return new Dictionary<string, object>(); }
    }

    static bool ReadBoolSetting(string key, bool def)
    {
        Dictionary<string, object> s = ReadSettings();
        if (s.ContainsKey(key) && s[key] != null)
        {
            try { return Convert.ToBoolean(s[key]); }
            catch { }
        }
        return def;
    }

    static void WriteSettings(Dictionary<string, object> s)
    {
        JavaScriptSerializer ser = new JavaScriptSerializer();
        ser.MaxJsonLength = 8 * 1024 * 1024;
        File.WriteAllText(SettingsPath(), ser.Serialize(s), new UTF8Encoding(false));
    }

    static List<string> ReadPrintExt()
    {
        Dictionary<string, object> s = ReadSettings();
        List<string> list = new List<string>();
        if (s.ContainsKey("printExt") && s["printExt"] is System.Collections.ArrayList)
        {
            foreach (object o in (System.Collections.ArrayList)s["printExt"])
            {
                string v = o as string;
                if (!string.IsNullOrEmpty(v)) list.Add(v);
            }
        }
        if (list.Count == 0)
        {
            string[] all = { ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".xlsm", ".ppt", ".pptx", ".wps", ".et", ".dps", ".rtf", ".csv", ".txt", ".jpg", ".jpeg", ".png", ".bmp", ".gif", ".tif", ".tiff", ".webp" };
            list.AddRange(all);
        }
        return list;
    }

    static List<string> ReadDownloadExt()
    {
        List<string> list = ReadExtList("downloadExt");
        if (list.Count == 0)
        {
            string[] all = { ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".wps", ".et", ".dps", ".rtf", ".csv", ".txt", ".zip", ".rar", ".7z", ".jpg", ".jpeg", ".png", ".bmp", ".gif" };
            list.AddRange(all);
        }
        return list;
    }

    static List<string> ReadExtList(string key)
    {
        Dictionary<string, object> s = ReadSettings();
        List<string> list = new List<string>();
        if (s.ContainsKey(key) && s[key] is System.Collections.ArrayList)
        {
            foreach (object o in (System.Collections.ArrayList)s[key])
            {
                string v = o as string;
                if (!string.IsNullOrEmpty(v)) list.Add(v);
            }
        }
        return list;
    }

    static string DownloadDir()
    {
        Dictionary<string, object> s = ReadSettings();
        string dir = s.ContainsKey("downloadDir") && s["downloadDir"] != null ? Convert.ToString(s["downloadDir"]) : "";
        string dl = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        string ding = Path.Combine(dl, "DingTalk");
        if (string.IsNullOrEmpty(dir)) return ding;
        // Earlier builds saved straight into Downloads; move such a root under DingTalk so
        // every account stays collected in one folder.
        if (string.Equals(dir.TrimEnd('\\'), dl.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return ding;
        return dir;
    }

    // Windows app theme is stored per user; used so "follow system" matches what the OS actually shows.
    static bool SystemUsesDarkTheme()
    {
        try
        {
            using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", false))
            {
                if (k == null) return false;
                object v = k.GetValue("AppsUseLightTheme");
                if (v == null) return false;
                return Convert.ToInt32(v) == 0;
            }
        }
        catch { return false; }
    }

    // ---------- state push ----------
    static string PrinterName(string wanted)
    {
        if (!string.IsNullOrEmpty(wanted)) return wanted;
        // Windows cannot query the default printer without WMI here; leave it to the script.
        return "";
    }

    static List<Dictionary<string, object>> printersCache;
    static DateTime printersCacheAt = DateTime.MinValue;

    static List<Dictionary<string, object>> ReadPrinters()
    {
        // Printer names contain Chinese; without an explicit encoding the child process output is
        // decoded as ANSI and the JSON comes back unusable, which left the picker empty.
        if (printersCache != null && (DateTime.Now - printersCacheAt).TotalSeconds < 30) return printersCache;
        List<Dictionary<string, object>> list = new List<Dictionary<string, object>>();
        string tmp = Path.Combine(Path.GetTempPath(), "dtm-printers-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            // Pipe decoding of Chinese text is unreliable across console code pages, so the child
            // process writes UTF-8 to a temp file and we read it back explicitly.
            ProcessStartInfo psi = new ProcessStartInfo("powershell.exe",
                "-NoProfile -Command \"Get-CimInstance Win32_Printer | Select-Object Name,Default | ConvertTo-Json -Depth 3 | Out-File -LiteralPath '" + tmp + "' -Encoding UTF8\"");
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            Process p = Process.Start(psi);
            p.StandardOutput.ReadToEnd();
            p.WaitForExit(15000);
            string outp = File.Exists(tmp) ? File.ReadAllText(tmp, new UTF8Encoding(false)) : "";
            if (!string.IsNullOrWhiteSpace(outp))
            {
                int st = outp.IndexOf('[');
                if (st < 0) st = outp.IndexOf('{');
                int ed = outp.LastIndexOf(']');
                if (ed < 0) ed = outp.LastIndexOf('}');
                if (st >= 0 && ed > st) outp = outp.Substring(st, ed - st + 1);
                JavaScriptSerializer ser = new JavaScriptSerializer();
                object parsed = ser.DeserializeObject(outp);
                // JavaScriptSerializer returns object[], not ArrayList - that mismatch was why the
                // printer picker stayed empty even though the JSON itself was fine.
                System.Collections.IEnumerable arr = parsed as System.Collections.IEnumerable;
                if (arr != null && !(parsed is string) && !(parsed is Dictionary<string, object>))
                {
                    foreach (object o in arr)
                    {
                        Dictionary<string, object> d = o as Dictionary<string, object>;
                        if (d == null) continue;
                        Dictionary<string, object> item = new Dictionary<string, object>();
                        item["name"] = d.ContainsKey("Name") ? d["Name"] : "";
                        item["default"] = d.ContainsKey("Default") && d["Default"] != null && Convert.ToBoolean(d["Default"]);
                        if (!string.IsNullOrEmpty(Convert.ToString(item["name"]))) list.Add(item);
                    }
                }
                else
                {
                    Dictionary<string, object> d = parsed as Dictionary<string, object>;
                    if (d != null)
                    {
                        Dictionary<string, object> item = new Dictionary<string, object>();
                        item["name"] = d.ContainsKey("Name") ? d["Name"] : "";
                        item["default"] = d.ContainsKey("Default") && d["Default"] != null && Convert.ToBoolean(d["Default"]);
                        if (!string.IsNullOrEmpty(Convert.ToString(item["name"]))) list.Add(item);
                    }
                }
            }
        }
        catch (Exception ex) { Log("read printers failed: " + ex.Message); }
        try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        printersCache = list;
        printersCacheAt = DateTime.Now;
        Log("printers=" + list.Count + " default=" + SystemDefaultPrinter());
        return list;
    }

    static string SystemDefaultPrinter()
    {
        string tmp = Path.Combine(Path.GetTempPath(), "dtm-defprn-" + Guid.NewGuid().ToString("N") + ".txt");
        try
        {
            ProcessStartInfo psi = new ProcessStartInfo("powershell.exe",
                "-NoProfile -Command \"(Get-CimInstance Win32_Printer | Where-Object { $_.Default -eq $true } | Select-Object -First 1).Name | Out-File -LiteralPath '" + tmp + "' -Encoding UTF8\"");
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            Process p = Process.Start(psi);
            p.StandardOutput.ReadToEnd();
            p.WaitForExit(10000);
            string o = File.Exists(tmp) ? File.ReadAllText(tmp, new UTF8Encoding(false)).Trim() : "";
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            return o;
        }
        catch { return ""; }
    }

    static Dictionary<string, object> BuildState()
    {
        Dictionary<string, object> st = new Dictionary<string, object>();
        Dictionary<string, object> s = ReadSettings();
        st["version"] = Version;
        st["theme"] = s.ContainsKey("theme") && s["theme"] != null ? s["theme"] : "auto";
        st["minimizeToTray"] = s.ContainsKey("minimizeToTray") && s["minimizeToTray"] != null ? s["minimizeToTray"] : true;
        st["printer"] = s.ContainsKey("printer") && s["printer"] != null ? s["printer"] : "";
        st["printExt"] = ReadPrintExt();
        st["downloadExt"] = ReadDownloadExt();
        st["downloadDir"] = DownloadDir();
        int pollSec = 10;
        if (s.ContainsKey("pollSeconds") && s["pollSeconds"] != null)
        {
            try { pollSec = Convert.ToInt32(s["pollSeconds"]); } catch { pollSec = 10; }
        }
        if (pollSec < 5) pollSec = 5;
        if (pollSec > 600) pollSec = 600;
        st["pollSeconds"] = pollSec;
        st["account"] = s.ContainsKey("account") && s["account"] != null ? s["account"] : "";
        st["systemDark"] = SystemUsesDarkTheme();
        st["lastView"] = s.ContainsKey("lastView") && s["lastView"] != null ? Convert.ToString(s["lastView"]) : "";
        st["showTargetsNav"] = !s.ContainsKey("showTargetsNav") || s["showTargetsNav"] == null ? false : Convert.ToBoolean(s["showTargetsNav"]);
        st["printers"] = ReadPrinters();
        st["systemDefault"] = SystemDefaultPrinter();
        st["autostart"] = IsAutoStartEnabled();
        Dictionary<string, object> guard = new Dictionary<string, object>();
        guard["installed"] = GuardTaskExists();
        st["guard"] = guard;
        Dictionary<string, object> boot = new Dictionary<string, object>();
        boot["installed"] = BootTaskExists();
        boot["running"] = HeadlessRunning;
        st["boot"] = boot;
        st["auth"] = ReadAuthState();

        List<object> targets = new List<object>();
        int monitored = 0, total = 0;
        StringBuilder names = new StringBuilder();
        if (s.ContainsKey("targets") && s["targets"] is System.Collections.ArrayList)
        {
            foreach (object o in (System.Collections.ArrayList)s["targets"])
            {
                Dictionary<string, object> t = o as Dictionary<string, object>;
                if (t == null) continue;
                total++;
                bool mon = t.ContainsKey("monitor") && Convert.ToBoolean(t["monitor"]);
                if (mon)
                {
                    monitored++;
                    if (names.Length < 40) names.Append(t.ContainsKey("name") ? t["name"] + " " : "");
                }
                targets.Add(t);
            }
        }
        st["targets"] = targets;
        st["capabilities"] = ReadCapabilities(s);

        Dictionary<string, object> stats = new Dictionary<string, object>();
        stats["monitored"] = monitored;
        stats["total"] = total;
        stats["targetNames"] = names.ToString().Trim();
        int prints = 0, popups = 0, downloads = 0;
        try
        {
            string logFile = LogFilePath();
            if (File.Exists(logFile))
            {
                string today = DateTime.Now.ToString("yyyy-MM-dd");
                string[] lines = File.ReadAllLines(logFile, Encoding.UTF8);
                for (int i = Math.Max(0, lines.Length - 4000); i < lines.Length; i++)
                {
                    if (lines[i].IndexOf(today, StringComparison.Ordinal) < 0) continue;
                    if (lines[i].IndexOf("] DOWNLOAD ", StringComparison.OrdinalIgnoreCase) >= 0) downloads++;
                    else if (lines[i].IndexOf("] PRINT ", StringComparison.OrdinalIgnoreCase) >= 0) prints++;
                    else if (lines[i].IndexOf("新消息", StringComparison.Ordinal) >= 0) popups++;
                }
            }
        }
        catch { }
        stats["prints"] = prints;
        stats["downloads"] = downloads;
        stats["popups"] = popups;
        st["stats"] = stats;
        return st;
    }

    static List<object> ReadCapabilities(Dictionary<string, object> s)
    {
        // key, name, description, permission scope, page affected by the switch
        string[,] defs = {
            {"messages","消息读取","读取所勾选单聊与群聊的新消息，用于桌面提醒、自动打印和下载触发","chat:message:read","popup"},
            {"files","文件下载","下载会话中收到的文件，按「账户 / 组织 / 会话 / 日期」归档到本机","drive:file:download","download"},
            {"chats","群聊信息","读取群列表、群成员与群人数，用于监测对象列表","chat:group:read","targets"},
            {"contacts","通讯录","查询组织成员、部门与人员关系，用于显示发送人","contact:user:read",""},
            {"calendar","日程","读取日程与闲忙信息，供日程提醒使用","calendar:event:read",""},
            {"docs","云盘与文档","访问钉钉文档、知识库与钉盘目录，用于抓取共享文件","storage:file:read",""}
        };
        Dictionary<string, object> caps = null;
        if (s.ContainsKey("capabilities")) caps = s["capabilities"] as Dictionary<string, object>;
        List<object> list = new List<object>();
        for (int i = 0; i < defs.GetLength(0); i++)
        {
            Dictionary<string, object> item = new Dictionary<string, object>();
            item["key"] = defs[i, 0];
            item["name"] = defs[i, 1];
            item["desc"] = defs[i, 2];
            item["perm"] = defs[i, 3];
            item["affects"] = defs[i, 4];
            bool val = true;
            if (caps != null && caps.ContainsKey(defs[i, 0]) && caps[defs[i, 0]] != null)
            {
                try { val = Convert.ToBoolean(caps[defs[i, 0]]); }
                catch { }
            }
            item["enabled"] = val;
            list.Add(item);
        }
        return list;
    }

    static void PushState()
    {
        if (webView == null) return;
        try
        {
            Dictionary<string, object> msg = new Dictionary<string, object>();
            msg["type"] = "state";
            msg["payload"] = BuildState();
            JavaScriptSerializer ser = new JavaScriptSerializer();
            ser.MaxJsonLength = 16 * 1024 * 1024;
            SendRaw(ser.Serialize(msg));
        }
        catch (Exception ex) { Log("push state failed: " + ex.Message); }
    }

    // WebView2 messages may only be posted from the UI thread; marshal when needed.
    static void SendRaw(string json)
    {
        if (mainForm != null && mainForm.IsHandleCreated && mainForm.InvokeRequired)
        {
            try
            {
                mainForm.BeginInvoke((MethodInvoker)delegate
                {
                    try { if (webView != null && webView.CoreWebView2 != null) webView.CoreWebView2.PostWebMessageAsJson(json); }
                    catch { }
                });
                return;
            }
            catch { }
        }
        if (webView != null && webView.CoreWebView2 != null) webView.CoreWebView2.PostWebMessageAsJson(json);
    }

    static void Push(object payload)
    {
        if (webView == null) return;
        try
        {
            JavaScriptSerializer ser = new JavaScriptSerializer();
            ser.MaxJsonLength = 16 * 1024 * 1024;
            SendRaw(ser.Serialize(payload));
        }
        catch { }
    }

    static void Toast(string text, bool error)
    {
        Dictionary<string, object> payload = new Dictionary<string, object>();
        payload["type"] = "toast";
        Dictionary<string, object> d = new Dictionary<string, object>();
        d["text"] = text;
        d["error"] = error;
        payload["payload"] = d;
        Push(payload);
    }

    // ---------- web messages ----------
    static void OnWebMessage(object sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            string json = e.WebMessageAsJson;
            JavaScriptSerializer ser = new JavaScriptSerializer();
            ser.MaxJsonLength = 16 * 1024 * 1024;
            Dictionary<string, object> msg = ser.Deserialize<Dictionary<string, object>>(json);
            if (msg == null || !msg.ContainsKey("cmd")) return;
            string cmd = Convert.ToString(msg["cmd"]);
            Log("ui cmd=" + cmd);

            switch (cmd)
            {
                case "ready":
                    PushState();
                    break;
                case "saveSettings":
                    SaveFromUi(msg);
                    break;
                case "themeChanged":
                    if (msg.ContainsKey("theme")) { Dictionary<string, object> s0 = ReadSettings(); s0["theme"] = msg["theme"]; WriteSettings(s0); }
                    break;
                case "viewChanged":
                    if (msg.ContainsKey("view"))
                    {
                        Dictionary<string, object> s1 = ReadSettings();
                        s1["lastView"] = msg["view"];
                        WriteSettings(s1);
                    }
                    break;
                case "setAutostart":
                    if (msg.ContainsKey("value"))
                    {
                        bool v = Convert.ToBoolean(msg["value"]);
                        SetAutoStart(v);
                        PushState();
                    }
                    break;
                case "guardInstall":
                    ThreadPool.QueueUserWorkItem(delegate
                    {
                        bool ok = InstallGuardTask();
                        if (mainForm != null) mainForm.BeginInvoke((MethodInvoker)delegate
                        {
                            PushState();
                            Toast(ok ? "守护任务已安装" : "安装失败，请确认系统授权窗口已点「是」", !ok);
                        });
                    });
                    break;
                case "guardRemove":
                    ThreadPool.QueueUserWorkItem(delegate
                    {
                        bool ok = RemoveGuardTask();
                        if (mainForm != null) mainForm.BeginInvoke((MethodInvoker)delegate
                        {
                            PushState();
                            Toast(ok ? "守护任务已卸载" : "卸载失败，请确认系统授权窗口已点「是」", !ok);
                        });
                    });
                    break;
                case "bootInstall":
                    ThreadPool.QueueUserWorkItem(delegate
                    {
                        bool ok = InstallBootTask();
                        if (mainForm != null) mainForm.BeginInvoke((MethodInvoker)delegate
                        {
                            PushState();
                            Toast(ok ? "已设置开机即运行（不登录也会监测）" : "安装失败，请确认系统授权窗口已点「是」", !ok);
                        });
                    });
                    break;
                case "bootRemove":
                    ThreadPool.QueueUserWorkItem(delegate
                    {
                        bool ok = RemoveBootTask();
                        if (mainForm != null) mainForm.BeginInvoke((MethodInvoker)delegate
                        {
                            PushState();
                            Toast(ok ? "已取消开机即运行" : "卸载失败，请确认系统授权窗口已点「是」", !ok);
                        });
                    });
                    break;
                case "authQuery":
                    ThreadPool.QueueUserWorkItem(delegate { PushAuthState(true); });
                    break;
                case "refreshOrgs":
                    printersCacheAt = DateTime.MinValue;
                    ThreadPool.QueueUserWorkItem(delegate
                    {
                        Dictionary<string, object> a = ReadAuthState();
                        JavaScriptSerializer ser2 = new JavaScriptSerializer();
                        lastAuthJson = ser2.Serialize(a);
                        PushState();
                    });
                    break;
                case "authOpenBrowser":
                    {
                        // The embedded view silently re-uses the previous DingTalk session, so the
                        // organization picker never shows. A real browser can switch accounts.
                        string u = pendingLoginUrl;
                        bool alive = loginProc != null && !loginProc.HasExited;
                        if (string.IsNullOrEmpty(u) || !alive)
                        {
                            Toast("当前没有进行中的授权，请先点「添加组织」", true);
                            break;
                        }
                        try { Process.Start(new ProcessStartInfo(u) { UseShellExecute = true }); Toast("已在浏览器中打开授权页，选好组织再点授权", false); }
                        catch (Exception ex) { Toast("打开浏览器失败：" + ex.Message, true); }
                    }
                    break;
                case "authLogin":
                    // A stale "not signed in" snapshot used to start a whole login round at every
                    // launch; with a valid token that is pointless, so check first.
                    ThreadPool.QueueUserWorkItem(delegate
                    {
                        bool valid = false;
                        try
                        {
                            Dictionary<string, object> a = ReadAuthState();
                            valid = a.ContainsKey("authenticated") && Convert.ToBoolean(a["authenticated"])
                                    && a.ContainsKey("refreshExpired") && !Convert.ToBoolean(a["refreshExpired"]);
                        }
                        catch { }
                        if (valid) { Log("authLogin skipped: token still valid"); PushAuthState(true); return; }
                        StartDeviceLogin(false);
                    });
                    break;
                case "authLoginInWindow":
                    StartDeviceLogin(true);
                    break;
                case "authLogout":
                    ThreadPool.QueueUserWorkItem(delegate { DoLogout(); });
                    break;
                case "authRelogin":
                    ThreadPool.QueueUserWorkItem(delegate
                    {
                        // Only the current organization's account is replaced; other authorized
                        // organizations must survive, otherwise adding orgs would keep wiping them.
                        string prof = CurrentProfile();
                        DoLogout(prof, false);
                        Thread.Sleep(400);
                        StartDeviceLogin(false, true);
                    });
                    break;
                case "chooseDownloadDir":
                    if (mainForm != null) mainForm.BeginInvoke((MethodInvoker)delegate { PickDownloadDir(); });
                    break;
                case "openDownloadDir":
                    try { Directory.CreateDirectory(DownloadDir()); } catch { }
                    OpenPath(DownloadDir());
                    break;
                case "refreshTargets":
                    ThreadPool.QueueUserWorkItem(delegate { RefreshTargets(); });
                    break;
                case "fetchData":
                    {
                        string what = msg.ContainsKey("what") ? Convert.ToString(msg["what"]) : "";
                        if (what.Length > 0)
                            ThreadPool.QueueUserWorkItem(delegate { FetchAndPush(what); });
                    }
                    break;
                case "openUrl":
                    if (msg.ContainsKey("url"))
                    {
                        string u = Convert.ToString(msg["url"]);
                        if (u.StartsWith("http")) { try { Process.Start(new ProcessStartInfo(u) { UseShellExecute = true }); } catch { } }
                    }
                    break;
                case "logs":
                    PushLogs();
                    break;
                case "openLog":
                    OpenPath(LogFilePath());
                    break;
                case "minimize":
                    if (mainForm != null) mainForm.BeginInvoke((MethodInvoker)delegate { mainForm.WindowState = FormWindowState.Minimized; });
                    break;
                case "closeWindow":
                    if (mainForm != null) mainForm.BeginInvoke((MethodInvoker)delegate
                    {
                        if (ReadBoolSetting("minimizeToTray", true)) mainForm.Hide();
                        else Application.Exit();
                    });
                    break;
                case "dragStart":
                    if (mainForm != null) mainForm.BeginInvoke((MethodInvoker)delegate { DragWindow(); });
                    break;
            }
        }
        catch (Exception ex) { Log("web message error: " + ex.Message); }
    }

    static CoreWebView2Environment env;

    static Form authForm;
    static WebView2 authWeb;

    static bool suppressAuthCloseKill;
    static bool authCanceledByUser;

    static void CloseAuthWindow()
    {
        try
        {
            // The host closes the window itself when a new scan starts or a grant succeeded;
            // only a user-initiated close should abort the login process.
            suppressAuthCloseKill = true;
            try { if (authForm != null && !authForm.IsDisposed) authForm.Close(); }
            finally { suppressAuthCloseKill = false; }
        }
        catch { }
    }

    static void OpenAuthWindow(string url)
    {
        try
        {
            Log("open auth window, url len=" + (url == null ? 0 : url.Length));
            if (mainForm != null && !mainForm.Visible) ShowMain();
            if (authForm != null && !authForm.IsDisposed)
            {
                if (authWeb != null && authWeb.CoreWebView2 != null) authWeb.CoreWebView2.Navigate(url);
                authForm.Activate();
                return;
            }
            authForm = new Form();
            authForm.Text = "钉钉登录";
            authForm.Size = new Size(980, 760);
            authForm.StartPosition = FormStartPosition.CenterParent;
            authForm.Icon = LoadIcon();
            authForm.ShowInTaskbar = true;
            authWeb = new WebView2();
            authWeb.Dock = DockStyle.Fill;
            authWeb.DefaultBackgroundColor = Color.White;
            authForm.Controls.Add(authWeb);
            authForm.FormClosed += delegate
            {
                authForm = null; authWeb = null;
                // Closing the scan window means "give up": stop the waiting login process right away
                // instead of leaving the poller paused for the whole 15-minute auth timeout.
                if (!suppressAuthCloseKill)
                {
                    authCanceledByUser = true;
                    try { if (loginProc != null && !loginProc.HasExited) loginProc.Kill(); }
                    catch { }
                }
            };

            authWeb.CoreWebView2InitializationCompleted += delegate(object s2, CoreWebView2InitializationCompletedEventArgs e2)
            {
                if (!e2.IsSuccess) { Log("auth window init failed: " + (e2.InitializationException == null ? "?" : e2.InitializationException.Message)); return; }
                try
                {
                    authWeb.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
                    authWeb.CoreWebView2.Navigate(url);
                }
                catch (Exception ex) { Log("auth window navigate failed: " + ex.Message); }
            };

            authForm.Show();
            authForm.Activate();
            if (env != null)
            {
                try { authWeb.EnsureCoreWebView2Async(env); }
                catch (Exception ex) { Log("auth window ensure failed: " + ex.Message); }
            }
        }
        catch (Exception ex) { Log("open auth window failed: " + ex.Message); }
    }

    static void PickDownloadDir()
    {
        try
        {
            using (FolderBrowserDialog dlg = new FolderBrowserDialog())
            {
                dlg.Description = "选择自动下载保存的文件夹";
                string cur = DownloadDir();
                try { if (Directory.Exists(cur)) dlg.SelectedPath = cur; } catch { }
                if (dlg.ShowDialog(mainForm) != DialogResult.OK) return;
                Dictionary<string, object> s = ReadSettings();
                s["downloadDir"] = dlg.SelectedPath;
                WriteSettings(s);
                PushState();
                Toast("下载目录已更新", false);
            }
        }
        catch (Exception ex) { Log("pick dir failed: " + ex.Message); }
    }

    // Drag by tracking the cursor: WebView2 keeps its own mouse capture, so the usual
    // WM_NCLBUTTONDOWN trick loses the drag as soon as the page is involved.
    static bool draggingWindow;
    static System.Windows.Forms.Timer dragTimer;

    static void DragWindow()
    {
        try
        {
            if (mainForm == null || mainForm.WindowState == FormWindowState.Maximized) return;
            Point startCursor = Cursor.Position;
            Point startForm = mainForm.Location;
            draggingWindow = true;
            if (dragTimer != null) { dragTimer.Stop(); dragTimer.Dispose(); }
            dragTimer = new System.Windows.Forms.Timer();
            dragTimer.Interval = 10;
            dragTimer.Tick += delegate
            {
                try
                {
                    Point p = Cursor.Position;
                    mainForm.Location = new Point(startForm.X + (p.X - startCursor.X), startForm.Y + (p.Y - startCursor.Y));
                    if ((Control.MouseButtons & MouseButtons.Left) == 0)
                    {
                        // snap to where the cursor was released before ending the drag
                        mainForm.Location = new Point(startForm.X + (p.X - startCursor.X), startForm.Y + (p.Y - startCursor.Y));
                        draggingWindow = false;
                        dragTimer.Stop();
                    }
                }
                catch { draggingWindow = false; }
            };
            dragTimer.Start();
        }
        catch { }
    }

    [DllImport("user32.dll")] static extern bool ReleaseCapture();
    [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool SetDllDirectory(string path);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr LoadLibrary(string path);

    static void SaveFromUi(Dictionary<string, object> msg)
    {
        Dictionary<string, object> s = ReadSettings();
        if (msg.ContainsKey("theme") && msg["theme"] != null) s["theme"] = msg["theme"];
        if (msg.ContainsKey("printer") && msg["printer"] != null) s["printer"] = msg["printer"];
        if (msg.ContainsKey("printExt") && msg["printExt"] != null) s["printExt"] = msg["printExt"];
        if (msg.ContainsKey("downloadExt") && msg["downloadExt"] != null) s["downloadExt"] = msg["downloadExt"];
        if (msg.ContainsKey("downloadDir") && msg["downloadDir"] != null) s["downloadDir"] = msg["downloadDir"];
        if (msg.ContainsKey("pollSeconds") && msg["pollSeconds"] != null)
        {
            int sec = Convert.ToInt32(msg["pollSeconds"]);
            if (sec < 5) sec = 5;
            if (sec > 600) sec = 600;
            s["pollSeconds"] = sec;
        }
        if (msg.ContainsKey("showTargetsNav") && msg["showTargetsNav"] != null) s["showTargetsNav"] = msg["showTargetsNav"];
        if (msg.ContainsKey("targets") && msg["targets"] != null)
        {
            s["targets"] = msg["targets"];
            SaveSelectionMemory(msg["targets"]);
        }
        if (msg.ContainsKey("orgs") && msg["orgs"] != null) s["orgs"] = msg["orgs"];
        if (msg.ContainsKey("minimizeToTray") && msg["minimizeToTray"] != null) s["minimizeToTray"] = msg["minimizeToTray"];
        if (msg.ContainsKey("capabilities") && msg["capabilities"] != null)
        {
            Dictionary<string, object> caps = new Dictionary<string, object>();
            System.Collections.ArrayList arr = msg["capabilities"] as System.Collections.ArrayList;
            if (arr != null)
            {
                foreach (object o in arr)
                {
                    Dictionary<string, object> c = o as Dictionary<string, object>;
                    if (c == null) continue;
                    caps[Convert.ToString(c["key"])] = c["enabled"];
                }
            }
            s["capabilities"] = caps;
        }
        WriteSettings(s);
        Log("settings saved from ui");
    }

    // ---------- autostart ----------
    static bool IsAutoStartEnabled()
    {
        try
        {
            using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", false))
            {
                if (k == null) return false;
                object v = k.GetValue("DingTalkMonitor");
                return v != null;
            }
        }
        catch { return false; }
    }

    static void SetAutoStart(bool on)
    {
        try
        {
            using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true))
            {
                if (k == null) return;
                if (on) k.SetValue("DingTalkMonitor", "\"" + Application.ExecutablePath + "\" hidden");
                else k.DeleteValue("DingTalkMonitor", false);
            }
            Log("autostart set to " + on);
        }
        catch (Exception ex) { Log("autostart failed: " + ex.Message); }
    }

    // ---------- guard task ----------
    static string GuardFlagPath() { return Path.Combine(baseDir, "guard.installed"); }

    static bool QueryGuardTask()
    {
        try
        {
            ProcessStartInfo psi = new ProcessStartInfo("schtasks.exe", "/query /tn \"" + GuardTaskName + "\"");
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            Process p = Process.Start(psi);
            p.StandardOutput.ReadToEnd();
            p.StandardError.ReadToEnd();
            p.WaitForExit(15000);
            return p.ExitCode == 0;
        }
        catch { return false; }
    }

    static bool GuardTaskExists()
    {
        if (QueryGuardTask()) return true;
        try { return File.Exists(GuardFlagPath()); }
        catch { return false; }
    }

    static bool InstallGuardTask()
    {
        string user = Environment.UserDomainName + "\\" + Environment.UserName;
        string xml =
            "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\r\n" +
            "<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">\r\n" +
            "  <RegistrationInfo><Description>Keep DingTalkMonitor running after logon and restart it if it exits unexpectedly.</Description></RegistrationInfo>\r\n" +
            "  <Triggers><LogonTrigger><Enabled>true</Enabled></LogonTrigger></Triggers>\r\n" +
            "  <Principals><Principal id=\"Author\"><UserId>" + user + "</UserId><LogonType>InteractiveToken</LogonType><RunLevel>LeastPrivilege</RunLevel></Principal></Principals>\r\n" +
            "  <Settings><MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy><RestartOnFailure><Interval>PT1M</Interval><Count>999</Count></RestartOnFailure><DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries><StopIfGoingOnBatteries>false</StopIfGoingOnBatteries><Enabled>true</Enabled></Settings>\r\n" +
            "  <Actions Context=\"Author\"><Exec><Command>C:\\Windows\\System32\\cmd.exe</Command><Arguments>/c start \"\" \"" + Application.ExecutablePath + "\"</Arguments><WorkingDirectory>" + Path.GetDirectoryName(Application.ExecutablePath) + "</WorkingDirectory></Exec></Actions>\r\n" +
            "</Task>\r\n";

        string tmp = Path.Combine(Path.GetTempPath(), "dingtalk-monitor-guard.xml");
        try { File.WriteAllText(tmp, xml, new UnicodeEncoding(false, true)); }
        catch (Exception ex) { Log("guard xml write failed: " + ex.Message); return false; }

        try
        {
            ProcessStartInfo psi = new ProcessStartInfo("schtasks.exe", "/create /tn \"" + GuardTaskName + "\" /xml \"" + tmp + "\" /f");
            psi.UseShellExecute = true;
            psi.Verb = "runas";
            psi.WindowStyle = ProcessWindowStyle.Hidden;
            Process p = Process.Start(psi);
            if (p == null) return false;
            p.WaitForExit(180000);
            Thread.Sleep(1200);
            bool ok = p.ExitCode == 0 || QueryGuardTask();
            if (ok) { try { File.WriteAllText(GuardFlagPath(), DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")); } catch { } }
            Log("guard install exit=" + p.ExitCode + " ok=" + ok);
            return ok;
        }
        catch (Exception ex) { Log("guard install failed: " + ex.Message); return false; }
        finally { try { File.Delete(tmp); } catch { } }
    }

    static bool RemoveGuardTask()
    {
        try
        {
            ProcessStartInfo psi = new ProcessStartInfo("schtasks.exe", "/delete /tn \"" + GuardTaskName + "\" /f");
            psi.UseShellExecute = true;
            psi.Verb = "runas";
            psi.WindowStyle = ProcessWindowStyle.Hidden;
            Process p = Process.Start(psi);
            if (p == null) return false;
            p.WaitForExit(90000);
            Thread.Sleep(800);
            bool gone = p.ExitCode == 0 || !QueryGuardTask();
            if (gone) { try { File.Delete(GuardFlagPath()); } catch { } }
            Log("guard remove exit=" + p.ExitCode + " gone=" + gone);
            return gone;
        }
        catch (Exception ex) { Log("guard remove failed: " + ex.Message); return false; }
    }

    // ---------- boot task (runs before anyone logs in) ----------
    static string BootFlagPath() { return Path.Combine(baseDir, "boot.installed"); }

    static bool QueryTask(string name)
    {
        try
        {
            ProcessStartInfo psi = new ProcessStartInfo("schtasks.exe", "/query /tn \"" + name + "\"");
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            Process p = Process.Start(psi);
            p.StandardOutput.ReadToEnd();
            p.StandardError.ReadToEnd();
            p.WaitForExit(15000);
            return p.ExitCode == 0;
        }
        catch { return false; }
    }

    static bool BootTaskExists()
    {
        if (QueryTask(BootTaskName)) return true;
        try { return File.Exists(BootFlagPath()); }
        catch { return false; }
    }

    static string XmlEscape(string s) { return s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;"); }

    // LogonType S4U means "run whether the user is logged on or not" without storing a password.
    // The data directory and profile root are passed as arguments because a token without an
    // interactive logon may not resolve %LOCALAPPDATA% / %USERPROFILE% on its own.
    static bool InstallBootTask()
    {
        string user = Environment.UserDomainName + "\\" + Environment.UserName;
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string xml =
            "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\r\n" +
            "<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">\r\n" +
            "  <RegistrationInfo><Description>Start DingTalkMonitor's background monitor at boot, before anyone logs in.</Description></RegistrationInfo>\r\n" +
            "  <Triggers><BootTrigger><Enabled>true</Enabled><Delay>PT30S</Delay></BootTrigger></Triggers>\r\n" +
            "  <Principals><Principal id=\"Author\"><UserId>" + XmlEscape(user) + "</UserId><LogonType>S4U</LogonType><RunLevel>HighestAvailable</RunLevel></Principal></Principals>\r\n" +
            "  <Settings><MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy><DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries><StopIfGoingOnBatteries>false</StopIfGoingOnBatteries><AllowHardTerminate>true</AllowHardTerminate><StartWhenAvailable>true</StartWhenAvailable><ExecutionTimeLimit>PT0S</ExecutionTimeLimit><Enabled>true</Enabled></Settings>\r\n" +
            "  <Actions Context=\"Author\"><Exec><Command>" + XmlEscape(Path.Combine(Environment.SystemDirectory, "cmd.exe")) + "</Command><Arguments>/c &quot;&quot;" + XmlEscape(Application.ExecutablePath) + "&quot; headless &quot;" + XmlEscape(baseDir) + "&quot; &quot;" + XmlEscape(profile) + "&quot;&quot;</Arguments><WorkingDirectory>" + XmlEscape(Path.GetDirectoryName(Application.ExecutablePath)) + "</WorkingDirectory></Exec></Actions>\r\n" +
            "</Task>\r\n";

        string tmp = Path.Combine(Path.GetTempPath(), "dingtalk-monitor-boot.xml");
        try { File.WriteAllText(tmp, xml, new UnicodeEncoding(false, true)); }
        catch (Exception ex) { Log("boot xml write failed: " + ex.Message); return false; }

        string outFile = Path.Combine(Path.GetTempPath(), "dingtalk-monitor-boot.out");
        try { File.Delete(outFile); } catch { }
        try
        {
            // schtasks' own output is captured so a failure leaves a readable reason in host.log.
            string inner = "schtasks.exe /create /tn \"" + BootTaskName + "\" /xml \"" + tmp + "\" /f > \"" + outFile + "\" 2>&1";
            ProcessStartInfo psi = new ProcessStartInfo("cmd.exe", "/c " + inner);
            psi.UseShellExecute = true;
            psi.Verb = "runas";
            psi.WindowStyle = ProcessWindowStyle.Hidden;
            Process p = Process.Start(psi);
            if (p == null) return false;
            p.WaitForExit(180000);
            Thread.Sleep(1200);
            bool ok = QueryTask(BootTaskName);
            if (ok) { try { File.WriteAllText(BootFlagPath(), DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")); } catch { } }
            string detail = "";
            try { if (File.Exists(outFile)) detail = File.ReadAllText(outFile).Trim().Replace("\r\n", " | "); } catch { }
            Log("boot install exit=" + p.ExitCode + " ok=" + ok + (detail.Length > 0 ? " :: " + detail : ""));
            return ok;
        }
        catch (Exception ex) { Log("boot install failed: " + ex.Message); return false; }
        finally { try { File.Delete(tmp); } catch { } }
    }

    static bool RemoveBootTask()
    {
        try
        {
            ProcessStartInfo psi = new ProcessStartInfo("schtasks.exe", "/delete /tn \"" + BootTaskName + "\" /f");
            psi.UseShellExecute = true;
            psi.Verb = "runas";
            psi.WindowStyle = ProcessWindowStyle.Hidden;
            Process p = Process.Start(psi);
            if (p == null) return false;
            p.WaitForExit(90000);
            Thread.Sleep(800);
            bool gone = p.ExitCode == 0 || !QueryTask(BootTaskName);
            if (gone) { try { File.Delete(BootFlagPath()); } catch { } }
            Log("boot remove exit=" + p.ExitCode + " gone=" + gone);
            return gone;
        }
        catch (Exception ex) { Log("boot remove failed: " + ex.Message); return false; }
    }

    // ---------- dws ----------
    static string ResolveDws()
    {
        string bundled = Path.Combine(baseDir, "bin", "dws.exe");
        if (File.Exists(bundled)) return bundled;
        return "dws.exe";
    }

    static string RunDws(string arguments, int timeoutMs, out int exitCode)
    {
        exitCode = -1;
        try
        {
            ProcessStartInfo psi = new ProcessStartInfo(ResolveDws(), arguments);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.StandardOutputEncoding = new UTF8Encoding(false);
            psi.StandardErrorEncoding = new UTF8Encoding(false);
            psi.WorkingDirectory = baseDir;
            Process p = Process.Start(psi);
            string outp = p.StandardOutput.ReadToEnd();
            p.StandardError.ReadToEnd();
            if (!p.WaitForExit(timeoutMs))
            {
                try { p.Kill(); } catch { }
                return outp;
            }
            exitCode = p.ExitCode;
            return outp;
        }
        catch (Exception ex) { Log("dws run failed: " + ex.Message); return ""; }
    }

    // Settings arrays come back as object[] from JSON parsing, ArrayList from the UI bridge.
    static IEnumerable<object> AsObjects(object o)
    {
        System.Collections.ArrayList l = o as System.Collections.ArrayList;
        if (l != null) return l.ToArray();
        object[] a = o as object[];
        if (a != null) return a;
        return new object[0];
    }

    // Every organization authorized on this machine, each with its own on/off switch.
    static List<object> ReadOrgs()
    {
        List<object> list = new List<object>();
        try
        {
            Dictionary<string, object> saved = new Dictionary<string, object>();
            Dictionary<string, object> s = ReadSettings();
            if (s.ContainsKey("orgs"))
            {
                foreach (object o in AsObjects(s["orgs"]))
                {
                    Dictionary<string, object> d = o as Dictionary<string, object>;
                    if (d == null || !d.ContainsKey("profile")) continue;
                    saved[Convert.ToString(d["profile"])] = d.ContainsKey("enabled") ? d["enabled"] : (object)true;
                }
            }
            int code;
            string outp = RunDws("profile list --format json", 25000, out code);
            if (string.IsNullOrWhiteSpace(outp)) return list;
            int st = outp.IndexOf('{');
            int ed = outp.LastIndexOf('}');
            if (st < 0 || ed <= st) return list;
            JavaScriptSerializer ser = new JavaScriptSerializer();
            ser.MaxJsonLength = 4 * 1024 * 1024;
            Dictionary<string, object> d2 = ser.Deserialize<Dictionary<string, object>>(outp.Substring(st, ed - st + 1));
            if (d2 == null || !d2.ContainsKey("profiles")) return list;
            foreach (object o in AsObjects(d2["profiles"]))
            {
                Dictionary<string, object> p = o as Dictionary<string, object>;
                if (p == null) continue;
                string prof = p.ContainsKey("profile") ? Convert.ToString(p["profile"]) : "";
                if (string.IsNullOrEmpty(prof)) continue;
                bool active = !p.ContainsKey("status") || Convert.ToString(p["status"]) == "active";
                Dictionary<string, object> row = new Dictionary<string, object>();
                row["profile"] = prof;
                row["corpId"] = p.ContainsKey("corpId") ? p["corpId"] : "";
                row["corpName"] = p.ContainsKey("corpName") ? p["corpName"] : "";
                row["userName"] = p.ContainsKey("userName") ? p["userName"] : "";
                row["userId"] = p.ContainsKey("userId") ? p["userId"] : "";
                row["active"] = active;
                row["isCurrent"] = p.ContainsKey("isCurrent") ? p["isCurrent"] : false;
                row["enabled"] = saved.ContainsKey(prof) ? saved[prof] : (object)true;
                row["expiresAt"] = p.ContainsKey("expiresAt") ? p["expiresAt"] : "";
                list.Add(row);
            }
        }
        catch (Exception ex) { Log("read orgs failed: " + ex.Message); }
        return list;
    }

    static Dictionary<string, object> ReadAuthState()
    {
        Dictionary<string, object> a = new Dictionary<string, object>();
        a["authenticated"] = false;
        try
        {
            int code;
            string outp = RunDws("auth status --format json", 20000, out code);
            if (string.IsNullOrWhiteSpace(outp)) return a;
            int s = outp.IndexOf('{');
            int e = outp.LastIndexOf('}');
            if (s < 0 || e <= s) return a;
            string json = outp.Substring(s, e - s + 1);
            JavaScriptSerializer ser = new JavaScriptSerializer();
            Dictionary<string, object> d = ser.Deserialize<Dictionary<string, object>>(json);
            if (d == null) return a;
            a["authenticated"] = d.ContainsKey("authenticated") ? d["authenticated"] : false;
            a["corp"] = d.ContainsKey("corp_name") ? d["corp_name"] : "";
            a["user"] = d.ContainsKey("user_name") ? d["user_name"] : "";
            a["expiresAt"] = d.ContainsKey("expires_at") ? d["expires_at"] : "";
            a["refreshExpiresAt"] = d.ContainsKey("refresh_expires_at") ? d["refresh_expires_at"] : "";
            bool tokenValid = d.ContainsKey("token_valid") ? Convert.ToBoolean(d["token_valid"]) : false;
            bool refreshValid = d.ContainsKey("refresh_token_valid") ? Convert.ToBoolean(d["refresh_token_valid"]) : false;
            a["refreshExpired"] = !refreshValid;
            a["message"] = Convert.ToBoolean(a["authenticated"]) ? "已登录" : (refreshValid ? "访问令牌即将自动续期" : "续期令牌已过期，需要重新扫码");
            if (tokenValid && !refreshValid) a["message"] = "访问令牌有效，但续期令牌已过期";
            try { a["orgs"] = ReadOrgs(); } catch { a["orgs"] = new List<object>(); }
            // Cache the account name so downloads can be filed under it; never used for anything else.
            try
            {
                string acct = Convert.ToString(a["user"]);
                if (!string.IsNullOrEmpty(acct) && Convert.ToBoolean(a["authenticated"]))
                {
                    Dictionary<string, object> cur = ReadSettings();
                    string old = cur.ContainsKey("account") && cur["account"] != null ? Convert.ToString(cur["account"]) : "";
                    if (old != acct) { cur["account"] = acct; WriteSettings(cur); }
                }
            }
            catch { }
            return a;
        }
        catch (Exception ex)
        {
            Log("auth read failed: " + ex.Message);
            return a;
        }
    }

    static void PushAuthState(bool force)
    {
        Dictionary<string, object> a = ReadAuthState();
        JavaScriptSerializer ser = new JavaScriptSerializer();
        string json = ser.Serialize(a);
        if (!force && json == lastAuthJson) return;
        lastAuthJson = json;
        if (mainForm != null && mainForm.IsHandleCreated)
        {
            try
            {
                mainForm.BeginInvoke((MethodInvoker)delegate { PushState(); });
            }
            catch { }
        }
    }

    static string StripAnsi(string s)
    {
        return Regex.Replace(s, "\u001b\\[[0-9;]*[A-Za-z]", "");
    }

    static void StartDeviceLogin()
    {
        StartDeviceLogin(false);
    }

    static bool openAuthWindowOnCode;

    static string lastQrData;

    static void StartDeviceLogin(bool openWindow)
    {
        StartDeviceLogin(openWindow, false);
    }

    static void StartDeviceLogin(bool openWindow, bool force)
    {
        // Re-entering the page while a code is still valid should just re-show it, not mint a new one.
        if (!force && loginProc != null && !loginProc.HasExited && pendingLoginCode != null && !openWindow)
        {
            PushLoginState("code", pendingLoginCode, VerifyUrl(pendingLoginCode), 900, null, lastQrData);
            return;
        }
        // A second click on 添加组织 must reuse the scan already in flight: killing it made the
        // first attempt die with "-1 / 未拿到授权结果" and restarted the poller for nothing.
        if (!force && openWindow && loginProc != null && !loginProc.HasExited && !string.IsNullOrEmpty(pendingLoginUrl))
        {
            OpenAuthWindow(pendingLoginUrl);
            if (pendingLoginCode != null) PushLoginState("code", pendingLoginCode, VerifyUrl(pendingLoginCode), 900, null, lastQrData);
            return;
        }
        openAuthWindowOnCode = openWindow;
        if (!openWindow) CloseAuthWindow();
        try
        {
            if (loginProc != null && !loginProc.HasExited)
            {
                try { loginProc.Kill(); } catch { }
            }
            pendingLoginCode = null;
            pendingLoginUrl = null;
            loginBuffer = "";
            loginLineCount = 0;
            PushLoginState("starting", null, null, 0, null);
            // Snapshot of the organizations authorized before this scan, so the toast can say
            // exactly which one was added (or warn that DingTalk stayed on the same org).
            System.Collections.Generic.List<string> orgsBefore = OrgNames();

            // A unique file per attempt: a leftover cmd/dws from an earlier scan can still hold the
            // previous log open, and sharing it made the redirect fail with exit code 1.
            string authLogPath = Path.Combine(Path.GetDirectoryName(hostLog),
                "auth-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".log");
            CleanupOldAuthLogs(Path.GetDirectoryName(hostLog));
            KillStaleAuthProcesses();

            // The poller is paused while authorizing so dws never holds two writers at once.
            StopChild();

            // Two flows, deliberately:
            //   window  -> OAuth loopback page inside our own window, which is the only page that
            //              lets the user pick *which* organization to authorize;
            //   default -> device code, which yields a scannable QR right on the auth page, so a
            //              signed-out user just scans with the phone and is done.
            string loginArgs = openWindow ? "auth login --no-browser" : "auth login --device";

            // A .bat wrapper is the reliable way to send stdout+stderr to a file; building the
            // redirect straight into cmd.exe's /c argument breaks on the nested double quotes.
            string authBat = Path.Combine(Path.GetDirectoryName(hostLog), "auth-run.bat");
            File.WriteAllText(authBat,
                "@echo off\r\n\"" + ResolveDws() + "\" " + loginArgs + " > \"" + authLogPath + "\" 2>&1\r\n",
                new UTF8Encoding(false));

            ProcessStartInfo psi = new ProcessStartInfo("cmd.exe", "/c \"" + authBat + "\"");
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.WorkingDirectory = baseDir;

            loginProc = new Process();
            loginProc.StartInfo = psi;
            loginProc.EnableRaisingEvents = true;
            loginProc.Exited += delegate
            {
                try
                {
                    StopAuthLogTail();
                    // one last read so the final error line is not lost
                    TailAuthLog(authLogPath, true);
                    int code = -1;
                    try { code = loginProc.ExitCode; } catch { }
                    Log("device login exited with " + code);
                    if (code == 0)
                    {
                        System.Collections.Generic.List<string> orgsAfter = OrgNames();
                        System.Collections.Generic.List<string> added = new System.Collections.Generic.List<string>();
                        foreach (string n in orgsAfter) if (!orgsBefore.Contains(n)) added.Add(n);
                        PushLoginState("success", null, null, 0, null);
                        if (added.Count > 0)
                        {
                            // A freshly authorized org starts switched on. If it were remembered as
                            // "off" the target sync would skip it and the org count would look stuck.
                            try
                            {
                                Dictionary<string, object> st = ReadSettings();
                                List<object> orgs = new List<object>();
                                HashSet<string> seen = new HashSet<string>();
                                foreach (object o in AsObjects(st.ContainsKey("orgs") ? st["orgs"] : null))
                                {
                                    Dictionary<string, object> d = o as Dictionary<string, object>;
                                    if (d == null || !d.ContainsKey("profile")) continue;
                                    string cn = d.ContainsKey("corpName") ? Convert.ToString(d["corpName"]) : "";
                                    if (added.Contains(cn)) d["enabled"] = true;
                                    seen.Add(Convert.ToString(d["profile"]));
                                    orgs.Add(d);
                                }
                                foreach (object o in ReadOrgs())
                                {
                                    Dictionary<string, object> r = o as Dictionary<string, object>;
                                    if (r == null || !r.ContainsKey("profile")) continue;
                                    string prof = Convert.ToString(r["profile"]);
                                    if (seen.Contains(prof)) continue;
                                    Dictionary<string, object> n = new Dictionary<string, object>();
                                    n["profile"] = prof;
                                    n["corpName"] = r.ContainsKey("corpName") ? r["corpName"] : "";
                                    n["userName"] = r.ContainsKey("userName") ? r["userName"] : "";
                                    n["enabled"] = true;
                                    orgs.Add(n);
                                    seen.Add(prof);
                                }
                                st["orgs"] = orgs;
                                WriteSettings(st);
                            }
                            catch (Exception ex) { Log("enable new org failed: " + ex.Message); }
                            Notify("钉钉授权成功，新增组织：" + string.Join("、", added.ToArray()));
                            Toast("授权成功，新增组织「" + added[0] + "」", false);
                        }
                        else
                        {
                            Notify("钉钉授权成功，监测已恢复");
                            Toast("本次仍授权到已存在的组织。要添加其他组织，请在钉钉授权页面上先切换到目标组织再扫码", false);
                        }
                        if (mainForm != null && mainForm.IsHandleCreated)
                            mainForm.BeginInvoke((MethodInvoker)delegate { CloseAuthWindow(); });
                        Thread.Sleep(500);
                        RestartChild();
                        PushAuthState(true);
                        // The list was wiped on sign-out, so load conversations again for the new account.
                        RefreshTargets();
                    }
                    else
                    {
                        string reason = authCanceledByUser ? "已取消授权，需要时再点一次「添加组织」" : FailureReason(loginBuffer);
                        authCanceledByUser = false;
                        Log("device login failed: " + reason.Replace("\n", " | "));
                        PushLoginState("failed", null, null, 0, reason);
                        Toast("授权没完成：" + reason, true);
                        RestartChild();
                    }
                }
                catch (Exception ex) { Log("login exited handler failed: " + ex.Message); }
            };
            loginProc.Start();
            authLinesSeen = 0;
            StartAuthLogTail(authLogPath);
            Log("device login started");
        }
        catch (Exception ex)
        {
            Log("device login failed: " + ex.Message);
            PushLoginState("failed", null, null, 0, ex.Message);
        }
    }

    static string VerifyUrl(string code)
    {
        return "https://login.dingtalk.com/oauth2/device/verify.htm?user_code=" + code;
    }

    static int loginLineCount;

    static System.Threading.Timer authTailTimer;
    static int authLinesSeen;

    static void CleanupOldAuthLogs(string dir)
    {
        try
        {
            foreach (string f in Directory.GetFiles(dir, "auth-*.log"))
            {
                try { if (DateTime.Now - File.GetLastWriteTime(f) > TimeSpan.FromDays(3)) File.Delete(f); } catch { }
            }
        }
        catch { }
    }

    // A previous scan that was abandoned can leave "dws auth login" running for up to 15 minutes,
    // holding the CLI data lock; those must go before a new code is requested.
    static void KillStaleAuthProcesses()
    {
        try
        {
            foreach (System.Management.ManagementObject mo in new System.Management.ManagementObjectSearcher(
                "SELECT ProcessId,CommandLine FROM Win32_Process WHERE Name='dws.exe'").Get())
            {
                string cl = Convert.ToString(mo["CommandLine"]);
                if (cl == null || cl.IndexOf("auth login", StringComparison.OrdinalIgnoreCase) < 0) continue;
                try
                {
                    int pid = Convert.ToInt32(mo["ProcessId"]);
                    if (loginProc != null && !loginProc.HasExited && loginProc.Id == pid) continue;
                    Process.GetProcessById(pid).Kill();
                    Log("killed stale auth process " + pid);
                }
                catch { }
            }
        }
        catch (Exception ex) { Log("kill stale auth failed: " + ex.Message); }
    }

    static void StartAuthLogTail(string path)
    {
        StopAuthLogTail();
        authTailTimer = new System.Threading.Timer(delegate { TailAuthLog(path, false); }, null, 500, 500);
    }

    static void StopAuthLogTail()
    {
        try { if (authTailTimer != null) { authTailTimer.Dispose(); authTailTimer = null; } } catch { }
    }

    // Reads new complete lines from the child's redirected output file.
    static void TailAuthLog(string path, bool flush)
    {
        try
        {
            if (!File.Exists(path)) return;
            string all;
            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (StreamReader sr = new StreamReader(fs, Encoding.UTF8))
                all = sr.ReadToEnd();
            if (all.Length == 0) return;
            string norm = all.Replace("\r", "");
            string[] parts = norm.Split('\n');
            int complete = all.EndsWith("\n") ? parts.Length - 1 : parts.Length - 1;
            if (flush && all.EndsWith("\n") == false) complete = parts.Length;
            for (int i = authLinesSeen; i < complete && i < parts.Length; i++)
            {
                string line = parts[i].Trim();
                if (line.Length > 0) HandleLoginLine(StripAnsi(line));
            }
            if (complete > authLinesSeen) authLinesSeen = complete;
        }
        catch { }
    }

    // Pulls the most useful line out of dws output to show the user why the grant failed.
    static string FailureReason(string buffer)
    {
        if (string.IsNullOrEmpty(buffer)) return "未拿到授权结果，请再试一次";
        // dws prints structured errors for auth failures: {"error":{"message":"..."}}
        Match jm = Regex.Match(buffer, "\"message\"\\s*:\\s*\"([^\"]+)\"");
        if (jm.Success) return jm.Groups[1].Value;
        string[] lines = buffer.Replace("\r", "").Split('\n');
        string last = "";
        for (int i = lines.Length - 1; i >= 0; i--)
        {
            string t = lines[i].Trim().Trim('●', '│', '╭', '╮', '╰', '╯', '─', ' ');
            if (t.Length < 4) continue;
            if (t.StartsWith("Step") || t.StartsWith("(polling") || t.Contains("polling ...")) continue;
            if (t.StartsWith("Please open") || t.StartsWith("Or open") || t.StartsWith("link:")
                || t.StartsWith("authorization code") || t.StartsWith("Authorization code")) continue;
            // Banner lines ("Login to DingTalk", the prompt, the "waiting" spinner) say nothing
            // about why it failed, so they must not become the error message.
            if (t.IndexOf("Login to DingTalk", StringComparison.OrdinalIgnoreCase) >= 0) continue;
            if (t.StartsWith("Please complete") || t.StartsWith("If the browser")) continue;
            if (t.IndexOf("Waiting for authorization", StringComparison.OrdinalIgnoreCase) >= 0) continue;
            if (t.StartsWith("https://")) continue;
            if (t.IndexOf('\u23f3') >= 0 || t.IndexOf('\uD83D') >= 0) continue;
            last = t;
            if (Regex.IsMatch(t, @"(?i)error|denied|invalid|expired|fail|not enabled|refus|拒绝|失败|未开通|无权限")) return t;
        }
        return string.IsNullOrEmpty(last) ? "未拿到授权结果，请再试一次" : last;
    }

    static void HandleLoginLine(string line)
    {
        try
        {
            if (loginLineCount < 8)
            {
                loginLineCount++;
                Log("login out: " + (line.Length > 90 ? line.Substring(0, 90) : line));
            }
            if (pendingLoginCode == null)
            {
                Match m = Regex.Match(line, @"authorization code:\s*([A-Za-z0-9\-]{4,20})");
                if (m.Success)
                {
                    pendingLoginCode = m.Groups[1].Value;
                    Match u = Regex.Match(line, @"(https://login\.dingtalk\.com\S+)");
                    if (u.Success) pendingLoginUrl = u.Groups[1].Value;
                }
            }
            if (pendingLoginUrl == null)
            {
                Match u2 = Regex.Match(line, @"(https://login\.dingtalk\.com\S+)");
                if (u2.Success) pendingLoginUrl = u2.Groups[1].Value;
            }
            // Two shapes: device flow gives a code + verify page, loopback flow only gives the
            // oauth2/auth URL (which is where the user can also choose the organization).
            if (pendingLoginUrl != null && pendingLoginUrl != lastLoginState)
            {
                lastLoginState = pendingLoginUrl;
                string qr = null;
                int ttl = 600;
                if (pendingLoginCode != null)
                {
                    pendingLoginUrl = "https://login.dingtalk.com/oauth2/device/verify.htm?user_code=" + pendingLoginCode;
                    lastLoginState = pendingLoginUrl;
                    qr = DownloadQrDataUri(pendingLoginUrl);
                    lastQrData = qr;
                    ttl = 900;
                }
                PushLoginState("code", pendingLoginCode, pendingLoginUrl, ttl, null, qr);
                if (openAuthWindowOnCode)
                {
                    string target = pendingLoginUrl;
                    if (mainForm != null && mainForm.IsHandleCreated)
                        mainForm.BeginInvoke((MethodInvoker)delegate { OpenAuthWindow(target); });
                }
            }
            loginBuffer += line + "\n";
        }
        catch { }
    }

    static string DownloadQrDataUri(string content)
    {
        try
        {
            string url = "https://api.qrserver.com/v1/create-qr-code/?size=196x196&margin=6&data=" + Uri.EscapeDataString(content);
            using (WebClient wc = new WebClient())
            {
                wc.Headers.Add("User-Agent", "DingTalkMonitor/" + Version);
                byte[] bytes = wc.DownloadData(url);
                if (bytes != null && bytes.Length > 200)
                    return "data:image/png;base64," + Convert.ToBase64String(bytes);
            }
        }
        catch (Exception ex) { Log("qr download failed: " + ex.Message); }
        return null;
    }

    static void PushLoginState(string status, string code, string url, int expiresIn, string message)
    {
        PushLoginState(status, code, url, expiresIn, message, null);
    }

    static void PushLoginState(string status, string code, string url, int expiresIn, string message, string qr)
    {
        Dictionary<string, object> payload = new Dictionary<string, object>();
        payload["type"] = "loginState";
        Dictionary<string, object> d = new Dictionary<string, object>();
        d["status"] = status;
        d["code"] = code;
        d["url"] = url;
        d["expiresIn"] = expiresIn;
        d["message"] = message;
        d["qr"] = qr;
        payload["payload"] = d;
        Push(payload);
    }

    static System.Collections.Generic.List<string> OrgNames()
    {
        System.Collections.Generic.List<string> names = new System.Collections.Generic.List<string>();
        try
        {
            foreach (object o in ReadOrgs())
            {
                Dictionary<string, object> d = o as Dictionary<string, object>;
                if (d == null) continue;
                string n = d.ContainsKey("corpName") ? Convert.ToString(d["corpName"]) : "";
                if (string.IsNullOrEmpty(n)) n = d.ContainsKey("profile") ? Convert.ToString(d["profile"]) : "";
                if (!string.IsNullOrEmpty(n) && !names.Contains(n)) names.Add(n);
            }
        }
        catch { }
        return names;
    }

    // Profile of the organization the token currently belongs to; "" when nothing is signed in.
    static string CurrentProfile()
    {
        try
        {
            foreach (object o in ReadOrgs())
            {
                Dictionary<string, object> d = o as Dictionary<string, object>;
                if (d == null || !d.ContainsKey("isCurrent") || d["isCurrent"] == null) continue;
                if (Convert.ToBoolean(d["isCurrent"])) return Convert.ToString(d["profile"]);
            }
        }
        catch { }
        return "";
    }

    static void DoLogout()
    {
        DoLogout(null, true);
    }

    // profile != null: only that one account is removed, every other authorized org stays.
    static void DoLogout(string profile, bool clearLocal)
    {
        try
        {
            int code;
            string args = string.IsNullOrEmpty(profile)
                ? "auth logout -y"
                : "auth logout -y --profile \"" + profile + "\"";
            string outp = RunDws(args, 60000, out code);
            Log("logout exit=" + code + " " + (outp ?? "").Trim().Replace("\n", " "));
            StopChild();
            if (clearLocal) ClearSessionData();
            PushAuthState(true);
            Toast(clearLocal ? "已退出授权，监测对象与登录信息已清空" : "已退出当前组织的账号，其他组织保持授权", false);
        }
        catch (Exception ex)
        {
            Log("logout failed: " + ex.Message);
            Toast("退出授权失败：" + ex.Message, true);
        }
    }

    // Signing out must leave nothing behind that the next account could read:
    // drop the monitored conversations, the cached account name and per-conversation cursors.
    // ---------- selection memory ----------
    // The checked state of every conversation survives logout and re-login, so a fresh QR scan
    // puts the same conversations back to work without ticking them again.
    static string SelectionPath() { return Path.Combine(scriptDir, "selection.json"); }

    static void SaveSelectionMemory(object targets)
    {
        try
        {
            System.Collections.ArrayList arr = targets as System.Collections.ArrayList;
            if (arr == null)
            {
                object[] plain = targets as object[];
                if (plain != null) arr = new System.Collections.ArrayList(plain);
            }
            if (arr == null) return;
            if (arr.Count == 0) return;   // never wipe the memory just because a list came back empty
            Dictionary<string, object> mem = new Dictionary<string, object>();
            foreach (object o in arr)
            {
                Dictionary<string, object> t = o as Dictionary<string, object>;
                if (t == null || !t.ContainsKey("id")) continue;
                string id = Convert.ToString(t["id"]);
                if (string.IsNullOrEmpty(id)) continue;
                string prof = t.ContainsKey("profile") && t["profile"] != null ? Convert.ToString(t["profile"]) : "";
                string key = string.IsNullOrEmpty(prof) ? id : prof + "::" + id;
                Dictionary<string, object> e = new Dictionary<string, object>();
                e["name"] = t.ContainsKey("name") ? t["name"] : "";
                e["kind"] = t.ContainsKey("kind") ? t["kind"] : "group";
                e["monitor"] = t.ContainsKey("monitor") ? t["monitor"] : true;
                e["popup"] = t.ContainsKey("popup") ? t["popup"] : false;
                e["print"] = t.ContainsKey("print") ? t["print"] : false;
                e["download"] = t.ContainsKey("download") ? t["download"] : false;
                mem[key] = e;
            }
            JavaScriptSerializer ser = new JavaScriptSerializer();
            ser.MaxJsonLength = 8 * 1024 * 1024;
            File.WriteAllText(SelectionPath(), ser.Serialize(mem), new UTF8Encoding(false));
        }
        catch (Exception ex) { Log("save selection failed: " + ex.Message); }
    }

    static void ClearSessionData()
    {
        try
        {
            Dictionary<string, object> s = ReadSettings();
            s["targets"] = new System.Collections.ArrayList();
            s["account"] = "";
            WriteSettings(s);
            string stateDir = Path.Combine(scriptDir, "state");
            if (Directory.Exists(stateDir))
            {
                foreach (string f in Directory.GetFiles(stateDir, "*.json"))
                {
                    try { File.Delete(f); } catch { }
                }
            }
            foreach (string name in new string[] { "last-seen.json", "last-seen-dm.json", "last-seen-group.json" })
            {
                try
                {
                    string p = Path.Combine(scriptDir, name);
                    if (File.Exists(p)) File.Delete(p);
                }
                catch { }
            }
            Log("session data cleared after logout");
            if (mainForm != null && mainForm.IsHandleCreated)
                mainForm.BeginInvoke((MethodInvoker)delegate { PushState(); });
        }
        catch (Exception ex) { Log("clear session failed: " + ex.Message); }
    }

    static void AuthWatchLoop()
    {
        bool firstPass = true;
        while (!stopping)
        {
            try
            {
                Thread.Sleep(firstPass ? 8000 : 60000);
                firstPass = false;
                Dictionary<string, object> a = ReadAuthState();
                bool authed = a.ContainsKey("authenticated") && Convert.ToBoolean(a["authenticated"]);
                bool refreshExpired = a.ContainsKey("refreshExpired") && Convert.ToBoolean(a["refreshExpired"]);

                // No valid login means nobody should be able to read the previous account's
                // conversations from this machine: wipe them as soon as the session is gone.
                if (!authed && HasStoredTargets())
                {
                    Log("not authenticated with stored targets, clearing session data");
                    ClearSessionData();
                }

                if (!authed && refreshExpired && (loginProc == null || loginProc.HasExited))
                {
                    // Authorization lapsed: bring up the window and mint a fresh scan code by itself.
                    if (mainForm != null && mainForm.IsHandleCreated)
                        mainForm.BeginInvoke((MethodInvoker)delegate { ShowMain(); });
                    Notify("钉钉授权已过期，已自动生成扫码登录，请在程序里完成");
                    Thread.Sleep(1500);
                    StartDeviceLogin(false);
                    Thread.Sleep(600000);
                }
            }
            catch { }
        }
    }

    static bool HasStoredTargets()
    {
        try
        {
            Dictionary<string, object> s = ReadSettings();
            System.Collections.ArrayList arr = s.ContainsKey("targets") ? s["targets"] as System.Collections.ArrayList : null;
            return arr != null && arr.Count > 0;
        }
        catch { return false; }
    }

    // ---------- targets ----------
    // ---------- capability pages (contacts / drive / calendar / chats) ----------

    static string Str(object d, string key)
    {
        Dictionary<string, object> m = d as Dictionary<string, object>;
        if (m == null || !m.ContainsKey(key) || m[key] == null) return "";
        return Convert.ToString(m[key]);
    }

    static object ParseJsonObject(string outp)
    {
        if (string.IsNullOrWhiteSpace(outp)) return null;
        int s = outp.IndexOf('{');
        int e = outp.LastIndexOf('}');
        if (s < 0 || e <= s) return null;
        try
        {
            JavaScriptSerializer ser = new JavaScriptSerializer();
            ser.MaxJsonLength = 8 * 1024 * 1024;
            return ser.Deserialize<object>(outp.Substring(s, e - s + 1));
        }
        catch { return null; }
    }

    static List<object> Arr(object d, string key)
    {
        Dictionary<string, object> m = d as Dictionary<string, object>;
        if (m == null || !m.ContainsKey(key) || m[key] == null) return new List<object>();
        object[] arr = m[key] as object[];
        if (arr == null) return new List<object>();
        return new List<object>(arr);
    }

    static Dictionary<string, object> Row(string t, string s, string u)
    {
        Dictionary<string, object> r = new Dictionary<string, object>();
        r["t"] = t; r["s"] = s; r["u"] = u;
        return r;
    }

    static void FetchAndPush(string what)
    {
        List<object> rows = new List<object>();
        Dictionary<string, object> extra = new Dictionary<string, object>();
        string note = "";
        bool ok = true;
        int code;
        try
        {
            if (what == "contacts")
            {
                object me = ParseJsonObject(RunDws("contact +me -f json", 30000, out code));
                Dictionary<string, object> meOut = new Dictionary<string, object>();
                meOut["name"] = Str(me, "name");
                meOut["org"] = Str(me, "org");
                meOut["dept"] = Str(me, "dept");
                extra["me"] = meOut;
                object members = ParseJsonObject(RunDws("contact dept list-members --dept -1 -f json", 30000, out code));
                List<object> list = Arr(members, "deptUserList");
                foreach (object it in list)
                {
                    object info = (it as Dictionary<string, object>) != null && (it as Dictionary<string, object>).ContainsKey("userInfo")
                        ? (it as Dictionary<string, object>)["userInfo"] : null;
                    string nm = Str(info, "name");
                    if (nm.Length == 0) continue;
                    rows.Add(Row(nm, "本部门成员", ""));
                }
                if (rows.Count == 0) note = "通讯录里没有读到其他成员";
            }
            else if (what == "drive")
            {
                object rec = ParseJsonObject(RunDws("drive +recent -f json", 40000, out code));
                List<object> items = Arr(rec, "items");
                foreach (object it in items)
                {
                    string nm = Str(it, "name");
                    if (nm.Length == 0) continue;
                    string at = Str(it, "accessTime");
                    if (at.Length >= 16) at = at.Substring(0, 10) + " " + at.Substring(11, 5);
                    string nt = Str(it, "nodeType");
                    rows.Add(Row(nm, (nt == "folder" ? "文件夹" : "文件") + " · " + at, Str(it, "docUrl")));
                }
                if (rows.Count == 0) note = "最近没有访问过的钉盘文件";
            }
            else if (what == "calendar")
            {
                string start = DateTime.Now.ToString("yyyy-MM-dd") + "T00:00:00+08:00";
                string end = DateTime.Now.AddDays(7).ToString("yyyy-MM-dd") + "T23:59:59+08:00";
                object ag = ParseJsonObject(RunDws("calendar +agenda --start \"" + start + "\" --end \"" + end + "\" --limit 50 -f json", 40000, out code));
                List<object> evs = Arr(ag, "events");
                foreach (object ev in evs)
                {
                    string ttl = Str(ev, "summary");
                    if (ttl.Length == 0) ttl = Str(ev, "title");
                    if (ttl.Length == 0) continue;
                    string st = Str(ev, "startTime");
                    if (st.Length >= 16) st = st.Substring(5, 11).Replace("T", " ");
                    rows.Add(Row(ttl, st, ""));
                }
                if (rows.Count == 0) note = "今天起 7 天内没有日程";
            }
            else if (what == "chats")
            {
                object cl = ParseJsonObject(RunDws("chat +chat-list --types group --page-size 100 -f json", 40000, out code));
                List<object> chats = Arr(cl, "chats");
                foreach (object c in chats)
                {
                    string nm = Str(c, "name");
                    if (nm.Length == 0) continue;
                    rows.Add(Row(nm, "群聊", ""));
                }
                if (rows.Count == 0) note = "还没有读到群，稍后再点刷新";
            }
        }
        catch (Exception ex)
        {
            ok = false;
            note = "读取失败：" + ex.Message;
            Log("fetch " + what + " failed: " + ex.Message);
        }
        Dictionary<string, object> payload = new Dictionary<string, object>();
        payload["type"] = "dataResult";
        Dictionary<string, object> d = new Dictionary<string, object>();
        d["what"] = what; d["ok"] = ok; d["rows"] = rows; d["note"] = note; d["extra"] = extra;
        payload["payload"] = d;
        Push(payload);
    }

    static void RefreshTargets()
    {
        RefreshTargets(false);
    }

    // silent: called by the background poller — only speak up when the conversation set actually changed.
    static void RefreshTargets(bool silent)
    {
        try
        {
            int before = TargetCount(ReadSettings());
            string ps = Path.Combine(scriptDir, "sync-targets.ps1");
            ProcessStartInfo psi = new ProcessStartInfo("powershell.exe",
                "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"" + ps + "\" -Quiet");
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.WorkingDirectory = scriptDir;
            Process p = Process.Start(psi);
            p.WaitForExit(120000);
            Dictionary<string, object> s = ReadSettings();
            int after = TargetCount(s);
            if (after > 0) SaveSelectionMemory(s["targets"]);
            Dictionary<string, object> payload = new Dictionary<string, object>();
            payload["type"] = "targetsUpdated";
            Dictionary<string, object> d = new Dictionary<string, object>();
            d["targets"] = s.ContainsKey("targets") ? s["targets"] : new List<object>();
            d["quiet"] = silent && after == before;
            payload["payload"] = d;
            Push(payload);
            if (mainForm != null && mainForm.IsHandleCreated)
                mainForm.BeginInvoke((MethodInvoker)delegate { PushState(); });
        }
        catch (Exception ex) { Log("refresh targets failed: " + ex.Message); }
    }

    // targets can come back as object[] or ArrayList depending on where the JSON was parsed
    static int TargetCount(Dictionary<string, object> s)
    {
        if (!s.ContainsKey("targets")) return 0;
        object t = s["targets"];
        object[] a = t as object[];
        if (a != null) return a.Length;
        System.Collections.ArrayList l = t as System.Collections.ArrayList;
        if (l != null) return l.Count;
        System.Collections.IEnumerable e = t as System.Collections.IEnumerable;
        if (e != null) { int n = 0; foreach (object o in e) n++; return n; }
        return 0;
    }

    // Every few minutes pick up conversations created after start-up (new groups, new direct chats),
    // so they land in the monitor list on their own.
    static System.Windows.Forms.Timer autoTargetsTimer;

    static void StartAutoTargetsTimer()
    {
        try
        {
            autoTargetsTimer = new System.Windows.Forms.Timer();
            autoTargetsTimer.Interval = 20 * 1000;   // first pass shortly after start-up, then every 5 minutes
            autoTargetsTimer.Tick += delegate
            {
                autoTargetsTimer.Interval = 5 * 60 * 1000;
                ThreadPool.QueueUserWorkItem(delegate { RefreshTargets(true); });
            };
            autoTargetsTimer.Start();
        }
        catch (Exception ex) { Log("auto targets timer failed: " + ex.Message); }
    }

    // ---------- logs ----------
    static void PushLogs()
    {
        string text = "";
        try
        {
            string f = LogFilePath();
            if (File.Exists(f))
            {
                string[] lines = File.ReadAllLines(f, Encoding.UTF8);
                int from = Math.Max(0, lines.Length - 300);
                StringBuilder sb = new StringBuilder();
                for (int i = from; i < lines.Length; i++) sb.AppendLine(lines[i]);
                text = sb.ToString();
            }
        }
        catch { }
        Dictionary<string, object> payload = new Dictionary<string, object>();
        payload["type"] = "logs";
        payload["payload"] = text;
        Push(payload);
    }
}
