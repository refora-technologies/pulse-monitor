// How the overlay gets into the frame: the swap chain's function table.
//
// Every DXGI swap chain of a kind shares one table of functions. Replacing the table's Present,
// Present1, ResizeBuffers and ResizeBuffers1 entries with ours puts the overlay in every frame,
// and each of ours calls the entry that was there before, so it chains with other overlays in
// either order. Chosen over hooking the functions' code (Detours): RivaTuner Statistics Server,
// on its default settings, puts the original code back within half a second, so a code hook
// silently never runs on many gamers' PCs. It leaves tables alone.
//
// A watchdog checks every few seconds that our entries are still ours. If another program
// replaced one, it says so in the log and steps aside: it never puts ours back.
//
// Steam's overlay puts a jump to itself over the start of Windows' functions, and does the same to
// the functions of each swap chain made later: if ours are in the table by then, to ours. Steam
// then calls ours for Windows' own, while ours calls Windows' own, which jumps to Steam: each
// calls the other until the game runs out of stack and crashes (One-armed robber, The Factory Must
// Fall). So ours go in only after every throwaway swap chain is made; and each of ours notices
// when it is called again for the same frame, and then goes into Windows' function past any jump
// at its start, with the first instructions copied from Windows' file on disk.
#include "internal.h"

#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <initializer_list>

namespace pulse_ingame {

std::atomic<bool> g_disabled{ false };
ExecuteFn g_originalExecute = nullptr;

namespace {

using PresentFn = HRESULT(STDMETHODCALLTYPE*)(IDXGISwapChain*, UINT, UINT);
using Present1Fn = HRESULT(STDMETHODCALLTYPE*)(IDXGISwapChain1*, UINT, UINT, const DXGI_PRESENT_PARAMETERS*);
using ResizeFn = HRESULT(STDMETHODCALLTYPE*)(IDXGISwapChain*, UINT, UINT, UINT, DXGI_FORMAT, UINT);
using Resize1Fn = HRESULT(STDMETHODCALLTYPE*)(IDXGISwapChain3*, UINT, UINT, UINT, DXGI_FORMAT, UINT, const UINT*, IUnknown* const*);

constexpr int kPresent = 8, kResizeBuffers = 13, kPresent1 = 22, kResizeBuffers1 = 39, kExecuteCommandLists = 10;

struct Table {
    void** table = nullptr;
    PresentFn present = nullptr; Present1Fn present1 = nullptr;
    ResizeFn resize = nullptr; Resize1Fn resize1 = nullptr;
    // Windows' own functions, for when the call comes back round (above). Null when not known.
    PresentFn windowsPresent = nullptr; Present1Fn windowsPresent1 = nullptr;
    ResizeFn windowsResize = nullptr; Resize1Fn windowsResize1 = nullptr;
};
Table g_tables[4];
void** g_queueTable = nullptr;
ExecuteFn g_windowsExecute = nullptr;

// ---- Windows' own entries ---------------------------------------------------------------------

// The length of one instruction of the kinds a function starts with (saving registers, making room
// on the stack), or 0 for any other, and for one that addresses memory relative to where it is:
// those cannot be run from anywhere else.
int InstructionLength(const BYTE* code) {
    int i = 0;
    if ((code[i] & 0xF0) == 0x40) ++i;                     // REX
    BYTE op = code[i++];
    if (op >= 0x50 && op <= 0x5F) return i;                 // push, pop
    auto withModRM = [&](int immediate) {
        BYTE m = code[i++];
        int mod = m >> 6, rm = m & 7;
        if (mod == 0 && rm == 5) return 0;                  // relative to the instruction
        if (mod != 3 && rm == 4) { BYTE sib = code[i++]; if (mod == 0 && (sib & 7) == 5) i += 4; }
        if (mod == 1) i += 1; else if (mod == 2) i += 4;
        return i + immediate;
    };
    switch (op) {
        case 0x89: case 0x8B: case 0x8D: case 0x31: case 0x33: case 0x2B: case 0x03: case 0x85: case 0x39: case 0x3B: return withModRM(0);
        case 0x83: return withModRM(1);
        case 0x81: case 0xC7: return withModRM(4);
        case 0x0F: {                                        // movaps / movups, saving xmm registers
            BYTE op2 = code[i++];
            return op2 == 0x28 || op2 == 0x29 || op2 == 0x10 || op2 == 0x11 ? withModRM(0) : 0;
        }
    }
    return 0;
}

// A way into Windows' function that goes past anything put at its start since it was loaded.
// Another overlay (Steam's) puts a jump to itself over the first bytes, and once it has gone in
// after ours, that jump leads back to ours. The first instructions, as the file on disk has them,
// are copied out, followed by a jump to the rest of the function, where nothing was changed.
// The function's own address when nothing could be copied: right as long as nobody jumps away.
void* PastJumps(BYTE* function, const BYTE (&original)[32]) {
    int changed = 0;                                        // how far the start differs from the file
    for (int k = 0; k < 32; ++k) if (function[k] != original[k]) changed = k + 1;
    if (changed > 16) return function;                      // not a jump at the start: leave it
    // As much as a long jump would cover, so one put there later is gone past too.
    int need = changed > 14 ? changed : 14, copied = 0;
    while (copied < need) {
        int length = InstructionLength(original + copied);
        if (length == 0 || copied + length > 32) break;
        copied += length;
    }
    if (copied < changed || copied < 5) return function;
    BYTE* way = static_cast<BYTE*>(VirtualAlloc(nullptr, 64, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE));
    if (!way) return function;
    std::memcpy(way, original, copied);
    BYTE jump[14] = { 0xFF, 0x25, 0, 0, 0, 0 };             // jmp [rip+0], then the address
    ULONGLONG rest = ULONGLONG(function) + copied;
    std::memcpy(jump + 6, &rest, sizeof rest);
    std::memcpy(way + copied, jump, sizeof jump);
    DWORD old;
    if (!VirtualProtect(way, 64, PAGE_EXECUTE_READ, &old)) { VirtualFree(way, 0, MEM_RELEASE); return function; }
    FlushInstructionCache(GetCurrentProcess(), way, 64);
    return way;
}

// The entry a table had when Windows loaded it: the value in the file on disk, moved to where the
// file is loaded. Trusted only if the file is the one loaded, which is checked on the first
// entries, the ones no overlay replaces (QueryInterface, AddRef, Release...): each must read the
// same from the file as in memory. Null when anything does not fit.
void* WindowsEntry(void** table, int slot) {
    HMODULE module = nullptr;
    if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                            reinterpret_cast<LPCWSTR>(table), &module) || !module) return nullptr;
    BYTE* base = reinterpret_cast<BYTE*>(module);
    auto* nt = reinterpret_cast<IMAGE_NT_HEADERS64*>(base + reinterpret_cast<IMAGE_DOS_HEADER*>(base)->e_lfanew);
    if (nt->OptionalHeader.Magic != IMAGE_NT_OPTIONAL_HDR64_MAGIC) return nullptr;
    const SIZE_T size = nt->OptionalHeader.SizeOfImage;

