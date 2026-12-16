using System.Globalization;
using System.Text;
using Pulse.Models.Network;

namespace Pulse.Services;

/// <summary>
/// The child process that actually reads the hardware.
///
/// Pulse launches a second copy of itself with --sensor-host and talks to it over the three
/// standard streams: snapshots out, commands in, diagnostics on standard error. The value of
/// the arrangement is entirely in the process boundary. Reading a sensor can raise an access
/// violation from inside a vendor driver, and .NET does not let anything catch that — it ends
/// the process on the spot. Over here that costs a restart nobody sees; in Pulse it took the
/// overlay, the tray icon and the control panel with it.
///
/// The host is deliberately dumb. It holds no settings, keeps no history, and makes no
/// decisions beyond which adapter to read. Everything it needs arrives on the command line or
/// over standard input, so a restarted host is indistinguishable from the one it replaced.
/// </summary>
public static class SensorHost
{
    public const string Argument = "--sensor-host";

    /// Sent once before the first reading, so Pulse can tell a host that is starting up from
    /// one that has died. Not JSON, so the snapshot parser ignores it either way.
    public const string ReadyBanner = "#pulse-sensor-host";

    /// <summary>
    /// Sent once opening the sensors has finished, whether or not it worked.
    /// </summary>
    /// <remarks>
    /// Opening is by far the slowest thing the host does, and on a machine under load it was
    /// measured taking anything from eight to forty-two seconds. Pulse used to time the host's
    /// silence from the moment it started, so a slow open used up the whole allowance and the
    /// host was killed seconds before its first reading, and the replacement then had to open
    /// everything again. One laptop went round that loop for fifteen minutes with no readings.
    /// This tells Pulse the slow part is over, so the two can be given separate allowances.
    /// </remarks>
    public const string OpenedBanner = "#pulse-sensor-host-opened";

