#include "Configuration.hpp"
#include "EventAbi.hpp"
#include "EventHook.hpp"
#include "../../CoreCLRHostLoader/Source/CoreCLRHostLoader.hpp"
#include <atomic>
#include <algorithm>
#include <cstdarg>
#include <cstdio>
#include <string>
#include <string_view>
#include <mutex>
#include <array>

namespace
{
    std::atomic<HMODULE> Module{};
    std::atomic<bool> ShuttingDown{};
    std::atomic<bool> Entered{};
    std::atomic<const CoreCLRHostLoader::HostServices*> Services{};
    std::atomic<std::uint64_t> Sink{};
    std::once_flag DiagnosticInitialization;
    std::atomic<bool> DiagnosticFileEnabled{};
    std::atomic<bool> DiagnosticActive{};
    std::atomic<std::uint32_t> DiagnosticState{};
    std::atomic_flag DiagnosticQueued{};
    std::atomic_flag HookFailureReported{};
    std::atomic_flag FallbackStarted{};
    std::atomic_flag FallbackReady{};
    std::atomic_flag CompatibilityQueued{};
    SRWLOCK HiddenGate = SRWLOCK_INIT;
    std::array<wchar_t, 16384> HiddenEvidence{};
    std::size_t HiddenLength{};
    HANDLE DiagnosticCompletion{};
    std::once_flag DiagnosticCompletionInit;

    HANDLE CompletionSignal() noexcept
    {
        try { std::call_once(DiagnosticCompletionInit, [] { DiagnosticCompletion = CreateEventW(nullptr, TRUE, FALSE, nullptr); }); }
        catch (...) { }
        return DiagnosticCompletion;
    }
}

namespace CEventGenerator::Configuration
{
    bool HostAvailable() noexcept
    {
        const auto services = Services.load(std::memory_order_acquire);
        return !ShuttingDown.load(std::memory_order_acquire) && services && services->IsAvailable();
    }

    bool LogEnabled() noexcept
    {
        return DiagnosticActive.load(std::memory_order_acquire) && HostAvailable();
    }

    static void Initialize(const CoreCLRHostLoader::HostServices* services) noexcept
    {
        using namespace CoreCLRHostLoader;
        if (!services || !services->IsAvailable() || ShuttingDown.load(std::memory_order_acquire)) return;
        try
        {
            std::call_once(DiagnosticInitialization, [services]
            {
                Services.store(services, std::memory_order_release);
                LogRequest request{};
                request.Source = L"CEventGenerator";
                if (services->OpenLog(&request) == IniStatus::Success && request.Result == LogResult::Success)
                {
                    Sink.store(request.Sink, std::memory_order_release);
                    static_cast<void>(CoreCLRHostLoader::SetLogMirror(request.Sink));
                    LogStatus status{};
                    auto queried = services->GetLogStatus(request.Sink, &status);
                    for (unsigned attempt = 0; queried == LogResult::Busy && attempt < 4; ++attempt)
                    {
                        SwitchToThread();
                        queried = services->GetLogStatus(request.Sink, &status);
                    }
                    DiagnosticFileEnabled.store(queried == LogResult::Success &&
                        status.Mode == LogMode::File, std::memory_order_release);
                    if (ShuttingDown.load(std::memory_order_acquire))
                        if (auto sink = Sink.exchange(0, std::memory_order_acq_rel))
                            services->CloseLog(sink);
                }
            });
        }
        catch (...) { }
    }

    void ReportFallbackStarted() noexcept
    {
        if (HostAvailable() && !FallbackStarted.test_and_set(std::memory_order_acq_rel))
            static_cast<void>(CoreCLRHostLoader::PostUserNotification(
                CoreCLRHostLoader::UserNotificationColor::Green,
                L"Direct game event compatibility failed. Using fallback methods..."));
    }

    void ReportFallbackReady() noexcept
    {
        if (HostAvailable() && !FallbackReady.test_and_set(std::memory_order_acq_rel))
            static_cast<void>(CoreCLRHostLoader::PostUserNotification(
                CoreCLRHostLoader::UserNotificationColor::Green,
                L"Events are ready via fallback methods. CEventGenerator or LowLevelEvents rebuild suggested."));
    }

    void ReportCompatibility(bool ready, bool fallback) noexcept
    {
        if (ready && !fallback && HostAvailable())
            static_cast<void>(CoreCLRHostLoader::PostUserNotification(
                CoreCLRHostLoader::UserNotificationColor::Green,
                L"Memory compatibility verified. CEventGenerator is ready for hook activation."));
    }

