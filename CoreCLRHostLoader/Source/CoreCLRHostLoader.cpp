#include "CoreCLRHostLoader.hpp"
#include <atomic>
#include <algorithm>

namespace
{
    enum class HostPhase : unsigned { Waiting, Starting, Active, Revoked };
    std::atomic<HMODULE> Module{};
    std::atomic<HostPhase> Phase{HostPhase::Waiting};

    struct UserNotification final
    {
        std::uint32_t Color{};
        std::array<wchar_t, CoreCLRHostLoader::UserNotificationCapacity> Text{};
    };
    SRWLOCK NotificationGate = SRWLOCK_INIT;
    std::array<UserNotification, 64> Notifications{};
    std::size_t NotificationHead{}, NotificationCount{};

    void ScriptMain()
    {
        using namespace CoreCLRHostLoader;
        HMODULE module = Module.load(std::memory_order_acquire);
        if (!module) return;
        auto expected = HostPhase::Waiting;
        if (Phase.compare_exchange_strong(expected, HostPhase::Starting))
        {
            HMODULE pinned{};
            if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_PIN,
                reinterpret_cast<LPCWSTR>(&ScriptMain), &pinned))
            {
                RevokeHostAuthority();
                return;
            }
            expected = HostPhase::Starting;
            if (!Phase.compare_exchange_strong(expected, HostPhase::Active)) return;
        }
        if (HostAcceptingWork()) RunHost(module);
    }
}

namespace CoreCLRHostLoader
{
    bool HostAcceptingWork() noexcept { return Phase.load(std::memory_order_acquire) == HostPhase::Active; }
    void RevokeHostAuthority() noexcept { Phase.store(HostPhase::Revoked, std::memory_order_release); }
}

extern "C" __declspec(dllexport) const CoreCLRHostLoader::HostServices* WINAPI
CCHL_GetServices(std::uint32_t size, std::uint32_t version) noexcept
{
    using namespace CoreCLRHostLoader;
    const auto& services = ServiceTable();
    return size == services.Size && version == services.Version && ServicesReady() ? &services : nullptr;
}

extern "C" __declspec(dllexport) std::uint32_t WINAPI CCHL_IsAvailableV1() noexcept
{
    return CoreCLRHostLoader::ServiceTable().IsAvailable();
}

extern "C" __declspec(dllexport) CoreCLRHostLoader::IniStatus WINAPI
CCHL_IniSyncV1(CoreCLRHostLoader::IniRequestV1* request) noexcept
{
    return CoreCLRHostLoader::ServiceTable().SyncIni(request);
}

extern "C" __declspec(dllexport) std::uint32_t WINAPI CCHL_PostUserNotification(
    std::uint32_t color, const wchar_t* text, std::uint32_t length) noexcept
{
    using namespace CoreCLRHostLoader;
    if (!HostAcceptingWork() || !text || !length || length >= UserNotificationCapacity ||
        color > std::to_underlying(UserNotificationColor::White)) return 0;
    AcquireSRWLockExclusive(&NotificationGate);
    std::uint32_t accepted{};
    if (HostAcceptingWork() && NotificationCount < Notifications.size())
    {
        auto& item = Notifications[(NotificationHead + NotificationCount) % Notifications.size()];
        item.Color = color;
        std::copy_n(text, length, item.Text.data());
        item.Text[length] = L'\0';
        ++NotificationCount;
        accepted = 1;
    }
    ReleaseSRWLockExclusive(&NotificationGate);
    return accepted;
}

extern "C" __declspec(dllexport) std::uint32_t WINAPI CCHL_TakeUserNotification(
    std::uint32_t* color, wchar_t* text, std::uint32_t capacity) noexcept
{
    using namespace CoreCLRHostLoader;
    if (!HostAcceptingWork() || !color || !text || capacity < UserNotificationCapacity ||
        !TryAcquireSRWLockExclusive(&NotificationGate)) return 0;
    std::uint32_t available{};
    if (HostAcceptingWork() && NotificationCount)
    {
        auto& item = Notifications[NotificationHead];
        *color = item.Color;
        std::copy_n(item.Text.data(), UserNotificationCapacity, text);
        item = {};
        NotificationHead = (NotificationHead + 1) % Notifications.size();
        --NotificationCount;
        available = 1;
    }
    ReleaseSRWLockExclusive(&NotificationGate);
    return available;
}

BOOL WINAPI DllMain(HMODULE module, DWORD reason, LPVOID reserved)
{
    using namespace CoreCLRHostLoader;
    if (reason == DLL_PROCESS_ATTACH)
    {
        Module.store(module, std::memory_order_release);
        DisableThreadLibraryCalls(module);
        RegisterScript(module, &ScriptMain);
    }
    else if (reason == DLL_PROCESS_DETACH)
    {
        const auto previous = Phase.exchange(HostPhase::Revoked, std::memory_order_acq_rel);
        if (!reserved && previous == HostPhase::Waiting) UnregisterScript(module);
    }
    return TRUE;
}