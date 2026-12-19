#pragma once

namespace CEventGenerator::Configuration
{
    bool LogEnabled() noexcept;
    bool HostAvailable() noexcept;
    void ReportCompatibility(bool ready, bool fallback) noexcept;
    void ReportFallbackStarted() noexcept;
    void ReportFallbackReady() noexcept;
    void ReportHookNotFound() noexcept;
    void ResetHiddenEvidence() noexcept;
    void RecordHiddenEvidence(const char* format, ...) noexcept;
    struct DiagnosticWriter;
    DiagnosticWriter* OpenDiagnostic() noexcept;
    int DiagnosticPrint(DiagnosticWriter* writer, const char* format, ...) noexcept;
    int CloseDiagnostic(DiagnosticWriter* writer) noexcept;
}