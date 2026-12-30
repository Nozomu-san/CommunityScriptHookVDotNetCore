using Alloc8orStandardNatives.Source;
using CommunityScriptHookVDotNetCore.Source;

namespace ResourceLifetimeResolver.Source;

internal sealed class NativeResourceOperations(IKnownNativeInvoker natives, ISpecialAbilityAssignmentReader? reader)
{
    internal static SharedApplyResult Apply(Action native)
    {
        using var untracked = ScriptResourceContext.Suspend();
        try
        {
            native();
            return SharedApplyResult.Applied;
        }
        catch (NativeExecutionException exception) when (exception.ReachedGame) { return SharedApplyResult.Unverified; }
        catch (InvalidOperationException) { return SharedApplyResult.Rejected; }
    }

    private static bool Try(Action native) => Apply(native) is SharedApplyResult.Applied;

    private static bool TryRead<T>(Func<T> native, out T value)
    {
        T result = default!;
        bool success = Try(() => result = native());
        value = result;
        return success;
    }

    private static bool Test(Func<bool> native) => TryRead(native, out bool value) && value;

    private bool TryByReference(string name, NativeAbiType type, int handle) =>
        Try(() => natives.Invoke(name, [KnownNativeArgument.Output(new(type, unchecked((uint)handle)))]));

    internal static bool TryRequestTexture(string dictionary) =>
        Try(() => StandardNatives.REQUEST_STREAMED_TEXTURE_DICT(dictionary, false));

    internal static bool TryReleaseTexture(string dictionary) =>
        Try(() => StandardNatives.SET_STREAMED_TEXTURE_DICT_AS_NO_LONGER_NEEDED(dictionary));

    internal static int AcquireMovie(string name) =>
        Acquire(() => StandardNatives.REQUEST_SCALEFORM_MOVIE_INSTANCE(name), minimum: 1);

    internal static int AcquireSound() => Acquire(StandardNatives.GET_SOUND_ID, minimum: 0);

    private static int Acquire(Func<int> native, int minimum) =>
        TryRead(native, out int handle) && handle >= minimum ? handle
            : throw new InvalidOperationException("Native resource unavailable.");

    private bool ReleaseMovie(int handle) =>
        TryByReference("SET_SCALEFORM_MOVIE_AS_NO_LONGER_NEEDED", NativeAbiType.Int32Pointer, handle);

    internal bool ReleaseTracked(TrackedHandleKind kind, int handle)
    {
        switch (kind)
        {
            case TrackedHandleKind.Movie:
                return ReleaseMovie(handle);
            case TrackedHandleKind.Blip:
                return !Test(() => StandardNatives.DOES_BLIP_EXIST(new(handle))) ||
                    TryByReference("REMOVE_BLIP", NativeAbiType.BlipPointer, handle);
            case TrackedHandleKind.Camera:
                Cam camera = new(handle);
                if (!Test(() => StandardNatives.DOES_CAM_EXIST(camera))) return true;
                if (Test(() => StandardNatives.IS_CAM_RENDERING(camera)))
                    Try(() => StandardNatives.RENDER_SCRIPT_CAMS(false, false, 0, true, false, default));
                return Try(() => StandardNatives.DESTROY_CAM(camera, false));
            case TrackedHandleKind.Fire:
                return !Test(() => StandardNatives.DOES_ENTITY_EXIST(new(handle))) ||
                    Try(() => StandardNatives.STOP_ENTITY_FIRE(new(handle)));
            case TrackedHandleKind.AiWeaponDamage:
                return Try(StandardNatives.RESET_AI_WEAPON_DAMAGE_MODIFIER);
            default:
                return !Test(() => StandardNatives.DOES_PARTICLE_FX_LOOPED_EXIST(handle)) ||
                    Try(() => StandardNatives.REMOVE_PARTICLE_FX(handle, false));
        }
    }

    internal bool ReleaseNative(bool movie, int handle)
    {
        if (movie) return ReleaseMovie(handle);
        bool stopped = Try(() => StandardNatives.STOP_SOUND(handle));
        return Try(() => StandardNatives.RELEASE_SOUND_ID(handle)) && stopped;
    }

    private static bool TryReadActive(int player, out bool active) =>
        TryRead(() => StandardNatives.IS_SPECIAL_ABILITY_ACTIVE(new(player), default), out active);

