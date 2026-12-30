#include "Contracts.hpp"
#include <algorithm>
#include <array>
#include <atomic>
#include <cstring>
#include <filesystem>
#include <memory>
#include <string>
#include <utility>

namespace GenericFileOperations
{
    struct FileOutput;
    std::shared_ptr<FileOutput> OpenFileOutput(const wchar_t*, bool);
    void ScheduleWriter() noexcept;
    bool QueueFile(const std::shared_ptr<FileOutput>&, const Record&) noexcept;
    void DescribeFile(const FileOutput&, LogStatus&) noexcept;
    Status FinishFile(FileOutput&) noexcept;
    Status FlushFileOutput(FileOutput&) noexcept;

    namespace
    {
        struct Sink final
        {
            std::uint64_t Id{};
            std::wstring Source;
            std::wstring Path;
            std::shared_ptr<FileOutput> File;
            bool Active{};
            bool Mirror{};
        };

        struct Subscriber final
        {
            std::uint64_t Id{};
            HANDLE Signal{};
        };

        struct State final
        {
            std::array<Record, 512> Records{};
            std::array<Sink, 128> Sinks{};
            std::uint64_t NextSequence{1};
            std::uint64_t NextSink{1};
            std::uint64_t NextSubscriber{1};
            std::array<Subscriber, 32> Subscribers{};
        };
        SRWLOCK Gate = SRWLOCK_INIT;
        State* Store{};
        std::atomic<std::uint64_t> Dropped{};

        struct Lock final
        {
            bool Acquired{};
            explicit Lock(bool wait = false) noexcept
            {
                if (wait) { AcquireSRWLockExclusive(&Gate); Acquired = true; }
                else Acquired = TryAcquireSRWLockExclusive(&Gate) != FALSE;
            }
            ~Lock() { if (Acquired) ReleaseSRWLockExclusive(&Gate); }
        };

        std::size_t BoundedLength(const wchar_t* text, std::size_t capacity) noexcept
        {
            if (!text) return capacity;
            for (std::size_t i = 0; i < capacity; ++i) if (!text[i]) return i;
            return capacity;
        }

        Sink* Find(std::uint64_t id) noexcept
        {
            if (!id || !Store) return nullptr;
            auto& sinks = Store->Sinks;
            const auto found = std::ranges::find(sinks, id, &Sink::Id);
            return found != sinks.end() && found->Active ? std::addressof(*found) : nullptr;
        }
    }

    Status WINAPI Open(const wchar_t* source, const wchar_t* path, std::uint32_t flags,
        std::uint64_t* id) noexcept
    {
        if (!id) return Status::InvalidArgument;
        *id = 0;
        constexpr auto enableFile = std::to_underlying(OpenFlags::FileEnabled);
        constexpr auto resetFile = std::to_underlying(OpenFlags::ResetFile);
        constexpr auto mirror = std::to_underlying(OpenFlags::MirrorEnabled);
        const bool file = (flags & enableFile) != 0;
        const bool reset = (flags & resetFile) != 0;
        const auto length = BoundedLength(source, SourceCapacity);
        if ((flags & ~(enableFile | resetFile | mirror)) || (reset && !file) || !length || length == SourceCapacity ||
            (file && BoundedLength(path, 32768) == 32768)) return Status::InvalidArgument;
        Sink* slot{};
        try
        {
            std::wstring name(source, length);
            std::wstring full;
            if (file)
            {
                const auto target = std::filesystem::path(path).lexically_normal();
                if (!target.is_absolute() ||
                    CompareStringOrdinal(target.extension().c_str(), -1, L".log", -1, TRUE) != CSTR_EQUAL ||
                    target.relative_path().native().contains(L':'))
                    return Status::InvalidArgument;
                full = target.wstring();
            }
            {
                Lock lock(true);
                if (!Store) Store = new State;
                for (auto& sink : Store->Sinks)
                {
                    if (!sink.Id && !slot) slot = &sink;
                    if (sink.Id && file && CompareStringOrdinal(sink.Path.c_str(), -1,
                        full.c_str(), -1, TRUE) == CSTR_EQUAL) return Status::Busy;
                }
                if (!slot) return Status::CapacityExceeded;
                slot->Source = std::move(name);
                slot->Path = std::move(full);
                slot->Id = Store->NextSink++;
                slot->Mirror = (flags & mirror) != 0;
            }
            auto output = file ? OpenFileOutput(slot->Path.c_str(), reset) : nullptr;
            Lock lock(true);
            slot->File = std::move(output);
            slot->Active = true;
            *id = slot->Id;
            return Status::Success;
        }
        catch (...)
        {
            if (slot) { Lock lock(true); *slot = {}; }
            return Status::Unavailable;
        }
    }