    // Where an entry's eight bytes are in the file, from the loaded copy's section list.
    auto fileOffset = [&](const void* at, LONGLONG& offset) {
        SIZE_T rva = static_cast<const BYTE*>(at) - base;
        IMAGE_SECTION_HEADER* s = IMAGE_FIRST_SECTION(nt);
        for (WORD i = 0; i < nt->FileHeader.NumberOfSections; ++i, ++s)
            if (rva >= s->VirtualAddress && rva + sizeof(void*) <= SIZE_T(s->VirtualAddress) + s->SizeOfRawData) {
                offset = LONGLONG(rva - s->VirtualAddress) + s->PointerToRawData;
                return true;
            }
        return false;
    };
    auto executable = [&](ULONGLONG address) {
        if (address < ULONGLONG(base) || address >= ULONGLONG(base) + size) return false;
        SIZE_T rva = SIZE_T(address - ULONGLONG(base));
        IMAGE_SECTION_HEADER* s = IMAGE_FIRST_SECTION(nt);
        for (WORD i = 0; i < nt->FileHeader.NumberOfSections; ++i, ++s)
            if (rva >= s->VirtualAddress && rva < SIZE_T(s->VirtualAddress) + s->Misc.VirtualSize)
                return (s->Characteristics & IMAGE_SCN_MEM_EXECUTE) != 0;
        return false;
    };

