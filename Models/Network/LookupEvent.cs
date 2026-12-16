using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace Pulse.Models.Network;

/// <summary>
/// One answered name lookup, as Windows' own resolver (Microsoft-Windows-DNS-Client) reports it.
/// </summary>
public static class LookupEvent
{
    /// "The lookup for this name finished, with these results."
    public const int Id = 3008;

    /// The name asked for and Windows' text for the answer: name, type, options, status, results.
    public static bool TryRead(int id, ReadOnlySpan<byte> data, out string name, out string results)
    {
        name = results = "";
        if (id != Id || !Text(ref data, out name)) return false;
        if (data.Length < 16) return false;
        if (BinaryPrimitives.ReadUInt32LittleEndian(data[12..]) != 0) return false;     // it failed
        data = data[16..];
        return Text(ref data, out results);
    }

    private static bool Text(ref ReadOnlySpan<byte> data, out string text)
    {
        for (int i = 0; i + 1 < data.Length; i += 2)
        {
            if (data[i] != 0 || data[i + 1] != 0) continue;
            text = new string(MemoryMarshal.Cast<byte, char>(data[..i]));
            data = data[(i + 2)..];
            return true;
        }
        text = "";
        return false;
    }
}
