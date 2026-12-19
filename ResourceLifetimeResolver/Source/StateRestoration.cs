using System.Runtime.InteropServices;

using CommunityScriptHookVDotNetCore.Source;

namespace ResourceLifetimeResolver.Source;

internal sealed class NativeResourceOperations(IManualNativeInvoker native, ISpecialAbilityAssignmentReader? reader)
{
    private const ulong DoesEntityExist = 0x7239B21A38F536BA;

    private const ulong RequestMovieInstance = 0xC514489CFB8AF806;
    private const ulong ReleaseMovie = 0x1D132D614DD86811;
    private const ulong GetSoundId = 0x430386FE9BF80B45;
    private const ulong StopSound = 0xA3B0C41BA5CC0BB5;
    private const ulong ReleaseSound = 0x353FC880830B88FA;

    private const ulong RequestTexture = 0xDFA2EF8E04127DD5;
    private const ulong ReleaseTexture = 0xBE2CACCF5A8AA805;

    internal bool TryRequestTexture(string dictionary)
    {
        nint address = Marshal.StringToCoTaskMemUTF8(dictionary);
        try
        {
            return native.InvokeRaw(RequestTexture,
                [unchecked((ulong)(nuint)address), 0], 0)
                .Status is RawNativeCallStatus.Success;
        }
        finally
        {
            Marshal.FreeCoTaskMem(address);
        }
    }

    internal bool TryReleaseTexture(string dictionary)
    {
        nint address = Marshal.StringToCoTaskMemUTF8(dictionary);
        try
        {
            return native.InvokeRaw(ReleaseTexture,
                [unchecked((ulong)(nuint)address)], 0)
                .Status is RawNativeCallStatus.Success;
        }
        finally
        {
            Marshal.FreeCoTaskMem(address);
        }
    }

    internal int AcquireMovie(string name)
    {
        nint address = Marshal.StringToCoTaskMemUTF8(name);
        try
        {
            return ReadHandle(native.InvokeRaw(RequestMovieInstance,
                [unchecked((ulong)(nuint)address)], 1), minimum: 1);
        }
        finally { Marshal.FreeCoTaskMem(address); }
    }

    internal int AcquireSound() => ReadHandle(native.InvokeRaw(GetSoundId, [], 1), 0);

    private static int ReadHandle(RawNativeCallResult result, int minimum)
    {
        if (result.Status is not RawNativeCallStatus.Success || result.Results.Length == 0 ||
            unchecked((int)result.Results[0]) < minimum)
            throw new InvalidOperationException($"Native resource unavailable: {result.Status}.");
        return unchecked((int)result.Results[0]);
    }

    internal bool ReleaseNative(bool movie, int handle)
    {
        if (!movie)
        {
            var stopped = native.InvokeRaw(StopSound, [unchecked((uint)handle)], 0);
            var released = native.InvokeRaw(ReleaseSound, [unchecked((uint)handle)], 0);
            return stopped.Status is RawNativeCallStatus.Success &&
                released.Status is RawNativeCallStatus.Success;
        }
        nint address = Marshal.AllocHGlobal(sizeof(int));
        try
        {
            Marshal.WriteInt32(address, handle);
            return native.InvokeRaw(ReleaseMovie, [unchecked((ulong)(nuint)address)], 0)
                .Status is RawNativeCallStatus.Success;
        }
        finally { Marshal.FreeHGlobal(address); }
    }

    private const ulong PlayerId = 0x4F8644AF03D0E0D6;
    private const ulong PlayerPedId = 0xD80958FC74E988A6;
    private const ulong GetEntityModel = 0x9F47B058362C84B5;
    private const ulong NetworkIsInSession = 0xCA97246103B63917;
    private const ulong NetworkIsSessionActive = 0xD83C2B94E7508980;
    private const ulong NetworkIsGameInProgress = 0x10FAB35428CCC9D7;
    private const ulong IsSpecialAbilityActive = 0x3E5F7FC85D854E15;
    private const ulong SpecialAbilityDeactivateFast = 0x9CB5CE07A3968D5A;