    wchar_t path[MAX_PATH];
    DWORD length = GetModuleFileNameW(module, path, MAX_PATH);
    if (length == 0 || length >= MAX_PATH) return nullptr;
    HANDLE file = CreateFileW(path, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING, 0, nullptr);
    if (file == INVALID_HANDLE_VALUE) return nullptr;
    auto read = [&](LONGLONG offset, void* into, DWORD bytes) {
        LARGE_INTEGER at; at.QuadPart = offset; DWORD got = 0;
        return SetFilePointerEx(file, at, nullptr, FILE_BEGIN) && ReadFile(file, into, bytes, &got, nullptr) && got == bytes;
    };

    void* found = nullptr;
    LONG ntAt = 0; ULONGLONG fileBase = 0;
    // The base the file was built for: the loaded copy's header has the base it was moved to.
    if (read(0x3C, &ntAt, sizeof ntAt) && read(LONGLONG(ntAt) + 4 + sizeof(IMAGE_FILE_HEADER) + offsetof(IMAGE_OPTIONAL_HEADER64, ImageBase), &fileBase, sizeof fileBase)) {
        auto fromFile = [&](int s, ULONGLONG& value) {
            LONGLONG offset; ULONGLONG raw;
            if (!fileOffset(&table[s], offset) || !read(offset, &raw, sizeof raw)) return false;
            value = raw - fileBase + ULONGLONG(base);
            return true;
        };
        bool same = true;
        for (int s = 0; s < 3 && same; ++s) {   // IUnknown's three, the same in every table
            ULONGLONG value;
            same = fromFile(s, value) && value == ULONGLONG(table[s]);
        }
        ULONGLONG value;
        LONGLONG codeAt;
        BYTE original[32];
        if (same && fromFile(slot, value) && executable(value) && fileOffset(reinterpret_cast<void*>(value), codeAt)
            && read(codeAt, original, sizeof original))
            found = PastJumps(reinterpret_cast<BYTE*>(value), original);
    }
    CloseHandle(file);
    return found;
}

bool g_loopLogged = false;
void LoopNoticed() {
    if (g_loopLogged) return;
    g_loopLogged = true;
    Log("another overlay calls this one back for the same frame; going on to Windows directly from there");
}

// The object each of ours is working on, on this thread, to notice being called back for it.
thread_local const void* t_inPresent = nullptr;
thread_local const void* t_inPresent1 = nullptr;
thread_local const void* t_inResize = nullptr;
thread_local const void* t_inResize1 = nullptr;
thread_local const void* t_inExecute = nullptr;

// Holds the object for the length of one of ours, and puts the outer one back after.
struct Inside {
    const void*& slot; const void* outer;
    Inside(const void*& s, const void* object) : slot(s), outer(s) { slot = object; }
    ~Inside() { slot = outer; }
};

Table* TableOf(void* object) {
    void** table = *reinterpret_cast<void***>(object);
    for (Table& t : g_tables) if (t.table == table) return &t;
    return nullptr;
}

// ---- the queue a DirectX 12 game shows its frames with ------------------------------------

thread_local ID3D12CommandQueue* t_lastDirectQueue = nullptr;
std::atomic<ID3D12CommandQueue*> g_lastDirectQueue{ nullptr };

void STDMETHODCALLTYPE HookedExecuteCommandLists(ID3D12CommandQueue* queue, UINT count, ID3D12CommandList* const* lists) {
    if (t_inExecute == queue) {
        LoopNoticed();
        if (g_windowsExecute) { g_originalExecute = g_windowsExecute; g_windowsExecute(queue, count, lists); }
        return;
    }
    Inside inside(t_inExecute, queue);
    if (queue != t_lastDirectQueue && queue->GetDesc().Type == D3D12_COMMAND_LIST_TYPE_DIRECT) {
        t_lastDirectQueue = queue;
        g_lastDirectQueue = queue;
    }
    g_originalExecute(queue, count, lists);
}

// ---- which chain is drawn on, with what ------------------------------------------------------

enum class Api { None, Dx11, Dx12 };
Api g_api = Api::None;
const void* g_bound = nullptr;      // the chain the renderer is set up for
bool g_rebind = false;              // set by a resize of the bound DirectX 12 chain
const void* g_refused = nullptr;    // a chain no renderer could take; not retried every frame
std::atomic<long long> g_presentsSeen{ 0 };

