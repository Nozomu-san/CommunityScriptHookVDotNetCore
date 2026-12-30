#pragma warning disable SYSLIB1054
using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Alloc8orStandardNatives.Source;
using CommunityScriptHookVDotNetCore.Source;
using LocalNativeMemories.Source;
using NativeEntity = Alloc8orStandardNatives.Source.Entity;
using NativePed = Alloc8orStandardNatives.Source.Ped;
using NativePlayer = Alloc8orStandardNatives.Source.Player;

namespace StandardGameOperations.Source;


public readonly record struct PlayerAbilityTarget(int PlayerIndex, Ped Ped, uint ModelHash)
{
    public SpecialAbilityType DefaultType => ModelHash switch
    {
        0x0D7114C9u => SpecialAbilityType.BulletTime,
        0x9B22DBAFu => SpecialAbilityType.CarSlowdown,
        0x9B810FA2u => SpecialAbilityType.Rage,
        _ => SpecialAbilityType.Unknown
    };
}

public readonly record struct PlayerSpecialAbilityState(
    bool IsEnabled, bool IsActive, bool IsInVehicle);


public enum NativeAbilityAdmission
{
    Eligible,
    AssignmentUnverified,
    AssignmentMismatch,
    ModelNotValidated,
    UnlockUnconfirmed,
    Disabled,
    UnsupportedNativeType,
    UnlockEvidenceMismatch,
    EngineUnlockUnavailableInMode
}

public readonly record struct PlayerSpecialAbilityDiagnostics(
    bool? ModelUnlocked, bool? MeterFull, bool? VehicleResetFlag,
    float? RemainingMeterCandidate, float? MaximumMeterCandidate,
    string MemoryStatus, string MemoryDetail, string ContextPolicyEvidence)
{
    public bool? ZeroUnlocked { get; init; }
    public SpecialAbilityType? VerifiedAssignedType { get; init; }
    public bool? EngineUnlockPrediction { get; init; }
    public bool? EngineZeroUnlockPrediction { get; init; }
    public string? EngineUnlockEvidence { get; init; }
    public bool? EngineUnlockModelRow { get; init; }
    public bool? EngineUnlockFallbackMode { get; init; }
    public bool? EngineUnlockSetterCanChange { get; init; }
    public bool HasCorroboratedEngineUnlock => EngineUnlockPrediction is bool model && ModelUnlocked == model &&
        EngineZeroUnlockPrediction is bool zero && ZeroUnlocked == zero;


    public NativeAbilityAdmission ClassifyNativeAdmission(PlayerAbilityTarget target,
        SpecialAbilityType selected, bool enabled)
    {
        if (VerifiedAssignedType is not SpecialAbilityType assigned)
            return NativeAbilityAdmission.AssignmentUnverified;
        if (assigned != selected) return NativeAbilityAdmission.AssignmentMismatch;
        if (selected is not (SpecialAbilityType.CarSlowdown or SpecialAbilityType.Rage or SpecialAbilityType.BulletTime))
            return NativeAbilityAdmission.UnsupportedNativeType;
        if (!enabled) return NativeAbilityAdmission.Disabled;
        if ((EngineUnlockPrediction.HasValue || EngineZeroUnlockPrediction.HasValue) && !HasCorroboratedEngineUnlock)
            return NativeAbilityAdmission.UnlockEvidenceMismatch;
        if (ModelUnlocked != true)
            return ModelUnlocked == false && HasCorroboratedEngineUnlock && EngineUnlockSetterCanChange == false
                ? NativeAbilityAdmission.EngineUnlockUnavailableInMode : NativeAbilityAdmission.UnlockUnconfirmed;
        if (!HasCorroboratedEngineUnlock && target.DefaultType != selected)
            return NativeAbilityAdmission.ModelNotValidated;
        return NativeAbilityAdmission.Eligible;
    }
}

public readonly record struct NativeSpecialAbilitySubmission(bool? Flag308Readback, bool? ActiveImmediately);

public enum SpecialAbilityRequestResult
{
    Requested,
    TargetUnavailable,
    AlreadyActive,
    Disabled,
    LeaseUnavailable,
    AssignmentUnverified,
    AssignmentMismatch,
    InvalidAbilityType,
    NativeAssignmentUnsupported,
    ModelUnlockUnconfirmed
}

public interface IPlayerOperations
{
    string GameBuild { get; }
    string SpecialAbilityLocatorEvidence { get; }
    PlayerSpecialAbilityDiagnostics InspectSpecialAbility(PlayerAbilityTarget target);
    bool IsLocalStoryMode { get; }
    bool TryGetLocalPlayer(out PlayerAbilityTarget target);
    bool CanAcceptSpecialAbilityInput(PlayerAbilityTarget target);
    bool TryGetSpecialAbilityState(PlayerAbilityTarget target, out PlayerSpecialAbilityState state);


    SpecialAbilityRequestResult TryActivateSpecialAbility(PlayerAbilityTarget target,
        IScriptSpecialAbilityResourceScope resources, out IScriptSpecialAbilityLease? lease);
    SpecialAbilityRequestResult TryActivateSpecialAbility(PlayerAbilityTarget target,
        IScriptSpecialAbilityResourceScope resources, out IScriptSpecialAbilityLease? lease,
        out NativeSpecialAbilitySubmission submission);


    bool TryGetAssignedSpecialAbility(PlayerAbilityTarget target, out SpecialAbilityType type, out string evidence);
    SpecialAbilityRequestResult TryPrepareSelectedSpecialAbility(PlayerAbilityTarget target,
        SpecialAbilityType selected, IScriptSpecialAbilityAssignmentScope resources,
        out IScriptSpecialAbilityAssignmentLease? lease);
    SpecialAbilityRequestResult TryAcquireSelectedSpecialAbility(PlayerAbilityTarget target,
        SpecialAbilityType selected, IScriptSpecialAbilityAssignmentScope resources,
        out IScriptSpecialAbilityAssignmentLease? lease);
    bool TryUnlockSelectedSpecialAbilityModel(PlayerAbilityTarget target,
        IScriptSpecialAbilityAssignmentLease lease, out bool requested);
    bool TryRequestSelectedSpecialAbilityAssignment(PlayerAbilityTarget target,
        IScriptSpecialAbilityAssignmentLease lease);


    bool TryMaintainSelectedSpecialAbilityMeter(PlayerAbilityTarget target,
        IScriptSpecialAbilityAssignmentLease lease, bool activeMaintenance,
        out bool changed, out string evidence);
    bool TryMaintainSelectedSpecialAbilityMeter(PlayerAbilityTarget target,
        IScriptSpecialAbilityAssignmentLease lease, bool activeMaintenance,
        float meterFloor, out bool changed, out string evidence)
    {
        if (meterFloor == .95f)
            return TryMaintainSelectedSpecialAbilityMeter(target, lease, activeMaintenance, out changed, out evidence);
        changed = false; evidence = "custom-meter-floor-not-supported"; return false;
    }
    bool TryGetSpecialAbilityMeterFull(PlayerAbilityTarget target, out bool full);
    bool TryFillSelectedSpecialAbilityOnce(PlayerAbilityTarget target,
        IScriptSpecialAbilityAssignmentLease lease, out bool alreadyFull);
    SpecialAbilityRequestResult TryActivateSelectedSpecialAbility(PlayerAbilityTarget target,
        IScriptSpecialAbilityAssignmentLease lease, out NativeSpecialAbilitySubmission submission);
    bool TryDeactivateSpecialAbility(PlayerAbilityTarget target, bool immediate = false);
    bool TryBeginSelectedSpecialAbilityNormalStop(PlayerAbilityTarget target, IScriptSpecialAbilityAssignmentLease lease);
    bool TryConfirmSelectedSpecialAbilityNormalStop(PlayerAbilityTarget target, IScriptSpecialAbilityAssignmentLease lease);


    bool TryResetSpecialAbility(PlayerAbilityTarget target);


    bool TryAllowSpecialAbilityInVehicleThisFrame(PlayerAbilityTarget target);

    void SuppressPcSpecialAbilityInputThisFrame();
}

