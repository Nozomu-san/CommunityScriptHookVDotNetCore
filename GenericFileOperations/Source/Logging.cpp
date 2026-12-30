#include "Contracts.hpp"
#include <algorithm>
#include <array>
#include <atomic>
#include <format>
#include <iterator>
#include <memory>
#include <string>
#include <string_view>
#include <utility>

namespace GenericFileOperations
{
    struct FileOutput final
    {
        HANDLE File = INVALID_HANDLE_VALUE;
        HANDLE Idle{};
        std::wstring Path;
        std::atomic<DWORD> Error{};
        std::atomic<std::uint32_t> Pending{};
        std::atomic<std::uint64_t> Lost{};

        ~FileOutput()
        {
            if (File != INVALID_HANDLE_VALUE) CloseHandle(File);
            if (Idle) CloseHandle(Idle);
        }
    };

    namespace
    {
        struct Item final
        {
            std::shared_ptr<FileOutput> Target;
            std::uint64_t UtcFileTime{};
            Severity Level{};
            std::uint32_t Length{};
        };

        struct Writer final
        {
            std::array<Item, 4096> Queue{};
            std::array<wchar_t, 256 * MessageCapacity> Text{};
            std::size_t Head{}, Count{}, First{}, Used{};
            bool Running{};

            bool Push(const std::shared_ptr<FileOutput>& target, const Record& record) noexcept
            {
                const std::size_t length = record.MessageLength;
                if (Count == Queue.size() || length > Text.size() - Used) return false;
                const auto start = (First + Used) % Text.size();
                const auto part = std::min(length, Text.size() - start);
                std::copy_n(record.Message, part, Text.data() + start);
                std::copy_n(record.Message + part, length - part, Text.data());
                Queue[(Head + Count) % Queue.size()] = {.Target = target, .UtcFileTime = record.UtcFileTime, .Level = record.Level, .Length = record.MessageLength};
                Used += length;
                ++Count;
                return true;
            }

            Item Pop(wchar_t* text) noexcept
            {
                Item item = std::move(Queue[Head]);
                if (text)
                {
                    const auto part = std::min<std::size_t>(item.Length, Text.size() - First);
                    std::copy_n(Text.data() + First, part, text);
                    std::copy_n(Text.data(), item.Length - part, text + part);
                }
                First = (First + item.Length) % Text.size();
                Used -= item.Length;
                Head = (Head + 1) % Queue.size();
                --Count;
                return item;
            }
        };

        SRWLOCK QueueGate = SRWLOCK_INIT;
        Writer* State{};
        std::atomic<std::uint64_t> Drops{};

        DWORD LastErrorOr(DWORD fallback) noexcept
        {
            const auto error = GetLastError();
            return error ? error : fallback;
        }

        void Drop(FileOutput& output) noexcept
        {
            output.Lost.fetch_add(1, std::memory_order_relaxed);
            Drops.fetch_add(1, std::memory_order_relaxed);
        }

        DWORD OpenFile(FileOutput& target, bool reset) noexcept
        {
            target.File = CreateFileW(target.Path.c_str(), GENERIC_WRITE, FILE_SHARE_READ,
                nullptr, OPEN_ALWAYS, FILE_ATTRIBUTE_NORMAL | FILE_FLAG_OPEN_REPARSE_POINT, nullptr);
            if (target.File == INVALID_HANDLE_VALUE) return LastErrorOr(ERROR_OPEN_FAILED);
            BY_HANDLE_FILE_INFORMATION info{};
            const LARGE_INTEGER offset{};
            DWORD error = ERROR_SUCCESS;
            if (GetFileType(target.File) != FILE_TYPE_DISK ||
                !GetFileInformationByHandle(target.File, &info) || info.nNumberOfLinks != 1 ||
                (info.dwFileAttributes & (FILE_ATTRIBUTE_REPARSE_POINT | FILE_ATTRIBUTE_DIRECTORY)))
                error = ERROR_ACCESS_DENIED;
            else if (!(reset ? SetEndOfFile(target.File) : SetFilePointerEx(target.File, offset, nullptr, FILE_END)))
                error = LastErrorOr(ERROR_WRITE_FAULT);
            if (error) CloseHandle(std::exchange(target.File, INVALID_HANDLE_VALUE));
            return error;
        }

        struct LineBuffer final
        {
            std::wstring Text;
            std::string Bytes;

            DWORD Write(HANDLE file, const Item& item, std::wstring_view message)
            {
                const FILETIME utc{.dwLowDateTime = static_cast<DWORD>(item.UtcFileTime), .dwHighDateTime = static_cast<DWORD>(item.UtcFileTime >> 32)};
                SYSTEMTIME time{};
                if (!FileTimeToSystemTime(&utc, &time)) return LastErrorOr(ERROR_INVALID_DATA);
                static constexpr std::wstring_view levels[]{L"Information", L"Warning", L"Error"};
                const auto level = std::to_underlying(item.Level);
                if (level >= std::size(levels)) return ERROR_INVALID_DATA;

                Text.clear();
                Text.reserve(message.size() + 48);
                std::format_to(std::back_inserter(Text),
                    L"[{:04}-{:02}-{:02}T{:02}:{:02}:{:02}.{:03}Z] [{}] ",
                    time.wYear, time.wMonth, time.wDay, time.wHour, time.wMinute, time.wSecond,
                    time.wMilliseconds, levels[level]);
                for (const auto ch : message)
                {
                    switch (ch)
                    {
                    case L'\r': Text += L"\\r"; break;
                    case L'\n': Text += L"\\n"; break;
                    case L'\0': Text += L"\\0"; break;
                    default: Text += ch; break;
                    }
                }
                Text += L"\r\n";
                DWORD error = ERROR_SUCCESS;
                Bytes.resize_and_overwrite(Text.size() * 3, [&](char* data, std::size_t capacity) noexcept
                {
                    const int count = WideCharToMultiByte(CP_UTF8, 0, Text.data(), static_cast<int>(Text.size()),
                        data, static_cast<int>(capacity), nullptr, nullptr);
                    if (!count) error = LastErrorOr(ERROR_NO_UNICODE_TRANSLATION);
                    return static_cast<std::size_t>(count);
                });
                if (error) return error;
                std::string_view remaining(Bytes);
                while (!remaining.empty())
                {
                    DWORD written{};
                    if (!WriteFile(file, remaining.data(), static_cast<DWORD>(remaining.size()), &written, nullptr))
                        return LastErrorOr(ERROR_WRITE_FAULT);
                    if (!written || written > remaining.size()) return ERROR_WRITE_FAULT;
                    remaining.remove_prefix(written);
                }
                return ERROR_SUCCESS;
            }
        };

