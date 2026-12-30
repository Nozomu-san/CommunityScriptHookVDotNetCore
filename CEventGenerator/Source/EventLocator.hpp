#pragma once

#include "Configuration.hpp"
#include "EventAbi.hpp"

#include <algorithm>
#include <array>
#include <bit>
#include <optional>
#include <span>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <limits>

namespace CEventGenerator
{
    namespace MethodTrace
    {
        enum class Stop : std::uint32_t
        {
            Unreadable = 0, Body = 1, Cycle = 2, DepthLimit = 3,
            UnresolvedTransfer = 4
        };
        enum class Transfer : std::uint32_t
        {
            None = 0, Rel8 = 1, Rel32 = 2, RipIndirect = 3, StackExchange = 4
        };
        struct Step final
        {
            std::uintptr_t Address{};
            std::uintptr_t Next{};
            Transfer Kind{};
            std::array<std::uint8_t, 16> Bytes{};
        };
        struct Result final
        {
            Stop Reason{Stop::Unreadable};
            std::uintptr_t Body{};
            std::array<std::uint8_t, 16> Bytes{};
            std::array<Step, 16> Steps{};
            std::size_t Count{};
        };
        enum class ReturnWidth : std::uint8_t { Unknown, LowByte, Eax };
        enum class ReturnTail : std::uint8_t { Unknown, Ret, StackJump };
        struct ConstantReturn final
        {
            std::uint32_t Value{};
            ReturnWidth Width{};
            ReturnTail Tail{};
        };

        [[nodiscard]] constexpr ReturnTail ClassifyReturnTail(
            std::span<const std::uint8_t> bytes) noexcept
        {
            if (!bytes.empty() && bytes.front() == 0xC3u)
                return ReturnTail::Ret;
            constexpr std::array<std::uint8_t, 9> tail{
                0x48, 0x8D, 0x64, 0x24, 0x08, 0xFF, 0x64, 0x24, 0xF8};
            if (bytes.size() >= tail.size() &&
                std::ranges::equal(bytes.first(tail.size()), tail))
                return ReturnTail::StackJump;
            return ReturnTail::Unknown;
        }

        [[nodiscard]] constexpr std::optional<ConstantReturn> AnalyzeConstantReturn(
            const Result& trace) noexcept
        {
            if (trace.Reason != Stop::Body) return std::nullopt;
            const auto b = std::span(trace.Bytes);
            ConstantReturn result{};
            std::size_t length{};
            if (b[0] == 0xB0u)
            {
                result.Value = b[1];
                result.Width = ReturnWidth::LowByte;
                length = 2;
            }
            else if (b[0] == 0xB8u)
            {
                result.Value = static_cast<std::uint32_t>(b[1]) |
                    (static_cast<std::uint32_t>(b[2]) << 8) |
                    (static_cast<std::uint32_t>(b[3]) << 16) |
                    (static_cast<std::uint32_t>(b[4]) << 24);
                result.Width = ReturnWidth::Eax;
                length = 5;
            }
            else if ((b[0] == 0x31u || b[0] == 0x33u) && b[1] == 0xC0u)
            {
                result.Width = ReturnWidth::Eax;
                length = 2;
            }
            else
                return std::nullopt;
            result.Tail = ClassifyReturnTail(b.subspan(length));
            if (result.Tail == ReturnTail::Unknown) return std::nullopt;
            return result;
        }

        [[nodiscard]] constexpr std::optional<std::uint32_t> TypeConstant(
            const Result& trace) noexcept
        {
            const auto value = AnalyzeConstantReturn(trace);
            if (!value || value->Width != ReturnWidth::Eax || trace.Bytes[0] != 0xB8u)
                return std::nullopt;
            return value->Value;
        }

        [[nodiscard]] constexpr std::uint32_t ArgumentsShape(const Result& trace) noexcept
        {
            if (trace.Reason != Stop::Body) return 3u;
            const auto value = AnalyzeConstantReturn(trace);
            if (!value || value->Value > 1u) return 0u;
            return value->Value == 1u ? 1u : 2u;
        }

        [[nodiscard]] constexpr std::optional<std::uintptr_t> RelativeAddress(
            std::uintptr_t address, std::size_t length,
            std::int64_t displacement) noexcept
        {
            constexpr auto max = (std::numeric_limits<std::uintptr_t>::max)();
            if (length > max - address) return std::nullopt;
            const auto next = address + length;
            const auto magnitude = displacement < 0
                ? static_cast<std::uint64_t>(-(displacement + 1)) + 1
                : static_cast<std::uint64_t>(displacement);
            if (displacement < 0 ? magnitude > next : magnitude > max - next)
                return std::nullopt;
            const auto target = displacement < 0
                ? next - static_cast<std::uintptr_t>(magnitude)
                : next + static_cast<std::uintptr_t>(magnitude);
            if (target == 0) return std::nullopt;
            return target;
        }

        [[nodiscard]] constexpr bool AddRelative(std::uintptr_t address,
            std::size_t length, std::int64_t displacement,
            std::uintptr_t& result) noexcept
        {
            const auto target = RelativeAddress(address, length, displacement);
            result = target.value_or(0);
            return target.has_value();
        }

        template<class CodeReader>
        [[nodiscard]] bool ResolveStackExchange(std::uintptr_t address,
            std::span<const std::uint8_t, 16> bytes, CodeReader&& readCode,
            Step& step) noexcept
        {
            const std::size_t pushPrefix = bytes[0] == 0x41u ? 1u : 0u;
            const auto push = bytes[pushPrefix];
            if (push < 0x50u || push > 0x57u) return false;
            const auto reg = static_cast<unsigned>(push) - 0x50u +
                static_cast<unsigned>(pushPrefix) * 8u;
            if (reg == 4u) return false;
            const std::size_t lea = pushPrefix + 1;
            const auto rex = static_cast<std::uint8_t>(0x48u | ((reg >> 3u) << 2u));
            const auto modrm = static_cast<std::uint8_t>(((reg & 7u) << 3u) | 5u);
            if (bytes[lea] != rex || bytes[lea + 1] != 0x8Du ||
                bytes[lea + 2] != modrm) return false;
            const auto xchg = lea + 7;
            if (bytes[xchg] != rex || bytes[xchg + 1] != 0x87u ||
                bytes[xchg + 2] != static_cast<std::uint8_t>(((reg & 7u) << 3u) | 4u) ||
                bytes[xchg + 3] != 0x24u) return false;
            step.Kind = Transfer::StackExchange;
            const auto tail = RelativeAddress(address, xchg + 4, 0);
            std::uint8_t opcode{};
            if (!tail || !readCode(*tail, &opcode, sizeof(opcode))) return true;
            bool complete = opcode == 0xC3u;
            if (!complete)
            {
                constexpr std::array<std::uint8_t, 9> expected{
                    0x48, 0x8D, 0x64, 0x24, 0x08, 0xFF, 0x64, 0x24, 0xF8};
                std::array<std::uint8_t, expected.size()> actual{};
                complete = readCode(*tail, actual.data(), actual.size()) && actual == expected;
            }
            if (complete)
            {
                std::int32_t displacement{};
                std::memcpy(&displacement, bytes.data() + lea + 3, sizeof(displacement));
                step.Next = RelativeAddress(address, lea + 7, displacement).value_or(0);
            }
            return true;
        }

