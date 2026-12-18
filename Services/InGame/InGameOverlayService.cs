using System.Diagnostics;
using System.Runtime.InteropServices;

using Pulse.Models;
using Pulse.ViewModels;

namespace Pulse.Services.InGame;

/// What the in-game overlay is doing, in three kinds: nothing yet, showing, or a game passed over.
public enum StatusTone { Waiting, Showing, PassedOver }

/// <summary>
/// The in-game overlay, from Pulse's side: sends it the readings, decides which game it goes into,
/// loads it there once, and hides the window overlay while the in-game one is drawing in the game
/// in front, so there is always one overlay, never none and never two.
/// </summary>
/// <remarks>
/// Twice a second, off the UI thread except for a quick look at the tiles. The slow checks (a
/// game's libraries, its folder) run once per game and are remembered.
/// </remarks>
public sealed class InGameOverlayService : IDisposable
{
    private static readonly Lazy<InGameOverlayService> LazyInstance = new(() => new InGameOverlayService());
    public static InGameOverlayService Instance => LazyInstance.Value;

    /// <summary>What the status line under the toggle says. Empty while the feature is off.</summary>
    public string StatusText { get; private set; } = "";

    /// <summary>The executable of the game in front, when there is one: for "turn off for this game".</summary>
    public string? CurrentGame { get; private set; }

    /// <summary>
    /// The program in front draws like a game but nothing says it is one, so the panel offers
    /// "show Pulse in this game" instead of "turn off".
    /// </summary>
    public bool CurrentGameUnrecognised { get; private set; }

    /// What the status says, for its colour in the panel: the words are in any language.
    public StatusTone Tone { get; private set; }

    public event EventHandler? StatusChanged;

    private readonly InGameBlockWriter _writer = new();
    private readonly Dictionary<int, (GameInfo Info, DateTime CheckedAt)> _checked = new();
    private readonly HashSet<int> _loaded = new();

    /// Of those, the ones with the overlay part of another Pulse, from before an update.
    private readonly HashSet<int> _outdated = new();

    /// A program that draws and is being watched before the overlay goes in, for the status.
    private string? _watched;
    private readonly HashSet<int> _loadFailed = new();
    private readonly Dictionary<int, DateTime> _firstSeen = new();
    private readonly Dictionary<int, DateTime> _readySince = new();

    /// Games last seen in exclusive full screen, where the window overlay cannot show either. Kept
    /// after the game leaves the front, since that is when the panel is read.
    private readonly HashSet<int> _exclusive = new();
    private DateTime _nextWatch, _nextLook;

    /// How long a game draws before the overlay goes in: some anti-cheat starts a few seconds after
    /// the game's graphics do, and has to be seen before Pulse is inside, not after.
    private static readonly TimeSpan SettleTime = TimeSpan.FromSeconds(10);

    /// How often the games the overlay is in are looked at again for anti-cheat that started late.
    private static readonly TimeSpan WatchEvery = TimeSpan.FromSeconds(5);

    /// A game that closes this soon after the overlay went in, or tried to, is taken to have closed
    /// because of it. Some anti-cheat ends the game rather than refusing the overlay.
    private static readonly TimeSpan ClosedSoon = TimeSpan.FromSeconds(30);
    private readonly Dictionary<int, (GameInfo Game, DateTime At, Process? Running)> _entered = new();

    /// Games the overlay is in, after those first seconds: one that crashes later, however long
    /// after, may also have crashed because of it, and is left alone from then on as well. Without
    /// this a game that crashed a minute in crashed again every time it was played.
    private readonly Dictionary<int, (GameInfo Game, Process Running)> _inside = new();

    /// For programs that are not known to be games: whether each draws all the time.
    private readonly Dictionary<int, DrawingRhythm> _rhythms = new();
    private OverlayReach _reach;

    /// What was last turned off by Pulse itself, and why, said until another game is in front.
    private (string Exe, string Text)? _turnedOffNote;
    private readonly List<TileViewModel> _ownTiles = new();
    private string _ownTileKey = "";
    private System.Threading.Timer? _timer;
    private bool _suppressing;
    private GameInfo? _lastGame;
    private GameInfo? _shownGame;
    private (int Pid, IntPtr Handle)? _shownWindow;
    private int _ticking;
    private volatile bool _disposed;

    private InGameOverlayService()
    {
        // A reading that becomes readable, or stops, changes which of the in-game list can show.
        SensorDriver.Instance.Changed += (_, _) => _ownTileKey = "";
    }

