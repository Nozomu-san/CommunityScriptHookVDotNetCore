#include "CoreCLRHostLoader.hpp"
#include "IniEngine.hpp"
#include <algorithm>
#include <atomic>
#include <cwctype>
#include <cstring>
#include <limits>
#include <map>
#include <memory>
#include <span>
#include <vector>

namespace CoreCLRHostLoader
{
    namespace
    {
        constexpr std::size_t MaximumBytes = 1024 * 1024;
        constexpr std::size_t MaximumValue = 32768;
        std::atomic<std::uint64_t> TemporaryId{};
        SRWLOCK PathGate = SRWLOCK_INIT;
        struct PathLock { SRWLOCK Gate = SRWLOCK_INIT; };
        struct PathTable { std::map<std::wstring, std::weak_ptr<PathLock>> Values; };
        PathTable* Paths{};

        struct File final
        {
            HANDLE Value = INVALID_HANDLE_VALUE;
            ~File() { Close(); }
            void Close() noexcept
            {
                if (Value != INVALID_HANDLE_VALUE) CloseHandle(std::exchange(Value, INVALID_HANDLE_VALUE));
            }
        };

        struct Lock final
        {
            SRWLOCK* Gate;
            bool Held{true};
            explicit Lock(SRWLOCK& gate, bool wait = false) noexcept : Gate(&gate)
            {
                if (wait) AcquireSRWLockExclusive(&gate);
                else Held = TryAcquireSRWLockExclusive(&gate) != FALSE;
            }
            ~Lock() { if (Held) ReleaseSRWLockExclusive(Gate); }
        };

        std::wstring Trim(std::wstring_view s)
        {
            const auto first = s.find_first_not_of(L" \t\r\n\v\f");
            if (first == std::wstring_view::npos) return {};
            const auto last = s.find_last_not_of(L" \t\r\n\v\f");
            return std::wstring(s.substr(first, last - first + 1));
        }

        bool Equal(std::wstring_view a, std::wstring_view b) noexcept
        {
            if (a.empty() || b.empty()) return a.empty() && b.empty();
            return CompareStringOrdinal(a.data(), static_cast<int>(a.size()), b.data(),
                static_cast<int>(b.size()), TRUE) == CSTR_EQUAL;
        }

        bool ContainsCommentStart(std::wstring_view text) noexcept
        {
            return std::ranges::adjacent_find(text, [](wchar_t left, wchar_t right)
            {
                return left == L'/' && (right == L'/' || right == L'*');
            }) != text.end();
        }

        bool ValidName(std::wstring_view value, bool section)
        {
            return (section || !value.empty()) && value.size() <= 128 && Trim(value) == value &&
                value.find_first_of(L"[]=;#\r\n") == std::wstring_view::npos &&
                !ContainsCommentStart(value) &&
                std::ranges::none_of(value, [](wchar_t ch) { return ch < 32; });
        }

        std::optional<std::wstring> Visible(std::wstring_view source)
        {
            std::wstring result(source);
            bool block = false, line = false;
            if (!result.empty() && result[0] == 0xFEFF) result[0] = L' ';
            for (std::size_t i = 0; i < source.size(); ++i)
            {
                const wchar_t ch = source[i];
                const wchar_t next = i + 1 < source.size() ? source[i + 1] : 0;
                if (ch == L'\r' || ch == L'\n') { line = false; continue; }
                if (line) { result[i] = L' '; continue; }
                if (block)
                {
                    result[i] = L' ';
                    if (ch == L'*' && next == L'/') { result[++i] = L' '; block = false; }
                    continue;
                }
                if (ch == L'/' && next == L'*') { result[i] = result[i + 1] = L' '; ++i; block = true; }
                else if (ch == L';' || ch == L'#' || (ch == L'/' && next == L'/'))
                { result[i] = L' '; line = true; }
            }
            if (block) return std::nullopt;
            return result;
        }

        std::optional<std::string> Encode(std::wstring_view text)
        {
            if (text.empty()) return std::string{};
            const int count = WideCharToMultiByte(CP_UTF8, WC_ERR_INVALID_CHARS, text.data(),
                static_cast<int>(text.size()), nullptr, 0, nullptr, nullptr);
            if (count <= 0 || static_cast<std::size_t>(count) > MaximumBytes) return std::nullopt;
            std::string bytes;
            bytes.resize_and_overwrite(static_cast<std::size_t>(count), [&](char* data, std::size_t) noexcept
            {
                return static_cast<std::size_t>(WideCharToMultiByte(CP_UTF8, WC_ERR_INVALID_CHARS,
                    text.data(), static_cast<int>(text.size()), data, count, nullptr, nullptr));
            });
            if (bytes.size() != static_cast<std::size_t>(count)) return std::nullopt;
            return bytes;
        }

