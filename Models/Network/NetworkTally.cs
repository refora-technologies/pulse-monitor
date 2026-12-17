namespace Pulse.Models.Network;

/// What one process exchanged with one address since the last time it was asked.
public readonly record struct ProcessUse(uint Process, NetAddress Remote, long Down, long Up);

/// <summary>
/// Adds traffic up as it happens, by process and address.
/// </summary>
/// <remarks>
/// Memory stays flat whatever the traffic: one entry per process and address, emptied at every
/// reading, and past <see cref="MaxEntries"/> a process's further addresses are counted together.
/// A torrent client talking to thousands of computers costs no more than that.
/// </remarks>
public sealed class NetworkTally
{
    public const int MaxEntries = 4096;

    private readonly record struct Key(uint Process, NetAddress Remote);
    private struct Counts { public long Down, Up; }

    private readonly object _lock = new();
    private Dictionary<Key, Counts> _now = new(), _spare = new();
    private readonly Dictionary<(NetAddress Sender, NetAddress Group), uint> _heard = new();
    private volatile IReadOnlySet<NetAddress> _own = new HashSet<NetAddress>();

    /// This PC's own addresses, which tell the near end of a conversation from the far one.
    public void SetOwnAddresses(IReadOnlySet<NetAddress> own) => _own = own;

    /// Called for every send and receive, so it does nothing but count.
    public void Add(in NetworkEvent e)
    {
        if (e.Bytes == 0) return;
        var own = _own;
        var remote = e.Remote(own);
        if (remote.IsOwnPc) return;

        // What printers, televisions and other devices announce to the whole network arrives once,
        // but Windows hands a copy to every program listening and reports each. This PC's own
        // announcements come back to it the same way, without having arrived at all.
        bool announced = e.Received && (e.Destination.IsGroup || e.Source.IsGroup);
        if (announced && (own.Contains(e.Source) || own.Contains(e.Destination))) return;

        lock (_lock)
        {
            if (announced)
            {
                var from = e.Source.IsGroup ? (e.Destination, e.Source) : (e.Source, e.Destination);
                if (_heard.TryGetValue(from, out var first)) { if (first != e.Process) return; }
                else if (_heard.Count < MaxEntries) _heard[from] = e.Process;
            }

            var key = new Key(e.Process, remote);
            if (_now.Count >= MaxEntries && !_now.ContainsKey(key)) key = new Key(e.Process, NetAddress.None);

            ref var counts = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(_now, key, out _);
            if (e.Received) counts.Down += e.Bytes; else counts.Up += e.Bytes;
        }
    }

    /// Everything counted since the last call.
    public List<ProcessUse> Take()
    {
        Dictionary<Key, Counts> taken;
        lock (_lock) { taken = _now; _now = _spare; _spare = taken; _heard.Clear(); }

        // The spare belongs to this caller until the next swap, and only one thread reads.
        var list = new List<ProcessUse>(taken.Count);
        foreach (var (key, counts) in taken) list.Add(new(key.Process, key.Remote, counts.Down, counts.Up));
        taken.Clear();
        if (taken.Capacity > 1024) taken.TrimExcess(256);
        return list;
    }
}
