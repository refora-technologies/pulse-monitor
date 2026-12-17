// The network watcher against Windows' real event tracing, without an administrator and without
// watching anyone's traffic. A program may trace its own events in private, so this one writes
// events laid out exactly as Windows' network provider writes them, has Windows record them, and
// reads the recording back through the code Pulse uses. Every amount is known in advance.

using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using Pulse.Models.Network;
using Pulse.Services;

unsafe class Program
{
    [DllImport("advapi32.dll")] static extern uint EventRegister(Guid* provider, void* callback, void* context, ulong* handle);
    [DllImport("advapi32.dll")] static extern uint EventWrite(ulong handle, Descriptor* descriptor, uint count, EventData* data);
    [StructLayout(LayoutKind.Sequential)] struct Descriptor { public ushort Id; public byte Version, Channel, Level, Opcode; public ushort Task; public ulong Keyword; }
    [StructLayout(LayoutKind.Sequential)] struct EventData { public ulong Pointer; public uint Size, Reserved; }

    static int _pass, _fail;

    static void Check(string name, bool ok, string detail = "")
    {
        Console.WriteLine($"  {(ok ? "PASS" : "FAIL")}  {name}{(detail.Length > 0 ? "  -> " + detail : "")}");
        if (ok) _pass++; else _fail++;
    }

    static void Write(ulong provider, ushort id, byte[] bytes)
    {
        var d = new Descriptor { Id = id, Level = 4, Keyword = 0x10 };
        fixed (byte* p = bytes)
        {
            var data = new EventData { Pointer = (ulong)p, Size = (uint)bytes.Length };
            while (EventWrite(provider, &d, 1, &data) == 8) Thread.Sleep(1);      // the buffers are full for a moment
        }
    }

    static byte[] Traffic(uint pid, uint size, string destination, string source) =>
        [.. BitConverter.GetBytes(pid), .. BitConverter.GetBytes(size), .. IPAddress.Parse(destination).GetAddressBytes(), .. IPAddress.Parse(source).GetAddressBytes(), .. new byte[12]];

    static byte[] Lookup(string name, string results, uint status = 0) =>
        [.. Encoding.Unicode.GetBytes(name + "\0"), .. new byte[12], .. BitConverter.GetBytes(status), .. Encoding.Unicode.GetBytes(results + "\0")];

    static int Main()
    {
        Console.WriteLine("Network watcher\n");
        var file = Path.Combine(Path.GetTempPath(), $"pulse-watcher-{Environment.ProcessId}.etl");
        try { Recording(file); }
        finally { File.Delete(file); }
        Programs();
        Console.WriteLine($"\n{_pass} passed, {_fail} failed");
        return _fail == 0 ? 0 : 1;
    }

