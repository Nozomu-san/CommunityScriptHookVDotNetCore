#pragma once
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <Windows.h>
#include <cstdint>

namespace GenericFileOperations
{
    inline constexpr std::uint32_t AbiVersion = 1;
    inline constexpr std::uint32_t MessageCapacity = 4096;
    inline constexpr std::uint32_t SourceCapacity = 128;
    inline constexpr std::uint32_t DataCapacity = 2048;

    enum class Status : std::uint32_t
    {
        Success, Unavailable, InvalidArgument, Busy, NoRecord, ContinuityLost, CapacityExceeded, DrainTimeout, FileFailure
    };

    enum class Severity : std::uint32_t { Information, Warning, Error };
    enum class OpenFlags : std::uint32_t { MemoryOnly = 0, FileEnabled = 1, ResetFile = 2, MirrorEnabled = 4 };

    inline constexpr std::uint32_t MirrorRecordFlag = 0x80000000u;

    enum class LogMode : std::uint32_t { Unavailable, MemoryOnly, File, FileError };

    struct LogStatus final
    {
        std::uint32_t Size = sizeof(LogStatus);
        LogMode Mode{};
        std::uint32_t FileError{};
        std::uint32_t Pending{};
        std::uint64_t FileDrops{};
        std::uint64_t DroppedRecords{};
    };

    static_assert(sizeof(LogStatus) == 32);
    using SubscribeFn = Status(WINAPI*)(HANDLE, std::uint64_t*, std::uint64_t*, std::uint32_t) noexcept;
    using UnsubscribeFn = Status(WINAPI*)(std::uint64_t) noexcept;
    using SetMirrorFn = Status(WINAPI*)(std::uint64_t, std::uint32_t) noexcept;
    using FlushFn = Status(WINAPI*)(std::uint64_t) noexcept;
    using GetLogStatusFn = Status(WINAPI*)(std::uint64_t, LogStatus*) noexcept;

    struct Record final
    {
        std::uint32_t Size = sizeof(Record);
        Severity Level{};
        std::uint64_t Sequence{};
        std::uint64_t UtcFileTime{};
        std::uint32_t SourceLength{};
        std::uint32_t MessageLength{};
        std::uint32_t DataLength{};
        std::uint32_t DataKind{};
        wchar_t Source[SourceCapacity]{};
        wchar_t Message[MessageCapacity]{};
        std::uint8_t Data[DataCapacity]{};
    };

    using OpenFn = Status(WINAPI*)(const wchar_t*, const wchar_t*, std::uint32_t, std::uint64_t*) noexcept;
    using PublishFn = Status(WINAPI*)(std::uint64_t, Severity, const wchar_t*, std::uint32_t,
        std::uint32_t, const void*, std::uint32_t, std::uint64_t*) noexcept;
    using ReadFn = Status(WINAPI*)(std::uint64_t*, Record*, std::uint64_t*) noexcept;
    using FileDropsFn = std::uint64_t(WINAPI*)() noexcept;
    using CloseFn = Status(WINAPI*)(std::uint64_t) noexcept;
    using DroppedRecordsFn = std::uint64_t(WINAPI*)() noexcept;

    struct Api final
    {
        std::uint32_t Size = sizeof(Api);
        std::uint32_t Version = AbiVersion;
        OpenFn Open{};
        PublishFn Publish{};
        ReadFn Read{};
        FileDropsFn FileDrops{};
        CloseFn Close{};
        DroppedRecordsFn DroppedRecords{};
    };

    static_assert(sizeof(wchar_t) == 2);
    static_assert(sizeof(Record) == 10536);
    static_assert(sizeof(Api) == (sizeof(void*) == 8 ? 56 : 32));

    using GetApiFn = Status(WINAPI*)(std::uint32_t, Api*) noexcept;
}