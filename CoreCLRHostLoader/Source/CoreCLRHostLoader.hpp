#pragma once

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <Windows.h>
#include <psapi.h>
#include "IniEngine.hpp"
#include "../../GenericFileOperations/Source/Contracts.hpp"

#include <array>
#include <atomic>
#include <cstddef>
#include <cstdint>
#include <expected>
#include <filesystem>
#include <optional>
#include <span>
#include <string>
#include <string_view>
#include <type_traits>
#include <utility>

namespace CoreCLRHostLoader
{
    inline constexpr std::wstring_view ProductName = L"CoreCLRHostLoader";

    inline constexpr std::wstring_view ManagedBrainContractId =
        L"7C8E18B7-2D11-4D1E-9C53-5E3A0A4A63A1";

    inline constexpr std::uint32_t MaximumNativeArguments = 32;
    inline constexpr std::uint32_t MaximumNativeResults = 4;

    template <typename T>
    using HostResult = std::expected<T, std::wstring>;

    using LogLevel = GenericFileOperations::Severity;
    using LogResult = GenericFileOperations::Status;
    using LogRecord = GenericFileOperations::Record;
    using GenericFileOperations::LogStatus;
    using GenericFileOperations::LogMode;

    struct LogRequest final
    {
        std::uint32_t Size = sizeof(LogRequest);
        std::uint32_t Count{};
        const wchar_t* Directory{};
        const wchar_t* Source{};
        const wchar_t* Section = L"";
        IniEntryV1* Entries{};
        std::uint64_t Sink{};
        std::uint32_t Changed{};
        LogResult Result = LogResult::Unavailable;
    };

    struct HostServices final
    {
        std::uint32_t Size = sizeof(HostServices);
        std::uint32_t Version = 1;
        std::uint32_t (WINAPI* IsAvailable)() noexcept{};
        IniStatus (WINAPI* SyncIni)(IniRequestV1*) noexcept{};
        IniStatus (WINAPI* OpenLog)(LogRequest*) noexcept{};
        LogResult (WINAPI* PublishLog)(std::uint64_t, LogLevel, const wchar_t*, std::uint32_t,
            std::uint64_t*) noexcept{};
        GenericFileOperations::ReadFn ReadLog{};
        GenericFileOperations::CloseFn CloseLog{};
        GenericFileOperations::GetLogStatusFn GetLogStatus{};
    };

    static_assert(sizeof(LogRequest) == 56);
    static_assert(sizeof(HostServices) == 64);
    static_assert(offsetof(LogRequest, Sink) == 40);
    static_assert(std::is_standard_layout_v<HostServices> && std::is_standard_layout_v<LogRequest>);

    inline HMODULE FindHostModule() noexcept
    {
        static std::atomic<HMODULE> found{};
        if (const auto known = found.load(std::memory_order_acquire)) return known;
        std::array<HMODULE, 1024> modules{};
        DWORD bytes{};
        if (!K32EnumProcessModules(GetCurrentProcess(), modules.data(), sizeof(modules), &bytes)) return nullptr;
        for (const auto module : std::span(modules).first((std::min)(modules.size(), bytes / sizeof(HMODULE))))
            if (GetProcAddress(module, "CCHL_GetServices"))
            {
                found.store(module, std::memory_order_release);
                return module;
            }
        return nullptr;
    }

    template <typename T>
    T HostExport(const char* name) noexcept
    {
        const auto module = FindHostModule();
        return module ? reinterpret_cast<T>(GetProcAddress(module, name)) : nullptr;
    }

    inline const HostServices* GetServices() noexcept
    {
        using Get = const HostServices* (WINAPI*)(std::uint32_t, std::uint32_t) noexcept;
        const auto get = HostExport<Get>("CCHL_GetServices");
        constexpr HostServices expected{};
        return get ? get(expected.Size, expected.Version) : nullptr;
    }

    enum class UserNotificationColor : std::uint32_t
    {
        Green, Blue, Purple, Yellow, Red, Orange, White
    };

    inline constexpr std::uint32_t UserNotificationCapacity = 361;

    inline bool PostUserNotification(UserNotificationColor color, std::wstring_view message) noexcept
    {
        if (message.empty() || message.size() >= UserNotificationCapacity) return false;
        using Post = std::uint32_t(WINAPI*)(std::uint32_t, const wchar_t*, std::uint32_t) noexcept;
        const auto post = HostExport<Post>("CCHL_PostUserNotification");
        return post && post(std::to_underlying(color), message.data(), static_cast<std::uint32_t>(message.size())) == 1;
    }

