using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using Pulse.Models;

namespace Pulse.Services;

/// <summary>
/// How many cores and threads the processor has, as Windows counts them.
/// </summary>
/// <remarks>
/// The CPU Cores reading draws one bar per thread, and used to call the number of bars the number
/// of cores: a processor with 6 cores and 12 threads read "12 cores". The two cannot be worked
/// out from each other, because recent processors mix cores that run two threads with cores that
/// run one, so Windows is asked for both.
/// </remarks>
internal static class ProcessorCores
{
    private const int RelationProcessorCore = 0;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetLogicalProcessorInformationEx(int relationship, byte[]? buffer, ref uint length);

    private static readonly Lazy<(int Cores, int Threads)> Counted = new(Read);

    /// This PC's cores and threads, read once; zeros when Windows does not say.
    internal static (int Cores, int Threads) Count => Counted.Value;

    private static (int Cores, int Threads) Read()
    {
        try
        {
            uint length = 0;
            GetLogicalProcessorInformationEx(RelationProcessorCore, null, ref length);   // only asks for the size
            if (length == 0) return (0, 0);
            var buffer = new byte[length];
            if (!GetLogicalProcessorInformationEx(RelationProcessorCore, buffer, ref length)) return (0, 0);
            return Parse(buffer.AsSpan(0, (int)length).ToArray());
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
        {
            return (0, 0);
        }
    }

    /// <summary>
    /// Counts the records Windows returns: one per core, each with a mask of its threads. Kept
    /// apart so it can be tested with processors this PC does not have.
    /// </summary>
    /// <remarks>
    /// Each record is its kind (4 bytes), its own length (4), flags and spare room (22), the number
    /// of masks (2), then the masks, 16 bytes each and starting with the mask itself.
    /// </remarks>
    internal static (int Cores, int Threads) Parse(byte[] records)
    {
        const int MaskCountAt = 30, MasksAt = 32, MaskSize = 16;
        int cores = 0, threads = 0;
        for (int at = 0; at + MasksAt <= records.Length;)
        {
            var record = records.AsSpan(at);
            int size = BinaryPrimitives.ReadInt32LittleEndian(record[4..]);
            if (size < MasksAt || size > record.Length) break;
            if (BinaryPrimitives.ReadInt32LittleEndian(record) == RelationProcessorCore)
            {
                cores++;
                int masks = BinaryPrimitives.ReadUInt16LittleEndian(record[MaskCountAt..]);
                for (int i = 0; i < masks && MasksAt + i * MaskSize + 8 <= size; i++)
                    threads += BitOperations.PopCount(BinaryPrimitives.ReadUInt64LittleEndian(record[(MasksAt + i * MaskSize)..]));
            }
            at += size;
        }
        return (cores, threads);
    }

    /// <summary>
    /// The count as the Sensors window writes it: "6 cores" and, beside it, "12 threads". The
    /// threads are left out when every core runs one. Without Windows' count, the bars are called
    /// what they are, threads.
    /// </summary>
    internal static (string Value, string Unit) Describe(int cores, int threads, int bars) =>
        cores <= 0 ? (bars == 1 ? Lang.T("1 thread") : Lang.T("{0} threads", bars), "")
                   : (cores == 1 ? Lang.T("1 core") : Lang.T("{0} cores", cores), threads > cores ? Lang.T("{0} threads", threads) : "");
}
