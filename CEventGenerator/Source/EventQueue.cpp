#include "EventQueue.hpp"

namespace CEventGenerator
{
    namespace
    {
        class TryGate final
        {
        public:
            explicit TryGate(std::atomic_flag& gate) noexcept
                : _gate(gate), _owned(!gate.test_and_set(std::memory_order_acquire)) {}
            TryGate(const TryGate&) = delete;
            TryGate& operator=(const TryGate&) = delete;
            ~TryGate()
            {
                if (_owned) _gate.clear(std::memory_order_release);
            }
            [[nodiscard]] explicit operator bool() const noexcept { return _owned; }
        private:
            std::atomic_flag& _gate;
            bool _owned;
        };
    }

    EventQueue EventQueue::_instance{};

    EventQueue& EventQueue::Instance() noexcept
    {
        return _instance;
    }

    HANDLE EventQueue::SignalHandle() noexcept
    {
        HANDLE signal = _signal.load();
        if (signal) return signal;
        HANDLE created = CreateEventW(nullptr, FALSE, FALSE, nullptr);
        if (!created) return nullptr;
        if (!_signal.compare_exchange_strong(signal, created))
        { CloseHandle(created); return signal; }
        if (PendingCount() != 0) SetEvent(created);
        return created;
    }

    bool EventQueue::TryPush(const EventRecord& record) noexcept
    {
        std::uint64_t tail;
        {
            const TryGate lock(_writeGate);
            if (!lock)
            {
                _dropped.fetch_add(1, std::memory_order_relaxed);
                return false;
            }
            tail = _tail.load();
            const auto head = _head.load();
            if (tail - head >= MaximumPendingRecords)
            {
                _dropped.fetch_add(1, std::memory_order_relaxed);
                return false;
            }
            _records[tail % MaximumPendingRecords] = record;
            _tail.store(tail + 1);
        }
        if (_head.load() == tail)
            if (HANDLE signal = _signal.load()) SetEvent(signal);
        return true;
    }

    bool EventQueue::TryPop(EventRecord& record) noexcept
    {
        const TryGate lock(_readGate);
        if (!lock) return false;
        const auto head = _head.load();
        if (head == _tail.load()) return false;
        record = _records[head % MaximumPendingRecords];
        _head.store(head + 1);
        _dequeued.fetch_add(1, std::memory_order_relaxed);
        return true;
    }

    std::uint64_t EventQueue::PendingCount() const noexcept
    {
        const auto head = _head.load();
        const auto tail = _tail.load();
        const auto pending = tail - head;
        return pending > MaximumPendingRecords ? MaximumPendingRecords : pending;
    }

    std::uint64_t EventQueue::DroppedCount() const noexcept
    {
        return _dropped.load(std::memory_order_relaxed);
    }

    std::uint64_t EventQueue::DequeuedCount() const noexcept
    {
        return _dequeued.load(std::memory_order_relaxed);
    }
}