        struct Source final { bool Exists{}; std::string Bytes; };
        std::optional<Source> Read(const std::filesystem::path& path, File* removal = nullptr)
        {
            File local;
            File& file = removal ? *removal : local;
            file.Value = CreateFileW(path.c_str(), removal ? GENERIC_READ | DELETE : GENERIC_READ,
                removal ? FILE_SHARE_READ : FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL | FILE_FLAG_OPEN_REPARSE_POINT, nullptr);
            if (file.Value == INVALID_HANDLE_VALUE)
            {
                if (GetLastError() == ERROR_FILE_NOT_FOUND) return Source{};
                return std::nullopt;
            }
            BY_HANDLE_FILE_INFORMATION info{};
            if (GetFileType(file.Value) != FILE_TYPE_DISK || !GetFileInformationByHandle(file.Value, &info) ||
                (info.dwFileAttributes & (FILE_ATTRIBUTE_REPARSE_POINT | FILE_ATTRIBUTE_DIRECTORY)) ||
                (removal && info.nNumberOfLinks != 1)) return std::nullopt;
            LARGE_INTEGER size{};
            if (!GetFileSizeEx(file.Value, &size) || size.QuadPart < 0 ||
                size.QuadPart > static_cast<LONGLONG>(MaximumBytes)) return std::nullopt;
            Source source{.Exists = true, .Bytes = std::string(static_cast<std::size_t>(size.QuadPart), '\0')};
            std::size_t offset = 0;
            while (offset < source.Bytes.size())
            {
                DWORD count{};
                if (!ReadFile(file.Value, source.Bytes.data() + offset,
                    static_cast<DWORD>(source.Bytes.size() - offset), &count, nullptr) || !count) return std::nullopt;
                offset += count;
            }
            char extra{};
            DWORD count{};
            if (!ReadFile(file.Value, &extra, 1, &count, nullptr) || count != 0) return std::nullopt;
            return source;
        }

        IniStatus Replace(const std::filesystem::path& path, const Source& original, const std::string& bytes)
        {
            if (!HostAcceptingWork()) return IniStatus::Unavailable;
            std::filesystem::path temporary(path);
            temporary += L"." + std::to_wstring(GetCurrentProcessId()) + L"." +
                std::to_wstring(GetTickCount64()) + L"." + std::to_wstring(++TemporaryId) + L".tmp";
            struct Cleanup { const std::filesystem::path& Path; bool Active{}; ~Cleanup() { if (Active) DeleteFileW(Path.c_str()); } } cleanup{.Path = temporary};
            File file;
            file.Value = CreateFileW(temporary.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_NEW,
                FILE_ATTRIBUTE_NORMAL, nullptr);
            if (file.Value == INVALID_HANDLE_VALUE) return IniStatus::WriteFailure;
            cleanup.Active = true;
            std::size_t offset = 0;
            while (offset < bytes.size())
            {
                if (!HostAcceptingWork()) return IniStatus::Unavailable;
                DWORD count{};
                if (!WriteFile(file.Value, bytes.data() + offset, static_cast<DWORD>(bytes.size() - offset), &count, nullptr) || !count)
                    return IniStatus::WriteFailure;
                offset += count;
            }
            if (!FlushFileBuffers(file.Value)) return IniStatus::WriteFailure;
            file.Close();
            auto current = Read(path);
            if (!current || current->Exists != original.Exists || current->Bytes != original.Bytes)
                return IniStatus::ChangedExternally;
            if (!HostAcceptingWork()) return IniStatus::Unavailable;
            if (!MoveFileExW(temporary.c_str(), path.c_str(),
                MOVEFILE_WRITE_THROUGH | (original.Exists ? MOVEFILE_REPLACE_EXISTING : 0))) return IniStatus::WriteFailure;
            cleanup.Active = false;
            return IniStatus::Success;
        }

        bool BasicValue(std::wstring_view value, std::uint32_t flags)
        {
            return (value.size() != 0 || (flags & IniAllowEmpty)) && value.size() < MaximumValue &&
                Trim(value) == value && value.find_first_of(L";#\r\n") == std::wstring_view::npos &&
                !ContainsCommentStart(value) &&
                std::ranges::none_of(value, [](wchar_t ch) { return ch < 32; });
        }

