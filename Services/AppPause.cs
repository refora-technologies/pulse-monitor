using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Pulse.Services;

/// <summary>
/// Keeps chosen programs off the internet for a while, through Windows' own network filter.
/// </summary>
/// <remarks>
/// <para>
/// Windows asks its filter about each connection a program makes, and asks again about those
/// already open when the filter changes, so a download under way stops too. This is the layer
/// Windows Firewall and other firewalls are built on, so it works whichever of them is in use.
/// </para>
/// <para>
/// Everything is added in a session Windows takes back when this process ends, however it ends.
/// Nothing is written to the PC's settings, and there is nothing for an uninstaller to clean up.
/// </para>
/// <para>
/// A paused program still reaches this PC and the home network. Many talk to parts of themselves
/// that way, and it costs no internet data.
/// </para>
/// </remarks>
public sealed unsafe class AppPause : IDisposable
{
    private readonly Action<string, string> _log;
    private readonly Dictionary<string, List<ulong>> _paused = new(StringComparer.OrdinalIgnoreCase);
    private nint _engine;
    private Guid _sublayer = Guid.NewGuid();
    private uint _refused;

    public AppPause(Action<string, string> log) => _log = log;

    /// The files paused now.
    public IReadOnlyCollection<string> Paused => _paused.Keys;