#ifdef PULSE_INGAME_TESTING
long long g_faultAfter = -1;        // test builds only: force an error after this many draws
long long g_draws = 0;
double g_drawMsTotal = 0;      // the overlay's own time in frames since the last report
long long g_drawCount = 0;
#endif

void Unbind() {
    if (g_api == Api::Dx11) Dx11Shutdown();
    if (g_api == Api::Dx12) Dx12Shutdown();
    g_api = Api::None;
    g_bound = nullptr;
}

bool Bind(IDXGISwapChain* chain) {
    ID3D11Device* d11 = nullptr; ID3D12Device* d12 = nullptr;
    if (SUCCEEDED(chain->GetDevice(IID_PPV_ARGS(&d11)))) {
        if (!Dx11Init(chain, d11)) { Dx11Shutdown(); return false; }
        g_api = Api::Dx11;
    } else if (SUCCEEDED(chain->GetDevice(IID_PPV_ARGS(&d12)))) {
        if (!Dx12Init(chain, d12)) {
            Dx12Shutdown();
            // Waiting for the queue is retried next frame; anything else is not retried.
            if (Dx12GaveUp() || FindDirectQueue(nullptr)) g_refused = chain;
            return false;
        }
        g_api = Api::Dx12;
    } else {
        Log("a swap chain that is neither DirectX 11 nor 12; not drawn on");
        ReportStatus(NotDirectX);
        g_refused = chain;
        return false;
    }
    g_bound = chain;
    return true;
}

// A program may show only the parts of a frame that changed. The overlay is not among them: it
// would be seen in pieces, and stay behind where the program does not draw again. Left for a
// while after the last such frame, as these programs mix them with whole ones.
ULONGLONG g_partsUntil = 0;

bool ShowsParts(IDXGISwapChain1* chain, const DXGI_PRESENT_PARAMETERS* params) {
    if (!params || (!params->DirtyRectsCount && !params->pScrollRect)) return false;
    DXGI_SWAP_CHAIN_DESC1 desc;
    if (params->pScrollRect || !params->pDirtyRects || FAILED(chain->GetDesc1(&desc))) return true;
    for (UINT i = 0; i < params->DirtyRectsCount; ++i) {
        const RECT& r = params->pDirtyRects[i];
        if (r.left <= 0 && r.top <= 0 && r.right >= (LONG)desc.Width && r.bottom >= (LONG)desc.Height) return false;
    }
    return true;
}

void Draw(IDXGISwapChain* chain, bool parts) {
    // Only the chain being played, decided the way Pulse decides it: not a launcher, splash
    // screen or second window that happened to present first.
    const void* played = DominantChain();
    if (!played || chain != played || chain == g_refused) return;

    if (parts) g_partsUntil = GetTickCount64() + 5000;
    if (g_partsUntil) {
        if (GetTickCount64() < g_partsUntil) { ReportStatus(DrawsParts); return; }
        g_partsUntil = 0;
    }

    if (g_bound != chain || g_rebind) {
        if (g_bound) Log(g_rebind ? "the swap chain changed buffer count or format; setting up again" : "the game moved to another swap chain; following it");
        Unbind();
        g_rebind = false;
        if (!Bind(chain)) return;
    }
#ifdef PULSE_INGAME_TESTING
    if (g_faultAfter >= 0 && ++g_draws > g_faultAfter) throw 1;
    // Test builds report what the overlay shows every two seconds, so tests can compare it.
    static ULONGLONG nextReport = 0;
    ULONGLONG now = GetTickCount64();
    if (now >= nextReport) {
        nextReport = now + 2000;
        float fps = -1, low = -1;
        CurrentFps(fps); OnePercentLow(low);
        Log("test: drawing on chain %p, fps %.2f, 1%% low %.2f, worked out %.0f ms ago, at clock %.3f, low from %.3f, overlay %.4f ms per frame",
            chain, fps, low, TestReadingAgeMs(), TestReadingClockMs(), TestLowFromClockMs(), g_drawCount ? g_drawMsTotal / g_drawCount : 0.0);
        g_drawMsTotal = 0; g_drawCount = 0;
    }
#endif
#ifdef PULSE_INGAME_TESTING
    // Test builds time the overlay's own work in every frame: its true cost, which comparing
    // whole runs cannot resolve on a busy PC.
    LARGE_INTEGER t0, t1, f; QueryPerformanceCounter(&t0);
#endif
    if (g_api == Api::Dx11) Dx11Draw(chain); else Dx12Draw(chain);
#ifdef PULSE_INGAME_TESTING
    QueryPerformanceCounter(&t1); QueryPerformanceFrequency(&f);
    g_drawMsTotal += double(t1.QuadPart - t0.QuadPart) * 1000.0 / double(f.QuadPart);
    ++g_drawCount;
#endif
}