    public void Start()
    {
        _timer ??= new System.Threading.Timer(_ => Tick(), null, TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(500));
    }

    private void Tick()
    {
        if (_disposed) return;
        if (Interlocked.Exchange(ref _ticking, 1) == 1) return;  // never two at once
        try { TickOnce(); }
        // Pulse closing: the window thread stops taking work, and the update waiting on it is
        // cancelled. Logging that as an error on every exit would bury real ones.
        catch (OperationCanceledException) when (ShuttingDown()) { }
        catch (Exception ex) { LogService.Error(nameof(InGameOverlayService), "The in-game overlay's update failed", ex); }
        finally { Interlocked.Exchange(ref _ticking, 0); }
    }

    private bool ShuttingDown() =>
        _disposed || System.Windows.Application.Current?.Dispatcher is not { HasShutdownStarted: false };

    private void TickOnce()
    {
        var settings = SettingsService.Instance.Settings;
        var app = System.Windows.Application.Current as App;
        if (app == null) return;

        if (!settings.InGameOverlayEnabled)
        {
            // Told to draw nothing, in case a game still has it loaded from earlier.
            _writer.Write(Empty);
            Suppress(app, false);
            _lastGame = null;
            SetStatus("", null);
            return;
        }

        // Chosen differently: every program is judged again.
        var reach = Enum.TryParse<OverlayReach>(settings.InGameReach, out var chosen) ? chosen : OverlayReach.Games;
        if (reach != _reach)
        {
            _reach = reach;
            _checked.Clear();
            if (_shownGame is { OnlyWhileDrawing: true }) { _shownGame = null; _shownWindow = null; }
        }

        WatchLoadedGames();
        WatchEnteredGames(app);

        // The tiles and the player's show/hide choice live on the UI thread; a quick look.
        (InGameFrame Frame, bool Visible)? snapshot = null;
        // Hidden content (Suppress) leaves the window shown, so this stays the player's own choice.
        app.Dispatcher.Invoke(() => snapshot = (BuildFrame(settings), app.IsOverlayVisible));
        var (frame, visible) = snapshot!.Value;

        int pid = ForegroundProcessId();
        GameInfo? found = pid == 0 || pid == Environment.ProcessId ? null : CheckGame(pid, settings, GetForegroundWindow());

        // A game the overlay can go into, in front: it becomes the game.
        _watched = null;
        if (found is { } front) found = Enter(app, front, GetForegroundWindow(), settings);

        // The game keeps the overlay until it is closed, turned off in Pulse, or minimised.
        // Whatever else is in front, a chat app, Steam, the other screen, does not matter.
        if (_shownGame is { } shown && !IsRunning(shown.Pid)) { _shownGame = null; _shownWindow = null; }

        // None in front, and none that shows it: another on screen will do, without being clicked
        // first. A video beside the work, or a game on the second screen.
        if (!CanShow(settings) || _shownGame is { OnlyWhileDrawing: true } idle && RhythmOf(idle.Pid).IsResting) LookBeside(app, pid, settings);

        if (_shownGame is { } current && CanShow(settings))
        {
            DrawIn(app, frame, visible, current);
            return;
        }

        // No game draws, and the window overlay shows.
        _writer.Write(frame with { Enabled = false });
        Suppress(app, false);

        if (found is { } info && IsAGame(info))
        {
            if (info.Verdict == Verdict.WhileDrawing) info = info with { OnlyWhileDrawing = RhythmOf(pid).IsSettling };
            _lastGame = info;
            if (!string.Equals(_turnedOffNote?.Exe, ExeName(info), StringComparison.OrdinalIgnoreCase)) _turnedOffNote = null;
            if (GameCheck.IsExclusiveFullScreen()) _exclusive.Add(pid); else _exclusive.Remove(pid);
            if (info.Verdict == Verdict.Allowed)
            {
                SetStatus(_loadFailed.Contains(pid) ? Lang.T("Not in {0}: Pulse could not add it to this game", info.Name)
                                                    : Lang.T("Getting ready in {0}", info.Name), null,
                          tone: _loadFailed.Contains(pid) ? StatusTone.PassedOver : StatusTone.Waiting);
                return;
            }
            // A game loads DirectX a while after it starts: not yet is not "does not". The per-game
            // button is offered only where it changes something: a game the overlay already stays
            // out of has nothing to turn off.
            bool starting = info.Verdict == Verdict.NoDirectX && _firstSeen.TryGetValue(pid, out var seen)
                            && DateTime.UtcNow - seen < TimeSpan.FromMinutes(1);
            SetStatus(starting ? Lang.T("Waiting for {0} to start", info.Name) : TurnedOffText(info) ?? NotInText(info, _exclusive.Contains(pid)),
                      info.Verdict is Verdict.Excluded or Verdict.Unrecognised ? ExeName(info) : null,
                      info.Verdict == Verdict.Unrecognised, starting || info.Verdict == Verdict.WhileDrawing ? StatusTone.Waiting : StatusTone.PassedOver);
            return;
        }

        // Nothing that counts as a game in front. The game still running is spoken of, so the panel
        // opened beside it can say what happened there and offer to turn the overlay off for it.
        if (_shownGame is { } waiting)
            SetStatus(IsExcluded(waiting, settings) ? Lang.T("Turned off for {0}", waiting.Name)
                      : Lang.T("Ready for {0}: it shows again when the game is back on screen", waiting.Name), ExeName(waiting),
                      tone: IsExcluded(waiting, settings) ? StatusTone.PassedOver : StatusTone.Waiting);
        else if (_lastGame is { } last && IsRunning(last.Pid))
            SetStatus(TurnedOffText(last) ?? NotInText(last, _exclusive.Contains(last.Pid)), last.Verdict == Verdict.Excluded ? ExeName(last) : null,
                      tone: last.Verdict is Verdict.Allowed or Verdict.WhileDrawing ? StatusTone.Waiting : StatusTone.PassedOver);
        else
        {
            _lastGame = null;
            bool stillOff = _turnedOffNote is { } note && settings.InGameExcludedGames.Contains(note.Exe, StringComparer.OrdinalIgnoreCase);
            SetStatus(_watched is { } watched ? Lang.T("Getting ready in {0}", watched) : stillOff ? _turnedOffNote!.Value.Text : Lang.T("Waiting for a game"), null, tone: stillOff ? StatusTone.PassedOver : StatusTone.Waiting);
        }
    }

