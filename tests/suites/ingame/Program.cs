// Tests Pulse's side of the in-game overlay: the block it writes for games, the rules for which
// programs the overlay may go into, and the settings that drive it.
//
// The block is read by C++ inside games, so a byte out of place shows a player the wrong number
// or nothing at all, and only in a game. Its layout is checked here against the C++ header's own
// static_asserts, so the two sides cannot drift apart without this failing.
//
// The anti-cheat rules are the ones that protect a player's account. When unsure they must say
// "anti-cheat": a game wrongly left on the window overlay costs nothing, a ban cannot be undone.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;

class Program
{
    static int _pass, _fail;
    static Assembly _asm = null!;
    const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;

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

        Console.WriteLine("In-game overlay\n");

        BlockMatchesTheHeader();
        BlockEncoding();
        TextIsCutWhole();
        AntiCheatRules();
        NotGames();
        BeyondGames();
        LooksLikeAGame();
        ProtectedGamesAreNamed();
        WindowOverlayPlace();
        ReadingOrder();
        SettingsAreRepaired();
        LogsNameNoGame();
        OtherOverlaysCannotLoop();

        Console.WriteLine($"\n{_pass} passed, {_fail} failed");
        return _fail == 0 ? 0 : 1;
    }

    static Type T(string name) => _asm.GetType(name, true)!;
    static int Const(Type t, string name) => (int)t.GetField(name, Any)!.GetValue(null)!;

    // ── the block ────────────────────────────────────────────────────────────────

    static string Header() => Source(@"InGame\src\pulse_ingame_shared.h");

    static string Source(string relative)
    {
        // The suite runs from its own folder; the sources are above it, in the repository.
        foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            var dir = new DirectoryInfo(start);
            while (dir != null)
            {
                var path = Path.Combine(dir.FullName, relative);
                if (File.Exists(path)) return File.ReadAllText(path);
                dir = dir.Parent;
            }
        }
        return null;
    }

    static void BlockMatchesTheHeader()
    {
        var w = T("Pulse.Services.InGame.InGameBlockWriter");
        var h = Header();
        Check("the C++ header is found", h != null);
        if (h == null) return;

        int Assert(string pattern)
        {
            var m = Regex.Match(h, pattern);
            return m.Success ? int.Parse(m.Groups[1].Value) : -1;
        }

        Check("tile size agrees", Assert(@"sizeof\(Tile\) == (\d+)") == Const(w, "TileSize"),
              $"C++ {Assert(@"sizeof\(Tile\) == (\d+)")}, C# {Const(w, "TileSize")}");
        Check("block size agrees", Assert(@"sizeof\(Block\) == (\d+)") == Const(w, "BlockSize"),
              $"C++ {Assert(@"sizeof\(Block\) == (\d+)")}, C# {Const(w, "BlockSize")}");
        foreach (var (field, constant) in new[] { ("enabled", "OffEnabled"), ("scale", "OffScale"), ("targetPid", "OffTarget"), ("tiles", "OffTiles"),
                                                  ("coreCount", "OffCoreCount"), ("cores", "OffCores") })
        {
            int cpp = Assert($@"offsetof\(Block, {field}\) == (\d+)");
            Check($"offset of {field} agrees", cpp == Const(w, constant), $"C++ {cpp}, C# {Const(w, constant)}");
        }

        // The rest of the block, laid out the C++ way by hand from the header's field order, so
        // a field added in the middle on one side only is caught too.
        Check("the remaining offsets follow the C++ order",
              Const(w, "OffLayout") == 25 && Const(w, "OffAnchorX") == 32 && Const(w, "OffAnchorY") == 36 &&
              Const(w, "OffPanel") == 40 && Const(w, "OffOverlay") == 44 &&
              Regex.IsMatch(h, @"uint8_t enabled;[^\n]*\n\s*uint8_t layout;[^\n]*\n\s*uint8_t reserved4\[2\];[^\n]*\n\s*float scale;[^\n]*\n\s*float anchorX, anchorY;[^\n]*\n\s*float panelOpacity;[^\n]*\n\s*float overlayOpacity;[^\n]*\n\s*uint32_t targetPid;"));
        Check("tile fields follow the C++ order",
              Const(w, "TileId") == 0 && Const(w, "TileLabel") == 16 && Const(w, "TileValue") == 80 &&
              Const(w, "TileUnit") == 128 && Const(w, "TileState") == 152 && Const(w, "TileHasBar") == 153 && Const(w, "TileBar") == 156 &&
              Regex.IsMatch(h, @"char id\[16\];[^\n]*\n\s*char label\[64\];[^\n]*\n\s*char value\[48\];[^\n]*\n\s*char unit\[24\];"));
        Check("the name and version agree",
              h.Contains("Local\\\\PulseIngame-v5") && (string)w.GetField("BaseName", Any)!.GetValue(null)! == @"Local\PulseIngame-v5" &&
              Regex.IsMatch(h, @"kVersion = 5;"));
        // Both sides name the readings and the status for the in-game part's build, so a part an
        // older Pulse loaded finds none and steps aside, and this build's goes in beside it.
        var link = Source(@"InGame\src\link.cpp") ?? "";
        var loader = Source(@"Services\InGame\InGameLoader.cs") ?? "";
        Check("the readings and the status are named for the in-game part's build, on both sides",
              link.Contains("L\"%ls-%08X\", kBlockName, OwnStamp()") && link.Contains("L\"%ls%08X-%lu\", kStatusPrefix, OwnStamp(), GetCurrentProcessId()")
              && loader.Contains("$@\"Local\\PulseIngameStatus-{Stamp ?? 0:X8}-{pid}\"") && loader.Contains("$\"pulse_ingame-{s:X8}.dll\""));
        var stampOf = T("Pulse.Services.InGame.InGameLoader").GetMethod("Build", Any)!;
        var stamped = new byte[1024]; stamped[0] = (byte)'M'; stamped[1] = (byte)'Z'; BitConverter.GetBytes(0x80).CopyTo(stamped, 0x3C);
        stamped[0x80] = (byte)'P'; stamped[0x81] = (byte)'E'; BitConverter.GetBytes(0x12345678u).CopyTo(stamped, 0x88);
        var read = stampOf.Invoke(null, new object[] { stamped });
        Check("the stamp is the file header's link stamp, as Windows reads it in the program", read != null && (uint)read.GetType().GetField("Item1")!.GetValue(read)! == 0x12345678u);
        Check("room for the same number of cores on both sides",
              Regex.IsMatch(h, @"kMaxCores = 64;") && Const(w, "MaxCores") == 64);
    }

    static string RepoRoot()
    {
        foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
            for (var dir = new DirectoryInfo(start); dir != null; dir = dir.Parent)
                if (File.Exists(Path.Combine(dir.FullName, "InGame", "src", "pulse_ingame_shared.h"))) return dir.FullName;
        return null;
    }

    // Pulse's privacy policy promises its logs "never record the name of an application, game,
    // window or file". Neither log may hold a game's name; they are by process number, and this
    // keeps them so.
    static void LogsNameNoGame()
    {
        var root = RepoRoot();
        Check("the repository is found", root != null);
        if (root == null) return;
        var named = new List<string>();
        foreach (var file in Directory.GetFiles(Path.Combine(root, "Services", "InGame"), "*.cs"))
        {
            var lines = File.ReadAllLines(file);
            for (int i = 0; i < lines.Length; i++)
            {
                if (!lines[i].Contains("LogService.")) continue;
                // A call can run onto the next line.
                var call = lines[i] + (i + 1 < lines.Length ? lines[i + 1] : "");
                // A name, a path, or a reason (reasons name files: a library loaded, a file in the folder).
                if (Regex.IsMatch(call, @"\{[^}]*\.(Name|Path|Detail)\b|\{[^}]*ExeName\(|\{found\}")) named.Add($"{Path.GetFileName(file)}:{i + 1}");
            }
        }
        Check("Pulse's log names no game, and no file", named.Count == 0, string.Join(", ", named));
        var log = File.ReadAllText(Path.Combine(root, "InGame", "src", "log.cpp"));
        Check("the in-game log names no game", !log.Contains("GetModuleFileNameA(nullptr") && log.Contains("[pid %lu]"));
        // What replaced one of the overlay's entries is said by kind, never by file name: it may be
        // the game itself, or another program the player has.
        var hooks = File.ReadAllText(Path.Combine(root, "InGame", "src", "hooks.cpp"));
        Check("the in-game log names nothing that replaced an entry",
              hooks.Contains("KindOf(w.table[w.slot])") && !hooks.Contains("GetModuleFileNameA") && !hooks.Contains("ModuleOf("));
    }

    // Steam's overlay goes into a game before Pulse's and again after it, keeping Pulse's entry as
    // the one it calls on while Pulse's calls on Steam's: each called the other until the game
    // crashed. Every one of Pulse's entries must notice being called back for the same object and go
    // on to Windows' own function instead. The real proof is the steam-like case of the in-game
    // hard tests; this keeps the guard from being taken out.
    static void OtherOverlaysCannotLoop()
    {
        var root = RepoRoot();
        if (root == null) { Check("the repository is found", false); return; }
        var hooks = File.ReadAllText(Path.Combine(root, "InGame", "src", "hooks.cpp"));
        var guards = new[] { "t_inPresent == chain", "t_inPresent1 == chain", "t_inResize == chain", "t_inResize1 == chain", "t_inExecute == queue" };
        var missing = guards.Where(g => !hooks.Contains(g)).ToList();
        Check("each of the overlay's entries notices being called back by another overlay", missing.Count == 0, string.Join(", ", missing));
        Check("and goes on to Windows' own function, read from Windows' file",
              hooks.Contains("WindowsEntry(table, kPresent)") && hooks.Contains("WindowsEntry(g_queueTable, kExecuteCommandLists)")
              && hooks.Contains("t->present = t->windowsPresent"));
        // Steam puts a jump over the start of Windows' function that leads back to ours, so Windows'
        // function is entered past it, and ours go in only after every throwaway swap chain is made.
        Check("Windows' function is entered past a jump put over its start",
              hooks.Contains("found = PastJumps(") && hooks.Contains("int InstructionLength(const BYTE* code)"));
        int made = hooks.IndexOf("CreateSwapChainForHwnd(queue, probe12"), patched = hooks.IndexOf("ok11 = HookTable(sc11");
        Check("every throwaway swap chain is made before an entry is changed", made > 0 && patched > made);

        // A game that crashes after the first seconds is left alone from then on too: that one
        // used to crash again every time it was played.
        var svc = File.ReadAllText(Path.Combine(root, "Services", "InGame", "InGameOverlayService.cs"));
        Check("a game that crashes later with the overlay in it is left alone from then on",
              svc.Contains("_inside[pid] = (game, process);") && svc.Contains("bool crashed = EndedInACrash(process);")
              && svc.Contains("Lang.T(\"it crashed while Pulse was in it. If something else made it crash, you can turn it back on\")"));
    }

    static object Tile(string id, string label, string value, string unit, byte state, bool bar, float fraction)
        => Activator.CreateInstance(T("Pulse.Services.InGame.InGameTile"), id, label, value, unit, state, bar, fraction)!;

    static byte[] Encode(object frame) =>
        (byte[])T("Pulse.Services.InGame.InGameBlockWriter").GetMethod("Encode", Any)!.Invoke(null, new[] { frame })!;

    static object Frame(bool enabled, bool bar, float scale, float ax, float ay, float panel, float overlay, IList<object> tiles, uint target,
                        float[] cores = null)
    {
        var tileType = T("Pulse.Services.InGame.InGameTile");
        var list = (System.Collections.IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(tileType))!;
        foreach (var t in tiles) list.Add(t);
        return Activator.CreateInstance(T("Pulse.Services.InGame.InGameFrame"), enabled, bar, scale, ax, ay, panel, overlay, list, target, cores)!;
    }

    static string Text(byte[] b, int at, int size)
    {
        int n = Array.IndexOf(b, (byte)0, at, size) - at;
        return Encoding.UTF8.GetString(b, at, n < 0 ? size : n);
    }

    static void BlockEncoding()
    {
        var tiles = new List<object>
        {
            Tile("cpu_temp", "CPU Temp", "62", "°C", 1, true, 0.62f),
            Tile("fps", "FPS", "144", "fps", 0, false, 0f),
        };
        var b = Encode(Frame(true, true, 1.25f, 1f, 0.5f, 0.4f, 0.85f, tiles, 4242));

        Check("block is 3984 bytes", b.Length == 3984, b.Length.ToString());
        Check("magic and version", BitConverter.ToUInt32(b, 0) == 0x504C5345 && BitConverter.ToUInt32(b, 4) == 5);
        Check("no cores when the CPU Cores tile is not shown", BitConverter.ToUInt32(b, 3912) == 0);
        Check("sequence left for the writer", BitConverter.ToUInt32(b, 8) == 0);
        Check("tile count", BitConverter.ToUInt32(b, 12) == 2);
        Check("enabled and the straight layout", b[24] == 1 && b[25] == 1);
        Check("size, place and opacities",
              BitConverter.ToSingle(b, 28) == 1.25f && BitConverter.ToSingle(b, 32) == 1f && BitConverter.ToSingle(b, 36) == 0.5f &&
              BitConverter.ToSingle(b, 40) == 0.4f && BitConverter.ToSingle(b, 44) == 0.85f);
        Check("the one game that may draw", BitConverter.ToUInt32(b, 48) == 4242);
        Check("first tile's text", Text(b, 72, 16) == "cpu_temp" && Text(b, 72 + 16, 64) == "CPU Temp" &&
              Text(b, 72 + 80, 48) == "62" && Text(b, 72 + 128, 24) == "°C");
        Check("first tile's state and bar", b[72 + 152] == 1 && b[72 + 153] == 1 && BitConverter.ToSingle(b, 72 + 156) == 0.62f);
        Check("second tile starts 160 bytes on", Text(b, 72 + 160, 16) == "fps" && Text(b, 72 + 160 + 80, 48) == "144");

        var off = Encode(Frame(false, false, 1, 0, 0, 1, 1, new List<object>(), 0));
        Check("turned off: nothing enabled, no tiles, no game named",
              off[24] == 0 && BitConverter.ToUInt32(off, 12) == 0 && BitConverter.ToUInt32(off, 48) == 0);

        var many = Enumerable.Range(0, 30).Select(i => Tile($"t{i}", "L", "1", "", 0, false, 0)).ToList();
        var full = Encode(Frame(true, false, 1, 0, 0, 1, 1, many, 1));
        Check("more tiles than fit: the first 24, and no overrun", BitConverter.ToUInt32(full, 12) == 24 && full.Length == 3984);

        // The CPU Cores tile's bars: each core a whole percentage, nothing out of range, at most 64.
        var coreTiles = new List<object> { Tile("cpu_cores", "CPU Cores", "55", "", 1, false, 0f) };
        var withCores = Encode(Frame(true, false, 1, 0, 0, 1, 1, coreTiles, 1, new[] { 12.4f, 99.6f, 0f, 55f }));
        Check("each core's load follows the tiles",
              BitConverter.ToUInt32(withCores, 3912) == 4 && withCores[3916] == 12 && withCores[3917] == 100 &&
              withCores[3918] == 0 && withCores[3919] == 55);
        var odd = Encode(Frame(true, false, 1, 0, 0, 1, 1, coreTiles, 1, new[] { -5f, 250f, float.NaN }));
        Check("a load outside 0 to 100, or none at all, is held inside it",
              odd[3916] == 0 && odd[3917] == 100 && odd[3918] == 0);
        var lots = Encode(Frame(true, false, 1, 0, 0, 1, 1, coreTiles, 1, Enumerable.Repeat(50f, 100).ToArray()));
        Check("more cores than fit: the first 64, and no overrun",
              BitConverter.ToUInt32(lots, 3912) == 64 && lots.Length == 3984 && lots[3916 + 63] == 50);

        // Two bytes for each Russian letter, three for a Chinese one.
        var long_ = Encode(Frame(true, false, 1, 0, 0, 1, 1, new List<object> { Tile("sys_power", "Потребление CPU+GPU", "в режиме сна", "МБ/с", 0, false, 0f) }, 1));
        Check("a long name in another alphabet arrives whole", Text(long_, 72 + 16, 64) == "Потребление CPU+GPU" && Text(long_, 72 + 80, 48) == "в режиме сна" && Text(long_, 72 + 128, 24) == "МБ/с");

        var wild = Encode(Frame(true, false, 1, 0, 0, 1, 1, new List<object> { Tile("x", "X", "1", "", 0, true, 7f) }, 1));
        Check("a bar beyond full is held at full", BitConverter.ToSingle(wild, 72 + 156) == 1f);
    }

    static void TextIsCutWhole()
    {
        var put = T("Pulse.Services.InGame.InGameBlockWriter").GetMethod("PutText", Any)!;
        string Put(int size, string text)
        {
            var b = new byte[size + 4];
            put.Invoke(null, new object[] { b, 0, size, text });
            return Text(b, 0, size);
        }

        Check("short text whole", Put(12, "°C") == "°C");
        Check("long text cut, room left for the end marker", Put(8, "abcdefghij") == "abcdefg");
        // "°" is two bytes: cut at 7 bytes, "aaaaa°°" would split the second one.
        var cut = Put(8, "aaaaa°°");
        Check("never in the middle of a character", cut == "aaaaa°" && !cut.Contains('�'), cut);
        Check("nothing given, nothing written", Put(8, null) == "");
    }

    // ── which programs ───────────────────────────────────────────────────────────

    static string FindAntiCheat(string process, string exe, params string[] modules)
    {
        var set = new HashSet<string>(modules, StringComparer.OrdinalIgnoreCase);
        return (string)T("Pulse.Services.InGame.GameCheck").GetMethod("FindAntiCheat", Any)!
            .Invoke(null, new object[] { process, exe, set });
    }

    static void AntiCheatRules()
    {
        var root = Path.Combine(Path.GetTempPath(), "pulse-ingame-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            string Game(string name, params string[] files)
            {
                var gameRoot = Path.Combine(root, "steamapps", "common", name);
                var bin = Path.Combine(gameRoot, "Game", "Binaries", "Win64");
                Directory.CreateDirectory(bin);
                foreach (var f in files)
                {
                    var path = Path.Combine(gameRoot, f);
                    if (f.EndsWith("\\")) Directory.CreateDirectory(path);
                    else { Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, ""); }
                }
                var exe = Path.Combine(bin, name + "-Win64-Shipping.exe");
                File.WriteAllText(exe, "");
                return exe;
            }

            var clean = Game("CleanGame");
            Check("a game with no anti-cheat is allowed", FindAntiCheat("CleanGame-Win64-Shipping", clean) == null);

            var eac = Game("EacGame", "EasyAntiCheat\\");
            Check("EasyAntiCheat at the game's root, three folders up, is found", FindAntiCheat("EacGame-Win64-Shipping", eac) != null);

            var be = Game("BeGame", "BattlEye\\BEService_x64.exe");
            Check("BattlEye beside the game is found", FindAntiCheat("BeGame-Win64-Shipping", be) != null);

            var launcher = Game("ProtectedGame", "start_protected_game.exe");
            Check("EAC's protected launcher is found", FindAntiCheat("ProtectedGame-Win64-Shipping", launcher) != null);

            // A file in the library folder belongs to no game in particular; the scan stops below it.
            File.WriteAllText(Path.Combine(root, "steamapps", "common", "EasyAntiCheat_EOS_Setup.exe"), "");
            Check("not past the library's 'common' folder", FindAntiCheat("CleanGame-Win64-Shipping", clean) == null);

            Check("anti-cheat loaded in the game is found",
                  FindAntiCheat("CleanGame-Win64-Shipping", clean, "kernel32.dll", "BEClient_x64.dll") != null);
            Check("names compared without case",
                  FindAntiCheat("CleanGame-Win64-Shipping", clean, "EASYANTICHEAT_EOS.DLL") != null);
            Check("a known anti-cheat game by name, with nothing on disk", FindAntiCheat("VALORANT-Win64-Shipping", clean) != null);
            Check("BloodStrike, whose anti-cheat leaves no file by name", FindAntiCheat("BloodStrike", clean) != null);
            Check("Counter-Strike 2", FindAntiCheat("cs2", clean) != null);
            // A studio's own anti-cheat, named after the game: the overlay tried to go into that one.
            var own = Game("OwnNamed", "SL-AC.dll");
            Check("a studio's own anti-cheat, \"SL-AC.dll\", is found", FindAntiCheat("OwnNamed-Win64-Shipping", own) != null);
            var means = T("Pulse.Services.InGame.GameCheck").GetMethod("MeansAntiCheat", Any)!;
            bool Means(string n) => (bool)means.Invoke(null, new object[] { n })!;
            foreach (var n in new[] { "Game_AC_x64.sys", "game-ac64.dll", "BlackCipher64.aes", "ucldr_game_gl.exe", "EXENS.dll" })
                Check($"{n} means anti-cheat", Means(n));
            foreach (var n in new[] { "AC_Origins.exe", "ACShadows.exe", "steam_api64.dll", "mac.dll", "lilac.dll", "save-ac.dat", "ac", "hvac-control.dll" })
                Check($"{n} does not", !Means(n));
            Check("ordinary libraries are not mistaken for anti-cheat",
                  FindAntiCheat("CleanGame-Win64-Shipping", clean, "d3d11.dll", "dxgi.dll", "xinput1_4.dll", "steam_api64.dll",
                                "nvapi64.dll", "amd_ags_x64.dll", "GFSDK_Aftermath_Lib.x64.dll", "bink2w64.dll", "fmod.dll") == null);
            // A game installed straight into Program Files, on a PC with Valorant: Riot Vanguard
            // sits beside it there, and belongs to no other game. It would mark any program
            // beside one, an archiver for example.
            var programFiles = Path.Combine(root, "Program Files");
            Directory.CreateDirectory(Path.Combine(programFiles, "Riot Vanguard"));
            Directory.CreateDirectory(Path.Combine(programFiles, "SomeGame"));
            File.WriteAllText(Path.Combine(programFiles, "SomeGame", "SomeGame.exe"), "");
            Check("not into Program Files, where other programs' anti-cheat lives",
                  FindAntiCheat("SomeGame", Path.Combine(programFiles, "SomeGame", "SomeGame.exe")) == null);
            Directory.CreateDirectory(Path.Combine(programFiles, "OwnAc", "EasyAntiCheat"));
            File.WriteAllText(Path.Combine(programFiles, "OwnAc", "OwnAc.exe"), "");
            Check("but a game's own anti-cheat beside it is still found",
                  FindAntiCheat("OwnAc", Path.Combine(programFiles, "OwnAc", "OwnAc.exe")) != null);
            var downloads = Path.Combine(root, "Downloads");
            Directory.CreateDirectory(downloads);
            File.WriteAllText(Path.Combine(downloads, "BEService_x64.exe"), "");
            File.WriteAllText(Path.Combine(downloads, "tool.exe"), "");
            Check("a program's own folder is looked in even when shared, erring towards anti-cheat",
                  FindAntiCheat("tool", Path.Combine(downloads, "tool.exe")) != null);

            // Deep enough that the walk up stays inside this test's own folder.
            Directory.CreateDirectory(Path.Combine(root, "a", "b", "c"));
            Check("a missing folder is not an error",
                  FindAntiCheat("Gone", Path.Combine(root, "a", "b", "c", "nowhere", "x.exe")) == null);
        }
        finally
        {
            try { Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        var shared = T("Pulse.Services.InGame.GameCheck").GetMethod("IsSharedFolder", Any)!;
        bool Shared(string d) => (bool)shared.Invoke(null, new object[] { d })!;
        Check("shared: a drive root", Shared(@"C:\") && Shared(@"D:\"));
        Check("shared: Program Files", Shared(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)));
        var library = Path.Combine(Path.GetTempPath(), "SteamLibrary", "steamapps", "common");
        Check("shared: Steam's library", Shared(library));
        Check("not shared: a game's own folder", !Shared(Path.Combine(library, "Some Game")));

        var display = T("Pulse.Services.InGame.GameCheck").GetMethod("DisplayName", Any)!;
        Check("a game's name falls back to the process name", (string)display.Invoke(null, new object[] { "", "SomeGame" }) == "SomeGame");
        Check("Windows' own name is not used as a game's",
              !((string)display.Invoke(null, new object[] { Path.Combine(Environment.SystemDirectory, "kernel32.dll"), "x" }))
                  .Contains("Microsoft", StringComparison.OrdinalIgnoreCase));
    }

    // A program must look like a game before the overlay goes in: something games have and other
    // programs do not. Anything else is left alone, without being listed anywhere. A game with
    // BattlEye does not let itself be opened, and the panel said "Waiting for a game" while it
    // was being played. The path is asked for with the least access instead, and a game whose
    // folder shows anti-cheat is named and never opened.
    static void ProtectedGamesAreNamed()
    {
        Console.WriteLine();
        Console.WriteLine("Games that cannot be opened:");
        var check = T("Pulse.Services.InGame.GameCheck");
        var own = (string)check.GetMethod("ImagePath", Any)!.Invoke(null, new object[] { Environment.ProcessId })!;
        Check("a program's path, with the least access", string.Equals(own, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase), own);
        Check("no such program: nothing", (string)check.GetMethod("ImagePath", Any)!.Invoke(null, new object[] { 0 })! == "");

        var gameInfo = T("Pulse.Services.InGame.GameInfo");
        var verdict = T("Pulse.Services.InGame.Verdict");
        var service = T("Pulse.Services.InGame.InGameOverlayService");
        object Info(string name, string v) =>
            Activator.CreateInstance(gameInfo, 1, name, "", Enum.Parse(verdict, v), "it is protected")!;
        bool IsAGame(object info) => (bool)service.GetMethod("IsAGame", Any)!.Invoke(null, new[] { info })!;
        Check("a protected game is spoken of", IsAGame(Info("Some Game", "NotOpenable")));
        Check("a protected program that is not a game is not", !IsAGame(Info("", "NotOpenable")));
        string Say(string v, bool exclusive) =>
            (string)service.GetMethod("NotInText", Any)!.Invoke(null, new object[] { Info("Some Game", v), exclusive })!;
        var text = Say("NotOpenable", false);
        Check("and the panel says why", text == "Not in Some Game: it is protected, so the window overlay is shown", text);

        // Exclusive full screen hides the window overlay as well, so it must not say that it is shown.
        foreach (var v in new[] { "AntiCheat", "NotOpenable", "NoDirectX", "ThirtyTwoBit", "StoreApp" })
            Check($"in exclusive full screen it says what to change ({v})",
                  Say(v, true).Contains("borderless") && !Say(v, true).Contains("is shown"), Say(v, true));
        Check("a game it can go into needs no such advice", !Say("Allowed", true).Contains("borderless"));
        Check("asking Windows about exclusive full screen works here",
              check.GetMethod("IsExclusiveFullScreen", Any)!.Invoke(null, null) is bool);

        // A real program in a game library folder with BattlEye beside it, started and looked at.
        var root = Path.Combine(Path.GetTempPath(), "pulse-protected-" + Guid.NewGuid().ToString("N")[..8]);
        var dir = Path.Combine(root, "steamapps", "common", "Some Game");
        Directory.CreateDirectory(Path.Combine(dir, "BattlEye"));
        var exe = Path.Combine(dir, "SomeGame.exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "PING.EXE"), exe);
        using var game = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe, "-n 30 127.0.0.1")
                         { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
        try
        {
            var found = check.GetMethods(Any).Single(m => m.Name == "Check" && m.GetParameters().Length == 2)
                             .Invoke(null, new object[] { game.Id, Array.Empty<string>() })!;
            var v = gameInfo.GetProperty("Verdict")!.GetValue(found)!.ToString();
            Check("anti-cheat in its folder is enough, before any graphics", v == "AntiCheat", $"{v}: {gameInfo.GetProperty("Detail")!.GetValue(found)}");
        }
        finally
        {
            game.Kill(); game.WaitForExit();
            Directory.Delete(root, true);
        }

        // A game that refuses the overlay, or closes as it goes in, is left alone from then on.
        var svc = Source("Services/InGame/InGameOverlayService.cs");
        Check("a refusal turns the overlay off for that game",
              svc.Contains("if (refused && IsRunning(pid) && _entered.Remove(pid))") && svc.Contains("InGameLoader.Load(pid, out refused)"));
        Check("and so does closing just after it went in",
              svc.Contains("DateTime.UtcNow, Hold(pid));") && svc.Contains("WatchEnteredGames(app);"));
        var crash = service.GetMethod("IsACrash", Any)!;
        bool Crash(int code) => (bool)crash.Invoke(null, new object[] { code })!;
        Check("a video player closed after a short video is not blamed, one that crashed is",
              !Crash(0) && !Crash(1) && !Crash(-1) && Crash(unchecked((int)0xC0000005)) && Crash(unchecked((int)0xC0000409))
              && svc.Contains("bool blamed = !game.OnlyWhileDrawing || EndedInACrash(process);"));
        var loader = Source("Services/InGame/InGameLoader.cs");
        Check("a slow load keeps its path: freeing it could crash the game",
              loader.Contains("pathInUse = true;") && loader.Contains("remote != IntPtr.Zero && !pathInUse"));
        Check("a game that lets only signed libraries in is not tried",
              loader.IndexOf("it lets only signed libraries in", StringComparison.Ordinal) is > 0 and var asked
              && asked < loader.IndexOf("CreateRemoteThread(process", StringComparison.Ordinal));
        Check("trouble on Pulse's side does not",
              Source("Services/InGame/InGameLoader.cs").IndexOf("the in-game part is missing", StringComparison.Ordinal)
              < Source("Services/InGame/InGameLoader.cs").IndexOf("refused = true;", StringComparison.Ordinal));

        var source = Source("Services/InGame/GameCheck.cs");
        int outside = source.IndexOf("new GameInfo(pid, name, path, Verdict.AntiCheat, outside)", StringComparison.Ordinal);
        int opened = source.IndexOf("var modules = LoadedModuleNames(process);", StringComparison.Ordinal);
        Check("the folder is judged before the program is opened", outside > 0 && outside < opened && !source.Contains("MainModule"));
    }

    static void LooksLikeAGame()
    {
        var method = T("Pulse.Services.InGame.GameCheck").GetMethod("GameSignal", Any)!;
        string Signal(string process, string path, bool covers, params string[] modules) =>
            (string)method.Invoke(null, new object[] { process, path, new HashSet<string>(modules, StringComparer.OrdinalIgnoreCase), covers });

        var tool = Path.Combine(Path.GetTempPath(), "SomeTool", "tool.exe");
        Check("a plain DirectX program is not a game", Signal("tool", tool, false, "dxgi.dll", "d3d11.dll", "kernel32.dll") == null);
        Check("a Steam game, by Steam's library", Signal("x", tool, false, "dxgi.dll", "steam_api64.dll") != null);
        Check("a game Steam's overlay went into", Signal("x", tool, false, "GameOverlayRenderer64.dll") != null);
        Check("an Epic game", Signal("x", tool, false, "EOSSDK-Win64-Shipping.dll") != null);
        Check("a Unity game", Signal("x", tool, false, "UnityPlayer.dll") != null);
        Check("an Unreal game, by its executable's name", Signal("Rouge-Win64-Shipping", tool, false) != null);
        Check("a game in a Steam library", Signal("x", Path.Combine(Path.GetTempPath(), "SteamLibrary", "steamapps", "common", "G", "g.exe"), false) != null);
        Check("a game in a Games folder", Signal("x", Path.Combine(Path.GetTempPath(), "Games", "G", "g.exe"), false) != null);
        Check("a program that fills the screen without a title bar", Signal("x", tool, true) != null);
        Check("library names compared without case", Signal("x", tool, false, "UNITYPLAYER.DLL") != null);

        var covers = T("Pulse.Services.InGame.GameCheck").GetMethod("CoversItsScreen", Any)!;
        Check("no window, nothing filled", (bool)covers.Invoke(null, new object[] { IntPtr.Zero })! == false);
    }

    static void NotGames()
    {
        var set = (HashSet<string>)T("Pulse.Services.InGame.GameCheck").GetField("NotGames", Any)!.GetValue(null)!;
        foreach (var name in new[] { "Pulse", "explorer", "chrome", "msedge", "Discord", "steam", "steamwebhelper", "obs64", "RTSS", "Code" })
            Check($"{name} is not a game", set.Contains(name));
        Check("compared without case", set.Contains("DISCORD"));
        var drawing = (HashSet<string>)T("Pulse.Services.InGame.GameCheck").GetField("DrawingApps", Any)!.GetValue(null)!;
        Check("the widest reach adds only programs from that list", drawing.Count > 0 && drawing.All(set.Contains));
        Check("and never a browser, a chat app, a launcher, a recorder or Windows",
              !new[] { "Pulse", "explorer", "dwm", "chrome", "msedge", "firefox", "brave", "Discord", "steam", "EpicGamesLauncher", "obs64", "RTSS" }.Any(drawing.Contains));
    }

    // ── beyond games ─────────────────────────────────────────────────────────────

    // Programs that are not games draw only now and then. The overlay goes into one that draws all
    // the time, and leaves its window when it stops.
    static void BeyondGames()
    {
        Console.WriteLine();
        Console.WriteLine("Beyond games:");
        var type = T("Pulse.Services.InGame.DrawingRhythm"); var reachType = T("Pulse.Services.InGame.OverlayReach");
        object Reach(string name) => Enum.Parse(reachType, name);
        var t0 = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        // A rate for each half second; the second it would go in, or -1.
        double GoesIn(string reach, params (double Seconds, float? Fps)[] parts)
        {
            var r = Activator.CreateInstance(type)!; double at = 0;
            foreach (var (seconds, fps) in parts)
                for (double s = 0; s < seconds; s += 0.5, at += 0.5)
                    if ((bool)type.GetMethod("HasSettled")!.Invoke(r, new[] { fps, Reach(reach), t0.AddSeconds(at) })!) return at;
            return -1;
        }
        Check("drawing all the time: in after five seconds", GoesIn("Heavy", (20, 60f)) == 5, $"{GoesIn("Heavy", (20, 60f))}");
        Check("scrolling a page now and then: never", GoesIn("Heavy", (4, 60f), (2, null), (4, 60f), (1, 3f), (4, 60f)) == -1);
        Check("a slow video is not heavy, and is drawn all the time", GoesIn("Heavy", (30, 6f)) == -1 && GoesIn("Most", (30, 6f)) == 5 && GoesIn("Most", (3, 6f), (1, 0f), (20, 6f)) == 5);
        Check("one that stops is not", GoesIn("Most", (4, 6f), (1, null), (4, 6f)) == -1);

        var w = Activator.CreateInstance(type)!;
        bool Stopped(bool drew, double at) => (bool)type.GetMethod("HasJustStopped")!.Invoke(w, new object[] { drew, t0.AddSeconds(at) })!;
        bool Rests() => (bool)type.GetProperty("IsResting")!.GetValue(w)!;
        Check("while it draws the overlay stays", !Stopped(true, 0) && !Rests());
        Check("it stops: told once, and out", Stopped(false, 1) && !Stopped(false, 1.5) && Rests());
        Check("drawn once more to clear its window: still out", !Stopped(true, 2) && Rests() && !Stopped(false, 4) && Rests());
        Check("back once it draws for two and a half seconds again", !Stopped(true, 10) && !Stopped(true, 12) && Rests() && !Stopped(true, 12.5) && !Rests());

        var settings = Activator.CreateInstance(T("Pulse.Models.AppSettings"))!;
        var value = settings.GetType().GetProperty("InGameReach")!;
        Check("games only, until the player chooses more", (string)value.GetValue(settings)! == "Games" && (int)Reach("Games") == 0);
        value.SetValue(settings, "Everywhere"); settings.GetType().GetMethod("Sanitise", Any)!.Invoke(settings, null);
        Check("a value nobody knows is games only", (string)value.GetValue(settings)! == "Games");

        var source = Source("Services/InGame/GameCheck.cs");
        Check("at any reach, anti-cheat is looked for before the program is said to be one it may go into",
              source.IndexOf("Verdict.AntiCheat, antiCheat)", StringComparison.Ordinal) is > 0 and var found
              && found < source.IndexOf("Verdict.Unrecognised : Verdict.WhileDrawing", StringComparison.Ordinal));
        Check("the frame capture runs where it is needed to judge",
              Source("Services/FpsService.cs").Contains("bool wanted      = active.Contains(\"fps\") || lowOn || judging;"));

        var build = T("Pulse.Services.InGame.InGameLoader").GetMethod("Build", Any)!;
        object BuildOf(string file) { var head = new byte[1024]; using var f = File.OpenRead(file); f.ReadExactly(head); return build.Invoke(null, new object[] { head }); }
        string system = Environment.SystemDirectory;
        Check("the overlay of another Pulse build is told from this one's",
              Equals(BuildOf(Path.Combine(system, "kernel32.dll")), BuildOf(Path.Combine(system, "kernel32.dll"))) && !Equals(BuildOf(Path.Combine(system, "kernel32.dll")), BuildOf(Path.Combine(system, "user32.dll")))
              && build.Invoke(null, new object[] { new byte[1024] }) == null);

        var windows = T("Pulse.Services.InGame.ProgramWindows");
        bool MayDraw(int style) => (bool)windows.GetMethod("MayDraw", Any)!.Invoke(null, new object[] { style })!;
        Check("a window beside the one in front may have it, another program's overlay or tool may not",
              MayDraw(0) && MayDraw(0x100) && MayDraw(0x8) && !MayDraw(0x80) && !MayDraw(0x20) && !MayDraw(0x08000000));
        var front = windows.GetMethod("GetForegroundWindow", Any)!.Invoke(null, null)!;
        Check("the window in front is never covered", !(bool)windows.GetMethod("IsCovered", Any)!.Invoke(null, new[] { front })!);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < 20; i++) windows.GetMethod("OnScreenNow", Any)!.Invoke(null, null);
        Check("looking over the windows costs next to nothing", clock.ElapsedMilliseconds < 20 * 25, $"{clock.ElapsedMilliseconds / 20.0:F1} ms");

        // A block left by the Pulse before is taken over only when an administrator made it. One
        // made here belongs to whoever runs this: an administrator on GitHub, nobody special elsewhere.
        // Named, as Pulse's is: Windows records no owner for one without a name.
        using (var block = System.IO.MemoryMappedFiles.MemoryMappedFile.CreateNew($@"Local\PulseTest-{Guid.NewGuid()}", 4096))
        using (var me = System.Security.Principal.WindowsIdentity.GetCurrent())
        {
            var made = (bool)T("Pulse.Services.InGame.InGameBlockWriter").GetMethod("MadeByAnAdministrator", Any)!.Invoke(null, new object[] { block.SafeMemoryMappedFileHandle.DangerousGetHandle() })!;
            var owner = me.Owner!;
            bool special = owner.IsWellKnown(System.Security.Principal.WellKnownSidType.BuiltinAdministratorsSid) || owner.IsWellKnown(System.Security.Principal.WellKnownSidType.LocalSystemSid);
            Check("a block is taken over only from an administrator", made == special, $"made by one: {special}, said: {made}");
        }
        var writer = Source("Services/InGame/InGameBlockWriter.cs");
        Check("and any other is let go", writer.Contains("error == ERROR_ALREADY_EXISTS && MadeByAnAdministrator(_mapping)") && writer.Contains("else if (error == ERROR_ALREADY_EXISTS)"));
        Check("both sides number the states alike", Regex.IsMatch(Header(), @"DrawsParts = 5,") && (uint)Convert.ToUInt32(Enum.Parse(T("Pulse.Services.InGame.InGameLoader").GetNestedType("State", Any)!, "DrawsParts")) == 5);
    }

    // ── its place and settings ───────────────────────────────────────────────────

    static void WindowOverlayPlace()
    {
        var settingsType = T("Pulse.Models.AppSettings");
        var anchor = T("Pulse.Services.InGame.InGameOverlayService").GetMethod("WindowOverlayAnchor", Any)!;
        (float, float) Place(string position, double fx = -1, double fy = -1)
        {
            var s = Activator.CreateInstance(settingsType)!;
            settingsType.GetProperty("OverlayPosition")!.SetValue(s, position);
            settingsType.GetProperty("OverlayAnchorFx")!.SetValue(s, fx);
            settingsType.GetProperty("OverlayAnchorFy")!.SetValue(s, fy);
            return ((float, float))anchor.Invoke(null, new[] { s })!;
        }

        Check("top left", Place("TopLeft") == (0f, 0f));
        Check("top right", Place("TopRight") == (1f, 0f));
        Check("bottom left", Place("BottomLeft") == (0f, 1f));
        Check("bottom right", Place("BottomRight") == (1f, 1f));
        Check("dragged: the same share of the screen", Place("Custom", 0.25, 0.75) == (0.25f, 0.75f));
        Check("dragged but never placed: Pulse's default corner", Place("Custom") == (1f, 0f));
    }

    static void ReadingOrder()
    {
        var type = T("Pulse.Models.AppSettings");
        var order = T("Pulse.Services.InGame.InGameOverlayService").GetMethod("InGameOrder", Any)!;
        string Drawn(List<string> chosen, List<string> windowOrder, List<string> ownOrder)
        {
            var s = Activator.CreateInstance(type)!;
            type.GetProperty("InGameTileIds")!.SetValue(s, chosen);
            type.GetProperty("TileOrder")!.SetValue(s, windowOrder);
            type.GetProperty("InGameTileOrder")!.SetValue(s, ownOrder);
            return string.Join(",", (List<string>)order.Invoke(null, new[] { s })!);
        }

        var chosen = new List<string> { "fps", "fps_1low", "gpu_temp", "cpu_temp" };
        var window = new List<string> { "cpu_temp", "gpu_temp", "fps", "fps_1low", "ram_used" };
        Check("not arranged yet: the window overlay's order",
              Drawn(chosen, window, new List<string>()) == "cpu_temp,gpu_temp,fps,fps_1low");
        Check("arranged: its own order",
              Drawn(chosen, window, new List<string> { "fps_1low", "fps", "ram_used", "cpu_temp", "gpu_temp" }) == "fps_1low,fps,cpu_temp,gpu_temp");
        Check("a chosen reading missing from the order goes last, not lost",
              Drawn(new List<string> { "new_tile", "fps" }, window, new List<string>()) == "fps,new_tile");
        Check("only chosen readings are drawn, whatever the order lists",
              !Drawn(chosen, window, new List<string>()).Contains("ram_used"));
    }

    static void SettingsAreRepaired()
    {
        var type = T("Pulse.Models.AppSettings");
        var s = Activator.CreateInstance(type)!;
        Check("off by default", (bool)type.GetProperty("InGameOverlayEnabled")!.GetValue(s)! == false);
        // The default look: one straight line at the top centre, flush with the edge.
        Check("its own look on by default", (bool)type.GetProperty("InGameOwnLook")!.GetValue(s)! == true);
        Check("a straight line by default", (string)type.GetProperty("InGameLayout")!.GetValue(s)! == "Bar");
        Check("at the top centre by default",
              (double)type.GetProperty("InGameAnchorX")!.GetValue(s)! == 0.5 && (double)type.GetProperty("InGameAnchorY")!.GetValue(s)! == 0);
        Check("slightly see-through, solid background, normal size by default",
              (double)type.GetProperty("InGameOpacity")!.GetValue(s)! == 0.85 && (double)type.GetProperty("InGameBackgroundOpacity")!.GetValue(s)! == 1.0 &&
              (double)type.GetProperty("InGameScale")!.GetValue(s)! == 1.0);
        Check("its own five gaming readings by default, frame rate first",
              (bool)type.GetProperty("InGameOwnTiles")!.GetValue(s)! == true &&
              string.Join(",", (List<string>)type.GetProperty("InGameTileOrder")!.GetValue(s)!) == "fps,fps_1low,gpu_temp,gpu_usage,cpu_temp");

        type.GetProperty("InGameLayout")!.SetValue(s, "Diagonal");
        type.GetProperty("InGameOpacity")!.SetValue(s, double.NaN);
        type.GetProperty("InGameAnchorX")!.SetValue(s, 7.0);
        type.GetProperty("InGameScale")!.SetValue(s, 0.0);
        type.GetProperty("InGameTileIds")!.SetValue(s, new List<string> { "fps", "", "fps", "gpu_temp" });
        type.GetProperty("InGameExcludedGames")!.SetValue(s, new List<string> { "Game.exe", "game.EXE", " " });
        type.GetProperty("InGameTileOrder")!.SetValue(s, null);
        type.GetMethod("Sanitise", Any)!.Invoke(s, null);

        Check("an unknown layout becomes the list", (string)type.GetProperty("InGameLayout")!.GetValue(s)! == "List");
        Check("an unreadable opacity becomes the default", (double)type.GetProperty("InGameOpacity")!.GetValue(s)! == 0.85);
        Check("a place off the screen becomes the default", (double)type.GetProperty("InGameAnchorX")!.GetValue(s)! == 0.0);
        Check("a size of nothing becomes normal", (double)type.GetProperty("InGameScale")!.GetValue(s)! == 1.0);
        Check("readings: blanks and repeats dropped, order kept",
              string.Join(",", (List<string>)type.GetProperty("InGameTileIds")!.GetValue(s)!) == "fps,gpu_temp");
        Check("a missing reading order becomes empty, so it follows the window overlay",
              ((List<string>)type.GetProperty("InGameTileOrder")!.GetValue(s)!).Count == 0);
        Check("games turned off for: one each, without case",
              ((List<string>)type.GetProperty("InGameExcludedGames")!.GetValue(s)!).Count == 1);
    }
}
