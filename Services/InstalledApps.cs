using System.Runtime.InteropServices;
using Pulse.Models.Network;

namespace Pulse.Services;

/// <summary>
/// The apps on this PC, as the Start menu has them, Microsoft Store apps included.
/// </summary>
/// <remarks>
/// Read when a list of apps is opened and not kept: nothing of it reaches the disk or the log.
/// </remarks>
public static class InstalledApps
{
    /// <summary>The apps, by name. Takes a second or more: not for the interface's thread.</summary>
    public static List<InstalledApp> Read()
    {
        List<StartMenuEntry> entries = new();
        // Windows' shell wants a thread of this kind, which the thread pool's are not.
        var thread = new Thread(() =>
        {
            try { entries = Entries(); }
            catch (Exception ex) when (ex is COMException or InvalidCastException or UnauthorizedAccessException)
            {
                LogService.Warn(nameof(InstalledApps), $"The apps on this PC could not be listed: {ex.GetType().Name} 0x{ex.HResult:X8}");
            }
        }) { IsBackground = true, Name = "Installed apps" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        return StartMenu.Apps(entries, Environment.GetFolderPath(Environment.SpecialFolder.Windows));
    }

    /// The program of a Store app by its family name ("Maker.App_abc"), or null when it is not installed.
    internal static string? StoreProgram(string family)
    {
        uint count = 0, length = 0;
        if (GetPackagesByPackageFamily(family, ref count, null, ref length, null) != 122 || count == 0) return null;     // 122: says how much room it takes
        var names = new nint[count]; var text = new char[length];
        if (GetPackagesByPackageFamily(family, ref count, names, ref length, text) != 0) return null;
        var full = new string(text, 0, Array.IndexOf(text, '\0'));
        var folder = new char[1024]; uint size = (uint)folder.Length;
        return GetPackagePathByFullName(full, ref size, folder) == 0 ? StartMenu.ProgramIn(new string(folder, 0, (int)size - 1)) : null;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern int GetPackagesByPackageFamily(string family, ref uint count, [Out] nint[]? names, ref uint length, [Out] char[]? text);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern int GetPackagePathByFullName(string name, ref uint length, [Out] char[] path);

    private static List<StartMenuEntry> Entries()
    {
        var list = new List<StartMenuEntry>();
        Guid itemId = typeof(IShellItem2).GUID, listId = typeof(IEnumShellItems).GUID, contents = new("94f60519-2850-4924-aa5a-d15e84868039");
        Marshal.ThrowExceptionForHR(SHCreateItemFromParsingName("shell:AppsFolder", 0, ref itemId, out var folder));
        Marshal.ThrowExceptionForHR(folder.BindToHandler(0, ref contents, ref listId, out var found));
        while (found.Next(1, out var item, out _) == 0)
        {
            string name = item.GetDisplayName(0, out var text) == 0 ? Take(text) : "";
            if (name.Length > 0) list.Add(new StartMenuEntry(name, Text(item, Target), Text(item, Arguments), Text(item, PackageFolder), Text(item, AppId)));
            Marshal.ReleaseComObject(item);
        }
        return list;
    }

    private static string Text(IShellItem2 item, PropertyKey key) => item.GetString(ref key, out var text) == 0 ? Take(text) : "";

    private static string Take(nint text) { var s = Marshal.PtrToStringUni(text) ?? ""; Marshal.FreeCoTaskMem(text); return s; }

    private static readonly PropertyKey Target = new(new("b9b4b3fc-2b51-4a42-b5d8-324146afcf25"), 2), Arguments = new(new("436f2667-14e2-4feb-b30a-146c53b5b674"), 100),
        AppId = new(new("9f4c2855-9f79-4b39-a8d0-e1d42de1d5f3"), 5), PackageFolder = new(new("9f4c2855-9f79-4b39-a8d0-e1d42de1d5f3"), 15);

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct PropertyKey(Guid format, uint id) { public Guid Format = format; public uint Id = id; }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHCreateItemFromParsingName(string path, nint context, ref Guid type, out IShellItem2 item);

    [ComImport, Guid("70629033-e363-4a28-a567-0db78006e6d7"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IEnumShellItems
    {
        [PreserveSig] int Next(uint count, out IShellItem2 item, out uint fetched);
    }

    // Only what is called is described; the rest keep their places.
    [ComImport, Guid("7e9fb0d3-919f-4307-ab2e-9b1860310c93"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem2
    {
        [PreserveSig] int BindToHandler(nint context, ref Guid handler, ref Guid type, out IEnumShellItems found);
        void GetParent();
        [PreserveSig] int GetDisplayName(uint kind, out nint name);
        void GetAttributes();
        void Compare();
        void GetPropertyStore();
        void GetPropertyStoreWithCreateObject();
        void GetPropertyStoreForKeys();
        void GetPropertyDescriptionList();
        void Update();
        void GetProperty();
        void GetCLSID();
        void GetFileTime();
        void GetInt32();
        [PreserveSig] int GetString(ref PropertyKey key, out nint text);
    }
}
