#include "CoreCLRHostLoader.hpp"
#include "IniEngine.hpp"
#include "../../GenericFileOperations/Source/Client.hpp"
#include <atomic>
#include <algorithm>
#include <format>
#include <span>
#include <vector>

namespace CoreCLRHostLoader
{
    namespace
    {
        GenericFileOperations::Client Logger;
        HMODULE HostModule{};
        std::atomic<std::uint64_t> LogSink{};
        std::atomic<bool> GfoPresent{};
        std::atomic<bool> Ready{};

        constexpr const wchar_t* Channels[]{L"Release", L"Preview"};
        constexpr const wchar_t* Booleans[]{L"true", L"false"};

        std::uint32_t WINAPI ValidateAssembly(const wchar_t* text) noexcept
        {
            std::wstring_view value(text);
            if (value.empty()) return 1;
            if (value.size() >= 4 && CompareStringOrdinal(value.data() + value.size() - 4, 4, L".dll", 4, TRUE) == CSTR_EQUAL)
                value.remove_suffix(4);
            if (value.empty() || value == L"." || value == L".." || value.size() > 240 || value.back() == L' ' || value.back() == L'.') return 0;
            return value.find_first_of(L"<>:\"/\\|?*") == std::wstring_view::npos &&
                std::ranges::none_of(value, [](wchar_t ch) { return ch < 32; });
        }

        HostResult<std::filesystem::path> ModulePath(HMODULE module)
        {
            std::wstring buffer(512, L'\0');
            while (buffer.size() <= 32768)
            {
                const DWORD size = GetModuleFileNameW(module, buffer.data(), static_cast<DWORD>(buffer.size()));
                if (!size) return std::unexpected(L"Host module path unavailable.");
                if (size < buffer.size()) { buffer.resize(size); return std::filesystem::path(std::move(buffer)); }
                if (buffer.size() == 32768) break;
                buffer.resize(std::min<std::size_t>(buffer.size() * 2, 32768));
            }
            return std::unexpected(L"Host module path is too long.");
        }

        void NotifyNativeTools(const std::filesystem::path& directory, const char* callback, bool requireReady) noexcept
        {
            try
            {
                using HostCallback = void (WINAPI*)() noexcept;
                std::error_code error;
                for (std::filesystem::directory_iterator entry(directory, error), end;
                    !error && entry != end && (!requireReady || ServicesReady()); entry.increment(error))
                {
                    const auto& path = entry->path();
                    if (CompareStringOrdinal(path.extension().c_str(), -1, L".asi", -1, TRUE) != CSTR_EQUAL)
                        continue;
                    HMODULE module{};
                    if (!GetModuleHandleExW(0, path.c_str(), &module)) continue;
                    struct ModuleReference
                    {
                        HMODULE Value;
                        ~ModuleReference() { FreeLibrary(Value); }
                    } reference{module};
                    if (module == HostModule) continue;
                    const auto notify = reinterpret_cast<HostCallback>(GetProcAddress(module, callback));
                    if (notify) notify();
                }
            }
            catch (...) { }
        }

        IniStatus SyncSettings(const std::filesystem::path& path, IniEntryV1* entries, std::uint32_t count,
            const wchar_t* section, bool& enabled, std::uint32_t& changed)
        {
            if (count >= MaximumIniEntries || (count && !entries) || !section) return IniStatus::InvalidSchema;
            const bool present = GfoPresent.load(std::memory_order_acquire);
            wchar_t output[8]{};
            std::vector<IniEntryV1> schema;
            schema.reserve(static_cast<std::size_t>(count) + static_cast<std::size_t>(present));
            for (const auto& item : std::span<const IniEntryV1>(entries, count))
            {
                if (!item.Key || !item.Section ||
                    (CompareStringOrdinal(item.Key, -1, L"LogEnabled", -1, TRUE) == CSTR_EQUAL &&
                    CompareStringOrdinal(item.Section, -1, section, -1, TRUE) == CSTR_EQUAL))
                    return IniStatus::InvalidSchema;
                schema.push_back(item);
            }
            if (present)
            {
                auto& flag = schema.emplace_back();
                flag.Section = section;
                flag.Key = L"LogEnabled";
                flag.DefaultValue = L"true";
                flag.Flags = IniCaseInsensitive | IniRequireRead;
                flag.Choices = Booleans;
                flag.ChoiceCount = std::size(Booleans);
                flag.Output = output;
                flag.OutputCapacity = std::size(output);
            }
            IniRequestV1 request{};
            request.Path = path.c_str();
            request.Entries = schema.data();
            request.Count = static_cast<std::uint32_t>(schema.size());
            const auto status = SyncIni(request, present ? nullptr : section);
            changed = request.Changed;
            enabled = present && std::wstring_view(output) == L"true";
            return status;
        }

