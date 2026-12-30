#include "Configuration.hpp"
#include "EventHook.hpp"
#include "EventLocator.hpp"
#include "EventQueue.hpp"

#include <Windows.h>
#include <MinHook.h>
#include <winver.h>

#pragma comment(lib, "User32.lib")

#include <algorithm>
#include <array>
#include <bit>
#include <atomic>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <cmath>
#include <iterator>
#include <limits>
#include <cstdio>
#include <cwchar>
#include <memory>
#include <mutex>
#include <new>
#include <optional>
#include <span>
#include <string_view>
#include <utility>

namespace
{
    using namespace CEventGenerator;
    using EventDispatch = void* (*)(void*, void*);
    using DamageDispatch = void (*)(void*, void*, std::uint32_t, std::uint32_t, bool);

    struct DamageProcessData final
    {
        void* Culprit{};
        float BaseDamage{};
        std::uint32_t Weapon{};
    };

    static_assert(offsetof(DamageProcessData, BaseDamage) == 8);
    static_assert(offsetof(DamageProcessData, Weapon) == 12);
    static_assert(sizeof(DamageProcessData) == 16);

    using DamageProcessDispatch = bool (*)(
        DamageProcessData*,
        void*,
        std::uintptr_t,
        std::uintptr_t,
        std::uintptr_t,
        std::uintptr_t);
    using GetEventId = std::int32_t(__fastcall*)(void*);
    using GetEventArguments = bool(__fastcall*)(void*, void*, std::size_t);
    using GetEventEntity = void* (__fastcall*)(void*);

    constexpr std::uint32_t EmptyDetailedEventId = 0xFFFFFFFFu;
    constexpr std::size_t DetailedEventIdCapacity = 24;
    constexpr std::size_t CaptureEventIdCapacity = 512;
    constexpr std::uint8_t ReactionStreamMask = 1u << 0;
    constexpr std::uint8_t GroupStreamMask = 1u << 1;
    constexpr std::uint8_t GlobalStreamMask = 1u << 2;
    constexpr std::size_t DetailedEventProbeCapacity = 128;
    constexpr std::size_t AimEventProbeCapacity = 288;
    constexpr std::size_t AimGroupProbeCapacity = 288;
    constexpr std::size_t RecentDamageContextCapacity = 32;

    constexpr std::uint32_t CatalogEventCacheMiss = 0xFFFFFFFFu;
    constexpr std::size_t CatalogVtableCacheCapacity = 256;

    using namespace std::string_view_literals;

    constexpr auto CatalogEventNames = std::to_array<std::string_view>({
        "CEventAcquaintancePed"sv,
        "CEventAcquaintancePedDead"sv,
        "CEventAcquaintancePedDislike"sv,
        "CEventAcquaintancePedHate"sv,
        "CEventAcquaintancePedLike"sv,
        "CEventAcquaintancePedWanted"sv,
        "CEventAgitated"sv,
        "CEventAgitatedAction"sv,
        "CEventCallForCover"sv,
        "CEventCarUndriveable"sv,
        "CEventClimbLadderOnRoute"sv,
        "CEventClimbNavMeshOnRoute"sv,
        "CEventCombatTaunt"sv,
        "CEventCommunicateEvent"sv,
        "CEventCopCarBeingStolen"sv,
        "CEventCrimeCryForHelp"sv,
        "CEventCrimeReported"sv,
        "CEventDamage"sv,
        "CEventDataDecisionMaker"sv,
        "CEventDataFileMounter"sv,
        "CEventDataResponseAggressiveRubberneck"sv,
        "CEventDataResponseDeferToScenarioPointFlags"sv,
        "CEventDataResponseFriendlyAimedAt"sv,
        "CEventDataResponseFriendlyNearMiss"sv,
        "CEventDataResponsePlayerDeath"sv,
        "CEventDataResponsePoliceTaskWanted"sv,
        "CEventDataResponseSwatTaskWanted"sv,
        "CEventDataResponseTask"sv,
        "CEventDataResponseTaskAgitated"sv,
        "CEventDataResponseTaskCombat"sv,
        "CEventDataResponseTaskCower"sv,
        "CEventDataResponseTaskCrouch"sv,
        "CEventDataResponseTaskDuckAndCover"sv,
        "CEventDataResponseTaskEscapeBlast"sv,
        "CEventDataResponseTaskEvasiveStep"sv,
        "CEventDataResponseTaskExhaustedFlee"sv,
        "CEventDataResponseTaskExplosion"sv,
        "CEventDataResponseTaskFlee"sv,
        "CEventDataResponseTaskFlyAway"sv,
        "CEventDataResponseTaskGrowlAndFlee"sv,
        "CEventDataResponseTaskGunAimedAt"sv,
        "CEventDataResponseTaskHandsUp"sv,
        "CEventDataResponseTaskHeadTrack"sv,
        "CEventDataResponseTaskLeaveCarAndFlee"sv,
        "CEventDataResponseTaskScenarioFlee"sv,
        "CEventDataResponseTaskSharkAttack"sv,
        "CEventDataResponseTaskShockingEventBackAway"sv,
        "CEventDataResponseTaskShockingEventGoto"sv,
        "CEventDataResponseTaskShockingEventHurryAway"sv,
        "CEventDataResponseTaskShockingEventReact"sv,
        "CEventDataResponseTaskShockingEventReactToAircraft"sv,
        "CEventDataResponseTaskShockingEventStopAndStare"sv,
        "CEventDataResponseTaskShockingEventThreatResponse"sv,
        "CEventDataResponseTaskShockingEventWatch"sv,
        "CEventDataResponseTaskShockingNiceCar"sv,
        "CEventDataResponseTaskShockingPoliceInvestigate"sv,
        "CEventDataResponseTaskThreat"sv,
        "CEventDataResponseTaskTurnToFace"sv,
        "CEventDataResponseTaskWalkAway"sv,
        "CEventDataResponseTaskWalkRoundEntity"sv,
        "CEventDataResponseTaskWalkRoundFire"sv,
        "CEventDeadPedFound"sv,
        "CEventDeath"sv,
        "CEventDecisionMakerResponse"sv,
        "CEventDisturbance"sv,
        "CEventDraggedOutCar"sv,
        "CEventEditableResponse"sv,
        "CEventEncroachingPed"sv,
        "CEventEntityDamaged"sv,
        "CEventEntityDestroyed"sv,
        "CEventExplosion"sv,
        "CEventExplosionHeard"sv,
        "CEventFireNearby"sv,
        "CEventFootStepHeard"sv,
        "CEventFriendlyAimedAt"sv,
        "CEventFriendlyFireNearMiss"sv,
        "CEventGetOutOfWater"sv,
        "CEventGivePedTask"sv,
        "CEventGroupScriptAI"sv,
        "CEventGroupScriptNetwork"sv,
        "CEventGunAimedAt"sv,
        "CEventGunShot"sv,
        "CEventGunShotBulletImpact"sv,
        "CEventGunShotWhizzedBy"sv,
        "CEventHelpAmbientFriend"sv,
        "CEventHurtTransition"sv,
        "CEventInAir"sv,
        "CEventInfo"sv,
        "CEventInfoBase"sv,
        "CEventInjuredCryForHelp"sv,
        "CEventLeaderEnteredCarAsDriver"sv,
        "CEventLeaderExitedCarAsDriver"sv,
        "CEventLeaderHolsteredWeapon"sv,
        "CEventLeaderLeftCover"sv,
        "CEventLeaderUnholsteredWeapon"sv,
        "CEventMeleeAction"sv,
        "CEventMustLeaveBoat"sv,
        "CEventNetworkAdminInvited"sv,
        "CEventNetworkAttemptHostMigration"sv,
        "CEventNetworkBail"sv,
        "CEventNetworkCashTransactionLog"sv,
        "CEventNetworkCheatTriggered"sv,
        "CEventNetworkClanInviteReceived"sv,
        "CEventNetworkClanJoined"sv,
        "CEventNetworkClanKicked"sv,
        "CEventNetworkClanLeft"sv,
        "CEventNetworkClanRankChanged"sv,
        "CEventNetworkCloudEvent"sv,
        "CEventNetworkCloudFileResponse"sv,
        "CEventNetworkEmailReceivedEvent"sv,
        "CEventNetworkEndMatch"sv,
        "CEventNetworkEndSession"sv,
        "CEventNetworkEntityDamage"sv,
        "CEventNetworkFindSession"sv,
        "CEventNetworkFollowInviteReceived"sv,
        "CEventNetworkHostMigration"sv,
        "CEventNetworkHostSession"sv,
        "CEventNetworkIncrementStat"sv,
        "CEventNetworkInviteAccepted"sv,
        "CEventNetworkInviteConfirmed"sv,
        "CEventNetworkInviteRejected"sv,
        "CEventNetworkJoinSession"sv,
        "CEventNetworkJoinSessionResponse"sv,
        "CEventNetworkOnlinePermissionsUpdated"sv,
        "CEventNetworkPedLeftBehind"sv,
        "CEventNetworkPickupRespawned"sv,
        "CEventNetworkPlayerArrest"sv,
        "CEventNetworkPlayerCollectedAmbientPickup"sv,
        "CEventNetworkPlayerCollectedPickup"sv,
        "CEventNetworkPlayerCollectedPortablePickup"sv,
        "CEventNetworkPlayerDroppedPortablePickup"sv,
        "CEventNetworkPlayerEnteredVehicle"sv,
        "CEventNetworkPlayerJoinScript"sv,
        "CEventNetworkPlayerLeftScript"sv,
        "CEventNetworkPlayerScript"sv,
        "CEventNetworkPlayerSession"sv,
        "CEventNetworkPlayerSpawn"sv,
        "CEventNetworkPresenceInvite"sv,
        "CEventNetworkPresenceInviteRemoved"sv,
        "CEventNetworkPresenceInviteReply"sv,
        "CEventNetworkPresenceTriggerEvent"sv,
        "CEventNetworkPresence_StatUpdate"sv,
        "CEventNetworkPrimaryClanChanged"sv,
        "CEventNetworkRequestDelay"sv,
        "CEventNetworkRosChanged"sv,
        "CEventNetworkScAdminPlayerUpdated"sv,
        "CEventNetworkScAdminReceivedCash"sv,
        "CEventNetworkScriptEvent"sv,
        "CEventNetworkSessionEvent"sv,
        "CEventNetworkShopTransaction"sv,
        "CEventNetworkSignInStateChanged"sv,
        "CEventNetworkSocialClubAccountLinked"sv,
        "CEventNetworkSpectateLocal"sv,
        "CEventNetworkStartMatch"sv,
        "CEventNetworkStartSession"sv,
        "CEventNetworkStorePlayerLeft"sv,
        "CEventNetworkSummon"sv,
        "CEventNetworkSystemServiceEvent"sv,
        "CEventNetworkTextMessageReceived"sv,
        "CEventNetworkTimedExplosion"sv,
        "CEventNetworkTransitionEvent"sv,
        "CEventNetworkTransitionGamerInstruction"sv,
        "CEventNetworkTransitionMemberJoined"sv,
        "CEventNetworkTransitionMemberLeft"sv,
        "CEventNetworkTransitionParameterChanged"sv,
        "CEventNetworkTransitionStarted"sv,
        "CEventNetworkTransitionStringChanged"sv,
        "CEventNetworkVehicleUndrivable"sv,
        "CEventNetworkVoiceConnectionRequested"sv,
        "CEventNetworkVoiceConnectionResponse"sv,
        "CEventNetworkVoiceConnectionTerminated"sv,
        "CEventNetworkVoiceSessionEnded"sv,
        "CEventNetworkVoiceSessionStarted"sv,
        "CEventNetworkWithData"sv,
        "CEventNetwork_InboxMsgReceived"sv,
        "CEventNewTask"sv,
        "CEventObjectCollision"sv,
        "CEventOnFire"sv,
        "CEventOpenDoor"sv,
        "CEventPedCollisionWithPed"sv,
        "CEventPedCollisionWithPlayer"sv,
        "CEventPedEnteredMyVehicle"sv,
        "CEventPedJackingMyVehicle"sv,
        "CEventPedOnCarRoof"sv,
        "CEventPedSeenDeadPed"sv,
        "CEventPlayerCollisionWithPed"sv,
        "CEventPlayerDeath"sv,
        "CEventPlayerUnableToEnterVehicle"sv,
        "CEventPotentialBeWalkedInto"sv,
        "CEventPotentialBlast"sv,
        "CEventPotentialGetRunOver"sv,
        "CEventPotentialWalkIntoVehicle"sv,
        "CEventProvidingCover"sv,
        "CEventRanOverPed"sv,
        "CEventReactionEnemyPed"sv,
        "CEventReactionInvestigateDeadPed"sv,
        "CEventReactionInvestigateThreat"sv,
        "CEventRequestHelp"sv,
        "CEventRequestHelpWithConfrontation"sv,
        "CEventRespondedToThreat"sv,
        "CEventScanner"sv,
        "CEventScenarioForceAction"sv,
        "CEventScriptCommand"sv,
        "CEventScriptWithData"sv,
        "CEventShocking"sv,
        "CEventShockingBicycleCrash"sv,
        "CEventShockingBicycleOnPavement"sv,
        "CEventShockingCarAlarm"sv,
        "CEventShockingCarChase"sv,
        "CEventShockingCarCrash"sv,
        "CEventShockingCarOnCar"sv,
        "CEventShockingCarPileUp"sv,
        "CEventShockingDangerousAnimal"sv,
        "CEventShockingDeadBody"sv,
        "CEventShockingDrivingOnPavement"sv,
        "CEventShockingEngineRevved"sv,
        "CEventShockingExplosion"sv,
        "CEventShockingFire"sv,
        "CEventShockingGunFight"sv,
        "CEventShockingGunshotFired"sv,
        "CEventShockingHelicopterOverhead"sv,
        "CEventShockingHornSounded"sv,
        "CEventShockingInDangerousVehicle"sv,
        "CEventShockingInjuredPed"sv,
        "CEventShockingMadDriver"sv,
        "CEventShockingMadDriverBicycle"sv,
        "CEventShockingMadDriverExtreme"sv,
        "CEventShockingMugging"sv,
        "CEventShockingNonViolentWeaponAimedAt"sv,
        "CEventShockingParachuterOverhead"sv,
        "CEventShockingPedKnockedIntoByPlayer"sv,
        "CEventShockingPedRunOver"sv,
        "CEventShockingPedShot"sv,
        "CEventShockingPlaneFlyby"sv,
        "CEventShockingPotentialBlast"sv,
        "CEventShockingPropertyDamage"sv,
        "CEventShockingRunningPed"sv,
        "CEventShockingRunningStampede"sv,
        "CEventShockingSeenCarStolen"sv,
        "CEventShockingSeenConfrontation"sv,
        "CEventShockingSeenGangFight"sv,
        "CEventShockingSeenInsult"sv,
        "CEventShockingSeenMeleeAction"sv,
        "CEventShockingSeenNiceCar"sv,
        "CEventShockingSeenPedKilled"sv,
        "CEventShockingSiren"sv,
        "CEventShockingStudioBomb"sv,
        "CEventShockingVehicleTowed"sv,
        "CEventShockingVisibleWeapon"sv,
        "CEventShockingWeaponThreat"sv,
        "CEventShockingWeirdPed"sv,
        "CEventShockingWeirdPedApproaching"sv,
        "CEventShoutBlockingLos"sv,
        "CEventShoutTargetPosition"sv,
        "CEventShovePed"sv,
        "CEventSoundBase"sv,
        "CEventStatChangedValue"sv,
        "CEventStaticCountReachedMax"sv,
        "CEventStuckInAir"sv,
        "CEventSuspiciousActivity"sv,
        "CEventSwitch2NM"sv,
        "CEventUnidentifiedPed"sv,
        "CEventVehicleCollision"sv,
        "CEventVehicleDamage"sv,
        "CEventVehicleDamageWeapon"sv,
        "CEventVehicleOnFire"sv,
        "CEventWrithe"sv,
        "CEventErrorArrayOverflow"sv,
        "CEventErrorInstructionLimit"sv,
        "CEventErrorUnknownError"sv,
        "CEventNetworkClanInviteRequestReceived"sv,
        "CEventNetworkConnectionTimeout"sv,
        "CEventNetworkFiredDummyProjectile"sv,
        "CEventNetworkFiredVehicleProjectile"sv,
        "CEventNetworkMarketingEmailReceivedEvent"sv,
        "CEventNetworkPedDroppedWeapon"sv,
        "CEventNetworkPlayerActivatedSpecialAbility"sv,
        "CEventNetworkPlayerDeactivatedSpecialAbility"sv,
        "CEventNetworkPlayerSpecialAbilityFailedActivation"sv,
        "CEventNetworkRemovedFromSessionDueToComplaints"sv,
        "CEventNetworkRemovedFromSessionDueToStall"sv,
        "CEventNetworkSignInChangeActioned"sv,
        "CEventNetworkStuntPerformed"sv,
        "CEventShockingBrokenGlass"sv
    });

    struct CatalogNameEntry final
    {
        std::string_view Name;
        std::uint32_t Id{};
    };

    constexpr auto CatalogNameLookup = []
    {
        std::array<CatalogNameEntry, CatalogEventNames.size()> lookup{};
        for (std::size_t i = 0; i < lookup.size(); ++i)
            lookup[i] = {.Name = CatalogEventNames[i], .Id = static_cast<std::uint32_t>(i + 1)};
        std::ranges::sort(lookup, {}, &CatalogNameEntry::Name);
        return lookup;
    }();

    static_assert([] {
        for (std::size_t i = 1; i < CatalogNameLookup.size(); ++i)
            if (CatalogNameLookup[i - 1].Name == CatalogNameLookup[i].Name) return false;
        return true;
    }());


    struct CompleteObjectLocator64 final
    {
        std::uint32_t Signature;
        std::uint32_t Offset;
        std::uint32_t ConstructorDisplacementOffset;
        std::int32_t TypeDescriptorRva;
        std::int32_t ClassDescriptorRva;
        std::int32_t SelfRva;
    };


    struct DamageContext final
    {
        void* Victim{};
        void* Culprit{};
        std::uint32_t Weapon{};
        float BaseDamage{};
        std::int64_t CompletedAt{};
    };

    struct DamageMagnitude final
    {
        float Value{};
        DamageMagnitudeSource Source{DamageMagnitudeSource::Unavailable};
    };

    enum class CaptureMetric : std::size_t
    {
        Hits, NullEvent, NullVtable, InvalidLayout, NullMethods, RegionRejected,
        IdRead, IdOutsideDirectRange, Filtered, DirectInterest, CatalogInterest,
        Selected, Detailed, EntityAttempted, EntityPresent, DispatchEntityPresent, ArgumentsAttempted,
        ArgumentsPresent, ArgumentsEmpty, ArgumentsUnavailable, ProbePresent,
        Fault, StoppedBeforeQueue, Queued, QueueRejected, Count
    };

    constexpr std::array CaptureMetricNames{
        "Hits", "NullEvent", "NullVtable", "InvalidLayout", "NullMethods", "RegionRejected",
        "IdRead", "IdOutsideDirectRange", "Filtered", "DirectInterest", "CatalogInterest",
        "Selected", "Detailed", "EntityAttempted", "EntityPresent", "DispatchEntityPresent", "ArgumentsAttempted",
        "ArgumentsPresent", "ArgumentsEmpty", "ArgumentsUnavailable", "ProbePresent",
        "Fault", "StoppedBeforeQueue", "Queued", "QueueRejected"
    };
    static_assert(CaptureMetricNames.size() == std::to_underlying(CaptureMetric::Count));
    using CaptureMetrics = std::array<std::atomic<std::uint64_t>, std::to_underlying(CaptureMetric::Count)>;
    std::array<CaptureMetrics, 4> g_productionMetrics{};
    std::atomic<std::uint64_t> g_directPolicyClears{}, g_directPolicySets{};
    std::atomic<std::uint64_t> g_catalogPolicyClears{}, g_catalogPolicySets{};
    std::atomic<std::uint64_t> g_detailedPolicyClears{}, g_detailedPolicyAdds{};

    [[nodiscard]] CaptureMetrics* MetricsFor(EventStream stream) noexcept
    {
        const auto index = std::to_underlying(stream);
        return index < g_productionMetrics.size() && Configuration::LogEnabled()
            ? &g_productionMetrics[index] : nullptr;
    }

    void CountMetric(CaptureMetrics* metrics, CaptureMetric metric) noexcept
    {
        if (metrics) (*metrics)[std::to_underlying(metric)].fetch_add(1, std::memory_order_relaxed);
    }

    constexpr std::size_t EnhancedVtableSurveyCapacity = 64;
    constexpr std::size_t EnhancedVtableSurveyStepBytes = 8192;
    constexpr std::size_t EnhancedVtableSurveyGroupCapacity = 1024;
    constexpr std::size_t EnhancedVtableSurveyTopGroupCount = 24;
    constexpr std::size_t EnhancedVtableSurveyTrueGroupCount = 48;
    constexpr std::array<std::uint32_t, 4> EnhancedVtableLayoutTypeSlots{
        0x38u, 0x40u, 0x48u, 0x50u};
    constexpr std::array<std::uint32_t, 2> EnhancedVtableLayoutArgumentDeltas{
        0x10u, 0x18u};

    struct EnhancedVtableLayoutSurvey final
    {
        std::uint64_t Matches{};
        std::array<std::uint64_t, 4> ArgumentsShapeMatches{};
        std::array<std::uint64_t, 5> PredecessorKinds{};
        std::uint64_t TaskEnumCollisions{};
        std::uint32_t FirstVtableRva{};
        std::uint32_t LastVtableRva{};
        std::uint32_t FirstType{};
        std::uint32_t FirstTrueVtableRva{};
        std::uint32_t FirstTrueType{};
        std::uint32_t FirstBoundaryVtableRva{};
        std::uint32_t FirstBoundaryType{};
    };

    struct EnhancedVtableSurveyCandidate final
    {
        std::uint32_t VtableRva{};
        std::uint32_t TypeGetterRva{};
        std::uint32_t ArgumentsGetterRva{};
        std::uint32_t EntityGetterRva{};
        std::uint32_t TypeValue{};
    };

    struct EnhancedVtableSurveyGroup final
    {
        std::uint32_t ArgumentsGetterRva{};
        std::uint32_t Count{};
        std::uint32_t FirstVtableRva{};
        std::uint32_t LastVtableRva{};
        std::uint32_t FirstType{};
        std::uint32_t MinType{};
        std::uint32_t MaxType{};
        std::uint32_t SameFirstTypeCount{};
        std::uint32_t TaskEnumCollisions{};
        std::uint32_t ArgumentsShape{};
    };

    constexpr std::array<std::uint32_t, 8> DynamicProbeTaskLikeTypes{
        170u, 264u, 265u, 268u, 269u, 272u, 273u, 279u};
    constexpr wchar_t DiagnosticLogName[] = L"CEventGenerator.log";
    std::array<wchar_t, MAX_PATH> g_dynamicProbeLogPath{};