thread_local int t_depth = 0;  // DXGI may pass one present through the other: count and draw once

void OnFrame(IDXGISwapChain* chain, UINT flags, bool parts) {
    if (t_depth != 1 || (flags & DXGI_PRESENT_TEST)) return;
    ++g_presentsSeen;
    OnPresent(chain);
    if (g_disabled) { ReportStatus(SwitchedOff); return; }
    try {
        Draw(chain, parts);
    } catch (...) {
        g_disabled = true;
        Log("an error inside the overlay; switched off for this session, the game carries on");
    }
}

// Called back for the same frame: Windows' own function, or, if that could not be read, the frame
// is not shown rather than the game crashing. From then on ours calls Windows directly, as the
// other overlay already runs before ours; otherwise it would run twice in every frame.
constexpr HRESULT kNotShown = S_OK;

HRESULT STDMETHODCALLTYPE HookedPresent(IDXGISwapChain* chain, UINT sync, UINT flags) {
    Table* t = TableOf(chain);
    if (t_inPresent == chain) { LoopNoticed(); if (t->windowsPresent) t->present = t->windowsPresent; return t->windowsPresent ? t->windowsPresent(chain, sync, flags) : kNotShown; }
    Inside inside(t_inPresent, chain);
    ++t_depth;
    OnFrame(chain, flags, false);
    HRESULT hr = t->present(chain, sync, flags);
    --t_depth;
    return hr;
}

HRESULT STDMETHODCALLTYPE HookedPresent1(IDXGISwapChain1* chain, UINT sync, UINT flags, const DXGI_PRESENT_PARAMETERS* params) {
    Table* t = TableOf(chain);
    if (t_inPresent1 == chain) { LoopNoticed(); if (t->windowsPresent1) t->present1 = t->windowsPresent1; return t->windowsPresent1 ? t->windowsPresent1(chain, sync, flags, params) : kNotShown; }
    Inside inside(t_inPresent1, chain);
    ++t_depth;
    OnFrame(chain, flags, ShowsParts(chain, params));
    HRESULT hr = t->present1(chain, sync, flags, params);
    --t_depth;
    return hr;
}

void BeforeResize(IDXGISwapChain* chain) {
    if (chain == g_bound && g_api == Api::Dx12) Dx12BeforeResize();
}

void AfterResize(IDXGISwapChain* chain, HRESULT hr) {
    // DirectX 12's setup depends on the buffer count and format, which a resize can change. Only
    // then is it set up again: a game switching to windowed can resize a dozen times in a few
    // seconds, and rebuilding on each is wasted work.
    if (SUCCEEDED(hr) && chain == g_bound && g_api == Api::Dx12 && !Dx12StillMatches(chain)) g_rebind = true;
}

HRESULT STDMETHODCALLTYPE HookedResizeBuffers(IDXGISwapChain* chain, UINT count, UINT w, UINT h, DXGI_FORMAT format, UINT flags) {
    Table* t = TableOf(chain);
    if (t_inResize == chain) { LoopNoticed(); if (t->windowsResize) t->resize = t->windowsResize; return t->windowsResize ? t->windowsResize(chain, count, w, h, format, flags) : E_FAIL; }
    Inside inside(t_inResize, chain);
    BeforeResize(chain);
    HRESULT hr = t->resize(chain, count, w, h, format, flags);
    AfterResize(chain, hr);
    return hr;
}