    private const ulong SetSpecialAbilityMp = 0xB214D570EAD7F81A;
    private const ulong SpecialAbilityLock = 0x6A09D0D590A47D13;
    private const ulong IsSpecialAbilityUnlocked = 0xC6017F6A6CDFA694;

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
            if (!TryReadAbilityNative(IsSpecialAbilityUnlocked, [0], out ulong value)) return false;
            unlocked = value != 0;
        }
        if (!CanTrackSpecialAbility(player, ped, model) ||
            !TryReadAssignment(ped, out int again) || again != original) return false;
        bool? modelUnlocked = TryReadAbilityNative(IsSpecialAbilityUnlocked, [model], out ulong modelValue)
            ? modelValue != 0 : null;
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
            !TryReadAbilityNative(IsSpecialAbilityActive, [unchecked((uint)player), 0], out ulong active))
            return ScriptSpecialAbilityLeaseState.ReleasePending;
        if (!TryReadAssignment(ped, out int current))
            return ScriptSpecialAbilityLeaseState.ReleasePending;
        if (current != state.OriginalType && current != state.SelectedType)
            return ScriptSpecialAbilityLeaseState.Failed;
        if (active != 0 && !state.ActivationRequested)
            return ScriptSpecialAbilityLeaseState.Failed;

        if (current == state.SelectedType)
        {
            if (!deactivationIssued && (state.ActivationRequested || active != 0))
            {
                if (native.InvokeRaw(SpecialAbilityDeactivateFast, [unchecked((uint)player), 0], 0)
                    .Status is not RawNativeCallStatus.Success) return ScriptSpecialAbilityLeaseState.ReleasePending;
                deactivationIssued = true;
                return ScriptSpecialAbilityLeaseState.ReleasePending;
            }
            if (active != 0) return ScriptSpecialAbilityLeaseState.ReleasePending;
        }
        else if (active != 0)
            return ScriptSpecialAbilityLeaseState.Failed;

        if (state.AssignmentRequested && current != state.OriginalType)
        {
            if (!assignmentRestoreIssued)
            {
                if (native.InvokeRaw(SetSpecialAbilityMp,
                        [unchecked((uint)player), unchecked((ulong)(long)state.OriginalType), 0], 0)
                    .Status is not RawNativeCallStatus.Success) return ScriptSpecialAbilityLeaseState.ReleasePending;
                assignmentRestoreIssued = true;
            }
            return ScriptSpecialAbilityLeaseState.ReleasePending;
        }
        if (current != state.OriginalType) return ScriptSpecialAbilityLeaseState.Failed;
        if (state.AssignmentRequested && state.OriginalZeroUnlocked is bool originalUnlock)
        {
            if (!TryReadAbilityNative(IsSpecialAbilityUnlocked, [0], out ulong unlocked))
                return ScriptSpecialAbilityLeaseState.ReleasePending;
            if ((unlocked != 0) != originalUnlock)
            {
                if (originalUnlock) return ScriptSpecialAbilityLeaseState.Failed;
                if (!unlockRestoreIssued)
                {
                    if (native.InvokeRaw(SpecialAbilityLock, [0, 1], 0)
                        .Status is not RawNativeCallStatus.Success) return ScriptSpecialAbilityLeaseState.ReleasePending;
                    unlockRestoreIssued = true;
                }
                return ScriptSpecialAbilityLeaseState.ReleasePending;
            }
        }
        if (!RestoreModelUnlock(model, state, ref modelUnlockRestoreIssued))
            return ScriptSpecialAbilityLeaseState.ReleasePending;
        return CheckAbilityTarget(player, ped, model) is AbilityTargetStatus.Matches &&
            TryReadAssignment(ped, out int restored) && restored == state.OriginalType &&
            TryReadAbilityNative(IsSpecialAbilityActive, [unchecked((uint)player), 0], out ulong stillActive) && stillActive == 0
            ? ScriptSpecialAbilityLeaseState.Released : ScriptSpecialAbilityLeaseState.ReleasePending;
    }

    private bool RestoreModelUnlock(uint model, NativeResourceLedger.AssignmentState state, ref bool issued)
    {
        if (!state.ModelUnlockRequested) return true;
        if (state.OriginalModelUnlocked != false ||
            !TryReadAbilityNative(IsSpecialAbilityUnlocked, [model], out ulong current)) return false;
        if (current == 0)
        {
            if (state.ModelUnlockBaselineObserved) return true;
            state.ModelUnlockBaselineObserved = true;
            return false;
        }
        state.ModelUnlockBaselineObserved = false;
        if (!issued && native.InvokeRaw(SpecialAbilityLock, [model, 0], 0).Status is RawNativeCallStatus.Success)
            issued = true;
        return false;
    }

    internal bool CanTrackSpecialAbility(int player, int ped, uint model)
    {
        return CheckAbilityTarget(player, ped, model) is AbilityTargetStatus.Matches &&
            TryReadAbilityNative(IsSpecialAbilityActive, [unchecked((uint)player), 0], out ulong active) &&
            active == 0;
    }

    internal ScriptSpecialAbilityLeaseState ReleaseSpecialAbility(int player, int ped, uint model, ref bool deactivationIssued)
    {
        AbilityTargetStatus target = CheckAbilityTarget(player, ped, model);
        if (target is AbilityTargetStatus.Changed)
            return ScriptSpecialAbilityLeaseState.TargetChanged;
        if (target is not AbilityTargetStatus.Matches)
            return ScriptSpecialAbilityLeaseState.ReleasePending;

        if (!deactivationIssued)
        {
            RawNativeCallResult result = native.InvokeRaw(SpecialAbilityDeactivateFast,
                [unchecked((uint)player), 0], 0);
            if (result.Status is not RawNativeCallStatus.Success)
                return ScriptSpecialAbilityLeaseState.ReleasePending;
            deactivationIssued = true;
            return ScriptSpecialAbilityLeaseState.ReleasePending;
        }
        if (!TryReadAbilityNative(IsSpecialAbilityActive, [unchecked((uint)player), 0], out ulong active) || active != 0)
            return ScriptSpecialAbilityLeaseState.ReleasePending;

        return ScriptSpecialAbilityLeaseState.Released;
    }

    private enum AbilityTargetStatus { Unavailable, Changed, Matches }

    private AbilityTargetStatus CheckAbilityTarget(int player, int ped, uint model)
    {
        if (!TryReadAbilityNative(NetworkIsInSession, [], out ulong inSession) ||
            !TryReadAbilityNative(NetworkIsSessionActive, [], out ulong sessionActive) ||
            !TryReadAbilityNative(NetworkIsGameInProgress, [], out ulong gameInProgress))
            return AbilityTargetStatus.Unavailable;
        if (inSession != 0 || sessionActive != 0 || gameInProgress != 0)
            return AbilityTargetStatus.Unavailable;
        if (!TryReadAbilityNative(PlayerId, [], out ulong currentPlayer) ||
            !TryReadAbilityNative(PlayerPedId, [], out ulong currentPed) ||
            unchecked((int)currentPed) <= 0)
            return AbilityTargetStatus.Unavailable;
        if (unchecked((int)currentPlayer) != player || unchecked((int)currentPed) != ped)
            return AbilityTargetStatus.Changed;
        if (!TryExists(ped, out bool exists) || !exists ||
            !TryReadAbilityNative(GetEntityModel, [unchecked((uint)ped)], out ulong currentModel))
            return AbilityTargetStatus.Unavailable;
        return unchecked((uint)currentModel) == model
            ? AbilityTargetStatus.Matches : AbilityTargetStatus.Changed;
    }

    private bool TryReadAbilityNative(ulong hash, IReadOnlyList<ulong> args, out ulong value)
    {
        RawNativeCallResult result = native.InvokeRaw(hash, args, 1);
        value = result.Results.Length == 0 ? 0 : result.Results[0];
        return result.Status is RawNativeCallStatus.Success && result.Results.Length > 0;
    }

    private bool TryExists(int handle, out bool exists)
    {
        RawNativeCallResult result = native.InvokeRaw(
            DoesEntityExist,
            [unchecked((uint)handle)],
            1);
        exists = result.Results.Length > 0 && result.Results[0] != 0;
        return result.Status is RawNativeCallStatus.Success &&
            result.Results.Length > 0;
    }
}