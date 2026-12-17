# Proves the guards would actually have caught the bugs they claim to.
#
# A guard that passes against the fixed code proves nothing on its own. Each case below checks
# out the real historical version of the file, from the commit where the bug was present, and
# requires the matching guard to fail against it. A guard that passes here is not testing
# anything and should be rewritten.

import re
import shutil
import subprocess
import sys
import tempfile
from pathlib import Path

TESTS = Path(__file__).resolve().parent
REPO = TESTS.parents[1]

# Everything the guards read. Whichever of these existed at a given commit gets extracted.
WATCHED = [
    "Resources/Network/countries.bin",
    "THIRD-PARTY-NOTICES.txt",
    "setup.iss",
    "Pulse.csproj",
    "App.xaml.cs",
    "Services/HardwareService.cs",
    "Services/SensorHost.cs",
    "Services/SensorReader.cs",
    "Services/DisplayAdapters.cs",
    "Resources/Styles.xaml",
    "Models/NetworkUnits.cs",
    "ViewModels/OverlayViewModel.cs",
    "Services/SensorSnapshot.cs",
    "Views/MainWindow.xaml",
    "Views/MainWindow.xaml.cs",
    "Services/StartupTask.cs",
    "Services/FpsService.cs",
    "Services/TraceSessionCleanup.cs",
    "Services/UpdateService.cs",
    "ViewModels/SettingsViewModel.cs",
    "Views/OverlayWindow.xaml",
    "Views/OverlayWindow.xaml.cs",
    "Services/LogService.cs",
]

# And every file the guards read, taken from guards.py itself. A guard reading a file left out of
# the scratch copy fails there whether or not its fault is put back, so its "catches it" would
# prove nothing.
WATCHED += sorted({p for p in re.findall(r'src\.text\("([^"]+)"\)',
                                         (Path(__file__).resolve().parent / "guards.py").read_text(encoding="utf-8-sig"))
                   if p not in WATCHED})

CASES = [
    ("8b2e845", "no environment variables in Exec parameters",
     "the uninstall kill filter that matched no process, shipped in 1.1.0 to 1.2.0"),

    ("0e3ee52~1", "the .NET runtime version is pinned",
     "shipping whichever runtime patch the SDK happened to pick"),

    ("6eac984", "our own entry point is still selected",
     "the sensor host loading the whole UI resource tree"),

    ("6eac984", "frame capture is created before the sensor service",
     "a DispatcherTimer built on a thread with no message loop"),

    ("6eac984", "readings only touch frame capture once it exists",
     "the same hazard, from the other side"),

    ("3508021", "the GPU selection is not bound two way",
     "a displayed fallback silently becoming a permanent pin"),

    ("3508021", "the poll interval measures the period, not the gap",
     "0.5s delivering a reading every 1.2s"),

]

