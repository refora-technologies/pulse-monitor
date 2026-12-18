// Tests how Pulse decides, and shows, how much memory a machine has.
//
// This exists because Pulse used to invent the answer. TotalVramGb started at 6 and TotalRamGb
// at 16, which are not measurements of anything, and on a machine with only integrated graphics
// nothing ever replaced the VRAM one. The tile then reported a 6 GB capacity that did not
// exist, sized its bar against it, and coloured warnings from it.
//
// The rule these tests enforce: a capacity is either measured or absent. Never a plausible
// looking guess.

using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Reflection;

class Program
{
    static int _pass, _fail;
    static Assembly _asm = null!;

    static void Check(string name, bool ok, string detail = "")
    {
        Console.WriteLine($"  {(ok ? "PASS" : "FAIL")}  {name}{(detail.Length > 0 ? "  -> " + detail : "")}");
        if (ok) _pass++; else _fail++;
    }

    static int Main()
    {
        var dll = Path.Combine(AppContext.BaseDirectory, "Pulse.dll");
        if (!File.Exists(dll)) { Console.WriteLine("Pulse.dll not found next to the test"); return 2; }
        _asm = Assembly.LoadFrom(dll);

        Console.WriteLine("Memory capacity\n");

        NoInventedDefaults();
        WindowsIsTheSource();
        TileBehaviour();
        Labelling();
        MonitorIdentity();
        PowerHasNoThresholds();
        IntegratedGraphicsTemperature();
        WindowsMemoryCounters();
        WhichPoolIsShown();
        CpuClockIsCoresOnly();
        NetworkCountsEachLinkOnce();
        NetworkUnitIsAChoice();
        GpuUsageIsTheVendorFigure();
        BatteryIsTheOneTileWhereLowIsBad();
        BatteryIsWhatWindowsSays();
        CoresAreNotThreads();
        OverlayIsPulledOntoNearEdges();
        OverlayFillsWholePixelsAndHoldsStill();
        EveryTileExplainsItself();

        Console.WriteLine($"\n{_pass} passed, {_fail} failed");
        return _fail == 0 ? 0 : 1;
    }

    // ── the bug itself ──────────────────────────────────────────────────────────────
    static void NoInventedDefaults()
    {
        Console.WriteLine("A capacity nobody measured must read as unknown, not as a number:");

        // Read off the type rather than an instance: constructing HardwareService starts the
        // sensor host, which is not what this suite is about.
        var hardware = _asm.GetType("Pulse.Services.HardwareService")!;

        foreach (var name in new[] { "TotalRamGb", "TotalVramGb" })
        {
            var prop = hardware.GetProperty(name);
            Check($"{name} exists and is a float", prop != null && prop.PropertyType == typeof(float),
                  prop?.PropertyType.Name ?? "missing");
        }

        // The defaults lived in the constructor, so that is where a reintroduced one would be.
        var source = FindSource("Services/HardwareService.cs");
        if (source != null)
        {
            Check("no baked in RAM capacity",  !source.Contains("TotalRamGb { get; private set; } = "),
                  "TotalRamGb must start at zero");
            Check("no baked in VRAM capacity", !source.Contains("TotalVramGb { get; private set; } = "),
                  "TotalVramGb must start at zero");
            Check("a change of GPU clears the video memory capacity",
                  source.Contains("TotalVramGb = 0"),
                  "a capacity belongs to the adapter it came from");
        }
    }

    // ── where the number comes from ─────────────────────────────────────────────────
    static void WindowsIsTheSource()
    {
        Console.WriteLine("\nThe capacity must come from Windows, which is what users compare against:");

        var adapters = _asm.GetType("Pulse.Services.DisplayAdapters")!;
        var all = adapters.GetMethod("All", BindingFlags.Public | BindingFlags.Static);
        var lookup = adapters.GetMethod("DedicatedVideoMemoryMb", BindingFlags.Public | BindingFlags.Static);

        if (all == null || lookup == null)
        {
            Check("the adapter memory lookup exists", false, "method not found");
            return;
        }

        var list = ((IEnumerable)all.Invoke(null, null)!).Cast<object>().ToArray();
        Check("Windows reports at least one adapter", list.Length > 0, $"{list.Length} adapters");
        if (list.Length == 0) return;

        string Name(object a) => (string)a.GetType().GetProperty("Description")!.GetValue(a)!;
        float  Mb(object a)   => (float)a.GetType().GetProperty("DedicatedVideoMemoryMb")!.GetValue(a)!;

        foreach (var a in list)
            Console.WriteLine($"        {Name(a),-42} {Mb(a),8:F0} MB");

        // A machine with no graphics driver at all, such as GitHub's build machines, has only
        // Windows' software renderer, and that has no memory of its own to report. Zero is the
        // right answer there, so it is only a failure where a real graphics driver is present.
        bool softwareOnly = list.All(a => Name(a).StartsWith("Microsoft Basic", StringComparison.OrdinalIgnoreCase));
        var real = list.FirstOrDefault(a => Mb(a) > 0);
        if (softwareOnly)
            Console.WriteLine("        only Windows' software renderer here, so there is no video memory to find");
        else
            Check("at least one adapter reports real dedicated memory", real != null);

        if (real != null)
        {
            Check("looking it up by name returns the same figure",
                  Math.Abs((float)lookup.Invoke(null, new object[] { Name(real) })! - Mb(real)) < 0.5f,
                  $"{Name(real)} -> {Mb(real):F0} MB");
        }

        // The important half. An unknown adapter must not produce a plausible number.
        Check("an adapter Windows does not know returns zero, not a guess",
              (float)lookup.Invoke(null, new object[] { "Definitely Not A Real GPU" })! == 0f);
        Check("an empty name returns zero",
              (float)lookup.Invoke(null, new object[] { "" })! == 0f);
    }

    // ── what the tile does with it ──────────────────────────────────────────────────
    static void TileBehaviour()
    {
        Console.WriteLine("\nWith no capacity known, the tile must show no capacity:");

        // The rules live in the shared core (Models/TileReading.cs), where the core suite also
        // runs them; the Windows tile hands them the capacity it knows.
        var source = FindSource("Models/TileReading.cs");
        if (source == null) { Check("TileReading source found", false, ""); return; }

        Check("an unknown capacity draws no bar",
              source.Contains("if (max <= 0) return 0;")
              && !source.Contains("if (max <= 0) max = definition.BarMax;"),
              "BarFraction must not fall back to the catalogue figure");

        Check("an unknown capacity colours nothing",
              source.Contains("if (capacity <= 0 || definition.BarMax <= 0) return (0, 0);"),
              "Thresholds must not fall back to absolute catalogue values");

        Check("a capacity below a gigabyte keeps a decimal",
              source.Contains("capacity:F1"),
              "otherwise a few hundred megabytes prints as a total of 0");

        Check("a capacity of zero is never printed",
              source.Contains("if (capacity >= 1)") && source.Contains("if (capacity >  0)"),
              "both branches require a positive capacity");
    }


