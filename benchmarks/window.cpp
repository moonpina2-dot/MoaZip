// Measure the first visible, responsive MoaZip window. This test uses a
// separate temporary Windows desktop, without switching the user's desktop.
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <psapi.h>
#include <algorithm>
#include <chrono>
#include <cstdio>
#include <string>

struct Window {
    DWORD pid;
    HWND handle;
};

static BOOL CALLBACK find_window(HWND hwnd, LPARAM parameter) {
    auto& target = *reinterpret_cast<Window*>(parameter);
    DWORD pid = 0;
    GetWindowThreadProcessId(hwnd, &pid);
    if (pid != target.pid || !IsWindowVisible(hwnd)) return TRUE;
    wchar_t title[80]{};
    GetWindowTextW(hwnd, title, 80);
    if (wcscmp(title, L"모아집") != 0) return TRUE;
    target.handle = hwnd;
    return FALSE;
}

static bool measure(HDESK desktop, wchar_t* name, const wchar_t* path, int round, int index) {
    using Clock = std::chrono::steady_clock;
    STARTUPINFOW startup{};
    startup.cb = sizeof(startup);
    startup.lpDesktop = name;
    PROCESS_INFORMATION child{};
    std::wstring cmd = std::wstring(L"\"") + path + L"\"";
    auto start = Clock::now();
    if (!CreateProcessW(path, cmd.data(), nullptr, nullptr, FALSE, 0, nullptr, nullptr, &startup, &child)) {
        std::fprintf(stderr, "CreateProcessW error %lu\n", GetLastError());
        return false;
    }
    CloseHandle(child.hThread);
    Window result{child.dwProcessId, nullptr};
    while (Clock::now() - start < std::chrono::seconds(10)) {
        EnumDesktopWindows(desktop, find_window, reinterpret_cast<LPARAM>(&result));
        if (result.handle || WaitForSingleObject(child.hProcess, 1) != WAIT_TIMEOUT) break;
    }
    DWORD_PTR reply;
    bool ready =
        result.handle && SendMessageTimeoutW(result.handle, WM_NULL, 0, 0, SMTO_ABORTIFHUNG, 5000, &reply);
    auto elapsed = std::chrono::duration<double, std::milli>(Clock::now() - start).count();
    PROCESS_MEMORY_COUNTERS counters{};
    if (!GetProcessMemoryInfo(child.hProcess, &counters, sizeof(counters))) ready = false;
    if (result.handle) PostMessageW(result.handle, WM_CLOSE, 0, 0);
    DWORD status = 0;
    bool closed = WaitForSingleObject(child.hProcess, 5000) == WAIT_OBJECT_0;
    if (closed)
        GetExitCodeProcess(child.hProcess, &status);
    else
        TerminateProcess(child.hProcess, 2);
    CloseHandle(child.hProcess);
    if (!closed || status != 0 || !ready) {
        std::fprintf(stderr, "app %d did not open and close as expected, exit %lu\n", index, status);
        return false;
    }
    if (round) {
        std::printf("%d,%d,%.3f,%llu\n", round, index, elapsed,
                    (unsigned long long)counters.PeakWorkingSetSize);
        std::fflush(stdout);
    }
    return true;
}

int wmain(int argc, wchar_t** argv) {
    if (argc < 2) return 2;
    auto name = std::wstring(L"MoaZip-WindowTest-") + std::to_wstring(GetCurrentProcessId());
    auto desktop = CreateDesktopW(
        name.c_str(), nullptr, nullptr, 0,
        DESKTOP_ENUMERATE | DESKTOP_READOBJECTS | DESKTOP_CREATEWINDOW | DESKTOP_WRITEOBJECTS, nullptr);
    if (!desktop) {
        std::fprintf(stderr, "CreateDesktopW error %lu\n", GetLastError());
        return 2;
    }
    const int count = argc - 1;
    bool ok = true;
    std::puts("round,app,start_ms,peak_bytes");
    for (int round = 0; ok && round <= 6; round++) {
        for (int i = 0; ok && i < count; i++) {
            int index = (i + std::max(0, round - 1)) % count;
            ok = measure(desktop, name.data(), argv[index + 1], round, index + 1);
        }
    }
    CloseDesktop(desktop);
    return ok ? 0 : 1;
}