    void ReportHookNotFound() noexcept
    {
        using namespace CoreCLRHostLoader;
        if (!HostAvailable() || HookFailureReported.test_and_set(std::memory_order_acq_rel)) return;
        const bool enabled = DiagnosticFileEnabled.load(std::memory_order_acquire);
        DiagnosticActive.store(enabled, std::memory_order_release);
        DiagnosticState.store(enabled ? 1u : 0u, std::memory_order_release);
        const std::wstring_view message = enabled
            ? L"HookNotFound: CEventGenerator could not resolve verified hooks. Diagnostic logging enabled."
            : L"[Fatal] CEventGenerator: HookNotFound. Diagnostic logging unavailable or disabled. Hooks will remain inactive.";
        static_cast<void>(PostUserNotification(enabled ? UserNotificationColor::Yellow :
            UserNotificationColor::Red, message));
        if (enabled)
        {
            const auto services = Services.load(std::memory_order_acquire);
            const auto sink = Sink.load(std::memory_order_acquire);
            if (services && sink)
                services->PublishLog(sink, LogLevel::Information, message.data(),
                    static_cast<std::uint32_t>(message.size()), nullptr);
        }
    }

    void ResetHiddenEvidence() noexcept
    {
        AcquireSRWLockExclusive(&HiddenGate);
        HiddenLength = 0;
        HiddenEvidence[0] = 0;
        ReleaseSRWLockExclusive(&HiddenGate);
    }

    void RecordHiddenEvidence(const char* format, ...) noexcept
    {
        char buffer[1024]{};
        va_list args;
        va_start(args, format);
        const int count = std::vsnprintf(buffer, sizeof(buffer), format, args);
        va_end(args);
        if (count <= 0) return;
        AcquireSRWLockExclusive(&HiddenGate);
        const auto length = (std::min)(static_cast<std::size_t>(count), sizeof(buffer) - 1);
        if (HiddenLength + length + 2 < HiddenEvidence.size())
        {
            for (std::size_t i = 0; i < length; ++i)
                HiddenEvidence[HiddenLength++] = static_cast<unsigned char>(buffer[i]);
            HiddenEvidence[HiddenLength++] = L'\n';
            HiddenEvidence[HiddenLength] = 0;
        }
        else
        {
            constexpr std::wstring_view truncated = L"Additional evidence exceeded the bounded report.\n";
            if (HiddenLength + truncated.size() < HiddenEvidence.size())
            {
                std::ranges::copy(truncated, HiddenEvidence.begin() + HiddenLength);
                HiddenLength += truncated.size();
                HiddenEvidence[HiddenLength] = 0;
            }
        }
        ReleaseSRWLockExclusive(&HiddenGate);
    }

    struct DiagnosticWriter
    {
        std::string Pending;
        void Flush() noexcept
        {
            if (Pending.empty()) return;
            try
            {
                const auto sink = Sink.load(std::memory_order_acquire);
                const auto services = Services.load(std::memory_order_acquire);
                if (sink && services)
                {
                    std::wstring wide;
                    wide.reserve(Pending.size());
                    for (unsigned char value : Pending)
                        wide.push_back(value);
                    services->PublishLog(sink, CoreCLRHostLoader::LogLevel::Information,
                        wide.data(), static_cast<std::uint32_t>(wide.size()), nullptr);
                }
            }
            catch (...) { }
            Pending.clear();
        }
        ~DiagnosticWriter() { Flush(); }
    };
    DiagnosticWriter* OpenDiagnostic() noexcept
    {
        if (!LogEnabled()) return nullptr;
        try
        {
            return new DiagnosticWriter{};
        }
        catch (...)
        {
            return nullptr;
        }
    }
    int DiagnosticPrint(DiagnosticWriter* writer, const char* format, ...) noexcept
    {
        if (!writer || !format || !LogEnabled()) return 0;
        char buffer[8192]{};
        va_list arguments;
        va_start(arguments, format);
        int count = std::vsnprintf(buffer, sizeof(buffer), format, arguments);
        va_end(arguments);
        if (count < 0) return count;
        try
        {
            const auto size = (std::min)(static_cast<std::size_t>(count), sizeof(buffer) - 1);
            for (std::size_t i = 0; i < size; ++i)
            {
                if (buffer[i] == '\n') writer->Flush();
                else if (buffer[i] != '\r') writer->Pending.push_back(buffer[i]);
                if (writer->Pending.size() >= 8192) writer->Flush();
            }
        }
        catch (...) { return -1; }
        return count;
    }
    int CloseDiagnostic(DiagnosticWriter* writer) noexcept { delete writer; return 0; }
}

