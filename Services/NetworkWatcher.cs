using System.ComponentModel;
using System.Net.NetworkInformation;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Pulse.Models.Network;

namespace Pulse.Services;

/// <summary>
/// Watches which program sends and receives what, and to where, through Windows' own event
/// tracing. Runs in the sensor host.
/// </summary>
/// <remarks>
/// <para>
/// Windows reports each send and receive with its process, size and addresses. Nothing is put in
/// the way of the traffic and none of its contents are seen: there is no driver, no proxy and no
/// packet capture here.
/// </para>
/// <para>
/// The events are read in place by fixed layouts (<see cref="NetworkEvent"/>) and added up at once
/// (<see cref="NetworkTally"/>). A fast download is tens of thousands of them a second, so nothing
/// on that path may allocate, log or wait.
/// </para>
/// </remarks>
public sealed unsafe class NetworkWatcher : IDisposable
{
    /// Always the same name, so a session a killed Pulse left behind is found and replaced.
    public const string SessionName = "PulseNetwork";

    private static readonly Guid Traffic = new("7dd42a49-5329-4832-8dfd-43d979153a88");   // Microsoft-Windows-Kernel-Network
    private static readonly Guid Lookups = new("1c95126e-7eea-49a9-a3fe-a378b03ddb4d");   // Microsoft-Windows-DNS-Client

    /// The tests stand another provider in for Windows' own, which only Windows may write as.
    internal Guid TrafficProvider { get; init; } = Traffic;

    private readonly Action<string, string> _log;
    private readonly NetworkTally _tally = new();
    private readonly PlaceNames _names = new();
    private readonly ProcessNames _processes = new();

    private ulong _session, _trace = InvalidTrace;
    private GCHandle _self;
    private Thread? _reader;
    private long _takenAt;
    private volatile bool _stopping;
    private string? _refused;

    public NetworkWatcher(Action<string, string> log) => _log = log;

    /// True while events are being read. Any administrator's tool can end a trace session, so this
    /// asks whether the reading still goes on, not whether it was once started.
    public bool IsRunning => _reader is { IsAlive: true };

    /// Events Windows had to drop so far, so their traffic was not counted. Zero is normal.
    internal uint EventsLost { get { Control(_session, null, 0, out uint lost); return lost; } }

    /// Starts watching. False, with the reason logged, when Windows does not allow it.
    public bool Start()
    {
        if (IsRunning) return true;
        if (_session != 0) Stop();                      // what is left of one that was ended from outside
        _stopping = false;
        try
        {
            Control(0, SessionName, StopSession);       // a session left by a Pulse that was ended
            uint error = Begin(SessionName, null, RealTimeMode, out _session);
            if (error != 0) throw new Win32Exception((int)error);

            error = Enable(_session, TrafficProvider, 10, 11, 26, 27, 42, 43, 58, 59);
            if (error != 0) throw new Win32Exception((int)error);

            // Without the lookups traffic is still counted; places are then addresses, not names.
            error = Enable(_session, Lookups, LookupEvent.Id);
            if (error != 0) _log("warn", $"Names of places are not available: error {error}.");

            UpdateOwnAddresses();
            NetworkChange.NetworkAddressChanged += OnAddressesChanged;

            _takenAt = AwakeClock.Milliseconds;
            Listen(SessionName, realTime: true);
            _refused = null;
            _log("info", "Network use is being counted.");
            return true;
        }
        catch (Exception ex) when (ex is Win32Exception or NetworkInformationException)
        {
            // Once for each reason, as the host tries again every minute.
            if (_refused != ex.Message) _log("warn", $"Network use cannot be counted: {ex.Message}");
            _refused = ex.Message;
            Stop();
            return false;
        }
    }

    /// Everything since the last call, with programs and places named.
    public NetworkReading Take()
    {
        long now = AwakeClock.Milliseconds;
        var reading = new NetworkReading { Milliseconds = Math.Max(1, now - _takenAt) };
        _takenAt = now;

        var uses = new Dictionary<(string, string), (long Down, long Up)>();
        foreach (var use in _tally.Take())
        {
            var key = (_processes.Find(use.Process), Place(use.Remote));
            var had = uses.GetValueOrDefault(key);
            uses[key] = (had.Down + use.Down, had.Up + use.Up);
        }
        foreach (var ((app, place), (down, up)) in uses) reading.Uses.Add(new(app, place, down, up));
        return reading;
    }

    /// The whole home network is one place: which computer at home is nobody's question here.
    public const string LocalNetwork = "local";

    private string Place(NetAddress address) =>
        address == NetAddress.None ? "" : address.IsLocalNetwork ? LocalNetwork : _names.Find(address) ?? address.ToString();