internal sealed class PlayerOperations(IGameBuildService gameBuild,
    ISpecialAbilityLocalMemory memory, INativeSequence sequence) : IPlayerOperations
{


    private const int PrimarySlot = 0;
    private const int AllowSpecialAbilityInVehicle = 308;
    private const int PcSpecialAbilityControl = 171;

    public string GameBuild => $"{gameBuild.Current.Edition} build={gameBuild.Current.Build}";

    public string SpecialAbilityLocatorEvidence => memory.LocatorEvidence;

    public PlayerSpecialAbilityDiagnostics InspectSpecialAbility(PlayerAbilityTarget target)
    {
        if (!IsCurrent(target))
            return new(null, null, null, null, null, "target-changed", "not-sampled", "not-sampled");
        NativePlayer player = new(target.PlayerIndex);


        bool? unlocked = TryQuery(() => StandardNatives.IS_SPECIAL_ABILITY_UNLOCKED(target.ModelHash));
        bool? full = TryQuery(() => StandardNatives.IS_SPECIAL_ABILITY_METER_FULL(player, default));
        bool? zeroUnlocked = TryQuery(() => StandardNatives.IS_SPECIAL_ABILITY_UNLOCKED(0));
        bool? flag = TryQuery(() => StandardNatives.GET_PED_RESET_FLAG(new NativePed(target.Ped.Value), AllowSpecialAbilityInVehicle));
        SpecialAbilityMemoryEvidence evidence;
        SpecialAbilityUnlockEvidence unlockEvidence;
        try
        {
            evidence = memory.InspectPrimarySlot(target.Ped.Value);
            unlockEvidence = memory.InspectUnlock(target.ModelHash);
        }
        catch (Exception ex)
        {
            return new(unlocked, full, flag, null, null, "read-failed", ex.GetType().Name, "not-sampled")
                { ZeroUnlocked = zeroUnlocked };
        }
        if (!IsCurrent(target))
            return new(null, null, null, null, null, "target-changed", "discarded", "discarded");
        return new(unlocked, full, flag, evidence.RemainingMeterCandidate, evidence.MaximumMeterCandidate,
            evidence.Status.ToString(), evidence.Detail, evidence.ContextPolicyEvidence)
        {
            ZeroUnlocked = zeroUnlocked,
            EngineUnlockPrediction = unlockEvidence.PredictedUnlocked,
            EngineZeroUnlockPrediction = unlockEvidence.PredictedZeroUnlocked,
            EngineUnlockEvidence = unlockEvidence.Detail,
            EngineUnlockModelRow = unlockEvidence.MatchesModelRow,
            EngineUnlockFallbackMode = unlockEvidence.FallbackModeEnabled,
            EngineUnlockSetterCanChange = unlockEvidence.SetterCanChangeModel,
            VerifiedAssignedType = evidence.AssignedType is int id && id is >= -1 and <= 16
                ? (SpecialAbilityType)id : null
        };
    }

    private static bool? TryQuery(Func<bool> query)
    {
        try { return query(); }
        catch (Exception) { return null; }
    }

    public bool IsLocalStoryMode => gameBuild.Current.IsSupported &&
        !StandardNatives.NETWORK_IS_IN_SESSION() &&
        !StandardNatives.NETWORK_IS_SESSION_ACTIVE() &&
        !StandardNatives.NETWORK_IS_GAME_IN_PROGRESS();

    public bool TryGetLocalPlayer(out PlayerAbilityTarget target)
    {
        target = default;
        if (!IsLocalStoryMode) return false;
        NativePlayer player = StandardNatives.PLAYER_ID();
        NativePed ped = StandardNatives.PLAYER_PED_ID();
        if (player.Value < 0 || ped.Value <= 0 ||
            !StandardNatives.DOES_ENTITY_EXIST(new NativeEntity(ped.Value))) return false;
        uint model = StandardNatives.GET_ENTITY_MODEL(new NativeEntity(ped.Value));
        if (model == 0) return false;
        target = new(player.Value, new Ped(ped.Value), model);
        return true;
    }

    private bool IsCurrent(PlayerAbilityTarget target) =>
        TryGetLocalPlayer(out PlayerAbilityTarget current) && current == target;

    public bool CanAcceptSpecialAbilityInput(PlayerAbilityTarget target) =>
        IsCurrent(target) &&
        !StandardNatives.IS_PLAYER_SWITCH_IN_PROGRESS() &&
        !StandardNatives.IS_PAUSE_MENU_ACTIVE() &&
        !StandardNatives.IS_CUTSCENE_ACTIVE() &&
        !StandardNatives.IS_SCREEN_FADED_OUT() &&
        !StandardNatives.IS_SCREEN_FADING_OUT() &&
        !StandardNatives.IS_SCREEN_FADING_IN() &&
        StandardNatives.IS_PLAYER_PLAYING(new NativePlayer(target.PlayerIndex)) &&
        StandardNatives.IS_PLAYER_CONTROL_ON(new NativePlayer(target.PlayerIndex)) &&
        !StandardNatives.IS_ENTITY_DEAD(new NativeEntity(target.Ped.Value), false);

    public bool TryGetSpecialAbilityState(PlayerAbilityTarget target, out PlayerSpecialAbilityState state)
    {
        state = default;
        if (!IsCurrent(target)) return false;
        NativePlayer player = new(target.PlayerIndex);
        state = new(
            StandardNatives.IS_SPECIAL_ABILITY_ENABLED(player, default),
            StandardNatives.IS_SPECIAL_ABILITY_ACTIVE(player, default),
            StandardNatives.IS_PED_IN_ANY_VEHICLE(new NativePed(target.Ped.Value), false));
        return true;
    }

    public SpecialAbilityRequestResult TryActivateSpecialAbility(PlayerAbilityTarget target,
        IScriptSpecialAbilityResourceScope resources, out IScriptSpecialAbilityLease? lease) =>
        TryActivateSpecialAbility(target, resources, out lease, out _);

    public SpecialAbilityRequestResult TryActivateSpecialAbility(PlayerAbilityTarget target,
        IScriptSpecialAbilityResourceScope resources, out IScriptSpecialAbilityLease? lease,
        out NativeSpecialAbilitySubmission submission)
    {
        ArgumentNullException.ThrowIfNull(resources);
        lease = null;
        submission = default;
        if (!CanAcceptSpecialAbilityInput(target) ||
            !TryGetSpecialAbilityState(target, out PlayerSpecialAbilityState state))
            return SpecialAbilityRequestResult.TargetUnavailable;
        if (state.IsActive) return SpecialAbilityRequestResult.AlreadyActive;
        if (!state.IsEnabled) return SpecialAbilityRequestResult.Disabled;


        IScriptSpecialAbilityLease? acquired = resources.TryTrackSpecialAbility(
            target.PlayerIndex, target.Ped.Value, target.ModelHash);
        if (acquired is null) return SpecialAbilityRequestResult.LeaseUnavailable;
        try
        {
            bool submitted = false;
            bool? flag = null, active = null;


            sequence.Run(() =>
            {
                if (!CanAcceptSpecialAbilityInput(target) ||
                    !TryAllowSpecialAbilityInVehicleThisFrame(target)) return;
                NativePlayer player = new(target.PlayerIndex);
                flag = TryQuery(() => StandardNatives.GET_PED_RESET_FLAG(new NativePed(target.Ped.Value), AllowSpecialAbilityInVehicle));
                StandardNatives.SPECIAL_ABILITY_ACTIVATE(player, PrimarySlot);
                submitted = true;
                active = TryQuery(() => StandardNatives.IS_SPECIAL_ABILITY_ACTIVE(player, default));
            });
            submission = new(flag, active);
            if (!submitted)
            {
                acquired.Dispose();
                return SpecialAbilityRequestResult.TargetUnavailable;
            }
            lease = acquired;
            return SpecialAbilityRequestResult.Requested;
        }
        catch
        {
            acquired.Dispose();
            throw;
        }
    }

    public bool TryGetAssignedSpecialAbility(PlayerAbilityTarget target, out SpecialAbilityType type, out string evidence)
    {
        type = SpecialAbilityType.Unknown;
        evidence = "target-changed";
        if (!IsCurrent(target)) return false;
        SpecialAbilityMemoryEvidence sample = memory.InspectPrimarySlot(target.Ped.Value);
        evidence = $"status={sample.Status}; {sample.Detail}; {sample.ContextPolicyEvidence}";
        if (!IsCurrent(target) || sample.AssignedType is not int id || id is < -1 or > 16) return false;
        type = (SpecialAbilityType)id;
        return true;
    }

    public SpecialAbilityRequestResult TryPrepareSelectedSpecialAbility(PlayerAbilityTarget target,
        SpecialAbilityType selected, IScriptSpecialAbilityAssignmentScope resources,
        out IScriptSpecialAbilityAssignmentLease? lease)
    {
        var result = TryAcquireSelectedSpecialAbility(target, selected, resources, out lease);
        if (result != SpecialAbilityRequestResult.Requested || lease is null) return result;
        try
        {
            if (TryRequestSelectedSpecialAbilityAssignment(target, lease)) return result;
            lease.Dispose();
            lease = null;
            return SpecialAbilityRequestResult.TargetUnavailable;
        }
        catch { lease?.Dispose(); lease = null; throw; }
    }


    private NativeAbilityAdmission CheckNativeAdmission(PlayerAbilityTarget target, SpecialAbilityType selected)
    {
        if (!TryGetSpecialAbilityState(target, out var state)) return NativeAbilityAdmission.AssignmentUnverified;
        return InspectSpecialAbility(target).ClassifyNativeAdmission(target, selected, state.IsEnabled);
    }

    private bool IsAdmittedNativeSelection(PlayerAbilityTarget target, IScriptSpecialAbilityAssignmentLease lease) =>
        lease.OriginalType == lease.SelectedType &&
        CheckNativeAdmission(target, (SpecialAbilityType)lease.SelectedType) == NativeAbilityAdmission.Eligible;

    public SpecialAbilityRequestResult TryAcquireSelectedSpecialAbility(PlayerAbilityTarget target,
        SpecialAbilityType selected, IScriptSpecialAbilityAssignmentScope resources,
        out IScriptSpecialAbilityAssignmentLease? lease)
    {
        ArgumentNullException.ThrowIfNull(resources);
        lease = null;
        int id = (int)selected;
        if (id is < 0 or > 16) return SpecialAbilityRequestResult.InvalidAbilityType;
        if (!CanAcceptSpecialAbilityInput(target) || !TryGetSpecialAbilityState(target, out var state))
            return SpecialAbilityRequestResult.TargetUnavailable;
        if (state.IsActive) return SpecialAbilityRequestResult.AlreadyActive;
        if (!state.IsEnabled) return SpecialAbilityRequestResult.Disabled;
        if (!TryGetAssignedSpecialAbility(target, out var original, out _))
            return SpecialAbilityRequestResult.AssignmentUnverified;
        if (original != selected) return SpecialAbilityRequestResult.NativeAssignmentUnsupported;
        if (CheckNativeAdmission(target, selected) != NativeAbilityAdmission.Eligible)
            return SpecialAbilityRequestResult.ModelUnlockUnconfirmed;
        var acquired = resources.TryTrackSpecialAbilityAssignment(target.PlayerIndex, target.Ped.Value, target.ModelHash, id);
        if (acquired is null) return SpecialAbilityRequestResult.LeaseUnavailable;
        try
        {
            if (acquired.OriginalType != (int)original || !CanAcceptSpecialAbilityInput(target) ||
                !IsAdmittedNativeSelection(target, acquired))
            {
                acquired.Dispose();
                return SpecialAbilityRequestResult.AssignmentMismatch;
            }
            lease = acquired;
            return SpecialAbilityRequestResult.Requested;
        }
        catch { acquired.Dispose(); throw; }
    }

    public bool TryUnlockSelectedSpecialAbilityModel(PlayerAbilityTarget target,
        IScriptSpecialAbilityAssignmentLease lease, out bool requested)
    {


        requested = false;
        return LeaseMatches(target, lease) && CanAcceptSpecialAbilityInput(target) &&
            IsAdmittedNativeSelection(target, lease) &&
            TryGetSpecialAbilityState(target, out var state) && !state.IsActive && state.IsEnabled;
    }

    public bool TryRequestSelectedSpecialAbilityAssignment(PlayerAbilityTarget target,
        IScriptSpecialAbilityAssignmentLease lease)
    {


        return LeaseMatches(target, lease) && CanAcceptSpecialAbilityInput(target) &&
            IsAdmittedNativeSelection(target, lease) &&
            TryGetSpecialAbilityState(target, out var state) && !state.IsActive && state.IsEnabled &&
            TryGetAssignedSpecialAbility(target, out var current, out _) && (int)current == lease.SelectedType;
    }

    public bool TryMaintainSelectedSpecialAbilityMeter(PlayerAbilityTarget target,
        IScriptSpecialAbilityAssignmentLease lease, bool activeMaintenance,
        out bool changed, out string evidence) =>
        TryMaintainSelectedSpecialAbilityMeter(target, lease, activeMaintenance, .95f, out changed, out evidence);

    public bool TryMaintainSelectedSpecialAbilityMeter(PlayerAbilityTarget target,
        IScriptSpecialAbilityAssignmentLease lease, bool activeMaintenance,
        float meterFloor, out bool changed, out string evidence)
    {
        changed = false;
        evidence = "scenario-native-charge-not-admitted";


        if (!float.IsFinite(meterFloor) || meterFloor < .90f || meterFloor > .99f ||
            gameBuild.Current.Edition != GameEdition.Legacy || gameBuild.Current.Build != 3889 ||
            !activeMaintenance || lease.SelectedType != (int)SpecialAbilityType.BulletTime ||
            !LeaseMatches(target, lease) || !CanAcceptSpecialAbilityInput(target) ||
            !IsAdmittedNativeSelection(target, lease) ||
            !TryGetSpecialAbilityState(target, out var state) || !state.IsEnabled || !state.IsActive ||
            !lease.TryAuthorizeMeterMaintenance()) return false;
        bool accepted = false, submitted = false;
        string detail = "scenario-target-changed-at-submit";
        sequence.Run(() =>
        {
            if (!CanAcceptSpecialAbilityInput(target) || !IsAdmittedNativeSelection(target, lease) ||
                !TryGetSpecialAbilityState(target, out var now) || !now.IsEnabled || !now.IsActive) return;
            var sample = memory.InspectPrimarySlot(target.Ped.Value);
            if (sample.Status != SpecialAbilityMemoryStatus.AssignmentVerified ||
                sample.AssignedType != lease.SelectedType || sample.MaximumMeterCandidate is not 30f ||
                sample.RemainingMeterCandidate is not float remaining || !float.IsFinite(remaining) ||
                remaining <= 0f || remaining > 30f)
            { detail = "scenario-meter-not-verified-or-exhausted"; return; }
            if (!IsCurrent(target)) return;
            if (remaining < 30f * meterFloor)
            {
                StandardNatives.SPECIAL_ABILITY_CHARGE_ABSOLUTE(new NativePlayer(target.PlayerIndex), 30, true, default);
                submitted = true;
            }
            accepted = true;
            detail = $"backend=native-charge; before={remaining:R}; maximum=30; floor={meterFloor:R}; requested={submitted}; verification=pending-if-requested";
        });
        changed = submitted;
        evidence = detail;
        return accepted;
    }

    public bool TryGetSpecialAbilityMeterFull(PlayerAbilityTarget target, out bool full)
    {
        full = false;
        if (!IsCurrent(target)) return false;
        full = StandardNatives.IS_SPECIAL_ABILITY_METER_FULL(new NativePlayer(target.PlayerIndex), default);
        return true;
    }

    private static bool LeaseMatches(PlayerAbilityTarget target, IScriptSpecialAbilityAssignmentLease lease) =>
        lease.State == ScriptSpecialAbilityLeaseState.Held && lease.PlayerIndex == target.PlayerIndex &&
        lease.PedHandle == target.Ped.Value && lease.ModelHash == target.ModelHash;

    public bool TryFillSelectedSpecialAbilityOnce(PlayerAbilityTarget target,
        IScriptSpecialAbilityAssignmentLease lease, out bool alreadyFull)
    {
        alreadyFull = false;
        if (!LeaseMatches(target, lease) || !IsAdmittedNativeSelection(target, lease) ||
            !CanAcceptSpecialAbilityInput(target) || !TryGetAssignedSpecialAbility(target, out var type, out _) ||
            (int)type != lease.SelectedType || !TryGetSpecialAbilityState(target, out var state) ||
            state.IsActive || !state.IsEnabled || !TryGetSpecialAbilityMeterFull(target, out alreadyFull)) return false;
        if (alreadyFull) return true;


        if (!lease.TryBeginMeterFill()) return false;
        bool accepted = false;
        bool fullAtSubmit = false;
        sequence.Run(() =>
        {
            if (!CanAcceptSpecialAbilityInput(target) || !IsAdmittedNativeSelection(target, lease) ||
                !TryGetSpecialAbilityState(target, out var currentState) ||
                currentState.IsActive || !currentState.IsEnabled ||
                !TryGetAssignedSpecialAbility(target, out var currentType, out _) ||
                (int)currentType != lease.SelectedType ||
                !TryGetSpecialAbilityMeterFull(target, out fullAtSubmit)) return;
            if (!fullAtSubmit)
                StandardNatives.SPECIAL_ABILITY_FILL_METER(new NativePlayer(target.PlayerIndex), true, default);
            accepted = true;
        });
        alreadyFull = fullAtSubmit;
        return accepted;
    }

    public SpecialAbilityRequestResult TryActivateSelectedSpecialAbility(PlayerAbilityTarget target,
        IScriptSpecialAbilityAssignmentLease lease, out NativeSpecialAbilitySubmission submission)
    {
        submission = default;
        if (!LeaseMatches(target, lease)) return SpecialAbilityRequestResult.LeaseUnavailable;
        if (lease.OriginalType != lease.SelectedType) return SpecialAbilityRequestResult.NativeAssignmentUnsupported;
        if (CheckNativeAdmission(target, (SpecialAbilityType)lease.SelectedType) != NativeAbilityAdmission.Eligible)
            return SpecialAbilityRequestResult.ModelUnlockUnconfirmed;
        if (!CanAcceptSpecialAbilityInput(target) || !TryGetSpecialAbilityState(target, out var state))
            return SpecialAbilityRequestResult.TargetUnavailable;
        if (!TryGetAssignedSpecialAbility(target, out var type, out _)) return SpecialAbilityRequestResult.AssignmentUnverified;
        if ((int)type != lease.SelectedType) return SpecialAbilityRequestResult.AssignmentMismatch;
        if (state.IsActive) return SpecialAbilityRequestResult.AlreadyActive;
        if (!state.IsEnabled) return SpecialAbilityRequestResult.Disabled;
        if (!lease.TryBeginActivation()) return SpecialAbilityRequestResult.LeaseUnavailable;
        bool submitted = false;
        bool? flag = null, active = null;
        sequence.Run(() =>
        {
            if (!CanAcceptSpecialAbilityInput(target) || !IsAdmittedNativeSelection(target, lease) ||
                !TryGetSpecialAbilityState(target, out var now) || now.IsActive || !now.IsEnabled ||
                !TryGetAssignedSpecialAbility(target, out var current, out _) || (int)current != lease.SelectedType) return;
            var meter = memory.InspectPrimarySlot(target.Ped.Value);
            if (meter.Status != SpecialAbilityMemoryStatus.AssignmentVerified || meter.AssignedType != lease.SelectedType ||
                meter.RemainingMeterCandidate is not float remaining || !float.IsFinite(remaining) || remaining <= 0f ||
                meter.MaximumMeterCandidate is not float maximum || !float.IsFinite(maximum) || maximum <= 0f || remaining > maximum + .01f ||
                !IsCurrent(target)) return;

            var player = new NativePlayer(target.PlayerIndex);
            flag = TryQuery(() => StandardNatives.GET_PED_RESET_FLAG(new NativePed(target.Ped.Value), AllowSpecialAbilityInVehicle));
            StandardNatives.SPECIAL_ABILITY_ACTIVATE(player, PrimarySlot);
            submitted = true;
            active = TryQuery(() => StandardNatives.IS_SPECIAL_ABILITY_ACTIVE(player, default));
        });
        submission = new(flag, active);
        return submitted ? SpecialAbilityRequestResult.Requested : SpecialAbilityRequestResult.TargetUnavailable;
    }

    public bool TryBeginSelectedSpecialAbilityNormalStop(PlayerAbilityTarget target, IScriptSpecialAbilityAssignmentLease lease)
    {
        if (!LeaseMatches(target, lease) || !CanAcceptSpecialAbilityInput(target) ||
            !TryGetSpecialAbilityState(target, out var state) || !state.IsActive ||
            !TryGetAssignedSpecialAbility(target, out var type, out _) || (int)type != lease.SelectedType ||
            !lease.TryBeginNormalDeactivation()) return false;
        bool submitted = false;
        sequence.Run(() =>
        {
            if (!CanAcceptSpecialAbilityInput(target) || !TryGetSpecialAbilityState(target, out var now) ||
                !now.IsActive || !TryGetAssignedSpecialAbility(target, out var current, out _) ||
                (int)current != lease.SelectedType) return;
            StandardNatives.SPECIAL_ABILITY_DEACTIVATE(new NativePlayer(target.PlayerIndex), default);
            submitted = true;
        });
        return submitted;
    }

    public bool TryConfirmSelectedSpecialAbilityNormalStop(PlayerAbilityTarget target, IScriptSpecialAbilityAssignmentLease lease) =>
        LeaseMatches(target, lease) && TryGetAssignedSpecialAbility(target, out var type, out _) &&
        (int)type == lease.SelectedType && TryGetSpecialAbilityState(target, out var state) &&
        !state.IsActive && lease.TryConfirmNormalDeactivation();

    public bool TryDeactivateSpecialAbility(PlayerAbilityTarget target, bool immediate = false)
    {
        if (!IsCurrent(target)) return false;
        NativePlayer player = new(target.PlayerIndex);
        if (immediate) StandardNatives.SPECIAL_ABILITY_DEACTIVATE_FAST(player, default);
        else StandardNatives.SPECIAL_ABILITY_DEACTIVATE(player, default);
        return true;
    }

    public bool TryResetSpecialAbility(PlayerAbilityTarget target)
    {
        if (!IsCurrent(target)) return false;
        StandardNatives.SPECIAL_ABILITY_RESET(new NativePlayer(target.PlayerIndex), default);
        return true;
    }

    public bool TryAllowSpecialAbilityInVehicleThisFrame(PlayerAbilityTarget target)
    {
        if (!IsCurrent(target)) return false;
        StandardNatives.SET_PED_RESET_FLAG(new NativePed(target.Ped.Value), AllowSpecialAbilityInVehicle, true);
        return true;
    }

    public void SuppressPcSpecialAbilityInputThisFrame()
    {
        if (IsLocalStoryMode && !StandardNatives.IS_PAUSE_MENU_ACTIVE() &&
            !StandardNatives.IS_PLAYER_SWITCH_IN_PROGRESS() && !StandardNatives.IS_CUTSCENE_ACTIVE())
            StandardNatives.DISABLE_CONTROL_ACTION(0, PcSpecialAbilityControl, true);
    }
}