        std::optional<std::wstring> Validate(const IniEntryV1& entry, std::wstring value)
        {
            if (!BasicValue(value, entry.Flags)) return std::nullopt;
            if (entry.ChoiceCount)
            {
                bool matched = false;
                for (std::uint32_t i = 0; i < entry.ChoiceCount; ++i)
                {
                    const auto choice = std::wstring_view(entry.Choices[i]);
                    if ((entry.Flags & IniCaseInsensitive) ? Equal(value, choice) : value == choice)
                    { value = choice; matched = true; break; }
                }
                if (!matched) return std::nullopt;
            }
            if (entry.Validator && !entry.Validator(value.c_str())) return std::nullopt;
            return value;
        }

        struct Setting final
        {
            std::wstring Section, Key, Value, Default;
            std::size_t Occurrences{};
            bool Inserted{};
            bool Valid{};
        };

        struct Line final
        {
            std::size_t Begin{}, End{}, Next{}, ValueBegin{}, ValueEnd{};
            Setting* Entry{};
            std::wstring Section;
            bool Header{}, Remove{};
        };

        IniStatus RemoveLogFile(const std::filesystem::path& path, const Source& original)
        {
            File file;
            const auto current = Read(path, &file);
            if (!current) return IniStatus::WriteFailure;
            if (!current->Exists || current->Bytes != original.Bytes) return IniStatus::ChangedExternally;
            if (!HostAcceptingWork()) return IniStatus::Unavailable;
            FILE_DISPOSITION_INFO disposition{TRUE};
            return SetFileInformationByHandle(file.Value, FileDispositionInfo, &disposition, sizeof(disposition))
                ? IniStatus::Success : IniStatus::WriteFailure;
        }