    private static bool TryReadUnlocked(uint model, out bool unlocked) =>
        TryRead(() => StandardNatives.IS_SPECIAL_ABILITY_UNLOCKED(model), out unlocked);

    private static bool TryDeactivate(int player) =>
        Try(() => StandardNatives.SPECIAL_ABILITY_DEACTIVATE_FAST(new(player), default));

    private bool TryReadAssignment(int ped, out int type)
    {
        type = -2;
        return reader is not null &&
            reader.TryReadPrimaryType(ped, out type) && type is >= -1 and <= 16;
    }

    internal bool TryCaptureSpecialAbilityAssignment(int player, int ped, uint model,
        int selected, out NativeResourceLedger.AssignmentState? assignment)
    {
        assignment = null;
        if (!CanTrackSpecialAbility(player, ped, model) || !TryReadAssignment(ped, out int original))
            return false;
        bool? unlocked = null;
        if (original != selected)
        {
            if (!TryReadUnlocked(0, out bool value)) return false;
            unlocked = value;
        }
        if (!CanTrackSpecialAbility(player, ped, model) ||
            !TryReadAssignment(ped, out int again) || again != original) return false;
        bool? modelUnlocked = TryReadUnlocked(model, out bool modelValue)
            ? modelValue : null;
        if (!CanTrackSpecialAbility(player, ped, model) || !TryReadAssignment(ped, out int final) || final != original)
            return false;
        assignment = new(original, selected, unlocked, modelUnlocked);
        return true;
    }

    internal ScriptSpecialAbilityLeaseState ReleaseSelectedSpecialAbility(int player, int ped, uint model,
        NativeResourceLedger.AssignmentState state, ref bool deactivationIssued,
        ref bool assignmentRestoreIssued, ref bool unlockRestoreIssued, ref bool modelUnlockRestoreIssued)
    {
        if (!state.AssignmentRequested && !state.ActivationRequested && !state.ModelUnlockRequested)
            return ScriptSpecialAbilityLeaseState.Released;
        AbilityTargetStatus target = CheckAbilityTarget(player, ped, model);
        if (target is AbilityTargetStatus.Changed)
        {
            if (!RestoreModelUnlock(model, state, ref modelUnlockRestoreIssued))
                return ScriptSpecialAbilityLeaseState.ReleasePending;
            return state.AssignmentRequested ? ScriptSpecialAbilityLeaseState.Failed : ScriptSpecialAbilityLeaseState.TargetChanged;
        }
        if (target is not AbilityTargetStatus.Matches ||
            !TryReadActive(player, out bool active))
            return ScriptSpecialAbilityLeaseState.ReleasePending;
        if (!TryReadAssignment(ped, out int current))
            return ScriptSpecialAbilityLeaseState.ReleasePending;
        if (current != state.OriginalType && current != state.SelectedType)
            return ScriptSpecialAbilityLeaseState.Failed;
        if (active && !state.ActivationRequested)
            return ScriptSpecialAbilityLeaseState.Failed;

        if (current == state.SelectedType)
        {
            if (!deactivationIssued && (state.ActivationRequested || active))
            {
                if (!TryDeactivate(player)) return ScriptSpecialAbilityLeaseState.ReleasePending;
                deactivationIssued = true;
                return ScriptSpecialAbilityLeaseState.ReleasePending;
            }
            if (active) return ScriptSpecialAbilityLeaseState.ReleasePending;
        }
        else if (active)
            return ScriptSpecialAbilityLeaseState.Failed;

        if (state.AssignmentRequested && current != state.OriginalType)
        {
            if (!assignmentRestoreIssued)
            {
                if (!Try(() => StandardNatives.SET_SPECIAL_ABILITY_MP(new(player), state.OriginalType, default))) return ScriptSpecialAbilityLeaseState.ReleasePending;
                assignmentRestoreIssued = true;
            }
            return ScriptSpecialAbilityLeaseState.ReleasePending;
        }
        if (current != state.OriginalType) return ScriptSpecialAbilityLeaseState.Failed;
        if (state.AssignmentRequested && state.OriginalZeroUnlocked is bool originalUnlock)
        {
            if (!TryReadUnlocked(0, out bool unlocked))
                return ScriptSpecialAbilityLeaseState.ReleasePending;
            if (unlocked != originalUnlock)
            {
                if (originalUnlock) return ScriptSpecialAbilityLeaseState.Failed;
                if (!unlockRestoreIssued)
                {
                    if (!Try(() => StandardNatives.SPECIAL_ABILITY_LOCK(0u, new(1)))) return ScriptSpecialAbilityLeaseState.ReleasePending;
                    unlockRestoreIssued = true;
                }
                return ScriptSpecialAbilityLeaseState.ReleasePending;
            }
        }
        if (!RestoreModelUnlock(model, state, ref modelUnlockRestoreIssued))
            return ScriptSpecialAbilityLeaseState.ReleasePending;
        return CheckAbilityTarget(player, ped, model) is AbilityTargetStatus.Matches &&
            TryReadAssignment(ped, out int restored) && restored == state.OriginalType &&
            TryReadActive(player, out bool stillActive) && !stillActive
            ? ScriptSpecialAbilityLeaseState.Released : ScriptSpecialAbilityLeaseState.ReleasePending;
    }

