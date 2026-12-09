using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

namespace DiskSpaceMonitor
{
    public sealed class Change
    {
        public string Path, Kind;
        public long Delta;
    }
    public sealed class Result
    {
        public string Root, Previous, Pending, State;
        public bool Baseline, Unavailable;
        public long Added, Grown, Shrunk, Deleted, Count, Total, Free, Capacity, FreeChange;
        public int Errors, Skipped;
        public Dictionary<string, long> Folders = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        public List<Change> Biggest = new List<Change>();
        public Dictionary<string, long> DirectoryBytes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, long> DirectBytes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, long> DirectoryCounts = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        public bool CountExact = true;
        public List<Change> LargestFiles = new List<Change>();
        public long Net { get { return Added + Grown - Shrunk - Deleted; } }
    }
    public static class Engine
    {
        public static string Full(string p) { return Path.GetFullPath(p).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar; }
        // Enumerated paths are already absolute. Do not pass them through legacy GetFullPath.
        public static bool Under(string path, string parent) { return (path.TrimEnd('\\') + "\\").StartsWith(parent.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase); }
        public static string Parent(string path) { string p = path.TrimEnd('\\'); int at = p.LastIndexOf('\\'); return at < 0 ? null : at == 2 && p[1] == ':' ? p.Substring(0, 3) : p.Substring(0, at); }
        public static string Size(long n) { return (n / 1073741824.0).ToString("N3") + " GB"; }
        public static string H(string s) { return SecurityElement.Escape(s ?? ""); }
        static string Csv(string s) { return "\"" + (s ?? "").Replace("\"", "\"\"") + "\""; }
        static string StateName(string root)
        {
            using (var hash = System.Security.Cryptography.SHA256.Create())
                return BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(root.ToUpperInvariant()))).Replace("-", "").Substring(0, 20) + ".snapshot";
        }
        public static List<Result> Scan(string[] roots, string output, Action<string> progress, CancellationToken cancel, Func<string, bool> denied = null)
        {
            Directory.CreateDirectory(output);
            using (var gate = new FileStream(Path.Combine(output, "scan.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                string id = DateTime.Now.ToString("yyyyMMdd_HHmmss") + "_" + Guid.NewGuid().ToString("N").Substring(0, 6);
                string report = Path.Combine(output, "reports", id);
                Directory.CreateDirectory(report);
                var results = new List<Result>();
                var pending = new List<string>();
                try
                {
                    using (var csv = new StreamWriter(Path.Combine(report, "changes.csv"), false, new UTF8Encoding(true)))
                    using (var errors = new StreamWriter(Path.Combine(report, "errors.csv"), false, new UTF8Encoding(true)))
                    {
                        csv.WriteLine("类型,扫描根目录,文件路径,原字节数,现字节数,变化字节数");
                        errors.WriteLine("路径,原因");
                        foreach (string input in roots.Distinct(StringComparer.OrdinalIgnoreCase))
                        {
                            cancel.ThrowIfCancellationRequested();
                            string root = Full(input);
                            if (Under(root, output)) throw new ArgumentException("扫描路径不能位于数据目录内。");
                            var r = new Result { Root = root, State = Path.Combine(output, StateName(root)) };
                            r.Pending = r.State + ".pending";
                            pending.Add(r.Pending);
                            results.Add(r);
                            var old = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
                            r.Baseline = !File.Exists(r.State);
                            if (!r.Baseline)
                            {
                                using (var reader = new BinaryReader(File.OpenRead(r.State), Encoding.UTF8))
                                {
                                    if (reader.ReadString() != "DSM1" || reader.ReadString() != root) throw new IOException("基线格式不正确：" + r.State);
                                    r.Previous = new DateTime(reader.ReadInt64()).ToString("yyyy-MM-dd HH:mm:ss");
                                    r.Free = reader.ReadInt64();
                                    while (reader.BaseStream.Position < reader.BaseStream.Length)
                                    {
                                        cancel.ThrowIfCancellationRequested();
                                        old.Add(reader.ReadString(), reader.ReadInt64());
                                    }
                                }
                            }
                            try
                            {
                                NativeFiles.Entries(root).Take(1).ToArray();
                                var drive = new DriveInfo(Path.GetPathRoot(root));
                                long available = drive.AvailableFreeSpace;
                                r.FreeChange = r.Baseline ? 0 : available - r.Free;
                                r.Free = available;
                                r.Capacity = drive.TotalSize;
                            }
                            catch (Exception e)
                            {
                                if (!(e is IOException || e is UnauthorizedAccessException)) throw;
                                r.Unavailable = true; r.Errors++;
                                errors.WriteLine(Csv(root) + "," + Csv(e.Message));
                                continue;
                            }
                            var blocked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            Action<string, Exception> protect = (p, e) => {
                                blocked.Add(p.TrimEnd(Path.DirectorySeparatorChar)); r.Skipped++;
                                if (e != null) { r.Errors++; errors.WriteLine(Csv(p) + "," + Csv(e.Message)); }
                            };
                            Action<string, string, long, long> changed = (kind, path, before, after) => {
                                long delta = after - before;
                                csv.WriteLine(Csv(kind) + "," + Csv(root) + "," + Csv(path) + "," + before + "," + after + "," + delta);
                                if (delta > 0)
                                {
                                    string folder = Parent(path);
                                    long n; r.Folders.TryGetValue(folder, out n); r.Folders[folder] = n + delta;
                                    r.Biggest.Add(new Change { Path = path, Kind = kind, Delta = delta });
                                    if (r.Biggest.Count > 200) r.Biggest = r.Biggest.OrderByDescending(c => c.Delta).Take(100).ToList();
                                }
                            };
                            using (var writer = new BinaryWriter(File.Create(r.Pending), Encoding.UTF8))
                            {
                                writer.Write("DSM1"); writer.Write(root); writer.Write(DateTime.Now.Ticks); writer.Write(r.Free);
                                var directories = new Stack<string>();
                                directories.Push(root);
                                var watch = Stopwatch.StartNew();
                                while (directories.Count > 0)
                                {
                                    cancel.ThrowIfCancellationRequested();
                                    string directory = directories.Pop();
                                    NativeFiles.Entry[] entries;
                                    try
                                    {
                                        if (denied != null && denied(directory)) throw new UnauthorizedAccessException("模拟不可读目录");
                                        entries = NativeFiles.Entries(directory).ToArray();
                                    }
                                    catch (Exception e)
                                    {
                                        if (!(e is IOException || e is UnauthorizedAccessException)) throw;
                                        protect(directory, e); continue;
                                    }
                                    if (watch.ElapsedMilliseconds > 250) { progress(root + "  已读取 " + r.Count.ToString("N0") + " 个文件\n" + directory); watch.Restart(); }
                                    foreach (var entry in entries)
                                    {
                                        string path = entry.Path;
                                        cancel.ThrowIfCancellationRequested();
                                        if (Under(path, output)) { protect(path, null); continue; }
                                        long n;
                                        try
                                        {
                                            FileAttributes attributes = entry.Attributes;
                                            if ((attributes & FileAttributes.ReparsePoint) != 0) { protect(path, null); continue; }
                                            if ((attributes & FileAttributes.Directory) != 0) { directories.Push(path); continue; }
                                            n = entry.Length;
                                        }
                                        catch (Exception e)
                                        {
                                            if (!(e is IOException || e is UnauthorizedAccessException)) throw;
                                            protect(path, e); continue;
                                        }
                                        r.Count++; r.Total += n;
                                        string folder = Parent(path); long bytes;
                                        r.DirectBytes.TryGetValue(folder, out bytes); r.DirectBytes[folder] = bytes + n;
                                        while (folder != null && Under(folder, root))
                                        {
                                            r.DirectoryBytes.TryGetValue(folder, out bytes); r.DirectoryBytes[folder] = bytes + n;
                                            long count; r.DirectoryCounts.TryGetValue(folder, out count); r.DirectoryCounts[folder] = count + 1;
                                            if (folder.TrimEnd('\\').Equals(root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) break;
                                            folder = Parent(folder);
                                        }
                                        r.LargestFiles.Add(new Change { Path = path, Kind = "文件", Delta = n });
                                        if (r.LargestFiles.Count > 1000) r.LargestFiles = r.LargestFiles.OrderByDescending(x => x.Delta).Take(500).ToList();
                                        long before;
                                        bool existed = old.TryGetValue(path, out before);
                                        if (!r.Baseline)
                                        {
                                            if (!existed) { r.Added += n; changed("新增", path, 0, n); }
                                            else if (n > before) { r.Grown += n - before; changed("增长", path, before, n); }
                                            else if (n < before) { r.Shrunk += before - n; changed("缩小", path, before, n); }
                                        }
                                        old.Remove(path);
                                        writer.Write(path); writer.Write(n);
                                    }
                                }
                                foreach (var item in old)
                                {
                                    cancel.ThrowIfCancellationRequested();
                                    string parent = item.Key;
                                    bool hidden = false;
                                    while (!String.IsNullOrEmpty(parent))
                                    {
                                        if (blocked.Contains(parent.TrimEnd(Path.DirectorySeparatorChar))) { hidden = true; break; }
                                        parent = Parent(parent);
                                    }
                                    if (hidden) { writer.Write(item.Key); writer.Write(item.Value); }
                                    else { r.Deleted += item.Value; changed("删除或移出", item.Key, item.Value, 0); }
                                }
                            }
                            r.Biggest = r.Biggest.OrderByDescending(c => c.Delta).Take(100).ToList();
                            r.LargestFiles = r.LargestFiles.OrderByDescending(c => c.Delta).Take(500).ToList();
                        }
                    }
                    cancel.ThrowIfCancellationRequested();
                    string page = Render(results, report);
                    File.WriteAllText(Path.Combine(report, "report.html"), page, Encoding.UTF8);
                    // Commit only after every requested scan has finished; cancellation preserves baselines.
                    foreach (var r in results.Where(x => !x.Unavailable))
                    {
                        if (File.Exists(r.State)) File.Replace(r.Pending, r.State, null);
                        else File.Move(r.Pending, r.State);
                    }
                    File.WriteAllText(Path.Combine(output, "最新报告.html"), page, Encoding.UTF8);
                    UsageStore.Save(results, Path.Combine(output, "occupancy.bin"));
                    return results;
                }
                finally
                {
                    foreach (string path in pending) if (File.Exists(path)) { try { File.Delete(path); } catch (IOException) { } }
                }
            }
        }
        static string Render(List<Result> results, string report)
        {
            var b = new StringBuilder("<!doctype html><meta charset='utf-8'><title>磁盘观察 · 空间报告</title><style>body{font:16px/1.7 'Segoe UI','Microsoft YaHei',sans-serif;background:#f3f6fb;color:#1c2c42;max-width:1200px;margin:40px auto;padding:0 28px}table{border-collapse:collapse;width:100%;background:white}td,th{padding:10px;border:1px solid #dbe3ed;text-align:left;overflow-wrap:anywhere}h2{margin-top:36px}.note{color:#59718a}</style><h1>磁盘观察 · 空间变化报告</h1>");
            b.Append("<p>完成于 " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " · 本机时间</p>");
            foreach (var r in results)
            {
                b.Append("<h2>" + H(r.Root) + "</h2>");
                if (r.Unavailable) { b.Append("<p>本次无法读取，原基线保留。详见 errors.csv。</p>"); continue; }
                b.Append("<p>剩余 " + Size(r.Free) + " / " + Size(r.Capacity) + "；读取 " + r.Count.ToString("N0") + " 个文件；跳过 " + r.Skipped + " 项（读取失败 " + r.Errors + " 项）。</p>");
                b.Append("<h3>当前大文件 · 前 100 项（首次扫描即可查看）</h3><table><tr><th>文件</th><th>逻辑大小</th></tr>");
                foreach (var item in r.LargestFiles.Take(100)) b.Append("<tr><td>" + H(item.Path) + "</td><td>" + Size(item.Delta) + "</td></tr>");
                b.Append("</table><h3>当前大目录 · 含子目录，前 100 项</h3><p>父目录包含子目录大小，各行不可相加。交互方块图请在程序内查看。</p><table><tr><th>目录</th><th>逻辑大小</th></tr>");
                foreach (var item in r.DirectoryBytes.OrderByDescending(x => x.Value).Take(100)) b.Append("<tr><td>" + H(item.Key) + "</td><td>" + Size(item.Value) + "</td></tr>");
                b.Append("</table>");
                if (r.Baseline) { b.Append("<p>首次基线已建立，下次扫描将显示新增和增长。</p>"); continue; }
                b.Append("<p>对比 " + H(r.Previous) + "；实际剩余空间变化 " + Size(r.FreeChange) + "（负数表示空间减少）。</p>");
                b.Append("<table><tr><th>新增文件</th><th>已有文件增长</th><th>缩小</th><th>删除或移出</th><th>文件净增长</th></tr><tr>");
                foreach (long n in new long[] { r.Added, r.Grown, r.Shrunk, r.Deleted, r.Net }) b.Append("<td>" + Size(n) + "</td>");
                b.Append("</tr></table><h3>目录增长榜 · 直属文件，前 100 项</h3><table><tr><th>目录</th><th>新增 + 增长</th></tr>");
                foreach (var item in r.Folders.OrderByDescending(x => x.Value).Take(100)) b.Append("<tr><td>" + H(item.Key) + "</td><td>" + Size(item.Value) + "</td></tr>");
                b.Append("</table><h3>文件增长榜 · 前 100 项</h3><table><tr><th>文件</th><th>类型</th><th>增加量</th></tr>");
                foreach (var item in r.Biggest) b.Append("<tr><td>" + H(item.Path) + "</td><td>" + H(item.Kind) + "</td><td>" + Size(item.Delta) + "</td></tr>");
                b.Append("</table>");
            }
            b.Append("<p class='note'>完整字节明细：" + H(Path.Combine(report, "changes.csv")) + "<br>读取失败记录：" + H(Path.Combine(report, "errors.csv")) + "</p>");
            b.Append("<p class='note'>此报告比较两次扫描，不能追溯首次基线之前的记录，不能确认写入程序；扫描间新增又删除的文件不会被记录。移动和改名按删除及新增统计。逻辑大小与实际磁盘占用可能不同（压缩、稀疏文件、硬链接、系统保留空间等）。跳过重解析点与监控数据目录，不读取文件内容。不可读路径保留旧记录，恢复可读后的变化可能跨越多次扫描。路径已进行 HTML 转义；CSV 含原始本机路径，分享或导入表格前请留意隐私及不可信文件名。</p>");
            return b.ToString();
        }
    }

    public sealed class MonitorForm : Form
    {
        readonly string home, data, config;
        readonly bool smoke;
        readonly NotifyIcon tray = new NotifyIcon();
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        readonly CheckBox driveC = new CheckBox(), driveD = new CheckBox(), automatic = new CheckBox(), startup = new CheckBox();
        readonly DateTimePicker at = new DateTimePicker();
        readonly Label status = new Label(), cSpace = new Label(), dSpace = new Label(), schedule = new Label();
        readonly Button scanButton = new Button(), cancelButton = new Button();
        readonly ProgressBar progress = new ProgressBar();
        readonly ListView list = new ListView();
        readonly ToolTip tips = new ToolTip();
        readonly RestController rest;
        CancellationTokenSource cancellation;
        bool loading = true, busy, quitting, trayHint;
        string lastAttempt = "";
        List<Result> latestResults;
        DateTime latestTime;
        public MonitorForm(string baseDirectory, bool smokeTest, bool countdownDemo = false)
        {
            home = baseDirectory; data = Path.Combine(home, "监控数据"); config = Path.Combine(home, "settings.ini"); smoke = smokeTest;
            Text = "磁盘观察 6 · 提醒倒计时版"; ClientSize = new Size(960, 740); MinimumSize = new Size(900, 740);
            StartPosition = FormStartPosition.CenterScreen; BackColor = Color.FromArgb(244, 247, 252);
            Font = new Font("Microsoft YaHei UI", 10F); AutoScaleMode = AutoScaleMode.Dpi;
            Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            var title = LabelAt("磁盘观察", 28, 20, 650, 40, 24, FontStyle.Bold); Controls.Add(title);
            Controls.Add(LabelAt("第一次看当前占用，以后追踪每日增长。", 30, 70, 650, 28, 11, FontStyle.Regular));
            var cp = Card(28, 116, 442, 105); var dp = Card(490, 116, 442, 105);
            driveC.Text = "C 盘"; driveD.Text = "D 盘";
            foreach (CheckBox check in new[] { driveC, driveD }) { check.Checked = true; check.SetBounds(18, 14, 120, 30); check.Font = new Font(Font.FontFamily, 13, FontStyle.Bold); check.CheckedChanged += SettingsChanged; }
            cp.Controls.Add(driveC); dp.Controls.Add(driveD);
            cSpace.SetBounds(18, 58, 410, 26); dSpace.SetBounds(18, 58, 410, 26); cp.Controls.Add(cSpace); dp.Controls.Add(dSpace);
            Controls.Add(cp); Controls.Add(dp);
            scanButton.Text = "开始扫描"; scanButton.SetBounds(28, 242, 142, 42); scanButton.BackColor = Color.FromArgb(36, 99, 222); scanButton.ForeColor = Color.White; scanButton.FlatStyle = FlatStyle.Flat;
            scanButton.Click += (s, e) => StartScan(); Controls.Add(scanButton);
            cancelButton.Text = "取消扫描"; cancelButton.SetBounds(182, 242, 120, 42); cancelButton.Enabled = false; cancelButton.Click += (s, e) => { if (cancellation != null) { cancellation.Cancel(); status.Text = "正在取消，当前基线将保留……"; } }; Controls.Add(cancelButton);
            AddButton("查看最新报告", 320, 242, 150, () => OpenReport());
            AddButton("占用图 / 大文件", 490, 242, 150, () => OpenSpace());
            AddButton("收起到托盘", 658, 242, 130, () => HideToTray());
            AddButton("退出程序", 802, 242, 130, () => Quit());
            var settingsPanel = Card(28, 302, 904, 84);
            automatic.Text = "每天自动扫描"; automatic.SetBounds(18, 12, 150, 28); automatic.CheckedChanged += SettingsChanged;
            at.Format = DateTimePickerFormat.Custom; at.CustomFormat = "HH:mm"; at.ShowUpDown = true; at.SetBounds(177, 12, 88, 28); at.Value = DateTime.Today.AddHours(20); at.ValueChanged += SettingsChanged;
            startup.Text = "登录 Windows 后启动"; startup.SetBounds(300, 12, 250, 28); startup.CheckedChanged += StartupChanged;
            schedule.SetBounds(18, 47, 860, 26); schedule.ForeColor = Color.FromArgb(88, 107, 132);
            settingsPanel.Controls.AddRange(new Control[] { automatic, at, startup, schedule }); Controls.Add(settingsPanel);
            status.SetBounds(28, 403, 904, 54); status.AutoEllipsis = true; status.Text = "准备就绪。首次扫描即可查看大文件和目录占用，第二次起同时显示增长。"; Controls.Add(status);
            progress.SetBounds(28, 463, 904, 6); Controls.Add(progress);
            list.SetBounds(28, 489, 904, 158); list.View = View.Details; list.FullRowSelect = true; list.GridLines = false; list.BorderStyle = BorderStyle.None;
            list.Columns.Add("最近一次扫描", 130); list.Columns.Add("当前文件总量", 155); list.Columns.Add("已读文件数", 145); list.Columns.Add("文件净增长", 145); list.Columns.Add("结果", 300); Controls.Add(list);
            Controls.Add(LabelAt("扫描不改动文件；右键删除需确认。关闭窗口后驻留托盘，退出后停止监控。", 28, 666, 904, 25, 10, FontStyle.Regular));
            var location = LabelAt("数据保存在：" + data, 28, 696, 904, 25, 9, FontStyle.Regular); location.AutoEllipsis = true; tips.SetToolTip(location, data); Controls.Add(location);
            var menu = new ContextMenuStrip(); menu.Items.Add("打开主窗口", null, (s, e) => ShowMain()); menu.Items.Add("开始扫描", null, (s, e) => StartScan()); menu.Items.Add("查看最新报告", null, (s, e) => OpenReport()); menu.Items.Add(new ToolStripSeparator()); menu.Items.Add("退出程序", null, (s, e) => Quit());
            menu.Items.Insert(2, new ToolStripMenuItem("占用图 / 大文件", null, (s, e) => OpenSpace()));
            menu.Items.Insert(3, new ToolStripMenuItem("打开历史记录", null, (s, e) => OpenFolder()));
            rest = new RestController(this, Path.Combine(home, "rest-settings.ini"), !smoke);
            menu.Items.Insert(0, new ToolStripMenuItem("绿色休息提醒设置", null, (s, e) => OpenRestSettings()));
            var restButton = new Button { Text = rest.ButtonText, Bounds = new Rectangle(720, 28, 212, 40), BackColor = Color.FromArgb(221, 241, 226) };
            rest.DisplayChanged += () => restButton.Text = rest.ButtonText;
            tips.SetToolTip(restButton, "绿色休息提醒：点击调整间隔、持续时间与透明度");
            if (countdownDemo) rest.PreviewCountdownForTest();
            restButton.Click += (s, e) => OpenRestSettings(); Controls.Add(restButton); restButton.BringToFront();
            tray.Icon = Icon; tray.Text = "磁盘观察 · 就绪"; tray.ContextMenuStrip = menu; tray.DoubleClick += (s, e) => ShowMain(); tray.Visible = !smoke;
            LoadSettings(); loading = false; UpdateSchedule(); RefreshSpace();
            if (!smoke && File.Exists(Path.Combine(data, "occupancy.bin")))
            {
                try { latestResults = UsageStore.Load(Path.Combine(data, "occupancy.bin"), out latestTime); FillSummary(true); status.Text = "已载入 " + latestTime.ToString("yyyy-MM-dd HH:mm:ss") + " 的占用结果，可直接查看占用图或重新扫描。"; }
                catch (Exception ex) { status.Text = "旧占用记录无法载入，请重新扫描：" + ex.Message; }
            }
            timer.Interval = 15000; timer.Tick += (s, e) => Tick(); if (!smoke) timer.Start();
            FormClosing += (s, e) => { if (!quitting && !smoke && e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; HideToTray(); } };
            FormClosed += (s, e) => { rest.Dispose(); timer.Stop(); tray.Visible = false; tray.Dispose(); timer.Dispose(); tips.Dispose(); };
        }
        void OpenRestSettings() { using (var dialog = new RestSettingsForm(rest)) dialog.ShowDialog(this); }
        static Label LabelAt(string text, int x, int y, int w, int h, float size, FontStyle style)
        { return new Label { Text = text, Bounds = new Rectangle(x, y, w, h), Font = new Font("Microsoft YaHei UI", size, style), ForeColor = Color.FromArgb(30, 47, 70) }; }
        static Panel Card(int x, int y, int w, int h) { return new Panel { Bounds = new Rectangle(x, y, w, h), BackColor = Color.White }; }
        void AddButton(string text, int x, int y, int w, Action action) { var b = new Button { Text = text, Bounds = new Rectangle(x, y, w, 42) }; b.Click += (s, e) => action(); Controls.Add(b); }
        void RefreshSpace()
        {
            foreach (var pair in new[] { Tuple.Create("C", cSpace), Tuple.Create("D", dSpace) })
                try { var d = new DriveInfo(pair.Item1); pair.Item2.Text = "剩余 " + Engine.Size(d.AvailableFreeSpace) + " / " + Engine.Size(d.TotalSize); pair.Item2.ForeColor = d.AvailableFreeSpace < d.TotalSize / 10 ? Color.Firebrick : Color.FromArgb(65, 91, 122); }
                catch (IOException) { pair.Item2.Text = "磁盘暂不可用"; }
        }
        void LoadSettings()
        {
            if (File.Exists(config)) foreach (string line in File.ReadAllLines(config))
            {
                var p = line.Split(new[] { '=' }, 2); if (p.Length != 2) continue;
                if (p[0] == "C") driveC.Checked = p[1] == "1";
                if (p[0] == "D") driveD.Checked = p[1] == "1";
                if (p[0] == "Auto") automatic.Checked = p[1] == "1";
                DateTime parsed; if (p[0] == "At" && DateTime.TryParseExact(p[1], "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed)) at.Value = DateTime.Today.Add(parsed.TimeOfDay);
                if (p[0] == "LastAttempt") lastAttempt = p[1];
            }
            using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run"))
                startup.Checked = key != null && String.Equals(key.GetValue("DiskSpaceObserver") as string, "\"" + Application.ExecutablePath + "\" --tray", StringComparison.OrdinalIgnoreCase);
        }
        void SaveSettings()
        {
            File.WriteAllLines(config, new[] { "C=" + (driveC.Checked ? "1" : "0"), "D=" + (driveD.Checked ? "1" : "0"), "Auto=" + (automatic.Checked ? "1" : "0"), "At=" + at.Value.ToString("HH:mm"), "LastAttempt=" + lastAttempt }, Encoding.UTF8);
        }
        void SettingsChanged(object sender, EventArgs e)
        {
            if (loading) return;
            if (!driveC.Checked && !driveD.Checked) { loading = true; ((CheckBox)sender).Checked = true; loading = false; return; }
            try { SaveSettings(); UpdateSchedule(); } catch (Exception ex) { MessageBox.Show(this, "设置保存失败：" + ex.Message); }
        }
        void StartupChanged(object sender, EventArgs e)
        {
            if (loading || smoke) return;
            try { using (var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run")) { if (startup.Checked) key.SetValue("DiskSpaceObserver", "\"" + Application.ExecutablePath + "\" --tray"); else key.DeleteValue("DiskSpaceObserver", false); } }
            catch (Exception ex) { loading = true; startup.Checked = !startup.Checked; loading = false; MessageBox.Show(this, "无法修改启动设置：" + ex.Message); }
        }
        void UpdateSchedule() { schedule.Text = automatic.Checked ? "每天 " + at.Value.ToString("HH:mm") + " 扫描；需保持程序运行，错过时间后当天补扫一次。" : "自动扫描未启用。可先手动建立基线，再开启每日监控。"; }
        void Tick()
        {
            RefreshSpace();
            if (!busy && automatic.Checked && DateTime.Now.TimeOfDay >= at.Value.TimeOfDay && lastAttempt != DateTime.Today.ToString("yyyy-MM-dd"))
            {
                lastAttempt = DateTime.Today.ToString("yyyy-MM-dd");
                try { SaveSettings(); StartScan(); } catch (Exception ex) { status.Text = "自动扫描启动失败：" + ex.Message; }
            }
        }
        public async void StartScan()
        {
            if (busy) { ShowMain(); return; }
            var roots = new List<string>(); if (driveC.Checked) roots.Add(@"C:\"); if (driveD.Checked) roots.Add(@"D:\");
            if (roots.Count == 0) { MessageBox.Show(this, "请至少选择一个磁盘。"); return; }
            foreach (Form child in OwnedForms) if (child is SpaceForm) child.Close();
            busy = true; cancellation = new CancellationTokenSource(); scanButton.Enabled = false; cancelButton.Enabled = true; driveC.Enabled = driveD.Enabled = false;
            progress.Style = ProgressBarStyle.Marquee; status.Text = "正在准备扫描，请稍候……"; tray.Text = "磁盘观察 · 扫描中";
            var updates = new Progress<string>(text => { status.Text = text; });
            try
            {
                var results = await Task.Run(() => Engine.Scan(roots.ToArray(), data, text => ((IProgress<string>)updates).Report(text), cancellation.Token));
                latestResults = results; latestTime = DateTime.Now; FillSummary(false);
                status.Text = DateTime.Now.ToString("HH:mm:ss") + " 扫描完成。点击“占用图 / 大文件”查看当前空间分布。";
                if (results.Any(r => r.Unavailable)) status.Text += " 部分磁盘不可用。";
                if (Visible) OpenSpace();
                if (!Visible) tray.ShowBalloonTip(5000, "磁盘观察", "扫描完成，双击托盘图标查看结果。", ToolTipIcon.Info);
            }
            catch (OperationCanceledException) { status.Text = "扫描已取消，原基线保留；未完成的明细留在历史目录，不作为完成报告。"; }
            catch (Exception ex)
            {
                status.Text = "扫描未完成：" + ex.Message;
                try { Directory.CreateDirectory(data); File.AppendAllText(Path.Combine(data, "运行错误.log"), DateTime.Now + "\r\n" + ex + "\r\n", Encoding.UTF8); } catch (IOException) { }
            }
            finally
            {
                busy = false; cancellation.Dispose(); cancellation = null; scanButton.Enabled = true; cancelButton.Enabled = false; driveC.Enabled = driveD.Enabled = true;
                progress.Style = ProgressBarStyle.Blocks; tray.Text = "磁盘观察 · 就绪"; RefreshSpace();
                if (quitting) Close();
            }
        }
        void OpenReport() { string path = Path.Combine(data, "最新报告.html"); if (File.Exists(path)) Launch(path); else MessageBox.Show(this, "还没有报告，请先完成一次扫描。"); }
        void FillSummary(bool loaded)
        {
            list.Items.Clear();
            foreach (var r in latestResults) list.Items.Add(new ListViewItem(new[] { r.Root, Engine.Size(r.Total), r.CountExact ? r.Count.ToString("N0") : "待完整统计", loaded ? "见最新报告" : r.Baseline ? "首次基线" : Engine.Size(r.Net), r.Unavailable ? "不可用" : "可查看占用图；跳过 " + r.Skipped + " 项" }));
        }
        void OpenSpace()
        {
            if (latestResults == null) { MessageBox.Show(this, "请先完成一次新版扫描，即可查看当前占用图和大文件。首次不需要等到第二天。"); return; }
            // A single analysis window avoids acting on another window's stale snapshot.
            foreach (Form child in OwnedForms) if (child is SpaceForm) { child.Activate(); return; }
            new SpaceForm(latestResults, latestTime, () => {
                if (busy) throw new IOException("正在扫描，请待扫描结束后再删除。");
                Directory.CreateDirectory(data);
                return new FileStream(Path.Combine(data, "scan.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }, () => {
                FillSummary(true); RefreshSpace();
                status.Text = "已即时更新占用图，可继续浏览或删除。移到回收站不代表磁盘可用空间已增加。";
                try { UsageStore.Save(latestResults, Path.Combine(data, "occupancy.bin")); }
                catch (Exception ex) { status.Text += " 本次更新未能保存：" + ex.Message; }
            }, () => StartScan()).Show(this);
        }
        void OpenFolder() { string path = Path.Combine(data, "reports"); Directory.CreateDirectory(path); Launch(path); }
        void Launch(string path) { try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); } catch (Exception ex) { MessageBox.Show(this, ex.Message); } }
        public void ShowMain() { Show(); WindowState = FormWindowState.Normal; Activate(); }
        public void HideToTray() { Hide(); if (!trayHint) { tray.ShowBalloonTip(4000, "磁盘观察", "已收起到托盘。双击图标打开，右键可退出。", ToolTipIcon.Info); trayHint = true; } }
        void Quit()
        {
            quitting = true;
            if (busy) { cancellation.Cancel(); status.Text = "正在安全停止扫描并退出……"; }
            else Close();
        }
    }

    public static class Program
    {
        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool SetProcessDPIAware();
        [STAThread]
        public static int Main(string[] args)
        {
            string home = AppDomain.CurrentDomain.BaseDirectory;
            if (args.Length >= 2 && args[0] == "--self-test") return Tests.Run(args[1]);
            if (args.Length >= 2 && args[0] == "--recycle-test") return Tests.RunRecycle(args[1]);
            if (args.Length >= 2 && args[0] == "--rest-test") return RestTests.Run(args[1]);
            if (args.Length >= 2 && args[0] == "--incremental-test") return IncrementalTests.Run(args[1]);
            bool restSmoke = args.Length >= 2 && args[0] == "--rest-ui-test";
            bool restSettingsSmoke = args.Length >= 2 && args[0] == "--rest-settings-ui-test";
            bool spaceSmoke = args.Length >= 2 && args[0] == "--space-ui-test";
            bool countdownSmoke = args.Length >= 2 && args[0] == "--countdown-ui-test";
            bool smoke = countdownSmoke || restSmoke || restSettingsSmoke || spaceSmoke || (args.Length >= 2 && args[0] == "--ui-test");
            bool created;
            using (var mutex = new Mutex(true, "Local\\DiskSpaceObserverDesktop" + (smoke ? "Test" : ""), out created))
            {
                if (!created) { MessageBox.Show("磁盘观察已经在运行，请在右下角托盘区双击图标打开。", "磁盘观察"); return 0; }
                try
                {
                    SetProcessDPIAware(); Application.EnableVisualStyles(); Application.SetCompatibleTextRenderingDefault(false);
                    Form form;
                    if (restSmoke) { var preview = new GreenOverlay(new Rectangle(100, 100, 900, 650), 85, () => { }, true); preview.SetRemaining(20); form = preview; }
                    else if (restSettingsSmoke) { var hidden = new Form(); var controller = new RestController(hidden, Path.Combine(home, "rest-settings.ini"), false); form = new RestSettingsForm(controller); form.FormClosed += (s, e) => { controller.Dispose(); hidden.Dispose(); }; }
                    else form = spaceSmoke ? (Form)new SpaceForm(Tests.DemoUsage(), DateTime.Now) : new MonitorForm(home, smoke, countdownSmoke);
                    if (spaceSmoke) form.Text += " · 演示数据";
                    if (args.Contains("--tray")) form.Shown += (s, e) => ((MonitorForm)form).HideToTray();
                    if (smoke) form.Shown += (s, e) => {
                        var timer = new System.Windows.Forms.Timer { Interval = 1200 };
                        timer.Tick += (o, ev) => { timer.Stop(); using (var bitmap = new Bitmap(form.Width, form.Height)) { form.DrawToBitmap(bitmap, new Rectangle(Point.Empty, form.Size)); bitmap.Save(args[1]); } timer.Dispose(); form.Close(); };
                        timer.Start();
                    };
                    Application.Run(form); return 0;
                }
                catch (Exception ex) { MessageBox.Show("程序启动失败：" + ex.Message, "磁盘观察"); return 1; }
            }
        }
    }
    public static class Tests
    {
        public static int RunRecycle(string log)
        {
            string root = Path.Combine(Path.GetTempPath(), "DiskObserverRecycleTest_" + Guid.NewGuid().ToString("N"));
            string home = AppDomain.CurrentDomain.BaseDirectory;
            try
            {
                Check(RecycleActions.Policy(@"C:\Windows\System32", @"C:\", false, home) != null, "system directory protected");
                Check(RecycleActions.Policy(@"C:\", @"C:\", false, home) != null, "drive root protected");
                Check(RecycleActions.Policy(@"D:\test", @"C:\", false, home) != null, "outside scope protected");
                Check(RecycleActions.Policy(@"C:\Users\Example", @"C:\", false, home) != null, "profile root protected");
                Check(RecycleActions.Policy(@"C:\Users\Example\AppData", @"C:\", false, home) != null, "AppData root protected");
                Check(RecycleActions.Policy(@"C:\Users\Example\Downloads", @"C:\", true, home) != null, "aggregate protected");
                Check(RecycleActions.Policy(@"C:\Users\Example\Downloads\ordinary.zip", @"C:\", false, home) == null, "ordinary file permitted");
                Check(RecycleActions.Policy(@"C:\Users\Example\..\..\Windows", @"C:\", false, home) != null, "traversal protected");
                Check(new RecycleSink().PreDeleteItem(0, null) < 0 && new RecycleSink().PreDeleteItem(0x80, null) == 0, "non-recycle operation rejected");
                Directory.CreateDirectory(root);
                string file = Path.Combine(root, "temporary-test-file.txt"); File.WriteAllText(file, "Created only for recycle integration test.");
                RecycleActions.Recycle(new SpaceItem { Path = file, Directory = false }, root, home, IntPtr.Zero);
                Check(!File.Exists(file), "temporary file recycled");
                string folder = Path.Combine(root, "temporary-test-folder"); Directory.CreateDirectory(folder); File.WriteAllText(Path.Combine(folder, "test.txt"), "Fixture only.");
                RecycleActions.Recycle(new SpaceItem { Path = folder, Directory = true }, root, home, IntPtr.Zero);
                Check(!Directory.Exists(folder), "temporary folder recycled");
                File.WriteAllText(log, "PASS: system directory protection, drive root protection, outside-scope protection, profile and AppData roots, aggregate protection, ordinary file allowance, path traversal rejection, permanent-delete veto, real temporary file recycling, real temporary folder recycling.\r\nOnly newly created test fixtures were recycled.\r\n", Encoding.UTF8);
                return 0;
            }
            catch (Exception ex) { File.WriteAllText(log, ex.ToString(), Encoding.UTF8); return 1; }
            finally { if (Directory.Exists(root) && Directory.GetFileSystemEntries(root).Length == 0) Directory.Delete(root); }
        }
        public static List<Result> DemoUsage()
        {
            var r = new Result { Root = @"C:\", Count = 12000, Total = 100L * 1073741824 };
            r.DirectoryBytes[@"C:\"] = r.Total;
            foreach (var pair in new[] { Tuple.Create("用户文件", 42), Tuple.Create("应用程序", 28), Tuple.Create("系统目录", 18), Tuple.Create("下载", 8) })
                r.DirectoryBytes[@"C:\" + pair.Item1] = pair.Item2 * 1073741824L;
            r.DirectBytes[@"C:\"] = 4L * 1073741824;
            r.DirectoryBytes[@"C:\用户文件\视频"] = 30L * 1073741824;
            r.DirectBytes[@"C:\用户文件"] = 12L * 1073741824;
            r.LargestFiles.Add(new Change { Path = @"C:\下载\演示文件.iso", Delta = 8L * 1073741824, Kind = "文件" });
            return new List<Result> { r };
        }
        static void Check(bool condition, string name) { if (!condition) throw new Exception("FAILED: " + name); }
        public static int Run(string log)
        {
            string temp = Path.Combine(Path.GetTempPath(), "DiskObserverTest_" + Guid.NewGuid().ToString("N"));
            var longDirectories = new List<string>(); string longFile = null;
            try
            {
                string root = Path.Combine(temp, "input"), output = Path.Combine(temp, "output"); Directory.CreateDirectory(root);
                string grow = Path.Combine(root, "中文增长.txt"), shrink = Path.Combine(root, "shrink"), sub = Path.Combine(root, "old"); Directory.CreateDirectory(sub);
                File.WriteAllBytes(grow, new byte[10]); File.WriteAllBytes(shrink, new byte[20]); File.WriteAllBytes(Path.Combine(sub, "delete"), new byte[30]);
                Func<Result> scan = () => Engine.Scan(new[] { root }, output, x => { }, CancellationToken.None)[0];
                var first = scan(); Check(first.Baseline && first.Added == 0 && first.Count == 3, "baseline");
                File.WriteAllBytes(grow, new byte[25]); File.WriteAllBytes(shrink, new byte[5]); File.Delete(Path.Combine(sub, "delete")); Directory.Delete(sub); File.WriteAllBytes(Path.Combine(root, "new"), new byte[40]);
                var second = scan(); Check(second.Added == 40 && second.Grown == 15 && second.Shrunk == 15 && second.Deleted == 30 && second.Net == 10, "changes");
                Check(scan().Net == 0, "unchanged");
                Directory.CreateDirectory(sub); File.WriteAllBytes(Path.Combine(sub, "hidden"), new byte[90]); scan();
                var denied = Engine.Scan(new[] { root }, output, x => { }, CancellationToken.None, p => Engine.Full(p) == Engine.Full(sub))[0];
                Check(denied.Deleted == 0 && denied.Errors == 1, "inaccessible protection"); Check(scan().Added == 0, "access restored");
                var token = new CancellationTokenSource(); token.Cancel(); bool canceled = false;
                try { Engine.Scan(new[] { root }, output, x => { }, token.Token); } catch (OperationCanceledException) { canceled = true; }
                Check(canceled && scan().Net == 0, "cancellation");
                byte[] saved = File.ReadAllBytes(first.State);
                var midway = new CancellationTokenSource(); bool midCanceled = false;
                try { Engine.Scan(new[] { root }, output, x => { }, midway.Token, p => { if (Engine.Full(p) == Engine.Full(sub)) midway.Cancel(); return false; }); }
                catch (OperationCanceledException) { midCanceled = true; }
                Check(midCanceled && File.ReadAllBytes(first.State).SequenceEqual(saved), "mid-scan cancellation preserves baseline");
                using (var gate = new FileStream(Path.Combine(output, "scan.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                { bool locked = false; try { scan(); } catch (IOException) { locked = true; } Check(locked, "concurrency lock"); }
                string moved = root + "_away"; Directory.Move(root, moved); Check(scan().Unavailable, "unavailable root"); Directory.Move(moved, root); Check(scan().Added == 0, "baseline retained");
                var nested = Engine.Scan(new[] { root }, Path.Combine(root, "data"), x => { }, CancellationToken.None)[0];
                Check(Engine.Scan(new[] { root }, Path.Combine(root, "data"), x => { }, CancellationToken.None)[0].Net == 0, "exclude output");
                Check(File.ReadAllText(Path.Combine(output, "最新报告.html")).Contains("磁盘观察"), "HTML report");
                Check(first.Total == 60 && first.LargestFiles[0].Delta == 30 && first.DirectoryBytes[root] == 60 && first.DirectoryBytes[sub] == 30, "first-scan occupancy and nested aggregation");
                string deep = root;
                for (int i = 0; i < 9; i++)
                {
                    deep += "\\" + new string((char)('a' + i), 50);
                    Check(NativeFiles.CreateDirectoryW(NativeFiles.Extended(deep), IntPtr.Zero), "create long fixture"); longDirectories.Add(deep);
                }
                longFile = deep + @"\超长路径大文件.bin";
                using (var handle = NativeFiles.CreateFileW(NativeFiles.Extended(longFile), 0x40000000, 0, IntPtr.Zero, 2, 128, IntPtr.Zero))
                using (var stream = new FileStream(handle, FileAccess.Write)) stream.Write(new byte[123456], 0, 123456);
                Check(longFile.Length > 500 && Engine.Under(longFile, root), "long path comparison");
                var longResult = scan();
                Check(longResult.LargestFiles.Any(x => x.Path == longFile && x.Delta == 123456), "native scan beyond 500 characters");
                Check(longResult.DirectoryBytes[deep] == 123456, "long path aggregation");
                Check(scan().Net == 0, "long path repeated scan");
                DateTime when; var persisted = UsageStore.Load(Path.Combine(output, "occupancy.bin"), out when)[0];
                Check(persisted.Total == longResult.Total && persisted.LargestFiles.Any(x => x.Path == longFile), "occupancy persistence");
                var tiles = SpaceMap.LayoutTiles(new List<SpaceItem> { new SpaceItem { Bytes = 60 }, new SpaceItem { Bytes = 30 }, new SpaceItem { Bytes = 10 } }, new Rectangle(0, 0, 1000, 600));
                Check(tiles.Count == 3 && tiles.Sum(x => x.Item1.Width * x.Item1.Height) == 600000 && tiles.All(x => new Rectangle(0, 0, 1000, 600).Contains(x.Item1)), "treemap coverage");
                File.WriteAllText(log, "PASS: baseline, changes, unchanged, inaccessible protection, access restored, cancellation, mid-scan cancellation preserves baseline, concurrency lock, unavailable root, baseline retained, exclude output, HTML report, first-scan occupancy and nested aggregation, long path comparison, native scan beyond 500 characters, long path aggregation, long path repeated scan, occupancy persistence, treemap coverage\r\nLong-path fixture length: " + longFile.Length + " characters\r\n", Encoding.UTF8);
                return 0;
            }
            catch (Exception ex) { File.WriteAllText(log, ex.ToString(), Encoding.UTF8); return 1; }
            finally
            {
                if (longFile != null && longFile.StartsWith(temp + "\\", StringComparison.OrdinalIgnoreCase)) NativeFiles.DeleteFileW(NativeFiles.Extended(longFile));
                foreach (string p in longDirectories.AsEnumerable().Reverse()) if (p.StartsWith(temp + "\\", StringComparison.OrdinalIgnoreCase)) NativeFiles.RemoveDirectoryW(NativeFiles.Extended(p));
                if (Directory.Exists(temp)) Directory.Delete(temp, true);
            }
        }
    }
}
