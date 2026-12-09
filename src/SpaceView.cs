using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace DiskSpaceMonitor
{
    public static class NativeFiles
    {
        public sealed class Entry { public string Path; public long Length; public FileAttributes Attributes; }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct FindData
        {
            public FileAttributes Attributes;
            public System.Runtime.InteropServices.ComTypes.FILETIME Creation, Access, Write;
            public uint High, Low, Reserved0, Reserved1;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Name;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)] public string Alternate;
        }
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr FindFirstFileW(string path, out FindData data);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool FindNextFileW(IntPtr handle, out FindData data);
        [DllImport("kernel32.dll")] static extern bool FindClose(IntPtr handle);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] public static extern bool CreateDirectoryW(string path, IntPtr attributes);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] public static extern bool RemoveDirectoryW(string path);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] public static extern bool DeleteFileW(string path);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] public static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr attributes, uint creation, uint flags, IntPtr template);
        public static string Extended(string p) { return p.StartsWith(@"\\?\") ? p : p.StartsWith(@"\\") ? @"\\?\UNC\" + p.Substring(2) : @"\\?\" + p; }
        public static IEnumerable<Entry> Entries(string directory)
        {
            FindData data;
            IntPtr handle = FindFirstFileW(Extended(directory.TrimEnd('\\') + @"\*"), out data);
            if (handle == new IntPtr(-1))
            {
                int error = Marshal.GetLastWin32Error();
                if (error == 2) yield break; // A valid empty directory.
                throw new IOException(new Win32Exception(error).Message + " (" + error + ")");
            }
            try
            {
                while (true)
                {
                    if (data.Name != "." && data.Name != "..") yield return new Entry { Path = directory.TrimEnd('\\') + "\\" + data.Name, Length = ((long)data.High << 32) | data.Low, Attributes = data.Attributes };
                    if (!FindNextFileW(handle, out data))
                    {
                        int error = Marshal.GetLastWin32Error();
                        if (error != 18) throw new IOException(new Win32Exception(error).Message + " (" + error + ")");
                        break;
                    }
                }
            }
            finally { FindClose(handle); }
        }
    }

    public static class UsageStore
    {
        public static void Save(List<Result> results, string path)
        {
            string temp = path + ".tmp";
            using (var w = new BinaryWriter(File.Create(temp), Encoding.UTF8))
            {
                w.Write("USAGE2"); w.Write(DateTime.Now.Ticks); w.Write(results.Count);
                foreach (var r in results)
                {
                    w.Write(r.Root); w.Write(r.Unavailable); w.Write(r.Count); w.Write(r.Total); w.Write(r.Skipped); w.Write(r.Errors);
                    foreach (var map in new[] { r.DirectoryBytes, r.DirectBytes }) { w.Write(map.Count); foreach (var p in map) { w.Write(p.Key); w.Write(p.Value); } }
                    w.Write(r.LargestFiles.Count); foreach (var file in r.LargestFiles) { w.Write(file.Path); w.Write(file.Delta); }
                    w.Write(r.CountExact); w.Write(r.DirectoryCounts.Count); foreach (var pair in r.DirectoryCounts) { w.Write(pair.Key); w.Write(pair.Value); }
                }
            }
            if (File.Exists(path)) File.Replace(temp, path, null); else File.Move(temp, path);
        }
        public static List<Result> Load(string path, out DateTime time)
        {
            var results = new List<Result>();
            using (var r = new BinaryReader(File.OpenRead(path), Encoding.UTF8))
            {
                string version = r.ReadString(); if (version != "USAGE1" && version != "USAGE2") throw new IOException("占用记录版本不匹配，请重新扫描。");
                time = new DateTime(r.ReadInt64()); int count = r.ReadInt32();
                for (int i = 0; i < count; i++)
                {
                    var result = new Result { Root = r.ReadString(), Unavailable = r.ReadBoolean(), Count = r.ReadInt64(), Total = r.ReadInt64(), Skipped = r.ReadInt32(), Errors = r.ReadInt32() };
                    foreach (var map in new[] { result.DirectoryBytes, result.DirectBytes }) { int n = r.ReadInt32(); for (int j = 0; j < n; j++) map.Add(r.ReadString(), r.ReadInt64()); }
                    int files = r.ReadInt32(); for (int j = 0; j < files; j++) result.LargestFiles.Add(new Change { Path = r.ReadString(), Delta = r.ReadInt64(), Kind = "文件" });
                    if (version == "USAGE2") { result.CountExact = r.ReadBoolean(); int n = r.ReadInt32(); for (int j = 0; j < n; j++) result.DirectoryCounts.Add(r.ReadString(), r.ReadInt64()); }
                    results.Add(result);
                }
            }
            return results;
        }
    }
    public sealed class SpaceItem
    {
        public string Path, Name;
        public long Bytes;
        public bool Directory, Group;
    }
    public sealed class SpaceMap : Control
    {
        readonly List<Tuple<Rectangle, SpaceItem>> tiles = new List<Tuple<Rectangle, SpaceItem>>();
        readonly ToolTip tooltip = new ToolTip();
        public List<SpaceItem> Items = new List<SpaceItem>();
        public Action<SpaceItem> Selected, EnterDirectory;
        public Action<SpaceItem, Point> ContextRequested;
        readonly Color[] palette = { Color.FromArgb(40, 103, 194), Color.FromArgb(15, 135, 138), Color.FromArgb(103, 82, 173), Color.FromArgb(189, 114, 40), Color.FromArgb(48, 126, 167), Color.FromArgb(163, 78, 115) };
        SpaceItem hover;
        public SpaceMap() { DoubleBuffered = true; BackColor = Color.White; }
        protected override void Dispose(bool disposing) { if (disposing) tooltip.Dispose(); base.Dispose(disposing); }
        public static List<Tuple<Rectangle, SpaceItem>> LayoutTiles(List<SpaceItem> items, Rectangle bounds)
        {
            var output = new List<Tuple<Rectangle, SpaceItem>>();
            Split(items.Where(x => x.Bytes > 0).ToList(), bounds, output); return output;
        }
        static void Split(List<SpaceItem> items, Rectangle rect, List<Tuple<Rectangle, SpaceItem>> output)
        {
            if (items.Count == 0 || rect.Width < 1 || rect.Height < 1) return;
            if (items.Count == 1) { output.Add(Tuple.Create(rect, items[0])); return; }
            double total = items.Sum(x => (double)x.Bytes), sum = 0; int cut = 0;
            while (cut < items.Count - 1 && sum < total / 2) { sum += items[cut].Bytes; cut++; }
            if (rect.Width >= rect.Height)
            {
                int width = (int)Math.Round(rect.Width * sum / total);
                Split(items.Take(cut).ToList(), new Rectangle(rect.X, rect.Y, width, rect.Height), output);
                Split(items.Skip(cut).ToList(), new Rectangle(rect.X + width, rect.Y, rect.Width - width, rect.Height), output);
            }
            else
            {
                int height = (int)Math.Round(rect.Height * sum / total);
                Split(items.Take(cut).ToList(), new Rectangle(rect.X, rect.Y, rect.Width, height), output);
                Split(items.Skip(cut).ToList(), new Rectangle(rect.X, rect.Y + height, rect.Width, rect.Height - height), output);
            }
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e); tiles.Clear();
            var items = Items.Where(x => x.Bytes > 0).OrderByDescending(x => x.Bytes).ToList();
            if (items.Count > 60) { var rest = items.Skip(59).ToList(); items = items.Take(59).ToList(); items.Add(new SpaceItem { Name = "其他 " + rest.Count + " 项（见列表）", Bytes = rest.Sum(x => x.Bytes), Group = true }); }
            tiles.AddRange(LayoutTiles(items, ClientRectangle));
            if (items.Count == 0) TextRenderer.DrawText(e.Graphics, "此目录没有可读取的文件大小记录", Font, ClientRectangle, Color.Gray, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            for (int i = 0; i < tiles.Count; i++)
            {
                var tile = tiles[i]; Rectangle r = tile.Item1; r.Inflate(-1, -1); if (r.Width <= 0 || r.Height <= 0) continue;
                using (var brush = new SolidBrush(palette[i % palette.Length])) e.Graphics.FillRectangle(brush, r);
                if (r.Width > 55 && r.Height > Font.Height * 2 + 12)
                {
                    r.Inflate(-8, -6);
                    TextRenderer.DrawText(e.Graphics, tile.Item2.Name, Font, new Rectangle(r.X, r.Y, r.Width, r.Height - Font.Height - 3), Color.White, TextFormatFlags.WordBreak | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
                    TextRenderer.DrawText(e.Graphics, Engine.Size(tile.Item2.Bytes), Font, new Rectangle(r.X, r.Bottom - Font.Height, r.Width, Font.Height), Color.White, TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
                }
            }
        }
        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e); var tile = tiles.FirstOrDefault(x => x.Item1.Contains(e.Location)); var item = tile == null ? null : tile.Item2;
            if (item != hover) { hover = item; tooltip.SetToolTip(this, item == null ? "" : (item.Path ?? item.Name) + "\n" + Engine.Size(item.Bytes) + (item.Directory ? "\n双击进入目录" : "")); }
        }
        protected override void OnMouseClick(MouseEventArgs e) { base.OnMouseClick(e); var tile = tiles.FirstOrDefault(x => x.Item1.Contains(e.Location)); if (tile != null && Selected != null) Selected(tile.Item2); if (e.Button == MouseButtons.Right && tile != null && ContextRequested != null) ContextRequested(tile.Item2, e.Location); }
        protected override void OnMouseDoubleClick(MouseEventArgs e) { base.OnMouseDoubleClick(e); var tile = tiles.FirstOrDefault(x => x.Item1.Contains(e.Location)); if (tile != null && EnterDirectory != null) EnterDirectory(tile.Item2); }
    }

    public sealed class SpaceForm : Form
    {
        readonly List<Result> results;
        readonly List<Button> driveButtons = new List<Button>();
        readonly TextBox address = new TextBox { ReadOnly = true, Dock = DockStyle.Fill };
        readonly Label detail = new Label { Dock = DockStyle.Fill, AutoEllipsis = true };
        readonly SpaceMap map = new SpaceMap { Dock = DockStyle.Fill };
        readonly ListView folders = NewList(), files = NewList();
        readonly Dictionary<string, List<SpaceItem>> children = new Dictionary<string, List<SpaceItem>>(StringComparer.OrdinalIgnoreCase);
        string current;
        Result active;
        SpaceItem selected;
        readonly ContextMenuStrip itemMenu = new ContextMenuStrip();
        readonly ToolStripMenuItem recycleMenu = new ToolStripMenuItem("删除（移到回收站）…");
        readonly Func<IDisposable> deleteGate;
        readonly Action updated, rescan;
        public SpaceForm(List<Result> data, DateTime time, Func<IDisposable> gate = null, Action changed = null, Action refresh = null)
        {
            deleteGate = gate; updated = changed; rescan = refresh;
            results = data;
            Text = "磁盘观察 5 · 删除即时更新"; Size = new Size(1100, 790); MinimumSize = new Size(850, 650); StartPosition = FormStartPosition.CenterScreen;
            Font = new Font("Microsoft YaHei UI", 10); AutoScaleMode = AutoScaleMode.Dpi; BackColor = Color.FromArgb(244, 247, 252);
            Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5, Padding = new Padding(14) };
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 42)); layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 34)); layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100)); layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 42)); layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 62)); Controls.Add(layout);
            var bar = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false };
            foreach (var result in results)
            {
                var button = Button(result.Root, () => SetDrive(result)); button.Tag = result.Root; driveButtons.Add(button); bar.Controls.Add(button);
            }
            Button up = Button("上一级", () => { string p = Engine.Parent(current); if (p != null && Engine.Under(p, active.Root)) Navigate(p); }); bar.Controls.Add(up);
            bar.Controls.Add(Button("返回磁盘", () => Navigate(active.Root)));
            bar.Controls.Add(new Label { Text = "记录：" + time.ToString("yyyy-MM-dd HH:mm:ss"), AutoSize = true, Padding = new Padding(12, 7, 0, 0) }); layout.Controls.Add(bar, 0, 0); layout.Controls.Add(address, 0, 1);
            var tabs = new TabControl { Dock = DockStyle.Fill }; layout.Controls.Add(tabs, 0, 2);
            var spaceTab = new TabPage("目录方块图") { BackColor = Color.White }; var fileTab = new TabPage("全盘大文件 · 前 500") { BackColor = Color.White };
            tabs.TabPages.Add(spaceTab); tabs.TabPages.Add(fileTab);
            var split = new SplitContainer { Size = new Size(1000, 520), Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, SplitterDistance = 280 }; spaceTab.Controls.Add(split);
            split.Panel1.Controls.Add(map); split.Panel2.Controls.Add(folders); fileTab.Controls.Add(files);
            folders.Columns.Add("当前目录下的项目（双击目录进入）", 400); folders.Columns.Add("逻辑大小", 140); folders.Columns.Add("类型", 180);
            files.Columns.Add("文件完整路径", 740); files.Columns.Add("逻辑大小", 150);
            folders.ItemSelectionChanged += (s, e) => { if (e.IsSelected) SelectItem((SpaceItem)e.Item.Tag); };
            files.ItemSelectionChanged += (s, e) => { if (e.IsSelected) SelectItem((SpaceItem)e.Item.Tag); };
            folders.DoubleClick += (s, e) => { if (folders.SelectedItems.Count > 0) EnterItem((SpaceItem)folders.SelectedItems[0].Tag); };
            files.DoubleClick += (s, e) => OpenSelected();
            map.Selected = SelectItem; map.EnterDirectory = EnterItem;
            itemMenu.Items.Add("打开所在位置", null, (s, e) => OpenSelected());
            itemMenu.Items.Add("复制完整路径", null, (s, e) => { if (selected != null && selected.Path != null) Clipboard.SetText(selected.Path); });
            itemMenu.Items.Add(new ToolStripSeparator()); itemMenu.Items.Add(recycleMenu);
            recycleMenu.Click += (s, e) => RecycleSelected();
            map.ContextRequested = (item, point) => ShowItemMenu(item, map, point);
            foreach (var view in new[] { folders, files }) view.MouseUp += (s, e) => {
                if (e.Button != MouseButtons.Right) return; var source = (ListView)s; var hit = source.GetItemAt(e.X, e.Y);
                if (hit == null) { selected = null; return; } hit.Selected = true; ShowItemMenu((SpaceItem)hit.Tag, source, e.Location);
            };
            FormClosed += (s, e) => itemMenu.Dispose();
            var actions = new FlowLayoutPanel { Dock = DockStyle.Fill };
            actions.Controls.Add(Button("打开所在位置", OpenSelected)); actions.Controls.Add(Button("复制完整路径", () => { if (selected != null && selected.Path != null) Clipboard.SetText(selected.Path); }));
            actions.Controls.Add(Button("重新扫描", () => { if (rescan != null) { Close(); rescan(); } }));
            actions.Controls.Add(new Label { AutoSize = true, Text = "右键具体项目 → 删除（移到回收站）", Padding = new Padding(12, 7, 0, 0) }); layout.Controls.Add(actions, 0, 3); layout.Controls.Add(detail, 0, 4);
            if (results.Count > 0) SetDrive(results[0]);
        }
        static ListView NewList() { return new ListView { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, HideSelection = false, MultiSelect = false }; }
        void ShowItemMenu(SpaceItem item, Control control, Point point)
        {
            SelectItem(item);
            string reason = RecycleActions.Policy(item.Path, active.Root, item.Group, AppDomain.CurrentDomain.BaseDirectory);
            recycleMenu.Enabled = deleteGate != null && reason == null;
            recycleMenu.ToolTipText = reason ?? "删除前会再次确认路径";
            itemMenu.Show(control, point);
        }
        void RecycleSelected()
        {
            if (selected == null || deleteGate == null) return;
            SpaceItem item = selected;
            try
            {
                using (deleteGate())
                {
                    string final = RecycleActions.Validate(item, active.Root, AppDomain.CurrentDomain.BaseDirectory);
                    string warning = "将以下" + (item.Directory ? "目录及其中全部内容" : "文件") + "移到回收站？\n\n" + final + "\n\n扫描时的逻辑大小：" + Engine.Size(item.Bytes) + "（当前内容可能已变化）\n\n移入回收站通常不会立即释放磁盘空间；确认无误后可在系统回收站自行清空。";
                    if (MessageBox.Show(this, warning, "确认移到回收站", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
                    // Revalidate at execution time, after the confirmation dialog.
                    RecycleActions.Recycle(item, active.Root, AppDomain.CurrentDomain.BaseDirectory, Handle);
                    ApplySuccessfulDelete(item);
                }
            }
            catch (Exception ex) { MessageBox.Show(this, "未能完成操作：" + ex.Message + "\n建议重新扫描后核对实际状态。", "移到回收站", MessageBoxButtons.OK, MessageBoxIcon.Information); }
        }
        internal void ApplySuccessfulDelete(SpaceItem item)
        {
            string location = current;
            UsageMutation.Remove(active, item);
            SetDrive(active);
            Navigate(UsageMutation.SurvivingLocation(active, location, item));
            Refresh();
            if (updated != null) updated();
            detail.Text = "已移到回收站，目录大小和方块图已更新。可以继续进入目录、返回上一级或删除其他项目。";
        }
        internal string CurrentLocation { get { return current; } }
        internal void NavigateForTest(string path) { Navigate(path); }
        internal int VisibleItemCount { get { return folders.Items.Count; } }
        static Button Button(string text, Action click) { var b = new Button { Text = text, AutoSize = true, Height = 32 }; b.Click += (s, e) => click(); return b; }
        static string Key(string p) { return p.TrimEnd('\\'); }
        void SetDrive(Result result)
        {
            active = result; children.Clear(); files.Items.Clear();
            foreach (var button in driveButtons) button.BackColor = Key((string)button.Tag) == Key(result.Root) ? Color.LightBlue : SystemColors.Control;
            foreach (var pair in result.DirectoryBytes)
            {
                if (Key(pair.Key).Equals(Key(result.Root), StringComparison.OrdinalIgnoreCase)) continue;
                string parent = Engine.Parent(pair.Key); if (parent == null) continue;
                List<SpaceItem> list; if (!children.TryGetValue(Key(parent), out list)) children[Key(parent)] = list = new List<SpaceItem>();
                list.Add(new SpaceItem { Path = pair.Key, Name = pair.Key.Substring(pair.Key.TrimEnd('\\').LastIndexOf('\\') + 1), Bytes = pair.Value, Directory = true });
            }
            foreach (var file in result.LargestFiles.OrderByDescending(x => x.Delta)) files.Items.Add(new ListViewItem(new[] { file.Path, Engine.Size(file.Delta) }) { Tag = new SpaceItem { Path = file.Path, Name = file.Path, Bytes = file.Delta } });
            Navigate(result.Root);
        }
        void Navigate(string path)
        {
            current = path; selected = null; address.Text = path;
            List<SpaceItem> child; var list = children.TryGetValue(Key(path), out child) ? new List<SpaceItem>(child) : new List<SpaceItem>();
            long direct = 0;
            if (!active.DirectBytes.TryGetValue(path, out direct)) active.DirectBytes.TryGetValue(path.TrimEnd('\\'), out direct);
            if (direct > 0) list.Add(new SpaceItem { Path = path, Name = "本目录直属文件（合计）", Bytes = direct, Group = true });
            list = list.OrderByDescending(x => x.Bytes).ToList(); folders.Items.Clear();
            foreach (var item in list) folders.Items.Add(new ListViewItem(new[] { item.Name, Engine.Size(item.Bytes), item.Directory ? "目录（包含子目录）" : "直属文件汇总" }) { Tag = item });
            map.Items = list; map.Invalidate();
            detail.Text = active.Unavailable ? "此磁盘本次不可用，请重新扫描。" : (active.CountExact ? "当前记录 " + active.Count.ToString("N0") + " 个文件" : "旧版记录未保存目录文件数") + "，合计 " + Engine.Size(active.Total) + "；跳过 " + active.Skipped + " 项。方块表示记录的逻辑大小。\n本程序内删除会即时更新；大文件列表来自上次扫描的候选项。";
        }
        void EnterItem(SpaceItem item) { if (item.Directory && item.Path != null) Navigate(item.Path); else SelectItem(item); }
        void SelectItem(SpaceItem item)
        {
            selected = item; detail.Text = (item.Path ?? item.Name) + " · " + Engine.Size(item.Bytes) + "\n" + Advice(item.Path);
        }
        static string Advice(string path)
        {
            string p = (path ?? "").ToLowerInvariant();
            if (p.Contains(@"\windows\") || p.Contains(@"\program files") || p.EndsWith(@"\windows") || p.EndsWith(@"\pagefile.sys") || p.EndsWith(@"\hiberfil.sys") || p.EndsWith(@"\swapfile.sys")) return "系统或应用文件：优先用 Windows 存储清理或应用卸载功能，勿直接按大小删除。";
            if (p.Contains(@"\appdata") || p.Contains(@"\programdata")) return "应用数据：可能包含聊天记录、配置或数据库，请确认用途后再处理。";
            return "大小并不代表可删除；先确认用途和备份，再在资源管理器中自行处理。";
        }
        void OpenSelected()
        {
            if (selected == null || selected.Path == null) { MessageBox.Show(this, "请先选择一个目录或文件。"); return; }
            try
            {
                // Only Explorer is launched. Never execute the selected file.
                string quoted = "\"" + selected.Path + (selected.Path.EndsWith("\\") ? "\\" : "") + "\"";
                string argument = selected.Directory || selected.Group ? quoted : "/select," + quoted;
                Process.Start(new ProcessStartInfo("explorer.exe", argument) { UseShellExecute = false });
            }
            catch (Exception ex) { MessageBox.Show(this, "无法打开位置，可复制完整路径：" + ex.Message); }
        }
    }
}