    std::atomic<Status> g_status{Status::Uninitialized};
    std::atomic<Status> g_compatibilityStatus{Status::Uninitialized};
    std::once_flag g_compatibilityOnce;
    std::atomic<EventLocatorResult*> g_compatibilityResult{};
    std::array<std::array<std::uint8_t, 16>, 4> g_compatibilityPrefixes{};
    std::atomic<GameEdition> g_gameEdition{GameEdition::Unknown};
    std::atomic<std::uint32_t> g_gameBuild{};
    std::atomic<LocatorFailure> g_locatorFailure{LocatorFailure::None};
    std::atomic<std::uint32_t> g_pedMatchCount{};
    std::array<std::atomic<std::uint32_t>, 4> g_focusedMatchCounts{};
    std::array<std::atomic<std::uint32_t>, 4> g_focusedCandidateRvas{};
    std::atomic<std::uint32_t> g_globalMatchCount{};
    std::atomic<std::uint32_t> g_damageMatchCount{};
    std::atomic<std::uint32_t> g_cEventCountAnchorCount{};
    std::atomic<std::uint32_t> g_cEventStackAnchorCount{};
    std::atomic<std::uint32_t> g_eventTypeAnchorCount{};
    std::atomic<std::uint32_t> g_cEventCountOffset{};
    std::atomic<std::uint32_t> g_cEventStackOffset{};
    std::atomic<std::uint32_t> g_eventTypeVFuncOffset{};
    std::atomic<std::uint32_t> g_eventIdVFuncOffset{};
    std::atomic<std::uint32_t> g_eventArgumentsVFuncOffset{};
    std::atomic<std::uint32_t> g_eventEntityVFuncOffset{};
    std::atomic<std::uint32_t> g_cEventStackFunctionMatchCount{};
    std::atomic<std::uint32_t> g_cEventStackAnchorRva{};
    std::atomic<std::uint32_t> g_cEventCountFunctionRva{};
    std::atomic<std::uint32_t> g_cEventCountFunctionSize{};
    std::atomic<std::uint32_t> g_eventTypeFunctionRva{};
    std::atomic<std::uint32_t> g_eventTypeFunctionSize{};
    std::atomic<std::uint32_t> g_eventWalkerCandidateCount{};
    std::atomic<std::uint32_t> g_eventWalkerCandidateRva{};
    std::atomic<std::uint32_t> g_eventWalkerCandidateSize{};
    std::atomic<std::uint32_t> g_typedEventWalkerCandidateCount{};
    std::atomic<std::uint32_t> g_typedEventWalkerCandidateRva{};
    std::atomic<std::uint32_t> g_typedEventWalkerCandidateSize{};
    std::atomic<std::uint32_t> g_directCountCallerCount{};
    std::atomic<std::uint32_t> g_directEventTypeCallerCount{};
    std::atomic<std::uint32_t> g_relatedEventWalkerCandidateCount{};
    std::atomic<std::uint32_t> g_guardFlags{};
    std::atomic<std::uint32_t> g_guardCFFunctionCount{};
    std::atomic<std::uint32_t> g_guardLongJumpTargetCount{};
    std::atomic<std::uint32_t> g_guardAddressTakenIatCount{};
    std::atomic<std::uint32_t> g_enhancedCandidateDiagnosticCount{};
    std::array<
        std::atomic<std::uint32_t>,
        EnhancedDiagnosticCandidateCapacity> g_enhancedCandidateRvas{};
    std::array<
        std::atomic<std::uint32_t>,
        EnhancedDiagnosticCandidateCapacity> g_enhancedCandidateSizes{};
    std::array<
        std::atomic<std::uint32_t>,
        EnhancedDiagnosticCandidateCapacity> g_enhancedCandidateRelations{};
    std::atomic<std::uint32_t> g_producerCandidateCount{};
    std::atomic<std::uint32_t> g_producerDiagnosticCount{};
    std::array<
        std::atomic<std::uint32_t>,
        EnhancedProducerDiagnosticCapacity> g_producerRvas{};
    std::array<
        std::atomic<std::uint32_t>,
        EnhancedProducerDiagnosticCapacity> g_producerSizes{};
    std::array<
        std::atomic<std::uint32_t>,
        EnhancedProducerDiagnosticCapacity> g_producerRelations{};
    std::atomic<std::uint32_t> g_dispatchCallsiteCandidateCount{};
    std::atomic<std::uint32_t> g_dispatchCallsiteDiagnosticCount{};
    std::array<
        std::atomic<std::uint32_t>,
        EnhancedDispatchCallsiteDiagnosticCapacity> g_dispatchCallsiteWalkerRvas{};
    std::array<
        std::atomic<std::uint32_t>,
        EnhancedDispatchCallsiteDiagnosticCapacity> g_dispatchCallsiteRvas{};
    std::array<
        std::atomic<std::uint32_t>,
        EnhancedDispatchCallsiteDiagnosticCapacity> g_dispatchCallsiteCalleeRvas{};
    std::array<
        std::atomic<std::uint32_t>,
        EnhancedDispatchCallsiteDiagnosticCapacity> g_dispatchCallsiteRelations{};
    std::atomic<std::uint32_t> g_dispatchCalleeCandidateCount{};
    std::atomic<std::uint32_t> g_dispatchCalleeDiagnosticCount{};
    std::array<
        std::atomic<std::uint32_t>,
        EnhancedDispatchCalleeDiagnosticCapacity> g_dispatchCalleeRvas{};
    std::array<
        std::atomic<std::uint32_t>,
        EnhancedDispatchCalleeDiagnosticCapacity> g_dispatchCalleeSizes{};
    std::array<
        std::atomic<std::uint32_t>,
        EnhancedDispatchCalleeDiagnosticCapacity> g_dispatchCalleeRelations{};
    std::array<
        std::atomic<std::uint32_t>,
        EnhancedDispatchCalleeDiagnosticCapacity> g_dispatchCalleeCallsiteCounts{};
    std::array<
        std::atomic<std::uint32_t>,
        EnhancedDispatchCalleeDiagnosticCapacity> g_dispatchCalleeWalkerCounts{};
    std::atomic<std::uint32_t> g_dispatchForwardCallsiteCandidateCount{};
    std::atomic<std::uint32_t> g_dispatchForwardCallsiteDiagnosticCount{};
    std::array<
        std::atomic<std::uint32_t>,
        EnhancedDispatchForwardCallsiteDiagnosticCapacity> g_dispatchForwardCallsiteParentRvas{};
    std::array<
        std::atomic<std::uint32_t>,
        EnhancedDispatchForwardCallsiteDiagnosticCapacity> g_dispatchForwardCallsiteRvas{};
    std::array<
        std::atomic<std::uint32_t>,
        EnhancedDispatchForwardCallsiteDiagnosticCapacity> g_dispatchForwardCallsiteCalleeRvas{};
    std::array<
        std::atomic<std::uint32_t>,
        EnhancedDispatchForwardCallsiteDiagnosticCapacity> g_dispatchForwardCallsiteEventArgumentMasks{};
    std::array<
        std::atomic<std::uint32_t>,
        EnhancedDispatchForwardCallsiteDiagnosticCapacity> g_dispatchForwardCallsiteGroupArgumentMasks{};
    std::atomic<std::uint32_t> g_dispatchForwardCalleeCandidateCount{};
    std::atomic<std::uint32_t> g_dispatchForwardCalleeDiagnosticCount{};
    std::array<
        std::atomic<std::uint32_t>,
        EnhancedDispatchForwardCalleeDiagnosticCapacity> g_dispatchForwardCalleeRvas{};
    std::array<
        std::atomic<std::uint32_t>,
        EnhancedDispatchForwardCalleeDiagnosticCapacity> g_dispatchForwardCalleeSizes{};
    std::array<
        std::atomic<std::uint32_t>,
        EnhancedDispatchForwardCalleeDiagnosticCapacity> g_dispatchForwardCalleeRelations{};
    std::array<
        std::atomic<std::uint32_t>,
        EnhancedDispatchForwardCalleeDiagnosticCapacity> g_dispatchForwardCalleeCallsiteCounts{};
    std::array<
        std::atomic<std::uint32_t>,
        EnhancedDispatchForwardCalleeDiagnosticCapacity> g_dispatchForwardCalleeParentCounts{};
    std::array<
        std::atomic<std::uint32_t>,
        EnhancedDispatchForwardCalleeDiagnosticCapacity> g_dispatchForwardCalleeEventArgumentMasks{};
    std::array<
        std::atomic<std::uint32_t>,
        EnhancedDispatchForwardCalleeDiagnosticCapacity> g_dispatchForwardCalleeGroupArgumentMasks{};
    std::atomic<std::uint32_t> g_eventConsumerCallsiteCandidateCount{};
    std::atomic<std::uint32_t> g_eventConsumerCallsiteDiagnosticCount{};
    std::array<
        std::atomic<std::uint32_t>,
        EnhancedEventConsumerCallsiteDiagnosticCapacity> g_eventConsumerCallsiteWalkerRvas{};
    std::array<
        std::atomic<std::uint32_t>,
        EnhancedEventConsumerCallsiteDiagnosticCapacity> g_eventConsumerCallsiteRvas{};
    std::array<
        std::atomic<std::uint32_t>,
        EnhancedEventConsumerCallsiteDiagnosticCapacity> g_eventConsumerCallsiteCalleeRvas{};
    std::array<
        std::atomic<std::uint32_t>,
        EnhancedEventConsumerCallsiteDiagnosticCapacity> g_eventConsumerCallsiteEventArgumentMasks{};
    std::array<
        std::atomic<std::uint32_t>,
        EnhancedEventConsumerCallsiteDiagnosticCapacity> g_eventConsumerCallsiteRelations{};
    std::array<std::atomic<std::uint32_t>, EnhancedEventConsumerCallsiteDiagnosticCapacity> g_eventConsumerCallsiteInstructionLengths{};
    std::array<std::array<std::atomic<std::uint32_t>, 4>, EnhancedEventConsumerCallsiteDiagnosticCapacity> g_eventConsumerCallsiteEncodings{};
    std::array<std::atomic<std::uint32_t>, EnhancedEventConsumerCallsiteDiagnosticCapacity> g_eventConsumerCallsiteOperandInfos{};
    std::array<std::atomic<std::uint32_t>, EnhancedEventConsumerCallsiteDiagnosticCapacity> g_eventConsumerCallsiteDisplacements{};
    std::atomic<std::uint32_t> g_eventConsumerCandidateCount{};
    std::atomic<std::uint32_t> g_eventConsumerDiagnosticCount{};
    std::array<
        std::atomic<std::uint32_t>,
        EnhancedEventConsumerDiagnosticCapacity> g_eventConsumerRvas{};
    std::array<
        std::atomic<std::uint32_t>,
        EnhancedEventConsumerDiagnosticCapacity> g_eventConsumerSizes{};
    std::array<
        std::atomic<std::uint32_t>,
        EnhancedEventConsumerDiagnosticCapacity> g_eventConsumerRelations{};
    std::array<
        std::atomic<std::uint32_t>,
        EnhancedEventConsumerDiagnosticCapacity> g_eventConsumerArgumentMasks{};
    std::array<
        std::atomic<std::uint32_t>,
        EnhancedEventConsumerDiagnosticCapacity> g_eventConsumerFirstUseRvas{};
    std::array<
        std::atomic<std::uint32_t>,
        EnhancedEventConsumerDiagnosticCapacity> g_eventConsumerFirstClobberRvas{};
    std::array<
        std::atomic<std::uint32_t>,
        EnhancedEventConsumerDiagnosticCapacity> g_eventConsumerCallsiteCounts{};
    std::array<
        std::atomic<std::uint32_t>,
        EnhancedEventConsumerDiagnosticCapacity> g_eventConsumerWalkerCounts{};
    std::array<
        std::atomic<std::uint32_t>,
        EnhancedEventConsumerDiagnosticCapacity> g_eventConsumerReadCounts{};
    std::array<
        std::atomic<std::uint32_t>,
        EnhancedEventConsumerDiagnosticCapacity> g_eventConsumerMemoryStoreCounts{};
    std::array<
        std::atomic<std::uint32_t>,
        EnhancedEventConsumerDiagnosticCapacity> g_eventConsumerCompareCounts{};
    std::array<
        std::atomic<std::uint32_t>,
        EnhancedEventConsumerDiagnosticCapacity> g_eventConsumerVtableLoadCounts{};
    std::array<
        std::atomic<std::uint32_t>,
        EnhancedEventConsumerDiagnosticCapacity> g_eventConsumerForwardCounts{};
    std::array<
        std::atomic<std::uint32_t>,
        EnhancedEventConsumerDiagnosticCapacity> g_eventConsumerTailForwardCounts{};
    std::array<std::atomic<std::uint32_t>, EnhancedEventConsumerDiagnosticCapacity> g_eventConsumerTailInstructionRvas{};
    std::array<std::atomic<std::uint32_t>, EnhancedEventConsumerDiagnosticCapacity> g_eventConsumerTailInstructionLengths{};
    std::array<std::array<std::atomic<std::uint32_t>, 4>, EnhancedEventConsumerDiagnosticCapacity> g_eventConsumerTailEncodings{};
    std::array<std::atomic<std::uint32_t>, EnhancedEventConsumerDiagnosticCapacity> g_eventConsumerTailOperandInfos{};
    std::array<std::atomic<std::uint32_t>, EnhancedEventConsumerDiagnosticCapacity> g_eventConsumerTailDisplacements{};
    std::array<std::atomic<std::uint32_t>, EnhancedEventConsumerDiagnosticCapacity> g_eventConsumerTailBaseRegisters{};
    std::array<std::atomic<std::uint32_t>, EnhancedEventConsumerDiagnosticCapacity> g_eventConsumerTailIndexRegisters{};
    std::array<std::atomic<std::uint32_t>, EnhancedEventConsumerDiagnosticCapacity> g_eventConsumerTailScales{};
    std::array<std::atomic<std::uint32_t>, EnhancedEventConsumerDiagnosticCapacity> g_eventConsumerTailImageSizes{};
    std::array<std::atomic<std::uint32_t>, EnhancedEventConsumerDiagnosticCapacity> g_eventConsumerTailSlotRvas{};
    std::array<std::atomic<std::uint64_t>, EnhancedEventConsumerDiagnosticCapacity> g_eventConsumerTailSlotAddresses{};
    std::array<std::atomic<std::uint32_t>, EnhancedEventConsumerDiagnosticCapacity> g_eventConsumerTailSlotProtections{};
    std::array<std::atomic<std::uint32_t>, EnhancedEventConsumerDiagnosticCapacity> g_eventConsumerTailSlotFlags{};
    std::array<std::atomic<std::uint64_t>, EnhancedEventConsumerDiagnosticCapacity> g_eventConsumerTailTargetAddresses{};
    std::array<std::atomic<std::uint32_t>, EnhancedEventConsumerDiagnosticCapacity> g_eventConsumerTailTargetProtections{};
    std::array<std::atomic<std::uint32_t>, EnhancedEventConsumerDiagnosticCapacity> g_eventConsumerTailTargetFlags{};
    std::array<std::atomic<std::uint64_t>, EnhancedEventConsumerDiagnosticCapacity> g_eventConsumerTailTargetModuleBases{};
    std::array<std::atomic<std::uint32_t>, EnhancedEventConsumerDiagnosticCapacity> g_eventConsumerTailTargetModuleSizes{};
    std::array<std::atomic<std::uint32_t>, EnhancedEventConsumerDiagnosticCapacity> g_eventConsumerTailTargetModuleRvas{};
    std::atomic<std::uint32_t> g_virtualSlotCandidateCount{};
    std::atomic<std::uint32_t> g_virtualSlotDiagnosticCount{};
    std::array<std::atomic<std::uint32_t>, EnhancedVirtualSlotDiagnosticCapacity> g_virtualSlotOffsets{};
    std::array<std::atomic<std::uint32_t>, EnhancedVirtualSlotDiagnosticCapacity> g_virtualSlotRelations{};
    std::array<std::atomic<std::uint32_t>, EnhancedVirtualSlotDiagnosticCapacity> g_virtualSlotCallsiteCounts{};
    std::array<std::atomic<std::uint32_t>, EnhancedVirtualSlotDiagnosticCapacity> g_virtualSlotWalkerCounts{};
    std::array<std::atomic<std::uint32_t>, EnhancedVirtualSlotDiagnosticCapacity> g_virtualSlotEventRcxCounts{};
    std::array<std::atomic<std::uint32_t>, EnhancedVirtualSlotDiagnosticCapacity> g_virtualSlotEventArgumentMasks{};
    std::array<std::atomic<std::uint32_t>, EnhancedVirtualSlotDiagnosticCapacity> g_virtualSlotReturnRelations{};
    std::array<std::atomic<std::uint32_t>, EnhancedVirtualSlotDiagnosticCapacity> g_virtualSlotReturnUseCounts{};
    std::atomic<std::uint32_t> g_virtualSlotCallsiteCandidateCount{};
    std::atomic<std::uint32_t> g_virtualSlotCallsiteDiagnosticCount{};
    std::array<std::atomic<std::uint32_t>, EnhancedVirtualSlotCallsiteDiagnosticCapacity> g_virtualSlotCallsiteWalkerRvas{};
    std::array<std::atomic<std::uint32_t>, EnhancedVirtualSlotCallsiteDiagnosticCapacity> g_virtualSlotCallsiteRvas{};
    std::array<std::atomic<std::uint32_t>, EnhancedVirtualSlotCallsiteDiagnosticCapacity> g_virtualSlotCallsiteOffsets{};
    std::array<std::atomic<std::uint32_t>, EnhancedVirtualSlotCallsiteDiagnosticCapacity> g_virtualSlotCallsiteRelations{};
    std::array<std::atomic<std::uint32_t>, EnhancedVirtualSlotCallsiteDiagnosticCapacity> g_virtualSlotCallsiteEventArgumentMasks{};
    std::array<std::atomic<std::uint32_t>, EnhancedVirtualSlotCallsiteDiagnosticCapacity> g_virtualSlotCallsiteReturnRelations{};
    std::array<std::atomic<std::uint32_t>, EnhancedVirtualSlotCallsiteDiagnosticCapacity> g_virtualSlotCallsiteReturnFirstUseRvas{};
    std::array<std::atomic<std::uint32_t>, EnhancedVirtualSlotCallsiteDiagnosticCapacity> g_virtualSlotCallsiteReturnFirstClobberRvas{};
    std::array<std::atomic<std::uint32_t>, EnhancedVirtualSlotCallsiteDiagnosticCapacity> g_virtualSlotCallsitePreparedArgumentMasks{};
    std::array<std::atomic<std::uint32_t>, EnhancedVirtualSlotCallsiteDiagnosticCapacity> g_virtualSlotCallsiteMemoryArgumentMasks{};
    std::array<std::atomic<std::uint32_t>, EnhancedVirtualSlotCallsiteDiagnosticCapacity> g_virtualSlotCallsiteAddressArgumentMasks{};
    std::array<std::atomic<std::uint32_t>, EnhancedVirtualSlotCallsiteDiagnosticCapacity> g_virtualSlotCallsiteImmediateArgumentMasks{};
    std::array<std::atomic<std::uint32_t>, EnhancedVirtualSlotCallsiteDiagnosticCapacity> g_virtualSlotCallsiteZeroArgumentMasks{};
    std::array<std::atomic<std::uint32_t>, EnhancedVirtualSlotCallsiteDiagnosticCapacity * 3> g_virtualSlotCallsiteArgumentSourceRvas{};
    std::array<std::atomic<std::uint32_t>, EnhancedVirtualSlotCallsiteDiagnosticCapacity * 3> g_virtualSlotCallsiteArgumentSourceKinds{};
    std::array<std::atomic<std::uint32_t>, EnhancedVirtualSlotCallsiteDiagnosticCapacity * 3> g_virtualSlotCallsiteArgumentSourceEncodings{};
    std::array<std::atomic<std::uint32_t>, EnhancedVirtualSlotCallsiteDiagnosticCapacity * 3> g_virtualSlotCallsiteArgumentSourceOperandInfos{};
    std::array<std::atomic<std::uint32_t>, EnhancedVirtualSlotCallsiteDiagnosticCapacity * 3> g_virtualSlotCallsiteArgumentSourceDisplacements{};
    std::array<std::atomic<std::uint32_t>, EnhancedVirtualSlotCallsiteDiagnosticCapacity * 3> g_virtualSlotCallsiteArgumentSourceValues{};
    std::atomic<std::uint32_t> g_rttiEventTypeCandidateCount{};
    std::atomic<std::uint32_t> g_rttiEventTypeDiagnosticCount{};
    std::array<std::atomic<std::uint32_t>, EnhancedRttiEventTypeDiagnosticCapacity> g_rttiEventTypeNameRvas{};
    std::array<std::atomic<std::uint32_t>, EnhancedRttiEventTypeDiagnosticCapacity> g_rttiEventTypeTypeDescriptorRvas{};
    std::array<std::atomic<std::uint32_t>, EnhancedRttiEventTypeDiagnosticCapacity> g_rttiEventTypeCompleteObjectLocatorRvas{};
    std::array<std::atomic<std::uint32_t>, EnhancedRttiEventTypeDiagnosticCapacity> g_rttiEventTypeVftableRvas{};
    std::array<std::atomic<std::uint32_t>, EnhancedRttiEventTypeDiagnosticCapacity> g_rttiEventTypeValues{};
    std::array<std::atomic<std::uint32_t>, EnhancedRttiEventTypeDiagnosticCapacity> g_rttiEventTypeSlot30Rvas{};
    std::array<std::atomic<std::uint32_t>, EnhancedRttiEventTypeDiagnosticCapacity> g_rttiEventTypeSlot48Rvas{};
    std::array<std::atomic<std::uint32_t>, EnhancedRttiEventTypeDiagnosticCapacity> g_rttiEventTypeSlot50Rvas{};
    std::array<std::atomic<std::uint32_t>, EnhancedRttiEventTypeDiagnosticCapacity> g_rttiEventTypeSlot60Rvas{};
    std::array<std::atomic<std::uint32_t>, EnhancedRttiEventTypeDiagnosticCapacity> g_rttiEventTypeSlot68Rvas{};
    std::array<std::atomic<std::uint32_t>, EnhancedRttiEventTypeDiagnosticCapacity> g_rttiEventTypeSlotB0Rvas{};
    std::array<std::atomic<std::uint32_t>, EnhancedRttiEventTypeDiagnosticCapacity> g_rttiEventTypeSlotF8Rvas{};
    std::atomic<std::uint64_t> g_sequence{};
    std::atomic<std::uint64_t> g_performanceFrequency{};
    std::array<std::atomic<std::uint32_t>, DetailedEventIdCapacity> g_detailedEventIds{};
    std::array<std::atomic<std::uint8_t>, CaptureEventIdCapacity> g_captureStreamMasks{};
    std::array<std::atomic<std::uint8_t>, CatalogEventNames.size()> g_catalogCaptureStreamMasks{};
    struct CatalogCacheSlot final
    {
        std::atomic_flag Gate{};
        std::uintptr_t Key{};
        std::uint32_t Id{CatalogEventCacheMiss};
    };
    static_assert(std::has_single_bit(CatalogVtableCacheCapacity));
    std::array<CatalogCacheSlot, CatalogVtableCacheCapacity> g_catalogVtableCache{};
    std::atomic<bool> g_catalogCaptureEnabled{};
    std::array<void*, 3> g_targets{};
    std::array<std::atomic<EventDispatch>, 3> g_originals{};
    std::array<void*, 5> g_ownedHooks{};
    std::size_t g_ownedHookCount{};
    bool g_ownsMinHook{};
    bool g_hookPublicationAttempted{};
    std::atomic<bool> g_optionalDamageEnabled{};
    std::atomic<bool> g_stopRequested{};
    std::atomic_flag g_shutdownFinalized{};
    std::atomic<std::uintptr_t> g_enhancedCaptureImageBase{};
    std::uint64_t g_productionNextSnapshotTick{};
    std::array<EnhancedVtableSurveyCandidate,
        EnhancedVtableSurveyCapacity> g_enhancedVtableSurveySamples{};
    std::array<EnhancedVtableSurveyGroup,
        EnhancedVtableSurveyGroupCapacity> g_enhancedVtableSurveyGroups{};
    std::size_t g_enhancedVtableSurveyShown{};
    std::size_t g_enhancedVtableSurveyGroupCount{};
    std::uint64_t g_enhancedVtableSurveyUntrackedGroups{};
    std::array<EnhancedVtableLayoutSurvey,
        EnhancedVtableLayoutTypeSlots.size() *
            EnhancedVtableLayoutArgumentDeltas.size()>
        g_enhancedVtableLayoutSurveys{};
    std::uintptr_t g_enhancedVtableSurveyImageBase{};
    std::uintptr_t g_enhancedVtableSurveyDataBase{};
    std::size_t g_enhancedVtableSurveyImageSize{};
    std::size_t g_enhancedVtableSurveyDataSize{};
    std::size_t g_enhancedVtableSurveyCursor{};
    std::uint64_t g_enhancedVtableSurveyMatches{};
    std::uint32_t g_enhancedVtableSurveyReadFailures{};
    std::uint32_t g_enhancedVtableSurveyState{};
    void* g_damageTarget{};
    std::atomic<DamageDispatch> g_originalDamage{};
    void* g_damageProcessTarget{};
    std::atomic<DamageProcessDispatch> g_originalDamageProcess{};
    thread_local std::array<DamageContext, RecentDamageContextCapacity> g_recentDamageContexts{};
    thread_local std::size_t g_recentDamageContextCount{};
    std::atomic<std::uint64_t> g_damageObserved{};
    std::atomic<std::uint64_t> g_meleeActionObserved{};
    std::atomic<std::uint64_t> g_shockingGunshotObserved{};
    std::atomic<std::uint64_t> g_visibleWeaponObserved{};
    std::atomic<std::uint64_t> g_gunShotObserved{};
    std::atomic<std::uint64_t> g_bulletImpactObserved{};
    std::atomic<std::uint64_t> g_whizzedByObserved{};
    std::atomic<std::uint64_t> g_entityDamagedObserved{};
    std::atomic<std::uint64_t> g_damageMetadataObserved{};

    void InitializeDetailedIds() noexcept
    {
        for (auto& value : g_detailedEventIds)
        {
            value.store(EmptyDetailedEventId, std::memory_order_relaxed);
        }
    }

    [[nodiscard]] bool IsDetailedEventId(std::uint32_t eventId) noexcept
    {
        return eventId != EmptyDetailedEventId && std::ranges::any_of(g_detailedEventIds,
            [eventId](const auto& value) { return value.load(std::memory_order_relaxed) == eventId; });
    }

    void InitializeCaptureStreamMasks() noexcept
    {
        for (auto& value : g_captureStreamMasks)
        {
            value.store(0, std::memory_order_relaxed);
        }
    }

    void InitializeCatalogCaptureStreamMasks() noexcept
    {
        for (auto& value : g_catalogCaptureStreamMasks)
        {
            value.store(0, std::memory_order_relaxed);
        }
        g_catalogCaptureEnabled.store(false, std::memory_order_relaxed);
    }


    [[nodiscard]] bool TryGetCatalogEventIndex(
        std::uint32_t catalogEventId,
        std::size_t& index) noexcept
    {
        if (catalogEventId == 0 || catalogEventId > CatalogEventNames.size())
        {
            return false;
        }

        index = static_cast<std::size_t>(catalogEventId - 1u);
        return true;
    }

    [[nodiscard]] std::uint32_t ResolveCatalogEventId(
        void** vtable) noexcept
    {
#if defined(_M_X64) || defined(__x86_64__)
        if (vtable == nullptr)
        {
            return CatalogEventCacheMiss;
        }

        __try
        {
            const auto* locator =
                reinterpret_cast<const CompleteObjectLocator64*>(vtable[-1]);
            if (locator == nullptr || locator->Signature != 1u ||
                locator->TypeDescriptorRva <= 0 || locator->SelfRva <= 0)
            {
                return CatalogEventCacheMiss;
            }

            const auto locatorAddress = reinterpret_cast<std::uintptr_t>(locator);
            const auto selfRva = static_cast<std::uintptr_t>(locator->SelfRva);
            const auto typeRva = static_cast<std::uintptr_t>(locator->TypeDescriptorRva);
            constexpr std::size_t MaximumTypeNameBytes = 256;
            constexpr auto maximumAddress = (std::numeric_limits<std::uintptr_t>::max)();
            if (locatorAddress < selfRva) return CatalogEventCacheMiss;
            const auto imageBase = locatorAddress - selfRva;
            if (typeRva > maximumAddress - imageBase ||
                maximumAddress - (imageBase + typeRva) < sizeof(void*) * 2u + MaximumTypeNameBytes)
                return CatalogEventCacheMiss;
            const auto* typeName = reinterpret_cast<const char*>(imageBase + typeRva + sizeof(void*) * 2u);
            std::size_t length = 0;
            while (length < MaximumTypeNameBytes && typeName[length] != '\0') ++length;
            if (length == MaximumTypeNameBytes) return CatalogEventCacheMiss;
            const std::string_view name(typeName, length);
            const auto begin = name.find("CEvent");
            if (begin == std::string_view::npos) return CatalogEventCacheMiss;
            const auto end = name.find('@', begin);
            if (end == std::string_view::npos) return CatalogEventCacheMiss;
            const auto candidate = name.substr(begin, end - begin);
            const auto found = std::ranges::lower_bound(
                CatalogNameLookup, candidate, {}, &CatalogNameEntry::Name);
            return found == CatalogNameLookup.end() || found->Name != candidate
                ? CatalogEventCacheMiss : found->Id;
        }
        __except (EXCEPTION_EXECUTE_HANDLER)
        {
            return CatalogEventCacheMiss;
        }
#endif
        return CatalogEventCacheMiss;
    }

    [[nodiscard]] std::uint32_t ResolveCachedCatalogEventId(void** vtable) noexcept
    {
        if (!vtable) return CatalogEventCacheMiss;
        const auto key = reinterpret_cast<std::uintptr_t>(vtable);
        auto& slot = g_catalogVtableCache[(key >> 4u) & (CatalogVtableCacheCapacity - 1u)];
        if (!slot.Gate.test_and_set(std::memory_order_acquire))
        {
            const bool hit = slot.Key == key;
            const auto id = slot.Id;
            slot.Gate.clear(std::memory_order_release);
            if (hit) return id;
        }
        const auto resolved = ResolveCatalogEventId(vtable);
        if (!slot.Gate.test_and_set(std::memory_order_acquire))
        {
            slot.Key = key;
            slot.Id = resolved;
            slot.Gate.clear(std::memory_order_release);
        }
        return resolved;
    }

    [[nodiscard]] constexpr std::uint8_t StreamMask(EventStream stream) noexcept
    {
        switch (stream)
        {
        case EventStream::Reaction:
            return ReactionStreamMask;
        case EventStream::Group:
            return GroupStreamMask;
        case EventStream::Global:
            return GlobalStreamMask;
        default:
            return 0;
        }
    }

    [[nodiscard]] bool ShouldCaptureEvent(
        std::uint32_t eventId,
        EventStream stream) noexcept
    {
        if (eventId >= g_captureStreamMasks.size())
        {
            return false;
        }

        const std::uint8_t mask =
            g_captureStreamMasks[eventId].load(std::memory_order_relaxed);
        return (mask & StreamMask(stream)) != 0;
    }

    [[nodiscard]] bool ShouldCaptureCatalogEvent(
        void** vtable,
        EventStream stream,
        std::uint32_t& catalogEventId) noexcept
    {
        catalogEventId = 0;
        if (!g_catalogCaptureEnabled.load(std::memory_order_relaxed))
        {
            return false;
        }

        const std::uint32_t resolved = ResolveCachedCatalogEventId(vtable);
        if (resolved == CatalogEventCacheMiss)
        {
            return false;
        }

        std::size_t index = 0;
        if (!TryGetCatalogEventIndex(resolved, index))
        {
            return false;
        }

        const std::uint8_t mask =
            g_catalogCaptureStreamMasks[index].load(std::memory_order_relaxed);
        if ((mask & StreamMask(stream)) == 0)
        {
            return false;
        }

        catalogEventId = resolved;
        return true;
    }

    [[nodiscard]] std::atomic<std::uint64_t>* ObservedCounter(
        std::uint32_t eventId) noexcept
    {
        switch (eventId)
        {
        case 17:
            return &g_damageObserved;
        case 42:
            return &g_meleeActionObserved;
        case 91:
            return &g_shockingGunshotObserved;
        case 123:
            return &g_visibleWeaponObserved;
        case 124:
            return &g_gunShotObserved;
        case 125:
            return &g_bulletImpactObserved;
        case 126:
            return &g_whizzedByObserved;
        case 141:
            return &g_entityDamagedObserved;
        case EntityDamageMetadataEventId:
            return &g_damageMetadataObserved;
        default:
            return nullptr;
        }
    }

    void CountObserved(std::uint32_t eventId) noexcept
    {
        if (auto* counter = ObservedCounter(eventId); counter != nullptr)
        {
            counter->fetch_add(1, std::memory_order_relaxed);
        }
    }

    void StampRecord(EventRecord& record, EventStream stream) noexcept
    {
        record.Size = sizeof(EventRecord);
        record.Sequence = g_sequence.fetch_add(1, std::memory_order_relaxed) + 1;
        record.GameBuild = g_gameBuild.load(std::memory_order_relaxed);
        record.Stream = stream;

        LARGE_INTEGER counter{};
        if (QueryPerformanceCounter(&counter) != FALSE)
        {
            record.PerformanceCounter = counter.QuadPart;
        }
    }

    void CaptureDispatchContext(
        EventRecord& record,
        EventStream stream,
        void* group) noexcept
    {
        if (group == nullptr)
        {
            return;
        }

        __try
        {
            if (stream == EventStream::Reaction)
            {
                auto* bytes = static_cast<std::byte*>(group);
                void* entity = nullptr;

                constexpr std::ptrdiff_t PrimaryEntityOffset = 0x98;
                constexpr std::ptrdiff_t MirrorEntityOffset = 0xA0;
                void* primary =
                    *reinterpret_cast<void**>(bytes + PrimaryEntityOffset);
                void* mirror =
                    *reinterpret_cast<void**>(bytes + MirrorEntityOffset);
                const auto primaryAddress =
                    reinterpret_cast<std::uintptr_t>(primary);
                if (primary != nullptr &&
                    primary == mirror &&
                    primaryAddress >= 0x10000)
                {
                    entity = primary;
                }

                if (entity != nullptr)
                {
                    record.DispatchEntityAddress =
                        reinterpret_cast<std::uint64_t>(entity);
                    record.DispatchEntityCount = 1;
                    record.Flags =
                        record.Flags | RecordFlags::DispatchEntityAddress;
                }
                return;
            }

            if (stream == EventStream::Group)
            {
                constexpr std::ptrdiff_t EventCountOffset = 0x110;
                constexpr std::uint32_t MaximumEventCount = 32;
                auto* bytes = static_cast<std::byte*>(group);
                const std::uint32_t count =
                    *reinterpret_cast<std::uint32_t*>(bytes + EventCountOffset);
                if (count <= MaximumEventCount)
                {
                    record.DispatchEntityCount = count;
                }
            }
        }
        __except (EXCEPTION_EXECUTE_HANDLER)
        {
            record.DispatchEntityAddress = 0;
            record.DispatchEntityCount = 0;
        }
    }

    [[nodiscard]] std::size_t CaptureProbeBytes(
        std::byte* destination,
        std::size_t destinationCapacity,
        const std::byte* source,
        std::size_t requested) noexcept
    {
        if (destination == nullptr ||
            destinationCapacity == 0 ||
            source == nullptr ||
            requested == 0)
        {
            return 0;
        }

        const std::size_t limit = std::min(destinationCapacity, requested);
        std::size_t captured = 0;
        while (captured < limit)
        {
            const std::size_t chunk = std::min<std::size_t>(
                limit - captured,
                sizeof(std::uint64_t));
            bool readable = true;
            __try
            {
                std::memcpy(
                    destination + captured,
                    source + captured,
                    chunk);
            }
            __except (EXCEPTION_EXECUTE_HANDLER)
            {
                readable = false;
            }

            if (!readable)
            {
                break;
            }

            captured += chunk;
        }

        return captured;
    }

    void CaptureDetailedProbe(
        EventRecord& record,
        void* group,
        void* event) noexcept
    {
        if (event == nullptr ||
            (record.EventId != 17 &&
             record.EventId != 29 &&
             record.EventId != 42 &&
             record.EventId != 124 &&
             record.EventId != 125 &&
             record.EventId != 141 &&
             record.CatalogEventId == 0))
        {
            return;
        }

        std::size_t extent = 0;

        if (record.EventId == 29 ||
            record.CatalogEventId != 0)
        {
            const auto* eventSource =
                static_cast<const std::byte*>(event) + sizeof(void*);

            const std::size_t eventCaptured = CaptureProbeBytes(
                record.ProbeData.data(),
                record.ProbeData.size(),
                eventSource,
                AimEventProbeCapacity);

            extent = eventCaptured;

            if (group != nullptr &&
                record.ProbeData.size() > AimEventProbeCapacity)
            {
                const std::size_t groupCaptured = CaptureProbeBytes(
                    record.ProbeData.data() + AimEventProbeCapacity,
                    record.ProbeData.size() - AimEventProbeCapacity,
                    static_cast<const std::byte*>(group),
                    AimGroupProbeCapacity);

                if (groupCaptured != 0)
                {
                    extent = AimEventProbeCapacity + groupCaptured;
                }
            }
        }
        else
        {
            const auto* source =
                static_cast<const std::byte*>(event) + sizeof(void*);

            extent = CaptureProbeBytes(
                record.ProbeData.data(),
                record.ProbeData.size(),
                source,
                DetailedEventProbeCapacity);
        }

        if (extent != 0)
        {
            record.ProbeSize = static_cast<std::uint32_t>(extent);
            record.Flags = record.Flags | RecordFlags::ProbeData;
        }
    }

    [[nodiscard]] bool IsEnhancedCaptureRegion(std::uintptr_t address, std::size_t length,
        bool executable) noexcept
    {
        const auto base = g_enhancedCaptureImageBase.load(std::memory_order_relaxed);
        if (!base || address < base || !length || length > (std::numeric_limits<std::uintptr_t>::max)() - address)
            return false;
        MEMORY_BASIC_INFORMATION region{};
        if (VirtualQuery(reinterpret_cast<const void*>(address), &region, sizeof(region)) != sizeof(region) ||
            region.State != MEM_COMMIT || region.AllocationBase != reinterpret_cast<const void*>(base) ||
            (region.Protect & (PAGE_GUARD | PAGE_NOACCESS))) return false;
        const auto start = reinterpret_cast<std::uintptr_t>(region.BaseAddress);
        if (address < start || address - start >= region.RegionSize || length > region.RegionSize - (address - start))
            return false;
        const auto protection = region.Protect & 0xFFu;
        if (executable)
            return protection == PAGE_EXECUTE || protection == PAGE_EXECUTE_READ ||
                protection == PAGE_EXECUTE_READWRITE || protection == PAGE_EXECUTE_WRITECOPY;
        return protection == PAGE_READONLY || protection == PAGE_READWRITE || protection == PAGE_WRITECOPY ||
            protection == PAGE_EXECUTE_READ || protection == PAGE_EXECUTE_READWRITE || protection == PAGE_EXECUTE_WRITECOPY;
    }

    void QueueProductionRecord(const EventRecord& record, CaptureMetrics* metrics) noexcept
    {
        if (GetStatus() != Status::Ready)
        {
            CountMetric(metrics, CaptureMetric::StoppedBeforeQueue);
            return;
        }
        const bool queued = EventQueue::Instance().TryPush(record);
        CountMetric(metrics, queued ? CaptureMetric::Queued : CaptureMetric::QueueRejected);
    }

    void CaptureEvent(EventStream stream, void* group, void* event) noexcept
    {
        if (GetStatus() != Status::Ready) return;
        const bool enhanced = g_gameEdition.load(std::memory_order_relaxed) == GameEdition::Enhanced;
        auto* metrics = MetricsFor(stream);
        CountMetric(metrics, CaptureMetric::Hits);
        if (!event)
        {
            CountMetric(metrics, CaptureMetric::NullEvent);
            return;
        }

        EventRecord record{};
        StampRecord(record, stream);
        record.GroupAddress = reinterpret_cast<std::uint64_t>(group);
        record.EventAddress = reinterpret_cast<std::uint64_t>(event);
        __try
        {
            auto** vtable = *reinterpret_cast<void***>(event);
            if (!vtable)
            {
                CountMetric(metrics, CaptureMetric::NullVtable);
                return;
            }
            const auto idOffset = g_eventIdVFuncOffset.load(std::memory_order_relaxed);
            const auto argumentsOffset = g_eventArgumentsVFuncOffset.load(std::memory_order_relaxed);
            const auto entityOffset = g_eventEntityVFuncOffset.load(std::memory_order_relaxed);
            if (idOffset == 0 || argumentsOffset == 0 || entityOffset == 0 ||
                idOffset % sizeof(void*) != 0 || argumentsOffset % sizeof(void*) != 0 ||
                entityOffset % sizeof(void*) != 0)
            {
                CountMetric(metrics, CaptureMetric::InvalidLayout);
                return;
            }
            if (enhanced && !IsEnhancedCaptureRegion(reinterpret_cast<std::uintptr_t>(vtable),
                    static_cast<std::size_t>((std::max)({idOffset, argumentsOffset, entityOffset})) + sizeof(void*), false))
            {
                CountMetric(metrics, CaptureMetric::RegionRejected);
                return;
            }
            const auto getId = reinterpret_cast<GetEventId>(vtable[idOffset / sizeof(void*)]);
            const auto getArguments = reinterpret_cast<GetEventArguments>(vtable[argumentsOffset / sizeof(void*)]);
            const auto getEntity = reinterpret_cast<GetEventEntity>(vtable[entityOffset / sizeof(void*)]);
            if (!getId || !getArguments)
            {
                CountMetric(metrics, CaptureMetric::NullMethods);
                return;
            }
            if (enhanced && !IsEnhancedCaptureRegion(reinterpret_cast<std::uintptr_t>(getId), 1u, true))
            {
                CountMetric(metrics, CaptureMetric::RegionRejected);
                return;
            }
            const auto actualEventId = static_cast<std::uint32_t>(getId(event));
            CountMetric(metrics, CaptureMetric::IdRead);
            if (actualEventId >= g_captureStreamMasks.size())
                CountMetric(metrics, CaptureMetric::IdOutsideDirectRange);
            CountObserved(actualEventId);

            const bool directCapture = ShouldCaptureEvent(actualEventId, stream);
            std::uint32_t catalogEventId = 0;
            const bool catalogCapture = ShouldCaptureCatalogEvent(vtable, stream, catalogEventId);
            if (!directCapture && !catalogCapture)
            {
                CountMetric(metrics, CaptureMetric::Filtered);
                return;
            }
            CountMetric(metrics, CaptureMetric::Selected);
            if (directCapture) CountMetric(metrics, CaptureMetric::DirectInterest);
            if (catalogCapture) CountMetric(metrics, CaptureMetric::CatalogInterest);
            if (catalogEventId == 0 && directCapture)
            {
                const auto resolved = ResolveCachedCatalogEventId(vtable);
                if (resolved != CatalogEventCacheMiss) catalogEventId = resolved;
            }
            record.EventId = actualEventId;
            record.CatalogEventId = catalogEventId;
            const bool detailedCapture = IsDetailedEventId(actualEventId) || catalogCapture;
            if (detailedCapture)
            {
                CountMetric(metrics, CaptureMetric::Detailed);
                CaptureDispatchContext(record, stream, group);
                if (record.DispatchEntityAddress != 0) CountMetric(metrics, CaptureMetric::DispatchEntityPresent);
            }
            if (enhanced && ((getEntity && !IsEnhancedCaptureRegion(reinterpret_cast<std::uintptr_t>(getEntity), 1u, true)) ||
                    (detailedCapture && !IsEnhancedCaptureRegion(reinterpret_cast<std::uintptr_t>(getArguments), 1u, true))))
            {
                CountMetric(metrics, CaptureMetric::RegionRejected);
                return;
            }
            if (getEntity)
            {
                CountMetric(metrics, CaptureMetric::EntityAttempted);
                if (void* entity = getEntity(event); entity)
                {
                    record.RelatedEntityAddress = reinterpret_cast<std::uint64_t>(entity);
                    record.Flags = record.Flags | RecordFlags::RelatedEntityAddress;
                    CountMetric(metrics, CaptureMetric::EntityPresent);
                }
            }
            if (detailedCapture)
            {
                CountMetric(metrics, CaptureMetric::ArgumentsAttempted);
                bool captured = false;
                for (std::uint32_t count = 0; count <= ArgumentCapacity; ++count)
                {
                    record.Arguments.fill(0);
                    if (!getArguments(event, record.Arguments.data(), static_cast<std::size_t>(count) * sizeof(std::uint64_t)))
                        continue;
                    std::ranges::fill(std::span(record.Arguments).subspan(count), std::uint64_t{0});
                    record.ArgumentCount = count;
                    record.Flags = record.Flags | RecordFlags::Arguments;
                    captured = true;
                    CountMetric(metrics, CaptureMetric::ArgumentsPresent);
                    if (count == 0) CountMetric(metrics, CaptureMetric::ArgumentsEmpty);
                    break;
                }
                if (!captured)
                {
                    record.Arguments.fill(0);
                    CountMetric(metrics, CaptureMetric::ArgumentsUnavailable);
                }
            }
            CaptureDetailedProbe(record, group, event);
            if (record.ProbeSize != 0) CountMetric(metrics, CaptureMetric::ProbePresent);
        }
        __except (EXCEPTION_EXECUTE_HANDLER)
        {
            CountMetric(metrics, CaptureMetric::Fault);
            return;
        }
        QueueProductionRecord(record, metrics);
    }

    [[nodiscard]] bool TryCaptureDamageContext(
        DamageProcessData* damage,
        void* victim,
        DamageContext& context) noexcept
    {
        if (damage == nullptr || victim == nullptr)
        {
            return false;
        }

        __try
        {
            context = {
                .Victim = victim,
                .Culprit = damage->Culprit,
                .Weapon = damage->Weapon,
                .BaseDamage = damage->BaseDamage
            };
        }
        __except (EXCEPTION_EXECUTE_HANDLER)
        {
            return false;
        }

        return std::isfinite(context.BaseDamage) && context.BaseDamage >= 0.0f;
    }

