#include "CoreCLRHostLoader.hpp"
#include <atomic>
#include <algorithm>
#include <process.h>
#include <format>

namespace
{
    using namespace CoreCLRHostLoader;
    constexpr ULONGLONG StartupTimeout = 60'000;
    constexpr ULONGLONG FrameTimeout = 30'000;
    constexpr std::uint64_t SliceMilliseconds = 2;
    constexpr unsigned MaximumCallsPerSlice = 128;
    constexpr DWORD WatchInterval = 500;
    constexpr ULONGLONG ExitWitnessDelay = 8'000;
    enum class ExitWitness : unsigned { None, ScriptThreadExited };

    class HostSession final
    {
    public:
        explicit HostSession(HMODULE module) noexcept : _module(module) {}

        ~HostSession()
        {
            StopWatcher();
            if (_thread) CloseHandle(_thread);
            const HANDLE handles[]{_request.ReadyEvent, _request.FrameRequestedEvent, _request.FrameCompletedEvent,
                _request.StopRequestedEvent, _request.NativeRequestedEvent, _request.NativeCompletedEvent};
            for (auto handle : handles) if (handle) CloseHandle(handle);
        }

        void Release() noexcept
        {
            if (_owners.fetch_sub(1, std::memory_order_acq_rel) == 1 &&
                !_retainBridge.load(std::memory_order_acquire)) delete this;
        }

        bool Start() noexcept
        {
            HANDLE* const handles[]{&_request.ReadyEvent, &_request.FrameRequestedEvent,
                &_request.FrameCompletedEvent, &_request.StopRequestedEvent,
                &_request.NativeRequestedEvent, &_request.NativeCompletedEvent};
            for (std::size_t i = 0; i < std::size(handles); ++i)
            {
                *handles[i] = CreateEventW(nullptr, i == 0 || i == 3, FALSE, nullptr);
                if (!*handles[i]) return false;
            }
            LARGE_INTEGER frequency{};
            if (!QueryPerformanceFrequency(&frequency) || frequency.QuadPart <= 0)
                return false;
            _request.PerformanceFrequency = static_cast<std::uint64_t>(frequency.QuadPart);
            _request.Frame = &_frame;
            _request.NativeCall = &_native;
            _started = GetTickCount64();
            _heartbeat.store(_started, std::memory_order_release);
            _state.store(SessionState::Starting, std::memory_order_release);
            StartWatcher();
            _thread = reinterpret_cast<HANDLE>(_beginthreadex(nullptr, 0, &WorkerEntry, this, 0, nullptr));
            if (!_thread) return false;
            return true;
        }

        bool Advance() noexcept
        {
            const auto now = GetTickCount64();
            _heartbeat.store(now, std::memory_order_release);
            if (!CanContinue()) { Revoke(); return false; }
            SessionState state = _state.load(std::memory_order_acquire);
            if (state == SessionState::Starting)
            {
                if (GetTickCount64() - _started >= StartupTimeout)
                    return Fault(L"Managed startup deadline exceeded.");
                if (WaitForSingleObject(_request.ReadyEvent, 0) == WAIT_OBJECT_0)
                {
                    SessionState expected = SessionState::Starting;
                    if (!_state.compare_exchange_strong(expected, SessionState::Running))
                    { Revoke(); return false; }
                    state = SessionState::Running;
                    CCHL_LOG(LogLevel::Information, L"Managed brain session is ready.");
                }
            }
            if (state == SessionState::Running && !_frameInFlight)
            {
                LARGE_INTEGER counter{};
                if (!QueryPerformanceCounter(&counter)) return Fault(L"Frame clock unavailable.");
                _frame.FrameIndex = ++_frameIndex;
                _frame.PerformanceCounter = counter.QuadPart;
                _frameStarted = GetTickCount64();
                _frameInFlight = true;
                if (!SetEvent(_request.FrameRequestedEvent)) return Fault(L"Frame request failed.");
            }
            return Pump();
        }

        void Revoke() noexcept
        {
            if (_revoked.exchange(true, std::memory_order_acq_rel)) return;
            RevokeHostAuthority();
            SessionState state = _state.load(std::memory_order_acquire);
            while (state == SessionState::Running || state == SessionState::Starting)
                if (_state.compare_exchange_weak(state, SessionState::Abandoned)) break;
            SetEvent(_request.StopRequestedEvent);
        }

    private:
        void StartWatcher() noexcept
        {
            _scriptThread = OpenThread(SYNCHRONIZE, FALSE, GetCurrentThreadId());
            _watcher = CreateThreadpoolTimer(&WatchGame, this, nullptr);
            if (!_watcher) return;
            constexpr LONGLONG ticks = -static_cast<LONGLONG>(WatchInterval) * 10'000;
            ULARGE_INTEGER due{};
            due.QuadPart = static_cast<ULONGLONG>(ticks);
            FILETIME time{due.LowPart, due.HighPart};
            SetThreadpoolTimer(_watcher, &time, WatchInterval, 0);
        }