extern "C" __declspec(dllexport) std::uint32_t CEG_ActivateV1() noexcept;

namespace
{
    void CALLBACK DiagnosticWork(PTP_CALLBACK_INSTANCE, void*) noexcept
    {
        using namespace CEventGenerator;
        using namespace CoreCLRHostLoader;
        auto nextCapture = GetTickCount64();
        bool capturing = false;
        while (Configuration::LogEnabled())
        {
            if (!capturing)
            {
                if (GetTickCount64() < nextCapture) { Sleep(50); continue; }
                Configuration::ResetHiddenEvidence();
                ResetEventDiagnosticsCapture();
                nextCapture = GetTickCount64() + 10000u;
                capturing = true;
            }
            const auto result = AdvanceEventDiagnostics();
            if (result == 3u)
            {
                const auto services = Services.load(std::memory_order_acquire);
                const auto sink = Sink.load(std::memory_order_acquire);
                constexpr std::wstring_view unresolved = L"Event edition capture finished without corroborated hidden candidates. Retrying on the next ten-second capture.";
                if (services && sink) services->PublishLog(sink, LogLevel::Information,
                    unresolved.data(), static_cast<std::uint32_t>(unresolved.size()), nullptr);
                capturing = false;
                continue;
            }
            if (result == 2u)
            {
                const auto services = Services.load(std::memory_order_acquire);
                const auto sink = Sink.load(std::memory_order_acquire);
                constexpr std::wstring_view found =
                    L"Event edition scan has found hidden results. Suggested rebuild CEventGenerator or LowLevelEvents to apply changes.";
                bool saved = false;
                if (services && sink)
                {
                    const bool drained = FlushLog(sink) == LogResult::Success;
                    std::array<wchar_t, HiddenEvidence.size()> evidence{};
                    std::size_t length{};
                    AcquireSRWLockShared(&HiddenGate);
                    length = HiddenLength;
                    std::copy_n(HiddenEvidence.data(), length, evidence.data());
                    ReleaseSRWLockShared(&HiddenGate);
                    bool published = length != 0;
                    std::wstring_view report(evidence.data(), length);
                    while (!report.empty())
                    {
                        const auto end = report.find(L'\n');
                        const auto line = report.substr(0, end);
                        if (!line.empty())
                            published &= services->PublishLog(sink, LogLevel::Information, line.data(),
                                static_cast<std::uint32_t>(line.size()), nullptr) == LogResult::Success;
                        if (end == std::wstring_view::npos) break;
                        report.remove_prefix(end + 1);
                    }
                    published &= services->PublishLog(sink, LogLevel::Information, found.data(),
                        static_cast<std::uint32_t>(found.size()), nullptr) == LogResult::Success;
                    if (auto closing = Sink.exchange(0, std::memory_order_acq_rel); closing)
                        saved = services->CloseLog(closing) == LogResult::Success && published && drained;
                }
                DiagnosticActive.store(false, std::memory_order_release);
                DiagnosticState.store(result, std::memory_order_release);
                if (auto signal = CompletionSignal()) SetEvent(signal);
                if (Configuration::HostAvailable())
                {
                    static_cast<void>(PostUserNotification(UserNotificationColor::Blue, found));
                    if (!saved) static_cast<void>(PostUserNotification(UserNotificationColor::Yellow,
                        L"CEventGenerator found hidden evidence but its diagnostic log could not be confirmed."));
                }
                return;
            }
            if (result == 0u) return;
            Sleep(1);
        }
    }

    void ScheduleDiagnostics() noexcept
    {
        if (!CEventGenerator::Configuration::LogEnabled() ||
            DiagnosticQueued.test_and_set(std::memory_order_acq_rel)) return;
        if (!TrySubmitThreadpoolCallback(&DiagnosticWork, nullptr, nullptr))
            DiagnosticQueued.clear(std::memory_order_release);
    }

    void CALLBACK CompatibilityWork(PTP_CALLBACK_INSTANCE, void*) noexcept
    {
        const auto status = CEventGenerator::CheckEventCompatibility();
        if (status == CEventGenerator::Status::HookNotFound && CEventGenerator::Configuration::LogEnabled())
        {
            static_cast<void>(CEG_ActivateV1());
            ScheduleDiagnostics();
        }
    }
}