    [[nodiscard]] std::int64_t CurrentPerformanceCounter() noexcept
    {
        LARGE_INTEGER counter{};
        return QueryPerformanceCounter(&counter) != FALSE
            ? counter.QuadPart
            : 0;
    }

    void PurgeRecentDamageContexts(std::int64_t now) noexcept
    {
        if (g_recentDamageContextCount == 0)
        {
            return;
        }

        const std::uint64_t frequency =
            g_performanceFrequency.load(std::memory_order_relaxed);
        if (now <= 0 || frequency == 0)
        {
            return;
        }

        const std::uint64_t lifetime = std::max<std::uint64_t>(1, frequency / 10);
        std::size_t write = 0;
        for (std::size_t read = 0; read < g_recentDamageContextCount; ++read)
        {
            const DamageContext& context = g_recentDamageContexts[read];
            const bool expired =
                context.CompletedAt > 0 &&
                now >= context.CompletedAt &&
                static_cast<std::uint64_t>(now - context.CompletedAt) > lifetime;
            if (!expired)
            {
                if (write != read)
                {
                    g_recentDamageContexts[write] = context;
                }
                ++write;
            }
        }

        for (std::size_t index = write;
             index < g_recentDamageContextCount;
             ++index)
        {
            g_recentDamageContexts[index] = {};
        }
        g_recentDamageContextCount = write;
    }

    void RememberRecentDamageContext(DamageContext context) noexcept
    {
        context.CompletedAt = CurrentPerformanceCounter();
        PurgeRecentDamageContexts(context.CompletedAt);

        if (g_recentDamageContextCount == g_recentDamageContexts.size())
        {
            std::shift_left(g_recentDamageContexts.begin(), g_recentDamageContexts.end(), 1);
            --g_recentDamageContextCount;
        }

        g_recentDamageContexts[g_recentDamageContextCount] = context;
        ++g_recentDamageContextCount;
    }

    [[nodiscard]] DamageMagnitude ResolveDamageMagnitude(
        void* victim,
        void* culprit,
        std::uint32_t weapon) noexcept
    {
        const std::int64_t now = CurrentPerformanceCounter();
        PurgeRecentDamageContexts(now);
        for (std::size_t offset = 0;
             offset < g_recentDamageContextCount;
             ++offset)
        {
            const std::size_t index =
                g_recentDamageContextCount - offset - 1;
            const DamageContext& context = g_recentDamageContexts[index];
            if (context.Victim != victim ||
                context.Culprit != culprit ||
                context.Weapon != weapon)
            {
                continue;
            }

            const DamageMagnitude magnitude{
                .Value = context.BaseDamage,
                .Source = DamageMagnitudeSource::DamageProcess
            };
            std::shift_left(
                g_recentDamageContexts.begin() + index,
                g_recentDamageContexts.begin() + g_recentDamageContextCount,
                1);
            --g_recentDamageContextCount;
            g_recentDamageContexts[g_recentDamageContextCount] = {};
            return magnitude;
        }

        return {};
    }

    [[nodiscard]] EventRecord CreateDamageRecord(
        void* victim,
        void* culprit,
        std::uint32_t weapon,
        std::uint32_t time,
        bool state) noexcept
    {
        EventRecord record{};
        StampRecord(record, EventStream::Damage);
        record.EventId = EntityDamageMetadataEventId;
        CountObserved(record.EventId);

        if (victim != nullptr)
        {
            record.RelatedEntityAddress = reinterpret_cast<std::uint64_t>(victim);
            record.Flags = record.Flags | RecordFlags::RelatedEntityAddress;
        }

        const DamageMagnitude magnitude = ResolveDamageMagnitude(
            victim,
            culprit,
            weapon);

        record.ArgumentCount = 6;
        record.Arguments[0] = reinterpret_cast<std::uint64_t>(culprit);
        record.Arguments[1] = weapon;
        record.Arguments[2] = time;
        record.Arguments[3] = state ? 1u : 0u;
        record.Arguments[4] = std::bit_cast<std::uint32_t>(magnitude.Value);
        record.Arguments[5] = static_cast<std::uint32_t>(magnitude.Source);
        record.Flags = record.Flags | RecordFlags::Arguments;
        return record;
    }

    template<EventStream Stream>
    void* HookReceiver(void* group, void* event)
    {
        constexpr auto index = std::to_underlying(Stream);
        static_assert(index < g_originals.size());
        CaptureEvent(Stream, group, event);
        return g_originals[index].load(std::memory_order_acquire)(group, event);
    }

    void HookDamage(
        void* victim,
        void* culprit,
        std::uint32_t weapon,
        std::uint32_t time,
        bool state)
    {
        g_originalDamage.load(std::memory_order_acquire)(victim, culprit, weapon, time, state);
        if (GetStatus() == Status::Ready)
        {
            auto* metrics = MetricsFor(EventStream::Damage);
            CountMetric(metrics, CaptureMetric::Hits);
            const auto record = CreateDamageRecord(victim, culprit, weapon, time, state);
            CountMetric(metrics, CaptureMetric::Selected);
            CountMetric(metrics, CaptureMetric::ArgumentsPresent);
            if (victim) CountMetric(metrics, CaptureMetric::EntityPresent);
            QueueProductionRecord(record, metrics);
        }
    }

    bool HookDamageProcess(
        DamageProcessData* damage,
        void* victim,
        std::uintptr_t a3,
        std::uintptr_t a4,
        std::uintptr_t a5,
        std::uintptr_t a6)
    {
        const bool result = g_originalDamageProcess.load(std::memory_order_acquire)(
            damage,
            victim,
            a3,
            a4,
            a5,
            a6);

        DamageContext context{};
        if (GetStatus() == Status::Ready &&
            g_optionalDamageEnabled.load(std::memory_order_acquire) && TryCaptureDamageContext(damage, victim, context))
        {
            RememberRecentDamageContext(context);
        }
        return result;
    }


    constexpr std::array<EventDispatch, 3> Hooks{
        &HookReceiver<EventStream::Reaction>,
        &HookReceiver<EventStream::Group>,
        &HookReceiver<EventStream::Global>
    };

    void AppendDynamicProbeControlEvent(const char* phase, std::uint32_t reason) noexcept;

    template<class Dispatch>
    [[nodiscard]] MH_STATUS CreateOwnedHook(void* target, Dispatch detour,
        std::atomic<Dispatch>& original) noexcept
    {
        if (!g_ownsMinHook || target == nullptr || g_ownedHookCount == g_ownedHooks.size() ||
            std::ranges::contains(std::span(g_ownedHooks).first(g_ownedHookCount), target))
            return MH_ERROR_UNSUPPORTED_FUNCTION;
        void* trampoline{};
        const auto status = MH_CreateHook(target, reinterpret_cast<void*>(detour), &trampoline);
        if (status != MH_OK) return status;
        g_ownedHooks[g_ownedHookCount++] = target;
        if (trampoline == nullptr) return MH_ERROR_UNSUPPORTED_FUNCTION;
        original.store(reinterpret_cast<Dispatch>(trampoline), std::memory_order_release);
        return MH_OK;
    }

    void RollbackBeforePublication() noexcept
    {
        if (!g_ownsMinHook || g_hookPublicationAttempted) return;
        for (auto& target : std::span(g_ownedHooks).first(g_ownedHookCount))
        {
            if (target == nullptr) continue;
            const auto status = MH_RemoveHook(target);
            AppendDynamicProbeControlEvent("rollback-disabled-hook", static_cast<std::uint32_t>(status));
            if (status == MH_OK || status == MH_ERROR_NOT_CREATED) target = nullptr;
        }
        if (std::ranges::any_of(std::span(g_ownedHooks).first(g_ownedHookCount),
                [](void* target) { return target != nullptr; })) return;
        g_ownedHookCount = 0;
        const auto status = MH_Uninitialize();
        AppendDynamicProbeControlEvent("minhook-uninitialize-before-publication", static_cast<std::uint32_t>(status));
        if (status == MH_OK) g_ownsMinHook = false;
    }

    void InstallOptionalDamageProcessHook() noexcept
    {
        if (g_damageProcessTarget == nullptr) return;
        const auto created = CreateOwnedHook(g_damageProcessTarget,
            &HookDamageProcess, g_originalDamageProcess);
        AppendDynamicProbeControlEvent("optional-damage-create", static_cast<std::uint32_t>(created));
        if (created != MH_OK) return;
        const auto enabled = MH_EnableHook(g_damageProcessTarget);
        g_optionalDamageEnabled.store(enabled == MH_OK, std::memory_order_release);
        AppendDynamicProbeControlEvent("optional-damage-enable", static_cast<std::uint32_t>(enabled));
    }

    std::atomic<void**> g_gunTaskSlot{};
    void* g_gunTaskOriginal{};
    void* g_gunTaskRelay{};

    void CaptureGunTask(void* task, std::uint32_t, std::uint32_t phase) noexcept
    {
        constexpr std::ptrdiff_t pedOffset = 0x10;
        if (phase != 0 || task == nullptr || GetStatus() != Status::Ready) return;
        EventRecord record{};
        __try
        {
            record.RelatedEntityAddress = *reinterpret_cast<std::uint64_t*>(static_cast<std::byte*>(task) + pedOffset);
        }
        __except (EXCEPTION_EXECUTE_HANDLER)
        {
            return;
        }
        if (record.RelatedEntityAddress < 0x10000u) return;
        StampRecord(record, EventStream::Reaction);
        record.EventId = GunTaskStartedEventId;
        record.Flags = RecordFlags::RelatedEntityAddress;
        QueueProductionRecord(record, nullptr);
    }

