using System.Buffers.Binary;

namespace Pulse.Models.Network;

/// <summary>
/// One send or receive, as Windows' network provider (Microsoft-Windows-Kernel-Network) reports it.
/// </summary>
/// <remarks>
/// The layouts are fixed and documented by the provider's own manifest, which is what the numbers
/// below are: process, size, the two addresses, the two ports. Reading them in place costs a few
/// nanoseconds; having Windows describe each event costs thousands.
/// </remarks>
public readonly record struct NetworkEvent(uint Process, uint Bytes, bool Received, NetAddress Destination, NetAddress Source)
{
    /// False for anything that is not data sent or received: connecting, closing, and Windows
    /// copying bytes it has already counted once on arrival.
    public static bool TryRead(int id, ReadOnlySpan<byte> data, out NetworkEvent e)
    {
        e = default;

        bool received; int size;
        switch (id)
        {
            case 10: case 42: received = false; size = 4;  break;   // IPv4: TCP, UDP
            case 11: case 43: received = true;  size = 4;  break;
            case 26: case 58: received = false; size = 16; break;   // IPv6: TCP, UDP
            case 27: case 59: received = true;  size = 16; break;
            default: return false;
        }

        if (data.Length < 8 + 2 * size + 4) return false;

        e = new NetworkEvent(
            BinaryPrimitives.ReadUInt32LittleEndian(data),
            BinaryPrimitives.ReadUInt32LittleEndian(data[4..]),
            received,
            NetAddress.Read(data.Slice(8, size)),
            NetAddress.Read(data.Slice(8 + size, size)));
        return true;
    }

    /// <summary>
    /// The far end. Decided by which address is this PC's own, not by which field it is in.
    /// </summary>
    public NetAddress Remote(IReadOnlySet<NetAddress> own)
    {
        bool destination = own.Contains(Destination), source = own.Contains(Source);
        if (destination && source) return NetAddress.None;      // this PC to itself
        if (destination) return Source;
        if (source)      return Destination;

        // Neither is known, as for a moment after joining another network: an address on the
        // internet is the far end of one on a home network.
        return Destination.IsLocalNetwork && !Source.IsLocalNetwork && !Source.IsOwnPc ? Source : Destination;
    }
}
