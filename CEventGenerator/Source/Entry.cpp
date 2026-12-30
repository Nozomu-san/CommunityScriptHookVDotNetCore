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
#include <charconv>
#include <filesystem>
#include <format>
#include <optional>
#include <ranges>
#include <vector>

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
    std::atomic<bool> LayoutSaved{};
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

    struct LayoutDefinition final
    {
        LayoutRole Role;
        GameEdition Edition;
        const wchar_t* PatternKey;
        const wchar_t* Pattern;
        const wchar_t* OffsetKey;
        const wchar_t* Offset;
    };

    constexpr std::array LayoutDefinitions{
        LayoutDefinition{.Role = LayoutRole::Ped, .Edition = GameEdition::Legacy,
            .PatternKey = L"PedEventPattern", .Pattern = L"\"83 BF ? ? 00 00 ? 75 ? 48 8B CF E8 ? ? ? ? 83 BF\"", .OffsetKey = L"PedEventOffset", .Offset = L"0x36"},
        LayoutDefinition{.Role = LayoutRole::Global, .Edition = GameEdition::Legacy,
            .PatternKey = L"GlobalEventPattern", .Pattern = L"\"81 BF ? ? 00 00 ? ? 00 00 75 ? 48 8B CF E8\"", .OffsetKey = L"GlobalEventOffset", .Offset = L"0x36"},
        LayoutDefinition{.Role = LayoutRole::Damage, .Edition = GameEdition::Legacy,
            .PatternKey = L"DamageEventPattern", .Pattern = L"\"21 4D D8 21 4D DC 41 8B D8\"", .OffsetKey = L"DamageEventOffset", .Offset = L"0x1F"},
        LayoutDefinition{.Role = LayoutRole::DamageProcess, .Edition = GameEdition::Legacy,
            .PatternKey = L"DamageProcessPattern", .Pattern = L"\"41 8A 40 08 84 C1\"", .OffsetKey = L"DamageProcessOffset", .Offset = L"0x56"},
        LayoutDefinition{.Role = LayoutRole::DamageProcessOlder, .Edition = GameEdition::Legacy,
            .PatternKey = L"DamageProcessOlderPattern", .Pattern = L"\"41 80 60 09 FC 24 40\"", .OffsetKey = L"DamageProcessOlderOffset", .Offset = L"0x5D"},
        LayoutDefinition{.Role = LayoutRole::Ped, .Edition = GameEdition::Enhanced,
            .PatternKey = L"PedEventPattern", .Pattern = L"\"8B 81 ? ? ? ? 85 C0 0F 8E ? ? ? ? 31 ED EB 1A 66 66 66 66 66 2E 0F 1F 84 00 ? ? ? ? 8B 86 ? ? ? ? FF C5 39 C5 7D 3C\"", .OffsetKey = L"PedEventOffset", .Offset = L"0x10"},
        LayoutDefinition{.Role = LayoutRole::Global, .Edition = GameEdition::Enhanced,
            .PatternKey = L"GlobalEventPattern", .Pattern = L"\"8B 81 ? ? ? ? 85 C0 0F 8E ? ? ? ? 31 ED EB 18 66 66 66 66 66 2E 0F 1F 84 00 ? ? ? ? 8B 86 ? ? ? ? 39 C5 7D 4B FF C5\"", .OffsetKey = L"GlobalEventOffset", .Offset = L"0x10"},
        LayoutDefinition{.Role = LayoutRole::Damage, .Edition = GameEdition::Enhanced,
            .PatternKey = L"DamageEventPattern", .Pattern = L"\"48 89 CE 44 0F B6 B4 24 ? ? ? ? 0F 57 C0 0F 29 44 24 20 C6 44 24 30 00 48 8D 7C 24 20 48 89 F9 E8 ? ? ? ? 89 6C 24 28 89 5C 24 2C\"", .OffsetKey = L"DamageEventOffset", .Offset = L"0x10"},
        LayoutDefinition{.Role = LayoutRole::EventType, .Edition = GameEdition::Enhanced,
            .PatternKey = L"EventTypePattern", .Pattern = L"\"80 BF ? ? ? ? ? 75 ? 48 8B 07 48 89 F9 48 89 DA FF 50\"", .OffsetKey = nullptr, .Offset = nullptr}};

    static auto CurrentDefinitions() noexcept
    {
        const auto edition = GetModuleHandleW(L"GTA5_Enhanced.exe") ? GameEdition::Enhanced : GameEdition::Legacy;
        return LayoutDefinitions | std::views::filter([edition](const LayoutDefinition& item) { return item.Edition == edition; });
    }

    static std::optional<std::uint32_t> ParseHex(std::wstring_view text, std::uint32_t maximum) noexcept
    {
        std::array<char, 8> digits{};
        if (text.empty() || text.size() > digits.size()) return std::nullopt;
        for (std::size_t i = 0; i < text.size(); ++i)
        {
            if (text[i] > 0x7F) return std::nullopt;
            digits[i] = static_cast<char>(text[i]);
        }
        std::uint32_t value{};
        const auto* end = digits.data() + text.size();
        const auto parsed = std::from_chars(digits.data(), end, value, 16);
        if (parsed.ec != std::errc{} || parsed.ptr != end || value > maximum) return std::nullopt;
        return value;
    }

    static std::optional<std::vector<std::int16_t>> ParsePattern(std::wstring_view text)
    {
        if (text.size() >= 2 && text.front() == L'"' && text.back() == L'"')
            text = text.substr(1, text.size() - 2);
        std::vector<std::int16_t> bytes;
        std::size_t concrete = 0;
        while (true)
        {
            const auto begin = text.find_first_not_of(L" \t");
            if (begin == std::wstring_view::npos) break;
            text.remove_prefix(begin);
            const auto token = text.substr(0, text.find_first_of(L" \t"));
            text.remove_prefix(token.size());
            if (token == L"?" || token == L"??") bytes.push_back(-1);
            else
            {
                const auto value = token.size() == 2 ? ParseHex(token, 0xFF) : std::nullopt;
                if (!value) return std::nullopt;
                bytes.push_back(static_cast<std::int16_t>(*value));
                ++concrete;
            }
        }
        if (concrete < 4 || bytes.size() > 64 || bytes.front() < 0) return std::nullopt;
        return bytes;
    }

    static std::optional<std::uint32_t> ParseOffset(std::wstring_view text) noexcept
    {
        if (text.starts_with(L"0x") || text.starts_with(L"0X")) text.remove_prefix(2);
        const auto value = ParseHex(text, 0x1000);
        return value && *value ? value : std::nullopt;
    }

    static std::uint32_t WINAPI ValidPattern(const wchar_t* text) noexcept
    try { return text && ParsePattern(text) ? 1u : 0u; }
    catch (...) { return 0; }

    static std::uint32_t WINAPI ValidOffset(const wchar_t* text) noexcept
    { return text && ParseOffset(text) ? 1u : 0u; }

    std::string FormatPattern(const std::vector<std::int16_t>& bytes)
    {
        constexpr std::string_view digits = "0123456789ABCDEF";
        std::string text = "\"";
        for (const auto value : bytes)
        {
            if (text.size() > 1) text += ' ';
            if (value < 0) text += '?';
            else { text += digits[value >> 4]; text += digits[value & 15]; }
        }
        return text + '"';
    }

    const EventLayout& BuiltInLayout()
    {
        static const EventLayout layout = []
        {
            EventLayout value;
            for (const auto& item : CurrentDefinitions())
                value[item.Role] = {.Bytes = ParsePattern(item.Pattern).value(), .Entry = item.Offset ? ParseOffset(item.Offset).value() : 0u};
            return value;
        }();
        return layout;
    }

    static EventLayout& CurrentLayout()
    {
        static EventLayout layout = BuiltInLayout();
        return layout;
    }

    const EventLayout& ConfiguredLayout() { return CurrentLayout(); }

    class LayoutSettings final
    {
    public:
        explicit LayoutSettings(const EventLayout* replacement = nullptr)
        {
            _values.reserve(LayoutDefinitions.size() * 2);
            for (const auto& item : CurrentDefinitions())
            {
                const auto* signature = replacement ? &(*replacement)[item.Role] : nullptr;
                Add(item, item.PatternKey, item.Pattern, &ValidPattern, signature ? FormatPattern(signature->Bytes) : "");
                if (!item.OffsetKey) continue;
                std::array<char, 16> offset{};
                if (signature) static_cast<void>(std::snprintf(offset.data(), offset.size(), "0x%X", signature->Entry));
                Add(item, item.OffsetKey, item.Offset, &ValidOffset, offset.data());
            }
            for (auto& value : _values)
            {
                auto& entry = _entries.emplace_back();
                entry.Flags = CoreCLRHostLoader::IniRequireRead;
                entry.Section = L"";
                entry.Key = value.Key;
                entry.DefaultValue = value.Default;
                entry.Output = value.Text.data();
                entry.OutputCapacity = static_cast<std::uint32_t>(value.Text.size());
                entry.Validator = value.Validator;
                if (replacement) entry.Replacement = value.Replacement.c_str();
            }
        }
        LayoutSettings(const LayoutSettings&) = delete;
        LayoutSettings& operator=(const LayoutSettings&) = delete;

        std::vector<CoreCLRHostLoader::IniEntryV1>& Entries() noexcept { return _entries; }

        EventLayout Read() const
        {
            EventLayout layout = BuiltInLayout();
            for (const auto& value : _values)
            {
                auto& signature = layout[value.Role];
                if (value.Validator == &ValidPattern)
                {
                    if (auto bytes = ParsePattern(value.Text.data())) signature.Bytes = std::move(*bytes);
                }
                else if (const auto offset = ParseOffset(value.Text.data())) signature.Entry = *offset;
            }
            return layout;
        }

    private:
        struct Value final
        {
            LayoutRole Role;
            const wchar_t* Key;
            const wchar_t* Default;
            CoreCLRHostLoader::IniValidator Validator;
            std::wstring Replacement;
            std::array<wchar_t, 512> Text{};
        };

        void Add(const LayoutDefinition& item, const wchar_t* key, const wchar_t* fallback,
            CoreCLRHostLoader::IniValidator validator, const std::string& replacement)
        {
            _values.push_back({.Role = item.Role, .Key = key, .Default = fallback, .Validator = validator,
                .Replacement = std::wstring(replacement.begin(), replacement.end())});
        }

        std::vector<Value> _values;
        std::vector<CoreCLRHostLoader::IniEntryV1> _entries;
    };

    static void WriteLog(std::wstring_view message) noexcept
    {
        const auto services = Services.load(std::memory_order_acquire);
        const auto sink = Sink.load(std::memory_order_acquire);
        if (services && sink)
            services->PublishLog(sink, CoreCLRHostLoader::LogLevel::Information, message.data(),
                static_cast<std::uint32_t>(message.size()), nullptr);
    }

    bool SaveLayout(const EventLayout& layout) noexcept
    try
    {
        const auto services = Services.load(std::memory_order_acquire);
        if (!HostAvailable() || layout == ConfiguredLayout()) return false;
        HMODULE host{};
        std::vector<wchar_t> path(32768);
        if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS |
                GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT, reinterpret_cast<LPCWSTR>(services), &host)) return false;
        const auto length = GetModuleFileNameW(host, path.data(), static_cast<DWORD>(path.size()));
        if (!length || length >= path.size()) return false;
        const auto file = std::filesystem::path(path.data()).parent_path() / L"CEventGenerator.ini";
        LayoutSettings settings(&layout);
        CoreCLRHostLoader::IniRequestV1 request{};
        request.Path = file.c_str();
        request.Entries = settings.Entries().data();
        request.Count = static_cast<std::uint32_t>(settings.Entries().size());
        if (services->SyncIni(&request) != CoreCLRHostLoader::IniStatus::Success || !request.Changed)
        {
            WriteLog(L"The working event layout could not be saved to CEventGenerator.ini.");
            return false;
        }
        for (const auto& item : CurrentDefinitions())
        {
            const auto& used = layout[item.Role];
            if (used == ConfiguredLayout()[item.Role]) continue;
            const auto pattern = FormatPattern(used.Bytes);
            std::wstring line = std::wstring(item.PatternKey) + L": compatible pattern in use: " +
                std::wstring(pattern.begin(), pattern.end());
            if (item.OffsetKey) line += std::format(L", offset 0x{:X}", used.Entry);
            WriteLog(line + L".");
        }
        CurrentLayout() = layout;
        LayoutSaved.store(true, std::memory_order_release);
        WriteLog(L"CEventGenerator.ini was updated with the event layout that works on this game version.");
        return true;
    }
    catch (...) { return false; }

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
                LayoutSettings settings;
                request.Entries = settings.Entries().data();
                request.Count = static_cast<std::uint32_t>(settings.Entries().size());
                const auto opened = services->OpenLog(&request);
                if (opened == IniStatus::Success) CurrentLayout() = settings.Read();
                if (opened == IniStatus::Success && request.Result == LogResult::Success)
                {
                    Sink.store(request.Sink, std::memory_order_release);
                    static_cast<void>(CoreCLRHostLoader::SetLogMirror(request.Sink));
                    LogStatus status{};
                    const auto queried = services->GetLogStatus(request.Sink, &status);
                    DiagnosticFileEnabled.store(queried == LogResult::Busy || (queried == LogResult::Success &&
                        status.Mode == LogMode::File), std::memory_order_release);
                    if (ShuttingDown.load(std::memory_order_acquire))
                        if (auto sink = Sink.exchange(0, std::memory_order_acq_rel))
                            services->CloseLog(sink);
                }
            });
        }
        catch (...) { }
    }

    void ReportFallbackStarted(const char* detail) noexcept
    try
    {
        if (!HostAvailable() || FallbackStarted.test_and_set(std::memory_order_acq_rel)) return;
        constexpr std::wstring_view message =
            L"Game events do not match this game version directly. Trying a compatible method...";
        static_cast<void>(CoreCLRHostLoader::PostUserNotification(CoreCLRHostLoader::UserNotificationColor::Green, message));
        const std::string_view extra = detail;
        WriteLog(std::wstring(message) + std::wstring(extra.begin(), extra.end()));
    }
    catch (...) { }

    void ReportFallbackReady() noexcept
    {
        if (!HostAvailable() || FallbackReady.test_and_set(std::memory_order_acq_rel)) return;
        const std::wstring_view message = LayoutSaved.load(std::memory_order_acquire)
            ? L"Game events are running in compatibility mode and work normally. The working layout was saved and will be used directly next time."
            : L"Game events are running in compatibility mode and work normally. Updating CEventGenerator is recommended.";
        static_cast<void>(CoreCLRHostLoader::PostUserNotification(CoreCLRHostLoader::UserNotificationColor::Green, message));
        WriteLog(message);
    }

    void ReportGunTaskEvent(bool installed) noexcept
    {
        WriteLog(installed
            ? L"Gun task event is on: an NPC is reported when it starts to use its gun."
            : L"Gun task event is off on this game version. The other events still work.");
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
            ? L"HookNotFound: game events are off on this game version. Searching for a working layout..."
            : L"[Fatal] HookNotFound: game events are off on this game version. Turn on logging (GenericFileOperations.dll and LogEnabled=true) to let CEventGenerator search for a working layout.";
        static_cast<void>(PostUserNotification(enabled ? UserNotificationColor::Yellow :
            UserNotificationColor::Red, message));
        if (enabled)
        {
            WriteLog(message);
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
            auto* end = std::transform(buffer, buffer + length, HiddenEvidence.data() + HiddenLength,
                [](char value) noexcept { return static_cast<wchar_t>(static_cast<unsigned char>(value)); });
            *end++ = L'\n';
            *end = 0;
            HiddenLength += length + 1;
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
            if (result == 2u || result == 4u)
            {
                const auto services = Services.load(std::memory_order_acquire);
                const auto sink = Sink.load(std::memory_order_acquire);
                const std::wstring_view found = result == 4u
                    ? L"Restart required: a working event layout was found and saved to CEventGenerator.ini."
                    : L"Event clues were found but could not be applied. Game events stay off; details are in CEventGenerator.log.";
                bool saved = false;
                if (services && sink)
                {
                    const bool drained = FlushLog(sink) == LogResult::Success;
                    std::wstring_view report(HiddenEvidence.data(), HiddenLength);
                    bool published = !report.empty();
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
    const auto state = DiagnosticState.load(std::memory_order_acquire);
    if (state != 2u && state != 4u) return 0;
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