    static void Recording(string file)
    {
        Guid traffic = Guid.NewGuid(), lookups = new("1c95126e-7eea-49a9-a3fe-a378b03ddb4d");
        ulong t, l; EventRegister(&traffic, null, null, &t); EventRegister(&lookups, null, null, &l);

        const uint OwnEventsToAFile = 0x800 | 0x20000 | 1;
        uint error = NetworkWatcher.Begin("PulseWatcherTest", file, OwnEventsToAFile, out var session);
        Check("Windows accepts the session as Pulse describes it", error == 0, $"error {error}");
        if (error != 0) return;
        Check("and the list of events wanted", NetworkWatcher.Enable(session, traffic, 10, 11, 26, 27, 42, 43, 58, 59) == 0 && NetworkWatcher.Enable(session, lookups, LookupEvent.Id) == 0);

        uint me = (uint)Environment.ProcessId; const string here = "192.168.1.5";
        Write(l, 3008, Lookup("www.example.com", "type:  5 cdn.example.net;93.184.216.34;"));
        Write(l, 3008, Lookup("failed.example.org", "50.50.50.50;", status: 9003));
        Write(l, 3006, Lookup("other.example.org", "51.51.51.51;"));
        for (int i = 0; i < 2000; i++)
        {
            Write(t, 11, Traffic(me, 1000, "93.184.216.34", here));
            Write(t, 18, Traffic(me, 1000, "93.184.216.34", here));      // Windows copying what already arrived
        }
        Write(t, 42, Traffic(me, 300, "50.50.50.50", here));
        Write(t, 11, Traffic(me, 40, "192.168.1.20", here)); Write(t, 11, Traffic(me, 2, "192.168.1.21", here));
        Write(t, 58, Traffic(4, 77, "2606:4700::1111", "fe80::1"));
        Write(t, 11, Traffic(me, 5000, "127.0.0.1", "127.0.0.1"));
        Write(t, 10, [1, 2, 3]);                                          // not an event at all
        Write(t, 11, Traffic(uint.MaxValue - 3, 9, "60.60.60.60", here)); // a process that is gone
        NetworkWatcher.Control(session, null, NetworkWatcher.StopSession);

        var log = new List<string>();
        using var watcher = new NetworkWatcher((level, text) => log.Add(level + " " + text)) { TrafficProvider = traffic };
        watcher.SetOwnAddresses(new HashSet<NetAddress> { NetAddress.From(IPAddress.Parse(here)) });
        watcher.Listen(file, realTime: false);
        Check("the recording is read to its end", watcher.WaitForEnd(20_000) && log.Count == 0, string.Join("; ", log));
        Check("once the reading has ended it no longer says it is counting", !watcher.IsRunning);

        var uses = watcher.Take().Uses;
        var mine = Environment.ProcessPath!;
        bool Has(string app, string place, long down, long up) => uses.Contains(new(app, place, down, up));
        // Countries move with the list, so what each should be is asked of the table itself.
        string In(string name, string address) => PlaceKey.Of(name, Countries.Table!.Find(NetAddress.From(IPAddress.Parse(address))));
        Check("every byte is there once, under the program and the site", Has(mine, In("example.com", "93.184.216.34"), 2_000_000, 0), string.Join("; ", uses.Select(u => $"{Path.GetFileName(u.App)} {u.Place} {u.Down} {u.Up}")));
        Check("with the country its address is in", uses.Any(u => PlaceKey.Name(u.Place) == "example.com" && PlaceKey.Country(u.Place).Length == 2));
        Check("a failed lookup names nothing", Has(mine, In("50.50.50.50", "50.50.50.50"), 0, 300));
        Check("the home network is one place", Has(mine, NetworkWatcher.LocalNetwork, 42, 0));
        Check("Windows' own traffic is Windows'", Has(ProcessNames.Windows, In("2606:4700::1111", "2606:4700::1111"), 0, 77));
        Check("a closed program's traffic is still counted", Has(ProcessNames.Unknown, In("60.60.60.60", "60.60.60.60"), 9, 0));
        Check("and nothing else is", uses.Count == 5, $"{uses.Count}");
        Check("each amount is given once", watcher.Take().Uses.Count == 0);
    }

    static void Programs()
    {
        Console.WriteLine("\nPrograms:");
        var names = new ProcessNames();
        Check("a program is its file", names.Find((uint)Environment.ProcessId) == Environment.ProcessPath);

        using var child = Process.Start(new ProcessStartInfo("cmd.exe", "/c ping -n 30 127.0.0.1 >nul") { CreateNoWindow = true })!;
        uint id = (uint)child.Id;
        var path = names.Find(id);
        Check("and another one's is found", path.EndsWith("cmd.exe", StringComparison.OrdinalIgnoreCase), path);
        child.Kill(true); child.WaitForExit(); child.Close();
        Thread.Sleep(300);
        Check("its last traffic keeps its name after it closes", names.Find(id) == path, names.Find(id));

        var clock = Stopwatch.StartNew();
        for (int i = 0; i < 1000; i++) names.Find((uint)Environment.ProcessId);
        Check("asking again costs almost nothing", clock.Elapsed.TotalMilliseconds < 200, $"{clock.Elapsed.TotalMilliseconds:F1} us each");
    }
}