        LogResult OpenSink(const std::filesystem::path& directory, const wchar_t* source,
            bool enabled, std::uint64_t& sink, bool mirror = false)
        {
            sink = 0;
            if (!HostAcceptingWork() || !GfoPresent.load(std::memory_order_acquire)) return LogResult::Unavailable;
            auto path = directory / (std::wstring(source) + L".log");
            using Flags = GenericFileOperations::OpenFlags;
            auto flags = enabled ? std::to_underlying(Flags::FileEnabled) |
                std::to_underlying(Flags::ResetFile) : std::to_underlying(Flags::MemoryOnly);
            if (mirror && Logger.MirrorAvailable()) flags |= std::to_underlying(Flags::MirrorEnabled);
            const auto result = Logger.Functions().Open(source, path.c_str(), flags, &sink);
            if (sink && !HostAcceptingWork())
            {
                Logger.Functions().Close(std::exchange(sink, 0));
                return LogResult::Unavailable;
            }
            return result;
        }

        IniStatus WINAPI OpenLog(LogRequest* request) noexcept
        {
            if (!request || request->Size != sizeof(LogRequest)) return IniStatus::InvalidSchema;
            request->Sink = 0;
            request->Changed = 0;
            request->Result = LogResult::Unavailable;
            if (!ServicesReady()) return IniStatus::Unavailable;
            try
            {
                if (!request->Source) return IniStatus::InvalidSchema;
                const std::wstring_view source(request->Source);
                if (source.empty() || source.size() >= GenericFileOperations::SourceCapacity ||
                    source.front() == L' ' || source.back() == L'.' || source.back() == L' ' ||
                    source.find_first_of(L"<>:\"/\\|?*") != std::wstring_view::npos ||
                    std::ranges::any_of(source, [](wchar_t c) { return c < 32; }))
                    return IniStatus::InvalidSchema;
                std::filesystem::path directory;
                if (request->Directory) directory = std::filesystem::path(request->Directory).lexically_normal();
                else
                {
                    const auto module = ModulePath(HostModule);
                    if (!module) return IniStatus::Unavailable;
                    directory = module->parent_path();
                }
                if (!directory.is_absolute()) return IniStatus::InvalidSchema;
                bool enabled{};
                auto path = directory / (std::wstring(source) + L".ini");
                const auto status = SyncSettings(path, request->Entries, request->Count, request->Section,
                    enabled, request->Changed);
                if (status != IniStatus::Success) return status;
                request->Result = OpenSink(directory, request->Source, enabled, request->Sink);
                return IniStatus::Success;
            }
            catch (...) { return IniStatus::Unavailable; }
        }

        LogResult Publish(std::uint64_t sink, LogLevel level, const wchar_t* message,
            std::uint32_t length, std::uint64_t* sequence) noexcept
        {
            if (sequence) *sequence = 0;
            if (!sink || !GfoPresent.load(std::memory_order_acquire)) return LogResult::Unavailable;
            if (length && !message) return LogResult::InvalidArgument;
            std::uint32_t offset = 0;
            do
            {
                auto count = std::min(length - offset, GenericFileOperations::MessageCapacity - 1);
                if (count < length - offset && IS_HIGH_SURROGATE(message[offset + count - 1]) &&
                    IS_LOW_SURROGATE(message[offset + count])) --count;
                const auto status = Logger.Functions().Publish(sink, level, message ? message + offset : nullptr,
                    count, 0, nullptr, 0, offset ? nullptr : sequence);
                if (status != LogResult::Success) return status;
                offset += count;
            } while (offset < length);
            return LogResult::Success;
        }