HRESULT STDMETHODCALLTYPE HookedResizeBuffers1(IDXGISwapChain3* chain, UINT count, UINT w, UINT h, DXGI_FORMAT format, UINT flags,
                                              const UINT* nodes, IUnknown* const* queues) {
    Table* t = TableOf(chain);
    if (t_inResize1 == chain) { LoopNoticed(); if (t->windowsResize1) t->resize1 = t->windowsResize1; return t->windowsResize1 ? t->windowsResize1(chain, count, w, h, format, flags, nodes, queues) : E_FAIL; }
    Inside inside(t_inResize1, chain);
    BeforeResize(chain);
    HRESULT hr = t->resize1(chain, count, w, h, format, flags, nodes, queues);
    AfterResize(chain, hr);
    return hr;
}

// ---- putting the entries in, and watching them -----------------------------------------------

bool PatchSlot(void** table, int slot, void* hook, void** original) {
    if (table[slot] == hook) return true;  // already ours
    DWORD old;
    if (!VirtualProtect(&table[slot], sizeof(void*), PAGE_READWRITE, &old)) return false;
    *original = table[slot];
    table[slot] = hook;
    VirtualProtect(&table[slot], sizeof(void*), old, &old);
    return true;
}

bool HookTable(IDXGISwapChain* chain, bool has1, bool has3) {
    void** table = *reinterpret_cast<void***>(chain);
    for (Table& t : g_tables) if (t.table == table) return true;  // shared with a kind already done
    for (Table& t : g_tables) {
        if (t.table) continue;
        t.table = table;
        t.windowsPresent = reinterpret_cast<PresentFn>(WindowsEntry(table, kPresent));
        t.windowsResize = reinterpret_cast<ResizeFn>(WindowsEntry(table, kResizeBuffers));
        if (has1) t.windowsPresent1 = reinterpret_cast<Present1Fn>(WindowsEntry(table, kPresent1));
        if (has3) t.windowsResize1 = reinterpret_cast<Resize1Fn>(WindowsEntry(table, kResizeBuffers1));
        if (!t.windowsPresent) Log("Windows' own present could not be read; if another overlay calls this one back, that frame is not shown");
        bool ok = PatchSlot(table, kPresent, reinterpret_cast<void*>(&HookedPresent), reinterpret_cast<void**>(&t.present)) &&
                  PatchSlot(table, kResizeBuffers, reinterpret_cast<void*>(&HookedResizeBuffers), reinterpret_cast<void**>(&t.resize));
        if (ok && has1) ok = PatchSlot(table, kPresent1, reinterpret_cast<void*>(&HookedPresent1), reinterpret_cast<void**>(&t.present1));
        if (ok && has3) ok = PatchSlot(table, kResizeBuffers1, reinterpret_cast<void*>(&HookedResizeBuffers1), reinterpret_cast<void**>(&t.resize1));
        return ok;
    }
    Log("more kinds of swap chain than expected; one is not hooked");
    return false;
}

// What kind of code replaced an entry, never its name: the log promises no program, game or file
// name, and the code may be the game itself or another program the player has.
const char* KindOf(void* address) {
    HMODULE m = nullptr;
    if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                            static_cast<LPCWSTR>(address), &m) || !m)
        return "code outside any file";
    if (m == GetModuleHandleW(nullptr)) return "the program itself";
    wchar_t path[MAX_PATH], windows[MAX_PATH];
    UINT n = GetSystemWindowsDirectoryW(windows, MAX_PATH);
    if (n > 0 && n < MAX_PATH && GetModuleFileNameW(m, path, MAX_PATH) && _wcsnicmp(path, windows, n) == 0) return "a part of Windows";
    return "another library in the program";
}

