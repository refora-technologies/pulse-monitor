// The overlay's look: Pulse's compact HUD (Views/OverlayWindow.xaml, CompactPanel) with the same
// colours and font, laid out as a list or a straight bar, drawn with ImGui's draw list. In games it
// is always the compact one, without the PULSE badge. Sizes are Pulse's in device-independent
// pixels, multiplied by the scale worked out for this frame. Nothing takes input.
#include "internal.h"

#include <algorithm>
#include <cfloat>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <string>
#include <vector>

#include "imgui.h"
#include "imgui_internal.h"   // ImTextCharFromUtf8

namespace pulse_ingame {
namespace {

// Pulse's colours (ViewModels/OverlayViewModel.cs and the overlay's XAML).
constexpr ImU32 Rgb(uint32_t rgb, float alpha = 1.0f) {
    return IM_COL32((rgb >> 16) & 0xFF, (rgb >> 8) & 0xFF, rgb & 0xFF, (int)(alpha * 255.0f + 0.5f));
}
// The compact HUD's colours (OverlayWindow.xaml's CompactPanel and OverlayViewModel.cs).
constexpr uint32_t kOutline = 0xA1A1AD, kPanel = 0x0E0E13, kDivider = 0x2E2E38;
constexpr uint32_t kLabel = 0xA1A1AD, kUnit = 0x8E8E9A;
constexpr uint32_t kNeutral = 0xF4F4F7, kNormal = 0x3DDC97, kWarn = 0xFFB454, kDanger = 0xFF5C6C;

uint32_t StateColor(uint8_t state) {
    switch (state) { case Normal: return kNormal; case Warn: return kWarn; case Danger: return kDanger; default: return kNeutral; }
}

ImFont* g_medium = nullptr; ImFont* g_bold = nullptr;

// Everything this frame draws with: the scale, and the two opacities Pulse's settings give.
struct Style {
    float s = 1;          // device-independent pixels to buffer pixels
    float overlay = 1;    // the whole overlay
    float panel = 1;      // the panel, its outline and dividers: never the readings
    ImU32 Col(uint32_t rgb, float alpha = 1) const { return Rgb(rgb, std::clamp(alpha * overlay, 0.0f, 1.0f)); }
    ImU32 Bg(uint32_t rgb, float alpha = 1) const { return Col(rgb, alpha * panel); }
};

ImVec2 Measure(ImFont* font, float size, const char* text) {
    return font->CalcTextSizeA(size, FLT_MAX, 0.0f, text);
}

void Text(ImDrawList* d, ImFont* font, float size, ImVec2 at, ImU32 color, const char* text) {
    d->AddText(font, size, at, color, text);
}

// A reading: its tile, the value as drawn, its colour, and for CPU Cores the bars drawn in the
// value's place.
struct Row { const Tile* tile; std::string value; uint8_t state; const uint8_t* cores = nullptr; int coreCount = 0; };

// The CPU Cores tile's bars, as the window overlay draws them (Views/CoreBars.cs): one per core,
// three wide with a one pixel gap at normal size, filled from the bottom, coloured as CPU Usage
// would be, green, amber from 70 and red from 90.
float CoreBarsWidth(const Row& r, float s) {
    return r.coreCount > 0 ? r.coreCount * 3 * s + (r.coreCount - 1) * 1 * s : 0;
}

void DrawCoreBars(ImDrawList* d, const Row& r, const Style& st, float x, float top, float h) {
    const float s = st.s, w = 3 * s, gap = 1 * s;
    for (int i = 0; i < r.coreCount; ++i) {
        float load = std::clamp((float)r.cores[i], 0.0f, 100.0f);
        float filled = std::max(1.0f * s, std::round(h * load / 100.0f));
        uint32_t color = load >= 90 ? kDanger : load >= 70 ? kWarn : kNormal;
        float left = x + i * (w + gap);
        d->AddRectFilled(ImVec2(left, top), ImVec2(left + w, top + h), st.Bg(0x30303A, 0.33f));
        d->AddRectFilled(ImVec2(left, top + h - filled), ImVec2(left + w, top + h), st.Col(color));
    }
}

// How wide a reading's value is: its text, or its bars.
float ValueWidth(const Row& r, float s) {
    return r.coreCount > 0 ? CoreBarsWidth(r, s) : Measure(g_bold, 12 * s, r.value.c_str()).x;
}

// The tiles to show: Pulse's, with the frame rate and 1% low filled in from the game's own frames.
std::vector<Row> Rows(const Block& b) {
    std::vector<Row> rows;
    for (uint32_t i = 0; i < b.tileCount; ++i) {
        const Tile& t = b.tiles[i];
        char v[sizeof t.value];
        std::snprintf(v, sizeof v, "%.*s", int(sizeof v) - 1, t.value);
        uint8_t state = t.state;
        float x;
        if (!std::strncmp(t.id, "fps", sizeof t.id)) {
            // Pulse formats every frame rate "F0" and gives FPS no thresholds, so it is neutral.
            if (CurrentFps(x)) std::snprintf(v, sizeof v, "%.0f", x); else std::snprintf(v, sizeof v, "--");
            state = Neutral;
        } else if (!std::strncmp(t.id, "fps_1low", sizeof t.id)) {
            if (OnePercentLow(x)) std::snprintf(v, sizeof v, "%.0f", x); else std::snprintf(v, sizeof v, "--");
            state = Neutral;
        }
        Row row{ &t, v, state };
        if (!std::strncmp(t.id, "cpu_cores", sizeof t.id) && b.coreCount > 0) {
            row.cores = b.cores;
            row.coreCount = (int)std::min<uint32_t>(b.coreCount, kMaxCores);
        }
        rows.push_back(row);
    }
    return rows;
}

// Which screen edges the panel sits against: anchored all the way to a side (a corner button, or a
// slider at 0% or 100%). Those sides are drawn flush and flat, like a laptop's camera notch coming
// out of the display.
struct Edges { bool top = false, right = false, bottom = false, left = false; };

Edges Touching(float ax, float ay) {
    Edges e;
    e.left = ax <= 0.0f; e.right = ax >= 1.0f; e.top = ay <= 0.0f; e.bottom = ay >= 1.0f;
    return e;
}

// Where a panel of this size sits: anchored the way the window overlay is, 2 px from the edge, or
// right against it on a side it is flush with.
ImVec2 Place(float W, float H, float w, float h, float ax, float ay, float s, const Edges& e) {
    float left = e.left ? 0 : 2 * s, right = e.right ? 0 : 2 * s, top = e.top ? 0 : 2 * s, bottom = e.bottom ? 0 : 2 * s;
    return ImVec2(left + ax * (W - w - left - right), top + ay * (H - h - top - bottom));
}

// Appends a quarter circle around c from point a to point b, the short way round.
void Quarter(std::vector<ImVec2>& out, ImVec2 c, ImVec2 a, ImVec2 b, float r) {
    const float pi = 3.14159265f;
    float a0 = std::atan2(a.y - c.y, a.x - c.x), a1 = std::atan2(b.y - c.y, b.x - c.x);
    float delta = a1 - a0;
    while (delta > pi) delta -= 2 * pi;
    while (delta < -pi) delta += 2 * pi;
    int steps = std::clamp((int)(r * 0.8f), 6, 24);
    for (int i = 0; i <= steps; ++i) {
        float t = a0 + delta * i / steps;
        out.push_back(ImVec2(c.x + std::cos(t) * r, c.y + std::sin(t) * r));
    }
}

// The panel: Pulse's rounded rectangle, except on a side flush with the screen's edge, which is
// flat, square at its corners, and flares into the edge with a small inward curve at each end
// where it meets a rounded side. Filled as one shape; the outline follows it everywhere but along
// the screen's edge itself.
void Panel(ImDrawList* d, ImVec2 p, ImVec2 q, const Style& st, const Edges& e) {
    const float s = st.s, R = 12 * s, ear = 8 * s;
    // Clockwise from the top left. Each corner: where it is, the way the side coming into it
    // runs, the way the side leaving it runs, and whether each of those sides is flush.
    struct Corner { ImVec2 k, in, out; bool inFlush, outFlush; };
    const Corner corners[4] = {
        { p,                  ImVec2(0, -1), ImVec2(1, 0),  e.left,   e.top },
        { ImVec2(q.x, p.y),   ImVec2(1, 0),  ImVec2(0, 1),  e.top,    e.right },
        { q,                  ImVec2(0, 1),  ImVec2(-1, 0), e.right,  e.bottom },
        { ImVec2(p.x, q.y),   ImVec2(-1, 0), ImVec2(0, -1), e.bottom, e.left },
    };
    auto at = [](ImVec2 k, ImVec2 a, float x, ImVec2 b, float y) { return ImVec2(k.x + a.x * x + b.x * y, k.y + a.y * x + b.y * y); };

    std::vector<ImVec2> pts;      // the whole outline
    std::vector<bool> drawn;      // whether the stroke reaches each point from the one before
    auto add = [&](const std::vector<ImVec2>& more, bool firstDrawn) {
        for (size_t i = 0; i < more.size(); ++i) { pts.push_back(more[i]); drawn.push_back(i == 0 ? firstDrawn : true); }
    };
    for (int i = 0; i < 4; ++i) {
        const Corner& c = corners[i];
        std::vector<ImVec2> arc;
        if (!c.inFlush && !c.outFlush) {
            // Rounded, as Pulse draws it.
            Quarter(arc, at(c.k, c.in, -R, c.out, R), at(c.k, c.in, -R, c.out, 0), at(c.k, c.in, 0, c.out, R), R);
            add(arc, true);
        } else if (c.inFlush && !c.outFlush) {
            // Leaving the edge: the flat side runs on past the corner, then curves in to meet this one.
            Quarter(arc, at(c.k, c.in, ear, c.out, ear), at(c.k, c.in, ear, c.out, 0), at(c.k, c.in, 0, c.out, ear), ear);
            add(arc, false);
        } else if (!c.inFlush && c.outFlush) {
            // Reaching the edge: this side curves out into the flat one.
            Quarter(arc, at(c.k, c.in, -ear, c.out, -ear), at(c.k, c.in, -ear, c.out, 0), at(c.k, c.in, 0, c.out, -ear), ear);
            add(arc, true);
        } else {
            add({ c.k }, false);  // both sides flush: a square corner in the screen's corner
        }
    }

    d->AddConcavePolyFilled(pts.data(), (int)pts.size(), st.Bg(kPanel));

    // The outline, in runs: a run ends where the outline would go along the screen's edge.
    const ImU32 line = st.Bg(kOutline, 0.18f);
    std::vector<ImVec2> run;
    size_t n = pts.size(), start = 0;
    for (size_t i = 0; i < n; ++i) if (!drawn[i]) { start = i; break; }   // begin after a gap, if there is one
    for (size_t j = 0; j <= n; ++j) {
        size_t i = (start + j) % n;
        if (j > 0 && !drawn[i]) {
            if (run.size() > 1) d->AddPolyline(run.data(), (int)run.size(), line, ImDrawFlags_None, 1 * s);
            run.clear();
        }
        if (j < n || drawn[i]) run.push_back(pts[i]);
    }
    if (run.size() > 1) {
        bool closed = std::all_of(drawn.begin(), drawn.end(), [](bool b) { return b; });
        if (closed) run.pop_back();
        d->AddPolyline(run.data(), (int)run.size(), line, closed ? ImDrawFlags_Closed : ImDrawFlags_None, 1 * s);
    }
}

// List: Pulse's compact HUD (OverlayWindow.xaml, CompactPanel) without its PULSE badge: radius 12,
// margin 14,10,14,9; one row per tile, each its own grid: the label in a stretching column (at
// least 80 wide), then the value (10 before, 4 after) and the unit (4 before) at the right edge.
void DrawList(ImDrawList* d, const std::vector<Row>& rows, const Style& st, float W, float H, float ax, float ay) {
    const float s = st.s;
    float labelH = Measure(g_medium, 11 * s, "Ag").y, valueH = Measure(g_bold, 12 * s, "0").y, unitH = Measure(g_medium, 10 * s, "Ag").y;
    float rowH = std::max(labelH, valueH) + 5 * s;  // 2.5 above and below each row
    float contentW = 0;
    for (const Row& r : rows) {
        float w = std::max(80 * s, Measure(g_medium, 11 * s, r.tile->label).x) + 10 * s +
                  ValueWidth(r, s) + 4 * s + 4 * s + Measure(g_medium, 10 * s, r.tile->unit).x;
        contentW = std::max(contentW, w);
    }
    float panelW = std::max(172 * s, 28 * s + contentW);
    float panelH = 10 * s + rows.size() * rowH + 9 * s;
    Edges e = Touching(ax, ay);
    ImVec2 p = Place(W, H, panelW, panelH, ax, ay, s, e), q(p.x + panelW, p.y + panelH);
    Panel(d, p, q, st, e);

    float x = p.x + 14 * s, right = q.x - 14 * s, y = p.y + 10 * s;
    for (const Row& r : rows) {
        float top = y + 2.5f * s, inner = rowH - 5 * s;
        float uw = Measure(g_medium, 10 * s, r.tile->unit).x;
        float vw = ValueWidth(r, s);
        float unitX = right - uw, valueX = unitX - 4 * s - 4 * s - vw;
        Text(d, g_medium, 11 * s, ImVec2(x, top + (inner - labelH) * 0.5f), st.Col(kLabel), r.tile->label);
        if (r.coreCount > 0) {
            float h = 12 * s;  // the window overlay's compact bars are 12 tall
            DrawCoreBars(d, r, st, valueX, top + (inner - h) * 0.5f, h);
        } else {
            Text(d, g_bold, 12 * s, ImVec2(valueX, top + (inner - valueH) * 0.5f), st.Col(StateColor(r.state)), r.value.c_str());
        }
        Text(d, g_medium, 10 * s, ImVec2(unitX, top + inner - unitH - 1 * s), st.Col(kUnit), r.tile->unit);  // bottom, 1 up
        y += rowH;
    }
}

// Bar: the same readings on one straight line, the "straight way". Same panel, outline,
// fonts and colours as the list; each reading is label, value and unit, with a thin divider between.
void DrawBar(ImDrawList* d, const std::vector<Row>& rows, const Style& st, float W, float H, float ax, float ay) {
    const float s = st.s;
    float labelH = Measure(g_medium, 11 * s, "Ag").y, valueH = Measure(g_bold, 12 * s, "0").y, unitH = Measure(g_medium, 10 * s, "Ag").y;
    float lineH = std::max(labelH, valueH);
    const float labelGap = 6 * s, unitGap = 3 * s, between = 11 * s;  // between a reading and a divider
    float contentW = 0;
    for (const Row& r : rows)
        contentW += Measure(g_medium, 11 * s, r.tile->label).x + labelGap + ValueWidth(r, s) +
                    unitGap + Measure(g_medium, 10 * s, r.tile->unit).x;
    if (rows.size() > 1) contentW += (rows.size() - 1) * (2 * between + 1 * s);
    float panelW = 28 * s + contentW, panelH = 8 * s + lineH + 8 * s;
    // Wider than the game's screen (many readings, or a small window): a list instead, rather
    // than a line running off both sides.
    if (panelW > W - 4 * s) { DrawList(d, rows, st, W, H, ax, ay); return; }
    Edges e = Touching(ax, ay);
    ImVec2 p = Place(W, H, panelW, panelH, ax, ay, s, e), q(p.x + panelW, p.y + panelH);
    Panel(d, p, q, st, e);

    float x = p.x + 14 * s, top = p.y + 8 * s;
    for (size_t i = 0; i < rows.size(); ++i) {
        const Row& r = rows[i];
        if (i > 0) {
            x += between;
            d->AddRectFilled(ImVec2(x, top + lineH * 0.15f), ImVec2(x + 1 * s, top + lineH * 0.85f), st.Bg(kDivider));
            x += 1 * s + between;
        }
        Text(d, g_medium, 11 * s, ImVec2(x, top + (lineH - labelH) * 0.5f), st.Col(kLabel), r.tile->label);
        x += Measure(g_medium, 11 * s, r.tile->label).x + labelGap;
        if (r.coreCount > 0) {
            float h = std::min(12 * s, lineH);
            DrawCoreBars(d, r, st, x, top + (lineH - h) * 0.5f, h);
        } else {
            Text(d, g_bold, 12 * s, ImVec2(x, top + (lineH - valueH) * 0.5f), st.Col(StateColor(r.state)), r.value.c_str());
        }
        x += ValueWidth(r, s) + unitGap;
        Text(d, g_medium, 10 * s, ImVec2(x, top + lineH - unitH - 1 * s), st.Col(kUnit), r.tile->unit);
        x += Measure(g_medium, 10 * s, r.tile->unit).x;
    }
}

}  // namespace

// Plus Jakarta Sans, from the "fonts" folder beside this DLL (OFL, shipped with Pulse). Without
// it the overlay still works, in ImGui's own font, and says so in the log.
bool LoadFonts() {
    ImGuiIO& io = ImGui::GetIO();
    char dir[MAX_PATH];
    HMODULE self = nullptr;
    GetModuleHandleExA(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                       reinterpret_cast<LPCSTR>(&LoadFonts), &self);
    DWORD n = GetModuleFileNameA(self, dir, MAX_PATH);
    char* slash = n ? std::strrchr(dir, '\\') : nullptr;
    if (slash) *slash = 0;
    auto load = [&](const char* name) -> ImFont* {
        char path[MAX_PATH];
        std::snprintf(path, sizeof path, "%s\\fonts\\%s", dir, name);
        if (GetFileAttributesA(path) == INVALID_FILE_ATTRIBUTES) return nullptr;
        return io.Fonts->AddFontFromFileTTF(path, 16.0f);
    };
    // The two weights the compact HUD uses: Medium for labels and units, Bold for values.
    g_medium = load("PlusJakartaSans-Medium.ttf");
    g_bold = load("PlusJakartaSans-Bold.ttf");
    bool all = g_medium && g_bold;
    if (!all) {
        ImFont* fallback = io.Fonts->AddFontDefault();
        if (!g_medium) g_medium = fallback;
        if (!g_bold) g_bold = fallback;
        Log("Plus Jakarta Sans not found beside the DLL; using ImGui's own font");
    }
    return all;
}

// ── other writing systems ───────────────────────────────────────────────────────
// Plus Jakarta Sans has the Latin letters only, and Pulse's names for its readings can be in any
// language. A writing system's letters come from the font Windows itself uses for it, added when a
// reading first needs it: most players never do, and a game should not carry what is not drawn.
// The file is mapped, not read in, so of its 15 to 20 MB only the few letters used take memory.
enum Script { Other, Han, Kana, Hangul, ScriptCount };
// The size is beside Plus Jakarta Sans at 16. Segoe UI's letters are smaller at the same size, which
// shows where the two stand in one word or line ("Температура GPU"): at 18.2 they are as tall.
constexpr struct { const char* medium; const char* bold; float size; } kScriptFonts[ScriptCount] = {
    {"segoeui.ttf", "segoeuib.ttf", 18.2f},  // Cyrillic, Greek, Vietnamese...
    {"msyh.ttc", "msyhbd.ttc", 16},           // Chinese
    {"YuGothM.ttc", "YuGothB.ttc", 16},       // Japanese, its Chinese characters included
    {"malgun.ttf", "malgunbd.ttf", 16},       // Korean
};

struct MappedFile { HANDLE mapping; void* data; };
std::vector<MappedFile> g_fontFiles;      // kept until the fonts are gone, as ImGui reads from them
bool g_scriptLoaded[ScriptCount] = {};

void AddWindowsFont(ImFont* to, const char* name, float pixels) {
    char path[MAX_PATH];
    UINT n = GetWindowsDirectoryA(path, MAX_PATH);
    if (!to || n == 0 || n > MAX_PATH - 40) return;
    std::snprintf(path + n, sizeof path - n, "\\Fonts\\%s", name);
    HANDLE file = CreateFileA(path, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING, 0, nullptr);
    if (file == INVALID_HANDLE_VALUE) { Log("Windows' font %s is not on this PC", name); return; }
    LARGE_INTEGER size{};
    GetFileSizeEx(file, &size);
    HANDLE mapping = size.QuadPart > 0 && size.QuadPart < 64ll << 20 ? CreateFileMappingA(file, nullptr, PAGE_READONLY, 0, 0, nullptr) : nullptr;
    CloseHandle(file);
    void* data = mapping ? MapViewOfFile(mapping, FILE_MAP_READ, 0, 0, 0) : nullptr;
    if (!data) { if (mapping) CloseHandle(mapping); return; }
    g_fontFiles.push_back({mapping, data});

    ImFontConfig config;
    config.MergeMode = true;
    config.DstFont = to;
    config.FontDataOwnedByAtlas = false;
    if (!ImGui::GetIO().Fonts->AddFontFromMemoryTTF(data, (int)size.QuadPart, pixels, &config)) Log("%s could not be used", name);
}

// Which writing systems a text needs beyond Plus Jakarta Sans. The signs Pulse itself uses, such
// as the degree sign, are below U+0250 and in the font.
void ScriptsIn(const char* text, int length, bool (&needed)[ScriptCount]) {
    for (const char* end = text + strnlen(text, length); text < end;) {
        unsigned int c = 0;
        text += std::max(1, ImTextCharFromUtf8(&c, text, end));
        if (c < 0x0250 || (c >= 0x2000 && c < 0x2070)) continue;
        if ((c >= 0x1100 && c < 0x1200) || (c >= 0x3130 && c < 0x3190) || (c >= 0xAC00 && c < 0xD7B0)) needed[Hangul] = true;
        else if (c >= 0x3040 && c < 0x3100) needed[Kana] = true;
        else if (c >= 0x2E80 && c < 0x10000 && !(c >= 0xE000 && c < 0xF900)) needed[Han] = true;
        else needed[Other] = true;
    }
}

// Called before a frame is begun, while the fonts may still be changed.
void AddMissingFonts(const Block& b) {
    bool needed[ScriptCount] = {};
    for (uint32_t i = 0; i < b.tileCount && i < kMaxTiles; ++i) {
        const Tile& t = b.tiles[i];
        ScriptsIn(t.label, sizeof t.label, needed);
        ScriptsIn(t.value, sizeof t.value, needed);
        ScriptsIn(t.unit, sizeof t.unit, needed);
    }
    // The first font with a letter draws it. Segoe UI first, as the Japanese and Chinese fonts
    // have Russian letters too, each as wide as a Chinese character; then Japanese before
    // Chinese, for the characters the two write differently.
    for (Script s : {Other, Kana, Hangul, Han}) {
        if (!needed[s] || g_scriptLoaded[s]) continue;
        g_scriptLoaded[s] = true;   // tried once, found or not
        AddWindowsFont(g_medium, kScriptFonts[s].medium, kScriptFonts[s].size);
        if (g_bold != g_medium) AddWindowsFont(g_bold, kScriptFonts[s].bold, kScriptFonts[s].size);
    }
}

// Whether there is anything to draw this frame, asked before any of the drawing work: with the
// overlay switched off, turned off for this game, another game's turn, or Pulse closed, a game
// pays next to nothing for having it inside. No buffer is taken, no ImGui frame built, nothing is
// sent to the graphics card. Drawing nothing would otherwise still cost over a tenth of a
// millisecond a frame.
bool ShouldDraw() {
    Block b;
    bool draw = ReadBlock(b) && b.enabled && b.tileCount > 0 &&
                (b.targetPid == 0 || b.targetPid == GetCurrentProcessId());
    if (!draw) ReportStatus(Hidden);
    return draw;
}

void BuildOverlay(float width, float height, float pixelsPerDip) {
    ImGuiIO& io = ImGui::GetIO();
    io.DisplaySize = ImVec2(width, height);
    io.DeltaTime = 1.0f / 60.0f;  // nothing animates; ImGui only needs a positive step

    Block b;
    bool read = ReadBlock(b);
    if (read) AddMissingFonts(b);
    ImGui::NewFrame();

    // Nothing is drawn without Pulse's readings, or while the player has it turned off or hidden:
    // a player should never see stale numbers or a message meant for us. Only in the game Pulse
    // names, the one in front: a game in the background, or one the player turned it off for,
    // leaves the window overlay to show instead, so there are never two.
    bool draw = read && b.enabled && b.tileCount > 0 &&
                (b.targetPid == 0 || b.targetPid == GetCurrentProcessId());
    ReportStatus(draw ? Drawing : Hidden);
    if (draw) {
        Style st;
        // The same size on screen as the window overlay: its scale, times the screen's scaling,
        // times any stretch from a game rendering at a different resolution than its window.
        st.s = std::clamp(b.scale, 0.5f, 3.0f) * std::clamp(pixelsPerDip, 0.5f, 6.0f);
        st.overlay = std::clamp(b.overlayOpacity, 0.0f, 1.0f);
        st.panel = std::clamp(b.panelOpacity, 0.0f, 1.0f);
        float ax = std::clamp(b.anchorX, 0.0f, 1.0f), ay = std::clamp(b.anchorY, 0.0f, 1.0f);
        std::vector<Row> rows = Rows(b);
        if (b.layout == Bar) DrawBar(ImGui::GetForegroundDrawList(), rows, st, width, height, ax, ay);
        else DrawList(ImGui::GetForegroundDrawList(), rows, st, width, height, ax, ay);
    }

    ImGui::Render();
}

// The part of the frame that is seen, and how many of its pixels make one device-independent
// pixel: the scaling Windows applies on the program's screen (what sizes the window overlay), times
// any stretch between the frame and the window.
//
// Most programs have the whole frame stretched over their window. Some make it as large as the
// screen and show only its top left part, as it is (no scaling), or name a part of it to show.
// Asked every frame, so the overlay follows while a window is being resized; only the screen's
// scaling, which rarely changes, is looked up once a second.
Seen SeenPart(IDXGISwapChain* chain, float width, float height) {
    Seen seen{ width, height, 1.0f };
    DXGI_SWAP_CHAIN_DESC desc{};
    if (FAILED(chain->GetDesc(&desc)) || !desc.OutputWindow) return seen;

    static ULONGLONG nextLook = 0;
    static float dpi = 1.0f;
    ULONGLONG now = GetTickCount64();
    if (now >= nextLook) {
        nextLook = now + 1000;
        UINT d = GetDpiForWindow(desc.OutputWindow);
        dpi = d ? d / 96.0f : 1.0f;
    }
    RECT client{};
    GetClientRect(desc.OutputWindow, &client);

    DXGI_SCALING scaling = DXGI_SCALING_STRETCH;
    IDXGISwapChain2* chain2 = nullptr;
    if (SUCCEEDED(chain->QueryInterface(IID_PPV_ARGS(&chain2)))) {
        DXGI_SWAP_CHAIN_DESC1 desc1{};
        if (SUCCEEDED(chain2->GetDesc1(&desc1))) scaling = desc1.Scaling;
        UINT w = 0, h = 0;
        if (SUCCEEDED(chain2->GetSourceSize(&w, &h)) && w && h) {
            seen.width = std::min(seen.width, float(w));
            seen.height = std::min(seen.height, float(h));
        }
        chain2->Release();
    }
    if (client.right <= 0 || client.bottom <= 0) return seen;
    if (scaling == DXGI_SCALING_NONE) {
        seen.width = std::min(seen.width, float(client.right));
        seen.height = std::min(seen.height, float(client.bottom));
        seen.pixelsPerDip = dpi;
    } else {
        seen.pixelsPerDip = dpi * seen.width / float(client.right);
    }
    return seen;
}

// ImGui for this overlay: no files written, no mouse, no keyboard, Pulse's fonts.
void SetUpImGui() {
    IMGUI_CHECKVERSION();
    ImGui::CreateContext();
    ImGuiIO& io = ImGui::GetIO();
    io.IniFilename = nullptr;
    io.LogFilename = nullptr;
    io.ConfigFlags |= ImGuiConfigFlags_NoMouse | ImGuiConfigFlags_NoKeyboard;
    io.MouseDrawCursor = false;
    LoadFonts();
}

void ShutDownImGui() {
    if (ImGui::GetCurrentContext()) ImGui::DestroyContext();
    g_medium = g_bold = nullptr;
    for (auto& f : g_fontFiles) { UnmapViewOfFile(f.data); CloseHandle(f.mapping); }
    g_fontFiles.clear();
    std::fill(std::begin(g_scriptLoaded), std::end(g_scriptLoaded), false);
}

}  // namespace pulse_ingame
