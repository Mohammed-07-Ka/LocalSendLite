using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Drawing = System.Drawing;
using WinForms = System.Windows.Forms;

namespace LocalSendLite
{
    static class Program
    {
        public const string AppVersion = "1.2.1";
        public const string UpdateRepo = "Mohammed-07-Ka/LocalSendLite";
        public const string LatestReleaseApi = "https://api.github.com/repos/" + UpdateRepo + "/releases/latest";

        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        private static string SafeUserName()
        {
            string u = Environment.UserName ?? "user";
            return Regex.Replace(u, @"[^A-Za-z0-9_-]", "_");
        }

        private static string MutexName { get { return "Local\\LocalSendLite_Single_" + SafeUserName(); } }
        private static string PipeName { get { return "LocalSendLite_Pipe_" + SafeUserName(); } }

        public static string BaseDir { get { return AppDomain.CurrentDomain.BaseDirectory; } }
        public static string StagingRoot { get { return System.IO.Path.Combine(System.IO.Path.GetTempPath(), "LocalSendLite_Out"); } }

        public static string ResolveCliExe()
        {
            string local = System.IO.Path.Combine(BaseDir, "localsend-cli.exe");
            if (File.Exists(local)) return local;

            string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            foreach (string part in pathEnv.Split(System.IO.Path.PathSeparator))
            {
                if (string.IsNullOrWhiteSpace(part)) continue;
                try
                {
                    string candidate = System.IO.Path.Combine(part.Trim(), "localsend-cli.exe");
                    if (File.Exists(candidate)) return candidate;
                }
                catch { }
            }
            return local;
        }

        public static string ResolveConfigDir()
        {
            string xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
            if (!string.IsNullOrWhiteSpace(xdg))
                return System.IO.Path.Combine(xdg.Trim(), "localsend-cli");
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return System.IO.Path.Combine(profile, ".config", "localsend-cli");
        }

        public static Drawing.Icon LoadTrayIcon()
        {
            try
            {
                string icoPath = System.IO.Path.Combine(BaseDir, "localsend.ico");
                if (File.Exists(icoPath))
                    return new Drawing.Icon(icoPath, WinForms.SystemInformation.SmallIconSize);
            }
            catch { }
            try
            {
                string icoPath = System.IO.Path.Combine(BaseDir, "localsend.ico");
                if (File.Exists(icoPath))
                    return new Drawing.Icon(icoPath);
            }
            catch { }
            return Drawing.SystemIcons.Information;
        }

        public static ImageSource LoadLogoImageSource()
        {
            try
            {
                string icoPath = System.IO.Path.Combine(BaseDir, "localsend.ico");
                if (!File.Exists(icoPath)) return null;
                var dec = BitmapDecoder.Create(
                    new Uri(icoPath, UriKind.Absolute),
                    BitmapCreateOptions.PreservePixelFormat,
                    BitmapCacheOption.OnLoad);
                BitmapFrame best = dec.Frames
                    .OrderByDescending(f => f.PixelWidth)
                    .FirstOrDefault();
                if (best != null)
                {
                    best.Freeze();
                    return best;
                }
            }
            catch { }
            return null;
        }

        [DllImport("shell32.dll")]
        private static extern int SHGetKnownFolderPath(
            [MarshalAs(UnmanagedType.LPStruct)] Guid rfid,
            uint dwFlags,
            IntPtr hToken,
            out IntPtr ppszPath);

        public static string GetDownloadsFolder()
        {
            try
            {
                IntPtr pPath;
                Guid downloadsGuid = new Guid("374DE290-123F-4565-9164-39C4925E467B");
                if (SHGetKnownFolderPath(downloadsGuid, 0, IntPtr.Zero, out pPath) == 0 && pPath != IntPtr.Zero)
                {
                    string path = Marshal.PtrToStringUni(pPath);
                    Marshal.FreeCoTaskMem(pPath);
                    if (!string.IsNullOrWhiteSpace(path))
                        return path;
                }
            }
            catch { }
            return System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        }

        public static string FormatBytes(long bytes)
        {
            if (bytes < 1024) return bytes + " B";
            double kb = bytes / 1024.0;
            if (kb < 1024) return kb.ToString("0.#") + " KB";
            double mb = kb / 1024.0;
            if (mb < 1024) return mb.ToString("0.##") + " MB";
            return (mb / 1024.0).ToString("0.##") + " GB";
        }

        public static void CleanupStaleStaging()
        {
            try
            {
                if (!Directory.Exists(StagingRoot)) return;
                foreach (string dir in Directory.GetDirectories(StagingRoot))
                {
                    try
                    {
                        if ((DateTime.UtcNow - Directory.GetLastWriteTimeUtc(dir)).TotalMinutes > 10)
                            Directory.Delete(dir, true);
                    }
                    catch { }
                }
            }
            catch { }
        }

        [STAThread]
        static void Main(string[] args)
        {
            try { SetProcessDPIAware(); } catch { }
            WinForms.Application.EnableVisualStyles();
            WinForms.Application.SetCompatibleTextRenderingDefault(false);

            bool isSendCommand = false;
            bool isExitCommand = false;
            var sendPaths = new List<string>();
            bool testMode = false;
            string testCli = null;
            string testWatch = null;

            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (a == "--send") isSendCommand = true;
                else if (a == "--exit") isExitCommand = true;
                else if (a == "--test") testMode = true;
                else if (a == "--cli" && i + 1 < args.Length) testCli = args[++i];
                else if (a == "--watch" && i + 1 < args.Length) testWatch = args[++i];
                else if (isSendCommand && !string.IsNullOrWhiteSpace(a)) sendPaths.Add(a);
            }

            if (isExitCommand)
            {
                TrySendPipeRequest(new PipeRequest { Command = "exit", Paths = new string[0] });
                return;
            }

            if (testMode)
            {
                using (var ctx = new LiteContext(testCli ?? ResolveCliExe(), testWatch ?? GetDownloadsFolder(), true, null))
                {
                    WinForms.Application.Run(ctx);
                }
                return;
            }

            bool createdNew = false;
            using (var mutex = new Mutex(true, MutexName, out createdNew))
            {
                if (!createdNew)
                {
                    var payload = isSendCommand
                        ? new PipeRequest { Command = "send_paths", Paths = sendPaths.ToArray() }
                        : new PipeRequest { Command = "open_picker", Paths = new string[0] };
                    TrySendPipeRequest(payload);
                    return;
                }

                CleanupStaleStaging();
                string cliExe = ResolveCliExe();
                string initialWatch = GetDownloadsFolder();
                List<string> startupSend = isSendCommand ? sendPaths : null;
                using (var ctx = new LiteContext(cliExe, initialWatch, false, startupSend))
                {
                    WinForms.Application.Run(ctx);
                }
            }
        }