DWORD WINAPI Watchdog(void*) {
    struct Watched { void** table; int slot; void* ours; bool replaced; };
    Watched watched[4 * 4 + 1] = {};
    int n = 0;
    for (Table& t : g_tables) {
        if (!t.table) continue;
        watched[n++] = { t.table, kPresent, reinterpret_cast<void*>(&HookedPresent), false };
        watched[n++] = { t.table, kResizeBuffers, reinterpret_cast<void*>(&HookedResizeBuffers), false };
        if (t.present1) watched[n++] = { t.table, kPresent1, reinterpret_cast<void*>(&HookedPresent1), false };
        if (t.resize1) watched[n++] = { t.table, kResizeBuffers1, reinterpret_cast<void*>(&HookedResizeBuffers1), false };
    }
    if (g_queueTable) watched[n++] = { g_queueTable, kExecuteCommandLists, reinterpret_cast<void*>(&HookedExecuteCommandLists), false };

    long long lastPresents = g_presentsSeen;
    for (;;) {
        Sleep(3000);
        long long presents = g_presentsSeen;
        for (int i = 0; i < n; ++i) {
            Watched& w = watched[i];
            bool replaced = w.table[w.slot] != w.ours;
            if (replaced == w.replaced) continue;
            w.replaced = replaced;
            if (replaced)
                Log("entry %d was replaced by %s; %s. Stepping aside, not putting ours back.", w.slot,
                    KindOf(w.table[w.slot]),
                    presents > lastPresents ? "frames still reach the overlay through it" : "no frames reach the overlay now");
            else
                Log("entry %d is ours again", w.slot);
        }
        lastPresents = presents;
    }
}

}  // namespace

// The queue a DirectX 12 game last submitted direct work to on the presenting thread, or on any
// thread, as long as it belongs to the given device. With a null device: any queue seen at all.
ID3D12CommandQueue* FindDirectQueue(ID3D12Device* device) {
    for (ID3D12CommandQueue* q : { t_lastDirectQueue, g_lastDirectQueue.load() }) {
        if (!q) continue;
        if (!device) return q;
        ID3D12Device* owner = nullptr;
        if (SUCCEEDED(q->GetDevice(IID_PPV_ARGS(&owner)))) {
            bool same = owner == device;
            owner->Release();
            if (same) return q;
        }
    }
    return nullptr;
}

