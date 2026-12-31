#include "moa.hpp"
#include <cstdio>
#include <cwchar>
#include <optional>

int run_desktop(bool cli);
namespace moa {
void console(const wstring& message, bool error) {
    HANDLE h = GetStdHandle(error ? STD_ERROR_HANDLE : STD_OUTPUT_HANDLE);
    DWORD mode = 0, n = 0;
    if (!h || h == INVALID_HANDLE_VALUE) return;
    auto line = message + L"\r\n";
    if (GetConsoleMode(h, &mode))
        WriteConsoleW(h, line.data(), (DWORD)line.size(), &n, nullptr);
    else {
        auto text = utf8(line);
        WriteFile(h, text.data(), (DWORD)text.size(), &n, nullptr);
    }
}

BOOL WINAPI cancel(DWORD event) {
    if (event != CTRL_C_EVENT && event != CTRL_BREAK_EVENT) return FALSE;
    interrupted = true;
    return TRUE;
}

int __stdcall report_percent(int percent, const wchar_t*) {
    wchar_t text[12]{};
    int length = swprintf(text, 12, L"\r%3d%%", percent);
    DWORD printed;
    if (length > 0) WriteConsoleW(GetStdHandle(STD_ERROR_HANDLE), text, (DWORD)length, &printed, nullptr);
    return interrupted ? 0 : 1;
}

int cli(int argc, wchar_t** argv) {
    if (argc == 2 && !wcscmp(argv[1], L"--version")) {
        AttachConsole(ATTACH_PARENT_PROCESS);
        console(L"MoaZip.exe " MOA_VERSION);
        return Success;
    }
    if (argc < 3) return Fallback;
    Action action;
    if (!_wcsicmp(argv[1], L"a"))
        action = Action::Create;
    else if (!_wcsicmp(argv[1], L"x"))
        action = Action::Extract;
    else if (!_wcsicmp(argv[1], L"t"))
        action = Action::Test;
    else if (!_wcsicmp(argv[1], L"l"))
        action = Action::List;
    else
        return Fallback;
    const wchar_t* folder = nullptr;
    vector<const wchar_t*> files;
    std::optional<Level> level;
    bool literal = false;
    for (int i = 2; i < argc; i++) {
        const auto* arg = argv[i];
        if (!arg[0]) return Fallback;
        if (literal || *arg != L'-')
            files.push_back(arg);
        else if (!wcscmp(arg, L"--"))
            literal = true;
        else if (action == Action::Extract && !_wcsnicmp(arg, L"-o", 2) && !folder) {
            folder = arg + 2;
            if (*folder == L'=')
                ++folder;
            else if (!*folder && i + 1 < argc && *argv[i + 1] != L'-')
                folder = argv[++i];
            if (!*folder) return Fallback;
        } else if (action == Action::Create && !level) {
            if (!_wcsicmp(arg, L"-mx=0"))
                level = Level::Store;
            else if (!_wcsicmp(arg, L"-mx=1"))
                level = Level::Fast;
            else if (!_wcsicmp(arg, L"-mx=5"))
                level = Level::Normal;
            else if (!_wcsicmp(arg, L"-mx=9"))
                level = Level::Max;
            else if (!_wcsicmp(arg, L"--turbo"))
                level = Level::Turbo;
            else
                return Fallback;
        } else
            return Fallback;
    }
    if (action == Action::Create ? files.size() < 2 : files.size() != 1) return Fallback;
    auto target = files.front();
    if (!level) level = suffix(target) == L".zip" ? Level::Normal : Level::Turbo;
    AttachConsole(ATTACH_PARENT_PROCESS);
    SetConsoleCtrlHandler(cancel, TRUE);
    DWORD mode;
    bool interactive = action != Action::List && GetConsoleMode(GetStdHandle(STD_OUTPUT_HANDLE), &mode) &&
                       GetConsoleMode(GetStdHandle(STD_ERROR_HANDLE), &mode);
    Job job{action, *level, false, interactive ? report_percent : nullptr};
    wstring result;
    int code = run(job, target, (int)files.size() - 1, files.data() + 1, folder, result);
    SetConsoleCtrlHandler(cancel, FALSE);
    if (job.percent >= 0) {
        if (code == Success) report_percent(100, nullptr);
        console({}, true);
    }
    if (code == Cancelled)
        console(L"작업을 취소했습니다.", true);
    else if (code == Error || code == Invalid)
        console(L"작업 실패  " + result, true);
    else if (code == Success && !result.empty())
        console(result);
    return code == Invalid ? Error : code;
}
} // namespace moa

// The desktop application calls the same engine while its WPF dispatcher
// remains responsive. No paths or data are passed through a shell.
extern "C" __declspec(dllexport) int __stdcall
MoaArchive(int operation, int level, int smart, const wchar_t* path, int count, const wchar_t* const* inputs,
           const wchar_t* folder, moa::Progress progress, HANDLE cancel, const int* selection, int selected,
           moa::ListItem list, moa::Receive receive, int previewLimit, wchar_t* result, int capacity) {
    using namespace moa;
    if (!path || operation < 0 || operation > 4 || level < 0 || level > 4 || count < 0 ||
        (count && !inputs) || selected < 0 || (selected && !selection) ||
        ((Action)operation == Action::List && !list) ||
        ((Action)operation == Action::Preview && (!receive || selected != 1)) || !result || capacity < 32768)
        return Fallback;
    Job job{(Action)operation, (Level)level, smart != 0, progress};
    job.cancel = cancel;
    job.list = list;
    job.receive = receive;
    job.selection = selection;
    job.selected = selected;
    job.previewLimit = previewLimit;
    wstring value;
    int code = run(job, path, count, inputs, folder, value);
    auto n = std::min(value.size(), (size_t)capacity - 1);
    std::wmemcpy(result, value.c_str(), n);
    result[n] = 0;
    return code;
}

int wmain(int argc, wchar_t** argv) {
    try {
        SetDefaultDllDirectories(LOAD_LIBRARY_SEARCH_SYSTEM32);
        int code = moa::cli(argc, argv);
        if (code != moa::Fallback) return code;
        return run_desktop(argc > 1 && (wcslen(argv[1]) == 1 || !wcscmp(argv[1], L"--help") ||
                                        !wcscmp(argv[1], L"--version")));
    } catch (...) {
        fputs("MoaZip: unexpected error.\n", stderr);
        return 2;
    }
}
