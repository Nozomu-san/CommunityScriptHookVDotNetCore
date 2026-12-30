#include "CoreCLRHostLoader.hpp"
#include "ScriptHookV.hpp"
#include <algorithm>
#include <bit>
#include <cmath>
#include <cstring>
#include <initializer_list>

namespace
{
    using namespace CoreCLRHostLoader;
    [[nodiscard]]
    bool IsExecutableAddress(std::uint64_t rawAddress) noexcept
    {
        if (rawAddress == 0)
        {
            return false;
        }

        MEMORY_BASIC_INFORMATION information{};
        if (VirtualQuery(
                reinterpret_cast<const void*>(
                    static_cast<std::uintptr_t>(rawAddress)),
                &information,
                sizeof(information)) == 0 ||
            information.State != MEM_COMMIT ||
            (information.Protect & (PAGE_GUARD | PAGE_NOACCESS)) != 0)
        {
            return false;
        }

        const DWORD protection = information.Protect & 0xFFu;
        return protection == PAGE_EXECUTE ||
            protection == PAGE_EXECUTE_READ ||
            protection == PAGE_EXECUTE_READWRITE ||
            protection == PAGE_EXECUTE_WRITECOPY;
    }

    [[nodiscard]]
    bool TryInvokeInt32FunctionOnePointer(
        std::uint64_t rawAddress,
        std::uint64_t rawArgument,
        std::uint64_t& rawResult) noexcept
    {
        if (!IsExecutableAddress(rawAddress))
        {
            return false;
        }

        using function_type =
            std::int32_t(__stdcall*)(std::uintptr_t);
        const auto function =
            reinterpret_cast<function_type>(
                static_cast<std::uintptr_t>(rawAddress));

        __try
        {
            const std::int32_t value = function(
                static_cast<std::uintptr_t>(rawArgument));
            rawResult = static_cast<std::uint64_t>(
                static_cast<std::uint32_t>(value));
            return true;
        }
        __except (EXCEPTION_EXECUTE_HANDLER)
        {
            rawResult = 0;
            return false;
        }
    }

    enum class GuardedInvokeResult : std::uint8_t
    {
        Success,
        GuardRejected,
        FunctionFault
    };

    [[nodiscard]]
    bool TryReadGuardValue(
        std::uint64_t rawAddress,
        std::uint64_t width,
        std::uint64_t& value) noexcept
    {
        value = 0;
        if (rawAddress == 0)
        {
            return false;
        }

        const auto address = static_cast<std::uintptr_t>(rawAddress);
        __try
        {
            switch (width)
            {
            case 1:
                value = *reinterpret_cast<const std::uint8_t*>(address);
                return true;
            case 2:
                value = *reinterpret_cast<const std::uint16_t*>(address);
                return true;
            case 4:
                value = *reinterpret_cast<const std::uint32_t*>(address);
                return true;
            case 8:
                value = *reinterpret_cast<const std::uint64_t*>(address);
                return true;
            default:
                return false;
            }
        }
        __except (EXCEPTION_EXECUTE_HANDLER)
        {
            value = 0;
            return false;
        }
    }

    [[nodiscard]]
    bool GuardMatches(
        std::uint64_t rawAddress,
        std::uint64_t mask,
        std::uint64_t expected,
        std::uint64_t width) noexcept
    {
        std::uint64_t value = 0;
        return TryReadGuardValue(rawAddress, width, value) &&
            (value & mask) == expected;
    }