        void StopWatcher() noexcept
        {
            if (auto timer = std::exchange(_watcher, nullptr))
            {
                SetThreadpoolTimer(timer, nullptr, 0, 0);
                WaitForThreadpoolTimerCallbacks(timer, TRUE);
                CloseThreadpoolTimer(timer);
            }
            if (auto thread = std::exchange(_scriptThread, nullptr)) CloseHandle(thread);
        }

        static void CALLBACK WatchGame(PTP_CALLBACK_INSTANCE, void* parameter, PTP_TIMER) noexcept
        {
            auto& self = *static_cast<HostSession*>(parameter);
            if (self._watching.test_and_set(std::memory_order_acquire)) return;
            struct ReleaseFlag
            {
                std::atomic_flag& Flag;
                ~ReleaseFlag() { Flag.clear(std::memory_order_release); }
            } release{self._watching};

            if (self._revoked.load(std::memory_order_acquire)) return;
            if (!HostAcceptingWork())
            {
                self.Revoke();
                return;
            }

            const auto now = GetTickCount64();
            const auto heartbeat = self._heartbeat.load(std::memory_order_acquire);
            const bool stale = now >= heartbeat && now - heartbeat >= ExitWitnessDelay;
            if (stale && self._scriptThread &&
                WaitForSingleObject(self._scriptThread, 0) == WAIT_OBJECT_0)
            {
                self.RequestExit(ExitWitness::ScriptThreadExited);
                return;
            }

        }

        void RequestExit(ExitWitness witness) noexcept
        {
            ExitWitness expected = ExitWitness::None;
            if (!_exitWitness.compare_exchange_strong(expected, witness)) return;
            Revoke();
            CCHL_LOG(LogLevel::Information, L"Shutdown requested: script thread exited and heartbeat expired.");
        }

        bool CanContinue() noexcept
        {
            const SessionState state = _state.load(std::memory_order_acquire);
            return HostAcceptingWork() && !_revoked.load(std::memory_order_acquire) &&
                (state == SessionState::Starting || state == SessionState::Running) &&
                WaitForSingleObject(_thread, 0) == WAIT_TIMEOUT;
        }

        bool Fault(std::wstring_view message) noexcept
        {
            _state.store(SessionState::Faulted, std::memory_order_release);
            Revoke();
            CCHL_LOG(LogLevel::Error, message);
            return false;
        }

        bool Pump() noexcept
        {
            LARGE_INTEGER slice{};
            if (!QueryPerformanceCounter(&slice)) return Fault(L"Frame clock unavailable.");
            const auto budget = std::max<std::uint64_t>(1, _request.PerformanceFrequency * SliceMilliseconds / 1000);
            const HANDLE waits[]{_request.StopRequestedEvent, _thread,
                _request.FrameCompletedEvent, _request.NativeRequestedEvent};
            unsigned calls = 0;
            for (;;)
            {
                if (!CanContinue()) { Revoke(); return false; }
                if (_frameInFlight && GetTickCount64() - _frameStarted >= FrameTimeout)
                    return Fault(L"Managed frame deadline exceeded; native authority revoked.");
                if (_state.load(std::memory_order_acquire) == SessionState::Starting &&
                    GetTickCount64() - _started >= StartupTimeout)
                    return Fault(L"Managed startup deadline exceeded.");
                LARGE_INTEGER now{};
                if (!QueryPerformanceCounter(&now)) return Fault(L"Frame clock unavailable.");
                if (calls >= MaximumCallsPerSlice || static_cast<std::uint64_t>(now.QuadPart - slice.QuadPart) >= budget)
                    return true;
                DWORD signal = WaitForMultipleObjects(std::size(waits), waits, FALSE, 0);
                if (signal == WAIT_TIMEOUT)
                {
                    if (!_frameInFlight && (calls == 0 || _state.load(std::memory_order_acquire) != SessionState::Starting)) return true;
                    SwitchToThread();
                    continue;
                }
                if (signal == WAIT_OBJECT_0 || signal == WAIT_OBJECT_0 + 1)
                { Revoke(); return false; }
                if (signal == WAIT_OBJECT_0 + 2)
                {
                    _frameInFlight = false;
                    continue;
                }
                if (signal != WAIT_OBJECT_0 + 3) return Fault(L"Native bridge wait failed.");
                if (!CanContinue()) { Revoke(); return false; }
                if (_frameInFlight && GetTickCount64() - _frameStarted >= FrameTimeout)
                    return Fault(L"Managed frame deadline exceeded; native authority revoked.");
                if (_state.load(std::memory_order_acquire) == SessionState::Starting &&
                    GetTickCount64() - _started >= StartupTimeout)
                    return Fault(L"Managed startup deadline exceeded.");
                if (_native.Status != std::to_underlying(NativeCallStatus::Pending) ||
                    _native.RequestId == 0 || _native.RequestId <= _lastRequest)
                {
                    _native.Status = std::to_underlying(NativeCallStatus::InvalidRequest);
                }
                else
                {
                    _lastRequest = _native.RequestId;
                    ExecuteNative(_native);
                }
                ++calls;
                if (!SetEvent(_request.NativeCompletedEvent)) return Fault(L"Native completion signal failed.");
            }
        }

