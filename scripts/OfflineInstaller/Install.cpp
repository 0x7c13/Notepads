// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

#include <windows.h>
#include <bcrypt.h>
#include <shlwapi.h>
#include <softpub.h>
#include <wintrust.h>
#include <winrt/Windows.Foundation.Collections.h>
#include <winrt/Windows.Management.Deployment.h>

#include <array>
#include <filesystem>
#include <string>
#include <vector>

namespace
{
    namespace fs = std::filesystem;
    using namespace winrt;
    using Windows::Foundation::Uri;
    using namespace Windows::Management::Deployment;

    struct Payload
    {
        const wchar_t* path;
        const char* sha256;
    };

    // Generated from a verified bundle and the same dependencies as the online feed.
    #include <Payload.h>

    void RequireLocalPath(const fs::path& path)
    {
        const auto drive = GetDriveTypeW(path.root_path().c_str());
        if (drive != DRIVE_FIXED && drive != DRIVE_REMOVABLE && drive != DRIVE_RAMDISK)
        {
            throw hresult_error(E_INVALIDARG, L"Extract the ZIP to a local drive.");
        }
        for (auto part = path; part != part.root_path(); part = part.parent_path())
        {
            const auto attributes = GetFileAttributesW(part.c_str());
            if (attributes == INVALID_FILE_ATTRIBUTES) { throw_last_error(); }
            if (attributes & FILE_ATTRIBUTE_REPARSE_POINT)
            {
                throw hresult_error(E_INVALIDARG, L"Extract the ZIP to a local folder outside linked or cloud-synced directories.");
            }
        }
    }

    fs::path InstallerPath()
    {
        // The loader may preserve an 8.3 spelling or an extended DOS drive prefix.
        // Compare payload handles against the same long drive form in either case.
        std::wstring name(32768, L'\0');
        const auto size = GetModuleFileNameW(nullptr, name.data(), static_cast<DWORD>(name.size()));
        check_bool(size && size < name.size());
        name.resize(size);
        if (name.compare(0, 4, L"\\\\?\\") == 0) { name.erase(0, 4); }
        if (name.size() < 3 || name[1] != L':' || name[2] != L'\\')
        {
            throw hresult_error(E_INVALIDARG, L"Extract the ZIP to a local drive.");
        }
        RequireLocalPath(name);
        std::wstring expanded(32768, L'\0');
        const auto length = GetLongPathNameW(name.c_str(), expanded.data(), static_cast<DWORD>(expanded.size()));
        check_bool(length && length < expanded.size());
        expanded.resize(length);
        RequireLocalPath(expanded);
        return expanded;
    }

    void VerifySignature(const fs::path& path)
    {
        WINTRUST_FILE_INFO file{};
        file.cbStruct = sizeof(file);
        file.pcwszFilePath = path.c_str();
        WINTRUST_DATA data{};
        data.cbStruct = sizeof(data);
        data.dwUIChoice = WTD_UI_NONE;
        data.fdwRevocationChecks = WTD_REVOKE_WHOLECHAIN;
        data.dwUnionChoice = WTD_CHOICE_FILE;
        data.pFile = &file;
        data.dwProvFlags = WTD_CACHE_ONLY_URL_RETRIEVAL | WTD_REVOCATION_CHECK_CHAIN_EXCLUDE_ROOT;
        data.dwStateAction = WTD_STATEACTION_VERIFY;
        GUID action = WINTRUST_ACTION_GENERIC_VERIFY_V2;
        const auto status = WinVerifyTrust(nullptr, &action, &data);
        data.dwStateAction = WTD_STATEACTION_CLOSE;
        WinVerifyTrust(nullptr, &action, &data);
        if (status != ERROR_SUCCESS)
        {
            throw hresult_error(status, L"Windows could not verify the offline signature. Check the package, certificate trust and cached revocation information.");
        }
    }