extern "C" __declspec(dllexport) void WINAPI CCHL_OnHostReady() noexcept
{
    if (!Module.load(std::memory_order_acquire) || ShuttingDown.load(std::memory_order_acquire)) return;
    CEventGenerator::Configuration::Initialize(CoreCLRHostLoader::GetServices());
    if (!CEventGenerator::Configuration::HostAvailable() ||
        CompatibilityQueued.test_and_set(std::memory_order_acq_rel)) return;
    HMODULE pinned{};
    if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_PIN,
            reinterpret_cast<LPCWSTR>(&CompatibilityWork), &pinned) ||
        !TrySubmitThreadpoolCallback(&CompatibilityWork, nullptr, nullptr))
        CompatibilityQueued.clear(std::memory_order_release);
}

extern "C" __declspec(dllexport) void WINAPI CCHL_OnHostStopping() noexcept
{
    ShuttingDown.store(true, std::memory_order_release);
    if (auto signal = CompletionSignal()) SetEvent(signal);
    CEventGenerator::RequestEventHookShutdown();
    CEventGenerator::ReleaseCompatibilitySnapshot();
    const auto services = Services.load(std::memory_order_acquire);
    const auto sink = Sink.exchange(0, std::memory_order_acq_rel);
    if (sink && services) services->CloseLog(sink);
}

extern "C" __declspec(dllexport) std::uint32_t CEG_GetDiagnosticMode() noexcept
{
    return CEventGenerator::Configuration::LogEnabled() ? 1u : 0u;
}

extern "C" __declspec(dllexport) std::uint32_t CEG_GetDiagnosticScanState() noexcept
{
    return DiagnosticState.load(std::memory_order_acquire);
}

extern "C" __declspec(dllexport) HANDLE CEG_GetDiagnosticCompletionSignal() noexcept
{
    return CompletionSignal();
}

extern "C" __declspec(dllexport) std::uint32_t CEG_CopyHiddenEvidence(wchar_t* output, std::uint32_t capacity) noexcept
{
    if (DiagnosticState.load(std::memory_order_acquire) != 2u) return 0;
    AcquireSRWLockShared(&HiddenGate);
    const auto required = static_cast<std::uint32_t>(HiddenLength + 1);
    if (output && capacity >= required)
        std::copy_n(HiddenEvidence.data(), required, output);
    ReleaseSRWLockShared(&HiddenGate);
    return required;
}

extern "C" __declspec(dllexport) std::uint32_t CEG_GetCompatibilityStatus() noexcept
{
    return static_cast<std::uint32_t>(CEventGenerator::GetCompatibilityStatus());
}

extern "C" __declspec(dllexport) std::uint32_t CEG_ActivateV1() noexcept
{
    using namespace CEventGenerator;
    if (Entered.load(std::memory_order_acquire))
    {
        const auto status = GetStatus();
        return static_cast<std::uint32_t>(status == Status::Uninitialized ? Status::Initializing : status);
    }

    if (!Module.load(std::memory_order_acquire) || ShuttingDown.load(std::memory_order_acquire))
        return static_cast<std::uint32_t>(Status::Stopped);

    const auto services = CoreCLRHostLoader::GetServices();
    if (!services || !services->IsAvailable())
        return static_cast<std::uint32_t>(Status::Uninitialized);

    bool expected = false;
    if (!Entered.compare_exchange_strong(expected, true, std::memory_order_acq_rel))
    {
        const auto status = GetStatus();
        return static_cast<std::uint32_t>(status == Status::Uninitialized ? Status::Initializing : status);
    }

    Configuration::Initialize(services);
    const auto status = InitializeEventHooks();
    if (status == Status::HookNotFound) ScheduleDiagnostics();
    return static_cast<std::uint32_t>(status);
}

BOOL WINAPI DllMain(HMODULE module, DWORD reason, LPVOID)
{
    if (reason == DLL_PROCESS_ATTACH)
    {
        Module.store(module, std::memory_order_release);
        DisableThreadLibraryCalls(module);
    }
    else if (reason == DLL_PROCESS_DETACH)
    {
        ShuttingDown.store(true, std::memory_order_release);
        CEventGenerator::RequestEventHookShutdown();
    }
    return TRUE;
}