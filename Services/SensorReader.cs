using LibreHardwareMonitor.Hardware;

namespace Pulse.Services;

/// Sensor groups Pulse can ask for. Round-trips through its own ToString, which is how the
/// selection is carried to the sensor host.
[Flags]
public enum SensorSubsystems
{
    None = 0, Cpu = 1, Gpu = 2, Memory = 4, Storage = 8, Network = 16, Battery = 32,
}

/// <summary>
/// Everything that talks to LibreHardwareMonitor, and nothing else.
///
/// This runs in the sensor host process rather than in Pulse, which is the whole point of it.
/// A fault inside a vendor driver library cannot be caught: reading GPU power through a handle
/// belonging to a card that has just been disabled raises an access violation, and .NET
/// terminates the process without running a single handler. Keeping that code over here means
/// the cost is a restarted child and a second of blank tiles rather than Pulse disappearing.
///
/// Deliberately knows nothing about settings, timers, the dispatcher or frame rate. It is
/// given what to read and asked for a reading; everything else is the caller's business. That
/// also makes it the part that can be exercised on its own.
/// </summary>
public sealed class SensorReader : IDisposable
{
    private Computer _computer;
    private readonly UpdateVisitor _visitor = new();
    private readonly Action<string, string>? _log;

    /// Adapters seen so far, keyed by identifier. Accumulated rather than rebuilt: see Publish.
    private readonly Dictionary<string, GpuInfo> _seenGpus = new();

    private SensorSubsystems _subsystems;
    private string? _pinnedGpuId;

    public bool    IsReady { get; private set; }
    public string? Fault   { get; private set; }

    /// <param name="log">Where to send diagnostics. In the host this goes to standard error,
    /// which Pulse folds into its own log — two processes appending to one file lose lines.</param>
    public SensorReader(Action<string, string>? log = null)
    {
        _log = log;
        _computer = new Computer();
    }

    private void Log(string level, string message)
    {
        try { _log?.Invoke(level, message); } catch { }   // the logger itself; nowhere to say so
    }

    // ── Where each reading came from ─────────────────────────────────────────────────

    /// <summary>
    /// For each tile, the sensor or rule its last reading came from. Rebuilt every poll.
    /// </summary>
    /// <remarks>
    /// Pulse picks sensors by name, and those rules have been checked on three machines. When a
    /// tile is wrong on a fourth, the question is always which sensor it took, and before this
    /// the only way to find out was to ask someone to install a second monitoring tool and read
    /// identifiers off its tree. Kept as text built at the moment of choosing, because that is
    /// the only point where the reason is known.
    /// </remarks>
    private readonly Dictionary<string, string> _sources = new(StringComparer.Ordinal);

    private void Source(string tile, string how) => _sources[tile] = how;

    private static string Of(IHardware hw, ISensor s) =>
        $"{hw.Name} > {s.Name} = {(s.Value is { } v ? v.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) : "-")} [{s.Identifier}]";

    /// Network adapters counted in the last reading, so the report can show the rest briefly.
    private readonly HashSet<string> _countedAdapters = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The sensor group a tile needs opened, or null for a tile the host does not read.
    /// </summary>
    /// <remarks>
    /// One list, used both to decide what to open and to explain in diagnostics why a tile got
    /// nothing, so the two cannot disagree.
    /// </remarks>
    public static SensorSubsystems? SubsystemFor(string tileId) => tileId switch
    {
        "cpu_usage" or "cpu_temp" or "cpu_clock" or "cpu_power" => SensorSubsystems.Cpu,
        "gpu_usage" or "gpu_temp" or "gpu_clock" or "gpu_power" or "gpu_vram" => SensorSubsystems.Gpu,
        "cpu_core_max" or "cpu_cores" => SensorSubsystems.Cpu,
        "gpu_hotspot" or "gpu_mem_clock" or "gpu_voltage" => SensorSubsystems.Gpu,
        "ram_used"      => SensorSubsystems.Memory,
        "disk_activity" => SensorSubsystems.Storage,
        "battery"       => SensorSubsystems.Battery,
        "net_upload" or "net_download" => SensorSubsystems.Network,
        // Total power is derived from both chips, so it needs each of them.
        "sys_power"     => SensorSubsystems.Cpu | SensorSubsystems.Gpu,
        _               => null,
    };

    /// <summary>
    /// Everything the sensor library has found, and which of it each tile is using, as text for
    /// the diagnostics file.
    /// </summary>
    /// <remarks>
    /// Touches no hardware. It walks what the library already holds and prints the values from
    /// the last poll, so asking for it cannot wake a sleeping graphics card, and a card that is
    /// asleep is said to be, because its values are from before it slept. Called on the polling
    /// thread, between polls, so it never sees a tree halfway through an update.
    /// </remarks>
    public string Describe()
    {
        var text = new System.Text.StringBuilder();
        var library = typeof(Computer).Assembly.GetName().Version;
        text.AppendLine($"Library    : LibreHardwareMonitor {library}");
        text.AppendLine($"Opened     : {_subsystems}" + (IsReady ? "" : $" (not ready{(Fault is { Length: > 0 } f ? ": " + f : "")})"));
        text.AppendLine("Tile sources, as of the last reading:");

        // Every tile in the catalogue, so one that got nothing says so instead of being absent.
        // Frame rate is captured in the main process, which adds its own line.
        foreach (var tile in Pulse.Models.SensorTileDefinition.All)
        {
            if (tile.Id.StartsWith("fps", StringComparison.Ordinal)) continue;
            var how = _sources.TryGetValue(tile.Id, out var h) ? h
                    : SubsystemFor(tile.Id) is { } needed && !_subsystems.HasFlag(needed) ? "not asked for: no tile on screen needs this group"
                    : "nothing this reading";
            text.AppendLine($"  {tile.Id,-14} {how}");
        }

        text.AppendLine("Everything the library found (only the groups opened above):");
        if (!IsReady) { text.AppendLine("  nothing, the sensors are not open"); return text.ToString(); }

        void Walk(IHardware hw, int depth)
        {
            var pad = new string(' ', 2 + depth * 2);

            // Every filter bound to a network card is listed by the library as an adapter of
            // its own, which on one laptop was 72 entries for two cards. The ones not counted
            // are named, because a doubled figure is explained by which of them should not have
            // been, but their sensors are left out.
            if (hw.HardwareType == HardwareType.Network && !_countedAdapters.Contains(hw.Name))
            {
                text.AppendLine($"{pad}[Network] {hw.Name}  (not counted)");
                return;
            }

            var sleeping = IsGpu(hw.HardwareType) && _sleepSeen.TryGetValue(hw.Name, out var s) && s;
            text.AppendLine($"{pad}[{hw.HardwareType}] {hw.Name}  {hw.Identifier}"
                          + (sleeping ? "  ASLEEP, not read; values are from before it slept" : ""));

            foreach (var sensor in hw.Sensors.OrderBy(x => x.SensorType).ThenBy(x => x.Index))
            {
                var value = sensor.Value is { } v ? v.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) : "-";
                text.AppendLine($"{pad}  {sensor.SensorType,-12} {sensor.Name,-32} {value,12}  {sensor.Identifier}");
            }

            foreach (var sub in hw.SubHardware) Walk(sub, depth + 1);
        }

        try
        {
            foreach (var hw in _computer.Hardware) Walk(hw, 0);
        }
        catch (Exception ex)
        {
            // The tree is the library's, and a report about a broken machine is exactly when it
            // may not walk cleanly. What was written so far is still worth having.
            text.AppendLine($"  stopped part way: {ex.GetType().Name}: {ex.Message}");
        }