        template<class CodeReader, class PointerReader>
        [[nodiscard]] Result Resolve(std::uintptr_t address,
            CodeReader&& readCode, PointerReader&& readPointer) noexcept
        {
            Result result{};
            while (result.Count < result.Steps.size())
            {
                if (std::ranges::any_of(std::span(result.Steps).first(result.Count),
                        [address](const Step& step) { return step.Address == address; }))
                {
                    result.Reason = Stop::Cycle;
                    return result;
                }
                auto& step = result.Steps[result.Count];
                if (!readCode(address, step.Bytes.data(), step.Bytes.size()))
                    return result;
                step.Address = address;
                ++result.Count;
                const auto& b = step.Bytes;
                std::int32_t disp{};
                bool resolved = false;
                if (b[0] == 0xEBu)
                {
                    step.Kind = Transfer::Rel8;
                    resolved = AddRelative(address, 2,
                        std::bit_cast<std::int8_t>(b[1]),
                        step.Next);
                }
                else if (b[0] == 0xE9u)
                {
                    step.Kind = Transfer::Rel32;
                    std::memcpy(&disp, b.data() + 1, sizeof(disp));
                    resolved = AddRelative(address, 5, disp, step.Next);
                }
                else if (b[0] == 0xFFu && b[1] == 0x25u)
                {
                    step.Kind = Transfer::RipIndirect;
                    std::memcpy(&disp, b.data() + 2, sizeof(disp));
                    std::uintptr_t slot{};
                    resolved = AddRelative(address, 6, disp, slot) &&
                        readPointer(slot, step.Next) && step.Next != 0;
                }
                else if (ResolveStackExchange(address, b, readCode, step))
                {
                    resolved = step.Next != 0;
                }
                else
                {
                    const std::size_t op = (b[0] >= 0x40 && b[0] <= 0x4F) ? 1 : 0;
                    if (b[op] == 0xEA || (b[op] == 0xFF &&
                        ((b[op + 1] >> 3) & 7u) >= 4u &&
                        ((b[op + 1] >> 3) & 7u) <= 5u))
                    {
                        result.Reason = Stop::UnresolvedTransfer;
                        return result;
                    }
                    result.Reason = Stop::Body;
                    result.Body = address;
                    result.Bytes = b;
                    return result;
                }
                if (!resolved)
                {
                    step.Next = 0;
                    result.Reason = Stop::UnresolvedTransfer;
                    return result;
                }
                address = step.Next;
            }
            result.Reason = Stop::DepthLimit;
            return result;
        }
    }

    struct PartialSignatureDiagnostic final
    {
        std::uint32_t Rva{};
        std::uint32_t EntryRva{};
        std::uint32_t FailureRva{};
        std::uint32_t MatchedBytes{};
        std::uint32_t TransferStop{};
        std::uint32_t ByteCount{};
        std::array<std::uint8_t, 32> Bytes{};
    };

    struct ConstructorEvidence final
    {
        std::uint32_t LeaRva{};
        std::uint32_t StoreRva{};
        std::uint32_t FunctionRva{};
        std::uint32_t VtableRva{};
        std::uint32_t TypeValue{};
        std::array<std::uint32_t, 3> MethodRvas{};
        std::array<std::uint32_t, 3> TerminalRvas{};
        std::array<std::uint32_t, 3> Stops{};
        std::uint32_t ArgumentsShape{};
        std::uint32_t ObjectBaseRegister{};
        std::uint32_t TypeReturnTail{};
        std::uint32_t ArgumentsReturnTail{};
    };

    struct ConstructorFamilyEvidence final
    {
        std::uint32_t ReferenceGroup{};
        std::uint32_t ReferenceTypeCount{};
        std::uint32_t ArgumentsTerminalRva{};
        std::uint32_t EntityTerminalRva{};
        std::uint32_t CandidateVtables{};
        std::uint32_t DistinctTypes{};
        std::uint32_t MatchedTypes{};
        std::uint32_t OtherReferenceTypes{};
        std::array<std::uint32_t, 16> MatchedTypeIds{};
    };

    struct ConstructorCallerEvidence final
    {
        std::uint32_t ConstructorRva{};
        std::uint32_t CallerRva{};
        std::uint32_t CallsiteRva{};
        std::uint32_t CallerEndRva{};
        bool LinearBoundary{};
        bool CfgBoundary{};
        std::uint32_t CfgUnknownExits{};
    };

    struct SemanticEndpointEvidence final
    {
        std::uint32_t EntryRva{};
        std::uint32_t Role{};
        std::uint32_t Score{};
        std::uint32_t Instructions{};
        std::uint32_t UnknownExits{};
        std::uint32_t CrossEdges{};
        std::uint32_t Returns{};
        std::uint32_t ComparisonCount{};
        std::uint32_t ReceiverComparisons{};
        std::uint32_t ComparisonField{};
        std::array<std::uint32_t, 3> VirtualCounts{};
        std::array<std::uint32_t, 3> OriginVirtualCounts{};
        std::uint32_t ArgumentMask{};
        std::uint32_t WideArgumentMask{};
        std::uint32_t NarrowArgumentMask{};
        std::uint32_t ScalarDereferenceMask{};
        std::uint32_t HigherStackLoads{};
        std::uint32_t DirectCalls{};
        std::uint32_t ResolvedCalls{};
        std::uint32_t ConstructorCalls{};
        bool BudgetExceeded{};
        std::array<std::uint32_t, 12> CallRvas{};
        std::array<std::uint32_t, 12> CallCounts{};
        std::uint32_t CallsOmitted{};
    };

    struct SemanticHelperEvidence final
    {
        std::uint32_t HelperA{};
        std::uint32_t HelperB{};
        std::uint32_t RoleMask{};
        std::uint32_t CompleteRoleMask{};
        std::uint32_t DistinctExampleEntries{};
        std::array<std::uint32_t, 4> Counts{};
        std::array<std::uint32_t, 4> Entries{};
    };

    enum class FocusedDependencyKind : std::uint32_t
    {
        Unknown, RuntimeFrame, ConditionalTail
    };

