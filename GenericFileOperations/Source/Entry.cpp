#include "Contracts.hpp"

namespace GenericFileOperations
{
    Status WINAPI Open(const wchar_t*, const wchar_t*, std::uint32_t, std::uint64_t*) noexcept;
    Status WINAPI Publish(std::uint64_t, Severity, const wchar_t*, std::uint32_t,
        std::uint32_t, const void*, std::uint32_t, std::uint64_t*) noexcept;
    Status WINAPI Read(std::uint64_t*, Record*, std::uint64_t*) noexcept;
    std::uint64_t WINAPI FileDrops() noexcept;
    Status WINAPI Close(std::uint64_t) noexcept;
    std::uint64_t WINAPI DroppedRecords() noexcept;
}

extern "C" __declspec(dllexport) GenericFileOperations::Status WINAPI GFO_GetApiV1(
    std::uint32_t version, GenericFileOperations::Api* output) noexcept
{
    using namespace GenericFileOperations;
    if (!output || output->Size != sizeof(Api) || version != AbiVersion)
        return Status::InvalidArgument;
    HMODULE pinned{};
    if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_PIN,
        reinterpret_cast<LPCWSTR>(&GFO_GetApiV1), &pinned)) return Status::Unavailable;
    *output = Api{.Size = sizeof(Api), .Version = AbiVersion, .Open = &Open, .Publish = &Publish, .Read = &Read, .FileDrops = &FileDrops, .Close = &Close, .DroppedRecords = &DroppedRecords};
    return Status::Success;
}

BOOL WINAPI DllMain(HMODULE, DWORD, LPVOID) { return TRUE; }