        void MirrorNativeDiagnostic(LogLevel level, const wchar_t* message, std::uint32_t length) noexcept
        {
            if (!message || !length || level == LogLevel::Information) return;
            try
            {
                std::wstring text = level == LogLevel::Error ? L"[Error] " : L"[Warning] ";
                auto count = std::min<std::size_t>(length, UserNotificationCapacity - 1 - text.size());
                if (count < length && count && IS_HIGH_SURROGATE(message[count - 1])) --count;
                text.append(message, count);
                static_cast<void>(PostUserNotification(level == LogLevel::Error ?
                    UserNotificationColor::Red : UserNotificationColor::Yellow, text));
            }
            catch (...) {}
        }

        LogResult WINAPI PublishLog(std::uint64_t sink, LogLevel level, const wchar_t* message,
            std::uint32_t length, std::uint64_t* sequence) noexcept
        {
            if (sequence) *sequence = 0;
            if (!ServicesReady()) return LogResult::Unavailable;
            const auto status = Publish(sink, level, message, length, sequence);
            if (status == LogResult::Success) MirrorNativeDiagnostic(level, message, length);
            return status;
        }

        LogResult WINAPI ReadLog(std::uint64_t* cursor, LogRecord* record, std::uint64_t* lost) noexcept
        {
            if (!ServicesReady() || !GfoPresent.load(std::memory_order_acquire)) return LogResult::Unavailable;
            return Logger.Functions().Read(cursor, record, lost);
        }

        LogResult WINAPI CloseLog(std::uint64_t sink) noexcept
        {
            if (!GfoPresent.load(std::memory_order_acquire)) return LogResult::Unavailable;
            return Logger.Functions().Close(sink);
        }

        LogResult WINAPI QueryLog(std::uint64_t sink, LogStatus* status) noexcept
        {
            if (!ServicesReady() || !GfoPresent.load(std::memory_order_acquire)) return LogResult::Unavailable;
            return Logger.Query(sink, status);
        }

        IniStatus WINAPI SyncRequest(IniRequestV1* request) noexcept
        {
            if (!request || request->Size != sizeof(IniRequestV1)) return IniStatus::InvalidSchema;
            if (!ServicesReady()) return IniStatus::Unavailable;
            return SyncIni(*request, GfoPresent.load(std::memory_order_acquire) ? nullptr : L"");
        }

        std::uint32_t WINAPI Available() noexcept { return ServicesReady() ? 1u : 0u; }

        HostResult<bool> Configure(const std::filesystem::path& path, HostConfiguration& configuration,
            const wchar_t* channelReplacement = nullptr, const wchar_t* brainReplacement = nullptr,
            const wchar_t* expectedChannel = nullptr, const wchar_t* expectedBrain = nullptr)
        {
            wchar_t channel[16]{}, assembly[256]{};
            IniEntryV1 entries[2]{};
            auto& runtime = entries[0];
            runtime.Flags = IniCaseInsensitive | IniRequireRead;
            runtime.Section = L"Runtime"; runtime.Key = L"Channel"; runtime.DefaultValue = L"Release";
            runtime.Choices = Channels; runtime.ChoiceCount = std::size(Channels);
            runtime.Output = channel; runtime.OutputCapacity = std::size(channel); runtime.Replacement = channelReplacement;
            runtime.ExpectedValue = expectedChannel;
            auto& brain = entries[1];
            brain.Flags = IniAllowEmpty | IniRequireRead | IniCaseInsensitive;
            brain.Section = L"Brain"; brain.Key = L"Assembly"; brain.DefaultValue = L"";
            brain.Output = assembly; brain.OutputCapacity = std::size(assembly); brain.Validator = &ValidateAssembly;
            brain.Replacement = brainReplacement; brain.ExpectedValue = expectedBrain;
            std::uint32_t changed{};
            const auto status = SyncSettings(path, entries, std::size(entries), L"Runtime", configuration.LogEnabled, changed);
            if (status != IniStatus::Success)
                return std::unexpected(std::format(L"INI synchronization failed (status {}).", std::to_underlying(status)));
            configuration.Channel = std::wstring_view(channel) == L"Preview" ? RuntimeChannel::Preview : RuntimeChannel::Release;
            configuration.BrainAssemblySetting = assembly;
            configuration.BrainAssembly = assembly;
            auto& name = configuration.BrainAssembly;
            if (name.size() >= 4 && CompareStringOrdinal(name.data() + name.size() - 4, 4, L".dll", 4, TRUE) == CSTR_EQUAL)
                name.resize(name.size() - 4);
            return changed != 0;
        }
    }