    enum class FocusedDependencyFailure : std::uint32_t
    {
        None, InvalidEntry, InvalidFrame, UnreadableCode, MissingMetadata,
        MetadataConflict, TailShape, SlotRange, SlotUnreadable,
        TargetNotExecutableImage, TargetUnreadable, SlotChanged,
        CodeChanged, TargetChanged, TailCycle, PairConflict
    };

    namespace ConditionalTail
    {
        inline constexpr std::size_t CodeSize = 14u;
        inline constexpr std::array<std::uint8_t, 9> Prefix{
            0x48, 0x83, 0x39, 0x00, 0x74, 0x07, 0x48, 0xFF, 0x25};

        [[nodiscard]] constexpr bool Matches(std::span<const std::uint8_t> bytes) noexcept
        {
            return bytes.size() >= CodeSize && bytes[CodeSize - 1] == 0xC3u &&
                std::ranges::equal(bytes.first(Prefix.size()), Prefix);
        }

        [[nodiscard]] constexpr std::optional<std::uint32_t> SlotRva(
            std::span<const std::uint8_t> bytes, std::uint32_t entry,
            std::size_t imageSize) noexcept
        {
            if (!Matches(bytes) || entry == 0 || entry >= imageSize ||
                CodeSize > imageSize - entry || entry > UINT32_MAX - CodeSize)
                return std::nullopt;
            std::uint32_t encoded{};
            for (std::size_t i = 0; i < sizeof(encoded); ++i)
                encoded |= static_cast<std::uint32_t>(bytes[Prefix.size() + i]) << (i * 8u);
            const auto target = MethodTrace::RelativeAddress(entry, CodeSize - 1,
                std::bit_cast<std::int32_t>(encoded));
            if (!target || *target > UINT32_MAX || *target >= imageSize ||
                sizeof(std::uintptr_t) > imageSize - *target ||
                (*target < static_cast<std::uint64_t>(entry) + CodeSize &&
                    static_cast<std::uint64_t>(entry) < static_cast<std::uint64_t>(*target) + sizeof(std::uintptr_t)))
                return std::nullopt;
            return static_cast<std::uint32_t>(*target);
        }
    }

    struct FocusedDependencyEvidence final
    {
        FocusedDependencyKind Kind{};
        FocusedDependencyFailure Failure{};
        FocusedDependencyFailure RecheckFailure{};
        std::uint32_t EntryRva{};
        std::uint32_t EndRva{};
        std::uint32_t SlotRva{};
        std::uintptr_t Target{};
        std::uintptr_t TargetAllocation{};
        std::uint32_t TargetProtection{};
        std::uint32_t TargetMemoryType{};
        std::uint32_t TargetMemoryState{};
        std::uint32_t TargetBytesRead{};
        std::array<std::uint8_t, ConditionalTail::CodeSize> Code{};
        std::array<std::uint8_t, 16> TargetPrefix{};
    };

    struct FocusedDamageEvidence final
    {
        SemanticEndpointEvidence Endpoint{};
        std::uint32_t HelperACalls{};
        std::uint32_t HelperBCalls{};
        bool ProfileMatch{};
    };

    struct SplitSignatureDiagnostic final
    {
        std::uint32_t FirstFragmentHits{};
        std::uint32_t CompleteMatches{};
        std::uint32_t SplitMatches{};
        std::uint32_t RuntimeFunctionMatches{};
        std::uint32_t Truncated{};
        std::array<std::uint32_t, 8> SampleRvas{};
        std::array<std::uint32_t, 8> SampleEntryRvas{};
        std::array<std::uint32_t, 8> SampleTransferCounts{};
        std::uint32_t SampleCount{};
        std::uint32_t PartialCount{};
        std::array<PartialSignatureDiagnostic, 8> PartialSamples{};
    };

    struct ExecutableSectionDiagnostic final
    {
        std::uint32_t Rva{};
        std::uint32_t Size{};
        std::uint32_t Characteristics{};
        std::array<char, 9> Name{};
        std::uint64_t SampleHash{};
    };

    inline constexpr std::size_t EnhancedDiagnosticCandidateCapacity = 16;
    inline constexpr std::size_t EnhancedReceiverAbiSampleCapacity = 20;
    inline constexpr std::size_t EnhancedProducerDiagnosticCapacity = 16;
    inline constexpr std::size_t EnhancedDispatchCallsiteDiagnosticCapacity = 16;
    inline constexpr std::size_t EnhancedDispatchCalleeDiagnosticCapacity = 16;
    inline constexpr std::size_t EnhancedDispatchForwardCallsiteDiagnosticCapacity = 16;
    inline constexpr std::size_t EnhancedDispatchForwardCalleeDiagnosticCapacity = 16;
    inline constexpr std::size_t EnhancedEventConsumerCallsiteDiagnosticCapacity = 32;
    inline constexpr std::size_t EnhancedEventConsumerDiagnosticCapacity = 16;
    inline constexpr std::size_t EnhancedVirtualSlotDiagnosticCapacity = 24;
    inline constexpr std::size_t EnhancedVirtualSlotCallsiteDiagnosticCapacity = 48;
    inline constexpr std::size_t EnhancedRttiEventTypeDiagnosticCapacity = 32;
    inline constexpr std::size_t EnhancedSelectedPathDiagnosticCapacity = 4;
    inline constexpr std::size_t EnhancedCallEvidenceCapacity = 48;
    inline constexpr std::size_t EnhancedVirtualCallEvidenceCapacity = 48;
    inline constexpr std::size_t EnhancedCodeWindowCapacity = 64;

    struct EnhancedCandidateDiagnostic final
    {
        std::uint32_t Rva{};
        std::uint32_t Size{};
        std::uint32_t Relations{};
    };

    struct EnhancedProducerDiagnostic final
    {
        std::uint32_t Rva{};
        std::uint32_t Size{};
        std::uint32_t Relations{};
    };

    struct EnhancedDispatchCallsiteDiagnostic final
    {
        std::uint32_t WalkerRva{};
        std::uint32_t CallsiteRva{};
        std::uint32_t CalleeRva{};
        std::uint32_t Relations{};
    };

    struct EnhancedDispatchCalleeDiagnostic final
    {
        std::uint32_t Rva{};
        std::uint32_t Size{};
        std::uint32_t Relations{};
        std::uint32_t CallsiteCount{};
        std::uint32_t WalkerCount{};
    };

    struct EnhancedDispatchForwardCallsiteDiagnostic final
    {
        std::uint32_t ParentRva{};
        std::uint32_t CallsiteRva{};
        std::uint32_t CalleeRva{};
        std::uint32_t EventArgumentMask{};
        std::uint32_t GroupArgumentMask{};
    };