        return text.ToString();
    }

    /// <summary>
    /// Everything the library holds, for the Sensors page, as the last reading left it.
    /// </summary>
    /// <remarks>
    /// Touches no hardware, like <see cref="Describe"/>: it walks what the last reading updated.
    /// A graphics adapter that reading did not touch, because it was asleep, is sent as asleep
    /// with no sensors rather than with the values it had before it slept. A sensor a tile was
    /// read from is marked with that tile, from the record each reading keeps of its sources,
    /// so the page needs no second copy of the rules for choosing sensors. RAM is Windows' own
    /// figure (ReadMemory), because the library's memory group is never opened.
    /// </remarks>
    public SensorTree Tree(SensorData data)
    {
        var tree = new SensorTree();
        if (!IsReady) return tree;

        var tileOf = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (tile, how) in _sources)
            if (SourceIdentifier.Match(how) is { Success: true } m) tileOf.TryAdd(m.Groups[1].Value, tile);

        void Add(IHardware hw)
        {
            if (hw.HardwareType == HardwareType.Network && !_countedAdapters.Contains(hw.Name)) return;

            var id = hw.Identifier.ToString();
            var node = new SensorNode
            {
                Id     = id,
                Name   = hw.Name,
                Type   = hw.HardwareType.ToString(),
                Asleep = IsGpu(hw.HardwareType) && !_readThisPoll.Contains(id),
            };
            if (!node.Asleep)
            {
                foreach (var sensor in hw.Sensors.OrderBy(x => x.SensorType).ThenBy(x => x.Index))
                {
                    var sensorId = sensor.Identifier.ToString();
                    node.Sensors.Add(new SensorRow
                    {
                        Id    = sensorId,
                        Name  = sensor.Name,
                        Type  = sensor.SensorType.ToString(),
                        Value = sensor.Value,
                        Tile  = tileOf.GetValueOrDefault(sensorId),
                    });
                }
            }
            tree.Hardware.Add(node);
            foreach (var sub in hw.SubHardware) Add(sub);
        }

        try
        {
            foreach (var hw in _computer.Hardware) Add(hw);
        }
        catch (Exception ex)
        {
            // The library's tree, walked between polls; a page is not worth a fault over.
            Log("warn", $"The sensor tree could not be walked: {ex.GetType().Name}");
        }

        if (data.RamUsed is { } used && data.TotalRamGb > 0)
        {
            tree.Hardware.Add(new SensorNode
            {
                Id = "/ram", Name = "Memory", Type = "Memory",
                Sensors =
                {
                    new SensorRow { Id = "/ram/load", Name = "Memory", Type = "Load", Value = MathF.Round(used / data.TotalRamGb * 100f, 1) },
                    new SensorRow { Id = "/ram/used", Name = "Memory Used", Type = "Data", Value = used, Tile = "ram_used" },
                    new SensorRow { Id = "/ram/available", Name = "Memory Available", Type = "Data", Value = MathF.Max(0, data.TotalRamGb - used) },
                },
            });
        }

        return tree;
    }

    /// The identifier at the end of a source line ("CPU > CPU Package = 62 [/intelcpu/0/temperature/10]").
    private static readonly System.Text.RegularExpressions.Regex SourceIdentifier =
        new(@"\[(/[^\]\s]+)\]", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// Hardware updated by the last reading, so the tree can tell a card that was read from one
    /// that was left asleep.
    private readonly HashSet<string> _readThisPoll = new(StringComparer.Ordinal);

    private void NoteRead(IHardware hw)
    {
        _readThisPoll.Add(hw.Identifier.ToString());
        foreach (var sub in hw.SubHardware) NoteRead(sub);
    }

    public void SetSubsystems(SensorSubsystems subsystems)
    {
        if (subsystems == _subsystems) return;
        _subsystems = subsystems;
        Apply(_computer, subsystems);
    }

    public void SetSelectedGpu(string? id) => _pinnedGpuId = string.IsNullOrEmpty(id) ? null : id;

    private static void Apply(Computer computer, SensorSubsystems s)
    {
        computer.IsCpuEnabled         = s.HasFlag(SensorSubsystems.Cpu);
        computer.IsGpuEnabled         = s.HasFlag(SensorSubsystems.Gpu);
        // Never opened, whatever is asked for. The library's memory group also looks for the
        // RAM sticks by scanning the SMBus through the sensor driver, and on many laptops the
        // touchpad sits on that bus: the scan can freeze it until a restart. Pulse needs none
        // of that; RAM Used comes from Windows, the same call the library itself uses for it
        // (ReadMemory).
        computer.IsMemoryEnabled      = false;
        computer.IsStorageEnabled     = s.HasFlag(SensorSubsystems.Storage);
        computer.IsNetworkEnabled     = s.HasFlag(SensorSubsystems.Network);
        computer.IsBatteryEnabled     = s.HasFlag(SensorSubsystems.Battery);
        computer.IsMotherboardEnabled = false;
    }

    /// <summary>
    /// Opens the sensor library, retrying a few times before giving up.
    ///
    /// The driver is installed by our own installer moments earlier and occasionally is not
    /// ready on the first attempt, particularly on the reboot straight after installation. A
    /// single silent attempt meant Pulse polled empty hardware forever, showing "--" on every
    /// tile with nothing to say why and no way back short of restarting it.
    /// </summary>
    public void Open()
    {
        const int attempts = 3;

        for (int attempt = 1; attempt <= attempts; attempt++)
        {
            try
            {
                _computer.Open();

                IsReady = true;
                Fault   = null;
                Log("info", $"Sensors opened (attempt {attempt}).");
                return;
            }
            catch (Exception ex)
            {
                Log("error", $"Opening sensors failed (attempt {attempt} of {attempts}): {ex.GetType().Name}: {ex.Message}");

                if (attempt == attempts)
                {
                    Fault = "Sensors unavailable. The PawnIO driver may not be installed, "
                          + "or Pulse may not be running as administrator.";
                    return;
                }

                Thread.Sleep(2000 * attempt);
            }
        }
    }

    /// <summary>
    /// One further attempt at opening sensors that are not open, from scratch.
    /// </summary>
    /// <remarks>
    /// <see cref="Open"/> tries three times over about six seconds and then stops, which is the
    /// right shape for startup and the wrong shape for the rest of the session. The case those
    /// three attempts exist for is the reboot straight after installation, where the driver is
    /// still settling; if it settles seven seconds later instead of six, Pulse showed "--" on
    /// every tile until somebody restarted it, and nothing was ever going to try again.
    ///
    /// A fresh Computer rather than another go at the old one, for the same reason a rescan
    /// builds one: the vendor libraries keep state behind it, and that state is part of what
    /// failed.
    /// </remarks>
    public void Retry()
    {
        if (IsReady) return;

        _openRetries++;

        try { _computer.Close(); } catch { }   // it never opened; there may be nothing to close

        _computer = new Computer();
        Apply(_computer, _subsystems);

        try
        {
            _computer.Open();

            IsReady = true;
            Fault   = null;
            _openRetries = 0;

            Log("info", "Sensors opened on a later attempt; readings resume.");
        }
        catch (Exception ex)
        {
            // The first failure, then occasionally. This runs for as long as Pulse does, and a
            // machine with no working driver must not write a line every half minute forever.
            if (_openRetries == 1 || _openRetries % 10 == 0)
                Log("warn", $"Sensors still will not open (attempt {_openRetries}): "
                          + $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    private int _openRetries;

    /// <summary>
    /// How many polls in a row may fail before the reader declares itself unavailable.
    /// </summary>
    /// <remarks>
    /// A single failed poll is ordinary: one device throws, that reading is missing, the next
    /// poll is fine. What was not handled is the same thing failing every time, which produced
    /// a stream of incomplete snapshots all claiming to be ready. Pulse saw a healthy child
    /// answering promptly and had no reason to do anything, while the tiles showed nothing.
    ///
    /// Saying so puts it back on the path that already exists: not ready means the message
    /// reaches the user, and <see cref="Retry"/> rebuilds everything from scratch.
    /// </remarks>
    private const int MaxConsecutiveReadFailures = 5;

    private int _consecutiveReadFailures;

    /// <summary>
    /// Throws away the open sensor library and enumerates the machine again.
    ///
    /// Needed when the set of graphics adapters changes. LibreHardwareMonitor builds its
    /// device list once, at open, so a card that has been switched off is still polled through
    /// handles the driver no longer honours, and a card that has just appeared is not polled at
    /// all. Neither resolves itself.
    ///
    /// A fresh Computer rather than a reopen of the old one, because the vendor libraries keep
    /// their own state behind it and the point of doing this is to be rid of that state.
    /// </summary>
    public void Rescan()
    {
        Log("info", "Re-enumerating hardware.");

        try { _computer.Close(); } catch (Exception ex) { Log("warn", $"Closing sensors before a rescan failed: {ex.GetType().Name}"); }

        _computer = new Computer();
        Apply(_computer, _subsystems);

        IsReady = false;
        Fault   = null;

        // The picker list is rebuilt from here on. Adapters that are genuinely gone should
        // stop being offered, which is the other half of what a rescan is for.
        _seenGpus.Clear();

        // Capacities belong to the adapters that were there a moment ago.
        _dedicatedVram.Clear();

        // And so do the memory counters, whose keys are identifiers Windows reassigns.
        _gpuMemory.Refresh();

        Open();
    }

    // ── Reading ─────────────────────────────────────────────────────────────────────

    /// <summary>
    /// One reading of everything enabled. Frame rate is left empty: that is captured in Pulse
    /// itself, which owns the capture process, and is filled in when the snapshot arrives.
    /// </summary>
    public SensorSnapshot Read()
    {
        var snapshot = new SensorSnapshot { Ready = IsReady, Fault = Fault };
        var data = snapshot.Data;

        if (!IsReady) return snapshot;

        _vendorGpuLoad     = null;
        _vendorGpuLoadFrom = null;
        _adaptersThisPoll  = null;
        _sources.Clear();
        _countedAdapters.Clear();

        // Whether the graphics being read are a card of their own, which decides below whether
        // the processor and graphics figures are two things or one thing counted twice.
        bool chosenIsDiscrete = false;

        try
        {
            var gpus = new List<IHardware>();
            _readThisPoll.Clear();

            var asleep = new HashSet<IHardware>();

            foreach (var hw in _computer.Hardware)
            {
                // A sleeping graphics card is not touched at all, because touching it is what
                // wakes it. Its name still goes on the list, so the picker keeps offering it and the
                // tiles can say it is asleep rather than lose it.
                if (IsGpu(hw.HardwareType) && IsAsleep(hw))
                {
                    asleep.Add(hw);
                    gpus.Add(hw);
                    continue;
                }

                // Accept recurses: UpdateVisitor.VisitHardware updates this device and then
                // visits its children, so the children must not be Accept'ed again below or
                // every subhardware sensor is read twice per poll.
                hw.Accept(_visitor);
                NoteRead(hw);
                ReadHardware(hw, data);
                if (IsGpu(hw.HardwareType)) gpus.Add(hw);

                foreach (var sub in hw.SubHardware)
                {
                    ReadHardware(sub, data);
                    if (IsGpu(sub.HardwareType)) gpus.Add(sub);
                }
            }

            if (_subsystems.HasFlag(SensorSubsystems.Memory)) ReadMemory(data);

            // Before anything asks Windows about a card by name.
            NoteAmbiguousNames(gpus);

            Publish(gpus);

            // Said explicitly, so an empty list can be believed. Only true when graphics were
            // actually enumerated this poll; with every GPU tile switched off they are not,
            // and an empty list then says nothing about what is fitted.
            snapshot.GpusKnown = _subsystems.HasFlag(SensorSubsystems.Gpu);
            snapshot.Gpus = new List<GpuInfo>(_seenGpus.Values);
            snapshot.Gpus.Sort((a, b) => b.IsDiscrete.CompareTo(a.IsDiscrete));

            // Read GPU fields from a single chosen device so temp/power/clock/usage never get
            // mixed across an iGPU and a dGPU on the same poll.
            var chosen = SelectGpu(gpus);
            snapshot.CoveringFor = "";

            // How long the chosen card has been asleep, kept here rather than where it is read,
            // because in Automatic the built-in graphics may be read in its place and that must
            // not restart the card's count.
            if (chosen != null && asleep.Contains(chosen) && IsDiscrete(chosen))
            {
                var cardId = chosen.Identifier.ToString();
                if (_asleepSince is null || _asleepCard != cardId) { _asleepSince = Environment.TickCount64; _asleepCard = cardId; }
            }
            else
            {
                _asleepSince = null;
            }

            // Automatic shows the built-in graphics while the card sleeps, and goes back to the
            // card the moment it wakes. A GPU picked by hand is never swapped: whoever picked
            // it wants that one, asleep included.
            //
            // Not at the first instant of sleep. A laptop card dips into sleep for a second at a
            // time, over and over (see SleepShownAfterMs), and switching on every dip would swap
            // every GPU tile's readings back and forth. Until the card has slept that long its
            // last readings stand, as they always did. A card that has never been read since
            // Pulse started has no last readings to stand, so the switch is immediate.
            bool pinnedHonoured = chosen != null && _pinnedGpuId is { } pin && chosen.Identifier.ToString() == pin;
            if (chosen != null && !pinnedHonoured && _asleepSince is { } since
                && BuiltInGraphics(gpus) is { } builtIn)
            {
                bool heldForCard = _held is { } h && h.Card == _asleepCard;
                if (!heldForCard || Environment.TickCount64 - since >= SleepShownAfterMs)
                {
                    if (_coveringFor != chosen.Name)
                    {
                        _coveringFor = chosen.Name;
                        Log("info", $"{chosen.Name} is asleep; showing {builtIn.Name} until it wakes.");
                    }
                    snapshot.CoveringFor = chosen.Name;
                    chosen = builtIn;
                }
            }
            if (snapshot.CoveringFor.Length == 0 && _coveringFor is { } was)
            {
                _coveringFor = null;
                Log("info", $"No longer showing other graphics in place of {was}.");
            }

            // Graphics built into the processor, when they are the ones on screen, are read even
            // while Windows calls them asleep. They dip into that state for a fraction of a second
            // at a time while the screen holds a still picture, many times an hour, and wake by
            // themselves with nothing touching them. A tile reading "asleep" for the chip that is
            // drawing the screen would be wrong, and it is what 1.3.2 always did.
            //
            // Only the chosen one. Built-in graphics nobody is looking at stay left alone while
            // asleep, as a card does, because whether reading them cuts a dip short was not
            // something that could be measured, and leaving them alone cannot cost anything.
            if (chosen != null && asleep.Contains(chosen) && !IsDiscrete(chosen))
            {
                chosen.Accept(_visitor);
                NoteRead(chosen);
                asleep.Remove(chosen);
            }

            if (chosen != null && asleep.Contains(chosen))
            {
                // Only what Windows already holds, which does not wake the card: how much of its
                // memory is in use. Its own sensors would still hold whatever they read before it
                // slept, and showing those would be an old number dressed as a live one.
                snapshot.ActiveGpuName = chosen.Name;
                chosenIsDiscrete = IsDiscrete(chosen);
                ApplyVideoMemory(chosen, chosenIsDiscrete, data);

                var id = chosen.Identifier.ToString();
                long asleepMs = _asleepSince is { } since2 ? Environment.TickCount64 - since2 : 0;

                if (asleepMs < SleepShownAfterMs && _held is { } held && held.Card == id)
                {
                    // A dip, as far as anyone can tell yet: the card's last readings stand. It is
                    // still not read, so the battery saving is the same either way.
                    data.GpuTemp  = held.Temp;
                    data.GpuPower = held.Power;
                    data.GpuClock = held.Clock;
                    data.GpuUsage = held.Usage;
                    data.GpuTempIsDie = held.TempIsDie;
                    data.GpuHotSpot  = held.HotSpot;
                    data.GpuMemClock = held.MemClock;
                    data.GpuVoltage  = held.Voltage;

                    foreach (var tile in GpuOwnTiles)
                        Source(tile, $"{chosen.Name} has been asleep {asleepMs / 1000.0:0.0} s; showing its last reading until it has slept {SleepShownAfterMs / 1000} s");
                }
                else
                {
                    data.GpuAsleep = true;
                    foreach (var tile in GpuOwnTiles)
                        Source(tile, $"{chosen.Name} is asleep, so it was not read");
                }
            }
            else if (chosen != null)
            {
                snapshot.ActiveGpuName = chosen.Name;
                chosenIsDiscrete = IsDiscrete(chosen);
                ReadGpu(chosen, chosenIsDiscrete, data);

                ApplyWindowsTemperature(chosen.Name, chosenIsDiscrete, data);

                _held = new HeldReading(chosen.Identifier.ToString(),
                    data.GpuTemp, data.GpuPower, data.GpuClock, data.GpuUsage, data.GpuTempIsDie,
                    data.GpuHotSpot, data.GpuMemClock, data.GpuVoltage);
            }
        }
        catch (Exception ex)
        {
            // One misbehaving device aborts the whole enumeration, so unrelated tiles go blank
            // for that cycle. Still swallowed — a monitoring overlay must not fall over because
            // one sensor threw — but recorded, and only once per fault rather than every poll,
            // which at two-second intervals would bury the log in minutes.
            ReportFailure(ex);

            // Failing every time is a different thing from failing once, and it used to look
            // identical from outside: an incomplete reading that still called itself ready.
            if (++_consecutiveReadFailures >= MaxConsecutiveReadFailures)
            {
                _consecutiveReadFailures = 0;

                IsReady = false;
                Fault   = "Sensors stopped responding. Pulse is trying to open them again.";

                Log("error", $"{MaxConsecutiveReadFailures} readings in a row failed; "
                           + "treating sensors as unavailable and reopening them.");
            }

            snapshot.Ready = IsReady;
            snapshot.Fault = Fault;
            return snapshot;
        }

        _consecutiveReadFailures = 0;

        // Two chips are added together. One chip is read once.
        //
        // Where the graphics are part of the processor there is nothing to add: the package
        // reading already contains them. Intel states this in its own domain model, and these
        // are exactly the two registers the sensor library reads for these tiles: the processor
        // figure is MSR_PKG_ENERGY_STATUS and the graphics figure is MSR_PP1_ENERGY_STATUS,
        // and PP1 is a subdomain of PKG. Adding them counted the graphics twice on every
        // machine without a separate card.
        //
        // AMD does not publish which rails its package figure covers, but the same holds, and
        // on an APU its graphics figure has been reported to return the whole chip rather than
        // the graphics part of it, which would make the sum roughly double rather than merely
        // high. Either way, adding is the wrong operation.
        //
        // The package figure is not a fallback. It is the total, taken at the one boundary with
        // a sensor across it. Cores plus graphics is the tempting alternative and is worse: the
        // uncore and memory controller are inside the package and inside neither plane, so that
        // would understate by an amount that moves with the workload.
        //
        // Both figures have to be above zero, not merely present. An unreadable processor power
        // sensor reports 0.0 rather than nothing, which passes a test for having a value and
        // contributes nothing to the sum. With the driver unavailable, CpuPower comes back as
        // 0.0, and the total would be the graphics figure alone wearing a label claiming to be
        // both. Nothing that is running draws no power.
        //
        // A sleeping card is the exception, because it is not running. Windows only lets a
        // laptop card sleep when nothing is using it, and asleep it is switched off, so the
        // processor figure is the total. Without this the tile read "--" for as long as a laptop
        // sat on battery, which looks like Pulse failing rather than the card resting.
        data.SysPower = data.CpuPower is > 0 and { } cpuW
            ? chosenIsDiscrete
                ? data.GpuPower is > 0 and { } gpuW ? cpuW + gpuW
                : data.GpuAsleep ? cpuW
                : null
                : cpuW
            : null;

        Source("sys_power",
            data.CpuPower is not > 0 ? "nothing: the processor's power could not be read"
          : !chosenIsDiscrete        ? "CPU Power alone: the graphics are part of the processor"
          : data.GpuPower is > 0     ? "CPU Power + GPU Power: two chips"
          : data.GpuAsleep           ? "CPU Power alone: the graphics card is asleep"
          :                            "nothing: the graphics card's power could not be read");

        return snapshot;
    }

    private string? _lastFault;
    private int _faultCount;

    private void ReportFailure(Exception ex)
    {
        var signature = ex.GetType().Name + ": " + ex.Message;

        if (signature != _lastFault)
        {
            _lastFault  = signature;
            _faultCount = 1;
            Log("error", $"A sensor read failed; this poll is incomplete. {signature}");
            return;
        }

        if (++_faultCount % 100 == 0)
            Log("warn", $"Same sensor read has now failed {_faultCount} times: {signature}");
    }

    private static bool IsGpu(HardwareType type) =>
        type is HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel;

    /// <summary>
    /// Adds newly seen adapters to the picker list.
    ///
    /// Accumulated between rescans rather than replaced each poll: LibreHardwareMonitor stops
    /// enumerating an integrated GPU entirely while a game has the discrete one active, so
    /// rebuilding from each poll would make the picker empty itself mid-session and reappear
    /// later. Rescan clears it, which is the one moment an adapter can genuinely have gone.
    /// </summary>
    private void Publish(List<IHardware> gpus)
    {
        foreach (var g in gpus)
        {
            var id = g.Identifier.ToString();
            if (_seenGpus.ContainsKey(id)) continue;

            _seenGpus[id] = new GpuInfo
            {
                Id         = id,
                Name       = g.Name,
                IsDiscrete = IsDiscrete(g),
            };
        }
    }

    /// <summary>
    /// Chooses which GPU every GPU tile reads from. An explicit user choice always wins.
    /// Otherwise a graphics card is preferred over graphics built into the processor, then the
    /// adapter with more dedicated video memory, then the vendor. Vendor alone is not a
    /// reliable signal: an AMD APU's Radeon iGPU reports as HardwareType.GpuAmd exactly like a
    /// discrete Radeon does, which previously caused Pulse to lock onto the integrated GPU on
    /// Ryzen laptops that also have an NVIDIA card.
    /// </summary>
    /// <remarks>
    /// Card first, and memory only after it, since 1.3.7. Memory alone comes from the card's
    /// own sensors, and a card that was asleep when Pulse started has never been read, so it
    /// reports none: a laptop with a separate card would then choose its built-in graphics (512
    /// MB) over the card, and only go to the card once something woke it. Whether an adapter is
    /// a card comes from what Windows holds about it, which does not wake it. Showing the
    /// built-in graphics while the card sleeps is now a decision of its own, made in Read.
    /// </remarks>
    private IHardware? SelectGpu(List<IHardware> gpus)
    {
        if (gpus.Count == 0) return null;

        if (_pinnedGpuId is { Length: > 0 })
        {
            foreach (var g in gpus)
                if (g.Identifier.ToString() == _pinnedGpuId) return g;
            // Pinned GPU is gone (eGPU unplugged, driver change) — fall through to auto.
        }

        IHardware? best = null;
        bool  bestCard = false;
        float bestVram = -1f;
        int   bestVendor = -1;

        foreach (var g in gpus)
        {
            bool  card   = IsDiscrete(g);
            float vram   = GetDedicatedVramMb(g);
            int   vendor = VendorRank(g);

            bool better = best is null
                       || (card && !bestCard)
                       || (card == bestCard && (vram > bestVram || (vram == bestVram && vendor > bestVendor)));
            if (better)
            {
                best       = g;
                bestCard   = card;
                bestVram   = vram;
                bestVendor = vendor;
            }
        }

        return best;
    }

    /// <summary>
    /// The graphics built into the processor, which Automatic shows while the card sleeps, or
    /// null on a machine that has none.
    /// </summary>
    /// <remarks>
    /// The one with the most memory of its own if there were ever two, which no laptop has.
    /// Its sleep state does not matter: built-in graphics are read even while Windows calls
    /// them asleep, for the reason given where that is done.
    /// </remarks>
    private IHardware? BuiltInGraphics(List<IHardware> gpus)
    {
        IHardware? best = null;
        float bestVram = -1f;

        foreach (var g in gpus)
        {
            if (IsDiscrete(g)) continue;
            float vram = GetDedicatedVramMb(g);
            if (vram > bestVram) { best = g; bestVram = vram; }
        }

        return best;
    }

    /// The card Automatic is showing the built-in graphics in place of, so the change is logged
    /// once each way rather than every poll.
    private string? _coveringFor;

    /// <summary>
    /// Whether an adapter is a real graphics card rather than graphics built into the
    /// processor. Decides the "Discrete"/"Integrated" label in the GPU picker, and which
    /// adapter is chosen when the user has not picked one.
    ///
    /// Four tests, in order of how much they can be trusted:
    ///
    /// LibreHardwareMonitor marks some integrated adapters in the identifier itself. An Intel
    /// UHD comes through as "/gpu-intel-integrated/...". When it says so, that settles it. It
    /// only ever says so for Intel: the library has no equivalent for AMD, whose integrated
    /// parts are plain "/gpu-amd/" like any Radeon card.
    ///
    ///   No integrated part has ever shipped under NVIDIA, so that settles it too. Worth
    ///   stating outright because an idle laptop card reports no memory figures at all on some
    ///   polls, and a memory test alone would then call an RTX card integrated.
    ///
    ///   Otherwise, how much dedicated video memory Windows says the adapter has. This is what
    ///   separates an AMD APU from a Radeon card, which nothing above can do: the APU's figure
    ///   is the small pool the BIOS reserved, while a card reports its actual memory. The
    ///   vendor sensor cannot be used for this, because it reports that reserved slice as
    ///   though it were a card's own memory, which is exactly how a Radeon 740M came to be
    ///   labelled discrete.
    ///
    /// The boundary is a judgement rather than a fact, and it is worth being honest about where
    /// it fails. Integrated graphics reserve tens to a few hundred megabytes: an Intel UHD 128
    /// MB, a Radeon 740M around 460 MB. Discrete cards still in service carry gigabytes. A
    /// desktop APU configured with a large frame buffer in its BIOS would be read as discrete,
    /// and a very old card with under a gigabyte would be read as integrated. Both are rare,
    /// and both are better than the previous rule, which was wrong for every AMD APU.
    ///
    ///   The vendor sensor remains the last resort for an adapter Windows cannot describe.
    /// </summary>
    private const float IntegratedVramCeilingMb = 1024f;

    private bool IsDiscrete(IHardware gpu)
    {
        if (gpu.Identifier.ToString().Contains("integrated", StringComparison.OrdinalIgnoreCase))
            return false;

        if (gpu.HardwareType == HardwareType.GpuNvidia) return true;

        // Windows' own answer, where it gives one. The display driver marks the integrated half
        // of a hybrid laptop, and that is a statement of fact rather than the inference from
        // memory size below.
        //
        // Consulted here so that one question has one answer. The picker decided integrated or
        // discrete from the tests in this method while the temperature and load code decided it
        // from this flag, and on a machine where the two disagreed the tile could be renamed
        // "GPU Die Temp" for an adapter the picker was calling a graphics card. Only trusted
        // when it says integrated: the flag is about hybrid systems, so a desktop with nothing
        // but an APU can leave it clear, and the memory test below is what catches that.
        if (FindAdapter(gpu.Name) is { Integrated: true }) return false;

        var windowsMb = DedicatedVideoMemoryMb(gpu.Name);
        if (windowsMb > 0) return windowsMb >= IntegratedVramCeilingMb;

        return GetDedicatedVramMb(gpu) > 0;
    }

    /// Dedicated video memory in MB, or 0 for an adapter that only carves out of system RAM.
    /// Integrated graphics report shared memory only ("D3D Shared Memory *"), while a discrete
    /// card reports "GPU Memory Total" and/or "D3D Dedicated Memory Used".
    private static float GetDedicatedVramMb(IHardware gpu)
    {
        float total = 0f, dedicated = 0f;

        foreach (var s in gpu.Sensors)
        {
            if (s.SensorType != SensorType.SmallData || s.Value is null) continue;

            // Exact match so "D3D Shared Memory Total" can never be mistaken for this.
            if (s.Name.Equals("GPU Memory Total", StringComparison.OrdinalIgnoreCase))
                total = s.Value.Value;
            else if (s.Name.Contains("Dedicated Memory", StringComparison.OrdinalIgnoreCase))
                dedicated = MathF.Max(dedicated, s.Value.Value);
        }

        return total > 0f ? total : dedicated;
    }

    /// Tiebreaker only, used when two adapters report the same dedicated memory (usually when
    /// neither reports any). There are no integrated NVIDIA parts in this context.
    private static int VendorRank(IHardware gpu)
    {
        if (gpu.Identifier.ToString().Contains("integrated", StringComparison.OrdinalIgnoreCase))
            return 0;

        return gpu.HardwareType switch
        {
            HardwareType.GpuNvidia => 3,
            HardwareType.GpuAmd    => 2,
            HardwareType.GpuIntel  => 1,
            _                      => 0,
        };
    }

    /// Each adapter's last known sleep state, so a change is logged once rather than every poll.
    private readonly Dictionary<string, bool> _sleepSeen = new(StringComparer.Ordinal);

    /// <summary>
    /// Whether Windows says this graphics adapter is asleep. Unknown counts as awake.
    /// </summary>
    /// <remarks>
    /// Awake is the safe side to be wrong on. A card wrongly read as asleep would stop updating
    /// while it was working; one wrongly read as awake costs only what Pulse always cost.
    /// </remarks>
    private bool IsAsleep(IHardware gpu)
    {
        bool asleep = GpuPower.IsAsleep(gpu.Name) == true;

        // Remembered for every adapter, so the diagnostics report can say which are asleep, but
        // logged only for a graphics card. Built-in graphics change state hundreds of times an
        // hour as a matter of course, and 926 lines of that one morning buried everything else.
        if (!_sleepSeen.TryGetValue(gpu.Name, out var was) || was != asleep)
        {
            _sleepSeen[gpu.Name] = asleep;
            if (IsDiscrete(gpu))
            {
                Log("info", asleep
                    ? $"{gpu.Name} is asleep; Pulse leaves it alone until something wakes it."
                    : $"{gpu.Name} is awake; reading it.");
            }
        }

        return asleep;
    }

    private void ReadHardware(IHardware hw, SensorData data)
    {
        switch (hw.HardwareType)
        {
            case HardwareType.Cpu:     ReadCpu(hw, data);     break;
            case HardwareType.Network: ReadNetwork(hw, data); break;
            case HardwareType.Battery: ReadBattery(hw, data); break;
            case HardwareType.Storage: ReadStorage(hw, data); break;
        }
    }

    private void ReadCpu(IHardware hw, SensorData data)
    {
        float clockSum = 0; int clockCount = 0;
        float usageSum = 0; int usageCount = 0;
        var clockNames = new List<string>();
        ISensor? usageTotal = null;

        // Priority-based temp/power tracking for Intel + AMD compatibility
        // Intel: "CPU Package" (temp), "CPU Package" (power)
        // AMD:   "Core (Tctl/Tdie)" or "Tdie" (temp), "Package" or "PPT" (power)
        // The sensors themselves are kept rather than their values, so the one chosen can be
        // named in diagnostics. Their values do not change between here and the choice below.
        ISensor? tempPackage = null, tempTctl = null, tempFallback = null;
        ISensor? powerPackage = null, powerPpt = null, powerFallback = null;

        // Per logical processor, for CPU Cores, and the library's own busiest, for Busiest Core.
        // The library names them "CPU Core #1 Thread #2" where a core runs two threads and "CPU
        // Core #5" where it runs one, in Windows' order, which is the order of their index.
        var coreLoads = new List<(int Index, float Value)>();
        var coreOf = new Dictionary<int, int>();   // sensor index to the core number in its name
        ISensor? coreMax = null;

        foreach (var s in hw.Sensors)
        {
            if (s.Value is null) continue;

            switch (s.SensorType)
            {
                case SensorType.Temperature:
                    // The graphics block of the die, skipped on purpose. It is not the cores,
                    // so it must not become the processor's reading, and the graphics tile
                    // does not want it either: Task Manager shows the die temperature on its
                    // GPU page, and this sensor sits ten to seventeen degrees below that, so
                    // showing it guarantees Pulse disagrees with the thing people check.
                    if (s.Name.Equals("GFX", StringComparison.OrdinalIgnoreCase)
                        || s.Name.Contains("Graphics", StringComparison.OrdinalIgnoreCase))
                        break;

                    if (s.Name.Contains("Package", StringComparison.OrdinalIgnoreCase))
                        tempPackage = s;
                    else if (s.Name.Contains("Tctl", StringComparison.OrdinalIgnoreCase)
                          || s.Name.Contains("Tdie", StringComparison.OrdinalIgnoreCase))
                        tempTctl = s;
                    else if (tempFallback is null && s.Name.Contains("Core", StringComparison.OrdinalIgnoreCase))
                        tempFallback = s;
                    break;

                case SensorType.Power:
                    if (s.Name.Contains("Package", StringComparison.OrdinalIgnoreCase))
                        powerPackage = s;
                    else if (s.Name.Contains("PPT", StringComparison.OrdinalIgnoreCase))
                        powerPpt = s;
                    else if (powerFallback is null)
                        powerFallback = s;
                    break;

                // Core clocks only, and only the real ones.
                //
                // This used to average every clock the processor published except the bus,
                // which on an Intel chip happens to be nothing but core clocks and was right
                // by luck. An AMD processor publishes far more: alongside four core clocks it
                // reports an "effective" figure per core, two aggregates, and separate clocks
                // for the fabric, the memory controller, the uncore and the integrated
                // graphics. Averaging all fourteen gave 1,110 MHz where the cores were running
                // at 1,895, and Task Manager said 2.13 GHz.
                //
                // Excluded by name: the bus, the "effective" figures, which are averages over
                // idle time and pull the number down, the aggregates, which would double count,
                // and the uncore, which contains the word "core" without being one.
                case SensorType.Clock when IsCoreClock(s.Name):
                    clockSum += s.Value.Value; clockCount++;
                    clockNames.Add(s.Name);
                    break;

                case SensorType.Load when s.Name.Contains("Total", StringComparison.OrdinalIgnoreCase):
                    data.CpuUsage = s.Value;
                    usageTotal = s;
                    break;

                case SensorType.Load when s.Name.Equals("CPU Core Max", StringComparison.OrdinalIgnoreCase):
                    coreMax = s;
                    break;

                case SensorType.Load when s.Name.StartsWith("CPU Core #", StringComparison.OrdinalIgnoreCase):
                    coreLoads.Add((s.Index, s.Value.Value));
                    if (CoreNumber(s.Name) is { } core) coreOf[s.Index] = core;
                    usageSum += s.Value.Value; usageCount++;
                    break;

                case SensorType.Load:
                    usageSum += s.Value.Value; usageCount++;
                    break;
            }
        }

        // Apply priority: Package > Tctl/Tdie > any Core sensor
        var temp  = tempPackage  ?? tempTctl  ?? tempFallback;
        var power = powerPackage ?? powerPpt  ?? powerFallback;
        data.CpuTemp  = temp?.Value;
        data.CpuPower = power?.Value;
        if (temp  != null) Source("cpu_temp",  Of(hw, temp));
        if (power != null) Source("cpu_power", Of(hw, power));

        if (clockCount > 0 && data.CpuClock is null)
        {
            data.CpuClock = MathF.Round(clockSum / clockCount / 1000f, 2);
            Source("cpu_clock", $"{hw.Name} > average of {clockCount} core clocks: {string.Join(", ", clockNames)}");
        }

        if (usageTotal != null)
            Source("cpu_usage", Of(hw, usageTotal));

        if (data.CpuUsage is null && usageCount > 0)
        {
            data.CpuUsage = usageSum / usageCount;
            Source("cpu_usage", $"{hw.Name} > average of {usageCount} load sensors");
        }

        // At most 64 bars: the in-game block has room for that many, and a tile of more would
        // be lines too thin to read. Machines with more threads than that are workstations.
        if (coreLoads.Count > 0)
        {
            data.CpuCoreLoads = coreLoads.OrderBy(c => c.Index).Take(MaxCoreBars).Select(c => c.Value).ToArray();
            // One per core, in the order the cores first appear: only when every thread names its core.
            if (coreOf.Count == coreLoads.Count)
                data.CpuLoadsPerCore = LoadsPerCore(coreLoads.OrderBy(c => c.Index).Select(c => (coreOf[c.Index], c.Value)));
            Source("cpu_cores", $"{hw.Name} > {coreLoads.Count} per-thread load sensors (CPU Core #...)");
        }

        // The library's own figure where it gives one, otherwise the busiest of the bars.
        if (coreMax is not null)
        {
            data.CpuCoreMax = coreMax.Value;
            Source("cpu_core_max", Of(hw, coreMax));
        }
        else if (coreLoads.Count > 0)
        {
            data.CpuCoreMax = coreLoads.Max(c => c.Value);
            Source("cpu_core_max", $"{hw.Name} > the busiest of {coreLoads.Count} per-thread load sensors");
        }
    }

    /// The most bars the CPU Cores tile draws, matching the in-game block's room for them.
    public const int MaxCoreBars = 64;

    private void ReadGpu(IHardware hw, bool discrete, SensorData data)
    {
        // GPU Usage comes from the vendor's own "GPU Core" load in preference to the D3D 3D
        // engine counter, and this is a deliberate reversal of what it used to be.
        //
        // The two measure different things and both are honest. The engine counter is the
        // fraction of wall time the 3D engine had work executing, which is what the Windows
        // scheduler reports and what Task Manager draws. The vendor figure is the share of
        // sample periods in which any kernel was running, which ignores how idle the card was
        // inside those periods.
        //
        // Measured on an RTX 3050 over thirty seconds in a game, all three at once:
        //
        //     D3D 3D       51.4 average, 54.3 peak      Task Manager reads 50.8
        //     GPU Core     88.4 average, 93.0 peak      Afterburner and the NVIDIA overlay
        //
        // So the engine counter agrees with Task Manager almost exactly, and the vendor figure
        // is what every overlay a gamer already runs is showing them. Pulse used to choose Task
        // Manager's, and read low beside Afterburner and the NVIDIA overlay in a game, which is
        // where people compare them.
        //
        // Discrete cards only. A Vega 8 reports its "GPU Core" load as a flat 100.00 whatever
        // the machine is doing: measured at 100 while
        // the engine counter read 8.02 and Task Manager read 8%. Intel graphics report no
        // vendor load at all. So on graphics built into a processor the vendor figure is not a
        // better number, it is not a number, and the engine counter is the only honest one.
        //
        // GPU Usage therefore means the vendor's figure on a discrete card and the engine
        // figure on integrated graphics. That is a real inconsistency, accepted because the
        // alternative is either disagreeing with the tools people hold Pulse against, or
        // reporting a constant 100% on every AMD APU.
        float? d3dEngineLoad = null;
        float? coreLoad      = null;
        ISensor? d3dEngineFrom = null, coreLoadFrom = null;

        foreach (var s in hw.Sensors)
        {
            if (s.Value is null) continue;
            switch (s.SensorType)
            {
                case SensorType.Load when s.Name.Equals("D3D 3D", StringComparison.OrdinalIgnoreCase)
                                       && d3dEngineLoad is null:
                    d3dEngineLoad = s.Value;
                    d3dEngineFrom = s;
                    break;
                // Advanced readings, by the names the library gives them. The hot spot is caught
                // before the general temperature case below, so it can never become GPU Temp
                // whatever order a driver lists its sensors in.
                case SensorType.Temperature when s.Name.Equals("GPU Hot Spot", StringComparison.OrdinalIgnoreCase):
                    data.GpuHotSpot ??= s.Value;
                    Source("gpu_hotspot", Of(hw, s));
                    break;
                case SensorType.Clock when s.Name.Equals("GPU Memory", StringComparison.OrdinalIgnoreCase) && data.GpuMemClock is null:
                    data.GpuMemClock = s.Value;
                    Source("gpu_mem_clock", Of(hw, s));
                    break;
                // NVIDIA calls it "GPU Core Voltage", AMD and Intel "GPU Core". Volts from the
                // library, millivolts on the tile.
                case SensorType.Voltage when s.Name.StartsWith("GPU Core", StringComparison.OrdinalIgnoreCase) && data.GpuVoltage is null:
                    data.GpuVoltage = s.Value.Value * 1000f;
                    Source("gpu_voltage", Of(hw, s) + " (volts, shown in millivolts)");
                    break;
                case SensorType.Temperature when data.GpuTemp is null:
                    data.GpuTemp = s.Value;
                    Source("gpu_temp", Of(hw, s));
                    break;
                case SensorType.Power when data.GpuPower is null:
                    data.GpuPower = s.Value;
                    Source("gpu_power", Of(hw, s));
                    break;
                case SensorType.Clock when s.Name.Contains("Core", StringComparison.OrdinalIgnoreCase) && data.GpuClock is null:
                    data.GpuClock = s.Value;
                    Source("gpu_clock", Of(hw, s));
                    break;
                // Dedicated memory only, and only the first match.
                //
                // A plain "Memory Used" test also catches "D3D Shared Memory Used" and
                // "GPU Memory Used", so whichever the driver happened to enumerate last won.
                // On a hybrid laptop that meant VRAM flipping between the card's own memory
                // and system memory borrowed for sharing, with nothing to indicate which was
                // on screen.
                case SensorType.SmallData when data.GpuVram is null
                                            && IsDedicatedMemorySensor(s.Name, "Used"):
                    data.GpuVram = MathF.Round(s.Value.Value / 1024f, 2);
                    Source("gpu_vram", Of(hw, s));
                    break;
                // Kept only as a fallback for an adapter Windows cannot tell us about; the
                // preferred source is applied after this loop. Not rounded to whole gigabytes
                // any more either, because a rounded capacity turns anything under 512 MB into
                // a total of zero.
                case SensorType.SmallData when data.TotalVramGb == 0
                                            && IsDedicatedMemorySensor(s.Name, "Total"):
                    data.TotalVramGb = s.Value.Value / 1024f;
                    break;
                case SensorType.Load when s.Name.Contains("Core", StringComparison.OrdinalIgnoreCase) && coreLoad is null:
                    coreLoad = s.Value;
                    coreLoadFrom = s;
                    break;
            }
        }

        data.GpuUsage   = d3dEngineLoad ?? coreLoad;
        _vendorGpuLoad  = coreLoad;
        _vendorGpuLoadFrom = coreLoadFrom is null ? null : Of(hw, coreLoadFrom);
        if ((d3dEngineFrom ?? coreLoadFrom) is { } usageFrom) Source("gpu_usage", Of(hw, usageFrom));

        ApplyVideoMemory(hw, discrete, data);
    }

    /// <summary>
    /// How much dedicated memory built-in graphics must have before the sensor library's own
    /// figure, which is that slice alone, is worth showing when Windows' counters are missing.
    /// </summary>
    /// <remarks>
    /// Its only job is to tell a framebuffer stub from a real pool. An Intel UHD reports 128 MB
    /// and uses none of it, with everything it touches coming from the shared pool; an AMD
    /// Vega 8 reports 2,033 MB and genuinely uses it. Both were measured. The boundary sits well
    /// above the first and far below the second, and low enough that an APU configured with a
    /// 512 MB slice in its BIOS still reads as having a real pool.
    /// </remarks>
    private const float RealDedicatedPoolMb = 256f;

    /// <summary>
    /// Fills in the video memory reading, its capacity, and which pool it came from.
    /// </summary>
    /// <remarks>
    /// Windows first, the sensor library second, nothing third.
    ///
    /// Windows publishes both pools for every adapter under "GPU Adapter Memory", which is the
    /// source Task Manager reads, so agreeing with it is the point rather than a coincidence.
    /// The library is kept as a fallback because these counters are absent on old Windows and
    /// on machines whose counter registry has been damaged.
    ///
    /// A graphics card shows its own memory. Built-in graphics show their own and what they
    /// borrow from system memory together, which is what Task Manager calls "GPU memory", and
    /// the tile is renamed to that so nobody has to guess which they are looking at.
    ///
    /// Together since 1.3.7. Before, built-in graphics showed one pool or the other by the size
    /// of their own slice: a Radeon with a 512 MB slice read 0.5 of 0.5 GB, full, while it was
    /// using more from system memory, and an Intel UHD showed only the borrowed part. Two
    /// rules, and neither gave the whole figure.
    /// </remarks>
    private void ApplyVideoMemory(IHardware hw, bool discrete, SensorData data)
    {
        var adapter = FindAdapter(hw.Name);

        float dedicatedTotalMb = adapter?.DedicatedVideoMemoryMb ?? 0f;
        float sharedTotalMb    = adapter?.SharedSystemMemoryMb   ?? 0f;

        // Nothing is known about this adapter, so nothing can be claimed about which pool a
        // reading came from. The sensor library's own figure stands, under its ordinary name.
        if (adapter is null) return;

        bool combined = !discrete;
        var usage = _gpuMemory.Read(adapter.Value.CounterKey);

        // Usage, capacity and the name of the pool are one measurement and are decided
        // together.
        //
        // They were not. If the Windows counters could not be read, the amount in use was left
        // as the sensor library had it, which is dedicated memory; the capacity was still
        // replaced with the shared pool's; and the tile was still renamed "Shared VRAM". The
        // result read as a coherent measurement and was three quarters of one: dedicated usage,
        // shared capacity, and a name belonging to neither.
        if (usage is not { } used)
        {
            // The capacity still applies where the library's figure is a real pool of the
            // adapter's own, since that is what it is measuring: a card's memory, or built-in
            // graphics with a real slice. An Intel stub has nothing worth a total.
            if ((discrete || dedicatedTotalMb >= RealDedicatedPoolMb) && dedicatedTotalMb > 0)
                data.TotalVramGb = dedicatedTotalMb / 1024f;
            return;
        }

        // Both halves or nothing for built-in graphics. Half of a sum shown under the sum's
        // name would be the same three-quarters-of-a-measurement this method exists to avoid.
        float bytes = !combined ? used.DedicatedBytes
                    : used.DedicatedBytes >= 0 && used.SharedBytes >= 0 ? used.DedicatedBytes + used.SharedBytes
                    : -1f;
        if (bytes >= 0) data.GpuVram = MathF.Round(bytes / (1024f * 1024f * 1024f), 2);
        if (bytes >= 0)
            Source("gpu_vram", $"Windows GPU memory counters for {hw.Name}, {(combined ? "own and borrowed together" : "dedicated")} "
                             + $"(dedicated {dedicatedTotalMb:0} MB, shared {sharedTotalMb:0} MB)");

        // The capacity of what is being shown. Zero still means "not known" and is never
        // drawn, so an adapter Windows cannot describe leaves the tile without a total rather
        // than with an invented one.
        float totalMb = combined ? dedicatedTotalMb + sharedTotalMb : dedicatedTotalMb;
        if (totalMb > 0 && (bytes >= 0 || !combined)) data.TotalVramGb = totalMb / 1024f;

        // Said out loud so the tile can be named honestly. Only claimed when there is a
        // reading to label; otherwise the tile keeps its ordinary name and shows nothing.
        data.VramIsShared = combined && data.GpuVram is not null;
    }

    /// <summary>
    /// Fills in the temperature of graphics that publish none of their own, from Windows.
    /// </summary>
    /// <remarks>
    /// Graphics built into a processor commonly have no temperature sensor the sensor library
    /// can read. On the AMD laptop this was written against, the adapter publishes clocks,
    /// loads, memory and voltage and not one temperature.
    ///
    /// Windows still has an answer for some of them, because the display driver reports it,
    /// and that report is what Task Manager's GPU page is drawn from. Asking the same source
    /// means Pulse agrees with Task Manager by construction rather than by resemblance: where
    /// Task Manager shows 71 for a Vega 8, Windows holds 71; where Task Manager shows N/A for
    /// Intel graphics, Windows holds nothing and Pulse shows nothing too.
    ///
    /// Where Windows has nothing either, the processor's temperature is shown, named GPU Die
    /// Temp, because built-in graphics are on the processor's own chip and that is the die's
    /// temperature. Intel graphics are the case: Task Manager shows N/A for them, and until
    /// 1.3.7 Pulse showed nothing too, on the rule that a gap is not filled from elsewhere in
    /// the machine. Automatic shows the built-in graphics while the card sleeps: a laptop that
    /// switches to them should not lose its temperature tile, and the die reading is a true
    /// one under a name that says what it is. Only for built-in graphics; a card is a separate
    /// chip and never gets this.
    ///
    /// The adapter's own sensor is still preferred when it has one. A discrete card reads its
    /// own die directly, that is the figure its vendor's own tools show, and it needs no
    /// second opinion.
    /// </remarks>
    /// <param name="discrete">Whether this is a graphics card rather than part of the
    /// processor, decided once by <see cref="IsDiscrete"/> and passed in.
    ///
    /// Passed rather than read from the adapter's own flag, so that the picker's answer and
    /// this one cannot differ. They could: the picker weighs four tests and this used the
    /// hybrid flag alone, so a machine the two disagreed about would list an adapter as a
    /// graphics card and then rename its temperature tile to say it was part of the
    /// processor.</param>
    private void ApplyWindowsTemperature(string adapterName, bool discrete, SensorData data)
    {
        if (FindAdapter(adapterName) is not { } adapter) return;

        // The vendor's own load, but only from a card that has one worth reading. See the
        // reasoning above ReadGpu: on integrated graphics this figure is either absent or a
        // constant 100, so there the engine counter already in place is the right answer.
        if (discrete && _vendorGpuLoad is { } vendor) data.GpuUsage = vendor;
        if (discrete && _vendorGpuLoad is not null && _vendorGpuLoadFrom is { } vendorFrom)
            Source("gpu_usage", vendorFrom + " (the vendor's figure, preferred on a graphics card)");

        bool hadOwnTemp = data.GpuTemp is not null;
        data.GpuTemp ??= DisplayAdapters.Temperature(adapter.Luid);
        if (!hadOwnTemp && data.GpuTemp is not null)
            Source("gpu_temp", $"Windows, from the display driver for {adapterName} (the card has no temperature sensor of its own)");

        if (!discrete && data.GpuTemp is null && data.CpuTemp is { } die)
        {
            data.GpuTemp = die;
            Source("gpu_temp", $"the processor's temperature, the die {adapterName} is part of (neither it nor Windows gives one of its own)");
        }

        // Said out loud so the tile can be named honestly, and only while there is something
        // to name. On graphics that are part of the processor this reading is the die's, which
        // is why it matches CPU Temp exactly: one piece of silicon, measured once.
        data.GpuTempIsDie = !discrete && data.GpuTemp is not null;
    }

    /// <summary>
    /// The vendor's own load figure for the chosen graphics device, kept aside until the
    /// adapter is known, because whether it can be trusted depends on what kind of adapter
    /// it is. Reset every poll: a figure held over from a previous cycle is a stale reading.
    /// </summary>
    private float? _vendorGpuLoad;

    /// Where <see cref="_vendorGpuLoad"/> came from, for diagnostics. Reset with it.
    private string? _vendorGpuLoadFrom;

    /// <summary>
    /// How long the chosen card must stay asleep before its tiles say so.
    /// </summary>
    /// <remarks>
    /// A laptop card can drop into sleep for a moment and be woken again straight away, over and
    /// over. They last from half a second to a few seconds, and without this GPU Usage and GPU
    /// Temp flicker between "asleep" and their readings. Real sleep lasts minutes. Until this
    /// long has passed the tiles keep the card's last reading, which it took while it was idle
    /// enough to fall asleep, so it is very nearly what the card is doing anyway.
    /// </remarks>
    private const long SleepShownAfterMs = 10_000;

    /// When the chosen card was first seen asleep in its current sleep, and which card it was.
    private long? _asleepSince;
    private string? _asleepCard;

    /// The chosen card's last readings while awake, kept to cover a short dip into sleep.
    private readonly record struct HeldReading(string Card, float? Temp, float? Power, float? Clock, float? Usage, bool TempIsDie,
                                               float? HotSpot, float? MemClock, float? Voltage);

    /// The tiles read from the card itself, which a sleeping card does not answer. Video memory
    /// is not one of them: Windows holds that.
    private static readonly string[] GpuOwnTiles =
        { "gpu_temp", "gpu_power", "gpu_clock", "gpu_usage", "gpu_hotspot", "gpu_mem_clock", "gpu_voltage" };
    private HeldReading? _held;

    /// The adapter Windows knows by this name, or null. Preferring one that has performance
    /// counters, because a machine can list the same adapter twice and only one of the two
    /// carries them.
    /// <summary>
    /// Adapter names this machine has more than one of, where a name no longer identifies a
    /// card. Rebuilt every poll from the devices the sensor library reports.
    /// </summary>
    /// <remarks>
    /// Two identical cards carry identical descriptions, and matching by description then hands
    /// both of them whatever Windows says about the first. Someone with a pair of the same card
    /// would pick the second in the picker and read the first one's memory and temperature,
    /// with nothing to suggest the numbers were not its own.
    ///
    /// Windows offers no key that can be tied back to a sensor library device, so the honest
    /// answer is to stop claiming. Where the name is ambiguous, the readings that come from
    /// Windows are left out and the vendor's own sensors stand alone; those are read through a
    /// handle to a specific card and cannot be confused. Fewer readings, and the ones shown
    /// belong to the card named above them.
    ///
    /// The same description appearing twice in Windows' own list is a different thing and not
    /// ambiguous: one physical card is routinely listed twice, which is why the search below
    /// prefers the entry that carries performance counters.
    /// </remarks>
    private readonly HashSet<string> _ambiguousGpuNames = new(StringComparer.OrdinalIgnoreCase);

    private void NoteAmbiguousNames(List<IHardware> gpus)
    {
        _ambiguousGpuNames.Clear();

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var gpu in gpus)
            if (!seen.Add(gpu.Name))
                _ambiguousGpuNames.Add(gpu.Name);
    }

    /// <summary>
    /// Windows' adapter list for the poll in progress, asked for once rather than per lookup.
    /// </summary>
    /// <remarks>
    /// Enumerating DXGI costs about a millisecond and this is now consulted from three places
    /// per reading rather than two. Cleared at the top of every poll, so an adapter appearing
    /// or disappearing is still noticed on the next one.
    /// </remarks>
    private List<DisplayAdapters.Adapter>? _adaptersThisPoll;

    private DisplayAdapters.Adapter? FindAdapter(string adapterName)
    {
        if (string.IsNullOrWhiteSpace(adapterName)) return null;
        if (_ambiguousGpuNames.Contains(adapterName)) return null;

        DisplayAdapters.Adapter? first = null;

        foreach (var adapter in _adaptersThisPoll ??= DisplayAdapters.All())
        {
            if (!string.Equals(adapter.Description.Trim(), adapterName.Trim(),
                               StringComparison.OrdinalIgnoreCase)) continue;

            first ??= adapter;
            if (_gpuMemory.Read(adapter.CounterKey) != null) return adapter;
        }

        return first;
    }

    private readonly GpuMemoryCounters _gpuMemory = new();

    /// Cached per adapter name. Asking DXGI costs about a millisecond, which is not much until
    /// it happens on every poll. Cleared by Rescan, which is the only time the answer changes.
    private readonly Dictionary<string, float> _dedicatedVram = new(StringComparer.OrdinalIgnoreCase);

    private float DedicatedVideoMemoryMb(string adapterName)
    {
        if (string.IsNullOrWhiteSpace(adapterName)) return 0;

        if (_dedicatedVram.TryGetValue(adapterName, out var cached)) return cached;

        float mb;
        try   { mb = DisplayAdapters.DedicatedVideoMemoryMb(adapterName); }
        catch { mb = 0; }

        _dedicatedVram[adapterName] = mb;
        return mb;
    }

    /// <summary>
    /// Whether a sensor name refers to the adapter's own video memory rather than system
    /// memory it has been lent. Vendors name these differently — "GPU Memory Used",
    /// "D3D Dedicated Memory Used" — but the shared ones consistently say so.
    /// </summary>
    private static bool IsDedicatedMemorySensor(string name, string suffix)
    {
        if (!name.Contains("Memory", StringComparison.OrdinalIgnoreCase)) return false;
        if (!name.Contains(suffix, StringComparison.OrdinalIgnoreCase))   return false;

        return !name.Contains("Shared", StringComparison.OrdinalIgnoreCase)
            && !name.Contains("Virtual", StringComparison.OrdinalIgnoreCase)
            && !name.Contains("System", StringComparison.OrdinalIgnoreCase);
    }

    /// The core a load sensor belongs to, from its name: "CPU Core #3 Thread #2" and "CPU Core #3"
    /// are core 3. Null for any other name.
    internal static int? CoreNumber(string name)
    {
        const string start = "CPU Core #";
        if (!name.StartsWith(start, StringComparison.OrdinalIgnoreCase)) return null;
        int end = start.Length;
        while (end < name.Length && char.IsAsciiDigit(name[end])) end++;
        return end > start.Length && int.TryParse(name.AsSpan(start.Length, end - start.Length), out int core) ? core : null;
    }

    /// One load per core, the average of its threads, in the order the cores first appear.
    internal static float[] LoadsPerCore(IEnumerable<(int Core, float Load)> threads)
    {
        var order = new List<int>();
        var sums = new Dictionary<int, (float Sum, int Count)>();
        foreach (var (core, load) in threads)
        {
            if (!sums.TryGetValue(core, out var s)) { order.Add(core); s = (0, 0); }
            sums[core] = (s.Sum + load, s.Count + 1);
        }
        return order.Take(MaxCoreBars).Select(c => sums[c].Sum / sums[c].Count).ToArray();
    }

    /// <summary>
    /// Whether a clock sensor is one of the processor's cores.
    /// </summary>
    /// <remarks>
    /// Measured names, not guessed. Intel publishes "Bus Speed", "P-Core #n" and "E-Core #n".
    /// AMD publishes "Core #n", "Core #n (Effective)", "Cores (Average)", "Cores (Average
    /// Effective)", "Fabric", "GFX", "Memory" and "Uncore" as well as the bus.
    ///
    /// "Uncore" has to be excluded explicitly because it contains the word.
    /// </remarks>
    private static bool IsCoreClock(string name) =>
        name.Contains("Core", StringComparison.OrdinalIgnoreCase)
        && !name.Contains("Uncore",    StringComparison.OrdinalIgnoreCase)
        && !name.Contains("Effective", StringComparison.OrdinalIgnoreCase)
        && !name.Contains("Average",   StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// RAM in use and installed, from Windows: the same figures Task Manager shows, and the same
    /// call the sensor library makes for its own "Memory Used", in the same units (GiB).
    /// </summary>
    /// <remarks>
    /// Asked of Windows directly so the library's memory group is never opened. That group also
    /// scans the SMBus for the RAM sticks, which can freeze a laptop's touchpad (see Apply).
    /// </remarks>
    private void ReadMemory(SensorData data)
    {
        var status = new MEMORYSTATUSEX { dwLength = (uint)System.Runtime.InteropServices.Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (!GlobalMemoryStatusEx(ref status) || status.ullTotalPhys == 0) return;

        const float GiB = 1024f * 1024f * 1024f;
        float used = (status.ullTotalPhys - status.ullAvailPhys) / GiB;
        float available = status.ullAvailPhys / GiB;
        data.RamUsed = MathF.Round(used, 2);
        data.TotalRamGb = MathF.Round(used + available, 0);
        Source("ram_used", "Windows (GlobalMemoryStatusEx), physical memory in use");
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength, dwMemoryLoad;
        public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX status);

    /// <summary>
    /// Adds an adapter's throughput to the totals, skipping anything that isn't a real
    /// network card.
    ///
    /// Every adapter used to be summed together, so a VPN, a Hyper-V switch or a virtual
    /// display's network stack counted the same packets a second time — the tiles could
    /// report two or three times the traffic actually crossing the wire.
    /// </summary>
    private void ReadNetwork(IHardware hw, SensorData data)
    {
        if (!IsPhysicalAdapter(hw.Name)) return;

        // Every adapter counted, by name, so a doubled figure can be traced to the adapter
        // that should not have been in the sum.
        _countedAdapters.Add(hw.Name);
        foreach (var tile in new[] { "net_upload", "net_download" })
            Source(tile, _sources.TryGetValue(tile, out var so) ? so + ", " + hw.Name : "sum of adapters: " + hw.Name);

        foreach (var s in hw.Sensors)
        {
            if (s.Value is null || s.SensorType != SensorType.Throughput) continue;
            if (s.Name.Contains("Upload", StringComparison.OrdinalIgnoreCase))
                data.NetUpload = (data.NetUpload ?? 0) + s.Value.Value / 1_048_576f;
            else if (s.Name.Contains("Download", StringComparison.OrdinalIgnoreCase))
                data.NetDownload = (data.NetDownload ?? 0) + s.Value.Value / 1_048_576f;
        }
    }

    /// <summary>
    /// The charge left in the battery, as a percentage.
    /// </summary>
    /// <remarks>
    /// One sensor of the eight the library offers for a battery. The others are capacity in
    /// watt-hours, charge and discharge rates, voltage, wear, and an estimated time remaining.
    /// Only the percentage is shown, because it is the one people asked for and the one that
    /// needs no explaining. The time estimate in particular was left out on purpose: it swings
    /// wildly with load, and a tile that reads two hours and then forty minutes a moment later
    /// is the kind of number this project keeps having to remove.
    ///
    /// A machine with no battery reports no battery device at all, so the tile shows nothing
    /// rather than zero. Zero percent is a reading a desktop must never appear to have.
    /// </remarks>
    private void ReadBattery(IHardware hw, SensorData data)
    {
        foreach (var s in hw.Sensors)
        {
            if (s.Value is not { } value) continue;

            if (s.SensorType == SensorType.Level
                && s.Name.Contains("Charge", StringComparison.OrdinalIgnoreCase)
                && data.BatteryLevel is null)
            {
                data.BatteryLevel = value;
                Source("battery", Of(hw, s));
            }
        }
    }

    /// Substrings that mark an adapter as something other than a physical network card.
    private static readonly string[] VirtualAdapterMarkers =
    {
        "virtual", "vethernet", "hyper-v", "vmware", "virtualbox", "loopback",
        "wireguard", "openvpn", "tailscale", "zerotier", "parsec", "npcap",
        "pseudo", "wan miniport", "bluetooth", "tap-windows",
    };

    private static readonly object PhysicalAdapterLock = new();
    private static HashSet<string>? _physicalAdapters;
    private static long _physicalAdaptersFetchedAt;

    /// <summary>
    /// Whether this adapter should count toward network throughput. The list is rebuilt
    /// periodically rather than per poll, since enumerating interfaces is not free and
    /// adapters rarely appear or disappear.
    /// </summary>
    private static bool IsPhysicalAdapter(string name)
    {
        lock (PhysicalAdapterLock)
        {
            long now = Environment.TickCount64;
            if (_physicalAdapters is null || now - _physicalAdaptersFetchedAt > 30_000)
            {
                var (set, enumerated) = BuildPhysicalAdapterSet();

                if (enumerated || _physicalAdapters is null)
                {
                    _physicalAdapters          = set;
                    _physicalAdaptersFetchedAt = now;
                }
                else
                {
                    // The enumeration failed and a good answer is already held, so that one
                    // stands and this is tried again in a few seconds rather than in thirty.
                    //
                    // Replacing it would have meant an empty set, and an empty set is read
                    // below as "count everything" — which puts back the six times overcount
                    // this filter exists to prevent, on a machine where nothing has changed
                    // except that one call to Windows did not answer.
                    _physicalAdaptersFetchedAt = now - 25_000;
                }
            }

            // If nothing survived the filter, something about this machine's naming defeats
            // it — count everything rather than reporting a flat zero.
            return _physicalAdapters.Count == 0 || _physicalAdapters.Contains(name);
        }
    }

    private static (HashSet<string> Set, bool Enumerated) BuildPhysicalAdapterSet()
    {
        // One physical address, one entry. Windows exposes every NDIS filter bound to an
        // adapter as an adapter in its own right, reporting the same bytes over the same
        // wire, and they all carry the physical address of the adapter they sit on. Counted
        // separately, one Wi-Fi card with six things reporting its bytes reads six times the
        // real traffic.
        //
        // The real adapter is the one with the shortest name, because a binding is named
        // after the adapter it attaches to and then extended.
        List<System.Net.NetworkInformation.NetworkInterface> up;

        try
        {
            up = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
                .Where(nic => nic.NetworkInterfaceType is not (System.Net.NetworkInformation.NetworkInterfaceType.Loopback
                                                            or System.Net.NetworkInformation.NetworkInterfaceType.Tunnel)
                           && nic.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up)
                .ToList();
        }
        catch
        {
            // Silent, because there is nothing to report it through: this is static, and in
            // the sensor host, whose only channel out is the instance logger. The caller is
            // told the enumeration did not finish, which is the part that matters. It used to
            // be told nothing, so a failure looked like a machine with no physical adapters,
            // and the caller reads that as "count every adapter" — putting back the six times
            // overcount this filter exists to prevent.
            return (new HashSet<string>(StringComparer.OrdinalIgnoreCase), false);
        }

        var physical = OnePerAddress(up.Where(nic => !LooksVirtual(nic.Name) && !LooksVirtual(nic.Description)));

        // Inside a virtual machine every adapter is virtual, by name as well as in fact: on
        // GitHub's build machines each one says Hyper-V or Virtual, so the filter above left
        // nothing. An empty set means "count everything" to the caller, and there that counted
        // one link five times, once as itself and once for each filter bound to it.
        // The names are no help on such a machine, but the addresses still are.
        if (physical.Count == 0) physical = OnePerAddress(up);

        return (physical, true);

        static HashSet<string> OnePerAddress(IEnumerable<System.Net.NetworkInformation.NetworkInterface> nics)
        {
            var chosenByAddress = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            // Adapters that report no address at all are kept as they are. Deduplicating them
            // against each other would mean treating "unknown" as a shared identity.
            var withoutAddress = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var nic in nics)
            {
                string address = nic.GetPhysicalAddress().ToString();

                if (string.IsNullOrEmpty(address))
                {
                    withoutAddress.Add(nic.Name);
                    continue;
                }

                if (!chosenByAddress.TryGetValue(address, out var chosen)
                    || nic.Name.Length < chosen.Length)
                {
                    chosenByAddress[address] = nic.Name;
                }
            }

            var set = new HashSet<string>(chosenByAddress.Values, StringComparer.OrdinalIgnoreCase);
            set.UnionWith(withoutAddress);
            return set;
        }

        static bool LooksVirtual(string text) =>
            VirtualAdapterMarkers.Any(m => text.Contains(m, StringComparison.OrdinalIgnoreCase));
    }

    private void ReadStorage(IHardware hw, SensorData data)
    {
        float? activity = null;
        ISensor? from = null;
        foreach (var s in hw.Sensors)
        {
            if (s.Value is null || s.SensorType != SensorType.Load) continue;
            if (s.Name.Contains("Used Space", StringComparison.OrdinalIgnoreCase)) continue;
            if (s.Name.Contains("Total", StringComparison.OrdinalIgnoreCase))
            {
                activity = s.Value.Value;
                from = s;
                break;
            }
            if (activity is null) from = s;
            activity ??= s.Value.Value;
        }
        if (activity.HasValue && activity > (data.DiskActivity ?? -1f))
        {
            data.DiskActivity = activity;
            if (from != null) Source("disk_activity", Of(hw, from) + " (the busiest disk)");
        }
    }

    public void Dispose()
    {
        try { _computer.Close(); } catch { }

        // Performance counters hold handles into the counter provider, so they are released
        // rather than left to a finaliser.
        try { _gpuMemory.Dispose(); } catch { }   // shutting down; nothing follows to inform
    }
}

public class UpdateVisitor : IVisitor
{
    public void VisitComputer(IComputer computer) { computer.Traverse(this); }
    public void VisitHardware(IHardware hardware) { hardware.Update(); foreach (var s in hardware.SubHardware) s.Accept(this); }
    public void VisitSensor(ISensor sensor) { }
    public void VisitParameter(IParameter parameter) { }
}
