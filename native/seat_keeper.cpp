#include "seat_keeper.hpp"
#include "capture_delta.hpp"
#include "common.hpp"
#include "dplay_relay.hpp"
#include "json_lite.hpp"
#include "lobby_client.hpp"
#include "world_resume.hpp"
#include <algorithm>
#include <atomic>
#include <cstdio>
#include <cstring>
#include <deque>
#include <fstream>
#include <map>
#include <mutex>
#include <thread>

namespace hp_keeper {
namespace {
Command command;
std::wstring folder;
std::mutex mutex;
std::deque<std::string> notices;   // guarded by mutex
std::atomic<bool> continuing{false}, ready{false};
// A HotA the server started to change the day for a seat whose player has left (MergeRun).
std::atomic<bool> merging{false};
std::string mergeDate;
bool mergeLast = false;
unsigned mergeHumans = 0;

std::wstring Wide(const std::string& s, UINT page) {
    if (s.empty()) return {};
    const int n = MultiByteToWideChar(page, 0, s.data(), static_cast<int>(s.size()), nullptr, 0);
    std::wstring w(static_cast<size_t>(n), L'\0');
    MultiByteToWideChar(page, 0, s.data(), static_cast<int>(s.size()), w.data(), n);
    return w;
}
std::string Narrow(const std::wstring& w, UINT page) {
    if (w.empty()) return {};
    const int n = WideCharToMultiByte(page, 0, w.data(), static_cast<int>(w.size()), nullptr, 0, nullptr, nullptr);
    std::string s(static_cast<size_t>(n), '\0');
    WideCharToMultiByte(page, 0, w.data(), static_cast<int>(w.size()), s.data(), n, nullptr, nullptr);
    return s;
}

hp_json::Value Run(const char* name) {
    hp_json::Value v;
    try { hp_json::Parse(command(std::string("{\"command\":\"") + name + "\"}"), v); } catch (...) {}
    return v;
}
bool Ok(const char* name) { return Run(name)["ok"].truthy(); }

bool WriteFileBytes(const std::wstring& path, const void* data, size_t size) {
    const auto temporary = path + L".pending";
    {
        hp::Handle file(CreateFileW(temporary.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr));
        if (!file) return false;
        DWORD wrote = 0;
        if (size && (!WriteFile(file.value, data, static_cast<DWORD>(size), &wrote, nullptr) || wrote != size)) return false;
        FlushFileBuffers(file.value);
    }
    return MoveFileExW(temporary.c_str(), path.c_str(), MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH) != FALSE;
}

// ------------------------------------------------------------------- zip
std::uint32_t Crc32(const unsigned char* p, size_t n) {
    static std::uint32_t table[256];
    static const bool built = [] {
        for (std::uint32_t i = 0; i < 256; ++i) { std::uint32_t c = i; for (int k = 0; k < 8; ++k) c = c & 1 ? 0xEDB88320u ^ (c >> 1) : c >> 1; table[i] = c; }
        return true;
    }();
    (void)built;
    std::uint32_t c = 0xFFFFFFFFu;
    for (size_t i = 0; i < n; ++i) c = table[(c ^ p[i]) & 0xFF] ^ (c >> 8);
    return c ^ 0xFFFFFFFFu;
}
void Put16(std::string& out, unsigned v) { out += static_cast<char>(v & 0xFF); out += static_cast<char>((v >> 8) & 0xFF); }
void Put32(std::string& out, std::uint32_t v) { for (int i = 0; i < 4; ++i) out += static_cast<char>((v >> (8 * i)) & 0xFF); }

// ----------------------------------------------------------- seat saving
// Mirrors the desktop app's seat keeper: End Turn is captured by the game itself at its completion
// marker (armed in advance); a capture of the turn in progress is taken once each new day and,
// at an idle moment, a little after the player has acted.
class Saver {
public:
    void Step(const hp_json::Value& p) {
        const auto now = GetTickCount64();
        const auto& relay = p["relay"]; const auto& game = p["game"];
        const std::string instance = relay["instance"].str();
        if (!relay["active"].truthy() || !relay["sessionOpen"].truthy() || instance.empty() ||
            !game["adventureMapPresent"].truthy() || game["network"].integer() != 1) { sequentialSince = 0; return; }
        if (gameId != instance) {
            gameId = instance; sequentialSince = 0; warnedSequential = false;
            notifiedServer = false; nextReport = 0; capturedDay = -1; capturing = false;
        }
        // HD switches simultaneous turns on a moment after the map appears.
        if (!game["simultaneousTurns"].truthy()) {
            if (!sequentialSince) sequentialSince = now;
            if (!warnedSequential && now - sequentialSince > 15000) {
                Notice("Simultaneous turns have ended. Stay connected and use HotA's multiplayer save before leaving.");
                warnedSequential = true;
            }
            if (warnedSequential && !notifiedServer && now >= nextReport && !game["combatActive"].truthy()) {
                const auto reply = hp_lobby_client::CallAs(hp_relay::GameTicket(), "POST", "/api/relay/games/" + instance + "/live-only");
                notifiedServer = reply.status == 204 || reply.status == 404;
                nextReport = now + 30000;
            }
            return;
        }
        if (warnedSequential) {
            warnedSequential = false; notifiedServer = false; capturedDay = -1; capturing = false;
        }
        sequentialSince = 0;
        const std::string status = p["captureStatus"].str(), manifest = p["lastCaptureManifest"].str();
        if (status == "written" && !manifest.empty() && manifest != lastManifest) {
            lastManifest = manifest; capturing = false;
            Upload(instance, manifest);
        }
        if (status == "failed" && capturing) {
            capturing = false;
            if (now - lastFailureNotice > 300000) { Notice("Your seat could not be saved just now: " + p["captureError"].str()); lastFailureNotice = now; }
        }
        const auto& date = game["date"];
        const long long day = date["day"].integer() | date["week"].integer() << 8 | date["month"].integer() << 16;
        const auto local = game["localColor"].integer();
        const auto& phase = p["nativePhase"];
        const bool done = local >= 0 && local < 8 && phase["participants"][static_cast<size_t>(local)][1].integer() == 1;
        const bool idle = phase["modalDepth"].integer() == 0 && !game["combatActive"].truthy();
        const bool writing = status == "copying" || status == "writing";
        const bool busy = capturing || status == "armed" || writing;
        if (!done && !busy && !p["completionArmed"].truthy()) Ok("experiment_snapshot_next_completion");
        const long long sent = relay["sent"].integer();
        if (sent != lastSent) { lastSent = sent; lastSentChange = now; }
        // After acting: a capture once the player has paused for a second, at most one every three.
        // A move costs about half a kilobyte of upload as a difference (Upload); what is not captured
        // when HotA closes is missing from the seat while the others have it.
        const bool acted = sent != sentAtCapture && now - lastCapture >= 3000 && now - lastSentChange >= 1000;
        if (!done && idle && !capturing && !writing && (capturedDay != day || acted) && Ok("capture_current_branch")) {
            capturing = true; capturedDay = day; sentAtCapture = sent; lastCapture = now;
        }
    }