    struct EnhancedDispatchForwardCalleeDiagnostic final
    {
        std::uint32_t Rva{};
        std::uint32_t Size{};
        std::uint32_t Relations{};
        std::uint32_t CallsiteCount{};
        std::uint32_t ParentCount{};
        std::uint32_t EventArgumentMask{};
        std::uint32_t GroupArgumentMask{};
    };

    struct EnhancedEventConsumerCallsiteDiagnostic final
    {
        std::uint32_t WalkerRva{};
        std::uint32_t CallsiteRva{};
        std::uint32_t CalleeRva{};
        std::uint32_t EventArgumentMask{};
        std::uint32_t Relations{};
        std::uint32_t InstructionLength{};
        std::uint32_t Encoding0{};
        std::uint32_t Encoding1{};
        std::uint32_t Encoding2{};
        std::uint32_t Encoding3{};
        std::uint32_t OperandInfo{};
        std::uint32_t Displacement{};
    };

    struct EnhancedEventConsumerDiagnostic final
    {
        std::uint32_t Rva{};
        std::uint32_t Size{};
        std::uint32_t Relations{};
        std::uint32_t EventArgumentMask{};
        std::uint32_t FirstUseRva{};
        std::uint32_t FirstClobberRva{};
        std::uint32_t CallsiteCount{};
        std::uint32_t WalkerCount{};
        std::uint32_t ReadCount{};
        std::uint32_t MemoryStoreCount{};
        std::uint32_t CompareCount{};
        std::uint32_t VtableLoadCount{};
        std::uint32_t ForwardCount{};
        std::uint32_t TailForwardCount{};
        std::uint32_t TailInstructionRva{};
        std::uint32_t TailInstructionLength{};
        std::uint32_t TailEncoding0{};
        std::uint32_t TailEncoding1{};
        std::uint32_t TailEncoding2{};
        std::uint32_t TailEncoding3{};
        std::uint32_t TailOperandInfo{};
        std::uint32_t TailDisplacement{};
        std::uint32_t TailBaseRegister{};
        std::uint32_t TailIndexRegister{};
        std::uint32_t TailScale{};
        std::uint32_t TailImageSize{};
        std::uint32_t TailSlotRva{};
        std::uint64_t TailSlotAddress{};
        std::uint32_t TailSlotProtection{};
        std::uint32_t TailSlotFlags{};
        std::uint64_t TailTargetAddress{};
        std::uint32_t TailTargetProtection{};
        std::uint32_t TailTargetFlags{};
        std::uint64_t TailTargetModuleBase{};
        std::uint32_t TailTargetModuleSize{};
        std::uint32_t TailTargetModuleRva{};
    };

    struct EnhancedVirtualSlotDiagnostic final
    {
        std::uint32_t SlotOffset{};
        std::uint32_t Relations{};
        std::uint32_t CallsiteCount{};
        std::uint32_t WalkerCount{};
        std::uint32_t EventRcxCount{};
        std::uint32_t EventArgumentMask{};
        std::uint32_t ReturnRelations{};
        std::uint32_t ReturnUseCount{};
    };

    struct EnhancedVirtualSlotCallsiteDiagnostic final
    {
        std::uint32_t WalkerRva{};
        std::uint32_t CallsiteRva{};
        std::uint32_t SlotOffset{};
        std::uint32_t Relations{};
        std::uint32_t EventArgumentMask{};
        std::uint32_t ReturnRelations{};
        std::uint32_t ReturnFirstUseRva{};
        std::uint32_t ReturnFirstClobberRva{};
        std::uint32_t PreparedArgumentMask{};
        std::uint32_t MemoryArgumentMask{};
        std::uint32_t AddressArgumentMask{};
        std::uint32_t ImmediateArgumentMask{};
        std::uint32_t ZeroArgumentMask{};
        std::uint32_t RdxSourceRva{};
        std::uint32_t RdxSourceKind{};
        std::uint32_t RdxSourceEncoding{};
        std::uint32_t RdxSourceOperandInfo{};
        std::uint32_t RdxSourceDisplacement{};
        std::uint32_t RdxSourceValue{};
        std::uint32_t R8SourceRva{};
        std::uint32_t R8SourceKind{};
        std::uint32_t R8SourceEncoding{};
        std::uint32_t R8SourceOperandInfo{};
        std::uint32_t R8SourceDisplacement{};
        std::uint32_t R8SourceValue{};
        std::uint32_t R9SourceRva{};
        std::uint32_t R9SourceKind{};
        std::uint32_t R9SourceEncoding{};
        std::uint32_t R9SourceOperandInfo{};
        std::uint32_t R9SourceDisplacement{};
        std::uint32_t R9SourceValue{};
    };

    struct EnhancedRttiEventTypeDiagnostic final
    {
        std::uint32_t TypeNameRva{};
        std::uint32_t TypeDescriptorRva{};
        std::uint32_t CompleteObjectLocatorRva{};
        std::uint32_t VftableRva{};
        std::uint32_t EventTypeValue{0xFFFFFFFFu};
        std::uint32_t Slot30TargetRva{0xFFFFFFFFu};
        std::uint32_t Slot48TargetRva{0xFFFFFFFFu};
        std::uint32_t Slot50TargetRva{0xFFFFFFFFu};
        std::uint32_t Slot60TargetRva{0xFFFFFFFFu};
        std::uint32_t Slot68TargetRva{0xFFFFFFFFu};
        std::uint32_t SlotB0TargetRva{0xFFFFFFFFu};
        std::uint32_t SlotF8TargetRva{0xFFFFFFFFu};
    };

    struct EnhancedSelectedPathDiagnostic final
    {
        std::uint32_t EntryRva{};
        std::uint32_t ComparisonRva{};
        std::uint32_t TransferRva{};
        std::uint32_t CallsiteRva{};
        std::uint32_t CalleeRva{};
        std::uint32_t GroupRegister{};
        std::uint32_t Flags{};
        std::uint32_t ContextBeginRva{};
        std::uint32_t ContextLength{};
        std::array<std::uint8_t, EnhancedCodeWindowCapacity> Context{};
    };

    struct EnhancedCallEvidence final
    {
        std::uint32_t OwnerRva{};
        std::uint32_t CallsiteRva{};
        std::uint32_t TargetRva{};
        std::uint32_t OperandOffset{0xFFFFFFFFu};
        std::uint32_t BaseRegister{0xFFFFFFFFu};
        std::uint32_t Kind{};
        std::uint32_t Length{};
        std::array<std::uint8_t, 15> Bytes{};
    };

