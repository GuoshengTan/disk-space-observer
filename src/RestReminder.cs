using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Text;
using System.Windows.Forms;
using Microsoft.Win32;

namespace DiskSpaceMonitor
{
    public sealed class RestOptions
    {
        public bool Enabled;
        public int Minutes = 30, Seconds = 20, Opacity = 85;
        public void Validate()
        {
            if (Minutes < 1 || Minutes > 240 || Seconds < 5 || Seconds > 600 || Opacity < 10 || Opacity > 100) throw new ArgumentException("提醒间隔应为 1–240 分钟，持续 5–600 秒，不透明度 10–100%。");
        }
        public static RestOptions Load(string path)
        {
            var o = new RestOptions();
            if (!File.Exists(path)) return o;
            foreach (string line in File.ReadAllLines(path))
            {
                string[] p = line.Split('='); if (p.Length != 2) continue; int n;
                if (p[0] == "Enabled") o.Enabled = p[1] == "1";
                if (!Int32.TryParse(p[1], out n)) continue;
                if (p[0] == "Minutes" && n >= 1 && n <= 240) o.Minutes = n;
                if (p[0] == "Seconds" && n >= 5 && n <= 600) o.Seconds = n;
                if (p[0] == "Opacity" && n >= 10 && n <= 100) o.Opacity = n;
            }
            return o;
        }
        public void Save(string path)
        {
            Validate(); string temp = path + ".tmp";
            File.WriteAllLines(temp, new[] { "Enabled=" + (Enabled ? "1" : "0"), "Minutes=" + Minutes, "Seconds=" + Seconds, "Opacity=" + Opacity }, Encoding.UTF8);
            if (File.Exists(path)) File.Replace(temp, path, null); else File.Move(temp, path);
        }
    }
    // Time is injected so scheduling can be tested without waiting or changing the system clock.
    public sealed class RestSchedule
    {
        public bool Enabled, Resting;
        public double NextAt, EndAt;
        public int IntervalSeconds = 1800, DurationSeconds = 20;
        public void Configure(RestOptions options, double now)
        {
            options.Validate(); Enabled = options.Enabled; IntervalSeconds = options.Minutes * 60; DurationSeconds = options.Seconds; Reset(now);
        }
        public void Reset(double now) { Resting = false; NextAt = now + IntervalSeconds; }
        public void Begin(double now, int seconds) { Resting = true; EndAt = now + seconds; }
        public string Caption(double now)
        {
            if (!Resting && !Enabled) return "提醒未启用 · 设置";
            int remaining = (int)Math.Ceiling(Math.Max(0, (Resting ? EndAt : NextAt) - now));
            return (Resting ? "休息中 " : "距休息 ") + (remaining / 60).ToString("D2") + ":" + (remaining % 60).ToString("D2");
        }
        public int Tick(double now)
        {
            if (Resting && now >= EndAt) { Reset(now); return -1; }
            if (!Resting && Enabled && now >= NextAt) { Begin(now, DurationSeconds); return 1; }
            return 0;
        }
    }
    public sealed class GreenOverlay : Form
    {
        readonly Label countdown;
        readonly Action dismiss;
        public GreenOverlay(Rectangle bounds, int opacity, Action onDismiss, bool previewWindow = false)
        {
            dismiss = onDismiss; Text = "休息一下 · Esc 立即关闭";
            FormBorderStyle = previewWindow ? FormBorderStyle.FixedSingle : FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual; Bounds = bounds; ShowInTaskbar = previewWindow; TopMost = !previewWindow;
            BackColor = Color.FromArgb(37, 119, 69); Opacity = previewWindow ? 1 : opacity / 100.0;
            KeyPreview = true; AutoScaleMode = AutoScaleMode.Dpi; Font = new Font("Microsoft YaHei UI", 13);
            var content = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 6, BackColor = Color.Transparent };
            content.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
            content.RowStyles.Add(new RowStyle(SizeType.Absolute, 90)); content.RowStyles.Add(new RowStyle(SizeType.Absolute, 80));
            content.RowStyles.Add(new RowStyle(SizeType.Absolute, 55)); content.RowStyles.Add(new RowStyle(SizeType.Absolute, 55)); content.RowStyles.Add(new RowStyle(SizeType.Percent, 50)); Controls.Add(content);
            content.Controls.Add(new Label { Text = "休息一下", Font = new Font(Font.FontFamily, 32, FontStyle.Bold), ForeColor = Color.White, TextAlign = ContentAlignment.MiddleCenter, Dock = DockStyle.Fill }, 0, 1);
            content.Controls.Add(new Label { Text = "把视线从屏幕移开，看看远处。\n也可以起身活动一下。", ForeColor = Color.White, TextAlign = ContentAlignment.MiddleCenter, Dock = DockStyle.Fill }, 0, 2);
            countdown = new Label { ForeColor = Color.White, TextAlign = ContentAlignment.MiddleCenter, Dock = DockStyle.Fill }; content.Controls.Add(countdown, 0, 3);
            var row = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.LeftToRight, WrapContents = false };
            var close = new Button { Text = "结束本次提醒（Esc）", AutoSize = true, Height = 42, BackColor = Color.White, ForeColor = Color.FromArgb(25, 80, 45) };
            close.Click += (s, e) => dismiss(); row.Controls.Add(close); row.Resize += (s, e) => row.Padding = new Padding(Math.Max(0, (row.Width - close.Width) / 2), 0, 0, 0); content.Controls.Add(row, 0, 4);
            FormClosed += (s, e) => dismiss();
        }
        public void SetRemaining(int seconds) { countdown.Text = "还有 " + Math.Max(0, seconds) + " 秒 · 到时自动恢复"; }
        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == Keys.Escape) { dismiss(); return true; }
            return base.ProcessCmdKey(ref msg, keyData);
        }
    }
    public sealed class RestController : IDisposable
    {
        readonly Form owner;
        readonly string path;
        readonly Stopwatch watch = Stopwatch.StartNew();
        readonly Timer timer = new Timer { Interval = 250 };
        readonly RestSchedule schedule = new RestSchedule();
        readonly List<GreenOverlay> overlays = new List<GreenOverlay>();
        bool closing, disposed, locked;
        string lastCaption;
        public event Action DisplayChanged;
        public string ButtonText { get { return locked ? "锁屏暂停 · 设置" : schedule.Caption(Now); } }
        void Publish()
        {
            if (disposed) return;
            string caption = ButtonText; if (caption == lastCaption) return; lastCaption = caption;
            if (DisplayChanged != null) DisplayChanged();
        }
        internal void PreviewCountdownForTest() { schedule.Configure(new RestOptions { Enabled = true }, Now - 1); Publish(); }
        public RestOptions Options { get; private set; }
        double Now { get { return watch.Elapsed.TotalSeconds; } }
        public RestController(Form form, string settings, bool start)
        {
            owner = form; path = settings;
            try { Options = RestOptions.Load(path); } catch (IOException) { Options = new RestOptions(); }
            schedule.Configure(Options, Now);
            timer.Tick += (s, e) => Tick();
            if (start) { timer.Start(); SystemEvents.PowerModeChanged += PowerChanged; SystemEvents.SessionSwitch += SessionChanged; }
        }
        public void Apply(RestOptions options) { options.Save(path); Dismiss(); Options = options; schedule.Configure(options, Now); Publish(); }
        public void Preview(RestOptions options) { options.Validate(); Dismiss(); schedule.Begin(Now, options.Seconds); Publish(); ShowGreen(options); }
        public string Status()
        {
            if (schedule.Resting) return "正在显示绿色提醒，按 Esc 可立即结束。";
            if (!Options.Enabled) return "提醒未启用；保存启用后开始计时。";
            var remaining = TimeSpan.FromSeconds(Math.Max(0, schedule.NextAt - Now));
            return "距离下次提醒约 " + (int)remaining.TotalMinutes + " 分 " + remaining.Seconds + " 秒。";
        }
        void Tick()
        {
            if (disposed || locked) return;
            int action = schedule.Tick(Now);
            if (action == 1) ShowGreen(Options);
            else if (action == -1) Dismiss();
            foreach (var form in overlays) form.SetRemaining((int)Math.Ceiling(schedule.EndAt - Now));
            Publish();
        }
        void ShowGreen(RestOptions options)
        {
            try
            {
                foreach (Screen screen in Screen.AllScreens)
                {
                    var overlay = new GreenOverlay(screen.Bounds, options.Opacity, Dismiss); overlays.Add(overlay);
                    overlay.SetRemaining(options.Seconds); overlay.Show();
                }
                if (overlays.Count > 0) overlays[0].Activate();
            }
            catch (Exception ex) { Dismiss(); MessageBox.Show(owner, "无法显示休息提醒：" + ex.Message); }
        }
        public void Dismiss()
        {
            if (closing) return; closing = true;
            try { var forms = overlays.ToArray(); overlays.Clear(); foreach (var form in forms) { form.Close(); form.Dispose(); } schedule.Reset(Now); }
            finally { closing = false; Publish(); }
        }
        void Dispatch(Action action)
        {
            if (disposed || owner.IsDisposed || !owner.IsHandleCreated) return;
            try { owner.BeginInvoke(action); } catch (InvalidOperationException) { }
        }
        void PowerChanged(object s, PowerModeChangedEventArgs e) { if (e.Mode == PowerModes.Resume || e.Mode == PowerModes.Suspend) Dispatch(Dismiss); }
        void SessionChanged(object s, SessionSwitchEventArgs e)
        {
            if (e.Reason == SessionSwitchReason.SessionLock) Dispatch(() => { locked = true; Dismiss(); });
            if (e.Reason == SessionSwitchReason.SessionUnlock) Dispatch(() => { locked = false; Dismiss(); });
        }
        public void Dispose() { if (disposed) return; disposed = true; timer.Stop(); timer.Dispose(); SystemEvents.PowerModeChanged -= PowerChanged; SystemEvents.SessionSwitch -= SessionChanged; Dismiss(); }
    }
    public sealed class RestSettingsForm : Form
    {
        readonly Timer refresh = new Timer { Interval = 1000 };
        public RestSettingsForm(RestController controller)
        {
            Text = "绿色休息提醒 · 时间设置"; ClientSize = new Size(560, 380); FormBorderStyle = FormBorderStyle.FixedDialog; MaximizeBox = false; MinimizeBox = false; StartPosition = FormStartPosition.CenterParent;
            Font = new Font("Microsoft YaHei UI", 10); AutoScaleMode = AutoScaleMode.Dpi; BackColor = Color.FromArgb(244, 247, 252);
            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 7, Padding = new Padding(20) };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 53)); layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 47));
            for (int i = 0; i < 6; i++) layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 43)); layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100)); Controls.Add(layout);
            var enabled = new CheckBox { Text = "启用定时绿色休息提醒", Checked = controller.Options.Enabled, Dock = DockStyle.Fill }; layout.Controls.Add(enabled, 0, 0); layout.SetColumnSpan(enabled, 2);
            var minutes = Number(1, 240, controller.Options.Minutes); var seconds = Number(5, 600, controller.Options.Seconds); var opacity = Number(10, 100, controller.Options.Opacity);
            layout.Controls.Add(Label("每隔多少分钟提醒"), 0, 1); layout.Controls.Add(minutes, 1, 1);
            layout.Controls.Add(Label("绿色提醒持续几秒"), 0, 2); layout.Controls.Add(seconds, 1, 2);
            layout.Controls.Add(Label("绿色不透明度（%）"), 0, 3); layout.Controls.Add(opacity, 1, 3);
            var status = Label(controller.Status()); layout.Controls.Add(status, 0, 4); layout.SetColumnSpan(status, 2);
            Func<RestOptions> read = () => new RestOptions { Enabled = enabled.Checked, Minutes = (int)minutes.Value, Seconds = (int)seconds.Value, Opacity = (int)opacity.Value };
            var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill }; var preview = new Button { Text = "立即预览", AutoSize = true }; var save = new Button { Text = "保存并开始计时", AutoSize = true }; var cancel = new Button { Text = "取消", AutoSize = true, DialogResult = DialogResult.Cancel };
            preview.Click += (s, e) => controller.Preview(read());
            save.Click += (s, e) => { try { controller.Apply(read()); DialogResult = DialogResult.OK; Close(); } catch (Exception ex) { MessageBox.Show(this, "保存失败：" + ex.Message); } };
            buttons.Controls.AddRange(new Control[] { preview, save, cancel }); layout.Controls.Add(buttons, 0, 5); layout.SetColumnSpan(buttons, 2);
            var note = Label("Esc 或按钮可随时结束；关闭主窗口后托盘中继续计时。\n休息结束、解锁或唤醒后重新计时。退出程序后停止提醒。"); layout.Controls.Add(note, 0, 6); layout.SetColumnSpan(note, 2);
            CancelButton = cancel; refresh.Tick += (s, e) => status.Text = controller.Status(); refresh.Start(); FormClosed += (s, e) => { refresh.Stop(); refresh.Dispose(); };
        }
        static Label Label(string text) { return new Label { Text = text, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft }; }
        static NumericUpDown Number(int min, int max, int value) { return new NumericUpDown { Minimum = min, Maximum = max, Value = value, Width = 130 }; }
    }
    public static class RestTests
    {
        static void Check(bool value, string message) { if (!value) throw new Exception(message); }
        public static int Run(string log)
        {
            string folder = Path.Combine(Path.GetTempPath(), "DiskRestTest_" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(folder);
            try
            {
                var o = new RestOptions { Enabled = true, Minutes = 1, Seconds = 5, Opacity = 70 }; var clock = new RestSchedule(); clock.Configure(o, 100);
                Check(clock.Caption(100) == "距休息 01:00" && clock.Caption(101) == "距休息 00:59" && clock.Caption(159.9) == "距休息 00:01", "button countdown boundary");
                Check(clock.Tick(159) == 0 && clock.Tick(160) == 1, "interval boundary"); Check(clock.Tick(164) == 0 && clock.Tick(165) == -1, "automatic end");
                Check(clock.Caption(165) == "距休息 01:00", "button resets after break");
                Check(clock.NextAt == 225 && clock.Tick(225) == 1, "repeat after completion"); clock.Reset(226); Check(!clock.Resting && clock.NextAt == 286, "dismiss and resume reset");
                o.Enabled = false; clock.Configure(o, 300); Check(clock.Tick(900) == 0, "disabled"); clock.Begin(900, 5); Check(clock.Tick(905) == -1 && clock.Tick(1000) == 0, "preview while disabled");
                Check(clock.Caption(1000) == "提醒未启用 · 设置", "disabled caption"); clock.Begin(1000, 20); Check(clock.Caption(1001) == "休息中 00:19", "rest caption");
                var longClock = new RestSchedule(); longClock.Configure(new RestOptions { Enabled = true, Minutes = 240 }, 0); Check(longClock.Caption(0) == "距休息 240:00", "long interval caption");
                string file = Path.Combine(folder, "rest.ini"); o.Save(file); var read = RestOptions.Load(file); Check(read.Minutes == 1 && read.Seconds == 5 && read.Opacity == 70 && !read.Enabled, "save and reload");
                File.WriteAllText(file, "Minutes=0\nSeconds=99999\nOpacity=invalid"); read = RestOptions.Load(file); Check(read.Minutes == 30 && read.Seconds == 20 && read.Opacity == 85, "invalid settings fallback");
                bool dismissed = false; using (var overlay = new GreenOverlay(new Rectangle(0, 0, 800, 600), 70, () => dismissed = true, true)) { overlay.SetRemaining(5); overlay.Show(); overlay.Close(); } Check(dismissed, "overlay close callback");
                bool escaped = false; using (var overlay = new GreenOverlay(new Rectangle(0, 0, 800, 600), 70, () => escaped = true, true))
                {
                    var method = typeof(GreenOverlay).GetMethod("ProcessCmdKey", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                    object handled = method.Invoke(overlay, new object[] { new Message(), Keys.Escape }); Check((bool)handled && escaped, "Escape dismissal");
                }
                File.WriteAllText(log, "PASS: interval boundary, automatic end, repeat scheduling, dismiss/resume reset, disabled state, preview timeout, settings persistence, invalid settings fallback, overlay close callback, Escape dismissal, button countdown boundaries, reset caption, disabled caption, rest caption, long interval caption.\r\n", Encoding.UTF8); return 0;
            }
            catch (Exception ex) { File.WriteAllText(log, ex.ToString(), Encoding.UTF8); return 1; }
            finally { File.Delete(Path.Combine(folder, "rest.ini")); Directory.Delete(folder); }
        }
    }
}