    [[nodiscard]] void* CreateGunTaskRelay(void* original) noexcept
    {
        std::array<std::uint8_t, 84> code{
            0x51, 0x52, 0x41, 0x50, 0x41, 0x51,
            0x48, 0x83, 0xEC, 0x68,
            0x0F, 0x11, 0x44, 0x24, 0x20, 0x0F, 0x11, 0x4C, 0x24, 0x30,
            0x0F, 0x11, 0x54, 0x24, 0x40, 0x0F, 0x11, 0x5C, 0x24, 0x50,
            0x48, 0xB8, 0, 0, 0, 0, 0, 0, 0, 0, 0xFF, 0xD0,
            0x0F, 0x10, 0x44, 0x24, 0x20, 0x0F, 0x10, 0x4C, 0x24, 0x30,
            0x0F, 0x10, 0x54, 0x24, 0x40, 0x0F, 0x10, 0x5C, 0x24, 0x50,
            0x48, 0x83, 0xC4, 0x68,
            0x41, 0x59, 0x41, 0x58, 0x5A, 0x59,
            0x48, 0xB8, 0, 0, 0, 0, 0, 0, 0, 0, 0xFF, 0xE0};
        constexpr std::size_t captureOffset = 32;
        constexpr std::size_t originalOffset = 74;
        const auto capture = reinterpret_cast<std::uintptr_t>(&CaptureGunTask);
        const auto next = reinterpret_cast<std::uintptr_t>(original);
        std::memcpy(code.data() + captureOffset, &capture, sizeof(capture));
        std::memcpy(code.data() + originalOffset, &next, sizeof(next));
        void* relay = VirtualAlloc(nullptr, code.size(), MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
        if (relay == nullptr) return nullptr;
        std::memcpy(relay, code.data(), code.size());
        DWORD previous{};
        if (!VirtualProtect(relay, code.size(), PAGE_EXECUTE_READ, &previous) ||
            !FlushInstructionCache(GetCurrentProcess(), relay, code.size()))
        {
            VirtualFree(relay, 0, MEM_RELEASE);
            return nullptr;
        }
        return relay;
    }

    [[nodiscard]] bool ExchangeSlot(void** slot, void* expected, void* replacement) noexcept
    {
        DWORD protection{};
        if (!VirtualProtect(slot, sizeof(void*), PAGE_READWRITE, &protection)) return false;
        const bool exchanged = InterlockedCompareExchangePointer(slot, replacement, expected) == expected;
        DWORD ignored{};
        VirtualProtect(slot, sizeof(void*), protection, &ignored);
        return exchanged;
    }

    void InstallGunTaskEvent(void** slot) noexcept
    {
        bool installed = false;
        if (slot != nullptr)
        {
            g_gunTaskOriginal = *slot;
            g_gunTaskRelay = CreateGunTaskRelay(g_gunTaskOriginal);
            installed = g_gunTaskRelay != nullptr && ExchangeSlot(slot, g_gunTaskOriginal, g_gunTaskRelay);
            if (installed) g_gunTaskSlot.store(slot, std::memory_order_release);
        }
        Configuration::ReportGunTaskEvent(installed);
    }

    void RemoveGunTaskEvent() noexcept
    {
        if (void** slot = g_gunTaskSlot.exchange(nullptr, std::memory_order_acq_rel))
            static_cast<void>(ExchangeSlot(slot, g_gunTaskRelay, g_gunTaskOriginal));
    }

    [[nodiscard]] bool ReadDynamicProbePointer(
        std::uintptr_t address,
        std::uintptr_t& value) noexcept
    {
        SIZE_T read{};
        value = 0;
        return address != 0 &&
            ReadProcessMemory(
                GetCurrentProcess(),
                reinterpret_cast<const void*>(address),
                &value,
                sizeof(value),
                &read) != FALSE &&
            read == sizeof(value);
    }

    [[nodiscard]] bool ReadDynamicProbeImageBytes(
        std::uintptr_t address, std::uintptr_t imageBase,
        void* bytes, std::size_t size, bool executable) noexcept
    {
        if (imageBase == 0 || address < imageBase || size == 0 ||
            size > (std::numeric_limits<std::uintptr_t>::max)() - address)
            return false;
        for (auto cursor = address; cursor - address < size;)
        {
            MEMORY_BASIC_INFORMATION memory{};
            if (VirtualQuery(reinterpret_cast<const void*>(cursor),
                    &memory, sizeof(memory)) != sizeof(memory) ||
                memory.AllocationBase != reinterpret_cast<void*>(imageBase) ||
                memory.State != MEM_COMMIT ||
                (memory.Protect & (PAGE_GUARD | PAGE_NOACCESS)) != 0)
                return false;
            const DWORD protection = memory.Protect & 0xFFu;
            if (executable && protection != PAGE_EXECUTE &&
                protection != PAGE_EXECUTE_READ &&
                protection != PAGE_EXECUTE_READWRITE &&
                protection != PAGE_EXECUTE_WRITECOPY)
                return false;
            const auto region = reinterpret_cast<std::uintptr_t>(memory.BaseAddress);
            if (cursor < region || cursor - region >= memory.RegionSize)
                return false;
            cursor += std::min<std::size_t>(memory.RegionSize - (cursor - region),
                size - (cursor - address));
        }
        SIZE_T read{};
        return ReadProcessMemory(GetCurrentProcess(),
            reinterpret_cast<const void*>(address), bytes, size, &read) != FALSE &&
            read == size;
    }

    [[nodiscard]] bool ReadDynamicProbeCodeBytes(
        std::uintptr_t address, std::uintptr_t imageBase,
        std::array<std::uint8_t, 16>& bytes) noexcept
    {
        return ReadDynamicProbeImageBytes(address, imageBase,
            bytes.data(), bytes.size(), true);
    }

    [[nodiscard]] MethodTrace::Result TraceDynamicProbeMethod(
        std::uintptr_t address, std::uintptr_t imageBase) noexcept
    {
        return MethodTrace::Resolve(address,
            [imageBase](std::uintptr_t at, void* bytes, std::size_t size) noexcept
            { return ReadDynamicProbeImageBytes(at, imageBase, bytes, size, true); },
            [imageBase](std::uintptr_t at, std::uintptr_t& value) noexcept
            { return ReadDynamicProbeImageBytes(at, imageBase, &value, sizeof(value), false); });
    }

    [[nodiscard]] std::array<char, 33> MethodBytesHex(
        const std::array<std::uint8_t, 16>& bytes) noexcept
    {
        std::array<char, 33> hex{};
        constexpr char digits[] = "0123456789ABCDEF";
        for (std::size_t i = 0; i < bytes.size(); ++i)
        {
            hex[i * 2] = digits[bytes[i] >> 4];
            hex[i * 2 + 1] = digits[bytes[i] & 0x0Fu];
        }
        return hex;
    }

    void AppendMethodTrace(CEventGenerator::Configuration::DiagnosticWriter* file, const char* evidence,
        std::uint64_t witness, std::uint32_t slot, std::uintptr_t target,
        std::uintptr_t imageBase, const MethodTrace::Result& trace) noexcept
    {
        const auto rva = [imageBase](std::uintptr_t address) noexcept
        {
            MEMORY_BASIC_INFORMATION info{};
            return imageBase != 0 && address >= imageBase &&
                VirtualQuery(reinterpret_cast<const void*>(address), &info, sizeof(info)) == sizeof(info) &&
                info.AllocationBase == reinterpret_cast<void*>(imageBase)
                ? static_cast<unsigned long long>(address - imageBase) : 0ull;
        };
        const auto constant = MethodTrace::AnalyzeConstantReturn(trace);
        CEventGenerator::Configuration::DiagnosticPrint(file,
            "MethodResolution=1;Evidence=%s;Witness=%llu;Slot=0x%X;EntryRva=0x%llX;Stop=%u;BodyRva=0x%llX;Steps=%zu;BodyBytes=%s;ConstantKnown=%u;ConstantValue=%u;ReturnWidth=%u;ReturnTail=%u;CEventIdentity=unverified;HookAdmission=no\n",
            evidence, static_cast<unsigned long long>(witness), slot, rva(target),
            static_cast<unsigned>(trace.Reason), rva(trace.Body), trace.Count,
            trace.Reason == MethodTrace::Stop::Body ? MethodBytesHex(trace.Bytes).data() : "",
            constant ? 1u : 0u, constant ? constant->Value : 0u,
            constant ? static_cast<unsigned>(constant->Width) : 0u,
            constant ? static_cast<unsigned>(constant->Tail) : 0u);
        for (std::size_t i = 0; i < trace.Count; ++i)
        {
            const auto& step = trace.Steps[i];
            CEventGenerator::Configuration::DiagnosticPrint(file,
                "MethodResolutionStep=1;Evidence=%s;Witness=%llu;Slot=0x%X;Index=%zu;Rva=0x%llX;NextRva=0x%llX;Transfer=%u;Bytes=%s;CEventIdentity=unverified\n",
                evidence, static_cast<unsigned long long>(witness), slot, i,
                rva(step.Address), rva(step.Next), static_cast<unsigned>(step.Kind),
                MethodBytesHex(step.Bytes).data());
        }
    }

    void LookupMainImageFunctionRange(
        std::uintptr_t instruction,
        std::uintptr_t imageBase,
        std::uint32_t& beginRva,
        std::uint32_t& endRva) noexcept
    {
        beginRva = 0u;
        endRva = 0u;
        if (imageBase == 0u || instruction < imageBase ||
            instruction - imageBase >
                std::numeric_limits<std::uint32_t>::max())
        {
            return;
        }
        DWORD64 functionImageBase{};
        const auto function = RtlLookupFunctionEntry(
            static_cast<DWORD64>(instruction), &functionImageBase, nullptr);
        if (function != nullptr && functionImageBase == imageBase &&
            function->BeginAddress <= instruction - imageBase &&
            instruction - imageBase < function->EndAddress)
        {
            beginRva = function->BeginAddress;
            endRva = function->EndAddress;
        }
    }

    [[nodiscard]] std::uint32_t ClassifyVtablePredecessor(
        std::uintptr_t vtable,
        std::uintptr_t imageBase,
        std::uint32_t& predecessorRva) noexcept
    {
        predecessorRva = 0u;
        std::uintptr_t predecessor{};
        if (vtable < sizeof(std::uintptr_t) ||
            !ReadDynamicProbePointer(
                vtable - sizeof(std::uintptr_t), predecessor))
        {
            return 0u;
        }
        if (predecessor == 0u)
        {
            return 1u;
        }
        MEMORY_BASIC_INFORMATION memory{};
        if (VirtualQuery(reinterpret_cast<const void*>(predecessor),
                &memory, sizeof(memory)) != sizeof(memory) ||
            memory.AllocationBase != reinterpret_cast<void*>(imageBase))
        {
            return 4u;
        }
        if (predecessor >= imageBase &&
            predecessor - imageBase <=
                std::numeric_limits<std::uint32_t>::max())
        {
            predecessorRva = static_cast<std::uint32_t>(
                predecessor - imageBase);
        }
        std::array<std::uint8_t, 16> bytes{};
        return ReadDynamicProbeCodeBytes(predecessor, imageBase, bytes)
            ? 2u : 3u;
    }

    void RememberEnhancedVtableLayout(
        EnhancedVtableLayoutSurvey& layout,
        std::uint32_t vtableRva,
        std::uint32_t typeValue,
        std::uint32_t argumentsShape,
        std::uintptr_t imageBase) noexcept
    {
        if (layout.Matches == 0u)
        {
            layout.FirstVtableRva = vtableRva;
            layout.FirstType = typeValue;
        }
        ++layout.Matches;
        layout.LastVtableRva = vtableRva;
        ++layout.ArgumentsShapeMatches[argumentsShape];
        if (argumentsShape == 1u &&
            layout.FirstTrueVtableRva == 0u)
        {
            layout.FirstTrueVtableRva = vtableRva;
            layout.FirstTrueType = typeValue;
        }
        if (std::ranges::binary_search(DynamicProbeTaskLikeTypes,
                typeValue))
        {
            ++layout.TaskEnumCollisions;
        }
        std::uint32_t predecessorRva{};
        const auto predecessorKind = ClassifyVtablePredecessor(
            imageBase + vtableRva, imageBase, predecessorRva);
        ++layout.PredecessorKinds[predecessorKind];
        if ((predecessorKind == 1u || predecessorKind == 3u) &&
            layout.FirstBoundaryVtableRva == 0u)
        {
            layout.FirstBoundaryVtableRva = vtableRva;
            layout.FirstBoundaryType = typeValue;
        }
    }

    void WriteLocatorSnapshot(const EventLocatorResult& located) noexcept
    {
        if (!CEventGenerator::Configuration::LogEnabled())
        {
            return;
        }

        std::array<wchar_t, MAX_PATH> path{};
        const DWORD length = GetModuleFileNameW(
            nullptr, path.data(), static_cast<DWORD>(path.size()));
        if (length == 0 || length >= path.size())
        {
            return;
        }
        const auto executablePath = path;
        wchar_t* slash = wcsrchr(path.data(), L'\\');
        wchar_t* slash2 = wcsrchr(path.data(), L'/');
        if (slash2 != nullptr && (slash == nullptr || slash2 > slash))
        {
            slash = slash2;
        }
        if (slash == nullptr)
        {
            return;
        }
        const auto prefix = static_cast<std::size_t>(
            slash + 1 - path.data());
        if (prefix + std::size(DiagnosticLogName) > path.size() ||
            wcscpy_s(slash + 1, path.size() - prefix, DiagnosticLogName) != 0)
        {
            return;
        }

        CEventGenerator::Configuration::DiagnosticWriter* file{};
        if ((file = CEventGenerator::Configuration::OpenDiagnostic()) == nullptr)
        {
            return;
        }
        const auto& d = located.Diagnostics;
        SYSTEMTIME localTime{};
        GetLocalTime(&localTime);
        CEventGenerator::Configuration::DiagnosticPrint(file,
            "%04u-%02u-%02uT%02u:%02u:%02u.%03u (local) - CEventGenerator locator snapshot\n",
            static_cast<unsigned int>(localTime.wYear),
            static_cast<unsigned int>(localTime.wMonth),
            static_cast<unsigned int>(localTime.wDay),
            static_cast<unsigned int>(localTime.wHour),
            static_cast<unsigned int>(localTime.wMinute),
            static_cast<unsigned int>(localTime.wSecond),
            static_cast<unsigned int>(localTime.wMilliseconds));
        DWORD versionHandle{};
        const DWORD versionSize =
            GetFileVersionInfoSizeW(executablePath.data(), &versionHandle);
        if (versionSize != 0)
        {
            std::unique_ptr<std::byte[]> versionData{
                new (std::nothrow) std::byte[versionSize]};
            if (versionData != nullptr && GetFileVersionInfoW(
                    executablePath.data(), 0, versionSize,
                    versionData.get()) != FALSE)
            {
                VS_FIXEDFILEINFO* fixed{};
                UINT fixedSize{};
                if (VerQueryValueW(
                        versionData.get(), L"\\",
                        reinterpret_cast<void**>(&fixed), &fixedSize) != FALSE &&
                    fixed != nullptr && fixedSize >= sizeof(VS_FIXEDFILEINFO))
                {
                    CEventGenerator::Configuration::DiagnosticPrint(file,
                        "executable-version=%u.%u.%u.%u\n",
                        static_cast<unsigned int>(
                            HIWORD(fixed->dwFileVersionMS)),
                        static_cast<unsigned int>(
                            LOWORD(fixed->dwFileVersionMS)),
                        static_cast<unsigned int>(
                            HIWORD(fixed->dwFileVersionLS)),
                        static_cast<unsigned int>(
                            LOWORD(fixed->dwFileVersionLS)));
                }
            }
        }
        CEventGenerator::Configuration::DiagnosticPrint(file, "locator-revision=%u\n", LocatorRevision);
        CEventGenerator::Configuration::DiagnosticPrint(file, "edition=%u build=%u state=%u failure=%u\n",
            std::to_underlying(located.Targets.Edition),
            located.Targets.GameBuild, std::to_underlying(located.State),
            std::to_underlying(d.Failure));
        if (d.FocusedAttempted)
        {
            CEventGenerator::Configuration::DiagnosticPrint(file, "focused-resolution: admitted=%u blockers=0x%X coverage-limited=%u family-mask=0x%X receiver-matches=%u,%u,%u receiver-rvas=0x%X,0x%X,0x%X helpers=0x%X,0x%X damage-profiles=%u (blockers:1=receiver-profile 2=helper-profile-or-target 4=receiver-semantics 8=family 16=damage-profile 32=type-anchor 64=coverage 128=live-recheck)\n",
                d.FocusedAdmitted ? 1u : 0u, d.FocusedBlockers, d.FocusedCoverageLimited ? 1u : 0u,
                d.FocusedFamilyMask, d.FocusedReceiverMatches[0], d.FocusedReceiverMatches[1], d.FocusedReceiverMatches[2],
                d.FocusedReceivers[0], d.FocusedReceivers[1], d.FocusedReceivers[2],
                d.FocusedHelpers[0], d.FocusedHelpers[1], d.FocusedDamageProfiles);
            CEventGenerator::Configuration::DiagnosticPrint(file, "focused-coverage: reasons=0x%X unreadable-profile-frames=%u diagnostic-limited=%u live-recheck-attempted=%u live-recheck-passed=%u (reasons:1=runtime-table 2=snapshot 4=profile-frame-unreadable)\n",
                d.FocusedCoverageReasons, d.FocusedUnreadableProfileFrames, d.FocusedDiagnosticLimited ? 1u : 0u,
                d.FocusedLiveRecheckAttempted ? 1u : 0u, d.FocusedLiveRecheckPassed ? 1u : 0u);
            CEventGenerator::Configuration::DiagnosticPrint(file, "focused-damage-contract: raw-matches=%u entry=0x%X record-callee=0x%X reference-helper=0x%X direct-mask=0x%X forwarded-mask=0x%X evidence=0x%X (evidence:1=wrapper-abi 2=shared-reference-edges 4=record-profile 8=dependency-coverage)\n",
                d.FocusedDamageRawMatches, d.FocusedDamageEntry, d.FocusedDamageRecord,
                d.FocusedReferenceHelper, d.FocusedDamageDirectMask, d.FocusedDamageForwardMask, d.FocusedDamageEvidenceMask);
            CEventGenerator::Configuration::DiagnosticPrint(file, "focused-damage-dependencies: missing=0x%X targets=0x%X,0x%X,0x%X,0x%X,0x%X,0x%X (bit indexes correspond to targets)\n",
                d.FocusedMissingDependencies, d.FocusedDamageCallTargets[0], d.FocusedDamageCallTargets[1],
                d.FocusedDamageCallTargets[2], d.FocusedDamageCallTargets[3], d.FocusedDamageCallTargets[4], d.FocusedDamageCallTargets[5]);
            CEventGenerator::Configuration::DiagnosticPrint(file, "focused-leaf-recheck: failure-mask=0x%X\n", d.FocusedLeafLiveFailureMask);
            for (std::size_t i = 0; i < d.FocusedDependencies.size(); ++i)
            {
                const auto& dependency = d.FocusedDependencies[i];
                if (!dependency.EntryRva) continue;
                CEventGenerator::Configuration::DiagnosticPrint(file, "focused-dependency: index=%zu entry=0x%X end=0x%X kind=%u failure=%u recheck-failure=%u slot=0x%X target=0x%llX allocation=0x%llX protection=0x%X memory-type=0x%X memory-state=0x%X target-prefix-length=%u target-prefix=",
                    i, dependency.EntryRva, dependency.EndRva, std::to_underlying(dependency.Kind),
                    std::to_underlying(dependency.Failure), std::to_underlying(dependency.RecheckFailure),
                    dependency.SlotRva, static_cast<unsigned long long>(dependency.Target),
                    static_cast<unsigned long long>(dependency.TargetAllocation), dependency.TargetProtection,
                    dependency.TargetMemoryType, dependency.TargetMemoryState, dependency.TargetBytesRead);
                for (const auto byte : std::span(dependency.TargetPrefix).first(
                    std::min<std::size_t>(dependency.TargetBytesRead, dependency.TargetPrefix.size())))
                    CEventGenerator::Configuration::DiagnosticPrint(file, "%02X", static_cast<unsigned>(byte));
                CEventGenerator::Configuration::DiagnosticPrint(file, " (kind:0=unknown 1=runtime-frame 2=conditional-tail; failure:0=none 1=invalid-entry 2=invalid-frame 3=unreadable-code 4=missing-metadata 5=metadata-conflict 6=tail-shape 7=slot-range 8=slot-unreadable 9=target-not-executable-image 10=target-unreadable 11=slot-changed 12=code-changed 13=target-changed 14=tail-cycle 15=pair-conflict)\n");
            }
            CEventGenerator::Configuration::DiagnosticPrint(file, "focused-reverse: frames=%u single=%u both=%u analyzed=%u shown=%u scope=raw-E8-seeds-then-CFG;damage-profile=normalized-known-Enhanced-wrapper;diagnostic-only\n",
                d.FocusedReverseFrames, d.FocusedReverseSingle, d.FocusedReverseBoth,
                d.FocusedReverseAnalyzed, d.FocusedDamageShown);
            for (const auto& candidate : std::span(d.FocusedDamage).first(
                std::min<std::size_t>(d.FocusedDamageShown, d.FocusedDamage.size())))
            {
                const auto& e = candidate.Endpoint;
                CEventGenerator::Configuration::DiagnosticPrint(file, "focused-damage: entry=0x%X helper-a=%u helper-b=%u profile=%u score=%u instructions=%u unknown-exits=%u cross-edges=%u returns=%u argument-mask=0x%X wide-mask=0x%X narrow-mask=0x%X scalar-dereference-mask=0x%X higher-stack-loads=%u calls=%u resolved=%u budget=%u identity=unverified\n",
                    e.EntryRva, candidate.HelperACalls, candidate.HelperBCalls, candidate.ProfileMatch ? 1u : 0u,
                    e.Score, e.Instructions, e.UnknownExits, e.CrossEdges, e.Returns,
                    e.ArgumentMask, e.WideArgumentMask, e.NarrowArgumentMask, e.ScalarDereferenceMask,
                    e.HigherStackLoads, e.DirectCalls, e.ResolvedCalls, e.BudgetExceeded ? 1u : 0u);
            }
        }
        CEventGenerator::Configuration::DiagnosticPrint(file, "semantic-audit: attempted=%u failed=%u snapshot-bytes=%llu snapshot-failures=%u runtime-table=%u runtime-entries=%u invalid-entries=%u oversize-entries=%u instruction-visits=%u budget-limited=%u shown=%u mode=read-only-analysis roles=0:Reaction,1:Group,2:Global,3:Damage generic-ranking-admission=no\n",
            d.SemanticAuditAttempted ? 1u : 0u, d.SemanticAuditFailed ? 1u : 0u,
            static_cast<unsigned long long>(d.SemanticSnapshotBytes), d.SemanticSnapshotFailures,
            d.SemanticRuntimeTableValid ? 1u : 0u, d.SemanticRuntimeEntries, d.SemanticInvalidEntries,
            d.SemanticOversizeEntries, d.SemanticInstructionCount, d.SemanticBudgetExceeded ? 1u : 0u,
            d.SemanticShown);
        for (std::size_t role = 0; role < d.SemanticSeeds.size(); ++role)
            CEventGenerator::Configuration::DiagnosticPrint(file, "semantic-role: role=%zu seeds=%u analyzed=%u candidates=%u pair-limit=24 sample-limit=8\n",
                role, d.SemanticSeeds[role], d.SemanticAnalyzed[role], d.SemanticCandidates[role]);
        for (const auto& e : std::span(d.SemanticEndpoints).first(
                std::min<std::size_t>(d.SemanticShown, d.SemanticEndpoints.size())))
        {
            CEventGenerator::Configuration::DiagnosticPrint(file, "semantic-endpoint: role=%u entry=0x%X score=%u instructions=%u unknown-exits=%u outside-root-instructions=%u returns=%u cmp=%u cmp-from-rcx=%u cmp-field=0x%X slots=%u,%u,%u origin-slots=%u,%u,%u argument-mask=0x%X wide-mask=0x%X narrow-mask=0x%X scalar-dereference-mask=0x%X higher-stack-loads=%u direct-calls=%u resolved-calls=%u constructor-calls=%u budget=%u calls-omitted=%u calls=",
                e.Role, e.EntryRva, e.Score, e.Instructions, e.UnknownExits, e.CrossEdges, e.Returns,
                e.ComparisonCount, e.ReceiverComparisons, e.ComparisonField,
                e.VirtualCounts[0], e.VirtualCounts[1], e.VirtualCounts[2],
                e.OriginVirtualCounts[0], e.OriginVirtualCounts[1], e.OriginVirtualCounts[2],
                e.ArgumentMask, e.WideArgumentMask, e.NarrowArgumentMask, e.ScalarDereferenceMask, e.HigherStackLoads,
                e.DirectCalls, e.ResolvedCalls, e.ConstructorCalls,
                e.BudgetExceeded ? 1u : 0u, e.CallsOmitted);
            for (std::size_t i = 0; i < e.CallRvas.size() && e.CallCounts[i]; ++i)
                CEventGenerator::Configuration::DiagnosticPrint(file, "0x%X:%u,", e.CallRvas[i], e.CallCounts[i]);
            CEventGenerator::Configuration::DiagnosticPrint(file, " scope=decoded-possible-paths-not-runtime-identity\n");
        }
        CEventGenerator::Configuration::DiagnosticPrint(file, "semantic-helper-summary: pairs=%u four-role-pairs=%u shown=%u scope=top-ranked-partial-or-complete-cfg-candidates identity=unverified abi=unverified hook-admission=no\n",
            d.SemanticHelperPairs, d.SemanticFullHelperPairs, d.SemanticHelperShown);
        for (const auto& e : std::span(d.SemanticHelpers).first(
                std::min<std::size_t>(d.SemanticHelperShown, d.SemanticHelpers.size())))
            CEventGenerator::Configuration::DiagnosticPrint(file, "semantic-helper-pair: a=0x%X b=0x%X role-mask=0x%X complete-role-mask=0x%X distinct-example-entries=%u counts=%u,%u,%u,%u example-entries=0x%X,0x%X,0x%X,0x%X evidence=shared-static-call-multiplicity\n",
                e.HelperA, e.HelperB, e.RoleMask, e.CompleteRoleMask, e.DistinctExampleEntries, e.Counts[0], e.Counts[1], e.Counts[2], e.Counts[3],
                e.Entries[0], e.Entries[1], e.Entries[2], e.Entries[3]);
        if (located.Targets.Edition == GameEdition::Enhanced && d.SemanticAuditAttempted && !d.FocusedAdmitted)
            CEventGenerator::Configuration::DiagnosticPrint(file, "semantic-admission: four-role-pairs=%u coverage-limited=%u reason=%s identity=unverified abi=unverified hook-admission=no\n",
                d.SemanticFullHelperPairs,
                (d.SemanticBudgetExceeded || d.SemanticSnapshotFailures || d.SemanticAuditFailed ||
                    !d.SemanticRuntimeTableValid) ? 1u : 0u,
                d.SemanticFullHelperPairs == 0 ? "no-four-role-pair-in-ranked-sample" :
                d.SemanticFullHelperPairs > 1 ? "multiple-four-role-pairs-in-ranked-sample" : "requires-independent-identity-and-abi");
        if (located.Targets.Edition == GameEdition::Enhanced && (d.SemanticShown != 0 || d.FocusedAttempted))
        {
            const auto imageBase = reinterpret_cast<std::uintptr_t>(GetModuleHandleW(nullptr));
            std::array<std::uint32_t, 80> seen{};
            std::size_t seenCount{};
            const auto writeBody = [&](std::uint32_t rva, const char* source) noexcept
            {
                if (!rva || seenCount == seen.size() || !imageBase ||
                    rva > (std::numeric_limits<std::uintptr_t>::max)() - imageBase ||
                    std::ranges::contains(std::span(seen).first(seenCount), rva)) return;
                seen[seenCount++] = rva;
                const auto address = imageBase + rva;
                std::uint32_t begin{}, end{};
                LookupMainImageFunctionRange(address, imageBase, begin, end);
                std::array<std::uint8_t, 2048> bytes{};
                const auto extent = end > rva && begin == rva
                    ? static_cast<std::size_t>(end) - static_cast<std::size_t>(rva)
                    : std::size_t{0};
                const auto length = extent ? std::min(extent, bytes.size()) : std::size_t{32};
                const bool readable = ReadDynamicProbeImageBytes(address, imageBase, bytes.data(), length, true);
                CEventGenerator::Configuration::DiagnosticPrint(file, "semantic-body: source=%s entry=0x%X runtime-begin=0x%X runtime-end=0x%X entry-boundary=%u bytes-read=%zu truncated=%u bytes=",
                    source, rva, begin, end, extent ? 1u : 0u,
                    readable ? length : std::size_t{0}, extent > bytes.size() ? 1u : 0u);
                if (readable)
                    for (const auto byte : std::span(bytes).first(length))
                        CEventGenerator::Configuration::DiagnosticPrint(file, "%02X", static_cast<unsigned>(byte));
                CEventGenerator::Configuration::DiagnosticPrint(file, " identity=unverified\n");
            };
            for (const auto rva : d.FocusedReceivers) writeBody(rva, "focused-receiver");
            for (const auto rva : d.FocusedHelpers) writeBody(rva, "focused-helper");
            for (const auto rva : d.FocusedCallers) writeBody(rva, "focused-auxiliary");
            writeBody(d.FocusedDamageRecord, "focused-damage-record");
            writeBody(d.FocusedReferenceHelper, "focused-reference-helper");
            for (const auto rva : d.FocusedDamageCallTargets) writeBody(rva, "focused-damage-dependency");
            for (const auto& e : std::span(d.FocusedDamage).first(
                    std::min<std::size_t>(d.FocusedDamageShown, d.FocusedDamage.size())))
                writeBody(e.Endpoint.EntryRva, "focused-damage");
            for (const auto& e : std::span(d.SemanticEndpoints).first(
                    std::min<std::size_t>(d.SemanticShown, d.SemanticEndpoints.size())))
                writeBody(e.EntryRva, "ranked-endpoint");
            for (const auto& e : std::span(d.SemanticHelpers).first(
                    std::min<std::size_t>(d.SemanticHelperShown, std::size_t{4})))
            {
                writeBody(e.HelperA, "helper-a");
                writeBody(e.HelperB, "helper-b");
            }
        }
        if (located.State == Status::Ready)
        {
            const auto imageBase = reinterpret_cast<std::uintptr_t>(GetModuleHandleW(nullptr));
            const std::array<void*, 5> targets{located.Targets.Functions[0],
                located.Targets.Functions[1], located.Targets.Functions[2],
                located.Targets.DamageFunction, located.Targets.DamageProcessFunction};
            constexpr std::array<const char*, 5> names{
                "Reaction", "Group", "Global", "Damage", "DamageProcess"};
            for (std::size_t i = 0; i < targets.size(); ++i)
            {
                const auto address = reinterpret_cast<std::uintptr_t>(targets[i]);
                std::array<std::uint8_t, 16> bytes{};
                const bool readable = ReadDynamicProbeCodeBytes(address, imageBase, bytes);
                CEventGenerator::Configuration::DiagnosticPrint(file,
                    "LocatorTarget=%s;Rva=0x%llX;CodeKnown=%u;Bytes=%s;Required=%u;Stage=before-install\n",
                    names[i], readable ? static_cast<unsigned long long>(address - imageBase) : 0ull,
                    readable ? 1u : 0u, readable ? MethodBytesHex(bytes).data() : "", i < 4 ? 1u : 0u);
                if (!readable) continue;
                std::uint32_t begin{}, end{};
                LookupMainImageFunctionRange(address, imageBase, begin, end);
                std::array<std::uint8_t, 512> body{};
                const auto extent = end > begin
                    ? static_cast<std::size_t>(end) - static_cast<std::size_t>(begin)
                    : std::size_t{0};
                const auto bodyLength = address >= imageBase && address - imageBase == begin
                    ? std::min(extent, body.size()) : std::size_t{0};
                const bool bodyKnown = bodyLength != 0 && ReadDynamicProbeImageBytes(
                    address, imageBase, body.data(), bodyLength, true);
                CEventGenerator::Configuration::DiagnosticPrint(file, "LocatorTargetBody=%s;BeginRva=0x%X;EndRva=0x%X;BytesRead=%zu;Truncated=%u;Stage=before-install;Bytes=",
                    names[i], begin, end, bodyKnown ? bodyLength : std::size_t{0},
                    extent > body.size() ? 1u : 0u);
                if (bodyKnown)
                    for (const auto byte : std::span(body).first(bodyLength))
                        CEventGenerator::Configuration::DiagnosticPrint(file, "%02X", static_cast<unsigned>(byte));
                CEventGenerator::Configuration::DiagnosticPrint(file, "\n");
            }
        }
        if (located.Targets.Edition == GameEdition::Enhanced)
        {
            CEventGenerator::Configuration::DiagnosticPrint(file,
                "enhanced-pe-fingerprint: timestamp=0x%X checksum=0x%X "
                "image-size=0x%X sections=%u "
                "text-rva=0x%X text-size=0x%X "
                "rdata-rva=0x%X rdata-size=0x%X "
                "text-sample-fnv64=0x%llX rdata-sample-fnv64=0x%llX "
                "sample=first-and-last-4096-bytes loaded-image-only\n",
                d.EnhancedPeTimeDateStamp, d.EnhancedPeCheckSum,
                d.EnhancedPeSizeOfImage, d.EnhancedPeSectionCount,
                d.EnhancedTextSectionRva, d.EnhancedTextSectionSize,
                d.EnhancedRdataSectionRva, d.EnhancedRdataSectionSize,
                static_cast<unsigned long long>(d.EnhancedTextSampleHash),
                static_cast<unsigned long long>(d.EnhancedRdataSampleHash));
            CEventGenerator::Configuration::DiagnosticPrint(file,
                "executable-coverage: pe-executable-sections=%u page-ranges=%u page-bytes=%llu scope=committed-readable-executable-main-image code-ranges=%u code-bytes=%llu receiver-and-anchor-scan=pe-executable-intersect-page-ranges\n",
                d.EnhancedExecutableSectionCount, d.EnhancedExecutablePageRangeCount,
                static_cast<unsigned long long>(d.EnhancedExecutablePageBytes),
                d.EnhancedCodeScanRangeCount, static_cast<unsigned long long>(d.EnhancedCodeScanBytes));
            for (std::uint32_t i = 0; i < d.EnhancedExecutableSectionCount &&
                    i < d.EnhancedExecutableSections.size(); ++i)
            {
                const auto& section = d.EnhancedExecutableSections[i];
                CEventGenerator::Configuration::DiagnosticPrint(file,
                    "executable-section[%u]: name=%s rva=0x%X size=0x%X characteristics=0x%X sample-fnv64=0x%llX\n",
                    i, section.Name.data(), section.Rva, section.Size,
                    section.Characteristics, static_cast<unsigned long long>(section.SampleHash));
            }
            CEventGenerator::Configuration::DiagnosticPrint(file,
                "method-resolution-status: 0=unreadable 1=body 2=cycle 3=depth-limit 4=unresolved-transfer; body-is-not-identity\n");
            constexpr std::array<const char*, 4> splitNames{"Ped", "Global", "Damage", "TypeAnchor"};
            if (located.State != Status::Ready)
                for (std::size_t i = 0; i < splitNames.size(); ++i)
                {
                    const auto& split = d.EnhancedSplitSignatures[i];
                    CEventGenerator::Configuration::DiagnosticPrint(file,
                        "split-signature: name=%s first-fragment=%u complete=%u split=%u with-runtime-function=%u truncated=%u evidence=fragment-candidates-only hook-admission=no\n",
                        splitNames[i], split.FirstFragmentHits, split.CompleteMatches, split.SplitMatches,
                        split.RuntimeFunctionMatches, split.Truncated);
                    for (std::uint32_t j = 0; j < split.SampleCount && j < split.SampleRvas.size(); ++j)
                        CEventGenerator::Configuration::DiagnosticPrint(file,
                            "split-signature-sample: name=%s rva=0x%X function-rva=0x%X transfers=%u identity=unverified\n",
                            splitNames[i], split.SampleRvas[j], split.SampleEntryRvas[j], split.SampleTransferCounts[j]);
                    CEventGenerator::Configuration::DiagnosticPrint(file, "split-partial-count: name=%s count=%u\n", splitNames[i], split.PartialCount);
                    for (const auto& sample : split.PartialSamples)
                    {
                        if (sample.Rva == 0) continue;
                        CEventGenerator::Configuration::DiagnosticPrint(file, "split-partial: name=%s rva=0x%X function=0x%X failure-rva=0x%X matched-bytes=%u stop=%u bytes=",
                            splitNames[i], sample.Rva, sample.EntryRva, sample.FailureRva, sample.MatchedBytes, sample.TransferStop);
                        for (const auto value : std::span(sample.Bytes).first(std::min<std::size_t>(sample.ByteCount, sample.Bytes.size())))
                            CEventGenerator::Configuration::DiagnosticPrint(file, "%02X", static_cast<unsigned>(value));
                        CEventGenerator::Configuration::DiagnosticPrint(file, " identity=unverified\n");
                    }
                }
            CEventGenerator::Configuration::DiagnosticPrint(file, "constructor-evidence: tested=%u truncated=%u matches=%u shown=%u unique-vtables=%u family-groups=%u scope=adjacent-rip-lea-vfptr-store identity=unverified\n",
                d.ConstructorEvidenceProbeCount, d.ConstructorEvidenceTruncated ? 1u : 0u,
                d.ConstructorEvidenceCount, d.ConstructorEvidenceShown,
                d.ConstructorUniqueVtables, d.ConstructorFamilyGroupCount);
            CEventGenerator::Configuration::DiagnosticPrint(file, "constructor-family-reference: build=3889 revision=2002 source=legacy-hook-observed-type-and-shared-method-partition; groups=8,26,29,124,125,126,128|19,48,75,133|17|84,90,91,93,95,104,108,115,116,121,123|79,103|14,73; evidence=static-crosswalk-only\n");
            for (const auto& family : std::span(d.ConstructorFamilies).first(
                    std::min<std::size_t>(d.ConstructorFamilyShown, d.ConstructorFamilies.size())))
            {
                CEventGenerator::Configuration::DiagnosticPrint(file, "constructor-family: reference=%u matched=%u/%u other-reference-types=%u distinct-types=%u vtables=%u arguments-terminal=0x%X entity-terminal=0x%X matched-ids=",
                    family.ReferenceGroup, family.MatchedTypes, family.ReferenceTypeCount,
                    family.OtherReferenceTypes, family.DistinctTypes, family.CandidateVtables,
                    family.ArgumentsTerminalRva, family.EntityTerminalRva);
                for (const auto id : std::span(family.MatchedTypeIds).first(
                    std::min<std::size_t>(family.MatchedTypes, family.MatchedTypeIds.size())))
                    CEventGenerator::Configuration::DiagnosticPrint(file, "%u,", id);
                CEventGenerator::Configuration::DiagnosticPrint(file, " identity=unverified hook-admission=no\n");
            }
            for (const auto& candidate : std::span(d.ConstructorEvidenceSamples).first(
                    std::min<std::size_t>(d.ConstructorEvidenceShown, d.ConstructorEvidenceSamples.size())))
            {
                CEventGenerator::Configuration::DiagnosticPrint(file, "constructor-candidate: lea=0x%X store=0x%X function=0x%X vtable=0x%X type-like=%u arguments-shape=%u",
                    candidate.LeaRva, candidate.StoreRva, candidate.FunctionRva, candidate.VtableRva, candidate.TypeValue, candidate.ArgumentsShape);
                for (std::size_t slot = 0; slot < candidate.MethodRvas.size(); ++slot)
                    CEventGenerator::Configuration::DiagnosticPrint(file, " method[%zu]=0x%X terminal[%zu]=0x%X stop[%zu]=%u", slot,
                        candidate.MethodRvas[slot], slot, candidate.TerminalRvas[slot], slot, candidate.Stops[slot]);
                CEventGenerator::Configuration::DiagnosticPrint(file, " object-base-register=%u type-return-tail=%u arguments-return-tail=%u identity=unverified hook-admission=no\n",
                    candidate.ObjectBaseRegister, candidate.TypeReturnTail, candidate.ArgumentsReturnTail);
            }
            CEventGenerator::Configuration::DiagnosticPrint(file, "constructor-caller-summary: byte-hits=%u linear-boundaries=%u cfg-boundaries=%u shown=%u omitted=%u read-failures=%u truncated=%u scope=all-selected-shared-method-families identity=unverified\n",
                d.ConstructorCallerHits, d.ConstructorCallerBoundaries, d.ConstructorCallerCfgBoundaries, d.ConstructorCallerShown,
                d.ConstructorCallerOmitted, d.ConstructorCallerReadFailures, d.ConstructorCallerTruncated ? 1u : 0u);
            for (const auto& caller : std::span(d.ConstructorCallers).first(
                    std::min<std::size_t>(d.ConstructorCallerShown, d.ConstructorCallers.size())))
                CEventGenerator::Configuration::DiagnosticPrint(file, "constructor-caller: constructor=0x%X caller=0x%X callsite=0x%X caller-end=0x%X linear-boundary=%u cfg-local-path=%u cfg-unknown-exits=%u identity=unverified hook-admission=no\n",
                    caller.ConstructorRva, caller.CallerRva, caller.CallsiteRva, caller.CallerEndRva,
                    caller.LinearBoundary ? 1u : 0u, caller.CfgBoundary ? 1u : 0u, caller.CfgUnknownExits);
            constexpr const char* ExternalModules[]{
                "amd_ags_x64.dll", "amd_fidelityfx_dx12.dll",
                "bink2w64.dll", "bink2w64_mod.dll",
                "dstorage.dll", "dstoragecore.dll", "fvad.dll",
                "GFSDK_Aftermath_Lib.x64.dll", "libcurl.dll",
                "libtox.dll", "nvngx_dlss.dll", "nvngx_dlssg.dll",
                "oo2core_5_win64.dll", "opus.dll", "opusenc.dll",
                "sl.common.dll", "sl.dlss.dll", "sl.dlss_g.dll",
                "sl.interposer.dll", "sl.pcl.dll", "sl.reflex.dll",
                "steam_api64.dll", "XCurl.dll", "zlib1.dll"
            };
            for (const char* name : ExternalModules)
            {
                const HMODULE module = GetModuleHandleA(name);
                std::uint32_t timestamp{};
                std::uint32_t size{};
                if (module != nullptr)
                {
                    const auto* base = reinterpret_cast<const std::byte*>(
                        module);
                    const auto* dos = reinterpret_cast<const IMAGE_DOS_HEADER*>(
                        base);
                    if (dos->e_magic == IMAGE_DOS_SIGNATURE &&
                        dos->e_lfanew > 0 && dos->e_lfanew < 0x1000)
                    {
                        const auto* nt =
                            reinterpret_cast<const IMAGE_NT_HEADERS64*>(
                                base + dos->e_lfanew);
                        if (nt->Signature == IMAGE_NT_SIGNATURE)
                        {
                            timestamp = nt->FileHeader.TimeDateStamp;
                            size = nt->OptionalHeader.SizeOfImage;
                        }
                    }
                }
                CEventGenerator::Configuration::DiagnosticPrint(file,
                    "external-module: name=%s loaded-at-snapshot=%u "
                    "pe-timestamp=0x%X image-size=0x%X "
                    "code-owner=unverified (no DLL scan)\n",
                    name, module != nullptr ? 1u : 0u,
                    timestamp, size);
            }
        }
        CEventGenerator::Configuration::DiagnosticPrint(file, "receiver-shapes: ped=%u global=%u damage-pattern=%u\n",
            d.PedMatchCount, d.GlobalMatchCount, d.DamageMatchCount);
        CEventGenerator::Configuration::DiagnosticPrint(file,
            "fivem-receiver-path: status=%u ped=%u global=%u damage=%u "
            "(4=accepted, 1=signature-mismatch, 2=boundary-rejected, "
            "3=virtual-slot-rejected)\n",
            d.FiveMReceiverPathStatus, d.FiveMPedSignatureCount,
            d.FiveMGlobalSignatureCount, d.FiveMDamageSignatureCount);
        CEventGenerator::Configuration::DiagnosticPrint(file,
            "hybrid-outgoing-abi: selected=%s ped-raw=%u ped-local-zero=%u "
            "ped-move64=%u ped-address=%u global-raw=%u global-local-zero=%u "
            "global-move64=%u global-address=%u hybrid-groups=%u "
            "(outgoing-call observations only; no receiver exclusion, "
            "CEvent identity or hook admission)\n",
            d.EnhancedUsedPointerFallback ? "pointer-fallback" : "direct",
            d.PedMatchCount, d.EnhancedHybridPedOutgoingZero,
            d.EnhancedHybridPedForwarded,
            d.EnhancedHybridPedAddressDerived,
            d.GlobalMatchCount, d.EnhancedHybridGlobalOutgoingZero,
            d.EnhancedHybridGlobalForwarded,
            d.EnhancedHybridGlobalAddressDerived,
            d.EnhancedHybridCorrelationGroupCount);
        CEventGenerator::Configuration::DiagnosticPrint(file,
            "hybrid-triplet: entries=0x%X,0x%X,0x%X callee=0x%X "
            "(unfiltered shared-callee shortlist; not hook admission)\n",
            d.EnhancedHybridSelectedEntries[0],
            d.EnhancedHybridSelectedEntries[1],
            d.EnhancedHybridSelectedEntries[2],
            d.EnhancedHybridSelectedCalleeRva);
        CEventGenerator::Configuration::DiagnosticPrint(file, "hybrid-outgoing-abi-samples: shown=%u "
            "(kind:1=ped 2=global; state:1=zero 2=move64 3=address/load)\n",
            d.EnhancedHybridAbiSampleCount);
        for (std::uint32_t index = 0;
             index < d.EnhancedHybridAbiSampleCount &&
             index < d.EnhancedHybridAbiSamples.size(); ++index)
        {
            const auto& item = d.EnhancedHybridAbiSamples[index];
            CEventGenerator::Configuration::DiagnosticPrint(file,
                "  hybrid-abi[%u] kind=%u entry=0x%X call=0x%X "
                "callee=0x%X rdx-write=0x%X state=%u "
                "(local linear decode, not flow-certified)\n",
                index, item.Kind, item.EntryRva, item.CallsiteRva,
                item.CalleeRva, item.LastRdxWriteRva, item.State);
            CEventGenerator::Configuration::DiagnosticPrint(file, "    bytes-rva=0x%X hex=", item.ContextRva);
            for (std::uint32_t offset = 0; offset < item.ContextLength &&
                 offset < item.Context.size(); ++offset)
            {
                CEventGenerator::Configuration::DiagnosticPrint(file, "%02X", item.Context[offset]);
            }
            CEventGenerator::Configuration::DiagnosticPrint(file, "\n");
        }
        CEventGenerator::Configuration::DiagnosticPrint(file,
            "hybrid-incoming-direct-xrefs: ped0=%u ped1=%u global=%u "
            "shown=%u (byte-level E8 candidates, not decoded instruction "
            "boundaries or validated receiver ABI)\n",
            d.EnhancedIncomingCallCounts[0],
            d.EnhancedIncomingCallCounts[1],
            d.EnhancedIncomingCallCounts[2],
            d.EnhancedIncomingCallSampleCount);
        CEventGenerator::Configuration::DiagnosticPrint(file,
            "hybrid-incoming-linear-decode: ped0=%u ped1=%u global=%u "
            "unresolved=%u,%u,%u rdx-zero=%u,%u,%u rdx-data=%u,%u,%u "
            "(linear runtime-function-entry decode; not CFG-certified)\n",
            d.EnhancedIncomingDecodedCounts[0],
            d.EnhancedIncomingDecodedCounts[1],
            d.EnhancedIncomingDecodedCounts[2],
            d.EnhancedIncomingUnresolvedCounts[0],
            d.EnhancedIncomingUnresolvedCounts[1],
            d.EnhancedIncomingUnresolvedCounts[2],
            d.EnhancedIncomingRdxZeroCounts[0],
            d.EnhancedIncomingRdxZeroCounts[1],
            d.EnhancedIncomingRdxZeroCounts[2],
            d.EnhancedIncomingRdxDataCounts[0],
            d.EnhancedIncomingRdxDataCounts[1],
            d.EnhancedIncomingRdxDataCounts[2]);
        CEventGenerator::Configuration::DiagnosticPrint(file,
            "hybrid-incoming-cfg: ped0=%u ped1=%u global=%u "
            "unresolved=%u,%u,%u "
            "(bounded function-entry direct-edge reachability, no CEvent ABI proof)\n",
            d.EnhancedIncomingCfgCounts[0],
            d.EnhancedIncomingCfgCounts[1],
            d.EnhancedIncomingCfgCounts[2],
            d.EnhancedIncomingCfgUnresolvedCounts[0],
            d.EnhancedIncomingCfgUnresolvedCounts[1],
            d.EnhancedIncomingCfgUnresolvedCounts[2]);
        CEventGenerator::Configuration::DiagnosticPrint(file,
            "hybrid-incoming-cfg-abi: reached=%u,%u,%u "
            "rdx-data=%u,%u,%u rdx-zero=%u,%u,%u "
            "(conservative register-origin masks; not CEvent identity)\n",
            d.EnhancedIncomingCfgArgumentCounts[0],
            d.EnhancedIncomingCfgArgumentCounts[1],
            d.EnhancedIncomingCfgArgumentCounts[2],
            d.EnhancedIncomingCfgRdxDataCounts[0],
            d.EnhancedIncomingCfgRdxDataCounts[1],
            d.EnhancedIncomingCfgRdxDataCounts[2],
            d.EnhancedIncomingCfgRdxZeroCounts[0],
            d.EnhancedIncomingCfgRdxZeroCounts[1],
            d.EnhancedIncomingCfgRdxZeroCounts[2]);
        for (std::uint32_t index = 0;
             index < d.EnhancedIncomingCallSampleCount &&
             index < d.EnhancedIncomingCallSamples.size(); ++index)
        {
            const auto& item = d.EnhancedIncomingCallSamples[index];
            CEventGenerator::Configuration::DiagnosticPrint(file,
                "  incoming-xref[%u] role=%u caller=0x%X "
                "call=0x%X receiver=0x%X decoded=%u branches=%u "
                "cfg=%u cfg-instructions=%u cfg-edges=%u cfg-unknown=%u "
                "rcx-state=%u rcx-write=0x%X rdx-state=%u rdx-write=0x%X "
                "cfg-args=%u cfg-args-visits=%u cfg-args-edges=%u "
                "cfg-args-unknown=%u cfg-rcx-mask=0x%X "
                "cfg-rcx-write=0x%X cfg-rdx-mask=0x%X "
                "cfg-rdx-write=0x%X bytes-rva=0x%X hex=",
                index, item.Role, item.CallerRva, item.CallsiteRva,
                item.TargetRva, item.DecodedBoundary, item.LinearBranches,
                item.CfgBoundary, item.CfgInstructions, item.CfgEdges,
                item.CfgUnknownExits,
                item.RcxState, item.RcxWriteRva,
                item.RdxState, item.RdxWriteRva,
                item.CfgArgumentBoundary, item.CfgArgumentVisits,
                item.CfgArgumentEdges, item.CfgArgumentUnknownExits,
                item.CfgRcxMask, item.CfgRcxWriteRva,
                item.CfgRdxMask, item.CfgRdxWriteRva, item.ContextRva);
            for (std::uint32_t offset = 0;
                 offset < item.ContextLength &&
                 offset < item.Context.size(); ++offset)
            {
                CEventGenerator::Configuration::DiagnosticPrint(file, "%02X", item.Context[offset]);
            }
            CEventGenerator::Configuration::DiagnosticPrint(file, "\n");
        }
        CEventGenerator::Configuration::DiagnosticPrint(file, "anchors: count=%u stack=%u type=%u\n",
            d.CEventCountAnchorCount, d.CEventStackAnchorCount,
            d.EventTypeAnchorCount);
        CEventGenerator::Configuration::DiagnosticPrint(file, "layout: count=0x%X stack=0x%X type=0x%X\n",
            d.CEventCountOffset, d.CEventStackOffset,
            d.EventTypeVFuncOffset);
        CEventGenerator::Configuration::DiagnosticPrint(file,
            "shvdn-reference: constructor-matches=%u (capped=8) "
            "vtable-rva=0x%X getter-matches=%u (capped=8) "
            "getter-slot=0x%X agrees-with-enhanced=%u "
            "vtable-type-target-rva=0x%X CEventIdentity=unverified\n",
            d.ShvdnConstructorPatternCount,
            d.ShvdnConstructorVtableRva,
            d.ShvdnGetterPatternCount,
            d.ShvdnGetterVFuncOffset,
            d.ShvdnGetterSlotAgrees,
            d.ShvdnConstructorTypeTargetRva);
        CEventGenerator::Configuration::DiagnosticPrint(file,
            "enhanced-type-slot-evidence: candidate-matches=%u "
            "candidate-call-rva=0x%X type-like-slot=0x%X "
            "secondary-slot=0x%X postcall-r14-compare=%u "
            "CEventIdentity=unverified (no hook admission)\n",
            d.EnhancedTypeLikeCallPatternCount,
            d.EnhancedTypeLikeCallsiteRva,
            d.EnhancedTypeLikeSlotOffset,
            d.EnhancedSecondarySlotOffset,
            d.EnhancedTypeLikeSavedReturnBranch);
        CEventGenerator::Configuration::DiagnosticPrint(file,
            "enhanced-rtti-name-scan: rdata-present=%u "
            "cevent-class=%u cevent-struct=%u (each capped=32) "
            "sample-rvas=",
            d.EnhancedRttiReadOnlySectionFound,
            d.EnhancedRttiClassNameMatches,
            d.EnhancedRttiStructNameMatches);
        for (const auto rva : d.EnhancedRttiNameSampleRvas)
        {
            if (rva != 0)
            {
                CEventGenerator::Configuration::DiagnosticPrint(file, "0x%X,", rva);
            }
        }
        CEventGenerator::Configuration::DiagnosticPrint(file,
            " CEventIdentity=unverified (name bytes only)\n");
        CEventGenerator::Configuration::DiagnosticPrint(file, "anchor-functions: count=0x%X size=0x%X "
            "stack=0x%X type=0x%X size=0x%X\n",
            d.CEventCountFunctionRva, d.CEventCountFunctionSize,
            d.CEventStackAnchorRva, d.EventTypeFunctionRva,
            d.EventTypeFunctionSize);
        CEventGenerator::Configuration::DiagnosticPrint(file, "virtual-methods: id=0x%X args=0x%X entity=0x%X\n",
            located.Targets.EventIdVFuncOffset,
            located.Targets.EventArgumentsVFuncOffset,
            located.Targets.EventEntityVFuncOffset);
        CEventGenerator::Configuration::DiagnosticPrint(file, "scan: limit=%u direct-ped=%u direct-global=%u "
            "chosen=%s ped-truncated=%u global-truncated=%u\n",
            d.EnhancedReceiverScanLimit, d.EnhancedDirectPedCount,
            d.EnhancedDirectGlobalCount,
            d.EnhancedUsedPointerFallback ? "pointer-fallback" : "direct",
            d.EnhancedSelectedPedTruncated, d.EnhancedSelectedGlobalTruncated);
        CEventGenerator::Configuration::DiagnosticPrint(file, "correlation: groups=%u mixed-callees=%u "
            "complete=%s\n", d.EnhancedCorrelationGroupCount,
            d.EnhancedMixedCalleeCount,
            d.EnhancedSelectedPedTruncated || d.EnhancedSelectedGlobalTruncated
                ? "no" : "yes");
        CEventGenerator::Configuration::DiagnosticPrint(file, "receiver-candidates=%u shown=%u (ranked)\n",
            d.ProducerCandidateCount, d.ProducerDiagnosticCount);
        for (std::uint32_t index = 0;
             index < d.ProducerDiagnosticCount && index < d.Producers.size();
             ++index)
        {
            const auto& candidate = d.Producers[index];
            CEventGenerator::Configuration::DiagnosticPrint(file,
                "  receiver[%u] rva=0x%X size=0x%X flags=0x%X\n",
                index, candidate.Rva, candidate.Size, candidate.Relations);
        }
        CEventGenerator::Configuration::DiagnosticPrint(file, "callee-groups=%u shared-ped-global=%u shown=%u "
            "(ranked)\n", d.DispatchCalleeCandidateCount,
            d.EnhancedMixedCalleeCount, d.DispatchCalleeDiagnosticCount);
        for (std::uint32_t index = 0;
             index < d.DispatchCalleeDiagnosticCount &&
             index < d.DispatchCallees.size(); ++index)
        {
            const auto& candidate = d.DispatchCallees[index];
            CEventGenerator::Configuration::DiagnosticPrint(file,
                "  callee[%u] rva=0x%X size=0x%X flags=0x%X "
                "receivers=%u ped-receivers=%u\n",
                index, candidate.Rva, candidate.Size,
                candidate.Relations, candidate.CallsiteCount,
                candidate.WalkerCount);
        }
        CEventGenerator::Configuration::DiagnosticPrint(file, "anchor-direct-calls: count=%u type=%u "
            "overlap-callers=%u first-overlap=0x%X sample=%u/%u\n",
            d.DirectCountCallerCount, d.DirectEventTypeCallerCount,
            d.RelatedEventWalkerCandidateCount,
            d.EventWalkerCandidateRva,
            d.DispatchCallsiteDiagnosticCount,
            d.DispatchCallsiteCandidateCount);
        for (std::uint32_t index = 0;
             index < d.DispatchCallsiteDiagnosticCount &&
             index < d.DispatchCallsites.size(); ++index)
        {
            const auto& call = d.DispatchCallsites[index];
            CEventGenerator::Configuration::DiagnosticPrint(file,
                "  direct-call[%u] caller=0x%X at=0x%X target=0x%X "
                "kind=%s\n", index, call.WalkerRva, call.CallsiteRva,
                call.CalleeRva, call.Relations == 1u ? "count" : "type");
        }
        CEventGenerator::Configuration::DiagnosticPrint(file, "correlated-triplet: shown=%u\n",
            d.EnhancedCandidateDiagnosticCount);
        for (std::uint32_t index = 0;
             index < d.EnhancedCandidateDiagnosticCount &&
             index < d.EnhancedCandidates.size(); ++index)
        {
            const auto& candidate = d.EnhancedCandidates[index];
            CEventGenerator::Configuration::DiagnosticPrint(file,
                "  target-candidate[%u] rva=0x%X size=0x%X flags=0x%X\n",
                index, candidate.Rva, candidate.Size, candidate.Relations);
        }
        CEventGenerator::Configuration::DiagnosticPrint(file, "selected-paths: shown=%u (static, unvalidated)\n",
            d.EnhancedSelectedPathDiagnosticCount);
        for (std::uint32_t index = 0; index <
            d.EnhancedSelectedPathDiagnosticCount &&
            index < d.EnhancedSelectedPaths.size(); ++index)
        {
            const auto& selectedPath = d.EnhancedSelectedPaths[index];
            CEventGenerator::Configuration::DiagnosticPrint(file, "  path[%u] entry=0x%X comparison=0x%X "
                "transfer=0x%X call=0x%X callee=0x%X "
                "group-register=%u flags=0x%X bytes-rva=0x%X hex=",
                index, selectedPath.EntryRva, selectedPath.ComparisonRva,
                selectedPath.TransferRva, selectedPath.CallsiteRva, selectedPath.CalleeRva,
                selectedPath.GroupRegister, selectedPath.Flags, selectedPath.ContextBeginRva);
            for (std::uint32_t offset = 0;
                offset < selectedPath.ContextLength && offset < selectedPath.Context.size();
                ++offset)
            {
                CEventGenerator::Configuration::DiagnosticPrint(file, "%02X", selectedPath.Context[offset]);
            }
            CEventGenerator::Configuration::DiagnosticPrint(file, "\n");
            if ((selectedPath.Flags & 0x20u) != 0)
            {
                CEventGenerator::Configuration::DiagnosticPrint(file,
                    "    call-abi: rcx=rsi; rdx=zero at shared-callee "
                    "callsite; not a validated CEvent dispatch\n");
            }
        }
        CEventGenerator::Configuration::DiagnosticPrint(file, "virtual-call-candidates: candidates=%u shown=%u "
            "decoder-stops=%u (static, object provenance unknown)\n",
            d.EnhancedVirtualCallCandidateCount,
            d.EnhancedVirtualCallDiagnosticCount,
            d.EnhancedVirtualCallDecoderStops);
        if (d.EnhancedDecoderStopRva != 0u)
        {
            CEventGenerator::Configuration::DiagnosticPrint(file, "  decoder-stop: owner=0x%X at=0x%X "
                "reason=%u bytes=",
                d.EnhancedDecoderStopOwnerRva,
                d.EnhancedDecoderStopRva,
                d.EnhancedDecoderStopReason);
            for (std::uint32_t offset = 0;
                offset < d.EnhancedDecoderStopByteCount &&
                offset < d.EnhancedDecoderStopBytes.size(); ++offset)
            {
                CEventGenerator::Configuration::DiagnosticPrint(file, "%02X", d.EnhancedDecoderStopBytes[offset]);
            }
            CEventGenerator::Configuration::DiagnosticPrint(file, "\n");
        }
        for (std::uint32_t index = 0;
            index < d.EnhancedVirtualCallDiagnosticCount &&
            index < d.EnhancedVirtualCalls.size(); ++index)
        {
            const auto& candidate = d.EnhancedVirtualCalls[index];
            CEventGenerator::Configuration::DiagnosticPrint(file, "  vcall[%u] owner=0x%X at=0x%X "
                "slot=0x%X base-register=%u owner-kind=%u "
                "nearby-load=0x%X source-register=%u source-disp=%d "
                "context-rva=0x%X hex=",
                index, candidate.OwnerRva, candidate.CallsiteRva,
                candidate.SlotOffset, candidate.BaseRegister,
                candidate.OwnerKind, candidate.NearbyLoadRva,
                candidate.NearbyLoadSourceRegister,
                candidate.NearbyLoadDisplacement,
                candidate.ContextBeginRva);
            for (std::uint32_t offset = 0;
                offset < candidate.ContextLength &&
                offset < candidate.Context.size(); ++offset)
            {
                CEventGenerator::Configuration::DiagnosticPrint(file, "%02X", candidate.Context[offset]);
            }
            CEventGenerator::Configuration::DiagnosticPrint(file, "\n");
            CEventGenerator::Configuration::DiagnosticPrint(file, "    vtable-chain: object-register=%u "
                "vtable-load=0x%X this-move=0x%X "
                "alias-copy=0x%X flags=0x%X structural-only=%s "
                "(not CEvent identity or hook validation)\n",
                candidate.ObjectRegister, candidate.VtableLoadRva,
                candidate.ThisMoveRva, candidate.AliasMoveRva,
                candidate.ProvenanceFlags,
                (candidate.ProvenanceFlags & 4u) != 0 ? "yes" : "no");
        }
        std::uint32_t structuralChains{};
        std::uint32_t copiedObjectChains{};
        std::uint32_t implicitThisChains{};
        for (std::uint32_t index = 0;
             index < d.EnhancedVirtualCallDiagnosticCount &&
             index < d.EnhancedVirtualCalls.size(); ++index)
        {
            const auto& candidate = d.EnhancedVirtualCalls[index];
            if ((candidate.ProvenanceFlags & 4u) != 0)
            {
                ++structuralChains;
                copiedObjectChains += (candidate.ProvenanceFlags & 8u) != 0;
                implicitThisChains += (candidate.ProvenanceFlags & 16u) != 0;
            }
        }
        CEventGenerator::Configuration::DiagnosticPrint(file,
            "vtable-structural-summary: matched=%u/%u preserved-alias=%u "
            "implicit-rcx=%u validated-cevent=0 (static evidence only)\n",
            structuralChains, d.EnhancedVirtualCallDiagnosticCount,
            copiedObjectChains, implicitThisChains);
        const auto& stackPath = d.EnhancedStackPath;
        CEventGenerator::Configuration::DiagnosticPrint(file,
            "enhanced-stack-path: load=0x%X displacement=0x%X "
            "base-reg=%u index-reg=%u object-reg=%u "
            "callsite=0x%X slot=0x%X conditional-branches=%u "
            "flags=0x%X validated-cevent=no "
            "(static local path, branch dominance unproven)\n",
            stackPath.StackLoadRva, stackPath.StackDisplacement,
            stackPath.SourceBaseRegister, stackPath.SourceIndexRegister,
            stackPath.ObjectRegister, stackPath.CallsiteRva,
            stackPath.SlotOffset, stackPath.ConditionalBranches,
            stackPath.Flags);
        if (stackPath.FirstBranchRva != 0u)
        {
            CEventGenerator::Configuration::DiagnosticPrint(file,
                "  stack-branch: at=0x%X target=0x%X "
                "fallthrough=0x%X leaves-local-path=%s "
                "(diagnostic-only; no dominance proof)\n",
                stackPath.FirstBranchRva,
                stackPath.FirstBranchTargetRva,
                stackPath.FirstBranchFallthroughRva,
                stackPath.FirstBranchLeavesLocalPath ? "yes" : "no");
        }
        if (stackPath.LoopBackAnalyzed)
        {
            CEventGenerator::Configuration::DiagnosticPrint(file,
                "  stack-loopback: from=0x%X to=0x%X "
                "instructions=%u branches=%u reload=%u bypass-call=%u "
                "terminal=%u unresolved=%u first-unresolved=0x%X "
                "budget-exceeded=%s dominance=unproven "
                "(bounded null-edge exploration only)\n",
                stackPath.FirstBranchRva, stackPath.FirstBranchTargetRva,
                stackPath.LoopBackInstructions, stackPath.LoopBackBranches,
                stackPath.LoopBackReachesStackLoad,
                stackPath.LoopBackReachesCallWithoutLoad,
                stackPath.LoopBackTerminalExits,
                stackPath.LoopBackUnresolvedExits,
                stackPath.LoopBackFirstUnresolvedRva,
                stackPath.LoopBackBudgetExceeded ? "yes" : "no");
        }
        if (stackPath.EntryAnalyzed)
        {
            const bool hasBypass = stackPath.EntryCallWithoutLoad != 0u;
            const bool incomplete = stackPath.EntryUnresolvedExits != 0u ||
                stackPath.EntryBudgetExceeded ||
                stackPath.EntryCallWithUnknownWrite != 0u;
            const char* finding = hasBypass ? "bypass-found" :
                incomplete ? "unknown" :
                stackPath.EntryCallWithOverwrite != 0u ?
                    "register-overwrite" :
                stackPath.EntryCallWithLoad != 0u ?
                    "local-static-only" : "call-not-reached";
            CEventGenerator::Configuration::DiagnosticPrint(file,
                "  stack-entry-flow: entry=0x%X instructions=%u branches=%u "
                "with-load=%u without-load=%u overwritten=%u "
                "unknown-write=%u unresolved=%u first-unresolved=0x%X "
                "budget-exceeded=%s result=%s "
                "regions=%u cross=%u followed=%u rejected=%u "
                "provisional=%u lower-depth-revisits=%u "
                "loop-branches=%u indirect-exits=%u "
                "indirect-static=%u "
                "(bounded cross-function static graph, "
                "no CEvent identity)\n",
                stackPath.EntryFunctionRva,
                stackPath.EntryInstructions, stackPath.EntryBranches,
                stackPath.EntryCallWithLoad, stackPath.EntryCallWithoutLoad,
                stackPath.EntryCallWithOverwrite,
                stackPath.EntryCallWithUnknownWrite,
                stackPath.EntryUnresolvedExits,
                stackPath.EntryFirstUnresolvedRva,
                stackPath.EntryBudgetExceeded ? "yes" : "no", finding,
                stackPath.EntryAcceptedRegions,
                stackPath.EntryCrossFunctionEdges,
                stackPath.EntryCrossFollowed,
                stackPath.EntryCrossRejected,
                stackPath.EntryProvisionalRegions,
                stackPath.EntryLowerDepthRevisits,
                stackPath.EntryLoopBranches,
                stackPath.EntryIndirectExits,
                stackPath.EntryIndirectStaticCandidates);
            for (std::uint32_t sample = 0u;
                sample < stackPath.EntryIndirectSampleCount; ++sample)
            {
                const auto& edge = stackPath.EntryIndirectSamples[sample];
                CEventGenerator::Configuration::DiagnosticPrint(file,
                    "    stack-entry-indirect[%u]: at=0x%X "
                    "previous=0x%X mode=%u base=%u disp=%d "
                    "slot=0x%X target=0x%X status=%u "
                    "dispatch-shape=%u stack-link=%u "
                    "opcode=0x%X modrm=0x%X rex=0x%X sib=0x%X "
                    "length=%u rax-kind=%u rax-def=0x%X "
                    "rax-source=%u rax-disp=%d rax-known-rva=0x%X "
                    "rax-def-opcode=0x%X rax-def-opcode2=0x%X "
                    "rax-def-modrm=0x%X rax-def-length=%u "
                    "rax-def-bytes=",
                    sample, edge.SourceRva, edge.PreviousRva,
                    edge.Mode, edge.BaseRegister, edge.Displacement,
                    edge.SlotRva, edge.TargetRva, edge.Status,
                    edge.DispatchShape, edge.StackObjectLink,
                    edge.Opcode, edge.Modrm, edge.Rex, edge.Sib,
                    edge.Length, edge.RaxSourceKind, edge.RaxDefinitionRva,
                    edge.RaxSourceRegister, edge.RaxSourceDisplacement,
                    edge.RaxKnownRva, edge.RaxDefinitionOpcode,
                    edge.RaxDefinitionOpcode2, edge.RaxDefinitionModrm,
                    edge.RaxDefinitionLength);
                for (std::uint32_t index = 0;
                    index < edge.RaxDefinitionByteCount; ++index)
                {
                    CEventGenerator::Configuration::DiagnosticPrint(file, "%02X", edge.RaxDefinitionBytes[index]);
                }
                const auto writeOrigin = [&](const char* label,
                    const auto& origin)
                {
                    CEventGenerator::Configuration::DiagnosticPrint(file,
                        " %s-kind=%u %s-def=0x%X %s-source=%u "
                        "%s-disp=%d %s-known-rva=0x%X "
                        "%s-opcode=0x%X %s-modrm=0x%X "
                        "%s-length=%u %s-bytes=",
                        label, origin.Kind, label, origin.DefinitionRva,
                        label, origin.SourceRegister, label, origin.Displacement,
                        label, origin.KnownRva, label, origin.Opcode,
                        label, origin.Modrm, label, origin.Length,
                        label);
                    for (std::uint32_t index = 0u;
                        index < origin.ByteCount; ++index)
                    {
                        CEventGenerator::Configuration::DiagnosticPrint(file, "%02X", origin.Bytes[index]);
                    }
                };
                writeOrigin("base", edge.BaseOrigin);
                writeOrigin("parent", edge.ParentOrigin);
                writeOrigin("grandparent", edge.GrandparentOrigin);
                CEventGenerator::Configuration::DiagnosticPrint(file,
                    " (static provenance diagnostic only)\n");
            }
            CEventGenerator::Configuration::DiagnosticPrint(file,
                "    stack-entry-traps: direct=%u fallthrough=%u "
                "unverified=%u samples=%u (static paths only)\n",
                stackPath.EntryTrapDirectEdges,
                stackPath.EntryTrapFallthroughEdges,
                stackPath.EntryTrapUnverifiedEdges,
                stackPath.EntryTrapSampleCount);
            for (std::uint32_t sample = 0u;
                sample < stackPath.EntryTrapSampleCount; ++sample)
            {
                const auto& trap = stackPath.EntryTrapSamples[sample];
                CEventGenerator::Configuration::DiagnosticPrint(file,
                    "    stack-entry-trap[%u]: at=0x%X from=0x%X "
                    "edge-kind=%u source-opcode=0x%X "
                    "source-length=%u edge-verified=%s "
                    "(branch feasibility unknown)\n",
                    sample, trap.TrapRva, trap.SourceRva,
                    trap.EdgeKind, trap.SourceOpcode,
                    trap.SourceLength, trap.EdgeVerified ? "yes" : "no");
            }
            CEventGenerator::Configuration::DiagnosticPrint(file,
                "    enhanced-admission-audit: structural=0x%X "
                "blockers=0x%X eligible=no "
                "(blockers: 1=cfg 2=identity 4=arguments "
                "8=entity 16=damage 32=abi 64=dispatcher; "
                "diagnostic-only)\n",
                stackPath.StaticStructureSignals,
                stackPath.AdmissionBlockers);
            CEventGenerator::Configuration::DiagnosticPrint(file,
                "    stack-entry-reasons: depth=%u indirect=%u "
                "region=%u provisional=%u decode=%u "
                "fallthrough=%u trap=%u other=%u\n",
                stackPath.EntryUnresolvedReasonCounts[4],
                stackPath.EntryUnresolvedReasonCounts[6],
                stackPath.EntryUnresolvedReasonCounts[9],
                stackPath.EntryUnresolvedReasonCounts[10],
                stackPath.EntryUnresolvedReasonCounts[5],
                stackPath.EntryUnresolvedReasonCounts[8],
                stackPath.EntryUnresolvedReasonCounts[11],
                stackPath.EntryUnresolvedExits -
                stackPath.EntryUnresolvedReasonCounts[4] -
                stackPath.EntryUnresolvedReasonCounts[6] -
                stackPath.EntryUnresolvedReasonCounts[9] -
                stackPath.EntryUnresolvedReasonCounts[10] -
                stackPath.EntryUnresolvedReasonCounts[5] -
                stackPath.EntryUnresolvedReasonCounts[8] -
                stackPath.EntryUnresolvedReasonCounts[11]);
            for (std::uint32_t sample = 0u;
                sample < stackPath.EntryUnresolvedSampleCount; ++sample)
            {
                const auto& edge = stackPath.EntryUnresolvedSamples[sample];
                CEventGenerator::Configuration::DiagnosticPrint(file,
                    "    stack-entry-unresolved[%u]: from=0x%X "
                    "to=0x%X reason=%u opcode=0x%X "
                    "opcode2=0x%X modrm=0x%X length=%u\n",
                    sample, edge.SourceRva, edge.TargetRva, edge.Reason,
                    edge.Opcode, edge.Opcode2, edge.Modrm, edge.Length);
            }
        }
        const auto printCfg = [file](const char* name,
            const EnhancedControlFlowEvidence& cfg)
        {
            if (cfg.OwnerRva == 0u)
            {
                return;
            }
            CEventGenerator::Configuration::DiagnosticPrint(file,
                "enhanced-cfg[%s]: owner=0x%X linear-stop=0x%X "
                "reachable-linear-stop=%s blocks=%u instructions=%u "
                "direct-branches=%u conditional-branches=%u "
                "external-edges=%u followed=%u unfollowed=%u regions=%u "
                "provisional-regions=%u provisional-edges=%u "
                "provisional-instructions=%u "
                "callsite-reachable=%u/%u decode-failures=%u "
                "first-fault=0x%X budget-exceeded=%s "
                "(static reachability only, not CEvent identity)\n",
                name, cfg.OwnerRva, cfg.LinearStopRva,
                cfg.LinearStopReachable ? "yes" : "no",
                cfg.BlockStarts, cfg.Instructions,
                cfg.DirectBranches, cfg.ConditionalBranches,
                cfg.OutOfFunctionEdges, cfg.FollowedCrossFunctionEdges,
                cfg.UnfollowedCrossFunctionEdges,
                cfg.AcceptedFunctionRegions,
                cfg.ProvisionalRegions, cfg.ProvisionalEdges,
                cfg.ProvisionalInstructions,
                cfg.ReachableVirtualCallsites, cfg.CandidateVirtualCallsites,
                cfg.DecodeFailures, cfg.FirstDecodeFailureRva,
                cfg.BudgetExceeded ? "yes" : "no");
            CEventGenerator::Configuration::DiagnosticPrint(file,
                "  cfg-linear-stop[%s]: inside-instruction=%s "
                "instruction=0x%X length=%u opcode=0x%X "
                "(instruction boundary diagnostic only)\n",
                name, cfg.StopInsideInstruction ? "yes" : "no",
                cfg.StopContainingInstructionRva,
                cfg.StopContainingInstructionLength,
                cfg.StopContainingOpcode);
            for (std::uint32_t edgeIndex = 0u;
                edgeIndex < cfg.EdgeDiagnosticCount &&
                edgeIndex < cfg.EdgeDiagnostics.size(); ++edgeIndex)
            {
                const auto& edge = cfg.EdgeDiagnostics[edgeIndex];
                CEventGenerator::Configuration::DiagnosticPrint(file,
                    "  cfg-edge[%s:%u] from=0x%X to=0x%X "
                    "destination-function=[0x%X,0x%X) status=%u "
                    "probe-instructions=%u probe-bytes=%u "
                    "jump-len=%u displacement=%lld "
                    "section=%.8s range=[0x%X,0x%X) characteristics=0x%X "
                    "page-state=0x%X page-protect=0x%X source-bytes=",
                    name, edgeIndex, edge.SourceRva, edge.TargetRva,
                    edge.DestinationFunctionRva, edge.DestinationFunctionEndRva,
                    edge.Status, edge.ProbeInstructions,
                    edge.ProbeRegionBytes, edge.JumpLength,
                    static_cast<long long>(edge.JumpDisplacement),
                    edge.SectionName.data(), edge.SectionStartRva,
                    edge.SectionEndRva, edge.SectionCharacteristics,
                    edge.PageState, edge.PageProtection);
                for (std::uint32_t j = 0; j < edge.SourceByteCount &&
                    j < edge.SourceBytes.size(); ++j)
                {
                    CEventGenerator::Configuration::DiagnosticPrint(file, "%02X", edge.SourceBytes[j]);
                }
                CEventGenerator::Configuration::DiagnosticPrint(file, " target-bytes=");
                for (std::uint32_t j = 0; j < edge.DestinationByteCount &&
                    j < edge.DestinationBytes.size(); ++j)
                {
                    CEventGenerator::Configuration::DiagnosticPrint(file, "%02X", edge.DestinationBytes[j]);
                }
                CEventGenerator::Configuration::DiagnosticPrint(file, "\n");
            }
        };
        CEventGenerator::Configuration::DiagnosticPrint(file,
            "cfg-provisional-status: 7=bounded-unwindless-diagnostic "
            "8=section-not-executable 9=probe-rejected; "
            "never validates a CEvent or permits installation of hooks\n");
        printCfg("decoder", d.EnhancedControlFlow);
        printCfg("count", d.EnhancedCountControlFlow);
        printCfg("type", d.EnhancedTypeControlFlow);
        CEventGenerator::Configuration::DiagnosticPrint(file, "static-call-evidence: candidates=%u "
            "shown=%u decoder-stops=%u (unvalidated)\n",
            d.EnhancedCallEvidenceCandidateCount,
            d.EnhancedCallEvidenceDiagnosticCount,
            d.EnhancedCallDecoderStopCount);
        for (std::uint32_t index = 0;
            index < d.EnhancedCallEvidenceDiagnosticCount &&
            index < d.EnhancedCallEvidenceSamples.size(); ++index)
        {
            const auto& call = d.EnhancedCallEvidenceSamples[index];
            CEventGenerator::Configuration::DiagnosticPrint(file, "  call[%u] owner=0x%X at=0x%X kind=%u "
                "target=0x%X operand-offset=0x%X register=%u hex=",
                index, call.OwnerRva, call.CallsiteRva, call.Kind,
                call.TargetRva, call.OperandOffset, call.BaseRegister);
            for (std::uint32_t offset = 0;
                offset < call.Length && offset < call.Bytes.size(); ++offset)
            {
                CEventGenerator::Configuration::DiagnosticPrint(file, "%02X", call.Bytes[offset]);
            }
            CEventGenerator::Configuration::DiagnosticPrint(file, "\n");
        }
        if (located.Targets.Edition == GameEdition::Enhanced &&
            located.State != Status::Ready)
        {
            if (d.DamageMatchCount == 0)
            {
                CEventGenerator::Configuration::DiagnosticPrint(file, "Damage: the Legacy byte signature has "
                    "no match in Enhanced; no Enhanced Damage target "
                    "was inferred.\n");
            }
            CEventGenerator::Configuration::DiagnosticPrint(file,
                "Enhanced hooks are not installed. Candidate addresses and "
                "ABI are not validated.\n");
        }
        static_cast<void>(CEventGenerator::Configuration::CloseDiagnostic(file));
    }

    void BuildDynamicProbeLogPath() noexcept
    {
        g_dynamicProbeLogPath.fill(L'\0');
        const DWORD length = GetModuleFileNameW(
            nullptr,
            g_dynamicProbeLogPath.data(),
            static_cast<DWORD>(g_dynamicProbeLogPath.size()));
        if (length == 0 || length >= g_dynamicProbeLogPath.size())
        {
            g_dynamicProbeLogPath.fill(L'\0');
            return;
        }
        wchar_t* slash = wcsrchr(
            g_dynamicProbeLogPath.data(),
            L'\\');
        wchar_t* slash2 = wcsrchr(
            g_dynamicProbeLogPath.data(),
            L'/');
        if (slash2 != nullptr &&
            (slash == nullptr || slash2 > slash))
        {
            slash = slash2;
        }
        if (slash == nullptr)
        {
            g_dynamicProbeLogPath.fill(L'\0');
            return;
        }
        const auto prefix = static_cast<std::size_t>(
            slash + 1 - g_dynamicProbeLogPath.data());
        if (prefix + std::size(DiagnosticLogName) >
            g_dynamicProbeLogPath.size() ||
            wcscpy_s(slash + 1,
                g_dynamicProbeLogPath.size() - prefix,
                DiagnosticLogName) != 0)
        {
            g_dynamicProbeLogPath.fill(L'\0');
        }
    }

    void AdvanceEnhancedVtableSurvey() noexcept
    {
        if (g_gameEdition.load(std::memory_order_acquire) !=
                GameEdition::Enhanced ||
            g_status.load(std::memory_order_acquire) !=
                Status::HookNotFound ||
            !CEventGenerator::Configuration::LogEnabled() ||
            g_enhancedVtableSurveyState >= 2u)
        {
            return;
        }
        if (g_enhancedVtableSurveyState == 0u)
        {
            const HMODULE module = GetModuleHandleW(nullptr);
            if (module == nullptr)
            {
                g_enhancedVtableSurveyState = 3u;
                return;
            }
            const auto* image = reinterpret_cast<const std::byte*>(module);
            const auto* dos = reinterpret_cast<const IMAGE_DOS_HEADER*>(image);
            if (dos->e_magic != IMAGE_DOS_SIGNATURE || dos->e_lfanew <= 0 ||
                dos->e_lfanew > 0x100000)
            {
                g_enhancedVtableSurveyState = 3u;
                return;
            }
            const auto* nt = reinterpret_cast<const IMAGE_NT_HEADERS64*>(
                image + dos->e_lfanew);
            if (nt->Signature != IMAGE_NT_SIGNATURE ||
                nt->FileHeader.NumberOfSections > 96)
            {
                g_enhancedVtableSurveyState = 3u;
                return;
            }
            g_enhancedVtableSurveyImageBase =
                reinterpret_cast<std::uintptr_t>(image);
            g_enhancedVtableSurveyImageSize =
                nt->OptionalHeader.SizeOfImage;
            const auto* sections = IMAGE_FIRST_SECTION(nt);
            for (std::uint16_t index = 0;
                 index < nt->FileHeader.NumberOfSections; ++index)
            {
                const auto& section = sections[index];
                if (std::memcmp(section.Name, ".rdata", 6) == 0 &&
                    section.VirtualAddress < g_enhancedVtableSurveyImageSize)
                {
                    g_enhancedVtableSurveyDataBase =
                        g_enhancedVtableSurveyImageBase +
                        section.VirtualAddress;
                    g_enhancedVtableSurveyDataSize =
                        std::min<std::size_t>(section.Misc.VirtualSize,
                            g_enhancedVtableSurveyImageSize -
                                section.VirtualAddress);
                    break;
                }
            }
            if (g_enhancedVtableSurveyDataSize == 0)
            {
                g_enhancedVtableSurveyState = 3u;
                return;
            }
            g_enhancedVtableSurveyState = 1u;
        }
        constexpr std::size_t Lookahead = 0x110;
        static std::array<std::byte,
            EnhancedVtableSurveyStepBytes + Lookahead> buffer{};
        const std::size_t remaining = g_enhancedVtableSurveyDataSize -
            g_enhancedVtableSurveyCursor;
        const std::size_t step = std::min<std::size_t>(
            remaining, EnhancedVtableSurveyStepBytes);
        const std::size_t requested = std::min<std::size_t>(
            remaining, step + Lookahead);
        SIZE_T read{};
        const bool readable = requested != 0 &&
            ReadProcessMemory(GetCurrentProcess(),
                reinterpret_cast<const void*>(
                    g_enhancedVtableSurveyDataBase +
                    g_enhancedVtableSurveyCursor),
                buffer.data(), requested, &read) != FALSE;
        if (!readable)
        {
            ++g_enhancedVtableSurveyReadFailures;
        }
        else
        {
            const auto imageBase = g_enhancedVtableSurveyImageBase;
            const auto imageSize = g_enhancedVtableSurveyImageSize;
            const auto inImage = [imageBase, imageSize](
                std::uintptr_t address) noexcept
            {
                return address >= imageBase &&
                    address - imageBase < imageSize;
            };
            struct CachedShape final
            {
                std::uintptr_t Address{};
                std::optional<std::uint32_t> TypeValue{};
                std::uint32_t Shape{};
            };
            static std::array<CachedShape, 512> cache{};
            const auto shapeAt = [&](std::uintptr_t address) noexcept -> const CachedShape&
            {
                auto& item = cache[(address >> 3u) % cache.size()];
                if (item.Address != address)
                {
                    const auto trace = TraceDynamicProbeMethod(address, imageBase);
                    item.Address = address;
                    item.TypeValue = MethodTrace::TypeConstant(trace);
                    item.Shape = MethodTrace::ArgumentsShape(trace);
                }
                return item;
            };
            for (std::size_t offset = 0;
                 offset < step && offset + 0x100 <= read;
                 offset += sizeof(std::uintptr_t))
            {
                std::uintptr_t firstMethod{};
                std::uintptr_t typeMethod{};
                std::uintptr_t argumentsMethod{};
                std::uintptr_t entityMethod{};
                std::memcpy(&firstMethod, buffer.data() + offset,
                    sizeof(firstMethod));
                std::memcpy(&typeMethod, buffer.data() + offset + 0x48,
                    sizeof(typeMethod));
                std::memcpy(&argumentsMethod, buffer.data() + offset + 0x60,
                    sizeof(argumentsMethod));
                std::memcpy(&entityMethod, buffer.data() + offset + 0xF8,
                    sizeof(entityMethod));
                if (!inImage(firstMethod) || !inImage(typeMethod) ||
                    !inImage(argumentsMethod) || !inImage(entityMethod))
                {
                    continue;
                }
                const auto type = shapeAt(typeMethod).TypeValue;
                if (!type || *type > 511u) continue;
                const auto typeValue = *type;
                std::array<std::uint8_t, 16> argumentsBytes{};
                std::array<std::uint8_t, 16> entityBytes{};
                if (!ReadDynamicProbeCodeBytes(
                        argumentsMethod, imageBase, argumentsBytes) ||
                    !ReadDynamicProbeCodeBytes(
                        entityMethod, imageBase, entityBytes))
                {
                    continue;
                }
                const auto candidateRva = static_cast<std::uint32_t>(
                    g_enhancedVtableSurveyDataBase +
                        g_enhancedVtableSurveyCursor + offset - imageBase);
                auto& standardLayout = g_enhancedVtableLayoutSurveys[5];
                const auto argumentsShape =
                    shapeAt(argumentsMethod).Shape;
                RememberEnhancedVtableLayout(standardLayout,
                    candidateRva, typeValue, argumentsShape, imageBase);
                const auto typeRva = static_cast<std::uint32_t>(
                    typeMethod - imageBase);
                const auto argumentsRva = static_cast<std::uint32_t>(
                    argumentsMethod - imageBase);
                const auto entityRva = static_cast<std::uint32_t>(
                    entityMethod - imageBase);
                const std::size_t region =
                    (g_enhancedVtableSurveyCursor + offset) *
                    g_enhancedVtableSurveySamples.size() /
                    g_enhancedVtableSurveyDataSize;
                if (region < g_enhancedVtableSurveySamples.size() &&
                    g_enhancedVtableSurveySamples[region].VtableRva == 0)
                {
                    auto& sample = g_enhancedVtableSurveySamples[
                        region];
                    sample.VtableRva = candidateRva;
                    sample.TypeGetterRva = typeRva;
                    sample.ArgumentsGetterRva = argumentsRva;
                    sample.EntityGetterRva = entityRva;
                    sample.TypeValue = typeValue;
                    ++g_enhancedVtableSurveyShown;
                }
                std::size_t groupIndex{};
                for (; groupIndex < g_enhancedVtableSurveyGroupCount;
                     ++groupIndex)
                {
                    if (g_enhancedVtableSurveyGroups[groupIndex].
                            ArgumentsGetterRva == argumentsRva)
                    {
                        break;
                    }
                }
                if (groupIndex == g_enhancedVtableSurveyGroupCount &&
                    groupIndex < g_enhancedVtableSurveyGroups.size())
                {
                    ++g_enhancedVtableSurveyGroupCount;
                    auto& group = g_enhancedVtableSurveyGroups[groupIndex];
                    group.ArgumentsGetterRva = argumentsRva;
                    group.FirstVtableRva = candidateRva;
                    group.FirstType = typeValue;
                    group.MinType = typeValue;
                    group.MaxType = typeValue;
                    group.ArgumentsShape =
                        shapeAt(argumentsMethod).Shape;
                }
                if (groupIndex < g_enhancedVtableSurveyGroupCount)
                {
                    auto& group = g_enhancedVtableSurveyGroups[groupIndex];
                    ++group.Count;
                    group.LastVtableRva = candidateRva;
                    group.MinType = std::min(group.MinType, typeValue);
                    group.MaxType = std::max(group.MaxType, typeValue);
                    if (typeValue == group.FirstType)
                    {
                        ++group.SameFirstTypeCount;
                    }
                    if (std::ranges::binary_search(DynamicProbeTaskLikeTypes,
                            typeValue))
                    {
                        ++group.TaskEnumCollisions;
                    }
                }
                else
                {
                    ++g_enhancedVtableSurveyUntrackedGroups;
                }
                ++g_enhancedVtableSurveyMatches;
            }
            for (std::size_t offset = 0;
                 offset < step && offset + 0x108u <= read;
                 offset += sizeof(std::uintptr_t))
            {
                std::uintptr_t firstMethod{};
                std::memcpy(&firstMethod, buffer.data() + offset,
                    sizeof(firstMethod));
                if (!inImage(firstMethod))
                {
                    continue;
                }
                for (std::size_t typeIndex = 0;
                     typeIndex < EnhancedVtableLayoutTypeSlots.size();
                     ++typeIndex)
                {
                    const std::uint32_t typeSlot =
                        EnhancedVtableLayoutTypeSlots[typeIndex];
                    std::uintptr_t typeMethod{};
                    std::uintptr_t entityMethod{};
                    std::memcpy(&typeMethod,
                        buffer.data() + offset + typeSlot,
                        sizeof(typeMethod));
                    std::memcpy(&entityMethod,
                        buffer.data() + offset + typeSlot + 0xB0u,
                        sizeof(entityMethod));
                    if (!inImage(typeMethod) || !inImage(entityMethod))
                    {
                        continue;
                    }
                    const auto type = shapeAt(typeMethod).TypeValue;
                    std::array<std::uint8_t, 16> entityBytes{};
                    if (!type || *type > 511u ||
                        !ReadDynamicProbeCodeBytes(entityMethod, imageBase, entityBytes))
                        continue;
                    const auto typeValue = *type;
                    for (std::size_t argumentIndex = 0;
                         argumentIndex <
                            EnhancedVtableLayoutArgumentDeltas.size();
                         ++argumentIndex)
                    {
                        if (typeIndex == 2u && argumentIndex == 1u)
                        {
                            continue;
                        }
                        const std::size_t layoutIndex =
                            typeIndex *
                                EnhancedVtableLayoutArgumentDeltas.size() +
                            argumentIndex;
                        const std::uint32_t argumentSlot = typeSlot +
                            EnhancedVtableLayoutArgumentDeltas[argumentIndex];
                        std::uintptr_t argumentsMethod{};
                        std::memcpy(&argumentsMethod,
                            buffer.data() + offset + argumentSlot,
                            sizeof(argumentsMethod));
                        if (!inImage(argumentsMethod))
                        {
                            continue;
                        }
                        std::array<std::uint8_t, 16> argumentsBytes{};
                        if (!ReadDynamicProbeCodeBytes(
                                argumentsMethod, imageBase,
                                argumentsBytes))
                        {
                            continue;
                        }
                        auto& layout =
                            g_enhancedVtableLayoutSurveys[layoutIndex];
                        const auto candidateRva =
                            static_cast<std::uint32_t>(
                                g_enhancedVtableSurveyDataBase +
                                g_enhancedVtableSurveyCursor + offset -
                                imageBase);
                        const auto shape =
                            shapeAt(argumentsMethod).Shape;
                        RememberEnhancedVtableLayout(layout,
                            candidateRva, typeValue, shape, imageBase);
                    }
                }
            }
        }
        g_enhancedVtableSurveyCursor += step;
        if (g_enhancedVtableSurveyCursor <
            g_enhancedVtableSurveyDataSize)
        {
            return;
        }
        g_enhancedVtableSurveyState = 2u;
        if (g_dynamicProbeLogPath[0] == L'\0')
        {
            BuildDynamicProbeLogPath();
        }
        CEventGenerator::Configuration::DiagnosticWriter* file{};
        if (g_dynamicProbeLogPath[0] == L'\0' ||
            (file = CEventGenerator::Configuration::OpenDiagnostic()) == nullptr)
        {
            return;
        }
        SYSTEMTIME time{};
        GetLocalTime(&time);
        CEventGenerator::Configuration::DiagnosticPrint(file,
            "EnhancedVtableSurvey=1;Local=%04u-%02u-%02uT%02u:%02u:%02u.%03u;RdataRva=0x%llX;Bytes=%llu;BudgetBytesPerFrame=%zu;Matches=%llu;Shown=%zu;Groups=%zu;UntrackedGroupMatches=%llu;Sampling=region-stratified;ReadFailures=%u;GetterSlot=0x48;ArgumentsSlot=0x60;EntitySlot=0xF8;CEventIdentity=unverified;HookAdmission=no\n",
            time.wYear, time.wMonth, time.wDay,
            time.wHour, time.wMinute, time.wSecond, time.wMilliseconds,
            static_cast<unsigned long long>(
                g_enhancedVtableSurveyDataBase -
                g_enhancedVtableSurveyImageBase),
            static_cast<unsigned long long>(
                g_enhancedVtableSurveyDataSize),
            EnhancedVtableSurveyStepBytes,
            static_cast<unsigned long long>(g_enhancedVtableSurveyMatches),
            g_enhancedVtableSurveyShown,
            g_enhancedVtableSurveyGroupCount,
            static_cast<unsigned long long>(
                g_enhancedVtableSurveyUntrackedGroups),
            g_enhancedVtableSurveyReadFailures);
        for (std::size_t index = 0;
             index < g_enhancedVtableSurveySamples.size();
             ++index)
        {
            const auto& sample = g_enhancedVtableSurveySamples[index];
            if (sample.VtableRva == 0)
            {
                continue;
            }
            CEventGenerator::Configuration::DiagnosticPrint(file,
                "EnhancedVtableCandidate=%zu;VtableRva=0x%X;TypeGetterRva=0x%X;ArgumentsGetterRva=0x%X;EntityGetterRva=0x%X;TypeValue=%u;TaskEnumCollision=%u;Evidence=structural-only;CEventIdentity=unverified\n",
                index, sample.VtableRva, sample.TypeGetterRva,
                sample.ArgumentsGetterRva, sample.EntityGetterRva,
                sample.TypeValue,
                std::ranges::binary_search(DynamicProbeTaskLikeTypes,
                    sample.TypeValue)
                    ? 1u : 0u);
        }
        std::array<std::size_t,
            EnhancedVtableSurveyGroupCapacity> groupOrder{};
        for (std::size_t index = 0;
             index < g_enhancedVtableSurveyGroupCount; ++index)
        {
            groupOrder[index] = index;
        }
        std::sort(groupOrder.begin(),
            groupOrder.begin() + g_enhancedVtableSurveyGroupCount,
            [](std::size_t left, std::size_t right) noexcept
            {
                const auto& a = g_enhancedVtableSurveyGroups[left];
                const auto& b = g_enhancedVtableSurveyGroups[right];
                return a.Count != b.Count
                    ? a.Count > b.Count
                    : a.ArgumentsGetterRva < b.ArgumentsGetterRva;
            });
        std::array<std::uint32_t, 4> methodShapeGroups{};
        std::array<std::uint64_t, 4> methodShapeMembers{};
        std::size_t homogeneousGroups{};
        std::uint64_t homogeneousMembers{};
        for (std::size_t index = 0;
             index < g_enhancedVtableSurveyGroupCount; ++index)
        {
            const auto& group = g_enhancedVtableSurveyGroups[index];
            const std::size_t shape = group.ArgumentsShape <
                methodShapeGroups.size() ? group.ArgumentsShape : 0u;
            ++methodShapeGroups[shape];
            methodShapeMembers[shape] += group.Count;
            if (group.SameFirstTypeCount == group.Count)
            {
                ++homogeneousGroups;
                homogeneousMembers += group.Count;
            }
        }
        CEventGenerator::Configuration::DiagnosticPrint(file,
            "EnhancedArgumentsShape=1;OtherGroups=%u;TrueGroups=%u;FalseGroups=%u;JumpGroups=%u;OtherMembers=%llu;TrueMembers=%llu;FalseMembers=%llu;JumpMembers=%llu;HomogeneousGroups=%zu;HomogeneousMembers=%llu;Shape=bounded-resolved-return;JumpMeans=unresolved-transfer;CEventIdentity=unverified;HookAdmission=no\n",
            methodShapeGroups[0], methodShapeGroups[1],
            methodShapeGroups[2], methodShapeGroups[3],
            static_cast<unsigned long long>(methodShapeMembers[0]),
            static_cast<unsigned long long>(methodShapeMembers[1]),
            static_cast<unsigned long long>(methodShapeMembers[2]),
            static_cast<unsigned long long>(methodShapeMembers[3]),
            homogeneousGroups,
            static_cast<unsigned long long>(homogeneousMembers));
        for (std::size_t typeIndex = 0;
             typeIndex < EnhancedVtableLayoutTypeSlots.size();
             ++typeIndex)
        {
            for (std::size_t argumentIndex = 0;
                 argumentIndex < EnhancedVtableLayoutArgumentDeltas.size();
                 ++argumentIndex)
            {
                const std::size_t layoutIndex = typeIndex *
                    EnhancedVtableLayoutArgumentDeltas.size() +
                    argumentIndex;
                const std::uint32_t typeSlot =
                    EnhancedVtableLayoutTypeSlots[typeIndex];
                const std::uint32_t argumentSlot = typeSlot +
                    EnhancedVtableLayoutArgumentDeltas[argumentIndex];
                const auto& layout =
                    g_enhancedVtableLayoutSurveys[layoutIndex];
                CEventGenerator::Configuration::DiagnosticPrint(file,
                    "EnhancedVtableLayout=%zu;TypeSlot=0x%X;ArgumentsSlot=0x%X;EntitySlot=0x%X;Matches=%llu;Other=%llu;ResolvedTrue=%llu;ResolvedFalse=%llu;UnresolvedTransfer=%llu;TaskEnumCollisions=%llu;FirstVtableRva=0x%X;LastVtableRva=0x%X;FirstType=%u;FirstTypeSlotAddressRva=0x%X;FirstTrueVtableRva=0x%X;FirstTrueType=%u;PreUnreadable=%llu;PreNull=%llu;PreExecutable=%llu;PreImageData=%llu;PreOther=%llu;FirstBoundaryVtableRva=0x%X;FirstBoundaryType=%u;LayoutEvidence=relative-slots-only;CEventIdentity=unverified;HookAdmission=no\n",
                    layoutIndex, typeSlot, argumentSlot,
                    typeSlot + 0xB0u,
                    static_cast<unsigned long long>(layout.Matches),
                    static_cast<unsigned long long>(
                        layout.ArgumentsShapeMatches[0]),
                    static_cast<unsigned long long>(
                        layout.ArgumentsShapeMatches[1]),
                    static_cast<unsigned long long>(
                        layout.ArgumentsShapeMatches[2]),
                    static_cast<unsigned long long>(
                        layout.ArgumentsShapeMatches[3]),
                    static_cast<unsigned long long>(
                        layout.TaskEnumCollisions),
                    layout.FirstVtableRva, layout.LastVtableRva,
                    layout.FirstType,
                    layout.FirstVtableRva != 0u
                        ? layout.FirstVtableRva + typeSlot : 0u,
                    layout.FirstTrueVtableRva, layout.FirstTrueType,
                    static_cast<unsigned long long>(
                        layout.PredecessorKinds[0]),
                    static_cast<unsigned long long>(
                        layout.PredecessorKinds[1]),
                    static_cast<unsigned long long>(
                        layout.PredecessorKinds[2]),
                    static_cast<unsigned long long>(
                        layout.PredecessorKinds[3]),
                    static_cast<unsigned long long>(
                        layout.PredecessorKinds[4]),
                    layout.FirstBoundaryVtableRva,
                    layout.FirstBoundaryType);
            }
        }
        const std::size_t showGroups = std::min<std::size_t>(
            g_enhancedVtableSurveyGroupCount,
            EnhancedVtableSurveyTopGroupCount);
        for (std::size_t index = 0; index < showGroups; ++index)
        {
            const auto& group = g_enhancedVtableSurveyGroups[
                groupOrder[index]];
            CEventGenerator::Configuration::DiagnosticPrint(file,
                "EnhancedVtableGroup=%zu;ArgumentsGetterRva=0x%X;Members=%u;FirstVtableRva=0x%X;LastVtableRva=0x%X;FirstType=%u;MinType=%u;MaxType=%u;SameFirstType=%u;TaskEnumCollisions=%u;ArgumentsShape=%u;CEventIdentity=unverified\n",
                index, group.ArgumentsGetterRva, group.Count,
                group.FirstVtableRva, group.LastVtableRva,
                group.FirstType, group.MinType, group.MaxType,
                group.SameFirstTypeCount, group.TaskEnumCollisions,
                group.ArgumentsShape);
            const auto method =
                g_enhancedVtableSurveyImageBase + group.ArgumentsGetterRva;
            const auto trace = TraceDynamicProbeMethod(method, g_enhancedVtableSurveyImageBase);
            AppendMethodTrace(file, "structural-arguments-group", index, 0x60u,
                method, g_enhancedVtableSurveyImageBase, trace);
            std::array<std::uint8_t, 16> bytes{};
            if (ReadDynamicProbeCodeBytes(method,
                    g_enhancedVtableSurveyImageBase, bytes))
            {
                std::array<char, 33> hex{};
                constexpr char digits[] = "0123456789ABCDEF";
                for (std::size_t i = 0; i < bytes.size(); ++i)
                {
                    hex[i * 2] = digits[bytes[i] >> 4];
                    hex[i * 2 + 1] = digits[bytes[i] & 0x0Fu];
                }
                CEventGenerator::Configuration::DiagnosticPrint(file,
                    "ArgumentsMethodFingerprint=1;Edition=Enhanced;Group=%zu;Slot=0x60;MethodRva=0x%X;Bytes=%s;Evidence=structural-only\n",
                    index, group.ArgumentsGetterRva, hex.data());
            }
        }
        std::size_t shownTrueGroups{};
        for (std::size_t index = 0;
             index < g_enhancedVtableSurveyGroupCount &&
                shownTrueGroups < EnhancedVtableSurveyTrueGroupCount;
             ++index)
        {
            const auto& group = g_enhancedVtableSurveyGroups[
                groupOrder[index]];
            if (group.ArgumentsShape != 1u)
            {
                continue;
            }
            CEventGenerator::Configuration::DiagnosticPrint(file,
                "EnhancedArgumentsTrueGroup=%zu;ArgumentsGetterRva=0x%X;Members=%u;FirstVtableRva=0x%X;LastVtableRva=0x%X;FirstType=%u;MinType=%u;MaxType=%u;SameFirstType=%u;TaskEnumCollisions=%u;Evidence=structural-only;CEventIdentity=unverified\n",
                shownTrueGroups, group.ArgumentsGetterRva,
                group.Count, group.FirstVtableRva, group.LastVtableRva,
                group.FirstType, group.MinType, group.MaxType,
                group.SameFirstTypeCount, group.TaskEnumCollisions);
            ++shownTrueGroups;
        }
        static_cast<void>(CEventGenerator::Configuration::CloseDiagnostic(file));
    }

    void AppendDynamicProbeControlEvent(
        const char* phase,
        std::uint32_t reason = 0) noexcept
    {
        if (!CEventGenerator::Configuration::LogEnabled())
        {
            return;
        }
        if (g_dynamicProbeLogPath[0] == L'\0')
        {
            BuildDynamicProbeLogPath();
        }
        if (g_dynamicProbeLogPath[0] == L'\0')
        {
            return;
        }
        CEventGenerator::Configuration::DiagnosticWriter* file{};
        if ((file = CEventGenerator::Configuration::OpenDiagnostic()) == nullptr)
        {
            return;
        }
        SYSTEMTIME time{};
        GetLocalTime(&time);
        CEventGenerator::Configuration::DiagnosticPrint(file,
            "probe-control: phase=%s local=%02u:%02u:%02u.%03u "
            "armed=0 active=0 virtual=0 walker=0 sessions=0 hits=0 reason=%u mode=read-only status=%u\n",
            phase,
            static_cast<unsigned int>(time.wHour),
            static_cast<unsigned int>(time.wMinute),
            static_cast<unsigned int>(time.wSecond),
            static_cast<unsigned int>(time.wMilliseconds),
            reason, std::to_underlying(g_status.load(std::memory_order_acquire)));
        static_cast<void>(CEventGenerator::Configuration::CloseDiagnostic(file));
    }

    void AppendProductionSnapshot() noexcept
    {
        if (!Configuration::LogEnabled()) return;
        if (g_dynamicProbeLogPath[0] == L'\0') BuildDynamicProbeLogPath();
        if (g_dynamicProbeLogPath[0] == L'\0') return;
        CEventGenerator::Configuration::DiagnosticWriter* file{};
        if ((file = CEventGenerator::Configuration::OpenDiagnostic()) == nullptr) return;
        SYSTEMTIME time{};
        GetLocalTime(&time);
        const auto load = [](const auto& counter) noexcept
        { return static_cast<unsigned long long>(counter.load(std::memory_order_relaxed)); };
        constexpr std::array streamNames{"Reaction", "Group", "Global", "Damage"};
        for (std::size_t i = 0; i < g_productionMetrics.size(); ++i)
        {
            CEventGenerator::Configuration::DiagnosticPrint(file, "ProductionCapture=1;Local=%02u:%02u:%02u.%03u;Edition=%u;Build=%u;Stream=%s;Mode=%s",
                static_cast<unsigned>(time.wHour), static_cast<unsigned>(time.wMinute),
                static_cast<unsigned>(time.wSecond), static_cast<unsigned>(time.wMilliseconds),
                std::to_underlying(g_gameEdition.load(std::memory_order_relaxed)),
                g_gameBuild.load(std::memory_order_relaxed), streamNames[i], i == std::to_underlying(EventStream::Damage) ? "direct-metadata" : "dispatch");
            for (std::size_t metric = 0; metric < CaptureMetricNames.size(); ++metric)
                CEventGenerator::Configuration::DiagnosticPrint(file, ";%s=%llu", CaptureMetricNames[metric], load(g_productionMetrics[i][metric]));
            CEventGenerator::Configuration::DiagnosticPrint(file, ";Scope=process-cumulative-relaxed-snapshot\n");
        }
        const auto rulesFor = [](const auto& masks, std::uint8_t bit) noexcept
        {
            return static_cast<unsigned>(std::ranges::count_if(masks, [bit](const auto& value)
            { return (value.load(std::memory_order_relaxed) & bit) != 0; }));
        };
        const auto detailedRules = static_cast<unsigned>(std::ranges::count_if(g_detailedEventIds, [](const auto& value)
        { return value.load(std::memory_order_relaxed) != EmptyDetailedEventId; }));
        CEventGenerator::Configuration::DiagnosticPrint(file, "ProductionPolicy=1;DirectRules=%u,%u,%u;CatalogRules=%u,%u,%u;DetailedRules=%u;DirectClears=%llu;DirectSets=%llu;CatalogClears=%llu;CatalogSets=%llu;DetailedClears=%llu;DetailedAdds=%llu;Scope=observed-mask-snapshot-not-lifecycle-epoch\n",
            rulesFor(g_captureStreamMasks, ReactionStreamMask), rulesFor(g_captureStreamMasks, GroupStreamMask), rulesFor(g_captureStreamMasks, GlobalStreamMask),
            rulesFor(g_catalogCaptureStreamMasks, ReactionStreamMask), rulesFor(g_catalogCaptureStreamMasks, GroupStreamMask), rulesFor(g_catalogCaptureStreamMasks, GlobalStreamMask),
            detailedRules, load(g_directPolicyClears), load(g_directPolicySets), load(g_catalogPolicyClears), load(g_catalogPolicySets),
            load(g_detailedPolicyClears), load(g_detailedPolicyAdds));
        const auto& queue = EventQueue::Instance();
        CEventGenerator::Configuration::DiagnosticPrint(file, "ProductionQueue=1;Pending=%llu;Dropped=%llu;Dequeued=%llu;Status=%u;Scope=process-cumulative-relaxed-snapshot\n",
            static_cast<unsigned long long>(queue.PendingCount()), static_cast<unsigned long long>(queue.DroppedCount()),
            static_cast<unsigned long long>(queue.DequeuedCount()), std::to_underlying(GetStatus()));
        static_cast<void>(CEventGenerator::Configuration::CloseDiagnostic(file));
    }

    void PrepareReadOnlyProbeDiagnostics(const EventLocatorResult& located) noexcept
    {
        if (located.Targets.Edition != GameEdition::Enhanced || located.State != Status::HookNotFound)
            return;
        AppendDynamicProbeControlEvent("software-breakpoints-disabled-read-only", 0);
    }

    [[nodiscard]] bool QueueEnableRequired() noexcept
    {
        for (void* target : g_targets)
        {
            if (target == nullptr || MH_QueueEnableHook(target) != MH_OK)
            {
                return false;
            }
        }

        return g_damageTarget != nullptr &&
            MH_QueueEnableHook(g_damageTarget) == MH_OK;
    }
    bool CompatibilityAllowed() noexcept
    {
        return !g_stopRequested.load(std::memory_order_acquire) && Configuration::HostAvailable();
    }

    bool ValidateCompatibilityRound(EventLocatorResult& located, bool first) noexcept;

    enum class HiddenLayoutResult { None, Unverified, Saved };

    HiddenLayoutResult RecoverHiddenLayout() noexcept
    try
    {
        static std::uint32_t attempts = 0;
        if (attempts >= 3u) return HiddenLayoutResult::None;
        ++attempts;
        Configuration::EventLayout layout;
        if (!FindHiddenLayout(layout)) return HiddenLayoutResult::None;
        const auto located = std::make_unique<EventLocatorResult>();
        LocateEventHooks(*located, &layout);
        return located->State == Status::Ready && ValidateCompatibilityRound(*located, true) &&
            Configuration::SaveLayout(located->Layout)
            ? HiddenLayoutResult::Saved : HiddenLayoutResult::Unverified;
    }
    catch (...) { return HiddenLayoutResult::None; }

    bool ValidateCompatibilityRound(EventLocatorResult& located, bool first) noexcept
    {
        if (!CompatibilityAllowed()) return false;
        auto& targets = located.Targets;
        if (targets.Edition != GameEdition::Legacy && targets.Edition != GameEdition::Enhanced)
            return false;
        if (targets.Edition == GameEdition::Enhanced &&
            located.Diagnostics.FiveMReceiverPathStatus != 4u && !located.Diagnostics.FocusedAdmitted)
            return false;
        const std::array<void*, 4> required{targets.Functions[0], targets.Functions[1],
            targets.Functions[2], targets.DamageFunction};
        const auto imageBase = reinterpret_cast<std::uintptr_t>(GetModuleHandleW(nullptr));
        for (std::size_t i = 0; i < required.size(); ++i)
        {
            std::array<std::uint8_t, 16> code{};
            if (!required[i] || std::ranges::contains(std::span(required).first(i), required[i]) ||
                !ReadDynamicProbeCodeBytes(reinterpret_cast<std::uintptr_t>(required[i]), imageBase, code))
                return false;
            if (located.Diagnostics.FocusedAdmitted &&
                (!located.Diagnostics.FocusedLiveRecheckPassed || code != located.Diagnostics.FocusedTargetPrefixes[i]))
                return false;
            if (first) g_compatibilityPrefixes[i] = code;
            else if (g_compatibilityPrefixes[i] != code) return false;
        }
        const auto validSlot = [](std::uint32_t slot) noexcept
        { return slot != 0 && slot <= 0x800u && slot % sizeof(void*) == 0; };
        const auto id = targets.EventIdVFuncOffset;
        const auto args = targets.EventArgumentsVFuncOffset;
        const auto entity = targets.EventEntityVFuncOffset;
        if (!validSlot(id) || !validSlot(args) || !validSlot(entity) ||
            id == args || id == entity || args == entity)
            return false;
        if (located.Diagnostics.FocusedAdmitted && RecheckFocusedLeafDependencies(located.Diagnostics))
            return false;
        if (targets.DamageProcessFunction)
        {
            std::array<std::uint8_t, 16> code{};
            if (std::ranges::contains(required, targets.DamageProcessFunction) ||
                !ReadDynamicProbeCodeBytes(reinterpret_cast<std::uintptr_t>(targets.DamageProcessFunction), imageBase, code))
                targets.DamageProcessFunction = nullptr;
        }
        return CompatibilityAllowed();
    }
}

namespace CEventGenerator
{
    Status CheckEventCompatibility() noexcept
    {
        if (!CompatibilityAllowed()) return Status::Stopping;
        try
        {
            std::call_once(g_compatibilityOnce, []
            {
                g_compatibilityStatus.store(Status::Initializing, std::memory_order_release);
                try
                {
                    auto result = std::make_unique<EventLocatorResult>();
                    LocateEventHooks(*result);
                    constexpr std::uint32_t rounds = 4;
                    if (result->State == Status::Ready)
                    {
                        for (std::uint32_t round = 0; round < rounds; ++round)
                        {
                            if (round) Sleep(16);
                            const bool passed = ValidateCompatibilityRound(*result, round == 0);
                            AppendDynamicProbeControlEvent(passed ? "compatibility-round-passed" : "compatibility-round-failed", round + 1);
                            if (!passed)
                            {
                                result->State = CompatibilityAllowed() ? Status::HookNotFound : Status::Stopping;
                                if (result->State == Status::HookNotFound)
                                    result->Diagnostics.Failure = LocatorFailure::TargetInvalid;
                                break;
                            }
                        }
                    }
                    if (!CompatibilityAllowed()) result->State = Status::Stopping;
                    g_gameEdition.store(result->Targets.Edition, std::memory_order_release);
                    g_gameBuild.store(result->Targets.GameBuild, std::memory_order_release);
                    g_locatorFailure.store(result->Diagnostics.Failure, std::memory_order_release);
                    if (CompatibilityAllowed() && result->State == Status::HookNotFound)
                    {
                        Configuration::ReportHookNotFound();
                        if (Configuration::LogEnabled()) WriteLocatorSnapshot(*result);
                    }
                    if (result->State == Status::Ready)
                        static_cast<void>(Configuration::SaveLayout(result->Layout));
                    const auto status = result->State;
                    const bool usedFallback = result->UsedFallback;
                    if (status == Status::Ready || (status == Status::HookNotFound && Configuration::LogEnabled()))
                        g_compatibilityResult.store(result.release(), std::memory_order_release);
                    if (!CompatibilityAllowed())
                    {
                        delete g_compatibilityResult.exchange(nullptr, std::memory_order_acq_rel);
                        g_compatibilityStatus.store(Status::Stopping, std::memory_order_release);
                    }
                    else
                    {
                        g_compatibilityStatus.store(status, std::memory_order_release);
                        if (status == Status::HookNotFound && !Configuration::LogEnabled())
                        {
                            auto expected = Status::Uninitialized;
                            g_status.compare_exchange_strong(expected, Status::HookNotFound, std::memory_order_acq_rel);
                        }
                        Configuration::ReportCompatibility(status == Status::Ready, usedFallback);
                    }
                }
                catch (...)
                {
                    g_compatibilityStatus.store(Status::HookInstallationFailed, std::memory_order_release);
                }
            });
        }
        catch (...)
        {
            g_compatibilityStatus.store(Status::HookInstallationFailed, std::memory_order_release);
        }
        return GetCompatibilityStatus();
    }