        IniStatus Sync(IniRequestV1& request, const wchar_t* removeLogSection)
        {
            request.Changed = 0;
            if (!HostAcceptingWork()) return IniStatus::Unavailable;
            if (request.Size != sizeof(IniRequestV1) || request.Version != IniAbiVersion ||
                !request.Path || request.Count > MaximumIniEntries || (request.Count && !request.Entries))
                return IniStatus::InvalidSchema;
            std::filesystem::path path(request.Path);
            if (!path.is_absolute() || !Equal(path.extension().wstring(), L".ini") ||
                path.relative_path().native().contains(L':') ||
                (removeLogSection && !ValidName(removeLogSection, true))) return IniStatus::InvalidSchema;
            path = path.lexically_normal();
            std::wstring key = path.wstring();
            if (key.size() >= MaximumValue) return IniStatus::InvalidSchema;
            for (wchar_t& ch : key) ch = static_cast<wchar_t>(std::towlower(ch));
            std::shared_ptr<PathLock> pathLock;
            {
                Lock guard(PathGate, true);
                if (!Paths) Paths = new PathTable;
                if (Paths->Values.size() >= 1024)
                    std::erase_if(Paths->Values, [](const auto& pair) { return pair.second.expired(); });
                auto& weak = Paths->Values[key];
                pathLock = weak.lock();
                if (!pathLock)
                {
                    pathLock = std::make_shared<PathLock>();
                    weak = pathLock;
                }
            }
            Lock guard(pathLock->Gate);
            if (!guard.Held) return IniStatus::Busy;
            std::vector<Setting> settings;
            settings.reserve(request.Count);
            for (std::uint32_t i = 0; i < request.Count; ++i)
            {
                const auto& entry = request.Entries[i];
                if (entry.Size != sizeof(IniEntryV1) || (entry.Flags & ~15u) || !entry.Section || !entry.Key || !entry.DefaultValue ||
                    (entry.ChoiceCount && (!entry.Choices || entry.ChoiceCount < 2 || entry.ChoiceCount > 256)) ||
                    ((entry.Flags & IniRequireRead) && (!entry.Output || !entry.OutputCapacity)) ||
                    !ValidName(entry.Section, true) || !ValidName(entry.Key, false)) return IniStatus::InvalidSchema;
                for (const auto& prior : settings)
                    if (Equal(prior.Section, entry.Section) && Equal(prior.Key, entry.Key)) return IniStatus::InvalidSchema;
                for (std::uint32_t a = 0; a < entry.ChoiceCount; ++a)
                {
                    if (!entry.Choices[a] || !BasicValue(entry.Choices[a], entry.Flags)) return IniStatus::InvalidSchema;
                    for (std::uint32_t b = 0; b < a; ++b)
                        if ((entry.Flags & IniCaseInsensitive) ? Equal(entry.Choices[a], entry.Choices[b]) :
                            std::wstring_view(entry.Choices[a]) == entry.Choices[b]) return IniStatus::InvalidSchema;
                }
                auto value = Validate(entry, entry.DefaultValue);
                if (!value) return IniStatus::InvalidSchema;
                settings.push_back({.Section = entry.Section, .Key = entry.Key, .Value = *value, .Default = *value});
            }
            if (removeLogSection && std::ranges::any_of(settings, [&](const auto& s)
                { return Equal(s.Section, removeLogSection) && Equal(s.Key, L"LogEnabled"); }))
                return IniStatus::InvalidSchema;
            auto source = Read(path);
            if (!source) return IniStatus::ReadFailure;
            auto decoded = DecodeUtf8(source->Bytes);
            if (!decoded || decoded->contains(L'\0')) return IniStatus::ReadFailure;
            auto visible = Visible(*decoded);
            if (!visible) return IniStatus::ReadFailure;
            std::wstring section;
            std::vector<Line> lines;
            bool removedLog = false;
            bool hasOtherContent = !settings.empty();
            bool sectionHasContent = false;
            bool sectionHasLog = false;
            std::size_t header = std::wstring::npos;
            const auto finishSection = [&]
            {
                if (header == std::wstring::npos) return;
                if (sectionHasLog && !sectionHasContent &&
                    !std::ranges::any_of(settings, [&](const auto& s) { return Equal(s.Section, section); }))
                    lines[header].Remove = true;
                else hasOtherContent = true;
            };
            const bool bom = !decoded->empty() && decoded->front() == 0xFEFF;
            for (std::size_t start = bom ? 1 : 0; start < visible->size();)
            {
                auto& line = lines.emplace_back();
                line.Begin = start;
                line.End = visible->find_first_of(L"\r\n", start);
                if (line.End == std::wstring::npos) line.End = visible->size();
                const auto raw = std::wstring_view(*visible).substr(start, line.End - start);
                start = line.End;
                if (start < visible->size() && (*visible)[start] == L'\r') ++start;
                if (start < visible->size() && (*visible)[start] == L'\n') ++start;
                line.Next = start;
                const auto text = Trim(raw);
                if (text.empty()) continue;
                if (text.front() == L'[' && text.back() == L']')
                {
                    finishSection();
                    line.Header = true;
                    line.Section = Trim(std::wstring_view(text).substr(1, text.size() - 2));
                    section = line.Section;
                    header = lines.size() - 1;
                    sectionHasLog = sectionHasContent = false;
                    continue;
                }
                const auto sep = raw.find(L'=');
                const auto name = Trim(raw.substr(0, sep));
                if (sep != std::wstring_view::npos && removeLogSection && Equal(section, removeLogSection) &&
                    Equal(name, L"LogEnabled"))
                {
                    removedLog = sectionHasLog = line.Remove = true;
                    continue;
                }
                sectionHasContent = hasOtherContent = true;
                if (sep == std::wstring_view::npos) continue;
                auto found = std::ranges::find_if(settings, [&](const auto& s)
                {
                    return Equal(s.Section, section) && Equal(s.Key, name);
                });
                if (found == settings.end()) continue;
                auto& setting = *found;
                const auto entryIndex = static_cast<std::size_t>(found - settings.begin());
                if (request.Entries[entryIndex].Flags & IniRemoveEntry)
                {
                    line.Remove = true;
                    ++setting.Occurrences;
                    continue;
                }
                if (++setting.Occurrences != 1)
                {
                    setting.Valid = false;
                    setting.Value = setting.Default;
                    line.Remove = true;
                    continue;
                }
                const auto right = raw.substr(sep + 1);
                const auto first = right.find_first_not_of(L" \t\v\f");
                const auto value = Trim(right);
                line.Entry = &setting;
                line.ValueBegin = line.Begin + sep + 1 + (first == std::wstring_view::npos ? 0 : first);
                line.ValueEnd = line.ValueBegin + value.size();
                const auto index = static_cast<std::size_t>(found - settings.begin());
                auto parsed = Validate(request.Entries[index], value);
                setting.Valid = parsed.has_value();
                if (parsed) setting.Value = std::move(*parsed);
            }
            finishSection();
            if (settings.empty() && !removedLog) return IniStatus::Success;
            if (removedLog && !hasOtherContent)
            {
                const auto status = RemoveLogFile(path, *source);
                request.Changed = status == IniStatus::Success;
                return status;
            }
            for (std::size_t i = 0; i < settings.size(); ++i)
            {
                auto& setting = settings[i];
                auto& entry = request.Entries[i];
                if (entry.ExpectedValue)
                {
                    auto expected = Validate(entry, entry.ExpectedValue);
                    if (!expected || !setting.Valid || ((entry.Flags & IniCaseInsensitive)
                        ? !Equal(setting.Value, *expected) : setting.Value != *expected))
                        return IniStatus::ChangedExternally;
                }
                if (entry.Replacement)
                {
                    auto value = Validate(entry, entry.Replacement);
                    if (!value) return IniStatus::InvalidReplacement;
                    setting.Value = std::move(*value);
                }
                if ((entry.Flags & IniRequireRead) && setting.Value.size() + 1 > entry.OutputCapacity)
                    return IniStatus::InsufficientBuffer;
            }
            std::wstring updated;
            if (bom) updated += decoded->front();
            const auto newline = decoded->contains(L"\r\n") ||
                !decoded->contains(L'\n') ? L"\r\n" : L"\n";
            const auto appendLine = [&](const std::wstring& text)
            {
                if (updated.size() > (bom ? 1u : 0u) && updated.back() != L'\n' && updated.back() != L'\r')
                    updated += newline;
                updated += text;
                updated += newline;
            };
            const auto insertMissing = [&](std::wstring_view group)
            {
                for (auto& setting : settings)
                    if (!(request.Entries[&setting - settings.data()].Flags & IniRemoveEntry) && !setting.Occurrences && !setting.Inserted && Equal(setting.Section, group))
                    {
                        appendLine(setting.Key + L"=" + setting.Value);
                        setting.Inserted = true;
                    }
            };
            section.clear();
            for (const auto& line : lines)
            {
                if (line.Header)
                {
                    insertMissing(section);
                    section = line.Section;
                }
                if (line.Remove)
                {
                    const auto raw = std::wstring_view(*visible).substr(line.Begin, line.End - line.Begin);
                    auto first = line.Begin + raw.find_first_not_of(L" \t\v\f");
                    auto last = line.Begin + raw.find_last_not_of(L" \t\v\f") + 1;
                    if (!Trim(std::wstring_view(*decoded).substr(line.Begin, first - line.Begin)).empty() ||
                        !Trim(std::wstring_view(*decoded).substr(last, line.End - last)).empty())
                    {
                        updated.append(*decoded, line.Begin, first - line.Begin);
                        updated.append(*decoded, last, line.Next - last);
                    }
                }
                else if (line.Entry)
                {
                    updated.append(*decoded, line.Begin, line.ValueBegin - line.Begin);
                    updated += line.Entry->Value;
                    updated.append(*decoded, line.ValueEnd, line.Next - line.ValueEnd);
                }
                else updated.append(*decoded, line.Begin, line.Next - line.Begin);
            }
            insertMissing(section);
            for (auto& setting : settings)
                if (!(request.Entries[&setting - settings.data()].Flags & IniRemoveEntry) && !setting.Occurrences && !setting.Inserted)
                {
                    appendLine(L"[" + setting.Section + L"]");
                    insertMissing(setting.Section);
                }
            if (!source->Exists || updated != *decoded)
            {
                const auto encoded = Encode(updated);
                if (!encoded) return IniStatus::WriteFailure;
                const auto status = Replace(path, *source, *encoded);
                const bool saving = std::ranges::any_of(std::span(request.Entries, request.Count),
                    [](const auto& entry) { return entry.Replacement != nullptr; });
                if (status != IniStatus::Success && (saving || status != IniStatus::WriteFailure)) return status;
                request.Changed = status == IniStatus::Success;
            }
            if (!HostAcceptingWork()) return IniStatus::Unavailable;
            for (std::size_t i = 0; i < settings.size(); ++i)
            {
                const auto& entry = request.Entries[i];
                if (entry.Flags & IniRequireRead)
                    std::memcpy(entry.Output, settings[i].Value.c_str(), (settings[i].Value.size() + 1) * sizeof(wchar_t));
            }
            return IniStatus::Success;
        }
    }

    IniStatus SyncIni(IniRequestV1& request, const wchar_t* removeLogSection) noexcept
    {
        try { return Sync(request, removeLogSection); }
        catch (...) { return IniStatus::Unavailable; }
    }
}