    Uri VerifyFile(const fs::path& root, const Payload& file, std::vector<handle>& locks)
    {
        auto path = root / file.path;
        path.make_preferred();
        handle input;
        try
        {
            RequireLocalPath(path);
            const auto raw = CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING,
                                         FILE_FLAG_OPEN_REPARSE_POINT, nullptr);
            if (raw == INVALID_HANDLE_VALUE) { throw_last_error(); }
            input.attach(raw);
        }
        catch (const hresult_error& error)
        {
            const auto code = error.code();
            if (code != HRESULT_FROM_WIN32(ERROR_FILE_NOT_FOUND) && code != HRESULT_FROM_WIN32(ERROR_PATH_NOT_FOUND)) { throw; }
            throw hresult_error(code, std::wstring{L"Missing file: "} + file.path +
                L"\n\nExtract the entire ZIP to a new folder, then run Install.exe again.");
        }
        std::array<wchar_t, 32768> actual{};
        const auto lengthOnDisk = GetFinalPathNameByHandleW(input.get(), actual.data(), static_cast<DWORD>(actual.size()), FILE_NAME_NORMALIZED);
        const auto expected = L"\\\\?\\" + path.native();
        if (!lengthOnDisk || lengthOnDisk >= actual.size() ||
            CompareStringOrdinal(expected.c_str(), -1, actual.data(), -1, TRUE) != CSTR_EQUAL)
        {
            throw hresult_error(E_INVALIDARG, L"Cannot confirm the package location. Extract the ZIP again on a local drive without drive aliases or links.");
        }
        BY_HANDLE_FILE_INFORMATION info{};
        check_bool(GetFileInformationByHandle(input.get(), &info));
        if ((info.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) || info.nFileSizeHigh || !info.nFileSizeLow)
        {
            throw hresult_error(E_INVALIDARG, L"Unexpected offline file.");
        }
        handle mapping{CreateFileMappingW(input.get(), nullptr, PAGE_READONLY, 0, 0, nullptr)};
        check_bool(static_cast<bool>(mapping));
        auto bytes = static_cast<PUCHAR>(MapViewOfFile(mapping.get(), FILE_MAP_READ, 0, 0, 0));
        check_pointer(bytes);
        std::array<UCHAR, 32> digest{};
        const auto status = BCryptHash(BCRYPT_SHA256_ALG_HANDLE, nullptr, 0, bytes, info.nFileSizeLow,
                                       digest.data(), static_cast<ULONG>(digest.size()));
        UnmapViewOfFile(bytes);
        check_nt(status);
        std::string hex;
        constexpr char digits[] = "0123456789abcdef";
        for (auto value : digest)
        {
            hex += digits[value >> 4];
            hex += digits[value & 15];
        }
        if (hex != file.sha256)
        {
            throw hresult_error(E_INVALIDARG, L"The package does not match this installer. Extract the entire ZIP to a new folder.");
        }
        locks.push_back(std::move(input));
        VerifySignature(path);
        std::array<wchar_t, 32768> url{};
        DWORD length = static_cast<DWORD>(url.size());
        check_hresult(UrlCreateFromPathW(path.c_str(), url.data(), &length, 0));
        Uri uri{url.data()};
        if (uri.SchemeName() != L"file" || !uri.Host().empty())
        {
            throw hresult_error(E_INVALIDARG, L"Extract the ZIP on a local drive.");
        }
        return uri;
    }

    int Run(bool checkOnly)
    {
        init_apartment(apartment_type::multi_threaded);
        const auto executable = InstallerPath();
        const auto root = executable.parent_path();
        USHORT processMachine{}, nativeMachine{};
        check_bool(IsWow64Process2(GetCurrentProcess(), &processMachine, &nativeMachine));
        if (nativeMachine != TargetArchitecture)
        {
            throw hresult_error(E_INVALIDARG, L"Download the ZIP for this PC's native architecture.");
        }
        if (PreviewBuild && !checkOnly) { return ERROR_NOT_SUPPORTED; }
        if (!PreviewBuild) { VerifySignature(executable); }
        std::vector<handle> locks;
        auto dependencies = single_threaded_vector<Uri>();
        for (const auto& item : Dependencies)
        {
            dependencies.Append(VerifyFile(root, item, locks));
        }
        const auto bundle = VerifyFile(root, MainBundle, locks);
        if (checkOnly || PreviewBuild) { return 0; }

        if (MessageBoxW(nullptr,
                L"Install or update Notepads (GitHub) for this user?\n\n"
                L"Save your work and close all Notepads windows first. Store and older ZIP editions keep their own data. "
                L"This installer does not transfer their drafts.",
                L"Notepads (GitHub)", MB_YESNO | MB_DEFBUTTON2 | MB_ICONQUESTION) != IDYES)
        {
            return ERROR_CANCELLED;
        }
        // No forced shutdown, downgrade, unregister, development registration or certificate import.
        const auto operation = PackageManager{}.AddPackageAsync(bundle, dependencies, DeploymentOptions::None);
        DeploymentResult result{ nullptr };
        try
        {
            result = operation.get();
        }
        catch (const hresult_error&)
        {
            // Some AppX failures return deployment diagnostics even when the operation failed.
            try { result = operation.GetResults(); }
            catch (const hresult_error&) { /* Preserve the original error below. */ }
            if (!result || SUCCEEDED(result.ExtendedErrorCode())) { throw; }
        }
        if (FAILED(result.ExtendedErrorCode()))
        {
            throw hresult_error(result.ExtendedErrorCode(), result.ErrorText());
        }
        if (!result.IsRegistered())
        {
            throw hresult_error(E_FAIL, L"Registration is pending. Close Notepads and check the installed version.");
        }
        MessageBoxW(nullptr, L"Open Notepads (GitHub) from Start. Close this installer before deleting the extracted ZIP folder.",
                    L"Notepads (GitHub)", MB_OK | MB_ICONINFORMATION);
        return 0;
    }
}

int WINAPI wWinMain(HINSTANCE, HINSTANCE, PWSTR arguments, int)
{
    const bool checkOnly = wcscmp(arguments, L"--check") == 0;
    if (*arguments && !checkOnly) { return ERROR_BAD_ARGUMENTS; }
    try
    {
        winrt::check_bool(SetDefaultDllDirectories(LOAD_LIBRARY_SEARCH_SYSTEM32));
        return Run(checkOnly);
    }
    catch (...)
    {
        const auto code = winrt::to_hresult();
        if (!checkOnly)
        {
            wchar_t status[32]{};
            swprintf_s(status, L"\n\n0x%08X", static_cast<unsigned>(code));
            std::wstring message = winrt::to_message().c_str();
            if (code == HRESULT_FROM_WIN32(ERROR_PACKAGES_IN_USE))
            {
                message += L"\n\nSave your work, close all Notepads windows and any other apps listed above, then try again.";
            }
            message += status;
            MessageBoxW(nullptr, message.c_str(), L"Notepads installation failed", MB_OK | MB_ICONERROR);
        }
        return code;
    }
}