    Status GetCompatibilityStatus() noexcept
    {
        const auto state = g_compatibilityStatus.load(std::memory_order_acquire);
        if (g_stopRequested.load(std::memory_order_acquire) ||
            (state != Status::Uninitialized && !Configuration::HostAvailable()))
            return Status::Stopping;
        return state;
    }

    Status InitializeEventHooks() noexcept
    {
        Status expected = Status::Uninitialized;
        if (!g_status.compare_exchange_strong(
                expected,
                Status::Initializing,
                std::memory_order_acq_rel))
        {
            return expected;
        }

        const auto stopRequested = []() noexcept
        {
            if (!g_stopRequested.load(std::memory_order_acquire) && Configuration::HostAvailable())
                return false;
            g_stopRequested.store(true, std::memory_order_release);
            return true;
        };

        if (stopRequested()) return Status::Stopping;
        const auto compatibility = CheckEventCompatibility();
        if (stopRequested()) return Status::Stopping;
        if (compatibility != Status::Ready &&
            (compatibility != Status::HookNotFound || !Configuration::LogEnabled()))
        {
            g_status.store(compatibility, std::memory_order_release);
            return compatibility;
        }
        InitializeDetailedIds();
        InitializeCaptureStreamMasks();
        InitializeCatalogCaptureStreamMasks();

        LARGE_INTEGER frequency{};
        if (QueryPerformanceFrequency(&frequency) == FALSE ||
            frequency.QuadPart <= 0)
        {
            g_status.store(
                Status::HookInstallationFailed,
                std::memory_order_release);
            return Status::HookInstallationFailed;
        }

        g_performanceFrequency.store(
            static_cast<std::uint64_t>(frequency.QuadPart),
            std::memory_order_release);

        if (stopRequested()) return Status::Stopping;
        HMODULE owner{};
        if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_PIN,
                reinterpret_cast<LPCWSTR>(&g_status), &owner))
        {
            g_status.store(Status::HookInstallationFailed, std::memory_order_release);
            AppendDynamicProbeControlEvent("module-lifetime-pin-failed", GetLastError());
            return Status::HookInstallationFailed;
        }

