using System.Runtime.InteropServices;

namespace Pulse.Services;

/// <summary>
/// Which program a process number is: the path of its file, and for Windows' shared service host
/// the service inside it.
/// </summary>
/// <remarks>
/// Windows gives a number to a new program soon after the last one with it has closed, so a name is
/// remembered together with when the process started, and checked before it is used again.
/// </remarks>
public sealed class ProcessNames
{
    /// Windows itself: file sharing, and traffic no single program owns.
    public const string Windows = "System";

    /// The program closed before it could be asked.
    public const string Unknown = "";

    private readonly Dictionary<uint, (long Started, string Name)> _known = new();

    public string Find(uint process)
    {
        if (process is 0 or 4) return Windows;

        var handle = OpenProcess(0x1000, false, process);       // the least access that can ask for a path
        if (handle == 0) return _known.TryGetValue(process, out var gone) ? gone.Name : Unknown;
        try
        {
            if (!GetProcessTimes(handle, out long started, out _, out _, out _)) return Unknown;
            if (_known.TryGetValue(process, out var known) && known.Started == started) return known.Name;

            var path = new char[1024]; uint length = (uint)path.Length;
            if (!QueryFullProcessImageNameW(handle, 0, path, ref length)) return Unknown;
            var name = new string(path, 0, (int)length);
            if (name.EndsWith(@"\svchost.exe", StringComparison.OrdinalIgnoreCase) && ServiceIn(process) is { } service) name += "|" + service;

            if (_known.Count > 2000) _known.Clear();            // weeks of programs opened and closed
            _known[process] = (started, name);
            return name;
        }
        finally { CloseHandle(handle); }
    }

    /// The service running in a service host: its own name, not the translated one, so it can be
    /// recognised later. The first of them where Windows shares one host between several.
    private static unsafe string? ServiceIn(uint process)
    {
        var manager = OpenSCManagerW(null, null, 0x0004);       // only to list services
        if (manager == 0) return null;
        try
        {
            uint resume = 0;
            EnumServicesStatusExW(manager, 0, 0x30, 1, null, 0, out uint needed, out _, ref resume, null);
            if (needed == 0) return null;
            var buffer = new byte[needed + 8192]; resume = 0;
            fixed (byte* b = buffer)
            {
                if (!EnumServicesStatusExW(manager, 0, 0x30, 1, b, (uint)buffer.Length, out _, out uint count, ref resume, null)) return null;
                var rows = (ServiceRow*)b;
                for (int i = 0; i < count; i++)
                    if (rows[i].Process == process) return Marshal.PtrToStringUni(rows[i].Name);
            }
            return null;
        }
        finally { CloseServiceHandle(manager); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceRow       // ENUM_SERVICE_STATUS_PROCESSW
    {
        public nint Name, DisplayName;
        public uint Type, State, Controls, ExitCode, SpecificExitCode, CheckPoint, WaitHint, Process, Flags;
    }

    [DllImport("kernel32.dll")] private static extern nint OpenProcess(uint access, bool inherit, uint process);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(nint handle);
    [DllImport("kernel32.dll")] private static extern bool GetProcessTimes(nint process, out long created, out long exited, out long kernel, out long user);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool QueryFullProcessImageNameW(nint process, uint flags, [Out] char[] name, ref uint size);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] private static extern nint OpenSCManagerW(string? machine, string? database, uint access);
    [DllImport("advapi32.dll")] private static extern bool CloseServiceHandle(nint handle);
    [DllImport("advapi32.dll")] private static extern unsafe bool EnumServicesStatusExW(nint manager, int level, uint type, uint state, byte* services, uint size, out uint needed, out uint count, ref uint resume, char* group);
}