    private static bool RestoreModelUnlock(uint model, NativeResourceLedger.AssignmentState state, ref bool issued)
    {
        if (!state.ModelUnlockRequested) return true;
        if (state.OriginalModelUnlocked != false ||
            !TryReadUnlocked(model, out bool current)) return false;
        if (!current)
        {
            if (state.ModelUnlockBaselineObserved) return true;
            state.ModelUnlockBaselineObserved = true;
            return false;
        }
        state.ModelUnlockBaselineObserved = false;
        if (!issued && Try(() => StandardNatives.SPECIAL_ABILITY_LOCK(model, default)))
            issued = true;
        return false;
    }

    internal static bool CanTrackSpecialAbility(int player, int ped, uint model) =>
        CheckAbilityTarget(player, ped, model) is AbilityTargetStatus.Matches &&
        TryReadActive(player, out bool active) && !active;

    internal static ScriptSpecialAbilityLeaseState ReleaseSpecialAbility(int player, int ped, uint model, ref bool deactivationIssued)
    {
        AbilityTargetStatus target = CheckAbilityTarget(player, ped, model);
        if (target is AbilityTargetStatus.Changed)
            return ScriptSpecialAbilityLeaseState.TargetChanged;
        if (target is not AbilityTargetStatus.Matches)
            return ScriptSpecialAbilityLeaseState.ReleasePending;

        if (!deactivationIssued)
        {
            if (!TryDeactivate(player))
                return ScriptSpecialAbilityLeaseState.ReleasePending;
            deactivationIssued = true;
            return ScriptSpecialAbilityLeaseState.ReleasePending;
        }
        if (!TryReadActive(player, out bool active) || active)
            return ScriptSpecialAbilityLeaseState.ReleasePending;

        return ScriptSpecialAbilityLeaseState.Released;
    }

    private enum AbilityTargetStatus { Unavailable, Changed, Matches }

    private static AbilityTargetStatus CheckAbilityTarget(int player, int ped, uint model)
    {
        if (!TryRead(StandardNatives.NETWORK_IS_IN_SESSION, out bool inSession) ||
            !TryRead(StandardNatives.NETWORK_IS_SESSION_ACTIVE, out bool sessionActive) ||
            !TryRead(StandardNatives.NETWORK_IS_GAME_IN_PROGRESS, out bool gameInProgress) ||
            inSession || sessionActive || gameInProgress)
            return AbilityTargetStatus.Unavailable;
        if (!TryRead(StandardNatives.PLAYER_ID, out Player currentPlayer) ||
            !TryRead(StandardNatives.PLAYER_PED_ID, out Ped currentPed) || currentPed.Value <= 0)
            return AbilityTargetStatus.Unavailable;
        if (currentPlayer.Value != player || currentPed.Value != ped)
            return AbilityTargetStatus.Changed;
        if (!Test(() => StandardNatives.DOES_ENTITY_EXIST(new(ped))) ||
            !TryRead(() => StandardNatives.GET_ENTITY_MODEL(new(ped)), out uint currentModel))
            return AbilityTargetStatus.Unavailable;
        return currentModel == model ? AbilityTargetStatus.Matches : AbilityTargetStatus.Changed;
    }
}