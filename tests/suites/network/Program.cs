// What the network was used for: reading Windows' events, adding them up, naming places, the line
// from the sensor host, and the history on disk. Everything runs on made-up traffic, so it needs
// no administrator and no connection, and every total is known in advance.

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using Pulse.Models.Network;

class Program
{
    static int _pass, _fail;

    static void Check(string name, bool ok, string detail = "")
    {
        Console.WriteLine($"  {(ok ? "PASS" : "FAIL")}  {name}{(detail.Length > 0 ? "  -> " + detail : "")}");
        if (ok) _pass++; else _fail++;
    }

    static NetAddress Ip(string s) => NetAddress.From(IPAddress.Parse(s));

    // An event exactly as Windows lays it out (wevtutil gp Microsoft-Windows-Kernel-Network /ge):
    // process, size, destination, source, two ports, then fields Pulse does not use.
    static byte[] Raw(uint pid, uint size, string destination, string source)
    {
        var d = IPAddress.Parse(destination).GetAddressBytes(); var s = IPAddress.Parse(source).GetAddressBytes();
        var b = new byte[8 + d.Length * 2 + 4 + 8];
        BinaryPrimitives.WriteUInt32LittleEndian(b, pid); BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(4), size);
        d.CopyTo(b, 8); s.CopyTo(b, 8 + d.Length);
        return b;
    }

    static int Main()
    {
        Console.WriteLine("Network use\n");
        Events(); Addresses(); Tally(); Names(); Where(); Graph(); Limits(); Apps(); Past(); FirstTime(); Line(); History(); Damage(); Tidy(); Summary(); Table(); Texts(); Cost();
        Console.WriteLine($"\n{_pass} passed, {_fail} failed");
        return _fail == 0 ? 0 : 1;
    }

    static void Events()
    {
        Console.WriteLine("Windows' events:");
        bool ok = NetworkEvent.TryRead(11, Raw(42, 1500, "93.184.216.34", "192.168.1.5"), out var e);
        Check("a TCP receive is read", ok && e.Process == 42 && e.Bytes == 1500 && e.Received && e.Destination == Ip("93.184.216.34") && e.Source == Ip("192.168.1.5"));
        ok = NetworkEvent.TryRead(58, Raw(7, 900, "2606:2800:220:1::1", "fe80::1"), out e);
        Check("a UDP send over IPv6 is read", ok && !e.Received && e.Destination == Ip("2606:2800:220:1::1") && e.Source == Ip("fe80::1"));
        Check("both protocols, both versions, both ways", new[] { 10, 11, 26, 27 , 42, 43, 58, 59 }.All(id =>
            NetworkEvent.TryRead(id, id is 26 or 27 or 58 or 59 ? Raw(1, 1, "::2", "::3") : Raw(1, 1, "1.1.1.1", "2.2.2.2"), out _)));
        Check("bytes Windows copies after counting them are not counted twice", !NetworkEvent.TryRead(18, Raw(1, 1, "1.1.1.1", "2.2.2.2"), out _) && !NetworkEvent.TryRead(34, Raw(1, 1, "::2", "::3"), out _));
        Check("connecting and closing carry no data", new[] { 12, 13, 14, 15, 16, 17, 28, 29, 30, 31, 32, 49 }.All(id => !NetworkEvent.TryRead(id, new byte[64], out _)));
        Check("a cut short event is refused, at every length", Enumerable.Range(0, 20).All(n => !NetworkEvent.TryRead(10, new byte[n], out _)) && Enumerable.Range(0, 44).All(n => !NetworkEvent.TryRead(26, new byte[n], out _)));
    }

    static void Addresses()
    {
        Console.WriteLine("\nAddresses:");
        Check("IPv4 inside IPv6 is the same place", Ip("::ffff:8.8.8.8") == Ip("8.8.8.8") && Ip("8.8.8.8").ToString() == "8.8.8.8");
        Check("an IPv6 address survives the trip", Ip("2a00:1450:4009:81f::200e").ToString() == "2a00:1450:4009:81f::200e");
        Check("this PC itself", new[] { "127.0.0.1", "127.9.9.9", "::1", "0.0.0.0", "::" }.All(a => Ip(a).IsOwnPc) && !Ip("128.0.0.1").IsOwnPc && !Ip("::2").IsOwnPc);
        Check("the home network", new[] { "10.0.0.1", "172.16.0.1", "172.31.255.1", "192.168.1.1", "169.254.1.1", "224.0.0.251", "255.255.255.255", "fe80::1", "febf::1", "fd12::1", "ff02::fb" }.All(a => Ip(a).IsLocalNetwork));
        Check("and what is not", new[] { "9.255.255.255", "11.0.0.1", "172.15.0.1", "172.32.0.1", "192.167.1.1", "192.169.1.1", "223.255.255.255", "2606:4700::1111", "fec0::1" }.All(a => !Ip(a).IsLocalNetwork));

        var own = new HashSet<NetAddress> { Ip("192.168.1.5") };
        NetworkEvent E(string d, string s) => new(1, 1, true, Ip(d), Ip(s));
        Check("the far end is found whichever field it is in", E("8.8.8.8", "192.168.1.5").Remote(own) == Ip("8.8.8.8") && E("192.168.1.5", "8.8.8.8").Remote(own) == Ip("8.8.8.8"));
        Check("and before this PC's new address is known", E("192.168.7.9", "8.8.8.8").Remote(own) == Ip("8.8.8.8") && E("8.8.8.8", "192.168.7.9").Remote(own) == Ip("8.8.8.8"));
        Check("another computer at home is a far end too", E("192.168.1.5", "192.168.1.20").Remote(own) == Ip("192.168.1.20"));
        Check("this PC to its own address never left it", E("192.168.1.5", "192.168.1.5").Remote(own).IsOwnPc);
    }

    static void Tally()
    {
        Console.WriteLine("\nAdding up:");
        var t = new NetworkTally(); t.SetOwnAddresses(new HashSet<NetAddress> { Ip("192.168.1.5") });
        void Add(uint pid, uint n, bool down, string far) => t.Add(new NetworkEvent(pid, n, down, Ip(far), Ip("192.168.1.5")));
        Add(1, 1000, true, "8.8.8.8"); Add(1, 500, true, "8.8.8.8"); Add(1, 40, false, "8.8.8.8"); Add(2, 7, true, "8.8.8.8"); Add(1, 99, true, "127.0.0.1"); Add(1, 0, true, "9.9.9.9");
        var got = t.Take();
        Check("one row per app and place, down and up apart", got.Count == 2 && got.Contains(new(1, Ip("8.8.8.8"), 1500, 40)) && got.Contains(new(2, Ip("8.8.8.8"), 7, 0)));
        Check("each amount is given once", t.Take().Count == 0);

        for (int i = 0; i < 50_000; i++) Add(3, 10, true, new IPAddress(new byte[] { 50, (byte)(i >> 16), (byte)(i >> 8), (byte)i }).ToString());
        got = t.Take();
        Check("fifty thousand places do not become fifty thousand rows", got.Count <= NetworkTally.MaxEntries + 1, $"{got.Count} rows");
        Check("and not a byte of them is lost", got.Sum(u => u.Down) == 500_000, $"{got.Sum(u => u.Down)}");
        Add(3, 5, true, "8.8.4.4");
        Check("and the next reading starts clean", t.Take() is [{ Down: 5 }]);

        void Heard(uint pid, string group, string sender) { t.Add(new NetworkEvent(pid, 100, true, Ip(group), Ip(sender))); }
        for (int i = 0; i < 3; i++) foreach (uint pid in new uint[] { 4, 5, 6 }) Heard(pid, "239.255.255.250", "192.168.1.20");
        got = t.Take();
        Check("an announcement three programs listen to arrived once", got is [{ Process: 4, Down: 300 }], string.Join("; ", got));
        Heard(5, "224.0.0.251", "192.168.1.20"); Heard(5, "ff02::fb", "fe80::20"); Heard(6, "ff02::fb", "fe80::20"); Heard(5, "224.0.0.251", "192.168.1.21");
        Check("each group and each sender is its own", t.Take().Sum(u => u.Down) == 300);
        Heard(5, "224.0.0.251", "192.168.1.5"); t.Add(new NetworkEvent(5, 100, true, Ip("192.168.1.5"), Ip("224.0.0.251")));
        Check("this PC's own announcement coming back did not arrive", t.Take().Count == 0);
        t.Add(new NetworkEvent(5, 100, false, Ip("224.0.0.251"), Ip("192.168.1.5")));
        Check("but sending it counts", t.Take() is [{ Up: 100 }]);

        // Two threads: traffic never waits for a reading, and a reading never loses any.
        long taken = 0; var stop = false;
        var taker = new System.Threading.Thread(() => { while (!stop) taken += t.Take().Sum(u => u.Down); });
        taker.Start();
        for (int i = 0; i < 400_000; i++) Add((uint)(i % 5), 3, true, "8.8.8.8");
        stop = true; taker.Join(); taken += t.Take().Sum(u => u.Down);
        Check("counting and reading at the same time loses nothing", taken == 1_200_000, $"{taken}");
    }

    static void Names()
    {
        Console.WriteLine("\nPlaces:");
        Check("a service's many names are one site", PlaceNames.Site("r3---sn-4g5e6nls.googlevideo.com") == "googlevideo.com" && PlaceNames.Site("WWW.Example.COM.") == "example.com");
        Check("country endings stay whole", PlaceNames.Site("news.bbc.co.uk") == "bbc.co.uk" && PlaceNames.Site("a.b.gov.lk") == "b.gov.lk" && PlaceNames.Site("bbc.co.uk") == "bbc.co.uk");
        Check("but a short name under a country is a name", PlaceNames.Site("www.t.co") == "t.co" && PlaceNames.Site("a.example.de") == "example.de" && PlaceNames.Site("x.com.example.com") == "example.com");
        Check("a name at home is kept", PlaceNames.Site("printer") == "printer");
        Check("what is not a name is refused", new[] { "", ".", "a..b", "a b.com", "a;b", new string('a', 300) }.All(n => PlaceNames.Site(n) == ""));

        var names = new PlaceNames();
        names.Learn("www.example.com", "type:  5 example.map.fastly.net;93.184.216.34;::ffff:93.184.216.35;2606:2800::1;");
        Check("every address in an answer gets the name asked for", new[] { "93.184.216.34", "93.184.216.35", "2606:2800::1" }.All(a => names.Find(Ip(a)) == "example.com"));
        names.Learn("ads.example.net", "0.0.0.0;"); names.Learn("local.test", "127.0.0.1;");
        Check("a blocked site's fake answer names nothing", names.Find(Ip("0.0.0.0")) is null && names.Find(Ip("127.0.0.1")) is null);
        names.Learn("8.8.8.8", "8.8.8.8;"); names.Learn(null, null); names.Learn("x.com", "garbage;;type: 5;:::;");
        Check("nonsense is ignored", names.Find(Ip("8.8.8.8")) is null && names.Count == 3, $"{names.Count}");
        names.Learn("other.org", "93.184.216.34");
        Check("the latest answer wins", names.Find(Ip("93.184.216.34")) == "other.org");

        for (int i = 0; i < 30_000; i++) names.Learn($"host.site{i}.com", new IPAddress(new byte[] { 60, (byte)(i >> 16), (byte)(i >> 8), (byte)i }).ToString());
        Check("the list has a limit, and keeps the newest", names.Count <= PlaceNames.MaxNames && names.Find(Ip("60.0.117.47")) == "site29999.com", $"{names.Count}");
    }

    static void Line()
    {
        Console.WriteLine("\nThe line from the sensor host:");
        var r = new NetworkReading { Milliseconds = 2003, Uses = { new(@"C:\Program Files\A\a.exe", "example.com", 5000, 12), new(@"C:\Program Files\A\a.exe", "", 1, 2), new("Система", "пример.рф", 3, 4) } };
        var line = NetworkLine.Write(r);
        var back = NetworkLine.TryRead(line!.TrimEnd('\n'));
        Check("it comes back exactly", back!.Milliseconds == 2003 && back.Uses.SequenceEqual(r.Uses));
        Check("one line, plain characters", line.Count(c => c == '\n') == 1 && line.All(c => c < 128));
        Check("other lines are not it", NetworkLine.TryRead("{\"v\":1}") is null && NetworkLine.TryRead(null) is null && NetworkLine.TryRead("#pulse-sensor-tree {}") is null);
        Check("cut short anywhere, it is refused and never throws", Enumerable.Range(0, line.Length - 2).All(n => NetworkLine.TryRead(line[..n]) is null or { Uses.Count: 0 }));
        Check("rows pointing nowhere are dropped", NetworkLine.TryRead(NetworkLine.Prefix + "{\"ms\":1,\"a\":[\"x\"],\"p\":[\"y\"],\"u\":[[0,0,1,1],[5,0,1,1],[0,-1,1,1],[0,0,-5,1],[0],null]}")!.Uses.Count == 1);

        Check("\"not allowed to count\" is not the same as \"nothing was used\"", NetworkLine.TryRead(NetworkLine.Write(NetworkReading.NotCounted)) is { IsCounted: false } && back.IsCounted);

        var many = new NetworkReading { Milliseconds = 1, Uses = Enumerable.Range(0, 3000).Select(i => new NetworkUse(i % 2 == 0 ? "a" : "b", $"p{i}", i, 1)).ToList() };
        back = NetworkLine.TryRead(NetworkLine.Write(many));
        Check("a crowded reading is folded, with nothing lost", back!.Uses.Count <= NetworkLine.MaxRows + 2 && back.Uses.Sum(u => u.Down) == many.Uses.Sum(u => u.Down) && back.Uses.Sum(u => u.Up) == 3000, $"{back.Uses.Count} rows, {NetworkLine.Write(many)!.Length / 1024} KB");
        Check("each app's small places stay its own", back.Uses.Where(u => u.App == "a").Sum(u => u.Down) == many.Uses.Where(u => u.App == "a").Sum(u => u.Down));
    }

    static string Folder() { var f = Path.Combine(Path.GetTempPath(), "pulse-network-" + Guid.NewGuid().ToString("N")[..8]); return f; }
    static NetworkReading Reading(params NetworkUse[] uses) => new() { Milliseconds = 1000, Uses = uses.ToList() };

    static void History()
    {
        Console.WriteLine("\nHistory:");
        var folder = Folder();
        try
        {
            var day = new DateOnly(2026, 12, 16); DateTime At(int h, int m, int s = 0) => day.ToDateTime(new TimeOnly(h, m, s));
            var h = new NetworkHistory(folder);
            h.Add(Reading(new NetworkUse("a", "x.com", 100, 1)), At(9, 30, 1));
            h.Add(Reading(new NetworkUse("a", "x.com", 50, 2), new NetworkUse("b", "y.com", 7, 7)), At(9, 30, 40));
            Check("the minute being counted is already there", h.Read(day).Sum(u => u.Down) == 157 && h.Days().SequenceEqual(new[] { day }));
            Check("and nothing is written for it yet", !Directory.Exists(folder) || !Directory.EnumerateFiles(folder).Any());
            h.Add(Reading(), At(9, 31));
            Check("the next minute writes it, even with no traffic", File.Exists(Path.Combine(folder, "2026-12-16.txt")) && h.Read(day).Count == 2);
            var size = new FileInfo(Path.Combine(folder, "2026-12-16.txt")).Length;
            for (int i = 32; i < 60; i++) h.Add(Reading(), At(9, i));
            Check("quiet minutes write nothing", new FileInfo(Path.Combine(folder, "2026-12-16.txt")).Length == size);

            h.Add(Reading(new NetworkUse("a", "x.com", 5, 5)), At(23, 59, 58));
            h.Add(Reading(new NetworkUse("a", "x.com", 6, 6)), At(23, 59, 59).AddSeconds(2));
            var next = day.AddDays(1);
            Check("midnight starts a new day", h.Read(day).Single(u => u.Minute == 1439).Down == 5 && h.Read(next).Single().Minute == 0 && h.Days().Count == 2);
            h.Flush();

            var again = new NetworkHistory(folder);
            Check("a restart finds it all", again.Read(day).Sum(u => u.Down) == 162 && again.Read(next).Sum(u => u.Down) == 6);
            again.Add(Reading(new NetworkUse("c", "x.com", 1000, 0), new NetworkUse("a", "z.com", 2000, 0)), next.ToDateTime(new TimeOnly(0, 1)));
            again.Flush();
            var all = new NetworkHistory(folder).Read(next);
            Check("and adds to the same day with the right names", all.Contains(new(1, "c", "x.com", 1000, 0)) && all.Contains(new(1, "a", "z.com", 2000, 0)) && all.Contains(new(0, "a", "x.com", 6, 6)));

            var crowd = new DateOnly(2026, 12, 20); var c = new NetworkHistory(folder);
            c.Add(Reading(Enumerable.Range(0, 500).Select(i => new NetworkUse("torrent", $"10{i}", 10, 1)).ToArray()), crowd.ToDateTime(new TimeOnly(1, 0))); c.Flush();
            Check("a minute with five hundred places keeps the largest and the rest as one", c.Read(crowd).Count == NetworkHistory.PlacesPerMinute + 1 && c.Read(crowd).Sum(u => u.Down) == 5000);

            again.Clear();
            Check("Clear leaves nothing", !Directory.EnumerateFiles(folder).Any() && again.Days().Count == 0);
            again.Add(Reading(new NetworkUse("a", "x.com", 1, 1)), next.ToDateTime(new TimeOnly(0, 2))); again.Flush();
            Check("and recording goes on after it", new NetworkHistory(folder).Read(next) is [{ App: "a", Down: 1 }]);
        }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
    }

    static void Damage()
    {
        Console.WriteLine("\nA damaged file:");
        var folder = Folder(); var day = new DateOnly(2026, 12, 16); var path = Path.Combine(folder, "2026-12-16.txt");
        try
        {
            var h = new NetworkHistory(folder);
            for (int i = 0; i < 5; i++) h.Add(Reading(new NetworkUse($"app{i}", $"place{i}.com", 1000 + i, 10)), day.ToDateTime(new TimeOnly(1, i)));
            h.Flush();
            var whole = File.ReadAllText(path); int bad = 0, worst = 0;
            for (int cut = 0; cut < whole.Length; cut++)
            {
                File.WriteAllText(path, whole[..cut]);
                var r = new NetworkHistory(folder);
                r.Add(Reading(new NetworkUse("after", "after.com", 77, 7)), day.ToDateTime(new TimeOnly(5, 0))); r.Flush();
                var uses = new NetworkHistory(folder).Read(day);
                if (!uses.Contains(new(300, "after", "after.com", 77, 7))) bad++;
                // Every other row must be one that was really recorded, never a number cut short.
                if (uses.Any(u => u.App != "after" && !(u.Minute >= 60 && u.Down == 1000 + (u.Minute - 60) && u.Up == 10 && u.App == $"app{u.Minute - 60}"))) worst++;
            }
            Check("cut off at any byte, recording goes on", bad == 0, $"{whole.Length} places to cut, {bad} failed");
            Check("and a number cut short is never read as a smaller one", worst == 0, $"{worst}");

            File.WriteAllText(path, "pulse-network 1\na x\np y\nm 10 0,0,5,5 9,9,1,1 0,0,x,1 0,0\nm 9999 0,0,1,1\nm\nhello\nm 11 0,0,6,6\n");
            Check("lines that make no sense are skipped", new NetworkHistory(folder).Read(day).Select(u => u.Down).SequenceEqual(new long[] { 5, 6 }));

            using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                h = new NetworkHistory(folder);
                h.Add(Reading(new NetworkUse("a", "b", 1, 1)), day.ToDateTime(new TimeOnly(2, 0))); h.Add(Reading(), day.ToDateTime(new TimeOnly(2, 1)));
                Check("a file that cannot be written is said, not hidden", h.Problem is not null);
            }
            h.Add(Reading(), day.ToDateTime(new TimeOnly(2, 2)));
            Check("and the amount is written once it can be", h.Problem is null && new NetworkHistory(folder).Read(day).Any(u => u is { App: "a", Down: 1 }));
        }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
    }

    static void Tidy()
    {
        Console.WriteLine("\nKeeping it small:");
        var folder = Folder(); var today = new DateOnly(2026, 12, 16);
        try
        {
            // A busy day: 16 hours in use, 12 apps, 5 places each, every minute.
            var old = today.AddDays(-30); var h = new NetworkHistory(folder); var rnd = new Random(1);
            for (int m = 0; m < 960; m++)
                h.Add(Reading(Enumerable.Range(0, 60).Select(i => new NetworkUse($@"C:\Program Files\Company {i % 12}\Application\app{i % 12}.exe", $"place{rnd.Next(300)}.example.com", rnd.Next(1, 5_000_000), rnd.Next(1, 90_000))).ToArray()), old.ToDateTime(new TimeOnly(7, 0)).AddMinutes(m));
            h.Flush();
            var path = Path.Combine(folder, old.ToString("yyyy-MM-dd") + ".txt");
            long before = new FileInfo(path).Length, down = h.Read(old).Sum(u => u.Down), up = h.Read(old).Sum(u => u.Up);
            h.Add(Reading(new NetworkUse("a", "b", 1, 1)), today.ToDateTime(new TimeOnly(8, 0))); h.Flush();
            foreach (var d in new[] { 90, 91, 200 }) File.WriteAllText(Path.Combine(folder, today.AddDays(-d).ToString("yyyy-MM-dd") + ".txt"), "pulse-network 1\na x\np y\nm 1 0,0,1,1\n");
            File.WriteAllText(Path.Combine(folder, "notes.txt"), "not ours");

            h.Tidy(today);
            long after = new FileInfo(path).Length;
            Check("an older day is kept by the hour", h.Read(old).All(u => u.Minute % 60 == 0) && after < before, $"{before / 1024} KB to {after / 1024} KB for a very busy day");
            Check("with every byte still counted", h.Read(old).Sum(u => u.Down) == down && h.Read(old).Sum(u => u.Up) == up);
            var stamp = File.GetLastWriteTimeUtc(path); h.Tidy(today);
            Check("and is not rewritten again", File.GetLastWriteTimeUtc(path) == stamp);
            Check("today stays by the minute", h.Read(today).Single().Minute == 480);
            Check("today and the ninety days before it are kept, and no more", File.Exists(Path.Combine(folder, "2026-09-17.txt")) && !File.Exists(Path.Combine(folder, "2026-09-16.txt")) && h.Days().Count == 3, string.Join(" ", h.Days()));
            Check("a file that is not Pulse's is left alone", File.Exists(Path.Combine(folder, "notes.txt")));
            h.KeepDays = 7; h.Tidy(today);
            Check("a shorter time takes effect", h.Days().SequenceEqual(new[] { today }));
        }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
    }

    static void Summary()
    {
        Console.WriteLine("\nWhat the page shows:");
        var today = new DateOnly(2026, 12, 16); var yesterday = today.AddDays(-1);
        var days = new[]
        {
            (yesterday, new List<MinuteUse> { new(23 * 60 + 59, "a", "x.com", 1000, 100) }),
            (today, new List<MinuteUse> { new(0, "a", "x.com", 10, 1), new(59, "A", "y.com", 20, 2), new(60, "b", "x.com", 40, 4), new(61, "b", "", 9000, 0), new(1439, "c", "z.com", 80, 8) }),
        };
        var midnight = today.ToDateTime(TimeOnly.MinValue); var hour = TimeSpan.FromHours(1);
        var s = NetworkSummary.Of(days, midnight, hour, 24);
        Check("only the time asked for is counted", s.Down == 9150 && s.Up == 15);
        Check("each amount is in its own bar, first and last minute too", s.Bars.Count == 24 && s.Bars[0] == (30, 3) && s.Bars[1] == (9040, 4) && s.Bars[23] == (80, 8) && s.Bars.Sum(b => b.Down) == s.Down);
        Check("apps largest first, one app however its path is written", s.Apps.Select(a => a.Name.ToLower()).SequenceEqual(new[] { "b", "c", "a" }) && s.Apps[2].Down == 30);
        Check("everywhere else goes last, however large", s.Places[^1].Name == "" && s.Places[^1].Down == 9000 && s.Places[0].Name == "z.com");

        var one = NetworkSummary.Of(days, midnight, hour, 24, app: "B");
        Check("one app: its places, its amounts, and still every app to choose from", one.Down == 9040 && one.Places.Count == 2 && one.Apps.Count == 3);
        one = NetworkSummary.Of(days, midnight, hour, 24, place: "x.com");
        Check("one place: the apps that used it, and still every place", one.Down == 50 && one.Apps.Count == 2 && one.Places.Count == 4);
        one = NetworkSummary.Of(days, midnight, hour, 24, app: "a", place: "x.com");
        Check("both: only where they meet", one.Down == 10 && one.Apps.Single(a => a.Name == "a").Down == 10 && one.Places.Single(p => p.Name == "x.com").Down == 10);
        var week = NetworkSummary.Of(days, midnight.AddDays(-6), TimeSpan.FromHours(6), 28);
        Check("a week reaches back over midnight", week.Down == 10150 && week.Bars[23] == (1000, 100) && week.Bars[24] == (9070, 7));
        string K(string f) => NetworkSummary.AppKey(f);
        Check("an app that updated itself is still one app", K(@"C:\Apps\Discord\app-1.0.9163\Discord.exe") == @"C:\Apps\Discord\Discord.exe" && K(@"C:\P\WindowsApps\Spotify_1.2.3.0_x64__z\Spotify.exe") == K(@"C:\P\WindowsApps\Spotify_1.9.0.0_x64__z\Spotify.exe") && K(@"C:\P\Edge\130.0.1.2\msedge.exe") == @"C:\P\Edge\msedge.exe");
        Check("and two apps stay two", K(@"C:\Python311\python.exe") != K(@"C:\Python313\python.exe") && K(@"C:\Games\Portal 2\a.exe") == @"C:\Games\Portal 2\a.exe");
        var versions = NetworkSummary.Of(new[] { (today, new List<MinuteUse> { new(1, @"C:\D\app-1.0\d.exe", "x", 1, 0), new(2, @"C:\D\app-1.1\d.exe", "x", 2, 0) }) }, midnight, hour, 24);
        Check("shown once, with the file it is now", versions.Apps is [{ Down: 3, File: @"C:\D\app-1.1\d.exe" }]);
        Check("nothing recorded is zeros, not a failure", NetworkSummary.Of(Array.Empty<(DateOnly, List<MinuteUse>)>(), midnight, hour, 24) is { Down: 0, Apps.Count: 0, Bars.Count: 24 });
    }

    static unsafe void Where()
    {
        Console.WriteLine("\nCountries:");
        Check("a place is its name, with its country where that is known", PlaceKey.Of("x.com", "US") == "x.com\tUS" && PlaceKey.Of("x.com", "") == "x.com"
            && PlaceKey.Name("x.com\tUS") == "x.com" && PlaceKey.Country("x.com\tUS") == "US" && PlaceKey.Name("x.com") == "x.com" && PlaceKey.Country("x.com") == "");

        var table = Countries.Table;
        Check("the table is in Pulse", table is not null && table.Month.Length == 6, table?.Month ?? "missing");
        if (table is null) return;
        string Of(string address) => table.Find(Ip(address));
        var known = new[] { ("8.8.8.8", "US"), ("133.11.0.1", "JP"), ("193.99.144.80", "DE"), ("2001:200::1", "JP") };
        Check("addresses that have been one country's for decades", known.All(k => Of(k.Item1) == k.Item2), string.Join(" ", known.Select(k => Of(k.Item1))));
        Check("the home network and this PC are in none", Of("192.168.1.1") == "" && Of("10.0.0.1") == "" && Of("fe80::1") == "" && Of("127.0.0.1") == "" && Of("239.255.255.250") == "");
        Check("nobody's addresses, the first and the last there are, are in none", Of("0.0.0.1") == "" && Of("255.255.255.254") == "" && Of("::2") == "" && Of("4000::1") == "",
            $"'{Of("0.0.0.1")}' '{Of("255.255.255.254")}' '{Of("::2")}' '{Of("4000::1")}'");

        using var whole = (UnmanagedMemoryStream)typeof(Countries).Assembly.GetManifestResourceStream("Pulse.Network.countries.bin")!;
        Check("a table cut short is not used", Countries.Open(new UnmanagedMemoryStream(whole.PositionPointer, whole.Length - 1)) is null && Countries.Open(new UnmanagedMemoryStream(whole.PositionPointer, 20)) is null);

        var clock = Stopwatch.StartNew(); var address = Ip("2001:4860:4860::8888");
        for (int i = 0; i < 100_000; i++) table.Find(address);
        Check("finding one costs next to nothing", clock.Elapsed.TotalMilliseconds < 1000, $"{clock.Elapsed.TotalMilliseconds * 10:F0} ns");

        // Folding keeps the country when it drops the name, and a program that talks to the whole
        // world does not grow a row for each of it.
        var uses = Enumerable.Range(0, 50).Select(i => new NetworkUse("a", PlaceKey.Of($"s{i}.com", i % 2 == 0 ? "US" : "DE"), 100 - i, 1)).ToList();
        var few = NetworkLine.Fold(uses, 10);
        Check("folded places keep their country", few.Count == 12 && few.Count(u => PlaceKey.Name(u.Place) == "") == 2 && few.Where(u => PlaceKey.Country(u.Place) == "DE").Sum(u => u.Down) == uses.Where(u => PlaceKey.Country(u.Place) == "DE").Sum(u => u.Down));
        uses = Enumerable.Range(0, 400).Select(i => new NetworkUse("a", PlaceKey.Of($"s{i}", $"{(char)('A' + i % 20)}{(char)('A' + i / 20)}"), 1000 - i, 1)).ToList();
        few = NetworkLine.Fold(uses, 10);
        Check("but not all of them", few.Count == 10 + NetworkLine.FoldedCountries + 1 && few.Sum(u => u.Down) == uses.Sum(u => u.Down), $"{few.Count} rows");

        var day = new DateOnly(2026, 12, 16); var midnight = day.ToDateTime(TimeOnly.MinValue);
        var days = new[] { (day, new List<MinuteUse> { new(1, "a", "x.com\tUS", 10, 0), new(2, "a", "x.com\tDE", 30, 0), new(3, "b", "y.com\tUS", 50, 0), new(4, "b", "local", 5, 0), new(5, "b", "old.com", 900, 0) }) };
        var s = NetworkSummary.Of(days, midnight, TimeSpan.FromDays(1), 1);
        Check("a site in two countries is one place, shown in the larger", s.Places.Single(p => p.Name == "x.com") is { Down: 40, Country: "DE" } && s.Places.Count == 4);
        Check("countries largest first, the home network its own, and not known last", string.Join(" ", s.Countries.Select(c => $"{c.Name}:{c.Down}")) == "US:60 DE:30 local:5 :900", string.Join(" ", s.Countries.Select(c => $"{c.Name}:{c.Down}")));
        s = NetworkSummary.Of(days, midnight, TimeSpan.FromDays(1), 1, country: "US");
        Check("one country: its apps, its places, its amount, and still every country", s.Down == 60 && s.Apps.Count == 2 && s.Places.Count == 2 && s.Places.Single(p => p.Name == "x.com").Down == 10 && s.Countries.Count == 4);
        s = NetworkSummary.Of(days, midnight, TimeSpan.FromDays(1), 1, place: "x.com");
        Check("one place: the countries it is in", s.Down == 40 && s.Countries.Count == 2 && s.Places.Count == 4);
    }

    static void Graph()
    {
        Console.WriteLine("\nThe graph:");
        (TimeSpan, int) Fit(double hours, bool byHour = false) => NetworkScale.Fit(TimeSpan.FromHours(hours), byHour);
        Check("a stretch is cut into the finest round bars that fit", Fit(1) == (TimeSpan.FromMinutes(1), 60) && Fit(2.5) == (TimeSpan.FromMinutes(5), 30) && Fit(24) == (TimeSpan.FromMinutes(30), 48) && Fit(0.5) == (TimeSpan.FromMinutes(1), 30));
        Check("never finer than it was kept", Fit(6, byHour: true) == (TimeSpan.FromHours(1), 6) && Fit(1, byHour: true) == (TimeSpan.FromHours(1), 1));
        bool exact = true;
        foreach (var byHour in new[] { false, true })
            for (int halves = 2; halves <= 2 * 24 * 371; halves += byHour ? 2 : 1)
            {
                var length = TimeSpan.FromMinutes(30 * halves); var (step, bars) = NetworkScale.Fit(length, byHour);
                if (length <= TimeSpan.FromDays(14) && bars < 1 || step * bars != length) exact = false;
            }
        Check("the bars always fill it exactly", exact);

        double K = 1024, M = K * K;
        Check("the scale ends on a round amount", NetworkScale.Top(3 * M, 1024) == 3 * M && NetworkScale.Top(43 * M, 1024) == 60 * M && NetworkScale.Top(4 * M, 1024) == 4 * M && NetworkScale.Top(900 * K, 1024) == M && NetworkScale.Top(35.5 * M, 1024) == 40 * M && NetworkScale.Top(7_300_000, 1000) == 8_000_000 && NetworkScale.Top(K, 1024) == K);
        bool enough = true;
        for (double v = 1; v < 1e13; v *= 1.37) { var t = NetworkScale.Top(v, 1024); if (t < v || t > v * 2.1 && v > 1) enough = false; }
        Check("above everything drawn, and never mostly empty", enough);

        var day = new DateOnly(2026, 12, 16); var midnight = day.ToDateTime(TimeOnly.MinValue);       // a Wednesday
        var one = new[] { (day, new List<MinuteUse> { new(10, "a", "x.com", 10, 1), new(70, "A", "y.com", 20, 2), new(70, "b", "x.com", 40, 4) }) };
        var s = NetworkSummary.Of(one, midnight, TimeSpan.FromHours(1), 24);
        Check("the apps' parts of a bar make up the bar", s.AppBars.Count == 2 && Enumerable.Range(0, 24).All(i => s.AppBars.Sum(a => a.Value[i]) == s.Bars[i].Down + s.Bars[i].Up) && s.AppBars["a"][1] == 22);

        var rows = NetworkScale.Hours(one, day.AddDays(-6), day, DayOfWeek.Monday);
        Check("a week is a row for each day", rows.Count == 7 && rows[6].Day == day && rows[6].Hours[0] == 11 && rows[6].Hours[1] == 66 && rows[0].Hours.Sum() == 0);
        var month = new[] { (day.AddDays(-14), new List<MinuteUse> { new(0, "a", "x.com", 100, 0) }), (day.AddDays(-7), new List<MinuteUse>()), (day, new List<MinuteUse> { new(5, "a", "x.com", 200, 0), new(5, "b", "x.com", 900, 0) }) };
        rows = NetworkScale.Hours(month, day.AddDays(-29), day, DayOfWeek.Monday, app: "a");
        Check("a month is a usual week, from the first day there is", rows.Count == 7 && rows[0].Day.DayOfWeek == DayOfWeek.Monday && rows[6].Day.DayOfWeek == DayOfWeek.Sunday && rows[2].Hours[0] == 100, $"{rows[2].Hours[0]}");
    }

    static void Apps()
    {
        Console.WriteLine("\nThe apps to choose from:");
        var store = Path.Combine(Path.GetTempPath(), "pulse-store-" + Guid.NewGuid().ToString("N")[..8], "Maker.App_1.2.3.0_x64__abc");
        Directory.CreateDirectory(store);
        File.WriteAllText(Path.Combine(store, "AppxManifest.xml"), "<Package xmlns='http://schemas.microsoft.com/appx/manifest/foundation/windows10'><Applications><Application Id='Site' StartPage='https://x.com'/><Application Id='App' Executable='bin/App.exe'/></Applications></Package>");
        var found = StartMenu.Apps(new StartMenuEntry[]
        {
            new("Browser (Private)", @"C:\B\browser.exe", "--private", "", ""), new("Browser", @"C:\B\browser.exe", "", "", ""), new("Mail", @"C:\B\browser_proxy.exe", "--app-id=x", "", ""),
            new("IDE 24", @"C:\IDE-24\bin\ide64.exe", "", "", ""), new("IDE 20", @"C:\IDE-20\bin\ide64.exe", "--home x", "", ""), new("Chat", @"C:\U\Chat\Chat.exe", "", "", ""),
            new("Uninstall Chat", @"C:\U\Chat\unins000.exe", "", "", ""), new("Uninstall Call", @"C:\U\Call\uninstall\Installer.exe", "/uninstall", "", ""), new("Manual", @"C:\U\Chat\manual.chm", "", "", ""),
            new("Command Prompt", @"C:\Windows\System32\cmd.exe", "", "", ""), new("Windows Cleaner", @"C:\WindowsCleaner\clean.exe", "", "", ""), new("Website", "", "", "", "https://x.com"),
            new("Store app", "", "", store, "Maker.App_abc!App"), new("Store site", "", "", store, "Maker.App_abc!Site"), new("Gone", "", "", store + "x", "Gone!App"),
        }, @"C:\Windows");
        var names = string.Join(", ", found.Select(a => a.Name));
        Check("every app is there once, by its own name", names == "Browser, Chat, IDE 20, IDE 24, Store app, Windows Cleaner", names);
        Check("a Store app is its program", found.Single(a => a.Name == "Store app").File == Path.Combine(store, "bin", "App.exe"));
        Check("an app that moves with each update is the same one when it goes online", NetworkSummary.AppKey(@"C:\U\Chat\app-1.0.9274\Chat.exe") == NetworkSummary.AppKey(found.Single(a => a.Name == "Chat").File));
        Directory.Delete(Path.GetDirectoryName(store)!, true);
        string Key(string file) => NetworkSummary.AppKey(file);
        const string shop = @"C:\Program Files\WindowsApps\";
        var limit = new NetworkLimit { App = Key(shop + @"Maker.Music_1.2.0.0_x64__abc\MusicStarter.exe"), Bytes = 5 };
        Check("a Store app is the same app whichever of its programs goes online", limit.Counts(Key(shop + @"Maker.Music_1.3.0.0_x64__abc\bin\Music.exe"), "x.com") && !limit.Counts(Key(shop + @"Maker.Mail_1.3.0.0_x64__abc\Mail.exe"), "x.com"));
        Check("any other program is only itself", !NetworkSummary.SameApp(@"C:\Office\Word.exe", @"C:\Office\Mail.exe") && NetworkSummary.SameApp(@"C:\Office\Word.exe", @"c:\office\WORD.EXE"));
    }

    static void Past()
    {
        Console.WriteLine("\nHours from Windows' own record:");
        var day = new DateOnly(2026, 3, 10); var midnight = day.ToDateTime(TimeOnly.MinValue);
        IReadOnlySet<int> Had(DateOnly d) => d == day ? new HashSet<int> { 9, 10 } : new HashSet<int>();
        var missing = PastUse.Missing(midnight.AddHours(7.5), midnight.AddHours(13).AddMinutes(20), Had);
        Check("only whole hours with nothing recorded", string.Join(",", missing.Select(h => h.Hour)) == "8,11,12", string.Join(",", missing.Select(h => h.Hour)));
        Check("none when nothing has passed", PastUse.Missing(midnight.AddHours(8), midnight.AddHours(8), Had).Count == 0);

        var drives = new Dictionary<string, string> { [@"\Device\HarddiskVolume3"] = "C:", [@"\Device\HarddiskVolume30"] = "B:" };
        var known = new[] { @"C:\Program Files\Web\Browser.exe", @"C:\Program Files\WindowsApps\Maker.Music_2.0.0.0_x64__abc\Music.exe" };
        string App(string id) => PastUse.AppOf(id, known, drives, f => f == "Maker.Music_abc" ? @"C:\Program Files\WindowsApps\Maker.Music_2.0.0.0_x64__abc\Starter.exe" : null);
        Check("a program is the one Pulse knows, however it is spelled", App(@"\device\harddiskvolume3\program files\web\browser.exe") == known[0]);
        Check("one it does not know has its drive", App(@"\device\harddiskvolume30\games\g.exe") == @"B:\games\g.exe", App(@"\device\harddiskvolume30\games\g.exe"));
        Check("a Store app is the one Pulse knows", App("Maker.Music_abc") == known[1], App("Maker.Music_abc"));
        Check("one that is gone keeps its name", App("Maker.Gone_xyz") == "Maker.Gone");
        Check("Windows is Windows, and no name is none", App("System") == "System" && App(@"System\IPv6 Control Message") == "System" && App("") == "");

        var folder = Path.Combine(Path.GetTempPath(), "pulse-past-" + Guid.NewGuid().ToString("N")[..8]);
        var history = new NetworkHistory(folder);
        history.Add(new NetworkReading { Milliseconds = 1000, Uses = { new NetworkUse("a.exe", "x.com", 5, 1) } }, midnight.AddHours(9));
        history.AddPast(day, new[] { new MinuteUse(8 * 60, "b.exe", PlaceKey.Past, 70, 7), new MinuteUse(8 * 60, "b.exe", PlaceKey.Past, 30, 3), new MinuteUse(11 * 60, "a.exe", PlaceKey.Past, 9, 9) });
        history.Add(new NetworkReading { Milliseconds = 1000, Uses = { new NetworkUse("c.exe", "y.com", 2, 2) } }, midnight.AddHours(12));
        history.Flush();
        var read = new NetworkHistory(folder).Read(day).OrderBy(u => u.Minute).ToList();
        Check("it goes in among what Pulse counted, names and all",
              string.Join(" ", read.Select(u => $"{u.Minute / 60}:{u.App}/{u.Place}:{u.Down}+{u.Up}")) == "8:b.exe/past:100+10 9:a.exe/x.com:5+1 11:a.exe/past:9+9 12:c.exe/y.com:2+2",
              string.Join(" ", read.Select(u => $"{u.Minute / 60}:{u.App}/{u.Place}:{u.Down}+{u.Up}")));
        Check("and counts towards no limit", !new NetworkLimit { Bytes = 1 }.Counts("b.exe", PlaceKey.Past) && new NetworkLimit { Bytes = 1 }.Counts("b.exe", "x.com"));

        var mark = Path.Combine(folder, "windows.mark");
        Check("no mark yet is the beginning", PastUse.Load(mark) == default);
        PastUse.Save(mark, new(midnight, midnight.AddHours(5)));
        Check("a mark comes back as it was", PastUse.Load(mark) == new PastUse.Mark(midnight, midnight.AddHours(5)));
        Check("and is not taken for a day", new NetworkHistory(folder).Days().Count == 1);
        Directory.Delete(folder, true);
    }

    static void Limits()
    {
        Console.WriteLine("\nData limits:");
        DateOnly D(int y, int m, int d) => new(y, m, d);
        var month = new NetworkLimit { Bytes = 100, Every = LimitEvery.Month, StartDay = 1 };
        Check("a month from the first", month.Stretch(D(2026, 12, 17), DayOfWeek.Monday) == (D(2026, 12, 1), D(2027, 1, 1)) && month.Stretch(D(2026, 12, 1), DayOfWeek.Monday).From == D(2026, 12, 1));
        month.StartDay = 20;
        Check("or from the day the plan renews", month.Stretch(D(2026, 12, 17), DayOfWeek.Monday) == (D(2026, 11, 20), D(2026, 12, 20)) && month.Stretch(D(2026, 12, 20), DayOfWeek.Monday) == (D(2026, 12, 20), D(2027, 1, 20)) && month.Stretch(D(2027, 1, 3), DayOfWeek.Monday).From == D(2026, 12, 20));
        month.StartDay = 31;
        Check("the 31st is a short month's last day", month.Stretch(D(2027, 2, 27), DayOfWeek.Monday) == (D(2027, 1, 31), D(2027, 2, 28)) && month.Stretch(D(2027, 2, 28), DayOfWeek.Monday) == (D(2027, 2, 28), D(2027, 3, 31)) && month.Stretch(D(2028, 2, 29), DayOfWeek.Monday).From == D(2028, 2, 29));
        bool whole = true;
        for (int start = 1; start <= 31; start++)
        {
            month.StartDay = start;
            for (var d = D(2026, 1, 1); d < D(2029, 1, 1); d = d.AddDays(1))
            {
                var (from, next) = month.Stretch(d, DayOfWeek.Monday);
                if (d < from || d >= next || month.Stretch(next, DayOfWeek.Monday).From != next || next.DayNumber - from.DayNumber is < 28 or > 31) whole = false;
            }
        }
        Check("every day of three years is in one month, for every starting day", whole);
        var week = new NetworkLimit { Bytes = 100, Every = LimitEvery.Week };
        Check("a week from the day weeks start here", week.Stretch(D(2026, 12, 17), DayOfWeek.Monday) == (D(2026, 12, 14), D(2026, 12, 21)) && week.Stretch(D(2026, 12, 17), DayOfWeek.Sunday).From == D(2026, 12, 13) && week.Stretch(D(2026, 12, 14), DayOfWeek.Monday).From == D(2026, 12, 14));

        var from1 = D(2026, 12, 1); var from2 = D(2027, 1, 1);
        var l = new NetworkLimit { Bytes = 1000 };
        Check("80 % and all of it are told once each", l.NewsAt(799, from1) == 0 && l.NewsAt(800, from1) == 80 && l.NewsAt(900, from1) == 0 && l.NewsAt(1000, from1) == 100 && l.NewsAt(5000, from1) == 0);
        Check("and again in the next month", l.NewsAt(10, from2) == 0 && l.NewsAt(850, from2) == 80);
        l = new NetworkLimit { Bytes = 1000 };
        Check("straight past both, only the last", l.NewsAt(1200, from1) == 100 && l.NewsAt(1300, from1) == 0);
        l = new NetworkLimit { Bytes = 1000, Tell = false };
        Check("nothing when asked not to", l.NewsAt(1200, from1) == 0);

        l = new NetworkLimit { App = "a", Bytes = 1000, Pause = true };
        Check("paused when reached, not before", !l.ShouldPause(999, from1) && l.ShouldPause(1000, from1));
        l.LetFrom = from1;
        Check("let to continue until it starts again", !l.ShouldPause(5000, from1) && l.ShouldPause(5000, from2));
        Check("never without being asked to, and never everything", !new NetworkLimit { App = "a", Bytes = 1 }.ShouldPause(5, from1) && !new NetworkLimit { Bytes = 1, Pause = true }.ShouldPause(5, from1));
        Check("the home network never counts", !l.Counts("a", "local") && l.Counts("A", "x.com\tUS") && !l.Counts("b", "x.com") && new NetworkLimit().Counts("b", "x.com") && !new NetworkLimit().Counts("b", "local"));
        l = new NetworkLimit { Already = 50, AlreadyFrom = from1 };
        Check("what was used before counts in its own month only", l.AlreadyIn(from1) == 50 && l.AlreadyIn(from2) == 0);

        var begin = new DateTime(2026, 12, 1); var end = new DateTime(2027, 1, 1);
        Check("at the same pace it comes to this", NetworkLimit.Forecast(62, begin, end, begin.AddDays(15.5)) == 124 && NetworkLimit.Forecast(62, begin, end, begin.AddDays(1)) is null);

        var folder = Folder(); var path = Path.Combine(folder, "network", "limits.json");
        try
        {
            NetworkLimit.Save(path, new[] { new NetworkLimit { App = @"C:\x\Ünï.exe", File = @"C:\x\v1.2\Ünï.exe", Bytes = 5L << 30, Every = LimitEvery.Week, Pause = true, LetFrom = from1, StartDay = 7 }, new NetworkLimit { Bytes = 9 } });
            var back = NetworkLimit.Load(path);
            Check("limits come back as they were", back.Count == 2 && back[0].App == @"C:\x\Ünï.exe" && back[0].Bytes == 5L << 30 && back[0].Every == LimitEvery.Week && back[0].Pause && back[0].LetFrom == from1 && back[0].StartDay == 7 && back[1].IsEverything);
            var text = File.ReadAllText(path); bool safe = true;
            for (int i = 0; i < text.Length; i += 3) { File.WriteAllText(path, text[..i]); try { NetworkLimit.Load(path); } catch { safe = false; } }
            File.WriteAllText(path, "[null, {\"Bytes\": 0}, {\"Bytes\": 5, \"App\": null}, {\"Bytes\": 5, \"Every\": 9}, {\"Bytes\": 7}]");
            Check("a damaged file is no limits, never a crash", safe && NetworkLimit.Load(path) is [{ Bytes: 7 }]);
        }
        finally { Directory.Delete(folder, true); }
    }

    static void FirstTime()
    {
        Console.WriteLine("\nAn app's first time:");
        NetworkReading Use(string app, string place = "x.com", long down = 5) => Reading(new NetworkUse(app, place, down, 0));
        var n = new NewApps();
        n.Learn(new[] { new List<MinuteUse> { new(1, @"C:\Apps\Chat\app-1.0.5\Chat.exe", "x.com\tUS", 5, 5), new(2, @"C:\Apps\Local.exe", "local", 5, 5) }, new List<MinuteUse>(), new List<MinuteUse> { new(1, @"C:\Apps\b.exe", "y.com", 1, 1) } });
        Check("the days there are", n.Days == 3);
        Check("an app in the record is known, after an update too", n.In(Use(@"C:\Apps\b.exe")).Count == 0 && n.In(Use(@"c:\apps\chat\app-1.0.9\chat.exe")).Count == 0);
        Check("one that is not is new, and only once", n.In(Use(@"C:\Apps\New.exe")) is [@"C:\Apps\New.exe"] && n.In(Use(@"C:\Apps\New.exe")).Count == 0);
        Check("the home network is not the internet", n.In(Use(@"C:\Apps\Local.exe", "local")).Count == 0 && n.In(Use(@"C:\Apps\Local.exe")).Count == 1);
        Check("Windows, its services and closed programs are no news", n.In(Use("System")).Count == 0 && n.In(Use("")).Count == 0 && n.In(Use(@"C:\Windows\System32\svchost.exe|wuauserv")).Count == 0);
        Check("nor is one that exchanged nothing", n.In(Use(@"C:\Apps\Idle.exe", down: 0)).Count == 0 && n.In(Use(@"C:\Apps\Idle.exe")).Count == 1);
        n.Learn(Array.Empty<List<MinuteUse>>());
        Check("with the history cleared, so are the apps", n.Days == 0 && n.In(Use(@"C:\Apps\b.exe")).Count == 1);
    }

    static void Table()
    {
        Console.WriteLine("\nSaved as a file:");
        var day = new DateOnly(2026, 12, 16);
        var days = new[]
        {
            (day.AddDays(-1), new List<MinuteUse> { new(1439, @"C:\a\a.exe", "x.com", 7, 1) }),
            (day, new List<MinuteUse> { new(61, @"C:\a\a.exe", "x.com", 10, 1), new(62, @"C:\a\a.exe", "x.com", 20, 2), new(62, @"C:\b\b.exe", "\tDE", 40, 4), new(130, @"C:\a\a.exe", "y.com\tUS", 80, 8) }),
        };
        string Save(DateTime from, bool byHour, char separator = ',', Func<string, (string, string)>? app = null, string onlyApp = null, string onlyPlace = null, DateTime? until = null)
        {
            var to = new StringWriter();
            NetworkCsv.Write(to, days, from, until ?? DateTime.MaxValue, byHour, separator, app ?? (f => (Path.GetFileNameWithoutExtension(f), Path.GetFileName(f))), p => p == "" ? "Everywhere else" : p, c => c, onlyApp, onlyPlace);
            return to.ToString();
        }
        var midnight = day.ToDateTime(TimeOnly.MinValue);
        var text = Save(midnight, byHour: false);
        Check("a line for each minute, app and place, from the time asked for",
            text == "Time,App,Program,Place,Country,Received (bytes),Sent (bytes)\r\n2026-12-16 01:01,a,a.exe,x.com,,10,1\r\n2026-12-16 01:02,a,a.exe,x.com,,20,2\r\n2026-12-16 01:02,b,b.exe,Everywhere else,DE,40,4\r\n2026-12-16 02:10,a,a.exe,y.com,US,80,8\r\n", text);
        text = Save(midnight.AddDays(-1), byHour: true);
        Check("or for each hour, a month of them", text.StartsWith("Hour,") && text.Contains("2026-12-15 23:00,a,a.exe,x.com,,7,1\r\n") && text.Contains("2026-12-16 01:00,a,a.exe,x.com,,30,3\r\n"), text);
        Check("and no further than the stretch asked for", Save(midnight, false, until: midnight.AddMinutes(62)).Split("\r\n").Length == 3);
        Check("only the app and place the page is narrowed to", Save(midnight, false, onlyApp: @"c:\A\a.exe", onlyPlace: "y.com").Split("\r\n").Length == 3);
        Check("never a program's folder, which can name a person", !Save(midnight.AddDays(-1), true).Contains('\\'));
        text = Save(midnight, false, ';', _ => ("=HYPERLINK(\"http://x\");1", "+b,c.exe"));
        Check("a name cannot run as a formula or break its line", text.Contains(";\"'=HYPERLINK(\"\"http://x\"\");1\";'+b,c.exe;"), text.Split("\r\n")[1]);
    }

    static void Texts()
    {
        Console.WriteLine("\nNumbers as text:");
        System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
        string A(long n) => NetworkText.Amount(n);
        Check("amounts", A(0) == "0 KB" && A(5) == "1 KB" && A(1536) == "1.50 KB" && A(15 << 20) == "15.0 MB" && A(500 << 20) == "500 MB" && A(5L << 30) == "5.00 GB" && A(3L << 40) == "3.00 TB", A(1536));
        Check("on a scale, no zeros that say nothing", NetworkText.Plain("80.0 MB") == "80 MB" && NetworkText.Plain("1.50 GB") == "1.5 GB" && NetworkText.Plain("100 MB") == "100 MB" && NetworkText.Plain("2.00 Mbps") == "2 Mbps");
        Check("searching: any part, any capitals, accents or not, and every word", NetworkText.Matches("CHROME", "Google Chrome", "chrome.exe") && NetworkText.Matches("espana", "España")
            && NetworkText.Matches("github states", "github.com", "United States") && !NetworkText.Matches("github france", "github.com", "United States") && NetworkText.Matches("  ", "x"));
        Check("never a thousand of one unit", A(1023L << 10) == "1.00 MB" && A(1023L << 20) == "1.00 GB", A(1023L << 10));
        string On(string format, string language) => NetworkText.Day(new DateTime(2026, 12, 18), format, System.Globalization.CultureInfo.GetCultureInfo(language));
        Check("dates as each language writes them", On("d MMM", "en-US") == "18 Dec" && On("d MMM", "de") == "18. Dez" && On("ddd d", "de").EndsWith(" 18.") && On("d MMM", "zh-CN") == "12月18日"
            && On("MMM yyyy", "zh-CN") == "2026年12月" && On("d MMM", "fr") == "18 déc" && On("d MMM", "pt-BR") == "18 dez" && On("d MMM", "es") == "18 dic" && On("d MMM", "ru") == "18 дек" && On("MMM yyyy", "ru") == "дек. 2026",
            string.Join(", ", new[] { "en-US", "de", "fr", "pt-BR", "es", "ru", "zh-CN" }.SelectMany(l => new[] { "d MMM", "ddd d", "MMM yyyy", "dddd d MMM" }.Select(f => On(f, l)))));
        Check("speeds in bytes", NetworkText.Speed(0, false) == "0.00 KB/s" && NetworkText.Speed(1.5 * 1048576, false) == "1.50 MB/s" && NetworkText.Speed(200 * 1024, false) == "200 KB/s");
        Check("and in bits, as internet plans count them", NetworkText.Speed(12_500_000, true) == "100 Mbps" && NetworkText.Speed(1000, true) == "8.00 Kbps");
    }

    static void Cost()
    {
        Console.WriteLine("\nCost:");
        // A full gigabit arrives as some eighty thousand events a second. This is the whole of what
        // Pulse does for each one, measured on forty apps and places.
        var t = new NetworkTally(); t.SetOwnAddresses(new HashSet<NetAddress> { Ip("192.168.1.5") });
        var raw = Enumerable.Range(0, 40).Select(i => Raw((uint)(i % 8), 1460, $"50.1.2.{i}", "192.168.1.5")).ToArray();
        void Run(int n) { for (int i = 0; i < n; i++) if (NetworkEvent.TryRead(11, raw[i % 40], out var e)) t.Add(e); }
        Run(200_000); t.Take();
        long memory = GC.GetAllocatedBytesForCurrentThread(); var clock = Stopwatch.StartNew();
        Run(2_000_000); clock.Stop(); memory = GC.GetAllocatedBytesForCurrentThread() - memory;
        double ns = clock.Elapsed.TotalMilliseconds * 1e6 / 2_000_000;
        Check("an event costs well under a microsecond", ns < 1000, $"{ns:F0} ns each, so {ns * 80_000 / 1e7:F2} % of one core at full gigabit");
        Check("and no memory", memory < 10_000, $"{memory} bytes for two million events");
    }
}
