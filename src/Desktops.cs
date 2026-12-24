// Virtual desktop control for Windows 11 24H2 / 25H2.
// Windows has no public API for moving other apps' windows between desktops, so this
// talks to the shell's internal COM interfaces. Interface layouts are taken from
// MScholtes/VirtualDesktop (MIT). A future Windows update may change these IDs.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace DeskSplit
{
    #region COM interfaces (method order matters)

    [ComImport, Guid("6D5140C1-7436-11CE-8034-00AA006009FA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IServiceProvider10
    {
        [return: MarshalAs(UnmanagedType.IUnknown)]
        object QueryService(ref Guid service, ref Guid riid);
    }

    [ComImport, Guid("92CA9DCD-5622-4BBA-A805-5E9F541BD8C9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IObjectArray
    {
        void GetCount(out int count);
        void GetAt(int index, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out object obj);
    }

    // Only the leading part of the interface is declared; nothing after it is called.
    [ComImport, Guid("372E1D3B-38D3-42E4-A15B-8AB2B178F513"), InterfaceType(ComInterfaceType.InterfaceIsIInspectable)]
    interface IApplicationView
    {
        [PreserveSig] int SetFocus();
        [PreserveSig] int SwitchTo();
        [PreserveSig] int TryInvokeBack(IntPtr callback);
        [PreserveSig] int GetThumbnailWindow(out IntPtr hwnd);
        [PreserveSig] int GetMonitor(out IntPtr monitor);
        [PreserveSig] int GetVisibility(out int visibility);
        [PreserveSig] int SetCloak(int cloakType, int unknown);
        [PreserveSig] int GetPosition(ref Guid guid, out IntPtr position);
        [PreserveSig] int SetPosition(ref IntPtr position);
        [PreserveSig] int InsertAfterWindow(IntPtr hwnd);
        [PreserveSig] int GetExtendedFramePosition(IntPtr rect);
        [PreserveSig] int GetAppUserModelId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int SetAppUserModelId([MarshalAs(UnmanagedType.LPWStr)] string id);
        [PreserveSig] int IsEqualByAppUserModelId([MarshalAs(UnmanagedType.LPWStr)] string id, out int result);
        [PreserveSig] int GetViewState(out uint state);
        [PreserveSig] int SetViewState(uint state);
        [PreserveSig] int GetNeediness(out int neediness);
        [PreserveSig] int GetLastActivationTimestamp(out ulong timestamp);
        [PreserveSig] int SetLastActivationTimestamp(ulong timestamp);
        [PreserveSig] int GetVirtualDesktopId(out Guid guid);
        [PreserveSig] int SetVirtualDesktopId(ref Guid guid);
        [PreserveSig] int GetShowInSwitchers(out int flag);
    }

    [ComImport, Guid("1841C6D7-4F9D-42C0-AF41-8747538F10E5"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IApplicationViewCollection
    {
        [PreserveSig] int GetViews(out IObjectArray array);
        [PreserveSig] int GetViewsByZOrder(out IObjectArray array);
        [PreserveSig] int GetViewsByAppUserModelId([MarshalAs(UnmanagedType.LPWStr)] string id, out IObjectArray array);
        [PreserveSig] int GetViewForHwnd(IntPtr hwnd, out IApplicationView view);
    }

    [ComImport, Guid("3F07F4BE-B107-441A-AF0F-39D82529072C"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IVirtualDesktop
    {
        bool IsViewVisible(IApplicationView view);
        Guid GetId();
        [return: MarshalAs(UnmanagedType.HString)] string GetName();
    }

    [ComImport, Guid("53F5CA0B-158F-4124-900C-057158060B27"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IVirtualDesktopManagerInternal
    {
        int GetCount();
        void MoveViewToDesktop(IApplicationView view, IVirtualDesktop desktop);
        bool CanViewMoveDesktops(IApplicationView view);
        IVirtualDesktop GetCurrentDesktop();
        void GetDesktops(out IObjectArray desktops);
        [PreserveSig] int GetAdjacentDesktop(IVirtualDesktop from, int direction, out IVirtualDesktop desktop);
        void SwitchDesktop(IVirtualDesktop desktop);
        void SwitchDesktopAndMoveForegroundView(IVirtualDesktop desktop);
        IVirtualDesktop CreateDesktop();
        void MoveDesktop(IVirtualDesktop desktop, int index);
        void RemoveDesktop(IVirtualDesktop desktop, IVirtualDesktop fallback);
        IVirtualDesktop FindDesktop(ref Guid id);
        void GetDesktopSwitchIncludeExcludeViews(IVirtualDesktop desktop, out IObjectArray a, out IObjectArray b);
        void SetDesktopName(IVirtualDesktop desktop, [MarshalAs(UnmanagedType.HString)] string name);
    }

    [ComImport, Guid("4CE81583-1E4C-4632-A621-07A53543148F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IVirtualDesktopPinnedApps
    {
        bool IsAppIdPinned([MarshalAs(UnmanagedType.LPWStr)] string appId);
        void PinAppID([MarshalAs(UnmanagedType.LPWStr)] string appId);
        void UnpinAppID([MarshalAs(UnmanagedType.LPWStr)] string appId);
        bool IsViewPinned(IApplicationView view);
        void PinView(IApplicationView view);
        void UnpinView(IApplicationView view);
    }

    #endregion

    class Desk
    {
        public Guid Id;
        public int Index;
        public string Name;      // "" when the user never named it
        public bool Current;
        public IVirtualDesktop Com;
        public string Label { get { return Name.Length > 0 ? Name : "Desktop " + (Index + 1); } }
    }

    class Win
    {
        public IntPtr Hwnd;
        public string Title;
        public string AppId;     // windows with the same AppId belong to the same app
        public string AppName;
        public string ExePath;
        public int Desk;         // index of the desktop it is on
    }

    // Where every window was, so Split and Merge can be undone.
    class Layout
    {
        public List<string> DeskNames = new List<string>();
        public Dictionary<IntPtr, int> Windows = new Dictionary<IntPtr, int>();
    }

    static class Desktops
    {
        static IVirtualDesktopManagerInternal manager;
        static IApplicationViewCollection views;
        static IVirtualDesktopPinnedApps pinned;

        // Restricts which windows are listed (used by the tests).
        public static Func<Win, bool> Filter = null;

        // DeskSplit's own window, never listed or moved.
        public static IntPtr Self;

        public static void Connect()
        {
            var shell = (IServiceProvider10)Activator.CreateInstance(
                Type.GetTypeFromCLSID(new Guid("C2F03A33-21F5-47FA-B4BB-156362A2F239")));
            manager = (IVirtualDesktopManagerInternal)Query(shell, new Guid("C5E0CDCA-7B6E-41B2-9FC4-D93975CC467B"), typeof(IVirtualDesktopManagerInternal).GUID);
            views = (IApplicationViewCollection)Query(shell, typeof(IApplicationViewCollection).GUID, typeof(IApplicationViewCollection).GUID);
            pinned = (IVirtualDesktopPinnedApps)Query(shell, new Guid("B5A399E7-1C87-46B8-88E9-FC5747B171BD"), typeof(IVirtualDesktopPinnedApps).GUID);
        }

        static object Query(IServiceProvider10 shell, Guid service, Guid iid)
        {
            return shell.QueryService(ref service, ref iid);
        }

        static IEnumerable<T> Items<T>(IObjectArray array)
        {
            int count;
            array.GetCount(out count);
            Guid iid = typeof(T).GUID;
            for (int i = 0; i < count; i++)
            {
                object o;
                array.GetAt(i, ref iid, out o);
                yield return (T)o;
            }
        }

        public static List<Desk> List()
        {
            IObjectArray array;
            manager.GetDesktops(out array);
            Guid current = manager.GetCurrentDesktop().GetId();
            var result = new List<Desk>();
            foreach (var d in Items<IVirtualDesktop>(array))
            {
                var id = d.GetId();
                result.Add(new Desk { Com = d, Id = id, Index = result.Count, Name = d.GetName() ?? "", Current = id == current });
            }
            return result;
        }

        // Windows as they appear in Alt+Tab, front to back, minus the ones pinned to all desktops.
        public static List<Win> Windows(List<Desk> desks)
        {
            IObjectArray array;
            Marshal.ThrowExceptionForHR(views.GetViewsByZOrder(out array));
            var result = new List<Win>();
            foreach (var v in Items<IApplicationView>(array))
            {
                int show; Guid deskId; IntPtr hwnd; string appId;
                if (v.GetShowInSwitchers(out show) != 0 || show == 0) continue;
                if (v.GetVirtualDesktopId(out deskId) != 0) continue;
                var desk = desks.FirstOrDefault(d => d.Id == deskId);
                if (desk == null) continue; // pinned, or a suspended app with no real window
                if (v.GetThumbnailWindow(out hwnd) != 0 || hwnd == Self || !Native.IsWindow(hwnd)) continue;
                string title = Native.Title(hwnd);
                if (title.Length == 0) continue;
                if (v.GetAppUserModelId(out appId) != 0) appId = null;

                string exe = Native.ExePath(hwnd);
                var w = new Win
                {
                    Hwnd = hwnd,
                    Title = title,
                    ExePath = exe,
                    AppId = string.IsNullOrEmpty(appId) ? exe : appId,
                    AppName = AppName(exe, title),
                    Desk = desk.Index
                };
                if (Filter == null || Filter(w)) result.Add(w);
            }
            return result;
        }

        static readonly Dictionary<string, string> names = new Dictionary<string, string>();

        static string AppName(string exe, string title)
        {
            // Store apps all share this host process, so the window title says more.
            if (exe.Length == 0 || exe.EndsWith("ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase)) return title;
            string name;
            if (names.TryGetValue(exe, out name)) return name;
            try { name = FileVersionInfo.GetVersionInfo(exe).FileDescription; }
            catch (IOException) { name = null; }
            if (string.IsNullOrWhiteSpace(name)) name = Path.GetFileNameWithoutExtension(exe);
            return names[exe] = name.Trim();
        }

        static IApplicationView View(IntPtr hwnd)
        {
            IApplicationView v;
            return views.GetViewForHwnd(hwnd, out v) == 0 ? v : null;
        }

        // False when Windows does not let that window change desktops (or it just closed).
        public static bool Move(IntPtr hwnd, Desk desk)
        {
            var v = View(hwnd);
            if (v == null || !manager.CanViewMoveDesktops(v)) return false;
            manager.MoveViewToDesktop(v, desk.Com);
            return true;
        }

        public static void Create() { manager.CreateDesktop(); }
        public static void Switch(Desk desk) { manager.SwitchDesktop(desk.Com); }
        public static void Rename(Desk desk, string name) { manager.SetDesktopName(desk.Com, name); }

        // Any windows still on it move to the fallback desktop; nothing is closed.
        public static void Remove(Desk desk, Desk fallback) { manager.RemoveDesktop(desk.Com, fallback.Com); }

        public static bool PinToAll(IntPtr hwnd)
        {
            var v = View(hwnd);
            if (v == null) return false;
            if (!pinned.IsViewPinned(v)) pinned.PinView(v);
            return true;
        }

        // Creates desktops until there are at least this many.
        public static List<Desk> Ensure(int count)
        {
            var desks = List();
            for (int i = desks.Count; i < count; i++) Create();
            return desks.Count < count ? List() : desks;
        }

        public static Layout Snapshot()
        {
            var desks = List();
            var layout = new Layout();
            foreach (var d in desks) layout.DeskNames.Add(d.Name);
            foreach (var w in Windows(desks)) layout.Windows[w.Hwnd] = w.Desk;
            return layout;
        }

        // One desktop per app. Apps keep their current order, so running it twice changes nothing.
        // Returns the number of windows that could not be moved.
        public static int SplitByApp()
        {
            var groups = Windows(List())
                .GroupBy(w => w.AppId, StringComparer.OrdinalIgnoreCase)
                .OrderBy(g => g.Min(w => w.Desk)).ThenBy(g => g.First().AppName, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
            var desks = Ensure(groups.Count);
            int failed = 0;
            for (int i = 0; i < groups.Count; i++)
                foreach (var w in groups[i])
                    if (w.Desk != i && !Move(w.Hwnd, desks[i])) failed++;
            return failed;
        }

        public static void MergeAll()
        {
            var desks = List();
            foreach (var w in Windows(desks))
                if (w.Desk != 0) Move(w.Hwnd, desks[0]);
            for (int i = desks.Count - 1; i > 0; i--) Remove(desks[i], desks[0]);
        }

        public static void Restore(Layout layout)
        {
            int count = layout.DeskNames.Count;
            var desks = Ensure(count);
            foreach (var w in Windows(desks))
            {
                int target;
                if (layout.Windows.TryGetValue(w.Hwnd, out target) && target != w.Desk) Move(w.Hwnd, desks[target]);
            }
            for (int i = 0; i < count; i++)
                if (desks[i].Name != layout.DeskNames[i]) Rename(desks[i], layout.DeskNames[i]);
            for (int i = desks.Count - 1; i >= count; i--) Remove(desks[i], desks[count - 1]);
        }
    }

    static class Native
    {
        [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr h);
        [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr h);
        [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
        [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
        [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] public static extern IntPtr GetAncestor(IntPtr h, uint flags);
        [DllImport("user32.dll", SetLastError = true)] public static extern bool RegisterHotKey(IntPtr h, int id, uint mods, uint vk);
        [DllImport("user32.dll")] public static extern bool DestroyIcon(IntPtr h);
        [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr h);
        [DllImport("dwmapi.dll")] public static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int value, int size);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder s, int max);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr SendMessageTimeout(IntPtr h, uint msg, IntPtr w, IntPtr l, uint flags, uint ms, out IntPtr result);
        [DllImport("user32.dll", EntryPoint = "GetClassLongPtrW")] static extern IntPtr GetClassLongPtr(IntPtr h, int index);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageName(IntPtr p, uint flags, StringBuilder s, ref uint size);

        public static string Title(IntPtr h)
        {
            var s = new StringBuilder(512);
            GetWindowText(h, s, s.Capacity);
            return s.ToString().Trim();
        }

        public static string ExePath(IntPtr h)
        {
            uint pid;
            GetWindowThreadProcessId(h, out pid);
            IntPtr p = OpenProcess(0x1000 /* query limited information */, false, pid);
            if (p == IntPtr.Zero) return "";
            try
            {
                var s = new StringBuilder(1024);
                uint size = (uint)s.Capacity;
                return QueryFullProcessImageName(p, 0, s, ref size) ? s.ToString() : "";
            }
            finally { CloseHandle(p); }
        }

        // The window's own icon, owned by that window (do not destroy), or zero.
        public static IntPtr WindowIcon(IntPtr h)
        {
            foreach (int kind in new[] { 1, 2, 0 }) // big, small2, small
            {
                IntPtr icon;
                if (SendMessageTimeout(h, 0x7F, (IntPtr)kind, IntPtr.Zero, 2, 100, out icon) != IntPtr.Zero && icon != IntPtr.Zero) return icon;
            }
            IntPtr c = GetClassLongPtr(h, -14);
            return c != IntPtr.Zero ? c : GetClassLongPtr(h, -34);
        }

        [StructLayout(LayoutKind.Sequential)] struct SIZE { public int W, H; }

        [ComImport, Guid("BCC18B79-BA16-442F-80C4-8A59C30C463B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IShellItemImageFactory { [PreserveSig] int GetImage(SIZE size, int flags, out IntPtr bitmap); }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        static extern int SHCreateItemFromParsingName(string path, IntPtr ctx, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out object item);

        // Start menu icon for an app ID, as a bitmap the caller must delete, or zero.
        public static IntPtr AppBitmap(string appId, int px)
        {
            object item;
            Guid iid = typeof(IShellItemImageFactory).GUID;
            if (SHCreateItemFromParsingName("shell:AppsFolder\\" + appId, IntPtr.Zero, ref iid, out item) != 0) return IntPtr.Zero;
            IntPtr bitmap;
            return ((IShellItemImageFactory)item).GetImage(new SIZE { W = px, H = px }, 4 /* icon only */, out bitmap) == 0 ? bitmap : IntPtr.Zero;
        }
    }
}