    /// Whether the game the overlay is in can be seen, and is to have it.
    private bool CanShow(AppSettings settings) =>
        _shownGame is { } game && _shownWindow is { } window && !IsExcluded(game, settings)
        && ProgramWindows.IsOnScreen(window.Handle) && !ProgramWindows.IsCovered(window.Handle);

    /// Once a second: the programs on screen that are not in front, the topmost first.
    private void LookBeside(App app, int front, AppSettings settings)
    {
        if (DateTime.UtcNow < _nextLook) return;
        _nextLook = DateTime.UtcNow + TimeSpan.FromSeconds(1);

        bool entered = false;
        foreach (var (pid, window) in ProgramWindows.OnScreenNow())
        {
            if (_shownGame?.Pid == pid && _shownWindow is { } followed && !ProgramWindows.IsOnScreen(followed.Handle))
            {
                _shownWindow = (pid, window);
                return;
            }
            if (pid == front) continue;
            var info = CheckGame(pid, settings, window);
            // Each is asked, though one has been found: a program is only known to draw all the time
            // by having been watched.
            if (info.Verdict == Verdict.WhileDrawing) RhythmOf(pid).HasSettled(FpsOf(pid), _reach, DateTime.UtcNow);
            if (entered || _loadFailed.Contains(pid) || _shownGame?.Pid == pid) continue;
            Enter(app, info, window, settings);
            entered = _shownGame?.Pid == pid;
        }
    }

    /// Whether the overlay is in it from before Pulse was started again: it has had its wait.
    private static bool IsInIt(int pid) => InGameLoader.ReadStatus(pid) is not null;

    /// Whether a program the overlay is in has stopped drawing, by the overlay's own report from there.
    private bool Rests(int pid, out bool justStopped)
    {
        var rhythm = RhythmOf(pid);
        justStopped = InGameLoader.ReadStatus(pid) is { } status && rhythm.HasJustStopped(status.AgeMs < DrawingRhythm.StoppedMs, DateTime.UtcNow);
        return rhythm.IsResting;
    }

    private static float? FpsOf(int pid) => FpsService.IsStarted ? FpsService.Instance.FpsOf(pid) : null;

