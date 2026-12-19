#pragma once

#include "EventAbi.hpp"

#include <array>
#include <atomic>
#include <cstddef>
#include <cstdint>
#include <windows.h>

namespace CEventGenerator
{
    class EventQueue final
    {
    public:
        static EventQueue& Instance() noexcept;

        EventQueue(const EventQueue&) = delete;
        EventQueue& operator=(const EventQueue&) = delete;

        [[nodiscard]] HANDLE SignalHandle() noexcept;
        [[nodiscard]] bool TryPush(const EventRecord& record) noexcept;
        [[nodiscard]] bool TryPop(EventRecord& record) noexcept;
        [[nodiscard]] std::uint64_t PendingCount() const noexcept;
        [[nodiscard]] std::uint64_t DroppedCount() const noexcept;
        [[nodiscard]] std::uint64_t DequeuedCount() const noexcept;

    private:
        static constexpr std::size_t MaximumPendingRecords = 8192;

        EventQueue() = default;
        static EventQueue _instance;

        std::atomic<HANDLE> _signal{};
        std::atomic_flag _writeGate{};
        std::atomic_flag _readGate{};
        std::array<EventRecord, MaximumPendingRecords> _records{};
        std::atomic<std::uint64_t> _head{};
        std::atomic<std::uint64_t> _tail{};
        std::atomic<std::uint64_t> _dropped{};
        std::atomic<std::uint64_t> _dequeued{};
    };
}