public enum SpecialAbilityType
{
    Unknown = -2,
    None = -1,
    CarSlowdown = 0,
    Rage = 1,
    BulletTime = 2,
    Snapshot = 3,
    Insult = 4,
    ArcadeEnraged = 5,
    ArcadeGhost = 6,
    ArcadeSprintSpeedBoost = 7,
    ArcadeNitroCop = 8,
    ArcadeNitroCrook = 9,
    ArcadeEmp = 10,
    ArcadeSpikeMine = 11,
    ArcadeFullThrottle = 12,
    ArcadePumpedUp = 13,
    ArcadeBackup = 14,
    ArcadeOilSlick = 15,
    ArcadeKineticRam = 16
}

public enum SpecialAbilityMemoryStatus
{
    GetterMissing,
    GetterAmbiguous,
    GetterUnverified,
    PedUnavailable,
    SlotEmptyCandidate,
    InstanceCandidate,
    MeterCandidate,
    ReadRejected,
    AssignmentVerified,
    EmptyAssignmentVerified
}

public readonly record struct SpecialAbilityMemoryEvidence(
    SpecialAbilityMemoryStatus Status,
    float? RemainingMeterCandidate,
    float? MaximumMeterCandidate,
    string Detail,
    string ContextPolicyEvidence)
{

    public int? AssignedType { get; init; }
}

public readonly record struct SpecialAbilityUnlockEvidence(
    bool? PredictedUnlocked, bool? PredictedZeroUnlocked, string Detail)
{
    public bool? MatchesModelRow { get; init; }
    public bool? FallbackModeEnabled { get; init; }
    public bool? SetterCanChangeModel { get; init; }
}

public interface ISpecialAbilityLocalMemory
{

    SpecialAbilityUnlockEvidence InspectUnlock(uint modelHash) =>
        new(null, null, "unlock-gate-evidence-unavailable");


    SpecialAbilityMemoryEvidence InspectPrimarySlot(int pedHandle);
    string LocatorEvidence { get; }

    bool TryMaintainPrimaryMeter(int pedHandle, int expectedType, bool activeMaintenance, out bool changed, out string evidence);
}




internal static class SpecialAbilityCodeProbe
{
    private const int MaximumCodeBytes = 2048;
    private const int MaximumJumpHops = 64;
    private const int MaximumTraceNodes = 128;
    private const int MaximumTerminalWindows = 8;
    private const int HandlerHintBytes = 384;
    private static readonly byte[] ActivationPrefix = Convert.FromHexString(
        "48895C2408488974241855574156488D6C24B94881ECC0000000488BF1E8");

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern nint RtlLookupFunctionEntry(ulong controlPc, out ulong imageBase, nint historyTable);