    struct EnhancedVirtualCallEvidence final
    {
        std::uint32_t OwnerRva{};
        std::uint32_t CallsiteRva{};
        std::uint32_t SlotOffset{};
        std::uint32_t BaseRegister{};
        std::uint32_t OwnerKind{};
        std::uint32_t NearbyLoadRva{};
        std::uint32_t NearbyLoadSourceRegister{0xFFFFFFFFu};
        std::int32_t NearbyLoadDisplacement{};
        std::uint32_t ObjectRegister{0xFFFFFFFFu};
        std::uint32_t VtableLoadRva{};
        std::uint32_t ThisMoveRva{};
        std::uint32_t AliasMoveRva{};
        std::uint32_t ProvenanceFlags{};
        std::uint32_t ContextBeginRva{};
        std::uint32_t ContextLength{};
        std::array<std::uint8_t, 48> Context{};
    };

    struct EnhancedStackPathEvidence final
    {
        std::uint32_t StackLoadRva{};
        std::uint32_t CallsiteRva{};
        std::uint32_t StackDisplacement{};
        std::uint32_t SourceBaseRegister{0xFFFFFFFFu};
        std::uint32_t SourceIndexRegister{0xFFFFFFFFu};
        std::uint32_t ObjectRegister{0xFFFFFFFFu};
        std::uint32_t SlotOffset{};
        std::uint32_t ConditionalBranches{};
        std::uint32_t FirstBranchRva{};
        std::uint32_t FirstBranchTargetRva{};
        std::uint32_t FirstBranchFallthroughRva{};
        bool FirstBranchLeavesLocalPath{};
        std::uint32_t LoopBackInstructions{};
        std::uint32_t LoopBackBranches{};
        std::uint32_t LoopBackReachesStackLoad{};
        std::uint32_t LoopBackReachesCallWithoutLoad{};
        std::uint32_t LoopBackTerminalExits{};
        std::uint32_t LoopBackUnresolvedExits{};
        std::uint32_t LoopBackFirstUnresolvedRva{};
        bool LoopBackAnalyzed{};
        bool LoopBackBudgetExceeded{};
        std::uint32_t EntryFunctionRva{};
        std::uint32_t EntryInstructions{};
        std::uint32_t EntryBranches{};
        std::uint32_t EntryCallWithLoad{};
        std::uint32_t EntryCallWithoutLoad{};
        std::uint32_t EntryCallWithOverwrite{};
        std::uint32_t EntryCallWithUnknownWrite{};
        std::uint32_t EntryUnresolvedExits{};
        std::uint32_t EntryFirstUnresolvedRva{};
        std::uint32_t EntryAcceptedRegions{};
        std::uint32_t EntryCrossFunctionEdges{};
        std::uint32_t EntryCrossFollowed{};
        std::uint32_t EntryCrossRejected{};
        std::uint32_t EntryProvisionalRegions{};
        std::uint32_t EntryLowerDepthRevisits{};
        std::uint32_t EntryLoopBranches{};
        std::uint32_t EntryIndirectExits{};
        std::uint32_t EntryIndirectStaticCandidates{};
        std::uint32_t EntryTrapDirectEdges{};
        std::uint32_t EntryTrapFallthroughEdges{};
        std::uint32_t EntryTrapUnverifiedEdges{};
        std::uint32_t StaticStructureSignals{};
        std::uint32_t AdmissionBlockers{};
        struct TrapPredecessorDiagnostic final
        {
            std::uint32_t TrapRva{};
            std::uint32_t SourceRva{};
            std::uint32_t EdgeKind{};
            std::uint32_t SourceOpcode{};
            std::uint32_t SourceLength{};
            bool EdgeVerified{};
        };
        std::array<TrapPredecessorDiagnostic, 16> EntryTrapSamples{};
        std::uint32_t EntryTrapSampleCount{};
        struct IndirectJumpDiagnostic final
        {
            std::uint32_t SourceRva{};
            std::uint32_t PreviousRva{};
            std::uint32_t Mode{};
            std::uint32_t BaseRegister{0xFFFFFFFFu};
            std::int32_t Displacement{};
            std::uint32_t SlotRva{};
            std::uint32_t TargetRva{};
            std::uint32_t Status{};
            std::uint32_t DispatchShape{};
            std::uint32_t StackObjectLink{};
            std::uint32_t Opcode{};
            std::uint32_t Modrm{};
            std::uint32_t Rex{};
            std::uint32_t Sib{};
            std::uint32_t Length{};
            std::uint32_t RaxSourceKind{};
            std::uint32_t RaxDefinitionRva{};
            std::uint32_t RaxSourceRegister{0xFFFFFFFFu};
            std::int32_t RaxSourceDisplacement{};
            std::uint32_t RaxKnownRva{};
            std::uint32_t RaxDefinitionOpcode{};
            std::uint32_t RaxDefinitionOpcode2{};
            std::uint32_t RaxDefinitionModrm{};
            std::uint32_t RaxDefinitionLength{};
            std::array<std::uint8_t, 8> RaxDefinitionBytes{};
            std::uint32_t RaxDefinitionByteCount{};
            struct OriginDiagnostic final
            {
                std::uint32_t Kind{};
                std::uint32_t DefinitionRva{};
                std::uint32_t SourceRegister{0xFFFFFFFFu};
                std::int32_t Displacement{};
                std::uint32_t KnownRva{};
                std::uint32_t Opcode{};
                std::uint32_t Modrm{};
                std::uint32_t Length{};
                std::array<std::uint8_t, 8> Bytes{};
                std::uint32_t ByteCount{};
            };
            OriginDiagnostic BaseOrigin{};
            OriginDiagnostic ParentOrigin{};
            OriginDiagnostic GrandparentOrigin{};
        };
        std::array<IndirectJumpDiagnostic, 16> EntryIndirectSamples{};
        std::uint32_t EntryIndirectSampleCount{};
        std::array<std::uint32_t, 16> EntryUnresolvedReasonCounts{};
        struct UnresolvedEdge final
        {
            std::uint32_t SourceRva{};
            std::uint32_t TargetRva{};
            std::uint32_t Reason{};
            std::uint32_t Opcode{};
            std::uint32_t Opcode2{};
            std::uint32_t Modrm{};
            std::uint32_t Length{};
        };
        std::array<UnresolvedEdge, 16> EntryUnresolvedSamples{};
        std::uint32_t EntryUnresolvedSampleCount{};
        bool EntryAnalyzed{};
        bool EntryBudgetExceeded{};
        std::uint32_t Flags{};
    };

    struct EventHookTargets final
    {
        std::array<void*, 3> Functions{};
        void* DamageFunction{};
        void* DamageProcessFunction{};
        void** GunTaskSlot{};
        std::uint32_t EventIdVFuncOffset{};
        std::uint32_t EventArgumentsVFuncOffset{};
        std::uint32_t EventEntityVFuncOffset{};
        GameEdition Edition{GameEdition::Unknown};
        std::uint32_t GameBuild{};
    };