    /// <summary>
    /// Puts the overlay into a program it may go into, once, and makes that the game that shows it.
    /// </summary>
    /// <returns>What is known of the program now: the last look before going in may say otherwise.</returns>
    private GameInfo Enter(App app, GameInfo info, IntPtr window, AppSettings settings)
    {
        int pid = info.Pid;

        // Not known to be a game: like one while it draws all the time, and from then on, as the
        // overlay is in it and steps back by itself when the drawing stops.
        if (info.Verdict == Verdict.WhileDrawing && (RhythmOf(pid).HasSettled(FpsOf(pid), _reach, DateTime.UtcNow) || _loaded.Contains(pid) || IsInIt(pid)))
            info = info with { Verdict = Verdict.Allowed, OnlyWhileDrawing = true };
        if (info.Verdict != Verdict.Allowed)
        {
            if (info.Verdict == Verdict.WhileDrawing && RhythmOf(pid).IsSettling) _watched = info.Name;
            return info;
        }

        if (!_loaded.Contains(pid) && !_loadFailed.Contains(pid))
        {
            // Not the moment it starts drawing: after it has drawn for a while, so anti-cheat that starts a
            // few seconds behind the graphics is there to be seen. Counted from when the program started,
            // not from when it was first in front and allowed: one that has been running for minutes should
            // not wait ten seconds more when the player goes back to it. One started that long ago goes in
            // at once.
            if (!_readySince.TryGetValue(pid, out var since)) _readySince[pid] = since = StartedAt(pid);
            if (DateTime.UtcNow - since < SettleTime) return info;

            // Asked again from scratch just before going in: nothing remembered is trusted for this.
            var latest = GameCheck.Check(pid, settings.InGameExcludedGames, settings.InGameIncludedGames, window, _reach);
            if (latest.Verdict is not (Verdict.Allowed or Verdict.WhileDrawing))
            {
                LogService.Info(nameof(InGameOverlayService), $"Process {pid}: {latest.Verdict} on the last look before adding the overlay.");
                _checked[pid] = (latest, DateTime.UtcNow);
                return latest;
            }
            _entered[pid] = (latest with { OnlyWhileDrawing = info.OnlyWhileDrawing }, DateTime.UtcNow, Hold(pid));
            var problem = Load(pid, out bool refused);
            if (problem == null) _loaded.Add(pid);
            else
            {
                _loadFailed.Add(pid);
                LogService.Warn(nameof(InGameOverlayService), $"Could not put the in-game overlay into process {pid}: {problem}.");
                if (refused && IsRunning(pid) && _entered.Remove(pid))
                    TurnOff(app, latest, Lang.T("the game did not let Pulse in, which often means anti-cheat"));
            }
        }
        // One that has stopped drawing does not take the overlay from one that shows it.
        if (_loaded.Contains(pid) && (_shownGame is null || _shownGame?.Pid == pid || !info.OnlyWhileDrawing || !Rests(pid, out _)))
        {
            _shownGame = info;
            // A program may have several windows, and the one in front be minimised or a small one
            // beside the picture. One that can be seen is kept.
            if (_shownWindow?.Pid != pid || ProgramWindows.IsOnScreen(window)) _shownWindow = (pid, window);
        }
        return info;
    }

    /// <summary>
    /// The game that draws: only this one, any other with the overlay loaded keeps quiet. The
    /// window overlay hides once the game says it is drawing, and not before.
    /// </summary>
    private void DrawIn(App app, InGameFrame frame, bool visible, GameInfo info)
    {
        int pid = info.Pid;
        var status = InGameLoader.ReadStatus(pid);
        bool fresh = status is { AgeMs: < 1500 };

        // A program that has stopped drawing would go on showing the overlay as it was. It is told
        // to draw nothing and asked to draw its window once more, and the window overlay shows.
        bool stopped = false, resting = info.OnlyWhileDrawing && Rests(pid, out stopped);
        _writer.Write(frame with { Enabled = visible && !resting, TargetPid = (uint)pid });
        if (stopped && _shownWindow is { } window) RedrawWindow(window.Handle, IntPtr.Zero, IntPtr.Zero, RDW_INVALIDATE | RDW_ALLCHILDREN);
        if (resting)
        {
            Suppress(app, false);
            SetStatus(Lang.T("{0} is not drawing all the time, so the window overlay is shown", info.Name), ExeName(info));
            return;
        }

        bool drawing = fresh && status!.Value.State == InGameLoader.State.Drawing;
        Suppress(app, drawing);
        if (_outdated.Contains(pid))
        {
            SetStatus(Lang.T("{0} still has the overlay from before Pulse was updated. Close {0} and open it again to get the new one", info.Name), ExeName(info), tone: StatusTone.PassedOver);
            return;
        }
        if (!visible)
        {
            SetStatus(Lang.T("The overlay is hidden, so nothing is shown in {0}", info.Name), ExeName(info));
            return;
        }
        SetStatus(!fresh ? Lang.T("Starting in {0}", info.Name) : status!.Value.State switch
        {
            InGameLoader.State.Drawing => Lang.T("Showing in {0}", info.Name),
            InGameLoader.State.Hidden => Lang.T("Ready in {0}", info.Name),
            InGameLoader.State.NotDirectX => Lang.T("Not in {0}: it does not use DirectX 11 or 12", info.Name),
            InGameLoader.State.DrawsParts => Lang.T("Not in {0}: it draws its window in parts, so the window overlay is shown", info.Name),
            InGameLoader.State.SwitchedOff => Lang.T("Stopped in {0} after an error; the window overlay is shown", info.Name),
            _ => Lang.T("Starting in {0}", info.Name),
        }, ExeName(info), tone: !fresh ? StatusTone.Waiting : status!.Value.State switch
        {
            InGameLoader.State.Drawing => StatusTone.Showing,
            InGameLoader.State.NotDirectX or InGameLoader.State.SwitchedOff or InGameLoader.State.DrawsParts => StatusTone.PassedOver,
            _ => StatusTone.Waiting,
        });
    }