        private static void TrySendPipeRequest(PipeRequest req)
        {
            try
            {
                var ser = new JavaScriptSerializer();
                byte[] bytes = Encoding.UTF8.GetBytes(ser.Serialize(req) + "\n");
                using (var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out))
                {
                    client.Connect(2000);
                    client.Write(bytes, 0, bytes.Length);
                    client.Flush();
                }
            }
            catch { }
        }

        private sealed class PipeRequest
        {
            public string Command { get; set; }
            public string[] Paths { get; set; }
        }

        internal sealed class UpdateInfo
        {
            public string VersionTag;
            public Version ParsedVersion;
            public string HtmlUrl;
            public string ZipDownloadUrl;
            public string ZipSha256;
        }

        internal sealed class DeviceEntry
        {
            public string Alias;
            public string Ip;
            public int Port = 53317;
            public bool IsPaired;
            public bool IsOnline;
            public string DeviceKind = "mobile"; // mobile | desktop | unknown
            public DateTime LastSeenUtc;
        }

        internal sealed class SendPayload
        {
            public bool IsText;
            public string Text;
            public string[] Paths;
            public long TotalBytes;
            public int FileCount;
            public bool SizePending;

            public static SendPayload FromPaths(string[] paths)
            {
                long total = 0;
                int count = 0;
                bool hasFolder = false;
                foreach (string p in paths)
                {
                    try
                    {
                        if (File.Exists(p))
                        {
                            total += new FileInfo(p).Length;
                            count++;
                        }
                        else if (Directory.Exists(p))
                        {
                            hasFolder = true;
                        }
                    }
                    catch { }
                }
                return new SendPayload
                {
                    IsText = false,
                    Paths = paths,
                    TotalBytes = total,
                    FileCount = count,
                    SizePending = hasFolder
                };
            }

            public static void PopulateTotals(string[] paths, out int fileCount, out long totalBytes)
            {
                long total = 0;
                int count = 0;
                foreach (string p in paths)
                {
                    try
                    {
                        if (File.Exists(p))
                        {
                            total += new FileInfo(p).Length;
                            count++;
                        }
                        else if (Directory.Exists(p))
                        {
                            foreach (string f in Directory.EnumerateFiles(p, "*", SearchOption.AllDirectories))
                            {
                                try { total += new FileInfo(f).Length; count++; } catch { }
                            }
                        }
                    }
                    catch { }
                }
                fileCount = count;
                totalBytes = total;
            }

            public string DisplayTitle
            {
                get
                {
                    if (IsText)
                        return "Text message";
                    if (Paths == null || Paths.Length == 0)
                        return "No selection";
                    if (Paths.Length == 1)
                    {
                        string name = System.IO.Path.GetFileName(Paths[0].TrimEnd('\\', '/'));
                        return string.IsNullOrEmpty(name) ? Paths[0] : name;
                    }
                    if (SizePending) return Paths.Length + " items selected";
                    return FileCount + " files selected";
                }
            }

            public string DisplaySubtitle
            {
                get
                {
                    if (IsText)
                    {
                        string flat = (Text ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
                        if (flat.Length > 52) flat = flat.Substring(0, 52) + "...";
                        return (Text == null ? 0 : Text.Length) + " chars  •  " + flat;
                    }
                    if (Paths == null || Paths.Length == 0) return "Drop files or folders to send";
                    if (SizePending)
                        return (Paths.Length == 1 && Directory.Exists(Paths[0]))
                            ? "Folder  •  calculating size..."
                            : Paths.Length + " items  •  calculating size...";
                    string sizeText = TotalBytes > 0 ? Program.FormatBytes(TotalBytes) : "0 B";
                    if (Paths.Length == 1 && Directory.Exists(Paths[0]))
                        return "Folder  •  " + FileCount + " files  •  " + sizeText;
                    if (Paths.Length == 1)
                    {
                        string ext = System.IO.Path.GetExtension(Paths[0]).TrimStart('.').ToUpperInvariant();
                        if (string.IsNullOrEmpty(ext)) return "File  •  " + sizeText;
                        return ext + "  •  " + sizeText;
                    }
                    return Paths.Length + " items  •  " + sizeText;
                }
            }

            public bool IsSingleImage
            {
                get
                {
                    if (IsText || Paths == null || Paths.Length != 1 || !File.Exists(Paths[0]))
                        return false;
                    string ext = System.IO.Path.GetExtension(Paths[0]).ToLowerInvariant();
                    return ext == ".png" || ext == ".jpg" || ext == ".jpeg" || ext == ".webp" || ext == ".bmp" || ext == ".gif";
                }
            }

            public bool IsSingleFolder
            {
                get { return !IsText && Paths != null && Paths.Length == 1 && Directory.Exists(Paths[0]); }
            }
        }

        internal static class StagingHelper
        {
            private const long MaxStageBytes = 2L * 1024 * 1024 * 1024; // 2 GB safety cap

            public struct StageResult
            {
                public string RootDir;
                public string[] SendPaths;
                public bool Staged;
                public string Note;
            }

            public static StageResult StageWithFreshTimestamps(string[] originalPaths, long totalBytes, Func<bool> isCancelled = null)
            {
                var result = new StageResult
                {
                    RootDir = null,
                    SendPaths = originalPaths,
                    Staged = false,
                    Note = null
                };

                if (isCancelled != null && isCancelled())
                    return result;

                if (totalBytes > MaxStageBytes)
                {
                    result.Note = "Large transfer (>2 GB): sent directly without duplicating disk space.";
                    return result;
                }

                try
                {
                    string tempRoot = System.IO.Path.GetPathRoot(Program.StagingRoot);
                    if (!string.IsNullOrEmpty(tempRoot))
                    {
                        var drive = new DriveInfo(tempRoot);
                        if (drive.IsReady && drive.AvailableFreeSpace < (totalBytes * 2L) + (100L * 1024 * 1024))
                        {
                            result.Note = "Low free disk space on temp drive: sent directly.";
                            return result;
                        }
                    }
                }
                catch { }

                string stageRoot = System.IO.Path.Combine(Program.StagingRoot, Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(stageRoot);
                DateTime nowUtc = DateTime.UtcNow;
                var stagedPaths = new List<string>(originalPaths.Length);

                try
                {
                    for (int i = 0; i < originalPaths.Length; i++)
                    {
                        if (isCancelled != null && isCancelled())
                        {
                            Cleanup(stageRoot);
                            return result;
                        }
                        string src = originalPaths[i];
                        string slotDir = System.IO.Path.Combine(stageRoot, i.ToString());
                        Directory.CreateDirectory(slotDir);

                        if (File.Exists(src))
                        {
                            string dst = System.IO.Path.Combine(slotDir, System.IO.Path.GetFileName(src));
                            File.Copy(src, dst, true);
                            ApplyFreshTimes(dst, nowUtc);
                            stagedPaths.Add(dst);
                        }
                        else if (Directory.Exists(src))
                        {
                            string dirName = System.IO.Path.GetFileName(src.TrimEnd('\\', '/'));
                            if (string.IsNullOrEmpty(dirName)) dirName = "folder";
                            string dstRoot = System.IO.Path.Combine(slotDir, dirName);
                            if (!CopyDirectoryWithFreshTimes(src, dstRoot, nowUtc, isCancelled))
                            {
                                Cleanup(stageRoot);
                                return result;
                            }
                            stagedPaths.Add(dstRoot);
                        }
                    }

                    result.RootDir = stageRoot;
                    result.SendPaths = stagedPaths.ToArray();
                    result.Staged = true;
                    return result;
                }
                catch (Exception ex)
                {
                    Cleanup(stageRoot);
                    result.Note = "Staging failed (" + ex.Message + "): sent directly.";
                    return result;
                }
            }

            private static bool CopyDirectoryWithFreshTimes(string srcDir, string dstDir, DateTime nowUtc, Func<bool> isCancelled)
            {
                Directory.CreateDirectory(dstDir);
                foreach (string file in Directory.GetFiles(srcDir))
                {
                    if (isCancelled != null && isCancelled()) return false;
                    string dstFile = System.IO.Path.Combine(dstDir, System.IO.Path.GetFileName(file));
                    File.Copy(file, dstFile, true);
                    ApplyFreshTimes(dstFile, nowUtc);
                }
                foreach (string sub in Directory.GetDirectories(srcDir))
                {
                    if (isCancelled != null && isCancelled()) return false;
                    if (!CopyDirectoryWithFreshTimes(sub, System.IO.Path.Combine(dstDir, System.IO.Path.GetFileName(sub)), nowUtc, isCancelled))
                        return false;
                }
                try
                {
                    Directory.SetCreationTimeUtc(dstDir, nowUtc);
                    Directory.SetLastWriteTimeUtc(dstDir, nowUtc);
                }
                catch { }
                return true;
            }

            public static void ApplyFreshTimes(string filePath, DateTime utcNow)
            {
                try
                {
                    FileAttributes attrs = File.GetAttributes(filePath);
                    if ((attrs & FileAttributes.ReadOnly) != 0)
                        File.SetAttributes(filePath, attrs & ~FileAttributes.ReadOnly);
                    File.SetCreationTimeUtc(filePath, utcNow);
                    File.SetLastWriteTimeUtc(filePath, utcNow);
                    File.SetLastAccessTimeUtc(filePath, utcNow);
                }
                catch { }
            }

            public static void Cleanup(string stageRoot)
            {
                if (string.IsNullOrEmpty(stageRoot)) return;
                try
                {
                    if (Directory.Exists(stageRoot))
                        Directory.Delete(stageRoot, true);
                }
                catch { }
            }
        }

        internal sealed class LiteContext : WinForms.ApplicationContext
        {
            private static readonly Regex AnsiRegex = new Regex(@"\x1B\[[0-9;]*[A-Za-z]", RegexOptions.Compiled);
            private static readonly Regex MessageHeaderRegex = new Regex(@"^R\s+(.+?):\s+Message received$", RegexOptions.Compiled);
            private static readonly Regex ReceivedRegex = new Regex(@"^R\s+(.+?):\s+Received\s+(.+)$", RegexOptions.Compiled);
            private static readonly Regex DiscoveryRegex = new Regex(@"^D\s+\[[^\]]+\]\s+(.+?)\s+\(([^)]+)\)$", RegexOptions.Compiled);
            private static readonly Regex AliasLineRegex = new Regex(@"^Alias:\s+(.+)$", RegexOptions.Compiled);
            private static readonly Regex PortLineRegex = new Regex(@"^Port:\s+(\d+)$", RegexOptions.Compiled);
            private static readonly Regex DestLineRegex = new Regex(@"^Destination:\s+(.+)$", RegexOptions.Compiled);

            private readonly string _cliExe;
            private readonly string _configDir;
            private readonly bool _testMode;
            private readonly Drawing.Icon _trayIcon;
            private readonly WinForms.ContextMenuStrip _menu;
            private readonly WinForms.NotifyIcon _tray;
            private readonly WinForms.ToolStripMenuItem _lastMsgItem;
            private readonly WinForms.ToolStripMenuItem _updateItem;
            private readonly WinForms.Control _uiMarshal;
            private readonly WinForms.Timer _msgFlushTimer;
            private readonly WinForms.Timer _fileFixTimer;
            private readonly WinForms.Timer _updateTimer;

            private FileSystemWatcher _watcher;
            private string _watchDir;
            private readonly ConcurrentDictionary<string, DateTime> _pendingFiles =
                new ConcurrentDictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
            private readonly ConcurrentQueue<Tuple<string, string>> _pendingNotifications =
                new ConcurrentQueue<Tuple<string, string>>();

            private readonly object _devicesLock = new object();
            private readonly Dictionary<string, DeviceEntry> _devicesByIp =
                new Dictionary<string, DeviceEntry>(StringComparer.OrdinalIgnoreCase);
            private readonly HashSet<string> _localIps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            private readonly HashSet<string> _lanIps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            private readonly HashSet<string> _migratedStaleIps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            private string _ownAlias = Environment.MachineName;
            private int _ownPort = 53317;
            private string _ownFingerprint = null;

            private readonly StringBuilder _msgBuffer = new StringBuilder();
            private string _msgAlias = null;
            private bool _collectingMsg = false;
            private string _lastCopiedText = null;

            private Process _cliProcess;
            private IntPtr _jobHandle = IntPtr.Zero;
            private volatile bool _exiting = false;
            private volatile bool _interactiveConsoleActive = false;
            private int _restartAttempts = 0;
            private DateTime _lastStartUtc = DateTime.MinValue;
            private CancellationTokenSource _pipeCts;
            private SendPickerWindow _openPicker = null;
            private int _scanRunning = 0;
            private int _updateCheckRunning = 0;
            private UpdateInfo _availableUpdate = null;
            private DateTime _lastUpdateCheckUtc = DateTime.MinValue;
            private string _notifiedUpdateTag = null;
            private bool _lastToastIsUpdate = false;

            public event Action DevicesChanged;
            public event Action<bool, string> ScanStateChanged;
            public event Action<UpdateInfo> UpdateAvailableChanged;

            public UpdateInfo AvailableUpdate { get { return _availableUpdate; } }

            public LiteContext(string cliExe, string watchDir, bool testMode, List<string> startupSendPaths)
            {
                _cliExe = cliExe;
                _configDir = Program.ResolveConfigDir();
                _watchDir = watchDir;
                _testMode = testMode;
                _trayIcon = Program.LoadTrayIcon();

                _uiMarshal = new WinForms.Control();
                var _ = _uiMarshal.Handle;

                _msgFlushTimer = new WinForms.Timer { Interval = 160 };
                _msgFlushTimer.Tick += (s, e) => FlushMessage();

                _fileFixTimer = new WinForms.Timer { Interval = 220 };
                _fileFixTimer.Tick += (s, e) => FixPendingFileTimestampsAndNotify();

                // Low-overhead periodic update check (every 24 hours; first run 15s after launch in background).
                _updateTimer = new WinForms.Timer { Interval = 24 * 60 * 60 * 1000 };
                _updateTimer.Tick += (s, e) => CheckForUpdatesAsync(false);

                RefreshLocalIps();
                LoadPairedDevices();
                LoadOwnFingerprint();

                _menu = new WinForms.ContextMenuStrip();
                _menu.Renderer = new DarkMenuRenderer();
                _menu.ForeColor = Drawing.Color.FromArgb(224, 227, 226);
                _menu.AutoClose = true;
                // KB135788: post WM_NULL on close so taskbar/overflow tray menus never get stuck open.
                _menu.Closed += (s, e) =>
                {
                    if (!_exiting && !_uiMarshal.IsDisposed && _uiMarshal.IsHandleCreated)
                        PostMessage(_uiMarshal.Handle, 0, IntPtr.Zero, IntPtr.Zero);
                };

                var openUiItem = new WinForms.ToolStripMenuItem("Open LocalSend Lite");
                openUiItem.Font = new Drawing.Font(openUiItem.Font, Drawing.FontStyle.Bold);
                openUiItem.Click += (s, e) => OpenMainWindow();

                var sendFilesItem = new WinForms.ToolStripMenuItem("Send file(s)...");
                sendFilesItem.Click += (s, e) => PromptAndSendFiles();

                var sendFolderItem = new WinForms.ToolStripMenuItem("Send folder...");
                sendFolderItem.Click += (s, e) => PromptAndSendFolder();

                var sendClipItem = new WinForms.ToolStripMenuItem("Send clipboard text...");
                sendClipItem.Click += (s, e) => PromptAndSendClipboard();

                var openDownloadsItem = new WinForms.ToolStripMenuItem("Open Downloads");
                openDownloadsItem.Click += (s, e) => OpenFolder(_watchDir);

                _lastMsgItem = new WinForms.ToolStripMenuItem("Copy last received text");
                _lastMsgItem.Enabled = false;
                _lastMsgItem.Click += (s, e) =>
                {
                    if (!string.IsNullOrEmpty(_lastCopiedText))
                        CopyToClipboard(_lastCopiedText);
                };

                var openConfigItem = new WinForms.ToolStripMenuItem("Open config folder");
                openConfigItem.Click += (s, e) => OpenFolder(_configDir);

                var openConsoleItem = new WinForms.ToolStripMenuItem("Open CLI console (pair / logs)");
                openConsoleItem.Click += (s, e) => OpenInteractiveConsole();

                _updateItem = new WinForms.ToolStripMenuItem("Check for updates... (v" + Program.AppVersion + ")");
                _updateItem.Click += (s, e) => HandleUpdateMenuClick();

                var exitItem = new WinForms.ToolStripMenuItem("Exit LocalSend Lite");
                // Defer teardown past the menu's own Click event handler so _menu is never disposed mid-dispatch.
                exitItem.Click += (s, e) =>
                {
                    if (!_exiting && !_uiMarshal.IsDisposed && _uiMarshal.IsHandleCreated)
                        _uiMarshal.BeginInvoke((Action)ShutdownAndExit);
                };

                _menu.Items.Add(openUiItem);
                _menu.Items.Add(new WinForms.ToolStripSeparator());
                _menu.Items.Add(sendFilesItem);
                _menu.Items.Add(sendFolderItem);
                _menu.Items.Add(sendClipItem);
                _menu.Items.Add(new WinForms.ToolStripSeparator());
                _menu.Items.Add(openDownloadsItem);
                _menu.Items.Add(_lastMsgItem);
                _menu.Items.Add(openConfigItem);
                _menu.Items.Add(openConsoleItem);
                _menu.Items.Add(_updateItem);
                _menu.Items.Add(new WinForms.ToolStripSeparator());
                _menu.Items.Add(exitItem);

                _tray = new WinForms.NotifyIcon
                {
                    Icon = _trayIcon,
                    Text = "LocalSend Lite (" + _ownAlias + ")",
                    Visible = !testMode
                };
                // Show menu manually and focus the popup handle so clicking outside or closing the Win11 tray popup always dismisses it.
                _tray.MouseUp += (s, e) =>
                {
                    if (e.Button == WinForms.MouseButtons.Right && !_exiting)
                    {
                        _menu.Show(WinForms.Cursor.Position);
                        SetForegroundWindow(_menu.Handle);
                    }
                };
                _tray.DoubleClick += (s, e) => OpenMainWindow();
                _tray.BalloonTipClicked += (s, e) =>
                {
                    if (_lastToastIsUpdate && _availableUpdate != null)
                        PromptAndInstallUpdate();
                };

                ConfigureWatcher(_watchDir);

                _jobHandle = JobObject.CreateKillOnCloseJob();
                WinForms.Application.ApplicationExit += (s, e) => KillChild();
                AppDomain.CurrentDomain.ProcessExit += (s, e) => KillChild();

                if (!testMode)
                {
                    _pipeCts = new CancellationTokenSource();
                    StartPipeServer(_pipeCts.Token);
                    _updateTimer.Start();
                    Task.Run(async () =>
                    {
                        await Task.Delay(15000).ConfigureAwait(false);
                        if (!_exiting) CheckForUpdatesAsync(false);
                    });
                }

                StartCli();

                if (startupSendPaths != null && !testMode)
                {
                    MarshalToUi(() => HandleSendPaths(startupSendPaths.ToArray()));
                }
            }

            private void RefreshLocalIps()
            {
                lock (_localIps)
                {
                    _localIps.Clear();
                    _lanIps.Clear();
                    _localIps.Add("127.0.0.1");
                    _localIps.Add("::1");
                    try
                    {
                        foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
                        {
                            if (ni.OperationalStatus != OperationalStatus.Up) continue;
                            if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                            var props = ni.GetIPProperties();
                            bool hasGateway = props.GatewayAddresses.Any(g =>
                                g.Address != null && g.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.Any.Equals(g.Address));
                            foreach (UnicastIPAddressInformation ua in props.UnicastAddresses)
                            {
                                if (ua.Address.AddressFamily == AddressFamily.InterNetwork)
                                {
                                    string ip = ua.Address.ToString();
                                    _localIps.Add(ip);
                                    if (hasGateway) _lanIps.Add(ip);
                                }
                            }
                        }
                    }
                    catch { }
                }
            }

            private void LoadOwnFingerprint()
            {
                try
                {
                    string pemPath = System.IO.Path.Combine(_configDir, "identity.pem");
                    if (!File.Exists(pemPath)) return;
                    string pem = File.ReadAllText(pemPath, Encoding.ASCII);
                    Match m = Regex.Match(pem, @"-----BEGIN CERTIFICATE-----(.+?)-----END CERTIFICATE-----", RegexOptions.Singleline);
                    if (!m.Success) return;
                    string b64 = Regex.Replace(m.Groups[1].Value, @"\s+", "");
                    byte[] der = Convert.FromBase64String(b64);
                    using (var sha = SHA256.Create())
                    {
                        byte[] hash = sha.ComputeHash(der);
                        var sb = new StringBuilder(64);
                        foreach (byte b in hash) sb.Append(b.ToString("X2"));
                        _ownFingerprint = sb.ToString();
                    }
                }
                catch { }
            }

            private static string GuessDeviceKind(string alias)
            {
                if (string.IsNullOrEmpty(alias)) return "unknown";
                string low = alias.ToLowerInvariant();
                if (low.Contains("pc") || low.Contains("dell") || low.Contains("hp") || low.Contains("lenovo") || low.Contains("laptop") || low.Contains("desktop") || low.Contains("mac"))
                    return "desktop";
                return "mobile";
            }

            private void LoadPairedDevices()
            {
                try
                {
                    string path = System.IO.Path.Combine(_configDir, "paired-v2.json");
                    if (!File.Exists(path)) return;
                    var ser = new JavaScriptSerializer();
                    var root = ser.Deserialize<Dictionary<string, object>>(File.ReadAllText(path, Encoding.UTF8));
                    if (root == null || !root.ContainsKey("devices")) return;
                    var devices = root["devices"] as Dictionary<string, object>;
                    if (devices == null) return;

                    lock (_devicesLock)
                    {
                        foreach (var kv in devices)
                        {
                            var info = kv.Value as Dictionary<string, object>;
                            if (info == null) continue;
                            string alias = info.ContainsKey("alias") ? Convert.ToString(info["alias"]) : "Unknown";
                            var channels = info.ContainsKey("channels") ? info["channels"] as System.Collections.ArrayList : null;
                            if (channels == null) continue;
                            foreach (object chObj in channels)
                            {
                                var ch = chObj as Dictionary<string, object>;
                                if (ch == null || !ch.ContainsKey("host")) continue;
                                string host = Convert.ToString(ch["host"]);
                                if (string.IsNullOrWhiteSpace(host) || host.Contains(":")) continue;
                                int port = ch.ContainsKey("port") ? Convert.ToInt32(ch["port"]) : 53317;
                                bool isSelf;
                                lock (_localIps) { isSelf = _localIps.Contains(host); }
                                if (isSelf) continue;

                                DeviceEntry existing;
                                if (_devicesByIp.TryGetValue(host, out existing))
                                {
                                    existing.IsPaired = true;
                                    if (string.IsNullOrWhiteSpace(existing.Alias)) existing.Alias = alias;
                                    existing.Port = port;
                                }
                                else
                                {
                                    // Do not re-add a stale IP from paired-v2.json that was already migrated to a new IP.
                                    if (_migratedStaleIps.Contains(host)) break;
                                    bool alreadyOnline = _devicesByIp.Values.Any(d =>
                                        d.IsPaired && d.IsOnline &&
                                        string.Equals(d.Alias, alias, StringComparison.OrdinalIgnoreCase));
                                    if (alreadyOnline) break;

                                    _devicesByIp[host] = new DeviceEntry
                                    {
                                        Alias = alias,
                                        Ip = host,
                                        Port = port,
                                        IsPaired = true,
                                        IsOnline = false,
                                        DeviceKind = GuessDeviceKind(alias),
                                        LastSeenUtc = DateTime.MinValue
                                    };
                                }
                                break;
                            }
                        }
                    }
                }
                catch { }
            }

            public List<DeviceEntry> GetDevicesSnapshot()
            {
                lock (_devicesLock)
                {
                    return _devicesByIp.Values
                        .Select(d => new DeviceEntry
                        {
                            Alias = d.Alias,
                            Ip = d.Ip,
                            Port = d.Port,
                            IsPaired = d.IsPaired,
                            IsOnline = d.IsOnline,
                            DeviceKind = d.DeviceKind,
                            LastSeenUtc = d.LastSeenUtc
                        })
                        .OrderByDescending(d => d.IsOnline)
                        .ThenByDescending(d => d.IsPaired)
                        .ThenBy(d => d.Alias, StringComparer.OrdinalIgnoreCase)
                        .ToList();
                }
            }

            public void TriggerDiscoveryScan(bool deepSubnetSweep)
            {
                if (Interlocked.Exchange(ref _scanRunning, 1) == 1)
                    return;

                LoadPairedDevices();
                RefreshLocalIps();
                if (_ownFingerprint == null) LoadOwnFingerprint();

                NotifyScanState(true, deepSubnetSweep ? "Scanning Wi-Fi subnet..." : "Scanning nearby devices...");

                Task.Run(async () =>
                {
                    try
                    {
                        SendMulticastAnnouncement();

                        List<DeviceEntry> known;
                        lock (_devicesLock)
                        {
                            known = _devicesByIp.Values.Select(d => new DeviceEntry { Ip = d.Ip, Port = d.Port }).ToList();
                        }
                        var knownTasks = known.Select(t => ProbeTcpAsync(t.Ip, t.Port, 350, true)).ToArray();

                        if (deepSubnetSweep)
                        {
                            string[] sweepBaseIps;
                            lock (_localIps)
                            {
                                sweepBaseIps = (_lanIps.Count > 0 ? _lanIps : _localIps.Where(ip => ip != "127.0.0.1" && ip != "::1")).ToArray();
                            }

                            var candidateIps = new List<string>();
                            var seen = new HashSet<string>(known.Select(k => k.Ip), StringComparer.OrdinalIgnoreCase);
                            foreach (string localIp in sweepBaseIps)
                            {
                                seen.Add(localIp);
                                string[] octets = localIp.Split('.');
                                if (octets.Length != 4) continue;
                                string prefix = octets[0] + "." + octets[1] + "." + octets[2] + ".";
                                for (int h = 1; h <= 254; h++)
                                {
                                    string ip = prefix + h;
                                    if (seen.Add(ip)) candidateIps.Add(ip);
                                }
                            }

                            var sem = new SemaphoreSlim(64);
                            var sweepTasks = candidateIps.Select(async ip =>
                            {
                                await sem.WaitAsync().ConfigureAwait(false);
                                try { await ProbeTcpAsync(ip, _ownPort, 260, false).ConfigureAwait(false); }
                                finally { sem.Release(); }
                            }).ToArray();

                            await Task.WhenAll(knownTasks).ConfigureAwait(false);
                            await Task.WhenAll(sweepTasks).ConfigureAwait(false);
                            sem.Dispose();
                        }
                        else
                        {
                            await Task.WhenAll(knownTasks).ConfigureAwait(false);
                        }

                        NotifyDevicesChanged();
                    }
                    finally
                    {
                        Interlocked.Exchange(ref _scanRunning, 0);
                        NotifyScanState(false, null);
                    }
                });
            }

            private void SendMulticastAnnouncement()
            {
                if (string.IsNullOrEmpty(_ownFingerprint)) return;
                var ser = new JavaScriptSerializer();
                var msg = new Dictionary<string, object>
                {
                    { "alias", _ownAlias },
                    { "version", "2.2" },
                    { "deviceModel", "CLI" },
                    { "deviceType", "headless" },
                    { "fingerprint", _ownFingerprint },
                    { "port", _ownPort },
                    { "protocol", "https" },
                    { "download", false }
                };
                byte[] payload = Encoding.UTF8.GetBytes(ser.Serialize(msg));
                var multicastEp = new IPEndPoint(IPAddress.Parse("224.0.0.167"), 53317);

                string[] myIps;
                lock (_localIps) { myIps = _localIps.Where(ip => ip != "127.0.0.1" && ip != "::1").ToArray(); }
                foreach (string ipStr in myIps)
                {
                    try
                    {
                        using (var udp = new UdpClient(new IPEndPoint(IPAddress.Parse(ipStr), 0)))
                        {
                            udp.Send(payload, payload.Length, multicastEp);
                        }
                    }
                    catch { }
                }
            }

            private async Task ProbeTcpAsync(string ip, int port, int timeoutMs, bool updateExistingIfOffline)
            {
                bool ok = false;
                try
                {
                    using (var client = new TcpClient())
                    {
                        var connectTask = client.ConnectAsync(ip, port);
                        var done = await Task.WhenAny(connectTask, Task.Delay(timeoutMs)).ConfigureAwait(false);
                        ok = (done == connectTask && client.Connected);
                    }
                }
                catch { ok = false; }

                bool changed = false;
                lock (_devicesLock)
                {
                    DeviceEntry d;
                    if (_devicesByIp.TryGetValue(ip, out d))
                    {
                        if (d.IsOnline != ok && (ok || updateExistingIfOffline))
                        {
                            d.IsOnline = ok;
                            changed = true;
                        }
                        if (ok) d.LastSeenUtc = DateTime.UtcNow;
                    }
                    else if (ok)
                    {
                        _devicesByIp[ip] = new DeviceEntry
                        {
                            Alias = "Device (" + ip + ")",
                            Ip = ip,
                            Port = port,
                            IsPaired = false,
                            IsOnline = true,
                            DeviceKind = "unknown",
                            LastSeenUtc = DateTime.UtcNow
                        };
                        changed = true;
                    }
                }
                if (changed) NotifyDevicesChanged();
            }

            private void NotifyDevicesChanged()
            {
                MarshalToUi(() =>
                {
                    var handler = DevicesChanged;
                    if (handler != null) handler();
                });
            }

            private void NotifyScanState(bool scanning, string text)
            {
                MarshalToUi(() =>
                {
                    var handler = ScanStateChanged;
                    if (handler != null) handler(scanning, text);
                });
            }

            private void ConfigureWatcher(string path)
            {
                try
                {
                    if (_watcher != null)
                    {
                        _watcher.EnableRaisingEvents = false;
                        _watcher.Dispose();
                        _watcher = null;
                    }
                    if (!Directory.Exists(path)) return;
                    _watchDir = path;
                    _watcher = new FileSystemWatcher(path)
                    {
                        IncludeSubdirectories = false,
                        NotifyFilter = NotifyFilters.FileName | NotifyFilters.CreationTime
                    };
                    _watcher.Created += (s, e) => RecordPendingFile(e.FullPath);
                    _watcher.Renamed += (s, e) => RecordPendingFile(e.FullPath);
                    _watcher.EnableRaisingEvents = true;
                }
                catch { }
            }

            private void RecordPendingFile(string fullPath)
            {
                DateTime nowUtc = DateTime.UtcNow;
                _pendingFiles[fullPath] = nowUtc;
                if (_pendingFiles.Count > 64)
                {
                    foreach (var kv in _pendingFiles)
                    {
                        if ((nowUtc - kv.Value).TotalMinutes > 10)
                        {
                            DateTime ignored;
                            _pendingFiles.TryRemove(kv.Key, out ignored);
                        }
                    }
                }
            }

            private void StartPipeServer(CancellationToken token)
            {
                Task.Run(async () =>
                {
                    var ser = new JavaScriptSerializer();
                    while (!token.IsCancellationRequested && !_exiting)
                    {
                        bool delayAfterError = false;
                        try
                        {
                            using (var server = new NamedPipeServerStream(
                                Program.PipeName,
                                PipeDirection.In,
                                1,
                                PipeTransmissionMode.Byte,
                                PipeOptions.Asynchronous))
                            {
                                await server.WaitForConnectionAsync(token).ConfigureAwait(false);
                                using (var reader = new StreamReader(server, Encoding.UTF8))
                                {
                                    string line = await reader.ReadLineAsync().ConfigureAwait(false);
                                    if (!string.IsNullOrEmpty(line))
                                    {
                                        var req = ser.Deserialize<PipeRequest>(line);
                                        if (req != null)
                                        {
                                            MarshalToUi(() =>
                                            {
                                                if (req.Command == "exit")
                                                    ShutdownAndExit();
                                                else if (req.Command == "send_paths")
                                                    HandleSendPaths(req.Paths ?? new string[0]);
                                                else
                                                    OpenMainWindow();
                                            });
                                        }
                                    }
                                }
                            }
                        }
                        catch (OperationCanceledException) { break; }
                        catch { delayAfterError = true; }
                        if (delayAfterError)
                            await Task.Delay(250).ConfigureAwait(false);
                    }
                });
            }

            private void StartCli()
            {
                if (_exiting || _interactiveConsoleActive) return;

                if (!File.Exists(_cliExe))
                {
                    ShowToast("LocalSend Lite", "localsend-cli.exe not found next to LocalSendLite.exe.", WinForms.ToolTipIcon.Error);
                    return;
                }

                _lastStartUtc = DateTime.UtcNow;
                var psi = new ProcessStartInfo
                {
                    FileName = _cliExe,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    RedirectStandardInput = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8
                };

                var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
                proc.OutputDataReceived += (s, e) => { if (e.Data != null) HandleOutputLine(e.Data); };
                proc.ErrorDataReceived += (s, e) => { };
                proc.Exited += (s, e) => HandleCliExited();

                _cliProcess = proc;
                try
                {
                    proc.Start();
                    if (_jobHandle != IntPtr.Zero)
                        JobObject.AssignProcess(_jobHandle, proc.Handle);
                    proc.BeginOutputReadLine();
                    proc.BeginErrorReadLine();
                }
                catch (Exception ex)
                {
                    ShowToast("LocalSend Lite", "Failed to start localsend-cli: " + ex.Message, WinForms.ToolTipIcon.Error);
                }
            }

            private void HandleCliExited()
            {
                if (_exiting || _interactiveConsoleActive) return;

                if (_testMode)
                {
                    MarshalToUi(() =>
                    {
                        FlushMessage();
                        FixPendingFileTimestampsAndNotify();
                        ShutdownAndExit();
                    });
                    return;
                }

                if ((DateTime.UtcNow - _lastStartUtc).TotalSeconds > 60)
                    _restartAttempts = 0;

                if (_restartAttempts >= 5)
                {
                    MarshalToUi(() =>
                    {
                        ShowToast("LocalSend Lite", "localsend-cli stopped unexpectedly after repeated retries.", WinForms.ToolTipIcon.Error);
                    });
                    return;
                }

                _restartAttempts++;
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    Thread.Sleep(2000 * _restartAttempts);
                    if (!_exiting && !_interactiveConsoleActive)
                        MarshalToUi(StartCli);
                });
            }

            private void HandleOutputLine(string rawLine)
            {
                string line = AnsiRegex.Replace(rawLine, string.Empty).TrimEnd('\r');

                MarshalToUi(() =>
                {
                    if (_collectingMsg)
                    {
                        if (line.StartsWith("  "))
                        {
                            if (_msgBuffer.Length > 0) _msgBuffer.Append("\r\n");
                            _msgBuffer.Append(line.Substring(2));
                            _msgFlushTimer.Stop();
                            _msgFlushTimer.Start();
                            return;
                        }
                        FlushMessage();
                    }

                    Match mAlias = AliasLineRegex.Match(line);
                    if (mAlias.Success)
                    {
                        _ownAlias = mAlias.Groups[1].Value.Trim();
                        _tray.Text = "LocalSend Lite (" + _ownAlias + ")";
                        return;
                    }

                    Match mPort = PortLineRegex.Match(line);
                    if (mPort.Success)
                    {
                        int p;
                        if (int.TryParse(mPort.Groups[1].Value, out p)) _ownPort = p;
                        return;
                    }

                    Match mDest = DestLineRegex.Match(line);
                    if (mDest.Success)
                    {
                        string dest = mDest.Groups[1].Value.Trim();
                        if (!string.IsNullOrEmpty(dest) && !string.Equals(dest, _watchDir, StringComparison.OrdinalIgnoreCase))
                            ConfigureWatcher(dest);
                        return;
                    }

                    Match mDisc = DiscoveryRegex.Match(line);
                    if (mDisc.Success)
                    {
                        string alias = mDisc.Groups[1].Value.Trim();
                        string ip = mDisc.Groups[2].Value.Trim();
                        if (!string.IsNullOrEmpty(ip) && !ip.Contains(":"))
                        {
                            bool isSelf;
                            lock (_localIps) { isSelf = _localIps.Contains(ip); }
                            if (!isSelf)
                            {
                                lock (_devicesLock)
                                {
                                    DeviceEntry existing;
                                    if (_devicesByIp.TryGetValue(ip, out existing))
                                    {
                                        existing.Alias = alias;
                                        existing.IsOnline = true;
                                        existing.DeviceKind = GuessDeviceKind(alias);
                                        existing.LastSeenUtc = DateTime.UtcNow;
                                    }
                                    else
                                    {
                                        // shortcut: localsend-cli stdout omits fingerprints, so migrate offline paired entries only when the alias is unique.
                                        bool migratedPaired = false;
                                        List<string> staleKeys = _devicesByIp
                                            .Where(kv => !kv.Value.IsOnline && kv.Value.IsPaired &&
                                                         string.Equals(kv.Value.Alias, alias, StringComparison.OrdinalIgnoreCase))
                                            .Select(kv => kv.Key)
                                            .ToList();
                                        if (staleKeys.Count == 1)
                                        {
                                            migratedPaired = true;
                                            _migratedStaleIps.Add(staleKeys[0]);
                                            _devicesByIp.Remove(staleKeys[0]);
                                        }
                                        _migratedStaleIps.Remove(ip);
                                        _devicesByIp[ip] = new DeviceEntry
                                        {
                                            Alias = alias,
                                            Ip = ip,
                                            Port = 53317,
                                            IsPaired = migratedPaired,
                                            IsOnline = true,
                                            DeviceKind = GuessDeviceKind(alias),
                                            LastSeenUtc = DateTime.UtcNow
                                        };
                                    }
                                }
                                NotifyDevicesChanged();
                            }
                        }
                        return;
                    }

                    Match msgMatch = MessageHeaderRegex.Match(line);
                    if (msgMatch.Success)
                    {
                        _collectingMsg = true;
                        _msgAlias = msgMatch.Groups[1].Value.Trim();
                        _msgBuffer.Clear();
                        _msgFlushTimer.Stop();
                        _msgFlushTimer.Start();
                        return;
                    }

                    Match recvMatch = ReceivedRegex.Match(line);
                    if (recvMatch.Success)
                    {
                        string alias = recvMatch.Groups[1].Value.Trim();
                        string detail = recvMatch.Groups[2].Value.Trim();
                        _pendingNotifications.Enqueue(Tuple.Create(alias, detail));
                        _fileFixTimer.Stop();
                        _fileFixTimer.Start();
                    }
                });
            }

            private void FlushMessage()
            {
                _msgFlushTimer.Stop();
                if (!_collectingMsg) return;

                string alias = _msgAlias ?? "LocalSend";
                string text = _msgBuffer.ToString();
                _collectingMsg = false;
                _msgAlias = null;
                _msgBuffer.Clear();

                if (string.IsNullOrEmpty(text)) return;

                _lastCopiedText = text;
                _lastMsgItem.Enabled = true;
                bool copied = CopyToClipboard(text);
                string preview = text.Length > 100 ? text.Substring(0, 100) + "..." : text;
                string title = copied ? "LocalSend • Copied from " + alias : "LocalSend • Message from " + alias;
                ShowToast(title, preview, WinForms.ToolTipIcon.Info);
            }

            private void FixPendingFileTimestampsAndNotify()
            {
                _fileFixTimer.Stop();
                DateTime nowUtc = DateTime.UtcNow;

                foreach (string key in _pendingFiles.Keys)
                {
                    DateTime recordedUtc;
                    if (!_pendingFiles.TryRemove(key, out recordedUtc)) continue;
                    // Ignore stale entries (e.g. older browser downloads); shortcut: localsend-cli omits filenames from its Received summary, so use a 90s window.
                    if ((nowUtc - recordedUtc).TotalSeconds > 90) continue;
                    try
                    {
                        if (!File.Exists(key)) continue;
                        DateTime createdUtc = File.GetCreationTimeUtc(key);
                        DateTime modifiedUtc = File.GetLastWriteTimeUtc(key);
                        if ((nowUtc - createdUtc).TotalSeconds <= 90 && (createdUtc - modifiedUtc).TotalSeconds > 10)
                        {
                            File.SetLastWriteTimeUtc(key, createdUtc);
                            File.SetLastAccessTimeUtc(key, createdUtc);
                        }
                    }
                    catch { }
                }

                Tuple<string, string> note;
                while (_pendingNotifications.TryDequeue(out note))
                {
                    ShowToast("LocalSend • " + note.Item1, "Received " + note.Item2, WinForms.ToolTipIcon.Info);
                }
            }

            private void HandleSendPaths(string[] rawPaths)
            {
                string[] valid = (rawPaths ?? new string[0])
                    .Where(p => !string.IsNullOrWhiteSpace(p) && (File.Exists(p) || Directory.Exists(p)))
                    .ToArray();

                if (valid.Length == 0)
                {
                    PromptAndSendFiles();
                    return;
                }
                OpenSendPicker(SendPayload.FromPaths(valid));
            }

            public void OpenMainWindow()
            {
                if (_openPicker != null)
                {
                    _openPicker.Activate();
                    return;
                }
                if ((DateTime.UtcNow - _lastUpdateCheckUtc).TotalHours >= 6)
                    CheckForUpdatesAsync(false);
                OpenSendPicker(new SendPayload { IsText = false, Paths = new string[0], FileCount = 0, TotalBytes = 0 });
            }

            private void HandleUpdateMenuClick()
            {
                if (_availableUpdate != null)
                {
                    PromptAndInstallUpdate();
                    return;
                }
                CheckForUpdatesAsync(true);
            }

            public static UpdateInfo ParseLatestReleaseJson(string json, string currentVersionText)
            {
                if (string.IsNullOrWhiteSpace(json)) return null;
                var ser = new JavaScriptSerializer();
                var root = ser.Deserialize<Dictionary<string, object>>(json);
                if (root == null || !root.ContainsKey("tag_name")) return null;
                if (root.ContainsKey("draft") && Convert.ToBoolean(root["draft"])) return null;
                if (root.ContainsKey("prerelease") && Convert.ToBoolean(root["prerelease"])) return null;

                string tag = (Convert.ToString(root["tag_name"]) ?? "").Trim();
                string verText = tag.TrimStart('v', 'V');
                if (verText.Contains("-")) return null;
                Version latestVer;
                Version currentVer;
                if (!Version.TryParse(NormalizeVersion(verText), out latestVer)) return null;
                if (!Version.TryParse(NormalizeVersion(currentVersionText), out currentVer)) return null;
                if (latestVer <= currentVer) return null;

                string htmlUrl = root.ContainsKey("html_url") ? Convert.ToString(root["html_url"]) : ("https://github.com/" + Program.UpdateRepo + "/releases/latest");
                string zipUrl = null;
                string zipSha256 = null;
                var assets = root.ContainsKey("assets") ? root["assets"] as System.Collections.ArrayList : null;
                if (assets != null)
                {
                    foreach (object aObj in assets)
                    {
                        var asset = aObj as Dictionary<string, object>;
                        if (asset == null) continue;
                        string name = asset.ContainsKey("name") ? Convert.ToString(asset["name"]) : "";
                        string url = asset.ContainsKey("browser_download_url") ? Convert.ToString(asset["browser_download_url"]) : "";
                        if (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(url))
                        {
                            zipUrl = url;
                            if (asset.ContainsKey("digest"))
                            {
                                string digest = Convert.ToString(asset["digest"]) ?? "";
                                if (digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                                {
                                    string hex = digest.Substring(7).Trim();
                                    if (Regex.IsMatch(hex, @"^[0-9A-Fa-f]{64}$"))
                                        zipSha256 = hex.ToUpperInvariant();
                                }
                            }
                            break;
                        }
                    }
                }
                return new UpdateInfo
                {
                    VersionTag = tag,
                    ParsedVersion = latestVer,
                    HtmlUrl = htmlUrl,
                    ZipDownloadUrl = zipUrl,
                    ZipSha256 = zipSha256
                };
            }

            private static string NormalizeVersion(string v)
            {
                if (string.IsNullOrWhiteSpace(v)) return "0.0.0";
                v = v.Trim().TrimStart('v', 'V');
                string[] parts = v.Split('.');
                if (parts.Length == 1) return v + ".0.0";
                if (parts.Length == 2) return v + ".0";
                return v;
            }

            public void CheckForUpdatesAsync(bool manual)
            {
                if (_testMode || _exiting) return;
                if (Interlocked.Exchange(ref _updateCheckRunning, 1) == 1) return;

                Task.Run(() =>
                {
                    try
                    {
                        ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                        var req = (HttpWebRequest)WebRequest.Create(Program.LatestReleaseApi);
                        req.Method = "GET";
                        req.UserAgent = "LocalSendLite/" + Program.AppVersion;
                        req.Accept = "application/vnd.github+json";
                        req.Timeout = 7000;
                        req.ReadWriteTimeout = 7000;

                        string body;
                        using (var resp = (HttpWebResponse)req.GetResponse())
                        using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                        {
                            body = sr.ReadToEnd();
                        }
                        // Record check timestamp only after a successful response so offline bootups retry on next window open.
                        _lastUpdateCheckUtc = DateTime.UtcNow;

                        UpdateInfo info = ParseLatestReleaseJson(body, Program.AppVersion);
                        MarshalToUi(() =>
                        {
                            if (info != null)
                            {
                                _availableUpdate = info;
                                _updateItem.Text = "Update available (" + info.VersionTag + ")...";
                                if (!_updateItem.Font.Bold)
                                    _updateItem.Font = new Drawing.Font(_updateItem.Font, Drawing.FontStyle.Bold);
                                var h = UpdateAvailableChanged;
                                if (h != null) h(info);

                                if (manual || !string.Equals(_notifiedUpdateTag, info.VersionTag, StringComparison.OrdinalIgnoreCase))
                                {
                                    _notifiedUpdateTag = info.VersionTag;
                                    ShowUpdateToast(
                                        "LocalSend Lite update available (" + info.VersionTag + ")",
                                        "Click here or open LocalSend Lite to update from GitHub.");
                                }
                            }
                            else if (manual)
                            {
                                ShowToast("LocalSend Lite", "You are on the latest version (v" + Program.AppVersion + ").", WinForms.ToolTipIcon.Info);
                            }
                        });
                    }
                    catch (Exception ex)
                    {
                        if (manual)
                            ShowToast("LocalSend Lite", "Could not check GitHub updates: " + ex.Message, WinForms.ToolTipIcon.Warning);
                    }
                    finally
                    {
                        Interlocked.Exchange(ref _updateCheckRunning, 0);
                    }
                });
            }

            public void PromptAndInstallUpdate()
            {
                UpdateInfo info = _availableUpdate;
                if (info == null) return;

                string msg = "A new version of LocalSend Lite (" + info.VersionTag + ") is available on GitHub.\n"
                    + "Current version: v" + Program.AppVersion + "\n\n"
                    + (string.IsNullOrEmpty(info.ZipDownloadUrl)
                        ? "Open the GitHub release page to download it?"
                        : "Download and install the update now? (Your settings and Downloads stay untouched.)");

                var choice = WinForms.MessageBox.Show(
                    msg,
                    "LocalSend Lite — Update Available",
                    WinForms.MessageBoxButtons.YesNo,
                    WinForms.MessageBoxIcon.Information);

                if (choice != WinForms.DialogResult.Yes) return;

                string updateScript = System.IO.Path.Combine(Program.BaseDir, "source", "update.ps1");
                string allowedPrefix = "https://github.com/" + Program.UpdateRepo + "/releases/download/";
                if (string.IsNullOrEmpty(info.ZipDownloadUrl)
                    || !File.Exists(updateScript)
                    || !info.ZipDownloadUrl.StartsWith(allowedPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.IsNullOrEmpty(info.HtmlUrl) && info.HtmlUrl.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase))
                    {
                        try { Process.Start(info.HtmlUrl); } catch { }
                    }
                    return;
                }

                string safeTag = Regex.Replace(info.VersionTag ?? "latest", @"[^A-Za-z0-9._-]", "");
                if (string.IsNullOrEmpty(safeTag)) safeTag = "latest";
                string safeUrl = info.ZipDownloadUrl.Replace("\"", "");
                string shaArg = !string.IsNullOrEmpty(info.ZipSha256)
                    ? " -ExpectedSha256 \"" + info.ZipSha256 + "\""
                    : "";

                try
                {
                    var psi = new ProcessStartInfo
                    {
                        FileName = "powershell.exe",
                        Arguments = "-NoProfile -ExecutionPolicy Bypass -File \"" + updateScript + "\" -DownloadUrl \"" + safeUrl + "\" -TargetTag \"" + safeTag + "\"" + shaArg,
                        UseShellExecute = true,
                        WindowStyle = ProcessWindowStyle.Normal
                    };
                    Process.Start(psi);
                }
                catch (Exception ex)
                {
                    ShowToast("LocalSend Lite", "Failed to start updater: " + ex.Message, WinForms.ToolTipIcon.Error);
                }
            }

            public Tuple<bool, string> ToggleFavoriteDevice(DeviceEntry target)
            {
                if (target == null || string.IsNullOrWhiteSpace(target.Ip))
                    return Tuple.Create(false, "Invalid device.");

                string path = System.IO.Path.Combine(_configDir, "paired-v2.json");
                var ser = new JavaScriptSerializer();

                try
                {
                    if (target.IsPaired)
                    {
                        var removedHosts = new List<string> { target.Ip };
                        PauseCliForConfigWrite(() =>
                        {
                            Dictionary<string, object> root = ReadPairedRoot(path, ser);
                            var devices = (Dictionary<string, object>)root["devices"];
                            string removeKey = null;
                            var aliasMatches = new List<string>();
                            foreach (var kv in devices)
                            {
                                var info = kv.Value as Dictionary<string, object>;
                                if (info == null) continue;
                                string alias = info.ContainsKey("alias") ? Convert.ToString(info["alias"]) : "";
                                var channels = info.ContainsKey("channels") ? info["channels"] as System.Collections.ArrayList : null;
                                if (channels != null)
                                {
                                    foreach (object chObj in channels)
                                    {
                                        var ch = chObj as Dictionary<string, object>;
                                        if (ch != null && ch.ContainsKey("host") &&
                                            string.Equals(Convert.ToString(ch["host"]), target.Ip, StringComparison.OrdinalIgnoreCase))
                                        {
                                            removeKey = kv.Key;
                                            break;
                                        }
                                    }
                                }
                                if (removeKey != null) break;
                                if (string.Equals(alias, target.Alias, StringComparison.OrdinalIgnoreCase))
                                    aliasMatches.Add(kv.Key);
                            }
                            if (removeKey == null && aliasMatches.Count == 1)
                                removeKey = aliasMatches[0];

                            if (removeKey != null)
                            {
                                var info = devices[removeKey] as Dictionary<string, object>;
                                var channels = (info != null && info.ContainsKey("channels")) ? info["channels"] as System.Collections.ArrayList : null;
                                if (channels != null)
                                {
                                    foreach (object chObj in channels)
                                    {
                                        var ch = chObj as Dictionary<string, object>;
                                        if (ch != null && ch.ContainsKey("host"))
                                            removedHosts.Add(Convert.ToString(ch["host"]));
                                    }
                                }
                                devices.Remove(removeKey);
                            }
                            WritePairedDevicesAtomic(path, ser.Serialize(root));
                        });

                        lock (_devicesLock)
                        {
                            DeviceEntry d;
                            if (_devicesByIp.TryGetValue(target.Ip, out d)) d.IsPaired = false;
                            foreach (string h in removedHosts)
                                _migratedStaleIps.Remove(h);
                        }
                        NotifyDevicesChanged();
                        return Tuple.Create(true, "Removed " + target.Alias + " from favorites.");
                    }
                    else
                    {
                        // Fetch the peer certificate BEFORE stopping localsend-cli so a failed probe never interrupts receiving.
                        string fp = FetchPeerCertFingerprint(target.Ip, target.Port > 0 ? target.Port : 53317);
                        if (string.IsNullOrEmpty(fp))
                            return Tuple.Create(false, "Could not read TLS certificate from " + target.Ip + ". Open CLI console and press P once.");

                        PauseCliForConfigWrite(() =>
                        {
                            Dictionary<string, object> root = ReadPairedRoot(path, ser);
                            var devices = (Dictionary<string, object>)root["devices"];
                            devices[fp] = new Dictionary<string, object>
                            {
                                { "alias", target.Alias ?? target.Ip },
                                {
                                    "channels", new object[]
                                    {
                                        new Dictionary<string, object>
                                        {
                                            { "host", target.Ip },
                                            { "port", target.Port > 0 ? target.Port : 53317 },
                                            { "protocol", "HTTPS" }
                                        }
                                    }
                                }
                            };
                            WritePairedDevicesAtomic(path, ser.Serialize(root));
                        });

                        lock (_devicesLock)
                        {
                            DeviceEntry d;
                            if (_devicesByIp.TryGetValue(target.Ip, out d)) d.IsPaired = true;
                            _migratedStaleIps.Remove(target.Ip);
                        }
                        NotifyDevicesChanged();
                        return Tuple.Create(true, "Hearted " + target.Alias + "! Future incoming files will auto-accept.");
                    }
                }
                catch (Exception ex)
                {
                    return Tuple.Create(false, "Favorite update failed: " + ex.Message);
                }
            }

            private static Dictionary<string, object> ReadPairedRoot(string path, JavaScriptSerializer ser)
            {
                Dictionary<string, object> root = null;
                if (File.Exists(path))
                    root = ser.Deserialize<Dictionary<string, object>>(File.ReadAllText(path, Encoding.UTF8));
                if (root == null) root = new Dictionary<string, object>();
                root["version"] = 1;
                if (!root.ContainsKey("devices") || !(root["devices"] is Dictionary<string, object>))
                    root["devices"] = new Dictionary<string, object>();
                return root;
            }

            private void PauseCliForConfigWrite(Action writeAction)
            {
                if (_exiting || _interactiveConsoleActive)
                {
                    writeAction();
                    return;
                }
                _interactiveConsoleActive = true;
                try
                {
                    KillChild();
                    Thread.Sleep(150);
                    writeAction();
                }
                finally
                {
                    _interactiveConsoleActive = false;
                    if (!_exiting) MarshalToUi(StartCli);
                }
            }

            private static void WritePairedDevicesAtomic(string targetPath, string json)
            {
                string dir = System.IO.Path.GetDirectoryName(targetPath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
                string tmp = targetPath + ".tmp";
                File.WriteAllText(tmp, json, new UTF8Encoding(false));
                if (File.Exists(targetPath))
                    File.Replace(tmp, targetPath, null);
                else
                    File.Move(tmp, targetPath);
            }

            private static string FetchPeerCertFingerprint(string host, int port)
            {
                // 1. Try native .NET SslStream (works with TLS 1.2 servers that don't require client cert before ServerHello/Certificate).
                try
                {
                    string fp = null;
                    using (var tcp = new TcpClient())
                    {
                        var ar = tcp.BeginConnect(host, port, null, null);
                        if (!ar.AsyncWaitHandle.WaitOne(2000)) return null;
                        tcp.EndConnect(ar);
                        using (var ssl = new SslStream(tcp.GetStream(), false, (s, cert, chain, errs) =>
                        {
                            if (cert != null)
                            {
                                using (var sha = SHA256.Create())
                                {
                                    byte[] hash = sha.ComputeHash(cert.GetRawCertData());
                                    var sb = new StringBuilder(64);
                                    foreach (byte b in hash) sb.Append(b.ToString("X2"));
                                    fp = sb.ToString();
                                }
                            }
                            return false;
                        }))
                        {
                            try { ssl.AuthenticateAsClient("localhost", null, SslProtocols.Tls12, false); } catch { }
                        }
                    }
                    if (!string.IsNullOrEmpty(fp) && fp.Length == 64) return fp;
                }
                catch { }

                // 2. Fallback for TLS 1.3 rustls/LocalSend 1.18+ servers (Schannel in .NET 4.x cannot complete TLS 1.3 cert-req handshake):
                //    use python if installed on PATH to grab the exact DER SHA-256 fingerprint.
                try
                {
                    IPAddress parsed;
                    if (!IPAddress.TryParse(host, out parsed)) return null;
                    string script = "import ssl,socket,hashlib,sys;"
                        + "c=ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT);c.check_hostname=False;c.verify_mode=ssl.CERT_NONE;"
                        + "s=socket.create_connection((sys.argv[1],int(sys.argv[2])),2);"
                        + "w=c.wrap_socket(s,server_hostname='localhost');"
                        + "print(hashlib.sha256(w.getpeercert(binary_form=True)).hexdigest().upper());w.close()";
                    var psi = new ProcessStartInfo
                    {
                        FileName = "python",
                        Arguments = "-c \"" + script + "\" " + parsed.ToString() + " " + port,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true
                    };
                    using (var p = Process.Start(psi))
                    {
                        var outTask = p.StandardOutput.ReadToEndAsync();
                        var errTask = p.StandardError.ReadToEndAsync();
                        if (!p.WaitForExit(3500))
                        {
                            try { p.Kill(); } catch { }
                            return null;
                        }
                        if (!outTask.Wait(500)) return null;
                        string outStr = outTask.Result.Trim();
                        if (Regex.IsMatch(outStr, @"^[0-9A-F]{64}$")) return outStr;
                    }
                }
                catch { }
                return null;
            }

            public void PromptAndSendFiles()
            {
                using (var dlg = new WinForms.OpenFileDialog())
                {
                    dlg.Title = "LocalSend Lite — Select file(s)";
                    dlg.Multiselect = true;
                    dlg.Filter = "All files (*.*)|*.*";
                    if (dlg.ShowDialog() == WinForms.DialogResult.OK && dlg.FileNames.Length > 0)
                        OpenSendPicker(SendPayload.FromPaths(dlg.FileNames));
                }
            }

            public void PromptAndSendFolder()
            {
                using (var dlg = new WinForms.FolderBrowserDialog())
                {
                    dlg.Description = "LocalSend Lite — Select a folder";
                    dlg.ShowNewFolderButton = false;
                    if (dlg.ShowDialog() == WinForms.DialogResult.OK && !string.IsNullOrWhiteSpace(dlg.SelectedPath))
                        OpenSendPicker(SendPayload.FromPaths(new[] { dlg.SelectedPath }));
                }
            }

            public void PromptAndSendClipboard()
            {
                string text = null;
                try { if (WinForms.Clipboard.ContainsText()) text = WinForms.Clipboard.GetText(); } catch { }
                if (string.IsNullOrEmpty(text))
                {
                    ShowToast("LocalSend Lite", "Clipboard does not contain text.", WinForms.ToolTipIcon.Warning);
                    return;
                }
                OpenSendPicker(new SendPayload { IsText = true, Text = text });
            }

            private void OpenSendPicker(SendPayload payload)
            {
                if (_openPicker != null)
                {
                    _openPicker.UpdatePayload(payload);
                    _openPicker.Activate();
                    return;
                }

                var win = new SendPickerWindow(this, payload, _cliExe, _ownPort, GetDevicesSnapshot());
                _openPicker = win;
                win.Closed += (s, e) =>
                {
                    if (_openPicker == win) _openPicker = null;
                    GC.Collect(1, GCCollectionMode.Optimized);
                };
                WinForms.Integration.ElementHost.EnableModelessKeyboardInterop(win);
                win.Show();
                win.Activate();
            }

            private void OpenInteractiveConsole()
            {
                if (_interactiveConsoleActive) return;
                _interactiveConsoleActive = true;
                KillChild();

                Task.Run(() =>
                {
                    try
                    {
                        var psi = new ProcessStartInfo { FileName = _cliExe, UseShellExecute = true, CreateNoWindow = false };
                        using (var p = Process.Start(psi))
                            if (p != null) p.WaitForExit();
                    }
                    catch (Exception ex)
                    {
                        MarshalToUi(() => ShowToast("LocalSend Lite", "Failed to open console: " + ex.Message, WinForms.ToolTipIcon.Error));
                    }
                    finally
                    {
                        _interactiveConsoleActive = false;
                        MarshalToUi(() => { LoadPairedDevices(); StartCli(); });
                    }
                });
            }

            private static void OpenFolder(string path)
            {
                try { if (Directory.Exists(path)) Process.Start("explorer.exe", path); } catch { }
            }

            private static bool CopyToClipboard(string text)
            {
                for (int i = 0; i < 6; i++)
                {
                    try { WinForms.Clipboard.SetText(text, WinForms.TextDataFormat.UnicodeText); return true; }
                    catch { Thread.Sleep(50); }
                }
                return false;
            }

            public void ShowToast(string title, string body, WinForms.ToolTipIcon icon)
            {
                if (_testMode) return;
                MarshalToUi(() =>
                {
                    try
                    {
                        _lastToastIsUpdate = false;
                        _tray.BalloonTipTitle = title;
                        _tray.BalloonTipText = string.IsNullOrEmpty(body) ? " " : body;
                        _tray.BalloonTipIcon = icon;
                        _tray.ShowBalloonTip(4000);
                    }
                    catch { }
                });
            }

            private void ShowUpdateToast(string title, string body)
            {
                if (_testMode) return;
                MarshalToUi(() =>
                {
                    try
                    {
                        _lastToastIsUpdate = true;
                        _tray.BalloonTipTitle = title;
                        _tray.BalloonTipText = string.IsNullOrEmpty(body) ? " " : body;
                        _tray.BalloonTipIcon = WinForms.ToolTipIcon.Info;
                        _tray.ShowBalloonTip(7000);
                    }
                    catch { }
                });
            }

            private void MarshalToUi(Action action)
            {
                if (_exiting) return;
                try
                {
                    if (_uiMarshal.IsDisposed) return;
                    if (_uiMarshal.InvokeRequired) _uiMarshal.BeginInvoke(action);
                    else action();
                }
                catch { }
            }

            private void KillChild()
            {
                try
                {
                    var p = _cliProcess;
                    _cliProcess = null;
                    if (p != null)
                    {
                        try { if (!p.HasExited) p.Kill(); } catch { }
                        p.Dispose();
                    }
                }
                catch { }
            }

            private void ShutdownAndExit()
            {
                if (_exiting) return;
                _exiting = true;
                try { if (_pipeCts != null) _pipeCts.Cancel(); } catch { }
                _msgFlushTimer.Stop();
                _fileFixTimer.Stop();
                _updateTimer.Stop();
                _updateTimer.Dispose();
                if (_watcher != null)
                {
                    _watcher.EnableRaisingEvents = false;
                    _watcher.Dispose();
                }
                if (_openPicker != null)
                {
                    try { _openPicker.Close(); } catch { }
                }
                try
                {
                    _menu.Close();
                    _menu.Dispose();
                }
                catch { }
                _tray.Visible = false;
                try { WinForms.Application.DoEvents(); } catch { }
                _tray.Dispose();
                _trayIcon.Dispose();
                KillChild();
                if (_jobHandle != IntPtr.Zero)
                {
                    JobObject.Close(_jobHandle);
                    _jobHandle = IntPtr.Zero;
                }
                _uiMarshal.Dispose();
                WinForms.Application.ExitThread();
            }
        }

        private sealed class DarkColorTable : WinForms.ProfessionalColorTable
        {
            private static readonly Drawing.Color Bg = Drawing.Color.FromArgb(23, 34, 33);       // official dark surface container
            private static readonly Drawing.Color Sel = Drawing.Color.FromArgb(30, 53, 50);      // official secondaryContainer
            private static readonly Drawing.Color Border = Drawing.Color.FromArgb(51, 74, 71);

            public override Drawing.Color ToolStripDropDownBackground { get { return Bg; } }
            public override Drawing.Color ImageMarginGradientBegin { get { return Bg; } }
            public override Drawing.Color ImageMarginGradientMiddle { get { return Bg; } }
            public override Drawing.Color ImageMarginGradientEnd { get { return Bg; } }
            public override Drawing.Color MenuBorder { get { return Border; } }
            public override Drawing.Color MenuItemBorder { get { return Drawing.Color.FromArgb(0, 137, 123); } }
            public override Drawing.Color MenuItemSelected { get { return Sel; } }
            public override Drawing.Color MenuItemSelectedGradientBegin { get { return Sel; } }
            public override Drawing.Color MenuItemSelectedGradientEnd { get { return Sel; } }
            public override Drawing.Color SeparatorDark { get { return Border; } }
            public override Drawing.Color SeparatorLight { get { return Border; } }
        }

        private sealed class DarkMenuRenderer : WinForms.ToolStripProfessionalRenderer
        {
            public DarkMenuRenderer() : base(new DarkColorTable()) { RoundedEdges = false; }
            protected override void OnRenderItemText(WinForms.ToolStripItemTextRenderEventArgs e)
            {
                e.TextColor = e.Item.Enabled ? Drawing.Color.FromArgb(224, 227, 226) : Drawing.Color.FromArgb(116, 128, 126);
                base.OnRenderItemText(e);
            }
        }

        // Modern WPF window modeled directly on official LocalSend v1.19.1 Material 3 Dark Teal theme
        // (ColorScheme.fromSeed(seedColor: Colors.teal, brightness: Brightness.dark), CustomListTile, DeviceBadge).
        internal sealed class SendPickerWindow : Window
        {
            [DllImport("dwmapi.dll")]
            private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

            private static readonly Brush SurfaceBrush = Freeze(new SolidColorBrush(Color.FromRgb(14, 21, 20)));             // #0E1514 surface
            private static readonly Brush CardSurfaceBrush = Freeze(new SolidColorBrush(Color.FromRgb(23, 34, 33)));         // #172221 selection card
            private static readonly Brush TileBrush = Freeze(new SolidColorBrush(Color.FromRgb(30, 53, 50)));                // #1E3532 secondaryContainer
            private static readonly Brush TileHoverBrush = Freeze(new SolidColorBrush(Color.FromRgb(39, 68, 64)));           // #274440 hover
            private static readonly Brush TileBorderBrush = Freeze(new SolidColorBrush(Color.FromRgb(49, 82, 78)));
            private static readonly Brush BadgeBrush = Freeze(new SolidColorBrush(Color.FromRgb(58, 84, 81)));               // #3A5451 lerp(secondaryContainer, white, 0.3)
            private static readonly Brush BadgeFgBrush = Freeze(new SolidColorBrush(Color.FromRgb(205, 232, 229)));          // #CDE8E5 onSecondaryContainer
            private static readonly Brush OnlineBadgeBrush = Freeze(new SolidColorBrush(Color.FromRgb(0, 77, 70)));          // #004D46
            private static readonly Brush OnlineFgBrush = Freeze(new SolidColorBrush(Color.FromRgb(128, 227, 214)));         // #80E3D6
            private static readonly Brush HeartActiveBrush = Freeze(new SolidColorBrush(Color.FromRgb(239, 83, 80)));        // #EF5350 favorite heart
            private static readonly Brush FreshRowBgBrush = Freeze(new SolidColorBrush(Color.FromRgb(20, 39, 37)));          // #142725
            private static readonly Brush SavedBadgeBgBrush = Freeze(new SolidColorBrush(Color.FromRgb(46, 56, 58)));        // #2E383A
            private static readonly Brush PrimaryBrush = Freeze(new SolidColorBrush(Color.FromRgb(0, 137, 123)));            // #00897B teal
            private static readonly Brush PrimaryLightBrush = Freeze(new SolidColorBrush(Color.FromRgb(128, 203, 196)));     // #80CBC4 primary
            private static readonly Brush OnSurfaceBrush = Freeze(new SolidColorBrush(Color.FromRgb(224, 227, 226)));        // #E0E3E2
            private static readonly Brush MutedBrush = Freeze(new SolidColorBrush(Color.FromRgb(152, 166, 164)));            // #98A6A4
            private static readonly Brush ErrorBrush = Freeze(new SolidColorBrush(Color.FromRgb(255, 138, 128)));            // #FF8A80
            private static readonly FontFamily AppFont = new FontFamily("Segoe UI Variable Display, Segoe UI");

            // Standard Material Design icon vector geometries (matching official LocalSend Material icons)
            private const string GeoPhone = "M17,1.01L7,1C5.9,1 5,1.9 5,3V21C5,22.1 5.9,23 7,23H17C18.1,23 19,22.1 19,21V3C19,1.9 18.1,1.01 17,1.01ZM17,19H7V5H17V19Z";
            private const string GeoLaptop = "M20,18C21.1,18 22,17.1 22,16V6C22,4.9 21.1,4 20,4H4C2.9,4 2,4.9 2,6V16C2,17.1 2.9,18 4,18H0V20H24V18H20ZM4,6H20V16H4V6Z";
            private const string GeoDevice = "M4,6H22V4H4C2.9,4 2,4.9 2,6V17H0V20H14V17H4V6ZM23,8H17C16.45,8 16,8.45 16,9V19C16,19.55 16.45,20 17,20H23C23.55,20 24,19.55 24,19V9C24,8.45 23.55,8 23,8ZM22,17H18V10H22V17Z";
            private const string GeoCheckCircle = "M12,2C6.48,2 2,6.48 2,12C2,17.52 6.48,22 12,22C17.52,22 22,17.52 22,12C22,6.48 17.52,2 12,2ZM10,17L5,12L6.41,10.59L10,14.17L17.59,6.58L19,8L10,17Z";
            private const string GeoHeartFilled = "M12,21.35L10.55,20.03C5.4,15.36 2,12.27 2,8.5C2,5.41 4.42,3 7.5,3C9.24,3 10.91,3.81 12,5.08C13.09,3.81 14.76,3 16.5,3C19.58,3 22,5.41 22,8.5C22,12.27 18.6,15.36 13.45,20.03L12,21.35Z";
            private const string GeoHeartOutline = "M12.1,18.55L12,18.65L11.89,18.55C7.14,14.24 4,11.39 4,8.5C4,6.5 5.5,5 7.5,5C9.04,5 10.54,6 11.07,7.36H12.93C13.46,6 14.96,5 16.5,5C18.5,5 20,6.5 20,8.5C20,11.39 16.86,14.24 12.1,18.55M16.5,3C14.76,3 13.09,3.81 12,5.08C10.91,3.81 9.24,3 7.5,3C4.42,3 2,5.41 2,8.5C2,12.27 5.4,15.36 10.55,20.03L12,21.35L13.45,20.03C18.6,15.36 22,12.27 22,8.5C22,5.41 19.58,3 16.5,3Z";
            private const string GeoSync = "M12,4V1L8,5L12,9V6C15.31,6 18,8.69 18,12C18,13.01 17.75,13.97 17.3,14.8L18.76,16.26C19.54,15.03 20,13.57 20,12C20,7.58 16.42,4 12,4ZM12,18C8.69,18 6,15.31 6,12C6,10.99 6.25,10.03 6.7,9.2L5.24,7.74C4.46,8.97 4,10.43 4,12C4,16.42 7.58,20 12,20V23L16,19L12,15V18Z";
            private const string GeoTag = "M20,10V8H16V4H14V8H10V4H8V8H4V10H8V14H4V16H8V20H10V16H14V20H16V16H20V14H16V10H20ZM14,14H10V10H14V14Z";
            private const string GeoFile = "M14,2H6C4.9,2 4.01,2.9 4.01,4L4,20C4,21.1 4.89,22 5.99,22H18C19.1,22 20,21.1 20,20V8L14,2ZM13,9V3.5L18.5,9H13Z";
            private const string GeoFolder = "M10,4H4C2.9,4 2.01,4.9 2.01,6L2,18C2,19.1 2.9,20 4,20H20C21.1,20 22,19.1 22,18V8C22,6.9 21.1,6 20,6H12L10,4Z";
            private const string GeoText = "M14,17H7V15H14M17,13H7V11H17M17,9H7V7H17M19,3H5C3.89,3 3,3.89 3,5V19A2,2 0 0,0 5,21H19A2,2 0 0,0 21,19V5C21,3.89 20.1,3 19,3Z";
            private const string GeoAddFile = "M14,2H6C4.9,2 4,2.9 4,4V20C4,21.1 4.9,22 6,22H18C19.1,22 20,21.1 20,20V8L14,2ZM16,16H13V19H11V16H8V14H11V11H13V14H16V16ZM13,9V3.5L18.5,9H13Z";
            private const string GeoChevron = "M8.59,16.59L13.17,12L8.59,7.41L10,6L16,12L10,18L8.59,16.59Z";
            private const string GeoSchedule = "M11.99,2C6.47,2 2,6.48 2,12C2,17.52 6.47,22 11.99,22C17.52,22 22,17.52 22,12C22,6.48 17.52,2 11.99,2ZM12,20C7.58,20 4,16.42 4,12C4,7.58 7.58,4 12,4C16.42,4 20,7.58 20,12C20,16.42 16.42,20 12,20ZM12.5,7H11V13L16.25,16.15L17,14.92L12.5,12.25V7Z";

            private static Brush Freeze(SolidColorBrush b) { b.Freeze(); return b; }

            private readonly LiteContext _ctx;
            private SendPayload _payload;
            private readonly string _cliExe;
            private readonly int _ownPort;
            private readonly StackPanel _devicesStack;
            private readonly Border _previewHost;
            private readonly TextBlock _fileTitleText;
            private readonly TextBlock _fileSubText;
            private readonly CheckBox _freshCheck;
            private readonly Border _manualBar;
            private readonly TextBox _manualInput;
            private readonly Button _scanBtn;
            private readonly RotateTransform _scanRotate;
            private readonly ProgressBar _progressBar;
            private readonly TextBlock _statusText;
            private readonly Button _cancelBtn;
            private readonly Button _manualSendBtn;

            private readonly Border _updateBanner;
            private readonly TextBlock _updateBannerText;
            private readonly Button _updateNowBtn;
            private readonly Action _devicesHandler;
            private readonly Action<bool, string> _scanHandler;
            private readonly Action<UpdateInfo> _updateHandler;
            private bool _sending = false;
            private bool _scanning = false;
            private bool _pairingBusy = false;
            private int _sizeScanGen = 0;
            private readonly object _transferLock = new object();
            private volatile bool _cancelled = false;
            private Process _activeSendProc = null;
            private string _activeStageRoot = null;

            public SendPickerWindow(LiteContext ctx, SendPayload payload, string cliExe, int ownPort, List<DeviceEntry> initialDevices)
            {
                _ctx = ctx;
                _payload = payload;
                _cliExe = cliExe;
                _ownPort = ownPort;

                Title = "LocalSend Lite";
                Width = 490;
                Height = 620;
                MinWidth = 420;
                MinHeight = 500;
                WindowStartupLocation = WindowStartupLocation.CenterScreen;
                Background = SurfaceBrush;
                Foreground = OnSurfaceBrush;
                FontFamily = AppFont;
                FontSize = 13.5;
                UseLayoutRounding = true;
                SnapsToDevicePixels = true;
                TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
                AllowDrop = true;

                var logo = Program.LoadLogoImageSource();
                if (logo != null) Icon = logo;

                // Root layout
                var rootGrid = new Grid { Background = SurfaceBrush };
                rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Update banner (hidden unless newer release exists)
                rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Selection card
                rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Nearby header
                rootGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // Device list
                rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Manual IP bar
                rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Footer status/progress

                // 0) GitHub update banner (shown automatically when a newer release exists)
                _updateBanner = new Border
                {
                    Visibility = Visibility.Collapsed,
                    Background = OnlineBadgeBrush,
                    CornerRadius = new CornerRadius(10),
                    Margin = new Thickness(16, 14, 16, 0),
                    Padding = new Thickness(12, 8, 10, 8)
                };
                var updGrid = new Grid();
                updGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                updGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                _updateBannerText = new TextBlock
                {
                    FontSize = 12.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = OnlineFgBrush,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                Grid.SetColumn(_updateBannerText, 0);
                _updateNowBtn = MakePillButton("Update", PrimaryBrush, Colors.White);
                _updateNowBtn.Padding = new Thickness(12, 4, 12, 4);
                _updateNowBtn.FontSize = 12;
                _updateNowBtn.Click += (s, e) => { if (_ctx != null) _ctx.PromptAndInstallUpdate(); };
                Grid.SetColumn(_updateNowBtn, 1);
                updGrid.Children.Add(_updateBannerText);
                updGrid.Children.Add(_updateNowBtn);
                _updateBanner.Child = updGrid;
                Grid.SetRow(_updateBanner, 0);
                rootGrid.Children.Add(_updateBanner);

                // 1) Official LocalSend "Selection" card
                var selCard = new Border
                {
                    Background = CardSurfaceBrush,
                    CornerRadius = new CornerRadius(14),
                    Margin = new Thickness(16, 16, 16, 12),
                    Padding = new Thickness(14)
                };
                var selOuter = new StackPanel();
                var selTop = new Grid();
                selTop.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                selTop.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                selTop.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                _previewHost = new Border
                {
                    Width = 54,
                    Height = 54,
                    CornerRadius = new CornerRadius(10),
                    Background = TileBrush,
                    ClipToBounds = true,
                    VerticalAlignment = VerticalAlignment.Center
                };
                Grid.SetColumn(_previewHost, 0);

                var fileMeta = new StackPanel
                {
                    Margin = new Thickness(14, 0, 10, 0),
                    VerticalAlignment = VerticalAlignment.Center
                };
                var selCaption = new TextBlock
                {
                    Text = "Selection",
                    FontSize = 11.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = PrimaryLightBrush,
                    Margin = new Thickness(0, 0, 0, 2)
                };
                _fileTitleText = new TextBlock
                {
                    FontSize = 14.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = OnSurfaceBrush,
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                _fileSubText = new TextBlock
                {
                    FontSize = 12,
                    Foreground = MutedBrush,
                    Margin = new Thickness(0, 2, 0, 0),
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                fileMeta.Children.Add(selCaption);
                fileMeta.Children.Add(_fileTitleText);
                fileMeta.Children.Add(_fileSubText);
                Grid.SetColumn(fileMeta, 1);

                var addBtn = MakeIconButton(GeoAddFile, "Change or add file(s)", 36, TileBrush);
                addBtn.Click += (s, e) => { if (!_sending && _ctx != null) _ctx.PromptAndSendFiles(); };
                Grid.SetColumn(addBtn, 2);

                selTop.Children.Add(_previewHost);
                selTop.Children.Add(fileMeta);
                selTop.Children.Add(addBtn);
                selOuter.Children.Add(selTop);

                // Quick pick buttons row (matching official LocalSend Selection bar: File / Folder / Text)
                var pickRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0) };
                var btnFile = MakeSmallChipButton(GeoFile, "Files", () => { if (!_sending && _ctx != null) _ctx.PromptAndSendFiles(); });
                var btnFolder = MakeSmallChipButton(GeoFolder, "Folder", () => { if (!_sending && _ctx != null) _ctx.PromptAndSendFolder(); });
                var btnText = MakeSmallChipButton(GeoText, "Paste text", () => { if (!_sending && _ctx != null) _ctx.PromptAndSendClipboard(); });
                btnFolder.Margin = new Thickness(8, 0, 0, 0);
                btnText.Margin = new Thickness(8, 0, 0, 0);
                pickRow.Children.Add(btnFile);
                pickRow.Children.Add(btnFolder);
                pickRow.Children.Add(btnText);
                selOuter.Children.Add(pickRow);

                // Fresh date & time toggle row inside Selection card
                var freshRow = new Border
                {
                    Background = FreshRowBgBrush,
                    CornerRadius = new CornerRadius(8),
                    Margin = new Thickness(0, 10, 0, 0),
                    Padding = new Thickness(10, 7, 10, 7)
                };
                var freshGrid = new Grid();
                freshGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                freshGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var clockIcon = MakeIcon(GeoSchedule, 15, PrimaryLightBrush);
                clockIcon.Margin = new Thickness(0, 0, 8, 0);
                clockIcon.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(clockIcon, 0);

                _freshCheck = new CheckBox
                {
                    IsChecked = true,
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = OnSurfaceBrush,
                    Cursor = Cursors.Hand,
                    Template = BuildMaterialCheckBoxTemplate(),
                    Content = new TextBlock
                    {
                        Text = "Send as new (today's date & time)",
                        FontSize = 12.2,
                        Foreground = OnSurfaceBrush,
                        VerticalAlignment = VerticalAlignment.Center,
                        TextWrapping = TextWrapping.NoWrap,
                        TextTrimming = TextTrimming.CharacterEllipsis
                    }
                };
                Grid.SetColumn(_freshCheck, 1);

                freshGrid.Children.Add(clockIcon);
                freshGrid.Children.Add(_freshCheck);
                freshRow.Child = freshGrid;
                selOuter.Children.Add(freshRow);
                selCard.Child = selOuter;
                Grid.SetRow(selCard, 1);
                rootGrid.Children.Add(selCard);

                // 2) "Nearby devices" header row (exact LocalSend SendTab header)
                var headerRow = new Grid { Margin = new Thickness(18, 4, 16, 10) };
                headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var nearbyLabel = new TextBlock
                {
                    Text = "Nearby devices",
                    FontSize = 15.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = OnSurfaceBrush,
                    VerticalAlignment = VerticalAlignment.Center
                };
                Grid.SetColumn(nearbyLabel, 0);

                _scanRotate = new RotateTransform(0);
                _scanBtn = MakeIconButton(GeoSync, "Scan local network", 34, Colors.Transparent);
                var scanPath = FindIconPath(_scanBtn);
                if (scanPath != null)
                {
                    scanPath.RenderTransformOrigin = new Point(0.5, 0.5);
                    scanPath.RenderTransform = _scanRotate;
                }
                _scanBtn.Click += (s, e) => { if (!_sending && _ctx != null) _ctx.TriggerDiscoveryScan(true); };
                Grid.SetColumn(_scanBtn, 1);

                var manualToggleBtn = MakeIconButton(GeoTag, "Send by IP address or alias", 34, Colors.Transparent);
                manualToggleBtn.Margin = new Thickness(4, 0, 0, 0);
                manualToggleBtn.Click += (s, e) =>
                {
                    if (_manualBar.Visibility == Visibility.Visible)
                        _manualBar.Visibility = Visibility.Collapsed;
                    else
                    {
                        _manualBar.Visibility = Visibility.Visible;
                        _manualInput.Focus();
                    }
                };
                Grid.SetColumn(manualToggleBtn, 2);

                headerRow.Children.Add(nearbyLabel);
                headerRow.Children.Add(_scanBtn);
                headerRow.Children.Add(manualToggleBtn);
                Grid.SetRow(headerRow, 2);
                rootGrid.Children.Add(headerRow);

                // 3) Scrollable DeviceListTile stack
                var scroll = new ScrollViewer
                {
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                    Padding = new Thickness(16, 0, 16, 6)
                };
                _devicesStack = new StackPanel();
                scroll.Content = _devicesStack;
                Grid.SetRow(scroll, 3);
                rootGrid.Children.Add(scroll);

                // 4) Collapsible Manual IP / Alias bar (matches LocalSend "#" address button)
                _manualBar = new Border
                {
                    Visibility = Visibility.Collapsed,
                    Background = CardSurfaceBrush,
                    CornerRadius = new CornerRadius(12),
                    Margin = new Thickness(16, 6, 16, 8),
                    Padding = new Thickness(10, 8, 10, 8)
                };
                var manualGrid = new Grid();
                manualGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                manualGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var manualInputHost = new Grid();
                _manualInput = new TextBox
                {
                    Background = TileBrush,
                    Foreground = OnSurfaceBrush,
                    CaretBrush = PrimaryLightBrush,
                    BorderThickness = new Thickness(0),
                    Padding = new Thickness(10, 7, 10, 7),
                    FontSize = 13,
                    VerticalContentAlignment = VerticalAlignment.Center
                };
                var manualPlaceholder = new TextBlock
                {
                    Text = "IP address or alias (e.g. 192.168.1.3)",
                    Foreground = MutedBrush,
                    FontSize = 12.5,
                    Margin = new Thickness(12, 0, 10, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    IsHitTestVisible = false
                };
                _manualInput.TextChanged += (s, e) =>
                {
                    manualPlaceholder.Visibility = string.IsNullOrEmpty(_manualInput.Text)
                        ? Visibility.Visible
                        : Visibility.Collapsed;
                };
                _manualInput.KeyDown += (s, e) =>
                {
                    if (e.Key == Key.Enter) StartSendToManual();
                };
                manualInputHost.Children.Add(_manualInput);
                manualInputHost.Children.Add(manualPlaceholder);
                Grid.SetColumn(manualInputHost, 0);

                _manualSendBtn = MakePillButton("Send", PrimaryBrush, Colors.White);
                _manualSendBtn.Margin = new Thickness(8, 0, 0, 0);
                _manualSendBtn.Click += (s, e) => StartSendToManual();
                Grid.SetColumn(_manualSendBtn, 1);

                manualGrid.Children.Add(manualInputHost);
                manualGrid.Children.Add(_manualSendBtn);
                _manualBar.Child = manualGrid;
                Grid.SetRow(_manualBar, 4);
                rootGrid.Children.Add(_manualBar);

                // 5) Footer: progress bar + status + Cancel
                var footer = new Border
                {
                    Background = CardSurfaceBrush,
                    Padding = new Thickness(18, 10, 16, 12)
                };
                var footerStack = new StackPanel();

                _progressBar = new ProgressBar
                {
                    Height = 4,
                    IsIndeterminate = true,
                    Visibility = Visibility.Collapsed,
                    Foreground = PrimaryLightBrush,
                    Background = TileBrush,
                    BorderThickness = new Thickness(0),
                    Margin = new Thickness(0, 0, 0, 8)
                };
                footerStack.Children.Add(_progressBar);

                var footerRow = new Grid();
                footerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                footerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                _statusText = new TextBlock
                {
                    Text = "Tap a device to send  •  or drop files anywhere",
                    FontSize = 12,
                    Foreground = MutedBrush,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                Grid.SetColumn(_statusText, 0);

                _cancelBtn = MakePillButton("Close", TileBrush, OnSurfaceBrush);
                _cancelBtn.Padding = new Thickness(16, 6, 16, 6);
                _cancelBtn.Click += (s, e) => HandleCancel();
                Grid.SetColumn(_cancelBtn, 1);

                footerRow.Children.Add(_statusText);
                footerRow.Children.Add(_cancelBtn);
                footerStack.Children.Add(footerRow);
                footer.Child = footerStack;
                Grid.SetRow(footer, 5);
                rootGrid.Children.Add(footer);

                Content = rootGrid;

                UpdatePayload(payload);
                PopulateDevices(initialDevices ?? new List<DeviceEntry>());

                // Keyboard & Drag-Drop
                KeyDown += (s, e) => { if (e.Key == Key.Escape) HandleCancel(); };
                DragEnter += (s, e) =>
                {
                    if (!_sending && e.Data.GetDataPresent(DataFormats.FileDrop))
                        e.Effects = DragDropEffects.Copy;
                };
                Drop += (s, e) =>
                {
                    if (_sending) return;
                    var dropped = e.Data.GetData(DataFormats.FileDrop) as string[];
                    if (dropped != null && dropped.Length > 0)
                        UpdatePayload(SendPayload.FromPaths(dropped));
                };

                SourceInitialized += (s, e) => ApplyDarkTitleBar();

                _devicesHandler = () =>
                {
                    if (_ctx != null)
                        Dispatcher.BeginInvoke(new Action(() => PopulateDevices(_ctx.GetDevicesSnapshot())));
                };
                _scanHandler = (scanning, msg) =>
                {
                    Dispatcher.BeginInvoke(new Action(() => SetScanningState(scanning, msg)));
                };
                _updateHandler = info =>
                {
                    Dispatcher.BeginInvoke(new Action(() => ApplyUpdateBanner(info)));
                };

                if (_ctx != null)
                {
                    _ctx.DevicesChanged += _devicesHandler;
                    _ctx.ScanStateChanged += _scanHandler;
                    _ctx.UpdateAvailableChanged += _updateHandler;
                    if (_ctx.AvailableUpdate != null) ApplyUpdateBanner(_ctx.AvailableUpdate);
                    Loaded += (s, e) => _ctx.TriggerDiscoveryScan(false);
                }

                Closing += (s, e) => CancelActiveTransfer();
                Closed += (s, e) =>
                {
                    if (_ctx != null)
                    {
                        _ctx.DevicesChanged -= _devicesHandler;
                        _ctx.ScanStateChanged -= _scanHandler;
                        _ctx.UpdateAvailableChanged -= _updateHandler;
                    }
                };
            }

            private void ApplyUpdateBanner(UpdateInfo info)
            {
                if (info == null)
                {
                    _updateBanner.Visibility = Visibility.Collapsed;
                    return;
                }
                _updateBannerText.Text = "Update " + info.VersionTag + " is available on GitHub";
                _updateBanner.Visibility = Visibility.Visible;
            }

            private void ApplyDarkTitleBar()
            {
                try
                {
                    IntPtr hwnd = new WindowInteropHelper(this).Handle;
                    int dark = 1;
                    // DWMWA_USE_IMMERSIVE_DARK_MODE (Windows 11 & 10 20H1+)
                    if (DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int)) != 0)
                        DwmSetWindowAttribute(hwnd, 19, ref dark, sizeof(int));
                    // DWMWA_WINDOW_CORNER_PREFERENCE = DWMWCP_ROUND (2) on Windows 11
                    int round = 2;
                    DwmSetWindowAttribute(hwnd, 33, ref round, sizeof(int));
                }
                catch { }
            }

            public void UpdatePayload(SendPayload payload)
            {
                if (_sending) return;
                _payload = payload;
                _fileTitleText.Text = payload.DisplayTitle;
                _fileSubText.Text = payload.DisplaySubtitle;

                // Show real thumbnail preview for images (matching official LocalSend!)
                _previewHost.Child = null;
                if (payload.IsSingleImage)
                {
                    try
                    {
                        using (var fs = File.OpenRead(payload.Paths[0]))
                        {
                            var bmp = new BitmapImage();
                            bmp.BeginInit();
                            bmp.CacheOption = BitmapCacheOption.OnLoad;
                            bmp.DecodePixelWidth = 108;
                            bmp.StreamSource = fs;
                            bmp.EndInit();
                            bmp.Freeze();
                            _previewHost.Child = new Image
                            {
                                Source = bmp,
                                Stretch = Stretch.UniformToFill
                            };
                        }
                    }
                    catch
                    {
                        _previewHost.Child = CenterIcon(GeoFile, 28, PrimaryLightBrush);
                    }
                }
                else if (payload.IsText)
                {
                    _previewHost.Child = CenterIcon(GeoText, 28, PrimaryLightBrush);
                }
                else if (payload.IsSingleFolder)
                {
                    _previewHost.Child = CenterIcon(GeoFolder, 28, PrimaryLightBrush);
                }
                else
                {
                    _previewHost.Child = CenterIcon(GeoFile, 28, PrimaryLightBrush);
                }

                // Hide "Send as new" toggle for plain text messages
                var freshParent = _freshCheck.Parent as FrameworkElement;
                if (freshParent != null && freshParent.Parent is FrameworkElement)
                    ((FrameworkElement)freshParent.Parent).Visibility = payload.IsText ? Visibility.Collapsed : Visibility.Visible;

                // Compute folder counts/sizes off the UI thread so large folders never freeze the window.
                int gen = Interlocked.Increment(ref _sizeScanGen);
                if (payload.SizePending && payload.Paths != null && payload.Paths.Length > 0)
                {
                    string[] scanPaths = payload.Paths;
                    Task.Run(() =>
                    {
                        int count;
                        long bytes;
                        SendPayload.PopulateTotals(scanPaths, out count, out bytes);
                        Dispatcher.BeginInvoke(new Action(() =>
                        {
                            if (gen != _sizeScanGen || _payload != payload) return;
                            payload.FileCount = count;
                            payload.TotalBytes = bytes;
                            payload.SizePending = false;
                            _fileTitleText.Text = payload.DisplayTitle;
                            _fileSubText.Text = payload.DisplaySubtitle;
                        }));
                    });
                }
            }

            private void SetScanningState(bool scanning, string statusMsg)
            {
                _scanning = scanning;
                if (scanning)
                {
                    var anim = new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(950))
                    {
                        RepeatBehavior = RepeatBehavior.Forever
                    };
                    _scanRotate.BeginAnimation(RotateTransform.AngleProperty, anim);
                    if (!_sending && !string.IsNullOrEmpty(statusMsg))
                    {
                        _statusText.Foreground = MutedBrush;
                        _statusText.Text = statusMsg;
                    }
                }
                else
                {
                    _scanRotate.BeginAnimation(RotateTransform.AngleProperty, null);
                    _scanRotate.Angle = 0;
                    if (!_sending) UpdateIdleStatus();
                }
            }

            private void PopulateDevices(List<DeviceEntry> devices)
            {
                _devicesStack.Children.Clear();
                if (devices.Count == 0)
                {
                    var emptyCard = new Border
                    {
                        Background = CardSurfaceBrush,
                        CornerRadius = new CornerRadius(12),
                        Padding = new Thickness(18, 22, 18, 22),
                        Margin = new Thickness(0, 4, 0, 0)
                    };
                    var emptyText = new TextBlock
                    {
                        Text = "No devices discovered yet.\nMake sure LocalSend is open on your phone, or click Scan.",
                        FontSize = 13,
                        Foreground = MutedBrush,
                        TextAlignment = TextAlignment.Center,
                        TextWrapping = TextWrapping.Wrap,
                        LineHeight = 20
                    };
                    emptyCard.Child = emptyText;
                    _devicesStack.Children.Add(emptyCard);
                }
                else
                {
                    foreach (DeviceEntry d in devices)
                        _devicesStack.Children.Add(BuildDeviceTile(d));
                }

                if (!_sending && !_scanning) UpdateIdleStatus(devices);
            }

            private Border BuildDeviceTile(DeviceEntry d)
            {
                // Exact replica of official LocalSend CustomListTile + DeviceListTile
                var tile = new Border
                {
                    Background = TileBrush,
                    BorderBrush = TileBorderBrush,
                    BorderThickness = new Thickness(0),
                    CornerRadius = new CornerRadius(12),
                    Padding = new Thickness(14, 13, 14, 13),
                    Margin = new Thickness(0, 0, 0, 9),
                    Cursor = Cursors.Hand
                };

                var row = new Grid();
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                // Device icon (40px crisp Material silhouette)
                string iconGeo = d.DeviceKind == "desktop" ? GeoLaptop : (d.DeviceKind == "mobile" ? GeoPhone : GeoDevice);
                var iconWrap = new Border
                {
                    Width = 44,
                    Height = 44,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 12, 0),
                    Child = CenterIcon(iconGeo, 34, d.IsOnline ? OnSurfaceBrush : MutedBrush)
                };
                Grid.SetColumn(iconWrap, 0);

                // Title + check circle + DeviceBadges
                var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                var titleLine = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                var aliasBlock = new TextBlock
                {
                    Text = d.Alias ?? "Unknown",
                    FontSize = 16.5,
                    FontWeight = FontWeights.Medium,
                    Foreground = OnSurfaceBrush,
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                titleLine.Children.Add(aliasBlock);
                if (d.IsPaired)
                {
                    var favIcon = MakeIcon(GeoCheckCircle, 15, PrimaryLightBrush);
                    favIcon.Margin = new Thickness(6, 2, 0, 0);
                    favIcon.VerticalAlignment = VerticalAlignment.Center;
                    favIcon.ToolTip = "Paired device";
                    titleLine.Children.Add(favIcon);
                }

                var badges = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
                badges.Children.Add(MakeBadge("HTTPS", BadgeBrush, BadgeFgBrush));
                badges.Children.Add(MakeBadge(d.Ip ?? "", BadgeBrush, BadgeFgBrush));
                if (d.IsOnline)
                    badges.Children.Add(MakeBadge("ONLINE", OnlineBadgeBrush, OnlineFgBrush));
                else if (d.IsPaired)
                    badges.Children.Add(MakeBadge("SAVED", SavedBadgeBgBrush, MutedBrush));

                info.Children.Add(titleLine);
                info.Children.Add(badges);
                Grid.SetColumn(info, 1);

                var heartBtn = MakeIconButton(
                    d.IsPaired ? GeoHeartFilled : GeoHeartOutline,
                    d.IsPaired ? "Remove favorite (unpair auto-accept)" : "Heart / pair device for direct sharing",
                    34,
                    Colors.Transparent,
                    d.IsPaired ? HeartActiveBrush : MutedBrush);
                heartBtn.Margin = new Thickness(4, 0, 2, 0);
                heartBtn.MouseLeftButtonUp += (s, e) => { e.Handled = true; };
                heartBtn.Click += (s, e) =>
                {
                    e.Handled = true;
                    if (_sending || _pairingBusy || _ctx == null) return;
                    _pairingBusy = true;
                    _statusText.Foreground = PrimaryLightBrush;
                    _statusText.Text = d.IsPaired ? "Removing favorite " + d.Alias + "..." : "Pairing " + d.Alias + "...";
                    Task.Run(() =>
                    {
                        var res = _ctx.ToggleFavoriteDevice(d);
                        Dispatcher.BeginInvoke(new Action(() =>
                        {
                            _pairingBusy = false;
                            _statusText.Foreground = res.Item1 ? PrimaryLightBrush : ErrorBrush;
                            _statusText.Text = res.Item2;
                        }));
                    });
                };
                Grid.SetColumn(heartBtn, 2);

                var trailing = CenterIcon(GeoChevron, 20, MutedBrush);
                trailing.Margin = new Thickness(2, 0, 0, 0);
                Grid.SetColumn(trailing, 3);

                row.Children.Add(iconWrap);
                row.Children.Add(info);
                row.Children.Add(heartBtn);
                row.Children.Add(trailing);
                tile.Child = row;

                tile.MouseEnter += (s, e) =>
                {
                    if (!_sending) tile.Background = TileHoverBrush;
                };
                tile.MouseLeave += (s, e) =>
                {
                    tile.Background = TileBrush;
                };
                tile.MouseLeftButtonUp += (s, e) =>
                {
                    if (!_sending) StartSend(d.Ip, d.Alias + " (" + d.Ip + ")");
                };

                return tile;
            }

            private void UpdateIdleStatus(List<DeviceEntry> snapshot = null)
            {
                List<DeviceEntry> list = snapshot ?? (_ctx != null ? _ctx.GetDevicesSnapshot() : new List<DeviceEntry>());
                int total = list.Count;
                int online = list.Count(x => x.IsOnline);
                _statusText.Foreground = MutedBrush;
                _statusText.Text = total == 0
                    ? "No devices found  •  click Scan or # to enter IP"
                    : online + " online  •  " + total + " total  •  click a device to send";
            }

            private void StartSendToManual()
            {
                string val = (_manualInput.Text ?? "").Trim();
                if (string.IsNullOrEmpty(val) || _sending) return;
                StartSend(val, val);
            }

            private static int PickFreePort(int avoidPort)
            {
                for (int port = avoidPort - 1; port >= avoidPort - 40 && port > 1024; port--)
                {
                    try
                    {
                        var l = new TcpListener(IPAddress.Any, port);
                        l.Start();
                        l.Stop();
                        return port;
                    }
                    catch { }
                }
                return 0;
            }

            private static string QuoteArg(string arg)
            {
                if (arg.Length > 0 && arg.EndsWith("\\")) arg = arg + "\\";
                return "\"" + arg.Replace("\"", "\\\"") + "\"";
            }

            private void HandleCancel()
            {
                if (_sending) CancelActiveTransfer();
                Close();
            }

            private void CancelActiveTransfer()
            {
                Process p;
                string stageRoot;
                lock (_transferLock)
                {
                    _cancelled = true;
                    p = _activeSendProc;
                    _activeSendProc = null;
                    stageRoot = _activeStageRoot;
                    _activeStageRoot = null;
                }
                if (p != null) { try { if (!p.HasExited) p.Kill(); } catch { } }
                if (!string.IsNullOrEmpty(stageRoot)) StagingHelper.Cleanup(stageRoot);
            }

            private void StartSend(string target, string displayName)
            {
                if (_sending || _ctx == null) return;
                if (!_payload.IsText && (_payload.Paths == null || _payload.Paths.Length == 0))
                {
                    _statusText.Foreground = MutedBrush;
                    _statusText.Text = "Select Files, Folder, or Paste text first.";
                    return;
                }
                bool useFreshDate = !_payload.IsText && (_freshCheck.IsChecked == true);
                SendPayload payload = _payload;
                lock (_transferLock) { _cancelled = false; }

                _sending = true;
                _devicesStack.IsEnabled = false;
                _devicesStack.Opacity = 0.55;
                _scanBtn.IsEnabled = false;
                _manualInput.IsEnabled = false;
                _manualSendBtn.IsEnabled = false;
                _freshCheck.IsEnabled = false;
                _cancelBtn.Content = "Cancel";
                _progressBar.Visibility = Visibility.Visible;
                _statusText.Foreground = PrimaryLightBrush;
                _statusText.Text = useFreshDate ? "Preparing fresh timestamps..." : "Sending to " + displayName + "...";

                Task.Run(() =>
                {
                    int exitCode = -1;
                    string stdErr = "";
                    string stdOut = "";
                    string stageRoot = null;
                    string note = null;

                    try
                    {
                        string[] pathsToSend = payload.Paths;
                        long totalBytes = payload.TotalBytes;
                        if (!payload.IsText && payload.SizePending)
                        {
                            int ignoredCount;
                            SendPayload.PopulateTotals(payload.Paths, out ignoredCount, out totalBytes);
                        }
                        if (_cancelled) return;

                        if (useFreshDate && !payload.IsText)
                        {
                            var sr = StagingHelper.StageWithFreshTimestamps(payload.Paths, totalBytes, () => _cancelled);
                            pathsToSend = sr.SendPaths;
                            stageRoot = sr.RootDir;
                            note = sr.Note;
                            bool aborted;
                            lock (_transferLock)
                            {
                                aborted = _cancelled;
                                if (!aborted) _activeStageRoot = stageRoot;
                            }
                            if (aborted) return;

                            Dispatcher.BeginInvoke(new Action(() =>
                            {
                                if (_sending && !_cancelled) _statusText.Text = "Sending to " + displayName + "...";
                            }));
                        }

                        if (_cancelled) return;

                        int sendPort = PickFreePort(_ownPort);
                        var sbArgs = new StringBuilder();
                        if (sendPort > 0) sbArgs.Append("--port ").Append(sendPort).Append(' ');
                        sbArgs.Append("send --to ").Append(QuoteArg(target));
                        if (payload.IsText)
                            sbArgs.Append(" --text -");
                        else
                            foreach (string p in pathsToSend)
                                sbArgs.Append(' ').Append(QuoteArg(p));

                        var psi = new ProcessStartInfo
                        {
                            FileName = _cliExe,
                            Arguments = sbArgs.ToString(),
                            UseShellExecute = false,
                            CreateNoWindow = true,
                            RedirectStandardInput = payload.IsText,
                            RedirectStandardOutput = true,
                            RedirectStandardError = true,
                            StandardOutputEncoding = Encoding.UTF8,
                            StandardErrorEncoding = Encoding.UTF8
                        };

                        using (var p = Process.Start(psi))
                        {
                            bool killImmediately;
                            lock (_transferLock)
                            {
                                killImmediately = _cancelled;
                                if (!killImmediately) _activeSendProc = p;
                            }
                            if (killImmediately)
                            {
                                try { if (!p.HasExited) p.Kill(); } catch { }
                                return;
                            }
                            if (payload.IsText)
                            {
                                byte[] utf8 = new UTF8Encoding(false).GetBytes(payload.Text);
                                p.StandardInput.BaseStream.Write(utf8, 0, utf8.Length);
                                p.StandardInput.BaseStream.Flush();
                                p.StandardInput.Close();
                            }
                            var outTask = p.StandardOutput.ReadToEndAsync();
                            var errTask = p.StandardError.ReadToEndAsync();
                            p.WaitForExit();
                            exitCode = p.ExitCode;
                            stdOut = outTask.Result;
                            stdErr = errTask.Result;
                            lock (_transferLock)
                            {
                                if (_activeSendProc == p) _activeSendProc = null;
                            }
                        }
                    }
                    catch (Exception ex) { stdErr = ex.Message; }
                    finally
                    {
                        if (!string.IsNullOrEmpty(stageRoot))
                        {
                            StagingHelper.Cleanup(stageRoot);
                            lock (_transferLock)
                            {
                                if (_activeStageRoot == stageRoot) _activeStageRoot = null;
                            }
                        }
                    }

                    if (_cancelled) return;
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (_cancelled) return;
                        _sending = false;
                        _progressBar.Visibility = Visibility.Collapsed;
                        if (exitCode == 0)
                        {
                            string msg = string.IsNullOrEmpty(note)
                                ? "Sent to " + displayName
                                : "Sent to " + displayName + " (" + note + ")";
                            _ctx.ShowToast("LocalSend Lite", msg, WinForms.ToolTipIcon.Info);
                            Close();
                        }
                        else
                        {
                            _devicesStack.IsEnabled = true;
                            _devicesStack.Opacity = 1.0;
                            _scanBtn.IsEnabled = true;
                            _manualInput.IsEnabled = true;
                            _manualSendBtn.IsEnabled = true;
                            _freshCheck.IsEnabled = true;
                            _cancelBtn.Content = "Close";
                            string cleanErr = Regex.Replace((stdErr + " " + stdOut), @"\x1B\[[0-9;]*[A-Za-z]", "").Trim();
                            if (cleanErr.Length > 140) cleanErr = cleanErr.Substring(0, 140) + "...";
                            _statusText.Foreground = ErrorBrush;
                            _statusText.Text = string.IsNullOrEmpty(cleanErr) ? "Send failed (exit " + exitCode + ")." : cleanErr;
                        }
                    }));
                });
            }

            private static ControlTemplate BuildMaterialCheckBoxTemplate()
            {
                var template = new ControlTemplate(typeof(CheckBox));
                var sp = new FrameworkElementFactory(typeof(StackPanel));
                sp.SetValue(StackPanel.OrientationProperty, Orientation.Horizontal);

                var box = new FrameworkElementFactory(typeof(Border), "chkBox");
                box.SetValue(Border.WidthProperty, 18.0);
                box.SetValue(Border.HeightProperty, 18.0);
                box.SetValue(Border.CornerRadiusProperty, new CornerRadius(5));
                box.SetValue(Border.BackgroundProperty, PrimaryBrush);
                box.SetValue(Border.BorderBrushProperty, PrimaryBrush);
                box.SetValue(Border.BorderThicknessProperty, new Thickness(1.5));
                box.SetValue(Border.MarginProperty, new Thickness(0, 0, 9, 0));
                box.SetValue(Border.VerticalAlignmentProperty, VerticalAlignment.Center);

                var check = new FrameworkElementFactory(typeof(System.Windows.Shapes.Path), "chkMark");
                check.SetValue(System.Windows.Shapes.Path.DataProperty, Geometry.Parse("M9,16.17L4.83,12L3.41,13.41L9,19L21,7L19.59,5.59L9,16.17Z"));
                check.SetValue(System.Windows.Shapes.Path.FillProperty, Brushes.White);
                check.SetValue(System.Windows.Shapes.Path.WidthProperty, 12.0);
                check.SetValue(System.Windows.Shapes.Path.HeightProperty, 12.0);
                check.SetValue(System.Windows.Shapes.Path.StretchProperty, Stretch.Uniform);
                check.SetValue(System.Windows.Shapes.Path.HorizontalAlignmentProperty, HorizontalAlignment.Center);
                check.SetValue(System.Windows.Shapes.Path.VerticalAlignmentProperty, VerticalAlignment.Center);
                box.AppendChild(check);

                var cp = new FrameworkElementFactory(typeof(ContentPresenter));
                cp.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);

                sp.AppendChild(box);
                sp.AppendChild(cp);
                template.VisualTree = sp;

                var uncheckedTrigger = new Trigger { Property = ToggleButton.IsCheckedProperty, Value = false };
                uncheckedTrigger.Setters.Add(new Setter(Border.BackgroundProperty, Brushes.Transparent, "chkBox"));
                uncheckedTrigger.Setters.Add(new Setter(Border.BorderBrushProperty, MutedBrush, "chkBox"));
                uncheckedTrigger.Setters.Add(new Setter(UIElement.VisibilityProperty, Visibility.Collapsed, "chkMark"));
                template.Triggers.Add(uncheckedTrigger);

                return template;
            }

            private static Border MakeBadge(string label, Brush bg, Brush fg)
            {
                return new Border
                {
                    Background = bg,
                    CornerRadius = new CornerRadius(5),
                    Padding = new Thickness(7, 2, 7, 2),
                    Margin = new Thickness(0, 0, 6, 0),
                    Child = new TextBlock
                    {
                        Text = label,
                        FontSize = 11,
                        FontWeight = FontWeights.Medium,
                        Foreground = fg
                    }
                };
            }

            private static System.Windows.Shapes.Path MakeIcon(string geoData, double size, Brush fill)
            {
                return new System.Windows.Shapes.Path
                {
                    Data = Geometry.Parse(geoData),
                    Fill = fill,
                    Width = size,
                    Height = size,
                    Stretch = Stretch.Uniform
                };
            }

            private static FrameworkElement CenterIcon(string geoData, double size, Brush fill)
            {
                var p = MakeIcon(geoData, size, fill);
                p.HorizontalAlignment = HorizontalAlignment.Center;
                p.VerticalAlignment = VerticalAlignment.Center;
                return p;
            }

            private static Button MakeSmallChipButton(string geoData, string text, Action onClick)
            {
                var sp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                var ic = MakeIcon(geoData, 14, PrimaryLightBrush);
                ic.Margin = new Thickness(0, 0, 6, 0);
                ic.VerticalAlignment = VerticalAlignment.Center;
                var lbl = new TextBlock
                {
                    Text = text,
                    FontSize = 12,
                    FontWeight = FontWeights.Medium,
                    Foreground = OnSurfaceBrush,
                    VerticalAlignment = VerticalAlignment.Center
                };
                sp.Children.Add(ic);
                sp.Children.Add(lbl);

                var btn = new Button
                {
                    Background = TileBrush,
                    BorderThickness = new Thickness(0),
                    Padding = new Thickness(11, 5, 12, 5),
                    Cursor = Cursors.Hand,
                    Content = sp
                };
                var template = new ControlTemplate(typeof(Button));
                var bd = new FrameworkElementFactory(typeof(Border), "bd");
                bd.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Button.BackgroundProperty));
                bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(14));
                bd.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Button.PaddingProperty));
                var cp = new FrameworkElementFactory(typeof(ContentPresenter));
                cp.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Center);
                cp.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
                bd.AppendChild(cp);
                template.VisualTree = bd;

                var hover = new Trigger { Property = Button.IsMouseOverProperty, Value = true };
                hover.Setters.Add(new Setter(Border.BackgroundProperty, TileHoverBrush, "bd"));
                template.Triggers.Add(hover);

                btn.Template = template;
                btn.Click += (s, e) => onClick();
                return btn;
            }

            private static Button MakeIconButton(string geoData, string tooltip, double size, Color normalBg, Brush iconFill = null)
            {
                return MakeIconButton(geoData, tooltip, size, Freeze(new SolidColorBrush(normalBg)), iconFill);
            }

            private static Button MakeIconButton(string geoData, string tooltip, double size, Brush normalBg, Brush iconFill = null)
            {
                var icon = MakeIcon(geoData, Math.Round(size * 0.52), iconFill ?? OnSurfaceBrush);
                var btn = new Button
                {
                    Width = size,
                    Height = size,
                    ToolTip = tooltip,
                    Background = normalBg,
                    BorderThickness = new Thickness(0),
                    Cursor = Cursors.Hand,
                    Content = icon
                };
                var template = new ControlTemplate(typeof(Button));
                var borderFactory = new FrameworkElementFactory(typeof(Border), "bd");
                borderFactory.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Button.BackgroundProperty));
                borderFactory.SetValue(Border.CornerRadiusProperty, new CornerRadius(size / 2));
                var cpFactory = new FrameworkElementFactory(typeof(ContentPresenter));
                cpFactory.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Center);
                cpFactory.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
                borderFactory.AppendChild(cpFactory);
                template.VisualTree = borderFactory;

                var hover = new Trigger { Property = Button.IsMouseOverProperty, Value = true };
                hover.Setters.Add(new Setter(Border.BackgroundProperty, TileHoverBrush, "bd"));
                template.Triggers.Add(hover);

                btn.Template = template;
                return btn;
            }

            private static System.Windows.Shapes.Path FindIconPath(Button btn)
            {
                return btn.Content as System.Windows.Shapes.Path;
            }

            private static Button MakePillButton(string text, Brush bg, Color fg)
            {
                return MakePillButton(text, bg, Freeze(new SolidColorBrush(fg)));
            }

            private static Button MakePillButton(string text, Brush bg, Brush fg)
            {
                var btn = new Button
                {
                    Content = text,
                    Background = bg,
                    Foreground = fg,
                    BorderThickness = new Thickness(0),
                    Padding = new Thickness(18, 7, 18, 7),
                    FontSize = 13,
                    FontWeight = FontWeights.SemiBold,
                    Cursor = Cursors.Hand
                };
                var template = new ControlTemplate(typeof(Button));
                var borderFactory = new FrameworkElementFactory(typeof(Border), "bd");
                borderFactory.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Button.BackgroundProperty));
                borderFactory.SetValue(Border.CornerRadiusProperty, new CornerRadius(16));
                borderFactory.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Button.PaddingProperty));
                var cpFactory = new FrameworkElementFactory(typeof(ContentPresenter));
                cpFactory.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Center);
                cpFactory.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
                borderFactory.AppendChild(cpFactory);
                template.VisualTree = borderFactory;

                var hover = new Trigger { Property = Button.IsMouseOverProperty, Value = true };
                hover.Setters.Add(new Setter(Border.OpacityProperty, 0.88, "bd"));
                template.Triggers.Add(hover);

                btn.Template = template;
                return btn;
            }
        }

        private static class JobObject
        {
            private const int JobObjectExtendedLimitInformation = 9;
            private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;

            [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
            private static extern IntPtr CreateJobObject(IntPtr lpJobAttributes, string lpName);

            [DllImport("kernel32.dll")]
            private static extern bool SetInformationJobObject(IntPtr hJob, int infoType, IntPtr lpJobObjectInfo, uint cbJobObjectInfoLength);

            [DllImport("kernel32.dll", SetLastError = true)]
            private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

            [DllImport("kernel32.dll", SetLastError = true)]
            private static extern bool CloseHandle(IntPtr hObject);

            [StructLayout(LayoutKind.Sequential)]
            private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
            {
                public long PerProcessUserTimeLimit;
                public long PerJobUserTimeLimit;
                public uint LimitFlags;
                public UIntPtr MinimumWorkingSetSize;
                public UIntPtr MaximumWorkingSetSize;
                public uint ActiveProcessLimit;
                public UIntPtr Affinity;
                public uint PriorityClass;
                public uint SchedulingClass;
            }

            [StructLayout(LayoutKind.Sequential)]
            private struct IO_COUNTERS
            {
                public ulong ReadOperationCount;
                public ulong WriteOperationCount;
                public ulong OtherOperationCount;
                public ulong ReadTransferCount;
                public ulong WriteTransferCount;
                public ulong OtherTransferCount;
            }

            [StructLayout(LayoutKind.Sequential)]
            private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
            {
                public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
                public IO_COUNTERS IoInfo;
                public UIntPtr ProcessMemoryLimit;
                public UIntPtr JobMemoryLimit;
                public UIntPtr PeakProcessMemoryUsed;
                public UIntPtr PeakJobMemoryUsed;
            }

            public static IntPtr CreateKillOnCloseJob()
            {
                IntPtr handle = CreateJobObject(IntPtr.Zero, null);
                if (handle == IntPtr.Zero) return IntPtr.Zero;

                var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
                info.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;

                int length = Marshal.SizeOf(typeof(JOBOBJECT_EXTENDED_LIMIT_INFORMATION));
                IntPtr ptr = Marshal.AllocHGlobal(length);
                try
                {
                    Marshal.StructureToPtr(info, ptr, false);
                    if (!SetInformationJobObject(handle, JobObjectExtendedLimitInformation, ptr, (uint)length))
                    {
                        CloseHandle(handle);
                        return IntPtr.Zero;
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(ptr);
                }
                return handle;
            }

            public static void AssignProcess(IntPtr job, IntPtr processHandle)
            {
                try { AssignProcessToJobObject(job, processHandle); } catch { }
            }

            public static void Close(IntPtr job)
            {
                try { CloseHandle(job); } catch { }
            }
        }
    }
}
