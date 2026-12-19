#pragma once
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <Windows.h>
#include <cstdint>

namespace CoreCLRHostLoader
{
    inline constexpr std::uint32_t MaximumIniEntries = 256;
    inline constexpr std::uint32_t IniAbiVersion = 1;
    inline constexpr std::uint32_t IniAllowEmpty = 1;
    inline constexpr std::uint32_t IniCaseInsensitive = 2;
    inline constexpr std::uint32_t IniRequireRead = 4;
    inline constexpr std::uint32_t IniRemoveEntry = 8;
    enum class IniStatus : std::uint32_t
    {
        Success, Unavailable, InvalidSchema, Busy, ReadFailure, WriteFailure,
        ChangedExternally, InsufficientBuffer, InvalidReplacement
    };

    using IniValidator = std::uint32_t(WINAPI*)(const wchar_t*) noexcept;

    struct IniEntryV1 final
    {
        std::uint32_t Size = sizeof(IniEntryV1);
        std::uint32_t Flags{};
        const wchar_t* Section{};
        const wchar_t* Key{};
        const wchar_t* DefaultValue{};
        const wchar_t* const* Choices{};
        std::uint32_t ChoiceCount{};
        std::uint32_t OutputCapacity{};
        wchar_t* Output{};
        const wchar_t* Replacement{};
        IniValidator Validator{};
        const wchar_t* ExpectedValue{};
    };

    struct IniRequestV1 final
    {
        std::uint32_t Size = sizeof(IniRequestV1);
        std::uint32_t Version = IniAbiVersion;
        const wchar_t* Path{};
        IniEntryV1* Entries{};
        std::uint32_t Count{};
        std::uint32_t Changed{};
    };

    static_assert(sizeof(IniEntryV1) == 80);
    static_assert(sizeof(IniRequestV1) == 32);

    IniStatus SyncIni(IniRequestV1& request, const wchar_t* removeLogSection = nullptr) noexcept;
}