    extern "C" __declspec(dllexport) std::uint32_t WINAPI CCHL_FileLogAvailable() noexcept
    { return ServicesReady() && GfoPresent.load(std::memory_order_acquire) ? 1u : 0u; }

    extern "C" __declspec(dllexport) LogResult WINAPI CCHL_OpenFileLog(const wchar_t* source,
        const wchar_t* path, std::uint32_t flags, std::uint64_t* sink) noexcept
    {
        if (!sink) return LogResult::InvalidArgument;
        *sink = 0;
        if (!CCHL_FileLogAvailable()) return LogResult::Unavailable;
        if (!Logger.MirrorAvailable()) flags &= ~std::to_underlying(GenericFileOperations::OpenFlags::MirrorEnabled);
        return Logger.Functions().Open(source, path, flags, sink);
    }

    extern "C" __declspec(dllexport) LogResult WINAPI CCHL_PublishFileLog(std::uint64_t sink,
        LogLevel level, const wchar_t* text, std::uint32_t length, std::uint64_t* sequence) noexcept
    {
        if (!ServicesReady()) return LogResult::Unavailable;
        return Publish(sink, level, text, length, sequence);
    }

    extern "C" __declspec(dllexport) LogResult WINAPI CCHL_ReadFileLog(std::uint64_t* cursor,
        LogRecord* record, std::uint64_t* lost) noexcept
    { return ReadLog(cursor, record, lost); }

    extern "C" __declspec(dllexport) LogResult WINAPI CCHL_CloseFileLog(std::uint64_t sink) noexcept
    { return CloseLog(sink); }

    extern "C" __declspec(dllexport) LogResult WINAPI CCHL_GetFileLogStatus(std::uint64_t sink, LogStatus* status) noexcept
    { return QueryLog(sink, status); }

    extern "C" __declspec(dllexport) LogResult WINAPI CCHL_FlushFileLog(std::uint64_t sink) noexcept
    { return GfoPresent.load(std::memory_order_acquire) ? Logger.Flush(sink) : LogResult::Unavailable; }

    extern "C" __declspec(dllexport) LogResult WINAPI CCHL_SetLogMirror(std::uint64_t sink, std::uint32_t enabled) noexcept
    { return CCHL_FileLogAvailable() ? Logger.SetMirror(sink, enabled) : LogResult::Unavailable; }

    extern "C" __declspec(dllexport) LogResult WINAPI CCHL_SubscribeFileLog(HANDLE signal,
        std::uint64_t* id, std::uint64_t* cursor, std::uint32_t replay) noexcept
    { return CCHL_FileLogAvailable() ? Logger.Subscribe(signal, id, cursor, replay) : LogResult::Unavailable; }

    extern "C" __declspec(dllexport) LogResult WINAPI CCHL_UnsubscribeFileLog(std::uint64_t id) noexcept
    { return GfoPresent.load(std::memory_order_acquire) ? Logger.Unsubscribe(id) : LogResult::Unavailable; }