        if (stopRequested()) return Status::Stopping;
        std::unique_ptr<EventLocatorResult> cached(g_compatibilityResult.exchange(nullptr, std::memory_order_acq_rel));
        if (!cached)
        {
            const auto failure = !CompatibilityAllowed() ? Status::Stopping :
                compatibility == Status::Ready ? Status::HookInstallationFailed : compatibility;
            g_status.store(failure, std::memory_order_release);
            return failure;
        }
        auto& located = *cached;
        if (located.State == Status::HookNotFound && !Configuration::LogEnabled())
        {
            auto initializing = Status::Initializing;
            if (!g_status.compare_exchange_strong(initializing, Status::HookNotFound, std::memory_order_acq_rel))
                return initializing;
            return Status::HookNotFound;
        }
        if (located.State == Status::Ready && !ValidateCompatibilityRound(located, false))
        {
            located.State = Status::HookNotFound;
            located.Diagnostics.Failure = LocatorFailure::TargetInvalid;
            g_compatibilityStatus.store(Status::HookNotFound, std::memory_order_release);
            Configuration::ReportHookNotFound();
            if (Configuration::LogEnabled()) WriteLocatorSnapshot(located);
            else
            {
                auto initializing = Status::Initializing;
                if (!g_status.compare_exchange_strong(initializing, Status::HookNotFound, std::memory_order_acq_rel))
                    return initializing;
                return Status::HookNotFound;
            }
        }
        AppendDynamicProbeControlEvent("module-pinned-process-lifetime", 0);
        AppendDynamicProbeControlEvent("compatibility-only-capability-mask", BridgeCompatibilityOnlyCapabilities);
        g_gameEdition.store(located.Targets.Edition, std::memory_order_release);
        g_gameBuild.store(located.Targets.GameBuild, std::memory_order_release);
        g_locatorFailure.store(
            located.Diagnostics.Failure,
            std::memory_order_release);
        if (Configuration::LogEnabled() || located.State == Status::Ready)
        {
            const auto& d = located.Diagnostics;
            for (std::size_t role = 0; role < 3; ++role)
            {
                g_focusedMatchCounts[role].store(d.FocusedReceiverMatches[role], std::memory_order_release);
                g_focusedCandidateRvas[role].store(d.FocusedReceiverMatches[role] == 1 ?
                    d.FocusedReceivers[role] : 0, std::memory_order_release);
            }
            g_focusedMatchCounts[3].store(d.FocusedDamageRawMatches, std::memory_order_release);
            g_focusedCandidateRvas[3].store(d.FocusedDamageRawMatches == 1 ?
                d.FocusedDamageEntry : 0, std::memory_order_release);
        }
        g_pedMatchCount.store(
            located.Diagnostics.PedMatchCount,
            std::memory_order_release);
        g_globalMatchCount.store(
            located.Diagnostics.GlobalMatchCount,
            std::memory_order_release);
        g_damageMatchCount.store(
            located.Diagnostics.DamageMatchCount,
            std::memory_order_release);
        g_cEventCountAnchorCount.store(
            located.Diagnostics.CEventCountAnchorCount,
            std::memory_order_release);
        g_cEventStackAnchorCount.store(
            located.Diagnostics.CEventStackAnchorCount,
            std::memory_order_release);
        g_eventTypeAnchorCount.store(
            located.Diagnostics.EventTypeAnchorCount,
            std::memory_order_release);
        g_cEventCountOffset.store(
            located.Diagnostics.CEventCountOffset,
            std::memory_order_release);
        g_cEventStackOffset.store(
            located.Diagnostics.CEventStackOffset,
            std::memory_order_release);
        g_eventTypeVFuncOffset.store(
            located.Diagnostics.EventTypeVFuncOffset,
            std::memory_order_release);
        g_eventIdVFuncOffset.store(
            located.Targets.EventIdVFuncOffset,
            std::memory_order_release);
        g_eventArgumentsVFuncOffset.store(
            located.Targets.EventArgumentsVFuncOffset,
            std::memory_order_release);
        g_eventEntityVFuncOffset.store(
            located.Targets.EventEntityVFuncOffset,
            std::memory_order_release);
        g_cEventStackFunctionMatchCount.store(
            located.Diagnostics.CEventStackFunctionMatchCount,
            std::memory_order_release);
        g_cEventStackAnchorRva.store(
            located.Diagnostics.CEventStackAnchorRva,
            std::memory_order_release);
        g_cEventCountFunctionRva.store(
            located.Diagnostics.CEventCountFunctionRva,
            std::memory_order_release);
        g_cEventCountFunctionSize.store(
            located.Diagnostics.CEventCountFunctionSize,
            std::memory_order_release);
        g_eventTypeFunctionRva.store(
            located.Diagnostics.EventTypeFunctionRva,
            std::memory_order_release);
        g_eventTypeFunctionSize.store(
            located.Diagnostics.EventTypeFunctionSize,
            std::memory_order_release);
        g_eventWalkerCandidateCount.store(
            located.Diagnostics.EventWalkerCandidateCount,
            std::memory_order_release);
        g_eventWalkerCandidateRva.store(
            located.Diagnostics.EventWalkerCandidateRva,
            std::memory_order_release);
        g_eventWalkerCandidateSize.store(
            located.Diagnostics.EventWalkerCandidateSize,
            std::memory_order_release);
        g_typedEventWalkerCandidateCount.store(
            located.Diagnostics.TypedEventWalkerCandidateCount,
            std::memory_order_release);
        g_typedEventWalkerCandidateRva.store(
            located.Diagnostics.TypedEventWalkerCandidateRva,
            std::memory_order_release);
        g_typedEventWalkerCandidateSize.store(
            located.Diagnostics.TypedEventWalkerCandidateSize,
            std::memory_order_release);
        g_directCountCallerCount.store(
            located.Diagnostics.DirectCountCallerCount,
            std::memory_order_release);
        g_directEventTypeCallerCount.store(
            located.Diagnostics.DirectEventTypeCallerCount,
            std::memory_order_release);
        g_relatedEventWalkerCandidateCount.store(
            located.Diagnostics.RelatedEventWalkerCandidateCount,
            std::memory_order_release);
        g_guardFlags.store(located.Diagnostics.GuardFlags, std::memory_order_release);
        g_guardCFFunctionCount.store(located.Diagnostics.GuardCFFunctionCount, std::memory_order_release);
        g_guardLongJumpTargetCount.store(located.Diagnostics.GuardLongJumpTargetCount, std::memory_order_release);
        g_guardAddressTakenIatCount.store(located.Diagnostics.GuardAddressTakenIatCount, std::memory_order_release);
        g_enhancedCandidateDiagnosticCount.store(
            located.Diagnostics.EnhancedCandidateDiagnosticCount,
            std::memory_order_release);
        for (std::size_t index = 0;
             index < EnhancedDiagnosticCandidateCapacity;
             ++index)
        {
            g_enhancedCandidateRvas[index].store(
                located.Diagnostics.EnhancedCandidates[index].Rva,
                std::memory_order_release);
            g_enhancedCandidateSizes[index].store(
                located.Diagnostics.EnhancedCandidates[index].Size,
                std::memory_order_release);
            g_enhancedCandidateRelations[index].store(
                located.Diagnostics.EnhancedCandidates[index].Relations,
                std::memory_order_release);
        }
        g_producerCandidateCount.store(
            located.Diagnostics.ProducerCandidateCount,
            std::memory_order_release);
        g_producerDiagnosticCount.store(
            located.Diagnostics.ProducerDiagnosticCount,
            std::memory_order_release);
        for (std::size_t index = 0;
             index < EnhancedProducerDiagnosticCapacity;
             ++index)
        {
            g_producerRvas[index].store(
                located.Diagnostics.Producers[index].Rva,
                std::memory_order_release);
            g_producerSizes[index].store(
                located.Diagnostics.Producers[index].Size,
                std::memory_order_release);
            g_producerRelations[index].store(
                located.Diagnostics.Producers[index].Relations,
                std::memory_order_release);
        }
        g_dispatchCallsiteCandidateCount.store(
            located.Diagnostics.DispatchCallsiteCandidateCount,
            std::memory_order_release);
        g_dispatchCallsiteDiagnosticCount.store(
            located.Diagnostics.DispatchCallsiteDiagnosticCount,
            std::memory_order_release);
        for (std::size_t index = 0;
             index < EnhancedDispatchCallsiteDiagnosticCapacity;
             ++index)
        {
            g_dispatchCallsiteWalkerRvas[index].store(
                located.Diagnostics.DispatchCallsites[index].WalkerRva,
                std::memory_order_release);
            g_dispatchCallsiteRvas[index].store(
                located.Diagnostics.DispatchCallsites[index].CallsiteRva,
                std::memory_order_release);
            g_dispatchCallsiteCalleeRvas[index].store(
                located.Diagnostics.DispatchCallsites[index].CalleeRva,
                std::memory_order_release);
            g_dispatchCallsiteRelations[index].store(
                located.Diagnostics.DispatchCallsites[index].Relations,
                std::memory_order_release);
        }
        g_dispatchCalleeCandidateCount.store(
            located.Diagnostics.DispatchCalleeCandidateCount,
            std::memory_order_release);
        g_dispatchCalleeDiagnosticCount.store(
            located.Diagnostics.DispatchCalleeDiagnosticCount,
            std::memory_order_release);
        for (std::size_t index = 0;
             index < EnhancedDispatchCalleeDiagnosticCapacity;
             ++index)
        {
            g_dispatchCalleeRvas[index].store(
                located.Diagnostics.DispatchCallees[index].Rva,
                std::memory_order_release);
            g_dispatchCalleeSizes[index].store(
                located.Diagnostics.DispatchCallees[index].Size,
                std::memory_order_release);
            g_dispatchCalleeRelations[index].store(
                located.Diagnostics.DispatchCallees[index].Relations,
                std::memory_order_release);
            g_dispatchCalleeCallsiteCounts[index].store(
                located.Diagnostics.DispatchCallees[index].CallsiteCount,
                std::memory_order_release);
            g_dispatchCalleeWalkerCounts[index].store(
                located.Diagnostics.DispatchCallees[index].WalkerCount,
                std::memory_order_release);
        }
        g_dispatchForwardCallsiteCandidateCount.store(
            located.Diagnostics.DispatchForwardCallsiteCandidateCount,
            std::memory_order_release);
        g_dispatchForwardCallsiteDiagnosticCount.store(
            located.Diagnostics.DispatchForwardCallsiteDiagnosticCount,
            std::memory_order_release);
        for (std::size_t index = 0;
             index < EnhancedDispatchForwardCallsiteDiagnosticCapacity;
             ++index)
        {
            g_dispatchForwardCallsiteParentRvas[index].store(
                located.Diagnostics.DispatchForwardCallsites[index].ParentRva,
                std::memory_order_release);
            g_dispatchForwardCallsiteRvas[index].store(
                located.Diagnostics.DispatchForwardCallsites[index].CallsiteRva,
                std::memory_order_release);
            g_dispatchForwardCallsiteCalleeRvas[index].store(
                located.Diagnostics.DispatchForwardCallsites[index].CalleeRva,
                std::memory_order_release);
            g_dispatchForwardCallsiteEventArgumentMasks[index].store(
                located.Diagnostics.DispatchForwardCallsites[index].EventArgumentMask,
                std::memory_order_release);
            g_dispatchForwardCallsiteGroupArgumentMasks[index].store(
                located.Diagnostics.DispatchForwardCallsites[index].GroupArgumentMask,
                std::memory_order_release);
        }
        g_dispatchForwardCalleeCandidateCount.store(
            located.Diagnostics.DispatchForwardCalleeCandidateCount,
            std::memory_order_release);
        g_dispatchForwardCalleeDiagnosticCount.store(
            located.Diagnostics.DispatchForwardCalleeDiagnosticCount,
            std::memory_order_release);
        for (std::size_t index = 0;
             index < EnhancedDispatchForwardCalleeDiagnosticCapacity;
             ++index)
        {
            g_dispatchForwardCalleeRvas[index].store(
                located.Diagnostics.DispatchForwardCallees[index].Rva,
                std::memory_order_release);
            g_dispatchForwardCalleeSizes[index].store(
                located.Diagnostics.DispatchForwardCallees[index].Size,
                std::memory_order_release);
            g_dispatchForwardCalleeRelations[index].store(
                located.Diagnostics.DispatchForwardCallees[index].Relations,
                std::memory_order_release);
            g_dispatchForwardCalleeCallsiteCounts[index].store(
                located.Diagnostics.DispatchForwardCallees[index].CallsiteCount,
                std::memory_order_release);
            g_dispatchForwardCalleeParentCounts[index].store(
                located.Diagnostics.DispatchForwardCallees[index].ParentCount,
                std::memory_order_release);
            g_dispatchForwardCalleeEventArgumentMasks[index].store(
                located.Diagnostics.DispatchForwardCallees[index].EventArgumentMask,
                std::memory_order_release);
            g_dispatchForwardCalleeGroupArgumentMasks[index].store(
                located.Diagnostics.DispatchForwardCallees[index].GroupArgumentMask,
                std::memory_order_release);
        }
        g_eventConsumerCallsiteCandidateCount.store(
            located.Diagnostics.EventConsumerCallsiteCandidateCount,
            std::memory_order_release);
        g_eventConsumerCallsiteDiagnosticCount.store(
            located.Diagnostics.EventConsumerCallsiteDiagnosticCount,
            std::memory_order_release);
        for (std::size_t index = 0;
             index < EnhancedEventConsumerCallsiteDiagnosticCapacity;
             ++index)
        {
            g_eventConsumerCallsiteWalkerRvas[index].store(
                located.Diagnostics.EventConsumerCallsites[index].WalkerRva,
                std::memory_order_release);
            g_eventConsumerCallsiteRvas[index].store(
                located.Diagnostics.EventConsumerCallsites[index].CallsiteRva,
                std::memory_order_release);
            g_eventConsumerCallsiteCalleeRvas[index].store(
                located.Diagnostics.EventConsumerCallsites[index].CalleeRva,
                std::memory_order_release);
            g_eventConsumerCallsiteEventArgumentMasks[index].store(
                located.Diagnostics.EventConsumerCallsites[index].EventArgumentMask,
                std::memory_order_release);
            const auto& callsite = located.Diagnostics.EventConsumerCallsites[index];
            g_eventConsumerCallsiteRelations[index].store(
                callsite.Relations,
                std::memory_order_release);
            g_eventConsumerCallsiteInstructionLengths[index].store(
                callsite.InstructionLength, std::memory_order_release);
            g_eventConsumerCallsiteEncodings[index][0].store(callsite.Encoding0, std::memory_order_release);
            g_eventConsumerCallsiteEncodings[index][1].store(callsite.Encoding1, std::memory_order_release);
            g_eventConsumerCallsiteEncodings[index][2].store(callsite.Encoding2, std::memory_order_release);
            g_eventConsumerCallsiteEncodings[index][3].store(callsite.Encoding3, std::memory_order_release);
            g_eventConsumerCallsiteOperandInfos[index].store(callsite.OperandInfo, std::memory_order_release);
            g_eventConsumerCallsiteDisplacements[index].store(callsite.Displacement, std::memory_order_release);
        }
        g_eventConsumerCandidateCount.store(
            located.Diagnostics.EventConsumerCandidateCount,
            std::memory_order_release);
        g_eventConsumerDiagnosticCount.store(
            located.Diagnostics.EventConsumerDiagnosticCount,
            std::memory_order_release);
        for (std::size_t index = 0;
             index < EnhancedEventConsumerDiagnosticCapacity;
             ++index)
        {
            const auto& consumer = located.Diagnostics.EventConsumers[index];
            g_eventConsumerRvas[index].store(
                consumer.Rva,
                std::memory_order_release);
            g_eventConsumerSizes[index].store(
                consumer.Size,
                std::memory_order_release);
            g_eventConsumerRelations[index].store(
                consumer.Relations,
                std::memory_order_release);
            g_eventConsumerArgumentMasks[index].store(
                consumer.EventArgumentMask,
                std::memory_order_release);
            g_eventConsumerFirstUseRvas[index].store(
                consumer.FirstUseRva,
                std::memory_order_release);
            g_eventConsumerFirstClobberRvas[index].store(
                consumer.FirstClobberRva,
                std::memory_order_release);
            g_eventConsumerCallsiteCounts[index].store(
                consumer.CallsiteCount,
                std::memory_order_release);
            g_eventConsumerWalkerCounts[index].store(
                consumer.WalkerCount,
                std::memory_order_release);
            g_eventConsumerReadCounts[index].store(
                consumer.ReadCount,
                std::memory_order_release);
            g_eventConsumerMemoryStoreCounts[index].store(
                consumer.MemoryStoreCount,
                std::memory_order_release);
            g_eventConsumerCompareCounts[index].store(
                consumer.CompareCount,
                std::memory_order_release);
            g_eventConsumerVtableLoadCounts[index].store(
                consumer.VtableLoadCount,
                std::memory_order_release);
            g_eventConsumerForwardCounts[index].store(
                consumer.ForwardCount,
                std::memory_order_release);
            g_eventConsumerTailForwardCounts[index].store(
                consumer.TailForwardCount,
                std::memory_order_release);
            g_eventConsumerTailInstructionRvas[index].store(consumer.TailInstructionRva, std::memory_order_release);
            g_eventConsumerTailInstructionLengths[index].store(consumer.TailInstructionLength, std::memory_order_release);
            g_eventConsumerTailEncodings[index][0].store(consumer.TailEncoding0, std::memory_order_release);
            g_eventConsumerTailEncodings[index][1].store(consumer.TailEncoding1, std::memory_order_release);
            g_eventConsumerTailEncodings[index][2].store(consumer.TailEncoding2, std::memory_order_release);
            g_eventConsumerTailEncodings[index][3].store(consumer.TailEncoding3, std::memory_order_release);
            g_eventConsumerTailOperandInfos[index].store(consumer.TailOperandInfo, std::memory_order_release);
            g_eventConsumerTailDisplacements[index].store(consumer.TailDisplacement, std::memory_order_release);
            g_eventConsumerTailBaseRegisters[index].store(consumer.TailBaseRegister, std::memory_order_release);
            g_eventConsumerTailIndexRegisters[index].store(consumer.TailIndexRegister, std::memory_order_release);
            g_eventConsumerTailScales[index].store(consumer.TailScale, std::memory_order_release);
            g_eventConsumerTailImageSizes[index].store(consumer.TailImageSize, std::memory_order_release);
            g_eventConsumerTailSlotRvas[index].store(consumer.TailSlotRva, std::memory_order_release);
            g_eventConsumerTailSlotAddresses[index].store(consumer.TailSlotAddress, std::memory_order_release);
            g_eventConsumerTailSlotProtections[index].store(consumer.TailSlotProtection, std::memory_order_release);
            g_eventConsumerTailSlotFlags[index].store(consumer.TailSlotFlags, std::memory_order_release);
            g_eventConsumerTailTargetAddresses[index].store(consumer.TailTargetAddress, std::memory_order_release);
            g_eventConsumerTailTargetProtections[index].store(consumer.TailTargetProtection, std::memory_order_release);
            g_eventConsumerTailTargetFlags[index].store(consumer.TailTargetFlags, std::memory_order_release);
            g_eventConsumerTailTargetModuleBases[index].store(consumer.TailTargetModuleBase, std::memory_order_release);
            g_eventConsumerTailTargetModuleSizes[index].store(consumer.TailTargetModuleSize, std::memory_order_release);
            g_eventConsumerTailTargetModuleRvas[index].store(consumer.TailTargetModuleRva, std::memory_order_release);
        }
        g_virtualSlotCandidateCount.store(
            located.Diagnostics.VirtualSlotCandidateCount,
            std::memory_order_release);
        g_virtualSlotDiagnosticCount.store(
            located.Diagnostics.VirtualSlotDiagnosticCount,
            std::memory_order_release);
        for (std::size_t index = 0;
             index < EnhancedVirtualSlotDiagnosticCapacity;
             ++index)
        {
            const auto& slot = located.Diagnostics.VirtualSlots[index];
            g_virtualSlotOffsets[index].store(slot.SlotOffset, std::memory_order_release);
            g_virtualSlotRelations[index].store(slot.Relations, std::memory_order_release);
            g_virtualSlotCallsiteCounts[index].store(slot.CallsiteCount, std::memory_order_release);
            g_virtualSlotWalkerCounts[index].store(slot.WalkerCount, std::memory_order_release);
            g_virtualSlotEventRcxCounts[index].store(slot.EventRcxCount, std::memory_order_release);
            g_virtualSlotEventArgumentMasks[index].store(slot.EventArgumentMask, std::memory_order_release);
            g_virtualSlotReturnRelations[index].store(slot.ReturnRelations, std::memory_order_release);
            g_virtualSlotReturnUseCounts[index].store(slot.ReturnUseCount, std::memory_order_release);
        }
        g_virtualSlotCallsiteCandidateCount.store(
            located.Diagnostics.VirtualSlotCallsiteCandidateCount,
            std::memory_order_release);
        g_virtualSlotCallsiteDiagnosticCount.store(
            located.Diagnostics.VirtualSlotCallsiteDiagnosticCount,
            std::memory_order_release);
        for (std::size_t index = 0;
             index < EnhancedVirtualSlotCallsiteDiagnosticCapacity;
             ++index)
        {
            const auto& callsite = located.Diagnostics.VirtualSlotCallsites[index];
            g_virtualSlotCallsiteWalkerRvas[index].store(callsite.WalkerRva, std::memory_order_release);
            g_virtualSlotCallsiteRvas[index].store(callsite.CallsiteRva, std::memory_order_release);
            g_virtualSlotCallsiteOffsets[index].store(callsite.SlotOffset, std::memory_order_release);
            g_virtualSlotCallsiteRelations[index].store(callsite.Relations, std::memory_order_release);
            g_virtualSlotCallsiteEventArgumentMasks[index].store(callsite.EventArgumentMask, std::memory_order_release);
            g_virtualSlotCallsiteReturnRelations[index].store(callsite.ReturnRelations, std::memory_order_release);
            g_virtualSlotCallsiteReturnFirstUseRvas[index].store(callsite.ReturnFirstUseRva, std::memory_order_release);
            g_virtualSlotCallsiteReturnFirstClobberRvas[index].store(callsite.ReturnFirstClobberRva, std::memory_order_release);
            g_virtualSlotCallsitePreparedArgumentMasks[index].store(callsite.PreparedArgumentMask, std::memory_order_release);
            g_virtualSlotCallsiteMemoryArgumentMasks[index].store(callsite.MemoryArgumentMask, std::memory_order_release);
            g_virtualSlotCallsiteAddressArgumentMasks[index].store(callsite.AddressArgumentMask, std::memory_order_release);
            g_virtualSlotCallsiteImmediateArgumentMasks[index].store(callsite.ImmediateArgumentMask, std::memory_order_release);
            g_virtualSlotCallsiteZeroArgumentMasks[index].store(callsite.ZeroArgumentMask, std::memory_order_release);
            const std::array<std::array<std::uint32_t, 6>, 3> sources{{
                {
                    callsite.RdxSourceRva,
                    callsite.RdxSourceKind,
                    callsite.RdxSourceEncoding,
                    callsite.RdxSourceOperandInfo,
                    callsite.RdxSourceDisplacement,
                    callsite.RdxSourceValue
                },
                {
                    callsite.R8SourceRva,
                    callsite.R8SourceKind,
                    callsite.R8SourceEncoding,
                    callsite.R8SourceOperandInfo,
                    callsite.R8SourceDisplacement,
                    callsite.R8SourceValue
                },
                {
                    callsite.R9SourceRva,
                    callsite.R9SourceKind,
                    callsite.R9SourceEncoding,
                    callsite.R9SourceOperandInfo,
                    callsite.R9SourceDisplacement,
                    callsite.R9SourceValue
                }
            }};
            for (std::size_t argumentIndex = 0;
                 argumentIndex < sources.size();
                 ++argumentIndex)
            {
                const std::size_t flatIndex = index * 3 + argumentIndex;
                g_virtualSlotCallsiteArgumentSourceRvas[flatIndex].store(
                    sources[argumentIndex][0],
                    std::memory_order_release);
                g_virtualSlotCallsiteArgumentSourceKinds[flatIndex].store(
                    sources[argumentIndex][1],
                    std::memory_order_release);
                g_virtualSlotCallsiteArgumentSourceEncodings[flatIndex].store(
                    sources[argumentIndex][2],
                    std::memory_order_release);
                g_virtualSlotCallsiteArgumentSourceOperandInfos[flatIndex].store(
                    sources[argumentIndex][3],
                    std::memory_order_release);
                g_virtualSlotCallsiteArgumentSourceDisplacements[flatIndex].store(
                    sources[argumentIndex][4],
                    std::memory_order_release);
                g_virtualSlotCallsiteArgumentSourceValues[flatIndex].store(
                    sources[argumentIndex][5],
                    std::memory_order_release);
            }
        }
        g_rttiEventTypeCandidateCount.store(
            located.Diagnostics.RttiEventTypeCandidateCount,
            std::memory_order_release);
        g_rttiEventTypeDiagnosticCount.store(
            located.Diagnostics.RttiEventTypeDiagnosticCount,
            std::memory_order_release);
        for (std::size_t index = 0;
             index < EnhancedRttiEventTypeDiagnosticCapacity;
             ++index)
        {
            const auto& type = located.Diagnostics.RttiEventTypes[index];
            g_rttiEventTypeNameRvas[index].store(
                type.TypeNameRva,
                std::memory_order_release);
            g_rttiEventTypeTypeDescriptorRvas[index].store(
                type.TypeDescriptorRva,
                std::memory_order_release);
            g_rttiEventTypeCompleteObjectLocatorRvas[index].store(
                type.CompleteObjectLocatorRva,
                std::memory_order_release);
            g_rttiEventTypeVftableRvas[index].store(
                type.VftableRva,
                std::memory_order_release);
            g_rttiEventTypeValues[index].store(
                type.EventTypeValue,
                std::memory_order_release);
            g_rttiEventTypeSlot30Rvas[index].store(
                type.Slot30TargetRva,
                std::memory_order_release);
            g_rttiEventTypeSlot48Rvas[index].store(
                type.Slot48TargetRva,
                std::memory_order_release);
            g_rttiEventTypeSlot50Rvas[index].store(
                type.Slot50TargetRva,
                std::memory_order_release);
            g_rttiEventTypeSlot60Rvas[index].store(
                type.Slot60TargetRva,
                std::memory_order_release);
            g_rttiEventTypeSlot68Rvas[index].store(
                type.Slot68TargetRva,
                std::memory_order_release);
            g_rttiEventTypeSlotB0Rvas[index].store(
                type.SlotB0TargetRva,
                std::memory_order_release);
            g_rttiEventTypeSlotF8Rvas[index].store(
                type.SlotF8TargetRva,
                std::memory_order_release);
        }
        if (located.State != Status::Ready)
        {
            PrepareReadOnlyProbeDiagnostics(located);
            Status initializing = Status::Initializing;
            if (!g_status.compare_exchange_strong(initializing, located.State, std::memory_order_acq_rel))
                return initializing;
            return located.State;
        }