    // Saves this capture on the server as `source` ("player" or "merger"); false when the server refused it.
    bool UploadAs(const char* kind, const std::string& instance, const std::string& manifest) {
        source = kind;
        return Upload(instance, manifest);
    }

private:
    std::string gameId, lastManifest, source = "player";
    long long capturedDay = -1, sentAtCapture = -1, lastSent = -1;
    ULONGLONG lastCapture = 0, lastSentChange = 0, sequentialSince = 0, lastFailureNotice = 0;
    bool capturing = false, warnedSequential = false, notifiedServer = false;
    ULONGLONG nextReport = 0;
    // The capture the server last stored from this process, the base of the next difference.
    std::string uploaded, uploadedGame;
    bool differences = true;

    // As a difference from the last upload when the server has it; otherwise whole.
    hp_lobby_client::Reply Send(const std::string& instance, const std::string& zip, std::string& how) {
        // As whoever this HotA joined the game as: another HotA of the same Windows user may have
        // signed in as another player since, and the server files a capture under its sender's seat.
        const auto ticket = hp_relay::GameTicket();
        const std::string query = source == "player" ? "" : "?source=" + source;
        if (differences && uploadedGame == instance && !uploaded.empty()) {
            const auto frame = hp_delta::Encode(uploaded, zip);
            if (!frame.empty() && frame.size() < zip.size() / 2) {
                auto reply = hp_lobby_client::CallAs(ticket, "POST", "/api/relay/games/" + instance + "/captures/delta" + query, frame,
                    L"application/octet-stream", 64 * 1024, 120);
                if (reply.status == 200) { how = ", sent as a " + std::to_string(frame.size()) + "-byte difference"; return reply; }
                // 404: a server from before differences. 412: it has another capture. 400: it could not
                // rebuild this one. 413: older servers capped differences at 16 KiB.
                // The whole capture goes instead; other refusals stand.
                if (reply.status == 404) differences = false;
                else if (reply.status != 412 && reply.status != 400 && reply.status != 413) return reply;
                Log("The server took no difference (" + std::to_string(reply.status) + "); sending the whole capture");
            }
        }
        return hp_lobby_client::CallAs(ticket, "POST", "/api/relay/games/" + instance + "/captures" + query, zip, L"application/octet-stream", 64 * 1024, 120);
    }

    bool Upload(const std::string& instance, const std::string& manifest) {
        const auto path = Wide(manifest, CP_UTF8);
        const auto directory = hp::Parent(path);
        std::string zip, error;
        if (!ZipDirectory(directory, zip, error)) { Notice("Your seat could not be packed for the server: " + error); return false; }
        bool completion = false;
        {
            std::ifstream in(path, std::ios::binary); std::string text((std::istreambuf_iterator<char>(in)), std::istreambuf_iterator<char>());
            hp_json::Value m; completion = hp_json::Parse(text, m) && m["native_completion"]["observed"].truthy();
        }
        std::string how;
        const auto reply = Send(instance, zip, how);
        if (reply.status != 200) { Notice("Your seat could not be saved on the server: " + hp_lobby_client::ProblemText(reply)); return false; }
        uploaded = zip; uploadedGame = instance;
        Log("Saved " + std::string(completion ? "End Turn" : "current") + " capture (" + std::to_string(zip.size()) + " bytes" + how + ") of game " + instance);
        if (completion) Notice("Turn ended and saved on the server. You may close HotA: your seat is kept.");
        Prune(directory);
        return true;
    }