    [[nodiscard]]
    GuardedInvokeResult TryInvokeInt32FunctionOneGuardedObjectPointer(
        std::uint64_t rawAddress,
        std::uint64_t rawArgument,
        std::uint64_t firstGuardAddress,
        std::uint64_t firstGuardMask,
        std::uint64_t firstGuardExpected,
        std::uint64_t firstGuardWidth,
        std::uint64_t secondGuardAddress,
        std::uint64_t secondGuardMask,
        std::uint64_t secondGuardExpected,
        std::uint64_t secondGuardWidth,
        std::uint64_t& rawResult) noexcept
    {
        rawResult = 0;
        if (!IsExecutableAddress(rawAddress) ||
            rawArgument == 0 ||
            firstGuardAddress == 0)
        {
            return GuardedInvokeResult::FunctionFault;
        }

        if (!GuardMatches(
                firstGuardAddress,
                firstGuardMask,
                firstGuardExpected,
                firstGuardWidth))
        {
            return GuardedInvokeResult::GuardRejected;
        }

        if (secondGuardAddress != 0 &&
            !GuardMatches(
                secondGuardAddress,
                secondGuardMask,
                secondGuardExpected,
                secondGuardWidth))
        {
            return GuardedInvokeResult::GuardRejected;
        }

        std::uintptr_t firstMethod = 0;
        __try
        {
            firstMethod = **reinterpret_cast<const std::uintptr_t* const*>(
                static_cast<std::uintptr_t>(rawArgument));
        }
        __except (EXCEPTION_EXECUTE_HANDLER)
        {
            return GuardedInvokeResult::GuardRejected;
        }

        if (!IsExecutableAddress(
                static_cast<std::uint64_t>(firstMethod)))
        {
            return GuardedInvokeResult::GuardRejected;
        }

        using function_type =
            std::int32_t(__stdcall*)(std::uintptr_t);
        const auto function =
            reinterpret_cast<function_type>(
                static_cast<std::uintptr_t>(rawAddress));

        __try
        {
            const std::int32_t value = function(
                static_cast<std::uintptr_t>(rawArgument));
            rawResult = static_cast<std::uint64_t>(
                static_cast<std::uint32_t>(value));
            return GuardedInvokeResult::Success;
        }
        __except (EXCEPTION_EXECUTE_HANDLER)
        {
            rawResult = 0;
            return GuardedInvokeResult::FunctionFault;
        }
    }


    enum class ReferenceMode : std::uint64_t { Delete = 0, Relinquish = 1, Detach = 2 };

    struct ReferenceFunctions
    {
        std::uint64_t Resolver;
        std::uint64_t Attach;
        std::uint64_t Detach;
        std::uint64_t Combined;
    };

    bool ValidReferenceFunctions(const ReferenceFunctions& f) noexcept
    {
        return f.Combined <= 1 && IsExecutableAddress(f.Resolver) &&
            IsExecutableAddress(f.Attach) &&
            (f.Combined != 0 || IsExecutableAddress(f.Detach));
    }

    void* ResolveReference(const ReferenceFunctions& f, std::int32_t handle)
    {
        using Resolver = void* (__stdcall*)(std::int32_t);
        return reinterpret_cast<Resolver>(static_cast<std::uintptr_t>(f.Resolver))(handle);
    }

    void AssignReference(const ReferenceFunctions& f, void** slot, void* value)
    {
        using Assign = void (__stdcall*)(void*, void*);
        const auto attach = reinterpret_cast<Assign>(static_cast<std::uintptr_t>(f.Attach));
        if (f.Combined != 0)
        {
            attach(slot, value);
            return;
        }
        if (*slot == value) return;
        if (*slot != nullptr)
            reinterpret_cast<Assign>(static_cast<std::uintptr_t>(f.Detach))(*slot, slot);
        *slot = value;
        if (value != nullptr) attach(value, slot);
    }

    NativeCallStatus BindNativeResult(NativeCallMailbox& request) noexcept
    {
        if (request.ArgumentCount < 6 || request.RequestedResultCount != 2 || request.Target == 0)
            return NativeCallStatus::InvalidRequest;
        const auto count = request.ArgumentCount - 5;
        const ReferenceFunctions f{.Resolver = request.Arguments[count + 1], .Attach = request.Arguments[count + 2],
            .Detach = request.Arguments[count + 3], .Combined = request.Arguments[count + 4]};
        auto** slot = reinterpret_cast<void**>(static_cast<std::uintptr_t>(request.Arguments[count]));
        if (slot == nullptr || !ValidReferenceFunctions(f)) return NativeCallStatus::InvalidRequest;
        request.Results[1] = 2;
        __try
        {
            if (*slot != nullptr) return NativeCallStatus::InvalidRequest;
            nativeInit(request.Target);
            for (std::uint16_t i = 0; i < count; ++i) nativePush64(request.Arguments[i]);
            const auto* result = nativeCall();
            if (result == nullptr) return NativeCallStatus::NativeReturnedNull;
            const auto handle = static_cast<std::int32_t>(result[0]);
            request.Results[0] = static_cast<std::uint32_t>(handle);
            if (handle == 0)
            {
                request.Results[1] = 1;
                return NativeCallStatus::Success;
            }
            if (handle < 0) return NativeCallStatus::GuardRejected;
            void* object = ResolveReference(f, handle);
            if (object == nullptr) return NativeCallStatus::GuardRejected;
            AssignReference(f, slot, object);
            if (*slot != object || ResolveReference(f, handle) != object)
                return NativeCallStatus::GuardRejected;
            request.Results[1] = 0;
            return NativeCallStatus::Success;
        }
        __except (EXCEPTION_EXECUTE_HANDLER)
        {
            return NativeCallStatus::FunctionFault;
        }
    }

