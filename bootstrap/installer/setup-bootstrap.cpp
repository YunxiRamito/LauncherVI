// Inno's loader creates is-*.tmp before any Pascal Script runs. Supply a private
// working folder to both Inno stages without changing the user's environment.
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <bcrypt.h>
#include <sddl.h>
#include <shlobj.h>
#include <string>
#include <vector>
#include "digest.h"

namespace {
using std::wstring;

struct Workspace {
    wstring dir, file;
    HANDLE lock = INVALID_HANDLE_VALUE;

    ~Workspace() {
        // Never walk a directory tree or remove unrelated files.
        if (!file.empty()) DeleteFileW(file.c_str());
        if (lock != INVALID_HANDLE_VALUE) CloseHandle(lock);
        if (!dir.empty()) RemoveDirectoryW(dir.c_str());
    }

    bool create(const wstring& root, SECURITY_ATTRIBUTES& sa) {
        wchar_t volume[MAX_PATH], id[40];
        DWORD flags = 0;
        GUID guid;
        if (root.empty() || root.size() > 150 ||
            !GetVolumePathNameW(root.c_str(), volume, MAX_PATH) ||
            GetDriveTypeW(volume) != DRIVE_FIXED ||
            !GetVolumeInformationW(volume, nullptr, 0, nullptr, nullptr, &flags, nullptr, 0) ||
            !(flags & FILE_PERSISTENT_ACLS) || FAILED(CoCreateGuid(&guid)) ||
            !StringFromGUID2(guid, id, 40)) return false;
        const wstring candidate = root + L"\\LauncherVI-Setup-" + id;
        if (!CreateDirectoryW(candidate.c_str(), &sa)) return false;
        HANDLE handle = CreateFileW(candidate.c_str(), FILE_READ_ATTRIBUTES,
            FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr, OPEN_EXISTING,
            FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT, nullptr);
        BY_HANDLE_FILE_INFORMATION info{};
        if (handle == INVALID_HANDLE_VALUE || !GetFileInformationByHandle(handle, &info) ||
            (info.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT)) {
            if (handle != INVALID_HANDLE_VALUE) CloseHandle(handle);
            RemoveDirectoryW(candidate.c_str());
            return false;
        }
        dir = candidate;
        lock = handle;
        return true;
    }

    bool prepare() {
        // Only the owner, administrators and SYSTEM may use the extracted installer.
        PSECURITY_DESCRIPTOR sd = nullptr;
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(
            L"D:P(A;OICI;FA;;;OW)(A;OICI;FA;;;BA)(A;OICI;FA;;;SY)", SDDL_REVISION_1, &sd, nullptr))
            return false;
        SECURITY_ATTRIBUTES sa{sizeof(sa), sd, FALSE};
        wchar_t path[MAX_PATH];
        DWORD n = GetModuleFileNameW(nullptr, path, MAX_PATH);
        bool ok = n && n < MAX_PATH && create(wstring(path).substr(0, wstring(path).find_last_of(L'\\')), sa);
        if (!ok) {
            PWSTR local = nullptr;
            if (SUCCEEDED(SHGetKnownFolderPath(FOLDERID_LocalAppData, 0, nullptr, &local))) {
                ok = create(local, sa);
                CoTaskMemFree(local);
            }
        }
        LocalFree(sd);
        return ok;
    }
};

bool extract(Workspace& work) {
    const auto res = FindResourceW(nullptr, MAKEINTRESOURCEW(101), RT_RCDATA);
    if (!res) return false;
    const auto size = SizeofResource(nullptr, res);
    auto data = static_cast<PUCHAR>(LockResource(LoadResource(nullptr, res)));
    BYTE hash[32];
    static_assert(sizeof(hash) == sizeof(expectedHash));
    BCRYPT_ALG_HANDLE algorithm = nullptr;
    BCRYPT_HASH_HANDLE digest = nullptr;
    if (!size || !data || BCryptOpenAlgorithmProvider(&algorithm, BCRYPT_SHA256_ALGORITHM, nullptr, 0) < 0)
        return false;
    const bool verified = BCryptCreateHash(algorithm, &digest, nullptr, 0, nullptr, 0, 0) >= 0 &&
        BCryptHashData(digest, data, size, 0) >= 0 &&
        BCryptFinishHash(digest, hash, sizeof(hash), 0) >= 0 &&
        memcmp(hash, expectedHash, sizeof(hash)) == 0;
    if (digest) BCryptDestroyHash(digest);
    BCryptCloseAlgorithmProvider(algorithm, 0);
    if (!verified) return false;
    const auto path = work.dir + L"\\Setup.exe";
    HANDLE file = CreateFileW(path.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_NEW, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (file == INVALID_HANDLE_VALUE) return false;
    work.file = path;
    DWORD written = 0;
    const BOOL ok = WriteFile(file, data, size, &written, nullptr);
    return CloseHandle(file) && ok && written == size;
}

bool redirect(const wchar_t* name, const wchar_t* saved, const wstring& dir) {
    const DWORD n = GetEnvironmentVariableW(name, nullptr, 0);
    std::vector<wchar_t> old(n ? n : 1);
    if (n && GetEnvironmentVariableW(name, old.data(), n) != n - 1) return false;
    return SetEnvironmentVariableW(saved, old.data()) && SetEnvironmentVariableW(name, dir.c_str());
}

int fail(const wchar_t* zh, const wchar_t* en) {
    MessageBoxW(nullptr, PRIMARYLANGID(GetUserDefaultUILanguage()) == LANG_CHINESE ? zh : en,
                L"Launcher VI", MB_OK | MB_ICONERROR);
    return 1;
}
} // namespace

int WINAPI wWinMain(HINSTANCE, HINSTANCE, PWSTR args, int) {
    SetDefaultDllDirectories(LOAD_LIBRARY_SEARCH_SYSTEM32);
    Workspace work;
    if (!work.prepare() || !redirect(L"TMP", L"LVI_SETUP_OLD_TMP", work.dir) ||
        !redirect(L"TEMP", L"LVI_SETUP_OLD_TEMP", work.dir) ||
        !SetEnvironmentVariableW(L"LVI_SETUP_SCRATCH", work.dir.c_str()))
        return fail(L"无法创建安装临时目录。请将安装包移至本机可写的文件夹后重试。",
                    L"Cannot create a setup folder. Move this installer to a writable local folder and retry.");
    if (!extract(work))
        return fail(L"安装包校验或解压失败。请检查磁盘空间，必要时重新下载安装包。",
                    L"Setup could not verify or extract the installer. Check disk space or download it again.");
    // Pass the original argument tail intact, including quoting for /DIR and /LOG.
    wstring command = L"\"" + work.file + L"\" " + args;
    STARTUPINFOW si{};
    si.cb = sizeof(si);
    PROCESS_INFORMATION pi{};
    if (!CreateProcessW(work.file.c_str(), command.data(), nullptr, nullptr, FALSE, 0,
                        nullptr, nullptr, &si, &pi))
        return fail(L"安装向导未能启动。请检查 Windows 的应用运行限制。",
                    L"Could not start Setup. Check Windows application restrictions.");
    CloseHandle(pi.hThread);
    DWORD code = 1;
    if (WaitForSingleObject(pi.hProcess, INFINITE) == WAIT_OBJECT_0)
        GetExitCodeProcess(pi.hProcess, &code);
    CloseHandle(pi.hProcess);
    return static_cast<int>(code);
}