namespace {

// Finds the tables with throwaway swap chains on a hidden window, using Windows' software renderer
// (WARP), so loading the overlay never wakes a sleeping graphics card; then patches them.
DWORD WINAPI Install(void*) {
#ifdef PULSE_INGAME_TESTING
    char fault[32];
    if (GetEnvironmentVariableA("PULSE_INGAME_FAULT_AFTER", fault, sizeof fault)) {
        g_faultAfter = std::atoll(fault);
        Log("test build: an error will be forced after %lld draws", g_faultAfter);
    }
#endif
    WNDCLASSW wc{}; wc.lpfnWndProc = DefWindowProcW; wc.hInstance = GetModuleHandleW(nullptr);
    wc.lpszClassName = L"PulseIngameProbe";
    RegisterClassW(&wc);
    // One window each: a window takes only one swap chain of this kind at a time.
    HWND probe = CreateWindowW(wc.lpszClassName, L"", WS_OVERLAPPEDWINDOW, 0, 0, 64, 64, nullptr, nullptr, wc.hInstance, nullptr);
    HWND probe12 = CreateWindowW(wc.lpszClassName, L"", WS_OVERLAPPEDWINDOW, 0, 0, 64, 64, nullptr, nullptr, wc.hInstance, nullptr);
    bool ok11 = false, ok12 = false;

    // Every throwaway swap chain is made before any entry is changed. Steam's overlay hooks the
    // functions of each new swap chain as it is made: made after ours were in, ours were hooked,
    // and Steam then called ours for Windows' own, and ours called it back.
    ID3D11Device* dev11 = nullptr; ID3D11DeviceContext* ctx11 = nullptr; IDXGISwapChain* sc11 = nullptr;
    {
        DXGI_SWAP_CHAIN_DESC sd{};
        sd.BufferCount = 2; sd.BufferDesc.Width = 64; sd.BufferDesc.Height = 64;
        sd.BufferDesc.Format = DXGI_FORMAT_R8G8B8A8_UNORM; sd.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT;
        sd.OutputWindow = probe; sd.SampleDesc.Count = 1; sd.Windowed = TRUE; sd.SwapEffect = DXGI_SWAP_EFFECT_FLIP_DISCARD;
        if (FAILED(D3D11CreateDeviceAndSwapChain(nullptr, D3D_DRIVER_TYPE_WARP, nullptr, 0, nullptr, 0, D3D11_SDK_VERSION, &sd, &sc11, &dev11, nullptr, &ctx11)))
            sc11 = nullptr;
    }
    IDXGIFactory4* factory = nullptr; IDXGIAdapter* warp = nullptr; ID3D12Device* dev12 = nullptr;
    ID3D12CommandQueue* queue = nullptr; IDXGISwapChain1* sc12 = nullptr;
    if (SUCCEEDED(CreateDXGIFactory1(IID_PPV_ARGS(&factory))) && SUCCEEDED(factory->EnumWarpAdapter(IID_PPV_ARGS(&warp))) &&
        SUCCEEDED(D3D12CreateDevice(warp, D3D_FEATURE_LEVEL_11_0, IID_PPV_ARGS(&dev12)))) {
        D3D12_COMMAND_QUEUE_DESC qd{}; qd.Type = D3D12_COMMAND_LIST_TYPE_DIRECT;
        if (SUCCEEDED(dev12->CreateCommandQueue(&qd, IID_PPV_ARGS(&queue)))) {
            DXGI_SWAP_CHAIN_DESC1 sd{}; sd.Width = 64; sd.Height = 64; sd.Format = DXGI_FORMAT_R8G8B8A8_UNORM;
            sd.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT; sd.BufferCount = 2; sd.SwapEffect = DXGI_SWAP_EFFECT_FLIP_DISCARD; sd.SampleDesc.Count = 1;
            if (FAILED(factory->CreateSwapChainForHwnd(queue, probe12, &sd, nullptr, nullptr, &sc12))) sc12 = nullptr;
        }
    }

    // Then the entries.
    if (sc11) {
        IDXGISwapChain3* sc3 = nullptr;
        bool has3 = SUCCEEDED(sc11->QueryInterface(IID_PPV_ARGS(&sc3)));
        if (sc3) sc3->Release();
        ok11 = HookTable(sc11, true, has3);
    }
    if (queue && sc12) {
        g_queueTable = *reinterpret_cast<void***>(queue);
        g_windowsExecute = reinterpret_cast<ExecuteFn>(WindowsEntry(g_queueTable, kExecuteCommandLists));
        bool okQueue = PatchSlot(g_queueTable, kExecuteCommandLists, reinterpret_cast<void*>(&HookedExecuteCommandLists),
                                 reinterpret_cast<void**>(&g_originalExecute));
        ok12 = okQueue && HookTable(sc12, true, true);
    }

    if (sc11) sc11->Release();
    if (ctx11) ctx11->Release();
    if (dev11) dev11->Release();
    if (sc12) sc12->Release();
    if (queue) queue->Release();
    if (dev12) dev12->Release();
    if (warp) warp->Release();
    if (factory) factory->Release();
    DestroyWindow(probe);
    DestroyWindow(probe12);
    UnregisterClassW(wc.lpszClassName, wc.hInstance);

    int tables = 0;
    for (Table& t : g_tables) tables += t.table != nullptr;
    int known = 0, copied = 0;
    for (Table& t : g_tables) {
        if (!t.table || !t.windowsPresent) continue;
        ++known;
        HMODULE m = nullptr;   // in no file: a copy of its start, past any jump put there
        if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                                reinterpret_cast<LPCWSTR>(t.windowsPresent), &m)) ++copied;
    }
    Log("attached: DirectX 11 %s, DirectX 12 %s; %d swap chain table(s), Windows' own present known for %d (%d past any jump), its own queue %s",
        ok11 ? "yes" : "no", ok12 ? "yes" : "no", tables, known, copied, g_windowsExecute ? "known" : "not known");
    if (!ok11 && !ok12) { Log("could not attach at all; overlay stays off"); return 0; }

    HANDLE watchdog = CreateThread(nullptr, 0, Watchdog, nullptr, 0, nullptr);
    if (watchdog) CloseHandle(watchdog);
    return 0;
}

}  // namespace
}  // namespace pulse_ingame

BOOL APIENTRY DllMain(HMODULE module, DWORD reason, LPVOID) {
    if (reason == DLL_PROCESS_ATTACH) {
        DisableThreadLibraryCalls(module);
        // Nothing heavy under the loader lock: the work happens on threads of their own.
        pulse_ingame::StartLog();
        HANDLE thread = CreateThread(nullptr, 0, pulse_ingame::Install, nullptr, 0, nullptr);
        if (thread) CloseHandle(thread);
    }
    return TRUE;
}
