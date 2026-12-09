using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace DiskSpaceMonitor
{
    public static class RecycleActions
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern uint GetFileAttributesW(string name);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern uint GetFinalPathNameByHandleW(Microsoft.Win32.SafeHandles.SafeFileHandle handle, StringBuilder path, uint size, uint flags);
        [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)] static extern void SHCreateItemFromParsingName(string path, IntPtr context, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out IShellItem item);

        public static string Policy(string path, string root, bool group, string home)
        {
            if (group || String.IsNullOrEmpty(path)) return "汇总方块不是单个文件或目录，请选择具体项目。";
            string p = path.Replace('/', '\\').TrimEnd('\\');
            if (p.Length < 3 || p[1] != ':' || p[2] != '\\' || p.Substring(2).Contains(':') || p.Split('\\').Any(x => x == "." || x == "..") || p.IndexOfAny(new[] { '*', '?', '"', '\0' }) >= 0) return "只允许明确的本地绝对路径。";
            if (!Engine.Under(p, root) || p.Equals(root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return "不能删除磁盘根目录或扫描范围之外的路径。";
            if (Engine.Under(p, home) || Engine.Under(home, p)) return "不能删除本程序及其数据所在目录。";
            string lower = p.ToLowerInvariant(); string tail = lower.Substring(3);
            foreach (string name in new[] { "windows", "program files", "program files (x86)", "$recycle.bin", "system volume information", "recovery", "boot" })
                if (tail == name || tail.StartsWith(name + "\\")) return "系统或程序目录受保护，请使用 Windows 清理或应用卸载功能。";
            if (new[] { "pagefile.sys", "hiberfil.sys", "swapfile.sys", "bootmgr" }.Contains(tail)) return "系统关键文件不能在此删除。";
            if (tail == "users" || tail == "programdata" || (tail.StartsWith("users\\") && tail.Split('\\').Length == 2) || lower.EndsWith("\\appdata")) return "不允许删除整个用户目录、AppData 或 ProgramData。";
            return null;
        }
        public static string Validate(SpaceItem item, string root, string home)
        {
            string why = Policy(item.Path, root, item.Group, home); if (why != null) throw new InvalidOperationException(why);
            string p = item.Path.TrimEnd('\\');
            for (string ancestor = p; ancestor != null; ancestor = Engine.Parent(ancestor))
            {
                uint attributes = GetFileAttributesW(NativeFiles.Extended(ancestor));
                if (attributes == UInt32.MaxValue) throw new IOException("路径不存在或无法读取，请重新扫描：" + ancestor);
                if ((attributes & 0x400) != 0) throw new IOException("路径包含联接、符号链接或云占位项，请在资源管理器中确认处理。");
                if (ancestor == p && (((attributes & 0x10) != 0) != item.Directory)) throw new IOException("项目类型自扫描后已改变，请重新扫描。");
            }
            using (var handle = NativeFiles.CreateFileW(NativeFiles.Extended(p), 0, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero))
            {
                if (handle.IsInvalid) throw new IOException("无法验证实际路径。");
                var buffer = new StringBuilder(32768);
                uint length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
                if (length == 0 || length >= buffer.Capacity) throw new IOException("无法解析实际路径。");
                string final = buffer.ToString(); if (final.StartsWith(@"\\?\")) final = final.Substring(4);
                why = Policy(final, root, false, home); if (why != null) throw new InvalidOperationException(why);
                return final;
            }
        }
        public static void Recycle(SpaceItem item, string root, string home, IntPtr owner)
        {
            string path = Validate(item, root, home);
            IFileOperation op = null; IShellItem shellItem = null;
            try
            {
                op = (IFileOperation)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("3ad05575-8857-4850-9277-11b85bdb8e09")));
                // Recycle only, stop on failure, no automatic elevation and no silent permanent fallback.
                op.SetOperationFlags(0x00080000 | 0x00100000 | 0x0400 | 0x20000000 | 0x2000 | 0x0010 | 0x0004);
                op.SetOwnerWindow(owner);
                Guid iid = typeof(IShellItem).GUID;
                SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out shellItem);
                var sink = new RecycleSink(); op.DeleteItem(shellItem, sink); op.PerformOperations();
                bool aborted; op.GetAnyOperationsAborted(out aborted);
                if (aborted || !sink.Completed || sink.Error < 0) throw new IOException("操作已取消或无法放入回收站；请重新扫描核对，程序不会改用永久删除。");
            }
            finally { if (shellItem != null) Marshal.ReleaseComObject(shellItem); if (op != null) Marshal.ReleaseComObject(op); }
        }
    }
    [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IShellItem
    {
        void BindToHandler(IntPtr context, ref Guid handler, ref Guid iid, out IntPtr result);
        void GetParent(out IShellItem parent);
        void GetDisplayName(uint kind, out IntPtr name);
        void GetAttributes(uint mask, out uint attributes);
        void Compare(IShellItem other, uint hint, out int order);
    }
    [ComImport, Guid("947aab5f-0a5c-4c13-b4d6-4bf7836fc9f8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IFileOperation
    {
        void Advise(IRecycleSink sink, out uint cookie); void Unadvise(uint cookie);
        void SetOperationFlags(uint flags); void SetProgressMessage([MarshalAs(UnmanagedType.LPWStr)] string text); void SetProgressDialog(IntPtr dialog); void SetProperties(IntPtr properties); void SetOwnerWindow(IntPtr owner);
        void ApplyPropertiesToItem(IShellItem item); void ApplyPropertiesToItems(IntPtr items);
        void RenameItem(IShellItem item, [MarshalAs(UnmanagedType.LPWStr)] string name, IRecycleSink sink); void RenameItems(IntPtr items, [MarshalAs(UnmanagedType.LPWStr)] string name);
        void MoveItem(IShellItem item, IShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string name, IRecycleSink sink); void MoveItems(IntPtr items, IShellItem folder);
        void CopyItem(IShellItem item, IShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string name, IRecycleSink sink); void CopyItems(IntPtr items, IShellItem folder);
        void DeleteItem(IShellItem item, IRecycleSink sink); void DeleteItems(IntPtr items);
        void NewItem(IShellItem folder, uint attributes, [MarshalAs(UnmanagedType.LPWStr)] string name, [MarshalAs(UnmanagedType.LPWStr)] string template, IRecycleSink sink);
        void PerformOperations(); void GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool aborted);
    }
    [ComVisible(true), Guid("04b0f1a7-9490-44bc-96e1-4296a31252e2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IRecycleSink
    {
        [PreserveSig] int StartOperations(); [PreserveSig] int FinishOperations(int result);
        [PreserveSig] int PreRenameItem(uint flags, IShellItem item, [MarshalAs(UnmanagedType.LPWStr)] string name);
        [PreserveSig] int PostRenameItem(uint flags, IShellItem item, [MarshalAs(UnmanagedType.LPWStr)] string name, int result, IShellItem created);
        [PreserveSig] int PreMoveItem(uint flags, IShellItem item, IShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string name);
        [PreserveSig] int PostMoveItem(uint flags, IShellItem item, IShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string name, int result, IShellItem created);
        [PreserveSig] int PreCopyItem(uint flags, IShellItem item, IShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string name);
        [PreserveSig] int PostCopyItem(uint flags, IShellItem item, IShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string name, int result, IShellItem created);
        [PreserveSig] int PreDeleteItem(uint flags, IShellItem item);
        [PreserveSig] int PostDeleteItem(uint flags, IShellItem item, int result, IShellItem created);
        [PreserveSig] int PreNewItem(uint flags, IShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string name);
        [PreserveSig] int PostNewItem(uint flags, IShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string name, [MarshalAs(UnmanagedType.LPWStr)] string template, uint attributes, int result, IShellItem created);
        [PreserveSig] int UpdateProgress(uint total, uint done); [PreserveSig] int ResetTimer(); [PreserveSig] int PauseTimer(); [PreserveSig] int ResumeTimer();
    }
    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    public sealed class RecycleSink : IRecycleSink
    {
        public bool Completed; public int Error;
        public int StartOperations() { return 0; } public int FinishOperations(int result) { if (result < 0) Error = result; return 0; }
        public int PreDeleteItem(uint flags, IShellItem item) { return (flags & 0x80) != 0 ? 0 : unchecked((int)0x80004004); }
        public int PostDeleteItem(uint flags, IShellItem item, int result, IShellItem created) { Completed = result >= 0; Error = result; return 0; }
        public int PreRenameItem(uint f, IShellItem i, string n) { return 0; } public int PostRenameItem(uint f, IShellItem i, string n, int r, IShellItem c) { return 0; }
        public int PreMoveItem(uint f, IShellItem i, IShellItem d, string n) { return 0; } public int PostMoveItem(uint f, IShellItem i, IShellItem d, string n, int r, IShellItem c) { return 0; }
        public int PreCopyItem(uint f, IShellItem i, IShellItem d, string n) { return 0; } public int PostCopyItem(uint f, IShellItem i, IShellItem d, string n, int r, IShellItem c) { return 0; }
        public int PreNewItem(uint f, IShellItem d, string n) { return 0; } public int PostNewItem(uint f, IShellItem d, string n, string t, uint a, int r, IShellItem c) { return 0; }
        public int UpdateProgress(uint t, uint d) { return 0; } public int ResetTimer() { return 0; } public int PauseTimer() { return 0; } public int ResumeTimer() { return 0; }
    }
}