    internal readonly record struct CodeWindow(nint Entry, byte[] Bytes);
    internal sealed record Result(string Report, CodeWindow[] Windows);

    internal static Result Describe(nint moduleBase, nint entry, ReadOnlySpan<byte> prefix)
    {
        if (moduleBase <= 0 || entry <= 0) return new("status=activation-helper-missing; writes=disabled", []);
        try
        {
            List<CodeWindow> windows = [];
            string activation = Capture(moduleBase, entry, out byte[] activationBytes);
            if (activationBytes.Length != 0) windows.Add(new(entry, activationBytes));
            if (prefix.Length < 37 || !prefix.StartsWith(ActivationPrefix) ||
                prefix.Slice(34, 3) is not [0x84, 0xC0, 0x75])
                return new($"activation={activation}; firstCall=unverified-shape; writes=disabled", [.. windows]);
            int displacement = BinaryPrimitives.ReadInt32LittleEndian(prefix[30..]);
            if (!MemoryAccess.TryAdd(entry, 34L + displacement, out nint callee) ||
                !ModulePattern.Contains(callee) || !MemoryAccess.IsExecutableRange(callee, 1))
                return new($"activation={activation}; firstCall=invalid-target; writes=disabled", [.. windows]);
            string gate = Capture(moduleBase, callee, out byte[] gateBytes);
            if (gateBytes.Length != 0) windows.Add(new(callee, gateBytes));
            return new($"activation={activation}; firstCall={gate}; firstCallMeaning=unverified; writes=disabled", [.. windows]);
        }
        catch (Exception ex) { return new($"status=code-probe-failed; error={ex.GetType().Name}; writes=disabled", []); }
    }

    private static readonly (string Name, int Rva, int Size)[] Legacy3889Handlers =
    [
        ("SET_SPECIAL_ABILITY_MP", 0xCE9CC0, 0x14),
        ("SET_SPECIAL_ABILITY_MULTIPLIER", 0xCE9CD4, 0x14),
        ("SPECIAL_ABILITY_UNLOCK", 0xCEA1CC, 0x18),
        ("SPECIAL_ABILITY_LOCK", 0xCEA1A4, 0x18),
        ("SPECIAL_ABILITY_FILL_METER", 0xCEA18C, 0x18),
        ("SPECIAL_ABILITY_CHARGE_ABSOLUTE", 0xCEA084, 0x1C),
        ("IS_SPECIAL_ABILITY_METER_FULL", 0xCE15B4, 0x28),
        ("IS_SPECIAL_ABILITY_UNLOCKED", 0xCE15DC, 0x24),
        ("SPECIAL_ABILITY_ACTIVATE", 0xCEA074, 0x10),
        ("ACTIVATE_AUDIO_SLOWMO_MODE", 0xA75FA0, 0x0C),
        ("SET_ABILITY_BAR_VISIBILITY", 0xD2F418, 0x10)
    ];

    internal static string[] DescribeLegacy3889Handlers(nint moduleBase, bool layoutMatches)
    {
        if (!layoutMatches || moduleBase <= 0)
            return ["status=skipped; reason=b3889-layout-not-confirmed; readOnly=True"];
        List<string> results = [with(Legacy3889Handlers.Length)];
        foreach (var (Name, Rva, Size) in Legacy3889Handlers)
        {
            try
            {
                if (!MemoryAccess.TryAdd(moduleBase, Rva, out nint entry) ||
                    !ModulePattern.Contains(entry, Size) ||
                    !MemoryAccess.IsExecutableRange(entry, (nuint)Size) ||
                    !MemoryAccess.TryReadBuffer(entry, Size, out byte[] bytes))
                {
                    results.Add($"native={Name}; rva=0x{Rva:X}; status=read-rejected; readOnly=True");
                    continue;
                }
                var report = new System.Text.StringBuilder($"native={Name}; dumpRva=0x{Rva:X}; wrapperBytes={Convert.ToHexString(bytes)}; readOnly=True");
                report.Append("; ").Append(TraceEntryTransfers(moduleBase, entry));
                results.Add(report.ToString());
            }
            catch (Exception ex)
            { results.Add($"native={Name}; status=probe-failed; error={ex.GetType().Name}; readOnly=True"); }
        }
        return [.. results];
    }

    private static readonly byte[][] ObservedPrefixes =
    [
        Convert.FromHexString("488B4110448B40108B50088B08"),
        Convert.FromHexString("488B4110B201837808008B08410F95C0"),
        Convert.FromHexString("488B4110837808008B08410F95C033D2"),
        Convert.FromHexString("488B411083780800448B40108B080F95C2"),
        Convert.FromHexString("488B411083781000"),
        Convert.FromHexString("488B41108B50088B08"),
        Convert.FromHexString("488B4110F30F1000F30F11057FCFA3FE"),
        Convert.FromHexString("40534883EC20488B4110488BD98B50088B08"),
        Convert.FromHexString("488B4910488B09"),
        Convert.FromHexString("488B41108338000F95C1"),
        Convert.FromHexString("40534883EC20488B4110488BD98B08"),
        Convert.FromHexString("40534883EC20488B4110488BD90FB708"),
        Convert.FromHexString("40534883EC30488BD9488B49108B4148448B4140448B4938F30F10513089442428488D51184489442420"),
        Convert.FromHexString("48895C240848896C2410574883EC30"),
        Convert.FromHexString("48895C24084889742410574883EC30"),
        Convert.FromHexString("48895C24084889742410574883EC208BFAB201418BF0"),
        Convert.FromHexString("48895C24084889742410574883EC20408AF2B201418BF8"),
        Convert.FromHexString("48895C2408574883EC208BFAB201"),
        Convert.FromHexString("448B48188B50088B08410F95C0")
    ];

    internal static bool TryDecodeStackTransfer(ReadOnlySpan<byte> code, out int length, out long delta, out string kind)
    {
        length = 0; delta = 0; kind = "";
        if (code.Length < 1) return false;
        int p = 0;
        bool high = code[0] == 0x41;
        if (high) p++;
        if (code.Length < p + 13 || code[p] < 0x50 || code[p] > 0x57) return false;
        int reg = code[p++] - 0x50;
        if (reg == 4 && !high) return false;
        byte rex = high ? (byte)0x4C : (byte)0x48;
        if (code[p] != rex || code[p+1] != 0x8D || code[p+2] != (byte)(0x05 | (reg << 3))) return false;
        int disp = BinaryPrimitives.ReadInt32LittleEndian(code.Slice(p+3, 4));
        int leaEnd = p + 7;
        p = leaEnd;
        if (code[p] != rex || code[p+2] != (byte)(0x04 | (reg << 3)) || code[p+3] != 0x24) return false;
        bool exchange = code[p+1] == 0x87;
        if (!exchange && code[p+1] != 0x89) return false;
        p += 4;
        if (code.Length > p && code[p] == 0xC3)
        { length = p + 1; kind = exchange ? "stack-xchg-ret" : "stack-mov-ret-clobber"; }
        else if (code.Length >= p + 9 && code.Slice(p, 9) is [0x48, 0x8D, 0x64, 0x24, 0x08, 0xFF, 0x64, 0x24, 0xF8])
        { length = p + 9; kind = exchange ? "stack-xchg-jmp" : "stack-mov-jmp-clobber"; }
        else return false;
        delta = (long)leaEnd + disp;
        return true;
    }

    internal static bool TryDecodeStraightLine(ReadOnlySpan<byte> c, out int length)
    {
        length = 0; int p = 0; bool operand16 = false, rexW = false;
        if (p < c.Length && c[p] is 0x66 or 0xF2 or 0xF3)
        { operand16 = c[p++] == 0x66; }
        if (p < c.Length && c[p] is >= 0x40 and <= 0x4F)
        { rexW = (c[p++] & 8) != 0; }
        if (p >= c.Length || (rexW && operand16)) return false;
        byte op = c[p++]; int immediate = 0; bool modrm = false; bool lea = false;
        if (op is >= 0x50 and <= 0x5F || op == 0x90) { }
        else if (op is >= 0xB0 and <= 0xB7 || op is 0x6A or 0xA8) immediate = 1;
        else if (op is >= 0xB8 and <= 0xBF) immediate = rexW ? 8 : operand16 ? 2 : 4;
        else if (op is 0x68 or 0xA9 or 0x3D or 0x25 or 0x05 or 0x2D) immediate = operand16 ? 2 : 4;
        else if (op == 0x0F)
        {
            if (p >= c.Length) return false;
            byte op2 = c[p++];
            if (op2 is >= 0x40 and <= 0x4F || op2 is >= 0x90 and <= 0x9F ||
                op2 is 0x10 or 0x11 or 0x28 or 0x29 or 0x2E or 0x2F or 0x57 or 0x58 or 0x59 or 0x5C or 0x5E or 0xB6 or 0xB7 or 0xBE or 0xBF or 0xAF)
                modrm = true;
            else return false;
        }
        else if (op is 0x80 or 0x83 or 0xC0 or 0xC1 or 0xC6 or 0x6B) { modrm = true; immediate = 1; }
        else if (op is 0x81 or 0xC7 or 0x69) { modrm = true; immediate = operand16 ? 2 : 4; }
        else if (op is 0xF6 or 0xF7)
        {
            if (p >= c.Length) return false;
            int group = (c[p] >> 3) & 7;
            if (group == 1) return false;
            modrm = true;
            if (group == 0) immediate = op == 0xF6 ? 1 : operand16 ? 2 : 4;
        }
        else if (op == 0xFF)
        {
            if (p >= c.Length) return false;
            int group = (c[p] >> 3) & 7;
            if (group is not (0 or 1 or 6)) return false;
            modrm = true;
        }
        else if (op is 0x01 or 0x03 or 0x09 or 0x0B or 0x1A or 0x21 or 0x22 or 0x23 or 0x29 or 0x2B or 0x30 or 0x31 or 0x32 or 0x33 or 0x38 or 0x39 or 0x3A or 0x3B or 0x63 or 0x84 or 0x85 or 0x86 or 0x87 or 0x88 or 0x89 or 0x8A or 0x8B or 0x8D or 0xD1 or 0xD3)
        { modrm = true; lea = op == 0x8D; }
        else return false;
        if (modrm)
        {
            if (p >= c.Length) return false;
            byte m = c[p++]; int mode = m >> 6, rm = m & 7;
            if ((op == 0xC6 || op == 0xC7) && ((m >> 3) & 7) != 0) return false;
            if (lea && mode == 3) return false;
            if (mode != 3)
            {
                if (rm == 4)
                {
                    if (p >= c.Length) return false;
                    int sibBase = c[p++] & 7;
                    if (mode == 0 && sibBase == 5) p += 4;
                }
                else if (mode == 0 && rm == 5) p += 4;
                if (mode == 1) p++;
                else if (mode == 2) p += 4;
            }
        }
        p += immediate;
        if (p < 1 || p > 15 || p > c.Length) return false;
        length = p; return true;
    }

    private static bool TryReadTraceWindow(nint current, out byte[] code)
    {
        foreach (int size in new[] { 64, 48, 32, 24, 16, 13, 8, 6, 5, 2, 1 })
            if (ModulePattern.Contains(current, size) && MemoryAccess.IsExecutableRange(current, (nuint)size) &&
                MemoryAccess.TryReadBuffer(current, size, out code)) return true;
        code = [];
        return false;
    }