    inline LogResult SetLogMirror(std::uint64_t sink, bool enabled = true) noexcept
    {
        const auto set = HostExport<GenericFileOperations::SetMirrorFn>("CCHL_SetLogMirror");
        return set ? set(sink, enabled ? 1u : 0u) : LogResult::Unavailable;
    }

    inline LogResult FlushLog(std::uint64_t sink) noexcept
    {
        const auto flush = HostExport<GenericFileOperations::FlushFn>("CCHL_FlushFileLog");
        return flush ? flush(sink) : LogResult::Unavailable;
    }

    class ToolLog final
    {
    public:
        ToolLog() noexcept = default;
        ToolLog(const ToolLog&) = delete;
        ToolLog& operator=(const ToolLog&) = delete;
        ~ToolLog() { Close(); }

        IniStatus Open(const wchar_t* source) noexcept
        {
            LogRequest request{};
            request.Source = source;
            return Open(request);
        }
        IniStatus Open(LogRequest& request) noexcept
        {
            if (_sink) return IniStatus::Busy;
            _services = GetServices();
            if (!_services) return IniStatus::Unavailable;
            const auto status = _services->OpenLog(&request);
            if (status == IniStatus::Success) _sink = request.Sink;
            return status;
        }
        bool Available() const noexcept { return _sink && _services->IsAvailable(); }
        LogResult Write(LogLevel level, std::wstring_view text) const noexcept
        {
            if (!Available()) return LogResult::Unavailable;
            if (text.size() > UINT32_MAX) return LogResult::CapacityExceeded;
            return _services->PublishLog(_sink, level, text.data(), static_cast<std::uint32_t>(text.size()), nullptr);
        }
        template<typename Factory>
        LogResult WriteLazy(LogLevel level, Factory&& message) const noexcept
        {
            if (!Available()) return LogResult::Unavailable;
            try { return Write(level, std::forward<Factory>(message)()); }
            catch (...) { return LogResult::Unavailable; }
        }
        LogResult Mirror(bool enabled = true) const noexcept
        { return Available() ? SetLogMirror(_sink, enabled) : LogResult::Unavailable; }
        LogResult Query(LogStatus& value) const noexcept
        {
            return Available() ? _services->GetLogStatus(_sink, &value) : LogResult::Unavailable;
        }
        LogResult Close() noexcept
        {
            return _sink ? _services->CloseLog(std::exchange(_sink, 0)) : LogResult::Success;
        }

    private:
        const HostServices* _services{};
        std::uint64_t _sink{};
    };

    enum class SessionState : std::uint32_t
    {
        Created,
        Starting,
        Running,
        Stopping,
        Stopped,
        Faulted,
        Abandoned
    };

    enum class HostCapability : std::uint64_t
    {
        FrameBridge = 1ull << 0,
        NativeBridge = 1ull << 1,
        CooperativeShutdown = 1ull << 2,
        GameThreadFunctionBridge = 1ull << 3,
        GameThreadGuardedFunctionBridge = 1ull << 4,
        GameThreadReferenceBridge = 1ull << 5
    };

    [[nodiscard]]
    constexpr HostCapability operator|(
        HostCapability left,
        HostCapability right) noexcept
    {
        return static_cast<HostCapability>(
            std::to_underlying(left) |
            std::to_underlying(right));
    }

    enum class NativeCallStatus : std::int32_t
    {
        Pending = -1,
        Success = 0,
        InvalidRequest = 1,
        TooManyArguments = 2,
        TooManyResults = 3,
        NativeReturnedNull = 4,
        SessionStopping = 5,
        FunctionFault = 6,
        GuardRejected = 7
    };

    enum class HostCallOperation : std::uint16_t
    {
        ScriptNative = 0,
        Int32FunctionOnePointer = 1,
        Int32FunctionOneGuardedObjectPointer = 2,
        BindNativeResult = 3,
        ResolveBoundNative = 4
    };

    struct HostPaths final
    {
        std::filesystem::path Module;
        std::filesystem::path Directory;
        std::filesystem::path Configuration;
    };

    enum class RuntimeChannel : std::uint8_t
    {
        Release,
        Preview
    };

    struct HostConfiguration final
    {
        RuntimeChannel Channel = RuntimeChannel::Release;
        std::wstring BrainAssembly;
        std::wstring BrainAssemblySetting;
        bool LogEnabled = true;
    };

    struct HostState final
    {
        HostPaths Paths;
        HostConfiguration Configuration;
    };

    struct ManagedBrain final
    {
        std::filesystem::path Assembly;
        std::filesystem::path RuntimeConfiguration;
        std::wstring AssemblyName;
        std::wstring EntryType;
        std::wstring EntryMethod;
    };

#pragma pack(push, 8)
    struct FrameMailbox final
    {
        std::uint32_t Size = sizeof(FrameMailbox);
        std::uint32_t Reserved = 0;
        std::uint64_t FrameIndex = 0;
        std::int64_t PerformanceCounter = 0;
    };

