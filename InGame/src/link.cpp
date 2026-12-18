// Pulse's readings, through the block Pulse writes. Opened read only, and looked for at most once
// a second while Pulse is not there, so a game without Pulse pays nothing for it.
#include "internal.h"

#include <cstring>
#include <cwchar>

namespace pulse_ingame {
namespace {

HANDLE g_mapping = nullptr;
const Block* g_view = nullptr;
ULONGLONG g_nextLook = 0;

}  // namespace

// This build of the in-game part, as its own file header says (the build is repeatable, so the
// stamp follows the code). Pulse reads the same stamp from the file it ships.
uint32_t OwnStamp() {
    static uint32_t stamp = 0;
    if (!stamp) {
        HMODULE self = nullptr;
        GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                           reinterpret_cast<LPCWSTR>(&OwnStamp), &self);
        if (self) {
            auto* base = reinterpret_cast<const BYTE*>(self);
            stamp = reinterpret_cast<const IMAGE_NT_HEADERS*>(base + reinterpret_cast<const IMAGE_DOS_HEADER*>(base)->e_lfanew)->FileHeader.TimeDateStamp;
        }
    }
    return stamp;
}

namespace {

// Pulse's block for this build of the in-game part. Named for the build, so a part loaded by an
// older Pulse finds nothing to draw once a newer one runs, and steps aside by itself: the newer
// Pulse puts its own part in beside it, and no one has to restart their program. The test build
// can be pointed at another block (PULSE_INGAME_BLOCK), so tests run beside a real Pulse without
// touching its block; a release build only ever reads Pulse's.
const wchar_t* BlockName() {
    static wchar_t name[128] = L"";
    if (name[0]) return name;
#ifdef PULSE_INGAME_TESTING
    if (GetEnvironmentVariableW(L"PULSE_INGAME_BLOCK", name, 128)) return name;
#endif
    std::swprintf(name, 128, L"%ls-%08X", kBlockName, OwnStamp());
    return name;
}

void CloseBlock() {
    if (g_view) { UnmapViewOfFile(g_view); g_view = nullptr; }
    if (g_mapping) { CloseHandle(g_mapping); g_mapping = nullptr; }
}

}  // namespace

bool ReadBlock(Block& out) {
    ULONGLONG now = GetTickCount64();
    if (!g_view) {
        if (now < g_nextLook) return false;
        g_nextLook = now + 1000;
        g_mapping = OpenFileMappingW(FILE_MAP_READ, FALSE, BlockName());
        if (!g_mapping) return false;
        g_view = static_cast<const Block*>(MapViewOfFile(g_mapping, FILE_MAP_READ, 0, 0, sizeof(Block)));
        if (!g_view) { CloseBlock(); return false; }
        Log("found Pulse's readings");
    }
    for (int attempt = 0; attempt < 3; ++attempt) {
        uint32_t before = g_view->sequence;
        if (before & 1) continue;  // Pulse is writing right now
        MemoryBarrier();
        std::memcpy(&out, g_view, sizeof out);
        MemoryBarrier();
        if (g_view->sequence != before) continue;  // changed while copying
        if (out.magic != kMagic || out.version != kVersion) return false;
        if (out.tileCount > (uint32_t)kMaxTiles) out.tileCount = kMaxTiles;
        if (now - out.writtenAtMs > 3000) {
            // Pulse stopped writing: let the block go at once, so a Pulse started again can make
            // its own (it will not use one that already exists), and look again once a second.
            CloseBlock();
            Log("Pulse's readings stopped");
            return false;
        }
        return true;
    }
    return false;
}

}  // namespace pulse_ingame

namespace pulse_ingame {
namespace {
Status* g_status = nullptr;
bool g_statusTried = false;
}  // namespace

// Tells Pulse what the in-game part is doing in this game. The block is created on first use,
// named for this process, with Windows' default protection; every frame then writes two values.
void ReportStatus(uint32_t state) {
    if (!g_status) {
        if (g_statusTried) return;
        g_statusTried = true;
        wchar_t name[64];
        std::swprintf(name, 64, L"%ls%08X-%lu", kStatusPrefix, OwnStamp(), GetCurrentProcessId());
        HANDLE mapping = CreateFileMappingW(INVALID_HANDLE_VALUE, nullptr, PAGE_READWRITE, 0, sizeof(Status), name);
        if (!mapping) { Log("could not create the status block (%lu)", GetLastError()); return; }
        g_status = static_cast<Status*>(MapViewOfFile(mapping, FILE_MAP_WRITE, 0, 0, sizeof(Status)));
        if (!g_status) { CloseHandle(mapping); Log("could not map the status block"); return; }
        g_status->magic = kStatusMagic;
        // The handle stays open for the life of the game, as the view does.
    }
    g_status->state = state;
    g_status->updatedMs = GetTickCount64();
}

}  // namespace pulse_ingame