        bool WorkerAllowed() const noexcept
        {
            return HostAcceptingWork() && WaitForSingleObject(_request.StopRequestedEvent, 0) == WAIT_TIMEOUT;
        }

        HostResult<void> Work()
        {
            if (!WorkerAllowed()) return std::unexpected(L"Host authority was revoked.");
            auto state = InitializeHostState(_module);
            if (!state) return std::unexpected(state.error());
            if (!WorkerAllowed()) return std::unexpected(L"Host authority was revoked.");
            auto brain = DiscoverManagedBrain(*state);
            if (!brain) return std::unexpected(std::move(brain.error()));
            if (!WorkerAllowed()) return std::unexpected(L"Host authority was revoked.");
            CCHL_LOG(LogLevel::Information, L"Managed brain discovered: " + brain->Assembly.filename().wstring());
            std::error_code error;
            if (!std::filesystem::is_regular_file(brain->RuntimeConfiguration, error))
            {
                return std::unexpected(std::format(L"Managed brain runtime configuration missing or inaccessible: {}.",
                    brain->RuntimeConfiguration.wstring()));
            }
            auto cached = CacheManagedBrainSelection(*state, brain->AssemblyName);
            if (!cached) CCHL_LOG(LogLevel::Warning, cached.error());
            if (!WorkerAllowed()) return std::unexpected(L"Host authority was revoked.");
            CCHL_LOG(LogLevel::Information, state->Configuration.Channel == RuntimeChannel::Preview
                ? L"Preview .NET runtime requested; Release is the fallback."
                : L"Release .NET runtime requested; Preview is the fallback.");
            _retainBridge.store(true, std::memory_order_release);
            auto result = RunManagedBrain(state->Configuration, *brain, _request, state->Paths.Configuration);
            if (result) _retainBridge.store(false, std::memory_order_release);
            return result;
        }

        static unsigned __stdcall WorkerEntry(void* parameter) noexcept
        {
            auto& self = *static_cast<HostSession*>(parameter);
            bool succeeded = false;
            try
            {
                auto result = self.Work();
                succeeded = result.has_value();
                if (!result) CCHL_LOG(LogLevel::Error, result.error());
            }
            catch (...) { CCHL_LOG(LogLevel::Error, L"Unhandled managed host startup failure."); }
            SessionState current = self._state.load(std::memory_order_acquire);
            while (current == SessionState::Starting || current == SessionState::Running)
            {
                const SessionState next = succeeded && !self.WorkerAllowed()
                    ? SessionState::Stopped : SessionState::Faulted;
                if (self._state.compare_exchange_weak(current, next)) break;
            }
            if (current == SessionState::Abandoned)
                self._state.compare_exchange_strong(current, SessionState::Stopped);
            self.Revoke();
            CCHL_LOG(LogLevel::Information, L"Managed host worker finished; stopping native host services.");
            self.StopWatcher();
            if (self._retainBridge.load(std::memory_order_acquire))
                CCHL_LOG(LogLevel::Warning, L"Native bridge storage retained until process exit because managed completion was not confirmed.");
            ShutdownHostFiles();
            self.Release();
            return 0;
        }

        std::atomic<unsigned> _owners{2};
        HMODULE _module{};
        HANDLE _thread{};
        BrainRunRequest _request{};
        FrameMailbox _frame{};
        NativeCallMailbox _native{};
        std::atomic<SessionState> _state{SessionState::Created};
        ULONGLONG _started{}, _frameStarted{};
        std::uint64_t _frameIndex{}, _lastRequest{};
        bool _frameInFlight{};
        std::atomic<bool> _revoked{};
        std::atomic<bool> _retainBridge{};
        std::atomic<ULONGLONG> _heartbeat{};
        std::atomic<ExitWitness> _exitWitness{};
        std::atomic_flag _watching{};
        HANDLE _scriptThread{};
        PTP_TIMER _watcher{};
    };
}

namespace CoreCLRHostLoader
{
    void RunHost(HMODULE module) noexcept
    {
        static SRWLOCK gate = SRWLOCK_INIT;
        static HostSession* active{};
        static std::uint64_t generation{};
        if (!TryAcquireSRWLockExclusive(&gate)) return;
        if (!HostAcceptingWork())
        {
            ReleaseSRWLockExclusive(&gate);
            return;
        }
        if (!active)
        {
            try { active = new HostSession(module); }
            catch (...) { active = nullptr; }
            if (!active || !active->Start())
            {
                RevokeHostAuthority();
                delete active;
                active = nullptr;
                ReleaseSRWLockExclusive(&gate);
                return;
            }
        }
        const auto owner = ++generation;
        for (;;)
        {
            if (owner != generation)
            {
                ReleaseSRWLockExclusive(&gate);
                return;
            }
            if (!active->Advance())
            {
                active->Revoke();
                auto* completed = std::exchange(active, nullptr);
                ++generation;
                ReleaseSRWLockExclusive(&gate);
                completed->Release();
                return;
            }
            RenderHudOverlay();
            ReleaseSRWLockExclusive(&gate);
            YieldScript();
            if (!TryAcquireSRWLockExclusive(&gate)) return;
        }
    }
}