# Guards protecting something that never shipped broken have no historical counterexample, so
# they are proven the other way round: reintroduce the fault into the current source and
# require the guard to notice. Same standard, different direction.
MUTATIONS = [
    # Open the library's memory group again, and it scans the SMBus where a laptop's touchpad sits.
    ("Services/SensorReader.cs",
     "computer.IsMemoryEnabled      = false;",
     "computer.IsMemoryEnabled      = s.HasFlag(SensorSubsystems.Memory);",
     "the sensor library's memory group is never opened",
     "a Ryzen laptop's cursor frozen until a restart as soon as Pulse started"),

    # Rank by memory alone again, and a card asleep since start loses to built-in graphics.
    ("Services/SensorReader.cs",
     "|| (card && !bestCard)",
     "|| false",
     "Automatic prefers a graphics card even while it has never been read",
     "a Ryzen laptop showing its built-in Radeon instead of its RTX 3050"),

    # Swap a GPU picked by hand too, and someone's choice is overridden.
    ("Services/SensorReader.cs",
     "!pinnedHonoured && _asleepSince is { } since",
     "_asleepSince is { } since",
     "never a GPU picked by hand",
     "a GPU chosen in settings swapped for another while it sleeps"),

    # Swap on the first instant of sleep, and every dip swaps every GPU tile.
    ("Services/SensorReader.cs",
     "!heldForCard || Environment.TickCount64 - since >= SleepShownAfterMs",
     "true",
     "only after the card has slept, not on a dip",
     "GPU tiles swapping between two chips each time the card dips"),

    # Miss the hot spot by name and it falls through to the general case, so a driver listing it
    # first puts the hottest point on the GPU Temp tile.
    ("Services/SensorReader.cs",
     's.Name.Equals("GPU Hot Spot", StringComparison.OrdinalIgnoreCase)',
     's.Name.Equals("GPU Hotspot", StringComparison.OrdinalIgnoreCase)',
     "the hot spot never becomes GPU Temp",
     "GPU Temp reading the hottest point on a driver that lists it first"),

    # Forget the advanced readings when the card sleeps, and they show its last values as live.
    ("Services/SensorSnapshot.cs",
     "d.GpuHotSpot = d.GpuMemClock = d.GpuVoltage = null;",
     "",
     "a sleeping card's advanced readings say asleep",
     "a sleeping card's hot spot and voltage shown as if live"),

    # Point the log back at the real folder, and every suite writes test lines into it.
    ("Services/LogService.cs",
     'Path.Combine(DataFolder.Root, "logs")',
     'Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Refora", "Pulse", "logs")',
     "only Pulse itself writes to the real Pulse folder",
     "test lines in a running Pulse's log"),

    # Send a card's sensors whatever state it is in, and the page shows its old values as live.
    ("Services/SensorReader.cs",
     "if (!node.Asleep)",
     "if (true)",
     "the Sensors window never shows a sleeping card's old values as live",
     "a sleeping card's last readings shown as current in the Sensors window"),

    # Forget the lapse, and a panel that closed without saying so leaves the tree on forever.
    ("Services/SensorHost.cs",
     "if (treeOn && pollStarted - treeAskedAt > SensorCommand.TreeLapseMs)",
     "if (false)",
     "the tree is sent only while the page asks",
     "every sensor read and sent forever after the panel went away"),

    # Let the update dot's glow run for ever again, download or not.
    ("Views/MainWindow.xaml",
     '<StopStoryboard BeginStoryboardName="DownloadGlow"/>',
     "",
     "MainWindow.xaml runs no animation forever unless something on screen needs it",
     "the panel redrawing all the time for a glow nobody can see"),

    # Stop listening for Windows ending the session.
    ("App.xaml.cs",
     "Microsoft.Win32.SystemEvents.SessionEnding += OnWindowsSessionEnding;",
     "",
     "a Windows restart is not logged as a crash",
     "every restart logged as a crash"),

    # Place a corner overlay 2 px in again, where its flat sides no longer meet the edge.
    ("Views/OverlayWindow.xaml.cs",
     "const int margin = 0;",
     "const int margin = 2;",
     "the window overlay joins the screen's edge where the in-game overlay does",
     "a corner overlay drawn flush with an edge it does not touch"),

    # Let the straight line run past the screen's edges.
    ("Views/OverlayWindow.xaml.cs",
     "if (BarPanel.Visibility == Visibility.Visible && width > work.Width)",
     "if (false)",
     "the straight overlay never runs off its screen, and games follow it",
     "readings off both sides of a small screen"),

    # Minimize the Sensors window and leave it asking for every sensor.
    ("Views/SensorsWindow.xaml.cs",
     "if (WindowState == WindowState.Minimized) _vm.Pause(); else _vm.Resume();",
     "_vm.Resume();",
     "the Sensors window stops asking when it is not on screen",
     "every sensor read and sent while the window is minimized"),

    # Anchor under any taskbar again, and a demoted one takes the overlay's topmost with it.
    ("Views/OverlayWindow.xaml.cs",
     "if (taskbar != IntPtr.Zero && (GetWindowLong(taskbar, GWL_EXSTYLE) & WS_EX_TOPMOST) != 0\n",
     "if (taskbar != IntPtr.Zero\n",
     "the overlay anchors under the taskbar only while the taskbar is on top",
     "the overlay behind everything while something is full screen on its display"),

    # Anchor under the taskbar wherever it is, over the overlay or not.
    ("Views/OverlayWindow.xaml.cs",
     "\n                && Overlaps(hwnd, taskbar))",
     ")",
     "the overlay anchors under the taskbar only while the taskbar is on top",
     "the overlay sinking with a taskbar that sank below ordinary windows"),

    # Stop checking for an ordinary window above the overlay.
    ("Views/OverlayWindow.xaml.cs",
     "if (insertAfter != HWND_TOPMOST && OrdinaryWindowAbove(hwnd))",
     "if (false)",
     "an ordinary window above the overlay makes it take the top",
     "Edge staying over the overlay"),

    # Show the sensors' own battery figure again.
    ("Services/HardwareService.cs",
     "data.BatteryLevel = level;",
     "",
     "the battery tile shows Windows' own percentage",
     "9 % on the tile at 80 % on the taskbar"),

    # Hide the looks until Compact is on again.
    ("Views/MainWindow.xaml",
     '<StackPanel Margin="18,14,18,16">\n                                <TextBlock Text="{v:T \'Overlay look\'}"',
     '<StackPanel Margin="18,14,18,16" Visibility="{Binding IsCompactMode, Converter={StaticResource BoolToVis}}">\n                                <TextBlock Text="{v:T \'Overlay look\'}"',
     "the overlay's three looks are offered side by side",
     "the straight overlay out of sight"),

    # Let the empty panel go to no alpha at all again.
    ("ViewModels/OverlayViewModel.cs",
     "public double CompactPanelOpacity => Math.Max(_backgroundOpacity, GrabFloor);",
     "public double CompactPanelOpacity => _backgroundOpacity * 0.82;",
     "an empty panel can still be grabbed",
     "the overlay's empty space letting the mouse through"),

    # Move by slider without taking the new shape.
    ("Views/OverlayWindow.xaml.cs",
     "if (Reshape()) SavePosition(writeToDisk: persist);",
     "",
     "the position sliders reshape the overlay as they move it",
     "the corner shape in the middle of the screen after a slider"),

    # Log the cancelled update at exit as an error again.
    ("Services/InGame/InGameOverlayService.cs",
     "catch (OperationCanceledException) when (ShuttingDown()) { }",
     "",
     "closing Pulse is not logged as an in-game overlay error",
     "an error on every exit"),

    # Draw with the graphics card again.
    ("App.xaml.cs",
     "System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;",
     "",
     "Pulse's windows are drawn in software",
     "twice the memory and the graphics card kept busy"),

    # Stop measuring when Pulse's own window comes in front again.
    ("Services/FpsService.cs",
     "if (pid == (uint)Environment.ProcessId && _foregroundPid != 0) return;",
     "",
     "a Pulse window in front keeps the game's frame rate",
     "FPS blank on the Games page"),

    # Count the wait from the moment the game is in front again.
    ("Services/InGame/InGameOverlayService.cs",
     "_readySince[pid] = since = StartedAt(pid);",
     "_readySince[pid] = since = DateTime.UtcNow;",
     "the wait before the in-game overlay goes in counts from the game's start",
     "ten more seconds for a game already running"),

    ("Views/PulseStyles.xaml",
     '<ScrollContentPresenter CanContentScroll="{TemplateBinding CanContentScroll}"/>',
     '<ScrollContentPresenter/>',
     "a long list builds only the rows on screen",
     "every row of a list built at once"),

    ("Views/SensorsWindow.xaml",
     'ItemsSource="{Binding SearchedParts}"',
     'ItemsSource="{Binding Parts}"',
     "the sensor search is built only when searching",
     "every sensor built behind the overview"),

    # Back to pixels.
    ("Views/MainWindow.xaml",
     'Value="{Binding OverlayXPercent, Mode=TwoWay}"',
     'Value="{Binding OverlayX, Mode=TwoWay}"',
     "the position sliders move in percent of the room",
     "a pixel count on the slider"),

    # Shape the overlay only once it is dropped.
    ("Views/OverlayWindow.xaml.cs",
     "        SavePosition(writeToDisk: false);\n        Reshape();",
     "        SavePosition(writeToDisk: false);",
     "a dragged overlay is pulled onto a near edge and shaped there",
     "the edge shape only after letting go"),

    # Resize from the grip and leave the slider where it was.
    ("Views/OverlayWindow.xaml.cs",
     "ViewModels.SettingsViewModel.Instance.FollowOverlayScale();",
     "",
     "the slider follows the grip",
     "the Size slider showing one size while the overlay is another"),

    # Show asleep the moment the card dips, and the tiles flicker.
    ("Services/SensorReader.cs",
     "private const long SleepShownAfterMs = 10_000;",
     "private const long SleepShownAfterMs = 0;",
     "a short dip into sleep keeps the last reading",
     "GPU Usage and GPU Temp flickering between asleep and readings every few seconds"),

    # Let built-in graphics on screen be treated as asleep again, and the chip drawing the screen
    # reads "asleep" for a fraction of a second, hundreds of times a day.
    ("Services/SensorReader.cs",
     "            if (chosen != null && asleep.Contains(chosen) && !IsDiscrete(chosen))\n            {\n                chosen.Accept(_visitor);\n                NoteRead(chosen);\n                asleep.Remove(chosen);\n            }\n",
     "",
     "built-in graphics on screen are read even while asleep",
     "an Intel UHD driving the screen labelled asleep 926 times in four hours"),

    # Log every adapter's changes again, and built-in graphics fill the log.
    ("Services/SensorReader.cs",
     "            if (IsDiscrete(gpu))\n            {\n",
     "            {\n",
     "sleep changes are logged only for a graphics card",
     "926 log lines of built-in graphics dipping, one morning, burying everything else"),

    # Say which program in the log, and it goes out with the next bug report.
    ("Services/NetworkWatcher.cs",
     """$"Reading network events ended: error {error}.\"""",
     """$"Reading network events ended: error {error} after {_processes.Find(4)}.\"""",
     "network use is never named in the log",
     "programs and sites written to a file people attach to public bug reports"),

    # Forget the folder, and uninstalling leaves a record of what the connection was used for.
    ("setup.iss",
     'Type: filesandordirs; Name: "{userappdata}\\Refora\\Pulse\\network"\n',
     "",
     "uninstalling deletes the record of network use",
     "a month of sites and programs left behind on a PC Pulse is gone from"),

    # Hide it without stopping it.
    ("Services/NetworkUseService.cs",
     "        HardwareService.Instance.CountNetwork(settings.CountNetworkUse);\n",
     "",
     "switching network use off stops the counting itself",
     "a switch that says off while the counting goes on"),

    # Let an exception out to Windows.
    ("Services/NetworkWatcher.cs",
     "        catch\n        {\n            // One event that could not be read is one event not counted.\n        }\n",
     "        finally { }\n",
     "nothing escapes the network event callback",
     "one odd event ending the sensor host, over and over"),

    # Pack next month's list and leave the notice at this one.
    ("THIRD-PARTY-NOTICES.txt",
     "IP to Country Lite, December 2026",
     "IP to Country Lite, November 2026",
     "the country list's maker is credited, with the list's own month",
     "a credit for a list that is not the one in Pulse"),

    # An ordinary session keeps its filters until the PC restarts.
    ("Services/AppPause.cs",
     "Flags = 1 };",
     "Flags = 0 };",
     "a paused app is let go when Pulse ends, however it ends",
     "a crash leaving a program without internet"),

    ("Services/AppPause.cs",
     "file.Contains('\\\\') && !file.Contains('|')",
     "file.Contains('\\\\')",
     "parts of Windows are never paused",
     "every service in the same host losing its connection"),

    ("Models/Network/NetworkLimit.cs",
     "=> Pause && !IsEverything && IsReached(used)",
     "=> !IsEverything && IsReached(used)",
     "an app is only paused where that was asked for",
     "every app with a limit going offline when it is reached"),

    # Tidy only when a reading arrives, and switching the counting off keeps what it recorded for good.
    ("Services/NetworkUseService.cs",
     "        _applied = true;\n        TidyNow();\n",
     "        _applied = true;\n",
     "old network history is deleted even while the counting is off",
     "a record kept for as long as Pulse is installed"),

    ("Services/NetworkUseService.cs",
     "        NetworkPastService.Instance.Forget();\n        lock (_gate) { History.Clear();",
     "        lock (_gate) { History.Clear();",
     "what was cleared is not brought back from Windows' record",
     "a cleared history filled again"),

    # Remember that it was started, and a session another tool ends is never started again.
    ("Services/NetworkWatcher.cs",
     "public bool IsRunning => _reader is { IsAlive: true };",
     "public bool IsRunning => _reader is not null;",
     "counting ended from outside is noticed and started again",
     "a Network page that says nothing is using the connection, all day"),

    # Refresh the hardware while describing it, and a diagnostics click wakes a sleeping card.
    ("Services/SensorReader.cs",
     "        void Walk(IHardware hw, int depth)\n        {\n",
     "        void Walk(IHardware hw, int depth)\n        {\n            hw.Update();\n",
     "the sensor report reads nothing from the hardware",
     "a diagnostics click waking a sleeping laptop card"),

    # Wait without a limit, and Save diagnostics hangs behind a host that is opening sensors.
    ("Services/HardwareService.cs",
     "waiter.Task.Wait(timeout)",
     "waiter.Task.Wait(-1)",
     "asking for the sensor report has a time limit",
     "Save diagnostics stuck on Saving... behind a host that is still opening sensors"),

    # Drop the section, and reports go back to needing a second round of questions.
    ("Services/LogService.cs",
     "            AppendSensors(report);\n",
     "",
     "the diagnostics file includes the sensor report",
     "every hardware report needing a second round of questions"),

    ("Services/SensorSnapshot.cs",
     "StringEscapeHandling = StringEscapeHandling.EscapeNonAscii,",
     "",
     "every serialiser escapes non-ASCII",
     "an adapter name corrupted by a console codepage"),

    ("Services/SensorSnapshot.cs",
     "Culture              = CultureInfo.InvariantCulture,",
     "",
     "every serialiser is written in the invariant culture",
     "decimal commas on a German or French machine"),

    ("setup.iss",
     "AppId={{B8F3E2A4-9D1C-4F7E-A5B2-3C8D6E9F1A2B}",
     "AppId={{00000000-0000-0000-0000-000000000000}",
     "the application id is unchanged",
     "every existing installation orphaned"),

    ("setup.iss",
     "DisableDirPage=yes",
     "DisableDirPage=auto",
     "the folder page stays disabled",
     "a second copy installed into a different folder"),

    ("setup.iss",
     "CloseApplicationsFilter=Pulse.exe",
     "",
     "Restart Manager is limited to Pulse itself",
     "installs stopping on a file Restart Manager could not judge"),

    ("setup.iss",
     "CloseApplications=yes",
     "CloseApplications=yes\nAppMutex=PulseMonitor_SingleInstance",
     "no AppMutex",
     "the wizard replaced by a dead end telling the user to close Pulse"),

    ("setup.iss",
     '/Query /TN "PulseMonitor" /V /FO LIST',
     '/Query /TN "PulseMonitor" /XML',
     "a format the installer can actually read",
     "UTF-16 output that LoadStringFromFile cannot read"),

    ("setup.iss",
     "    CloseRunningPulse();\n    StopTraceSession();",
     "    StopTraceSession();",
     "uninstalling still closes a running Pulse",
     "locked files and a sensor driver that cannot be removed"),

    # Go by what was ticked on the first install, in an update that asks nothing.
    ("setup.iss",
     "WizardIsTaskSelected('sensordriver') and (not IsPulseUpdating() or DriverIsInstalled())",
     "WizardIsTaskSelected('sensordriver')",
     "an update brings back no driver that was removed",
     "a removed driver coming back with an update"),

    ("setup.iss",
     "if (CurStep = ssDone) and Updating then",
     "if (CurStep = ssInstall) and Updating then",
     "after an update Pulse opens last",
     "Pulse opening while its driver is being replaced"),

    # Deliberately does not name a version. This entry used to say AppVersion=1.3.0, which
    # meant the teeth test stopped finding its target the moment anyone bumped the version,
    # and reported it as a failure of the guard rather than of itself. Prefixing the value
    # leaves it disagreeing with the project whatever the real version happens to be.
    ("setup.iss",
     "AppVersion=",
     "AppVersion=9.9.9-",
     "the project and installer agree on the version",
     "an installer whose version disagrees with the binary inside it"),

    ("Views/MainWindow.xaml",
     "SelectionChanged=\"GpuCombo_SelectionChanged\"",
     "",
     "a real choice still reaches settings",
     "a GPU picker that cannot record what the user picked"),

    ("Services/HardwareService.cs",
     "if (needed.HasFlag(SensorSubsystems.Gpu)) needed |= SensorSubsystems.Cpu;",
     "",
     "pulls in the CPU subsystem",
     "every GPU reading lost on an Intel-only machine"),

    # Leave them out of the installer, and the single file build starts with no native libraries.
    ("setup.iss",
     'Source: "publish\\*.dll"; DestDir: "{app}"; Flags: ignoreversion\n',
     "",
     "native libraries ship beside Pulse.exe",
     "a single file build missing its native libraries"),

    # Bundle them again, and they go back to %TEMP%, where something keeps deleting them.
    ("Pulse.csproj",
     "<IncludeNativeLibrariesForSelfExtract>false</IncludeNativeLibrariesForSelfExtract>",
     "<IncludeNativeLibrariesForSelfExtract>true</IncludeNativeLibrariesForSelfExtract>",
     "native libraries ship beside Pulse.exe",
     "the overlay and shortcuts failing at start because %TEMP% had been cleaned"),

    ("Services/StartupTask.cs",
     "var outputTask = process.StandardOutput.ReadToEndAsync();",
     "string outputEarly = process.StandardOutput.ReadToEnd(); var outputTask = Task.FromResult(outputEarly);",
     "schtasks output is never read synchronously",
     "a hung Task Scheduler blocking forever with the timeout unreachable"),

    ("Views/MainWindow.xaml.cs",
     "await Task.Run(LogService.Export)",
     "LogService.Export()",
     "diagnostics are gathered off the UI thread",
     "the control panel frozen by the button pressed when something is already wrong"),

    ("Services/UpdateService.cs",
     "catch (Exception) when (linked.IsCancellationRequested)",
     "catch (OperationCanceledException)",
     "recognised by its token, not its exception type",
     "a cancelled download reported to the user as a failed one"),

    ("Services/UpdateService.cs",
     "stall.CancelAfter(StallTimeout);",
     "",
     "a download that stops receiving data is abandoned",
     "a half open socket freezing the panel at a percentage forever"),

    ("Services/StartupTask.cs",
     "if (!before.Exists) return true;",
     "",
     "removing a startup task that is not there counts as removed",
     "the startup switch flipping itself back on with no way to turn it off"),

    # Take away the check that a query actually answered and a failed one reads as absence:
    # the toggle moves to off, the task stays, and Pulse starts with Windows while denying it.
    ("Services/StartupTask.cs",
     "if (!before.Known)",
     "if (false)",
     "a startup task that could not be read is not reported as removed",
     "turning startup off reporting success while changing nothing"),

    # Take the discrete test away and every AMD APU reports a flat 100% GPU usage.
    ("Services/SensorReader.cs",
     "if (discrete && _vendorGpuLoad is { } vendor) data.GpuUsage = vendor;",
     "if (_vendorGpuLoad is { } vendor) data.GpuUsage = vendor;",
     "GPU usage takes the vendor's figure only from a discrete card",
     "a Vega 8 reading 100% while Task Manager reads 8%"),

    # Let the two classifiers drift apart again and a machine they disagree about lists an
    # adapter as a graphics card, then renames its temperature tile to say it is part of the
    # processor.
    ("Services/SensorReader.cs",
     "chosenIsDiscrete = IsDiscrete(chosen);\n                ReadGpu(chosen, chosenIsDiscrete, data);",
     "chosenIsDiscrete = !FindAdapter(chosen.Name)?.Integrated ?? true;\n                ReadGpu(chosen, chosenIsDiscrete, data);",
     "one answer decides discrete or integrated, and it is passed to everything",
     "the picker and the tile labels answering the same question differently"),

    # Put the addition back and every machine without a separate graphics card overstates:
    # the package reading already contains the graphics it is being added to.
    ("Services/SensorReader.cs",
     "? chosenIsDiscrete",
     "? true",
     "the processor and graphics figures are added only when they are two chips",
     "the graphics counted twice on every laptop with built-in graphics"),

    # Drop the sleeping-card case and the sum is null whenever a laptop card rests.
    ("Services/SensorReader.cs",
     ": data.GpuAsleep ? cpuW\n",
     "\n",
     "a sleeping graphics card counts as off in CPU+GPU Power",
     "CPU+GPU Power reading -- on every laptop on battery"),

    # Take the later attempts away and a driver that settles a second after the third try costs
    # the whole session: every tile reads "--" until somebody restarts Pulse.
    ("Services/SensorHost.cs",
     "reader.Retry();",
     "",
     "sensors that would not open are tried again later",
     "six seconds deciding whether Pulse works for the rest of the session"),

    # Take this away and a launch that threw before it had a process has nothing to react to:
    # the watchdog's own remedy returns immediately when there is no host to replace.
    ("Services/HardwareService.cs",
     "            RelaunchIfAbsent();",
     "",
     "a host that never started is started again by the watchdog",
     "a machine that could not start the host once never starting it again"),

    # Take it out of the list and a NaN battery reading reaches the formatter and the bar.
    ("Services/SensorSnapshot.cs",
     "        d.BatteryLevel = Clean(d.BatteryLevel);",
     "",
     "the battery reading is sanitised like every other one",
     "a tile reading NaN and a bar clamped to nothing"),

    # Take the notification away and switching to megabits converts the number and leaves the
    # old unit beside it, which at a steady zero never corrects itself.
    ("ViewModels/OverlayViewModel.cs",
     "        OnPropertyChanged(nameof(DisplayValue));\n        OnPropertyChanged(nameof(DisplayUnit));\n        OnPropertyChanged(nameof(CompactLine));\n        OnPropertyChanged(nameof(DisplayLabel));",
     "        OnPropertyChanged(nameof(DisplayValue));\n        OnPropertyChanged(nameof(CompactLine));\n        OnPropertyChanged(nameof(DisplayLabel));",
     "changing the network unit changes the unit on screen",
     "Mbps printed under a label that says MB/s"),

    # Take the cancel away and a corner chosen within 400ms of touching a slider is undone by
    # the write that was already scheduled, which sets the position back to Custom.
    ("ViewModels/SettingsViewModel.cs",
     "        CancelPendingPositionSave();\n\n        var s = SettingsService.Instance.Settings;\n        s.OverlayPosition  = position;",
     "        var s = SettingsService.Instance.Settings;\n        s.OverlayPosition  = position;",
     "choosing a preset cancels a position save that has not happened yet",
     "a preset silently undone a moment after it is clicked"),

    # Put it back to x64compatible and setup runs on ARM64, where the x64 kernel driver cannot
    # load: the install finishes and nothing can be read.
    ("setup.iss",
     "ArchitecturesAllowed=x64os",
     "ArchitecturesAllowed=x64compatible",
     "the installer refuses machines the driver cannot work on",
     "a finished install on ARM64 with no sensor readings at all"),

    # Unbind it and the overlay's one instruction to a user with empty tiles leads nowhere,
    # which is where it led for a long time.
    ("Views/MainWindow.xaml",
     "{Binding SensorFault}",
     "{Binding AppVersionLabel}",
     "and About actually shows it",
     "see About for details, where the details are not"),

    # Hide the card again and a single GPU machine has nothing on screen saying what is read.
    ("Views/MainWindow.xaml.cs",
     "GpuSourceSection.Visibility = System.Windows.Visibility.Visible;",
     "GpuSourceSection.Visibility = System.Windows.Visibility.Collapsed;",
     "the GPU source card is shown even with one graphics adapter",
     "a Ryzen laptop with no way to see which GPU is being read"),

    # Copy Task Manager's arithmetic and the tile prints a figure no core is running at.
    ("Services/SensorReader.cs",
     "IsCoreClock",
     "% Processor Performance",
     "the CPU clock is read from the cores, not modelled from a counter",
     "1.35 GHz on screen while every core sits at 0.85"),

    # Loosen the pattern and the cleanup stops the session a running capture is using.
    ("Services/TraceSessionCleanup.cs",
     '@"^Pulse_[0-9]+$"',
     '@"^Pulse"',
     "only the old naming is stopped, anchored and digits only",
     "stopping PulseMonitor, which is the session a live capture is using"),

    # Remove the cap and a misread listing spawns a process per line.
    ("Services/TraceSessionCleanup.cs",
     "if (found.Count >= MostToStop) break;",
     "",
     "and the count is capped",
     "hundreds of processes spawned from one parsing fault"),

    # Take the wrap away and a long tooltip draws as one line as wide as its text, which is
    # how the 1% Low description ended up lying across the desktop.
    ("Resources/Styles.xaml",
     'TextWrapping="Wrap"',
     '',
     "tooltips wrap instead of running off the screen",
     "a description drawn as a nineteen hundred pixel line outside the window"),

    # The obvious factor, and the wrong one.
    ("Models/NetworkUnits.cs",
     "1_048_576f * 8f / 1_000_000f",
     "8f",
     "megabits are converted with the decimal factor, not eight",
     "network speed reading five percent low against Task Manager"),

    # Convert the number but leave the label, or the other way round, and one of them lies.
    ("Models/TileReading.cs",
     "NetworkUnits.Convert(value, bits: true)",
     "value",
     "the unit shown and the value shown are decided together",
     "a tile labelled Mbps showing a number in MB/s"),

    # Convert where the reading is taken and every consumer of it inherits the preference.
    ("Services/SensorReader.cs",
     "data.NetUpload = (data.NetUpload ?? 0) + s.Value.Value / 1_048_576f;",
     "data.NetUpload = (data.NetUpload ?? 0) + s.Value.Value / 1_048_576f * (SettingsService.Instance.Settings.NetworkUnitBits ? 8f : 1f);",
     "the measurement itself does not know about the preference",
     "the stored reading changing meaning with a display setting"),

    # Group by name instead of address and the filters bound to an adapter come back, each
    # reporting the same bytes over the same wire.
    ("Services/SensorReader.cs",
     "nic.GetPhysicalAddress().ToString()",
     "nic.Name",
     "network adapters are grouped by physical address",
     "one Wi-Fi card counted six times"),

    # Keep whichever entry Windows happens to enumerate first and the tile is named after a
    # filter product rather than the adapter.
    ("Services/SensorReader.cs",
     "|| nic.Name.Length < chosen.Length",
     "",
     "and the adapter is preferred over the filters bound to it",
     "the reading taken from whichever binding was enumerated first"),

    # Take the source away and the graphics temperature comes from nowhere at all.
    ("Services/SensorReader.cs",
     "data.GpuTemp ??= DisplayAdapters.Temperature(adapter.Luid);",
     "",
     "the graphics temperature is asked of Windows, per adapter",
     "graphics with no sensor of their own reading nothing on any machine"),

    # Put the processor back where Windows has no answer, which is what showed a temperature
    # on the Intel laptop that Task Manager does not show at all.
    ("Services/SensorReader.cs",
     "data.GpuTemp ??= DisplayAdapters.Temperature(adapter.Luid);",
     "data.GpuTemp ??= DisplayAdapters.Temperature(adapter.Luid);\n        data.GpuTemp ??= data.CpuTemp;",
     "no processor temperature is put on the graphics tile",
     "a processor temperature shown as the GPU's where Task Manager shows none"),

    # Treat "no temperature" as a temperature and every silent adapter reads zero degrees.
    ("Services/DisplayAdapters.cs",
     "if (perf.Temperature == 0) return null;",
     "",
     "an adapter that reports no temperature is left without one",
     "an adapter with no sensor reading 0 degrees"),

    # Assume the scale and a driver reporting whole degrees shows 47 as 4.7.
    ("Services/DisplayAdapters.cs",
     "bool tenths = max > 0 ? max >= 200 : perf.Temperature >= 200;",
     "bool tenths = true;",
     "the temperature scale is taken from what Windows states",
     "a driver reporting whole degrees showing 47 as 4.7"),

    # Believe anything the kernel puts in the field.
    ("Services/DisplayAdapters.cs",
     "return celsius is > 0f and <= 150f ? celsius : null;",
     "return celsius;",
     "and an implausible temperature is discarded rather than shown",
     "a nonsense value from a driver drawn as a temperature"),

    # Guess integrated from the adapter's name or memory instead of asking Windows.
    ("Services/DisplayAdapters.cs",
     "HybridIntegrated = 1u << 5",
     "HybridIntegratedUnused = 1u << 5",
     "integrated is Windows' answer, not a guess from the adapter's name or memory",
     "deciding integrated from the adapter's name or memory size"),

    # Leak the display kernel handle on every poll.
    ("Services/DisplayAdapters.cs",
     "finally { Close(handle); }",
     "finally { }",
     "every display kernel handle opened is handed back",
     "one leaked kernel handle per poll for as long as Pulse runs"),

    # Take the name away and the session becomes "PresentMon", shared with every other tool.
    ("Services/FpsService.cs",
     "--session_name {TraceSessionName} --stop_existing_session",
     "--stop_existing_session",
     "frame capture uses a trace session of its own",
     "silently killing another tool's frame capture"),

    # Put the process id back and every launch abandons a session that is never cleaned up.
    ("Services/FpsService.cs",
     'internal const string TraceSessionName = "PulseMonitor";',
     'internal static readonly string TraceSessionName = $"Pulse_{Environment.ProcessId}";',
     "and that name is constant, so a leaked session is cleaned up next launch",
     "leaking one ETW session per launch until frame capture dies machine wide"),

    # Remove the warning and a starved capture goes back to being completely silent.
    ("Services/FpsService.cs",
     "        ReportSilentCapture();",
     "",
     "a capture that hears nothing eventually says so",
     "a dead capture producing no log line at all"),

    ("Services/FpsService.cs",
     "!double.IsFinite(ms) || ms <= 0 || ms > 10_000",
     "ms <= 0",
     "a frame time must be finite before it is believed",
     "NaN reaching the tile as a frame rate"),
]