    private static string TraceEntryTransfers(nint moduleBase, nint entry)
    {
        var visited = new HashSet<nint>();
        var queued = new HashSet<nint> { entry };
        var work = new Queue<(nint Address, int Depth)>();
        var edges = new List<string>();
        var terminals = new List<string>();
        int omitted = 0, rejected = 0;
        work.Enqueue((entry, 0));
        string Rva(nint p) => $"0x{p - moduleBase:X}";
        void Terminal(nint at, string why)
        {
            if (terminals.Count >= MaximumTerminalWindows) { omitted++; return; }
            terminals.Add($"reason={why},{Capture(moduleBase, at, out _, HandlerHintBytes)}");
        }
        void Edge(nint from, nint target, int depth, string kind, ReadOnlySpan<byte> bytes)
        {
            if (!ModulePattern.Contains(target, 1) || !MemoryAccess.IsExecutableRange(target, 1))
            { rejected++; edges.Add($"{Rva(from)}:{kind}:target-rejected"); return; }
            edges.Add($"{Rva(from)}:{kind}:{Convert.ToHexString(bytes)}->{Rva(target)}");
            if (queued.Contains(target)) return;
            if (depth >= MaximumJumpHops || queued.Count >= MaximumTraceNodes)
            { omitted++; Terminal(target, "budget-limit"); return; }
            queued.Add(target);
            work.Enqueue((target, depth+1));
        }
        void Relative(nint at, long delta, int depth, string kind, ReadOnlySpan<byte> bytes)
        {
            if (MemoryAccess.TryAdd(at, delta, out nint target)) Edge(at, target, depth, kind, bytes);
            else { rejected++; edges.Add($"{Rva(at)}:{kind}:overflow"); }
        }
    outer: while (work.TryDequeue(out var node))
        {
            nint at = node.Address;
            if (!visited.Add(at)) continue;
            if (!TryReadTraceWindow(at, out byte[] code))
            { rejected++; edges.Add($"{Rva(at)}:read-rejected"); continue; }
            ReadOnlySpan<byte> c = code;
            if (TryDecodeStackTransfer(c, out int length, out long delta, out string kind))
            { Relative(at, delta, node.Depth, kind, c[..length]); continue; }
            if (c.Length >= 5 && c[0] == 0xE9)
            { Relative(at, 5L + BinaryPrimitives.ReadInt32LittleEndian(c[1..]), node.Depth, "jmp-rel32", c[..5]); continue; }
            if (c.Length >= 2 && c[0] == 0xEB)
            { Relative(at, 2L + unchecked((sbyte)c[1]), node.Depth, "jmp-rel8", c[..2]); continue; }
            if (c.Length >= 6 && c[0] == 0xFF && c[1] == 0x25)
            {
                if (MemoryAccess.TryAdd(at, 6L + BinaryPrimitives.ReadInt32LittleEndian(c[2..]), out nint pointer) &&
                    ModulePattern.Contains(pointer, IntPtr.Size) && MemoryAccess.TryReadIntPtr(pointer, out nint target))
                    Edge(at, target, node.Depth, "jmp-indirect", c[..6]);
                else { rejected++; edges.Add($"{Rva(at)}:indirect-read-rejected"); }
                continue;
            }
            if (c.Length >= 5 && c[0] == 0xE8)
            {
                Relative(at, 5L + BinaryPrimitives.ReadInt32LittleEndian(c[1..]), node.Depth, "call-candidate", c[..5]);
                Relative(at, 5L, node.Depth, "return-continuation-candidate", c[..5]);
                continue;
            }
            if (c.Length >= 2 && c[0] is >= 0x70 and <= 0x7F)
            {
                Relative(at, 2L + unchecked((sbyte)c[1]), node.Depth, "jcc-taken-candidate", c[..2]);
                Relative(at, 2L, node.Depth, "jcc-fallthrough-candidate", c[..2]);
                continue;
            }
            if (c.Length >= 6 && c[0] == 0x0F && c[1] is >= 0x80 and <= 0x8F)
            {
                Relative(at, 6L + BinaryPrimitives.ReadInt32LittleEndian(c[2..]), node.Depth, "jcc-taken-candidate", c[..6]);
                Relative(at, 6L, node.Depth, "jcc-fallthrough-candidate", c[..6]);
                continue;
            }
            if (c[0] == 0x90)
            { Relative(at, 1L, node.Depth, "nop", c[..1]); continue; }
            foreach (byte[] prefix in ObservedPrefixes)
            {
                if (!c.StartsWith(prefix)) continue;
                Relative(at, prefix.Length, node.Depth, "observed-straightline-prefix", c[..prefix.Length]);
                continue outer;
            }
            if (c is [0x48, 0x8D, 0x64, 0x24, 0x08, 0xFF, 0x64, 0x24, 0xF8, ..])
            { Terminal(at, "return-stack-target-unresolved"); continue; }
            if (TryDecodeStraightLine(c, out int instructionLength))
            { Relative(at, instructionLength, node.Depth, "bounded-x64-prefix", c[..instructionLength]); continue; }
            Terminal(at, c[0] == 0xC3 ? "ret" : "unsupported-entry-shape");
        }
        return $"status=bounded-trace; readOnly=True; nodes={visited.Count}; rejected={rejected}; omitted={omitted}; edges={string.Join(",", edges)}; terminalWindows={string.Join(" | ", terminals)}; implementation=unverified";
    }

    private static string Capture(nint moduleBase, nint entry, out byte[] bytes, int hintSize = 128)
    {
        bytes = [];
        string rva = $"0x{entry - moduleBase:X}";
        nint record = RtlLookupFunctionEntry((ulong)(nuint)entry, out ulong image, 0);
        if (record == 0 || image != (ulong)(nuint)moduleBase ||
            !ModulePattern.Contains(record, 12) || !MemoryAccess.TryReadBuffer(record, 12, out byte[] metadata))
            return CaptureUnboundedHint(entry, rva, "unavailable", out bytes, hintSize);
        uint begin = BinaryPrimitives.ReadUInt32LittleEndian(metadata);
        uint end = BinaryPrimitives.ReadUInt32LittleEndian(metadata.AsSpan(4));
        if (end <= begin || !MemoryAccess.TryAdd(moduleBase, begin, out nint start) || start != entry)
            return CaptureUnboundedHint(entry, rva, "entry-mismatch", out bytes, hintSize);
        int size = (int)Math.Min((long)end - begin, MaximumCodeBytes);
        if (!ModulePattern.Contains(entry, size) || !MemoryAccess.IsExecutableRange(entry, (nuint)size) ||
            !MemoryAccess.TryReadBuffer(entry, size, out bytes))
            return $"rva={rva},extent=read-rejected";
        return $"rva={rva},extent={end-begin},captured={size},truncated={size < (long)end-begin},bytes={Convert.ToHexString(bytes)}";
    }
    private static string CaptureUnboundedHint(nint entry, string rva, string reason, out byte[] bytes, int hintSize)
    {
        bytes = [];
        foreach (int size in new[] { hintSize, 128, 32, 8 })
        {
            if (size > hintSize || !ModulePattern.Contains(entry, size) ||
                !MemoryAccess.IsExecutableRange(entry, (nuint)size) ||
                !MemoryAccess.TryReadBuffer(entry, size, out bytes)) continue;
            return $"rva={rva},extent={reason},hintBytes={size},bytes={Convert.ToHexString(bytes)}";
        }
        bytes = [];
        return $"rva={rva},extent={reason},hint=unavailable";
    }
}


internal sealed class SpecialAbilityMemory : ISpecialAbilityLocalMemory, ISpecialAbilityAssignmentReader
{
    private readonly ILocalMemory _memory;
    private readonly ILocalEntityAddress _entities;
    private readonly LocalGameEdition _edition;
    private readonly CodeCandidate _getter;
    private readonly CodeCandidate _activation;
    private readonly nint _moduleBase;
    private readonly SpecialAbilityProfileProbe _profileProbe;
    private readonly SpecialAbilityCodeProbe.Result _activationCodeEvidence;
    private readonly int? _slotOffset;
    private readonly int _getterVerificationLength;
    private readonly bool _slotIndirect;
    private readonly bool _legacy3889ProbeBuild;
    private readonly SpecialAbilityAdmission? _admission;
    private readonly string _admissionReport;
    private const int MeterOffset = 0x34;
    private const int MaximumMeterOffset = 0x3C;
    private const int CodeWindow = 128;
    private const int InstanceWindow = 0x70;
    private readonly SpecialAbilityCodeProbe.CodeWindow? _typeGate;
    private readonly SpecialAbilityCodeProbe.CodeWindow? _profileActivation;
    private static readonly byte[] ProfileWarpRead = Convert.FromHexString("488B06488BCEF30F104810");
    private static readonly byte[] ProfileTypeRead = Convert.FromHexString("488B0783783CFF0F84");

    private readonly record struct CodeCandidate(nint Entry, int Matches, string Status, byte[] Bytes);

    internal SpecialAbilityMemory(GameOperationMemoryProfile profile, ILocalMemory memory, ILocalEntityAddress entities)
    {
        _memory = memory;
        _entities = entities;
        _edition = profile.Edition;
        int moduleSize;
        using (Process process = Process.GetCurrentProcess())
        {
            ProcessModule? module = process.MainModule;
            _moduleBase = module?.BaseAddress ?? 0;
            moduleSize = module?.ModuleMemorySize ?? 0;

            try { _legacy3889ProbeBuild = _edition == LocalGameEdition.Legacy && module?.FileVersionInfo.FileBuildPart == 3889; }
            catch (Exception) { _legacy3889ProbeBuild = false; }
        }
        _profileProbe = new(_moduleBase, moduleSize);
        _getter = Locate(profile, GameLayoutKey.SpecialAbilityGetter, 8);
        _activation = Locate(profile, GameLayoutKey.SpecialAbilityActivation, 0x23);


        if (TryDecodePrimarySlot(_getter.Bytes, out int offset, out bool indirect))
        {
            _slotOffset = offset;
            _slotIndirect = indirect;
            _getterVerificationLength = IsGuardedSlotGetter(_getter.Bytes) ? 34 : _getter.Bytes.Length;
        }
        _activationCodeEvidence = SpecialAbilityCodeProbe.Describe(_moduleBase, _activation.Entry, _activation.Bytes);


        var windows = _activationCodeEvidence.Windows;
        if (windows.Length == 2 && windows[0].Entry == _activation.Entry &&
            HasUniqueSequence(windows[0].Bytes, ProfileWarpRead) &&
            HasUniqueSequence(windows[1].Bytes, ProfileTypeRead))
        {
            _profileActivation = windows[0];
            _typeGate = windows[1];
        }
        _admission = SpecialAbilityAdmission.TryCreate(_moduleBase,
            _legacy3889ProbeBuild && _slotOffset == 0x1370 && _activation.Entry - _moduleBase == 0x6F0540,
            _typeGate, out _admissionReport);
    }

    public SpecialAbilityUnlockEvidence InspectUnlock(uint modelHash) =>
        _admission?.Inspect(modelHash) ?? new(null, null, $"unlock-layout-unverified; stage={_admissionReport}; readOnly=True");