    NativeCallStatus ResolveBoundNative(NativeCallMailbox& request) noexcept
    {
        if (request.ArgumentCount != 8 || request.RequestedResultCount != 1)
            return NativeCallStatus::InvalidRequest;
        const auto handle = static_cast<std::int32_t>(request.Arguments[0]);
        auto** slot = reinterpret_cast<void**>(static_cast<std::uintptr_t>(request.Arguments[1]));
        const ReferenceFunctions f{.Resolver = request.Arguments[2], .Attach = request.Arguments[3],
            .Detach = request.Arguments[4], .Combined = request.Arguments[5]};
        const auto mode = static_cast<ReferenceMode>(request.Arguments[6]);
        const auto rejectPredicate = request.Arguments[7];
        if (handle <= 0 || slot == nullptr || !ValidReferenceFunctions(f) ||
            (mode != ReferenceMode::Delete && mode != ReferenceMode::Relinquish && mode != ReferenceMode::Detach) ||
            (mode != ReferenceMode::Detach && request.Target == 0)) return NativeCallStatus::InvalidRequest;
        request.Results[0] = 2;
        __try
        {
            void* object = *slot;
            if (object == nullptr)
            {
                request.Results[0] = 1;
                return NativeCallStatus::Success;
            }
            if (ResolveReference(f, handle) != object) return NativeCallStatus::GuardRejected;
            if (mode == ReferenceMode::Detach)
            {
                AssignReference(f, slot, nullptr);
                if (*slot != nullptr) return NativeCallStatus::GuardRejected;
                request.Results[0] = 0;
                return NativeCallStatus::Success;
            }
            if (rejectPredicate != 0)
            {
                nativeInit(rejectPredicate);
                nativePush64(static_cast<std::uint32_t>(handle));
                const auto* rejected = nativeCall();
                if (rejected == nullptr) return NativeCallStatus::GuardRejected;
                if (rejected[0] != 0)
                {
                    request.Results[0] = 3;
                    return NativeCallStatus::Success;
                }
            }
            if (*slot != object || ResolveReference(f, handle) != object)
                return NativeCallStatus::GuardRejected;
            std::int32_t temporary = handle;
            nativeInit(request.Target);
            nativePush64(reinterpret_cast<std::uintptr_t>(&temporary));
            const auto* result = nativeCall();
            if (result == nullptr) return NativeCallStatus::NativeReturnedNull;
            if (*slot == nullptr)
            {
                request.Results[0] = 0;
                return NativeCallStatus::Success;
            }
            if (mode != ReferenceMode::Relinquish || temporary != 0 || *slot != object)
                return NativeCallStatus::GuardRejected;
            AssignReference(f, slot, nullptr);
            if (*slot != nullptr) return NativeCallStatus::GuardRejected;
            request.Results[0] = 0;
            return NativeCallStatus::Success;
        }
        __except (EXCEPTION_EXECUTE_HANDLER)
        {
            return NativeCallStatus::FunctionFault;
        }
    }


}

namespace CoreCLRHostLoader
{
    void RegisterScript(HMODULE module, void (*entry)()) { scriptRegister(module, entry); }
    void UnregisterScript(HMODULE module) { scriptUnregister(module); }
    void YieldScript() { scriptWait(0); }

