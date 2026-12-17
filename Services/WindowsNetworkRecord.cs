using System.Runtime.InteropServices;

namespace Pulse.Services;

/// <summary>
/// Windows' own record of what each program sent and received, through the interface it offers for it
/// (Windows.Networking.Connectivity, ConnectionProfile.GetAttributedNetworkUsageAsync).
/// </summary>
/// <remarks>
/// Called by the interfaces' tables rather than through Microsoft's library for them, which would
/// add 25 MB to Pulse for these few calls. Nothing is sent anywhere: the record is on this PC.
/// </remarks>
internal sealed unsafe class WindowsNetworkRecord : IDisposable
{
    public readonly record struct Use(string Id, long Down, long Up);

    private readonly List<nint> _connections = new();

    /// Every network this PC remembers, the one in use now and those before.
    public WindowsNetworkRecord()
    {
        RoInitialize(1);        // a thread that has it already says so, and that is fine
        nint name = 0, statics = 0, list = 0;
        try
        {
            const string type = "Windows.Networking.Connectivity.NetworkInformation";
            Check(WindowsCreateString(type, type.Length, out name));
            Guid id = new("5074f851-950d-4165-9c15-365619481eea");
            Check(RoGetActivationFactory(name, ref id, out statics));
            Check(((delegate* unmanaged<nint, nint*, int>)Slot(statics, 6))(statics, &list));
            _connections.AddRange(Items(list));
        }
        finally { Release(statics); Release(list); if (name != 0) WindowsDeleteString(name); }
    }

    /// <summary>The hours in which anything was sent or received, of those from one time to another, for each network.</summary>
    public List<(int Connection, DateTime Hour)> Hours(DateTime from, DateTime to)
    {
        var found = new List<(int, DateTime)>();
        for (int c = 0; c < _connections.Count; c++)
        {
            Guid id = new("e2045145-4c9f-400c-9150-7ec7d6e2888a"); nint profile = 0;
            if (QueryInterface(_connections[c], &id, &profile) != 0) continue;
            try
            {
                // A day at a time: an hour with nothing is in the answer too, so its place in it is the hour.
                for (var day = from; day < to; day = day.AddDays(7))
                {
                    var end = day.AddDays(7) < to ? day.AddDays(7) : to; nint op = 0;
                    if (((delegate* unmanaged<nint, long, long, int, ulong, nint*, int>)Slot(profile, 13))(profile, Time(day), Time(end), 1, 0, &op) != 0) continue;
                    int n = 0;
                    foreach (var item in Results(op))
                    {
                        ulong up, down;
                        ((delegate* unmanaged<nint, ulong*, int>)Slot(item, 6))(item, &up); ((delegate* unmanaged<nint, ulong*, int>)Slot(item, 7))(item, &down);
                        if (up + down > 0) found.Add((c, day.ToUniversalTime().AddHours(n).ToLocalTime()));
                        Release(item); n++;
                    }
                }
            }
            finally { Release(profile); }
        }
        return found;
    }

    /// What each program used in one hour on one network.
    public List<Use> Read(int connection, DateTime hour)
    {
        var uses = new List<Use>();
        Guid id = new("578c2528-4cd9-4161-8045-201cfd5b115c"); nint profile = 0, op = 0;
        if (QueryInterface(_connections[connection], &id, &profile) != 0) return uses;
        try
        {
            if (((delegate* unmanaged<nint, long, long, ulong, nint*, int>)Slot(profile, 6))(profile, Time(hour), Time(hour.ToUniversalTime().AddHours(1)), 0, &op) != 0) return uses;
            foreach (var item in Results(op))
            {
                ulong up, down; nint text;
                ((delegate* unmanaged<nint, ulong*, int>)Slot(item, 6))(item, &up); ((delegate* unmanaged<nint, ulong*, int>)Slot(item, 7))(item, &down);
                string app = "";
                if (((delegate* unmanaged<nint, nint*, int>)Slot(item, 8))(item, &text) == 0 && text != 0) { app = Marshal.PtrToStringUni(WindowsGetStringRawBuffer(text, out uint length), (int)length) ?? ""; WindowsDeleteString(text); }
                if (up + down > 0) uses.Add(new(app, (long)down, (long)up));
                Release(item);
            }
        }
        finally { Release(profile); }
        return uses;
    }

    public void Dispose() { foreach (var c in _connections) Release(c); _connections.Clear(); }

    /// Waits for an answer, gives what is in it, and lets the asking go.
    private static List<nint> Results(nint op)
    {
        Guid id = new("00000036-0000-0000-c000-000000000046"); nint info = 0, list = 0;
        try
        {
            Check(QueryInterface(op, &id, &info));
            int status = 0;
            for (int waited = 0; waited < 30_000; waited += 5)
            {
                Check(((delegate* unmanaged<nint, int*, int>)Slot(info, 7))(info, &status));
                if (status != 0) break;
                Thread.Sleep(5);
            }
            if (status != 1) { if (status == 0) ((delegate* unmanaged<nint, int>)Slot(info, 9))(info); return new(); }
            return ((delegate* unmanaged<nint, nint*, int>)Slot(op, 8))(op, &list) == 0 ? Items(list) : new();
        }
        finally { Release(info); Release(list); Release(op); }
    }

    private static List<nint> Items(nint list)
    {
        uint count; var items = new List<nint>();
        Check(((delegate* unmanaged<nint, uint*, int>)Slot(list, 7))(list, &count));
        for (uint i = 0; i < count; i++)
        {
            nint item;
            if (((delegate* unmanaged<nint, uint, nint*, int>)Slot(list, 6))(list, i, &item) == 0 && item != 0) items.Add(item);
        }
        return items;
    }

    private static long Time(DateTime at) => at.ToFileTimeUtc();       // both count from 1601
    private static nint Slot(nint thing, int slot) => (*(nint**)thing)[slot];
    private static void Check(int result) { if (result < 0) Marshal.ThrowExceptionForHR(result); }
    private static int QueryInterface(nint thing, Guid* id, nint* found) => ((delegate* unmanaged<nint, Guid*, nint*, int>)Slot(thing, 0))(thing, id, found);
    private static void Release(nint thing) { if (thing != 0) ((delegate* unmanaged<nint, uint>)Slot(thing, 2))(thing); }

    [DllImport("combase.dll")] private static extern int RoInitialize(int kind);
    [DllImport("combase.dll")] private static extern int RoGetActivationFactory(nint name, ref Guid id, out nint factory);
    [DllImport("combase.dll", CharSet = CharSet.Unicode)] private static extern int WindowsCreateString(string text, int length, out nint made);
    [DllImport("combase.dll")] private static extern int WindowsDeleteString(nint text);
    [DllImport("combase.dll")] private static extern nint WindowsGetStringRawBuffer(nint text, out uint length);
}