    public string LocatorEvidence =>
        $"edition={_edition}; candidateSource=SHVDN-Legacy; getter={Describe(_getter)}; " +
        $"slotOffset={(_slotOffset is int o ? $"0x{o:X}" : "unknown")}; indirect={_slotIndirect}; " +
        $"activationHelper={Describe(_activation)}; decoder={(_getterVerificationLength == 34 ? "guarded-slot" : _slotOffset.HasValue ? "leaf-slot" : "unverified")}; profilePointerLayout={(_typeGate.HasValue ? "code-matched" : "unverified")}; legacy3889HandlerProbe={_legacy3889ProbeBuild}; remainingMeterWrites=disabled; profileWrites=disabled; unlockLeaf={(_admission is not null ? "query-setter-matched" : "unavailable")}; unlockLayout={_admissionReport}";

    internal string ActivationCodeEvidence => _activationCodeEvidence.Report;
    internal string[] InspectMutationHandlers() => SpecialAbilityCodeProbe.DescribeLegacy3889Handlers(_moduleBase,
        _legacy3889ProbeBuild && _typeGate.HasValue && _slotOffset == 0x1370 &&
        _activation.Entry - _moduleBase == 0x6F0540);
    internal string? TakeProfileReport() => _profileProbe.TakeReport();
    internal Task StopAsync() => _profileProbe.StopAsync();

    private string Describe(CodeCandidate c) =>
        $"status={c.Status},matches={c.Matches},rva={Rva(c.Entry)},bytes={Convert.ToHexString(c.Bytes)}";

    private string Rva(nint p) => p == 0 || _moduleBase == 0 || !ModulePattern.Contains(p)
        ? "n/a" : $"0x{p - _moduleBase:X}";

    private CodeCandidate Locate(GameOperationMemoryProfile profile, GameLayoutKey key, int callOffset)
    {
        CodeCandidate direct = new(0, 0, "missing", []);
        foreach (string expression in profile.Candidates(key))
        {
            nint match = ModulePattern.FindUnique(expression, out int matches);
            CodeCandidate candidate = match == 0
                ? new(0, matches, matches > 1 ? "ambiguous" : "missing", []) : Inspect(match, callOffset, matches);
            if (candidate.Entry != 0)
            {
                profile.Accept(key, expression);
                return candidate;
            }
            if (direct.Matches == 0) direct = candidate;
        }
        nint found = _edition is LocalGameEdition.Legacy
            ? profile.FindGeneral(key, _memory, match => Inspect(match, callOffset, 1).Entry != 0) : 0;
        return found == 0 ? direct : Inspect(found, callOffset, 1);
    }

    private CodeCandidate Inspect(nint match, int callOffset, int matches)
    {
        if (!MemoryAccess.TryAdd(match, callOffset, out nint call) ||
            !ModulePattern.Contains(call, 5) || !_memory.IsExecutableRange(call, 5) ||
            _memory.ReadByte(call) is not { IsSuccess: true, Value: 0xE8 })
            return new(0, matches, "call-not-verified", []);
        LocalDataResult<nint> target = _memory.ResolveRipRelative(call, 1, 5);
        if (!target.IsSuccess || !ModulePattern.Contains(target.Value, CodeWindow) ||
            !_memory.IsExecutableRange(target.Value, CodeWindow) ||
            !MemoryAccess.TryReadBuffer(target.Value, CodeWindow, out byte[] bytes))
            return new(0, matches, "target-not-readable", []);
        return new(target.Value, matches, "code-candidate", bytes);
    }


    internal static bool IsGuardedSlotGetter(ReadOnlySpan<byte> code) =>
        code.Length >= 34 &&
        code[..7] is [0x83, 0xFA, 0x01, 0x77, 0x1A, 0x80, 0x3D] &&
        code.Slice(11, 15) is [0x00, 0x74, 0x05, 0x83, 0xFA, 0x01, 0x77, 0x0C, 0x48, 0x63, 0xC2, 0x48, 0x8B, 0x84, 0xC1] &&
        code.Slice(30, 4) is [0xC3, 0x33, 0xC0, 0xC3];

    internal static bool TryDecodePrimarySlot(ReadOnlySpan<byte> code, out int offset, out bool indirect)
    {
        offset = 0;
        indirect = false;
        if (IsGuardedSlotGetter(code))
        {
            offset = BinaryPrimitives.ReadInt32LittleEndian(code[26..]);
            return offset is >= 0x100 and <= 0x4000 && (offset & 7) == 0;
        }
        int i = 0;
        bool indexRax = false;
        if (code is [0x48, 0x63, 0xC2, ..] ||
            code is [0x48, 0x8B, 0xC2, ..])
        { i = 3; indexRax = true; }
        else if (code is [0x8B, 0xC2, ..])
        { i = 2; indexRax = true; }
        else if (code is [0x48, 0x63, 0xD2, ..]) i = 3;
        else if (code is [0x48, 0x89, 0xD0, ..])
        { i = 3; indexRax = true; }
        code = code[i..];
        byte sib = indexRax ? (byte)0xC1 : (byte)0xD1;
        if (i != 0 && code.Length >= 9 && code[0] == 0x48 && code[1] == 0x8B &&
            code[2] == 0x84 && code[3] == sib && code[8] == 0xC3)
        {

            offset = BinaryPrimitives.ReadInt32LittleEndian(code[4..]);
        }
        else if (i == 0 && code.Length >= 8 && code[0] == 0x48 && code[1] == 0x8B &&
            code[2] == 0x81 && code[7] == 0xC3)
        {

            offset = BinaryPrimitives.ReadInt32LittleEndian(code[3..]);
        }
        else if (i != 0 && code.Length >= 12 && code[0] == 0x48 && code[1] == 0x8B &&
            code[2] == 0x89 && code[7] == 0x48 && code[8] == 0x8B &&
            code[9] == 0x04 && code[10] == sib && code[11] == 0xC3)
        {

            offset = BinaryPrimitives.ReadInt32LittleEndian(code[3..]);
            indirect = true;
        }
        else return false;
        return offset is >= 0x100 and <= 0x4000 && (offset & 7) == 0;
    }

    public bool TryReadPrimaryType(int pedHandle, out int abilityType)
    {
        var sample = InspectPrimarySlot(pedHandle);
        abilityType = sample.AssignedType ?? -2;
        return sample.AssignedType.HasValue;
    }

    public SpecialAbilityMemoryEvidence InspectPrimarySlot(int pedHandle)
    {
        if (_slotOffset is not int offset)
            return Result(_getter.Matches > 1 ? SpecialAbilityMemoryStatus.GetterAmbiguous :
                _getter.Matches == 0 ? SpecialAbilityMemoryStatus.GetterMissing : SpecialAbilityMemoryStatus.GetterUnverified,
                "slot getter cannot be safely interpreted", "not-sampled");
        if (!MemoryAccess.TryReadBuffer(_getter.Entry, _getterVerificationLength, out byte[] currentCode) ||
            !currentCode.AsSpan().SequenceEqual(_getter.Bytes.AsSpan(0, _getterVerificationLength)))
            return Result(SpecialAbilityMemoryStatus.GetterUnverified, "getter bytes changed since initial scan", "not-sampled");
        if (_typeGate is not { } gate || _profileActivation is not { } activation ||
            !CodeUnchanged(gate) || !CodeUnchanged(activation))
            return Result(SpecialAbilityMemoryStatus.GetterUnverified, "profile type/warp instructions not verified; see ABILITY_GATE_CODE", "not-sampled");
        LocalDataResult<nint> ped = _entities.Resolve(pedHandle);
        if (!ped.IsSuccess || ped.Value == 0)
            return Result(SpecialAbilityMemoryStatus.PedUnavailable, $"entityResolver={ped.Status}", "not-sampled");
        if (!MemoryAccess.TryAdd(ped.Value, offset, out nint slot) || !TryReadSlot(slot, out nint instance))
            return Result(SpecialAbilityMemoryStatus.ReadRejected, "slot read rejected", "not-sampled");
        if (instance == 0)
        {
            if (!SameSlot(pedHandle, ped.Value, slot, instance))
                return Result(SpecialAbilityMemoryStatus.ReadRejected, "empty slot changed during sample", "not-sampled");
            return new(SpecialAbilityMemoryStatus.EmptyAssignmentVerified, null, null,
                $"slotOffset=0x{offset:X}; verified getter; primary slot null", "empty-slot") { AssignedType = -1 };
        }
        if (instance <= 0 || (instance & 7) != 0 || ModulePattern.Contains(instance) ||
            _memory.IsExecutableRange(instance, 1) || !MemoryAccess.TryReadBuffer(instance, InstanceWindow, out byte[] data))
            return Result(SpecialAbilityMemoryStatus.ReadRejected, "candidate instance not a readable non-code object", "not-sampled");
        nint profile = (nint)BinaryPrimitives.ReadInt64LittleEndian(data);
        if (profile <= 0 || (profile & 3) != 0 || _memory.IsExecutableRange(profile, 1) ||
            !MemoryAccess.TryReadBuffer(profile, 64, out byte[] row))
            return Result(SpecialAbilityMemoryStatus.ReadRejected, $"profile pointer read rejected; rva={Rva(profile)}", "not-sampled");
        int type = BinaryPrimitives.ReadInt32LittleEndian(row.AsSpan(60));
        string detail = $"slotOffset=0x{offset:X}; profileRva={Rva(profile)}; typeCandidate={type}; row={Convert.ToHexString(row)}; scalarWindow34to40={Convert.ToHexString(data.AsSpan(0x34, 12))}; instance=0x{instance:X}; profile=0x{profile:X}; instanceFlags6A6B={data[0x6A]:X2}/{data[0x6B]:X2}";
        if (!SpecialAbilityProfileProbe.MatchesAssignedProfile(row, type))
            return Result(SpecialAbilityMemoryStatus.InstanceCandidate, detail + "; profile fingerprint rejected", "unverified-profile");
        if (!SameSlot(pedHandle, ped.Value, slot, instance) ||
            !MemoryAccess.TryReadIntPtr(instance, out nint againProfile) || againProfile != profile ||
            !MemoryAccess.TryReadBuffer(profile, 64, out byte[] againRow) || !againRow.AsSpan().SequenceEqual(row))
            return Result(SpecialAbilityMemoryStatus.ReadRejected, "slot or profile changed during sample", "not-sampled");


        if (!MemoryAccess.TryReadBuffer(instance, InstanceWindow, out byte[] againData) ||
            BinaryPrimitives.ReadInt64LittleEndian(againData) != profile ||
            !SameSlot(pedHandle, ped.Value, slot, instance))
            return Result(SpecialAbilityMemoryStatus.ReadRejected, "instance changed before runtime resample", "not-sampled");
        float remaining = BinaryPrimitives.ReadSingleLittleEndian(againData.AsSpan(MeterOffset));
        float maximum = BinaryPrimitives.ReadSingleLittleEndian(againData.AsSpan(MaximumMeterOffset));
        detail += $"; runtimeResample34to40={Convert.ToHexString(againData.AsSpan(0x34, 12))}; runtimeResample60to70={Convert.ToHexString(againData.AsSpan(0x60, 16))}; flags6A6BSecond={againData[0x6A]:X2}/{againData[0x6B]:X2}; flagsStable={data.AsSpan(0x6A, 2).SequenceEqual(againData.AsSpan(0x6A, 2))}; meterWindowStable={data.AsSpan(0x34, 12).SequenceEqual(againData.AsSpan(0x34, 12))}";
        bool validMeter = float.IsFinite(remaining) && float.IsFinite(maximum) && maximum > 0 &&
            maximum <= 100000f && remaining >= 0 && remaining <= maximum + .01f;
        string context = $"type={type}; deactivate/foot/vehicleCandidates={row[12]}/{row[13]}/{row[14]}; minimumChargeCandidate={BinaryPrimitives.ReadInt32LittleEndian(row.AsSpan(8))}; profileFingerprint=matched; runtimeFlagMeaning=unverified; override=not-applied";
        return new(SpecialAbilityMemoryStatus.AssignmentVerified, validMeter ? remaining : null,
            validMeter ? maximum : null, detail, context) { AssignedType = type };
    }


