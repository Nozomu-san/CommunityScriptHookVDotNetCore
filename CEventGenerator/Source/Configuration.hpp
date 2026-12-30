#pragma once

#include <array>
#include <cstddef>
#include <cstdint>
#include <string>
#include <utility>
#include <vector>

namespace CEventGenerator::Configuration
{
    enum class LayoutRole : std::size_t
    {
        Ped, Global, Damage, DamageProcess, DamageProcessOlder, EventType, Count
    };

    struct Signature final
    {
        std::vector<std::int16_t> Bytes;
        std::uint32_t Entry{};
        bool operator==(const Signature&) const = default;
    };

    struct EventLayout final
    {
        std::array<Signature, std::to_underlying(LayoutRole::Count)> Items;
        Signature& operator[](LayoutRole role) { return Items[std::to_underlying(role)]; }
        const Signature& operator[](LayoutRole role) const { return Items[std::to_underlying(role)]; }
        bool operator==(const EventLayout&) const = default;
    };

    const EventLayout& BuiltInLayout();
    const EventLayout& ConfiguredLayout();
    bool SaveLayout(const EventLayout& layout) noexcept;
    std::string FormatPattern(const std::vector<std::int16_t>& bytes);

    bool LogEnabled() noexcept;
    bool HostAvailable() noexcept;
    void ReportCompatibility(bool ready, bool fallback) noexcept;
    void ReportFallbackStarted(const char* detail = "") noexcept;
    void ReportFallbackReady() noexcept;
    void ReportGunTaskEvent(bool installed) noexcept;
    void ReportHookNotFound() noexcept;
    void ResetHiddenEvidence() noexcept;
    void RecordHiddenEvidence(const char* format, ...) noexcept;
    struct DiagnosticWriter;
    DiagnosticWriter* OpenDiagnostic() noexcept;
    int DiagnosticPrint(DiagnosticWriter* writer, const char* format, ...) noexcept;
    int CloseDiagnostic(DiagnosticWriter* writer) noexcept;
}