    /// <summary>
    /// Whether a program is a game, for what the status line speaks of. Programs that do not draw
    /// with DirectX 11 or 12, and are not Vulkan games either, are just programs: an archiver in
    /// front says "waiting for a game", not "not in WinRAR".
    /// </summary>
    private static bool IsAGame(GameInfo info) => info.Verdict switch
    {
        Verdict.NotAGame => false,
        Verdict.NotOpenable => info.Name.Length > 0,   // named only when it looks like a game
        Verdict.NoDirectX => info.DrawsWithVulkan,
        _ => true,
    };

    /// The reason, when it was Pulse that turned the overlay off for this game, in this run.
    private string? TurnedOffText(GameInfo info) =>
        info.Verdict == Verdict.Excluded && _turnedOffNote is { } note
        && string.Equals(note.Exe, ExeName(info), StringComparison.OrdinalIgnoreCase) ? note.Text : null;

    /// Why the overlay is not in a game, for the status line.
    private static string NotInText(GameInfo info, bool exclusive) => info.Verdict switch
    {
        // The window overlay is what is left for these, and exclusive full screen hides that too.
        // Nothing outside the game can draw over it, so the player is told what can be changed.
        Verdict.AntiCheat or Verdict.NotOpenable or Verdict.NoDirectX or Verdict.ThirtyTwoBit or Verdict.StoreApp when exclusive =>
            Lang.T("Not in {0}: {1}. The game's exclusive full screen can hide the window overlay too; "
            + "choose borderless or windowed full screen in the game to see it", info.Name, info.Detail),
        Verdict.Excluded => Lang.T("Turned off for {0}", info.Name),
        Verdict.AntiCheat or Verdict.NotOpenable => Lang.T("Not in {0}: {1}, so the window overlay is shown", info.Name, info.Detail),
        Verdict.Unrecognised => Lang.T("Not in {0}: it does not look like a game. If it is one, Pulse can show in it", info.Name),
        Verdict.WhileDrawing when FpsService.IsStarted && FpsService.Instance.HearsNothing =>
            Lang.T("Windows is not giving Pulse any frame rates, so it cannot tell when {0} draws. Restarting the PC usually helps", info.Name),
        Verdict.WhileDrawing when info.OnlyWhileDrawing => Lang.T("Getting ready in {0}", info.Name),
        Verdict.WhileDrawing => Lang.T("{0} is not drawing all the time, so the window overlay is shown", info.Name),
        // Left during its few seconds' wait: it goes in once the game is back in front.
        Verdict.Allowed => Lang.T("Getting ready in {0}: it shows when you go back to the game", info.Name),
        _ => Lang.T("Not in {0}: {1}", info.Name, info.Detail),
    };

