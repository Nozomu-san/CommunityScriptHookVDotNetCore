#pragma once
#include "Contracts.hpp"
#include <filesystem>

namespace GenericFileOperations
{
    class Client final
    {
    public:
        bool Connect(const std::filesystem::path& directory) noexcept
        {
            if (_api.Open) return true;
            try
            {
                if (!directory.is_absolute()) return false;
                const auto path = (directory / L"GenericFileOperations.dll").lexically_normal();
                HMODULE module = LoadLibraryExW(path.c_str(), nullptr,
                    LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_SYSTEM32);
                if (!module) return false;
                const auto get = reinterpret_cast<GetApiFn>(GetProcAddress(module, "GFO_GetApiV1"));
                const auto query = reinterpret_cast<GetLogStatusFn>(GetProcAddress(module, "GFO_GetLogStatus"));
                Api candidate{};
                const bool valid = get && get(AbiVersion, &candidate) == Status::Success &&
                    candidate.Version == AbiVersion && candidate.Size == sizeof(Api) &&
                    candidate.Open && candidate.Publish && candidate.Read && candidate.FileDrops &&
                    candidate.Close && candidate.DroppedRecords;
                if (valid)
                {
                    _subscribe = reinterpret_cast<SubscribeFn>(GetProcAddress(module, "GFO_SubscribeRecords"));
                    _unsubscribe = reinterpret_cast<UnsubscribeFn>(GetProcAddress(module, "GFO_UnsubscribeRecords"));
                    _mirror = reinterpret_cast<SetMirrorFn>(GetProcAddress(module, "GFO_SetLogMirror"));
                    _flush = reinterpret_cast<FlushFn>(GetProcAddress(module, "GFO_FlushLog"));
                }
                FreeLibrary(module);
                if (!valid) return false;
                _api = candidate;
                _query = query;
                return true;
            }
            catch (...) { return false; }
        }

        const Api& Functions() const noexcept { return _api; }
        Status Query(std::uint64_t id, LogStatus* output) const noexcept
        {
            return _query ? _query(id, output) : Status::Unavailable;
        }

        bool MirrorAvailable() const noexcept { return _subscribe && _unsubscribe && _mirror; }
        Status Subscribe(HANDLE signal, std::uint64_t* id, std::uint64_t* cursor, std::uint32_t replay) const noexcept
        { return _subscribe ? _subscribe(signal, id, cursor, replay) : Status::Unavailable; }
        Status Unsubscribe(std::uint64_t id) const noexcept
        { return _unsubscribe ? _unsubscribe(id) : Status::Unavailable; }
        Status SetMirror(std::uint64_t id, std::uint32_t enabled) const noexcept
        { return _mirror ? _mirror(id, enabled) : Status::Unavailable; }
        Status Flush(std::uint64_t id) const noexcept
        { return _flush ? _flush(id) : Status::Unavailable; }

    private:
        SubscribeFn _subscribe{};
        UnsubscribeFn _unsubscribe{};
        SetMirrorFn _mirror{};
        FlushFn _flush{};
        Api _api{};
        GetLogStatusFn _query{};
    };
}