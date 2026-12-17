using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace Pulse.Models.Network;

/// <summary>
/// An internet address as two numbers, so counting traffic needs no memory per event.
/// </summary>
/// <remarks>
/// IPv4 is kept in its IPv6 form (::ffff:a.b.c.d). Windows reports the same conversation either
/// way depending on how the program opened it, and this makes the two one place.
/// </remarks>
public readonly record struct NetAddress(ulong High, ulong Low)
{
    private const ulong V4Prefix = 0x0000_FFFF_0000_0000;

    public static readonly NetAddress None = default;

    /// Four or sixteen bytes in the order they travel on the wire.
    public static NetAddress Read(ReadOnlySpan<byte> bytes) => bytes.Length switch
    {
        4  => new(0, V4Prefix | BinaryPrimitives.ReadUInt32BigEndian(bytes)),
        16 => new(BinaryPrimitives.ReadUInt64BigEndian(bytes), BinaryPrimitives.ReadUInt64BigEndian(bytes[8..])),
        _  => None,
    };

    public static NetAddress From(IPAddress address) => Read(address.GetAddressBytes());

    public bool IsV4 => High == 0 && (Low & 0xFFFF_FFFF_0000_0000) == V4Prefix;

    internal uint V4 => (uint)Low;

    /// This PC talking to itself, or no address at all. Never leaves the PC, so never counted.
    public bool IsOwnPc => IsV4
        ? V4 >> 24 == 127 || V4 == 0
        : High == 0 && Low <= 1;

    /// Sent to everyone on the network, or everyone there who asked for it.
    public bool IsGroup => IsV4 ? V4 >> 28 == 14 || V4 == uint.MaxValue : High >> 56 == 0xFF;

    /// The home or office network: private, link-local, multicast and broadcast addresses.
    public bool IsLocalNetwork
    {
        get
        {
            if (!IsV4)
                return High >> 54 == 0xFE80 >> 6      // fe80::/10, link-local
                    || High >> 57 == 0xFC >> 1        // fc00::/7, private
                    || High >> 56 == 0xFF;            // multicast

            uint a = V4;
            return a >> 24 == 10
                || a >> 20 == 0xAC1                   // 172.16.0.0/12
                || a >> 16 == 0xC0A8                  // 192.168.0.0/16
                || a >> 16 == 0xA9FE                  // 169.254.0.0/16, link-local
                || a >> 28 >= 14;                     // multicast and broadcast
        }
    }

    public IPAddress ToIPAddress()
    {
        if (IsV4)
        {
            Span<byte> four = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(four, V4);
            return new IPAddress(four);
        }
        Span<byte> all = stackalloc byte[16];
        BinaryPrimitives.WriteUInt64BigEndian(all, High);
        BinaryPrimitives.WriteUInt64BigEndian(all[8..], Low);
        return new IPAddress(all);
    }

    public override string ToString() => ToIPAddress().ToString();
}