        if (stopRequested()) return Status::Stopping;
        const auto rejectFocusedInstallation = [&located]() noexcept
        {
            Configuration::ReportHookNotFound();
            located.State = Status::HookNotFound;
            located.Diagnostics.Failure = LocatorFailure::TargetInvalid;
            if (Configuration::LogEnabled()) WriteLocatorSnapshot(located);
            g_locatorFailure.store(LocatorFailure::TargetInvalid, std::memory_order_release);
            auto initializing = Status::Initializing;
            if (!g_status.compare_exchange_strong(initializing, Status::HookNotFound, std::memory_order_acq_rel))
                return initializing;
            return Status::HookNotFound;
        };
        const auto recheckFocusedDependencies = [&](const char* phase) noexcept
        {
            if (!located.Diagnostics.FocusedAdmitted) return true;
            const auto mask = RecheckFocusedLeafDependencies(located.Diagnostics);
            if (!mask) return true;
            AppendDynamicProbeControlEvent(phase, mask);
            for (std::size_t i = 0; i < located.Diagnostics.FocusedDependencies.size(); ++i)
                if (mask & (1u << i))
                    AppendDynamicProbeControlEvent("focused-leaf-recheck-reason",
                        (static_cast<std::uint32_t>(i) << 16u) |
                        std::to_underlying(located.Diagnostics.FocusedDependencies[i].RecheckFailure));
            return false;
        };
        if (located.Diagnostics.FocusedAdmitted)
        {
            if (!recheckFocusedDependencies("focused-leaf-precreate-failed")) return rejectFocusedInstallation();
            const auto base = reinterpret_cast<std::uintptr_t>(GetModuleHandleW(nullptr));
            const std::array required{located.Targets.Functions[0], located.Targets.Functions[1],
                located.Targets.Functions[2], located.Targets.DamageFunction};
            for (std::size_t i = 0; i < required.size(); ++i)
            {
                std::array<std::uint8_t, 16> code{};
                if (!ReadDynamicProbeCodeBytes(reinterpret_cast<std::uintptr_t>(required[i]), base, code) ||
                    code != located.Diagnostics.FocusedTargetPrefixes[i])
                {
                    AppendDynamicProbeControlEvent("focused-prefix-recheck-failed", static_cast<std::uint32_t>(i));
                    return rejectFocusedInstallation();
                }
            }
        }
        if (located.Targets.Edition == GameEdition::Enhanced)
            g_enhancedCaptureImageBase.store(reinterpret_cast<std::uintptr_t>(GetModuleHandleW(nullptr)),
                std::memory_order_release);
        g_targets = located.Targets.Functions;
        g_damageTarget = located.Targets.DamageFunction;
        g_damageProcessTarget = located.Targets.DamageProcessFunction;

        if (stopRequested()) return Status::Stopping;
        const auto initialized = MH_Initialize();
        AppendDynamicProbeControlEvent("minhook-initialize", static_cast<std::uint32_t>(initialized));
        if (initialized != MH_OK)
        {
            g_status.store(Status::HookInstallationFailed, std::memory_order_release);
            return Status::HookInstallationFailed;
        }
        g_ownsMinHook = true;
        const auto fail = [](const char* phase, MH_STATUS status) noexcept
        {
            g_status.store(Status::HookInstallationFailed, std::memory_order_release);
            AppendDynamicProbeControlEvent(phase, static_cast<std::uint32_t>(status));
            if (!g_hookPublicationAttempted) RollbackBeforePublication();
            else AppendDynamicProbeControlEvent("publication-failed-trampolines-retained-pass-through", 0);
            return Status::HookInstallationFailed;
        };
        for (std::size_t index = 0; index < g_targets.size(); ++index)
        {
            const auto status = CreateOwnedHook(g_targets[index], Hooks[index], g_originals[index]);
            if (status != MH_OK) return fail("receiver-create-failed", status);
        }
        const auto damage = CreateOwnedHook(g_damageTarget, &HookDamage, g_originalDamage);
        if (damage != MH_OK) return fail("damage-create-failed", damage);
        if (!QueueEnableRequired()) return fail("queue-enable-failed", MH_UNKNOWN);
        if (stopRequested())
        {
            RollbackBeforePublication();
            return Status::Stopping;
        }
        if (!ValidateCompatibilityRound(located, false) ||
            !recheckFocusedDependencies("focused-leaf-prepublish-failed"))
        {
            g_compatibilityStatus.store(Status::HookNotFound, std::memory_order_release);
            RollbackBeforePublication();
            return rejectFocusedInstallation();
        }
        if (stopRequested())
        {
            RollbackBeforePublication();
            return Status::Stopping;
        }
        g_hookPublicationAttempted = true;
        const auto enabled = MH_ApplyQueued();
        if (enabled != MH_OK) return fail("apply-queued-failed", enabled);

        if (!stopRequested()) InstallOptionalDamageProcessHook();