    struct NativeCallMailbox final
    {
        std::uint32_t Size = sizeof(NativeCallMailbox);
        std::uint16_t ArgumentCount = 0;
        HostCallOperation Operation = HostCallOperation::ScriptNative;
        std::uint32_t RequestedResultCount = 0;
        std::int32_t Status = std::to_underlying(NativeCallStatus::Pending);
        std::uint64_t RequestId = 0;
        std::uint64_t Target = 0;
        std::array<std::uint64_t, MaximumNativeArguments> Arguments{};
        std::array<std::uint64_t, MaximumNativeResults> Results{};
    };

    struct BrainRunRequest final
    {
        std::uint32_t Size = sizeof(BrainRunRequest);
        std::uint64_t Capabilities = std::to_underlying(
            HostCapability::FrameBridge |
            HostCapability::NativeBridge |
            HostCapability::CooperativeShutdown |
            HostCapability::GameThreadFunctionBridge |
            HostCapability::GameThreadGuardedFunctionBridge |
            HostCapability::GameThreadReferenceBridge);
        HANDLE ReadyEvent = nullptr;
        HANDLE FrameRequestedEvent = nullptr;
        HANDLE FrameCompletedEvent = nullptr;
        HANDLE StopRequestedEvent = nullptr;
        FrameMailbox* Frame = nullptr;
        NativeCallMailbox* NativeCall = nullptr;
        std::uint64_t PerformanceFrequency = 0;
    };
#pragma pack(pop)

    static_assert(sizeof(FrameMailbox) == 24);
    static_assert(alignof(FrameMailbox) == 8);
    static_assert(sizeof(NativeCallMailbox) == 320);
    static_assert(alignof(NativeCallMailbox) == 8);
    static_assert(offsetof(NativeCallMailbox, ArgumentCount) == 4);
    static_assert(offsetof(NativeCallMailbox, Operation) == 6);
    static_assert(offsetof(NativeCallMailbox, RequestedResultCount) == 8);
    static_assert(offsetof(NativeCallMailbox, Status) == 12);
    static_assert(offsetof(NativeCallMailbox, RequestId) == 16);
    static_assert(offsetof(NativeCallMailbox, Target) == 24);
    static_assert(offsetof(NativeCallMailbox, Arguments) == 32);
    static_assert(offsetof(NativeCallMailbox, Results) == 288);
    static_assert(sizeof(BrainRunRequest) == 72);
    static_assert(alignof(BrainRunRequest) == 8);
    static_assert(offsetof(BrainRunRequest, Capabilities) == 8);
    static_assert(offsetof(BrainRunRequest, Frame) == 48);
    static_assert(offsetof(BrainRunRequest, NativeCall) == 56);
    static_assert(offsetof(BrainRunRequest, PerformanceFrequency) == 64);

    [[nodiscard]] std::optional<std::wstring> DecodeUtf8(std::string_view bytes);

    [[nodiscard]]
    HostResult<HostState> InitializeHostState(HMODULE module) noexcept;

    bool ServicesReady() noexcept;
    void ShutdownHostFiles() noexcept;
    const HostServices& ServiceTable() noexcept;

    [[nodiscard]]
    HostResult<bool> CacheManagedBrainSelection(
        HostState& state,
        std::wstring_view assemblyName) noexcept;

    [[nodiscard]]
    HostResult<bool> CacheRuntimeChannelSelection(
        const std::filesystem::path& configurationPath,
        RuntimeChannel expected,
        RuntimeChannel channel) noexcept;

    bool LoggingAvailable() noexcept;
    void SubmitLog(LogLevel level, std::wstring_view message) noexcept;
    bool HostAcceptingWork() noexcept;
    void RevokeHostAuthority() noexcept;
    void RunHost(HMODULE module) noexcept;
    void RegisterScript(HMODULE module, void (*entry)());
    void UnregisterScript(HMODULE module);
    void YieldScript();
    void RenderHudOverlay() noexcept;
    void ExecuteNative(NativeCallMailbox& request) noexcept;

#define CCHL_LOG(level, message) do { if (::CoreCLRHostLoader::LoggingAvailable()) { try { ::CoreCLRHostLoader::SubmitLog((level), (message)); } catch (...) {} } } while (false)

    [[nodiscard]]
    HostResult<ManagedBrain> DiscoverManagedBrain(
        const HostState& state) noexcept;

    [[nodiscard]]
    HostResult<void> RunManagedBrain(
        const HostConfiguration& configuration,
        const ManagedBrain& brain,
        const BrainRunRequest& request,
        const std::filesystem::path& configurationPath) noexcept;
}