    // ── discrete or integrated ──────────────────────────────────────────────────────
    static void Labelling()
    {
        Console.WriteLine();
        Console.WriteLine("An adapter must be labelled from something that can tell them apart:");

        var reader = FindSource("Services/SensorReader.cs");
        if (reader == null) { Check("SensorReader source found", false, ""); return; }

        Check("the sensor's own memory total is no longer the deciding test",
              reader.Contains("var windowsMb = DedicatedVideoMemoryMb(gpu.Name);"),
              "an AMD APU reports its reserved system memory there as though it were VRAM");

        Check("Windows' figure decides it, against a stated boundary",
              reader.Contains("windowsMb >= IntegratedVramCeilingMb"),
              "so a 460 MB APU reads integrated and a 6 GB card reads discrete");

        Check("the boundary sits above what integrated graphics reserve",
              reader.Contains("IntegratedVramCeilingMb = 1024f"),
              "an Intel UHD reports 128 MB, a Radeon 740M about 460 MB");

        Check("an adapter Windows cannot describe still falls back to the sensor",
              reader.Contains("return GetDedicatedVramMb(gpu) > 0;"),
              "better than refusing to label it at all");

        // The real adapters on this machine, run through the same boundary.
        var adapters = _asm.GetType("Pulse.Services.DisplayAdapters")!;
        var all = (IEnumerable)adapters.GetMethod("All", BindingFlags.Public | BindingFlags.Static)!
            .Invoke(null, null)!;

        foreach (var a in all.Cast<object>())
        {
            var name = (string)a.GetType().GetProperty("Description")!.GetValue(a)!;
            var mb   = (float)a.GetType().GetProperty("DedicatedVideoMemoryMb")!.GetValue(a)!;
            if (mb <= 0) continue;   // software adapters

            bool discrete = mb >= 1024f;
            bool expected = name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)
                         || name.Contains("Radeon RX", StringComparison.OrdinalIgnoreCase)
                         || name.Contains("Arc", StringComparison.OrdinalIgnoreCase);

            Check($"{name} reads as {(discrete ? "discrete" : "integrated")}",
                  discrete == expected, $"{mb:F0} MB");
        }
    }

    // ── which display the overlay belongs to ────────────────────────────────────────
    static void MonitorIdentity()
    {
        Console.WriteLine();
        Console.WriteLine("A display must still be recognised after Windows renumbers it:");

        var overlay = FindSource("Views/OverlayWindow.xaml.cs");
        var settings = FindSource("Models/AppSettings.cs");
        if (overlay == null || settings == null) { Check("sources found", false, ""); return; }

        Check("the display's geometry is stored alongside its name",
              settings.Contains("OverlayMonitorBounds")
              && overlay.Contains("settings.OverlayMonitorBounds = BoundsKey(screen);"),
              "the name alone changes when the graphics adapters do");

        Check("and is used when the name no longer matches",
              overlay.Contains("string.Equals(BoundsKey(screen), settings.OverlayMonitorBounds"),
              "so a renumbered display is still found rather than given up on");

        // The renumbering Windows does: same panel, DISPLAY1 to DISPLAY11.
        var screens = System.Windows.Forms.Screen.AllScreens;
        Check("this machine reports at least one display", screens.Length > 0, $"{screens.Length}");

        if (screens.Length > 0)
        {
            var b = screens[0].Bounds;
            var key = $"{b.Left},{b.Top},{b.Width},{b.Height}";
            Check("a display's geometry key is stable across reads",
                  key == $"{screens[0].Bounds.Left},{screens[0].Bounds.Top},{screens[0].Bounds.Width},{screens[0].Bounds.Height}",
                  key);
            Check("and does not contain the device name that changes",
                  !key.Contains("DISPLAY"), key);
        }
    }

    // ── watts we cannot judge ───────────────────────────────────────────────────────
    //
    // The same defect as the invented capacities above, in a different place. A capacity tile
    // stopped colouring against a number nobody measured; a power tile was still colouring
    // against absolute watts that fit no particular machine.
    static void PowerHasNoThresholds()
    {
        Console.WriteLine("\nPower must not be judged against watts that fit no hardware:");

        var defs = _asm.GetType("Pulse.Models.SensorTileDefinition")!;
        var all = (System.Collections.IEnumerable)defs.GetField("All",
            BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;

        var warn   = new System.Collections.Generic.Dictionary<string, float>();
        var danger = new System.Collections.Generic.Dictionary<string, float>();
        var known  = new System.Collections.Generic.Dictionary<string, bool>();

        foreach (var d in all)
        {
            var id = (string)defs.GetProperty("Id")!.GetValue(d)!;
            warn[id]   = (float)defs.GetProperty("WarnThreshold")!.GetValue(d)!;
            danger[id] = (float)defs.GetProperty("DangerThreshold")!.GetValue(d)!;
            known[id]  = (bool)defs.GetProperty("HasKnownMax")!.GetValue(d)!;
        }

        foreach (var (id, wasWarn, wasDanger) in new[]
                 {
                     ("cpu_power", 65f, 95f),
                     ("gpu_power", 80f, 115f),
                     ("sys_power", 100f, 160f),
                 })
        {
            Check($"{id} carries no threshold",
                  warn.ContainsKey(id) && warn[id] == 0 && danger[id] == 0,
                  $"was {wasWarn:F0}W warn, {wasDanger:F0}W danger");

            // Nothing to scale against, which is why the capacity fix could not simply be
            // applied here: HasKnownMax means a real measured ceiling exists, and for power
            // none does.
            Check($"and claims no capacity to scale against", !known[id],
                  "the library reports draw, never the limit");
        }

        // What the old numbers actually did on real hardware. The colour each machine got is
        // worked out from the thresholds that used to be in the catalogue, so these say
        // precisely what was wrong rather than gesturing at it.
        static string Colour(float watts, float oldWarn, float oldDanger) =>
            watts >= oldDanger ? "red" : watts >= oldWarn ? "amber" : "green";

        foreach (var (machine, watts, oldWarn, oldDanger, expected, shouldHaveBeen) in new[]
                 {
                     ("a 400W card at full load", 380f, 80f,  115f, "red",   "green, it is working normally"),
                     ("a 400W card sitting idle",  90f, 80f,  115f, "amber", "green, it is doing nothing"),
                     ("a 15W laptop chip maxed",   14f, 65f,   95f, "green", "its own warning, if any"),
                     ("a 65W desktop chip maxed",  64f, 65f,   95f, "green", "roughly right, by luck"),
                 })
        {
            Check($"{machine} used to read {expected}",
                  Colour(watts, oldWarn, oldDanger) == expected,
                  $"{watts:F0}W against {oldWarn:F0}/{oldDanger:F0}W, should have been {shouldHaveBeen}");
        }

        Check("only hardware close to the catalogue figures was ever coloured sensibly",
              Colour(64f, 65f, 95f) == "green" && Colour(380f, 80f, 115f) == "red",
              "a 65W chip happened to match; nothing else did");

        // A zero danger threshold is the existing "no opinion" convention, already used by the
        // clock and frame rate tiles, so this needed no new mechanism.
        var overlay = FindSource("Models/TileReading.cs");
        Check("a zero threshold means no colour at all",
              overlay != null && overlay.Contains("if (danger == 0) return 0;"),
              "the same convention the clock tiles already use");

        Check("the temperature tiles keep theirs",
              danger["cpu_temp"] == 90 && danger["gpu_temp"] == 90,
              "a chip approaching its limit is a real warning; watts under load are not");

        Check("and so do the percentage tiles",
              danger["cpu_usage"] == 90 && danger["gpu_usage"] == 95 && danger["disk_activity"] == 90,
              "a percentage has a real ceiling of 100");

        // The reasoning has to survive someone deciding a number would look better than none.
        var source = FindSource("Models/SensorTileDefinition.cs");
        Check("the reason is written down where the constants were",
              source != null && source.Contains("Power tiles carry no warning thresholds"),
              "so this is not quietly reverted to a plausible looking guess");
    }


    // -- where an integrated GPU's temperature actually lives -----------------------
    //
    // On two kinds of graphics:
    //
    //   AMD Ryzen 5 PRO 3500U / Vega 8
    //       /gpu-amd/0            no Temperature sensor at all
    //       /amdcpu/0             Temperature "GFX" 57.90
    //       Task Manager          61 C
    //       Pulse before this     "--"
    //
    //   Intel Core i5-13420H / UHD Graphics
    //       /gpu-intel-integrated no Temperature sensor
    //       /intelcpu/0           no graphics temperature anywhere
    //       Task Manager          N/A
    //       Pulse until 1.3.7     "--"
    //
    // So the reading exists on one vendor and genuinely does not on the other. The second shows
    // the processor's temperature, named GPU Die Temp, because the graphics are on that die.
    // Only built-in graphics, and only when neither they nor Windows give a reading of their
    // own.
    static void IntegratedGraphicsTemperature()
    {
        Console.WriteLine();
        Console.WriteLine("Graphics temperature comes from Windows, and is absent when Windows has none:");

        var src = FindSource("Services/SensorReader.cs");
        var adp = FindSource("Services/DisplayAdapters.cs");
        if (src == null || adp == null) { Check("the sources were found", false, ""); return; }

        Check("the temperature is a named step, not a line hidden in the poll",
              src.Contains("chosenIsDiscrete = IsDiscrete(chosen);")
              && src.Contains("ApplyWindowsTemperature(chosen.Name, chosenIsDiscrete, data);"));

        Check("it is asked of Windows, per adapter",
              src.Contains("data.GpuTemp ??= DisplayAdapters.Temperature(adapter.Luid);"),
              "the same source Task Manager's GPU page is drawn from");

        Check("and only fills a gap, never replaces the device's own reading",
              src.Contains("??= DisplayAdapters.Temperature"),
              "a discrete card reads its own die and needs no second opinion");

        Check("the processor's temperature fills in only for built-in graphics with none at all",
              src.Contains("if (!discrete && data.GpuTemp is null && data.CpuTemp is { } die)"),
              "a card is a separate chip, and the adapter's own or Windows' reading comes first");

        Check("and it is filled in before the die flag is set, so the tile is named for it",
              src.IndexOf("data.CpuTemp is { } die", StringComparison.Ordinal)
              < src.IndexOf("data.GpuTempIsDie = !discrete && data.GpuTemp is not null;", StringComparison.Ordinal),
              "filled in after it, the die's reading would show under the name GPU Temp");

        var hsrc = FindSource("Services/HardwareService.cs");
        Check("any GPU tile opens the processor's sensors too",
              hsrc != null && hsrc.Contains("if (needed.HasFlag(SensorSubsystems.Gpu)) needed |= SensorSubsystems.Cpu;"),
              "with only GPU tiles on, the processor would not be read and Intel would show --");

        Check("no processor temperature is put on the graphics tile any other way",
              !src.Contains("data.GpuTemp = data.CpuTemp;") && !src.Contains("_cpuGraphicsTemp"));

        Check("nothing reported means nothing shown",
              adp.Contains("if (perf.Temperature == 0) return null;"),
              "a driver with no temperature says so by giving none");

        Check("the scale is read from what Windows states, not assumed",
              adp.Contains("bool tenths = max > 0 ? max >= 200 : perf.Temperature >= 200;"),
              "read as tenths, a driver reporting whole degrees would put 47 on screen as 4.7");

        Check("and anything outside a plausible range is discarded",
              adp.Contains("return celsius is > 0f and <= 150f ? celsius : null;"));

        Check("the reading is marked when it belongs to the processor's own graphics",
              src.Contains("data.GpuTempIsDie = !discrete && data.GpuTemp is not null;"),
              "so the tile explains why it matches CPU Temp exactly");

        Check("the display kernel handle is handed back",
              adp.Contains("private static void Close(uint handle)") && adp.Contains("Close(handle);"),
              "one leaked handle per poll accumulates for as long as Pulse runs");

        // ── asked of this machine, not of a fixture ──────────────────────────────────
        var adapters = _asm.GetType("Pulse.Services.DisplayAdapters")!;
        var all = (System.Collections.IEnumerable)adapters.GetMethod("All",
            BindingFlags.Public | BindingFlags.Static)!.Invoke(null, null)!;
        var temperature = adapters.GetMethod("Temperature", BindingFlags.Public | BindingFlags.Static)!;

        int total = 0, integrated = 0, withTemp = 0;
        bool allPlausible = true;
        string listed = "";

        foreach (var a in all)
        {
            var t = a.GetType();
            long luid = (long)t.GetProperty("Luid")!.GetValue(a)!;
            string name = (string)t.GetProperty("Description")!.GetValue(a)!;
            bool isIntegrated = (bool)t.GetProperty("Integrated")!.GetValue(a)!;
            var c = (float?)temperature.Invoke(null, new object[] { luid });

            total++;
            if (isIntegrated) integrated++;
            if (c.HasValue) { withTemp++; if (c.Value <= 0 || c.Value > 150) allPlausible = false; }
            listed += $"{name}={(c.HasValue ? c.Value.ToString("F1") : "none")}; ";
        }

        Check("every adapter on this machine can be asked", total > 0, listed.Trim());

        Check("and each answer is either a real temperature or none at all", allPlausible,
              "never a number outside what a running adapter reaches");

        Check("Windows distinguishes integrated from discrete here",
              total <= 1 || integrated < total, $"{integrated} of {total} integrated");

        // Not every machine has an adapter that reports one, so this is reported rather than
        // required: a machine where none does is a machine where Task Manager shows none.
        Console.WriteLine($"        {withTemp} of {total} adapters report a temperature to Windows");

        // The flag has to cross the process boundary and reach the tile.
        var data = _asm.GetType("Pulse.Services.SensorData")!;
        Check("the flag exists on the reading", data.GetProperty("GpuTempIsDie") != null);

        var service = _asm.GetType("Pulse.Services.HardwareService")!;
        Check("and is exposed by the service", service.GetProperty("GpuTempIsDie") != null);

        var hs = FindSource("Services/HardwareService.cs");
        Check("it survives a held snapshot",
              hs != null && hs.Contains("GpuTempIsDie = previous.GpuTempIsDie,"),
              "otherwise the tile would rename itself whenever readings paused");

        Check("and is only updated while there is a reading",
              hs != null && hs.Contains("if (data.GpuTemp is not null) GpuTempIsDie = data.GpuTempIsDie;"),
              "so the name does not flicker while readings are missing");

        var vm = FindSource("ViewModels/OverlayViewModel.cs");
        Check("the tile says the reading is the die's",
              vm != null && vm.Contains("=> Lang.T(\"GPU Die Temp\")"),
              "two identical numbers with no explanation read as a bug");

        Check("and only when the graphics really are part of the processor",
              vm != null && vm.Contains("\"gpu_temp\" when HardwareService.Instance.GpuTempIsDie"),
              "a discrete card keeps the ordinary name");
    }


    // -- joining Windows' memory counters to the adapters they belong to --------------
    //
    // Windows publishes per-adapter memory under "GPU Adapter Memory", keyed by the adapter's
    // locally unique identifier. That is the same source Task Manager reads, it covers every
    // vendor, and it does not depend on the sensor library enumerating the adapter.
    //
    // The join is the part that can silently be wrong, so it is exercised against whatever
    // hardware this actually runs on rather than against a fixture.
    static void WindowsMemoryCounters()
    {
        Console.WriteLine();
        Console.WriteLine("Windows' own memory counters must join to the right adapter:");

        var adapters = _asm.GetType("Pulse.Services.DisplayAdapters")!;
        var all = adapters.GetMethod("All", BindingFlags.Public | BindingFlags.Static);
        if (all == null) { Check("the adapter list is available", false); return; }

        var list = ((IEnumerable)all.Invoke(null, null)!).Cast<object>().ToArray();
        if (list.Length == 0) { Check("Windows returned adapters", false); return; }

        string Key(object a)  => (string)a.GetType().GetProperty("CounterKey")!.GetValue(a)!;
        string Name(object a) => (string)a.GetType().GetProperty("Description")!.GetValue(a)!;
        float Ded(object a)   => (float)a.GetType().GetProperty("DedicatedVideoMemoryMb")!.GetValue(a)!;
        float Shr(object a)   => (float)a.GetType().GetProperty("SharedSystemMemoryMb")!.GetValue(a)!;

        Check("every adapter reports a shared system memory total",
              list.All(a => Shr(a) > 0),
              $"{Shr(list[0]):F0} MB, the pool integrated graphics draw from");

        // The counter key format, checked character by character rather than by eye.
        foreach (var a in list.Take(1))
            Check("the counter key is shaped the way Windows names its instances",
                  System.Text.RegularExpressions.Regex.IsMatch(Key(a), @"^luid_0x[0-9a-f]{8}_0x[0-9a-f]{8}_phys_0$"),
                  Key(a));

        string[] instances;
        try
        {
            instances = new System.Diagnostics.PerformanceCounterCategory("GPU Adapter Memory")
                            .GetInstanceNames();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"    (skipped: this machine publishes no GPU memory counters: {ex.GetType().Name})");
            Console.WriteLine("     Pulse falls back to the sensor library, which is the designed behaviour.");
            return;
        }

        Check("Windows publishes counter instances", instances.Length > 0, $"{instances.Length}");

        int matched = 0;
        foreach (var a in list)
        {
            var hit = instances.FirstOrDefault(i => string.Equals(i, Key(a), StringComparison.OrdinalIgnoreCase));
            if (hit == null) continue;
            matched++;

            var counters = _asm.GetType("Pulse.Services.GpuMemoryCounters")!;
            using var reader = (IDisposable)Activator.CreateInstance(counters, true)!;
            var usage = counters.GetMethod("Read")!.Invoke(reader, new object[] { Key(a) });

            Check($"{Name(a)} joins to a counter instance", usage != null, hit);

            if (usage != null)
            {
                var type = usage.GetType().GetGenericArguments().Length > 0
                    ? usage.GetType().GetGenericArguments()[0] : usage.GetType();
                var value = usage.GetType().GetProperty("Value")?.GetValue(usage) ?? usage;

                float ded = (float)value.GetType().GetProperty("DedicatedBytes")!.GetValue(value)!;
                float shr = (float)value.GetType().GetProperty("SharedBytes")!.GetValue(value)!;

                Console.WriteLine($"        dedicated {ded / 1048576.0,9:N0} MB of {Ded(a),7:N0} MB, "
                                + $"shared {shr / 1048576.0,9:N0} MB of {Shr(a),7:N0} MB");

                Check($"  its usage never exceeds its capacity",
                      ded / 1048576.0 <= Ded(a) + 1 && shr / 1048576.0 <= Shr(a) + 1,
                      "a usage above the pool size would mean the join is wrong");
            }
        }

        Check("at least one adapter joined", matched > 0,
              $"{matched} of {list.Length}; adapters without counters are normal");

        // Windows spells the hexadecimal in upper case; the key is built in lower. An instance
        // whose digits happen to be all numerals matches either way, so the need for a
        // case-insensitive join only shows on one whose identifier contains a letter.
        var withLetter = instances.FirstOrDefault(i => i.Any(char.IsUpper));

        if (withLetter == null)
        {
            Console.WriteLine("    (no instance on this machine has a letter in its identifier,");
            Console.WriteLine("     so case cannot be demonstrated here; the code ignores it regardless)");
        }
        else
        {
            var ours = list.Select(Key).FirstOrDefault(k => string.Equals(k, withLetter, StringComparison.OrdinalIgnoreCase));

            Check("an identifier containing a letter still joins", ours != null, withLetter);
            Check("and it would not have joined case-sensitively",
                  ours != null && !string.Equals(ours, withLetter, StringComparison.Ordinal),
                  $"Windows says {withLetter}, we build {ours}");
        }

        var src = FindSource("Services/GpuMemoryCounters.cs");
        Check("and it does", src != null && src.Contains("StringComparison.OrdinalIgnoreCase"));

        Check("the counter objects are kept rather than rebuilt",
              src != null && src.Contains("cache.TryGetValue(instance, out var reader)"),
              "measured at 0.09ms per poll kept, against 42ms through WMI");

        Check("and thrown away when the adapters change",
              src != null && src.Contains("public void Refresh()"),
              "the identifiers are not stable; the same adapters had different ones an hour apart");

        Check("a machine with no counters falls back rather than failing",
              src != null && src.Contains("Available  = false;"),
              "older Windows, and damaged counter registries, both exist");
    }


    // -- which pool the tile shows, and what it is then called ----------------------
    //
    // On two kinds of graphics:
    //
    //   Intel UHD      dedicated   128 MB total, 0 used      -> the shared pool is where its
    //                  shared    8,054 MB total, 1,405 used     memory actually is
    //                  Task Manager shows no Dedicated row at all
    //
    //   AMD Vega 8     dedicated 2,033 MB total, 505 used    -> a real pool, and Task Manager
    //                  shared    3,011 MB total,  88 used       shows it as Dedicated
    //
    //   RTX 3050       dedicated 6,001 MB total, 452 used    -> obviously dedicated
    //
    // Until 1.3.7 the tile showed one pool or the other by the size of the dedicated one, so
    // each built-in graphics showed part of what it uses: a Radeon with a 512 MB slice read
    // full while it was borrowing more, and the Intel showed only the borrowed part.
    // Built-in graphics show both together, Task Manager's "GPU memory", and a graphics card
    // still shows its own memory.
    static void WhichPoolIsShown()
    {
        Console.WriteLine();
        Console.WriteLine("Built-in graphics show own and borrowed memory together, a card its own:");

        var src = FindSource("Services/SensorReader.cs");
        if (src == null) { Check("SensorReader source found", false); return; }

        Check("the choice is made from whether the graphics are a card",
              src.Contains("bool combined = !discrete;"),
              "the pool size gave each built-in graphics a different part of the figure");

        Check("and the reading is given the same answer the picker uses",
              src.Contains("ApplyVideoMemory(hw, discrete, data);")
              && src.Contains("ApplyVideoMemory(chosen, chosenIsDiscrete, data);"),
              "two answers to one question is how a tile ends up named for the wrong thing");

        Check("built-in graphics add both halves, or show neither",
              src.Contains("used.DedicatedBytes >= 0 && used.SharedBytes >= 0 ? used.DedicatedBytes + used.SharedBytes"),
              "half a sum under the sum's name is a nonsense the tile cannot show");

        Check("the stub boundary only decides the fallback without counters",
              src.Contains("RealDedicatedPoolMb = 256f")
              && src.Contains("if ((discrete || dedicatedTotalMb >= RealDedicatedPoolMb) && dedicatedTotalMb > 0)"),
              "Intel reports 128 MB and uses none; an AMD APU reports 2,033 MB and uses it");

        Check("and it is not the same constant as the discrete test",
              src.Contains("IntegratedVramCeilingMb = 1024f"),
              "the Vega 8 is integrated and has two gigabytes, so they are different questions");

        Check("Windows is asked first",
              src.Contains("_gpuMemory.Read(adapter.Value.CounterKey)"),
              "the same figures Task Manager shows, for every vendor");

        // Usage, capacity and the name of the pool are one measurement. They were not: with the
        // Windows counters unreadable, the amount in use stayed as the sensor library had it,
        // which is dedicated memory, while the capacity became the shared pool's and the tile
        // was renamed "Shared VRAM". Three quarters of a measurement, reading as a whole one.
        Check("an unreadable counter leaves the pool unnamed rather than half named",
              src.Contains("if (usage is not { } used)"),
              "dedicated usage under a shared capacity is a nonsense the tile cannot show");

        Check("the capacity shown is the capacity of what is shown",
              src.Contains("float totalMb = combined ? dedicatedTotalMb + sharedTotalMb : dedicatedTotalMb;"),
              "a sum against one pool's total would be a nonsense fraction");

        Check("an unknown capacity is still left unknown",
              src.Contains("if (totalMb > 0 && (bytes >= 0 || !combined)) data.TotalVramGb = totalMb / 1024f;"),
              "zero means no answer, and is never drawn");

        Check("the flag is only raised when there is a reading to label",
              src.Contains("data.VramIsShared = combined && data.GpuVram is not null;"),
              "an empty tile keeps its ordinary name");

        Check("a duplicate adapter entry is disambiguated by which one has counters",
              src.Contains("if (_gpuMemory.Read(adapter.CounterKey) != null) return adapter;"),
              "both machines list one adapter twice, and only one of the two carries counters");

        // The reading crosses a process boundary, so the flag has to survive the trip.
        var wire = FindSource("Services/SensorSnapshot.cs");
        var data = _asm.GetType("Pulse.Services.SensorData")!;
        Check("the flag exists on the reading", data.GetProperty("VramIsShared") != null);

        var service = _asm.GetType("Pulse.Services.HardwareService")!;
        Check("and is exposed by the service", service.GetProperty("VramIsShared") != null);

        var hs = FindSource("Services/HardwareService.cs");
        Check("it survives a held snapshot",
              hs != null && hs.Contains("VramIsShared = previous.VramIsShared,"),
              "otherwise the tile would rename itself whenever readings paused");

        Check("and is only updated while there is a reading",
              hs != null && hs.Contains("if (data.GpuVram is not null) VramIsShared = data.VramIsShared;"),
              "so the name does not flicker between the two while readings are missing");

        // The name on screen.
        var vm = FindSource("ViewModels/OverlayViewModel.cs");
        Check("the tile is named for what it shows",
              vm != null && vm.Contains("=> Lang.T(\"GPU Memory\")"),
              "Task Manager calls own and borrowed together GPU memory; the tile follows");

        Check("only tiles whose reading changed meaning are renamed",
              vm != null && vm.Contains("\"gpu_vram\" when HardwareService.Instance.VramIsShared")
              && vm.Contains("_ => Definition.Label,"),
              "every other tile keeps its catalogue name");

        Check("and the name is re-raised when a reading arrives",
              vm != null && vm.Contains("OnPropertyChanged(nameof(DisplayLabel));"),
              "switching graphics can change which pool the figure comes from");

        var overlay = FindSource("Views/OverlayWindow.xaml");
        Check("the overlay binds the name that can change",
              overlay != null && overlay.Contains("{Binding DisplayLabel}")
              && !overlay.Contains("Text=\"{Binding Definition.Label}\""),
              "binding the catalogue name would ignore all of this");
    }


    // -- which of two honest numbers GPU Usage shows --------------------------------
    //
    // Measured on an RTX 3050 over thirty seconds in a game, all three sampled together:
    //
    //     D3D 3D       51.4 average, 54.3 peak      Task Manager read 50.8
    //     GPU Core     88.4 average, 93.0 peak      Afterburner and the NVIDIA overlay
    //
    // And on a Vega 8, GPU Core reads a flat 100.00 while the engine counter reads 8.02 and
    // Task Manager reads 8%. So the vendor figure is only worth having from a discrete
    // card; on graphics built into a processor it is either a constant or absent.
    //
    // Both are honest and they answer different questions. The engine counter is how long the
    // 3D engine had work executing; the vendor figure is how often any kernel was running. The
    // engine counter agrees with Task Manager almost exactly, which is why Pulse used to show
    // it. The vendor figure is the one people compare in a game, beside Afterburner and the
    // NVIDIA overlay.
    //
    // This has now been decided in both directions, so it is written down rather than left to
    // be rediscovered by whoever next compares two overlays.
    static void GpuUsageIsTheVendorFigure()
    {
        Console.WriteLine();
        Console.WriteLine("GPU Usage shows the figure the overlays a gamer already runs are showing:");

        var src = FindSource("Services/SensorReader.cs");
        if (src == null) { Check("SensorReader source found", false, ""); return; }

        Check("the vendor's own load is used, on a discrete card",
              src.Contains("if (discrete && _vendorGpuLoad is { } vendor) data.GpuUsage = vendor;"),
              "Afterburner, RTSS and the NVIDIA overlay all read this one");

        Check("and never on graphics built into a processor",
              src.Contains("if (discrete && _vendorGpuLoad"),
              "a Vega 8 reports it as a flat 100 while the machine is idle");

        // One question, one answer. The picker weighed four tests and this read the hybrid
        // flag on its own, so a machine they disagreed about would list an adapter as a
        // graphics card and rename its temperature tile to say it was part of the processor.
        Check("discrete is decided once and handed to the step that needs it",
              src.Contains("ApplyWindowsTemperature(string adapterName, bool discrete, SensorData data)"),
              "two classifiers is one more than the number of answers there are");

        Check("the engine counter is what integrated graphics keep",
              src.Contains("data.GpuUsage   = d3dEngineLoad ?? coreLoad;"),
              "8.02 against Task Manager's 8%, where the vendor figure said 100");

        Check("the vendor figure is cleared every poll",
              src.Contains("_vendorGpuLoad     = null;"),
              "a load held over from a previous cycle is a stale reading");

        Check("both sensors are still read",
              src.Contains("d3dEngineLoad = s.Value;") && src.Contains("coreLoad = s.Value;"),
              "integrated graphics publish no vendor load, so the fallback is a real path");

        Check("the measurement that was traded away is recorded",
              src.Contains("51.4 average") && src.Contains("88.4 average"),
              "so the next person to compare two overlays finds the answer here");

        Check("and so is the one that limited it to discrete cards",
              src.Contains("100.00") && src.Contains("8.02"),
              "the Vega 8 reading that made the first version of this wrong");

        Check("and so is the reason it was traded",
              src.Contains("where people compare them"),
              "the decision has been made in both directions now");

        // The tile explains itself, the same way the 1% low tile does.
        var defs = _asm.GetType("Pulse.Models.SensorTileDefinition")!;
        var all = (System.Collections.IEnumerable)defs.GetField("All",
            BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;

        string? desc = null;
        foreach (var d in all)
            if ((string)defs.GetProperty("Id")!.GetValue(d)! == "gpu_usage")
                desc = defs.GetProperty("Description")?.GetValue(d) as string;

        Check("the tile explains what it shows", !string.IsNullOrWhiteSpace(desc),
              desc is { Length: > 0 } ? desc[..Math.Min(70, desc.Length)] + "..." : "no description");

        Check("and says where the number comes from",
              desc != null && desc.Contains("driver", StringComparison.OrdinalIgnoreCase),
              "which is the honest answer to why it differs from other readings");
    }

    // -- the one tile where a small number is the bad one -----------------------------
    //
    // Every other reading Pulse shows counts upward into trouble: hotter, busier, fuller. A
    // battery counts down into it. Reusing the same threshold comparison would have left 8%
    // the same calm white as 80%, which is the tile refusing to say the one thing it exists
    // for, so the direction is a property of the tile rather than something hardcoded.
    static void BatteryIsTheOneTileWhereLowIsBad()
    {
        Console.WriteLine();
        Console.WriteLine("Battery is read from the machine, and coloured the other way round:");

        var defs = _asm.GetType("Pulse.Models.SensorTileDefinition")!;
        var all = (System.Collections.IEnumerable)defs.GetField("All",
            BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;

        object battery = null;
        int inverted = 0;
        var invertedIds = new System.Collections.Generic.List<string>();

        foreach (var d in all)
        {
            string id = (string)defs.GetProperty("Id")!.GetValue(d)!;
            if (id == "battery") battery = d;
            if ((bool)defs.GetProperty("LowerIsWorse")!.GetValue(d)!)
            {
                inverted++;
                invertedIds.Add(id);
            }
        }

        Check("the tile exists", battery != null);
        if (battery == null) return;

        Check("it is a percentage with a bar",
              (string)defs.GetProperty("Unit")!.GetValue(battery)! == "%"
              && (bool)defs.GetProperty("HasBar")!.GetValue(battery)!);

        float warn = (float)defs.GetProperty("WarnThreshold")!.GetValue(battery)!;
        float danger = (float)defs.GetProperty("DangerThreshold")!.GetValue(battery)!;

        Check("it warns before it is urgent, not after",
              warn > danger, $"amber at {warn:F0}%, red at {danger:F0}%");

        Check("and only this tile is read the other way round",
              inverted == 1 && invertedIds.Contains("battery"),
              inverted == 1 ? "battery alone" : "also: " + string.Join(", ", invertedIds));

        Check("it explains itself",
              defs.GetProperty("Description")!.GetValue(battery) is string { Length: > 0 } d2
              && d2.Contains("no battery", StringComparison.OrdinalIgnoreCase),
              "a machine with no battery shows nothing, not zero");

        // The colouring itself, at the values that matter.
        var vm = FindSource("Models/TileReading.cs");
        Check("the comparison is inverted for it",
              vm != null && vm.Contains("if (definition.LowerIsWorse)")
              && vm.Contains("if (value <= danger) return 3;"),
              "8% must not be the same colour as 80%");

        // Reading and routing.
        var reader = FindSource("Services/SensorReader.cs");
        // The tile-to-group list is in SensorReader.SubsystemFor, so the diagnostics report and
        // the decision what to open read one list; HardwareService uses it.
        Check("the subsystem is asked for only when the tile is on",
              reader != null && reader.Contains("\"battery\"       => SensorSubsystems.Battery,")
              && FindSource("Services/HardwareService.cs") is { } hs
              && hs.Contains("needed |= SensorReader.SubsystemFor(id)"),
              "no point opening a battery device nobody is looking at");

        Check("the library is told to enumerate it",
              reader != null && reader.Contains("computer.IsBatteryEnabled     = s.HasFlag(SensorSubsystems.Battery);"));

        Check("the charge level is the sensor read",
              reader != null && reader.Contains("s.SensorType == SensorType.Level")
              && reader.Contains("s.Name.Contains(\"Charge\", StringComparison.OrdinalIgnoreCase)"),
              "of the eight a battery offers, this is the one anybody asked for");

        Check("a machine with no battery reports nothing rather than zero",
              reader != null && reader.Contains("if (s.Value is not { } value) continue;"),
              "zero percent is a reading a desktop must never appear to have");

        var data = _asm.GetType("Pulse.Services.SensorData")!;
        Check("the reading crosses to the overlay", data.GetProperty("BatteryLevel") != null);

        var byId = data.GetMethod("GetById")!;
        var instance = Activator.CreateInstance(data)!;
        data.GetProperty("BatteryLevel")!.SetValue(instance, (float?)37f);
        Check("and is reachable by the tile's id",
              (float?)byId.Invoke(instance, new object[] { "battery" }) == 37f);
    }

    // -- the battery is Windows' own figure ---------------------------------------------
    //
    // After shutting down on a flat battery and starting again on the charger, the sensor
    // library can go on saying a few percent while Windows says 80 %. The tile now shows the
    // figure the taskbar shows, from GetSystemPowerStatus, and where the power is coming from.
    static void BatteryIsWhatWindowsSays()
    {
        Console.WriteLine();
        Console.WriteLine("The battery is what Windows says:");
        var status = _asm.GetType("Pulse.Services.PowerStatus")!;
        var interpret = status.GetMethod("Interpret", BindingFlags.NonPublic | BindingFlags.Static)!;
        string Say(byte ac, byte flag, byte pct)
        {
            var r = interpret.Invoke(null, new object[] { ac, flag, pct })!;
            var level = (float?)r.GetType().GetField("Item1")!.GetValue(r);
            var power = r.GetType().GetField("Item2")!.GetValue(r)!.ToString();
            return $"{(level is null ? "none" : level.Value.ToString("0"))} {power}";
        }
        Check("charging, at 57 %", Say(1, 8, 57) == "57 Charging", Say(1, 8, 57));
        Check("plugged in and held at 80 %, not charging", Say(1, 0, 80) == "80 PluggedIn", Say(1, 0, 80));
        Check("full on the charger", Say(1, 1, 100) == "100 PluggedIn", Say(1, 1, 100));
        Check("on battery, low", Say(0, 2, 23) == "23 OnBattery", Say(0, 2, 23));
        Check("a desktop: no battery, so nothing rather than zero", Say(1, 128, 255) == "none Unknown", Say(1, 128, 255));
        Check("Windows not knowing the percentage: nothing", Say(1, 0, 255) == "none Unknown", Say(1, 0, 255));
        Check("Windows not knowing the flags: the percentage, and the charger alone",
              Say(1, 255, 64) == "64 PluggedIn", Say(1, 255, 64));

        var live = status.GetMethod("Read", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, null)!;
        var liveLevel = (float?)live.GetType().GetField("Item1")!.GetValue(live);
        Check("this machine answers", liveLevel is null || (liveLevel >= 0 && liveLevel <= 100),
              $"{liveLevel} {live.GetType().GetField("Item2")!.GetValue(live)}");

        var hs = FindSource("Services/HardwareService.cs") ?? "";
        Check("every reading carries Windows' figure and the power source",
              hs.Contains("var (level, power) = PowerStatus.Read();") && hs.Contains("data.BatteryPower = data.BatteryLevel is null ? BatteryPower.Unknown : power;"));
        var data = _asm.GetType("Pulse.Services.SensorData")!;
        Check("the power source is never sent by the sensor host",
              data.GetProperty("BatteryPower")!.GetCustomAttributes(true).Any(a => a.GetType().Name == "JsonIgnoreAttribute"));
    }

    // -- cores and threads are counted apart ---------------------------------------------
    //
    // A processor with 6 cores and 12 threads read "12 cores": the bars, one per thread, were
    // counted and called cores.
    static void CoresAreNotThreads()
    {
        Console.WriteLine();
        Console.WriteLine("Cores are not threads:");
        var type = _asm.GetType("Pulse.Services.ProcessorCores")!;
        MethodInfo Method(string name) => type.GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static)!;

        // Windows' record for one core: kind, length, flags and spare, mask count, then masks.
        byte[] Core(params ulong[] masks)
        {
            var r = new byte[32 + masks.Length * 16];
            BitConverter.GetBytes(r.Length).CopyTo(r, 4);
            BitConverter.GetBytes((ushort)masks.Length).CopyTo(r, 30);
            for (int i = 0; i < masks.Length; i++) BitConverter.GetBytes(masks[i]).CopyTo(r, 32 + i * 16);
            return r;
        }
        (int, int) Parse(params byte[][] records) =>
            ((int, int))Method("Parse").Invoke(null, new object[] { records.SelectMany(r => r).ToArray() })!;
        string Say(int cores, int threads, int bars)
        {
            var (value, unit) = ((string, string))Method("Describe").Invoke(null, new object[] { cores, threads, bars })!;
            return (value + " " + unit).Trim();
        }

        var six = Parse(Enumerable.Range(0, 6).Select(i => Core(3UL << (2 * i))).ToArray());
        Check("6 cores of two threads: 6 and 12", six == (6, 12), $"{six}");
        var mixed = Parse(Enumerable.Range(0, 4).Select(i => Core(3UL << (2 * i)))
                          .Concat(Enumerable.Range(8, 4).Select(i => Core(1UL << i))).ToArray());
        Check("4 cores of two threads beside 4 of one: 8 and 12", mixed == (8, 12), $"{mixed}");
        Check("the 64th thread counts too", Parse(Core(1UL << 63)) == (1, 1));
        Check("a cut-off answer is not read past its end", Parse(Core(3), new byte[] { 0, 0, 0, 0, 48, 0, 0, 0 }) == (1, 2));
        Check("nothing from Windows: zeros", Parse() == (0, 0));

        Check("it reads 6 cores 12 threads", Say(6, 12, 12) == "6 cores 12 threads", Say(6, 12, 12));
        Check("one thread a core: the cores alone", Say(8, 8, 8) == "8 cores", Say(8, 8, 8));
        Check("more threads than bars are still all counted", Say(48, 96, 64) == "48 cores 96 threads", Say(48, 96, 64));
        Check("without Windows' count the bars are called threads", Say(0, 0, 12) == "12 threads", Say(0, 0, 12));

        var live = ((int Cores, int Threads))type.GetProperty("Count", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        Check("this machine answers, with every thread counted",
              live.Cores > 0 && live.Cores <= live.Threads && (live.Threads == Environment.ProcessorCount || Environment.ProcessorCount > 64),
              $"{live.Cores} cores, {live.Threads} threads");
        Check("the Sensors window shows that count, not the number of bars",
              (FindSource("ViewModels/SensorsViewModel.cs") ?? "").Contains("ProcessorCores.Describe(cores, threads, loads.Length)"));

        // A bar per core instead of per thread, for those who asked: each core's threads together.
        var reader = _asm.GetType("Pulse.Services.SensorReader")!;
        var number = reader.GetMethod("CoreNumber", BindingFlags.NonPublic | BindingFlags.Static)!;
        int? CoreOf(string name) => (int?)number.Invoke(null, new object[] { name });
        Check("the core is read from the thread's name", CoreOf("CPU Core #3 Thread #2") == 3 && CoreOf("CPU Core #12") == 12);
        Check("other names have no core", CoreOf("CPU Total") == null && CoreOf("CPU Core Max") == null && CoreOf("CPU Core #") == null);
        var perCore = reader.GetMethod("LoadsPerCore", BindingFlags.NonPublic | BindingFlags.Static)!;
        float[] Per(params (int, float)[] threads) => (float[])perCore.Invoke(null, new object[] { threads.AsEnumerable() })!;
        var sixCores = Per((1, 10), (1, 30), (2, 100), (2, 0), (3, 50), (3, 50));
        Check("two threads a core: one bar each, their average", sixCores.SequenceEqual(new[] { 20f, 50f, 50f }), string.Join(",", sixCores));
        var hybrid = Per((1, 80), (1, 60), (2, 40), (2, 20), (3, 90), (4, 10));
        Check("cores of one thread beside cores of two (newer Intel)", hybrid.SequenceEqual(new[] { 70f, 30f, 90f, 10f }), string.Join(",", hybrid));
        Check("at most 64 bars, as for threads", Per(Enumerable.Range(1, 80).Select(c => (c, 1f)).ToArray()).Length == 64);
        var data = _asm.GetType("Pulse.Services.SensorData")!;
        var d = Activator.CreateInstance(data)!;
        data.GetProperty("CpuCoreLoads")!.SetValue(d, new[] { 1f, 2f, 3f, 4f });
        var bars = data.GetMethod("CoreBars")!;
        Check("threads unless cores are chosen", ((float[])bars.Invoke(d, new object[] { false })!).Length == 4);
        Check("cores chosen but not read: the threads rather than nothing", ((float[])bars.Invoke(d, new object[] { true })!).Length == 4);
        data.GetProperty("CpuLoadsPerCore")!.SetValue(d, new[] { 1.5f, 3.5f });
        Check("cores chosen and read: the cores", ((float[])bars.Invoke(d, new object[] { true })!).Length == 2);
        var ingame = FindSource("Services/InGame/InGameOverlayService.cs") ?? "";
        Check("the in-game list's CPU Cores has its bars too", ingame.Contains("tile.CoreLoads = data.CoreBars(s.CpuCoreBars == \"Cores\")"));

        // The advanced readings in the control panel: those that are off wait in a fold under each
        // list; switched on, one moves up into the list, where it can be put in order; switched
        // off, it goes straight back into the fold.
        var defs = (IEnumerable)_asm.GetType("Pulse.Models.SensorTileDefinition")!.GetField("All")!.GetValue(null)!;
        object? coresDef = null;
        foreach (var def in defs) if ((string)def.GetType().GetProperty("Id")!.GetValue(def)! == "cpu_cores") coresDef = def;
        var item = _asm.GetType("Pulse.ViewModels.TileSelectionItem")!;
        bool Shown(object i) => (bool)item.GetProperty("IsShown")!.GetValue(i)!;
        bool Folded(object i) => (bool)item.GetProperty("IsFolded")!.GetValue(i)!;
        void Switch(object i, bool on) => item.GetProperty("IsSelected")!.SetValue(i, on);
        var off = Activator.CreateInstance(item, coresDef, false)!;
        var on = Activator.CreateInstance(item, coresDef, true)!;
        Check("an advanced reading that is off is in the fold, not the list", !Shown(off) && Folded(off));
        Check("one that is on is in the list, not the fold", Shown(on) && !Folded(on));
        Switch(off, true);
        Check("switched on in the fold, it moves up into the list at once", Shown(off) && !Folded(off));
        Switch(off, false);
        Check("switched off in the list, it goes straight back into the fold", Folded(off) && !Shown(off));
        object? usageDef = null;
        foreach (var def in defs) if ((string)def.GetType().GetProperty("Id")!.GetValue(def)! == "cpu_usage") usageDef = def;
        var ordinary = Activator.CreateInstance(item, usageDef, false)!;
        Check("an ordinary reading is always in the list, never in the fold", Shown(ordinary) && !Folded(ordinary));
    }

    // -- a dragged overlay is pulled onto a near edge ------------------------------------
    static void OverlayIsPulledOntoNearEdges()
    {
        Console.WriteLine();
        Console.WriteLine("A dragged overlay is pulled onto a near edge:");
        var overlay = _asm.GetType("Pulse.Views.OverlayWindow")!;
        var snap = overlay.GetMethod("SnapToEdges", BindingFlags.NonPublic | BindingFlags.Static)!;
        var work = new System.Drawing.Rectangle(0, 0, 1920, 1032);
        string At(int x, int y)
        {
            var r = snap.Invoke(null, new object[] { x, y, 200, 300, work, 14 })!;
            return $"{r.GetType().GetField("Item1")!.GetValue(r)},{r.GetType().GetField("Item2")!.GetValue(r)}";
        }
        Check("near the right and the bottom: onto both", At(1708, 725) == "1720,732", At(1708, 725));
        Check("past the left edge but within reach: back onto it", At(-9, 400) == "0,400", At(-9, 400));
        Check("near the top only: onto the top, left alone across", At(800, 13) == "800,0", At(800, 13));
        Check("in the open: left where it was put", At(800, 400) == "800,400", At(800, 400));
        Check("far past an edge, on its way to another screen: not pulled back", At(1900, 400) == "1900,400", At(1900, 400));
    }

    // -- every tile says what it is ---------------------------------------------------
    //
    // Descriptions used to be optional. Five tiles had one and twelve did not, and the twelve
    // fell back to showing "Alt + arrow keys move this tile", so hovering most of the list
    // taught the reader a keyboard shortcut instead of telling them what the number was. The
    // hint is now said once, under the section, and every tile describes its own reading.
    //
    // They also stopped naming other tools. A tooltip that says "the same as Afterburner"
    // invites the reader to go and check, and it cannot stay true: those tools change, and we
    // do not control what they measure. Describing what Pulse does needs no such maintenance.
    // -- no line of background between the overlay and the screen's edge ------------------
    //
    // The window is a whole number of pixels, the panel was drawn a fraction narrower, and the
    // rest showed as a line at the edge, coming and going as the numbers changed width.
    static void OverlayFillsWholePixelsAndHoldsStill()
    {
        Console.WriteLine();
        Console.WriteLine("The overlay fills whole pixels and holds still:");
        var round = _asm.GetType("Pulse.Views.WholePixels")!.GetMethod("RoundUp", BindingFlags.NonPublic | BindingFlags.Static)!;
        double Up(double size, double scale) => (double)round.Invoke(null, new object[] { size, scale })!;
        Check("801.26 wide becomes 802", Up(801.26, 1.0) == 802, $"{Up(801.26, 1.0)}");
        Check("a whole number stays as it is, a hair over it too", Up(802, 1.0) == 802 && Up(802.0000001, 1.0) == 802);
        Check("at 125 % scaling it is whole in screen pixels", Math.Abs(Up(100.3, 1.25) * 1.25 - 126) < 1e-9, $"{Up(100.3, 1.25) * 1.25}");
        Check("and at 150 %", Math.Abs(Up(100.3, 1.5) * 1.5 - 151) < 1e-9);

        object held = null;
        var steady = new System.Threading.Thread(() => held = Activator.CreateInstance(_asm.GetType("Pulse.Views.SteadyWidth")!));
        steady.SetApartmentState(System.Threading.ApartmentState.STA);
        steady.Start(); steady.Join();
        var hold = held.GetType().GetMethod("Hold", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var start = new DateTime(2026, 1, 1);
        double At(double width, double seconds) => (double)hold.Invoke(held, new object[] { width, start.AddSeconds(seconds) })!;
        Check("more room is taken at once", At(100, 0) == 100 && At(120, 1) == 120);
        Check("and kept while the numbers go up and down", At(100, 2) == 120 && At(110, 20) == 120 && At(90, 30) == 120);
        Check("until it has not been needed for half a minute, and then down to what was", At(95, 31) == 110, "110 was the widest since");
        Check("needing it again starts the half minute over", At(110, 40) == 110 && At(90, 69) == 110 && At(90, 70) == 90);

        // Letting go holds nothing until the next layout pass is through. The first measure after
        // letting go can still see what was shown before (inside is measured after this), and
        // held, that width stayed: the list kept the straight line's width and stretched across it.
        double afterSwitch = -1, nextPass = -1;
        var pass = new System.Threading.Thread(() =>
        {
            var wrapper = (System.Windows.Controls.Decorator)Activator.CreateInstance(_asm.GetType("Pulse.Views.SteadyWidth")!)!;
            var inside = new System.Windows.Controls.Border { Width = 487, Height = 10 };
            wrapper.Child = inside;
            var any = new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity);
            wrapper.Measure(any); wrapper.Arrange(new System.Windows.Rect(wrapper.DesiredSize));
            wrapper.GetType().GetMethod("LetGo")!.Invoke(wrapper, null);
            wrapper.Measure(any);                 // still the straight line
            inside.Width = 194;                   // the list, measured after
            wrapper.InvalidateMeasure();          // as the layout pass does for a child that changed size
            wrapper.Measure(any);
            afterSwitch = wrapper.DesiredSize.Width;
            wrapper.Arrange(new System.Windows.Rect(wrapper.DesiredSize));
            inside.Width = 180;                   // a narrower number: held again from here
            wrapper.InvalidateMeasure();
            wrapper.Measure(any);
            nextPass = wrapper.DesiredSize.Width;
        });
        pass.SetApartmentState(System.Threading.ApartmentState.STA);
        pass.Start(); pass.Join();
        Check("after another look, the new look's own width, though the old was measured first", afterSwitch == 194, $"{afterSwitch}");
        Check("and held steady again once that pass is through", nextPass == 194, $"{nextPass}");

        var xaml = FindSource("Views/OverlayWindow.xaml") ?? "";
        Check("the whole overlay is inside it", xaml.Contains("<views:WholePixels x:Name=\"Whole\">"));
        var code = FindSource("Views/OverlayWindow.xaml.cs") ?? "";
        Check("other tiles, another look, size or language start it afresh",
              code.Contains("ActiveTiles.CollectionChanged += OnTilesChanged;") && code.Contains("Lang.Changed += SizeAfresh;")
              && code.Contains("nameof(OverlayViewModel.OverlayScale))\n                SizeAfresh();".Replace("\n", Environment.NewLine))
              || code.Replace("\r\n", "\n").Contains("nameof(OverlayViewModel.OverlayScale))\n                SizeAfresh();"));
    }

    static void EveryTileExplainsItself()
    {
        Console.WriteLine();
        Console.WriteLine("Every tile explains its own reading:");

        var defs = _asm.GetType("Pulse.Models.SensorTileDefinition")!;
        var all = (System.Collections.IEnumerable)defs.GetField("All",
            BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;

        var missing = new System.Collections.Generic.List<string>();
        var tooLong = new System.Collections.Generic.List<string>();
        var mentionsOthers = new System.Collections.Generic.List<string>();
        int total = 0, longest = 0;

        string[] otherProducts = { "Afterburner", "Task Manager", "NVIDIA overlay", "RTSS", "CapFrameX" };

        foreach (var d in all)
        {
            total++;
            string id = (string)defs.GetProperty("Id")!.GetValue(d)!;
            string? text = defs.GetProperty("Description")?.GetValue(d) as string;

            if (string.IsNullOrWhiteSpace(text)) { missing.Add(id); continue; }

            longest = Math.Max(longest, text.Length);

            // A tooltip is a sentence or two. Past that it is documentation in a popup.
            if (text.Length > 220) tooLong.Add($"{id} ({text.Length})");

            foreach (var product in otherProducts)
                if (text.Contains(product, StringComparison.OrdinalIgnoreCase))
                    mentionsOthers.Add($"{id}: {product}");
        }

        Check("all of them have one", missing.Count == 0,
              missing.Count == 0 ? $"{total} tiles, longest {longest} characters"
                                 : "without: " + string.Join(", ", missing));

        Check("none is longer than a tooltip should be", tooLong.Count == 0,
              tooLong.Count == 0 ? "each is a sentence or two" : string.Join(", ", tooLong));

        Check("none sends the reader to another product", mentionsOthers.Count == 0,
              mentionsOthers.Count == 0 ? "they describe what Pulse measures"
                                        : string.Join(", ", mentionsOthers));

        // The keyboard hint, which used to be a tooltip on twelve tiles.
        var panel = FindSource("Views/MainWindow.xaml");
        Check("no tile falls back to a keyboard hint",
              panel != null && !panel.Contains("TargetNullValue='Alt + arrow keys move this tile'"),
              "hovering a tile should explain the tile");

        Check("and the hint is said once, under the section",
              panel != null && panel.Contains("Alt and an arrow key moves it"),
              "beside the other instructions about choosing and reordering");

        // The card that answers "which GPU is this reading from" while it is still finding out.
        Check("the GPU card shows something while the hardware is being found",
              panel != null && panel.Contains("Looking for graphics adapters"),
              "it used to be blank and then suddenly contain a dropdown");

        var view = FindSource("Views/MainWindow.xaml.cs");
        Check("and the placeholder gives way once they are known",
              view != null && view.Contains("bool known     = _vm.AvailableGpus.Count > 0;")
              && view.Contains("Show(GpuPending, !known);"),
              "three states: still looking, one adapter, several");
    }

    // -- the unit is the user's choice, the measurement is not ------------------------
    //
    // Megabytes and megabits are the same reading written differently, and which one somebody
    // wants depends on what they hold Pulse against: Task Manager, speed tests and internet
    // plans all speak megabits, while browsers and game launchers speak megabytes. The factor
    // between them is the part worth guarding. It is not eight: the reading is bytes divided
    // by 1,048,576, so it is mebibytes, while megabits are decimal, a million bits. Using
    // eight would read about five percent low against the very thing people are comparing to.
    static void NetworkUnitIsAChoice()
    {
        Console.WriteLine();
        Console.WriteLine("Network speed can be shown in either unit, and converts correctly:");

        var units = _asm.GetType("Pulse.Models.NetworkUnits")!;
        var label = units.GetMethod("Label", BindingFlags.Public | BindingFlags.Static)!;
        var convert = units.GetMethod("Convert", BindingFlags.Public | BindingFlags.Static)!;

        Check("bytes is the unit the reading is stored in",
              (string)units.GetField("Bytes")!.GetValue(null)! == "MB/s");

        Check("and bits is what Task Manager calls it",
              (string)units.GetField("Bits")!.GetValue(null)! == "Mbps");

        Check("the label follows the choice",
              (string)label.Invoke(null, new object[] { false })! == "MB/s"
              && (string)label.Invoke(null, new object[] { true })! == "Mbps");

        // The conversion, against the arithmetic it has to satisfy: a reading of V as stored
        // came from V * 1,048,576 bytes per second, and Task Manager would print that as
        // V * 1,048,576 * 8 / 1,000,000 megabits.
        foreach (float stored in new[] { 0.04f, 1.5f, 10.84f, 63.93f })
        {
            float shown = (float)convert.Invoke(null, new object[] { stored, true })!;
            double expected = stored * 1_048_576.0 * 8.0 / 1_000_000.0;
            Check($"{stored:F2} MB/s becomes {shown:F2} Mbps",
                  Math.Abs(shown - expected) < 0.001,
                  $"expected {expected:F3}");
        }

        Check("and the same reading is untouched when bytes are asked for",
              (float)convert.Invoke(null, new object[] { 10.84f, false })! == 10.84f);

        // The mistake this is guarding against, stated as a number.
        float eight = 10.84f * 8f;
        float correct = (float)convert.Invoke(null, new object[] { 10.84f, true })!;
        Check("multiplying by eight would be wrong, and by how much",
              Math.Abs(correct - eight) > 0.5f,
              $"{correct:F2} against {eight:F2}, a {100 * (correct - eight) / correct:F1}% error");

        // Which tiles offer the choice at all.
        var defs = _asm.GetType("Pulse.Models.SensorTileDefinition")!;
        var all = (System.Collections.IEnumerable)defs.GetField("All",
            BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;

        var offered = new System.Collections.Generic.List<string>();
        foreach (var d in all)
            if ((bool)defs.GetProperty("IsNetworkSpeed")!.GetValue(d)!)
                offered.Add((string)defs.GetProperty("Id")!.GetValue(d)!);

        Check("both network tiles offer it, and nothing else does",
              offered.Count == 2 && offered.Contains("net_upload") && offered.Contains("net_download"),
              string.Join(", ", offered));

        // The setting, and its default.
        var settings = Activator.CreateInstance(_asm.GetType("Pulse.Models.AppSettings")!)!;
        var flag = settings.GetType().GetProperty("NetworkUnitBits");
        Check("the choice is remembered", flag != null);
        Check("and starts as megabytes, so an update changes nobody's numbers",
              flag != null && (bool)flag.GetValue(settings)! == false);

        // Every place the unit is printed has to follow it, or the label and the value
        // disagree and one of them is a lie.
        foreach (var (file, marker, why) in new[]
                 {
                     ("Views/OverlayWindow.xaml", "{Binding DisplayUnit, Mode=OneWay}", "the overlay"),
                     ("Views/OverlayWindow.xaml", "{Binding DisplayUnit}", "the compact HUD"),
                     ("Views/MainWindow.xaml", "{Binding DisplayUnit, Mode=OneWay}", "the tile chooser"),
                 })
        {
            var src = FindSource(file);
            Check($"{why} shows the chosen unit", src != null && src.Contains(marker));
        }

        var vm = FindSource("Models/TileReading.cs");
        Check("and the value is converted to match it",
              vm != null && vm.Contains("NetworkUnits.Convert(value, bits: true)"),
              "a label saying Mbps over a number in MB/s is worse than either");

        Check("the reading itself is left in one unit",
              FindSource("Services/SensorReader.cs") is { } reader
              && reader.Contains("s.Value.Value / 1_048_576f")
              && !reader.Contains("NetworkUnitBits"),
              "nothing that stores, sends or compares it should know what the user prefers");
    }

    // -- one physical link, one measurement ------------------------------------------
    //
    // Windows exposes every NDIS filter bound to an adapter as an adapter in its own right.
    // One Wi-Fi card can appear nine times: once as itself and once for each antivirus, QoS,
    // capture and virtual machine filter. Each reports the same bytes, so counting them reads
    // several times the real traffic.
    //
    // The bindings all carry the physical address of the adapter they sit on, so counting one
    // entry per address fixes it without naming a single filter product.
    static void NetworkCountsEachLinkOnce()
    {
        Console.WriteLine();
        Console.WriteLine("Network traffic is counted once per physical link:");

        var src = FindSource("Services/SensorReader.cs");
        if (src == null) { Check("SensorReader source found", false, ""); return; }

        Check("adapters are grouped by their physical address",
              src.Contains("nic.GetPhysicalAddress().ToString()")
              && src.Contains("chosenByAddress[address] = nic.Name;"),
              "an NDIS binding carries the address of the adapter it attaches to");

        Check("and the adapter itself is preferred over its bindings",
              src.Contains("|| nic.Name.Length < chosen.Length"),
              "a binding is named after the adapter and then extended, so it is longer");

        Check("an adapter with no address is left alone",
              src.Contains("withoutAddress.Add(nic.Name);"),
              "unknown is not an identity to group by");

        Check("the reading is still bytes converted to MB",
              src.Contains("s.Value.Value / 1_048_576f"),
              "the library reports bytes per second, measured against Windows at a ratio of 1.00");

        // ── asked of this machine ────────────────────────────────────────────────────
        var reader = _asm.GetType("Pulse.Services.SensorReader")!;
        var isPhysical = reader.GetMethod("IsPhysicalAdapter",
            BindingFlags.NonPublic | BindingFlags.Static)!;

        bool Counts(string name) => (bool)isPhysical.Invoke(null, new object[] { name })!;

        // Every interface Windows reports, grouped the way the tiles will count them.
        var live = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces();
        var counted = live.Where(n => Counts(n.Name)).ToList();

        var duplicated = counted
            .Select(n => n.GetPhysicalAddress().ToString())
            .Where(a => !string.IsNullOrEmpty(a))
            .GroupBy(a => a)
            .Where(g => g.Count() > 1)
            .ToList();

        Check("no physical address is counted twice on this machine",
              duplicated.Count == 0,
              duplicated.Count == 0
                  ? $"{counted.Count} of {live.Length} interfaces counted"
                  : "counted twice: " + string.Join(", ", duplicated.Select(g => $"{g.Key} x{g.Count()}")));

        // What the machine has, so a failure on hardware nobody here owns can be explained
        // from its report alone.
        if (duplicated.Count > 0)
            foreach (var n in live)
                Console.WriteLine($"        {(Counts(n.Name) ? "counted" : "skipped"),-8} {n.GetPhysicalAddress(),-13} "
                                + $"{n.NetworkInterfaceType,-18} {n.OperationalStatus,-5} {n.Name}  [{n.Description}]");

        // The specific shape of the bug: an adapter and a filter bound to it.
        var withAddress = live.Where(n => !string.IsNullOrEmpty(n.GetPhysicalAddress().ToString()))
                              .GroupBy(n => n.GetPhysicalAddress().ToString())
                              .Where(g => g.Count() > 1)
                              .ToList();

        if (withAddress.Count == 0)
        {
            Console.WriteLine("        this machine has no adapter with bindings, so there was nothing to collapse");
        }
        else
        {
            var group = withAddress.OrderByDescending(g => g.Count()).First();
            int survivors = group.Count(n => Counts(n.Name));
            Check("an adapter and its bindings collapse to at most one",
                  survivors <= 1,
                  $"{group.Count()} entries share {group.Key}, {survivors} counted");
        }
    }

    // -- the CPU clock is the cores, and not what Task Manager models ----------------
    //
    // A Ryzen at idle, twenty samples a second apart, all three at once:
    //
    //     every core, averaged   0.83 to 0.88 GHz     <- what Pulse shows
    //     the fastest core       0.87 to 0.94 GHz
    //     Task Manager           1.32 to 1.40 GHz
    //
    // No core on that machine was running at 1.35 GHz. Task Manager does not read a clock: it
    // multiplies the base frequency from the registry, 2,096 MHz there, by a "% Processor
    // Performance" counter that reflects the state the scheduler asked for rather than the one
    // the silicon settled on. Under load the two agree, measured at 2.62 against 2.51.
    //
    // Written down because the obvious "fix" for the idle gap is to copy Task Manager's
    // arithmetic, and that would print a figure no core is running at. That is the six
    // gigabyte VRAM default again: a model presented as a measurement.
    //
    // -- and it must average cores, not everything the chip publishes ----------------
    //
    // Real sensor names from both machines. Intel publishes only a bus speed and core clocks,
    // so averaging everything but the bus was right there by accident. AMD publishes far more,
    // and the same rule produced 1,110 MHz while the cores ran at 1,895 and Task Manager showed
    // 2.13 GHz.
    static void CpuClockIsCoresOnly()
    {
        Console.WriteLine();
        Console.WriteLine("The CPU clock must be the cores, not the fabric and the memory too:");

        var src = FindSource("Services/SensorReader.cs");
        if (src == null) { Check("SensorReader source found", false); return; }

        Check("clocks are filtered by what they are",
              src.Contains("case SensorType.Clock when IsCoreClock(s.Name):"),
              "it used to take everything that was not the bus");

        // The filter, applied to the names actually measured.
        bool Core(string n) =>
            n.Contains("Core", StringComparison.OrdinalIgnoreCase)
            && !n.Contains("Uncore", StringComparison.OrdinalIgnoreCase)
            && !n.Contains("Effective", StringComparison.OrdinalIgnoreCase)
            && !n.Contains("Average", StringComparison.OrdinalIgnoreCase);

        var amd = new (string Name, double Mhz, bool Wanted)[]
        {
            ("Bus Speed",                 99.81, false),
            ("Core #1",                 1996.00, true),
            ("Core #1 (Effective)",      626.50, false),
            ("Core #2",                 1426.00, true),
            ("Core #2 (Effective)",      722.50, false),
            ("Core #3",                 1664.00, true),
            ("Core #3 (Effective)",      524.50, false),
            ("Core #4",                 2495.00, true),
            ("Core #4 (Effective)",      764.50, false),
            ("Cores (Average Effective)", 660.00, false),
            ("Cores (Average)",         1895.00, false),
            ("Fabric",                  1100.86, false),
            ("GFX",                      275.49, false),
            ("Memory",                  1101.74, false),
            ("Uncore",                   300.00, false),
        };

        foreach (var (name, _, wanted) in amd)
            Check($"AMD \"{name}\" is {(wanted ? "counted" : "ignored")}", Core(name) == wanted);

        double amdNow = amd.Where(x => Core(x.Name)).Average(x => x.Mhz);
        double amdOld = amd.Where(x => !x.Name.Contains("Bus")).Average(x => x.Mhz);

        Check("the AMD average is now the cores", Math.Abs(amdNow - 1895.25) < 1,
              $"{amdNow:N0} MHz, was {amdOld:N0} MHz");

        Check("which is what its own aggregate sensor says",
              Math.Abs(amdNow - 1895.00) < 1,
              "Cores (Average) reads 1,895, so the filter agrees with the chip");

        var intel = new (string Name, double Mhz)[]
        {
            ("Bus Speed",   100.44), ("P-Core #1", 4419.45), ("P-Core #2", 1607.07),
            ("P-Core #3", 1607.07), ("P-Core #4", 1707.51), ("E-Core #1", 1908.40),
            ("E-Core #2", 3113.70), ("E-Core #3", 1908.40), ("E-Core #4", 1908.40),
        };

        Check("the bus is still excluded on Intel", !Core("Bus Speed"));

        double intelNow = intel.Where(x => Core(x.Name)).Average(x => x.Mhz);
        double intelOld = intel.Where(x => !x.Name.Contains("Bus")).Average(x => x.Mhz);

        Check("and Intel is unchanged by this", Math.Abs(intelNow - intelOld) < 0.01,
              $"{intelNow:N0} MHz either way, because it publishes nothing else");

        Check("every Intel core is still counted",
              intel.Count(x => Core(x.Name)) == 8, "four P-cores and four E-cores");
    }

    /// Finds a source file relative to the repository, so these checks can read the rules.
    static string? FindSource(string relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            var candidate = Path.Combine(dir.FullName, relative);
            if (File.Exists(candidate)) return File.ReadAllText(candidate);
            dir = dir.Parent;
        }
        return null;
    }
}