    struct EnhancedControlFlowEdge final
    {
        std::uint32_t SourceRva{};
        std::uint32_t TargetRva{};
        std::uint32_t DestinationFunctionRva{};
        std::uint32_t DestinationFunctionEndRva{};
        std::uint32_t Status{};
        std::uint32_t ProbeInstructions{};
        std::uint32_t ProbeRegionBytes{};
        std::uint32_t JumpLength{};
        std::int64_t JumpDisplacement{};
        std::uint32_t SectionStartRva{};
        std::uint32_t SectionEndRva{};
        std::uint32_t SectionCharacteristics{};
        std::array<char, 9> SectionName{};
        std::uint32_t PageState{};
        std::uint32_t PageProtection{};
        std::uint32_t SourceByteCount{};
        std::array<std::uint8_t, 12> SourceBytes{};
        std::uint32_t DestinationByteCount{};
        std::array<std::uint8_t, 12> DestinationBytes{};
    };

    struct EnhancedControlFlowEvidence final
    {
        std::uint32_t OwnerRva{};
        std::uint32_t LinearStopRva{};
        std::uint32_t FirstDecodeFailureRva{};
        std::uint32_t StopContainingInstructionRva{};
        std::uint32_t StopContainingInstructionLength{};
        std::uint32_t StopContainingOpcode{};
        bool StopInsideInstruction{};
        std::uint32_t BlockStarts{};
        std::uint32_t Instructions{};
        std::uint32_t DirectBranches{};
        std::uint32_t ConditionalBranches{};
        std::uint32_t IndirectExits{};
        std::uint32_t OutOfFunctionEdges{};
        std::uint32_t FollowedCrossFunctionEdges{};
        std::uint32_t UnfollowedCrossFunctionEdges{};
        std::uint32_t AcceptedFunctionRegions{};
        std::uint32_t ProvisionalRegions{};
        std::uint32_t ProvisionalEdges{};
        std::uint32_t ProvisionalInstructions{};
        std::uint32_t CandidateVirtualCallsites{};
        std::uint32_t ReachableVirtualCallsites{};
        std::uint32_t EdgeDiagnosticCount{};
        std::array<EnhancedControlFlowEdge, 12> EdgeDiagnostics{};
        std::uint32_t IndirectCallSites{};
        std::uint32_t DecodeFailures{};
        bool LinearStopReachable{};
        bool BudgetExceeded{};
    };

    struct EnhancedReceiverAbiSample final
    {
        std::uint32_t EntryRva{};
        std::uint32_t CallsiteRva{};
        std::uint32_t CalleeRva{};
        std::uint32_t LastRdxWriteRva{};
        std::uint32_t ContextRva{};
        std::uint32_t ContextLength{};
        std::array<std::uint8_t, 32> Context{};
        std::uint32_t Kind{};
        std::uint32_t State{};
    };

    struct EnhancedIncomingCallSample final
    {
        std::uint32_t Role{};
        std::uint32_t CallerRva{};
        std::uint32_t CallsiteRva{};
        std::uint32_t TargetRva{};
        std::uint32_t DecodedBoundary{};
        std::uint32_t CfgBoundary{};
        std::uint32_t CfgInstructions{};
        std::uint32_t CfgEdges{};
        std::uint32_t CfgUnknownExits{};
        std::uint32_t CfgArgumentBoundary{};
        std::uint32_t CfgArgumentVisits{};
        std::uint32_t CfgArgumentEdges{};
        std::uint32_t CfgArgumentUnknownExits{};
        std::uint32_t CfgRcxMask{};
        std::uint32_t CfgRdxMask{};
        std::uint32_t CfgRcxWriteRva{};
        std::uint32_t CfgRdxWriteRva{};
        std::uint32_t LinearBranches{};
        std::uint32_t RcxState{};
        std::uint32_t RdxState{};
        std::uint32_t RcxWriteRva{};
        std::uint32_t RdxWriteRva{};
        std::uint32_t ContextRva{};
        std::uint32_t ContextLength{};
        std::array<std::uint8_t, 32> Context{};
    };