    void ExecuteNative(NativeCallMailbox& request) noexcept
    {
        std::ranges::fill(request.Results, 0);
        NativeCallStatus status = NativeCallStatus::Success;
        if (request.Size != sizeof(NativeCallMailbox))
        {
            status = NativeCallStatus::InvalidRequest;
        }
        else if (request.ArgumentCount > MaximumNativeArguments)
        {
            status = NativeCallStatus::TooManyArguments;
        }
        else if (request.RequestedResultCount > MaximumNativeResults)
        {
            status = NativeCallStatus::TooManyResults;
        }
        else if (request.Operation == HostCallOperation::ScriptNative && request.Target != 0)
        {
            nativeInit(request.Target);
            for (std::uint32_t index = 0;
                 index < request.ArgumentCount;
                 ++index)
            {
                nativePush64(request.Arguments[index]);
            }

            const std::uint64_t* result = nativeCall();
            if (result == nullptr)
            {
                status = NativeCallStatus::NativeReturnedNull;
            }
            else
            {
                for (std::uint32_t index = 0;
                     index < request.RequestedResultCount;
                     ++index)
                {
                    request.Results[index] = result[index];
                }
            }
        }
        else if (
            request.Operation ==
                HostCallOperation::Int32FunctionOnePointer)
        {
            if (request.ArgumentCount != 1 ||
                request.RequestedResultCount != 1 ||
                request.Target == 0 ||
                request.Arguments[0] == 0)
            {
                status = NativeCallStatus::InvalidRequest;
            }
            else if (!TryInvokeInt32FunctionOnePointer(
                         request.Target,
                         request.Arguments[0],
                         request.Results[0]))
            {
                status = NativeCallStatus::FunctionFault;
            }
        }
        else if (
            request.Operation ==
                HostCallOperation::Int32FunctionOneGuardedObjectPointer)
        {
            if (request.ArgumentCount != 9 ||
                request.RequestedResultCount != 1 ||
                request.Target == 0 ||
                request.Arguments[0] == 0 ||
                request.Arguments[1] == 0)
            {
                status = NativeCallStatus::InvalidRequest;
            }
            else
            {
                const GuardedInvokeResult invoke =
                    TryInvokeInt32FunctionOneGuardedObjectPointer(
                        request.Target,
                        request.Arguments[0],
                        request.Arguments[1],
                        request.Arguments[2],
                        request.Arguments[3],
                        request.Arguments[4],
                        request.Arguments[5],
                        request.Arguments[6],
                        request.Arguments[7],
                        request.Arguments[8],
                        request.Results[0]);

                if (invoke == GuardedInvokeResult::GuardRejected)
                {
                    status = NativeCallStatus::GuardRejected;
                }
                else if (invoke == GuardedInvokeResult::FunctionFault)
                {
                    status = NativeCallStatus::FunctionFault;
                }
            }
        }
        else if (request.Operation == HostCallOperation::BindNativeResult)
        {
            status = BindNativeResult(request);
        }
        else if (request.Operation == HostCallOperation::ResolveBoundNative)
        {
            status = ResolveBoundNative(request);
        }
        else
        {
            status = NativeCallStatus::InvalidRequest;
        }

        std::atomic_ref(request.Status).store(std::to_underlying(status), std::memory_order_release);
    }
}

namespace
{
    struct HudCommand final
    {
        std::uint32_t Kind{};
        float X{}, Y{}, Width{}, Height{}, Scale{};
        std::uint32_t R{}, G{}, B{}, A{};
        char Text[96]{};
    };

    static_assert(sizeof(HudCommand) == 136);
    static_assert(offsetof(HudCommand, Text) == 40);
    constexpr std::size_t HudCapacity = 32;
    struct HudSnapshot final
    {
        std::array<HudCommand, HudCapacity> Commands{};
        std::uint32_t Count{};
        bool DisableControls{};
        ULONGLONG Deadline{};
    };

    SRWLOCK HudGate = SRWLOCK_INIT;
    HudSnapshot Hud{};
    std::uint64_t HudOwner{}, HudGeneration{};

    bool ValidUnit(float value) noexcept
    { return std::isfinite(value) && value >= 0.f && value <= 1.f; }

    bool ValidHud(const HudCommand& item) noexcept
    {
        if (item.Kind > 1 || !ValidUnit(item.X) || !ValidUnit(item.Y) ||
            !ValidUnit(item.Width) || !ValidUnit(item.Height) ||
            item.R > 255 || item.G > 255 || item.B > 255 || item.A > 255) return false;
        if (!item.Kind) return item.Width > 0.f && item.Height > 0.f;
        return std::isfinite(item.Scale) && item.Scale >= .10f && item.Scale <= .65f &&
            item.Width > item.X && std::memchr(item.Text, 0, sizeof(item.Text)) != nullptr &&
            std::strchr(item.Text, '~') == nullptr;
    }

    std::uint64_t HudFloat(float value) noexcept { return std::bit_cast<std::uint32_t>(value); }
    std::uint64_t HudString(const char* value) noexcept
    { return reinterpret_cast<std::uintptr_t>(value); }

    void HudNative(std::uint64_t hash, std::initializer_list<std::uint64_t> args) noexcept
    {
        nativeInit(hash);
        for (const auto value : args) nativePush64(value);
        static_cast<void>(nativeCall());
    }

    bool HudForeground() noexcept
    {
        DWORD pid{};
        const auto window = GetForegroundWindow();
        return window && GetWindowThreadProcessId(window, &pid) && pid == GetCurrentProcessId();
    }
}