    /// When a program started, for the wait before going in; now when Windows will not say.
    internal static DateTime StartedAt(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            var started = process.StartTime.ToUniversalTime();
            return started <= DateTime.UtcNow ? started : DateTime.UtcNow;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return DateTime.UtcNow;
        }
    }

    /// <summary>
    /// Games that closed just after the overlay went in, or tried to. The overlay is turned off for
    /// such a game from then on, so it can be started again without the player having to find out
    /// what closed it. A player who simply quit that soon can turn it back on.
    ///
    /// A program that is not a game is often closed that soon, such as a player after a short video.
    /// There, only a crash counts.
    /// </summary>
    private void WatchEnteredGames(App app)
    {
        foreach (var (pid, (game, at, process)) in _entered.ToList())
        {
            bool running = IsRunning(pid);
            if (running && DateTime.UtcNow - at < ClosedSoon) continue;
            _entered.Remove(pid);
            if (running && process != null && _loaded.Contains(pid))
            {
                _inside[pid] = (game, process);   // watched for a crash from now on
                continue;
            }
            bool blamed = !game.OnlyWhileDrawing || EndedInACrash(process);
            process?.Dispose();
            if (!running && blamed && DateTime.UtcNow - at < ClosedSoon + TimeSpan.FromSeconds(2))
                TurnOff(app, game, Lang.T("it closed just after Pulse went in. If you closed it yourself, you can turn it back on"));
        }

        // Later, only a crash counts: a game closed by the player ends with its own code.
        foreach (var (pid, (game, process)) in _inside.ToList())
        {
            bool ended;
            try { ended = process.HasExited; }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { ended = true; }  // cannot be asked: forgotten
            if (!ended) continue;
            _inside.Remove(pid);
            bool crashed = EndedInACrash(process);
            process.Dispose();
            if (crashed)
                TurnOff(app, game, Lang.T("it crashed while Pulse was in it. If something else made it crash, you can turn it back on"));
        }
    }

    /// Kept open so that Windows can still say how it ended.
    private static Process? Hold(int pid)
    {
        try { var process = Process.GetProcessById(pid); _ = process.SafeHandle; return process; }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return null; }
    }

    private static bool EndedInACrash(Process? process)
    {
        try { return process is { HasExited: true } && IsACrash(process.ExitCode); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
    }

    /// Windows ends a program that crashed with the error itself, such as 0xC0000005 for touching
    /// memory that is not its own. One ended from outside has whatever code that gave it, often -1.
    internal static bool IsACrash(int exitCode) => (uint)exitCode is >= 0xC0000000 and < 0xD0000000;

    /// Turns the overlay off for one game, as the player's own button does, and says why.
    private void TurnOff(App app, GameInfo game, string why)
    {
        var exe = ExeName(game);
        if (exe.Length == 0) return;
        _turnedOffNote = (exe, Lang.T("Turned off for {0}: {1}", game.Name, why));
        app.Dispatcher.Invoke(() =>
        {
            var list = SettingsService.Instance.Settings.InGameExcludedGames;
            if (list.Any(e => string.Equals(e, exe, StringComparison.OrdinalIgnoreCase))) return;
            list.Add(exe);
            SettingsService.Instance.Save();
        });
        // By process number only, as everywhere in the log.
        LogService.Info(nameof(InGameOverlayService), $"Process {game.Pid}: the in-game overlay is turned off for this game from now on.");
    }

    private string? Load(int pid, out bool refused)
    {
        refused = false;
        try
        {
            using var process = Process.GetProcessById(pid);
            if (InGameLoader.IsLoaded(process))       // already there: from earlier, or another Pulse run
            {
                if (InGameLoader.IsFromAnotherPulse(process) && _outdated.Add(pid))
                    LogService.Info(nameof(InGameOverlayService), $"Process {pid} has the in-game overlay of another Pulse build, from before an update. It stays until the program is closed.");
                return null;
            }
        }
        catch (ArgumentException) { return "the game closed"; }

        var problem = InGameLoader.Load(pid, out refused);
        if (problem == null) LogService.Info(nameof(InGameOverlayService), $"In-game overlay added to process {pid}.");
        return problem;
    }

    /// <summary>
    /// Looks again at the games the overlay is in, every few seconds, for anti-cheat that started
    /// after it went in. One found means that game is treated as having anti-cheat from then on:
    /// Pulse stops naming it, so the overlay inside draws nothing, and the window overlay shows.
    /// Taking the overlay out of a running game is not safe, so it stays until the game closes.
    /// </summary>
    private void WatchLoadedGames()
    {
        var now = DateTime.UtcNow;
        if (now < _nextWatch || _loaded.Count == 0) return;
        _nextWatch = now + WatchEvery;

        foreach (var pid in _loaded.ToList())
        {
            if (_checked.TryGetValue(pid, out var known) && known.Info.Verdict == Verdict.AntiCheat) continue;
            string? found;
            string name;
            try
            {
                using var process = Process.GetProcessById(pid);
                name = process.ProcessName;
                found = GameCheck.FindAntiCheat(name, "", GameCheck.LoadedModuleNames(process));
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { continue; }  // closed: forgotten elsewhere
            if (found == null) continue;

            var info = _checked.TryGetValue(pid, out var k) ? k.Info : new GameInfo(pid, name, "", Verdict.Allowed, "");
            _checked[pid] = (info with { Verdict = Verdict.AntiCheat, Detail = Lang.T("{0}, which started after Pulse's overlay went in", found) }, now);
            if (_shownGame?.Pid == pid) { _shownGame = null; _shownWindow = null; }
            LogService.Warn(nameof(InGameOverlayService),
                $"Process {pid}: anti-cheat started after the in-game overlay went in. It draws nothing there from now on; the window overlay is shown.");
        }
    }

    /// The verdict for a game, remembered: a game's folder and anti-cheat do not change while it runs.
    /// "No DirectX yet" is asked again for a while, as a game loads its graphics after starting.
    private GameInfo CheckGame(int pid, AppSettings settings, IntPtr window)
    {
        var now = DateTime.UtcNow;
        if (_checked.TryGetValue(pid, out var known))
        {
            // Asked again: a game still loading its graphics, one that may yet fill the screen or be
            // named a game by the player, and one the player has just turned off or back on.
            bool recheck = known.Info.Verdict is Verdict.NoDirectX or Verdict.Unrecognised or Verdict.WhileDrawing && now - known.CheckedAt > TimeSpan.FromSeconds(window == GetForegroundWindow() ? 2 : 10) && !_loaded.Contains(pid)
                        || known.Info.Verdict == Verdict.Unrecognised && IsIncluded(known.Info, settings)
                        || known.Info.Verdict == Verdict.Excluded || known.Info.Verdict == Verdict.Allowed && IsExcluded(known.Info, settings);
            if (!recheck) return known.Info;
        }

        var info = GameCheck.Check(pid, settings.InGameExcludedGames, settings.InGameIncludedGames, window, _reach);
        if (!_checked.ContainsKey(pid) || _checked[pid].Info.Verdict != info.Verdict)
            // By process number and verdict only: Pulse's privacy policy promises no application,
            // game, window or file name is ever in its log, and the reasons name files (a library
            // loaded, a file in the game's folder). Name and reason are for the status line on
            // screen only.
            LogService.Info(nameof(InGameOverlayService), $"Process {pid}: {info.Verdict}.");
        _checked[pid] = (info, now);
        _firstSeen.TryAdd(pid, now);

        // Forget games that have closed, so their process ids can be used again.
        foreach (var gone in _checked.Keys.Where(p => !IsRunning(p)).ToList())
        {
            _checked.Remove(gone); _loaded.Remove(gone); _outdated.Remove(gone); _loadFailed.Remove(gone); _firstSeen.Remove(gone); _readySince.Remove(gone); _exclusive.Remove(gone); _rhythms.Remove(gone);
        }
        return info;
    }

    private DrawingRhythm RhythmOf(int pid) => _rhythms.TryGetValue(pid, out var rhythm) ? rhythm : _rhythms[pid] = new();

    private static bool IsIncluded(GameInfo info, AppSettings settings) =>
        settings.InGameIncludedGames.Any(e => string.Equals(e, ExeName(info), StringComparison.OrdinalIgnoreCase));

    private static bool IsExcluded(GameInfo info, AppSettings settings) =>
        settings.InGameExcludedGames.Any(e => string.Equals(e, ExeName(info), StringComparison.OrdinalIgnoreCase));

    private static string ExeName(GameInfo info) => System.IO.Path.GetFileName(info.Path);

    private static bool IsRunning(int pid)
    {
        try { using var p = Process.GetProcessById(pid); return !p.HasExited; }
        catch { return false; }
    }

    /// <summary>
    /// What the overlay draws: the window overlay's tiles or the in-game list, with the window
    /// overlay's look or its own. Runs on the UI thread.
    /// </summary>
    private InGameFrame BuildFrame(AppSettings s)
    {
        IEnumerable<TileViewModel> tiles = s.InGameOwnTiles ? OwnTiles(s) : OverlayViewModel.Instance.ActiveTiles;
        var shown = tiles.Take(InGameBlockWriter.MaxTiles).ToList();
        var list = shown.Select(t => new InGameTile(
            t.Definition.Id, t.DisplayLabel, t.DisplayValue, t.DisplayUnit, (byte)t.ColourState,
            t.Definition.HasBar, (float)t.BarFraction)).ToList();

        // The bars of the CPU Cores tile, when it is among them and has cores to draw.
        var cores = shown.FirstOrDefault(t => t.ShowsCoreBars)?.CoreLoads;

        if (s.InGameOwnLook)
            return new InGameFrame(true, s.InGameLayout == "Bar", (float)s.InGameScale, (float)s.InGameAnchorX, (float)s.InGameAnchorY,
                                   (float)s.InGameBackgroundOpacity, (float)s.InGameOpacity, list, Cores: cores);

        var (ax, ay) = WindowOverlayAnchor(s);
        // Following the window overlay, it is straight when the window overlay is.
        bool bar = s.IsCompactMode && s.CompactLayout == "Bar";
        return new InGameFrame(true, bar, (float)s.OverlayScale, ax, ay, (float)s.OverlayBackgroundOpacity, (float)s.OverlayOpacity, list,
                               Cores: cores);
    }

    /// The window overlay's position as a place on the game's screen: its corner, or where it was
    /// dragged to, as the same fraction of free space.
    internal static (float X, float Y) WindowOverlayAnchor(AppSettings s) => s.OverlayPosition switch
    {
        "TopLeft" => (0f, 0f),
        "BottomLeft" => (0f, 1f),
        "BottomRight" => (1f, 1f),
        "Custom" when s.OverlayAnchorFx >= 0 && s.OverlayAnchorFy >= 0 => ((float)s.OverlayAnchorFx, (float)s.OverlayAnchorFy),
        _ => (1f, 0f),  // TopRight, Pulse's default
    };

    /// The in-game list's tiles, kept up to date from the latest reading. The frame rate and 1% low
    /// are left as they are: the overlay measures those itself, from the game's own frames.
    /// <summary>
    /// The chosen readings for games, in the order the panel shows them: the player's own once
    /// arranged, the window overlay's until then.
    /// </summary>
    internal static List<string> InGameOrder(AppSettings s)
    {
        var order = s.InGameTileOrder.Count > 0 ? s.InGameTileOrder : s.TileOrder;
        return s.InGameTileIds.Select((id, i) => (id, i))
                              .OrderBy(x => { int at = order.IndexOf(x.id); return at >= 0 ? at : order.Count + x.i; })
                              .Select(x => x.id).ToList();
    }

    private IEnumerable<TileViewModel> OwnTiles(AppSettings s)
    {
        var ids = InGameOrder(s);
        var key = string.Join(",", ids);
        if (key != _ownTileKey)
        {
            _ownTileKey = key;
            _ownTiles.Clear();
            foreach (var id in ids)
            {
                var def = SensorTileDefinition.All.FirstOrDefault(d => d.Id == id);
                if (def != null && SensorDriver.Instance.StatusOf(id) == TileStatus.Ready) _ownTiles.Add(new TileViewModel(def));
            }
        }
        var data = HardwareService.Instance.Current;
        if (data != null)
            foreach (var tile in _ownTiles)
            {
                if (tile.Definition.Id is "fps" or "fps_1low") continue;
                tile.Value = data.GetById(tile.Definition.Id);
                // Its bars as well, or CPU Cores showed only the busiest core in games.
                if (tile.Definition.Id == "cpu_cores") tile.CoreLoads = data.CoreBars(s.CpuCoreBars == "Cores");
                tile.IsAsleep = data.GpuAsleep && tile.Definition.Category == SensorCategory.GPU && tile.Definition.Id != "gpu_vram";
            }
        return _ownTiles;
    }

    private void Suppress(App app, bool suppress)
    {
        if (suppress == _suppressing) return;
        _suppressing = suppress;
        app.Dispatcher.BeginInvoke(() => app.SetOverlaySuppressed(suppress));
    }

    private void SetStatus(string text, string? game, bool unrecognised = false, StatusTone tone = StatusTone.Waiting)
    {
        if (text == StatusText && game == CurrentGame && unrecognised == CurrentGameUnrecognised && tone == Tone) return;
        Tone = tone;
        StatusText = text;
        CurrentGame = game;
        CurrentGameUnrecognised = unrecognised;
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    private static readonly InGameFrame Empty = new(false, false, 1, 0, 0, 1, 1, Array.Empty<InGameTile>());

    private static int ForegroundProcessId()
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero) return 0;
        GetWindowThreadProcessId(hwnd, out uint pid);
        return (int)pid;
    }

    public void Dispose()
    {
        _disposed = true;
        _timer?.Dispose();
        // An update already under way finishes first, so it cannot write after this.
        for (int i = 0; i < 50 && Volatile.Read(ref _ticking) == 1; i++) Thread.Sleep(20);
        _writer.Dispose();
    }

    private const uint RDW_INVALIDATE = 0x0001, RDW_ALLCHILDREN = 0x0080;

    [DllImport("user32.dll")] private static extern bool RedrawWindow(IntPtr window, IntPtr rect, IntPtr region, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
}