    /// <summary>
    /// Runs until standard input closes. Returns the process exit code.
    ///
    /// Never throws: whatever goes wrong here, the useful thing is an orderly exit with a line
    /// on standard error, because Pulse is watching for the exit and will start another one.
    /// </summary>
    public static int Run(string[] args)
    {
        // Both ends speak UTF-8 explicitly. The default here is the console's OEM codepage,
        // which would mangle any adapter name outside ASCII — and the JSON is escaped to ASCII
        // as well, so it takes two independent mistakes to corrupt a reading rather than one.
        TrySetUtf8();

        var stdout = Console.Out;
        var stderr = Console.Error;

        void Log(string level, string message)
        {
            try
            {
                // One line, level first, so Pulse can log it at the right severity. Newlines
                // in the message would look like a second diagnostic, so they are flattened.
                stderr.WriteLine(level + "|" + message.Replace('\r', ' ').Replace('\n', ' '));
                stderr.Flush();
            }
            catch
            {
                // This is the reporting channel. If it is broken there is nowhere to report
                // that it is broken, and trying would recurse.
            }
        }

        using var reader = new SensorReader(Log);

        double interval = ReadInterval(args);

        // What Pulse's tiles need, and what is opened: more while the Sensors page is open.
        var wanted = ReadSubsystems(args);
        var opened = wanted;
        reader.SetSubsystems(opened);
        reader.SetSelectedGpu(ReadOption(args, "--gpu="));

        try
        {
            stdout.WriteLine(ReadyBanner);
            stdout.Flush();
        }
        catch
        {
            // The banner is a courtesy; Pulse treats the first real reading as readiness too.
            // A broken stdout is about to end this process anyway, when the read loop fails.
        }

        reader.Open();

        try
        {
            stdout.WriteLine(OpenedBanner);
            stdout.Flush();
        }
        catch
        {
            // Same as the banner above. The first reading tells Pulse the same thing a moment later.
        }

        // Commands arrive on their own thread. Reading them on the polling thread would mean
        // a command could only be noticed between polls, and a stalled poll would make Pulse
        // look unresponsive to a settings change it had already applied everywhere else.
        var stop = new ManualResetEventSlim(false);
        var pending = new object();
        double? newInterval = null;
        SensorSubsystems? newSubsystems = null;
        string? newGpu = null;
        bool gpuPending = false, rescanPending = false, describePending = false;

        // What each program sends and receives, when Pulse asks for it.
        bool? newNetwork = ReadOption(args, "--network=") == "on";
        using var network = new NetworkWatcher(Log);
        bool wantNetwork = false;
        long networkTriedAt = 0;

        // The Sensors page: on while Pulse keeps asking, off after TreeLapseMs without a word.
        bool treeOn = false;
        long treeAskedAt = 0;

        // Ends the wait between polls early. Only a report request uses it: someone is looking
        // at "Saving..." in the control panel, and at a one-minute refresh they would otherwise
        // wait a minute for it.
        var nudge = new AutoResetEvent(false);

        var commands = new Thread(() =>
        {
            try
            {
                while (true)
                {
                    // Null means Pulse has closed its end, which means Pulse is gone. There is
                    // nothing left to report to, so stop rather than poll hardware forever.
                    var line = Console.In.ReadLine();
                    if (line == null) break;

                    var command = SensorCommand.TryParse(line);
                    if (command == null) continue;

                    lock (pending)
                    {
                        switch (command.Value.Cmd)
                        {
                            case SensorCommand.SetInterval:
                                newInterval = command.Value.Seconds;
                                break;

                            case SensorCommand.SetSubsystems:
                                if (Enum.TryParse<SensorSubsystems>(command.Value.Text, ignoreCase: true, out var parsed))
                                    newSubsystems = parsed;
                                break;

                            case SensorCommand.SelectGpu:
                                newGpu     = command.Value.Text;
                                gpuPending = true;
                                break;

                            case SensorCommand.Rescan:
                                rescanPending = true;
                                break;

                            case SensorCommand.Describe:
                                describePending = true;
                                nudge.Set();
                                break;

                            case SensorCommand.Tree:
                                bool wasOn = treeOn;
                                treeOn = command.Value.Text == "on";
                                treeAskedAt = Environment.TickCount64;
                                if (treeOn && !wasOn) nudge.Set();   // the page wants something to show now
                                break;

                            case SensorCommand.Network:
                                newNetwork = command.Value.Text == "on";
                                break;

                            case SensorCommand.Quit:
                                stop.Set();
                                return;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Log("warn", $"The command channel closed: {ex.GetType().Name}");
            }
            finally
            {
                stop.Set();
            }
        })
        {
            IsBackground = true,
            Name         = "Pulse sensor host commands",
        };

        commands.Start();

        // The set of graphics adapters as it was when sensors were opened. Any difference from
        // this means the device list the sensor library built is out of date.
        var adapters = DisplayAdapters.Signature();
        long adaptersCheckedAt = Environment.TickCount64;

        // Sensors that would not open get another chance, for as long as Pulse runs.
        //
        // Open gives up after three attempts across about six seconds. That is the right
        // amount of patience for a driver that is nearly ready and none at all for one that
        // arrives a moment later, and the case it was written for is the reboot straight after
        // installation. Without this, six seconds decided the whole session: every tile read
        // "--" until somebody restarted Pulse, and nothing was going to try again.
        //
        // Half a minute apart, because a driver that is not there does not become there in two
        // seconds, and each attempt closes and rebuilds the library.
        const int OpenRetryMs = 30_000;
        long lastOpenRetry = Environment.TickCount64;

        while (!stop.IsSet)
        {
            var pollStarted = Environment.TickCount64;
            bool rescan = false;
            bool? countNetwork;

            if (!reader.IsReady && pollStarted - lastOpenRetry >= OpenRetryMs)
            {
                lastOpenRetry = pollStarted;
                reader.Retry();
            }

            lock (pending)
            {
                if (newInterval is { } seconds)      { interval = Clamp(seconds); newInterval = null; }
                if (newSubsystems is { } subsystems) { wanted = subsystems; newSubsystems = null; }

                if (treeOn && pollStarted - treeAskedAt > SensorCommand.TreeLapseMs)
                {
                    treeOn = false;
                    Log("info", "The Sensors page stopped asking; the sensor tree is no longer sent.");
                }

                // The page shows everything this PC reports, so while it is open the groups it
                // needs are opened as well as the tiles' own. Never the library's memory group:
                // RAM is read from Windows (SensorReader.Apply says why).
                var want = treeOn ? wanted | TreeSubsystems : wanted;
                if (want != opened) { opened = want; reader.SetSubsystems(opened); }
                if (gpuPending)                      { reader.SetSelectedGpu(newGpu); gpuPending = false; }
                if (rescanPending)                   { rescan = true; rescanPending = false; }
                countNetwork = newNetwork; newNetwork = null;
            }

            if (countNetwork is { } count) { wantNetwork = count; networkTriedAt = 0; if (!count) network.Stop(); }

            // Tried again every minute: what refuses it, such as every trace session Windows
            // allows being in use, can pass.
            if (wantNetwork && !network.IsRunning && (networkTriedAt == 0 || pollStarted - networkTriedAt >= 60_000))
            {
                networkTriedAt = Math.Max(1, pollStarted);
                network.Start();
            }

            // Every few seconds rather than every poll: asking DXGI is cheap but not free, and
            // a card being switched off is not something anyone does twice a second.
            if (Environment.TickCount64 - adaptersCheckedAt >= 5000)
            {
                adaptersCheckedAt = Environment.TickCount64;

                var now = DisplayAdapters.Signature();

                // Null means DXGI could not be asked, which is not the same as the adapters
                // having gone. Acting on it would re-enumerate sensors on a loop.
                if (now != null && adapters != null && now != adapters)
                {
                    Log("info", $"The graphics adapters changed. Was: {DisplayAdapters.Describe(adapters)}. "
                              + $"Now: {DisplayAdapters.Describe(now)}.");
                    rescan = true;
                }

                if (now != null) adapters = now;
            }

            // Outside the lock. A rescan closes and reopens the whole sensor library, which
            // takes seconds on some machines, and holding the lock through it would stall the
            // command thread — the one part that has to keep working when hardware does not.
            if (rescan) reader.Rescan();

            var snapshot = reader.Read();

            // Right after a reading, on this thread, so the report describes the tree exactly as
            // that reading left it and never one the library is halfway through updating.
            bool describe;
            lock (pending) { describe = describePending; describePending = false; }
            string? report = null;
            if (describe)
            {
                try { report = SensorCommand.ReportLine(reader.Describe()); }
                catch (Exception ex) { report = SensorCommand.ReportLine($"The report could not be built: {ex.GetType().Name}: {ex.Message}"); }
            }

            bool sendTree;
            lock (pending) sendTree = treeOn;
            string? treeLine = null;
            if (sendTree)
            {
                try { treeLine = SensorTreeLine.Write(reader.Tree(snapshot.Data)); }
                catch (Exception ex) { Log("warn", $"The sensor tree could not be built: {ex.GetType().Name}"); }
            }

            var networkLine = network.IsRunning ? NetworkLine.Write(network.Take())
                            : wantNetwork ? NetworkLine.Write(NetworkReading.NotCounted) : null;

            var line = SensorProtocol.Serialize(snapshot);
            if (line != null || report != null || treeLine != null || networkLine != null)
            {
                try
                {
                    if (line != null)     stdout.Write(line);
                    if (report != null)   stdout.Write(report);
                    if (treeLine != null) stdout.Write(treeLine);
                    if (networkLine != null) stdout.Write(networkLine);
                    stdout.Flush();
                }
                catch (Exception ex)
                {
                    // Pulse has gone, or the pipe broke. Either way there is nobody to send to.
                    Log("warn", $"Could not send a reading: {ex.GetType().Name}");
                    break;
                }
            }

            // Wait out the remainder of the interval, not the whole of it.
            //
            // The interval is how often readings should arrive, not how long to rest between
            // them. Sleeping the full amount after the work made the real period the interval
            // plus however long a poll took, and a poll is not cheap: reading a discrete GPU
            // can take the better part of a second on a laptop, so "every 0.5s" was delivering
            // a reading every 1.2s. Subtracting the work restores what the setting says, and a
            // poll slower than the interval simply runs back to back.
            var elapsed = Environment.TickCount64 - pollStarted;
            var remaining = (long)(interval * 1000) - elapsed;

            // Interruptible, so a quit or a closed input does not have to wait out a poll, and a
            // report request is answered with a fresh reading straight away.
            if (remaining > 0) WaitHandle.WaitAny(new[] { stop.WaitHandle, nudge }, TimeSpan.FromMilliseconds(remaining));
            if (stop.IsSet) break;
        }

        Log("info", "Sensor host stopping.");
        return 0;
    }

    /// Polls faster than twice a second cost more than they show, and a very long interval
    /// makes the host look hung to the watchdog on the other side.
    private static double Clamp(double seconds) => Math.Clamp(seconds, 0.5, 60);

    private static double ReadInterval(string[] args) =>
        double.TryParse(ReadOption(args, "--interval="), NumberStyles.Float, CultureInfo.InvariantCulture, out var v)
            ? Clamp(v)
            : 2;

    private static SensorSubsystems ReadSubsystems(string[] args) =>
        Enum.TryParse<SensorSubsystems>(ReadOption(args, "--subsystems="), ignoreCase: true, out var s)
            ? s
            : SensorSubsystems.None;

    /// <summary>
    /// Reads --name=value from the command line.
    ///
    /// Written as one argument rather than two so a value can be empty or contain spaces
    /// without a second round of quoting, which matters because adapter identifiers come
    /// straight from a driver and we do not get to choose what is in them.
    /// </summary>
    private static string? ReadOption(string[] args, string prefix)
    {
        foreach (var arg in args)
            if (arg.StartsWith(prefix, StringComparison.Ordinal))
                return arg[prefix.Length..];

        return null;
    }

    /// The groups the Sensors page shows, opened only while it is open. Memory is Pulse's own
    /// reading from Windows, not the library's memory group.
    private const SensorSubsystems TreeSubsystems =
        SensorSubsystems.Cpu | SensorSubsystems.Gpu | SensorSubsystems.Memory |
        SensorSubsystems.Storage | SensorSubsystems.Network | SensorSubsystems.Battery;

    private static void TrySetUtf8()
    {
        // Throws when there is no console and no redirection, which is what happens if someone
        // runs the host by hand. Harmless: nothing is reading it either.
        try { Console.OutputEncoding = new UTF8Encoding(false); } catch { }   // see above
        try { Console.InputEncoding  = new UTF8Encoding(false); } catch { }   // see above
    }
}