    Status WINAPI Publish(std::uint64_t id, Severity level, const wchar_t* message,
        std::uint32_t length, std::uint32_t kind, const void* data, std::uint32_t dataLength,
        std::uint64_t* sequence) noexcept
    {
        if (sequence) *sequence = 0;
        if (length >= MessageCapacity || dataLength > DataCapacity)
        {
            Dropped.fetch_add(1, std::memory_order_relaxed);
            return Status::CapacityExceeded;
        }
        if (!id || std::to_underlying(level) > std::to_underlying(Severity::Error) ||
            (length && !message) || (dataLength && !data))
            return Status::InvalidArgument;
        std::uint64_t serial{};
        bool startWriter{};
        {
            Lock lock(true);
            auto* sink = Find(id);
            if (!sink) return Status::InvalidArgument;
            serial = Store->NextSequence++;
            auto& record = Store->Records[(serial - 1) % Store->Records.size()];
            record = {};
            record.Sequence = serial;
            record.Level = level;
            FILETIME time{};
            GetSystemTimeAsFileTime(&time);
            record.UtcFileTime = (static_cast<std::uint64_t>(time.dwHighDateTime) << 32) | time.dwLowDateTime;
            record.SourceLength = static_cast<std::uint32_t>(sink->Source.size());
            std::ranges::copy(sink->Source, record.Source);
            record.MessageLength = length;
            if (length) std::memcpy(record.Message, message, length * sizeof(wchar_t));
            record.DataKind = (kind & ~MirrorRecordFlag) | (sink->Mirror ? MirrorRecordFlag : 0u);
            record.DataLength = dataLength;
            if (dataLength) std::memcpy(record.Data, data, dataLength);
            startWriter = sink->File && QueueFile(sink->File, record);
            if (sink->Mirror)
                for (const auto& subscriber : Store->Subscribers)
                    if (subscriber.Signal) SetEvent(subscriber.Signal);
        }
        if (startWriter) ScheduleWriter();
        if (sequence) *sequence = serial;
        return Status::Success;
    }

    Status WINAPI Read(std::uint64_t* cursor, Record* output, std::uint64_t* lost) noexcept
    {
        if (!cursor || !output || output->Size != sizeof(Record) || !lost) return Status::InvalidArgument;
        *lost = 0;
        Lock lock;
        if (!lock.Acquired) return Status::Busy;
        if (!Store) return Status::NoRecord;
        const auto next = Store->NextSequence;
        const auto capacity = Store->Records.size();
        const auto oldest = next > capacity ? next - capacity : 1;
        if (!*cursor) *cursor = oldest;
        if (*cursor < oldest)
        {
            *lost = oldest - *cursor;
            *cursor = oldest;
            return Status::ContinuityLost;
        }
        if (*cursor >= next) return Status::NoRecord;
        *output = Store->Records[(*cursor - 1) % capacity];
        ++*cursor;
        return Status::Success;
    }

    extern "C" __declspec(dllexport) Status WINAPI GFO_SubscribeRecords(HANDLE signal,
        std::uint64_t* id, std::uint64_t* cursor, std::uint32_t replay) noexcept
    {
        if (!signal || !id || !cursor || replay > 1) return Status::InvalidArgument;
        *id = 0;
        HANDLE copy{};
        if (!DuplicateHandle(GetCurrentProcess(), signal, GetCurrentProcess(), &copy,
            EVENT_MODIFY_STATE, FALSE, 0)) return Status::InvalidArgument;
        try
        {
            Lock lock(true);
            if (!Store) Store = new State;
            for (auto& subscriber : Store->Subscribers)
            {
                if (subscriber.Id) continue;
                subscriber = {.Id = Store->NextSubscriber++, .Signal = copy};
                *id = subscriber.Id;
                *cursor = replay ? 0 : Store->NextSequence;
                if (replay) SetEvent(copy);
                return Status::Success;
            }
        }
        catch (...) { CloseHandle(copy); return Status::Unavailable; }
        CloseHandle(copy);
        return Status::CapacityExceeded;
    }

    extern "C" __declspec(dllexport) Status WINAPI GFO_UnsubscribeRecords(std::uint64_t id) noexcept
    {
        Lock lock(true);
        if (!id || !Store) return Status::InvalidArgument;
        for (auto& subscriber : Store->Subscribers)
        {
            if (subscriber.Id != id) continue;
            CloseHandle(subscriber.Signal);
            subscriber = {};
            return Status::Success;
        }
        return Status::InvalidArgument;
    }

    extern "C" __declspec(dllexport) Status WINAPI GFO_SetLogMirror(std::uint64_t id, std::uint32_t enabled) noexcept
    {
        Lock lock(true);
        auto* sink = Find(id);
        if (!sink || enabled > 1) return Status::InvalidArgument;
        sink->Mirror = enabled != 0;
        return Status::Success;
    }

    extern "C" __declspec(dllexport) Status WINAPI GFO_FlushLog(std::uint64_t id) noexcept
    {
        std::shared_ptr<FileOutput> file;
        {
            Lock lock(true);
            auto* sink = Find(id);
            if (!sink || !sink->File) return Status::Unavailable;
            file = sink->File;
        }
        return FlushFileOutput(*file);
    }

    Status WINAPI Close(std::uint64_t id) noexcept
    {
        Sink* sink{};
        {
            Lock lock(true);
            sink = Find(id);
            if (!sink) return Status::InvalidArgument;
            sink->Active = false;
        }
        const auto result = sink->File ? FinishFile(*sink->File) : Status::Success;
        Sink retired;
        {
            Lock lock(true);
            retired = std::move(*sink);
            *sink = {};
        }
        return result;
    }

    std::uint64_t WINAPI DroppedRecords() noexcept { return Dropped.load(std::memory_order_relaxed); }

    extern "C" __declspec(dllexport) Status WINAPI GFO_GetLogStatus(std::uint64_t id, LogStatus* output) noexcept
    {
        if (!output || output->Size != sizeof(LogStatus)) return Status::InvalidArgument;
        *output = {};
        Lock lock;
        if (!lock.Acquired) return Status::Busy;
        const auto* sink = Find(id);
        if (!sink) return Status::InvalidArgument;
        output->DroppedRecords = DroppedRecords();
        output->Mode = LogMode::MemoryOnly;
        if (sink->File) DescribeFile(*sink->File, *output);
        return Status::Success;
    }
}