        Status initializing = Status::Initializing;
        if (stopRequested() ||
            !g_status.compare_exchange_strong(initializing, Status::Ready, std::memory_order_acq_rel))
            return Status::Stopping;
        InstallGunTaskEvent(located.Targets.GunTaskSlot);
        if (located.UsedFallback) Configuration::ReportFallbackReady();
        AppendDynamicProbeControlEvent("production-hooks-ready");
        g_productionNextSnapshotTick = GetTickCount64() + 2000u;
        AppendProductionSnapshot();
        return Status::Ready;
    }

    void RequestEventHookShutdown() noexcept
    {
        g_stopRequested.store(true, std::memory_order_release);
    }

    void ReleaseCompatibilitySnapshot() noexcept
    {
        delete g_compatibilityResult.exchange(nullptr, std::memory_order_acq_rel);
    }

    void ShutdownEventHooks() noexcept
    {
        RequestEventHookShutdown();
        if (g_shutdownFinalized.test_and_set(std::memory_order_acq_rel)) return;
        g_status.store(Status::Stopping, std::memory_order_release);
        RemoveGunTaskEvent();
        AppendDynamicProbeControlEvent("shutdown-capture-stopped", 0);
        g_optionalDamageEnabled.store(false, std::memory_order_release);
        AppendProductionSnapshot();
        g_status.store(Status::Stopped, std::memory_order_release);
        AppendDynamicProbeControlEvent(g_hookPublicationAttempted
            ? "shutdown-logical-stop-trampolines-retained"
            : "shutdown-logical-stop-no-published-hooks", 0);
    }

    void ResetEventDiagnosticsCapture() noexcept
    {
        g_enhancedVtableSurveySamples.fill({});
        g_enhancedVtableSurveyGroups.fill({});
        g_enhancedVtableLayoutSurveys.fill({});
        g_enhancedVtableSurveyShown = 0;
        g_enhancedVtableSurveyGroupCount = 0;
        g_enhancedVtableSurveyUntrackedGroups = 0;
        g_enhancedVtableSurveyImageBase = 0;
        g_enhancedVtableSurveyDataBase = 0;
        g_enhancedVtableSurveyImageSize = 0;
        g_enhancedVtableSurveyDataSize = 0;
        g_enhancedVtableSurveyCursor = 0;
        g_enhancedVtableSurveyMatches = 0;
        g_enhancedVtableSurveyReadFailures = 0;
        g_enhancedVtableSurveyState = 0;
    }

    std::uint32_t AdvanceEventDiagnostics() noexcept
    {
        if (g_stopRequested.load(std::memory_order_acquire) || !Configuration::LogEnabled()) return 0;
        if (GetStatus() != Status::HookNotFound) return 1;
        if (g_gameEdition.load(std::memory_order_acquire) == GameEdition::Legacy)
            {
            const auto hidden = RecoverHiddenLayout();
            if (hidden == HiddenLayoutResult::None) return 3;
            Configuration::RecordHiddenEvidence("HiddenEvidenceContext;Edition=Legacy;GameBuild=%u",
                g_gameBuild.load(std::memory_order_acquire));
            return hidden == HiddenLayoutResult::Saved ? 4 : 2;
        }
        if (g_gameEdition.load(std::memory_order_acquire) != GameEdition::Enhanced) return 3;
        AdvanceEnhancedVtableSurvey();
        if (g_enhancedVtableSurveyState < 2u) return 1;
        const auto hidden = RecoverHiddenLayout();
        if (g_enhancedVtableSurveyState != 2u && hidden == HiddenLayoutResult::None) return 3;
        bool found = hidden != HiddenLayoutResult::None;
        for (std::size_t i = 0; g_enhancedVtableSurveyState == 2u && i < g_enhancedVtableSurveyGroupCount; ++i)
        {
            const auto& group = g_enhancedVtableSurveyGroups[i];
            if (group.Count >= 3 && group.FirstVtableRva != group.LastVtableRva &&
                group.MinType != group.MaxType && group.ArgumentsGetterRva != 0 &&
                group.TaskEnumCollisions == 0 && group.ArgumentsShape == 1)
            {
                Configuration::RecordHiddenEvidence(
                    "EnhancedHiddenVtableGroup;ArgumentsGetterRva=0x%X;Count=%u;FirstVtableRva=0x%X;LastVtableRva=0x%X;MinType=%u;MaxType=%u;ArgumentsShape=%u;HookAdmission=no",
                    group.ArgumentsGetterRva, group.Count, group.FirstVtableRva, group.LastVtableRva,
                    group.MinType, group.MaxType, group.ArgumentsShape);
                found = true;
            }
        }
        std::array<std::uint32_t, 3> receivers{};
        std::uint32_t receiverEvidence = 0;
        for (std::size_t role = 0; role < receivers.size(); ++role)
        {
            const auto rva = g_focusedCandidateRvas[role].load(std::memory_order_acquire);
            if (!rva || g_focusedMatchCounts[role].load(std::memory_order_acquire) != 1) continue;
            const auto count = g_enhancedCandidateDiagnosticCount.load(std::memory_order_acquire);
            for (std::size_t i = 0; i < (std::min)(static_cast<std::size_t>(count), g_enhancedCandidateRvas.size()); ++i)
                if (g_enhancedCandidateRvas[i].load(std::memory_order_acquire) == rva &&
                    (g_enhancedCandidateRelations[i].load(std::memory_order_acquire) & 0x200u))
                {
                    receivers[role] = rva;
                    ++receiverEvidence;
                    break;
                }
        }
        if (receiverEvidence >= 2)
        {
            for (std::size_t role = 0; role < receivers.size(); ++role)
                if (receivers[role]) Configuration::RecordHiddenEvidence(
                    "EnhancedHiddenReceiver;Role=%zu;EntryRva=0x%X;RelationMask=0x200;HookAdmission=no",
                    role, receivers[role]);
            found = true;
        }
        if (found)
            Configuration::RecordHiddenEvidence("HiddenEvidenceContext;Edition=Enhanced;GameBuild=%u",
                g_gameBuild.load(std::memory_order_acquire));
        return hidden == HiddenLayoutResult::Saved ? 4u : found ? 2u : 3u;
    }

    bool IsDynamicProbeArmed() noexcept
    {
        return false;
    }

    bool IsDynamicProbeActive() noexcept
    {
        return false;
    }

    std::uint32_t GetDynamicProbeSiteCount() noexcept
    {
        return 0;
    }

    std::uint32_t GetDynamicProbeVirtualSiteCount() noexcept
    {
        return 0;
    }

    std::uint32_t GetDynamicProbeWalkerSiteCount() noexcept
    {
        return 0;
    }

    std::uint32_t GetDynamicProbeSessionCount() noexcept
    {
        return 0;
    }

    std::uint64_t GetDynamicProbeHitCount() noexcept
    {
        return 0;
    }

    Status GetStatus() noexcept
    {
        const auto state = g_status.load(std::memory_order_acquire);
        if ((g_stopRequested.load(std::memory_order_acquire) ||
            (state == Status::Ready && !Configuration::HostAvailable())) && state != Status::Stopped)
            return Status::Stopping;
        return state;
    }

    GameEdition GetGameEdition() noexcept
    {
        return g_gameEdition.load(std::memory_order_acquire);
    }

    std::uint32_t GetGameBuild() noexcept
    {
        return g_gameBuild.load(std::memory_order_acquire);
    }

    LocatorFailure GetLocatorFailure() noexcept
    {
        return g_locatorFailure.load(std::memory_order_acquire);
    }

    std::uint32_t GetFocusedLocatorEvidence(std::uint32_t role, std::uint32_t field) noexcept
    {
        if (role >= g_focusedMatchCounts.size()) return 0;
        if (field == 0) return g_focusedMatchCounts[role].load(std::memory_order_acquire);
        if (field == 1) return g_focusedCandidateRvas[role].load(std::memory_order_acquire);
        return 0;
    }

    std::uint32_t GetPedMatchCount() noexcept
    {
        return g_pedMatchCount.load(std::memory_order_acquire);
    }

    std::uint32_t GetGlobalMatchCount() noexcept
    {
        return g_globalMatchCount.load(std::memory_order_acquire);
    }

    std::uint32_t GetDamageMatchCount() noexcept
    {
        return g_damageMatchCount.load(std::memory_order_acquire);
    }

    std::uint32_t GetCEventCountAnchorCount() noexcept
    {
        return g_cEventCountAnchorCount.load(std::memory_order_acquire);
    }

    std::uint32_t GetCEventStackAnchorCount() noexcept
    {
        return g_cEventStackAnchorCount.load(std::memory_order_acquire);
    }

    std::uint32_t GetEventTypeAnchorCount() noexcept
    {
        return g_eventTypeAnchorCount.load(std::memory_order_acquire);
    }

    std::uint32_t GetCEventCountOffset() noexcept
    {
        return g_cEventCountOffset.load(std::memory_order_acquire);
    }

    std::uint32_t GetCEventStackOffset() noexcept
    {
        return g_cEventStackOffset.load(std::memory_order_acquire);
    }

    std::uint32_t GetEventTypeVFuncOffset() noexcept
    {
        return g_eventTypeVFuncOffset.load(std::memory_order_acquire);
    }

    std::uint32_t GetCEventStackFunctionMatchCount() noexcept
    {
        return g_cEventStackFunctionMatchCount.load(std::memory_order_acquire);
    }

    std::uint32_t GetCEventStackAnchorRva() noexcept
    {
        return g_cEventStackAnchorRva.load(std::memory_order_acquire);
    }

    std::uint32_t GetCEventCountFunctionRva() noexcept
    {
        return g_cEventCountFunctionRva.load(std::memory_order_acquire);
    }

    std::uint32_t GetCEventCountFunctionSize() noexcept
    {
        return g_cEventCountFunctionSize.load(std::memory_order_acquire);
    }

    std::uint32_t GetEventTypeFunctionRva() noexcept
    {
        return g_eventTypeFunctionRva.load(std::memory_order_acquire);
    }

    std::uint32_t GetEventTypeFunctionSize() noexcept
    {
        return g_eventTypeFunctionSize.load(std::memory_order_acquire);
    }

    std::uint32_t GetEventWalkerCandidateCount() noexcept
    {
        return g_eventWalkerCandidateCount.load(std::memory_order_acquire);
    }

    std::uint32_t GetEventWalkerCandidateRva() noexcept
    {
        return g_eventWalkerCandidateRva.load(std::memory_order_acquire);
    }

    std::uint32_t GetEventWalkerCandidateSize() noexcept
    {
        return g_eventWalkerCandidateSize.load(std::memory_order_acquire);
    }

    std::uint32_t GetTypedEventWalkerCandidateCount() noexcept
    {
        return g_typedEventWalkerCandidateCount.load(std::memory_order_acquire);
    }

    std::uint32_t GetTypedEventWalkerCandidateRva() noexcept
    {
        return g_typedEventWalkerCandidateRva.load(std::memory_order_acquire);
    }

    std::uint32_t GetTypedEventWalkerCandidateSize() noexcept
    {
        return g_typedEventWalkerCandidateSize.load(std::memory_order_acquire);
    }

    std::uint32_t GetDirectCountCallerCount() noexcept
    {
        return g_directCountCallerCount.load(std::memory_order_acquire);
    }

    std::uint32_t GetDirectEventTypeCallerCount() noexcept
    {
        return g_directEventTypeCallerCount.load(std::memory_order_acquire);
    }

    std::uint32_t GetRelatedEventWalkerCandidateCount() noexcept
    {
        return g_relatedEventWalkerCandidateCount.load(std::memory_order_acquire);
    }

    std::uint32_t GetGuardFlags() noexcept
    {
        return g_guardFlags.load(std::memory_order_acquire);
    }

    std::uint32_t GetGuardCFFunctionCount() noexcept
    {
        return g_guardCFFunctionCount.load(std::memory_order_acquire);
    }

    std::uint32_t GetGuardLongJumpTargetCount() noexcept
    {
        return g_guardLongJumpTargetCount.load(std::memory_order_acquire);
    }

    std::uint32_t GetGuardAddressTakenIatCount() noexcept
    {
        return g_guardAddressTakenIatCount.load(std::memory_order_acquire);
    }

    std::uint32_t GetEnhancedCandidateDiagnosticCount() noexcept
    {
        return g_enhancedCandidateDiagnosticCount.load(std::memory_order_acquire);
    }

    std::uint32_t GetEnhancedCandidateRva(std::uint32_t index) noexcept
    {
        return index < g_enhancedCandidateRvas.size()
            ? g_enhancedCandidateRvas[index].load(std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetEnhancedCandidateSize(std::uint32_t index) noexcept
    {
        return index < g_enhancedCandidateSizes.size()
            ? g_enhancedCandidateSizes[index].load(std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetEnhancedCandidateRelations(std::uint32_t index) noexcept
    {
        return index < g_enhancedCandidateRelations.size()
            ? g_enhancedCandidateRelations[index].load(std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetProducerCandidateCount() noexcept
    {
        return g_producerCandidateCount.load(std::memory_order_acquire);
    }

    std::uint32_t GetProducerDiagnosticCount() noexcept
    {
        return g_producerDiagnosticCount.load(std::memory_order_acquire);
    }

    std::uint32_t GetProducerRva(std::uint32_t index) noexcept
    {
        return index < g_producerRvas.size()
            ? g_producerRvas[index].load(std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetProducerSize(std::uint32_t index) noexcept
    {
        return index < g_producerSizes.size()
            ? g_producerSizes[index].load(std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetProducerRelations(std::uint32_t index) noexcept
    {
        return index < g_producerRelations.size()
            ? g_producerRelations[index].load(std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetDispatchCallsiteCandidateCount() noexcept
    {
        return g_dispatchCallsiteCandidateCount.load(std::memory_order_acquire);
    }

    std::uint32_t GetDispatchCallsiteDiagnosticCount() noexcept
    {
        return g_dispatchCallsiteDiagnosticCount.load(std::memory_order_acquire);
    }

    std::uint32_t GetDispatchCallsiteWalkerRva(std::uint32_t index) noexcept
    {
        return index < g_dispatchCallsiteWalkerRvas.size()
            ? g_dispatchCallsiteWalkerRvas[index].load(std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetDispatchCallsiteRva(std::uint32_t index) noexcept
    {
        return index < g_dispatchCallsiteRvas.size()
            ? g_dispatchCallsiteRvas[index].load(std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetDispatchCallsiteCalleeRva(std::uint32_t index) noexcept
    {
        return index < g_dispatchCallsiteCalleeRvas.size()
            ? g_dispatchCallsiteCalleeRvas[index].load(std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetDispatchCallsiteRelations(std::uint32_t index) noexcept
    {
        return index < g_dispatchCallsiteRelations.size()
            ? g_dispatchCallsiteRelations[index].load(std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetDispatchCalleeCandidateCount() noexcept
    {
        return g_dispatchCalleeCandidateCount.load(std::memory_order_acquire);
    }

    std::uint32_t GetDispatchCalleeDiagnosticCount() noexcept
    {
        return g_dispatchCalleeDiagnosticCount.load(std::memory_order_acquire);
    }

    std::uint32_t GetDispatchCalleeRva(std::uint32_t index) noexcept
    {
        return index < g_dispatchCalleeRvas.size()
            ? g_dispatchCalleeRvas[index].load(std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetDispatchCalleeSize(std::uint32_t index) noexcept
    {
        return index < g_dispatchCalleeSizes.size()
            ? g_dispatchCalleeSizes[index].load(std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetDispatchCalleeRelations(std::uint32_t index) noexcept
    {
        return index < g_dispatchCalleeRelations.size()
            ? g_dispatchCalleeRelations[index].load(std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetDispatchCalleeCallsiteCount(std::uint32_t index) noexcept
    {
        return index < g_dispatchCalleeCallsiteCounts.size()
            ? g_dispatchCalleeCallsiteCounts[index].load(std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetDispatchCalleeWalkerCount(std::uint32_t index) noexcept
    {
        return index < g_dispatchCalleeWalkerCounts.size()
            ? g_dispatchCalleeWalkerCounts[index].load(std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetDispatchForwardCallsiteCandidateCount() noexcept
    {
        return g_dispatchForwardCallsiteCandidateCount.load(
            std::memory_order_acquire);
    }

    std::uint32_t GetDispatchForwardCallsiteDiagnosticCount() noexcept
    {
        return g_dispatchForwardCallsiteDiagnosticCount.load(
            std::memory_order_acquire);
    }

    std::uint32_t GetDispatchForwardCallsiteParentRva(
        std::uint32_t index) noexcept
    {
        return index < g_dispatchForwardCallsiteParentRvas.size()
            ? g_dispatchForwardCallsiteParentRvas[index].load(
                std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetDispatchForwardCallsiteRva(
        std::uint32_t index) noexcept
    {
        return index < g_dispatchForwardCallsiteRvas.size()
            ? g_dispatchForwardCallsiteRvas[index].load(
                std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetDispatchForwardCallsiteCalleeRva(
        std::uint32_t index) noexcept
    {
        return index < g_dispatchForwardCallsiteCalleeRvas.size()
            ? g_dispatchForwardCallsiteCalleeRvas[index].load(
                std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetDispatchForwardCallsiteEventArgumentMask(
        std::uint32_t index) noexcept
    {
        return index < g_dispatchForwardCallsiteEventArgumentMasks.size()
            ? g_dispatchForwardCallsiteEventArgumentMasks[index].load(
                std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetDispatchForwardCallsiteGroupArgumentMask(
        std::uint32_t index) noexcept
    {
        return index < g_dispatchForwardCallsiteGroupArgumentMasks.size()
            ? g_dispatchForwardCallsiteGroupArgumentMasks[index].load(
                std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetDispatchForwardCalleeCandidateCount() noexcept
    {
        return g_dispatchForwardCalleeCandidateCount.load(
            std::memory_order_acquire);
    }

    std::uint32_t GetDispatchForwardCalleeDiagnosticCount() noexcept
    {
        return g_dispatchForwardCalleeDiagnosticCount.load(
            std::memory_order_acquire);
    }

    std::uint32_t GetDispatchForwardCalleeRva(
        std::uint32_t index) noexcept
    {
        return index < g_dispatchForwardCalleeRvas.size()
            ? g_dispatchForwardCalleeRvas[index].load(
                std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetDispatchForwardCalleeSize(
        std::uint32_t index) noexcept
    {
        return index < g_dispatchForwardCalleeSizes.size()
            ? g_dispatchForwardCalleeSizes[index].load(
                std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetDispatchForwardCalleeRelations(
        std::uint32_t index) noexcept
    {
        return index < g_dispatchForwardCalleeRelations.size()
            ? g_dispatchForwardCalleeRelations[index].load(
                std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetDispatchForwardCalleeCallsiteCount(
        std::uint32_t index) noexcept
    {
        return index < g_dispatchForwardCalleeCallsiteCounts.size()
            ? g_dispatchForwardCalleeCallsiteCounts[index].load(
                std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetDispatchForwardCalleeParentCount(
        std::uint32_t index) noexcept
    {
        return index < g_dispatchForwardCalleeParentCounts.size()
            ? g_dispatchForwardCalleeParentCounts[index].load(
                std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetDispatchForwardCalleeEventArgumentMask(
        std::uint32_t index) noexcept
    {
        return index < g_dispatchForwardCalleeEventArgumentMasks.size()
            ? g_dispatchForwardCalleeEventArgumentMasks[index].load(
                std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetDispatchForwardCalleeGroupArgumentMask(
        std::uint32_t index) noexcept
    {
        return index < g_dispatchForwardCalleeGroupArgumentMasks.size()
            ? g_dispatchForwardCalleeGroupArgumentMasks[index].load(
                std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetEventConsumerCallsiteCandidateCount() noexcept
    {
        return g_eventConsumerCallsiteCandidateCount.load(
            std::memory_order_acquire);
    }

    std::uint32_t GetEventConsumerCallsiteDiagnosticCount() noexcept
    {
        return g_eventConsumerCallsiteDiagnosticCount.load(
            std::memory_order_acquire);
    }

    std::uint32_t GetEventConsumerCallsiteWalkerRva(
        std::uint32_t index) noexcept
    {
        return index < g_eventConsumerCallsiteWalkerRvas.size()
            ? g_eventConsumerCallsiteWalkerRvas[index].load(
                std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetEventConsumerCallsiteRva(
        std::uint32_t index) noexcept
    {
        return index < g_eventConsumerCallsiteRvas.size()
            ? g_eventConsumerCallsiteRvas[index].load(
                std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetEventConsumerCallsiteCalleeRva(
        std::uint32_t index) noexcept
    {
        return index < g_eventConsumerCallsiteCalleeRvas.size()
            ? g_eventConsumerCallsiteCalleeRvas[index].load(
                std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetEventConsumerCallsiteEventArgumentMask(
        std::uint32_t index) noexcept
    {
        return index < g_eventConsumerCallsiteEventArgumentMasks.size()
            ? g_eventConsumerCallsiteEventArgumentMasks[index].load(
                std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetEventConsumerCallsiteRelations(
        std::uint32_t index) noexcept
    {
        return index < g_eventConsumerCallsiteRelations.size()
            ? g_eventConsumerCallsiteRelations[index].load(
                std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetEventConsumerCallsiteInstructionLength(std::uint32_t index) noexcept
    {
        return index < g_eventConsumerCallsiteInstructionLengths.size()
            ? g_eventConsumerCallsiteInstructionLengths[index].load(std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetEventConsumerCallsiteEncoding(std::uint32_t index, std::uint32_t word) noexcept
    {
        return index < g_eventConsumerCallsiteEncodings.size() && word < 4
            ? g_eventConsumerCallsiteEncodings[index][word].load(std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetEventConsumerCallsiteOperandInfo(std::uint32_t index) noexcept
    {
        return index < g_eventConsumerCallsiteOperandInfos.size()
            ? g_eventConsumerCallsiteOperandInfos[index].load(std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetEventConsumerCallsiteDisplacement(std::uint32_t index) noexcept
    {
        return index < g_eventConsumerCallsiteDisplacements.size()
            ? g_eventConsumerCallsiteDisplacements[index].load(std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetEventConsumerCandidateCount() noexcept
    {
        return g_eventConsumerCandidateCount.load(std::memory_order_acquire);
    }

    std::uint32_t GetEventConsumerDiagnosticCount() noexcept
    {
        return g_eventConsumerDiagnosticCount.load(std::memory_order_acquire);
    }

    std::uint32_t GetEventConsumerRva(std::uint32_t index) noexcept
    {
        return index < g_eventConsumerRvas.size()
            ? g_eventConsumerRvas[index].load(std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetEventConsumerSize(std::uint32_t index) noexcept
    {
        return index < g_eventConsumerSizes.size()
            ? g_eventConsumerSizes[index].load(std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetEventConsumerRelations(std::uint32_t index) noexcept
    {
        return index < g_eventConsumerRelations.size()
            ? g_eventConsumerRelations[index].load(std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetEventConsumerArgumentMask(std::uint32_t index) noexcept
    {
        return index < g_eventConsumerArgumentMasks.size()
            ? g_eventConsumerArgumentMasks[index].load(
                std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetEventConsumerFirstUseRva(std::uint32_t index) noexcept
    {
        return index < g_eventConsumerFirstUseRvas.size()
            ? g_eventConsumerFirstUseRvas[index].load(
                std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetEventConsumerFirstClobberRva(
        std::uint32_t index) noexcept
    {
        return index < g_eventConsumerFirstClobberRvas.size()
            ? g_eventConsumerFirstClobberRvas[index].load(
                std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetEventConsumerCallsiteCount(std::uint32_t index) noexcept
    {
        return index < g_eventConsumerCallsiteCounts.size()
            ? g_eventConsumerCallsiteCounts[index].load(
                std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetEventConsumerWalkerCount(std::uint32_t index) noexcept
    {
        return index < g_eventConsumerWalkerCounts.size()
            ? g_eventConsumerWalkerCounts[index].load(
                std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetEventConsumerReadCount(std::uint32_t index) noexcept
    {
        return index < g_eventConsumerReadCounts.size()
            ? g_eventConsumerReadCounts[index].load(
                std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetEventConsumerMemoryStoreCount(
        std::uint32_t index) noexcept
    {
        return index < g_eventConsumerMemoryStoreCounts.size()
            ? g_eventConsumerMemoryStoreCounts[index].load(
                std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetEventConsumerCompareCount(std::uint32_t index) noexcept
    {
        return index < g_eventConsumerCompareCounts.size()
            ? g_eventConsumerCompareCounts[index].load(
                std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetEventConsumerVtableLoadCount(
        std::uint32_t index) noexcept
    {
        return index < g_eventConsumerVtableLoadCounts.size()
            ? g_eventConsumerVtableLoadCounts[index].load(
                std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetEventConsumerForwardCount(std::uint32_t index) noexcept
    {
        return index < g_eventConsumerForwardCounts.size()
            ? g_eventConsumerForwardCounts[index].load(
                std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetEventConsumerTailForwardCount(
        std::uint32_t index) noexcept
    {
        return index < g_eventConsumerTailForwardCounts.size()
            ? g_eventConsumerTailForwardCounts[index].load(
                std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetEventConsumerTailInstructionRva(std::uint32_t index) noexcept
    {
        return index < g_eventConsumerTailInstructionRvas.size() ? g_eventConsumerTailInstructionRvas[index].load(std::memory_order_acquire) : 0;
    }

    std::uint32_t GetEventConsumerTailInstructionLength(std::uint32_t index) noexcept
    {
        return index < g_eventConsumerTailInstructionLengths.size() ? g_eventConsumerTailInstructionLengths[index].load(std::memory_order_acquire) : 0;
    }

    std::uint32_t GetEventConsumerTailEncoding(std::uint32_t index, std::uint32_t word) noexcept
    {
        return index < g_eventConsumerTailEncodings.size() && word < 4 ? g_eventConsumerTailEncodings[index][word].load(std::memory_order_acquire) : 0;
    }

    std::uint32_t GetEventConsumerTailOperandInfo(std::uint32_t index) noexcept
    {
        return index < g_eventConsumerTailOperandInfos.size() ? g_eventConsumerTailOperandInfos[index].load(std::memory_order_acquire) : 0;
    }

    std::uint32_t GetEventConsumerTailDisplacement(std::uint32_t index) noexcept
    {
        return index < g_eventConsumerTailDisplacements.size() ? g_eventConsumerTailDisplacements[index].load(std::memory_order_acquire) : 0;
    }

    std::uint32_t GetEventConsumerTailBaseRegister(std::uint32_t index) noexcept
    {
        return index < g_eventConsumerTailBaseRegisters.size() ? g_eventConsumerTailBaseRegisters[index].load(std::memory_order_acquire) : 0xFFFFFFFFu;
    }

    std::uint32_t GetEventConsumerTailIndexRegister(std::uint32_t index) noexcept
    {
        return index < g_eventConsumerTailIndexRegisters.size() ? g_eventConsumerTailIndexRegisters[index].load(std::memory_order_acquire) : 0xFFFFFFFFu;
    }

    std::uint32_t GetEventConsumerTailScale(std::uint32_t index) noexcept
    {
        return index < g_eventConsumerTailScales.size() ? g_eventConsumerTailScales[index].load(std::memory_order_acquire) : 0;
    }

    std::uint32_t GetEventConsumerTailImageSize(std::uint32_t index) noexcept
    {
        return index < g_eventConsumerTailImageSizes.size() ? g_eventConsumerTailImageSizes[index].load(std::memory_order_acquire) : 0;
    }

    std::uint32_t GetEventConsumerTailSlotRva(std::uint32_t index) noexcept
    {
        return index < g_eventConsumerTailSlotRvas.size() ? g_eventConsumerTailSlotRvas[index].load(std::memory_order_acquire) : 0xFFFFFFFFu;
    }

    std::uint64_t GetEventConsumerTailSlotAddress(std::uint32_t index) noexcept
    {
        return index < g_eventConsumerTailSlotAddresses.size() ? g_eventConsumerTailSlotAddresses[index].load(std::memory_order_acquire) : 0;
    }

    std::uint32_t GetEventConsumerTailSlotProtection(std::uint32_t index) noexcept
    {
        return index < g_eventConsumerTailSlotProtections.size() ? g_eventConsumerTailSlotProtections[index].load(std::memory_order_acquire) : 0;
    }

    std::uint32_t GetEventConsumerTailSlotFlags(std::uint32_t index) noexcept
    {
        return index < g_eventConsumerTailSlotFlags.size() ? g_eventConsumerTailSlotFlags[index].load(std::memory_order_acquire) : 0;
    }

    std::uint64_t GetEventConsumerTailTargetAddress(std::uint32_t index) noexcept
    {
        return index < g_eventConsumerTailTargetAddresses.size() ? g_eventConsumerTailTargetAddresses[index].load(std::memory_order_acquire) : 0;
    }

    std::uint32_t GetEventConsumerTailTargetProtection(std::uint32_t index) noexcept
    {
        return index < g_eventConsumerTailTargetProtections.size() ? g_eventConsumerTailTargetProtections[index].load(std::memory_order_acquire) : 0;
    }

    std::uint32_t GetEventConsumerTailTargetFlags(std::uint32_t index) noexcept
    {
        return index < g_eventConsumerTailTargetFlags.size() ? g_eventConsumerTailTargetFlags[index].load(std::memory_order_acquire) : 0;
    }

    std::uint64_t GetEventConsumerTailTargetModuleBase(std::uint32_t index) noexcept
    {
        return index < g_eventConsumerTailTargetModuleBases.size() ? g_eventConsumerTailTargetModuleBases[index].load(std::memory_order_acquire) : 0;
    }

    std::uint32_t GetEventConsumerTailTargetModuleSize(std::uint32_t index) noexcept
    {
        return index < g_eventConsumerTailTargetModuleSizes.size() ? g_eventConsumerTailTargetModuleSizes[index].load(std::memory_order_acquire) : 0;
    }

    std::uint32_t GetEventConsumerTailTargetModuleRva(std::uint32_t index) noexcept
    {
        return index < g_eventConsumerTailTargetModuleRvas.size() ? g_eventConsumerTailTargetModuleRvas[index].load(std::memory_order_acquire) : 0;
    }

    std::uint32_t GetVirtualSlotCandidateCount() noexcept
    {
        return g_virtualSlotCandidateCount.load(std::memory_order_acquire);
    }

    std::uint32_t GetVirtualSlotDiagnosticCount() noexcept
    {
        return g_virtualSlotDiagnosticCount.load(std::memory_order_acquire);
    }

    std::uint32_t GetVirtualSlotOffset(std::uint32_t index) noexcept
    {
        return index < g_virtualSlotOffsets.size()
            ? g_virtualSlotOffsets[index].load(std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetVirtualSlotRelations(std::uint32_t index) noexcept
    {
        return index < g_virtualSlotRelations.size()
            ? g_virtualSlotRelations[index].load(std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetVirtualSlotCallsiteCount(std::uint32_t index) noexcept
    {
        return index < g_virtualSlotCallsiteCounts.size()
            ? g_virtualSlotCallsiteCounts[index].load(std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetVirtualSlotWalkerCount(std::uint32_t index) noexcept
    {
        return index < g_virtualSlotWalkerCounts.size()
            ? g_virtualSlotWalkerCounts[index].load(std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetVirtualSlotEventRcxCount(std::uint32_t index) noexcept
    {
        return index < g_virtualSlotEventRcxCounts.size()
            ? g_virtualSlotEventRcxCounts[index].load(std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetVirtualSlotEventArgumentMask(std::uint32_t index) noexcept
    {
        return index < g_virtualSlotEventArgumentMasks.size()
            ? g_virtualSlotEventArgumentMasks[index].load(std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetVirtualSlotReturnRelations(std::uint32_t index) noexcept
    {
        return index < g_virtualSlotReturnRelations.size()
            ? g_virtualSlotReturnRelations[index].load(std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetVirtualSlotReturnUseCount(std::uint32_t index) noexcept
    {
        return index < g_virtualSlotReturnUseCounts.size()
            ? g_virtualSlotReturnUseCounts[index].load(std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetVirtualSlotCallsiteCandidateCount() noexcept
    {
        return g_virtualSlotCallsiteCandidateCount.load(std::memory_order_acquire);
    }

    std::uint32_t GetVirtualSlotCallsiteDiagnosticCount() noexcept
    {
        return g_virtualSlotCallsiteDiagnosticCount.load(std::memory_order_acquire);
    }

    std::uint32_t GetVirtualSlotCallsiteWalkerRva(std::uint32_t index) noexcept
    {
        return index < g_virtualSlotCallsiteWalkerRvas.size()
            ? g_virtualSlotCallsiteWalkerRvas[index].load(std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetVirtualSlotCallsiteRva(std::uint32_t index) noexcept
    {
        return index < g_virtualSlotCallsiteRvas.size()
            ? g_virtualSlotCallsiteRvas[index].load(std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetVirtualSlotCallsiteOffset(std::uint32_t index) noexcept
    {
        return index < g_virtualSlotCallsiteOffsets.size()
            ? g_virtualSlotCallsiteOffsets[index].load(std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetVirtualSlotCallsiteRelations(std::uint32_t index) noexcept
    {
        return index < g_virtualSlotCallsiteRelations.size()
            ? g_virtualSlotCallsiteRelations[index].load(std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetVirtualSlotCallsiteEventArgumentMask(std::uint32_t index) noexcept
    {
        return index < g_virtualSlotCallsiteEventArgumentMasks.size()
            ? g_virtualSlotCallsiteEventArgumentMasks[index].load(std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetVirtualSlotCallsiteReturnRelations(std::uint32_t index) noexcept
    {
        return index < g_virtualSlotCallsiteReturnRelations.size()
            ? g_virtualSlotCallsiteReturnRelations[index].load(std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetVirtualSlotCallsiteReturnFirstUseRva(std::uint32_t index) noexcept
    {
        return index < g_virtualSlotCallsiteReturnFirstUseRvas.size()
            ? g_virtualSlotCallsiteReturnFirstUseRvas[index].load(std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetVirtualSlotCallsiteReturnFirstClobberRva(std::uint32_t index) noexcept
    {
        return index < g_virtualSlotCallsiteReturnFirstClobberRvas.size()
            ? g_virtualSlotCallsiteReturnFirstClobberRvas[index].load(std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetVirtualSlotCallsitePreparedArgumentMask(std::uint32_t index) noexcept
    {
        return index < g_virtualSlotCallsitePreparedArgumentMasks.size()
            ? g_virtualSlotCallsitePreparedArgumentMasks[index].load(std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetVirtualSlotCallsiteMemoryArgumentMask(std::uint32_t index) noexcept
    {
        return index < g_virtualSlotCallsiteMemoryArgumentMasks.size()
            ? g_virtualSlotCallsiteMemoryArgumentMasks[index].load(std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetVirtualSlotCallsiteAddressArgumentMask(std::uint32_t index) noexcept
    {
        return index < g_virtualSlotCallsiteAddressArgumentMasks.size()
            ? g_virtualSlotCallsiteAddressArgumentMasks[index].load(std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetVirtualSlotCallsiteImmediateArgumentMask(std::uint32_t index) noexcept
    {
        return index < g_virtualSlotCallsiteImmediateArgumentMasks.size()
            ? g_virtualSlotCallsiteImmediateArgumentMasks[index].load(std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetVirtualSlotCallsiteZeroArgumentMask(std::uint32_t index) noexcept
    {
        return index < g_virtualSlotCallsiteZeroArgumentMasks.size()
            ? g_virtualSlotCallsiteZeroArgumentMasks[index].load(std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetVirtualSlotCallsiteArgumentSourceRva(
        std::uint32_t index,
        std::uint32_t argumentIndex) noexcept
    {
        if (index >= EnhancedVirtualSlotCallsiteDiagnosticCapacity ||
            argumentIndex >= 3)
        {
            return 0;
        }
        const std::size_t flatIndex =
            static_cast<std::size_t>(index) * 3 + argumentIndex;
        return g_virtualSlotCallsiteArgumentSourceRvas[flatIndex].load(
            std::memory_order_acquire);
    }

    std::uint32_t GetVirtualSlotCallsiteArgumentSourceKind(
        std::uint32_t index,
        std::uint32_t argumentIndex) noexcept
    {
        if (index >= EnhancedVirtualSlotCallsiteDiagnosticCapacity ||
            argumentIndex >= 3)
        {
            return 0;
        }
        const std::size_t flatIndex =
            static_cast<std::size_t>(index) * 3 + argumentIndex;
        return g_virtualSlotCallsiteArgumentSourceKinds[flatIndex].load(
            std::memory_order_acquire);
    }

    std::uint32_t GetVirtualSlotCallsiteArgumentSourceEncoding(
        std::uint32_t index,
        std::uint32_t argumentIndex) noexcept
    {
        if (index >= EnhancedVirtualSlotCallsiteDiagnosticCapacity ||
            argumentIndex >= 3)
        {
            return 0;
        }
        const std::size_t flatIndex =
            static_cast<std::size_t>(index) * 3 + argumentIndex;
        return g_virtualSlotCallsiteArgumentSourceEncodings[flatIndex].load(
            std::memory_order_acquire);
    }

    std::uint32_t GetVirtualSlotCallsiteArgumentSourceOperandInfo(
        std::uint32_t index,
        std::uint32_t argumentIndex) noexcept
    {
        if (index >= EnhancedVirtualSlotCallsiteDiagnosticCapacity ||
            argumentIndex >= 3)
        {
            return 0;
        }
        const std::size_t flatIndex =
            static_cast<std::size_t>(index) * 3 + argumentIndex;
        return g_virtualSlotCallsiteArgumentSourceOperandInfos[flatIndex].load(
            std::memory_order_acquire);
    }

    std::uint32_t GetVirtualSlotCallsiteArgumentSourceDisplacement(
        std::uint32_t index,
        std::uint32_t argumentIndex) noexcept
    {
        if (index >= EnhancedVirtualSlotCallsiteDiagnosticCapacity ||
            argumentIndex >= 3)
        {
            return 0;
        }
        const std::size_t flatIndex =
            static_cast<std::size_t>(index) * 3 + argumentIndex;
        return g_virtualSlotCallsiteArgumentSourceDisplacements[flatIndex].load(
            std::memory_order_acquire);
    }

    std::uint32_t GetVirtualSlotCallsiteArgumentSourceValue(
        std::uint32_t index,
        std::uint32_t argumentIndex) noexcept
    {
        if (index >= EnhancedVirtualSlotCallsiteDiagnosticCapacity ||
            argumentIndex >= 3)
        {
            return 0;
        }
        const std::size_t flatIndex =
            static_cast<std::size_t>(index) * 3 + argumentIndex;
        return g_virtualSlotCallsiteArgumentSourceValues[flatIndex].load(
            std::memory_order_acquire);
    }

    std::uint32_t GetRttiEventTypeCandidateCount() noexcept
    {
        return g_rttiEventTypeCandidateCount.load(std::memory_order_acquire);
    }

    std::uint32_t GetRttiEventTypeDiagnosticCount() noexcept
    {
        return g_rttiEventTypeDiagnosticCount.load(std::memory_order_acquire);
    }

    std::uint32_t CopyRttiEventTypeName(
        std::uint32_t index,
        char* destination,
        std::uint32_t destinationSize) noexcept
    {
        if (index >= EnhancedRttiEventTypeDiagnosticCapacity)
        {
            return 0;
        }
        const std::uint32_t rva =
            g_rttiEventTypeNameRvas[index].load(std::memory_order_acquire);
        const HMODULE module = GetModuleHandleW(nullptr);
        if (module == nullptr || rva == 0)
        {
            return 0;
        }
        const char* name = reinterpret_cast<const char*>(
            reinterpret_cast<const std::byte*>(module) + rva);
        std::size_t length = 0;
        while (length < 192 && name[length] != '\0')
        {
            ++length;
        }
        if (length == 192)
        {
            return 0;
        }
        const auto required =
            static_cast<std::uint32_t>(length + 1);
        if (destination == nullptr || destinationSize < required)
        {
            return required;
        }
        std::memcpy(destination, name, length);
        destination[length] = '\0';
        return required;
    }

    std::uint32_t GetRttiEventTypeTypeDescriptorRva(
        std::uint32_t index) noexcept
    {
        return index < g_rttiEventTypeTypeDescriptorRvas.size()
            ? g_rttiEventTypeTypeDescriptorRvas[index].load(
                std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetRttiEventTypeCompleteObjectLocatorRva(
        std::uint32_t index) noexcept
    {
        return index < g_rttiEventTypeCompleteObjectLocatorRvas.size()
            ? g_rttiEventTypeCompleteObjectLocatorRvas[index].load(
                std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetRttiEventTypeVftableRva(
        std::uint32_t index) noexcept
    {
        return index < g_rttiEventTypeVftableRvas.size()
            ? g_rttiEventTypeVftableRvas[index].load(
                std::memory_order_acquire)
            : 0;
    }

    std::uint32_t GetRttiEventTypeEventTypeValue(
        std::uint32_t index) noexcept
    {
        return index < g_rttiEventTypeValues.size()
            ? g_rttiEventTypeValues[index].load(
                std::memory_order_acquire)
            : 0xFFFFFFFFu;
    }

    std::uint32_t GetRttiEventTypeSlotTargetRva(
        std::uint32_t index,
        std::uint32_t slotOffset) noexcept
    {
        if (index >= EnhancedRttiEventTypeDiagnosticCapacity)
        {
            return 0xFFFFFFFFu;
        }
        const auto load =
            [index](
                const auto& values)
            {
                return values[index].load(std::memory_order_acquire);
            };
        switch (slotOffset)
        {
            case 0x30u:
                return load(g_rttiEventTypeSlot30Rvas);
            case 0x48u:
                return load(g_rttiEventTypeSlot48Rvas);
            case 0x50u:
                return load(g_rttiEventTypeSlot50Rvas);
            case 0x60u:
                return load(g_rttiEventTypeSlot60Rvas);
            case 0x68u:
                return load(g_rttiEventTypeSlot68Rvas);
            case 0xB0u:
                return load(g_rttiEventTypeSlotB0Rvas);
            case 0xF8u:
                return load(g_rttiEventTypeSlotF8Rvas);
            default:
                return 0xFFFFFFFFu;
        }
    }

    std::uint64_t GetPerformanceFrequency() noexcept
    {
        return g_performanceFrequency.load(std::memory_order_acquire);
    }

    std::uint64_t GetObservedCount(std::uint32_t eventId) noexcept
    {
        if (const auto* counter = ObservedCounter(eventId); counter != nullptr)
        {
            return counter->load(std::memory_order_acquire);
        }
        return 0;
    }

    void ClearDetailedEventIds() noexcept
    {
        g_detailedPolicyClears.fetch_add(1, std::memory_order_relaxed);
        for (auto& value : g_detailedEventIds)
        {
            value.store(EmptyDetailedEventId, std::memory_order_release);
        }
    }

    bool AddDetailedEventId(std::uint32_t eventId) noexcept
    {
        if (eventId == EmptyDetailedEventId) return false;
        for (auto& value : g_detailedEventIds)
        {
            const std::uint32_t current = value.load(std::memory_order_acquire);
            if (current == eventId)
            {
                return true;
            }
            if (current != EmptyDetailedEventId)
            {
                continue;
            }

            std::uint32_t expected = EmptyDetailedEventId;
            if (value.compare_exchange_strong(
                    expected,
                    eventId,
                    std::memory_order_acq_rel))
            {
                g_detailedPolicyAdds.fetch_add(1, std::memory_order_relaxed);
                return true;
            }
        }
        return false;
    }

    void ClearCaptureStreamMasks() noexcept
    {
        g_directPolicyClears.fetch_add(1, std::memory_order_relaxed);
        for (auto& value : g_captureStreamMasks)
        {
            value.store(0, std::memory_order_release);
        }
    }

    bool SetCaptureStreamMask(
        std::uint32_t eventId,
        std::uint32_t streamMask) noexcept
    {
        if (eventId >= g_captureStreamMasks.size() ||
            (streamMask & ~static_cast<std::uint32_t>(
                ReactionStreamMask | GroupStreamMask | GlobalStreamMask)) != 0)
        {
            return false;
        }

        g_captureStreamMasks[eventId].store(
            static_cast<std::uint8_t>(streamMask),
            std::memory_order_release);
        g_directPolicySets.fetch_add(1, std::memory_order_relaxed);
        return true;
    }

    std::uint32_t GetCatalogEventCount() noexcept
    {
        return static_cast<std::uint32_t>(CatalogEventNames.size());
    }

    std::uint32_t CopyCatalogEventName(
        std::uint32_t catalogEventId,
        char* destination,
        std::uint32_t destinationSize) noexcept
    {
        std::size_t index = 0;
        if (!TryGetCatalogEventIndex(catalogEventId, index))
        {
            return 0;
        }

        const std::string_view name = CatalogEventNames[index];
        const auto required =
            static_cast<std::uint32_t>(name.size() + 1u);
        if (destination == nullptr || destinationSize < required)
        {
            return required;
        }

        std::memcpy(destination, name.data(), name.size());
        destination[name.size()] = '\0';
        return required;
    }

    void ClearCatalogCaptureStreamMasks() noexcept
    {
        g_catalogPolicyClears.fetch_add(1, std::memory_order_relaxed);
        for (auto& value : g_catalogCaptureStreamMasks)
        {
            value.store(0, std::memory_order_release);
        }
        g_catalogCaptureEnabled.store(false, std::memory_order_release);
    }

    bool SetCatalogCaptureStreamMask(
        std::uint32_t catalogEventId,
        std::uint32_t streamMask) noexcept
    {
        if ((streamMask & ~static_cast<std::uint32_t>(
                ReactionStreamMask | GroupStreamMask | GlobalStreamMask)) != 0)
        {
            return false;
        }

        std::size_t index = 0;
        if (!TryGetCatalogEventIndex(catalogEventId, index))
        {
            return false;
        }

        g_catalogCaptureStreamMasks[index].store(
            static_cast<std::uint8_t>(streamMask),
            std::memory_order_release);
        if (streamMask != 0)
        {
            g_catalogCaptureEnabled.store(true, std::memory_order_release);
        }
        g_catalogPolicySets.fetch_add(1, std::memory_order_relaxed);
        return true;
    }
}