    struct EventLocatorDiagnostics final
    {
        LocatorFailure Failure{LocatorFailure::None};
        std::uint32_t PedMatchCount{};
        std::uint32_t GlobalMatchCount{};
        std::uint32_t DamageMatchCount{};
        std::uint32_t FiveMReceiverPathStatus{};
        std::uint32_t FiveMPedSignatureCount{};
        std::uint32_t FiveMGlobalSignatureCount{};
        std::uint32_t FiveMDamageSignatureCount{};
        std::uint32_t EnhancedReceiverScanLimit{};
        std::uint32_t EnhancedDirectPedCount{};
        std::uint32_t EnhancedDirectGlobalCount{};
        std::uint32_t EnhancedSelectedPedTruncated{};
        std::uint32_t EnhancedSelectedGlobalTruncated{};
        std::uint32_t EnhancedUsedPointerFallback{};
        std::uint32_t EnhancedCorrelationGroupCount{};
        std::uint32_t EnhancedMixedCalleeCount{};
        std::uint32_t EnhancedHybridPedOutgoingZero{};
        std::uint32_t EnhancedHybridGlobalOutgoingZero{};
        std::uint32_t EnhancedHybridPedForwarded{};
        std::uint32_t EnhancedHybridGlobalForwarded{};
        std::uint32_t EnhancedHybridPedAddressDerived{};
        std::uint32_t EnhancedHybridGlobalAddressDerived{};
        std::uint32_t EnhancedHybridAbiSampleCount{};
        std::uint32_t EnhancedHybridCorrelationGroupCount{};
        std::array<std::uint32_t, 3> EnhancedHybridSelectedEntries{};
        std::uint32_t EnhancedHybridSelectedCalleeRva{};
        std::array<std::uint32_t, 3> EnhancedIncomingCallCounts{};
        std::array<std::uint32_t, 3> EnhancedIncomingDecodedCounts{};
        std::array<std::uint32_t, 3> EnhancedIncomingUnresolvedCounts{};
        std::array<std::uint32_t, 3> EnhancedIncomingCfgCounts{};
        std::array<std::uint32_t, 3> EnhancedIncomingCfgArgumentCounts{};
        std::array<std::uint32_t, 3> EnhancedIncomingCfgRdxDataCounts{};
        std::array<std::uint32_t, 3> EnhancedIncomingCfgRdxZeroCounts{};
        std::array<std::uint32_t, 3> EnhancedIncomingCfgUnresolvedCounts{};
        std::array<std::uint32_t, 3> EnhancedIncomingRdxZeroCounts{};
        std::array<std::uint32_t, 3> EnhancedIncomingRdxDataCounts{};
        std::uint32_t EnhancedIncomingCallSampleCount{};
        std::array<EnhancedIncomingCallSample, 18> EnhancedIncomingCallSamples{};
        std::array<EnhancedReceiverAbiSample,
            EnhancedReceiverAbiSampleCapacity> EnhancedHybridAbiSamples{};
        std::uint32_t CEventCountAnchorCount{};
        std::uint32_t CEventStackAnchorCount{};
        std::uint32_t EventTypeAnchorCount{};
        std::uint32_t CEventCountOffset{};
        std::uint32_t CEventStackOffset{};
        std::uint32_t EventTypeVFuncOffset{};
        std::uint32_t EnhancedPeTimeDateStamp{};
        std::uint32_t EnhancedPeCheckSum{};
        std::uint32_t EnhancedPeSizeOfImage{};
        std::uint32_t EnhancedPeSectionCount{};
        std::uint32_t EnhancedExecutableSectionCount{};
        std::array<ExecutableSectionDiagnostic, 96> EnhancedExecutableSections{};
        std::uint32_t EnhancedExecutablePageRangeCount{};
        std::uint64_t EnhancedExecutablePageBytes{};
        std::array<SplitSignatureDiagnostic, 4> EnhancedSplitSignatures{};
        std::uint32_t EnhancedCodeScanRangeCount{};
        std::uint64_t EnhancedCodeScanBytes{};
        std::uint32_t ConstructorEvidenceProbeCount{};
        bool ConstructorEvidenceTruncated{};
        std::uint32_t ConstructorEvidenceCount{};
        std::uint32_t ConstructorEvidenceShown{};
        std::array<ConstructorEvidence, 96> ConstructorEvidenceSamples{};
        std::uint32_t ConstructorUniqueVtables{};
        std::uint32_t ConstructorFamilyGroupCount{};
        std::uint32_t ConstructorFamilyShown{};
        std::array<ConstructorFamilyEvidence, 18> ConstructorFamilies{};
        std::uint32_t ConstructorCallerHits{};
        std::uint32_t ConstructorCallerBoundaries{};
        std::uint32_t ConstructorCallerCfgBoundaries{};
        std::uint32_t ConstructorCallerOmitted{};
        std::uint32_t ConstructorCallerReadFailures{};
        std::uint32_t ConstructorCallerShown{};
        bool ConstructorCallerTruncated{};
        std::array<ConstructorCallerEvidence, 48> ConstructorCallers{};
        bool FocusedAttempted{};
        bool FocusedCoverageLimited{};
        bool FocusedAdmitted{};
        bool FocusedDiagnosticLimited{};
        bool FocusedLiveRecheckAttempted{};
        bool FocusedLiveRecheckPassed{};
        std::uint32_t FocusedCoverageReasons{};
        std::uint32_t FocusedUnreadableProfileFrames{};
        std::uint32_t FocusedDamageRawMatches{};
        std::uint32_t FocusedDamageEntry{};
        std::uint32_t FocusedDamageRecord{};
        std::uint32_t FocusedReferenceHelper{};
        std::uint32_t FocusedDamageDirectMask{};
        std::uint32_t FocusedDamageForwardMask{};
        std::uint32_t FocusedDamageEvidenceMask{};
        std::uint32_t FocusedMissingDependencies{};
        std::array<std::uint32_t, 6> FocusedDamageCallTargets{};
        std::array<FocusedDependencyEvidence, 6> FocusedDependencies{};
        std::uint32_t FocusedLeafLiveFailureMask{};
        std::array<std::array<std::uint8_t, 16>, 4> FocusedTargetPrefixes{};
        std::uint32_t FocusedBlockers{};
        std::array<std::uint32_t, 3> FocusedReceiverMatches{};
        std::array<std::uint32_t, 3> FocusedReceivers{};
        std::array<std::uint32_t, 2> FocusedHelpers{};
        std::array<std::uint32_t, 6> FocusedCallers{};
        std::uint32_t FocusedFamilyMask{};
        std::uint32_t FocusedReverseFrames{};
        std::uint32_t FocusedReverseSingle{};
        std::uint32_t FocusedReverseBoth{};
        std::uint32_t FocusedReverseAnalyzed{};
        std::uint32_t FocusedDamageProfiles{};
        std::uint32_t FocusedDamageShown{};
        std::array<FocusedDamageEvidence, 24> FocusedDamage{};
        std::uint64_t SemanticSnapshotBytes{};
        std::uint32_t SemanticSnapshotFailures{};
        std::uint32_t SemanticRuntimeEntries{};
        std::uint32_t SemanticInvalidEntries{};
        std::uint32_t SemanticOversizeEntries{};
        std::array<std::uint32_t, 4> SemanticSeeds{};
        std::array<std::uint32_t, 4> SemanticAnalyzed{};
        std::array<std::uint32_t, 4> SemanticCandidates{};
        std::uint32_t SemanticInstructionCount{};
        bool SemanticBudgetExceeded{};
        bool SemanticRuntimeTableValid{};
        bool SemanticAuditFailed{};
        bool SemanticAuditAttempted{};
        std::uint32_t SemanticFullHelperPairs{};
        std::uint32_t SemanticShown{};
        std::array<SemanticEndpointEvidence, 32> SemanticEndpoints{};
        std::uint32_t SemanticHelperPairs{};
        std::uint32_t SemanticHelperShown{};
        std::array<SemanticHelperEvidence, 12> SemanticHelpers{};
        std::uint32_t EnhancedTextSectionRva{};
        std::uint32_t EnhancedTextSectionSize{};
        std::uint32_t EnhancedRdataSectionRva{};
        std::uint32_t EnhancedRdataSectionSize{};
        std::uint64_t EnhancedTextSampleHash{};
        std::uint64_t EnhancedRdataSampleHash{};
        std::uint32_t ShvdnConstructorPatternCount{};
        std::uint32_t ShvdnConstructorVtableRva{};
        std::uint32_t ShvdnGetterPatternCount{};
        std::uint32_t ShvdnGetterVFuncOffset{};
        std::uint32_t ShvdnGetterSlotAgrees{};
        std::uint32_t ShvdnConstructorTypeTargetRva{};
        std::uint32_t EnhancedTypeLikeCallPatternCount{};
        std::uint32_t EnhancedTypeLikeCallsiteRva{};
        std::uint32_t EnhancedTypeLikeSlotOffset{};
        std::uint32_t EnhancedSecondarySlotOffset{};
        std::uint32_t EnhancedTypeLikeSavedReturnBranch{};
        std::uint32_t EnhancedRttiReadOnlySectionFound{};
        std::uint32_t EnhancedRttiClassNameMatches{};
        std::uint32_t EnhancedRttiStructNameMatches{};
        std::array<std::uint32_t, 8> EnhancedRttiNameSampleRvas{};
        std::uint32_t CEventStackFunctionMatchCount{};
        std::uint32_t CEventStackAnchorRva{};
        std::uint32_t CEventCountFunctionRva{};
        std::uint32_t CEventCountFunctionSize{};
        std::uint32_t EventTypeFunctionRva{};
        std::uint32_t EventTypeFunctionSize{};
        std::uint32_t EventWalkerCandidateCount{};
        std::uint32_t EventWalkerCandidateRva{};
        std::uint32_t EventWalkerCandidateSize{};
        std::uint32_t TypedEventWalkerCandidateCount{};
        std::uint32_t TypedEventWalkerCandidateRva{};
        std::uint32_t TypedEventWalkerCandidateSize{};
        std::uint32_t DirectCountCallerCount{};
        std::uint32_t DirectEventTypeCallerCount{};
        std::uint32_t RelatedEventWalkerCandidateCount{};
        std::uint32_t GuardFlags{};
        std::uint32_t GuardCFFunctionCount{};
        std::uint32_t GuardLongJumpTargetCount{};
        std::uint32_t GuardAddressTakenIatCount{};
        std::uint32_t EnhancedCandidateDiagnosticCount{};
        std::array<
            EnhancedCandidateDiagnostic,
            EnhancedDiagnosticCandidateCapacity> EnhancedCandidates{};
        std::uint32_t ProducerCandidateCount{};
        std::uint32_t ProducerDiagnosticCount{};
        std::array<
            EnhancedProducerDiagnostic,
            EnhancedProducerDiagnosticCapacity> Producers{};
        std::uint32_t DispatchCallsiteCandidateCount{};
        std::uint32_t DispatchCallsiteDiagnosticCount{};
        std::array<
            EnhancedDispatchCallsiteDiagnostic,
            EnhancedDispatchCallsiteDiagnosticCapacity> DispatchCallsites{};
        std::uint32_t DispatchCalleeCandidateCount{};
        std::uint32_t DispatchCalleeDiagnosticCount{};
        std::array<
            EnhancedDispatchCalleeDiagnostic,
            EnhancedDispatchCalleeDiagnosticCapacity> DispatchCallees{};
        std::uint32_t DispatchForwardCallsiteCandidateCount{};
        std::uint32_t DispatchForwardCallsiteDiagnosticCount{};
        std::array<
            EnhancedDispatchForwardCallsiteDiagnostic,
            EnhancedDispatchForwardCallsiteDiagnosticCapacity> DispatchForwardCallsites{};
        std::uint32_t DispatchForwardCalleeCandidateCount{};
        std::uint32_t DispatchForwardCalleeDiagnosticCount{};
        std::array<
            EnhancedDispatchForwardCalleeDiagnostic,
            EnhancedDispatchForwardCalleeDiagnosticCapacity> DispatchForwardCallees{};
        std::uint32_t EventConsumerCallsiteCandidateCount{};
        std::uint32_t EventConsumerCallsiteDiagnosticCount{};
        std::array<
            EnhancedEventConsumerCallsiteDiagnostic,
            EnhancedEventConsumerCallsiteDiagnosticCapacity> EventConsumerCallsites{};
        std::uint32_t EventConsumerCandidateCount{};
        std::uint32_t EventConsumerDiagnosticCount{};
        std::array<
            EnhancedEventConsumerDiagnostic,
            EnhancedEventConsumerDiagnosticCapacity> EventConsumers{};
        std::uint32_t VirtualSlotCandidateCount{};
        std::uint32_t VirtualSlotDiagnosticCount{};
        std::array<
            EnhancedVirtualSlotDiagnostic,
            EnhancedVirtualSlotDiagnosticCapacity> VirtualSlots{};
        std::uint32_t VirtualSlotCallsiteCandidateCount{};
        std::uint32_t VirtualSlotCallsiteDiagnosticCount{};
        std::array<
            EnhancedVirtualSlotCallsiteDiagnostic,
            EnhancedVirtualSlotCallsiteDiagnosticCapacity> VirtualSlotCallsites{};
        std::uint32_t EnhancedSelectedPathDiagnosticCount{};
        std::array<EnhancedSelectedPathDiagnostic,
            EnhancedSelectedPathDiagnosticCapacity> EnhancedSelectedPaths{};
        std::uint32_t EnhancedCallEvidenceCandidateCount{};
        std::uint32_t EnhancedCallEvidenceDiagnosticCount{};
        std::uint32_t EnhancedCallDecoderStopCount{};
        std::array<EnhancedCallEvidence,
            EnhancedCallEvidenceCapacity> EnhancedCallEvidenceSamples{};
        std::uint32_t EnhancedVirtualCallCandidateCount{};
        std::uint32_t EnhancedVirtualCallDiagnosticCount{};
        std::uint32_t EnhancedVirtualCallDecoderStops{};
        std::uint32_t EnhancedDecoderStopOwnerRva{};
        std::uint32_t EnhancedDecoderStopRva{};
        std::uint32_t EnhancedDecoderStopReason{};
        std::uint32_t EnhancedDecoderStopByteCount{};
        std::array<std::uint8_t, 15> EnhancedDecoderStopBytes{};
        std::array<EnhancedVirtualCallEvidence,
            EnhancedVirtualCallEvidenceCapacity> EnhancedVirtualCalls{};
        EnhancedStackPathEvidence EnhancedStackPath{};
        EnhancedControlFlowEvidence EnhancedControlFlow{};
        EnhancedControlFlowEvidence EnhancedCountControlFlow{};
        EnhancedControlFlowEvidence EnhancedTypeControlFlow{};
        std::uint32_t RttiEventTypeCandidateCount{};
        std::uint32_t RttiEventTypeDiagnosticCount{};
        std::array<
            EnhancedRttiEventTypeDiagnostic,
            EnhancedRttiEventTypeDiagnosticCapacity> RttiEventTypes{};
    };

    struct EventLocatorResult final
    {
        bool UsedFallback{};
        Status State{Status::HookNotFound};
        EventHookTargets Targets{};
        EventLocatorDiagnostics Diagnostics{};
        Configuration::EventLayout Layout{};
    };

    void LocateEventHooks(EventLocatorResult& result,
        const Configuration::EventLayout* candidate = nullptr) noexcept;
    [[nodiscard]] bool FindHiddenLayout(Configuration::EventLayout& layout) noexcept;
    [[nodiscard]] std::uint32_t RecheckFocusedLeafDependencies(EventLocatorDiagnostics& diagnostics) noexcept;
}