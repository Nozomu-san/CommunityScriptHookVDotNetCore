#include "EventLocator.hpp"
#include "Configuration.hpp"
#include "MinHook/src/hde/hde64.h"

#include <Windows.h>
#include <winver.h>

#include <algorithm>
#include <array>
#include <bitset>
#include <cstddef>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <cwchar>
#include <limits>
#include <functional>
#include <iterator>
#include <memory>
#include <optional>
#include <span>
#include <string_view>
#include <unordered_map>
#include <unordered_set>
#include <vector>
#include <utility>

namespace
{
    using PatternByte = std::int16_t;

    struct ScanCancelled {};
    void CheckScanAuthority()
    {
        if (!CEventGenerator::Configuration::HostAvailable()) throw ScanCancelled{};
    }

    using CEventGenerator::GameEdition;
    using CEventGenerator::Configuration::EventLayout;
    using CEventGenerator::Configuration::LayoutRole;
    using CEventGenerator::Configuration::Signature;

    constexpr std::uint8_t EventTypeSlot = 0x48;
    EventLayout Layout;

    constexpr std::array<PatternByte, 8> EnhancedCEventCountPattern{
        0x8B, 0xAD, -1, -1, -1, -1, 0x80, 0x3D
    };

    constexpr std::array<PatternByte, 4> EnhancedCEventStackPattern{
        0x48, 0x8B, 0x9C, 0xC8
    };

    constexpr std::array<PatternByte, 14> ShvdnSwitch2NmVtablePattern{
        0x48, 0x8D, 0x05, -1, -1, -1, -1,
        0x48, 0x89, 0x01, 0x8B, 0x44, 0x24, 0x50
    };

    constexpr std::array<PatternByte, 16> ShvdnEventTypeGetterPattern{
        0x4C, 0x8B, 0x03, 0x48, 0x8B, 0xD5, 0x48, 0x8B, 0xCB,
        0x41, 0xFF, 0x50, -1, 0x83, 0xFE, 0x04
    };

    constexpr std::array<PatternByte, 12> EnhancedTypeLikeCallPattern{
        0x48, 0x8B, 0x07, 0x48, 0x89, 0xF9,
        0xFF, 0x50, -1, 0x41, 0x89, 0xC6
    };

    constexpr std::array<PatternByte, 10> EnhancedRttiCEventClassPattern{
        0x2E, 0x3F, 0x41, 0x56, 0x43, 0x45, 0x76, 0x65, 0x6E, 0x74
    };

    constexpr std::array<PatternByte, 10> EnhancedRttiCEventStructPattern{
        0x2E, 0x3F, 0x41, 0x55, 0x43, 0x45, 0x76, 0x65, 0x6E, 0x74
    };

    struct ImageView final
    {
        const std::byte* Base{};
        std::size_t Size{};
    };

    struct RuntimeFunctionView final
    {
        std::uint32_t BeginRva{};
        std::uint32_t EndRva{};

        [[nodiscard]] explicit operator bool() const noexcept
        {
            return BeginRva < EndRva;
        }

        [[nodiscard]] std::uint32_t Size() const noexcept
        {
            return EndRva - BeginRva;
        }
    };

    [[nodiscard]] std::array<wchar_t, MAX_PATH> GetExecutablePath() noexcept
    {
        std::array<wchar_t, MAX_PATH> path{};
        const DWORD length = GetModuleFileNameW(
            nullptr,
            path.data(),
            static_cast<DWORD>(path.size()));
        if (length == 0 || length >= path.size())
        {
            path.fill(L'\0');
        }
        return path;
    }

    [[nodiscard]] CEventGenerator::GameEdition DetectEdition(
        const std::array<wchar_t, MAX_PATH>& path) noexcept
    {
        const wchar_t* fileName = std::wcsrchr(path.data(), L'\\');
        fileName = fileName == nullptr ? path.data() : fileName + 1;
        if (_wcsicmp(fileName, L"GTA5_Enhanced.exe") == 0)
        {
            return CEventGenerator::GameEdition::Enhanced;
        }
        if (_wcsicmp(fileName, L"GTA5.exe") == 0)
        {
            return CEventGenerator::GameEdition::Legacy;
        }
        return CEventGenerator::GameEdition::Unknown;
    }

    [[nodiscard]] ImageView GetImageView() noexcept
    {
        const HMODULE module = GetModuleHandleW(nullptr);
        if (module == nullptr)
        {
            return {};
        }

        const auto* base = reinterpret_cast<const std::byte*>(module);
        IMAGE_DOS_HEADER dos{};
        IMAGE_NT_HEADERS64 nt{};
        SIZE_T read{};
        if (!ReadProcessMemory(GetCurrentProcess(), base, &dos, sizeof(dos), &read) ||
            read != sizeof(dos) || dos.e_magic != IMAGE_DOS_SIGNATURE ||
            dos.e_lfanew < static_cast<LONG>(sizeof(dos)) || dos.e_lfanew > 0x100000 ||
            !ReadProcessMemory(GetCurrentProcess(), base + dos.e_lfanew, &nt, sizeof(nt), &read) ||
            read != sizeof(nt) || nt.Signature != IMAGE_NT_SIGNATURE ||
            nt.OptionalHeader.Magic != IMAGE_NT_OPTIONAL_HDR64_MAGIC ||
            nt.FileHeader.SizeOfOptionalHeader != sizeof(IMAGE_OPTIONAL_HEADER64) ||
            nt.FileHeader.NumberOfSections == 0 || nt.FileHeader.NumberOfSections > 96 ||
            nt.OptionalHeader.SizeOfHeaders > nt.OptionalHeader.SizeOfImage ||
            static_cast<std::size_t>(dos.e_lfanew) + sizeof(nt) +
                nt.FileHeader.NumberOfSections * sizeof(IMAGE_SECTION_HEADER) >
                nt.OptionalHeader.SizeOfHeaders)
            return {};
        return {.Base = base, .Size = nt.OptionalHeader.SizeOfImage};
    }

    [[nodiscard]] std::vector<const std::byte*> FindAll(
        ImageView image,
        std::span<const PatternByte> pattern,
        std::size_t maximum)
    {
        std::vector<const std::byte*> matches;
        if (image.Base == nullptr || pattern.empty() || maximum == 0 || image.Size < pattern.size())
        {
            return matches;
        }

        matches.reserve(maximum);
        constexpr std::size_t Chunk = 64 * 1024;
        if (pattern.size() > Chunk) return matches;
        std::vector<std::byte> buffer(Chunk + pattern.size() - 1);
        const auto last = image.Size - pattern.size();
        for (std::size_t offset = 0; offset <= last;)
        {
            CheckScanAuthority();
            const auto starts = std::min(Chunk, last - offset + 1);
            const auto length = starts + pattern.size() - 1;
            SIZE_T read{};
            if (ReadProcessMemory(GetCurrentProcess(), image.Base + offset,
                    buffer.data(), length, &read) && read == length)
            {
                for (std::size_t index = 0; index < starts; ++index)
                {
                    const auto bytes = std::span(buffer).subspan(index, pattern.size());
                    if (std::ranges::equal(pattern, bytes,
                            [](PatternByte expected, std::byte actual) noexcept
                            {
                                return expected < 0 ||
                                    std::to_integer<std::uint8_t>(actual) == expected;
                            }))
                    {
                        matches.push_back(image.Base + offset + index);
                        if (matches.size() == maximum) return matches;
                    }
                }
            }
            offset += starts;
        }
        return matches;
    }

    [[nodiscard]] ImageView FindReadOnlyDataSection(ImageView image) noexcept
    {
        if (image.Base == nullptr)
        {
            return {};
        }
        const auto* dos = reinterpret_cast<const IMAGE_DOS_HEADER*>(
            image.Base);
        const auto* nt = reinterpret_cast<const IMAGE_NT_HEADERS64*>(
            image.Base + dos->e_lfanew);
        const auto* sections = IMAGE_FIRST_SECTION(nt);
        for (std::uint16_t index = 0;
             index < nt->FileHeader.NumberOfSections; ++index)
        {
            const auto& section = sections[index];
            if (std::memcmp(section.Name, ".rdata", 6) != 0 ||
                section.VirtualAddress >= image.Size)
            {
                continue;
            }
            const std::size_t size = std::min<std::size_t>(
                section.Misc.VirtualSize,
                image.Size - section.VirtualAddress);
            return {.Base = image.Base + section.VirtualAddress, .Size = size};
        }
        return {};
    }

    [[nodiscard]] bool ReadImageBytes(ImageView image,
        std::uintptr_t address, void* output, std::size_t size,
        bool executable) noexcept
    {
        const auto base = reinterpret_cast<std::uintptr_t>(image.Base);
        if (base == 0 || address < base || address - base >= image.Size ||
            size == 0 || size > image.Size - (address - base))
            return false;
        for (auto cursor = address; cursor - address < size;)
        {
            MEMORY_BASIC_INFORMATION info{};
            if (VirtualQuery(reinterpret_cast<const void*>(cursor), &info,
                    sizeof(info)) != sizeof(info) || info.State != MEM_COMMIT ||
                info.AllocationBase != image.Base ||
                (info.Protect & (PAGE_GUARD | PAGE_NOACCESS)) != 0)
                return false;
            const DWORD protection = info.Protect & 0xFFu;
            if (executable && protection != PAGE_EXECUTE &&
                protection != PAGE_EXECUTE_READ &&
                protection != PAGE_EXECUTE_READWRITE &&
                protection != PAGE_EXECUTE_WRITECOPY)
                return false;
            const auto region = reinterpret_cast<std::uintptr_t>(info.BaseAddress);
            if (cursor < region || cursor - region >= info.RegionSize)
                return false;
            const auto available = info.RegionSize - (cursor - region);
            const auto advance = std::min<std::size_t>(available,
                size - (cursor - address));
            cursor += advance;
        }
        SIZE_T read{};
        return ReadProcessMemory(GetCurrentProcess(),
            reinterpret_cast<const void*>(address), output, size, &read) != FALSE &&
            read == size;
    }

    [[nodiscard]] std::vector<ImageView> ExecutablePageRanges(ImageView image)
    {
        std::vector<ImageView> ranges;
        const auto base = reinterpret_cast<std::uintptr_t>(image.Base);
        if (base == 0 || image.Size == 0 || base + image.Size < base)
            return ranges;
        const auto limit = base + image.Size;
        for (auto address = base; address < limit;)
        {
            MEMORY_BASIC_INFORMATION info{};
            if (VirtualQuery(reinterpret_cast<const void*>(address), &info,
                    sizeof(info)) != sizeof(info))
                break;
            const auto region = reinterpret_cast<std::uintptr_t>(info.BaseAddress);
            const auto regionEnd = region + info.RegionSize;
            if (regionEnd <= address || regionEnd < region)
                break;
            const auto end = std::min(regionEnd, limit);
            const DWORD protection = info.Protect & 0xFFu;
            const bool readableCode = info.State == MEM_COMMIT &&
                info.AllocationBase == image.Base &&
                (info.Protect & (PAGE_GUARD | PAGE_NOACCESS)) == 0 &&
                (protection == PAGE_EXECUTE_READ ||
                 protection == PAGE_EXECUTE_READWRITE ||
                 protection == PAGE_EXECUTE_WRITECOPY);
            if (readableCode)
            {
                if (!ranges.empty() && ranges.back().Base + ranges.back().Size ==
                        reinterpret_cast<const std::byte*>(address))
                    ranges.back().Size += end - address;
                else
                    ranges.push_back({.Base = reinterpret_cast<const std::byte*>(address),
                        .Size = end - address});
            }
            address = end;
        }
        return ranges;
    }

    [[nodiscard]] std::vector<ImageView> ExecutableScanRanges(ImageView image)
    {
        std::vector<ImageView> ranges;
        if (image.Base == nullptr) return ranges;
        IMAGE_DOS_HEADER dos{};
        IMAGE_NT_HEADERS64 nt{};
        const auto base = reinterpret_cast<std::uintptr_t>(image.Base);
        if (!ReadImageBytes(image, base, &dos, sizeof(dos), false) ||
            dos.e_magic != IMAGE_DOS_SIGNATURE || dos.e_lfanew <= 0 ||
            static_cast<std::size_t>(dos.e_lfanew) >= image.Size ||
            !ReadImageBytes(image, base + dos.e_lfanew, &nt, sizeof(nt), false) ||
            nt.Signature != IMAGE_NT_SIGNATURE || nt.FileHeader.NumberOfSections > 96 ||
            nt.FileHeader.SizeOfOptionalHeader != sizeof(IMAGE_OPTIONAL_HEADER64))
            return ranges;
        std::array<IMAGE_SECTION_HEADER, 96> sections{};
        const auto count = static_cast<std::size_t>(nt.FileHeader.NumberOfSections);
        if (count == 0 || !ReadImageBytes(image, base + dos.e_lfanew + sizeof(nt),
                sections.data(), count * sizeof(IMAGE_SECTION_HEADER), false))
            return ranges;
        const auto pages = ExecutablePageRanges(image);
        for (const auto& section : std::span(sections).first(count))
        {
            if (!(section.Characteristics & IMAGE_SCN_MEM_EXECUTE) ||
                section.VirtualAddress >= image.Size) continue;
            const auto size = std::min<std::size_t>(section.Misc.VirtualSize != 0
                ? section.Misc.VirtualSize : section.SizeOfRawData,
                image.Size - section.VirtualAddress);
            const auto start = base + section.VirtualAddress;
            const auto end = start + size;
            for (const auto& page : pages)
            {
                const auto pageStart = reinterpret_cast<std::uintptr_t>(page.Base);
                const auto first = std::max(start, pageStart);
                const auto last = std::min(end, pageStart + page.Size);
                if (first < last)
                    ranges.push_back({.Base = reinterpret_cast<const std::byte*>(first), .Size = last - first});
            }
        }
        std::ranges::sort(ranges, {}, &ImageView::Base);
        std::vector<ImageView> merged;
        for (const auto& range : ranges)
        {
            if (!merged.empty() && range.Base < merged.back().Base + merged.back().Size)
            {
                auto& previous = merged.back();
                previous.Size = static_cast<std::size_t>(std::max(previous.Base + previous.Size,
                    range.Base + range.Size) - previous.Base);
            }
            else merged.push_back(range);
        }
        return merged;
    }

    [[nodiscard]] std::uint64_t HashSectionSample(ImageView section) noexcept
    {
        if (section.Base == nullptr || section.Size == 0) return 0;
        constexpr std::uint64_t OffsetBasis = 14695981039346656037ull;
        constexpr std::uint64_t Prime = 1099511628211ull;
        std::uint64_t hash = OffsetBasis;
        std::array<std::uint8_t, 4096> buffer{};
        const auto count = std::min(section.Size, buffer.size());
        const auto hashWindow = [&](const std::byte* address) noexcept
        {
            SIZE_T read{};
            if (ReadProcessMemory(GetCurrentProcess(), address, buffer.data(),
                    count, &read) == FALSE || read != count)
                return false;
            for (std::size_t i = 0; i < count; ++i)
            {
                hash ^= buffer[i];
                hash *= Prime;
            }
            return true;
        };
        if (!hashWindow(section.Base) || (section.Size > count &&
            !hashWindow(section.Base + section.Size - count)))
            return 0;
        return hash;
    }

    void RecordEnhancedPeFingerprint(ImageView image,
        CEventGenerator::EventLocatorDiagnostics& diagnostics)
    {
        if (image.Base == nullptr) return;
        const auto* dos = reinterpret_cast<const IMAGE_DOS_HEADER*>(image.Base);
        const auto* nt = reinterpret_cast<const IMAGE_NT_HEADERS64*>(
            image.Base + dos->e_lfanew);
        diagnostics.EnhancedPeTimeDateStamp = nt->FileHeader.TimeDateStamp;
        diagnostics.EnhancedPeCheckSum = nt->OptionalHeader.CheckSum;
        diagnostics.EnhancedPeSizeOfImage = nt->OptionalHeader.SizeOfImage;
        diagnostics.EnhancedPeSectionCount = nt->FileHeader.NumberOfSections;
        const auto* sections = IMAGE_FIRST_SECTION(nt);
        for (std::uint16_t index = 0;
             index < nt->FileHeader.NumberOfSections; ++index)
        {
            const auto& section = sections[index];
            if (section.VirtualAddress >= image.Size) continue;
            const std::size_t requested = section.Misc.VirtualSize != 0
                ? section.Misc.VirtualSize : section.SizeOfRawData;
            const std::size_t size = std::min<std::size_t>(
                requested, image.Size - section.VirtualAddress);
            if (size == 0) continue;
            const ImageView view{.Base = image.Base + section.VirtualAddress, .Size = size};
            if ((section.Characteristics & IMAGE_SCN_MEM_EXECUTE) != 0 &&
                diagnostics.EnhancedExecutableSectionCount <
                    diagnostics.EnhancedExecutableSections.size())
            {
                auto& item = diagnostics.EnhancedExecutableSections[
                    diagnostics.EnhancedExecutableSectionCount++];
                item.Rva = section.VirtualAddress;
                item.Size = static_cast<std::uint32_t>(size);
                item.Characteristics = section.Characteristics;
                std::memcpy(item.Name.data(), section.Name, 8);
                item.SampleHash = HashSectionSample(view);
            }
            if (std::memcmp(section.Name, ".text", 5) == 0 &&
                diagnostics.EnhancedTextSectionSize == 0)
            {
                diagnostics.EnhancedTextSectionRva = section.VirtualAddress;
                diagnostics.EnhancedTextSectionSize = static_cast<std::uint32_t>(size);
                diagnostics.EnhancedTextSampleHash = HashSectionSample(view);
            }
            else if (std::memcmp(section.Name, ".rdata", 6) == 0 &&
                diagnostics.EnhancedRdataSectionSize == 0)
            {
                diagnostics.EnhancedRdataSectionRva = section.VirtualAddress;
                diagnostics.EnhancedRdataSectionSize = static_cast<std::uint32_t>(size);
                diagnostics.EnhancedRdataSampleHash = HashSectionSample(view);
            }
        }
        const auto ranges = ExecutablePageRanges(image);
        diagnostics.EnhancedExecutablePageRangeCount =
            static_cast<std::uint32_t>(ranges.size());
        for (const auto& range : ranges)
            diagnostics.EnhancedExecutablePageBytes += range.Size;
        const auto code = ExecutableScanRanges(image);
        diagnostics.EnhancedCodeScanRangeCount = static_cast<std::uint32_t>(code.size());
        for (const auto& range : code)
            diagnostics.EnhancedCodeScanBytes += range.Size;
    }

    [[nodiscard]] std::vector<const std::byte*> FindAllExecutable(
        ImageView image, std::span<const PatternByte> pattern, std::size_t maximum)
    {
        std::vector<const std::byte*> matches;
        if (pattern.empty() || maximum == 0) return matches;
        matches.reserve(maximum);
        for (const auto& range : ExecutableScanRanges(image))
        {
            const auto found = FindAll(range, pattern, maximum - matches.size());
            matches.insert(matches.end(), found.begin(), found.end());
            if (matches.size() >= maximum) break;
        }
        return matches;
    }

    [[nodiscard]] bool Contains(
        ImageView image,
        const std::byte* address,
        std::size_t size) noexcept
    {
        if (image.Base == nullptr || address < image.Base)
        {
            return false;
        }
        const auto offset = static_cast<std::size_t>(address - image.Base);
        return offset <= image.Size && size <= image.Size - offset;
    }

    [[nodiscard]] std::int32_t ReadInt32(const std::byte* address) noexcept
    {
        std::int32_t value{};
        std::memcpy(&value, address, sizeof(value));
        return value;
    }

    [[nodiscard]] RuntimeFunctionView ResolveRuntimeFunction(
        ImageView image,
        const std::byte* address) noexcept
    {
        if (!Contains(image, address, 1))
        {
            return {};
        }

        DWORD64 imageBase = 0;
        const PRUNTIME_FUNCTION function = RtlLookupFunctionEntry(
            reinterpret_cast<DWORD64>(address),
            &imageBase,
            nullptr);
        if (function == nullptr ||
            imageBase != reinterpret_cast<DWORD64>(image.Base) ||
            function->BeginAddress >= function->EndAddress ||
            function->EndAddress > image.Size)
        {
            return {};
        }

        return {.BeginRva = function->BeginAddress, .EndRva = function->EndAddress};
    }


    [[nodiscard]] std::uint8_t ByteAt(const std::byte* address) noexcept
    {
        return std::to_integer<std::uint8_t>(*address);
    }

    struct EnhancedReceiverShape final
    {
        std::size_t Length{};
        std::uint8_t GroupRegister{};
        bool WideImmediate{};
    };

    [[nodiscard]] EnhancedReceiverShape DecodeEnhancedComparison(
        const std::byte* address,
        std::size_t remaining) noexcept
    {
        if (remaining < 8)
        {
            return {};
        }

        std::size_t cursor = 0;
        std::uint8_t rex = 0;
        if ((ByteAt(address) & 0xF0u) == 0x40u)
        {
            rex = ByteAt(address);
            ++cursor;
        }

        if (remaining < cursor + 7)
        {
            return {};
        }

        const std::uint8_t opcode = ByteAt(address + cursor++);
        if (opcode != 0x83u && opcode != 0x81u)
        {
            return {};
        }
        const std::uint8_t modrm = ByteAt(address + cursor++);
        const std::uint8_t mode = modrm >> 6;
        std::uint8_t base = modrm & 7u;
        if (((modrm >> 3) & 7u) != 7u || mode != 2u)
        {
            return {};
        }
        if (base == 4u)
        {
            if (remaining <= cursor)
            {
                return {};
            }
            const std::uint8_t sib = ByteAt(address + cursor++);
            if (((sib >> 3) & 7u) != 4u)
            {
                return {};
            }
            base = sib & 7u;
        }

        const std::size_t immediate = opcode == 0x81u ? 4u : 1u;
        if (remaining < cursor + 4u + immediate)
        {
            return {};
        }
        cursor += 4u + immediate;
        return {.Length = cursor, .GroupRegister = static_cast<std::uint8_t>(base + ((rex & 1u) ? 8u : 0u)),
            .WideImmediate = opcode == 0x81u};
    }

    [[nodiscard]] bool IsEnhancedGroupTransfer(
        const std::byte* address,
        std::size_t available,
        std::uint8_t source) noexcept
    {
        if (available < 3 || (ByteAt(address) & 0xF8u) != 0x48u)
        {
            return false;
        }
        const std::uint8_t rex = ByteAt(address);
        const std::uint8_t opcode = ByteAt(address + 1);
        const std::uint8_t modrm = ByteAt(address + 2);
        if ((modrm & 0xC0u) != 0xC0u || (rex & 0x08u) == 0)
        {
            return false;
        }
        const std::uint8_t lowSource = source & 7u;
        const bool highSource = source >= 8u;
        if (opcode == 0x8Bu)
        {
            return ((modrm >> 3) & 7u) == 1u &&
                ((rex & 4u) == 0) &&
                (modrm & 7u) == lowSource &&
                (((rex & 1u) != 0) == highSource);
        }
        if (opcode == 0x89u)
        {
            return (modrm & 7u) == 1u &&
                ((rex & 1u) == 0) &&
                ((modrm >> 3) & 7u) == lowSource &&
                (((rex & 4u) != 0) == highSource);
        }
        return false;
    }

    [[nodiscard]] const std::byte* ResolveEnhancedCodeReference(
        ImageView image,
        const std::byte* instruction) noexcept
    {
        if (!Contains(image, instruction, 5))
        {
            return nullptr;
        }

        std::int64_t destination = 0;
        if (ByteAt(instruction) == 0xE8u || ByteAt(instruction) == 0xE9u)
        {
            destination = static_cast<std::int64_t>(instruction - image.Base) +
                5 + ReadInt32(instruction + 1);
        }
        else if (Contains(image, instruction, 6) &&
            ByteAt(instruction) == 0xFFu &&
            (ByteAt(instruction + 1) == 0x15u ||
             ByteAt(instruction + 1) == 0x25u))
        {
            const std::int64_t slotOffset =
                static_cast<std::int64_t>(instruction - image.Base) +
                6 + ReadInt32(instruction + 2);
            if (slotOffset < 0 ||
                static_cast<std::uint64_t>(slotOffset) > image.Size ||
                sizeof(std::uintptr_t) > image.Size -
                    static_cast<std::size_t>(slotOffset))
            {
                return nullptr;
            }
            std::uintptr_t pointerValue = 0;
            if (!ReadImageBytes(image, reinterpret_cast<std::uintptr_t>(
                    image.Base + slotOffset), &pointerValue, sizeof(pointerValue), false))
                return nullptr;
            const auto base = reinterpret_cast<std::uintptr_t>(image.Base);
            if (pointerValue < base || pointerValue - base >= image.Size)
            {
                return nullptr;
            }
            destination = static_cast<std::int64_t>(pointerValue - base);
        }
        else
        {
            return nullptr;
        }

        if (destination < 0 ||
            static_cast<std::uint64_t>(destination) >= image.Size)
        {
            return nullptr;
        }
        return image.Base + destination;
    }

    struct EnhancedReceiverCandidate final
    {
        const std::byte* Entry{};
        const std::byte* Callee{};
        const std::byte* Comparison{};
        const std::byte* Transfer{};
        const std::byte* Callsite{};
        std::uint8_t GroupRegister{};
        bool WideImmediate{};
        bool Indirect{};
    };

    struct EnhancedCallResolution final
    {
        const std::byte* Callee{};
        const std::byte* Transfer{};
        const std::byte* Callsite{};
        bool Indirect{};
    };

    [[nodiscard]] const std::byte* ResolveEnhancedCallableTarget(
        ImageView image,
        const std::byte* instruction) noexcept
    {
        const auto* target = ResolveEnhancedCodeReference(image, instruction);
        if (target == nullptr) return nullptr;
        const auto trace = CEventGenerator::MethodTrace::Resolve(
            reinterpret_cast<std::uintptr_t>(target),
            [image](std::uintptr_t address, void* bytes, std::size_t size) noexcept
            { return ReadImageBytes(image, address, bytes, size, true); },
            [image](std::uintptr_t address, std::uintptr_t& pointer) noexcept
            { return ReadImageBytes(image, address, &pointer, sizeof(pointer), false); });
        if (trace.Reason != CEventGenerator::MethodTrace::Stop::Body)
            return nullptr;
        target = reinterpret_cast<const std::byte*>(trace.Body);
        const auto function = ResolveRuntimeFunction(image, target);
        return function && target == image.Base + function.BeginRva ? target : nullptr;
    }

    [[nodiscard]] EnhancedCallResolution FindEnhancedReceiverCallee(
        ImageView image,
        const std::byte* address,
        std::size_t position,
        std::uint8_t group,
        bool allowPointerFallback, const std::byte* readableEnd) noexcept
    {
        const RuntimeFunctionView outer = ResolveRuntimeFunction(image, address);
        if (!outer)
        {
            return {};
        }
        const std::byte* limit = std::min(image.Base + outer.EndRva, readableEnd);
        const std::byte* branch = address + position;
        const std::byte* lastBranch = branch + 12;
        for (; branch < limit && branch < lastBranch; ++branch)
        {
            std::size_t branchLength = 0;
            if (ByteAt(branch) == 0x75u)
            {
                branchLength = 2;
            }
            else if (branch + 1 < limit && ByteAt(branch) == 0x0Fu &&
                     ByteAt(branch + 1) == 0x85u)
            {
                branchLength = 6;
            }
            if (branchLength == 0 || branch + branchLength > limit)
            {
                continue;
            }

            const std::byte* afterBranch = branch + branchLength;
            const std::byte* transferLimit = afterBranch + 24;
            for (const std::byte* transfer = afterBranch;
                 transfer + 3 <= limit && transfer < transferLimit; ++transfer)
            {
                if (!IsEnhancedGroupTransfer(transfer,
                    static_cast<std::size_t>(limit - transfer), group))
                {
                    continue;
                }
                const std::byte* callLimit = transfer + 24;
                for (const std::byte* call = transfer + 3;
                     call + 5 <= limit && call < callLimit; ++call)
                {
                    const bool direct = ByteAt(call) == 0xE8u;
                    const bool pointer = allowPointerFallback &&
                        call + 6 <= limit && ByteAt(call) == 0xFFu &&
                        ByteAt(call + 1) == 0x15u;
                    if (direct || pointer)
                    {
                        if (const std::byte* target =
                            ResolveEnhancedCallableTarget(image, call))
                        {
                            return {.Callee = target, .Transfer = transfer, .Callsite = call, .Indirect = pointer};
                        }
                    }
                }
            }
        }
        return {};
    }

    [[nodiscard]] std::vector<EnhancedReceiverCandidate> FindEnhancedReceivers(
        ImageView image,
        bool wideImmediate,
        std::size_t maximum,
        bool allowPointerFallback)
    {
        std::vector<EnhancedReceiverCandidate> result;
        result.reserve(maximum + 1);
        if (image.Base == nullptr || image.Size < 40)
        {
            return result;
        }
        for (const auto& range : ExecutableScanRanges(image))
        {
            for (std::size_t offset = 0; offset + 40 < range.Size; ++offset)
            {
                if ((offset & 0xffffu) == 0) CheckScanAuthority();
                const std::uint8_t first = ByteAt(range.Base + offset);
                if (first != 0x81u && first != 0x83u &&
                    (first & 0xF0u) != 0x40u)
                {
                    continue;
                }
                const auto decoded = DecodeEnhancedComparison(
                    range.Base + offset, range.Size - offset);
                if (decoded.Length == 0 || decoded.WideImmediate != wideImmediate)
                {
                    continue;
                }
                const EnhancedCallResolution resolution = FindEnhancedReceiverCallee(
                    image, range.Base + offset, decoded.Length,
                    decoded.GroupRegister, allowPointerFallback, range.Base + range.Size);
                if (resolution.Callee == nullptr)
                {
                    continue;
                }
                const RuntimeFunctionView function =
                    ResolveRuntimeFunction(image, range.Base + offset);
                if (!function)
                {
                    continue;
                }
                const std::byte* entry = image.Base + function.BeginRva;
                const bool duplicate = std::ranges::any_of(result,
                    [&](const EnhancedReceiverCandidate& candidate)
                    {
                        return candidate.Entry == entry &&
                            candidate.Callee == resolution.Callee;
                    });
                if (!duplicate)
                {
                    result.push_back({.Entry = entry, .Callee = resolution.Callee,
                        .Comparison = range.Base + offset, .Transfer = resolution.Transfer, .Callsite = resolution.Callsite,
                        .GroupRegister = decoded.GroupRegister, .WideImmediate = decoded.WideImmediate,
                        .Indirect = resolution.Indirect});
                    if (result.size() > maximum)
                    {
                        return result;
                    }
                }
            }
        }
        return result;
    }

    struct EnhancedSecondArgumentObservation final
    {
        std::uint32_t State{};
        std::uint32_t WriteRva{};
    };

    [[nodiscard]] EnhancedSecondArgumentObservation ObserveEnhancedSecondArgument(
        ImageView image, const EnhancedReceiverCandidate& candidate) noexcept
    {
        EnhancedSecondArgumentObservation result{};
        if (candidate.Transfer == nullptr || candidate.Callsite == nullptr ||
            candidate.Transfer >= candidate.Callsite ||
            !Contains(image, candidate.Transfer, 1) ||
            !Contains(image, candidate.Callsite, 1))
        {
            return result;
        }
        const auto extent = static_cast<std::size_t>(
            candidate.Callsite - candidate.Transfer);
        if (extent > 64u)
        {
            return result;
        }
        const std::byte* cursor = candidate.Transfer;
        for (std::uint32_t instructions = 0;
             cursor < candidate.Callsite && instructions < 20u; ++instructions)
        {
            const auto remaining = static_cast<std::size_t>(
                candidate.Callsite - cursor);
            std::array<std::uint8_t, 15> bytes{};
            const auto available = std::min(bytes.size(), remaining);
            std::memcpy(bytes.data(), cursor, available);
            hde64s instruction{};
            const unsigned int length = hde64_disasm(bytes.data(), &instruction);
            if (length == 0u || length > available ||
                (instruction.flags & F_ERROR) != 0u)
            {
                return {};
            }
            const auto opcode = instruction.opcode;
            if (opcode == 0xE8u || opcode == 0xE9u || opcode == 0xEBu ||
                (opcode >= 0x70u && opcode <= 0x7Fu) ||
                (opcode >= 0xE0u && opcode <= 0xE3u) ||
                (opcode == 0x0Fu && instruction.opcode2 >= 0x80u &&
                 instruction.opcode2 <= 0x8Fu) || opcode == 0xFFu)
            {
                return {};
            }
            const bool modrm = (instruction.flags & F_MODRM) != 0u;
            const bool rdxReg = modrm && instruction.rex_r == 0u &&
                instruction.modrm_reg == 2u;
            const bool rdxRm = modrm && instruction.rex_b == 0u &&
                instruction.modrm_rm == 2u && instruction.modrm_mod == 3u;
            std::uint32_t newState = 0u;
            bool written = false;
            if (rdxRm && ((opcode == 0x31u && rdxReg) ||
                          (opcode == 0x29u && rdxReg)))
            {
                newState = 1u;
                written = true;
            }
            else if (rdxReg && instruction.modrm_mod == 3u &&
                ((opcode == 0x33u && rdxRm) ||
                 (opcode == 0x2Bu && rdxRm)))
            {
                newState = 1u;
                written = true;
            }
            else if (opcode == 0xBAu && instruction.rex_b == 0u)
            {
                newState = instruction.rex_w == 0u &&
                    (instruction.flags & F_IMM32) != 0u &&
                    instruction.imm.imm32 == 0u ? 1u : 0u;
                written = true;
            }
            else if ((opcode == 0x8Bu || opcode == 0x8Du) && rdxReg)
            {
                newState = instruction.rex_w == 0u ? 0u :
                    opcode == 0x8Du || instruction.modrm_mod != 3u ? 3u : 2u;
                written = true;
            }
            else if (opcode == 0x89u && rdxRm)
            {
                newState = instruction.rex_w != 0u ? 2u : 0u;
                written = true;
            }
            else if (rdxRm && (opcode == 0x01u || opcode == 0x09u ||
                opcode == 0x21u || opcode == 0x29u || opcode == 0x31u ||
                opcode == 0x81u || opcode == 0x83u || opcode == 0xC7u))
            {
                written = true;
            }
            else if (rdxReg && (opcode == 0x03u || opcode == 0x0Bu ||
                opcode == 0x23u || opcode == 0x2Bu || opcode == 0x33u))
            {
                written = true;
            }
            if (written)
            {
                result.State = newState;
                result.WriteRva = static_cast<std::uint32_t>(cursor - image.Base);
            }
            cursor += length;
        }
        if (cursor != candidate.Callsite)
        {
            return {};
        }
        return result;
    }

    void RecordEnhancedOutgoingAbi(
        ImageView image,
        const std::vector<EnhancedReceiverCandidate>& input,
        std::uint32_t kind,
        CEventGenerator::EventLocatorDiagnostics& diagnostics)
    {
        for (const auto& candidate : input)
        {
            const auto abi = ObserveEnhancedSecondArgument(image, candidate);
            if (abi.State == 1u)
            {
                if (kind == 1u) ++diagnostics.EnhancedHybridPedOutgoingZero;
                else ++diagnostics.EnhancedHybridGlobalOutgoingZero;
            }
            if (abi.State == 2u)
            {
                if (kind == 1u) ++diagnostics.EnhancedHybridPedForwarded;
                else ++diagnostics.EnhancedHybridGlobalForwarded;
            }
            if (abi.State == 3u)
            {
                if (kind == 1u) ++diagnostics.EnhancedHybridPedAddressDerived;
                else ++diagnostics.EnhancedHybridGlobalAddressDerived;
            }
            if (abi.State != 0u)
            {
                const std::uint32_t stateQuota = kind == 1u
                    ? 4u : (abi.State == 3u ? 2u : 3u);
                std::uint32_t sameStateCount = 0;
                for (std::uint32_t j = 0;
                     j < diagnostics.EnhancedHybridAbiSampleCount; ++j)
                {
                    const auto& sample = diagnostics.EnhancedHybridAbiSamples[j];
                    if (sample.Kind == kind && sample.State == abi.State)
                    {
                        ++sameStateCount;
                    }
                }
                const std::uint32_t index = sameStateCount < stateQuota &&
                    diagnostics.EnhancedHybridAbiSampleCount <
                        diagnostics.EnhancedHybridAbiSamples.size()
                    ? diagnostics.EnhancedHybridAbiSampleCount++ : UINT32_MAX;
                if (index != UINT32_MAX)
                {
                    auto& entry = diagnostics.EnhancedHybridAbiSamples[index];
                    entry.EntryRva = static_cast<std::uint32_t>(
                        candidate.Entry - image.Base);
                    entry.CallsiteRva = static_cast<std::uint32_t>(
                        candidate.Callsite - image.Base);
                    entry.CalleeRva = static_cast<std::uint32_t>(
                        candidate.Callee - image.Base);
                    entry.LastRdxWriteRva = abi.WriteRva;
                    entry.ContextRva = static_cast<std::uint32_t>(
                        candidate.Transfer - image.Base);
                    const auto available = image.Size - entry.ContextRva;
                    const auto windowLength = static_cast<std::size_t>(
                        candidate.Callsite - candidate.Transfer) +
                        (candidate.Indirect ? 6u : 5u);
                    entry.ContextLength = static_cast<std::uint32_t>(
                        std::min({entry.Context.size(), available, windowLength}));
                    std::memcpy(entry.Context.data(),
                        image.Base + entry.ContextRva, entry.ContextLength);
                    entry.Kind = kind;
                    entry.State = abi.State;
                }
            }
        }
    }

    struct EnhancedReceiverTriplet final
    {
        std::array<const std::byte*, 3> Entries{};
        const std::byte* Callee{};
        std::uint32_t UniqueGroups{};
    };

    [[nodiscard]] EnhancedReceiverTriplet CorrelateEnhancedReceivers(
        const std::vector<EnhancedReceiverCandidate>& ped,
        const std::vector<EnhancedReceiverCandidate>& global,
        bool complete) noexcept
    {
        EnhancedReceiverTriplet result{};
        if (!complete)
        {
            return result;
        }
        for (const auto& source : global)
        {
            const std::byte* callee = source.Callee;
            std::array<const std::byte*, 3> unique{};
            std::size_t pedCount = 0;
            for (const auto& candidate : ped)
            {
                if (candidate.Callee != callee)
                {
                    continue;
                }
                if (pedCount < 3 &&
                    std::find(unique.begin(), unique.begin() + pedCount,
                        candidate.Entry) == unique.begin() + pedCount)
                {
                    unique[pedCount++] = candidate.Entry;
                }
                if (pedCount > 2)
                {
                    break;
                }
            }
            if (pedCount != 2)
            {
                continue;
            }
            const std::byte* third = source.Entry;
            if (third == unique[0] || third == unique[1])
            {
                continue;
            }
            std::size_t globalCount = 0;
            for (const auto& candidate : global)
            {
                if (candidate.Callee == callee &&
                    candidate.Entry != third)
                {
                    ++globalCount;
                    break;
                }
            }
            if (globalCount != 0)
            {
                continue;
            }
            ++result.UniqueGroups;
            if (result.UniqueGroups == 1)
            {
                result.Entries = {unique[0], unique[1], third};
                result.Callee = callee;
            }
        }
        if (result.UniqueGroups != 1)
        {
            result.Entries = {};
            result.Callee = nullptr;
        }
        return result;
    }

    struct IncomingCallTrace final
    {
        std::uint32_t Boundary{};
        std::uint32_t Branches{};
        std::uint32_t RcxState{};
        std::uint32_t RdxState{};
        std::uint32_t RcxWriteOffset{UINT32_MAX};
        std::uint32_t RdxWriteOffset{UINT32_MAX};
    };

    [[nodiscard]] IncomingCallTrace TraceIncomingCallerCode(
        const std::byte* code, std::size_t callOffset) noexcept
    {
        IncomingCallTrace trace{};
        if (code == nullptr || callOffset > 32768u)
        {
            return trace;
        }
        std::size_t cursor = 0u;
        while (cursor < callOffset)
        {
            const auto available = std::min<std::size_t>(
                15u, callOffset - cursor);
            std::array<std::uint8_t, 15> bytes{};
            std::memcpy(bytes.data(), code + cursor, available);
            hde64s instruction{};
            const auto length = hde64_disasm(bytes.data(), &instruction);
            if (length == 0u || length > available ||
                (instruction.flags & F_ERROR) != 0u ||
                instruction.opcode == 0xCCu)
            {
                return trace;
            }
            const auto op = instruction.opcode;
            const bool modrm = (instruction.flags & F_MODRM) != 0u;
            const auto reg = static_cast<std::uint32_t>(
                instruction.modrm_reg + (instruction.rex_r != 0u ? 8u : 0u));
            const auto rm = static_cast<std::uint32_t>(
                instruction.modrm_rm + (instruction.rex_b != 0u ? 8u : 0u));
            const bool registerRm = modrm && instruction.modrm_mod == 3u;
            const auto write = [&](std::uint32_t destination,
                                   std::uint32_t state)
            {
                if (destination == 1u)
                {
                    trace.RcxState = state;
                    trace.RcxWriteOffset = static_cast<std::uint32_t>(cursor);
                }
                else if (destination == 2u)
                {
                    trace.RdxState = state;
                    trace.RdxWriteOffset = static_cast<std::uint32_t>(cursor);
                }
            };
            const auto invalidate = [&]
            {
                trace.RcxState = trace.RdxState = 0u;
                trace.RcxWriteOffset = trace.RdxWriteOffset = UINT32_MAX;
            };
            const bool conditional =
                (op >= 0x70u && op <= 0x7Fu) ||
                (op >= 0xE0u && op <= 0xE3u) ||
                (op == 0x0Fu && instruction.opcode2 >= 0x80u &&
                 instruction.opcode2 <= 0x8Fu);
            const bool transfer = op == 0xE8u || op == 0xE9u ||
                op == 0xEBu || op == 0xFFu || conditional;
            if (transfer)
            {
                ++trace.Branches;
                invalidate();
            }
            else if (op == 0x8Bu && modrm)
            {
                write(reg, instruction.rex_w != 0u
                    ? (registerRm ? 2u : 3u) : 0u);
            }
            else if (op == 0x8Du && modrm)
            {
                write(reg, instruction.rex_w != 0u ? 3u : 0u);
            }
            else if (op == 0x89u && registerRm)
            {
                write(rm, instruction.rex_w != 0u ? 2u : 0u);
            }
            else if ((op == 0x31u || op == 0x29u) && registerRm)
            {
                write(rm, reg == rm ? 1u : 0u);
            }
            else if ((op == 0x33u || op == 0x2Bu) && registerRm)
            {
                write(reg, reg == rm ? 1u : 0u);
            }
            else if ((op >= 0xB8u && op <= 0xBFu))
            {
                const auto dest = static_cast<std::uint32_t>(
                    op - 0xB8u + (instruction.rex_b != 0u ? 8u : 0u));
                const bool zero = (instruction.flags & F_IMM64) != 0u
                    ? instruction.imm.imm64 == 0u
                    : (instruction.flags & F_IMM32) != 0u &&
                      instruction.imm.imm32 == 0u;
                write(dest, zero ? 1u : 4u);
            }
            else if (op == 0xC7u && registerRm &&
                     instruction.modrm_reg == 0u)
            {
                write(rm, instruction.imm.imm32 == 0u ? 1u : 4u);
            }
            else if (op == 0x81u || op == 0x83u || op == 0x01u ||
                     op == 0x09u || op == 0x21u || op == 0x29u ||
                     op == 0x31u || op == 0xC1u || op == 0xD1u)
            {
                if (registerRm && !(op == 0x81u &&
                    instruction.modrm_reg == 7u))
                {
                    write(rm, 0u);
                }
            }
            else if (op == 0x03u || op == 0x0Bu || op == 0x23u ||
                     op == 0x2Bu || op == 0x33u)
            {
                if (modrm) write(reg, 0u);
            }
            else if (op >= 0x58u && op <= 0x5Fu)
            {
                write(static_cast<std::uint32_t>(
                    op - 0x58u + (instruction.rex_b != 0u ? 8u : 0u)), 0u);
            }
            else if (op == 0xC3u || op == 0xC2u || op == 0xCBu ||
                     op == 0xCAu)
            {
                return trace;
            }
            cursor += length;
        }
        std::array<std::uint8_t, 15> bytes{};
        std::memcpy(bytes.data(), code + callOffset, 5u);
        hde64s call{};
        const auto callLength = hde64_disasm(bytes.data(), &call);
        if (cursor == callOffset && callLength == 5u &&
            call.opcode == 0xE8u && (call.flags & F_ERROR) == 0u)
        {
            trace.Boundary = 1u;
            if (trace.RcxWriteOffset == UINT32_MAX ||
                callOffset - trace.RcxWriteOffset > 96u)
            {
                trace.RcxState = 0u;
                trace.RcxWriteOffset = UINT32_MAX;
            }
            if (trace.RdxWriteOffset == UINT32_MAX ||
                callOffset - trace.RdxWriteOffset > 96u)
            {
                trace.RdxState = 0u;
                trace.RdxWriteOffset = UINT32_MAX;
            }
        }
        return trace;
    }

    struct IncomingCfgTrace final
    {
        std::uint32_t Boundary{};
        std::uint32_t Instructions{};
        std::uint32_t Edges{};
        std::uint32_t UnknownExits{};
    };

    [[nodiscard]] IncomingCfgTrace TraceIncomingCallerGraph(
        const std::byte* code, std::size_t functionSize,
        std::size_t callOffset)
    {
        IncomingCfgTrace result{};
        if (code == nullptr || callOffset >= functionSize ||
            callOffset >= 32768u)
        {
            return result;
        }
        functionSize = std::min<std::size_t>(functionSize, 32768u);
        std::vector<std::uint8_t> visited(functionSize);
        std::vector<std::uint32_t> pending{0u};
        while (!pending.empty() && result.Instructions < 16384u)
        {
            std::size_t cursor = pending.back();
            pending.pop_back();
            while (cursor < functionSize && !visited[cursor] &&
                   result.Instructions < 16384u)
            {
                visited[cursor] = 1u;
                ++result.Instructions;
                const auto available = std::min<std::size_t>(
                    15u, functionSize - cursor);
                std::array<std::uint8_t, 15> bytes{};
                std::memcpy(bytes.data(), code + cursor, available);
                hde64s instruction{};
                const auto length = hde64_disasm(bytes.data(), &instruction);
                if (length == 0u || length > available ||
                    (instruction.flags & F_ERROR) != 0u)
                {
                    ++result.UnknownExits;
                    break;
                }
                const auto op = instruction.opcode;
                if (cursor == callOffset && op == 0xE8u && length == 5u)
                {
                    result.Boundary = 1u;
                    return result;
                }
                if (op == 0xC3u || op == 0xC2u || op == 0xCBu ||
                    op == 0xCAu || op == 0xCCu ||
                    (op == 0x0Fu && instruction.opcode2 == 0x0Bu))
                {
                    break;
                }
                const bool conditional =
                    (op >= 0x70u && op <= 0x7Fu) ||
                    (op >= 0xE0u && op <= 0xE3u) ||
                    (op == 0x0Fu && instruction.opcode2 >= 0x80u &&
                     instruction.opcode2 <= 0x8Fu);
                const bool directJump = op == 0xE9u || op == 0xEBu;
                if (conditional || directJump)
                {
                    const bool shortDisplacement =
                        (op >= 0x70u && op <= 0x7Fu) ||
                        (op >= 0xE0u && op <= 0xE3u) || op == 0xEBu;
                    const auto displacement = shortDisplacement
                        ? static_cast<std::int64_t>(
                            static_cast<std::int8_t>(instruction.imm.imm8))
                        : static_cast<std::int64_t>(
                            static_cast<std::int32_t>(instruction.imm.imm32));
                    const auto target = static_cast<std::int64_t>(cursor) +
                        static_cast<std::int64_t>(length) + displacement;
                    ++result.Edges;
                    if (target >= 0 &&
                        static_cast<std::uint64_t>(target) < functionSize)
                    {
                        if (!visited[static_cast<std::size_t>(target)])
                        {
                            pending.push_back(static_cast<std::uint32_t>(target));
                        }
                    }
                    else
                    {
                        ++result.UnknownExits;
                    }
                    if (directJump)
                    {
                        break;
                    }
                }
                if (op == 0xFFu &&
                    (instruction.flags & F_MODRM) != 0u &&
                    (instruction.modrm_reg == 4u ||
                     instruction.modrm_reg == 5u))
                {
                    ++result.UnknownExits;
                    break;
                }
                if (op == 0xEAu)
                {
                    ++result.UnknownExits;
                    break;
                }
                cursor += length;
            }
        }
        if (!pending.empty())
        {
            ++result.UnknownExits;
        }
        return result;
    }

    struct IncomingCfgArgumentTrace final
    {
        std::uint32_t Boundary{};
        std::uint32_t Visits{};
        std::uint32_t Edges{};
        std::uint32_t UnknownExits{};
        std::uint32_t RcxMask{};
        std::uint32_t RdxMask{};
        std::uint32_t RcxWriteOffset{UINT32_MAX};
        std::uint32_t RdxWriteOffset{UINT32_MAX};
    };

    struct IncomingCfgRegisterState final
    {
        std::uint32_t RcxMask{16u};
        std::uint32_t RdxMask{16u};
        std::uint32_t RcxWriteOffset{UINT32_MAX};
        std::uint32_t RdxWriteOffset{UINT32_MAX};
    };

    [[nodiscard]] IncomingCfgArgumentTrace TraceIncomingCallerArgumentsGraph(
        const std::byte* code, std::size_t functionSize,
        std::size_t callOffset)
    {
        IncomingCfgArgumentTrace result{};
        if (code == nullptr || callOffset >= functionSize ||
            callOffset >= 32768u)
        {
            return result;
        }
        functionSize = std::min<std::size_t>(functionSize, 32768u);
        std::vector<IncomingCfgRegisterState> entries(functionSize);
        std::vector<std::uint8_t> seen(functionSize);
        std::vector<std::uint32_t> pending;
        const auto merge = [](IncomingCfgRegisterState& destination,
                              const IncomingCfgRegisterState& source)
        {
            const auto old = destination;
            destination.RcxMask |= source.RcxMask;
            destination.RdxMask |= source.RdxMask;
            if (destination.RcxWriteOffset != source.RcxWriteOffset)
                destination.RcxWriteOffset = UINT32_MAX;
            if (destination.RdxWriteOffset != source.RdxWriteOffset)
                destination.RdxWriteOffset = UINT32_MAX;
            return destination.RcxMask != old.RcxMask ||
                destination.RdxMask != old.RdxMask ||
                destination.RcxWriteOffset != old.RcxWriteOffset ||
                destination.RdxWriteOffset != old.RdxWriteOffset;
        };
        const auto enqueue = [&](std::size_t offset,
                                 const IncomingCfgRegisterState& state)
        {
            if (offset >= functionSize)
            {
                ++result.UnknownExits;
                return;
            }
            if (seen[offset] == 0u)
            {
                seen[offset] = 1u;
                entries[offset] = state;
                pending.push_back(static_cast<std::uint32_t>(offset));
            }
            else if (merge(entries[offset], state))
            {
                pending.push_back(static_cast<std::uint32_t>(offset));
            }
        };
        enqueue(0u, IncomingCfgRegisterState{});
        while (!pending.empty() && result.Visits < 32768u)
        {
            const auto offset = pending.back();
            pending.pop_back();
            auto state = entries[offset];
            ++result.Visits;
            const auto available = std::min<std::size_t>(
                15u, functionSize - offset);
            std::array<std::uint8_t, 15> bytes{};
            std::memcpy(bytes.data(), code + offset, available);
            hde64s instruction{};
            const auto length = hde64_disasm(bytes.data(), &instruction);
            if (length == 0u || length > available ||
                (instruction.flags & F_ERROR) != 0u)
            {
                ++result.UnknownExits;
                continue;
            }
            const auto op = instruction.opcode;
            if (offset == callOffset && op == 0xE8u && length == 5u)
            {
                if (result.Boundary == 0u)
                {
                    result.Boundary = 1u;
                    result.RcxMask = state.RcxMask;
                    result.RdxMask = state.RdxMask;
                    result.RcxWriteOffset = state.RcxWriteOffset;
                    result.RdxWriteOffset = state.RdxWriteOffset;
                }
                else
                {
                    IncomingCfgRegisterState accumulated{
                        .RcxMask = result.RcxMask, .RdxMask = result.RdxMask,
                        .RcxWriteOffset = result.RcxWriteOffset, .RdxWriteOffset = result.RdxWriteOffset};
                    merge(accumulated, state);
                    result.RcxMask = accumulated.RcxMask;
                    result.RdxMask = accumulated.RdxMask;
                    result.RcxWriteOffset = accumulated.RcxWriteOffset;
                    result.RdxWriteOffset = accumulated.RdxWriteOffset;
                }
                continue;
            }
            if (op == 0xC3u || op == 0xC2u || op == 0xCBu ||
                op == 0xCAu || op == 0xCCu ||
                (op == 0x0Fu && instruction.opcode2 == 0x0Bu))
            {
                continue;
            }
            const bool modrm = (instruction.flags & F_MODRM) != 0u;
            const auto reg = static_cast<std::uint32_t>(
                instruction.modrm_reg + (instruction.rex_r != 0u ? 8u : 0u));
            const auto rm = static_cast<std::uint32_t>(
                instruction.modrm_rm + (instruction.rex_b != 0u ? 8u : 0u));
            const bool registerRm = modrm && instruction.modrm_mod == 3u;
            const auto write = [&](std::uint32_t destination,
                                   std::uint32_t mask)
            {
                if (destination == 1u)
                {
                    state.RcxMask = mask;
                    state.RcxWriteOffset = static_cast<std::uint32_t>(offset);
                }
                else if (destination == 2u)
                {
                    state.RdxMask = mask;
                    state.RdxWriteOffset = static_cast<std::uint32_t>(offset);
                }
            };
            if (op == 0x8Bu && modrm)
            {
                write(reg, instruction.rex_w != 0u ?
                    (registerRm ? 2u : 4u) : 16u);
            }
            else if (op == 0x8Du && modrm)
            {
                write(reg, instruction.rex_w != 0u ? 4u : 16u);
            }
            else if (op == 0x89u && registerRm)
            {
                write(rm, instruction.rex_w != 0u ? 2u : 16u);
            }
            else if ((op == 0x31u || op == 0x29u) && registerRm)
            {
                write(rm, reg == rm ? 1u : 16u);
            }
            else if ((op == 0x33u || op == 0x2Bu) && registerRm)
            {
                write(reg, reg == rm ? 1u : 16u);
            }
            else if (op >= 0xB8u && op <= 0xBFu)
            {
                const auto destination = static_cast<std::uint32_t>(
                    op - 0xB8u + (instruction.rex_b != 0u ? 8u : 0u));
                const bool zero = (instruction.flags & F_IMM64) != 0u
                    ? instruction.imm.imm64 == 0u
                    : (instruction.flags & F_IMM32) != 0u &&
                      instruction.imm.imm32 == 0u;
                write(destination, zero ? 1u : 8u);
            }
            else if (op == 0xC7u && registerRm &&
                     instruction.modrm_reg == 0u)
            {
                write(rm, instruction.imm.imm32 == 0u ? 1u : 8u);
            }
            else if (op >= 0x58u && op <= 0x5Fu)
            {
                write(static_cast<std::uint32_t>(
                    op - 0x58u + (instruction.rex_b != 0u ? 8u : 0u)), 16u);
            }
            else if ((op == 0x81u || op == 0x83u || op == 0x01u ||
                      op == 0x09u || op == 0x21u || op == 0x29u ||
                      op == 0x31u || op == 0xC1u || op == 0xD1u ||
                      op == 0x87u) && registerRm)
            {
                if (!((op == 0x81u || op == 0x83u) &&
                      instruction.modrm_reg == 7u))
                    write(rm, 16u);
                if (op == 0x87u) write(reg, 16u);
            }
            else if ((op == 0x03u || op == 0x0Bu || op == 0x23u ||
                      op == 0x2Bu || op == 0x33u) && modrm)
            {
                write(reg, 16u);
            }
            const bool conditional =
                (op >= 0x70u && op <= 0x7Fu) ||
                (op >= 0xE0u && op <= 0xE3u) ||
                (op == 0x0Fu && instruction.opcode2 >= 0x80u &&
                 instruction.opcode2 <= 0x8Fu);
            const bool directJump = op == 0xE9u || op == 0xEBu;
            if (conditional || directJump)
            {
                const bool shortDisplacement =
                    (op >= 0x70u && op <= 0x7Fu) ||
                    (op >= 0xE0u && op <= 0xE3u) || op == 0xEBu;
                const auto displacement = shortDisplacement
                    ? static_cast<std::int64_t>(
                        static_cast<std::int8_t>(instruction.imm.imm8))
                    : static_cast<std::int64_t>(
                        static_cast<std::int32_t>(instruction.imm.imm32));
                const auto target = static_cast<std::int64_t>(offset) +
                    static_cast<std::int64_t>(length) + displacement;
                ++result.Edges;
                if (target >= 0 &&
                    static_cast<std::uint64_t>(target) < functionSize)
                    enqueue(static_cast<std::size_t>(target), state);
                else
                    ++result.UnknownExits;
                if (directJump) continue;
            }
            if (op == 0xFFu && modrm &&
                (instruction.modrm_reg == 4u ||
                 instruction.modrm_reg == 5u))
            {
                ++result.UnknownExits;
                continue;
            }
            if (op == 0xEAu)
            {
                ++result.UnknownExits;
                continue;
            }
            if (op == 0xE8u ||
                (op == 0xFFu && modrm &&
                 (instruction.modrm_reg == 2u ||
                  instruction.modrm_reg == 3u)))
            {
                state.RcxMask = state.RdxMask = 16u;
                state.RcxWriteOffset = state.RdxWriteOffset =
                    static_cast<std::uint32_t>(offset);
            }
            enqueue(static_cast<std::size_t>(offset) + length, state);
        }
        if (!pending.empty()) ++result.UnknownExits;
        return result;
    }

    void RecordEnhancedInboundCallEvidence(
        ImageView image,
        const EnhancedReceiverTriplet& selected,
        CEventGenerator::EventLocatorDiagnostics& diagnostics)
    {
        if (selected.UniqueGroups != 1u || image.Base == nullptr)
        {
            return;
        }
        const auto base =
            reinterpret_cast<std::uintptr_t>(image.Base);
        const std::uintptr_t limit = base + image.Size;
        if (limit < base)
        {
            return;
        }
        std::array<std::uint32_t, 3> entries{};
        for (std::size_t i = 0; i < entries.size(); ++i)
        {
            if (!Contains(image, selected.Entries[i], 1))
            {
                return;
            }
            entries[i] = static_cast<std::uint32_t>(
                selected.Entries[i] - image.Base);
        }

        for (std::uintptr_t address = base; address < limit;)
        {
            MEMORY_BASIC_INFORMATION info{};
            if (VirtualQuery(reinterpret_cast<const void*>(address),
                    &info, sizeof(info)) != sizeof(info))
            {
                break;
            }
            const auto regionBase =
                reinterpret_cast<std::uintptr_t>(info.BaseAddress);
            const std::uintptr_t regionLimit = regionBase + info.RegionSize;
            if (regionLimit <= address || regionLimit < regionBase)
            {
                break;
            }
            const std::uintptr_t end = std::min(regionLimit, limit);
            const DWORD protection = info.Protect & 0xFFu;
            const bool executable = info.State == MEM_COMMIT &&
                (info.Protect & PAGE_GUARD) == 0u &&
                (protection == PAGE_EXECUTE ||
                 protection == PAGE_EXECUTE_READ ||
                 protection == PAGE_EXECUTE_READWRITE ||
                 protection == PAGE_EXECUTE_WRITECOPY);
            if (executable && end - address >= 5u)
            {
                for (std::uintptr_t current = address;
                     current <= end - 5u; ++current)
                {
                    const auto* instruction =
                        reinterpret_cast<const std::byte*>(current);
                    if (ByteAt(instruction) != 0xE8u)
                    {
                        continue;
                    }
                    const std::int64_t target =
                        static_cast<std::int64_t>(current - base) + 5 +
                        ReadInt32(instruction + 1);
                    if (target < 0 ||
                        static_cast<std::uint64_t>(target) >= image.Size)
                    {
                        continue;
                    }
                    for (std::uint32_t role = 0; role < 3u; ++role)
                    {
                        if (static_cast<std::uint32_t>(target) != entries[role])
                        {
                            continue;
                        }
                        const auto caller = ResolveRuntimeFunction(
                            image, instruction);
                        if (!caller ||
                            static_cast<std::uint64_t>(current - base) + 5u >
                                caller.EndRva)
                        {
                            break;
                        }
                        ++diagnostics.EnhancedIncomingCallCounts[role];
                        IncomingCallTrace trace{};
                        IncomingCfgTrace graph{};
                        IncomingCfgArgumentTrace arguments{};
                        const auto* callerStart = image.Base + caller.BeginRva;
                        MEMORY_BASIC_INFORMATION callerPage{};
                        if (VirtualQuery(callerStart, &callerPage,
                                sizeof(callerPage)) == sizeof(callerPage))
                        {
                            const auto pageBase = reinterpret_cast<std::uintptr_t>(
                                callerPage.BaseAddress);
                            const auto pageLimit = pageBase + callerPage.RegionSize;
                            const DWORD codeProtection = callerPage.Protect & 0xFFu;
                            const bool callerExecutable = callerPage.State == MEM_COMMIT &&
                                (callerPage.Protect & PAGE_GUARD) == 0u &&
                                (codeProtection == PAGE_EXECUTE ||
                                 codeProtection == PAGE_EXECUTE_READ ||
                                 codeProtection == PAGE_EXECUTE_READWRITE ||
                                 codeProtection == PAGE_EXECUTE_WRITECOPY);
                            if (callerExecutable && pageLimit >= pageBase &&
                                pageLimit >= current + 5u)
                            {
                                const auto callOffset = current -
                                    reinterpret_cast<std::uintptr_t>(callerStart);
                                trace = TraceIncomingCallerCode(callerStart,
                                    callOffset);
                                const auto graphLimit = std::min<std::size_t>(
                                    caller.Size(), pageLimit -
                                        reinterpret_cast<std::uintptr_t>(callerStart));
                                graph = TraceIncomingCallerGraph(callerStart,
                                    graphLimit, callOffset);
                                if (graph.Boundary != 0u)
                                    arguments = TraceIncomingCallerArgumentsGraph(
                                        callerStart, graphLimit, callOffset);
                            }
                        }
                        if (graph.Boundary == 1u)
                        {
                            ++diagnostics.EnhancedIncomingCfgCounts[role];
                        }
                        else
                        {
                            ++diagnostics.EnhancedIncomingCfgUnresolvedCounts[role];
                        }
                        if (trace.Boundary == 1u)
                        {
                            ++diagnostics.EnhancedIncomingDecodedCounts[role];
                            if (trace.RdxState == 1u)
                            {
                                ++diagnostics.EnhancedIncomingRdxZeroCounts[role];
                            }
                            else if (trace.RdxState == 2u ||
                                     trace.RdxState == 3u)
                            {
                                ++diagnostics.EnhancedIncomingRdxDataCounts[role];
                            }
                        }
                        else
                        {
                            ++diagnostics.EnhancedIncomingUnresolvedCounts[role];
                        }
                        std::uint32_t shown = 0;
                        for (std::uint32_t i = 0;
                             i < diagnostics.EnhancedIncomingCallSampleCount;
                             ++i)
                        {
                            if (diagnostics.EnhancedIncomingCallSamples[i].Role ==
                                role)
                            {
                                ++shown;
                            }
                        }
                        if (shown >= 6u ||
                            diagnostics.EnhancedIncomingCallSampleCount >=
                                diagnostics.EnhancedIncomingCallSamples.size())
                        {
                            break;
                        }
                        auto& sample = diagnostics.EnhancedIncomingCallSamples[
                            diagnostics.EnhancedIncomingCallSampleCount++];
                        sample.Role = role;
                        sample.CallerRva = caller.BeginRva;
                        sample.CallsiteRva = static_cast<std::uint32_t>(
                            current - base);
                        sample.TargetRva = entries[role];
                        sample.DecodedBoundary = trace.Boundary;
                        sample.CfgBoundary = graph.Boundary;
                        sample.CfgInstructions = graph.Instructions;
                        sample.CfgEdges = graph.Edges;
                        sample.CfgUnknownExits = graph.UnknownExits;
                        sample.CfgArgumentBoundary = arguments.Boundary;
                        sample.CfgArgumentVisits = arguments.Visits;
                        sample.CfgArgumentEdges = arguments.Edges;
                        sample.CfgArgumentUnknownExits = arguments.UnknownExits;
                        sample.CfgRcxMask = arguments.RcxMask;
                        sample.CfgRdxMask = arguments.RdxMask;
                        sample.CfgRcxWriteRva = arguments.Boundary != 0u &&
                            arguments.RcxWriteOffset != UINT32_MAX
                            ? caller.BeginRva + arguments.RcxWriteOffset : 0u;
                        sample.CfgRdxWriteRva = arguments.Boundary != 0u &&
                            arguments.RdxWriteOffset != UINT32_MAX
                            ? caller.BeginRva + arguments.RdxWriteOffset : 0u;
                        if (arguments.Boundary != 0u)
                        {
                            ++diagnostics.EnhancedIncomingCfgArgumentCounts[role];
                            if (arguments.RdxMask == 2u ||
                                arguments.RdxMask == 4u)
                                ++diagnostics.EnhancedIncomingCfgRdxDataCounts[role];
                            if (arguments.RdxMask == 1u)
                                ++diagnostics.EnhancedIncomingCfgRdxZeroCounts[role];
                        }
                        sample.LinearBranches = trace.Branches;
                        sample.RcxState = trace.Boundary ? trace.RcxState : 0u;
                        sample.RdxState = trace.Boundary ? trace.RdxState : 0u;
                        sample.RcxWriteRva = trace.Boundary &&
                            trace.RcxWriteOffset != UINT32_MAX
                            ? caller.BeginRva + trace.RcxWriteOffset : 0u;
                        sample.RdxWriteRva = trace.Boundary &&
                            trace.RdxWriteOffset != UINT32_MAX
                            ? caller.BeginRva + trace.RdxWriteOffset : 0u;
                        const std::uintptr_t windowBegin = std::max(
                            {address, base + caller.BeginRva,
                             current > base + 24u ? current - 24u : base});
                        sample.ContextRva = static_cast<std::uint32_t>(
                            windowBegin - base);
                        sample.ContextLength = static_cast<std::uint32_t>(
                            std::min<std::uintptr_t>(
                                sample.Context.size(), current + 5u - windowBegin));
                        std::memcpy(sample.Context.data(),
                            reinterpret_cast<const void*>(windowBegin),
                            sample.ContextLength);
                        break;
                    }
                }
            }
            address = end;
        }
    }

    void RecordEnhancedReceiverEvidence(
        ImageView image,
        const std::vector<EnhancedReceiverCandidate>& ped,
        const std::vector<EnhancedReceiverCandidate>& global,
        bool pointerFallback,
        CEventGenerator::EventLocatorDiagnostics& diagnostics)
    {
        using namespace CEventGenerator;

        struct CalleeGroup final
        {
            const std::byte* Target{};
            RuntimeFunctionView Function{};
            std::uint32_t PedCount{};
            std::uint32_t GlobalCount{};
        };
        struct ReceiverEvidence final
        {
            const EnhancedReceiverCandidate* Candidate{};
            std::size_t GroupIndex{};
            std::uint32_t Kind{};
        };

        diagnostics.ProducerCandidateCount =
            static_cast<std::uint32_t>(ped.size() + global.size());
        std::vector<CalleeGroup> groups;
        std::vector<ReceiverEvidence> receivers;
        groups.reserve(ped.size() + global.size());
        receivers.reserve(ped.size() + global.size());
        const auto gather = [&](const auto& candidates, std::uint32_t kind)
        {
            for (const auto& candidate : candidates)
            {
                const RuntimeFunctionView function =
                    ResolveRuntimeFunction(image, candidate.Callee);
                if (!function)
                {
                    continue;
                }
                auto found = std::find_if(groups.begin(), groups.end(),
                    [&](const CalleeGroup& group)
                    {
                        return group.Target == candidate.Callee;
                    });
                if (found == groups.end())
                {
                    groups.push_back({candidate.Callee, function});
                    found = groups.end() - 1;
                }
                const auto index = static_cast<std::size_t>(
                    found - groups.begin());
                if (kind == 1u)
                {
                    ++found->PedCount;
                }
                else
                {
                    ++found->GlobalCount;
                }
                receivers.push_back({&candidate, index, kind});
            }
        };
        gather(ped, 1u);
        gather(global, 2u);

        diagnostics.DispatchCalleeCandidateCount =
            static_cast<std::uint32_t>(groups.size());
        diagnostics.EnhancedMixedCalleeCount =
            static_cast<std::uint32_t>(std::ranges::count_if(groups,
                [](const CalleeGroup& group)
                {
                    return group.PedCount > 0 && group.GlobalCount > 0;
                }));

        std::vector<std::size_t> order;
        order.reserve(groups.size());
        for (std::size_t index = 0; index < groups.size(); ++index)
        {
            order.push_back(index);
        }
        std::ranges::sort(order,
            [&](std::size_t leftIndex, std::size_t rightIndex)
            {
                const auto& left = groups[leftIndex];
                const auto& right = groups[rightIndex];
                const bool leftMixed = left.PedCount && left.GlobalCount;
                const bool rightMixed = right.PedCount && right.GlobalCount;
                if (leftMixed != rightMixed)
                {
                    return leftMixed;
                }
                const auto leftCount = left.PedCount + left.GlobalCount;
                const auto rightCount = right.PedCount + right.GlobalCount;
                if (leftCount != rightCount)
                {
                    return leftCount > rightCount;
                }
                return left.Function.BeginRva < right.Function.BeginRva;
            });

        for (const auto index : order)
        {
            if (diagnostics.DispatchCalleeDiagnosticCount >=
                diagnostics.DispatchCallees.size())
            {
                break;
            }
            const auto& group = groups[index];
            auto& output = diagnostics.DispatchCallees[
                diagnostics.DispatchCalleeDiagnosticCount++];
            output.Rva = group.Function.BeginRva;
            output.Size = group.Function.Size();
            output.Relations = (group.PedCount ? 1u : 0u) |
                (group.GlobalCount ? 2u : 0u) |
                (pointerFallback ? 4u : 0u);
            output.CallsiteCount = group.PedCount + group.GlobalCount;
            output.WalkerCount = group.PedCount;
        }

        const auto recordReceiver = [&](const ReceiverEvidence& receiver)
        {
            if (diagnostics.ProducerDiagnosticCount >=
                diagnostics.Producers.size())
            {
                return;
            }
            const RuntimeFunctionView function =
                ResolveRuntimeFunction(image, receiver.Candidate->Entry);
            if (!function)
            {
                return;
            }
            auto& output = diagnostics.Producers[
                diagnostics.ProducerDiagnosticCount++];
            output.Rva = function.BeginRva;
            output.Size = function.Size();
            output.Relations = receiver.Kind |
                (pointerFallback ? 4u : 0u) |
                (groups[receiver.GroupIndex].PedCount &&
                 groups[receiver.GroupIndex].GlobalCount ? 8u : 0u);
        };
        for (const auto index : order)
        {
            if (diagnostics.ProducerDiagnosticCount >=
                diagnostics.Producers.size())
            {
                break;
            }
            for (std::uint32_t kind : {1u, 2u})
            {
                const auto found = std::ranges::find_if(receivers,
                    [&](const ReceiverEvidence& receiver)
                    {
                        return receiver.GroupIndex == index &&
                            receiver.Kind == kind;
                    });
                if (found != receivers.end())
                {
                    recordReceiver(*found);
                }
            }
        }
    }

    void RecordEnhancedSelectedPathEvidence(
        ImageView image,
        const EnhancedReceiverTriplet& selected,
        const std::vector<EnhancedReceiverCandidate>& ped,
        const std::vector<EnhancedReceiverCandidate>& global,
        CEventGenerator::EventLocatorDiagnostics& diagnostics)
    {
        if (selected.UniqueGroups != 1 || selected.Callee == nullptr)
        {
            return;
        }
        for (std::size_t index = 0; index < selected.Entries.size(); ++index)
        {
            const auto& source = index == 2 ? global : ped;
            const auto match = std::ranges::find_if(source,
                [&](const EnhancedReceiverCandidate& item)
                {
                    return item.Entry == selected.Entries[index] &&
                        item.Callee == selected.Callee;
                });
            if (match == source.end() || match->Callsite == nullptr ||
                diagnostics.EnhancedSelectedPathDiagnosticCount >=
                    diagnostics.EnhancedSelectedPaths.size())
            {
                continue;
            }
            const RuntimeFunctionView function =
                ResolveRuntimeFunction(image, match->Callsite);
            if (!function)
            {
                continue;
            }
            auto& output = diagnostics.EnhancedSelectedPaths[
                diagnostics.EnhancedSelectedPathDiagnosticCount++];
            output.EntryRva = static_cast<std::uint32_t>(match->Entry - image.Base);
            output.ComparisonRva = static_cast<std::uint32_t>(
                match->Comparison - image.Base);
            output.TransferRva = static_cast<std::uint32_t>(
                match->Transfer - image.Base);
            output.CallsiteRva = static_cast<std::uint32_t>(
                match->Callsite - image.Base);
            output.CalleeRva = static_cast<std::uint32_t>(
                match->Callee - image.Base);
            output.GroupRegister = match->GroupRegister;
            output.Flags = (index == 2 ? 2u : 1u) |
                (match->Indirect ? 4u : 0u) |
                (match->WideImmediate ? 8u : 0u);
            if (output.GroupRegister == 6u &&
                output.CallsiteRva >= 5u &&
                Contains(image, match->Callsite - 5, 10) &&
                ByteAt(match->Callsite - 5) == 0x48u &&
                ByteAt(match->Callsite - 4) == 0x89u &&
                ByteAt(match->Callsite - 3) == 0xF1u &&
                ByteAt(match->Callsite - 2) == 0x31u &&
                ByteAt(match->Callsite - 1) == 0xD2u &&
                ByteAt(match->Callsite) == 0xE8u)
            {
                output.Flags |= 0x20u;
            }
            const std::uint32_t begin =
                std::max(function.BeginRva,
                    output.CallsiteRva > 24u ? output.CallsiteRva - 24u : 0u);
            const std::uint32_t finish = std::min(function.EndRva,
                static_cast<std::uint32_t>(std::min<std::uint64_t>(
                    image.Size, std::uint64_t(output.CallsiteRva) + 40u)));
            output.ContextBeginRva = begin;
            output.ContextLength = std::min<std::uint32_t>(
                finish > begin ? finish - begin : 0u,
                static_cast<std::uint32_t>(output.Context.size()));
            if (output.ContextLength != 0)
            {
                std::memcpy(output.Context.data(), image.Base + begin,
                    output.ContextLength);
            }
        }
        if (diagnostics.EnhancedSelectedPathDiagnosticCount <
            diagnostics.EnhancedSelectedPaths.size())
        {
            const RuntimeFunctionView function =
                ResolveRuntimeFunction(image, selected.Callee);
            if (function)
            {
                auto& output = diagnostics.EnhancedSelectedPaths[
                    diagnostics.EnhancedSelectedPathDiagnosticCount++];
                output.EntryRva = function.BeginRva;
                output.CalleeRva = static_cast<std::uint32_t>(
                    selected.Callee - image.Base);
                output.CallsiteRva = output.CalleeRva;
                output.Flags = 16u;
                output.ContextBeginRva = function.BeginRva;
                output.ContextLength = std::min<std::uint32_t>(
                    function.Size(), static_cast<std::uint32_t>(
                        output.Context.size()));
                std::memcpy(output.Context.data(), image.Base + function.BeginRva,
                    output.ContextLength);
            }
        }
    }

    struct DecodedInstructionTrace final
    {
        std::uint32_t Rva{};
        hde64s Instruction{};
    };

    [[nodiscard]] std::uint32_t GeneralRegister(std::uint32_t low,
        bool extended) noexcept
    {
        return low | (extended ? 8u : 0u);
    }

    [[nodiscard]] std::uint32_t ByteRegister(std::uint32_t low,
        bool extended, bool rexPresent) noexcept
    {
        return !rexPresent && low >= 4u ? low - 4u :
            GeneralRegister(low, extended);
    }

    [[nodiscard]] bool DecodeRegisterMove(const hde64s& instruction,
        std::uint32_t& destination,
        std::uint32_t& source) noexcept
    {
        if (instruction.rex_w == 0 ||
            (instruction.flags & F_MODRM) == 0 ||
            instruction.modrm_mod != 3u)
        {
            return false;
        }
        if (instruction.opcode == 0x89u)
        {
            destination = GeneralRegister(instruction.modrm_rm,
                instruction.rex_b != 0);
            source = GeneralRegister(instruction.modrm_reg,
                instruction.rex_r != 0);
            return true;
        }
        if (instruction.opcode == 0x8Bu)
        {
            destination = GeneralRegister(instruction.modrm_reg,
                instruction.rex_r != 0);
            source = GeneralRegister(instruction.modrm_rm,
                instruction.rex_b != 0);
            return true;
        }
        return false;
    }

    [[nodiscard]] bool IsIndependentArgumentSetup(
        const hde64s& instruction,
        std::uint32_t protectedRegisterA,
        std::uint32_t protectedRegisterB,
        std::uint32_t protectedRegisterC) noexcept
    {
        if ((instruction.flags & F_MODRM) == 0)
        {
            return false;
        }
        std::uint32_t destination{};
        if (instruction.opcode == 0x8Du && instruction.rex_w != 0 &&
            instruction.modrm_mod == 0u && instruction.modrm_rm == 5u)
        {
            destination = GeneralRegister(instruction.modrm_reg,
                instruction.rex_r != 0);
        }
        else if (instruction.opcode == 0x31u &&
            instruction.modrm_mod == 3u)
        {
            destination = GeneralRegister(instruction.modrm_rm,
                instruction.rex_b != 0);
            const std::uint32_t source = GeneralRegister(
                instruction.modrm_reg, instruction.rex_r != 0);
            if (destination != source)
            {
                return false;
            }
        }
        else
        {
            return false;
        }
        return destination != protectedRegisterA &&
            destination != protectedRegisterB &&
            destination != protectedRegisterC;
    }

    void RecordStraightLineVtableChain(
        const std::array<DecodedInstructionTrace, 8>& recent,
        std::uint32_t recentCount,
        std::uint32_t callsite,
        CEventGenerator::EnhancedVirtualCallEvidence& found) noexcept
    {
        if (recentCount == 0u)
        {
            return;
        }
        std::uint32_t expectedEnd = callsite;
        for (std::uint32_t cursor = recentCount; cursor != 0u; --cursor)
        {
            const auto& item =
                recent[static_cast<std::size_t>(cursor) - std::size_t{1}];
            const auto& instruction = item.Instruction;
            if (item.Rva + instruction.len != expectedEnd)
            {
                return;
            }
            expectedEnd = item.Rva;
            if (instruction.opcode == 0x8Bu && instruction.rex_w != 0 &&
                (instruction.flags & F_MODRM) != 0 &&
                instruction.modrm_mod == 0u &&
                instruction.modrm_rm != 4u &&
                instruction.modrm_rm != 5u &&
                GeneralRegister(instruction.modrm_reg,
                    instruction.rex_r != 0) == found.BaseRegister)
            {
                const std::uint32_t sourceObject = GeneralRegister(
                    instruction.modrm_rm, instruction.rex_b != 0);
                std::uint32_t preservedObject = sourceObject;
                std::uint32_t aliasCopyRva{};
                if (sourceObject == found.BaseRegister)
                {
                    if (cursor < 2u)
                    {
                        return;
                    }
                    const auto& previous = recent[
                        static_cast<std::size_t>(cursor) - std::size_t{2}];
                    std::uint32_t destination{}, source{};
                    if (previous.Rva + previous.Instruction.len != item.Rva ||
                        !DecodeRegisterMove(previous.Instruction,
                            destination, source) ||
                        source != sourceObject || destination == sourceObject)
                    {
                        return;
                    }
                    preservedObject = destination;
                    aliasCopyRva = previous.Rva;
                }

                bool thisReady = preservedObject == 1u;
                std::uint32_t thisMove{};
                bool transparent = true;
                for (std::uint32_t step = cursor;
                     step < recentCount; ++step)
                {
                    const auto& next = recent[step].Instruction;
                    std::uint32_t destination{}, source{};
                    if (DecodeRegisterMove(next, destination, source))
                    {
                        if (destination == found.BaseRegister ||
                            destination == preservedObject)
                        {
                            if (destination != source)
                            {
                                transparent = false;
                                break;
                            }
                        }
                        if (destination == 1u)
                        {
                            thisReady = source == preservedObject;
                            thisMove = thisReady ? recent[step].Rva : 0u;
                        }
                        continue;
                    }
                    if (IsIndependentArgumentSetup(next,
                            found.BaseRegister, preservedObject, 1u))
                    {
                        continue;
                    }
                    transparent = false;
                    break;
                }
                found.ObjectRegister = preservedObject;
                found.VtableLoadRva = item.Rva;
                found.ThisMoveRva = thisMove;
                found.AliasMoveRva = aliasCopyRva;
                found.ProvenanceFlags |= 1u;
                if (thisReady)
                {
                    found.ProvenanceFlags |= 2u;
                }
                if (transparent && thisReady)
                {
                    found.ProvenanceFlags |= 4u;
                }
                if (aliasCopyRva != 0u)
                {
                    found.ProvenanceFlags |= 8u;
                }
                if (preservedObject == 1u)
                {
                    found.ProvenanceFlags |= 16u;
                }
                return;
            }
            std::uint32_t destination{}, source{};
            if (!DecodeRegisterMove(instruction, destination, source) &&
                !IsIndependentArgumentSetup(instruction,
                    found.BaseRegister, 1u, 1u))
            {
                return;
            }
        }
    }

    void RecordEnhancedVirtualCallEvidence(
        ImageView image,
        const EnhancedReceiverTriplet& selected,
        const CEventGenerator::EventLocatorDiagnostics& anchors,
        CEventGenerator::EventLocatorDiagnostics& output)
    {
        using namespace CEventGenerator;
        struct Owner final { std::uint32_t Rva; std::uint32_t Kind; };
        std::vector<Owner> owners;
        const auto addOwner = [&](std::uint32_t rva, std::uint32_t kind)
        {
            if (rva == 0 || rva >= image.Size ||
                std::ranges::any_of(owners,
                    [rva](const Owner& owner) { return owner.Rva == rva; }))
            {
                return;
            }
            owners.push_back({.Rva = rva, .Kind = kind});
        };
        addOwner(anchors.CEventCountFunctionRva, 5u);
        addOwner(anchors.EventTypeFunctionRva, 6u);
        for (std::uint32_t index = 0;
             index < anchors.DispatchCallsiteDiagnosticCount &&
             index < anchors.DispatchCallsites.size(); ++index)
        {
            const auto& caller = anchors.DispatchCallsites[index];
            if (caller.Relations == 2u)
            {
                addOwner(caller.WalkerRva, 7u);
            }
        }
        if (selected.UniqueGroups == 1 && selected.Callee != nullptr)
        {
            addOwner(static_cast<std::uint32_t>(
                selected.Callee - image.Base), 4u);
            for (std::size_t index = 0; index < selected.Entries.size(); ++index)
            {
                addOwner(static_cast<std::uint32_t>(
                    selected.Entries[index] - image.Base),
                    static_cast<std::uint32_t>(index + 1));
            }
        }

        for (const Owner& owner : owners)
        {
            const RuntimeFunctionView function = ResolveRuntimeFunction(
                image, image.Base + owner.Rva);
            if (!function || function.Size() > 0x20000u)
            {
                continue;
            }
            struct RecentLoad final
            {
                std::uint32_t Rva{};
                std::uint32_t FromRegister{0xFFFFFFFFu};
                std::int32_t Displacement{};
            };
            std::array<RecentLoad, 16> recentLoads{};
            std::array<DecodedInstructionTrace, 8> recentInstructions{};
            std::uint32_t recentCount{};
            std::uint32_t cursor = function.BeginRva;
            while (cursor < function.EndRva)
            {
                std::array<std::uint8_t, 15> bytes{};
                const std::uint32_t available = std::min<std::uint32_t>(
                    15u, function.EndRva - cursor);
                std::memcpy(bytes.data(), image.Base + cursor, available);
                hde64s decoded{};
                const unsigned int length = hde64_disasm(
                    bytes.data(), &decoded);
                if (length == 0u || length > available ||
                    (decoded.flags & F_ERROR) != 0)
                {
                    ++output.EnhancedVirtualCallDecoderStops;
                    if (output.EnhancedDecoderStopRva == 0u)
                    {
                        output.EnhancedDecoderStopOwnerRva = function.BeginRva;
                        output.EnhancedDecoderStopRva = cursor;
                        output.EnhancedDecoderStopReason =
                            length > available ? 2u : 1u;
                        output.EnhancedDecoderStopByteCount = available;
                        std::memcpy(output.EnhancedDecoderStopBytes.data(),
                            bytes.data(), available);
                    }
                    break;
                }
                if (decoded.opcode == 0x8Bu && decoded.rex_w != 0 &&
                    (decoded.flags & F_MODRM) != 0 &&
                    decoded.modrm_mod != 3u && decoded.modrm_rm != 4u &&
                    !(decoded.modrm_mod == 0u && decoded.modrm_rm == 5u))
                {
                    const std::uint32_t destination =
                        decoded.modrm_reg | (decoded.rex_r ? 8u : 0u);
                    auto& load = recentLoads[destination];
                    load.Rva = cursor;
                    load.FromRegister = decoded.modrm_rm |
                        (decoded.rex_b ? 8u : 0u);
                    load.Displacement = 0;
                    if (decoded.modrm_mod == 1u &&
                        (decoded.flags & F_DISP8) != 0)
                    {
                        load.Displacement = static_cast<std::int8_t>(
                            decoded.disp.disp8);
                    }
                    else if (decoded.modrm_mod == 2u &&
                        (decoded.flags & F_DISP32) != 0)
                    {
                        load.Displacement = static_cast<std::int32_t>(
                            decoded.disp.disp32);
                    }
                }
                if (decoded.opcode == 0xFFu &&
                    (decoded.flags & F_MODRM) != 0 &&
                    decoded.modrm_reg == 2u &&
                    (decoded.modrm_mod == 1u || decoded.modrm_mod == 2u) &&
                    decoded.modrm_rm != 4u)
                {
                    std::int64_t slot = -1;
                    if (decoded.modrm_mod == 1u &&
                        (decoded.flags & F_DISP8) != 0)
                    {
                        slot = static_cast<std::int8_t>(decoded.disp.disp8);
                    }
                    else if (decoded.modrm_mod == 2u &&
                        (decoded.flags & F_DISP32) != 0)
                    {
                        slot = static_cast<std::int32_t>(decoded.disp.disp32);
                    }
                    if (slot >= 0 && slot <= 0x800 &&
                        slot % sizeof(void*) == 0)
                    {
                        ++output.EnhancedVirtualCallCandidateCount;
                        if (output.EnhancedVirtualCallDiagnosticCount <
                            output.EnhancedVirtualCalls.size())
                        {
                            auto& found = output.EnhancedVirtualCalls[
                                output.EnhancedVirtualCallDiagnosticCount++];
                            found.OwnerRva = function.BeginRva;
                            found.CallsiteRva = cursor;
                            found.SlotOffset = static_cast<std::uint32_t>(slot);
                            found.BaseRegister = decoded.modrm_rm |
                                (decoded.rex_b ? 8u : 0u);
                            found.OwnerKind = owner.Kind;
                            RecordStraightLineVtableChain(recentInstructions,
                                recentCount, cursor, found);
                            const auto& previous = recentLoads[found.BaseRegister];
                            if (previous.Rva != 0u && cursor > previous.Rva &&
                                cursor - previous.Rva <= 96u)
                            {
                                found.NearbyLoadRva = previous.Rva;
                                found.NearbyLoadSourceRegister =
                                    previous.FromRegister;
                                found.NearbyLoadDisplacement =
                                    previous.Displacement;
                            }
                            found.ContextBeginRva = std::max<std::uint32_t>(
                                function.BeginRva,
                                cursor > 32u ? cursor - 32u : 0u);
                            found.ContextLength = std::min<std::uint32_t>(
                                static_cast<std::uint32_t>(found.Context.size()),
                                function.EndRva - found.ContextBeginRva);
                            std::memcpy(found.Context.data(),
                                image.Base + found.ContextBeginRva,
                                found.ContextLength);
                        }
                    }
                }
                const bool terminator = decoded.opcode == 0xE8u ||
                    decoded.opcode == 0xE9u || decoded.opcode == 0xEBu ||
                    decoded.opcode == 0xC2u || decoded.opcode == 0xC3u ||
                    (decoded.opcode >= 0x70u && decoded.opcode <= 0x7Fu) ||
                    (decoded.opcode == 0x0Fu &&
                        decoded.opcode2 >= 0x80u && decoded.opcode2 <= 0x8Fu) ||
                    (decoded.opcode == 0xFFu &&
                        (decoded.flags & F_MODRM) != 0 &&
                        (decoded.modrm_reg == 2u || decoded.modrm_reg == 4u));
                if (terminator)
                {
                    recentCount = 0;
                }
                else
                {
                    if (recentCount == recentInstructions.size())
                    {
                        std::move(recentInstructions.begin() + 1,
                            recentInstructions.end(), recentInstructions.begin());
                        --recentCount;
                    }
                    recentInstructions[recentCount++] = {.Rva = cursor, .Instruction = decoded};
                }
                cursor += length;
            }
        }
    }

    [[nodiscard]] bool IsExecutableImageAddress(
        ImageView image, std::uint32_t rva) noexcept
    {
        if (image.Base == nullptr || rva >= image.Size)
        {
            return false;
        }
        MEMORY_BASIC_INFORMATION page{};
        const auto* address = image.Base + rva;
        if (VirtualQuery(address, &page, sizeof(page)) == 0 ||
            page.State != MEM_COMMIT ||
            (page.Protect & (PAGE_GUARD | PAGE_NOACCESS)) != 0u)
        {
            return false;
        }
        const DWORD protection = page.Protect & 0xFFu;
        return protection == PAGE_EXECUTE ||
            protection == PAGE_EXECUTE_READ ||
            protection == PAGE_EXECUTE_READWRITE ||
            protection == PAGE_EXECUTE_WRITECOPY;
    }

    struct SectionAtRva final
    {
        std::uint32_t Start{};
        std::uint32_t End{};
        std::uint32_t Characteristics{};
        std::array<char, 9> Name{};
    };

    [[nodiscard]] SectionAtRva FindImageSection(ImageView image,
        std::uint32_t rva) noexcept
    {
        if (image.Base == nullptr ||
            image.Size < sizeof(IMAGE_DOS_HEADER) ||
            image.Size < sizeof(IMAGE_NT_HEADERS64))
        {
            return {};
        }
        const auto* dos = reinterpret_cast<const IMAGE_DOS_HEADER*>(image.Base);
        if (dos->e_magic != IMAGE_DOS_SIGNATURE || dos->e_lfanew < 0 ||
            static_cast<std::size_t>(dos->e_lfanew) >
                image.Size - sizeof(IMAGE_NT_HEADERS64))
        {
            return {};
        }
        const auto* nt = reinterpret_cast<const IMAGE_NT_HEADERS64*>(
            image.Base + dos->e_lfanew);
        if (nt->Signature != IMAGE_NT_SIGNATURE ||
            nt->FileHeader.NumberOfSections > 96u)
        {
            return {};
        }
        const auto* sections = IMAGE_FIRST_SECTION(nt);
        const auto sectionAddress = reinterpret_cast<std::uintptr_t>(sections);
        const auto baseAddress = reinterpret_cast<std::uintptr_t>(image.Base);
        if (sectionAddress < baseAddress ||
            sectionAddress - baseAddress > image.Size ||
            nt->FileHeader.NumberOfSections >
                (image.Size - (sectionAddress - baseAddress)) /
                    sizeof(IMAGE_SECTION_HEADER))
        {
            return {};
        }
        for (unsigned int index = 0u; index < nt->FileHeader.NumberOfSections;
            ++index)
        {
            const auto& section = sections[index];
            const auto begin = static_cast<std::uint64_t>(section.VirtualAddress);
            const auto length = static_cast<std::uint64_t>(
                std::max(section.Misc.VirtualSize, section.SizeOfRawData));
            const auto end = std::min<std::uint64_t>(image.Size, begin + length);
            if (rva < begin || rva >= end)
            {
                continue;
            }
            SectionAtRva result{};
            result.Start = static_cast<std::uint32_t>(begin);
            result.End = static_cast<std::uint32_t>(end);
            result.Characteristics = section.Characteristics;
            std::memcpy(result.Name.data(), section.Name, 8);
            return result;
        }
        return {};
    }

    [[nodiscard]] std::uint32_t CaptureReadableBytes(ImageView image,
        std::uint32_t rva, std::span<std::uint8_t> output) noexcept
    {
        if (image.Base == nullptr || rva >= image.Size || output.empty())
        {
            return 0u;
        }
        MEMORY_BASIC_INFORMATION page{};
        const auto* address = image.Base + rva;
        if (VirtualQuery(address, &page, sizeof(page)) == 0 ||
            page.State != MEM_COMMIT ||
            (page.Protect & (PAGE_GUARD | PAGE_NOACCESS)) != 0u)
        {
            return 0u;
        }
        const auto start = reinterpret_cast<std::uintptr_t>(page.BaseAddress);
        const auto current = reinterpret_cast<std::uintptr_t>(address);
        if (current < start || current - start >= page.RegionSize)
        {
            return 0u;
        }
        const auto remainingPage = page.RegionSize - (current - start);
        const auto count = std::min<std::size_t>(
            {output.size(), image.Size - rva, remainingPage});
        std::memcpy(output.data(), address, count);
        return static_cast<std::uint32_t>(count);
    }

    struct ProvisionalCodeProbe final
    {
        RuntimeFunctionView Region{};
        std::uint32_t Instructions{};
    };

    [[nodiscard]] ProvisionalCodeProbe ProbeUnwindlessBranchTarget(
        ImageView image, std::uint32_t target,
        const SectionAtRva& section) noexcept
    {
        constexpr std::uint32_t probeBytes = 128u;
        if (section.End <= target ||
            (section.Characteristics & IMAGE_SCN_MEM_EXECUTE) == 0u ||
            !IsExecutableImageAddress(image, target))
        {
            return {};
        }
        MEMORY_BASIC_INFORMATION page{};
        const auto* address = image.Base + target;
        if (VirtualQuery(address, &page, sizeof(page)) == 0 ||
            page.State != MEM_COMMIT)
        {
            return {};
        }
        const auto pageBegin =
            reinterpret_cast<std::uintptr_t>(page.BaseAddress);
        const auto current =
            reinterpret_cast<std::uintptr_t>(address);
        if (current < pageBegin || current - pageBegin >= page.RegionSize)
        {
            return {};
        }
        const auto pageAvailable = page.RegionSize - (current - pageBegin);
        const auto available = std::min<std::uint64_t>({
            probeBytes, static_cast<std::uint64_t>(image.Size - target),
            static_cast<std::uint64_t>(section.End - target),
            static_cast<std::uint64_t>(pageAvailable)});
        if (available < 5u)
        {
            return {};
        }
        std::uint32_t cursor = target;
        std::uint32_t decodedCount = 0u;
        bool hasTerminatingBranch = false;
        const auto end = target + static_cast<std::uint32_t>(available);
        while (cursor < end && decodedCount < 3u)
        {
            std::array<std::uint8_t, 15> bytes{};
            const auto byteCount = CaptureReadableBytes(image, cursor, bytes);
            const auto bounded = std::min<std::uint32_t>(
                byteCount, end - cursor);
            if (bounded == 0u)
            {
                break;
            }
            hde64s decoded{};
            const auto length = hde64_disasm(bytes.data(), &decoded);
            if (length == 0u || length > bounded ||
                (decoded.flags & F_ERROR) != 0u)
            {
                return {};
            }
            ++decodedCount;
            cursor += length;
            hasTerminatingBranch = decoded.opcode == 0xE9u ||
                decoded.opcode == 0xEBu || decoded.opcode == 0xC3u;
            if (hasTerminatingBranch)
            {
                break;
            }
        }
        if (decodedCount < 3u && !hasTerminatingBranch)
        {
            return {};
        }
        return {.Region = {.BeginRva = target, .EndRva = end}, .Instructions = decodedCount};
    }

    void TraceEnhancedControlFlow(ImageView image, std::uint32_t suspect,
        std::uint32_t linearStopRva,
        CEventGenerator::EnhancedControlFlowEvidence& result,
        const CEventGenerator::EventLocatorDiagnostics& diagnostics)
    {
        if (suspect == 0u || image.Base == nullptr || suspect >= image.Size)
        {
            return;
        }
        const RuntimeFunctionView origin = ResolveRuntimeFunction(
            image, image.Base + suspect);
        if (!origin || origin.BeginRva != suspect ||
            origin.Size() > 0x20000u ||
            !IsExecutableImageAddress(image, origin.BeginRva))
        {
            return;
        }

        result.OwnerRva = origin.BeginRva;
        result.LinearStopRva = linearStopRva;
        constexpr std::uint32_t instructionLimit = 4096u;
        constexpr std::uint32_t blockLimit = 512u;
        constexpr std::uint32_t regionLimit = 8u;
        constexpr std::uint32_t crossDepthLimit = 4u;

        struct PendingBlock final
        {
            std::uint32_t Rva{};
            std::uint32_t CrossDepth{};
        };
        std::unordered_set<std::uint32_t> visited;
        visited.reserve(instructionLimit);
        std::vector<RuntimeFunctionView> regions{origin};
        std::vector<RuntimeFunctionView> provisionalRegions;
        std::vector<PendingBlock> pending{{.Rva = origin.BeginRva, .CrossDepth = 0u}};
        result.AcceptedFunctionRegions = 1u;

        const auto resolveRegion = [&](std::uint32_t rva) -> RuntimeFunctionView
        {
            const auto it = std::ranges::find_if(regions,
                [rva](const RuntimeFunctionView& region)
                {
                    return rva >= region.BeginRva && rva < region.EndRva;
                });
            if (it != regions.end())
            {
                return *it;
            }
            return ResolveRuntimeFunction(image, image.Base + rva);
        };

        const auto enqueue = [&](std::uint32_t source,
            const RuntimeFunctionView& sourceRegion,
            std::int64_t target, std::uint32_t depth,
            std::uint32_t instructionLength, std::int64_t displacement)
        {
            const bool external = target < sourceRegion.BeginRva ||
                target >= sourceRegion.EndRva;
            if (external)
            {
                ++result.OutOfFunctionEdges;
            }

            CEventGenerator::EnhancedControlFlowEdge evidence{};
            evidence.SourceRva = source;
            evidence.JumpLength = instructionLength;
            evidence.JumpDisplacement = displacement;
            evidence.SourceByteCount = CaptureReadableBytes(image, source,
                evidence.SourceBytes);
            evidence.TargetRva = target >= 0 &&
                static_cast<std::uint64_t>(target) <= UINT32_MAX
                ? static_cast<std::uint32_t>(target) : 0u;
            if (target < 0 ||
                static_cast<std::uint64_t>(target) >= image.Size ||
                static_cast<std::uint64_t>(target) > UINT32_MAX)
            {
                evidence.Status = 2u;
            }
            else
            {
                const auto rva = static_cast<std::uint32_t>(target);
                MEMORY_BASIC_INFORMATION targetPage{};
                if (VirtualQuery(image.Base + rva, &targetPage,
                    sizeof(targetPage)) != 0)
                {
                    evidence.PageState = targetPage.State;
                    evidence.PageProtection = targetPage.Protect;
                }
                const SectionAtRva section = FindImageSection(image, rva);
                evidence.SectionStartRva = section.Start;
                evidence.SectionEndRva = section.End;
                evidence.SectionCharacteristics = section.Characteristics;
                evidence.SectionName = section.Name;
                evidence.DestinationByteCount = CaptureReadableBytes(image,
                    rva, evidence.DestinationBytes);
                RuntimeFunctionView targetRegion = resolveRegion(rva);
                bool provisional = false;
                if (!IsExecutableImageAddress(image, rva))
                {
                    evidence.Status = 4u;
                }
                else if (!targetRegion)
                {
                    if ((section.Characteristics & IMAGE_SCN_MEM_EXECUTE) == 0u)
                    {
                        evidence.Status = 8u;
                    }
                    else
                    {
                        const ProvisionalCodeProbe probe =
                            ProbeUnwindlessBranchTarget(image, rva, section);
                        evidence.ProbeInstructions = probe.Instructions;
                        evidence.ProbeRegionBytes = probe.Region.Size();
                        if (!probe.Region)
                        {
                            evidence.Status = 9u;
                        }
                        else
                        {
                            targetRegion = probe.Region;
                            provisional = true;
                        }
                    }
                }
                if (targetRegion && evidence.Status == 0u)
                {
                    evidence.DestinationFunctionRva = targetRegion.BeginRva;
                    evidence.DestinationFunctionEndRva = targetRegion.EndRva;
                    if (targetRegion.Size() > 0x20000u)
                    {
                        evidence.Status = 5u;
                    }
                    else
                    {
                        const bool newRegion = std::ranges::none_of(regions,
                            [&targetRegion](const RuntimeFunctionView& region)
                            {
                                return region.BeginRva == targetRegion.BeginRva &&
                                    region.EndRva == targetRegion.EndRva;
                            });
                        if (external && (depth >= crossDepthLimit ||
                            (newRegion && regions.size() >= regionLimit) ||
                            (provisional && provisionalRegions.size() >= 3u)))
                        {
                            evidence.Status = 6u;
                        }
                        else
                        {
                            evidence.Status = provisional ? 7u : 1u;
                            if (newRegion)
                            {
                                regions.push_back(targetRegion);
                                result.AcceptedFunctionRegions =
                                    static_cast<std::uint32_t>(regions.size());
                                if (provisional)
                                {
                                    provisionalRegions.push_back(targetRegion);
                                    ++result.ProvisionalRegions;
                                }
                            }
                            if (!visited.contains(rva))
                            {
                                pending.push_back({.Rva = rva,
                                    .CrossDepth = depth + (external ? 1u : 0u)});
                            }
                            if (external)
                            {
                                ++result.FollowedCrossFunctionEdges;
                                result.ProvisionalEdges += provisional ? 1u : 0u;
                            }
                        }
                    }
                }
            }

            if (external)
            {
                if (evidence.Status != 1u && evidence.Status != 7u)
                {
                    ++result.UnfollowedCrossFunctionEdges;
                }
                if (result.EdgeDiagnosticCount < result.EdgeDiagnostics.size())
                {
                    result.EdgeDiagnostics[result.EdgeDiagnosticCount++] =
                        evidence;
                }
            }
        };

        while (!pending.empty() && result.Instructions < instructionLimit &&
            result.BlockStarts < blockLimit)
        {
            const PendingBlock block = pending.back();
            pending.pop_back();
            if (visited.contains(block.Rva))
            {
                continue;
            }
            const RuntimeFunctionView region = resolveRegion(block.Rva);
            if (!region || region.Size() > 0x20000u ||
                !IsExecutableImageAddress(image, block.Rva))
            {
                ++result.DecodeFailures;
                if (result.FirstDecodeFailureRva == 0u)
                {
                    result.FirstDecodeFailureRva = block.Rva;
                }
                continue;
            }
            ++result.BlockStarts;
            const bool provisionalBlock = std::ranges::any_of(provisionalRegions,
                [&region](const RuntimeFunctionView& candidate)
                {
                    return candidate.BeginRva == region.BeginRva &&
                        candidate.EndRva == region.EndRva;
                });
            for (std::uint32_t cursor = block.Rva;
                cursor < region.EndRva &&
                result.Instructions < instructionLimit &&
                !visited.contains(cursor);)
            {
                std::array<std::uint8_t, 15> bytes{};
                const auto available = std::min<std::uint32_t>(
                    static_cast<std::uint32_t>(bytes.size()),
                    region.EndRva - cursor);
                const auto readable = CaptureReadableBytes(image, cursor, bytes);
                if (readable == 0u)
                {
                    ++result.DecodeFailures;
                    if (result.FirstDecodeFailureRva == 0u)
                    {
                        result.FirstDecodeFailureRva = cursor;
                    }
                    break;
                }
                hde64s instruction{};
                const unsigned int length = hde64_disasm(
                    bytes.data(), &instruction);
                if (length == 0u || length > available || length > readable ||
                    (instruction.flags & F_ERROR) != 0u)
                {
                    ++result.DecodeFailures;
                    if (result.FirstDecodeFailureRva == 0u)
                    {
                        result.FirstDecodeFailureRva = cursor;
                    }
                    break;
                }
                if (result.LinearStopRva > cursor &&
                    static_cast<std::uint64_t>(result.LinearStopRva) <
                        static_cast<std::uint64_t>(cursor) + length)
                {
                    result.StopInsideInstruction = true;
                    result.StopContainingInstructionRva = cursor;
                    result.StopContainingInstructionLength = length;
                    result.StopContainingOpcode = instruction.opcode;
                }
                visited.insert(cursor);
                ++result.Instructions;
                result.ProvisionalInstructions += provisionalBlock ? 1u : 0u;
                result.LinearStopReachable |= cursor == result.LinearStopRva;
                if (instruction.opcode == 0xFFu &&
                    (instruction.flags & F_MODRM) != 0u &&
                    instruction.modrm_reg == 2u)
                {
                    ++result.IndirectCallSites;
                }

                const auto next = static_cast<std::int64_t>(cursor) + length;
                const bool nearJump = instruction.opcode == 0xE9u;
                const bool shortJump = instruction.opcode == 0xEBu;
                const bool shortConditional = instruction.opcode >= 0x70u &&
                    instruction.opcode <= 0x7Fu;
                const bool nearConditional = instruction.opcode == 0x0Fu &&
                    instruction.opcode2 >= 0x80u &&
                    instruction.opcode2 <= 0x8Fu;
                if (nearJump || shortJump ||
                    shortConditional || nearConditional)
                {
                    const std::int64_t displacement = nearJump || nearConditional
                        ? static_cast<std::int32_t>(instruction.imm.imm32)
                        : static_cast<std::int8_t>(instruction.imm.imm8);
                    enqueue(cursor, region, next + displacement,
                        block.CrossDepth, length, displacement);
                    if (shortConditional || nearConditional)
                    {
                        ++result.ConditionalBranches;
                        cursor = static_cast<std::uint32_t>(next);
                        continue;
                    }
                    ++result.DirectBranches;
                    break;
                }
                if (instruction.opcode >= 0xE0u &&
                    instruction.opcode <= 0xE3u)
                {
                    ++result.IndirectExits;
                    break;
                }
                if (instruction.opcode == 0xFFu &&
                    (instruction.flags & F_MODRM) != 0u &&
                    (instruction.modrm_reg == 4u ||
                     instruction.modrm_reg == 5u))
                {
                    ++result.IndirectExits;
                    break;
                }
                if (instruction.opcode == 0xC2u ||
                    instruction.opcode == 0xC3u ||
                    instruction.opcode == 0xCAu ||
                    instruction.opcode == 0xCBu ||
                    instruction.opcode == 0xCFu)
                {
                    break;
                }
                cursor = static_cast<std::uint32_t>(next);
            }
        }
        result.BudgetExceeded = !pending.empty() ||
            result.Instructions >= instructionLimit ||
            result.BlockStarts >= blockLimit;
        for (std::uint32_t index = 0u;
            index < diagnostics.EnhancedVirtualCallDiagnosticCount &&
            index < diagnostics.EnhancedVirtualCalls.size(); ++index)
        {
            const auto& candidate = diagnostics.EnhancedVirtualCalls[index];
            if (candidate.OwnerRva != result.OwnerRva)
            {
                continue;
            }
            ++result.CandidateVirtualCallsites;
            if (visited.contains(candidate.CallsiteRva))
            {
                ++result.ReachableVirtualCallsites;
            }
        }
    }

    void TraceEnhancedStackLoopBack(ImageView image,
        CEventGenerator::EnhancedStackPathEvidence& evidence)
    {
        if ((evidence.Flags & 4u) == 0u ||
            evidence.FirstBranchRva == 0u ||
            !evidence.FirstBranchLeavesLocalPath ||
            evidence.FirstBranchTargetRva == 0u)
        {
            return;
        }
        evidence.LoopBackAnalyzed = true;
        const RuntimeFunctionView region = ResolveRuntimeFunction(image,
            image.Base + evidence.StackLoadRva);
        if (!region || region.Size() > 0x20000u)
        {
            ++evidence.LoopBackUnresolvedExits;
            evidence.LoopBackFirstUnresolvedRva =
                evidence.FirstBranchTargetRva;
            return;
        }
        constexpr std::size_t instructionBudget = 256u;
        constexpr std::size_t branchBudget = 64u;
        std::vector<std::uint32_t> pending{evidence.FirstBranchTargetRva};
        std::unordered_set<std::uint32_t> visited;
        visited.reserve(instructionBudget);
        const auto unresolved = [&](std::uint32_t address)
        {
            ++evidence.LoopBackUnresolvedExits;
            if (evidence.LoopBackFirstUnresolvedRva == 0u)
            {
                evidence.LoopBackFirstUnresolvedRva = address;
            }
        };
        while (!pending.empty() &&
            evidence.LoopBackInstructions < instructionBudget &&
            evidence.LoopBackBranches < branchBudget)
        {
            const std::uint32_t cursor = pending.back();
            pending.pop_back();
            if (cursor == evidence.StackLoadRva)
            {
                ++evidence.LoopBackReachesStackLoad;
                continue;
            }
            if (cursor == evidence.CallsiteRva)
            {
                ++evidence.LoopBackReachesCallWithoutLoad;
                continue;
            }
            if (!visited.insert(cursor).second)
            {
                continue;
            }
            if (cursor < region.BeginRva || cursor >= region.EndRva ||
                !IsExecutableImageAddress(image, cursor))
            {
                unresolved(cursor);
                continue;
            }
            std::array<std::uint8_t, 15> bytes{};
            const std::uint32_t available = CaptureReadableBytes(
                image, cursor, bytes);
            hde64s instruction{};
            const unsigned int length = available == 0u ? 0u :
                hde64_disasm(bytes.data(), &instruction);
            if (length == 0u || length > available ||
                length > region.EndRva - cursor ||
                (instruction.flags & F_ERROR) != 0u)
            {
                unresolved(cursor);
                continue;
            }
            ++evidence.LoopBackInstructions;
            const std::uint32_t next = cursor + length;
            const bool jumpNear = instruction.opcode == 0xE9u;
            const bool jumpShort = instruction.opcode == 0xEBu;
            const bool jccShort = instruction.opcode >= 0x70u &&
                instruction.opcode <= 0x7Fu;
            const bool jccNear = instruction.opcode == 0x0Fu &&
                instruction.opcode2 >= 0x80u &&
                instruction.opcode2 <= 0x8Fu;
            if (jumpNear || jumpShort || jccShort || jccNear)
            {
                ++evidence.LoopBackBranches;
                const std::int64_t displacement = jumpNear || jccNear
                    ? static_cast<std::int32_t>(instruction.imm.imm32)
                    : static_cast<std::int8_t>(instruction.imm.imm8);
                const std::int64_t target =
                    static_cast<std::int64_t>(next) + displacement;
                if (target < 0 || target > UINT32_MAX)
                {
                    unresolved(cursor);
                }
                else
                {
                    pending.push_back(static_cast<std::uint32_t>(target));
                }
                if (jccShort || jccNear)
                {
                    pending.push_back(next);
                }
                continue;
            }
            if (instruction.opcode == 0xC2u ||
                instruction.opcode == 0xC3u ||
                instruction.opcode == 0xCAu ||
                instruction.opcode == 0xCBu)
            {
                ++evidence.LoopBackTerminalExits;
                continue;
            }
            if ((instruction.opcode == 0xFFu &&
                (instruction.flags & F_MODRM) != 0u &&
                (instruction.modrm_reg == 4u ||
                 instruction.modrm_reg == 5u)) ||
                (instruction.opcode >= 0xE0u && instruction.opcode <= 0xE3u))
            {
                unresolved(cursor);
                continue;
            }
            pending.push_back(next);
        }
        evidence.LoopBackBudgetExceeded = !pending.empty();
        if (evidence.LoopBackBudgetExceeded)
        {
            unresolved(pending.back());
        }
    }

    enum class StackRegisterEffect : std::uint8_t
    {
        Preserved,
        Overwritten,
        Unknown
    };

    [[nodiscard]] StackRegisterEffect InspectStackRegisterEffect(
        const hde64s& instruction, std::uint32_t objectRegister) noexcept
    {
        const std::uint32_t opcode = instruction.opcode;
        if (opcode == 0x90u || opcode == 0x85u ||
            opcode == 0x39u || opcode == 0x3Bu ||
            opcode == 0x3Du || opcode == 0x84u ||
            opcode == 0xE8u || opcode == 0xE9u ||
            opcode == 0xEBu || opcode == 0xC3u ||
            opcode == 0xC2u ||
            (opcode >= 0x70u && opcode <= 0x7Fu) ||
            (opcode == 0x0Fu && instruction.opcode2 >= 0x80u &&
                instruction.opcode2 <= 0x8Fu) ||
            (opcode >= 0x50u && opcode <= 0x57u) ||
            (opcode >= 0xE0u && opcode <= 0xE3u))
        {
            return StackRegisterEffect::Preserved;
        }
        if (opcode >= 0x58u && opcode <= 0x5Fu)
        {
            const std::uint32_t destination =
                (opcode - 0x58u) + (instruction.rex_b != 0u ? 8u : 0u);
            return destination == objectRegister
                ? StackRegisterEffect::Overwritten
                : StackRegisterEffect::Preserved;
        }
        if (opcode >= 0xB0u && opcode <= 0xB7u)
        {
            const auto encoded = opcode - 0xB0u;
            const auto destination = instruction.rex == 0u &&
                encoded >= 4u ? encoded - 4u :
                GeneralRegister(encoded, instruction.rex_b != 0u);
            return destination == objectRegister
                ? StackRegisterEffect::Overwritten
                : StackRegisterEffect::Preserved;
        }
        if (opcode >= 0xB8u && opcode <= 0xBFu)
        {
            const std::uint32_t destination =
                (opcode - 0xB8u) + (instruction.rex_b != 0u ? 8u : 0u);
            return destination == objectRegister
                ? StackRegisterEffect::Overwritten
                : StackRegisterEffect::Preserved;
        }
        if ((instruction.flags & F_MODRM) == 0u)
        {
            return StackRegisterEffect::Unknown;
        }
        const std::uint32_t reg = GeneralRegister(
            instruction.modrm_reg, instruction.rex_r != 0u);
        const std::uint32_t rm = GeneralRegister(
            instruction.modrm_rm, instruction.rex_b != 0u);
        if (opcode == 0x8Bu || opcode == 0x8Du ||
            opcode == 0x33u || opcode == 0x03u || opcode == 0x2Bu)
        {
            return reg == objectRegister
                ? StackRegisterEffect::Overwritten
                : StackRegisterEffect::Preserved;
        }
        if (opcode == 0x89u || opcode == 0x31u ||
            opcode == 0x01u || opcode == 0x29u ||
            opcode == 0xC7u)
        {
            return instruction.modrm_mod == 3u && rm == objectRegister
                ? StackRegisterEffect::Overwritten
                : StackRegisterEffect::Preserved;
        }
        if (opcode == 0x83u || opcode == 0x81u)
        {
            if (instruction.modrm_reg == 7u)
            {
                return StackRegisterEffect::Preserved;
            }
            return instruction.modrm_mod == 3u && rm == objectRegister
                ? StackRegisterEffect::Overwritten
                : StackRegisterEffect::Preserved;
        }
        if (opcode == 0xFFu)
        {
            if (instruction.modrm_reg == 2u ||
                instruction.modrm_reg == 3u)
            {
                return StackRegisterEffect::Preserved;
            }
            if (instruction.modrm_reg == 0u ||
                instruction.modrm_reg == 1u)
            {
                return instruction.modrm_mod == 3u && rm == objectRegister
                    ? StackRegisterEffect::Overwritten
                    : StackRegisterEffect::Preserved;
            }
        }
        return StackRegisterEffect::Unknown;
    }

    struct RaxDefinition final
    {
        std::uint32_t Kind{};
        std::uint32_t InstructionRva{};
        std::uint32_t SourceRegister{0xFFFFFFFFu};
        std::int32_t Displacement{};
        std::uintptr_t Absolute{};
        bool operator==(const RaxDefinition&) const = default;
    };

    void AdvanceRaxDefinition(ImageView image, std::uint32_t rva,
        unsigned int length, const hde64s& instruction,
        RaxDefinition& definition) noexcept
    {
        const auto set = [&](std::uint32_t kind,
            std::uint32_t reg = 0xFFFFFFFFu, std::int32_t displacement = 0,
            std::uintptr_t absolute = 0u)
        {
            definition = {.Kind = kind, .InstructionRva = rva, .SourceRegister = reg, .Displacement = displacement, .Absolute = absolute};
        };
        const auto reg = GeneralRegister(instruction.modrm_reg,
            instruction.rex_r != 0u);
        const auto rm = GeneralRegister(instruction.modrm_rm,
            instruction.rex_b != 0u);
        const auto byteReg = ByteRegister(instruction.modrm_reg,
            instruction.rex_r != 0u, instruction.rex != 0u);
        const auto byteRm = ByteRegister(instruction.modrm_rm,
            instruction.rex_b != 0u, instruction.rex != 0u);
        const auto displacement = [&]() -> std::int32_t
        {
            if ((instruction.flags & F_DISP8) != 0u)
            {
                return static_cast<std::int8_t>(instruction.disp.disp8);
            }
            if ((instruction.flags & F_DISP32) != 0u)
            {
                return static_cast<std::int32_t>(instruction.disp.disp32);
            }
            return 0;
        };
        if (instruction.opcode == 0xE8u ||
            (instruction.opcode == 0xFFu &&
             (instruction.flags & F_MODRM) != 0u &&
             (instruction.modrm_reg == 2u || instruction.modrm_reg == 3u)))
        {
            set(5u);
            return;
        }
        if (instruction.opcode >= 0x58u && instruction.opcode <= 0x5Fu)
        {
            if (instruction.opcode == 0x58u && instruction.rex_b == 0u)
            {
                set(6u);
            }
            return;
        }
        if (instruction.opcode >= 0xB0u && instruction.opcode <= 0xB7u)
        {
            if (ByteRegister(instruction.opcode - 0xB0u,
                instruction.rex_b != 0u, instruction.rex != 0u) == 0u)
            {
                set(7u);
            }
            return;
        }
        if (instruction.opcode >= 0xB8u && instruction.opcode <= 0xBFu)
        {
            if (instruction.opcode == 0xB8u && instruction.rex_b == 0u)
            {
                if (instruction.rex_w != 0u &&
                    (instruction.flags & F_IMM64) != 0u)
                {
                    set(1u, 0xFFFFFFFFu, 0,
                        static_cast<std::uintptr_t>(instruction.imm.imm64));
                }
                else if ((instruction.flags & F_IMM32) != 0u)
                {
                    set(1u, 0xFFFFFFFFu, 0,
                        static_cast<std::uintptr_t>(instruction.imm.imm32));
                }
                else
                {
                    set(7u);
                }
            }
            return;
        }
        if (instruction.opcode == 0x0Fu &&
            (instruction.flags & F_MODRM) != 0u)
        {
            if ((instruction.opcode2 >= 0x40u &&
                 instruction.opcode2 <= 0x4Fu) ||
                instruction.opcode2 == 0xAFu ||
                instruction.opcode2 == 0xB6u ||
                instruction.opcode2 == 0xB7u ||
                instruction.opcode2 == 0xB8u ||
                instruction.opcode2 == 0xBEu ||
                instruction.opcode2 == 0xBFu ||
                instruction.opcode2 == 0xBCu ||
                instruction.opcode2 == 0xBDu)
            {
                if (reg == 0u)
                {
                    set(7u);
                }
                return;
            }
            if (instruction.opcode2 >= 0x90u &&
                instruction.opcode2 <= 0x9Fu)
            {
                if (instruction.modrm_mod == 3u && byteRm == 0u)
                {
                    set(7u);
                }
                return;
            }
        }
        if ((instruction.flags & F_MODRM) != 0u)
        {
            if (instruction.opcode == 0x63u)
            {
                if (reg == 0u)
                {
                    set(7u);
                }
                return;
            }
            if (instruction.opcode == 0x8Bu ||
                instruction.opcode == 0x8Du)
            {
                if (reg != 0u)
                {
                    return;
                }
                if (instruction.opcode == 0x8Bu)
                {
                    if (instruction.modrm_mod == 3u)
                    {
                        if (rm != 0u || instruction.rex_w == 0u)
                        {
                            set(4u, rm);
                        }
                    }
                    else
                    {
                        set(3u, (instruction.flags & F_SIB) != 0u ?
                            0xFFFFFFFFu : rm, displacement());
                    }
                }
                else if (instruction.modrm_mod == 0u &&
                    instruction.modrm_rm == 5u &&
                    (instruction.flags & F_SIB) == 0u &&
                    (instruction.flags & F_DISP32) != 0u &&
                    instruction.rex_w != 0u && instruction.p_67 == 0u &&
                    instruction.p_seg == 0u)
                {
                    const std::int64_t target =
                        static_cast<std::int64_t>(rva) + length +
                        static_cast<std::int32_t>(instruction.disp.disp32);
                    if (target >= 0 &&
                        static_cast<std::uint64_t>(target) < image.Size)
                    {
                        set(2u, 0xFFFFFFFFu, displacement(),
                            reinterpret_cast<std::uintptr_t>(image.Base +
                                static_cast<std::size_t>(target)));
                    }
                    else
                    {
                        set(7u);
                    }
                }
                else
                {
                    set(4u, (instruction.flags & F_SIB) != 0u ?
                        0xFFFFFFFFu : rm, displacement());
                }
                return;
            }
            if (instruction.opcode == 0x89u)
            {
                if (instruction.modrm_mod == 3u && rm == 0u &&
                    (reg != 0u || instruction.rex_w == 0u))
                {
                    set(4u, reg);
                }
                return;
            }
            if (instruction.opcode == 0x31u || instruction.opcode == 0x33u)
            {
                const bool destinationIsRax =
                    (instruction.opcode == 0x31u &&
                     instruction.modrm_mod == 3u && rm == 0u) ||
                    (instruction.opcode == 0x33u && reg == 0u);
                if (destinationIsRax)
                {
                    if (instruction.modrm_mod == 3u && reg == 0u && rm == 0u)
                    {
                        set(8u, 0xFFFFFFFFu, 0, 0u);
                    }
                    else
                    {
                        set(7u);
                    }
                }
                return;
            }
            if (instruction.opcode == 0x83u || instruction.opcode == 0x81u ||
                instruction.opcode == 0x80u || instruction.opcode == 0xC7u ||
                instruction.opcode == 0xC6u || instruction.opcode == 0xFFu)
            {
                if (instruction.opcode == 0xFFu)
                {
                    if (instruction.modrm_reg == 4u ||
                        instruction.modrm_reg == 5u ||
                        instruction.modrm_reg == 6u)
                    {
                        return;
                    }
                }
                if ((instruction.opcode == 0x83u ||
                     instruction.opcode == 0x81u ||
                     instruction.opcode == 0x80u) &&
                    instruction.modrm_reg == 7u)
                {
                    return;
                }
                if (instruction.modrm_mod == 3u &&
                    ((instruction.opcode == 0x80u ||
                      instruction.opcode == 0xC6u) ? byteRm : rm) == 0u)
                {
                    set(7u);
                }
                return;
            }
            if (instruction.opcode == 0x03u || instruction.opcode == 0x2Bu ||
                instruction.opcode == 0x33u || instruction.opcode == 0x0Bu ||
                instruction.opcode == 0x23u || instruction.opcode == 0x8Au)
            {
                if ((instruction.opcode == 0x8Au ? byteReg : reg) == 0u)
                {
                    set(7u);
                }
                return;
            }
            if (instruction.opcode == 0x01u || instruction.opcode == 0x29u ||
                instruction.opcode == 0x09u || instruction.opcode == 0x21u ||
                instruction.opcode == 0x88u)
            {
                if (instruction.modrm_mod == 3u &&
                    (instruction.opcode == 0x88u ? byteRm : rm) == 0u)
                {
                    set(7u);
                }
                return;
            }
            if (instruction.opcode == 0x8Fu &&
                instruction.modrm_reg == 0u)
            {
                if (instruction.modrm_mod == 3u && rm == 0u)
                {
                    set(7u);
                }
                return;
            }
            if (instruction.opcode == 0x39u || instruction.opcode == 0x3Bu ||
                instruction.opcode == 0x85u || instruction.opcode == 0x84u)
            {
                return;
            }
        }
        if (instruction.opcode == 0x90u || instruction.opcode == 0xE9u ||
            instruction.opcode == 0xEBu || instruction.opcode == 0xC3u ||
            instruction.opcode == 0xC2u || instruction.opcode == 0x3Du ||
            instruction.opcode == 0x3Cu || instruction.opcode == 0xA8u ||
            instruction.opcode == 0xA9u || instruction.opcode == 0x68u ||
            instruction.opcode == 0x6Au || instruction.opcode == 0x9Cu ||
            instruction.opcode == 0x9Du || instruction.opcode == 0xC9u ||
            (instruction.opcode >= 0xF8u && instruction.opcode <= 0xFDu) ||
            (instruction.opcode >= 0xE0u && instruction.opcode <= 0xE3u) ||
            (instruction.opcode >= 0x50u && instruction.opcode <= 0x57u) ||
            (instruction.opcode >= 0x70u && instruction.opcode <= 0x7Fu) ||
            (instruction.opcode == 0x0Fu &&
             ((instruction.opcode2 >= 0x80u && instruction.opcode2 <= 0x8Fu) ||
              (instruction.opcode2 == 0x1Fu &&
               instruction.modrm_reg == 0u))))
        {
            return;
        }
        set(7u);
    }

    void AdvanceNonvolatileDefinition(ImageView image, std::uint32_t rva,
        unsigned int length, const hde64s& instruction,
        RaxDefinition& definition,
        std::uint32_t trackedRegister) noexcept
    {
        const auto set = [&](std::uint32_t kind,
            std::uint32_t source = 0xFFFFFFFFu,
            std::int32_t displacement = 0,
            std::uintptr_t absolute = 0u)
        {
            definition = {.Kind = kind, .InstructionRva = rva, .SourceRegister = source, .Displacement = displacement, .Absolute = absolute};
        };
        const auto reg = GeneralRegister(instruction.modrm_reg,
            instruction.rex_r != 0u);
        const auto rm = GeneralRegister(instruction.modrm_rm,
            instruction.rex_b != 0u);
        const auto byteReg = ByteRegister(instruction.modrm_reg,
            instruction.rex_r != 0u, instruction.rex != 0u);
        const auto byteRm = ByteRegister(instruction.modrm_rm,
            instruction.rex_b != 0u, instruction.rex != 0u);
        const auto displacement = [&]() -> std::int32_t
        {
            if ((instruction.flags & F_DISP8) != 0u)
            {
                return static_cast<std::int8_t>(instruction.disp.disp8);
            }
            if ((instruction.flags & F_DISP32) != 0u)
            {
                return static_cast<std::int32_t>(instruction.disp.disp32);
            }
            return 0;
        };
        if (instruction.opcode == 0xE8u ||
            (instruction.opcode == 0xFFu &&
             (instruction.flags & F_MODRM) != 0u &&
             (instruction.modrm_reg == 2u || instruction.modrm_reg == 3u)))
        {
            return;
        }
        if (instruction.opcode >= 0x58u && instruction.opcode <= 0x5Fu)
        {
            if (GeneralRegister(instruction.opcode - 0x58u,
                instruction.rex_b != 0u) == trackedRegister)
            {
                set(6u);
            }
            return;
        }
        if (instruction.opcode >= 0xB0u && instruction.opcode <= 0xB7u)
        {
            const auto destination = ByteRegister(
                instruction.opcode - 0xB0u, instruction.rex_b != 0u,
                instruction.rex != 0u);
            if (destination == trackedRegister)
            {
                set(7u);
            }
            return;
        }
        if (instruction.opcode >= 0xB8u && instruction.opcode <= 0xBFu)
        {
            if (GeneralRegister(instruction.opcode - 0xB8u,
                instruction.rex_b != 0u) == trackedRegister)
            {
                if (instruction.rex_w != 0u &&
                    (instruction.flags & F_IMM64) != 0u)
                {
                    set(1u, 0xFFFFFFFFu, 0,
                        static_cast<std::uintptr_t>(instruction.imm.imm64));
                }
                else if ((instruction.flags & F_IMM32) != 0u)
                {
                    set(1u, 0xFFFFFFFFu, 0,
                        static_cast<std::uintptr_t>(instruction.imm.imm32));
                }
                else
                {
                    set(7u);
                }
            }
            return;
        }
        if (instruction.opcode == 0x0Fu &&
            (instruction.flags & F_MODRM) != 0u)
        {
            if ((instruction.opcode2 >= 0x40u &&
                 instruction.opcode2 <= 0x4Fu) ||
                instruction.opcode2 == 0xAFu ||
                instruction.opcode2 == 0xB6u ||
                instruction.opcode2 == 0xB7u ||
                instruction.opcode2 == 0xB8u ||
                instruction.opcode2 == 0xBEu ||
                instruction.opcode2 == 0xBFu ||
                instruction.opcode2 == 0xBCu ||
                instruction.opcode2 == 0xBDu)
            {
                if (reg == trackedRegister)
                {
                    set(7u);
                }
                return;
            }
            if (instruction.opcode2 >= 0x90u &&
                instruction.opcode2 <= 0x9Fu)
            {
                if (instruction.modrm_mod == 3u &&
                    byteRm == trackedRegister)
                {
                    set(7u);
                }
                return;
            }
        }
        if ((instruction.flags & F_MODRM) != 0u)
        {
            if (instruction.opcode == 0x63u)
            {
                if (reg == trackedRegister)
                {
                    set(7u);
                }
                return;
            }
            if (instruction.opcode == 0x8Bu || instruction.opcode == 0x8Du)
            {
                if (reg != trackedRegister)
                {
                    return;
                }
                if (instruction.opcode == 0x8Bu)
                {
                    if (instruction.modrm_mod == 3u)
                    {
                        set(4u, rm);
                    }
                    else
                    {
                        set(3u, (instruction.flags & F_SIB) != 0u ?
                            0xFFFFFFFFu : rm, displacement());
                    }
                }
                else if (instruction.modrm_mod == 0u &&
                    instruction.modrm_rm == 5u &&
                    (instruction.flags & F_SIB) == 0u &&
                    (instruction.flags & F_DISP32) != 0u &&
                    instruction.rex_w != 0u && instruction.p_67 == 0u &&
                    instruction.p_seg == 0u)
                {
                    const std::int64_t target =
                        static_cast<std::int64_t>(rva) + length +
                        static_cast<std::int32_t>(instruction.disp.disp32);
                    if (target >= 0 &&
                        static_cast<std::uint64_t>(target) < image.Size)
                    {
                        set(2u, 0xFFFFFFFFu, displacement(),
                            reinterpret_cast<std::uintptr_t>(image.Base +
                                static_cast<std::size_t>(target)));
                    }
                    else
                    {
                        set(7u);
                    }
                }
                else
                {
                    set(4u, (instruction.flags & F_SIB) != 0u ?
                        0xFFFFFFFFu : rm, displacement());
                }
                return;
            }
            if (instruction.opcode == 0x89u)
            {
                if (instruction.modrm_mod == 3u && rm == trackedRegister)
                {
                    set(4u, reg);
                }
                return;
            }
            if (instruction.opcode == 0x31u || instruction.opcode == 0x33u)
            {
                const bool destination =
                    (instruction.opcode == 0x31u &&
                     instruction.modrm_mod == 3u && rm == trackedRegister) ||
                    (instruction.opcode == 0x33u && reg == trackedRegister);
                if (destination)
                {
                    if (instruction.modrm_mod == 3u &&
                        reg == trackedRegister && rm == trackedRegister)
                    {
                        set(8u, 0xFFFFFFFFu, 0, 0u);
                    }
                    else
                    {
                        set(7u);
                    }
                }
                return;
            }
            if (instruction.opcode == 0x83u ||
                instruction.opcode == 0x81u ||
                instruction.opcode == 0x80u)
            {
                if (instruction.modrm_reg == 7u)
                {
                    return;
                }
                if (instruction.modrm_mod == 3u &&
                    (instruction.opcode == 0x80u ? byteRm : rm) ==
                        trackedRegister)
                {
                    set(7u);
                }
                return;
            }
            if (instruction.opcode == 0xC7u ||
                instruction.opcode == 0xC6u ||
                instruction.opcode == 0xFFu)
            {
                if (instruction.opcode == 0xFFu &&
                    (instruction.modrm_reg == 4u ||
                     instruction.modrm_reg == 5u ||
                     instruction.modrm_reg == 6u))
                {
                    return;
                }
                if (instruction.modrm_mod == 3u &&
                    (instruction.opcode == 0xC6u ? byteRm : rm) ==
                        trackedRegister)
                {
                    set(7u);
                }
                return;
            }
            if (instruction.opcode == 0x39u || instruction.opcode == 0x3Bu ||
                instruction.opcode == 0x85u || instruction.opcode == 0x84u)
            {
                return;
            }
            if (instruction.opcode == 0x01u || instruction.opcode == 0x29u ||
                instruction.opcode == 0x09u || instruction.opcode == 0x21u ||
                instruction.opcode == 0x88u || instruction.opcode == 0x87u)
            {
                if (instruction.modrm_mod == 3u &&
                    ((instruction.opcode == 0x88u ? byteRm : rm) ==
                        trackedRegister ||
                     (instruction.opcode == 0x87u && reg == trackedRegister)))
                {
                    set(7u);
                }
                return;
            }
            if (instruction.opcode == 0x03u || instruction.opcode == 0x2Bu ||
                instruction.opcode == 0x0Bu || instruction.opcode == 0x23u ||
                instruction.opcode == 0x8Au)
            {
                if ((instruction.opcode == 0x8Au ? byteReg : reg) ==
                    trackedRegister)
                {
                    set(7u);
                }
                return;
            }
            if (instruction.opcode == 0x8Fu &&
                instruction.modrm_reg == 0u)
            {
                if (instruction.modrm_mod == 3u && rm == trackedRegister)
                {
                    set(7u);
                }
                return;
            }
        }
        if (instruction.opcode == 0x90u || instruction.opcode == 0xE9u ||
            instruction.opcode == 0xEBu || instruction.opcode == 0xC3u ||
            instruction.opcode == 0xC2u || instruction.opcode == 0x3Du ||
            instruction.opcode == 0x3Cu || instruction.opcode == 0xA8u ||
            instruction.opcode == 0xA9u || instruction.opcode == 0x68u ||
            instruction.opcode == 0x6Au || instruction.opcode == 0x9Cu ||
            instruction.opcode == 0x9Du || instruction.opcode == 0xC9u ||
            (instruction.opcode >= 0xF8u && instruction.opcode <= 0xFDu) ||
            (instruction.opcode >= 0xE0u && instruction.opcode <= 0xE3u) ||
            (instruction.opcode >= 0x50u && instruction.opcode <= 0x57u) ||
            (instruction.opcode >= 0x70u && instruction.opcode <= 0x7Fu) ||
            (instruction.opcode == 0x0Fu &&
             ((instruction.opcode2 >= 0x80u &&
               instruction.opcode2 <= 0x8Fu) ||
              (instruction.opcode2 == 0x1Fu &&
               instruction.modrm_reg == 0u))))
        {
            return;
        }
        set(7u);
    }

    struct IndirectJumpProbe final
    {
        std::uint32_t Mode{};
        std::uint32_t Register{0xFFFFFFFFu};
        std::int32_t Displacement{};
        std::uint32_t SlotRva{};
        std::uint32_t TargetRva{};
        std::uint32_t Status{};
    };

    [[nodiscard]] IndirectJumpProbe ProbeStaticIndirectJump(
        ImageView image, std::uint32_t source, unsigned int length,
        const hde64s& instruction, std::uint32_t previousRva,
        unsigned int previousLength) noexcept
    {
        IndirectJumpProbe result{};
        if (instruction.modrm_mod == 3u)
        {
            result.Mode = 1u;
            result.Register = GeneralRegister(instruction.modrm_rm,
                instruction.rex_b != 0u);
            if (previousRva != 0u &&
                static_cast<std::uint64_t>(previousRva) + previousLength == source)
            {
                std::array<std::uint8_t, 15> previousBytes{};
                const auto available = CaptureReadableBytes(image, previousRva,
                    previousBytes);
                hde64s previous{};
                if (available >= previousLength && previousLength != 0u &&
                    hde64_disasm(previousBytes.data(), &previous) == previousLength &&
                    (previous.flags & F_ERROR) == 0u &&
                    result.Register == GeneralRegister(0u, false))
                {
                    std::uint64_t absolute = 0u;
                    bool known = false;
                    if (previous.opcode == 0xB8u && previous.rex_w != 0u &&
                        previous.rex_b == 0u &&
                        (previous.flags & F_IMM64) != 0u)
                    {
                        absolute = previous.imm.imm64;
                        known = true;
                    }
                    else if (previous.opcode == 0x8Du && previous.rex_w != 0u &&
                        previous.modrm_reg == 0u && previous.rex_r == 0u &&
                        previous.modrm_mod == 0u && previous.modrm_rm == 5u &&
                        (previous.flags & F_DISP32) != 0u &&
                        previous.p_67 == 0u && previous.p_seg == 0u)
                    {
                        const std::int64_t target =
                            static_cast<std::int64_t>(previousRva) +
                            previousLength +
                            static_cast<std::int32_t>(previous.disp.disp32);
                        if (target >= 0 &&
                            static_cast<std::uint64_t>(target) < image.Size)
                        {
                            absolute = reinterpret_cast<std::uintptr_t>(
                                image.Base + static_cast<std::size_t>(target));
                            known = true;
                        }
                    }
                    if (known)
                    {
                        const auto base = reinterpret_cast<std::uintptr_t>(image.Base);
                        if (absolute >= base && absolute - base < image.Size)
                        {
                            const auto target = static_cast<std::uint32_t>(absolute - base);
                            if (IsExecutableImageAddress(image, target) &&
                                (FindImageSection(image, target).Characteristics &
                                    IMAGE_SCN_MEM_EXECUTE) != 0u)
                            {
                                result.TargetRva = target;
                                result.Status = 1u;
                            }
                        }
                    }
                }
            }
            return result;
        }
        result.Mode = 2u;
        result.Register = GeneralRegister(instruction.modrm_rm,
            instruction.rex_b != 0u);
        if ((instruction.flags & F_DISP8) != 0u)
        {
            result.Displacement = static_cast<std::int8_t>(instruction.disp.disp8);
        }
        else if ((instruction.flags & F_DISP32) != 0u)
        {
            result.Displacement = static_cast<std::int32_t>(instruction.disp.disp32);
        }
        if (instruction.modrm_mod != 0u || instruction.modrm_rm != 5u ||
            (instruction.flags & F_SIB) != 0u ||
            (instruction.flags & F_DISP32) == 0u ||
            instruction.p_67 != 0u || instruction.p_seg != 0u)
        {
            return result;
        }
        result.Mode = 3u;
        result.Register = 0xFFFFFFFFu;
        const std::int64_t slot = static_cast<std::int64_t>(source) +
            length + result.Displacement;
        if (slot < 0 || static_cast<std::uint64_t>(slot) >= image.Size)
        {
            return result;
        }
        result.SlotRva = static_cast<std::uint32_t>(slot);
        const SectionAtRva section = FindImageSection(image, result.SlotRva);
        if (section.End <= result.SlotRva ||
            (section.Characteristics & IMAGE_SCN_MEM_WRITE) != 0u)
        {
            return result;
        }
        std::array<std::uint8_t, sizeof(std::uintptr_t)> pointerBytes{};
        if (CaptureReadableBytes(image, result.SlotRva, pointerBytes) !=
            pointerBytes.size())
        {
            return result;
        }
        std::uintptr_t absolute{};
        std::memcpy(&absolute, pointerBytes.data(), sizeof(absolute));
        const auto base = reinterpret_cast<std::uintptr_t>(image.Base);
        if (absolute < base || absolute - base >= image.Size)
        {
            return result;
        }
        const auto target = static_cast<std::uint32_t>(absolute - base);
        if (!IsExecutableImageAddress(image, target) ||
            (FindImageSection(image, target).Characteristics &
                IMAGE_SCN_MEM_EXECUTE) == 0u)
        {
            return result;
        }
        result.TargetRva = target;
        result.Status = 2u;
        return result;
    }

    [[nodiscard]] bool ResolveRaxDefinedJump(ImageView image,
        const hde64s& instruction, const RaxDefinition& definition,
        IndirectJumpProbe& probe) noexcept
    {
        if ((definition.Kind != 1u && definition.Kind != 2u) ||
            probe.Register != 0u || probe.Status != 0u ||
            instruction.modrm_reg != 4u)
        {
            return false;
        }
        std::uintptr_t absolute = definition.Absolute;
        const auto base = reinterpret_cast<std::uintptr_t>(image.Base);
        if (probe.Mode == 2u)
        {
            if (instruction.modrm_mod == 3u ||
                (instruction.flags & F_SIB) != 0u)
            {
                return false;
            }
            if (probe.Displacement >= 0)
            {
                if (absolute > UINTPTR_MAX -
                    static_cast<std::uintptr_t>(probe.Displacement))
                {
                    return false;
                }
                absolute += static_cast<std::uintptr_t>(probe.Displacement);
            }
            else
            {
                const auto magnitude = static_cast<std::uintptr_t>(
                    -static_cast<std::int64_t>(probe.Displacement));
                if (absolute < magnitude)
                {
                    return false;
                }
                absolute -= magnitude;
            }
            if (absolute < base || absolute - base > image.Size ||
                image.Size - (absolute - base) < sizeof(std::uintptr_t))
            {
                return false;
            }
            const auto slot = static_cast<std::uint32_t>(absolute - base);
            const auto section = FindImageSection(image, slot);
            if (section.End < slot ||
                static_cast<std::size_t>(section.End) - slot < sizeof(std::uintptr_t) ||
                (section.Characteristics & IMAGE_SCN_MEM_WRITE) != 0u)
            {
                return false;
            }
            std::array<std::uint8_t, sizeof(std::uintptr_t)> bytes{};
            if (CaptureReadableBytes(image, slot, bytes) != bytes.size())
            {
                return false;
            }
            std::memcpy(&absolute, bytes.data(), sizeof(absolute));
            probe.SlotRva = slot;
        }
        else if (probe.Mode != 1u)
        {
            return false;
        }
        if (absolute < base || absolute - base >= image.Size)
        {
            return false;
        }
        const auto target = static_cast<std::uint32_t>(absolute - base);
        if (!IsExecutableImageAddress(image, target) ||
            (FindImageSection(image, target).Characteristics &
                IMAGE_SCN_MEM_EXECUTE) == 0u)
        {
            return false;
        }
        probe.TargetRva = target;
        probe.Status = probe.Mode == 1u ? 3u : 4u;
        return true;
    }

    void TraceEnhancedStackEntryFlow(ImageView image,
        CEventGenerator::EnhancedStackPathEvidence& evidence)
    {
        if ((evidence.Flags & 4u) == 0u ||
            evidence.StackLoadRva == 0u || evidence.CallsiteRva == 0u)
        {
            return;
        }
        const RuntimeFunctionView rootRegion = ResolveRuntimeFunction(image,
            image.Base + evidence.StackLoadRva);
        if (!rootRegion || rootRegion.Size() > 0x20000u ||
            evidence.CallsiteRva < rootRegion.BeginRva ||
            evidence.CallsiteRva >= rootRegion.EndRva)
        {
            return;
        }
        evidence.EntryAnalyzed = true;
        evidence.EntryFunctionRva = rootRegion.BeginRva;
        constexpr std::uint32_t instructionBudget = 4096u;
        constexpr std::uint32_t branchBudget = 1024u;
        constexpr std::uint32_t crossDepthLimit = 6u;
        constexpr std::size_t regionLimit = 12u;
        constexpr std::uint32_t provisionalLimit = 4u;
        struct EntryState final
        {
            std::uint32_t Rva{};
            std::uint8_t Definition{};
            std::uint8_t RegionIndex{};
            std::uint8_t Depth{};
            std::uint32_t PreviousRva{};
            std::uint8_t PreviousLength{};
            RaxDefinition Rax{};
            RaxDefinition Rdi{};
            RaxDefinition Rbx{};
            RaxDefinition RaxBase{};
            RaxDefinition RaxBaseParent{};
            RaxDefinition RaxBaseGrandparent{};
            RaxDefinition RdiBase{};
            RaxDefinition RbxBase{};
            RaxDefinition Rsi{};
            RaxDefinition Rdx{};
            std::uint32_t IncomingRva{};
            std::uint8_t IncomingKind{};
        };
        struct EntryRegion final
        {
            RuntimeFunctionView Range{};
            bool Provisional{};
        };
        std::vector<EntryRegion> regions{{.Range = rootRegion, .Provisional = false}};
        std::vector<EntryState> pending{{.Rva = rootRegion.BeginRva, .Definition = 0u, .RegionIndex = 0u, .Depth = 0u}};
        struct VisitKey final
        {
            std::uint32_t Rva{};
            std::uint32_t PreviousRva{};
            std::uint8_t Definition{};
            std::uint8_t Region{};
            RaxDefinition Rax{};
            RaxDefinition Rdi{};
            RaxDefinition Rbx{};
            RaxDefinition RaxBase{};
            RaxDefinition RaxBaseParent{};
            RaxDefinition RaxBaseGrandparent{};
            RaxDefinition RdiBase{};
            RaxDefinition RbxBase{};
            RaxDefinition Rsi{};
            RaxDefinition Rdx{};
            bool operator==(const VisitKey&) const = default;
        };
        struct VisitHash final
        {
            [[nodiscard]] std::size_t operator()(const VisitKey& key) const noexcept
            {
                std::uint64_t value =
                    (static_cast<std::uint64_t>(key.Rva) << 32u) |
                    key.PreviousRva;
                value ^= static_cast<std::uint64_t>(key.Definition) << 16u;
                value ^= static_cast<std::uint64_t>(key.Region) << 24u;
                const auto mix = [&](const RaxDefinition& source)
                {
                    value ^= static_cast<std::uint64_t>(source.Kind) *
                        0xD6E8FEB86659FD93ULL;
                    value ^= static_cast<std::uint64_t>(source.InstructionRva) *
                        0x9E3779B185EBCA87ULL;
                    value ^= static_cast<std::uint64_t>(source.SourceRegister) *
                        0xA0761D6478BD642FULL;
                    value ^= static_cast<std::uint32_t>(source.Displacement) *
                        0xE7037ED1A0B428DBULL;
                    value ^= static_cast<std::uint64_t>(source.Absolute) *
                        0x8EBC6AF09C88C6E3ULL;
                    value ^= value >> 33u;
                    value *= 0xff51afd7ed558ccdULL;
                };
                mix(key.Rax);
                mix(key.Rdi);
                mix(key.Rbx);
                mix(key.RaxBase);
                mix(key.RaxBaseParent);
                mix(key.RaxBaseGrandparent);
                mix(key.RdiBase);
                mix(key.RbxBase);
                mix(key.Rsi);
                mix(key.Rdx);
                return static_cast<std::size_t>(value ^ (value >> 33u));
            }
        };
        std::unordered_map<VisitKey, std::uint8_t, VisitHash> bestDepth;
        bestDepth.reserve(instructionBudget);
        evidence.EntryAcceptedRegions = 1u;
        const auto unresolved = [&](std::uint32_t source,
            std::uint32_t target, std::uint32_t reason,
            const hde64s* instruction = nullptr,
            unsigned int length = 0u)
        {
            ++evidence.EntryUnresolvedExits;
            if (reason < evidence.EntryUnresolvedReasonCounts.size())
            {
                ++evidence.EntryUnresolvedReasonCounts[reason];
            }
            if (evidence.EntryFirstUnresolvedRva == 0u)
            {
                evidence.EntryFirstUnresolvedRva = target;
            }
            if (evidence.EntryUnresolvedSampleCount <
                evidence.EntryUnresolvedSamples.size())
            {
                auto& sample = evidence.EntryUnresolvedSamples[
                    evidence.EntryUnresolvedSampleCount++];
                sample.SourceRva = source;
                sample.TargetRva = target;
                sample.Reason = reason;
                if (instruction != nullptr)
                {
                    sample.Opcode = instruction->opcode;
                    sample.Opcode2 = instruction->opcode2;
                    sample.Modrm = instruction->modrm;
                    sample.Length = length;
                }
            }
        };
        const auto enqueue = [&](const EntryState& source,
            std::uint32_t target, std::uint8_t edgeKind)
        {
            const bool directBranch = edgeKind >= 2u;
            const auto& current = regions[source.RegionIndex].Range;
            if (target >= current.BeginRva && target < current.EndRva)
            {
                EntryState nextState = source;
                nextState.Rva = target;
                nextState.PreviousRva = directBranch ? 0u : source.Rva;
                nextState.PreviousLength = directBranch ? 0u :
                    static_cast<std::uint8_t>(target >= source.Rva ?
                        target - source.Rva : 0u);
                nextState.IncomingRva = source.Rva;
                nextState.IncomingKind = edgeKind;
                pending.push_back(nextState);
                return;
            }
            ++evidence.EntryCrossFunctionEdges;
            if (!directBranch)
            {
                ++evidence.EntryCrossRejected;
                unresolved(source.Rva, target, 8u);
                return;
            }
            if (target >= image.Size)
            {
                ++evidence.EntryCrossRejected;
                unresolved(source.Rva, target, 1u);
                return;
            }
            const SectionAtRva section = FindImageSection(image, target);
            if ((section.Characteristics & IMAGE_SCN_MEM_EXECUTE) == 0u ||
                !IsExecutableImageAddress(image, target))
            {
                ++evidence.EntryCrossRejected;
                unresolved(source.Rva, target, 2u);
                return;
            }
            std::size_t index = regions.size();
            for (std::size_t i = 0u; i < regions.size(); ++i)
            {
                const auto& range = regions[i].Range;
                if (target >= range.BeginRva && target < range.EndRva)
                {
                    index = i;
                    break;
                }
            }
            RuntimeFunctionView destination{};
            bool provisional = false;
            if (index == regions.size())
            {
                destination = ResolveRuntimeFunction(image,
                    image.Base + target);
                if (!destination)
                {
                    const ProvisionalCodeProbe probe =
                        ProbeUnwindlessBranchTarget(image, target, section);
                    destination = probe.Region;
                    provisional = static_cast<bool>(destination);
                }
                if (!destination || destination.Size() > 0x20000u ||
                    target < destination.BeginRva ||
                    target >= destination.EndRva)
                {
                    ++evidence.EntryCrossRejected;
                    unresolved(source.Rva, target, 3u);
                    return;
                }
            }
            if (source.Depth >= crossDepthLimit)
            {
                ++evidence.EntryCrossRejected;
                unresolved(source.Rva, target, 4u);
                return;
            }
            if (index == regions.size() && regions.size() >= regionLimit)
            {
                ++evidence.EntryCrossRejected;
                unresolved(source.Rva, target, 9u);
                return;
            }
            if (index == regions.size() && provisional &&
                evidence.EntryProvisionalRegions >= provisionalLimit)
            {
                ++evidence.EntryCrossRejected;
                unresolved(source.Rva, target, 10u);
                return;
            }
            if (index == regions.size())
            {
                index = regions.size();
                regions.push_back({.Range = destination, .Provisional = provisional});
                evidence.EntryAcceptedRegions =
                    static_cast<std::uint32_t>(regions.size());
                evidence.EntryProvisionalRegions += provisional ? 1u : 0u;
            }
            ++evidence.EntryCrossFollowed;
            EntryState nextState = source;
            nextState.Rva = target;
            nextState.RegionIndex = static_cast<std::uint8_t>(index);
            nextState.Depth = static_cast<std::uint8_t>(source.Depth + 1u);
            nextState.PreviousRva = 0u;
            nextState.PreviousLength = 0u;
            nextState.IncomingRva = source.Rva;
            nextState.IncomingKind = edgeKind;
            pending.push_back(nextState);
        };
        while (!pending.empty() &&
            evidence.EntryInstructions < instructionBudget &&
            evidence.EntryBranches < branchBudget)
        {
            EntryState state = pending.back();
            pending.pop_back();
            if (state.Rva == evidence.CallsiteRva)
            {
                switch (state.Definition)
                {
                case 0u: ++evidence.EntryCallWithoutLoad; break;
                case 1u: ++evidence.EntryCallWithLoad; break;
                case 2u: ++evidence.EntryCallWithOverwrite; break;
                default: ++evidence.EntryCallWithUnknownWrite; break;
                }
                continue;
            }
            const VisitKey key{.Rva = state.Rva, .PreviousRva = state.PreviousRva,
                .Definition = state.Definition, .Region = state.RegionIndex, .Rax = state.Rax,
                .Rdi = state.Rdi, .Rbx = state.Rbx, .RaxBase = state.RaxBase,
                .RaxBaseParent = state.RaxBaseParent, .RaxBaseGrandparent = state.RaxBaseGrandparent,
                .RdiBase = state.RdiBase, .RbxBase = state.RbxBase, .Rsi = state.Rsi, .Rdx = state.Rdx};
            const auto [it, inserted] = bestDepth.try_emplace(key, state.Depth);
            if (!inserted)
            {
                if (state.Depth >= it->second)
                {
                    continue;
                }
                it->second = state.Depth;
                ++evidence.EntryLowerDepthRevisits;
            }
            const auto& region = regions[state.RegionIndex].Range;
            if (state.Rva < region.BeginRva ||
                state.Rva >= region.EndRva ||
                !IsExecutableImageAddress(image, state.Rva))
            {
                unresolved(state.Rva, state.Rva, 2u);
                continue;
            }
            std::array<std::uint8_t, 15> bytes{};
            const std::uint32_t available = CaptureReadableBytes(
                image, state.Rva, bytes);
            hde64s instruction{};
            const unsigned int length = available == 0u ? 0u :
                hde64_disasm(bytes.data(), &instruction);
            if (length == 0u || length > available ||
                length > region.EndRva - state.Rva ||
                (instruction.flags & F_ERROR) != 0u)
            {
                unresolved(state.Rva, state.Rva, 5u);
                continue;
            }
            ++evidence.EntryInstructions;
            if (instruction.opcode == 0xCCu ||
                (instruction.opcode == 0x0Fu &&
                 instruction.opcode2 == 0x0Bu))
            {
                bool verified = false;
                std::uint32_t predecessorOpcode{};
                unsigned int predecessorLength{};
                if (state.IncomingKind != 0u &&
                    state.IncomingRva < image.Size)
                {
                    std::array<std::uint8_t, 15> predecessorBytes{};
                    const auto readable = CaptureReadableBytes(image,
                        state.IncomingRva, predecessorBytes);
                    hde64s predecessor{};
                    predecessorLength = readable == 0u ? 0u :
                        hde64_disasm(predecessorBytes.data(), &predecessor);
                    if (predecessorLength != 0u &&
                        predecessorLength <= readable &&
                        (predecessor.flags & F_ERROR) == 0u)
                    {
                        predecessorOpcode = predecessor.opcode;
                        const auto following =
                            static_cast<std::uint64_t>(state.IncomingRva) +
                            predecessorLength;
                        if (state.IncomingKind == 1u)
                        {
                            verified = following == state.Rva;
                        }
                        else
                        {
                            const bool isNearBranch = predecessor.opcode == 0xE9u ||
                                (predecessor.opcode == 0x0Fu &&
                                 predecessor.opcode2 >= 0x80u &&
                                 predecessor.opcode2 <= 0x8Fu);
                            const bool shortBranch =
                                predecessor.opcode == 0xEBu ||
                                (predecessor.opcode >= 0x70u &&
                                 predecessor.opcode <= 0x7Fu) ||
                                (predecessor.opcode >= 0xE0u &&
                                 predecessor.opcode <= 0xE3u);
                            if (isNearBranch || shortBranch)
                            {
                                const std::int64_t displacement = isNearBranch ?
                                    static_cast<std::int32_t>(
                                        predecessor.imm.imm32) :
                                    static_cast<std::int8_t>(
                                        predecessor.imm.imm8);
                                verified = static_cast<std::int64_t>(following) +
                                    displacement == state.Rva;
                            }
                        }
                    }
                }
                if (!verified)
                {
                    ++evidence.EntryTrapUnverifiedEdges;
                }
                else if (state.IncomingKind == 1u)
                {
                    ++evidence.EntryTrapFallthroughEdges;
                }
                else
                {
                    ++evidence.EntryTrapDirectEdges;
                }
                if (evidence.EntryTrapSampleCount <
                    evidence.EntryTrapSamples.size())
                {
                    auto& sample = evidence.EntryTrapSamples[
                        evidence.EntryTrapSampleCount++];
                    sample.TrapRva = state.Rva;
                    sample.SourceRva = state.IncomingRva;
                    sample.EdgeKind = state.IncomingKind;
                    sample.SourceOpcode = predecessorOpcode;
                    sample.SourceLength = predecessorLength;
                    sample.EdgeVerified = verified;
                }
                unresolved(state.Rva, state.Rva, 11u,
                    &instruction, length);
                continue;
            }
            if (state.Rva == evidence.StackLoadRva)
            {
                state.Definition = 1u;
            }
            else if (state.Definition == 1u)
            {
                switch (InspectStackRegisterEffect(instruction,
                    evidence.ObjectRegister))
                {
                case StackRegisterEffect::Overwritten:
                    state.Definition = 2u;
                    break;
                case StackRegisterEffect::Unknown:
                    state.Definition = 3u;
                    break;
                default:
                    break;
                }
            }
            const RaxDefinition previousRax = state.Rax;
            const RaxDefinition previousRdi = state.Rdi;
            const RaxDefinition previousRbx = state.Rbx;
            const RaxDefinition previousRsi = state.Rsi;
            const RaxDefinition previousRdx = state.Rdx;
            const RaxDefinition previousRaxBase = state.RaxBase;
            const RaxDefinition previousRaxBaseParent = state.RaxBaseParent;
            const RaxDefinition previousRdiBase = state.RdiBase;
            const RaxDefinition previousRbxBase = state.RbxBase;
            AdvanceRaxDefinition(image, state.Rva, length,
                instruction, state.Rax);
            AdvanceNonvolatileDefinition(image, state.Rva, length,
                instruction, state.Rdi, 7u);
            AdvanceNonvolatileDefinition(image, state.Rva, length,
                instruction, state.Rbx, 3u);
            AdvanceNonvolatileDefinition(image, state.Rva, length,
                instruction, state.Rsi, 6u);
            if (instruction.opcode == 0xE8u ||
                (instruction.opcode == 0xFFu &&
                 (instruction.flags & F_MODRM) != 0u &&
                 (instruction.modrm_reg == 2u ||
                  instruction.modrm_reg == 3u)))
            {
                state.Rdx = {.Kind = 7u, .InstructionRva = state.Rva};
            }
            else
            {
                AdvanceNonvolatileDefinition(image, state.Rva, length,
                    instruction, state.Rdx, 2u);
            }
            if (state.Rax.InstructionRva == state.Rva)
            {
                if (state.Rax.SourceRegister == 7u &&
                    (state.Rax.Kind == 3u || state.Rax.Kind == 4u))
                {
                    state.RaxBase = previousRdi;
                    state.RaxBaseParent = previousRdiBase;
                    state.RaxBaseGrandparent = {};
                }
                else if (state.Rax.SourceRegister == 0u &&
                    (state.Rax.Kind == 3u || state.Rax.Kind == 4u))
                {
                    state.RaxBase = previousRax;
                    state.RaxBaseParent = previousRaxBase;
                    state.RaxBaseGrandparent = previousRaxBaseParent;
                }
                else if (state.Rax.SourceRegister == 3u &&
                    (state.Rax.Kind == 3u || state.Rax.Kind == 4u))
                {
                    state.RaxBase = previousRbx;
                    state.RaxBaseParent = previousRbxBase;
                    state.RaxBaseGrandparent = {};
                }
                else
                {
                    state.RaxBase = {};
                    state.RaxBaseParent = {};
                    state.RaxBaseGrandparent = {};
                }
            }
            if (state.Rdi.InstructionRva == state.Rva)
            {
                state.RdiBase = (state.Rdi.Kind == 3u ||
                    state.Rdi.Kind == 4u) ?
                    state.Rdi.SourceRegister == 0u ? previousRax :
                    state.Rdi.SourceRegister == 3u ? previousRbx :
                    state.Rdi.SourceRegister == 7u ? previousRdi :
                    state.Rdi.SourceRegister == 6u ? previousRsi :
                    RaxDefinition{} : RaxDefinition{};
            }
            if (state.Rbx.InstructionRva == state.Rva)
            {
                state.RbxBase = (state.Rbx.Kind == 3u ||
                    state.Rbx.Kind == 4u) ?
                    state.Rbx.SourceRegister == 0u ? previousRax :
                    state.Rbx.SourceRegister == 7u ? previousRdi :
                    state.Rbx.SourceRegister == 3u ? previousRbx :
                    state.Rbx.SourceRegister == 2u ? previousRdx :
                    RaxDefinition{} : RaxDefinition{};
            }
            const std::uint32_t next = state.Rva + length;
            const bool nearJump = instruction.opcode == 0xE9u;
            const bool shortJump = instruction.opcode == 0xEBu;
            const bool shortConditional = instruction.opcode >= 0x70u &&
                instruction.opcode <= 0x7Fu;
            const bool nearConditional = instruction.opcode == 0x0Fu &&
                instruction.opcode2 >= 0x80u &&
                instruction.opcode2 <= 0x8Fu;
            const bool loopConditional = instruction.opcode >= 0xE0u &&
                instruction.opcode <= 0xE3u;
            if (nearJump || shortJump ||
                shortConditional || nearConditional || loopConditional)
            {
                ++evidence.EntryBranches;
                const std::int64_t displacement =
                    nearJump || nearConditional
                    ? static_cast<std::int32_t>(instruction.imm.imm32)
                    : static_cast<std::int8_t>(instruction.imm.imm8);
                const std::int64_t target =
                    static_cast<std::int64_t>(next) + displacement;
                if (target < 0 || target > UINT32_MAX)
                {
                    unresolved(state.Rva, state.Rva, 1u);
                }
                else
                {
                    enqueue(state, static_cast<std::uint32_t>(target),
                        shortConditional || nearConditional || loopConditional ?
                            std::uint8_t{3u} : std::uint8_t{2u});
                }
                if (shortConditional || nearConditional || loopConditional)
                {
                    if (loopConditional)
                    {
                        ++evidence.EntryLoopBranches;
                    }
                    enqueue(state, next, 1u);
                }
                continue;
            }
            if (instruction.opcode == 0xC2u ||
                instruction.opcode == 0xC3u ||
                instruction.opcode == 0xCAu ||
                instruction.opcode == 0xCBu)
            {
                continue;
            }
            if (instruction.opcode == 0xFFu &&
                (instruction.flags & F_MODRM) != 0u &&
                (instruction.modrm_reg == 4u ||
                 instruction.modrm_reg == 5u))
            {
                ++evidence.EntryIndirectExits;
                auto probe = instruction.modrm_reg == 4u ?
                    ProbeStaticIndirectJump(image, state.Rva, length,
                        instruction, state.PreviousRva,
                        state.PreviousLength) : IndirectJumpProbe{};
                if (probe.Status == 0u && instruction.modrm_reg == 4u)
                {
                    static_cast<void>(ResolveRaxDefinedJump(
                        image, instruction, state.Rax, probe));
                }
                if (evidence.EntryIndirectSampleCount <
                    evidence.EntryIndirectSamples.size())
                {
                    auto& sample = evidence.EntryIndirectSamples[
                        evidence.EntryIndirectSampleCount++];
                    sample.SourceRva = state.Rva;
                    sample.PreviousRva = state.PreviousRva;
                    sample.Mode = probe.Mode;
                    sample.BaseRegister = probe.Register;
                    sample.Displacement = probe.Displacement;
                    sample.SlotRva = probe.SlotRva;
                    sample.TargetRva = probe.TargetRva;
                    sample.Status = probe.Status;
                    if (probe.Mode == 2u &&
                        probe.Register == 0u &&
                        probe.Displacement == 0x38 &&
                        state.Rax.Kind == 3u &&
                        state.Rax.SourceRegister == 7u &&
                        state.Rax.Displacement == 0x368 &&
                        state.RaxBase.Kind == 3u &&
                        state.RaxBase.Displacement == 0x10A0)
                    {
                        sample.DispatchShape = 1u;
                    }
                    else if (probe.Mode == 1u &&
                        probe.Register == 0u &&
                        state.Rax.Kind == 3u &&
                        state.Rax.SourceRegister == 0u &&
                        state.Rax.Displacement == 0x30 &&
                        state.RaxBase.Kind == 3u &&
                        state.RaxBase.SourceRegister == 3u &&
                        state.RaxBase.Displacement == 0)
                    {
                        sample.DispatchShape = 2u;
                    }
                    sample.StackObjectLink =
                        state.RaxBase.InstructionRva ==
                            evidence.StackLoadRva ||
                        state.RaxBaseParent.InstructionRva ==
                            evidence.StackLoadRva ? 1u : 0u;
                    sample.Opcode = instruction.opcode;
                    sample.Modrm = instruction.modrm;
                    sample.Rex = instruction.rex;
                    sample.Sib = instruction.sib;
                    sample.Length = length;
                    sample.RaxSourceKind = state.Rax.Kind;
                    sample.RaxDefinitionRva = state.Rax.InstructionRva;
                    sample.RaxSourceRegister = state.Rax.SourceRegister;
                    sample.RaxSourceDisplacement = state.Rax.Displacement;
                    const auto captureOrigin = [&](
                        const RaxDefinition& source,
                        CEventGenerator::EnhancedStackPathEvidence::
                            IndirectJumpDiagnostic::OriginDiagnostic& target)
                    {
                        target.Kind = source.Kind;
                        target.DefinitionRva = source.InstructionRva;
                        target.SourceRegister = source.SourceRegister;
                        target.Displacement = source.Displacement;
                        const auto base =
                            reinterpret_cast<std::uintptr_t>(image.Base);
                        if (source.Absolute >= base &&
                            source.Absolute - base < image.Size)
                        {
                            target.KnownRva = static_cast<std::uint32_t>(
                                source.Absolute - base);
                        }
                        if (source.InstructionRva >= image.Size ||
                            source.InstructionRva == 0u)
                        {
                            return;
                        }
                        std::array<std::uint8_t, 15> bytes{};
                        const auto available = CaptureReadableBytes(
                            image, source.InstructionRva, bytes);
                        hde64s definitionInstruction{};
                        const unsigned int decoded = available == 0u ? 0u :
                            hde64_disasm(bytes.data(), &definitionInstruction);
                        if (decoded == 0u || decoded > available ||
                            (definitionInstruction.flags & F_ERROR) != 0u)
                        {
                            return;
                        }
                        target.Opcode = definitionInstruction.opcode;
                        target.Modrm = definitionInstruction.modrm;
                        target.Length = decoded;
                        target.ByteCount = std::min<std::uint32_t>(decoded,
                            static_cast<std::uint32_t>(target.Bytes.size()));
                        std::copy_n(bytes.begin(), target.ByteCount,
                            target.Bytes.begin());
                    };
                    captureOrigin(state.RaxBase, sample.BaseOrigin);
                    captureOrigin(state.RaxBaseParent, sample.ParentOrigin);
                    captureOrigin(state.RaxBaseGrandparent,
                        sample.GrandparentOrigin);
                    if (state.Rax.InstructionRva < image.Size)
                    {
                        std::array<std::uint8_t, 15> definitionBytes{};
                        const auto definitionAvailable = CaptureReadableBytes(
                            image, state.Rax.InstructionRva, definitionBytes);
                        hde64s definitionInstruction{};
                        const auto definitionLength = definitionAvailable == 0u ? 0u :
                            hde64_disasm(definitionBytes.data(),
                                &definitionInstruction);
                        if (definitionLength != 0u &&
                            definitionLength <= definitionAvailable &&
                            (definitionInstruction.flags & F_ERROR) == 0u)
                        {
                            sample.RaxDefinitionOpcode = definitionInstruction.opcode;
                            sample.RaxDefinitionOpcode2 = definitionInstruction.opcode2;
                            sample.RaxDefinitionModrm = definitionInstruction.modrm;
                            sample.RaxDefinitionLength = definitionLength;
                            sample.RaxDefinitionByteCount =
                                std::min<std::uint32_t>(definitionLength,
                                    static_cast<std::uint32_t>(
                                        sample.RaxDefinitionBytes.size()));
                            std::copy_n(definitionBytes.begin(),
                                sample.RaxDefinitionByteCount,
                                sample.RaxDefinitionBytes.begin());
                        }
                    }
                    const auto base = reinterpret_cast<std::uintptr_t>(image.Base);
                    if (state.Rax.Absolute >= base &&
                        state.Rax.Absolute - base < image.Size)
                    {
                        sample.RaxKnownRva = static_cast<std::uint32_t>(
                            state.Rax.Absolute - base);
                    }
                }
                if (probe.Status != 0u)
                {
                    ++evidence.EntryIndirectStaticCandidates;
                    enqueue(state, probe.TargetRva, 2u);
                }
                else
                {
                    unresolved(state.Rva, state.Rva, 6u,
                        &instruction, length);
                }
                continue;
            }
            enqueue(state, next, 1u);
        }
        evidence.EntryBudgetExceeded = !pending.empty() ||
            evidence.EntryInstructions >= instructionBudget ||
            evidence.EntryBranches >= branchBudget;
        if (evidence.EntryBudgetExceeded)
        {
            unresolved(pending.empty() ? rootRegion.BeginRva :
                pending.back().Rva,
                pending.empty() ? rootRegion.BeginRva :
                pending.back().Rva, 7u);
        }
    }

    void RecordEnhancedStackPathEvidence(ImageView image,
        CEventGenerator::EventLocatorDiagnostics& diagnostics)
    {
        using namespace CEventGenerator;
        diagnostics.EnhancedStackPath = {};
        const std::uint32_t anchor = diagnostics.CEventStackAnchorRva;
        const std::uint32_t expectedOffset = diagnostics.CEventStackOffset;
        if (anchor == 0u || expectedOffset == 0u || anchor >= image.Size)
        {
            return;
        }
        std::array<std::uint8_t, 15> bytes{};
        const std::uint32_t available = CaptureReadableBytes(image, anchor, bytes);
        hde64s load{};
        const unsigned int length = hde64_disasm(bytes.data(), &load);
        if (length == 0u || length > available ||
            (load.flags & F_ERROR) != 0u || load.opcode != 0x8Bu ||
            load.rex_w == 0u || (load.flags & (F_MODRM | F_SIB)) !=
                (F_MODRM | F_SIB) || load.modrm_mod != 2u ||
            load.modrm_rm != 4u || load.sib_scale != 3u ||
            load.sib_index == 4u ||
            static_cast<std::uint32_t>(load.disp.disp32) != expectedOffset)
        {
            return;
        }
        const std::uint32_t objectRegister = GeneralRegister(
            load.modrm_reg, load.rex_r != 0u);
        EnhancedStackPathEvidence evidence{};
        evidence.StackLoadRva = anchor;
        evidence.StackDisplacement = expectedOffset;
        evidence.SourceBaseRegister = GeneralRegister(
            load.sib_base, load.rex_b != 0u);
        evidence.SourceIndexRegister = GeneralRegister(
            load.sib_index, load.rex_x != 0u);
        evidence.ObjectRegister = objectRegister;
        evidence.Flags = 1u;
        for (std::uint32_t index = 0u;
            index < diagnostics.EnhancedVirtualCallDiagnosticCount &&
            index < diagnostics.EnhancedVirtualCalls.size(); ++index)
        {
            const auto& call = diagnostics.EnhancedVirtualCalls[index];
            if (call.OwnerRva != diagnostics.CEventCountFunctionRva ||
                call.ObjectRegister != objectRegister ||
                call.SlotOffset != diagnostics.EventTypeVFuncOffset ||
                (call.ProvenanceFlags & 4u) == 0u ||
                call.CallsiteRva <= anchor ||
                static_cast<std::uint64_t>(call.CallsiteRva) >
                    static_cast<std::uint64_t>(anchor) + 64u)
            {
                continue;
            }
            evidence.CallsiteRva = call.CallsiteRva;
            evidence.SlotOffset = call.SlotOffset;
            evidence.Flags |= 2u;
            std::uint32_t cursor = anchor + length;
            bool cleanPath = true;
            std::uint32_t steps{};
            for (; cursor < call.CallsiteRva && steps < 16u; ++steps)
            {
                std::array<std::uint8_t, 15> instructionBytes{};
                const auto readable = CaptureReadableBytes(image,
                    cursor, instructionBytes);
                hde64s instruction{};
                const unsigned int decoded = hde64_disasm(
                    instructionBytes.data(), &instruction);
                if (decoded == 0u || decoded > readable ||
                    decoded > call.CallsiteRva - cursor ||
                    (instruction.flags & F_ERROR) != 0u)
                {
                    cleanPath = false;
                    break;
                }
                const bool testedObject = instruction.opcode == 0x85u &&
                    (instruction.flags & F_MODRM) != 0u &&
                    instruction.modrm_mod == 3u &&
                    GeneralRegister(instruction.modrm_reg,
                        instruction.rex_r != 0u) == objectRegister &&
                    GeneralRegister(instruction.modrm_rm,
                        instruction.rex_b != 0u) == objectRegister;
                const bool conditional =
                    (instruction.opcode >= 0x70u &&
                        instruction.opcode <= 0x7Fu) ||
                    (instruction.opcode == 0x0Fu &&
                        instruction.opcode2 >= 0x80u &&
                        instruction.opcode2 <= 0x8Fu);
                const bool vtableLoad = instruction.opcode == 0x8Bu &&
                    instruction.rex_w != 0u &&
                    (instruction.flags & F_MODRM) != 0u &&
                    instruction.modrm_mod == 0u &&
                    instruction.modrm_rm != 4u &&
                    GeneralRegister(instruction.modrm_rm,
                        instruction.rex_b != 0u) == objectRegister &&
                    GeneralRegister(instruction.modrm_reg,
                        instruction.rex_r != 0u) == call.BaseRegister;
                std::uint32_t destination{}, source{};
                const bool thisMove = DecodeRegisterMove(instruction,
                    destination, source) && destination == 1u &&
                    source == objectRegister;
                if (!testedObject && !conditional && !vtableLoad && !thisMove)
                {
                    cleanPath = false;
                    break;
                }
                if (conditional)
                {
                    ++evidence.ConditionalBranches;
                    if (evidence.FirstBranchRva == 0u)
                    {
                        const std::int64_t displacement =
                            instruction.opcode == 0x0Fu
                            ? static_cast<std::int32_t>(instruction.imm.imm32)
                            : static_cast<std::int8_t>(instruction.imm.imm8);
                        const std::int64_t fallthrough =
                            static_cast<std::int64_t>(cursor) + decoded;
                        const std::int64_t target = fallthrough + displacement;
                        if (target >= 0 &&
                            static_cast<std::uint64_t>(target) <= UINT32_MAX)
                        {
                            evidence.FirstBranchRva = cursor;
                            evidence.FirstBranchTargetRva =
                                static_cast<std::uint32_t>(target);
                            evidence.FirstBranchFallthroughRva =
                                static_cast<std::uint32_t>(fallthrough);
                            evidence.FirstBranchLeavesLocalPath =
                                target < anchor ||
                                target >= call.CallsiteRva;
                        }
                    }
                }
                cursor += decoded;
            }
            if (cleanPath && cursor == call.CallsiteRva)
            {
                evidence.Flags |= 4u;
            }
            break;
        }
        TraceEnhancedStackLoopBack(image, evidence);
        TraceEnhancedStackEntryFlow(image, evidence);
        evidence.StaticStructureSignals =
            (evidence.StackLoadRva != 0u ? 1u : 0u) |
            ((evidence.Flags & 4u) != 0u ? 2u : 0u) |
            (evidence.LoopBackReachesStackLoad != 0u ? 4u : 0u) |
            (evidence.EntryCallWithLoad != 0u ? 8u : 0u);
        for (std::uint32_t index = 0u;
            index < evidence.EntryIndirectSampleCount; ++index)
        {
            if (evidence.EntryIndirectSamples[index].DispatchShape != 0u)
            {
                evidence.StaticStructureSignals |= 16u;
                break;
            }
        }
        evidence.AdmissionBlockers =
            (!evidence.EntryAnalyzed || evidence.EntryBudgetExceeded ||
             evidence.EntryUnresolvedExits != 0u ||
             evidence.EntryCallWithLoad == 0u ||
             evidence.EntryCallWithoutLoad != 0u ||
             evidence.EntryCallWithOverwrite != 0u ||
             evidence.EntryCallWithUnknownWrite != 0u ? 1u : 0u) |
            2u | 4u | 8u | 16u | 32u | 64u;
        diagnostics.EnhancedStackPath = evidence;
    }

    void RecordEnhancedControlFlowEvidence(ImageView image,
        CEventGenerator::EventLocatorDiagnostics& diagnostics)
    {
        TraceEnhancedControlFlow(image,
            diagnostics.EnhancedDecoderStopOwnerRva,
            diagnostics.EnhancedDecoderStopRva,
            diagnostics.EnhancedControlFlow, diagnostics);
        TraceEnhancedControlFlow(image,
            diagnostics.CEventCountFunctionRva, 0u,
            diagnostics.EnhancedCountControlFlow, diagnostics);
        TraceEnhancedControlFlow(image,
            diagnostics.EventTypeFunctionRva, 0u,
            diagnostics.EnhancedTypeControlFlow, diagnostics);
    }

    void RecordEnhancedCallEvidence(
        ImageView image,
        const EnhancedReceiverTriplet& selected,
        std::uint32_t countFunctionRva,
        std::uint32_t typeFunctionRva,
        CEventGenerator::EventLocatorDiagnostics& diagnostics)
    {
        using namespace CEventGenerator;
        if (selected.UniqueGroups != 1 || selected.Callee == nullptr)
        {
            return;
        }
        const auto sharedRva = static_cast<std::uint32_t>(
            selected.Callee - image.Base);
        struct RankedEvidence final
        {
            EnhancedCallEvidence Data{};
            std::uint32_t Priority{};
        };
        std::vector<RankedEvidence> collected;
        for (std::size_t ownerIndex = 0; ownerIndex < 4; ++ownerIndex)
        {
            const std::byte* owner = ownerIndex < 3
                ? selected.Entries[ownerIndex] : selected.Callee;
            const RuntimeFunctionView function = ResolveRuntimeFunction(image, owner);
            if (!function || function.Size() > 0x20000u)
            {
                continue;
            }
            const std::uint32_t begin = function.BeginRva;
            std::uint32_t cursor = begin;
            while (cursor < function.EndRva)
            {
                std::array<std::uint8_t, 15> instructionBytes{};
                const std::uint32_t available = std::min<std::uint32_t>(
                    15u, function.EndRva - cursor);
                std::memcpy(instructionBytes.data(), image.Base + cursor, available);
                hde64s decoded{};
                const unsigned int length = hde64_disasm(
                    instructionBytes.data(), &decoded);
                if (length == 0 || length > available ||
                    (decoded.flags & F_ERROR) != 0)
                {
                    ++diagnostics.EnhancedCallDecoderStopCount;
                    break;
                }
                const bool direct = decoded.opcode == 0xE8u && length == 5u;
                const bool indirect = decoded.opcode == 0xFFu &&
                    (decoded.flags & F_MODRM) != 0 &&
                    decoded.modrm_reg == 2u;
                if (direct || indirect)
                {
                    EnhancedCallEvidence evidence{};
                    evidence.OwnerRva = begin;
                    evidence.CallsiteRva = cursor;
                    evidence.Length = length;
                    std::copy_n(instructionBytes.begin(), length,
                        evidence.Bytes.begin());
                    std::uint32_t priority = 9;
                    if (direct)
                    {
                        std::int32_t displacement{};
                        std::memcpy(&displacement,
                            instructionBytes.data() + 1, sizeof(displacement));
                        const std::int64_t target = std::int64_t(cursor) +
                            5 + displacement;
                        if (target >= 0 &&
                            std::uint64_t(target) < image.Size)
                        {
                            evidence.TargetRva = static_cast<std::uint32_t>(target);
                        }
                        evidence.Kind = 6;
                        if (evidence.TargetRva == sharedRva)
                        {
                            evidence.Kind = 1;
                            priority = 0;
                        }
                        else if (evidence.TargetRva == typeFunctionRva)
                        {
                            evidence.Kind = 2;
                            priority = 1;
                        }
                        else if (evidence.TargetRva == countFunctionRva)
                        {
                            evidence.Kind = 3;
                            priority = 1;
                        }
                    }
                    else
                    {
                        evidence.Kind = decoded.modrm_mod == 3u ? 5u : 4u;
                        priority = evidence.Kind == 4u ? 2u : 3u;
                        if (decoded.modrm_mod != 3u &&
                            decoded.modrm_rm != 4u &&
                            (decoded.flags & F_DISP8))
                        {
                            evidence.OperandOffset = static_cast<std::uint32_t>(
                                static_cast<std::int8_t>(decoded.disp.disp8));
                        }
                        else if (decoded.modrm_mod == 2u &&
                            decoded.modrm_rm != 4u &&
                            (decoded.flags & F_DISP32))
                        {
                            evidence.OperandOffset = decoded.disp.disp32;
                        }
                        evidence.BaseRegister = decoded.modrm_rm |
                            (decoded.rex_b ? 8u : 0u);
                    }
                    collected.push_back({.Data = evidence, .Priority = priority});
                }
                cursor += length;
            }
        }
        diagnostics.EnhancedCallEvidenceCandidateCount =
            static_cast<std::uint32_t>(collected.size());
        std::ranges::sort(collected,
            [](const RankedEvidence& left, const RankedEvidence& right)
            {
                if (left.Priority != right.Priority)
                {
                    return left.Priority < right.Priority;
                }
                if (left.Data.OwnerRva != right.Data.OwnerRva)
                {
                    return left.Data.OwnerRva < right.Data.OwnerRva;
                }
                return left.Data.CallsiteRva < right.Data.CallsiteRva;
            });
        for (const auto& entry : collected)
        {
            if (diagnostics.EnhancedCallEvidenceDiagnosticCount >=
                diagnostics.EnhancedCallEvidenceSamples.size())
            {
                break;
            }
            diagnostics.EnhancedCallEvidenceSamples[
                diagnostics.EnhancedCallEvidenceDiagnosticCount++] = entry.Data;
        }
    }

    void RecordEnhancedAnchorCallEvidence(
        ImageView image,
        std::uint32_t countFunctionRva,
        std::uint32_t typeFunctionRva,
        CEventGenerator::EventLocatorDiagnostics& diagnostics)
    {
        std::vector<std::uint32_t> countCallers;
        std::vector<std::uint32_t> typeCallers;
        constexpr std::size_t chunk = 64 * 1024;
        std::vector<std::byte> buffer(chunk + 4);
        for (const auto& range : ExecutableScanRanges(image))
        {
            for (std::size_t start = 0; start < range.Size;)
            {
                const auto count = std::min(chunk, range.Size - start);
                const auto length = std::min(count + 4, range.Size - start);
                if (!ReadImageBytes(image, reinterpret_cast<std::uintptr_t>(range.Base + start), buffer.data(), length, true))
                {
                    start += count;
                    continue;
                }
                for (std::size_t local = 0; local < count && local + 5 <= length; ++local)
                {
                    const auto* callsite = range.Base + start + local;
                    const auto offset = static_cast<std::size_t>(callsite - image.Base);
                    if (ByteAt(buffer.data() + local) != 0xE8u)
                    {
                        continue;
                    }
                    const std::int64_t callee = static_cast<std::int64_t>(offset) +
                        5 + ReadInt32(buffer.data() + local + 1);
                    const bool countTarget = countFunctionRva != 0 && callee == countFunctionRva;
                    const bool typeTarget = typeFunctionRva != 0 && callee == typeFunctionRva;
                    if (!countTarget && !typeTarget)
                    {
                        continue;
                    }
                    const RuntimeFunctionView function =
                        ResolveRuntimeFunction(image, callsite);
                    if (!function)
                    {
                        continue;
                    }
                    auto& callers = countTarget ? countCallers : typeCallers;
                    if (std::ranges::find(callers,
                        function.BeginRva) == callers.end())
                    {
                        callers.push_back(function.BeginRva);
                    }
                    if (countTarget)
                    {
                        ++diagnostics.DirectCountCallerCount;
                    }
                    else
                    {
                        ++diagnostics.DirectEventTypeCallerCount;
                    }
                    ++diagnostics.DispatchCallsiteCandidateCount;
                    if (diagnostics.DispatchCallsiteDiagnosticCount <
                        diagnostics.DispatchCallsites.size())
                    {
                        auto& record = diagnostics.DispatchCallsites[
                            diagnostics.DispatchCallsiteDiagnosticCount++];
                        record.WalkerRva = function.BeginRva;
                        record.CallsiteRva = static_cast<std::uint32_t>(offset);
                        record.CalleeRva = countTarget
                            ? countFunctionRva : typeFunctionRva;
                        record.Relations = countTarget ? 1u : 2u;
                    }
                }
                start += count;
            }
        }
        for (const std::uint32_t entry : countCallers)
        {
            if (std::ranges::find(typeCallers, entry) ==
                typeCallers.end())
            {
                continue;
            }
            ++diagnostics.RelatedEventWalkerCandidateCount;
            if (diagnostics.RelatedEventWalkerCandidateCount == 1)
            {
                diagnostics.EventWalkerCandidateRva = entry;
                const RuntimeFunctionView function =
                    ResolveRuntimeFunction(image, image.Base + entry);
                diagnostics.EventWalkerCandidateSize = function.Size();
            }
        }
        diagnostics.EventWalkerCandidateCount =
            diagnostics.RelatedEventWalkerCandidateCount;
    }

    [[nodiscard]] void* ResolveLegacyEntry(ImageView image, const std::byte* match,
        std::size_t back) noexcept
    {
        if (!match || match < image.Base || !Contains(image, match, 1)) return nullptr;
        const auto frame = ResolveRuntimeFunction(image, match);
        if (!frame) return nullptr;
        const auto matchRva = static_cast<std::size_t>(match - image.Base);
        if (frame.BeginRva >= matchRva || frame.EndRva <= matchRva) return nullptr;
        const auto distance = matchRva - frame.BeginRva;
        const auto* entry = image.Base + frame.BeginRva;
        std::array<std::byte, 16> code{};
        if (distance == back)
            return ReadImageBytes(image, reinterpret_cast<std::uintptr_t>(entry), code.data(), code.size(), true)
                ? const_cast<std::byte*>(entry) : nullptr;
        return nullptr;
    }

    [[nodiscard]] void* FindLegacyDamageProcess(ImageView image)
    {
        const auto current = FindAllExecutable(image, Layout[LayoutRole::DamageProcess].Bytes, 2);
        const auto legacy = FindAllExecutable(image, Layout[LayoutRole::DamageProcessOlder].Bytes, 2);
        if (current.size() == 1 && legacy.empty())
        {
            return ResolveLegacyEntry(image, current[0], Layout[LayoutRole::DamageProcess].Entry);
        }
        if (legacy.size() == 1 && current.empty())
        {
            return ResolveLegacyEntry(image, legacy[0], Layout[LayoutRole::DamageProcessOlder].Entry);
        }
        return nullptr;
    }

    [[nodiscard]] std::uint32_t GetGameBuild(
        const std::array<wchar_t, MAX_PATH>& path)
    {
        if (path[0] == L'\0')
        {
            return 0;
        }

        DWORD ignored = 0;
        const DWORD versionSize = GetFileVersionInfoSizeW(path.data(), &ignored);
        if (versionSize == 0)
        {
            return 0;
        }

        std::vector<std::byte> version(versionSize);
        if (GetFileVersionInfoW(
                path.data(),
                0,
                versionSize,
                version.data()) == FALSE)
        {
            return 0;
        }

        VS_FIXEDFILEINFO* fixed = nullptr;
        UINT fixedSize = 0;
        if (VerQueryValueW(
                version.data(),
                L"\\",
                reinterpret_cast<void**>(&fixed),
                &fixedSize) == FALSE ||
            fixed == nullptr ||
            fixedSize < sizeof(VS_FIXEDFILEINFO))
        {
            return 0;
        }

        return HIWORD(fixed->dwFileVersionLS);
    }

    [[nodiscard]] void** FindLegacyGunTaskSlot(ImageView image, std::uint32_t gameBuild)
    {
        constexpr std::array<PatternByte, 21> constructor{
            0x48, 0x89, 0x44, 0x24, 0x20, 0xE8, -1, -1, -1, -1,
            0x48, 0x8D, 0x05, -1, -1, -1, -1, 0x48, 0x8D, 0x8B, 0x20};
        constexpr std::size_t displacementOffset = 13;
        constexpr std::size_t nextInstruction = 17;
        constexpr std::size_t processStatesIndex = 14;
        const std::byte* table{};
        for (const auto* match : FindAllExecutable(image, constructor, 16))
        {
            if (!Contains(image, match, constructor.size() + 1) ||
                std::to_integer<std::uint8_t>(match[constructor.size()]) != 0x01) continue;
            const auto* candidate = match + nextInstruction + ReadInt32(match + displacementOffset);
            if (table != nullptr && table != candidate) return nullptr;
            table = candidate;
        }
        const std::size_t index = processStatesIndex + (gameBuild >= 2802 ? 6u : 0u);
        const auto* slot = table == nullptr ? nullptr : table + index * sizeof(void*);
        if (slot == nullptr || !Contains(image, slot, sizeof(void*)) ||
            reinterpret_cast<std::uintptr_t>(slot) % sizeof(void*) != 0) return nullptr;
        const std::byte* target{};
        SIZE_T read{};
        if (!ReadProcessMemory(GetCurrentProcess(), slot, &target, sizeof(target), &read) ||
            read != sizeof(target) || !Contains(image, target, 1) ||
            !IsExecutableImageAddress(image, static_cast<std::uint32_t>(target - image.Base))) return nullptr;
        return reinterpret_cast<void**>(const_cast<std::byte*>(slot));
    }

    void LocateLegacy(
        ImageView image,
        CEventGenerator::EventLocatorResult& result)
    {
        using namespace CEventGenerator;

        const auto pedMatches = FindAllExecutable(image, Layout[LayoutRole::Ped].Bytes, 4);
        const auto globalMatches = FindAllExecutable(image, Layout[LayoutRole::Global].Bytes, 2);
        const auto damageMatches = FindAllExecutable(image, Layout[LayoutRole::Damage].Bytes, 2);
        result.Diagnostics.PedMatchCount =
            static_cast<std::uint32_t>(pedMatches.size());
        result.Diagnostics.GlobalMatchCount =
            static_cast<std::uint32_t>(globalMatches.size());
        result.Diagnostics.DamageMatchCount =
            static_cast<std::uint32_t>(damageMatches.size());

        if (pedMatches.size() != 2)
        {
            result.Diagnostics.Failure = LocatorFailure::PedMatchCount;
            return;
        }
        if (globalMatches.size() != 1)
        {
            result.Diagnostics.Failure = LocatorFailure::GlobalMatchCount;
            return;
        }
        if (damageMatches.size() != 1)
        {
            result.Diagnostics.Failure = LocatorFailure::DamageMatchCount;
            return;
        }

        result.Targets.Functions[0] = ResolveLegacyEntry(image, pedMatches[0], Layout[LayoutRole::Ped].Entry);
        result.Targets.Functions[1] = ResolveLegacyEntry(image, pedMatches[1], Layout[LayoutRole::Ped].Entry);
        result.Targets.Functions[2] = ResolveLegacyEntry(image, globalMatches[0], Layout[LayoutRole::Global].Entry);
        result.Targets.DamageFunction = ResolveLegacyEntry(image, damageMatches[0], Layout[LayoutRole::Damage].Entry);
        result.Targets.DamageProcessFunction = FindLegacyDamageProcess(image);
        result.Targets.GunTaskSlot = FindLegacyGunTaskSlot(image, result.Targets.GameBuild);
        const std::uint32_t legacySlotShift =
            result.Targets.GameBuild >= 2802 ? 6u : 0u;
        result.Targets.EventIdVFuncOffset =
            (3u + legacySlotShift) * static_cast<std::uint32_t>(sizeof(void*));
        result.Targets.EventArgumentsVFuncOffset =
            (6u + legacySlotShift) * static_cast<std::uint32_t>(sizeof(void*));
        result.Targets.EventEntityVFuncOffset =
            (25u + legacySlotShift) * static_cast<std::uint32_t>(sizeof(void*));
        result.Diagnostics.EventTypeVFuncOffset =
            result.Targets.EventIdVFuncOffset;

        if (std::ranges::contains(result.Targets.Functions, static_cast<void*>(nullptr)) ||
            result.Targets.Functions[0] == result.Targets.Functions[1] ||
            result.Targets.Functions[0] == result.Targets.Functions[2] ||
            result.Targets.Functions[1] == result.Targets.Functions[2] ||
            result.Targets.DamageFunction == nullptr ||
            result.Targets.DamageFunction == result.Targets.Functions[0] ||
            result.Targets.DamageFunction == result.Targets.Functions[1] ||
            result.Targets.DamageFunction == result.Targets.Functions[2])
        {
            result.Diagnostics.Failure = LocatorFailure::TargetInvalid;
            return;
        }

        if (result.Targets.DamageProcessFunction == result.Targets.DamageFunction ||
            result.Targets.DamageProcessFunction == result.Targets.Functions[0] ||
            result.Targets.DamageProcessFunction == result.Targets.Functions[1] ||
            result.Targets.DamageProcessFunction == result.Targets.Functions[2])
        {
            result.Targets.DamageProcessFunction = nullptr;
        }

        result.Diagnostics.Failure = LocatorFailure::None;
        result.State = Status::Ready;
    }

    [[nodiscard]] const std::byte* ResolveFiveMReceiverEntry(
        ImageView image,
        const std::byte* match,
        std::size_t entryBackOffset,
        std::size_t patternLength) noexcept
    {
        if (!Contains(image, match, patternLength))
        {
            return nullptr;
        }
        const auto rva = static_cast<std::size_t>(match - image.Base);
        if (rva < entryBackOffset)
        {
            return nullptr;
        }
        const auto frame = ResolveRuntimeFunction(image, match);
        if (!frame || frame.BeginRva != rva - entryBackOffset ||
            frame.EndRva < rva + patternLength)
        {
            return nullptr;
        }
        const auto* entry = image.Base + frame.BeginRva;
        MEMORY_BASIC_INFORMATION memory{};
        if (VirtualQuery(entry, &memory, sizeof(memory)) != sizeof(memory) ||
            memory.State != MEM_COMMIT ||
            (memory.Protect & PAGE_GUARD) != 0)
        {
            return nullptr;
        }
        const DWORD pageProtection = memory.Protect & 0xFFu;
        if (pageProtection != PAGE_EXECUTE &&
            pageProtection != PAGE_EXECUTE_READ &&
            pageProtection != PAGE_EXECUTE_READWRITE &&
            pageProtection != PAGE_EXECUTE_WRITECOPY)
        {
            return nullptr;
        }
        return entry;
    }

    [[nodiscard]] std::span<const LayoutRole> RequiredRoles(GameEdition edition) noexcept
    {
        static constexpr std::array Roles{
            LayoutRole::Ped, LayoutRole::Global, LayoutRole::Damage, LayoutRole::EventType};
        return std::span(Roles).first(edition == GameEdition::Enhanced ? 4 : 3);
    }

    [[nodiscard]] constexpr std::size_t ExpectedMatches(LayoutRole role) noexcept
    {
        return role == LayoutRole::Ped ? 2 : 1;
    }

    [[nodiscard]] bool SignatureUsable(ImageView image, GameEdition edition, LayoutRole role,
        const Signature& signature)
    {
        const auto expected = ExpectedMatches(role);
        const auto matches = FindAllExecutable(image, signature.Bytes, expected + 1);
        if (matches.size() != expected) return false;
        if (role == LayoutRole::EventType)
        {
            const auto* slot = matches.front() + signature.Bytes.size();
            return Contains(image, slot, 1) && ResolveRuntimeFunction(image, matches.front()) &&
                ByteAt(slot) == EventTypeSlot;
        }
        std::vector<const void*> entries;
        for (const auto* match : matches)
        {
            const void* entry = edition == GameEdition::Enhanced
                ? ResolveFiveMReceiverEntry(image, match, signature.Entry, signature.Bytes.size())
                : ResolveLegacyEntry(image, match, signature.Entry);
            if (!entry || std::ranges::contains(entries, entry)) return false;
            entries.push_back(entry);
        }
        return true;
    }

    [[nodiscard]] std::optional<Signature> RelaxSignature(ImageView image, GameEdition edition,
        LayoutRole role, const Signature& source, std::span<const std::size_t> allowed = {})
    {
        constexpr std::size_t SearchLimit = 4096;
        const auto size = source.Bytes.size();
        std::vector<std::size_t> operands;
        std::vector<std::uint8_t> bytes(size);
        for (const bool front : {true, false})
        {
            std::vector<PatternByte> anchor = source.Bytes;
            std::ranges::fill(front ? std::span(anchor).subspan(size / 2) : std::span(anchor).first(size / 2),
                PatternByte{-1});
            const auto matches = FindAllExecutable(image, anchor, SearchLimit + 1);
            if (matches.size() > SearchLimit) continue;
            for (const auto* match : matches)
            {
                if (!ReadImageBytes(image, reinterpret_cast<std::uintptr_t>(match), bytes.data(), size, true)) continue;
                std::size_t different = 0, operand = 0;
                for (std::size_t i = 0; i < size && different < 2; ++i)
                    if (source.Bytes[i] >= 0 && bytes[i] != static_cast<std::uint8_t>(source.Bytes[i]))
                    { ++different; operand = i; }
                if (different == 1 && operand != 0 && !std::ranges::contains(operands, operand) &&
                    (allowed.empty() || std::ranges::contains(allowed, operand)))
                    operands.push_back(operand);
            }
        }
        std::optional<Signature> found;
        for (const auto operand : operands)
        {
            Signature relaxed = source;
            relaxed.Bytes[operand] = -1;
            if (!SignatureUsable(image, edition, role, relaxed)) continue;
            if (found) return std::nullopt;
            found = std::move(relaxed);
        }
        return found;
    }

    [[nodiscard]] std::optional<Signature> FindHiddenSignature(ImageView image, GameEdition edition,
        LayoutRole role, const Signature& source)
    {
        const auto expected = ExpectedMatches(role);
        const auto matches = FindAllExecutable(image, source.Bytes, expected + 1);
        if (role != LayoutRole::EventType && matches.size() == expected)
        {
            Signature moved = source;
            const auto function = ResolveRuntimeFunction(image, matches.front());
            const auto rva = static_cast<std::uint32_t>(matches.front() - image.Base);
            if (function && rva > function.BeginRva && rva - function.BeginRva <= 0x200u)
            {
                moved.Entry = rva - function.BeginRva;
                if (SignatureUsable(image, edition, role, moved)) return moved;
            }
        }
        return RelaxSignature(image, edition, role, source);
    }

    [[nodiscard]] bool SelectLayout(ImageView image, GameEdition edition)
    {
        const auto& builtIn = CEventGenerator::Configuration::BuiltInLayout();
        const auto useBuiltIn = [&](LayoutRole role)
        {
            if (SignatureUsable(image, edition, role, Layout[role])) return true;
            if (Layout[role] == builtIn[role] || !SignatureUsable(image, edition, role, builtIn[role])) return false;
            Layout[role] = builtIn[role];
            return true;
        };
        bool fallback = false;
        for (const auto role : RequiredRoles(edition))
        {
            if (useBuiltIn(role) || edition != GameEdition::Legacy) continue;
            const auto operands = role == LayoutRole::Damage
                ? std::array<std::size_t, 2>{2, 5} : std::array<std::size_t, 2>{4, 5};
            if (auto relaxed = RelaxSignature(image, edition, role, builtIn[role], operands))
            {
                Layout[role] = std::move(*relaxed);
                fallback = true;
            }
        }
        if (edition == GameEdition::Legacy)
            for (const auto role : {LayoutRole::DamageProcess, LayoutRole::DamageProcessOlder})
                static_cast<void>(useBuiltIn(role));
        return fallback;
    }

    [[nodiscard]] bool TryLocateEnhancedFiveMReceivers(
        ImageView image,
        CEventGenerator::EventLocatorResult& result)
    {
        using namespace CEventGenerator;
        const auto ped = FindAllExecutable(image, Layout[LayoutRole::Ped].Bytes, 3);
        const auto global = FindAllExecutable(image, Layout[LayoutRole::Global].Bytes, 2);
        const auto damage = FindAllExecutable(image, Layout[LayoutRole::Damage].Bytes, 2);
        auto& diagnostic = result.Diagnostics;
        diagnostic.FiveMPedSignatureCount =
            static_cast<std::uint32_t>(ped.size());
        diagnostic.FiveMGlobalSignatureCount =
            static_cast<std::uint32_t>(global.size());
        diagnostic.FiveMDamageSignatureCount =
            static_cast<std::uint32_t>(damage.size());
        diagnostic.FiveMReceiverPathStatus = 1;
        if (ped.size() != 2 || global.size() != 1 || damage.size() != 1)
        {
            return false;
        }

        const auto& pedLayout = Layout[LayoutRole::Ped];
        const auto& globalLayout = Layout[LayoutRole::Global];
        const auto& damageLayout = Layout[LayoutRole::Damage];
        const auto& typePattern = Layout[LayoutRole::EventType].Bytes;
        std::array<const std::byte*, 3> functions{
            ResolveFiveMReceiverEntry(image, ped[0], pedLayout.Entry,
                pedLayout.Bytes.size()),
            ResolveFiveMReceiverEntry(image, ped[1], pedLayout.Entry,
                pedLayout.Bytes.size()),
            ResolveFiveMReceiverEntry(image, global[0], globalLayout.Entry,
                globalLayout.Bytes.size())
        };
        const std::byte* damageEntry = ResolveFiveMReceiverEntry(
            image, damage[0], damageLayout.Entry, damageLayout.Bytes.size());
        diagnostic.FiveMReceiverPathStatus = 2;
        if (std::ranges::any_of(functions,
                [](const std::byte* function) { return function == nullptr; }) ||
            damageEntry == nullptr ||
            functions[0] == functions[1] || functions[0] == functions[2] ||
            functions[1] == functions[2] ||
            std::ranges::find(functions, damageEntry) !=
                functions.end())
        {
            return false;
        }

        const auto typeAnchors = FindAllExecutable(image, typePattern, 2);
        diagnostic.EventTypeAnchorCount =
            static_cast<std::uint32_t>(typeAnchors.size());
        diagnostic.FiveMReceiverPathStatus = 3;
        if (typeAnchors.size() != 1 ||
            !Contains(image, typeAnchors[0] +
                typePattern.size(), sizeof(std::uint8_t)) ||
            !ResolveRuntimeFunction(image, typeAnchors[0]) ||
            ByteAt(typeAnchors[0] + typePattern.size()) !=
                EventTypeSlot)
        {
            return false;
        }

        for (std::size_t index = 0; index < functions.size(); ++index)
        {
            result.Targets.Functions[index] =
                const_cast<std::byte*>(functions[index]);
        }
        result.Targets.DamageFunction = const_cast<std::byte*>(damageEntry);
        result.Targets.DamageProcessFunction = nullptr;
        result.Targets.EventIdVFuncOffset = EventTypeSlot;
        result.Targets.EventArgumentsVFuncOffset = 0x60;
        result.Targets.EventEntityVFuncOffset = 0xF8;
        diagnostic.PedMatchCount = 2;
        diagnostic.GlobalMatchCount = 1;
        diagnostic.DamageMatchCount = 1;
        diagnostic.EventTypeVFuncOffset = EventTypeSlot;
        diagnostic.FiveMReceiverPathStatus = 4;
        diagnostic.Failure = LocatorFailure::None;
        result.State = Status::Ready;
        return true;
    }

    template<std::size_t F>
    void AuditSplitSignature(ImageView image,
        std::span<const PatternByte> pattern,
        const std::array<std::size_t, F>& lengths,
        CEventGenerator::SplitSignatureDiagnostic& diagnostic)
    {
        constexpr std::size_t SearchLimit = 8192;
        if (std::ranges::fold_left(lengths, std::size_t{}, std::plus{}) != pattern.size()) return;
        const auto first = FindAllExecutable(image, pattern.first(lengths[0]), SearchLimit + 1);
        diagnostic.FirstFragmentHits = static_cast<std::uint32_t>(first.size());
        diagnostic.Truncated = first.size() > SearchLimit ? 1u : 0u;
        const auto base = reinterpret_cast<std::uintptr_t>(image.Base);
        const auto code = [image](std::uintptr_t at, void* data, std::size_t size) noexcept
        { return ReadImageBytes(image, at, data, size, true); };
        const auto pointer = [image](std::uintptr_t at, std::uintptr_t& value) noexcept
        { return ReadImageBytes(image, at, &value, sizeof(value), false); };
        const auto fragmentMatches = [&](std::uintptr_t at, std::size_t offset, std::size_t size) noexcept
        {
            std::array<std::uint8_t, 16> data{};
            if (size == 0 || size > data.size() || offset > pattern.size() ||
                size > pattern.size() - offset || !code(at, data.data(), size)) return false;
            for (std::size_t i = 0; i < size; ++i)
                if (pattern[offset + i] >= 0 && data[i] != static_cast<std::uint8_t>(pattern[offset + i]))
                    return false;
            return true;
        };
        for (std::size_t i = 0; i < first.size() && i < SearchLimit; ++i)
        {
            const auto start = reinterpret_cast<std::uintptr_t>(first[i]);
            auto cursor = start;
            std::size_t offset{};
            std::uint32_t transfers{};
            bool complete = true;
            std::uint32_t stop = 0;
            for (const auto length : lengths)
            {
                if (!fragmentMatches(cursor, offset, length))
                {
                    const auto trace = CEventGenerator::MethodTrace::Resolve(cursor, code, pointer);
                    stop = std::to_underlying(trace.Reason);
                    if (trace.Reason != CEventGenerator::MethodTrace::Stop::Body ||
                        trace.Count <= 1 || !fragmentMatches(trace.Body, offset, length))
                    {
                        if (trace.Reason == CEventGenerator::MethodTrace::Stop::Body && trace.Body != 0)
                            cursor = trace.Body;
                        complete = false;
                        break;
                    }
                    transfers += static_cast<std::uint32_t>(trace.Count - 1);
                    cursor = trace.Body;
                }
                if (length > (std::numeric_limits<std::uintptr_t>::max)() - cursor)
                { complete = false; break; }
                cursor += length;
                offset += length;
            }
            if (!complete || offset != pattern.size())
            {
                ++diagnostic.PartialCount;
                auto& samples = diagnostic.PartialSamples;
                auto position = std::ranges::find(samples, 0u, &CEventGenerator::PartialSignatureDiagnostic::Rva);
                if (position == samples.end())
                    position = std::ranges::min_element(samples, {}, &CEventGenerator::PartialSignatureDiagnostic::MatchedBytes);
                if (position->Rva == 0 || offset > position->MatchedBytes)
                {
                    *position = {};
                    position->Rva = static_cast<std::uint32_t>(start - base);
                    const auto entry = ResolveRuntimeFunction(image, first[i]);
                    position->EntryRva = entry ? entry.BeginRva : 0u;
                    position->FailureRva = cursor >= base && cursor - base < image.Size
                        ? static_cast<std::uint32_t>(cursor - base) : 0u;
                    position->MatchedBytes = static_cast<std::uint32_t>(offset);
                    position->TransferStop = stop;
                    if (position->FailureRva != 0)
                    {
                        const auto length = std::min<std::size_t>(position->Bytes.size(),
                            image.Size - position->FailureRva);
                        if (code(cursor, position->Bytes.data(), length))
                            position->ByteCount = static_cast<std::uint32_t>(length);
                    }
                }
                continue;
            }
            ++diagnostic.CompleteMatches;
            if (transfers != 0) ++diagnostic.SplitMatches;
            const auto entry = ResolveRuntimeFunction(image, first[i]);
            if (entry) ++diagnostic.RuntimeFunctionMatches;
            const auto sample = diagnostic.SampleCount;
            if (sample < diagnostic.SampleRvas.size())
            {
                diagnostic.SampleRvas[sample] = static_cast<std::uint32_t>(start - base);
                diagnostic.SampleEntryRvas[sample] = entry ? entry.BeginRva : 0u;
                diagnostic.SampleTransferCounts[sample] = transfers;
                ++diagnostic.SampleCount;
            }
        }
    }

    void RecordEnhancedSplitSignatures(ImageView image,
        CEventGenerator::EventLocatorDiagnostics& diagnostics)
    {
        auto& audit = diagnostics.EnhancedSplitSignatures;
        AuditSplitSignature(image, Layout[LayoutRole::Ped].Bytes,
            std::array<std::size_t, 5>{7,2,3,5,2}, audit[0]);
        AuditSplitSignature(image, Layout[LayoutRole::Global].Bytes,
            std::array<std::size_t, 4>{10,2,3,1}, audit[1]);
        AuditSplitSignature(image, Layout[LayoutRole::Damage].Bytes,
            std::array<std::size_t, 3>{3,3,3}, audit[2]);
        AuditSplitSignature(image, Layout[LayoutRole::EventType].Bytes,
            std::array<std::size_t, 6>{7,2,3,3,3,2}, audit[3]);
    }

    constexpr std::array<std::uint32_t, 7> ReferenceGroup0{8, 26, 29, 124, 125, 126, 128};
    constexpr std::array<std::uint32_t, 4> ReferenceGroup1{19, 48, 75, 133};
    constexpr std::array<std::uint32_t, 1> ReferenceGroup2{17};
    constexpr std::array<std::uint32_t, 11> ReferenceGroup3{84, 90, 91, 93, 95, 104, 108, 115, 116, 121, 123};
    constexpr std::array<std::uint32_t, 2> ReferenceGroup4{79, 103};
    constexpr std::array<std::uint32_t, 2> ReferenceGroup5{14, 73};
    constexpr std::array<std::span<const std::uint32_t>, 6> ReferenceGroups{
        ReferenceGroup0, ReferenceGroup1, ReferenceGroup2,
        ReferenceGroup3, ReferenceGroup4, ReferenceGroup5};

    struct ConstructorFamilyAccumulator final
    {
        std::uint32_t ArgumentsTerminal{};
        std::uint32_t EntityTerminal{};
        std::uint32_t Vtables{};
        std::bitset<512> Types{};
    };

    [[nodiscard]] auto ConstructorFamilyKey(const CEventGenerator::ConstructorEvidence& candidate) noexcept
    {
        return (static_cast<std::uint64_t>(candidate.TerminalRvas[1]) << 32) |
            candidate.TerminalRvas[2];
    }

    void SummarizeConstructorFamilies(
        std::vector<CEventGenerator::ConstructorEvidence>& candidates,
        CEventGenerator::EventLocatorDiagnostics& diagnostic)
    {
        using namespace CEventGenerator;
        std::unordered_map<std::uint64_t, ConstructorFamilyAccumulator> families;
        std::bitset<512> references{};
        for (const auto group : ReferenceGroups)
            for (const auto type : group) references.set(type);
        for (const auto& candidate : candidates)
        {
            if (candidate.ArgumentsShape != 1u || !candidate.TerminalRvas[1] ||
                !candidate.TerminalRvas[2] || !candidate.FunctionRva) continue;
            auto& family = families[ConstructorFamilyKey(candidate)];
            family.ArgumentsTerminal = candidate.TerminalRvas[1];
            family.EntityTerminal = candidate.TerminalRvas[2];
            ++family.Vtables;
            family.Types.set(candidate.TypeValue);
        }
        diagnostic.ConstructorUniqueVtables = static_cast<std::uint32_t>(candidates.size());
        diagnostic.ConstructorFamilyGroupCount = static_cast<std::uint32_t>(families.size());
        std::unordered_map<std::uint64_t, std::uint32_t> bestOverlap;
        for (std::size_t i = 0; i < ReferenceGroups.size(); ++i)
        {
            const auto reference = ReferenceGroups[i];
            std::vector<ConstructorFamilyEvidence> ranked;
            for (const auto& [key, family] : families)
            {
                ConstructorFamilyEvidence evidence{};
                evidence.ReferenceGroup = static_cast<std::uint32_t>(i);
                evidence.ReferenceTypeCount = static_cast<std::uint32_t>(reference.size());
                evidence.ArgumentsTerminalRva = family.ArgumentsTerminal;
                evidence.EntityTerminalRva = family.EntityTerminal;
                evidence.CandidateVtables = family.Vtables;
                evidence.DistinctTypes = static_cast<std::uint32_t>(family.Types.count());
                for (const auto type : reference)
                    if (family.Types.test(type)) evidence.MatchedTypeIds[evidence.MatchedTypes++] = type;
                if (!evidence.MatchedTypes) continue;
                evidence.OtherReferenceTypes = static_cast<std::uint32_t>((family.Types & references).count()) - evidence.MatchedTypes;
                bestOverlap[key] = std::max(bestOverlap[key], evidence.MatchedTypes);
                ranked.push_back(evidence);
            }
            std::ranges::sort(ranked, [](const auto& left, const auto& right)
            {
                if (left.MatchedTypes != right.MatchedTypes) return left.MatchedTypes > right.MatchedTypes;
                if (left.OtherReferenceTypes != right.OtherReferenceTypes) return left.OtherReferenceTypes < right.OtherReferenceTypes;
                if (left.ArgumentsTerminalRva != right.ArgumentsTerminalRva) return left.ArgumentsTerminalRva < right.ArgumentsTerminalRva;
                return left.EntityTerminalRva < right.EntityTerminalRva;
            });
            for (const auto& evidence : std::span(ranked).first(std::min<std::size_t>(ranked.size(), 3)))
                diagnostic.ConstructorFamilies[diagnostic.ConstructorFamilyShown++] = evidence;
        }
        const auto score = [&](const ConstructorEvidence& candidate)
        {
            const auto overlap = bestOverlap.find(ConstructorFamilyKey(candidate));
            return (candidate.ArgumentsShape == 1u ? 32u : 0u) +
                (candidate.FunctionRva != 0 ? 16u : 0u) +
                (references.test(candidate.TypeValue) ? 128u : 0u) +
                (overlap == bestOverlap.end() ? 0u : overlap->second * 4u);
        };
        std::ranges::sort(candidates, [&](const auto& left, const auto& right)
        {
            if (score(left) != score(right)) return score(left) > score(right);
            return left.VtableRva < right.VtableRva;
        });
        const auto count = std::min(candidates.size(), diagnostic.ConstructorEvidenceSamples.size());
        diagnostic.ConstructorEvidenceShown = static_cast<std::uint32_t>(count);
        std::ranges::copy(std::span(candidates).first(count), diagnostic.ConstructorEvidenceSamples.begin());
    }

    [[nodiscard]] bool IsLinearDirectCallBoundary(ImageView image,
        RuntimeFunctionView function, std::uint32_t callsite) noexcept
    {
        if (!function || callsite < function.BeginRva ||
            callsite >= function.EndRva || function.EndRva - callsite < 5u)
            return false;
        const auto offset = callsite - function.BeginRva;
        constexpr std::size_t MaximumBytes = 4096;
        if (offset > MaximumBytes - 5) return false;
        std::array<std::uint8_t, MaximumBytes> code{};
        const auto size = static_cast<std::size_t>(offset) + 5;
        if (!ReadImageBytes(image, reinterpret_cast<std::uintptr_t>(image.Base + function.BeginRva),
                code.data(), size, true)) return false;
        std::size_t cursor{};
        for (std::size_t instructions = 0; cursor <= offset && instructions < 512; ++instructions)
        {
            std::array<std::uint8_t, 16> bytes{};
            const auto available = std::min<std::size_t>(15, size - cursor);
            std::memcpy(bytes.data(), code.data() + cursor, available);
            hde64s instruction{};
            const auto length = hde64_disasm(bytes.data(), &instruction);
            if (length == 0 || length > available || (instruction.flags & F_ERROR)) return false;
            if (cursor == offset)
                return bytes[0] == 0xE8u && length == 5u;
            cursor += length;
        }
        return false;
    }

    void RecordConstructorCallerEvidence(ImageView image,
        CEventGenerator::EventLocatorDiagnostics& diagnostic,
        std::span<const CEventGenerator::ConstructorEvidence> candidates,
        std::unordered_set<std::uint32_t>& entries,
        std::unordered_set<std::uint32_t>& callers)
    {
        using namespace CEventGenerator;
        for (const auto& candidate : candidates)
        {
            if (!candidate.FunctionRva || candidate.ArgumentsShape != 1u ||
                !candidate.TerminalRvas[1] || !candidate.TerminalRvas[2]) continue;
            if (std::ranges::any_of(std::span(diagnostic.ConstructorFamilies).first(
                    std::min<std::size_t>(diagnostic.ConstructorFamilyShown, diagnostic.ConstructorFamilies.size())),
                    [&](const auto& family)
                    {
                        return family.MatchedTypes == family.ReferenceTypeCount &&
                            family.OtherReferenceTypes == 0u &&
                            family.ArgumentsTerminalRva == candidate.TerminalRvas[1] &&
                            family.EntityTerminalRva == candidate.TerminalRvas[2];
                    })) entries.insert(candidate.FunctionRva);
        }
        if (entries.empty()) return;
        constexpr std::size_t Chunk = 64 * 1024;
        std::vector<std::uint8_t> buffer(Chunk + 4);
        const auto base = reinterpret_cast<std::uintptr_t>(image.Base);
        for (const auto& range : ExecutableScanRanges(image))
        {
            for (std::size_t offset = 0; offset < range.Size;)
            {
                const auto count = std::min(Chunk, range.Size - offset);
                const auto length = std::min(count + 4, range.Size - offset);
                const auto start = reinterpret_cast<std::uintptr_t>(range.Base + offset);
                if (ReadImageBytes(image, start, buffer.data(), length, true))
                {
                    for (std::size_t i = 0; i < count && i + 5 <= length; ++i)
                    {
                        if (buffer[i] != 0xE8u) continue;
                        std::int32_t displacement{};
                        std::memcpy(&displacement, buffer.data() + i + 1, sizeof(displacement));
                        const auto target = MethodTrace::RelativeAddress(start + i, 5, displacement);
                        if (!target || *target < base || *target - base >= image.Size) continue;
                        const auto entry = static_cast<std::uint32_t>(*target - base);
                        if (!entries.contains(entry)) continue;
                        if (diagnostic.ConstructorCallerHits == 1024)
                        {
                            diagnostic.ConstructorCallerTruncated = true;
                            return;
                        }
                        ++diagnostic.ConstructorCallerHits;
                        const auto callsite = static_cast<std::uint32_t>(start + i - base);
                        const auto frame = ResolveRuntimeFunction(image, image.Base + callsite);
                        if (!frame) { ++diagnostic.ConstructorCallerOmitted; continue; }
                        const auto boundary = IsLinearDirectCallBoundary(image, frame, callsite);
                        if (boundary) ++diagnostic.ConstructorCallerBoundaries;
                        const auto size = std::min<std::size_t>(frame.Size(), 4096u);
                        std::vector<std::byte> code(size);
                        IncomingCfgTrace cfg{};
                        const std::size_t callsiteOffset = static_cast<std::size_t>(callsite) - frame.BeginRva;
                        if (callsiteOffset < size && ReadImageBytes(image,
                                reinterpret_cast<std::uintptr_t>(image.Base + frame.BeginRva),
                                code.data(), code.size(), true))
                            cfg = TraceIncomingCallerGraph(code.data(), code.size(), callsiteOffset);
                        else ++diagnostic.ConstructorCallerReadFailures;
                        if (cfg.Boundary)
                        {
                            ++diagnostic.ConstructorCallerCfgBoundaries;
                            callers.insert(frame.BeginRva);
                        }
                        const ConstructorCallerEvidence evidence{.ConstructorRva = entry, .CallerRva = frame.BeginRva, .CallsiteRva = callsite,
                            .CallerEndRva = frame.EndRva, .LinearBoundary = boundary, .CfgBoundary = cfg.Boundary != 0u, .CfgUnknownExits = cfg.UnknownExits};
                        auto& samples = diagnostic.ConstructorCallers;
                        if (diagnostic.ConstructorCallerShown < samples.size())
                            samples[diagnostic.ConstructorCallerShown++] = evidence;
                        else
                        {
                            ++diagnostic.ConstructorCallerOmitted;
                            if (evidence.CfgBoundary)
                            {
                                const auto weak = std::ranges::find(samples, false, &ConstructorCallerEvidence::CfgBoundary);
                                if (weak != samples.end()) *weak = evidence;
                            }
                        }
                    }
                }
                offset += count;
            }
        }
    }

    void RecordConstructorEvidence(ImageView image,
        CEventGenerator::EventLocatorDiagnostics& diagnostic,
        std::vector<CEventGenerator::ConstructorEvidence>& candidates)
    {
        using namespace CEventGenerator;
        const auto rdata = FindReadOnlyDataSection(image);
        if (!rdata.Base || rdata.Size < 0x100) return;
        const auto base = reinterpret_cast<std::uintptr_t>(image.Base);
        const auto dataBase = reinterpret_cast<std::uintptr_t>(rdata.Base);
        const auto ranges = ExecutableScanRanges(image);
        const auto code = [image, &ranges](std::uintptr_t at, void* out, std::size_t length) noexcept
        {
            if (!std::ranges::any_of(ranges, [at, length](const ImageView& range)
            {
                const auto start = reinterpret_cast<std::uintptr_t>(range.Base);
                return at >= start && at - start < range.Size && length <= range.Size - (at - start);
            })) return false;
            return ReadImageBytes(image, at, out, length, true);
        };
        const auto pointer = [image](std::uintptr_t at, std::uintptr_t& value) noexcept
        { return ReadImageBytes(image, at, &value, sizeof(value), false); };
        constexpr std::array<std::uint32_t, 3> slots{0x48u, 0x60u, 0xF8u};
        std::vector<ConstructorEvidence> sites;
        std::unordered_map<std::uint32_t, std::size_t> byVtable;
        constexpr std::size_t Chunk = 64 * 1024;
        std::vector<std::uint8_t> buffer(Chunk + 15);
        for (const auto& range : ranges)
        {
            for (std::size_t offset = 0; offset < range.Size;)
            {
                const auto count = std::min(Chunk, range.Size - offset);
                const auto length = std::min(count + 15, range.Size - offset);
                const auto start = reinterpret_cast<std::uintptr_t>(range.Base + offset);
                if (code(start, buffer.data(), length))
                {
                    for (std::size_t i = 0; i < count && i + 10 <= length; ++i)
                    {
                        const auto b = std::span(buffer).subspan(i);
                        if ((b[0] != 0x48 && b[0] != 0x4C) || b[1] != 0x8D ||
                            (b[2] & 0xC7) != 0x05 || (b[7] & 0xFA) != 0x48 ||
                            b[8] != 0x89 || (b[9] & 0xC0) != 0 ||
                            (b[9] & 7u) == 4u || (b[9] & 7u) == 5u) continue;
                        const auto source = ((b[2] >> 3) & 7u) + ((b[0] & 4u) ? 8u : 0u);
                        const auto stored = ((b[9] >> 3) & 7u) + ((b[7] & 4u) ? 8u : 0u);
                        if (source != stored) continue;
                        std::int32_t displacement{};
                        std::memcpy(&displacement, b.data() + 3, sizeof(displacement));
                        const auto table = MethodTrace::RelativeAddress(start + i, 7, displacement);
                        if (!table || *table < dataBase || *table - dataBase > rdata.Size - 0x100 ||
                            *table % sizeof(std::uintptr_t) != 0) continue;
                        if (diagnostic.ConstructorEvidenceProbeCount == 16384)
                        {
                            diagnostic.ConstructorEvidenceTruncated = true;
                            SummarizeConstructorFamilies(candidates, diagnostic);
                            candidates = std::move(sites);
                            return;
                        }
                        ++diagnostic.ConstructorEvidenceProbeCount;
                        std::uintptr_t first{};
                        std::array<std::uint8_t, 1> firstCode{};
                        if (!pointer(*table, first) || !code(first, firstCode.data(), firstCode.size())) continue;
                        ConstructorEvidence evidence{};
                        evidence.LeaRva = static_cast<std::uint32_t>(start + i - base);
                        evidence.StoreRva = evidence.LeaRva + 7;
                        evidence.ObjectBaseRegister = (b[9] & 7u) + ((b[7] & 1u) ? 8u : 0u);
                        evidence.VtableRva = static_cast<std::uint32_t>(*table - base);
                        bool readable = true;
                        for (std::size_t slot = 0; slot < slots.size(); ++slot)
                        {
                            std::uintptr_t method{};
                            if (!pointer(*table + slots[slot], method) || method < base || method - base >= image.Size)
                            { readable = false; break; }
                            const auto trace = MethodTrace::Resolve(method, code, pointer);
                            evidence.MethodRvas[slot] = static_cast<std::uint32_t>(method - base);
                            evidence.Stops[slot] = std::to_underlying(trace.Reason);
                            if (trace.Reason == MethodTrace::Stop::Body && trace.Body >= base && trace.Body - base < image.Size)
                                evidence.TerminalRvas[slot] = static_cast<std::uint32_t>(trace.Body - base);
                            if (slot == 0)
                            {
                                const auto type = MethodTrace::TypeConstant(trace);
                                if (!type || *type > 511u) { readable = false; break; }
                                evidence.TypeValue = *type;
                                evidence.TypeReturnTail = std::to_underlying(MethodTrace::AnalyzeConstantReturn(trace)->Tail);
                            }
                            if (slot == 1)
                            {
                                evidence.ArgumentsShape = MethodTrace::ArgumentsShape(trace);
                                if (const auto value = MethodTrace::AnalyzeConstantReturn(trace))
                                    evidence.ArgumentsReturnTail = std::to_underlying(value->Tail);
                            }
                        }
                        if (!readable) continue;
                        const auto frame = ResolveRuntimeFunction(image, image.Base + evidence.LeaRva);
                        if (frame && evidence.StoreRva + 3 <= frame.EndRva) evidence.FunctionRva = frame.BeginRva;
                        ++diagnostic.ConstructorEvidenceCount;
                        sites.push_back(evidence);
                        const auto [position, inserted] = byVtable.try_emplace(evidence.VtableRva, candidates.size());
                        if (inserted) candidates.push_back(evidence);
                        else if (candidates[position->second].FunctionRva == 0 && evidence.FunctionRva != 0)
                            candidates[position->second] = evidence;
                    }
                }
                offset += count;
            }
        }
        SummarizeConstructorFamilies(candidates, diagnostic);
        candidates = std::move(sites);
    }

    struct SemanticRange final
    {
        std::uint32_t Rva{};
        std::vector<std::uint8_t> Bytes;
    };

    struct SemanticImage final
    {
        std::vector<SemanticRange> Ranges;
        [[nodiscard]] std::span<const std::uint8_t> Window(
            std::uint32_t rva, std::size_t limit) const noexcept
        {
            const auto it = std::ranges::upper_bound(Ranges, rva, {}, &SemanticRange::Rva);
            if (it == Ranges.begin()) return {};
            const auto& range = *std::prev(it);
            const auto offset = static_cast<std::size_t>(rva - range.Rva);
            if (offset >= range.Bytes.size()) return {};
            return std::span(range.Bytes).subspan(offset,
                std::min(limit, range.Bytes.size() - offset));
        }
        [[nodiscard]] bool Read(std::uintptr_t rva, void* out, std::size_t length) const noexcept
        {
            if (rva > UINT32_MAX) return false;
            const auto bytes = Window(static_cast<std::uint32_t>(rva), length);
            if (bytes.size() != length) return false;
            std::memcpy(out, bytes.data(), length);
            return true;
        }
    };

    [[nodiscard]] bool DecodeSemantic(std::span<const std::uint8_t> input,
        hde64s& decoded) noexcept
    {
        if (input.empty()) return false;
        std::array<std::uint8_t, 16> bytes{};
        const auto size = std::min(input.size(), std::size_t{15});
        std::ranges::copy(input.first(size), bytes.begin());
        const auto length = hde64_disasm(bytes.data(), &decoded);
        return length != 0 && length <= size && !(decoded.flags & F_ERROR);
    }

    [[nodiscard]] constexpr std::optional<std::int32_t> SemanticDisplacement(
        const hde64s& d) noexcept
    {
        if (d.flags & F_DISP32) return std::bit_cast<std::int32_t>(static_cast<std::uint32_t>(d.disp.disp32));
        if (d.flags & F_DISP8) return std::bit_cast<std::int8_t>(d.disp.disp8);
        if (d.flags & F_DISP16) return std::nullopt;
        return 0;
    }

    [[nodiscard]] constexpr std::optional<unsigned> SemanticBase(const hde64s& d) noexcept
    {
        if (!(d.flags & F_MODRM) || d.modrm_mod == 3u || d.p_67 || d.p_seg ||
            (d.flags & F_PREFIX_REX2)) return std::nullopt;
        if (d.flags & F_SIB)
        {
            if (d.sib_index != 4u || d.rex_x || (d.modrm_mod == 0u && d.sib_base == 5u))
                return std::nullopt;
            return static_cast<unsigned>(d.sib_base) + (d.rex_b ? 8u : 0u);
        }
        if (d.modrm_mod == 0u && d.modrm_rm == 5u) return std::nullopt;
        return static_cast<unsigned>(d.modrm_rm) + (d.rex_b ? 8u : 0u);
    }

    [[nodiscard]] constexpr unsigned SemanticReg(const hde64s& d) noexcept
    { return static_cast<unsigned>(d.modrm_reg) + (d.rex_r ? 8u : 0u); }

    [[nodiscard]] constexpr unsigned SemanticRm(const hde64s& d) noexcept
    { return static_cast<unsigned>(d.modrm_rm) + (d.rex_b ? 8u : 0u); }

    [[nodiscard]] constexpr std::optional<unsigned> SemanticRole(const hde64s& d) noexcept
    {
        const bool accumulator = d.opcode == 0x3Du;
        if ((!accumulator && ((d.opcode != 0x83u && d.opcode != 0x81u) ||
                d.modrm_reg != 7u || !(d.flags & F_MODRM))) ||
            d.rex_w || d.p_66 || d.p_67 || d.p_seg ||
            (d.flags & F_PREFIX_REX2)) return std::nullopt;
        const auto value = d.opcode == 0x83u && (d.flags & F_IMM8)
            ? static_cast<std::int32_t>(std::bit_cast<std::int8_t>(d.imm.imm8))
            : (d.opcode == 0x81u || accumulator) && (d.flags & F_IMM32)
                ? std::bit_cast<std::int32_t>(static_cast<std::uint32_t>(d.imm.imm32)) : -1;
        switch (value)
        {
        case 16: return 0;
        case 32: return 1;
        case 500: return 2;
        default: return std::nullopt;
        }
    }

    [[nodiscard]] constexpr std::optional<unsigned> SemanticVirtual(const hde64s& d) noexcept
    {
        if (d.opcode != 0xFFu || d.modrm_reg != 2u || !SemanticBase(d)) return std::nullopt;
        const auto disp = SemanticDisplacement(d);
        if (!disp) return std::nullopt;
        switch (*disp)
        {
        case 0x18: return 0;
        case 0x50: return 1;
        case 0x38: return 2;
        default: return std::nullopt;
        }
    }

    enum class SemanticOrigin : std::uint8_t
    { Unknown, Arg0, Arg1, Arg2, Arg3, Table0, Table1, Stack, Fifth, Field0 };

    struct SemanticValue final
    {
        SemanticOrigin Origin{};
        std::int32_t Offset{};
        bool operator==(const SemanticValue&) const = default;
    };
    using SemanticState = std::array<SemanticValue, 16>;

    [[nodiscard]] constexpr SemanticValue OffsetStack(SemanticValue value,
        std::int64_t delta) noexcept
    {
        const auto offset = static_cast<std::int64_t>(value.Offset) + delta;
        if (value.Origin != SemanticOrigin::Stack || offset < -0x10000 || offset > 0x10000)
            return {};
        return {.Origin = SemanticOrigin::Stack, .Offset = static_cast<std::int32_t>(offset)};
    }

    void SemanticTransfer(const hde64s& d, std::span<const std::uint8_t> bytes,
        SemanticState& state) noexcept
    {
        using enum SemanticOrigin;
        const auto op = d.opcode;
        const auto reg = SemanticReg(d);
        const auto rm = SemanticRm(d);
        const auto base = SemanticBase(d);
        const auto disp = SemanticDisplacement(d);
        const bool modrm = (d.flags & F_MODRM) != 0;
        const bool directReg = modrm && d.modrm_mod == 3u;
        if ((d.flags & F_PREFIX_REX2) || op == 0x62u || op == 0xC4u || op == 0xC5u ||
            (op == 0x8Fu && bytes.size() > 1 && (bytes[1] & 0x1Fu) >= 8u))
        { state = {}; return; }
        const auto invalidateByte = [&](unsigned index) noexcept
        {
            if (!d.rex && index >= 4u && index <= 7u) index -= 4u;
            state[index] = {};
        };
        if ((op >= 0x50u && op <= 0x57u) || op == 0x68u || op == 0x6Au)
        { state[4] = OffsetStack(state[4], -8); return; }
        if (op >= 0x58u && op <= 0x5Fu)
        {
            const auto dest = (op & 7u) + (d.rex_b ? 8u : 0u);
            state[4] = OffsetStack(state[4], 8);
            state[dest] = {};
            return;
        }
        if (op == 0xE8u || (op == 0xFFu && modrm && d.modrm_reg == 2u))
        {
            for (const auto r : {0u, 1u, 2u, 8u, 9u, 10u, 11u}) state[r] = {};
            return;
        }
        if (op == 0x8Bu || op == 0x89u || op == 0x8Au || op == 0x88u || op == 0x8Du)
        {
            if (!modrm) { state = {}; return; }
            if (op == 0x89u || op == 0x88u)
            {
                if (directReg)
                {
                    const auto value = state[reg];
                    if (op == 0x88u) invalidateByte(rm);
                    else state[rm] = (!d.p_66 &&
                        (d.rex_w || value.Origin == Arg2 || value.Origin == Arg3 ||
                         value.Origin == Field0)) ? value : SemanticValue{};
                }
                return;
            }
            SemanticValue value{};
            if (directReg && op == 0x8Bu && !d.p_66)
            {
                value = state[rm];
                if (!d.rex_w && value.Origin != Arg2 && value.Origin != Arg3 && value.Origin != Field0) value = {};
            }
            else if (base && disp)
            {
                const auto source = state[*base];
                if (op == 0x8Du && d.rex_w) value = OffsetStack(source, *disp);
                if (op == 0x8Bu && d.rex_w && *disp == 0)
                {
                    if (source.Origin == Arg0) value.Origin = Table0;
                    if (source.Origin == Arg1) value.Origin = Table1;
                }
                if (op == 0x8Bu && !d.rex_w && !d.p_66 && source.Origin == Arg0 && *disp >= 0)
                    value = {.Origin = Field0, .Offset = *disp};
                if (op == 0x8Au && OffsetStack(source, *disp) == SemanticValue{.Origin = Stack, .Offset = 0x28})
                    value.Origin = Fifth;
            }
            if (op == 0x8Au)
            {
                invalidateByte(reg);
                if (d.rex || reg < 4u) state[reg] = value;
            }
            else state[reg] = value;
            return;
        }
        if ((op == 0x81u || op == 0x83u) && modrm)
        {
            if (d.modrm_reg == 7u || !directReg) return;
            if (d.rex_w && rm == 4u && (d.modrm_reg == 0u || d.modrm_reg == 5u))
            {
                const auto delta = op == 0x83u
                    ? static_cast<std::int64_t>(std::bit_cast<std::int8_t>(d.imm.imm8))
                    : static_cast<std::int64_t>(std::bit_cast<std::int32_t>(static_cast<std::uint32_t>(d.imm.imm32)));
                state[4] = OffsetStack(state[4], d.modrm_reg == 5u ? -delta : delta);
            }
            else state[rm] = {};
            return;
        }
        if (op == 0x39u || op == 0x3Bu || op == 0x3Du || op == 0x84u || op == 0x85u ||
            op == 0x90u || op == 0xEBu || op == 0xE9u || (op >= 0x70u && op <= 0x7Fu) ||
            (op == 0x0Fu && d.opcode2 >= 0x80u && d.opcode2 <= 0x8Fu)) return;
        if (op == 0x0Fu && d.opcode2 == 0x1Fu) return;
        if (op == 0x0Fu && modrm && !d.p_lock && !d.p_rep &&
            (d.opcode2 == 0x57u || d.opcode2 == 0x29u || d.opcode2 == 0x28u ||
             d.opcode2 == 0x10u || d.opcode2 == 0x11u)) return;
        if (op == 0x0Fu && d.opcode2 >= 0x40u && d.opcode2 <= 0x4Fu && modrm)
        {
            if (!directReg || d.p_66 || state[reg] != state[rm] ||
                (!d.rex_w && state[reg].Origin != Arg2 && state[reg].Origin != Arg3 && state[reg].Origin != Field0))
                state[reg] = {};
            return;
        }
        if ((op == 0xFFu || op == 0xFEu) && modrm && d.modrm_reg <= 1u)
        {
            if (directReg)
            {
                if (op == 0xFEu) invalidateByte(rm);
                else state[rm] = {};
            }
            return;
        }
        if (modrm && op <= 0x33u && (op & 7u) <= 3u)
        {
            if ((op & 2u) != 0u)
            {
                if ((op & 1u) == 0u) invalidateByte(reg);
                else state[reg] = {};
            }
            else if (directReg)
            {
                if ((op & 1u) == 0u) invalidateByte(rm);
                else state[rm] = {};
            }
            return;
        }
        if (op == 0x0Fu && d.opcode2 == 0xB6u && modrm)
        {
            const bool fromFifth = (directReg && (d.rex || rm < 4u) && state[rm].Origin == Fifth) ||
                (base && disp && OffsetStack(state[*base], *disp) == SemanticValue{.Origin = Stack, .Offset = 0x28});
            state[reg] = fromFifth && !d.p_66 ? SemanticValue{.Origin = Fifth} : SemanticValue{};
            return;
        }
        if ((op == 0x69u || op == 0x6Bu || op == 0x63u ||
             (op == 0x0Fu && (d.opcode2 == 0xAFu || d.opcode2 == 0xB7u ||
                              d.opcode2 == 0xBEu || d.opcode2 == 0xBFu))) && modrm)
        { state[reg] = {}; return; }
        if ((op == 0xC0u || op == 0xC1u || (op >= 0xD0u && op <= 0xD3u)) && modrm)
        {
            if (directReg)
            {
                if ((op & 1u) == 0u) invalidateByte(rm);
                else state[rm] = {};
            }
            return;
        }
        if (op >= 0xB8u && op <= 0xBFu)
        { state[static_cast<std::size_t>(op & 7u) + (d.rex_b ? 8u : 0u)] = {}; return; }
        if (op >= 0xB0u && op <= 0xB7u)
        { invalidateByte((op & 7u) + (d.rex_b ? 8u : 0u)); return; }
        if ((op == 0xC6u || op == 0xC7u) && modrm && d.modrm_reg == 0u)
        {
            if (directReg)
            {
                if (op == 0xC6u) invalidateByte(rm);
                else state[rm] = {};
            }
            return;
        }
        if ((op & 7u) == 5u && op <= 0x35u) { state[0] = {}; return; }
        state = {};
    }

    struct SemanticNode final
    {
        SemanticState State{};
        std::uint8_t Length{};
    };

    struct SemanticAuditResult final
    {
        CEventGenerator::SemanticEndpointEvidence Evidence{};
        std::array<std::uint32_t, 3> Comparisons{};
        std::array<std::uint32_t, 3> OriginComparisons{};
        std::array<std::uint32_t, 3> Fields{};
        std::array<bool, 3> ConflictingFields{};
        std::unordered_map<std::uint32_t, std::uint32_t> Calls;
        std::uint32_t FirstCallRva{};
        SemanticState FirstCallState{};
    };

    [[nodiscard]] SemanticAuditResult TraceSemanticEndpoint(const SemanticImage& image,
        RuntimeFunctionView frame, std::uint32_t& remaining,
        const std::unordered_set<std::uint32_t>& constructors)
    {
        using enum SemanticOrigin;
        using namespace CEventGenerator;
        SemanticAuditResult result{};
        auto& evidence = result.Evidence;
        evidence.EntryRva = frame.BeginRva;
        if (!frame || !remaining) return result;
        constexpr std::size_t Limit = 768;
        std::unordered_map<std::uint32_t, SemanticNode> nodes;
        std::vector<std::uint32_t> pending;
        SemanticState entry{};
        entry[1].Origin = Arg0;
        entry[2].Origin = Arg1;
        entry[8].Origin = Arg2;
        entry[9].Origin = Arg3;
        entry[4].Origin = Stack;
        const auto add = [&](std::uint32_t rva, const SemanticState& state)
        {
            if (image.Window(rva, 1).empty()) return false;
            const auto found = nodes.find(rva);
            if (found == nodes.end())
            {
                if (nodes.size() >= Limit) { evidence.BudgetExceeded = true; return false; }
                nodes.emplace(rva, SemanticNode{.State = state, .Length = 0});
                pending.push_back(rva);
            }
            else
            {
                auto& target = found->second.State;
                bool changed = false;
                for (std::size_t i = 0; i < target.size(); ++i)
                    if (target[i] != state[i] && target[i] != SemanticValue{})
                    { target[i] = {}; changed = true; }
                if (changed) pending.push_back(rva);
            }
            return true;
        };
        static_cast<void>(add(frame.BeginRva, entry));
        const auto relative = [&](std::uint32_t rva, const hde64s& d)
            -> std::optional<std::uint32_t>
        {
            if (!(d.flags & F_RELATIVE)) return std::nullopt;
            const auto disp = d.flags & F_IMM8
                ? static_cast<std::int64_t>(std::bit_cast<std::int8_t>(d.imm.imm8))
                : static_cast<std::int64_t>(std::bit_cast<std::int32_t>(static_cast<std::uint32_t>(d.imm.imm32)));
            const auto target = MethodTrace::RelativeAddress(rva, d.len, disp);
            if (!target || *target > UINT32_MAX) return std::nullopt;
            return static_cast<std::uint32_t>(*target);
        };
        const auto thunk = [&](std::uint32_t rva) -> std::optional<std::uint32_t>
        {
            std::array<std::uint8_t, 16> bytes{};
            if (!image.Read(rva, bytes.data(), bytes.size())) return std::nullopt;
            MethodTrace::Step step{};
            if (!MethodTrace::ResolveStackExchange(rva, bytes,
                    [&](std::uintptr_t a, void* out, std::size_t n) { return image.Read(a, out, n); }, step) ||
                !step.Next || step.Next > UINT32_MAX) return std::nullopt;
            return static_cast<std::uint32_t>(step.Next);
        };
        std::uint32_t visits{};
        while (!pending.empty() && remaining && visits < 4096u)
        {
            const auto rva = pending.back();
            pending.pop_back();
            --remaining;
            ++visits;
            auto state = nodes.at(rva).State;
            const auto bytes = image.Window(rva, 16);
            hde64s d{};
            if (!DecodeSemantic(bytes, d)) continue;
            nodes.at(rva).Length = d.len;
            if (const auto target = thunk(rva)) { static_cast<void>(add(*target, state)); continue; }
            if (MethodTrace::ClassifyReturnTail(bytes) != MethodTrace::ReturnTail::Unknown) continue;
            const auto op = d.opcode;
            if (op == 0xC2u || op == 0xC3u || op == 0xCAu || op == 0xCBu || op == 0xCCu ||
                op == 0xEAu || (op == 0x0Fu && d.opcode2 == 0x0Bu) ||
                (op == 0xFFu && (d.modrm_reg == 4u || d.modrm_reg == 5u))) continue;
            const bool conditional = (op >= 0x70u && op <= 0x7Fu) ||
                (op >= 0xE0u && op <= 0xE3u) || (op == 0x0Fu && d.opcode2 >= 0x80u && d.opcode2 <= 0x8Fu);
            const bool jump = op == 0xE9u || op == 0xEBu;
            SemanticTransfer(d, bytes, state);
            if (conditional || jump)
                if (const auto target = relative(rva, d)) static_cast<void>(add(*target, state));
            if (!jump && rva <= UINT32_MAX - d.len) static_cast<void>(add(rva + d.len, state));
        }
        evidence.BudgetExceeded = evidence.BudgetExceeded || !pending.empty();
        evidence.Instructions = static_cast<std::uint32_t>(nodes.size());
        std::vector<std::uint32_t> starts;
        starts.reserve(nodes.size());
        for (const auto& [rva, node] : nodes) starts.push_back(rva);
        std::ranges::sort(starts);
        std::uint64_t lastEnd{};
        for (const auto rva : starts)
        {
            const auto& node = nodes.at(rva);
            if (rva < lastEnd) { ++evidence.UnknownExits; continue; }
            lastEnd = static_cast<std::uint64_t>(rva) + node.Length;
            const auto bytes = image.Window(rva, 16);
            hde64s d{};
            if (!node.Length || !DecodeSemantic(bytes, d)) { ++evidence.UnknownExits; continue; }
            if (rva < frame.BeginRva || rva >= frame.EndRva) ++evidence.CrossEdges;
            if (const auto target = thunk(rva))
            {
                if (!nodes.contains(*target)) ++evidence.UnknownExits;
                continue;
            }
            if (MethodTrace::ClassifyReturnTail(bytes) != MethodTrace::ReturnTail::Unknown || d.opcode == 0xC2u)
            { ++evidence.Returns; continue; }
            if (const auto role = SemanticRole(d))
            {
                ++result.Comparisons[*role];
                std::optional<std::int32_t> field;
                if (const auto base = SemanticBase(d); base && node.State[*base].Origin == Arg0)
                    field = SemanticDisplacement(d);
                else if (d.opcode == 0x3Du && node.State[0].Origin == Field0)
                    field = node.State[0].Offset;
                else if (d.modrm_mod == 3u && node.State[SemanticRm(d)].Origin == Field0)
                    field = node.State[SemanticRm(d)].Offset;
                if (field && *field >= 0)
                {
                    const auto value = static_cast<std::uint32_t>(*field);
                    auto& count = result.OriginComparisons[*role];
                    if (count != 0 && result.Fields[*role] != value) result.ConflictingFields[*role] = true;
                    else if (count == 0) result.Fields[*role] = value;
                    ++count;
                }
            }
            if (const auto slot = SemanticVirtual(d))
            {
                ++evidence.VirtualCounts[*slot];
                const auto origin = node.State[*SemanticBase(d)].Origin;
                if (((*slot == 0 && origin == Table0) || (*slot == 2 && origin == Table1) ||
                    (*slot == 1 && (origin == Table0 || origin == Table1))) &&
                    ((origin == Table0 && node.State[1].Origin == Arg0) ||
                     (origin == Table1 && node.State[1].Origin == Arg1)))
                    ++evidence.OriginVirtualCounts[*slot];
            }
            if (d.opcode == 0x8Bu || d.opcode == 0x89u)
            {
                const auto source = d.opcode == 0x89u ? std::optional<unsigned>(SemanticReg(d)) :
                    d.modrm_mod == 3u ? std::optional<unsigned>(SemanticRm(d)) : std::nullopt;
                if (source && !d.p_66)
                {
                    const auto origin = node.State[*source].Origin;
                    if (origin == Arg0) evidence.ArgumentMask |= 1u;
                    if (origin == Arg1) evidence.ArgumentMask |= 2u;
                    if (origin == Arg2) evidence.ArgumentMask |= 4u;
                    if (origin == Arg3) evidence.ArgumentMask |= 8u;
                    const auto bit = origin == Arg0 ? 1u : origin == Arg1 ? 2u :
                        origin == Arg2 ? 4u : origin == Arg3 ? 8u : 0u;
                    if (d.rex_w) evidence.WideArgumentMask |= bit;
                    else evidence.NarrowArgumentMask |= bit;
                }
            }
            if (const auto base = SemanticBase(d); base && SemanticDisplacement(d))
            {
                const auto origin = node.State[*base].Origin;
                if (origin == Arg2) evidence.ScalarDereferenceMask |= 4u;
                if (origin == Arg3) evidence.ScalarDereferenceMask |= 8u;
                const auto stack = OffsetStack(node.State[*base], *SemanticDisplacement(d));
                if (stack.Origin == Stack && stack.Offset >= 0x30 &&
                    (d.opcode == 0x8Au || d.opcode == 0x8Bu ||
                     (d.opcode == 0x0Fu && (d.opcode2 == 0xB6u || d.opcode2 == 0xBEu))))
                    ++evidence.HigherStackLoads;
                if (stack == SemanticValue{.Origin = Stack, .Offset = 0x28} &&
                    (d.opcode == 0x8Au || (d.opcode == 0x0Fu &&
                     (d.opcode2 == 0xB6u || d.opcode2 == 0xBEu))))
                    evidence.ArgumentMask |= 16u;
            }
            if (d.opcode == 0xE8u)
            {
                ++evidence.DirectCalls;
                if (!result.FirstCallRva || rva < result.FirstCallRva)
                {
                    result.FirstCallRva = rva;
                    result.FirstCallState = node.State;
                }
                if (const auto target = relative(rva, d); target && !image.Window(*target, 1).empty())
                {
                    const auto trace = MethodTrace::Resolve(*target,
                        [&](std::uintptr_t a, void* out, std::size_t n) { return image.Read(a, out, n); },
                        [](std::uintptr_t, std::uintptr_t&) { return false; });
                    const auto terminal = trace.Reason == MethodTrace::Stop::Body && trace.Body <= UINT32_MAX
                        ? static_cast<std::uint32_t>(trace.Body) : *target;
                    hde64s targetInstruction{};
                    if (trace.Reason == MethodTrace::Stop::Body &&
                        DecodeSemantic(image.Window(terminal, 16), targetInstruction))
                    {
                        ++evidence.ResolvedCalls;
                        ++result.Calls[terminal];
                    }
                    if (constructors.contains(*target) || constructors.contains(terminal)) ++evidence.ConstructorCalls;
                }
                if (rva > UINT32_MAX - d.len || !nodes.contains(rva + d.len)) ++evidence.UnknownExits;
                continue;
            }
            const auto op = d.opcode;
            const bool jump = op == 0xE9u || op == 0xEBu;
            const bool conditional = (op >= 0x70u && op <= 0x7Fu) ||
                (op >= 0xE0u && op <= 0xE3u) || (op == 0x0Fu && d.opcode2 >= 0x80u && d.opcode2 <= 0x8Fu);
            if (jump || conditional)
            {
                const auto target = relative(rva, d);
                if (!target || !nodes.contains(*target)) ++evidence.UnknownExits;
            }
            const bool unknownTerminal = op == 0xCCu || op == 0xEAu || op == 0xCAu || op == 0xCBu ||
                (op == 0x0Fu && d.opcode2 == 0x0Bu) ||
                (op == 0xFFu && (d.modrm_reg == 4u || d.modrm_reg == 5u));
            if (unknownTerminal || (!jump && (rva > UINT32_MAX - d.len || !nodes.contains(rva + d.len))))
                ++evidence.UnknownExits;
        }
        std::vector<std::pair<std::uint32_t, std::uint32_t>> calls(result.Calls.begin(), result.Calls.end());
        std::ranges::sort(calls, [](const auto& a, const auto& b)
        { return a.second != b.second ? a.second > b.second : a.first < b.first; });
        const auto shown = std::min(calls.size(), evidence.CallRvas.size());
        evidence.CallsOmitted = static_cast<std::uint32_t>(calls.size() - shown);
        for (std::size_t i = 0; i < shown; ++i)
        { evidence.CallRvas[i] = calls[i].first; evidence.CallCounts[i] = calls[i].second; }
        return result;
    }

    struct SemanticSeed final
    {
        RuntimeFunctionView Frame{};
        std::uint32_t Score{};
    };

    [[nodiscard]] std::array<std::uint32_t, 4> RankSemanticSeed(std::span<const std::uint8_t> bytes) noexcept
    {
        std::array<std::uint32_t, 3> comparisons{}, slots{};
        std::uint32_t calls{}, byteLoads{}, argumentMoves{};
        for (std::size_t i = 0; i < bytes.size(); ++i)
        {
            const auto op = bytes[i];
            if (op == 0xE8u) { ++calls; continue; }
            if (op != 0x81u && op != 0x83u && op != 0x3Du && op != 0xFFu && op != 0x8Au &&
                op != 0x0Fu && !(op >= 0x40u && op <= 0x4Fu)) continue;
            if (op >= 0x40u && op <= 0x4Fu && (i + 1 >= bytes.size() ||
                (bytes[i + 1] != 0x89u && bytes[i + 1] != 0x8Bu && bytes[i + 1] != 0x8Au && bytes[i + 1] != 0x0Fu))) continue;
            if (op == 0x0Fu && (i + 1 >= bytes.size() ||
                (bytes[i + 1] != 0xB6u && bytes[i + 1] != 0xBEu))) continue;
            hde64s d{};
            if (!DecodeSemantic(bytes.subspan(i), d)) continue;
            if (const auto role = SemanticRole(d)) ++comparisons[*role];
            if (const auto slot = SemanticVirtual(d)) ++slots[*slot];
            if (d.opcode == 0x8Au || (d.opcode == 0x0Fu && (d.opcode2 == 0xB6u || d.opcode2 == 0xBEu)))
                if (const auto base = SemanticBase(d); base && (*base == 4u || *base == 5u)) ++byteLoads;
            if ((d.opcode == 0x89u || d.opcode == 0x8Bu) && d.modrm_mod == 3u && !d.p_66)
            {
                const auto source = d.opcode == 0x89u ? SemanticReg(d) : SemanticRm(d);
                if (source == 8u || source == 9u) ++argumentMoves;
            }
        }
        const auto virtuals = static_cast<std::uint32_t>(std::ranges::count_if(slots, [](auto v) { return v != 0; }));
        std::array<std::uint32_t, 4> scores{};
        for (std::size_t i = 0; i < comparisons.size(); ++i)
            if (comparisons[i] >= 2u || (comparisons[i] && virtuals))
                scores[i] = std::min(comparisons[i], 4u) * 8u + virtuals * 6u + std::min(calls, 8u);
        if (byteLoads && argumentMoves && calls >= 3u)
            scores[3] = std::min(byteLoads, 4u) * 6u + std::min(argumentMoves, 4u) * 8u + std::min(calls, 8u);
        return scores;
    }

    [[nodiscard]] std::uint32_t SemanticScore(const SemanticAuditResult& trace, unsigned role) noexcept
    {
        const auto& e = trace.Evidence;
        if (role < 3u)
        {
            if (!trace.Comparisons[role]) return 0;
            return std::min(trace.Comparisons[role], 4u) * 8u +
                std::min(trace.OriginComparisons[role], 4u) * 16u +
                (e.VirtualCounts[0] ? 12u : 0u) + std::min(e.VirtualCounts[1], 2u) * 10u +
                (e.VirtualCounts[2] ? 12u : 0u) +
                std::min(e.OriginVirtualCounts[0] + e.OriginVirtualCounts[1] + e.OriginVirtualCounts[2], 4u) * 8u +
                std::min(e.DirectCalls, 8u);
        }
        if (!(e.ArgumentMask & 16u) || e.DirectCalls < 3u) return 0;
        const auto base = static_cast<std::uint32_t>(std::popcount(e.ArgumentMask & 31u)) * 16u +
            std::min(e.DirectCalls, 8u) * 2u;
        const auto penalty = std::min(e.HigherStackLoads, 4u) * 8u +
            std::popcount(e.ScalarDereferenceMask) * 16u;
        return base > penalty ? base - penalty : 1u;
    }

    [[nodiscard]] SemanticImage CaptureSemanticImage(ImageView image,
        CEventGenerator::EventLocatorDiagnostics& d)
    {
        SemanticImage snapshot;
        constexpr std::size_t MaxBytes = 96u * 1024u * 1024u;
        const auto base = reinterpret_cast<std::uintptr_t>(image.Base);
        for (const auto& range : ExecutableScanRanges(image))
        {
            if (range.Size > MaxBytes - d.SemanticSnapshotBytes)
            { ++d.SemanticSnapshotFailures; d.SemanticBudgetExceeded = true; continue; }
            SemanticRange segment{.Rva = static_cast<std::uint32_t>(range.Base - image.Base),
                .Bytes = std::vector<std::uint8_t>(range.Size)};
            if (!ReadImageBytes(image, base + segment.Rva, segment.Bytes.data(), segment.Bytes.size(), true))
            { ++d.SemanticSnapshotFailures; continue; }
            d.SemanticSnapshotBytes += segment.Bytes.size();
            snapshot.Ranges.push_back(std::move(segment));
        }
        std::ranges::sort(snapshot.Ranges, {}, &SemanticRange::Rva);
        return snapshot;
    }

    [[nodiscard]] std::vector<RuntimeFunctionView> SemanticRuntimeEntries(ImageView image,
        CEventGenerator::EventLocatorDiagnostics& d)
    {
        const auto base = reinterpret_cast<std::uintptr_t>(image.Base);
        IMAGE_DOS_HEADER dos{};
        IMAGE_NT_HEADERS64 nt{};
        if (!ReadImageBytes(image, base, &dos, sizeof(dos), false) || dos.e_magic != IMAGE_DOS_SIGNATURE ||
            dos.e_lfanew <= 0 || static_cast<std::size_t>(dos.e_lfanew) >= image.Size ||
            !ReadImageBytes(image, base + static_cast<std::size_t>(dos.e_lfanew), &nt, sizeof(nt), false) ||
            nt.Signature != IMAGE_NT_SIGNATURE || nt.OptionalHeader.Magic != IMAGE_NT_OPTIONAL_HDR64_MAGIC ||
            nt.OptionalHeader.NumberOfRvaAndSizes <= IMAGE_DIRECTORY_ENTRY_EXCEPTION) return {};
        const auto table = nt.OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_EXCEPTION];
        constexpr std::size_t MaxEntries = 500000;
        if (!table.VirtualAddress || !table.Size || table.Size % sizeof(RUNTIME_FUNCTION) ||
            table.Size / sizeof(RUNTIME_FUNCTION) > MaxEntries || table.VirtualAddress >= image.Size ||
            table.Size > image.Size - table.VirtualAddress) return {};
        std::vector<RUNTIME_FUNCTION> raw(table.Size / sizeof(RUNTIME_FUNCTION));
        if (!ReadImageBytes(image, base + table.VirtualAddress, raw.data(), table.Size, false)) return {};
        d.SemanticRuntimeTableValid = true;
        d.SemanticRuntimeEntries = static_cast<std::uint32_t>(raw.size());
        std::vector<RuntimeFunctionView> entries;
        entries.reserve(raw.size());
        for (const auto& row : raw)
        {
            if (!row.BeginAddress || row.BeginAddress >= row.EndAddress || row.EndAddress > image.Size)
            { ++d.SemanticInvalidEntries; continue; }
            entries.push_back({.BeginRva = row.BeginAddress, .EndRva = row.EndAddress});
        }
        std::ranges::sort(entries, [](const auto& a, const auto& b)
        { return a.BeginRva != b.BeginRva ? a.BeginRva < b.BeginRva : a.EndRva < b.EndRva; });
        const auto duplicates = std::ranges::unique(entries, [](const auto& a, const auto& b)
        { return a.BeginRva == b.BeginRva && a.EndRva == b.EndRva; });
        entries.erase(duplicates.begin(), duplicates.end());
        return entries;
    }

    void RecordSemanticHelperPairs(const std::array<std::vector<SemanticAuditResult>, 4>& ranked,
        CEventGenerator::EventLocatorDiagnostics& d)
    {
        using namespace CEventGenerator;
        struct PairCandidates final
        {
            std::array<std::vector<std::uint32_t>, 4> Entries;
            std::uint32_t CompleteMask{};
        };
        std::unordered_map<std::uint64_t, PairCandidates> pairs;
        for (std::size_t role = 0; role < ranked.size(); ++role)
        {
            for (const auto& candidate : ranked[role])
            {
                if (candidate.Calls.size() > 32u) continue;
                for (const auto& [a, countA] : candidate.Calls)
                {
                    if (countA != (role == 3u ? 2u : 1u)) continue;
                    for (const auto& [b, countB] : candidate.Calls)
                    {
                        if (a == b || countB != (role == 3u ? 1u : 2u)) continue;
                        const auto key = (static_cast<std::uint64_t>(a) << 32u) | b;
                        auto& pair = pairs[key];
                        if (!candidate.Evidence.BudgetExceeded && !candidate.Evidence.UnknownExits &&
                            candidate.Evidence.Returns && candidate.Evidence.DirectCalls == candidate.Evidence.ResolvedCalls)
                            pair.CompleteMask |= 1u << role;
                        auto& entries = pair.Entries[role];
                        if (!std::ranges::contains(entries, candidate.Evidence.EntryRva))
                            entries.push_back(candidate.Evidence.EntryRva);
                    }
                }
            }
        }
        std::vector<SemanticHelperEvidence> matches;
        for (const auto& [key, pair] : pairs)
        {
            const auto& roles = pair.Entries;
            const auto present = std::ranges::count_if(roles, [](const auto& entries) { return !entries.empty(); });
            if (present < 2) continue;
            SemanticHelperEvidence match{};
            match.HelperA = static_cast<std::uint32_t>(key >> 32u);
            match.HelperB = static_cast<std::uint32_t>(key);
            match.CompleteRoleMask = pair.CompleteMask;
            std::unordered_set<std::uint32_t> distinct;
            for (std::size_t role = 0; role < roles.size(); ++role)
            {
                match.Counts[role] = static_cast<std::uint32_t>(roles[role].size());
                if (roles[role].empty()) continue;
                match.RoleMask |= 1u << role;
                match.Entries[role] = roles[role].front();
                distinct.insert(match.Entries[role]);
            }
            match.DistinctExampleEntries = static_cast<std::uint32_t>(distinct.size());
            if (match.RoleMask == 15u) ++d.SemanticFullHelperPairs;
            matches.push_back(match);
        }
        std::ranges::sort(matches, [](const auto& a, const auto& b)
        {
            if (std::popcount(a.RoleMask) != std::popcount(b.RoleMask))
                return std::popcount(a.RoleMask) > std::popcount(b.RoleMask);
            if (std::popcount(a.CompleteRoleMask) != std::popcount(b.CompleteRoleMask))
                return std::popcount(a.CompleteRoleMask) > std::popcount(b.CompleteRoleMask);
            if (a.DistinctExampleEntries != b.DistinctExampleEntries)
                return a.DistinctExampleEntries > b.DistinctExampleEntries;
            const auto total = [](const auto& m) { return m.Counts[0] + m.Counts[1] + m.Counts[2] + m.Counts[3]; };
            if (total(a) != total(b)) return total(a) < total(b);
            return std::pair{a.HelperA, a.HelperB} < std::pair{b.HelperA, b.HelperB};
        });
        d.SemanticHelperPairs = static_cast<std::uint32_t>(matches.size());
        const auto count = std::min(matches.size(), d.SemanticHelpers.size());
        d.SemanticHelperShown = static_cast<std::uint32_t>(count);
        std::ranges::copy(std::span(matches).first(count), d.SemanticHelpers.begin());
    }

    constexpr std::string_view ReactionProfile =
        "4156565755534883EC304889D74889CE8B819000000085C00F8EAD00000031EDEB1A66666666662E0F1F8400000000008B86"
        "90000000FFC539C57D3C8B8E8C0000008D1429FFC201E983C11085D20F49CA83E1F029CA4863CA488B5CCE084885DB74D348"
        "8B034889D94889FAFF504084C074BDE9E900000083F810754E4889F1E8????????83BE9000000010753D488B064889F1FF50"
        "184885C074264889C3488B004889D9FF505089C5488B074889F9FF505039C57D0B4889F14889DAE8????????83BE90000000"
        "10747748C744242800000000488B074889F9FF50384C8D7424284C89F14889C2E8????????488B5C24284885DB744B8BAE90"
        "00000083FD0F7F528B8688000000FFC031FF83F8100F45F84863C7488D0CC64883C1084C39F174244889DAE8????????488B"
        "5C242889BE88000000FFC589AE900000004885DB751231DBEB1B89BE88000000FFC589AE90000000488D5424284889D9E8??"
        "??????4889D84883C4305B5D5F5E415EC3";

    constexpr std::string_view GroupProfile =
        "4156565755534883EC304889D74889CE8B811001000085C00F8EAD00000031EDEB1A66666666662E0F1F8400000000008B86"
        "10010000FFC539C57D3C8B8E0C0100008D1429FFC201E983C12085D20F49CA83E1E029CA4863CA488B5CCE084885DB74D348"
        "8B034889D94889FAFF504084C074BDE9E900000083F820754E4889F1E8????????83BE1001000020753D488B064889F1FF50"
        "184885C074264889C3488B004889D9FF505089C5488B074889F9FF505039C57D0B4889F14889DAE8????????83BE10010000"
        "20747748C744242800000000488B074889F9FF50384C8D7424284C89F14889C2E8????????488B5C24284885DB744B8BAE10"
        "01000083FD1F7F528B8608010000FFC031FF83F8200F45F84863C7488D0CC64883C1084C39F174244889DAE8????????488B"
        "5C242889BE08010000FFC589AE100100004885DB751231DBEB1B89BE08010000FFC589AE10010000488D5424284889D9E8??"
        "??????4889D84883C4305B5D5F5E415EC3";

    constexpr std::string_view GlobalProfile =
        "4156565755534883EC304889D74889CE8B81B00F000085C00F8EC200000031EDEB1866666666662E0F1F8400000000008B86"
        "B00F000039C57D4BFFC58B8EAC0F000001E94863C94869D1D34D62104889D348C1EB3F48C1FA2501DA69D2F401000029D148"
        "63C9488B5CCE084885DB74C6488B034889D94889FAFF504084C074B0E9F60000003DF401000075544889F1E8????????81BE"
        "B00F0000F40100007540488B064889F1FF50184885C074264889C3488B004889D9FF505089C5488B074889F9FF505039C57D"
        "0B4889F14889DAE8????????81BEB00F0000F4010000747C48C744242800000000488B074889F9FF50384C8D7424284C89F1"
        "4889C2E8????????488B5C24284885DB74508BAEB00F000081FDF30100007F548B86A80F0000FFC031FF3DF40100000F45F8"
        "4863C7488D0CC64883C1084C39F174244889DAE8????????488B5C242889BEA80F0000FFC589AEB00F00004885DB751231DB"
        "EB1B89BEA80F0000FFC589AEB00F0000488D5424284889D9E8????????4889D84883C4305B5D5F5E415EC3";

    constexpr std::string_view HelperAProfile =
        "41565657534883EC284889D74989CE488D0D9A3EE602E8????????410FB756086683FAFF74794531C00F1F80000000000FB6"
        "05A13EE602488B05AA3EE60248C1C01D488B1D973EE6024831C3241F8D48014889DE48D3E6343F89C148D3EB09F3480FA4F3"
        "2048F7D30FB605693EE602A801490F44D80FB7C2480FAF4320488B4B08488D140148393C01740C0FB7520A6683FAFF759BEB"
        "084C89F1E8????????488D0D0A3EE6024883C4285B5F5E415EE9EC521000";

    constexpr std::string_view HelperBProfile =
        "41565657534883EC284839110F84A80000004989D64889CE488D0D8135E602E8????????4C8B064D85C00F849C000000410F"
        "B740086683F8FF0F848D0000004531C966666666662E0F1F8400000000000FB60D7135E602488B157A35E60248C1C21D488B"
        "3D6735E6024831D780E21F8D4A014889FB48D3E380F23F89D148D3EF09DF480FA4DF2048F7D70FB60D3735E602F6C101490F"
        "44F90FB7C0480FAF4720488B4F08488D14014839340174160FB7420A6683F8FF7598EB124883C4285B5F5E415EC34C89C1E8"
        "????????4C89364D85F6740B4C89F14889F2E8????????488D0DBA34E6024883C4285B5F5E415EE99C491000";

    constexpr std::string_view DamageProfile =
        "4156565755534883EC504489CB4489C54889CE440FB6B424A00000000F57C00F29442420C644243000488D7C24204889F9E8"
        "????????896C2428895C242C4488742430488B5C242048895C24384885DB7424488D2D????????4889E9E8????????488D54"
        "24384889D9E8????????4889E9E8????????0FB6471088442448488B47084889442440488D5424384889F1E8????????488B"
        "4C24204885C9740A488D542420E8????????904883C4505B5D5F5E415EC3";

    constexpr std::string_view DamageRecordProfile =
        "4157415641554154565755534883EC284989D44989CE488BA9880200004885ED74758B454885C00F8EF1000000498B0C244D"
        "8D7C2408418B54240831FF31F6EB1B6666666666662E0F1F84000000000048FFC64883C7184839F0747448394C3D0075ED39"
        "543D0875E783FEFF7462FFC839F00F858F010000418B44240C89443D0C410FB6442410498B8E8802000088443910E9F30100"
        "00B950000000E8????????4889C50F57C00F1100C64010000F114018C64028000F114030C6404000C7404800000000498986"
        "8802000031C0EB4E83F803754931F64889EF660F1F44000048FFC6488D5F18488B57184889F9E8????????0FB64728884710"
        "488B4720488947084863454848FFC84889DF4839C67CCF894548498BAE880200008B45488D4801894D484898488D3440488D"
        "0CF5000000004801E94C39E17409498B1424E8????????410FB64424108844F510498B442408488944F508498B0C244885C9"
        "0F84370100000FB6412883F804742E83F8030F851D010000480FBE81A10C00003881A00C00000F8600010000488B8CC1A80C"
        "00004885C90F84EF000000F68190100000020F84E2000000488B81A81000004885C00F84D2000000410FB656284C39F10F84"
        "B800000080FA040F85AF0000000FB6885510000089CA80CA10889055100000BA00C01F004123969810000081FA000007000F"
        "849100000080C930888855100000E98300000039F07E364801EF669048FFC64C8D6F18488B57184889F9E8????????0FB647"
        "28884710488B4720488947084863454848FFC84C89EF4839C67CCF894548498BB688020000486346488D4801894E48488D3C"
        "40488D0CFE4C39E17409498B1424E8????????410FB647088844FE10498B07488944FE08EB0C80FA03750780885510000040"
        "498B0C244885C974084C89E2E8????????49C70424000000004883C4285B5D5F5E415C415D415E415FC3";

    [[nodiscard]] bool MatchFocusedProfile(std::span<const std::uint8_t> bytes,
        std::string_view pattern) noexcept
    {
        if (bytes.size() != pattern.size() / 2 || pattern.size() % 2 != 0) return false;
        const auto hex = [](char value) noexcept -> unsigned
        { return value <= '9' ? static_cast<unsigned>(value - '0') : static_cast<unsigned>(value - 'A' + 10); };
        for (std::size_t i = 0; i < bytes.size(); ++i)
        {
            if (pattern[2 * i] == '?' && pattern[2 * i + 1] == '?') continue;
            if (bytes[i] != (hex(pattern[2 * i]) * 16u + hex(pattern[2 * i + 1]))) return false;
        }
        return true;
    }

    [[nodiscard]] std::optional<std::uint32_t> FocusedRelCall(
        std::span<const std::uint8_t> bytes, std::uint32_t rva, std::size_t offset) noexcept
    {
        if (offset > bytes.size() || bytes.size() - offset < 5u || bytes[offset] != 0xE8u ||
            offset > UINT32_MAX - rva) return std::nullopt;
        std::int32_t displacement{};
        std::memcpy(&displacement, bytes.data() + offset + 1, sizeof(displacement));
        const auto target = CEventGenerator::MethodTrace::RelativeAddress(
            static_cast<std::uintptr_t>(rva) + offset, 5, displacement);
        if (!target || *target > UINT32_MAX) return std::nullopt;
        return static_cast<std::uint32_t>(*target);
    }

    [[nodiscard]] std::uint32_t FocusedTerminal(const SemanticImage& snapshot,
        std::uint32_t rva) noexcept
    {
        const auto trace = CEventGenerator::MethodTrace::Resolve(rva,
            [&](std::uintptr_t a, void* out, std::size_t n) { return snapshot.Read(a, out, n); },
            [](std::uintptr_t, std::uintptr_t&) { return false; });
        if (trace.Reason != CEventGenerator::MethodTrace::Stop::Body || trace.Body > UINT32_MAX)
            return 0;
        hde64s d{};
        return DecodeSemantic(snapshot.Window(static_cast<std::uint32_t>(trace.Body), 16), d)
            ? static_cast<std::uint32_t>(trace.Body) : 0u;
    }

    [[nodiscard]] std::uint32_t FocusedCallCount(const SemanticAuditResult& result,
        std::uint32_t target) noexcept
    {
        const auto it = result.Calls.find(target);
        return it != result.Calls.end() ? it->second : 0u;
    }

    [[nodiscard]] bool FocusedComplete(const SemanticAuditResult& trace) noexcept
    {
        const auto& e = trace.Evidence;
        return !e.BudgetExceeded && !e.UnknownExits && !e.CrossEdges && e.Returns == 1u &&
            e.DirectCalls == e.ResolvedCalls;
    }

    [[nodiscard]] std::uint32_t FocusedFamilyMask(const CEventGenerator::EventLocatorDiagnostics& d) noexcept
    {
        const auto families = std::span(d.ConstructorFamilies).first(
            std::min<std::size_t>(d.ConstructorFamilyShown, d.ConstructorFamilies.size()));
        std::uint32_t mask{};
        std::uint32_t arguments{};
        std::array<std::uint32_t, 6> entities{};
        for (std::size_t i = 0; i < ReferenceGroups.size(); ++i)
        {
            const CEventGenerator::ConstructorFamilyEvidence* selected{};
            for (const auto& f : families)
            {
                if (f.ReferenceGroup != i || f.ReferenceTypeCount != ReferenceGroups[i].size() ||
                    f.MatchedTypes != f.ReferenceTypeCount || f.OtherReferenceTypes ||
                    !f.ArgumentsTerminalRva || !f.EntityTerminalRva) continue;
                if (selected != nullptr) { selected = nullptr; break; }
                selected = &f;
            }
            if (!selected || (arguments && arguments != selected->ArgumentsTerminalRva) ||
                std::ranges::contains(std::span(entities).first(i), selected->EntityTerminalRva)) continue;
            arguments = selected->ArgumentsTerminalRva;
            entities[i] = selected->EntityTerminalRva;
            mask |= 1u << i;
        }
        return mask;
    }

    [[nodiscard]] bool HasNoFocusedUnwindMetadata(ImageView image,
        std::uint32_t entry, std::size_t size) noexcept
    {
        if (!image.Base || !size || entry >= image.Size || size > image.Size - entry)
            return false;
        for (std::size_t offset = 0; offset < size; ++offset)
        {
            DWORD64 allocation{};
            if (RtlLookupFunctionEntry(reinterpret_cast<DWORD64>(image.Base + entry + offset),
                    &allocation, nullptr) != nullptr)
                return false;
        }
        return true;
    }

    [[nodiscard]] CEventGenerator::FocusedDependencyFailure ReadFocusedTailTarget(
        ImageView image, CEventGenerator::FocusedDependencyEvidence& evidence) noexcept
    {
        using enum CEventGenerator::FocusedDependencyFailure;
        const auto base = reinterpret_cast<std::uintptr_t>(image.Base);
        if (!ReadImageBytes(image, base + evidence.SlotRva, &evidence.Target,
                sizeof(evidence.Target), false)) return SlotUnreadable;
        const auto target = evidence.Target;
        const auto entry = base + evidence.EntryRva;
        const auto slot = base + evidence.SlotRva;
        if ((target >= entry && target - entry < evidence.Code.size()) ||
            (target >= slot && target - slot < sizeof(target))) return TailCycle;
        MEMORY_BASIC_INFORMATION page{};
        if (!target || VirtualQuery(reinterpret_cast<const void*>(target), &page, sizeof(page)) != sizeof(page))
            return TargetNotExecutableImage;
        evidence.TargetAllocation = reinterpret_cast<std::uintptr_t>(page.AllocationBase);
        evidence.TargetProtection = page.Protect;
        evidence.TargetMemoryType = page.Type;
        evidence.TargetMemoryState = page.State;
        if (page.State != MEM_COMMIT || page.Type != MEM_IMAGE || !page.AllocationBase ||
            (page.Protect & (PAGE_GUARD | PAGE_NOACCESS)) != 0u)
            return TargetNotExecutableImage;
        const auto protection = page.Protect & 0xFFu;
        if (protection != PAGE_EXECUTE && protection != PAGE_EXECUTE_READ &&
            protection != PAGE_EXECUTE_READWRITE && protection != PAGE_EXECUTE_WRITECOPY)
            return TargetNotExecutableImage;
        const auto region = reinterpret_cast<std::uintptr_t>(page.BaseAddress);
        if (target < region || target - region >= page.RegionSize) return TargetUnreadable;
        const auto length = std::min<std::size_t>(evidence.TargetPrefix.size(),
            page.RegionSize - (target - region));
        SIZE_T read{};
        if (!ReadProcessMemory(GetCurrentProcess(), reinterpret_cast<const void*>(target),
                evidence.TargetPrefix.data(), length, &read) || read != length)
            return TargetUnreadable;
        evidence.TargetBytesRead = static_cast<std::uint32_t>(length);
        std::uintptr_t confirmed{};
        if (!ReadImageBytes(image, slot, &confirmed, sizeof(confirmed), false)) return SlotUnreadable;
        if (confirmed != target) return SlotChanged;
        return None;
    }

    [[nodiscard]] CEventGenerator::FocusedDependencyFailure ReadFocusedLeaf(
        ImageView image, CEventGenerator::FocusedDependencyEvidence& evidence) noexcept
    {
        using namespace CEventGenerator;
        using enum FocusedDependencyFailure;
        if (!image.Base || !evidence.EntryRva || evidence.EntryRva >= image.Size ||
            ConditionalTail::CodeSize > image.Size - evidence.EntryRva ||
            evidence.EntryRva > UINT32_MAX - ConditionalTail::CodeSize)
            return InvalidEntry;
        evidence.EndRva = evidence.EntryRva + static_cast<std::uint32_t>(ConditionalTail::CodeSize);
        if (!HasNoFocusedUnwindMetadata(image, evidence.EntryRva, ConditionalTail::CodeSize))
            return MetadataConflict;
        const auto section = FindImageSection(image, evidence.EntryRva);
        if (!(section.Characteristics & IMAGE_SCN_MEM_EXECUTE) || section.End < evidence.EndRva ||
            !ReadImageBytes(image, reinterpret_cast<std::uintptr_t>(image.Base + evidence.EntryRva),
                evidence.Code.data(), evidence.Code.size(), true)) return UnreadableCode;
        if (!ConditionalTail::Matches(evidence.Code)) return TailShape;
        const auto slot = ConditionalTail::SlotRva(evidence.Code, evidence.EntryRva, image.Size);
        if (!slot) return SlotRange;
        evidence.Kind = FocusedDependencyKind::ConditionalTail;
        evidence.SlotRva = *slot;
        return ReadFocusedTailTarget(image, evidence);
    }

    [[nodiscard]] CEventGenerator::FocusedDependencyFailure RecheckFocusedLeaf(
        ImageView image, const CEventGenerator::FocusedDependencyEvidence& evidence) noexcept
    {
        using namespace CEventGenerator;
        using enum FocusedDependencyFailure;
        if (evidence.Kind != FocusedDependencyKind::ConditionalTail || evidence.Failure != None)
            return InvalidEntry;
        FocusedDependencyEvidence current{};
        current.EntryRva = evidence.EntryRva;
        if (const auto failure = ReadFocusedLeaf(image, current); failure != None) return failure;
        if (current.Code != evidence.Code || current.EndRva != evidence.EndRva ||
            current.SlotRva != evidence.SlotRva) return CodeChanged;
        if (current.Target != evidence.Target) return SlotChanged;
        if (current.TargetAllocation != evidence.TargetAllocation ||
            current.TargetProtection != evidence.TargetProtection ||
            current.TargetMemoryType != evidence.TargetMemoryType ||
            current.TargetMemoryState != evidence.TargetMemoryState ||
            current.TargetBytesRead != evidence.TargetBytesRead ||
            current.TargetPrefix != evidence.TargetPrefix) return TargetChanged;
        return None;
    }

    [[nodiscard]] std::uint32_t RecheckFocusedLeaves(ImageView image,
        CEventGenerator::EventLocatorDiagnostics& d) noexcept
    {
        using namespace CEventGenerator;
        std::uint32_t failures{};
        for (std::size_t i = 0; i < d.FocusedDependencies.size(); ++i)
        {
            auto& evidence = d.FocusedDependencies[i];
            if (evidence.Kind != FocusedDependencyKind::ConditionalTail) continue;
            evidence.RecheckFailure = RecheckFocusedLeaf(image, evidence);
            if (evidence.RecheckFailure != FocusedDependencyFailure::None) failures |= 1u << i;
        }
        return failures;
    }

    struct FocusedReverseSeed final
    {
        RuntimeFunctionView Frame{};
        std::uint32_t A{};
        std::uint32_t B{};
        bool Profile{};
        std::uint32_t Rank{};
    };

    [[nodiscard]] bool LocateFocusedProfiles(ImageView image, const SemanticImage& snapshot,
        std::span<const RuntimeFunctionView> entries,
        const std::unordered_set<std::uint32_t>& constructors,
        CEventGenerator::EventLocatorResult& result)
    {
        using namespace CEventGenerator;
        auto& d = result.Diagnostics;
        d.FocusedAttempted = true;
        d.FocusedFamilyMask = FocusedFamilyMask(d);
        constexpr std::array profiles{ReactionProfile, GroupProfile, GlobalProfile};
        constexpr std::array<std::array<std::size_t, 5>, 3> callsites{{
            {0x80, 0xBD, 0xE8, 0x125, 0x15C},
            {0x80, 0xBD, 0xE8, 0x125, 0x15C},
            {0x8F, 0xCF, 0xFD, 0x13F, 0x176}}};
        constexpr std::array<std::uint32_t, 3> fields{0x90, 0x110, 0xFB0};
        std::array<RuntimeFunctionView, 3> receivers{};
        if (!d.SemanticRuntimeTableValid || d.SemanticInvalidEntries || entries.empty())
            d.FocusedCoverageReasons |= 1u;
        if (d.SemanticSnapshotFailures || d.SemanticBudgetExceeded)
            d.FocusedCoverageReasons |= 2u;
        RuntimeFunctionView damageFrame{};
        for (const auto& frame : entries)
        {
            const bool damageSize = frame.Size() == DamageProfile.size() / 2u;
            const bool receiverSize = std::ranges::any_of(profiles, [&](auto profile)
            { return frame.Size() == profile.size() / 2u; });
            if (!damageSize && !receiverSize) continue;
            const auto bytes = snapshot.Window(frame.BeginRva, frame.Size());
            if (bytes.size() != frame.Size())
            {
                d.FocusedCoverageReasons |= 4u;
                ++d.FocusedUnreadableProfileFrames;
                continue;
            }
            if (damageSize && MatchFocusedProfile(bytes, DamageProfile))
            {
                ++d.FocusedDamageRawMatches;
                if (d.FocusedDamageRawMatches == 1u) damageFrame = frame;
            }
            for (std::size_t role = 0; role < profiles.size(); ++role)
            {
                if (!MatchFocusedProfile(bytes, profiles[role])) continue;
                ++d.FocusedReceiverMatches[role];
                if (d.FocusedReceiverMatches[role] == 1u)
                {
                    receivers[role] = frame;
                    d.FocusedReceivers[role] = frame.BeginRva;
                }
            }
        }
        d.FocusedCoverageLimited = d.FocusedCoverageReasons != 0;
        if (!std::ranges::all_of(d.FocusedReceiverMatches, [](auto n) { return n == 1u; }))
        { d.FocusedBlockers = 1u | (d.FocusedCoverageLimited ? 64u : 0u); return false; }

        bool receiverSemantics = true;
        std::uint32_t receiverBudget = 24000u;
        for (std::size_t role = 0; role < receivers.size(); ++role)
        {
            const auto frame = receivers[role];
            const auto bytes = snapshot.Window(frame.BeginRva, frame.Size());
            std::array<std::uint32_t, 5> targets{};
            for (std::size_t i = 0; i < targets.size(); ++i)
            {
                const auto raw = FocusedRelCall(bytes, frame.BeginRva, callsites[role][i]);
                if (!raw || !(targets[i] = FocusedTerminal(snapshot, *raw)))
                { d.FocusedBlockers = 2u; return false; }
            }
            if (targets[2] != targets[3] || targets[2] == targets[4] ||
                (role != 0 && (d.FocusedHelpers[0] != targets[4] || d.FocusedHelpers[1] != targets[2])))
            { d.FocusedBlockers = 2u; return false; }
            d.FocusedHelpers = {targets[4], targets[2]};
            d.FocusedCallers[role * 2] = targets[0];
            d.FocusedCallers[role * 2 + 1] = targets[1];
            for (const auto callee : std::span(targets).first(2))
            {
                const auto calleeFrame = ResolveRuntimeFunction(image, image.Base + callee);
                if (calleeFrame.BeginRva != callee) receiverSemantics = false;
            }
            const auto trace = TraceSemanticEndpoint(snapshot, frame, receiverBudget, constructors);
            receiverSemantics = receiverSemantics && FocusedComplete(trace) &&
                trace.OriginComparisons[role] >= 2u && !trace.ConflictingFields[role] &&
                trace.Fields[role] == fields[role] && trace.Evidence.ArgumentMask == 3u &&
                trace.Evidence.VirtualCounts == std::array<std::uint32_t, 3>{1, 2, 1} &&
                std::ranges::all_of(trace.Evidence.OriginVirtualCounts, [](auto n) { return n != 0; }) &&
                FocusedCallCount(trace, targets[4]) == 1u && FocusedCallCount(trace, targets[2]) == 2u;
        }
        if (!receiverSemantics) d.FocusedBlockers |= 4u;
        const auto helperA = d.FocusedHelpers[0];
        const auto helperB = d.FocusedHelpers[1];
        const auto helperBytesA = snapshot.Window(helperA, HelperAProfile.size() / 2);
        const auto helperBytesB = snapshot.Window(helperB, HelperBProfile.size() / 2);
        const auto helperFrameA = ResolveRuntimeFunction(image, image.Base + helperA);
        const auto helperFrameB = ResolveRuntimeFunction(image, image.Base + helperB);
        const auto sameCallee = [&](std::size_t offsetA, std::size_t offsetB) noexcept
        {
            const auto a = FocusedRelCall(helperBytesA, helperA, offsetA);
            const auto b = FocusedRelCall(helperBytesB, helperB, offsetB);
            if (!a || !b) return false;
            const auto ta = FocusedTerminal(snapshot, *a);
            return ta != 0 && ta == FocusedTerminal(snapshot, *b);
        };
        if (!MatchFocusedProfile(helperBytesA, HelperAProfile) ||
            !MatchFocusedProfile(helperBytesB, HelperBProfile) ||
            helperFrameA.BeginRva != helperA || helperFrameA.Size() != helperBytesA.size() ||
            helperFrameB.BeginRva != helperB || helperFrameB.Size() != helperBytesB.size() ||
            !sameCallee(0x16, 0x1F) || !sameCallee(0x9A, 0xC7))
            d.FocusedBlockers |= 2u;
        if (d.FocusedFamilyMask != 0x3Fu || d.ConstructorEvidenceTruncated)
            d.FocusedBlockers |= 8u;

        const auto frameAt = [&](std::uint32_t rva) noexcept -> RuntimeFunctionView
        {
            if (!rva || rva >= image.Size) return {};
            const auto frame = ResolveRuntimeFunction(image, image.Base + rva);
            return frame && frame.BeginRva == rva ? frame : RuntimeFunctionView{};
        };
        const auto addDependency = [&](std::size_t index, std::uint32_t rva, bool allowTail)
        {
            using enum FocusedDependencyFailure;
            auto& evidence = d.FocusedDependencies[index];
            evidence.EntryRva = rva;
            if (!rva || rva >= image.Size)
                evidence.Failure = InvalidEntry;
            else if (const auto frame = frameAt(rva); frame)
            {
                evidence.Kind = FocusedDependencyKind::RuntimeFrame;
                evidence.EndRva = frame.EndRva;
                if (frame.Size() > 65536u) evidence.Failure = InvalidFrame;
                else if (snapshot.Window(rva, frame.Size()).size() != frame.Size())
                    evidence.Failure = UnreadableCode;
            }
            else if (!allowTail)
                evidence.Failure = MissingMetadata;
            else
            {
                const auto bytes = snapshot.Window(rva, ConditionalTail::CodeSize);
                if (bytes.size() != ConditionalTail::CodeSize)
                    evidence.Failure = UnreadableCode;
                else if (std::ranges::any_of(entries, [&](const auto& frame)
                    { return frame.BeginRva < static_cast<std::uint64_t>(rva) + ConditionalTail::CodeSize &&
                        rva < frame.EndRva; }))
                    evidence.Failure = MetadataConflict;
                else
                {
                    evidence.Failure = ReadFocusedLeaf(image, evidence);
                    if (evidence.Failure == None && !std::ranges::equal(bytes, evidence.Code))
                        evidence.Failure = CodeChanged;
                }
            }
            return evidence.Failure == None;
        };
        const auto targetAt = [&](std::span<const std::uint8_t> bytes,
            std::uint32_t rva, std::size_t offset) noexcept -> std::uint32_t
        {
            const auto raw = FocusedRelCall(bytes, rva, offset);
            if (!raw || *raw >= image.Size) return 0u;
            const auto terminal = FocusedTerminal(snapshot, *raw);
            return terminal == *raw ? terminal : 0u;
        };
        const auto ripTarget = [](std::span<const std::uint8_t> bytes, std::uint32_t rva,
            std::size_t offset, std::size_t length, std::size_t displacementOffset) noexcept
            -> std::optional<std::uintptr_t>
        {
            if (offset > bytes.size() || length > bytes.size() - offset ||
                displacementOffset > length || length - displacementOffset < 4u ||
                offset > UINT32_MAX - rva) return std::nullopt;
            std::int32_t displacement{};
            std::memcpy(&displacement, bytes.data() + offset + displacementOffset, sizeof(displacement));
            return MethodTrace::RelativeAddress(static_cast<std::uintptr_t>(rva) + offset, length, displacement);
        };
        if (d.FocusedDamageRawMatches == 1u && damageFrame)
        {
            d.FocusedDamageEntry = damageFrame.BeginRva;
            const auto bytes = snapshot.Window(damageFrame.BeginRva, damageFrame.Size());
            std::uint32_t budget = 24000u;
            const auto trace = TraceSemanticEndpoint(snapshot, damageFrame, budget, constructors);
            const auto& e = trace.Evidence;
            d.FocusedDamageDirectMask = e.ArgumentMask;
            if (trace.FirstCallRva == damageFrame.BeginRva + 0x31u &&
                trace.FirstCallState[2].Origin == SemanticOrigin::Arg1 &&
                trace.FirstCallState[1] == SemanticValue{.Origin = SemanticOrigin::Stack, .Offset = -0x58})
                d.FocusedDamageForwardMask = 2u;
            constexpr std::array<std::size_t, 6> offsets{0x31, 0x5C, 0x69, 0x71, 0x8F, 0xA3};
            std::array<std::uint32_t, offsets.size()> callees{};
            for (std::size_t i = 0; i < offsets.size(); ++i)
                callees[i] = targetAt(bytes, damageFrame.BeginRva, offsets[i]);
            d.FocusedDamageCallTargets = callees;
            d.FocusedDamageRecord = callees[4];
            d.FocusedReferenceHelper = callees[2];
            const auto helperEnter = targetAt(helperBytesB, helperB, 0x1Fu);
            const auto helperReference = targetAt(helperBytesB, helperB, 0xDAu);
            const auto helperExitRva = ripTarget(helperBytesB, helperB, 0xEFu, 5u, 1u);
            const auto helperExit = helperExitRva && *helperExitRva < image.Size &&
                *helperExitRva <= UINT32_MAX && FocusedTerminal(snapshot, static_cast<std::uint32_t>(*helperExitRva)) == *helperExitRva
                ? static_cast<std::uint32_t>(*helperExitRva) : 0u;
            const auto lockAddress = ripTarget(bytes, damageFrame.BeginRva, 0x52u, 7u, 3u);
            const auto helperLockAddress = ripTarget(helperBytesB, helperB, 0x18u, 7u, 3u);
            const bool distinct = std::ranges::all_of(callees, [](auto rva) { return rva != 0; }) &&
                [&] { std::array<std::uint32_t, offsets.size()> sorted = callees; std::ranges::sort(sorted);
                    return std::ranges::adjacent_find(sorted) == sorted.end(); }();
            const bool wrapperComplete = FocusedComplete(trace) && e.DirectCalls == 6u &&
                trace.Calls.size() == 6u && distinct &&
                std::ranges::all_of(callees, [&](auto rva) { return FocusedCallCount(trace, rva) == 1u; }) &&
                d.FocusedDamageForwardMask == 2u && (e.ArgumentMask | d.FocusedDamageForwardMask) == 31u &&
                (e.WideArgumentMask & 1u) != 0u && (e.NarrowArgumentMask & 12u) == 12u &&
                !(e.WideArgumentMask & 12u) && !e.ScalarDereferenceMask && !e.HigherStackLoads;
            if (wrapperComplete) d.FocusedDamageEvidenceMask |= 1u;
            if (distinct && callees[0] == helperB && callees[5] == helperA &&
                callees[1] == helperEnter && callees[2] == helperReference && callees[3] == helperExit &&
                lockAddress && helperLockAddress && *lockAddress == *helperLockAddress &&
                *lockAddress < image.Size)
                d.FocusedDamageEvidenceMask |= 2u;
            const auto recordFrame = frameAt(callees[4]);
            const auto recordBytes = recordFrame
                ? snapshot.Window(recordFrame.BeginRva, recordFrame.Size()) : std::span<const std::uint8_t>{};
            if (recordFrame && recordFrame.BeginRva != damageFrame.BeginRva &&
                MatchFocusedProfile(recordBytes, DamageRecordProfile))
            {
                const auto recordTrace = TraceSemanticEndpoint(snapshot, recordFrame, budget, constructors);
                constexpr std::array<std::size_t, 4> referenceCalls{0xEE, 0x13E, 0x21E, 0x266};
                if (FocusedComplete(recordTrace) && recordTrace.Evidence.DirectCalls == 6u &&
                    FocusedCallCount(recordTrace, helperB) == 4u && FocusedCallCount(recordTrace, helperA) == 1u &&
                    std::ranges::all_of(referenceCalls, [&](auto offset)
                    { return targetAt(recordBytes, recordFrame.BeginRva, offset) == helperB; }) &&
                    targetAt(recordBytes, recordFrame.BeginRva, 0x296u) == helperA)
                    d.FocusedDamageEvidenceMask |= 4u;
            }
            for (std::size_t i = 0; i < callees.size(); ++i)
            {
                const bool allowTail = (i == 1u || i == 3u) &&
                    (d.FocusedDamageEvidenceMask & 3u) == 3u;
                if (!addDependency(i, callees[i], allowTail)) d.FocusedMissingDependencies |= 1u << i;
            }
            auto& enter = d.FocusedDependencies[1];
            auto& exit = d.FocusedDependencies[3];
            if (enter.Kind == FocusedDependencyKind::ConditionalTail &&
                exit.Kind == FocusedDependencyKind::ConditionalTail &&
                enter.Failure == FocusedDependencyFailure::None && exit.Failure == FocusedDependencyFailure::None)
            {
                const auto base = reinterpret_cast<std::uintptr_t>(image.Base);
                const auto targetsWrapper = [base](const auto& source, const auto& other) noexcept
                {
                    const auto start = base + other.EntryRva;
                    return source.Target >= start && source.Target - start < other.Code.size();
                };
                const auto lowSlot = std::min(enter.SlotRva, exit.SlotRva);
                const auto highSlot = std::max(enter.SlotRva, exit.SlotRva);
                if (static_cast<std::size_t>(highSlot) - lowSlot < sizeof(std::uintptr_t) ||
                    targetsWrapper(enter, exit) || targetsWrapper(exit, enter))
                {
                    enter.Failure = exit.Failure = FocusedDependencyFailure::PairConflict;
                    d.FocusedMissingDependencies |= 0xAu;
                }
            }
            if (!d.FocusedMissingDependencies) d.FocusedDamageEvidenceMask |= 8u;
            if (d.FocusedDamageEvidenceMask == 15u) d.FocusedDamageProfiles = 1u;
            SemanticEndpointEvidence evidence = e;
            evidence.Role = 3u;
            evidence.Score = SemanticScore(trace, 3u);
            d.FocusedDamage[0] = {.Endpoint = evidence, .HelperACalls = FocusedCallCount(trace, helperA),
                .HelperBCalls = FocusedCallCount(trace, helperB), .ProfileMatch = true};
            d.FocusedDamageShown = 1u;
        }
        if (d.FocusedDamageProfiles != 1u) d.FocusedBlockers |= 16u;
        if (d.FocusedCoverageLimited) d.FocusedBlockers |= 64u;
        if (d.FocusedBlockers && Configuration::LogEnabled())
        {
            std::vector<FocusedReverseSeed> reverse;
            std::vector<FocusedReverseSeed> single;
            std::unordered_map<std::uint32_t, std::uint32_t> aliases;
            constexpr std::uint64_t MaxBytes = 64u * 1024u * 1024u;
            constexpr std::size_t MaxAliases = 65536u;
            constexpr std::size_t MaxReverse = 4096u;
            std::uint64_t scanned{};
            for (const auto& frame : entries)
            {
                const auto bytes = snapshot.Window(frame.BeginRva, frame.Size());
                if (bytes.size() != frame.Size())
                {
                    if (!bytes.empty()) d.FocusedDiagnosticLimited = true;
                    continue;
                }
                if (bytes.size() > MaxBytes - scanned) { d.FocusedDiagnosticLimited = true; break; }
                scanned += bytes.size();
                ++d.FocusedReverseFrames;
                if (std::ranges::contains(d.FocusedReceivers, frame.BeginRva)) continue;
                std::uint32_t a{}, b{};
                for (std::size_t offset = 0; offset + 5 <= bytes.size(); ++offset)
                {
                    if (bytes[offset] != 0xE8u) continue;
                    const auto raw = FocusedRelCall(bytes, frame.BeginRva, offset);
                    if (!raw) continue;
                    auto target = *raw;
                    if (target != helperA && target != helperB)
                    {
                        const auto cached = aliases.find(target);
                        if (cached != aliases.end()) target = cached->second;
                        else
                        {
                            const auto code = snapshot.Window(target, 16);
                            if (code.size() < 2u) continue;
                            const auto prefix = code[0] == 0x41u ? std::size_t{1} : std::size_t{0};
                            const bool exchange = code.size() >= prefix + 4u &&
                                code[prefix] >= 0x50u && code[prefix] <= 0x57u &&
                                (code[prefix + 1] == 0x48u || code[prefix + 1] == 0x4Cu) &&
                                code[prefix + 2] == 0x8Du && (code[prefix + 3] & 0xC7u) == 5u;
                            if (code[0] != 0xE9u && code[0] != 0xEBu &&
                                !(code[0] == 0xFFu && code[1] == 0x25u) && !exchange) continue;
                            if (aliases.size() == MaxAliases)
                            { d.FocusedDiagnosticLimited = true; continue; }
                            const auto terminal = FocusedTerminal(snapshot, target);
                            aliases.emplace(target, terminal);
                            target = terminal;
                        }
                    }
                    if (target == helperA) ++a;
                    if (target == helperB) ++b;
                }
                if (!a && !b) continue;
                if (a && b) ++d.FocusedReverseBoth;
                else ++d.FocusedReverseSingle;
                const bool profile = MatchFocusedProfile(bytes, DamageProfile);
                if (a && b)
                {
                    if (reverse.size() >= MaxReverse) { d.FocusedDiagnosticLimited = true; continue; }
                    const auto rank = RankSemanticSeed(bytes.first(std::min(bytes.size(), std::size_t{4096})))[3];
                    reverse.push_back({.Frame = frame, .A = a, .B = b, .Profile = profile, .Rank = rank});
                }
                else if (bytes.size() <= 4096u)
                {
                    const auto rank = RankSemanticSeed(bytes)[3];
                    if (rank && single.size() < MaxReverse) single.push_back({.Frame = frame, .A = a, .B = b, .Profile = profile, .Rank = rank});
                }
            }
            std::ranges::sort(reverse, [](const auto& a, const auto& b)
            {
                const auto score = [](const auto& c)
                { return (c.Profile ? 10000u : 0u) + (c.A == 2u && c.B == 1u ? 80u : 0u) + c.Rank; };
                return score(a) != score(b) ? score(a) > score(b) : a.Frame.BeginRva < b.Frame.BeginRva;
            });
            std::ranges::sort(single, [](const auto& a, const auto& b)
            { return a.Rank != b.Rank ? a.Rank > b.Rank : a.Frame.BeginRva < b.Frame.BeginRva; });
            const auto singles = std::span(single).first(std::min(single.size(), std::size_t{128}));
            reverse.insert(reverse.end(), singles.begin(), singles.end());
            constexpr std::uint32_t ReverseLimit = 384u;
            std::uint32_t reverseBudget = 180000u;
            std::vector<FocusedDamageEvidence> damage;
            for (const auto& seed : reverse)
            {
                if (!reverseBudget || d.FocusedReverseAnalyzed >= ReverseLimit)
                {
                    if (seed.A && seed.B) d.FocusedDiagnosticLimited = true;
                    break;
                }
                if (seed.Frame.Size() > 65536u) { if (seed.A && seed.B) d.FocusedDiagnosticLimited = true; continue; }
                ++d.FocusedReverseAnalyzed;
                const auto trace = TraceSemanticEndpoint(snapshot, seed.Frame, reverseBudget, constructors);
                const auto a = FocusedCallCount(trace, helperA), b = FocusedCallCount(trace, helperB);
                if (trace.Evidence.BudgetExceeded && seed.A && seed.B) d.FocusedDiagnosticLimited = true;
                if (!a && !b) continue;
                auto e = trace.Evidence;
                e.Role = 3u;
                e.Score = SemanticScore(trace, 3u);
                damage.push_back({.Endpoint = e, .HelperACalls = a, .HelperBCalls = b, .ProfileMatch = seed.Profile});

            }
            std::ranges::sort(damage, [](const auto& a, const auto& b)
            {
                const auto score = [](const auto& c)
                {
                    const auto& e = c.Endpoint;
                    return (c.ProfileMatch ? 10000u : 0u) + (c.HelperACalls && c.HelperBCalls ? 500u : 0u) +
                        (c.HelperACalls == 2u && c.HelperBCalls == 1u ? 80u : 0u) +
                        ((e.WideArgumentMask & 3u) == 3u ? 150u : 0u) +
                        ((e.NarrowArgumentMask & 12u) == 12u ? 150u : 0u) +
                        ((e.ArgumentMask & 16u) != 0u ? 150u : 0u) + e.Score;
                };
                return score(a) != score(b) ? score(a) > score(b) : a.Endpoint.EntryRva < b.Endpoint.EntryRva;
            });
            for (const auto& candidate : damage)
            {
                if (d.FocusedDamageShown == d.FocusedDamage.size()) break;
                if (d.FocusedDamageShown && candidate.Endpoint.EntryRva == d.FocusedDamage[0].Endpoint.EntryRva) continue;
                d.FocusedDamage[d.FocusedDamageShown++] = candidate;
            }
        }
        const auto typeAnchors = FindAllExecutable(image, Layout[LayoutRole::EventType].Bytes, 2);
        if (typeAnchors.size() != 1 || !Contains(image, typeAnchors.front() + Layout[LayoutRole::EventType].Bytes.size(), 1) ||
            !ResolveRuntimeFunction(image, typeAnchors.front()) ||
            ByteAt(typeAnchors.front() + Layout[LayoutRole::EventType].Bytes.size()) != EventTypeSlot)
            d.FocusedBlockers |= 32u;
        if (d.FocusedBlockers) return false;

        d.FocusedLiveRecheckAttempted = true;
        const auto unchanged = [&](RuntimeFunctionView frame) noexcept
        {
            if (!frame || frame.EndRva > image.Size || frame.Size() > 65536u) return false;
            const auto bytes = snapshot.Window(frame.BeginRva, frame.Size());
            const auto live = frameAt(frame.BeginRva);
            if (!live || live.EndRva != frame.EndRva || bytes.size() != frame.Size()) return false;
            std::array<std::uint8_t, 512> current{};
            for (std::size_t offset = 0; offset < bytes.size();)
            {
                const auto length = std::min(current.size(), bytes.size() - offset);
                if (!ReadImageBytes(image, reinterpret_cast<std::uintptr_t>(image.Base + frame.BeginRva) + offset,
                        current.data(), length, true) ||
                    !std::ranges::equal(bytes.subspan(offset, length), std::span(current).first(length))) return false;
                offset += length;
            }
            return true;
        };
        const auto unchangedDependency = [&](const FocusedDependencyEvidence& evidence) noexcept
        {
            if (evidence.Failure != FocusedDependencyFailure::None) return false;
            if (evidence.Kind == FocusedDependencyKind::ConditionalTail)
                return evidence.RecheckFailure == FocusedDependencyFailure::None;
            return evidence.Kind == FocusedDependencyKind::RuntimeFrame &&
                unchanged(RuntimeFunctionView{.BeginRva = evidence.EntryRva, .EndRva = evidence.EndRva});
        };
        d.FocusedLeafLiveFailureMask = RecheckFocusedLeaves(image, d);
        if (!std::ranges::all_of(receivers, unchanged) || !unchanged(damageFrame) ||
            !unchanged(helperFrameA) || !unchanged(helperFrameB) ||
            d.FocusedLeafLiveFailureMask || !std::ranges::all_of(d.FocusedDependencies, unchangedDependency) ||
            std::ranges::contains(d.FocusedReceivers, damageFrame.BeginRva))
        { d.FocusedBlockers |= 128u; return false; }
        d.FocusedLiveRecheckPassed = true;
        const std::array required{receivers[0], receivers[1], receivers[2], damageFrame};
        for (std::size_t i = 0; i < required.size(); ++i)
            std::ranges::copy(snapshot.Window(required[i].BeginRva, d.FocusedTargetPrefixes[i].size()),
                d.FocusedTargetPrefixes[i].begin());
        for (std::size_t i = 0; i < receivers.size(); ++i)
            result.Targets.Functions[i] = const_cast<std::byte*>(image.Base + receivers[i].BeginRva);
        result.Targets.DamageFunction = const_cast<std::byte*>(image.Base + damageFrame.BeginRva);
        result.Targets.DamageProcessFunction = nullptr;
        result.Targets.EventIdVFuncOffset = 0x48u;
        result.Targets.EventArgumentsVFuncOffset = 0x60u;
        result.Targets.EventEntityVFuncOffset = 0xF8u;
        d.EventTypeVFuncOffset = 0x48u;
        d.EventTypeAnchorCount = 1u;
        d.PedMatchCount = 2u;
        d.GlobalMatchCount = 1u;
        d.DamageMatchCount = 1u;
        d.FocusedAdmitted = true;
        d.Failure = LocatorFailure::None;
        result.State = Status::Ready;
        return true;
    }

    void RecordSemanticEndpoints(ImageView image, CEventGenerator::EventLocatorResult& result,
        const std::unordered_set<std::uint32_t>& constructors,
        const std::unordered_set<std::uint32_t>& constructorCallers,
        std::span<const EnhancedReceiverCandidate> pedCandidates = {},
        std::span<const EnhancedReceiverCandidate> globalCandidates = {}) noexcept
    try
    {
        using namespace CEventGenerator;
        auto& d = result.Diagnostics;
        const bool logging = Configuration::LogEnabled();
        if (!logging && result.Targets.Edition != GameEdition::Enhanced) return;
        d.SemanticAuditAttempted = true;
        const auto snapshot = CaptureSemanticImage(image, d);
        if (snapshot.Ranges.empty())
        {
            if (result.Targets.Edition == GameEdition::Enhanced)
            {
                d.FocusedAttempted = true;
                d.FocusedCoverageLimited = true;
                d.FocusedCoverageReasons = 2u;
                d.FocusedBlockers = 64u;
            }
            return;
        }
        std::array<std::vector<SemanticSeed>, 4> seeds;
        if (result.Targets.Edition == GameEdition::Legacy && result.State == Status::Ready)
        {
            const std::array<void*, 4> targets{result.Targets.Functions[0], result.Targets.Functions[1],
                result.Targets.Functions[2], result.Targets.DamageFunction};
            for (std::size_t role = 0; role < targets.size(); ++role)
            {
                const auto frame = ResolveRuntimeFunction(image, static_cast<const std::byte*>(targets[role]));
                if (frame) seeds[role].push_back({.Frame = frame, .Score = 1u});
            }
        }
        else
        {
            auto entries = SemanticRuntimeEntries(image, d);
            if (LocateFocusedProfiles(image, snapshot, entries, constructors, result) || !logging) return;
            constexpr std::uint64_t MaxSeedBytes = 64u * 1024u * 1024u;
            std::uint64_t seedBytes{};
            for (const auto& frame : entries)
            {
                if (frame.Size() > 4096u)
                { ++d.SemanticOversizeEntries; continue; }
                const auto bytes = snapshot.Window(frame.BeginRva, frame.Size());
                if (bytes.size() != frame.Size() || bytes.size() < 24u) continue;
                if (bytes.size() > MaxSeedBytes - seedBytes)
                { d.SemanticBudgetExceeded = true; break; }
                seedBytes += bytes.size();
                auto scores = RankSemanticSeed(bytes);
                if (constructorCallers.contains(frame.BeginRva))
                    for (auto& score : scores) if (score) score += 10u;
                for (std::size_t role = 0; role < scores.size(); ++role)
                    if (scores[role]) seeds[role].push_back({.Frame = frame, .Score = scores[role]});
            }
            const auto addCandidates = [&](std::span<const EnhancedReceiverCandidate> source,
                std::size_t role)
            {
                for (const auto& candidate : source.first(std::min(source.size(), std::size_t{4096})))
                {
                    const auto frame = ResolveRuntimeFunction(image, candidate.Entry);
                    if (!frame) continue;
                    seeds[role].push_back({.Frame = frame, .Score = 80u});
                    if (role == 0u) seeds[1].push_back({.Frame = frame, .Score = 80u});
                }
            };
            addCandidates(pedCandidates, 0u);
            addCandidates(globalCandidates, 2u);
            for (const auto rva : constructorCallers)
            {
                if (rva >= image.Size) continue;
                const auto frame = ResolveRuntimeFunction(image, image.Base + rva);
                if (frame) for (auto& role : seeds) role.push_back({.Frame = frame, .Score = 30u});
            }
        }
        std::array<std::vector<SemanticAuditResult>, 4> ranked;
        std::unordered_map<std::uint32_t, SemanticAuditResult> cache;
        constexpr std::size_t MaxPerRole = 512;
        constexpr std::uint32_t RoleBudget = 160000u;
        for (std::size_t role = 0; role < seeds.size(); ++role)
        {
            auto& candidates = seeds[role];
            auto& rows = ranked[role];
            auto& rowCount = d.SemanticCandidates[role];
            d.SemanticSeeds[role] = static_cast<std::uint32_t>(candidates.size());
            std::ranges::sort(candidates, [](const auto& a, const auto& b)
            { return a.Score != b.Score ? a.Score > b.Score : a.Frame.BeginRva < b.Frame.BeginRva; });
            auto remaining = RoleBudget;
            std::unordered_set<std::uint32_t> seen;
            for (const auto& seed : candidates)
            {
                if (!seen.insert(seed.Frame.BeginRva).second) continue;
                if (d.SemanticAnalyzed[role] >= MaxPerRole || !remaining)
                { d.SemanticBudgetExceeded = true; break; }
                const auto [it, inserted] = cache.try_emplace(seed.Frame.BeginRva);
                if (inserted) it->second = TraceSemanticEndpoint(snapshot, seed.Frame, remaining, constructors);
                SemanticAuditResult trace = it->second;
                if (trace.Evidence.BudgetExceeded)
                {
                    d.SemanticBudgetExceeded = true;
                    cache.erase(it);
                }
                ++d.SemanticAnalyzed[role];
                const auto score = SemanticScore(trace, static_cast<unsigned>(role));
                if (!score && result.Targets.Edition != GameEdition::Legacy) continue;
                auto& e = trace.Evidence;
                e.Role = static_cast<std::uint32_t>(role);
                e.Score = score;
                if (role < 3u)
                {
                    e.ComparisonCount = trace.Comparisons[role];
                    e.ReceiverComparisons = trace.OriginComparisons[role];
                    e.ComparisonField = trace.ConflictingFields[role] ? 0u : trace.Fields[role];
                }
                rows.push_back(std::move(trace));
            }
            d.SemanticInstructionCount += RoleBudget - remaining;
            rowCount = static_cast<std::uint32_t>(rows.size());
            std::ranges::sort(rows, [](const auto& a, const auto& b)
            {
                const auto& l = a.Evidence;
                const auto& r = b.Evidence;
                if (l.Score != r.Score) return l.Score > r.Score;
                if (l.UnknownExits != r.UnknownExits) return l.UnknownExits < r.UnknownExits;
                return l.EntryRva < r.EntryRva;
            });
            constexpr std::size_t PairLimit = 24;
            if (rows.size() > PairLimit) rows.resize(PairLimit);
            for (const auto& row : std::span(rows).first(std::min(rows.size(), std::size_t{8})))
                d.SemanticEndpoints[d.SemanticShown++] = row.Evidence;
        }
        RecordSemanticHelperPairs(ranked, d);
    }
    catch (...)
    {
        result.Diagnostics.SemanticAuditFailed = true;
    }

    [[nodiscard]] std::optional<Signature> DescribeEntries(ImageView image, LayoutRole role,
        std::span<const std::byte* const> entries)
    {
        constexpr std::size_t Window = 48, Prologue = 16, Reach = 0x200, Attempts = 24;
        std::size_t attempts = 0, offset = 0;
        const auto first = ResolveRuntimeFunction(image, entries.front());
        if (!first || image.Base + first.BeginRva != entries.front()) return std::nullopt;
        std::vector<std::pair<std::size_t, hde64s>> code;
        while (offset < Reach && offset < first.Size())
        {
            std::array<std::uint8_t, 16> bytes{};
            if (!ReadImageBytes(image, reinterpret_cast<std::uintptr_t>(entries.front()) + offset,
                    bytes.data(), bytes.size(), true)) break;
            hde64s instruction{};
            const auto length = hde64_disasm(bytes.data(), &instruction);
            if (!length || (instruction.flags & F_ERROR)) break;
            code.emplace_back(offset, instruction);
            offset += length;
        }
        for (std::size_t begin = 1; begin < code.size() && attempts < Attempts; ++begin)
        {
            const auto start = code[begin].first;
            if (start < Prologue) continue;
            Signature signature;
            signature.Entry = static_cast<std::uint32_t>(start);
            for (auto next = begin; next < code.size(); ++next)
            {
                const auto& [at, instruction] = code[next];
                if (at + instruction.len - start > Window) break;
                std::array<std::uint8_t, 16> bytes{};
                if (!ReadImageBytes(image, reinterpret_cast<std::uintptr_t>(entries.front()) + at,
                        bytes.data(), instruction.len, true)) break;
                std::size_t operand = instruction.len;
                if (instruction.flags & F_IMM32) operand -= 4;
                else if (instruction.flags & F_IMM8) operand -= 1;
                else if (instruction.flags & F_IMM16) operand -= 2;
                else if (instruction.flags & F_IMM64) operand -= 8;
                const auto displacement = (instruction.flags & F_DISP32) && operand >= 4 ? operand - 4 : operand;
                for (std::size_t i = 0; i < instruction.len; ++i)
                    signature.Bytes.push_back(i >= displacement && (i < operand || (instruction.flags & F_IMM32))
                        ? PatternByte{-1} : static_cast<PatternByte>(bytes[i]));
            }
            for (const auto* entry : entries.subspan(1))
            {
                std::vector<std::uint8_t> other(signature.Bytes.size());
                if (other.empty() || !ReadImageBytes(image, reinterpret_cast<std::uintptr_t>(entry) + start,
                        other.data(), other.size(), true)) return std::nullopt;
                for (std::size_t i = 0; i < other.size(); ++i)
                    if (signature.Bytes[i] >= 0 && signature.Bytes[i] != other[i]) signature.Bytes[i] = -1;
            }
            while (!signature.Bytes.empty() && signature.Bytes.back() < 0) signature.Bytes.pop_back();
            if (signature.Bytes.empty() || signature.Bytes.front() < 0 ||
                std::ranges::count_if(signature.Bytes, [](PatternByte value) { return value >= 0; }) < 12) continue;
            ++attempts;
            CheckScanAuthority();
            if (SignatureUsable(image, GameEdition::Enhanced, role, signature)) return signature;
        }
        return std::nullopt;
    }

    void DeriveEnhancedLayout(ImageView image, const CEventGenerator::EventLocatorResult& located)
    {
        const EventLayout previous = Layout;
        const auto& targets = located.Targets;
        const auto entry = [](const void* target) { return static_cast<const std::byte*>(target); };
        const std::array ped{entry(targets.Functions[0]), entry(targets.Functions[1])};
        const std::array global{entry(targets.Functions[2])};
        const std::array damage{entry(targets.DamageFunction)};
        const auto same = [&]
        {
            const auto direct = std::make_unique<CEventGenerator::EventLocatorResult>();
            direct->Targets = targets;
            if (!TryLocateEnhancedFiveMReceivers(image, *direct)) return false;
            return std::ranges::is_permutation(direct->Targets.Functions, targets.Functions) &&
                direct->Targets.DamageFunction == targets.DamageFunction;
        };
        const auto describe = [&](LayoutRole role, std::span<const std::byte* const> entries)
        {
            const auto matches = FindAllExecutable(image, Layout[role].Bytes, entries.size() + 1);
            if (matches.size() == entries.size() && std::ranges::all_of(matches, [&](const std::byte* match)
                { return std::ranges::contains(entries, ResolveFiveMReceiverEntry(image, match, Layout[role].Entry, Layout[role].Bytes.size())); }))
                return true;
            auto signature = DescribeEntries(image, role, entries);
            if (!signature) return false;
            Layout[role] = std::move(*signature);
            return true;
        };
        if (!describe(LayoutRole::Ped, ped) || !describe(LayoutRole::Global, global) ||
            !describe(LayoutRole::Damage, damage) || !same()) Layout = previous;
    }

    void LocateEnhanced(
        ImageView image,
        CEventGenerator::EventLocatorResult& result,
        bool selectLayout)
    {
        using namespace CEventGenerator;

        CheckScanAuthority();
        RecordEnhancedPeFingerprint(image, result.Diagnostics);

        if (TryLocateEnhancedFiveMReceivers(image, result))
        {
            return;
        }
        if (selectLayout && Layout != Configuration::ConfiguredLayout())
        {
            Layout = Configuration::ConfiguredLayout();
            static_cast<void>(SelectLayout(image, GameEdition::Enhanced));
            if (TryLocateEnhancedFiveMReceivers(image, result)) return;
        }

        {
            const auto& d = result.Diagnostics;
            std::array<char, 160> detail{};
            static_cast<void>(std::snprintf(detail.data(), detail.size(),
                " Direct matches: PedEvent=%u/2, GlobalEvent=%u/1, DamageEvent=%u/1, EventType=%u/1, stage=%u.",
                d.FiveMPedSignatureCount, d.FiveMGlobalSignatureCount, d.FiveMDamageSignatureCount,
                d.EventTypeAnchorCount, d.FiveMReceiverPathStatus));
            Configuration::ReportFallbackStarted(detail.data());
        }
        result.UsedFallback = true;
        const bool logging = Configuration::LogEnabled();
        if (logging) RecordEnhancedSplitSignatures(image, result.Diagnostics);
        std::vector<ConstructorEvidence> constructorCandidates;
        std::unordered_set<std::uint32_t> constructors, constructorCallers;
        CheckScanAuthority();
        RecordConstructorEvidence(image, result.Diagnostics, constructorCandidates);
        CheckScanAuthority();
        RecordConstructorCallerEvidence(image, result.Diagnostics, constructorCandidates, constructors, constructorCallers);
        constexpr std::size_t SearchLimit = 4096;
        const auto directPedMatches = FindEnhancedReceivers(
            image, false, SearchLimit, false);
        const auto directGlobalMatches = FindEnhancedReceivers(
            image, true, SearchLimit, false);
        const bool directComplete =
            directPedMatches.size() <= SearchLimit &&
            directGlobalMatches.size() <= SearchLimit;
        const auto directCorrelation = CorrelateEnhancedReceivers(
            directPedMatches, directGlobalMatches, directComplete);
        const bool usePointerFallback = directCorrelation.UniqueGroups != 1;
        const auto pedMatches = usePointerFallback
            ? FindEnhancedReceivers(image, false, SearchLimit, true)
            : directPedMatches;
        const auto globalMatches = usePointerFallback
            ? FindEnhancedReceivers(image, true, SearchLimit, true)
            : directGlobalMatches;
        const bool selectedComplete =
            pedMatches.size() <= SearchLimit &&
            globalMatches.size() <= SearchLimit;
        const auto correlation = usePointerFallback
            ? CorrelateEnhancedReceivers(pedMatches, globalMatches,
                selectedComplete)
            : directCorrelation;
        CheckScanAuthority();
        RecordSemanticEndpoints(image, result, constructors, constructorCallers, pedMatches, globalMatches);
        CheckScanAuthority();
        if (result.State == Status::Ready) return;
        if (!Configuration::LogEnabled())
        {
            result.Diagnostics.Failure = LocatorFailure::EnhancedDispatchUnresolved;
            return;
        }
        RecordEnhancedOutgoingAbi(
            image, pedMatches, 1u, result.Diagnostics);
        RecordEnhancedOutgoingAbi(
            image, globalMatches, 2u, result.Diagnostics);
        const auto& hybridCorrelation = correlation;
        RecordEnhancedInboundCallEvidence(
            image, hybridCorrelation, result.Diagnostics);
        result.Diagnostics.EnhancedHybridCorrelationGroupCount =
            hybridCorrelation.UniqueGroups;
        if (hybridCorrelation.UniqueGroups == 1u)
        {
            for (std::size_t index = 0;
                 index < hybridCorrelation.Entries.size(); ++index)
            {
                result.Diagnostics.EnhancedHybridSelectedEntries[index] =
                    static_cast<std::uint32_t>(
                        hybridCorrelation.Entries[index] - image.Base);
            }
            result.Diagnostics.EnhancedHybridSelectedCalleeRva =
                static_cast<std::uint32_t>(hybridCorrelation.Callee - image.Base);
        }
        result.Diagnostics.EnhancedReceiverScanLimit =
            static_cast<std::uint32_t>(SearchLimit);
        result.Diagnostics.EnhancedDirectPedCount =
            static_cast<std::uint32_t>(directPedMatches.size());
        result.Diagnostics.EnhancedDirectGlobalCount =
            static_cast<std::uint32_t>(directGlobalMatches.size());
        result.Diagnostics.EnhancedSelectedPedTruncated =
            pedMatches.size() > SearchLimit ? 1u : 0u;
        result.Diagnostics.EnhancedSelectedGlobalTruncated =
            globalMatches.size() > SearchLimit ? 1u : 0u;
        result.Diagnostics.EnhancedUsedPointerFallback =
            usePointerFallback ? 1u : 0u;
        result.Diagnostics.EnhancedCorrelationGroupCount =
            correlation.UniqueGroups;
        const auto damageMatches = FindAllExecutable(image, Layout[LayoutRole::Damage].Bytes, 2);
        RecordEnhancedReceiverEvidence(
            image, pedMatches, globalMatches, usePointerFallback,
            result.Diagnostics);
        if (correlation.UniqueGroups == 1)
        {
            for (std::size_t index = 0; index < correlation.Entries.size(); ++index)
            {
                const std::byte* entry = correlation.Entries[index];
                const auto function = ResolveRuntimeFunction(image, entry);
                if (!function || result.Diagnostics.EnhancedCandidateDiagnosticCount >=
                    result.Diagnostics.EnhancedCandidates.size())
                {
                    continue;
                }
                auto& diagnostic = result.Diagnostics.EnhancedCandidates[
                    result.Diagnostics.EnhancedCandidateDiagnosticCount++];
                diagnostic.Rva = function.BeginRva;
                diagnostic.Size = function.Size();
                diagnostic.Relations = (index == 2 ? 2u : 1u) | 0x200u |
                    (usePointerFallback ? 0x100u : 0u);
            }
        }
        result.Diagnostics.PedMatchCount =
            static_cast<std::uint32_t>(pedMatches.size());
        result.Diagnostics.GlobalMatchCount =
            static_cast<std::uint32_t>(globalMatches.size());
        result.Diagnostics.DamageMatchCount =
            static_cast<std::uint32_t>(damageMatches.size());

        const auto shvdnConstructors = FindAllExecutable(
            image, ShvdnSwitch2NmVtablePattern, 8);
        const auto shvdnGetters = FindAllExecutable(
            image, ShvdnEventTypeGetterPattern, 8);
        result.Diagnostics.ShvdnConstructorPatternCount =
            static_cast<std::uint32_t>(shvdnConstructors.size());
        result.Diagnostics.ShvdnGetterPatternCount =
            static_cast<std::uint32_t>(shvdnGetters.size());
        const ImageView readonlyData = FindReadOnlyDataSection(image);
        result.Diagnostics.EnhancedRttiReadOnlySectionFound =
            readonlyData.Base != nullptr ? 1u : 0u;
        if (readonlyData.Base != nullptr)
        {
            const auto classNames = FindAll(
                readonlyData, EnhancedRttiCEventClassPattern, 32);
            const auto structNames = FindAll(
                readonlyData, EnhancedRttiCEventStructPattern, 32);
            result.Diagnostics.EnhancedRttiClassNameMatches =
                static_cast<std::uint32_t>(classNames.size());
            result.Diagnostics.EnhancedRttiStructNameMatches =
                static_cast<std::uint32_t>(structNames.size());
            std::size_t sampleIndex{};
            for (const auto* name : classNames)
            {
                if (sampleIndex >=
                    result.Diagnostics.EnhancedRttiNameSampleRvas.size())
                {
                    break;
                }
                result.Diagnostics.EnhancedRttiNameSampleRvas[
                    sampleIndex++] = static_cast<std::uint32_t>(
                        name - image.Base);
            }
            for (const auto* name : structNames)
            {
                if (sampleIndex >=
                    result.Diagnostics.EnhancedRttiNameSampleRvas.size())
                {
                    break;
                }
                result.Diagnostics.EnhancedRttiNameSampleRvas[
                    sampleIndex++] = static_cast<std::uint32_t>(
                        name - image.Base);
            }
        }
        if (shvdnConstructors.size() == 1)
        {
            const auto* instruction = shvdnConstructors.front();
            const std::int64_t instructionRva = instruction - image.Base;
            const std::int64_t vtableRva = instructionRva + 7 +
                ReadInt32(instruction + 3);
            if (vtableRva > 0 &&
                static_cast<std::uint64_t>(vtableRva) < image.Size)
            {
                result.Diagnostics.ShvdnConstructorVtableRva =
                    static_cast<std::uint32_t>(vtableRva);
            }
        }
        if (shvdnGetters.size() == 1)
        {
            const auto getterOffset =
                static_cast<std::uint32_t>(ByteAt(shvdnGetters.front() + 12));
            if (getterOffset != 0 && getterOffset <= 0x800 &&
                getterOffset % sizeof(void*) == 0)
            {
                result.Diagnostics.ShvdnGetterVFuncOffset = getterOffset;
            }
        }

        const auto countAnchors = FindAllExecutable(image, EnhancedCEventCountPattern, 4);
        result.Diagnostics.CEventCountAnchorCount =
            static_cast<std::uint32_t>(countAnchors.size());
        if (countAnchors.size() != 1)
        {
            result.Diagnostics.Failure = LocatorFailure::EnhancedCEventCountAnchor;
            return;
        }

        const RuntimeFunctionView countFunction =
            ResolveRuntimeFunction(image, countAnchors.front());
        if (!countFunction)
        {
            result.Diagnostics.Failure = LocatorFailure::EnhancedStructureInvalid;
            return;
        }
        result.Diagnostics.CEventCountFunctionRva = countFunction.BeginRva;
        result.Diagnostics.CEventCountFunctionSize = countFunction.Size();

        const auto stackAnchors = FindAll(
            {.Base = image.Base + countFunction.BeginRva, .Size = countFunction.Size()},
            EnhancedCEventStackPattern,
            4);
        result.Diagnostics.CEventStackAnchorCount =
            static_cast<std::uint32_t>(stackAnchors.size());
        if (stackAnchors.size() != 1)
        {
            result.Diagnostics.Failure = LocatorFailure::EnhancedCEventStackAnchor;
            return;
        }
        result.Diagnostics.CEventStackFunctionMatchCount = 1;
        result.Diagnostics.CEventStackAnchorRva = static_cast<std::uint32_t>(
            stackAnchors.front() - image.Base);

        const auto typeAnchors = FindAllExecutable(image, Layout[LayoutRole::EventType].Bytes, 4);
        result.Diagnostics.EventTypeAnchorCount =
            static_cast<std::uint32_t>(typeAnchors.size());
        if (typeAnchors.size() != 1)
        {
            result.Diagnostics.Failure = LocatorFailure::EnhancedEventTypeAnchor;
            return;
        }

        const auto typeLength = Layout[LayoutRole::EventType].Bytes.size();
        const RuntimeFunctionView typeFunction =
            ResolveRuntimeFunction(image, typeAnchors.front());
        if (!typeFunction ||
            !Contains(image, countAnchors.front() + 2, sizeof(std::int32_t)) ||
            !Contains(image, stackAnchors.front() + 4, sizeof(std::int32_t)) ||
            !Contains(image, typeAnchors.front() + typeLength, sizeof(std::uint8_t)))
        {
            result.Diagnostics.Failure = LocatorFailure::EnhancedStructureInvalid;
            return;
        }

        const auto typeLikeCalls = FindAll(
            {.Base = image.Base + typeFunction.BeginRva, .Size = typeFunction.Size()},
            EnhancedTypeLikeCallPattern, 4);
        result.Diagnostics.EnhancedTypeLikeCallPatternCount =
            static_cast<std::uint32_t>(typeLikeCalls.size());
        if (typeLikeCalls.size() == 1)
        {
            const auto* call = typeLikeCalls.front();
            const auto slot = static_cast<std::uint32_t>(ByteAt(call + 8));
            if (slot != 0 && slot % sizeof(void*) == 0)
            {
                result.Diagnostics.EnhancedTypeLikeSlotOffset = slot;
                result.Diagnostics.EnhancedTypeLikeCallsiteRva =
                    static_cast<std::uint32_t>(call + 6 - image.Base);
            }
        }

        result.Diagnostics.EventTypeFunctionRva = typeFunction.BeginRva;
        result.Diagnostics.EventTypeFunctionSize = typeFunction.Size();
        const std::int32_t countOffset = ReadInt32(countAnchors.front() + 2);
        const std::int32_t stackOffset = ReadInt32(stackAnchors.front() + 4);
        const std::uint32_t typeOffset =
            std::to_integer<std::uint8_t>(typeAnchors.front()[typeLength]);
        if (countOffset <= 0 || stackOffset <= 0 ||
            countOffset > 0x10000 || stackOffset > 0x10000 ||
            typeOffset == 0 || typeOffset > 0x800 ||
            typeOffset % sizeof(void*) != 0)
        {
            result.Diagnostics.Failure = LocatorFailure::EnhancedStructureInvalid;
            return;
        }

        result.Diagnostics.CEventCountOffset =
            static_cast<std::uint32_t>(countOffset);
        result.Diagnostics.CEventStackOffset =
            static_cast<std::uint32_t>(stackOffset);
        result.Diagnostics.EventTypeVFuncOffset = typeOffset;
        result.Diagnostics.EnhancedSecondarySlotOffset = typeOffset;
        const auto* secondaryCall = typeAnchors.front() + typeLength - 2;
        if (typeLikeCalls.size() == 1 &&
            result.Diagnostics.EnhancedTypeLikeSlotOffset != 0 &&
            typeLikeCalls.front() < secondaryCall &&
            Contains(image, typeAnchors.front() + typeLength + 1, 5))
        {
            const auto* compare = typeAnchors.front() + typeLength + 1;
            result.Diagnostics.EnhancedTypeLikeSavedReturnBranch =
                ByteAt(compare) == 0x41 && ByteAt(compare + 1) == 0x83 &&
                ByteAt(compare + 2) == 0xFE && ByteAt(compare + 3) == 0x04 &&
                ByteAt(compare + 4) == 0x75 ? 1u : 0u;
        }
        result.Diagnostics.ShvdnGetterSlotAgrees =
            result.Diagnostics.ShvdnGetterVFuncOffset != 0 &&
            result.Diagnostics.ShvdnGetterVFuncOffset == typeOffset ? 1u : 0u;
        const auto vtableRva =
            result.Diagnostics.ShvdnConstructorVtableRva;
        if (vtableRva != 0 &&
            static_cast<std::size_t>(vtableRva) + typeOffset <= image.Size &&
            sizeof(std::uintptr_t) <= image.Size -
                (static_cast<std::size_t>(vtableRva) + typeOffset))
        {
            std::uintptr_t target{};
            SIZE_T bytesRead{};
            const BOOL readable = ReadProcessMemory(GetCurrentProcess(),
                image.Base + vtableRva + typeOffset, &target,
                sizeof(target), &bytesRead);
            const auto imageBase =
                reinterpret_cast<std::uintptr_t>(image.Base);
            if (readable != FALSE && bytesRead == sizeof(target) &&
                target >= imageBase && target - imageBase < image.Size)
            {
                result.Diagnostics.ShvdnConstructorTypeTargetRva =
                    static_cast<std::uint32_t>(target - imageBase);
            }
        }

        RecordEnhancedAnchorCallEvidence(image,
            countFunction.BeginRva, typeFunction.BeginRva,
            result.Diagnostics);
        RecordEnhancedSelectedPathEvidence(image, correlation,
            pedMatches, globalMatches, result.Diagnostics);
        RecordEnhancedCallEvidence(image, correlation,
            countFunction.BeginRva, typeFunction.BeginRva,
            result.Diagnostics);
        RecordEnhancedVirtualCallEvidence(image, correlation,
            result.Diagnostics, result.Diagnostics);
        RecordEnhancedControlFlowEvidence(image, result.Diagnostics);
        RecordEnhancedStackPathEvidence(image, result.Diagnostics);
        result.Diagnostics.Failure = LocatorFailure::EnhancedDispatchUnresolved;
    }

}

namespace CEventGenerator
{
    std::uint32_t RecheckFocusedLeafDependencies(EventLocatorDiagnostics& diagnostics) noexcept
    {
        diagnostics.FocusedLeafLiveFailureMask = RecheckFocusedLeaves(GetImageView(), diagnostics);
        return diagnostics.FocusedLeafLiveFailureMask;
    }

    bool FindHiddenLayout(EventLayout& layout) noexcept
    try
    {
        const auto image = GetImageView();
        const auto edition = DetectEdition(GetExecutablePath());
        if (!image.Base || edition == GameEdition::Unknown || !Configuration::LogEnabled()) return false;
        layout = Layout;
        bool found = false;
        for (const auto role : RequiredRoles(edition))
        {
            CheckScanAuthority();
            if (SignatureUsable(image, edition, role, layout[role])) continue;
            auto hidden = FindHiddenSignature(image, edition, role, Configuration::BuiltInLayout()[role]);
            if (!hidden && Layout[role] != Configuration::BuiltInLayout()[role])
                hidden = FindHiddenSignature(image, edition, role, Layout[role]);
            if (!hidden) continue;
            Configuration::RecordHiddenEvidence("HiddenLayoutCandidate;Role=%zu;Pattern=%s;EntryOffset=0x%X",
                std::to_underlying(role), Configuration::FormatPattern(hidden->Bytes).c_str(), hidden->Entry);
            layout[role] = std::move(*hidden);
            found = true;
        }
        return found;
    }
    catch (...) { return false; }

    static void ResetResult(EventLocatorResult& result) noexcept
    {
        std::destroy_at(&result);
        std::construct_at(&result);
    }

    void LocateEventHooks(EventLocatorResult& result, const EventLayout* candidate) noexcept
    try
    {
        CheckScanAuthority();
        ResetResult(result);
        const auto path = GetExecutablePath();
        const auto edition = DetectEdition(path);
        const auto build = GetGameBuild(path);
        result.Targets.Edition = edition;
        result.Targets.GameBuild = build;

        if (edition == GameEdition::Unknown)
        {
            result.Diagnostics.Failure = LocatorFailure::EditionUnsupported;
            result.State = Status::UnsupportedGameBuild;
            return;
        }

        const ImageView image = GetImageView();
        if (image.Base == nullptr)
        {
            result.Diagnostics.Failure = LocatorFailure::ImageUnavailable;
            return;
        }

        Layout = candidate ? *candidate : Configuration::BuiltInLayout();
        if (edition == GameEdition::Enhanced) LocateEnhanced(image, result, candidate == nullptr);
        else LocateLegacy(image, result);
        if (!candidate && edition == GameEdition::Legacy &&
            (result.State != Status::Ready || (!result.Targets.DamageProcessFunction &&
                Layout != Configuration::ConfiguredLayout())))
        {
            Layout = Configuration::ConfiguredLayout();
            const bool fallback = SelectLayout(image, GameEdition::Legacy);
            if (fallback) Configuration::ReportFallbackStarted();
            ResetResult(result);
            result.Targets.Edition = edition;
            result.Targets.GameBuild = build;
            LocateLegacy(image, result);
            result.UsedFallback = fallback;
        }
        if (!candidate && result.State == Status::Ready && result.UsedFallback && edition == GameEdition::Enhanced)
            DeriveEnhancedLayout(image, result);
        result.Layout = Layout;
        if (result.State == Status::Ready && edition == GameEdition::Legacy)
            RecordSemanticEndpoints(image, result, {}, {});
        CheckScanAuthority();
        if (result.State == Status::Uninitialized || result.State == Status::Initializing)
            result.State = Status::HookNotFound;
    }
    catch (const ScanCancelled&)
    {
        ResetResult(result);
        result.State = Status::Stopping;
    }
    catch (...)
    {
        ResetResult(result);
        result.Diagnostics.Failure = LocatorFailure::ImageUnavailable;
        result.State = Status::HookInstallationFailed;
    }
}