    public void Stop()
    {
        if (IsRunning) _log("info", "Network use is no longer counted.");
        _stopping = true;
        NetworkChange.NetworkAddressChanged -= OnAddressesChanged;
        if (_session != 0)
        {
            Control(_session, null, StopSession, out uint lost);
            if (lost > 0) _log("warn", $"{lost} network events were not read in time; that traffic was not counted.");
        }
        _session = 0;
        if (_trace != InvalidTrace) CloseTrace(_trace);
        _trace = InvalidTrace;
        _reader?.Join(3000);        // ends on its own once the session has
        _reader = null;
        if (_self.IsAllocated) _self.Free();
        _tally.Take();
    }

    public void Dispose() => Stop();

    /// Ends a session left behind, without starting one. For the uninstaller and the off switch.
    public static void StopLeftover() => Control(0, SessionName, StopSession);

    private void OnAddressesChanged(object? sender, EventArgs e)
    {
        try { UpdateOwnAddresses(); }
        catch (NetworkInformationException) { }     // between networks; Windows says so again when it settles
    }

    private void UpdateOwnAddresses()
    {
        var own = new HashSet<NetAddress>();
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
            foreach (var address in adapter.GetIPProperties().UnicastAddresses)
                own.Add(NetAddress.From(address.Address));
        _tally.SetOwnAddresses(own);
    }

    // ── Reading events ─────────────────────────────────────────────────────

    /// Opens the session, or a recorded file, and reads it on a thread of its own until it ends.
    internal void Listen(string source, bool realTime)
    {
        if (!_self.IsAllocated) _self = GCHandle.Alloc(this);
        fixed (char* name = source)
        {
            var file = new TraceLogFile
            {
                LogFileName         = realTime ? null : name,
                LoggerName          = realTime ? name : null,
                Mode                = EventRecordMode | (realTime ? RealTimeRead : 0),
                EventRecordCallback = &OnEvent,
                Context             = (void*)GCHandle.ToIntPtr(_self),
            };
            _trace = OpenTraceW(&file);
        }
        if (_trace == InvalidTrace) throw new Win32Exception();

        _reader = new Thread(ReadToEnd) { IsBackground = true, Name = "Pulse network events" };
        _reader.Start(_trace);
    }

    /// Returns only when the session has ended, or the file has been read.
    private void ReadToEnd(object? opened)
    {
        ulong trace = (ulong)opened!;
        uint error = ProcessTrace(&trace, 1, null, null);
        if (_stopping) return;
        if (_session != 0) _log("warn", $"Something else ended the counting of network use (error {error}). It starts again within a minute.");
        else if (error != 0) _log("warn", $"Reading network events ended: error {error}.");
    }

    /// For the tests: waits for a recorded file to be read to its end.
    internal bool WaitForEnd(int milliseconds) => _reader?.Join(milliseconds) ?? true;

    internal void SetOwnAddresses(IReadOnlySet<NetAddress> own) => _tally.SetOwnAddresses(own);

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
    private static void OnEvent(EventRecord* record)
    {
        // Called by Windows, so nothing may escape: an exception here would end the process.
        try
        {
            if (GCHandle.FromIntPtr((nint)record->Context).Target is not NetworkWatcher watcher) return;
            var data = new ReadOnlySpan<byte>(record->UserData, record->UserDataLength);

            if (record->Provider == watcher.TrafficProvider)
            {
                if (NetworkEvent.TryRead(record->Id, data, out var e)) watcher._tally.Add(e);
            }
            else if (record->Provider == Lookups && LookupEvent.TryRead(record->Id, data, out var name, out var results))
            {
                watcher._names.Learn(name, results);
            }
        }
        catch
        {
            // One event that could not be read is one event not counted.
        }
    }

    // ── Windows' event tracing ─────────────────────────────────────────────

    internal const uint RealTimeMode = 0x100;
    private const uint RealTimeRead = 0x100, EventRecordMode = 0x1000_0000;
    internal const uint StopSession = 1;
    private const ulong InvalidTrace = ulong.MaxValue;

    internal static uint Begin(string name, string? file, uint mode, out ulong session)
    {
        const int Room = 1024;
        byte* memory = stackalloc byte[sizeof(TraceProperties) + Room * 2];
        Unsafe.InitBlock(memory, 0, (uint)(sizeof(TraceProperties) + Room * 2));
        var p = (TraceProperties*)memory;
        p->Size             = (uint)(sizeof(TraceProperties) + Room * 2);
        p->Flags            = 0x0002_0000;      // a traced session
        p->ClientContext    = 1;                // the performance counter's clock
        p->BufferKilobytes  = 64;
        p->MinimumBuffers   = 4;
        p->MaximumBuffers   = 64;               // 4 MB, for a burst while this process waits its turn
        p->FlushSeconds     = 1;
        p->Mode             = mode;
        p->LoggerNameOffset = (uint)sizeof(TraceProperties);
        if (file != null)
        {
            p->FileNameOffset = (uint)(sizeof(TraceProperties) + Room);
            file.AsSpan().CopyTo(new Span<char>(memory + p->FileNameOffset, Room / 2 - 1));
        }
        ulong handle = 0;
        uint error;
        fixed (char* n = name) error = StartTraceW(&handle, n, p);
        session = handle;
        return error;
    }