    std::optional<std::wstring> DecodeUtf8(std::string_view bytes)
    {
        if (bytes.empty()) return std::wstring{};
        if (!std::in_range<int>(bytes.size())) return std::nullopt;
        const auto length = static_cast<int>(bytes.size());
        std::wstring text;
        text.resize_and_overwrite(bytes.size(), [&](wchar_t* output, std::size_t) noexcept
        {
            return static_cast<std::size_t>(MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS,
                bytes.data(), length, output, length));
        });
        if (text.empty()) return std::nullopt;
        return text;
    }

    bool ServicesReady() noexcept
    {
        return Ready.load(std::memory_order_acquire) && HostAcceptingWork();
    }

    const HostServices& ServiceTable() noexcept
    {
        static constexpr HostServices services{.Size = sizeof(HostServices), .Version = 1, .IsAvailable = &Available, .SyncIni = &SyncRequest, .OpenLog = &OpenLog,
            .PublishLog = &PublishLog, .ReadLog = &ReadLog, .CloseLog = &CloseLog, .GetLogStatus = &QueryLog};
        return services;
    }

    bool LoggingAvailable() noexcept { return LogSink.load(std::memory_order_acquire) != 0; }

    void SubmitLog(LogLevel level, std::wstring_view message) noexcept
    {
        const auto sink = LogSink.load(std::memory_order_acquire);
        if (sink && message.size() <= UINT32_MAX)
        {
            const auto length = static_cast<std::uint32_t>(message.size());
            if (Publish(sink, level, message.data(), length, nullptr) == LogResult::Success)
                MirrorNativeDiagnostic(level, message.data(), length);
        }
    }

    void ShutdownHostFiles() noexcept
    {
        if (Ready.exchange(false, std::memory_order_acq_rel))
        {
            try
            {
                const auto module = ModulePath(HostModule);
                if (module) NotifyNativeTools(module->parent_path(), "CCHL_OnHostStopping", false);
            }
            catch (...) { }
        }
        CCHL_LOG(LogLevel::Information, L"Native host services stopped; closing host log.");
        const auto sink = LogSink.exchange(0, std::memory_order_acq_rel);
        if (sink) CloseLog(sink);
    }

    HostResult<HostState> InitializeHostState(HMODULE module) noexcept
    {
        try
        {
            auto location = ModulePath(module);
            if (!location) return std::unexpected(location.error());
            HostState state{};
            HostModule = module;
            state.Paths.Module = *location;
            state.Paths.Directory = location->parent_path();
            state.Paths.Configuration = state.Paths.Directory / L"CoreCLRHostLoader.ini";
            const bool connected = Logger.Connect(state.Paths.Directory);
            GfoPresent.store(connected, std::memory_order_release);
            auto configured = Configure(state.Paths.Configuration, state.Configuration);
            if (!configured) state.Configuration = {};
            if (!HostAcceptingWork()) return std::unexpected(L"Host authority was revoked.");
            std::uint64_t sink{};
            if (OpenSink(state.Paths.Directory, ProductName.data(), state.Configuration.LogEnabled, sink, true) == LogResult::Success)
                LogSink.store(sink, std::memory_order_release);
            Ready.store(true, std::memory_order_release);
            CCHL_LOG(LogLevel::Information, std::wstring(ProductName) + L" initialized.");
            if (!configured) CCHL_LOG(LogLevel::Warning, configured.error() + L" Built-in defaults are used.");
            else
            {
                if (*configured) CCHL_LOG(LogLevel::Information, L"Host configuration synchronized.");
                CCHL_LOG(LogLevel::Information, L"Configuration is ready: " + state.Paths.Configuration.wstring());
            }
            NotifyNativeTools(state.Paths.Directory, "CCHL_OnHostReady", true);
            return state;
        }
        catch (...) { return std::unexpected(L"Host file initialization failed."); }
    }

    HostResult<bool> CacheManagedBrainSelection(HostState& state, std::wstring_view assemblyName) noexcept
    {
        try
        {
            if (assemblyName.empty()) return std::unexpected(L"Invalid managed brain assembly name.");
            const std::wstring name(assemblyName);
            if (CompareStringOrdinal(state.Configuration.BrainAssembly.c_str(), -1, name.c_str(), -1, TRUE) == CSTR_EQUAL)
                return false;
            HostConfiguration current{};
            auto cached = Configure(state.Paths.Configuration, current, nullptr, name.c_str(),
                nullptr, state.Configuration.BrainAssemblySetting.c_str());
            if (cached)
            {
                state.Configuration.BrainAssembly = current.BrainAssembly;
                state.Configuration.BrainAssemblySetting = current.BrainAssemblySetting;
            }
            return cached;
        }
        catch (...) { return std::unexpected(L"Managed brain selection caching failed."); }
    }

    HostResult<bool> CacheRuntimeChannelSelection(const std::filesystem::path& path, RuntimeChannel expected, RuntimeChannel channel) noexcept
    {
        try
        {
            HostConfiguration current{};
            return Configure(path, current, channel == RuntimeChannel::Preview ? L"Preview" : L"Release", nullptr,
                expected == RuntimeChannel::Preview ? L"Preview" : L"Release");
        }
        catch (...) { return std::unexpected(L"Runtime channel caching failed."); }
    }
}