    // Older captures of this process are on the server now; keep the folder small.
    static void Prune(const std::wstring& kept) {
        const auto parent = hp::Parent(kept);
        const auto name = kept.substr(parent.size() + 1);
        const auto keptNumber = _wtoi(name.c_str());
        WIN32_FIND_DATAW found{};
        const HANDLE search = FindFirstFileW((parent + L"\\*").c_str(), &found);
        if (search == INVALID_HANDLE_VALUE) return;
        std::vector<std::wstring> old;
        do {
            if (!(found.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) || found.cFileName[0] == L'.') continue;
            const int number = _wtoi(found.cFileName);
            if (number > 0 && number < keptNumber) old.push_back(parent + L"\\" + found.cFileName);
        } while (FindNextFileW(search, &found));
        FindClose(search);
        for (const auto& directory : old) {
            WIN32_FIND_DATAW file{};
            const HANDLE files = FindFirstFileW((directory + L"\\*").c_str(), &file);
            if (files != INVALID_HANDLE_VALUE) {
                do { if (!(file.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY)) DeleteFileW((directory + L"\\" + file.cFileName).c_str()); }
                while (FindNextFileW(files, &file));
                FindClose(files);
            }
            RemoveDirectoryW(directory.c_str());
        }
    }
};

// ----------------------------------------------------------- the game's players
// Turns the server's seat states and the relay connection into notices for the adventure screen.
class Watcher {
public:
    void Step(const hp_json::Value& p) {
        const auto& relay = p["relay"];
        const std::string instance = relay["instance"].str();
        if (!relay["active"].truthy() || !relay["sessionOpen"].truthy() || instance.empty()) { states.clear(); reconnecting = false; return; }
        hp_lobby_client::Connect("Player");
        const bool now = hp_relay::Reconnecting();
        if (now != reconnecting) {
            reconnecting = now;
            Notice(now ? "Lost the connection to the server. Keep playing: your moves are sent when it is back."
                       : "Connected to the server again.");
        }
        const auto snapshot = hp_lobby_client::Get();
        if (!snapshot.online) return;
        for (const auto& game : snapshot.mine) {
            if (_stricmp(game.id.c_str(), instance.c_str()) != 0 || !game.started) continue;
            for (const auto& seat : game.seats) {
                if (seat.name == game.seat) continue;
                auto& known = states[seat.name];
                if (!known.empty() && known != seat.state) {
                    if (seat.state == "Online") Notice("{" + seat.name + "} is back in the game.");
                    else if (seat.state == "Away") Notice("{" + seat.name + "} left the game. Their seat is kept until they return.");
                }
                known = seat.state;
            }
        }
    }

private:
    std::map<std::string, std::string> states;
    bool reconnecting = false;
};

// ------------------------------------------------------------ Continue
std::uint32_t U32(const std::string& b, size_t& at, bool& ok) {
    if (!ok || b.size() - at < 4 || at > b.size()) { ok = false; return 0; }
    std::uint32_t v = 0; for (int i = 0; i < 4; ++i) v |= static_cast<std::uint32_t>(static_cast<unsigned char>(b[at + i])) << (8 * i);
    at += 4; return v;
}
std::string Blob(const std::string& b, size_t& at, bool& ok) {
    const auto n = U32(b, at, ok);
    if (!ok || b.size() - at < n) { ok = false; return {}; }
    std::string v = b.substr(at, n); at += n; return v;
}
bool Plain(const std::string& value) { return value.find_first_of("\r\n") == std::string::npos; }

// The resume starts a one-player game on a map and then replaces its world with the seat's, so the
// map only has to match the game's size and underground. A random map exists as a file at most on
// the host that generated it; such a game resumes on a map that ships with HotA or the game.
struct SubstituteMaps { std::uint32_t size; bool underground; const char* names[3]; };
constexpr SubstituteMaps Substitutes[] = {
    {36, false, {"[HotA] Face To Face.h3m", "Judgement Day.h3m", "Good to Go.h3m"}},
    {36, true, {"[HotA] Air Tyrants.h3m", "A Warm and Familiar Place.h3m", "Arrogance.h3m"}},
    {72, false, {"[HotA] Around the Bay.h3m", "Ascension.h3m", "Dawn of War.h3m"}},
    {72, true, {"[HotA] Air Supremacy.h3m", "All for One.h3m", "Buried Treasure.h3m"}},
    {108, false, {"[HotA] Island of Dust.h3m", "Battle of the Sexes.h3m", "Brave New World.h3m"}},
    {108, true, {"[HotA] Broken Compass.h3m", "Free for All.h3m", "Land of Titans.h3m"}},
    {144, false, {"[HotA] When Seas Were Deeper.h3m", "A Viking We Shall Go.h3m", "Reclamation.h3m"}},
    {144, true, {"[HotA] The Alliance.h3m", "Myth and Legend.h3m", "Race for Ardintinny.h3m"}},
    {180, true, {"[HotA] A New Day Tomorrow.h3m", "[HotA] Daggerwin Valley.h3m", nullptr}},
    {216, true, {"[HotA] Barren Lands.h3m", nullptr, nullptr}},
    {252, true, {"[HotA] Noble Nemesis.h3m", "[HotA] The Devil Is in the Detail.h3m", nullptr}},
};

// The game's map if it is installed, else an installed map of its size; empty with the reason if none.
std::string ScaffoldMap(const std::wstring& root, const std::string& map, const std::string& image, std::string& reason) {
    const auto installed = [&](const std::string& name) { return GetFileAttributesW((root + L"\\Maps\\" + Wide(name, CP_ACP)).c_str()) != INVALID_FILE_ATTRIBUTES; };
    if (installed(map)) return map;
    // The resume image (HPR1, version, color, day, week, month, kind) holds the world, its
    // baseline and the world's audit, which has the map's geometry.
    size_t at = 28; bool ok = image.size() >= at && image.compare(0, 4, "HPR1") == 0;
    Blob(image, at, ok); Blob(image, at, ok);
    const auto audit = Blob(image, at, ok);
    hota_resume::Audit geometry;
    if (!ok || !hota_resume::DecodeAudit(std::vector<std::uint8_t>(audit.begin(), audit.end()), geometry)) {
        reason = "this game is played on the map " + map + ", which is not in your Maps folder."; return {};
    }
    for (const auto& s : Substitutes)
        if (s.size == static_cast<std::uint32_t>(geometry.map_size) && s.underground == (geometry.underground != 0))
            for (const char* name : s.names) if (name && installed(name)) return name;
    reason = "this game is played on the map " + map + ", which is not in your Maps folder, and no installed map of its size (" +
        std::to_string(geometry.map_size) + (geometry.underground ? ", with underground" : ", without underground") + ") can stand in for it.";
    return {};
}

void Prepare(const std::string& id) {
    const auto fail = [](const std::string& text) { hp_lobby_client::SetStatus(text); continuing = false; };
    const auto snapshot = hp_lobby_client::Get();
    std::string gameName;
    for (const auto& g : snapshot.mine) if (g.id == id) gameName = g.name;
    if (!snapshot.online || snapshot.relay_host.empty()) { fail("Cannot continue: not connected to the server."); return; }
    const auto reply = hp_lobby_client::Call("POST", "/api/relay/games/" + id + "/resume", "", L"application/json", 256u * 1024 * 1024, 180);
    if (reply.status != 200) { fail("Cannot continue: " + hp_lobby_client::ProblemText(reply)); return; }
    // ResumePackage.cs: "HPK1", color, session, seat, from, sent, map, resume image, deferred, deferred count.
    const auto& b = reply.body; size_t at = 0; bool ok = true;
    const auto magic = U32(b, at, ok), color = U32(b, at, ok);
    const auto session = Blob(b, at, ok), seat = Blob(b, at, ok);
    const auto from = U32(b, at, ok), sent = U32(b, at, ok);
    const auto map = hp_lobby_client::GameText(Blob(b, at, ok));
    const auto image = Blob(b, at, ok), deferred = Blob(b, at, ok);
    const auto deferredCount = U32(b, at, ok);
    const auto seatId = U32(b, at, ok);
    if (!ok || magic != 0x314B5048 || color > 7 || image.empty() || !Plain(session) || !Plain(seat) || map.find_first_of("\\/:\r\n") != std::string::npos) {
        fail("Cannot continue: the server sent an unreadable seat."); return;
    }
    if (merging) {
        if (image.size() < 28 || image.compare(0, 4, "HPR1") != 0) { fail("Invalid merger image."); return; }
        size_t cursor = 12;
        const auto day = U32(image, cursor, ok), week = U32(image, cursor, ok), month = U32(image, cursor, ok);
        const auto kind = U32(image, cursor, ok);
        // Use the chain saved at End Turn, before the engine can reset it. Both middle
        // and last seats have role 1. Only the last participant has no successor.
        for (unsigned i = 0; i < 4; ++i) {
            const auto length = U32(image, cursor, ok);
            if (!ok || length > image.size() - cursor) { fail("Invalid merger image."); return; }
            cursor += length;
        }
        const auto st = Blob(image, cursor, ok);
        const auto row = 0x50 + color * 6;
        if (!ok || kind != 1 || st.size() != 156 || !st[row + 3] || !st[row + 1]) {
            fail("The seat has no completed simultaneous turn."); return;
        }
        mergeLast = static_cast<unsigned char>(st[row + 5]) == 255;
        for (unsigned c = 0; c < 8; ++c)
            if (st[0x50 + 6 * c + 3]) mergeHumans |= 1u << c;
        mergeDate = std::to_string(month) + "/" + std::to_string(week) + "/" + std::to_string(day);
    }
    std::string reason;
    const auto scaffold = ScaffoldMap(folder, map, image, reason);
    if (scaffold.empty()) { fail("Cannot continue: " + reason); return; }
    if (scaffold != map) Log("Continue: the map " + map + " is not installed; resuming on " + scaffold + ", a map of the same size");
    // Restart hands these to the new HotA under this process's tag.
    const auto tag = std::to_wstring(GetCurrentProcessId());
    if (!WriteFileBytes(hp::HandoffPath(folder, tag, L"resume.bin"), image.data(), image.size())) { fail("Cannot continue: the seat could not be written to the HotA folder."); return; }
    const auto deferredPath = hp::HandoffPath(folder, tag, L"deferred.bin");
    DeleteFileW(deferredPath.c_str());
    if (deferredCount && !WriteFileBytes(deferredPath, deferred.data(), deferred.size())) { fail("Cannot continue: the seat could not be written to the HotA folder."); return; }
    // The restarted HotA reads this as its relay configuration (hp_relay::ReadConfig) plus map, color and game.
    std::string ini = "host=" + snapshot.relay_host + "\r\nport=" + std::to_string(snapshot.relay_port) + "\r\nticket=" + snapshot.ticket +
        "\r\nname=" + snapshot.player + "\r\nrejoin=" + session + "\r\nseat=" + seat + "\r\nfrom=" + std::to_string(from) + "\r\n";
    char seatText[16]; std::snprintf(seatText, sizeof seatText, "%08x", seatId);
    if (snapshot.relay_secure) ini += "secure=1\r\n";
    ini += std::string("seatid=") + seatText + "\r\nonly=" + id + "\r\n";
    if (sent != 0xFFFFFFFFu) ini += "sent=" + std::to_string(sent) + "\r\n";
    if (deferredCount) ini += "deferred=HeroesPost." + std::to_string(GetCurrentProcessId()) + ".deferred.bin\r\n";
    ini += "map=" + scaffold + "\r\ncolor=" + std::to_string(color) + "\r\ngame=" + gameName + "\r\n";
    if (!Plain(snapshot.ticket) || !Plain(snapshot.player) || !WriteFileBytes(hp::HandoffPath(folder, tag, L"continue.ini"), ini.data(), ini.size())) {
        fail("Cannot continue: the seat could not be written to the HotA folder."); return;
    }
    hp_lobby_client::SetStatus("Restarting HotA into " + gameName + "...");
    ready = true;
}

void Fail(const std::string& text) {
    Log("Continue failed: " + text);
    hp_relay::Deactivate();
    // The merger has nobody to tell: the server reads the log.
    if (merging) { Log("Merger: giving up"); Sleep(300); TerminateProcess(GetCurrentProcess(), 3); }
    MessageBoxW(nullptr, Wide("Heroes Post could not return you to your game.\n\n" + text, CP_ACP).c_str(), L"Heroes Post", MB_OK | MB_ICONWARNING | MB_TOPMOST);
}

// In the HotA that Restart started: resume the prepared seat once the main menu is up, as the
// desktop app's NativeHost resume does through the same adapter commands.
void ResumeAfterRestart() {
    const auto tag = hp::ContinueTag();
    const auto path = hp::HandoffPath(folder, tag, L"continue.ini");
    if (GetFileAttributesW(path.c_str()) == INVALID_FILE_ATTRIBUTES) return;
    // A tagged handoff belongs to this process alone: its files go once the seat is back or has failed.
    struct Cleanup {
        std::wstring folder, tag;
        ~Cleanup() {
            if (tag.empty()) return;
            for (const wchar_t* name : {L"continue.ini.done", L"resume.bin", L"deferred.bin", L"session.ini"}) DeleteFileW(hp::HandoffPath(folder, tag, name).c_str());
        }
    } cleanup{folder, tag};
    hp_relay::Config config; std::string error;
    const bool read = hp_relay::ReadConfig(path, config, &error);
    std::string map, game; int color = -1;
    {
        std::ifstream in(path, std::ios::binary); std::string line;
        while (std::getline(in, line)) {
            if (!line.empty() && line.back() == '\r') line.pop_back();
            if (line.rfind("map=", 0) == 0) map = line.substr(4);
            else if (line.rfind("color=", 0) == 0) color = std::atoi(line.c_str() + 6);
            else if (line.rfind("game=", 0) == 0) game = line.substr(5);
        }
    }
    // One attempt per Continue: a failure must not trap HotA in a loop of resumes.
    MoveFileExW(path.c_str(), (path + L".done").c_str(), MOVEFILE_REPLACE_EXISTING);
    if (!read || config.rejoin_seat.empty() || map.empty() || color < 0 || color > 7) { Fail("The prepared seat is incomplete (" + error + ")."); return; }
    config.log_path = folder + L"\\HeroesPost.relay.log";
    config.merger = merging.load();

    const auto deadline = [](ULONGLONG ms) { return GetTickCount64() + ms; };
    auto until = deadline(60000);
    while (!(Run("probe")["nativeMenuReady"].truthy())) {
        if (GetTickCount64() > until) { Fail("HotA's main menu did not appear."); return; }
        Sleep(250);
    }
    hp_relay::Activate(config);
    const auto accepted = Run("resume_session");
    if (!accepted["ok"].truthy()) { Fail("HotA refused to resume: " + accepted["error"]["message"].str()); return; }
    // The adapter starts a one-player scaffold on the game's map and loads the seat into it.
    // HotA remembers the scaffold's player name as its multiplayer name: give it the seat's own.
    std::string player = config.rejoin_seat;
    const bool plain = !player.empty() && player.size() <= 20 && player.front() != ' ' && player.back() != ' ' &&
        std::all_of(player.begin(), player.end(), [](unsigned char c) { return c >= 32 && c <= 126 && c != '=' && c != ';' && c != '#' && c != '"'; });
    if (!plain) player = "HeroesPost";
    const std::wstring session = L"[Session]\r\nVersion=1\r\nAction=SoloScaffold\r\nPlayerName=" + Wide(player, CP_ACP) + L"\r\nSessionName=HeroesPostResume\r\n"
        L"Address=127.0.0.1\r\nMapFile=" + Wide(map, CP_ACP) + L"\r\nPort=26777\r\n";
    std::wstring bom = L"\xFEFF" + session;
    if (!WriteFileBytes(hp::HandoffPath(folder, tag, L"session.ini"), bom.data(), bom.size() * sizeof(wchar_t))) { Fail("The session file could not be written to the HotA folder."); return; }
    until = deadline(30000);
    for (;;) {
        const auto started = Run("bootstrap_session");
        if (started["ok"].truthy()) break;
        if (GetTickCount64() > until) { Fail("HotA could not start the game from its main menu (" + started["error"]["message"].str() + ")."); return; }
        Sleep(500);
    }
    until = deadline(120000);
    bool introQueued = false;
    ULONGLONG verifiedSince = 0, lastEnter = 0;
    while (GetTickCount64() < until) {
        Sleep(200);
        const auto state = Run("probe");
        if (state["sessionBootstrap"]["status"].str() == "failed") { Fail("Starting the game failed: " + state["sessionBootstrap"]["error"].str()); return; }
        const auto start = state["nativeStart"]["status"].str();
        if (start == "refused" || start == "cancelled") { Fail("Starting the game failed: " + state["nativeStart"]["detail"].str()); return; }
        if (!introQueued) introQueued = Ok("experiment_acknowledge_known_intro");
        // Other maps' intro messages and day-one events: the scaffold's world is about to be
        // replaced, so its dialogs are accepted as the player would.
        if (!introQueued && state["nativePhase"]["modalDepth"].integer() > 0 && state["game"]["adventureMapPresent"].truthy() &&
            GetTickCount64() - lastEnter > 1500) {
            HWND window = nullptr;
            if (hp::Read(0x699650, window) && window) {
                PostMessageW(window, WM_KEYDOWN, VK_RETURN, 0x001C0001);
                PostMessageW(window, WM_KEYUP, VK_RETURN, static_cast<LPARAM>(0xC01C0001u));
            }
            lastEnter = GetTickCount64();
        }
        const auto& resume = state["soloResume"];
        if (resume.kind != hp_json::Value::Object) continue;
        if (!resume["error"].str().empty()) { Fail("Loading your seat failed: " + resume["error"].str()); return; }
        if (resume["transportFault"].truthy() || !resume["journalError"].str().empty()) { Fail("The game connection failed: " + resume["transportError"].str() + resume["journalError"].str()); return; }
        const auto& g = state["game"];
        const bool valid = resume["verified"].truthy() && (resume["playable"].truthy() || resume["completedInputHeld"].truthy()) &&
            g["adventureMapPresent"].truthy() && !g["scenarioOpen"].truthy() && g["network"].integer() == 1 &&
            g["simultaneousTurns"].truthy() && g["localColor"].integer() == color;
        if (!valid) { verifiedSince = 0; continue; }
        if (!verifiedSince) verifiedSince = GetTickCount64();
        if (GetTickCount64() - verifiedSince >= 1000) {
            Notice("Welcome back" + (game.empty() ? std::string() : " to {" + game + "}") + ". Press F7 to see who is in the game.");
            return;
        }
    }
    Fail("Your seat did not finish loading in time.");
}

// ------------------------------------------------------------ merger
// A HotA the server started in standby mode and assigned a single game and seat
// (HEROES_POST_PROFILE): it takes the seat as Continue would, lets the engine work through what
// the relay replays (the merge of the predecessor's turn, the AI turns and the new day), saves the
// seat as the merger's and exits. Nobody plays in it; the player resumes from the saved seat.
void MergeRun(std::string id) {
    merging = true;
    const auto quit = [](int code, const std::string& text) { Log("Merger: " + text); hp_relay::Deactivate(); Sleep(500); TerminateProcess(GetCurrentProcess(), code); };
    auto until = GetTickCount64() + 120000;
    for (ULONGLONG lastEscape = 0; !Run("probe")["nativeMenuReady"].truthy(); Sleep(250)) {
        if (GetTickCount64() > until) quit(3, "the main menu did not appear within two minutes");
        if (GetTickCount64() - lastEscape < 1500) continue;
        HWND window = nullptr;
        if (hp::Read(0x699650, window) && window) {
            PostMessageW(window, WM_KEYDOWN, VK_ESCAPE, 0x00010001);
            PostMessageW(window, WM_KEYUP, VK_ESCAPE, static_cast<LPARAM>(0xC0010001u));
        }
        lastEscape = GetTickCount64();
    }
    std::string combatMode;
    if (id == "standby") {
        wchar_t directory[MAX_PATH]{};
        const auto size = GetEnvironmentVariableW(L"HEROES_POST_PROFILE", directory, MAX_PATH);
        if (!size || size >= MAX_PATH) quit(3, "no worker directory");
        const std::wstring prefix = std::wstring(directory) + L"\\";
        if (!WriteFileBytes(prefix + L"ready", "1", 1)) quit(3, "cannot signal readiness");
        Log("Merger: ready");
        const auto expiry = GetTickCount64() + 3600000;
        while (GetFileAttributesW((prefix + L"job").c_str()) == INVALID_FILE_ATTRIBUTES) {
            if (GetTickCount64() > expiry) quit(0, "standby expired");
            Sleep(100);
        }
        std::ifstream job(prefix + L"job");
        if (!std::getline(job, id) || id.size() != 36 || id.find_first_not_of("0123456789abcdef-") != std::string::npos)
            quit(3, "invalid worker assignment");
        std::getline(job, combatMode);
    }
    Log("Merger: taking a seat in game " + id);
    hp_lobby_client::Start(folder, nullptr);
    hp_lobby_client::Connect("Merger");
    until = GetTickCount64() + 60000;
    while (!hp_lobby_client::Get().online) {
        if (GetTickCount64() > until) quit(3, "no connection to the server within a minute: " + hp_lobby_client::Get().status);
        Sleep(100);
    }
    Prepare(id);
    if (!ready) quit(3, hp_lobby_client::Get().status);
    // Prepare wrote the handoff under this process's tag; ResumeAfterRestart finds it there.
    SetEnvironmentVariableW(L"HEROESPOST_CONTINUE", std::to_wstring(GetCurrentProcessId()).c_str());
    const auto worldsBefore = hp_relay::WorldsSent();
    ResumeAfterRestart();   // a failure ends the process (Fail)
    // The engine now works through the replay on its own. Dialogs on the way (a new week, an
    // event) are accepted as a player would. Its part is done once it has sent a world on: the
    // predecessor's turn merged into this seat's, or the new day. Leaving right then keeps a new
    // day sent back by the last seat out of this one, whose player replays it on returning.
    const auto started = GetTickCount64();
    ULONGLONG quietSince = 0, lastEnter = 0; long long lastSent = -1; std::string firstDate = mergeDate, lastDate, instance;
    bool sentWorld = false, done = false, current = false;
    const bool last = mergeLast;
    // Some HD battles open the tactics screen even with Quick Combat enabled.
    // Only an explicitly assigned AI defence may use HotA's Auto Combat button.
    const bool defend = combatMode == "defend";
    const bool allowAuto = defend || (last && combatMode == "ai");
    bool fought = false, startedFight = false, autoConfirmed = false;
    ULONGLONG nextAction = 0, requestAt = 0;
    const auto press = [](unsigned key) {
        HWND window = nullptr;
        if (!hp::Read(0x699650, window) || !window) return;
        const auto code = (MapVirtualKeyW(key, MAPVK_VK_TO_VSC) << 16) | 1u;
        PostMessageW(window, WM_KEYDOWN, key, code);
        PostMessageW(window, WM_KEYUP, key, static_cast<LPARAM>(0xC0000000u | code));
    };
    // Dialogs on the way (a new week, an event) are accepted as a player would. True while one was up.
    const auto acceptDialog = [&](const hp_json::Value& p, ULONGLONG now) {
        if (p["nativePhase"]["modalDepth"].integer() <= 0 || p["game"]["combatActive"].truthy()) return false;
        if (now - lastEnter > 750) {
            press(VK_RETURN);
            lastEnter = now;
        }
        return true;
    };
    for (;;) {
        Sleep(150);
        const auto p = Run("probe");
        if (!p["ok"].truthy()) continue;
        const auto& relay = p["relay"]; const auto& game = p["game"]; const auto& phase = p["nativePhase"];
        const auto now = GetTickCount64();
        if (!relay["sessionOpen"].truthy()) quit(3, "the game connection was lost");
        if (now - started > 15 * 60000) quit(3, "the engine did not settle within 15 minutes");
        instance = relay["instance"].str();
        const auto& d = game["date"];
        const auto date = std::to_string(d["month"].integer()) + "/" + std::to_string(d["week"].integer()) + "/" + std::to_string(d["day"].integer());
        if (date != lastDate) { Log("Merger: day " + date); lastDate = date; quietSince = 0; if (firstDate.empty()) firstDate = date; }
        if (game["combatActive"].truthy()) {
            quietSince = 0;
            const auto active = game["currentColor"].integer();
            if (!allowAuto || !game["simultaneousTurns"].truthy() || active < 0 || active >= 8 ||
                (mergeHumans & (1u << active)) || hp_relay::CatchingUp()) continue;
            if (now < nextAction) continue;
            if (!fought) Log("Merger: defending against an AI attack");
            fought = true;
            if (phase["modalDepth"].integer() > 0) {
                // The tactics introduction, Auto Combat confirmation, or battle result.
                if (requestAt && now - requestAt < 2000) autoConfirmed = true;
                press(VK_RETURN);
            } else if (!startedFight) {
                press(VK_RETURN); // finish the optional tactics phase
                startedFight = true;
            } else if (!autoConfirmed && (!requestAt || now - requestAt > 2500)) {
                press('A');
                requestAt = now;
            }
            nextAction = now + 600;
            continue;
        }
        startedFight = autoConfirmed = false;
        requestAt = 0;
        if (acceptDialog(p, now)) { quietSince = 0; continue; }
        const long long sent = relay["sent"].integer();
        sentWorld = hp_relay::WorldsSent() > worldsBefore;
        const auto local = game["localColor"].integer();
        done = local >= 0 && local < 8 && phase["participants"][static_cast<size_t>(local)][1].integer() == 1;
        current = game["currentColor"].integer() == local;
        if (sent != lastSent || hp_relay::CatchingUp() || game["combatActive"].truthy()) { lastSent = sent; quietSince = 0; continue; }
        if (!quietSince) quietSince = now;
        // Only stop early on positive evidence. A quiet client may still be waiting for a world.
        // A defending player also needs a fresh save. Replaying its decisions on
        // Continue would fight the same battle again.
        if ((defend || fought) && lastDate == firstDate) continue;
        if (now - quietSince >= ((sentWorld && !last) || lastDate != firstDate ? 1000 : 20000)) break;
    }
    const bool newDay = lastDate != firstDate;
    Log("Merger: settled at day " + lastDate + (sentWorld ? ", a world sent" : ", no world sent") + (done ? ", the seat still done" : "") +
        (last ? ", the chain's last" : "") + " (" + std::to_string(lastSent) + " messages sent)");
    // An intermediate seat clears its done flag while forwarding the world. The first
    // seat may also have taken the new day and announced it. Both keep their own saves.
    if (!last && !defend && !fought && (sentWorld || newDay)) quit(0, "done: forwarded the turn or announced the new day");
    if (!newDay || (last && !sentWorld)) quit(4, "no completed handoff or day change");
    // Save the AI engine and any defender after the first player's
    // announcement sets the date and returns control to this player.
    const auto waitUntil = GetTickCount64() + 8 * 60000;
    // The first colour can still have yesterday's done bit when currentColor
    // returns to it, especially after a battle. Never arm a save in that window.
    for (ULONGLONG lastNote = 0; !current || done;) {
        Sleep(500);
        const auto p = Run("probe");
        if (!p["ok"].truthy()) continue;
        const auto now = GetTickCount64();
        if (!p["relay"]["sessionOpen"].truthy()) quit(3, "the game connection was lost");
        if (now > waitUntil) quit(3, "the first player's announcement of the day did not come within eight minutes; the seat is not captured");
        if (acceptDialog(p, now)) continue;
        const auto local = p["game"]["localColor"].integer();
        current = local >= 0 && local < 8 && p["game"]["currentColor"].integer() == local;
        done = !current || p["nativePhase"]["participants"][static_cast<size_t>(local)][1].integer() != 0;
        if (done && now - lastNote > 15000) { Log("Merger: waiting for the new turn to open"); lastNote = now; }
    }
    Sleep(500);
    if (!Ok("capture_current_branch")) quit(3, "the seat could not be captured");
    until = GetTickCount64() + 60000; std::string manifest;
    for (ULONGLONG lastReport = 0; manifest.empty();) {
        Sleep(250);
        const auto p = Run("probe"); const auto status = p["captureStatus"].str();
        // Opening the day can enqueue a dialogue after currentColor has changed.
        // A pending capture cannot reach its boundary until that dialogue closes.
        if (status != "written") acceptDialog(p, GetTickCount64());
        if (status == "written") manifest = p["lastCaptureManifest"].str();
        else if (status == "failed") quit(3, "the seat could not be captured: " + p["captureError"].str());
        if (GetTickCount64() - lastReport > 5000) {
            // What keeps the capture from its boundary (adapter.cpp CaptureCurrentAtBoundary).
            const auto& t = p["telemetry"]; const auto& g = p["game"];
            Log("Merger: capture " + status + " " + p["captureError"].str() + "; modal " + std::to_string(p["nativePhase"]["modalDepth"].integer()) +
                ", turn depth " + std::to_string(t["turnDepth"].integer()) + ", loads " + std::to_string(t["loadCalls"].integer()) + "/" + std::to_string(t["loadReturns"].integer()) +
                ", current " + std::to_string(g["currentColor"].integer()) + ", local " + std::to_string(g["localColor"].integer()) +
                ", done " + std::to_string(p["nativePhase"]["participants"][static_cast<size_t>(std::clamp(g["localColor"].integer(), 0LL, 7LL))][1].integer()));
            lastReport = GetTickCount64();
        }
        if (GetTickCount64() > until) quit(3, "the capture did not finish");
    }
    Saver saver;
    if (!saver.UploadAs("merger", instance, manifest)) quit(3, "the seat could not be saved on the server");
    quit(0, "done: the seat is saved at day " + lastDate);
}

void Loop() {
    // The hooks are in once telemetry is active.
    for (int i = 0; i < 2400 && Run("probe")["telemetry"]["status"].str() != "active"; ++i) Sleep(250);
    wchar_t merge[64]{};
    const DWORD n = GetEnvironmentVariableW(L"HEROESPOST_MERGE", merge, 64);
    if (n && n < 64) {
        try { MergeRun(Narrow(merge, CP_ACP)); } catch (...) { Log("Merger: an unexpected error"); TerminateProcess(GetCurrentProcess(), 3); }
        return;
    }
    ResumeAfterRestart();
    Saver saver; Watcher watcher;
    for (;;) {
        Sleep(1000);
        const auto probe = Run("probe");
        if (!probe["ok"].truthy()) continue;
        try { saver.Step(probe); watcher.Step(probe); } catch (...) {}
    }
}
}

void Start(Command handler, const std::wstring& game_folder) {
    static std::atomic<bool> started{false};
    if (started.exchange(true)) return;
    command = std::move(handler); folder = game_folder;
    std::thread(Loop).detach();
}

void Continue(const std::string& game_id) {
    if (continuing.exchange(true)) return;
    ready = false;
    hp_lobby_client::SetStatus("Continuing: asking the server for your seat...");
    std::thread([game_id] { try { Prepare(game_id); } catch (...) { hp_lobby_client::SetStatus("Cannot continue: an unexpected error."); continuing = false; } }).detach();
}
bool Continuing() noexcept { return continuing.load(); }
bool ReadyToRestart() noexcept { return ready.load(); }

void Restart() {
    wchar_t exe[MAX_PATH]{}, directory[MAX_PATH]{};
    GetModuleFileNameW(nullptr, exe, MAX_PATH);
    GetCurrentDirectoryW(MAX_PATH, directory);
    std::wstring line = GetCommandLineW();
    // The new process's version.dll waits for this one to be gone before the game starts.
    SetEnvironmentVariableW(L"HEROESPOST_WAIT_PID", std::to_wstring(GetCurrentProcessId()).c_str());
    // And finds the seat Prepare wrote under this process's tag.
    SetEnvironmentVariableW(L"HEROESPOST_CONTINUE", std::to_wstring(GetCurrentProcessId()).c_str());
    STARTUPINFOW startup{}; startup.cb = sizeof startup; PROCESS_INFORMATION process{};
    if (!CreateProcessW(exe, line.data(), nullptr, nullptr, FALSE, 0, nullptr, directory, &startup, &process)) {
        SetEnvironmentVariableW(L"HEROESPOST_WAIT_PID", nullptr); SetEnvironmentVariableW(L"HEROESPOST_CONTINUE", nullptr);
        ready = false; continuing = false;
        hp_lobby_client::SetStatus("Cannot continue: HotA could not be started again.");
        return;
    }
    CloseHandle(process.hThread); CloseHandle(process.hProcess);
    TerminateProcess(GetCurrentProcess(), 0);
}

void Log(const std::string& text) {
    static std::mutex logMutex;
    std::lock_guard<std::mutex> lock(logMutex);
    if (folder.empty()) return;
    SYSTEMTIME t; GetLocalTime(&t);
    char stamp[32]; std::snprintf(stamp, sizeof stamp, "%02u:%02u:%02u ", t.wHour, t.wMinute, t.wSecond);
    std::ofstream(folder + L"\\HeroesPost.keeper.log", std::ios::app | std::ios::binary) << stamp << text << "\r\n";
}

void Notice(const std::string& text) {
    Log("Notice: " + text);
    std::lock_guard<std::mutex> lock(mutex);
    notices.push_back(text);
    while (notices.size() > 20) notices.pop_front();
}
std::vector<std::string> TakeNotices() {
    std::lock_guard<std::mutex> lock(mutex);
    std::vector<std::string> out(notices.begin(), notices.end());
    notices.clear();
    return out;
}

bool ZipDirectory(const std::wstring& directory, std::string& zip, std::string& error) {
    std::vector<std::wstring> names;
    WIN32_FIND_DATAW found{};
    const HANDLE search = FindFirstFileW((directory + L"\\*").c_str(), &found);
    if (search == INVALID_HANDLE_VALUE) { error = "the capture folder is missing"; return false; }
    do { if (!(found.dwFileAttributes & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT))) names.push_back(found.cFileName); }
    while (FindNextFileW(search, &found));
    FindClose(search);
    std::sort(names.begin(), names.end(), [](const std::wstring& a, const std::wstring& b) {
        if ((a == L"manifest.json") != (b == L"manifest.json")) return a == L"manifest.json";
        return a < b;
    });
    if (names.empty() || names[0] != L"manifest.json") { error = "the capture has no manifest"; return false; }
    zip.clear();
    std::string central;
    for (const auto& name : names) {
        std::ifstream in(directory + L"\\" + name, std::ios::binary);
        std::string data((std::istreambuf_iterator<char>(in)), std::istreambuf_iterator<char>());
        if (!in.good() && !in.eof()) { error = "a capture file is unreadable"; return false; }
        const auto narrow = Narrow(name, CP_UTF8);
        const auto crc = Crc32(reinterpret_cast<const unsigned char*>(data.data()), data.size());
        const auto offset = static_cast<std::uint32_t>(zip.size());
        // Stored entries dated 1980-01-01, as the desktop app's bundles.
        Put32(zip, 0x04034b50); Put16(zip, 20); Put16(zip, 0); Put16(zip, 0); Put16(zip, 0); Put16(zip, 0x21);
        Put32(zip, crc); Put32(zip, static_cast<std::uint32_t>(data.size())); Put32(zip, static_cast<std::uint32_t>(data.size()));
        Put16(zip, static_cast<unsigned>(narrow.size())); Put16(zip, 0); zip += narrow; zip += data;
        Put32(central, 0x02014b50); Put16(central, 20); Put16(central, 20); Put16(central, 0); Put16(central, 0); Put16(central, 0); Put16(central, 0x21);
        Put32(central, crc); Put32(central, static_cast<std::uint32_t>(data.size())); Put32(central, static_cast<std::uint32_t>(data.size()));
        Put16(central, static_cast<unsigned>(narrow.size())); Put16(central, 0); Put16(central, 0); Put16(central, 0); Put16(central, 0);
        Put32(central, 0); Put32(central, offset); central += narrow;
    }
    const auto start = static_cast<std::uint32_t>(zip.size());
    zip += central;
    Put32(zip, 0x06054b50); Put16(zip, 0); Put16(zip, 0); Put16(zip, static_cast<unsigned>(names.size())); Put16(zip, static_cast<unsigned>(names.size()));
    Put32(zip, static_cast<std::uint32_t>(central.size())); Put32(zip, start); Put16(zip, 0);
    return true;
}
}