    /// <summary>
    /// Windows itself and its services are never paused: several share one program file, and
    /// security updates arrive through them.
    /// </summary>
    public static bool CanPause(string file) =>
        file.Contains('\\') && !file.Contains('|')
        && !file.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.Windows) + "\\", StringComparison.OrdinalIgnoreCase);

    /// <summary>Pauses these programs and lets every other one continue.</summary>
    /// <returns>False when Windows refused something. What could be paused still is.</returns>
    public bool Set(IReadOnlyCollection<string> files)
    {
        bool all = true;
        foreach (var gone in _paused.Keys.Where(f => !files.Contains(f, StringComparer.OrdinalIgnoreCase)).ToList())
        {
            foreach (var id in _paused[gone]) FwpmFilterDeleteById0(_engine, id);
            _paused.Remove(gone);
        }
        foreach (var file in files)
        {
            if (_paused.ContainsKey(file) || !CanPause(file)) continue;
            uint error = Open();
            if (error == 0) error = Add(file);
            if (error == 0) continue;
            all = false;
            if (_refused != error) _log("warn", $"A program could not be paused: error 0x{error:X8}.");     // once for each reason
            _refused = error;
        }
        if (_paused.Count == 0) Close();        // no session while there is nothing to keep
        return all;
    }

    public void Dispose() => Close();

    private void Close()
    {
        if (_engine != 0) FwpmEngineClose0(_engine);
        _engine = 0;
        _paused.Clear();
    }

    private uint Open()
    {
        if (_engine != 0) return 0;
        fixed (char* name = "Pulse data limits")
        {
            var session = new Session { Name = name, Flags = 1 };       // taken back when this process ends
            nint engine;
            uint error = FwpmEngineOpen0(null, 10, null, &session, &engine);
            if (error != 0) return error;

            var layer = new Sublayer { Key = _sublayer, Name = name, Weight = 0x8000 };
            error = FwpmSubLayerAdd0(engine, &layer, null);
            if (error != 0) { FwpmEngineClose0(engine); return error; }
            _engine = engine;
            return 0;
        }
    }

    /// All of one program's filters, or none of them.
    private uint Add(string file)
    {
        Blob* app;
        uint error;
        fixed (char* path = file) error = FwpmGetAppIdFromFileName0(path, &app);
        if (error != 0) return error;
        try
        {
            if ((error = FwpmTransactionBegin0(_engine, 0)) != 0) return error;
            var ids = new List<ulong>();
            foreach (var (layer, v6) in Layers)
            {
                if ((error = AddTo(layer, v6, app, ids)) == 0) continue;
                FwpmTransactionAbort0(_engine);
                return error;
            }
            if ((error = FwpmTransactionCommit0(_engine)) != 0) return error;
            _paused[file] = ids;
            return 0;
        }
        finally { void* memory = app; FwpmFreeMemory0(&memory); }
    }

    private uint AddTo(Guid layer, bool v6, Blob* app, List<ulong> ids)
    {
        const uint Blob = 12, UInt32 = 3, V4Network = 0x100, V6Network = 0x101, Equal = 0, NoneSet = 8, Loopback = 1;

        // This PC itself.
        var conditions = stackalloc Condition[8];
        conditions[0] = new Condition { Field = AppId, Match = Equal, Type = Blob, Value = (ulong)app };
        conditions[1] = new Condition { Field = FlagsField, Match = 6, Type = UInt32, Value = Loopback };
        uint error = Filter(layer, conditions, 2, Permit, 15, ids);
        if (error != 0) return error;

        // The home network. Several values for one field mean any of them.
        if (v6)
        {
            var networks = stackalloc V6Range[3];
            (byte First, byte Second, byte Prefix)[] home = { (0xFE, 0x80, 10), (0xFC, 0, 7), (0xFF, 0, 8) };
            for (int i = 0; i < home.Length; i++)
            {
                networks[i].Address[0] = home[i].First; networks[i].Address[1] = home[i].Second; networks[i].Prefix = home[i].Prefix;
                conditions[1 + i] = new Condition { Field = RemoteAddress, Match = Equal, Type = V6Network, Value = (ulong)&networks[i] };
            }
            error = Filter(layer, conditions, 1 + home.Length, Permit, 14, ids);
        }
        else
        {
            var networks = stackalloc V4Range[5];
            (uint Address, uint Mask)[] home = { (0x0A000000, 0xFF000000), (0xAC100000, 0xFFF00000), (0xC0A80000, 0xFFFF0000), (0xA9FE0000, 0xFFFF0000), (0xE0000000, 0xE0000000) };
            for (int i = 0; i < home.Length; i++)
            {
                networks[i] = new V4Range { Address = home[i].Address, Mask = home[i].Mask };
                conditions[1 + i] = new Condition { Field = RemoteAddress, Match = Equal, Type = V4Network, Value = (ulong)&networks[i] };
            }
            error = Filter(layer, conditions, 1 + home.Length, Permit, 14, ids);
        }
        if (error != 0) return error;

        // Everything else is the internet.
        conditions[1] = new Condition { Field = FlagsField, Match = NoneSet, Type = UInt32, Value = Loopback };
        return Filter(layer, conditions, 2, Block, 1, ids);
    }

    private uint Filter(Guid layer, Condition* conditions, int count, uint action, byte weight, List<ulong> ids)
    {
        fixed (char* name = "Pulse data limit")
        {
            var filter = new FilterRecord
            {
                Name = name, Layer = layer, Sublayer = _sublayer, WeightType = 1, Weight = weight,
                ConditionCount = (uint)count, Conditions = conditions, Action = action,
            };
            ulong id;
            uint error = FwpmFilterAdd0(_engine, &filter, null, &id);
            if (error == 0) ids.Add(id);
            return error;
        }
    }

    private const uint Block = 0x1001, Permit = 0x1002;

    // Where Windows decides about a connection out and one in, for each kind of address.
    private static readonly (Guid Layer, bool V6)[] Layers =
    {
        (new("c38d57d1-05a7-4c33-904f-7fbceee60e82"), false), (new("4a72393b-319f-44bc-84c3-ba54dcb3b6b4"), true),
        (new("e1cd9fe7-f4b5-4273-96c0-592e487b8650"), false), (new("a3b42c97-9f04-4672-b87e-cee9c483257f"), true),
    };
    private static readonly Guid AppId = new("d78e1e87-8644-4ea5-9437-d809ecefc971"), FlagsField = new("632ce23b-5167-435c-86d7-e903684aa80c"),
        RemoteAddress = new("b235ae9a-1d64-49b8-a44c-5ff3d9095045");

    [StructLayout(LayoutKind.Sequential)] private struct Blob { public uint Size; public byte* Data; }
    [StructLayout(LayoutKind.Sequential)] private struct V4Range { public uint Address, Mask; }
    [StructLayout(LayoutKind.Sequential)] private struct V6Range { public fixed byte Address[16]; public byte Prefix; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Session          // FWPM_SESSION0
    {
        public Guid Key; public char* Name, Description; public uint Flags, Wait, Process; public void* Sid; public char* User; public int Kernel;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Sublayer         // FWPM_SUBLAYER0
    {
        public Guid Key; public char* Name, Description; public uint Flags; public Guid* Provider; public Blob Data; public ushort Weight;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Condition        // FWPM_FILTER_CONDITION0
    {
        public Guid Field; public uint Match; private uint _pad; public uint Type; public ulong Value;
    }

    [StructLayout(LayoutKind.Explicit, Size = 200)]
    private struct FilterRecord     // FWPM_FILTER0, 64-bit
    {
        [FieldOffset(16)]  public char* Name;
        [FieldOffset(64)]  public Guid Layer;
        [FieldOffset(80)]  public Guid Sublayer;
        [FieldOffset(96)]  public uint WeightType;
        [FieldOffset(104)] public ulong Weight;
        [FieldOffset(112)] public uint ConditionCount;
        [FieldOffset(120)] public Condition* Conditions;
        [FieldOffset(128)] public uint Action;
    }

    [DllImport("fwpuclnt.dll")] private static extern uint FwpmEngineOpen0(char* server, uint authentication, void* identity, Session* session, nint* engine);
    [DllImport("fwpuclnt.dll")] private static extern uint FwpmEngineClose0(nint engine);
    [DllImport("fwpuclnt.dll")] private static extern uint FwpmSubLayerAdd0(nint engine, Sublayer* layer, void* security);
    [DllImport("fwpuclnt.dll")] private static extern uint FwpmTransactionBegin0(nint engine, uint flags);
    [DllImport("fwpuclnt.dll")] private static extern uint FwpmTransactionCommit0(nint engine);
    [DllImport("fwpuclnt.dll")] private static extern uint FwpmTransactionAbort0(nint engine);
    [DllImport("fwpuclnt.dll")] private static extern uint FwpmGetAppIdFromFileName0(char* file, Blob** app);
    [DllImport("fwpuclnt.dll")] private static extern void FwpmFreeMemory0(void** memory);
    [DllImport("fwpuclnt.dll")] private static extern uint FwpmFilterAdd0(nint engine, FilterRecord* filter, void* security, ulong* id);
    [DllImport("fwpuclnt.dll")] private static extern uint FwpmFilterDeleteById0(nint engine, ulong id);
}