extern "C" __declspec(dllexport) std::uint64_t WINAPI CCHL_AcquireHudOverlay() noexcept
{
    if (!CoreCLRHostLoader::HostAcceptingWork()) return 0;
    AcquireSRWLockExclusive(&HudGate);
    if (!HudOwner) HudOwner = ++HudGeneration;
    else { ReleaseSRWLockExclusive(&HudGate); return 0; }
    Hud = {};
    const auto owner = HudOwner;
    ReleaseSRWLockExclusive(&HudGate);
    return owner;
}

extern "C" __declspec(dllexport) std::uint32_t WINAPI CCHL_StageHudOverlay(
    std::uint64_t owner, const HudCommand* commands, std::uint32_t count, std::uint32_t disableControls) noexcept
{
    if (!owner || count > HudCapacity || disableControls > 1 ||
        !CoreCLRHostLoader::HostAcceptingWork() || (count && !commands)) return 0;
    HudSnapshot next{};
    next.Count = count;
    next.DisableControls = disableControls != 0;
    next.Deadline = GetTickCount64() + (count ? 1500ull : 200ull);
    SIZE_T copied{};
    if (count && (!ReadProcessMemory(GetCurrentProcess(), commands, next.Commands.data(),
        count * sizeof(HudCommand), &copied) || copied != count * sizeof(HudCommand))) return 0;
    for (std::uint32_t i = 0; i < count; ++i)
        if (!ValidHud(next.Commands[i])) return 0;
    AcquireSRWLockExclusive(&HudGate);
    const bool valid = owner == HudOwner && CoreCLRHostLoader::HostAcceptingWork();
    if (valid) Hud = next;
    ReleaseSRWLockExclusive(&HudGate);
    return valid ? 1u : 0u;
}

extern "C" __declspec(dllexport) std::uint32_t WINAPI CCHL_TouchHudOverlay(std::uint64_t owner) noexcept
{
    if (!owner || !CoreCLRHostLoader::HostAcceptingWork()) return 0;
    AcquireSRWLockExclusive(&HudGate);
    const bool valid = owner == HudOwner;
    if (valid) Hud.Deadline = GetTickCount64() + (Hud.Count ? 1500ull : 200ull);
    ReleaseSRWLockExclusive(&HudGate);
    return valid ? 1u : 0u;
}

extern "C" __declspec(dllexport) void WINAPI CCHL_ReleaseHudOverlay(std::uint64_t owner) noexcept
{
    AcquireSRWLockExclusive(&HudGate);
    if (owner && owner == HudOwner) { Hud = {}; HudOwner = 0; }
    ReleaseSRWLockExclusive(&HudGate);
}

void CoreCLRHostLoader::RenderHudOverlay() noexcept
{
    if (!HostAcceptingWork()) return;
    HudSnapshot frame{};
    AcquireSRWLockShared(&HudGate);
    if (HudOwner && GetTickCount64() < Hud.Deadline) frame = Hud;
    ReleaseSRWLockShared(&HudGate);
    if ((!frame.Count && !frame.DisableControls) || !HudForeground()) return;
    if (frame.DisableControls)
    {
        HudNative(0x5F4B6931816E599BULL, {0});
        HudNative(0x5F4B6931816E599BULL, {2});
    }
    for (std::uint32_t i = 0; i < frame.Count; ++i)
    {
        const auto& item = frame.Commands[i];
        if (item.Kind == 0)
        {
            HudNative(0x3A618A217E5154F0ULL, {HudFloat(item.X), HudFloat(item.Y),
                HudFloat(item.Width), HudFloat(item.Height), item.R, item.G, item.B, item.A, 0});
            continue;
        }
        HudNative(0x66E0276CC5F6B9DAULL, {0});
        HudNative(0x07C837F9A01C34C9ULL, {HudFloat(item.Scale), HudFloat(item.Scale)});
        HudNative(0xBE6B23FFA53FB442ULL, {item.R, item.G, item.B, item.A});
        HudNative(0x038C1F517D7FDCF8ULL, {1});
        HudNative(0xC02F4DBFB51D988BULL, {0});
        HudNative(0x6B3C4650BC8BEE47ULL, {0});
        HudNative(0x4E096588B13FFECAULL, {1});
        HudNative(0x63145D9C883A1A70ULL, {HudFloat(item.X), HudFloat(item.Width)});
        HudNative(0x465C84BC39F1C351ULL, {0, 0, 0, 0, 0});
        HudNative(0x441603240D202FA6ULL, {0, 0, 0, 0, 0});
        HudNative(0x25FBB336DF1804CBULL, {HudString("STRING")});
        HudNative(0x6C188BE134E074AAULL, {HudString(item.Text)});
        HudNative(0xCD015E5BB0D96A57ULL, {HudFloat(item.X), HudFloat(item.Y), 0});
    }
}