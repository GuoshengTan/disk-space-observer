using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Text;
using System.Threading;

namespace DiskSpaceMonitor
{
    public static class UsageMutation
    {
        static string Key(string path) { string p = path.TrimEnd('\\'); return p.Length == 2 && p[1] == ':' ? p + "\\" : p; }
        static bool Equal(string a, string b) { return String.Equals(Key(a), Key(b), StringComparison.OrdinalIgnoreCase); }
        public static bool Remove(Result result, SpaceItem item)
        {
            if (item.Group || item.Path == null || !Engine.Under(item.Path, result.Root) || Equal(item.Path, result.Root)) return false;
            string path = Key(item.Path); long removed, count = 1;
            if (item.Directory)
            {
                if (!result.DirectoryBytes.TryGetValue(path, out removed)) return false;
                if (!result.DirectoryCounts.TryGetValue(path, out count)) { result.CountExact = false; count = 0; }
                foreach (var map in new[] { result.DirectoryBytes, result.DirectBytes, result.DirectoryCounts })
                    foreach (string key in map.Keys.Where(k => Engine.Under(k, path)).ToArray()) map.Remove(key);
            }
            else
            {
                var file = result.LargestFiles.FirstOrDefault(x => Equal(x.Path, path));
                if (file == null) return false;
                removed = file.Delta;
                string parent = Key(Engine.Parent(path)); long n;
                if (result.DirectBytes.TryGetValue(parent, out n)) result.DirectBytes[parent] = Math.Max(0, n - removed);
            }
            for (string parent = Engine.Parent(path); parent != null && Engine.Under(parent, result.Root); parent = Engine.Parent(parent))
            {
                long n; string key = Key(parent);
                if (result.DirectoryBytes.TryGetValue(key, out n)) result.DirectoryBytes[key] = Math.Max(0, n - removed);
                if (result.DirectoryCounts.TryGetValue(key, out n)) result.DirectoryCounts[key] = Math.Max(0, n - count);
            }
            result.LargestFiles.RemoveAll(x => item.Directory ? Engine.Under(x.Path, path) : Equal(x.Path, path));
            result.Total = Math.Max(0, result.Total - removed); result.Count = Math.Max(0, result.Count - count);
            return true;
        }
        public static string SurvivingLocation(Result result, string location, SpaceItem deleted)
        {
            if (deleted.Directory && Engine.Under(location, deleted.Path)) location = Engine.Parent(deleted.Path);
            return location != null && Engine.Under(location, result.Root) ? location : result.Root;
        }
    }
    public static class IncrementalTests
    {
        static void Check(bool condition, string name) { if (!condition) throw new Exception("FAILED: " + name); }
        public static int Run(string log)
        {
            string temp = Path.Combine(Path.GetTempPath(), "DiskIncrementalTest_" + Guid.NewGuid().ToString("N"));
            try
            {
                string root = Path.Combine(temp, "input"), output = Path.Combine(temp, "output"), folder = Path.Combine(root, "nested"), child = Path.Combine(folder, "deep"), sibling = Path.Combine(root, "nested-other");
                Directory.CreateDirectory(child); Directory.CreateDirectory(sibling);
                string a = Path.Combine(folder, "a"), b = Path.Combine(child, "b");
                File.WriteAllBytes(a, new byte[100]); File.WriteAllBytes(b, new byte[200]); File.WriteAllBytes(Path.Combine(sibling, "c"), new byte[50]);
                var results = Engine.Scan(new[] { root }, output, p => { }, CancellationToken.None); var r = results[0];
                byte[] baseline = File.ReadAllBytes(r.State);
                int notified = 0;
                // Exercise the exact post-success UI path without recycling user files.
                using (var form = new SpaceForm(results, DateTime.Now, null, () => notified++))
                {
                    form.NavigateForTest(folder);
                    form.ApplySuccessfulDelete(new SpaceItem { Path = a });
                    Check(r.Total == 250 && r.Count == 2 && r.DirectBytes[folder] == 0 && r.DirectoryBytes[folder] == 200, "file subtraction");
                    Check(form.CurrentLocation == folder && form.VisibleItemCount == 1, "stay in current directory");
                    Check(!UsageMutation.Remove(r, new SpaceItem { Path = a }) && r.Total == 250, "duplicate event no-op");
                    form.NavigateForTest(child);
                    form.ApplySuccessfulDelete(new SpaceItem { Path = folder, Directory = true });
                    Check(r.Total == 50 && r.Count == 1 && r.DirectoryBytes[root] == 50, "ancestor totals and file count");
                    Check(!r.DirectoryBytes.ContainsKey(child) && r.DirectoryBytes[sibling] == 50 && r.LargestFiles.Count == 1, "subtree removed and sibling retained");
                    Check(form.CurrentLocation.TrimEnd('\\') == root && form.VisibleItemCount == 1, "deleted ancestor fallback");
                    form.NavigateForTest(sibling); form.NavigateForTest(root); Check(form.VisibleItemCount == 1 && notified == 2, "navigation and consecutive updates");
                }
                Check(File.ReadAllBytes(r.State).SequenceEqual(baseline), "daily comparison baseline unchanged");
                string cache = Path.Combine(output, "occupancy.bin"); UsageStore.Save(results, cache); DateTime time; var loaded = UsageStore.Load(cache, out time);
                using (var reopened = new SpaceForm(loaded, time)) Check(reopened.VisibleItemCount == 1 && loaded[0].Total == 50 && loaded[0].Count == 1, "save reload reopen");
                // Legacy USAGE1 has no per-directory counts; keep bytes accurate and mark counts unknown.
                string legacy = Path.Combine(output, "legacy.bin");
                using (var w = new BinaryWriter(File.Create(legacy), Encoding.UTF8))
                {
                    w.Write("USAGE1"); w.Write(DateTime.Now.Ticks); w.Write(1); w.Write(r.Root); w.Write(false); w.Write(r.Count); w.Write(r.Total); w.Write(0); w.Write(0);
                    foreach (var map in new[] { r.DirectoryBytes, r.DirectBytes }) { w.Write(map.Count); foreach (var pair in map) { w.Write(pair.Key); w.Write(pair.Value); } }
                    w.Write(r.LargestFiles.Count); foreach (var file in r.LargestFiles) { w.Write(file.Path); w.Write(file.Delta); }
                }
                var old = UsageStore.Load(legacy, out time)[0]; UsageMutation.Remove(old, new SpaceItem { Path = sibling, Directory = true });
                Check(old.Total == 0 && !old.CountExact, "legacy compatibility");
                Check(!UsageMutation.Remove(r, new SpaceItem { Path = root, Directory = true }), "root rejected");
                File.WriteAllText(log, "PASS: file subtraction, current location preserved, duplicate event no-op, ancestor totals/counts, subtree removal, sibling retention, deleted ancestor fallback, continuous navigation, consecutive changes, unchanged daily baseline, saved/reloaded UI, legacy USAGE1 compatibility, root rejection.\r\nNo existing user files were deleted; post-success events were simulated against new test fixtures.\r\n", Encoding.UTF8); return 0;
            }
            catch (Exception ex) { File.WriteAllText(log, ex.ToString(), Encoding.UTF8); return 1; }
            finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
        }
    }
}