    internal static uint Control(ulong session, string? name, uint code) => Control(session, name, code, out _);

    /// Also how many events Windows dropped because nobody read them in time.
    private static uint Control(ulong session, string? name, uint code, out uint lost)
    {
        const int Room = 1024;
        byte* memory = stackalloc byte[sizeof(TraceProperties) + Room * 2];
        Unsafe.InitBlock(memory, 0, (uint)(sizeof(TraceProperties) + Room * 2));
        var p = (TraceProperties*)memory;
        p->Size             = (uint)(sizeof(TraceProperties) + Room * 2);
        p->LoggerNameOffset = (uint)sizeof(TraceProperties);
        p->FileNameOffset   = (uint)(sizeof(TraceProperties) + Room);
        uint error;
        fixed (char* n = name) error = ControlTraceW(session, n, p, code);
        lost = error == 0 ? p->EventsLost + p->RealTimeBuffersLost : 0;
        return error;
    }

    /// Turns a provider on for these events only, so the rest are never made.
    internal static uint Enable(ulong session, Guid provider, params ushort[] events)
    {
        byte* ids = stackalloc byte[4 + 2 * events.Length];
        ids[0] = 1;                                         // these, rather than all but these
        ids[1] = 0;
        *(ushort*)(ids + 2) = (ushort)events.Length;
        for (int i = 0; i < events.Length; i++) ((ushort*)(ids + 4))[i] = events[i];

        var filter = new FilterDescriptor { Data = (ulong)ids, Size = (uint)(4 + 2 * events.Length), Type = 0x8000_0200 };
        var parameters = new EnableParameters { Version = 2, Filters = &filter, FilterCount = 1 };
        uint error = EnableTraceEx2(session, &provider, 1, 4, 0, 0, 0, &parameters);

        // A Windows that does not filter this provider still sends its events; the reader skips the rest.
        return error == 0 ? 0 : EnableTraceEx2(session, &provider, 1, 4, 0, 0, 0, null);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TraceProperties      // EVENT_TRACE_PROPERTIES
    {
        public uint Size, ProviderId; public ulong HistoricalContext; public long TimeStamp; public Guid Guid; public uint ClientContext, Flags;
        public uint BufferKilobytes, MinimumBuffers, MaximumBuffers, MaximumFileSize, Mode, FlushSeconds, EnableFlags; public int AgeLimit;
        public uint NumberOfBuffers, FreeBuffers, EventsLost, BuffersWritten, LogBuffersLost, RealTimeBuffersLost; public nint LoggerThread;
        public uint FileNameOffset, LoggerNameOffset;
    }

    [StructLayout(LayoutKind.Explicit, Size = 448)]
    private struct TraceLogFile         // EVENT_TRACE_LOGFILEW, 64-bit
    {
        [FieldOffset(0)]   public char* LogFileName;
        [FieldOffset(8)]   public char* LoggerName;
        [FieldOffset(28)]  public uint Mode;
        [FieldOffset(424)] public delegate* unmanaged[Stdcall]<EventRecord*, void> EventRecordCallback;
        [FieldOffset(440)] public void* Context;
    }

    [StructLayout(LayoutKind.Explicit, Size = 112)]
    private struct EventRecord          // EVENT_RECORD, 64-bit
    {
        [FieldOffset(24)]  public Guid Provider;
        [FieldOffset(40)]  public ushort Id;
        [FieldOffset(86)]  public ushort UserDataLength;
        [FieldOffset(96)]  public void* UserData;
        [FieldOffset(104)] public void* Context;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FilterDescriptor { public ulong Data; public uint Size, Type; }

    [StructLayout(LayoutKind.Sequential)]
    private struct EnableParameters { public uint Version, Property, ControlFlags; public Guid Source; public FilterDescriptor* Filters; public uint FilterCount; }

    [DllImport("advapi32.dll")] private static extern uint StartTraceW(ulong* session, char* name, TraceProperties* properties);
    [DllImport("advapi32.dll")] private static extern uint ControlTraceW(ulong session, char* name, TraceProperties* properties, uint code);
    [DllImport("advapi32.dll")] private static extern uint EnableTraceEx2(ulong session, Guid* provider, uint code, byte level, ulong any, ulong all, uint timeout, EnableParameters* parameters);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern ulong OpenTraceW(TraceLogFile* file);
    [DllImport("advapi32.dll")] private static extern uint ProcessTrace(ulong* traces, uint count, void* start, void* end);
    [DllImport("advapi32.dll")] private static extern uint CloseTrace(ulong trace);
}