def extract(commit, into):
    """Writes the historical version of each watched file into a scratch directory."""
    written = 0
    for rel in WATCHED:
        result = subprocess.run(["git", "show", f"{commit}:{rel}"],
                                cwd=REPO, capture_output=True)
        if result.returncode != 0:
            continue   # file did not exist at that commit
        target = into / rel
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(result.stdout)
        written += 1
    return written


def run_guards(root):
    """Returns {check name: passed}."""
    result = subprocess.run([sys.executable, str(TESTS / "guards.py"), str(root)],
                            capture_output=True, text=True)
    outcomes = {}
    for line in result.stdout.splitlines():
        m = re.match(r"\s+(PASS|FAIL)\s+(.+?)(?:\s+->.*)?$", line)
        if m:
            outcomes[m.group(2).strip()] = (m.group(1) == "PASS")
    return outcomes


def main():
    print("Do the guards actually bite?\n")

    passed = failed = 0

    for commit, fragment, bug in CASES:
        scratch = Path(tempfile.mkdtemp(prefix="pulse-teeth-"))
        try:
            count = extract(commit, scratch)
            if count == 0:
                print(f"  FAIL  {commit}: nothing could be extracted")
                failed += 1
                continue

            outcomes = run_guards(scratch)

            matching = [(name, ok) for name, ok in outcomes.items() if fragment in name]
            if not matching:
                print(f"  FAIL  no guard matching '{fragment}' ran against {commit}")
                failed += 1
                continue

            name, ok = matching[0]
            if ok:
                print(f"  FAIL  {name}")
                print(f"        passed against {commit}, so it is not testing anything")
                failed += 1
            else:
                print(f"  PASS  {name}")
                print(f"        correctly fails against {commit}: {bug}")
                passed += 1
        finally:
            shutil.rmtree(scratch, ignore_errors=True)

    print("\nReintroducing each fault into the current source:\n")

    # First the copy as it is, undamaged: every guard a mutation names must pass there, or its
    # failure after the damage would prove nothing. That is how a guard reading a file missing
    # from the copy looked like it had teeth.
    scratch = Path(tempfile.mkdtemp(prefix="pulse-teeth-"))
    try:
        for watched in WATCHED:
            source = REPO / watched
            if source.exists():
                (scratch / watched).parent.mkdir(parents=True, exist_ok=True)
                shutil.copy2(source, scratch / watched)
        baseline = run_guards(scratch)
    finally:
        shutil.rmtree(scratch, ignore_errors=True)
    for fragment in sorted({m[3] for m in MUTATIONS}):
        named = [(name, ok) for name, ok in baseline.items() if fragment in name]
        if not named or not all(ok for _, ok in named):
            print(f"  FAIL  '{fragment}' does not pass on the undamaged copy, so damaging it proves nothing")
            failed += 1

    for rel, find, replace, fragment, bug in MUTATIONS:
        scratch = Path(tempfile.mkdtemp(prefix="pulse-teeth-"))
        try:
            # Start from the working tree, then damage exactly one line of it.
            for watched in WATCHED:
                source = REPO / watched
                if not source.exists():
                    continue
                target = scratch / watched
                target.parent.mkdir(parents=True, exist_ok=True)
                shutil.copy2(source, target)

            damaged = scratch / rel
            text = damaged.read_text(encoding="utf-8-sig")
            if find not in text:
                print(f"  FAIL  {fragment}: could not find the line to damage in {rel}")
                failed += 1
                continue
            # A line that appears more than once is damaged at each place in turn, and the guard
            # must fail every time. Damaging only the first passed silently in 1.3.3, when new
            # code repeated a line before the one the guard watches.
            places = [i for i in range(len(text)) if text.startswith(find, i)]
            missed = []
            ran = None
            for at in places:
                damaged.write_text(text[:at] + replace + text[at + len(find):], encoding="utf-8-sig")
                outcomes = run_guards(scratch)
                matching = [(name, ok) for name, ok in outcomes.items() if fragment in name]
                if not matching:
                    ran = None
                    break
                ran = matching[0][0]
                if matching[0][1]:
                    line = text.count(chr(10), 0, at) + 1
                    missed.append(line)

            if ran is None:
                print(f"  FAIL  no guard matching '{fragment}' ran")
                failed += 1
            elif missed:
                print(f"  FAIL  {ran}")
                print(f"        passed with the fault put back at line {', '.join(map(str, missed))} of {rel}, so it is not testing that")
                failed += 1
            else:
                print(f"  PASS  {ran}")
                print(f"        catches it: {bug}" + (f" (at all {len(places)} places)" if len(places) > 1 else ""))
                passed += 1
        finally:
            shutil.rmtree(scratch, ignore_errors=True)

    print(f"\n{passed} guards have teeth, {failed} do not")
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