    public bool TryMaintainPrimaryMeter(int pedHandle, int expectedType, bool activeMaintenance, out bool changed, out string evidence)
    {
        changed = false;
        evidence = "meter-memory-write-disabled-v3r9";
        return false;
    }

    private static bool HasUniqueSequence(ReadOnlySpan<byte> code, ReadOnlySpan<byte> pattern)
    {
        int at = code.IndexOf(pattern);
        return at >= 0 && code[(at+1)..].IndexOf(pattern) < 0;
    }

    private static bool CodeUnchanged(SpecialAbilityCodeProbe.CodeWindow window) =>
        MemoryAccess.TryReadBuffer(window.Entry, window.Bytes.Length, out byte[] now) &&
        now.AsSpan().SequenceEqual(window.Bytes);

    private bool TryReadSlot(nint slot, out nint instance)
    {
        if (!MemoryAccess.TryReadIntPtr(slot, out instance)) return false;
        return !_slotIndirect || instance == 0 || MemoryAccess.TryReadIntPtr(instance, out instance);
    }

    private bool SameSlot(int handle, nint expectedPed, nint slot, nint instance)
    {
        LocalDataResult<nint> confirmed = _entities.Resolve(handle);
        return confirmed.IsSuccess && confirmed.Value == expectedPed &&
            TryReadSlot(slot, out nint again) && again == instance;
    }

    private static SpecialAbilityMemoryEvidence Result(SpecialAbilityMemoryStatus status, string detail, string context) =>
        new(status, null, null, detail, context);
}


internal sealed class SpecialAbilityAdmission
{
    private static readonly byte[] QueryBytes = Convert.FromHexString("3B0DBE94650175078A05BE7EDE01C33B0DBF94650175078A05B07EDE01C33B0DC094650175078A05A27EDE01C38A056E8D1C02F6D81AC02205937EDE01C3");
    private static readonly byte[] SetterBytes = Convert.FromHexString("3B0DF69C630175078815F686DC01C33B0DF79C630175078815E886DC01C33B0DF89C630175078815DA86DC01C3803DA5951A020074160FB60DCB86DC010FB6C24584C00F45C8880DBC86DC01C3");
    private readonly nint _moduleBase, _leaf, _setter, _mode, _fallback;
    private readonly nint[] _hashes, _states;
    private readonly SpecialAbilityCodeProbe.CodeWindow _gate;
    private readonly string _pageEvidence;

    private SpecialAbilityAdmission(nint moduleBase, nint leaf, nint setter,
        nint[] hashes, nint[] states, nint mode, nint fallback,
        SpecialAbilityCodeProbe.CodeWindow gate, string pageEvidence)
    {
        _moduleBase = moduleBase; _leaf = leaf; _setter = setter;
        _hashes = hashes; _states = states; _mode = mode; _fallback = fallback;
        _gate = gate; _pageEvidence = pageEvidence;
    }

    internal static SpecialAbilityAdmission? TryCreate(nint moduleBase, bool buildMatched,
        SpecialAbilityCodeProbe.CodeWindow? gate, out string report)
    {
        report = "build-or-gate-unverified";
        if (!buildMatched || gate is not { } g ||
            g.Entry - moduleBase != 0x6F63A8 || g.Bytes.Length != 487)
            return null;
        ReadOnlySpan<byte> b = g.Bytes;
        ReadOnlySpan<byte> prefix = [0x48,0x8B,0x41,0x20,0x8B,0x48,0x18,0xE8];
        int i = b.IndexOf(prefix);
        report = "gate-call-shape-unverified";
        if (i < 0 || b[(i+1)..].IndexOf(prefix) >= 0 || b.Length < i+16 ||
            b.Slice(i+12,4) is not [0x84, 0xC0, 0x74, 0xC8] ||
            !MemoryAccess.TryAdd(g.Entry, i + 12L + BinaryPrimitives.ReadInt32LittleEndian(b.Slice(i+8,4)), out nint leaf) ||
            leaf - moduleBase != 0x71BDC4) return null;
        report = "query-code-unverified";
        if (!ReadCode(leaf, QueryBytes)) return null;
        report = "setter-code-unverified";
        if (!MemoryAccess.TryAdd(moduleBase, 0x73B58C, out nint setter) ||
            !ReadCode(setter, SetterBytes)) return null;
        var hashes = new nint[3]; var states = new nint[3];
        for (int row = 0; row < 3; ++row)
        {
            int p = row * 15;
            report = $"row-{row}-operand-unverified";
            if (!ResolveData(leaf, QueryBytes, p+2, p+6, 4, out hashes[row]) ||
                !ResolveData(leaf, QueryBytes, p+10, p+14, 1, out states[row]) ||
                !ResolveData(setter, SetterBytes, p+2, p+6, 4, out nint setterHash) ||
                !ResolveData(setter, SetterBytes, p+10, p+14, 1, out nint setterState) ||
                setterHash != hashes[row] || setterState != states[row]) return null;
        }
        report = "fallback-operand-unverified";


        if (!ResolveData(leaf, QueryBytes, 47, 51, 1, out nint mode) ||
            !ResolveData(leaf, QueryBytes, 57, 61, 1, out nint fallback) ||
            !ResolveData(setter, SetterBytes, 47, 52, 1, out nint setterMode) ||
            !ResolveData(setter, SetterBytes, 57, 61, 1, out nint setterRead) ||
            !ResolveData(setter, SetterBytes, 72, 76, 1, out nint setterWrite) ||
            setterMode != mode || setterRead != fallback || setterWrite != fallback) return null;
        HashSet<nint> all = [.. hashes, .. states, mode, fallback];
        report = "operand-alias-or-rva-mismatch";
        if (all.Count != 8 ||
            hashes[0] - moduleBase != 0x1D75288 ||
            hashes[1] - moduleBase != 0x1D75298 ||
            hashes[2] - moduleBase != 0x1D752A8 ||
            states[0] - moduleBase != 0x2503C90 ||
            states[1] - moduleBase != 0x2503C91 ||
            states[2] - moduleBase != 0x2503C92 ||
            mode - moduleBase != 0x28E4B65 ||
            fallback - moduleBase != 0x2503C94) return null;
        string pages = string.Join(",", all.Order().Select(x =>
            $"0x{x - moduleBase:X}:R={MemoryAccess.IsReadableRange(x,1)}/W={MemoryAccess.IsWritableRange(x,1)}/X={MemoryAccess.IsExecutableRange(x,1)}"));
        report = $"query-setter-operands-matched; pages={pages}";
        return new(moduleBase, leaf, setter, hashes, states, mode, fallback, g, pages);
    }

    private static bool ReadCode(nint address, byte[] expected) =>
        ModulePattern.Contains(address, expected.Length) &&
        MemoryAccess.IsExecutableRange(address, (nuint)expected.Length) &&
        MemoryAccess.TryReadBuffer(address, expected.Length, out byte[] actual) && actual.AsSpan().SequenceEqual(expected);

    private static bool ResolveData(nint entry, byte[] code, int displacementOffset,
        int instructionEnd, int size, out nint address)
    {
        address = 0;
        return MemoryAccess.TryAdd(entry, instructionEnd + (long)BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(displacementOffset,4)), out address) &&
            ModulePattern.Contains(address, size) && MemoryAccess.IsReadableRange(address, (nuint)size);
    }

    private bool TrySnapshot(out uint[] hashes, out byte[] states)
    {
        hashes = new uint[3]; states = new byte[5];
        for (int i = 0; i < 3; ++i)
            if (!MemoryAccess.TryReadUInt32(_hashes[i], out hashes[i]) ||
                !MemoryAccess.TryReadByte(_states[i], out states[i])) return false;
        return MemoryAccess.TryReadByte(_mode, out states[3]) && MemoryAccess.TryReadByte(_fallback, out states[4]);
    }

    internal SpecialAbilityUnlockEvidence Inspect(uint modelHash)
    {
        if (!ReadCode(_leaf, QueryBytes) || !ReadCode(_setter, SetterBytes) || !ReadCode(_gate.Entry, _gate.Bytes))
            return new(null,null,"unlock-query-or-setter-changed; readOnly=True");
        if (!TrySnapshot(out uint[] hashes, out byte[] states) || !TrySnapshot(out uint[] againHashes, out byte[] againStates))
            return new(null,null,"unlock-data-read-rejected; readOnly=True");
        string Rva(nint p) => $"0x{p - _moduleBase:X}";
        string rows = string.Join(",", Enumerable.Range(0,3).Select(i => $"{Rva(_hashes[i])}:0x{hashes[i]:X8}/{Rva(_states[i])}:{states[i]}"));
        string details = $"queryLeaf={Rva(_leaf)}; setterLeaf={Rva(_setter)}; rows={rows}; query=0x{modelHash:X8}; mode={Rva(_mode)}:{states[3]}; fallback={Rva(_fallback)}:{states[4]}; pages={_pageEvidence}; readOnly=True";
        if (!hashes.AsSpan().SequenceEqual(againHashes) || !states.AsSpan().SequenceEqual(againStates) ||
            !ReadCode(_leaf, QueryBytes) || !ReadCode(_setter, SetterBytes))
            return new(null,null,$"status=unlock-snapshot-unstable; {details}");
        if (!hashes.ToHashSet().SetEquals([0x0D7114C9u, 0x9B22DBAFu, 0x9B810FA2u]) ||
            states[0]>1 || states[1]>1 || states[2]>1 || states[4]>1)
            return new(null,null,$"status=unlock-data-domain-unverified; {details}");
        int row = Array.IndexOf(hashes, modelHash);
        bool mode = states[3] != 0;
        bool fallback = mode && states[4] != 0;
        bool predicted = row >= 0 ? states[row] != 0 : fallback;
        bool setterCanChange = row >= 0 || mode;
        return new(predicted,fallback,$"status=query-setter-data-verified; {details}; branch={(row>=0 ? $"row{row}" : "fallback")}; predicted={predicted}; predictedZero={fallback}; setterCanChange={setterCanChange}; setterNeedsSecondaryMode={row<0}")
        {
            MatchesModelRow = row >= 0,
            FallbackModeEnabled = mode,
            SetterCanChangeModel = setterCanChange
        };
    }
}


internal sealed class SpecialAbilityProfileProbe(nint moduleBase, int moduleSize)
{
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _stop = new();
    private Task<string>? _task;
    private bool _reported, _stopped;
    private const long MaximumBytes = 64L * 1024 * 1024;
    private const int MaximumMatches = 32;
    private static readonly byte[] ManagerAnchor = Convert.FromHexString("02000000050000000A00000001000000");
    private static readonly int[] Strides = [60, 64, 72, 80];
    private static readonly int[] HeaderSizes = [12, 16, 24];

    private readonly record struct Profile(int Duration, int Cap, float Warp, float Damage,
        float Defense, float Depletion, float Charge, string Fx, string OutFx, string Anim);