        void CALLBACK Drain(PTP_CALLBACK_INSTANCE, void* context) noexcept
        {
            auto& state = *static_cast<Writer*>(context);
            std::array<wchar_t, MessageCapacity> text{};
            LineBuffer buffer;
            for (;;)
            {
                AcquireSRWLockExclusive(&QueueGate);
                if (!state.Count)
                {
                    state.Running = false;
                    ReleaseSRWLockExclusive(&QueueGate);
                    return;
                }
                auto item = state.Pop(text.data());
                ReleaseSRWLockExclusive(&QueueGate);

                auto& target = *item.Target;
                DWORD error = target.Error.load();
                if (!error && target.File == INVALID_HANDLE_VALUE) error = OpenFile(target, false);
                if (!error)
                {
                    try { error = buffer.Write(target.File, item, {text.data(), item.Length}); }
                    catch (...) { error = ERROR_NOT_ENOUGH_MEMORY; }
                }
                if (error)
                {
                    target.Error.store(error);
                    Drop(target);
                }
                AcquireSRWLockExclusive(&QueueGate);
                if (target.Pending.fetch_sub(1) == 1) SetEvent(target.Idle);
                ReleaseSRWLockExclusive(&QueueGate);
            }
        }
    }

    std::shared_ptr<FileOutput> OpenFileOutput(const wchar_t* path, bool reset)
    {
        auto target = std::make_shared<FileOutput>();
        AcquireSRWLockExclusive(&QueueGate);
        if (!State) State = new (std::nothrow) Writer;
        const bool ready = State != nullptr;
        ReleaseSRWLockExclusive(&QueueGate);
        if (!ready) target->Error.store(ERROR_NOT_ENOUGH_MEMORY);
        else if (!(target->Idle = CreateEventW(nullptr, TRUE, TRUE, nullptr)))
            target->Error.store(LastErrorOr(ERROR_NOT_ENOUGH_MEMORY));
        else
        {
            target->Path = path;
            if (reset && !DeleteFileW(path) && GetLastError() != ERROR_FILE_NOT_FOUND)
                target->Error.store(OpenFile(*target, true));
        }
        return target;
    }

    bool QueueFile(const std::shared_ptr<FileOutput>& target, const Record& record) noexcept
    {
        AcquireSRWLockExclusive(&QueueGate);
        struct Unlock { ~Unlock() { ReleaseSRWLockExclusive(&QueueGate); } } unlock;
        if (target->Error.load() || !State || !State->Push(target, record))
        {
            Drop(*target);
            return false;
        }
        if (!target->Pending.fetch_add(1)) ResetEvent(target->Idle);
        return !std::exchange(State->Running, true);
    }

    void ScheduleWriter() noexcept
    {
        if (TrySubmitThreadpoolCallback(&Drain, State, nullptr)) return;
        const DWORD error = LastErrorOr(ERROR_NOT_ENOUGH_MEMORY);
        AcquireSRWLockExclusive(&QueueGate);
        while (State->Count)
        {
            auto item = State->Pop(nullptr);
            auto& target = *item.Target;
            target.Error.store(error);
            Drop(target);
            if (target.Pending.fetch_sub(1) == 1) SetEvent(target.Idle);
        }
        State->Running = false;
        ReleaseSRWLockExclusive(&QueueGate);
    }

    void DescribeFile(const FileOutput& target, LogStatus& status) noexcept
    {
        status.FileError = target.Error.load();
        status.Mode = status.FileError ? LogMode::FileError : LogMode::File;
        status.Pending = target.Pending.load();
        status.FileDrops = target.Lost.load();
    }

    Status FlushFileOutput(FileOutput& target) noexcept
    {
        if (target.Pending.load() && WaitForSingleObject(target.Idle, 1000) != WAIT_OBJECT_0)
            return Status::DrainTimeout;
        return target.Error.load() ? Status::FileFailure : Status::Success;
    }

    Status FinishFile(FileOutput& target) noexcept
    {
        const auto result = FlushFileOutput(target);
        if (result == Status::DrainTimeout) return result;
        if (target.File != INVALID_HANDLE_VALUE) CloseHandle(std::exchange(target.File, INVALID_HANDLE_VALUE));
        return result == Status::Success && !target.Lost.load() ? Status::Success : Status::FileFailure;
    }

    std::uint64_t WINAPI FileDrops() noexcept { return Drops.load(std::memory_order_relaxed); }
}