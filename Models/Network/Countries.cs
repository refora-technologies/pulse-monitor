using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace Pulse.Models.Network;

/// <summary>
/// Which country an address belongs to, from a table inside Pulse. Nothing is asked of anyone.
/// </summary>
/// <remarks>
/// <para>
/// The table is DB-IP's free country list, packed by Resources/Network/pack-countries.py, where
/// its layout is written down. It says where the network an address is in is registered or
/// believed to be, which for a service that answers from the nearest of many computers is
/// sometimes one country for all of them.
/// </para>
/// <para>
/// It is read where it lies in Pulse's own file, never copied: five megabytes that cost no
/// memory, as Windows brings in only the pages a search touches.
/// </para>
/// </remarks>
public sealed unsafe class Countries
{
    private const string Format = "PULSECC1";
    private const string Nobody = "ZZ";

    private static readonly Lazy<Countries?> LazyTable = new(() =>
        Open(typeof(Countries).Assembly.GetManifestResourceStream("Pulse.Network.countries.bin") as UnmanagedMemoryStream));

    /// Null in a build without the table; places then have no country.
    public static Countries? Table => LazyTable.Value;

    private readonly UnmanagedMemoryStream _held;       // what keeps the table where it is
    private readonly string[] _codes;
    private readonly byte* _v6, _v4, _country;
    private readonly int _v6Count, _v4Count;

    /// The month the list is from, "202612".
    public string Month { get; }

    private Countries(UnmanagedMemoryStream held, byte* data)
    {
        _held = held;
        Month = Encoding.ASCII.GetString(data + 8, 6);
        int codes = Number(data + 16); _v4Count = Number(data + 20); _v6Count = Number(data + 24);
        _codes = new string[codes];
        for (int i = 0; i < codes; i++)
        {
            var code = Encoding.ASCII.GetString(data + 28 + 2 * i, 2);
            _codes[i] = code == Nobody ? "" : code;
        }
        _v6 = data + (28 + 2 * codes + 7) / 8 * 8;
        _v4 = _v6 + 8L * _v6Count;
        _country = _v4 + 4L * _v4Count;
    }

    /// Null when this is not a whole table.
    public static Countries? Open(UnmanagedMemoryStream? stream)
    {
        if (stream is null || stream.Length < 28) return null;
        var data = stream.PositionPointer;
        if (Encoding.ASCII.GetString(data, 8) != Format) return null;
        var table = new Countries(stream, data);
        // A table cut short must not be read past its end.
        return table._country + table._v6Count + table._v4Count - data == stream.Length ? table : null;
    }

    /// The country's two letters, "US", or empty when the address is nobody's or at home.
    public string Find(NetAddress address)
    {
        if (address.IsOwnPc || address.IsLocalNetwork) return "";
        // All of the IPv6 internet is in 2000::/3. The list gives the unused rest to Switzerland.
        if (!address.IsV4 && address.High >> 61 != 1) return "";
        int at = address.IsV4 ? _v6Count + Last(_v4, _v4Count, 4, address.V4) : Last(_v6, _v6Count, 8, address.High);
        return _codes[_country[at]];
    }

    /// The last range that starts at or before the address. The first one starts at zero.
    private static int Last(byte* starts, int count, int size, ulong wanted)
    {
        int low = 0, high = count - 1;
        while (low < high)
        {
            int middle = (low + high + 1) / 2;
            var at = new ReadOnlySpan<byte>(starts + (long)middle * size, size);
            ulong start = size == 4 ? BinaryPrimitives.ReadUInt32LittleEndian(at) : BinaryPrimitives.ReadUInt64LittleEndian(at);
            if (start <= wanted) low = middle; else high = middle - 1;
        }
        return low;
    }

    private static int Number(byte* at) => BinaryPrimitives.ReadInt32LittleEndian(new ReadOnlySpan<byte>(at, 4));
}