    private static readonly Profile[] Profiles =
    [
        new(30, 17, 0.325f, 1.0f, 1.0f, 0.67f, 2.0f, "DrivingFocus", "DrivingFocusOut", ""),
        new(30, 17, 0.8f, 2.0f, 1.0f, 0.67f, 2.0f, "REDMIST", "REDMISTOut", "melee@unarmed@streamed_core_psycho"),
        new(30, 17, 0.3f, 1.0f, 1.0f, 0.67f, 2.0f, "BulletTime", "BulletTimeOut", ""),
        new(30, 17, 1.0f, 5.0f, 1.0f, 0.67f, 2.0f, "BulletTime", "BulletTimeOut", ""),
        new(30, 12, 0.85f, 1.0f, 0.1f, 0.67f, 3.0f, "REDMIST", "REDMISTOut", "melee@unarmed@streamed_core_psycho"),
        new(30, 30, 1.0f, 1.0f, 0.6f, 1.0f, 1.0f, "CnC_CrookEnforcer_Special", "CnC_CrookEnforcer_SpecialOut", ""),
        new(20, 20, 1.0f, 1.0f, 1.0f, 1.0f, 1.0f, "CnC_CopTech_Special", "CnC_CopTech_SpecialOut", ""),
        new(30, 30, 1.0f, 1.0f, 1.0f, 1.0f, 1.0f, "CnC_CopOfficer_Special", "CnC_CopOfficer_SpecialOut", ""),
        new(8, 8, 1.0f, 1.0f, 1.0f, 1.0f, 1.0f, "CnC_CopOfficer_Vehicle", "CnC_CopOfficer_VehicleOut", ""),
        new(6, 6, 1.0f, 1.0f, 1.0f, 1.0f, 1.0f, "CnC_CrookHacker_Vehicle", "CnC_CrookHacker_VehicleOut", ""),
        new(1, 1, 1.0f, 1.0f, 1.0f, 1.0f, 1.0f, "CnC_CopTech_Vehicle", "", ""),
        new(1, 1, 1.0f, 1.0f, 1.0f, 1.0f, 1.0f, "CnC_CopTactical_Special", "", ""),
        new(8, 8, 1.0f, 1.0f, 1.0f, 1.0f, 1.0f, "CnC_CrookHacker_Special", "", ""),
        new(1, 1, 1.0f, 1.0f, 1.0f, 1.0f, 1.0f, "CnC_CrookEnforcer_Vehicle", "", ""),
        new(45, 45, 1.0f, 1.0f, 1.0f, 1.0f, 1.0f, "CnC_CrookFoot_Special", "", ""),
        new(10, 10, 1.0f, 1.0f, 1.0f, 1.0f, 1.0f, "CnC_CrookFoot_Vehicle", "", ""),
        new(1, 1, 1.0f, 1.0f, 1.0f, 1.0f, 1.0f, "CnC_CopTactical_VehicleOut", "", ""),
    ];

    internal string Status
    {
        get { lock (_gate) return _task is null ? "not-started" : _task.IsCompleted ? "completed" : "pending"; }
    }

    internal void Start()
    {
        lock (_gate)
        {
            if (_stopped || _task is not null) return;
            CancellationToken token = _stop.Token;
            _task = Task.Run(() => Scan(token), token);
        }
    }

    internal string? TakeReport()
    {
        lock (_gate)
        {
            if (_reported || _task is not { IsCompleted: true }) return null;
            _reported = true;
            return _task.IsCompletedSuccessfully ? _task.Result :
                $"status={(_task.IsCanceled ? "cancelled" : "faulted")}; error={_task.Exception?.GetBaseException().GetType().Name ?? "none"}; layoutCertified=false; writes=disabled";
        }
    }

    internal async Task StopAsync()
    {
        Task<string>? task;
        lock (_gate)
        {
            if (_stopped) return;
            _stopped = true;
            _stop.Cancel();
            task = _task;
        }
        try { if (task is not null) await task.ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (Exception) {   }
        finally { _stop.Dispose(); }
    }

    private string Scan(CancellationToken token)
    {
        HashSet<nint> markers = [];
        HashSet<(nint Table, int Stride)> tables = [];
        List<string> evidence = [];
        int anchorMatches = 0;
        var (Bytes, Complete) = MemoryAccess.ScanModuleData(moduleBase, moduleSize, MaximumBytes, segment =>
        {
            ReadOnlySpan<byte> bytes = segment.Bytes;
            int position = 0;
            while (position <= bytes.Length - ManagerAnchor.Length)
            {
                token.ThrowIfCancellationRequested();
                int next = bytes[position..].IndexOf(ManagerAnchor);
                if (next < 0) break;
                position += next;
                if (MemoryAccess.TryAdd(segment.BaseAddress, position, out nint anchor) &&
                    (anchor & 3) == 0 && markers.Add(anchor))
                {
                    anchorMatches++;
                    if (anchorMatches > MaximumMatches) return false;
                    InspectManager(anchor, tables, evidence);
                }
                position++;
            }
            return true;
        }, token);
        return $"status={(tables.Count == 1 ? "single-manager-table-candidate" : tables.Count > 1 ? "ambiguous" : "not-found")}; " +
            $"moduleDataBytes={Bytes}; coverageComplete={Complete}; managerAnchors={anchorMatches}; tables={tables.Count}; " +
            $"{string.Join(" | ", evidence)}; layoutCertified=false; engineReferenceVerified=false; writes=disabled";
    }

    private void InspectManager(nint anchor, HashSet<(nint Table, int Stride)> tables, List<string> evidence)
    {
        if (!MemoryAccess.TryReadBuffer(anchor, 36, out byte[] tail) || !MatchesManagerTail(tail)) return;
        foreach (int header in HeaderSizes)
        {
            if (!MemoryAccess.TryAdd(anchor, -header, out nint manager) ||
                !ModulePattern.Contains(manager, header + 36) ||
                !MemoryAccess.TryReadBuffer(manager, header, out byte[] array)) continue;
            nint table = (nint)BinaryPrimitives.ReadInt64LittleEndian(array);
            int count = BinaryPrimitives.ReadUInt16LittleEndian(array.AsSpan(8));
            int capacity = BinaryPrimitives.ReadUInt16LittleEndian(array.AsSpan(10));
            if (count != Profiles.Length || capacity < count || capacity > 4096 || table <= 0 ||
                (table & 3) != 0 || MemoryAccess.IsExecutableRange(table, 1)) continue;
            foreach (int stride in Strides)
            {
                int size = count * stride;
                if (!MemoryAccess.TryReadBuffer(table, size, out byte[] data) ||
                    !MatchesTable(data, stride, out int hashMatches)) continue;

                if (!MemoryAccess.TryReadBuffer(manager, header, out byte[] again) ||
                    !again.AsSpan().SequenceEqual(array) ||
                    !MemoryAccess.TryReadBuffer(anchor, 36, out byte[] tailAgain) ||
                    !tailAgain.AsSpan().SequenceEqual(tail) ||
                    !MemoryAccess.TryReadBuffer(table, size, out byte[] tableAgain) ||
                    !tableAgain.AsSpan().SequenceEqual(data) || !tables.Add((table, stride))) continue;
                if (evidence.Count >= 4) continue;
                string[] rows = new string[count];
                for (int i = 0; i < count; i++)
                {
                    int p = i * stride;
                    rows[i] = $"{i}:min={BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(p+8))},flags={data[p+12]}/{data[p+13]}/{data[p+14]}";
                }
                evidence.Add($"managerRva=0x{manager - moduleBase:X}; headerCandidate={header}; count={count}; capacity={capacity}; stride={stride}; numericRows={count}; nonemptyNameHashes={hashMatches}/{ExpectedHashes}; rows=[{string.Join(",", rows)}]");
            }
        }
    }

    internal static bool MatchesManagerTail(ReadOnlySpan<byte> tail) => tail.Length >= 36 &&
        tail[..16].SequenceEqual(ManagerAnchor) &&
        BinaryPrimitives.ReadInt32LittleEndian(tail[16..]) is >= 0 and <= 8 &&
        Near(tail[20..], .2f) && Near(tail[24..], 1f) && Near(tail[28..], .15f) && Near(tail[32..], 2.5f);

    private static int ExpectedHashes => Profiles.Sum(p => (p.Fx.Length > 0 ? 1 : 0) + (p.OutFx.Length > 0 ? 1 : 0) + (p.Anim.Length > 0 ? 1 : 0));

    internal static bool MatchesTable(ReadOnlySpan<byte> bytes, int stride, out int hashMatches)
    {
        hashMatches = 0;
        if (stride is not (60 or 64 or 72 or 80) || bytes.Length < Profiles.Length * stride) return false;
        for (int i = 0; i < Profiles.Length; i++)
        {
            ReadOnlySpan<byte> row = bytes.Slice(i * stride, stride);
            Profile p = Profiles[i];
            if (BinaryPrimitives.ReadInt32LittleEndian(row) != p.Duration ||
                BinaryPrimitives.ReadInt32LittleEndian(row[4..]) != p.Cap ||
                row[12] > 1 || row[13] > 1 || row[14] > 1 ||
                !Near(row[16..], p.Warp) || !Near(row[20..], p.Damage) || !Near(row[24..], p.Defense) ||
                !Near(row[40..], p.Depletion) || !Near(row[44..], p.Charge)) return false;
            if (p.Fx.Length != 0 && BinaryPrimitives.ReadUInt32LittleEndian(row[48..]) == Hash(p.Fx)) hashMatches++;
            if (p.OutFx.Length != 0 && BinaryPrimitives.ReadUInt32LittleEndian(row[52..]) == Hash(p.OutFx)) hashMatches++;
            if (p.Anim.Length != 0 && BinaryPrimitives.ReadUInt32LittleEndian(row[56..]) == Hash(p.Anim)) hashMatches++;
        }
        return true;
    }


    internal static bool MatchesAssignedProfile(ReadOnlySpan<byte> row, int type)
    {
        if (row.Length < 64 || type < 0 || type >= Profiles.Length ||
            BinaryPrimitives.ReadInt32LittleEndian(row[60..]) != type) return false;
        Profile p = Profiles[type];
        return BinaryPrimitives.ReadInt32LittleEndian(row) == p.Duration &&
            BinaryPrimitives.ReadInt32LittleEndian(row[4..]) == p.Cap &&
            row[12] <= 1 && row[13] <= 1 && row[14] <= 1 &&
            Near(row[16..], p.Warp) && Near(row[20..], p.Damage) && Near(row[24..], p.Defense) &&
            Near(row[40..], p.Depletion) && Near(row[44..], p.Charge) &&
            BinaryPrimitives.ReadUInt32LittleEndian(row[48..]) == Hash(p.Fx) &&
            (p.OutFx.Length == 0 || BinaryPrimitives.ReadUInt32LittleEndian(row[52..]) == Hash(p.OutFx)) &&
            (p.Anim.Length == 0 || BinaryPrimitives.ReadUInt32LittleEndian(row[56..]) == Hash(p.Anim));
    }

    private static bool Near(ReadOnlySpan<byte> bytes, float expected) =>
        MathF.Abs(BinaryPrimitives.ReadSingleLittleEndian(bytes) - expected) <= .00001f;

    private static uint Hash(string text)
    {
        unchecked
        {
            uint hash = 0;
            foreach (char c in text)
            {
                hash += char.ToLowerInvariant(c);
                hash += hash << 10;
                hash ^= hash >> 6;
            }
            hash += hash << 3;
            hash ^= hash >> 11;
            hash += hash << 15;
            return hash;
        }
    }
}