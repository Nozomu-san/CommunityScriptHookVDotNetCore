using System.Globalization;
using System.Diagnostics;
using System.Numerics;
using Alloc8orStandardNatives.Source;
using CommunityScriptHookVDotNetCore.Source;
using NativeEntity = Alloc8orStandardNatives.Source.Entity;

namespace StandardGameOperations.Source;

public enum PhoneSkin
{
    IFruit = 0,
    Facade = 1,
    Badger = 2
}

public enum PhoneObservationState
{
    Blocked,
    Hidden,
    Transitioning,
    TargetPending,
    TargetReady
}

public enum PhonePositionEvidence
{
    NotInspected,
    Unavailable,
    NoModelOrUnknown,
    NearHidden,
    NearShown,
    Other
}

public sealed record PhoneProbe(
    string Edition,
    int Build,
    int Ped,
    bool Human,
    PhoneSkin Skin,
    int FlashhandThreads,
    int ControllerThreads,
    bool PhoneVisible,
    bool PhoneTask,
    int? RenderId,
    bool CanDraw,
    string Detail,
    string MovieName,
    LoadedMovieStatus MovieStatus,
    int? MovieHandle,
    bool CanInitiate,
    string InitiateDetail,
    PhoneObservationState State,
    bool RenderQueried,
    bool MovieInspected,
    bool OpenControlEnabled,
    bool StockCallActive,
    string? StockApplication,
    bool StockAppsInspected,
    bool NativeCanSeePhone,
    PhoneRenderTargetObservation Target,
    Vector3? Position,
    PhonePositionEvidence PositionEvidence,
    string? ProbeFaults = null,
    MovieLookupObservation MovieLookup = default,
    PhoneStockHome? StockHome = null,
    string? StockEvidence = null)
{
    public bool CanPresentCustomSurface => CanDraw;
    public bool CanPresentStockView => CanInitiate && PhoneVisible && StockHome is not null;
    public bool CanPresent => CanPresentStockView || CanPresentCustomSurface;
    public string? PresentationKey => this switch
    {
        { CanPresentStockView: true, StockHome: { } home } => $"stock:{home.Handle}",
        { CanPresentCustomSurface: true, RenderId: { } target } => $"target:{target}",
        _ => null
    };
    public bool ObservedPhone => PhoneVisible || PhoneTask || FlashhandThreads > 0;
    public static bool CanControlStock => false;

    public bool SamePlayer(PhoneProbe other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return Ped == other.Ped && Skin == other.Skin &&
        Edition == other.Edition && Build == other.Build;
    }

    public string Diagnostic =>
        $"edition={Edition}; build={Build}; ped={Ped}; skin={Skin}; human={Human}; " +
        $"state={State}; flashhand={FlashhandThreads}; controller={ControllerThreads}; " +
        $"visibleEstimate={PhoneVisible}; nativeCanSee={NativeCanSeePhone}; phoneTask={PhoneTask}; " +
        $"positionEvidence={PositionEvidence}; position={Position}; renderQueried={RenderQueried}; " +
        $"renderSupported={Target.Supported}; rawRenderId={Target.RawId}; outputChanged={Target.OutputChanged}; defaultRenderId={Target.DefaultId}; " +
        $"renderId={RenderId?.ToString(CultureInfo.InvariantCulture) ?? "none"}; movie={MovieName}; " +
        $"movieInspected={MovieInspected}; movieStatus={MovieStatus}; " +
        $"movieHandle={MovieHandle?.ToString(CultureInfo.InvariantCulture) ?? "none"}; movieLookup={MovieLookup}; stockEvidence={StockEvidence ?? "not-inspected"}; " +
        $"openControlEnabled={OpenControlEnabled}; " +
        $"stockCall={StockCallActive}; stockAppsInspected={StockAppsInspected}; " +
        $"stockApp={StockApplication ?? "none-observed"}; canInitiate={CanInitiate}; " +
        $"initiateReason={InitiateDetail}; canPresent={CanPresent}; stockView={CanPresentStockView}; customSurface={CanPresentCustomSurface}; canControlStock={CanControlStock}; reason={Detail}; probeFaults={ProbeFaults ?? "none"}";
}

public sealed class PhoneGameProbe(IStandardNatives natives, IGamePresentationOperations game)
{
    private const int FrontendControl = 2;
    private const int OpenPhoneControl = 27;

    private static readonly string[] StockApplicationNames =
    [
        "appcontacts", "apptextmessage", "appemail", "appsettings",
        "appcamera", "appinternet", "appmedia", "apptrackify",
        "appchecklist", "appsidetask", "apporganiser", "appzit", "appvlsi",
        "appbroadcast", "appjipmp", "appmpemail", "appmpjoblistnew",
        "appprogresshub", "apprepeatplay", "appsecurohack", "appsecuroserv",
        "appvinewoodmenu", "appextraction", "appmpbossagency", "apphs_sleep",
        "appbailoffice", "appbikerbusiness", "appbunkerbusiness", "appbusinesshub",
        "appcovertops", "appfixersecurity", "appimportexport", "appsmuggler",
        "apphackerden", "apphackertruck", "apparcadebusiness", "apparcadebusinesshub",
        "appavengeroperations"
    ];

    private uint[]? _applicationHashes;
    private uint? _flashHash;
    private uint? _controllerHash;
    private uint? _franklinHash;
    private uint? _trevorHash;

    public static bool CanSubmitClose() =>
        StandardNatives.IS_CONTROL_ENABLED(FrontendControl, 177) &&
        !StandardNatives.IS_CONTROL_PRESSED(FrontendControl, 177) &&
        !StandardNatives.IS_DISABLED_CONTROL_PRESSED(FrontendControl, 177);

    public static bool SubmitClose() => StandardNatives.SET_CONTROL_VALUE_NEXT_FRAME(FrontendControl, 177, 1f);

    public static bool TryCloseStockPhone() => CanSubmitClose() && SubmitClose();

    public static string MovieName(PhoneSkin skin) => skin switch
    {
        PhoneSkin.Badger => "cellphone_badger",
        PhoneSkin.Facade => "cellphone_facade",
        _ => "cellphone_ifruit"
    };

    public string? FindStockApplication()
    {
        _applicationHashes ??= [.. StockApplicationNames.Select(StandardNatives.GET_HASH_KEY)];

        for (int index = 0; index < _applicationHashes.Length; index++)
        {
            if (ThreadCount(_applicationHashes[index]) > 0)
            {
                return StockApplicationNames[index];
            }
        }

        return null;
    }

    private static int ThreadCount(uint hash) =>
        StandardNatives.GET_NUMBER_OF_THREADS_RUNNING_THE_SCRIPT_WITH_THIS_HASH(hash);

    public PhoneProbe Probe(bool inspectMovie = false, bool inspectApps = false, Guid? conversationTicket = null)
    {
        var build = natives.GameBuild.Current;
        if (!build.IsSupported)
        {
            return new(build.Edition.ToString(), build.Build, 0, false, PhoneSkin.IFruit,
                0, 0, false, false, null, false, "BUILD_UNSUPPORTED",
                MovieName(PhoneSkin.IFruit), LoadedMovieStatus.Unsupported, null,
                false, "BUILD_UNSUPPORTED", PhoneObservationState.Blocked,
                false, false, false, false, null, false, false, default,
                null, PhonePositionEvidence.NotInspected);
        }

        var ped = StandardNatives.PLAYER_PED_ID();
        bool human = ped.Value > 0 && StandardNatives.IS_PED_HUMAN(ped);
        uint model = human ? StandardNatives.GET_ENTITY_MODEL(new NativeEntity(ped.Value)) : 0;
        uint trevor = _trevorHash ??= StandardNatives.GET_HASH_KEY("player_two");
        uint franklin = _franklinHash ??= StandardNatives.GET_HASH_KEY("player_one");
        PhoneSkin skin = model switch
        {
            var hash when hash == trevor => PhoneSkin.Facade,
            var hash when hash == franklin => PhoneSkin.Badger,
            _ => PhoneSkin.IFruit
        };

        uint flashHash = _flashHash ??= StandardNatives.GET_HASH_KEY("cellphone_flashhand");
        uint controllerHash = _controllerHash ??= StandardNatives.GET_HASH_KEY("cellphone_controller");
        int flash = ThreadCount(flashHash);
        int controller = ThreadCount(controllerHash);
        bool nativeCanSee = StandardNatives.CAN_PHONE_BE_SEEN_ON_SCREEN();
        bool task = human && StandardNatives.IS_PED_RUNNING_MOBILE_PHONE_TASK(ped);
        bool phoneCall = StandardNatives.IS_MOBILE_PHONE_CALL_ONGOING();
        bool ownedConversation = phoneCall && conversationTicket is { } ticket &&
            game.IsOwnedPhoneConversation(ticket, ped.Value);
        bool stockCall = phoneCall && !ownedConversation ||
            human && StandardNatives.IS_PED_RINGTONE_PLAYING(ped);
        bool enabled = StandardNatives.IS_CONTROL_ENABLED(FrontendControl, OpenPhoneControl);
        bool renderQueried = human;
        List<string> faults = [];
        PhoneRenderTargetObservation target = default;
        Vector3? position = null;
        PhonePositionEvidence positionEvidence = PhonePositionEvidence.NotInspected;
        if (renderQueried)
        {
            try
            {
                target = game.ReadPhoneRenderTarget();
            }
            catch (Exception exception)
            {
                faults.Add($"render:{exception.GetType().Name}:{exception.Message}");
            }

            positionEvidence = PhonePositionEvidence.Unavailable;
            try
            {
                if (game.TryReadPhonePosition(out Vector3 actual))
                {
                    position = actual;
                    positionEvidence = ClassifyPosition(actual);
                }
            }
            catch (Exception exception)
            {
                faults.Add($"position:{exception.GetType().Name}:{exception.Message}");
            }
        }

        int? render = target.Usable ? target.RawId : null;

        string movie = MovieName(skin);
        LoadedMovieStatus movieStatus = LoadedMovieStatus.Unsupported;
        int? movieHandle = null;
        MovieLookupObservation lookup = new(null, null, null, null, null, LoadedMovieStatus.Unsupported);

        bool movieInspected = inspectMovie || render is not null &&
            (task || flash > 0 || positionEvidence == PhonePositionEvidence.NearShown);
        if (movieInspected)
        {
            try
            {
                lookup = game.InspectLoadedMovie(movie);
                movieStatus = lookup.Status;
                if (movieStatus == LoadedMovieStatus.Available)
                {
                    movieHandle = lookup.RawHandle;
                }
            }
            catch (Exception exception)
            {
                movieStatus = LoadedMovieStatus.Faulted;
                faults.Add($"movie:{exception.GetType().Name}:{exception.Message}");
            }
        }

        var evidence = new PhoneStateEvidence(
            false, render is not null, task, flash, positionEvidence,
            nativeCanSee, movieStatus == LoadedMovieStatus.Available);
        bool visible = evidence.Visible;
        string? stockApplication = null;
        bool stockAppProbeFailed = false;
        if (inspectApps)
        {
            try
            {
                stockApplication = FindStockApplication();
            }
            catch (Exception exception)
            {
                stockAppProbeFailed = true;
                faults.Add($"stock-app:{exception.GetType().Name}:{exception.Message}");
            }
        }

        string? blocker = true switch
        {
            _ when !human => "PLAYER_NOT_HUMAN",
            _ when !visible && !task && !StandardNatives.IS_PLAYER_CONTROL_ON(StandardNatives.PLAYER_ID()) => "PLAYER_CONTROL_UNAVAILABLE",
            _ when StandardNatives.NETWORK_IS_SESSION_ACTIVE() ||
                StandardNatives.NETWORK_IS_GAME_IN_PROGRESS() => "NETWORK_SESSION",
            _ when StandardNatives.GET_MISSION_FLAG() => "MISSION_ACTIVE",
            _ when StandardNatives.IS_CUTSCENE_ACTIVE() ||
                StandardNatives.IS_PLAYER_SWITCH_IN_PROGRESS() => "GAME_TRANSITION",
            _ when StandardNatives.IS_ENTITY_DEAD(new NativeEntity(ped.Value), false) ||
                StandardNatives.IS_PED_INJURED(ped) => "PLAYER_INJURED",
            _ when StandardNatives.IS_PAUSE_MENU_ACTIVE() ||
                StandardNatives.IS_WARNING_MESSAGE_ACTIVE() ||
                !StandardNatives.IS_SCREEN_FADED_IN() => "HUD_UNAVAILABLE",
            _ when stockCall => "STOCK_CALL_ACTIVE",
            _ when StandardNatives.IS_MOBILE_INTERFERENCE_ACTIVE() => "PHONE_INTERFERENCE",
            _ when !StandardNatives.IS_PLAYER_PLAYING(StandardNatives.PLAYER_ID()) => "PLAYER_UNAVAILABLE",
            _ when StandardNatives.IS_PED_RAGDOLL(ped) ||
                StandardNatives.IS_PED_BEING_STUNNED(ped, 0) ||
                StandardNatives.IS_PED_SWIMMING_UNDER_WATER(ped) ||
                StandardNatives.IS_PED_IN_PARACHUTE_FREE_FALL(ped) ||
                StandardNatives.IS_STUNT_JUMP_IN_PROGRESS() => "PLAYER_ACTION_BLOCKED",
            _ when stockAppProbeFailed => "STOCK_APPS_PROBE_FAILED",
            _ when stockApplication is not null && (visible || task) => "STOCK_APP_RUNNING",
            _ => null
        };

        PhoneStockHome? stockHome = null;
        string? stockEvidence = null;
        if (blocker is null && (inspectMovie || visible))
        {
            try
            {
                stockHome = PhoneStockProfile.ReadHome(game, build.Edition.ToString(), build.Build,
                    skin, flash, controller, visible, movieHandle, out stockEvidence);
                if (stockHome is { } home)
                {
                    movieHandle = home.Handle;
                    movieStatus = LoadedMovieStatus.Available;
                }
            }
            catch (Exception exception)
            {
                faults.Add($"stock-global:{exception.GetType().Name}:{exception.Message}");
            }
        }

        PhoneObservationState state = (evidence with
        {
            Blocked = blocker is not null,
            HasTarget = render is not null || stockHome is not null
        }).State;

        string detail = state switch
        {
            PhoneObservationState.Blocked => blocker ?? "PHONE_BLOCKED",
            PhoneObservationState.Hidden => "PHONE_HIDDEN",
            PhoneObservationState.Transitioning => "PHONE_TRANSITIONING",
            PhoneObservationState.TargetPending => "PHONE_RENDER_ID_UNAVAILABLE",
            PhoneObservationState.TargetReady => stockHome is not null ? "STOCK_HOME_MOVIE_READY" : "NATIVE_TARGET_READY",
            _ => throw new InvalidOperationException($"Unexpected phone observation state: {state}.")
        };

        return new(
            build.Edition.ToString(), build.Build, ped.Value, human, skin,
            flash, controller, visible, task, render,
            state == PhoneObservationState.TargetReady && render is not null, detail, movie, movieStatus, movieHandle,
            blocker is null, blocker ?? "INITIATION_ALLOWED", state,
            renderQueried, movieInspected, enabled, stockCall, stockApplication, inspectApps,
            nativeCanSee, target, position, positionEvidence,
            faults.Count == 0 ? null : string.Join(" | ", faults), lookup, stockHome, stockEvidence);
    }

    private static PhonePositionEvidence ClassifyPosition(Vector3 position)
    {
        if (position.LengthSquared() < 0.01f)
        {
            return PhonePositionEvidence.NoModelOrUnknown;
        }

        float safe = StandardNatives.GET_SAFE_ZONE_SIZE();
        if (!float.IsFinite(safe) || safe is < 0.5f or > 1.1f)
        {
            return PhonePositionEvidence.Other;
        }

        bool highDefinition = StandardNatives.GET_IS_HIDEF();
        float shown = safe * (highDefinition ? -53.3f : -35.3f);
        float hidden = safe * (highDefinition ? -158.8f : -121.8f);
        const float tolerance = 8f;
        if (MathF.Abs(position.Y - shown) <= tolerance)
        {
            return PhonePositionEvidence.NearShown;
        }

        if (MathF.Abs(position.Y - hidden) <= tolerance)
        {
            return PhonePositionEvidence.NearHidden;
        }

        return PhonePositionEvidence.Other;
    }
}

public sealed record PhoneStockRecovery(
    int ProcessId,
    long ProcessStartTicks,
    DateTimeOffset Created,
    string Edition,
    int Build,
    int Ped,
    PhoneSkin Skin,
    PhoneStockHome Home,
    PhoneStateLease? Lease = null,
    bool ClosePending = false,
    bool ClosePulseSent = false);

public static class StockPhoneViewRecovery
{
    private static long ReadProcessStartTicks()
    {
        using var process = Process.GetCurrentProcess();
        return process.StartTime.ToUniversalTime().Ticks;
    }

    public static long CurrentProcessStartTicks { get; } = ReadProcessStartTicks();

    public static bool Matches(PhoneStockRecovery recovery, PhoneProbe probe)
    {
        ArgumentNullException.ThrowIfNull(recovery);
        ArgumentNullException.ThrowIfNull(probe);
        return recovery.ProcessId == Environment.ProcessId && recovery.ProcessStartTicks == CurrentProcessStartTicks &&
        recovery.Edition == probe.Edition && recovery.Build == probe.Build && recovery.Ped == probe.Ped &&
        recovery.Skin == probe.Skin && probe.CanPresentStockView && probe.StockHome == recovery.Home;
    }

    public static bool TryRecover(IGamePresentationOperations game, PhoneStockRecovery recovery,
        PhoneProbe probe, out string reason)
    {
        ArgumentNullException.ThrowIfNull(game);
        ArgumentNullException.ThrowIfNull(recovery);
        if (recovery.Lease is null)
        {
            reason = "LEGACY_RECOVERY_IDENTITY_CHANGED";
            if (!Matches(recovery, probe))
            {
                return false;
            }
        }
        else if (!ManagedPhoneState.TryRestore(game, recovery, probe, out reason))
        {
            return false;
        }

        bool restored = TryRestore(game, recovery.Home);
        reason = restored ? "STOCK_HOME_RESTORED" : "STOCK_MOVIE_RESTORE_REJECTED";
        return restored;
    }

    public static bool TryRestore(IGamePresentationOperations game, PhoneStockHome home)
    {
        ArgumentNullException.ThrowIfNull(game);
        ArgumentNullException.ThrowIfNull(home);
        bool restored = game.CallMovie(home.Handle, "DISPLAY_VIEW", MovieArgument.Int(1), MovieArgument.Int(home.Selection));
        restored &= Softkey(game, home.Handle, 1, home.HasNextPage, home.NextPageActive ? 20 : 3,
            home.HasNextPage && home.SoftkeyLabels ? "CELL_225" : null);
        restored &= Softkey(game, home.Handle, 2, true, 2, home.SoftkeyLabels ? "CELL_205" : null);
        restored &= Softkey(game, home.Handle, 3, true, 4, home.SoftkeyLabels ? "CELL_206" : null);
        return restored;
    }

    public static bool Softkey(IGamePresentationOperations game, int handle, int button, bool visible, int icon, string? label)
    {
        ArgumentNullException.ThrowIfNull(game);
        MovieArgument[] arguments = label is null
            ? [MovieArgument.Int(button), MovieArgument.Bool(visible), MovieArgument.Int(icon)]
            : [MovieArgument.Int(button), MovieArgument.Bool(visible), MovieArgument.Int(icon), MovieArgument.Label(label)];
        return game.CallMovie(handle, "SET_SOFT_KEYS", arguments);
    }
}

public sealed record PhoneDialogueRecovery(
    int ProcessId,
    long ProcessStartTicks,
    DateTimeOffset Created,
    GameVoiceSubject Subject,
    GameTextBank Bank,
    string SubtitleLabel,
    bool VoiceSubmitted,
    bool SubtitlePrinted,
    bool ConversationRequested = false);

internal readonly record struct PhoneStateEvidence(
    bool Blocked,
    bool HasTarget,
    bool PhoneTask,
    int FlashhandThreads,
    PhonePositionEvidence Position,
    bool NativeCanSee,
    bool MovieLoaded)
{
    internal bool Visible => Position == PhonePositionEvidence.NearShown ||
        Position != PhonePositionEvidence.NearHidden &&
        HasTarget && (PhoneTask || FlashhandThreads > 0 && MovieLoaded);

    internal PhoneObservationState State => this switch
    {
        { Blocked: true } => PhoneObservationState.Blocked,
        { Visible: true, HasTarget: true } => PhoneObservationState.TargetReady,
        { Visible: true } => PhoneObservationState.TargetPending,
        { Position: PhonePositionEvidence.NearHidden, PhoneTask: true }
            => PhoneObservationState.Transitioning,
        { Position: PhonePositionEvidence.NearHidden } => PhoneObservationState.Hidden,
        { PhoneTask: true } => PhoneObservationState.TargetPending,
        { FlashhandThreads: > 0, HasTarget: true, NativeCanSee: true }
            => PhoneObservationState.Transitioning,
        _ => PhoneObservationState.Hidden
    };
}

public sealed record PhoneStockHome(
    int Owner,
    int State,
    int Handle,
    int Selection,
    bool SoftkeyLabels,
    bool HasNextPage,
    bool NextPageActive);

internal static class PhoneStockProfile
{
    internal static PhoneStockHome? ReadHome(
        IGamePresentationOperations game,
        string edition,
        int build,
        PhoneSkin skin,
        int flash,
        int controller,
        bool visible,
        int? namedHandle,
        out string evidence)
    {
        if (edition != "Legacy" || build != 3889)
        {
            evidence = "profile-unavailable";
            return null;
        }

        if (controller != 1)
        {
            evidence = "controller-not-ready";
            return null;
        }

        ReadOnlySpan<int> indices = [21649, 21650, 21630, 21629, 21635, 21632, 21648, 21637, 21884, 21883];
        Span<int> values = stackalloc int[indices.Length];
        if (!game.TryReadScriptGlobals(indices, values, out string status))
        {
            evidence = status;
            return null;
        }

        var (owner, state, handle, selection, ready, shutdown, incoming, labels, next, page) =
            (values[0], values[1], values[2], values[3], values[4], values[5], values[6], values[7], values[8], values[9]);
        int expected = skin switch { PhoneSkin.Badger => 1, PhoneSkin.Facade => 2, _ => 0 };
        bool loaded = handle > 0 && game.IsMovieLoaded(handle);
        evidence = $"candidate=Legacy3889; owner={owner}; state={state}; handle={handle}; loaded={loaded}; " +
            $"selection={selection}; ready={ready}; shutdown={shutdown}; incoming={incoming}; labels={labels}; next={next}; page={page}";

        if (!visible || flash != 1 || owner != expected || state != 6 || !loaded ||
            selection is < 0 or > 8 || ready != 1 || shutdown != 0 || incoming != 0 ||
            labels is not (0 or 1) || next is not (0 or 1) || page is not (0 or 1) ||
            namedHandle is { } named && named != handle)
        {
            return null;
        }

        return new(owner, state, handle, selection, labels == 1, next == 1, page == 1);
    }
}

public sealed record PhoneStateLease(
    int App,
    int Thread,
    int OriginalSavedSelection,
    int OwnedSelection,
    GameVoiceSubject Subject,
    bool PoseRequested = false);

public static class ManagedPhoneState
{
    private const int HomeState = 6;
    private const int AddonState = 7;
    private const int ContactsSelection = 4;
    private const int LoadingBit = 1 << 23;
    private static readonly int[] Indices = [21649, 21650, 21630, 21629, 21653, 21635, 21632, 21648, 21652, 21647, 9502];

    private readonly record struct Snapshot(int Owner, int State, int Movie, int Selection,
        int SavedSelection, int Ready, int Shutdown, int Incoming, int App, int Thread, int Flags);

    private static bool Read(IGamePresentationOperations game, out Snapshot snapshot)
    {
        Span<int> values = stackalloc int[Indices.Length];
        snapshot = default;
        if (!game.TryReadScriptGlobals(Indices, values, out _))
        {
            return false;
        }

        snapshot = new(values[0], values[1], values[2], values[3], values[4], values[5],
            values[6], values[7], values[8], values[9], values[10]);
        return true;
    }

    private static bool Identity(PhoneStockRecovery recovery, PhoneProbe probe) =>
        recovery.ProcessId == Environment.ProcessId &&
        recovery.ProcessStartTicks == StockPhoneViewRecovery.CurrentProcessStartTicks &&
        recovery.Edition == "Legacy" && recovery.Build == 3889 &&
        recovery.Edition == probe.Edition && recovery.Build == probe.Build &&
        recovery.Ped == probe.Ped && recovery.Skin == probe.Skin &&
        probe.Human && probe.FlashhandThreads == 1 && probe.ControllerThreads == 1 &&
        !probe.StockCallActive && probe.StockApplication is null;

    private static bool IdleApp(Snapshot snapshot) =>
        (snapshot.Flags & LoadingBit) == 0 &&
        (snapshot.Thread <= 0 || !StandardNatives.IS_THREAD_ACTIVE(snapshot.Thread));

    private static bool SameMovie(PhoneStockRecovery recovery, Snapshot value) =>
        value.Owner == recovery.Home.Owner && value.Movie == recovery.Home.Handle &&
        value.Ready == 1 && value.Shutdown == 0 && value.Incoming == 0 && IdleApp(value);

    public static bool TryPrepare(IGamePresentationOperations game, PhoneStockRecovery recovery,
        PhoneProbe probe, out PhoneStateLease? lease)
    {
        ArgumentNullException.ThrowIfNull(game);
        ArgumentNullException.ThrowIfNull(recovery);
        ArgumentNullException.ThrowIfNull(probe);
        lease = null;
        if (!Identity(recovery, probe) || !probe.CanPresentStockView || probe.StockHome != recovery.Home ||
            !Read(game, out var value) || !SameMovie(recovery, value) || value.State != HomeState ||
            value.Selection != recovery.Home.Selection || value.SavedSelection is < 0 or > 8)
        {
            return false;
        }

        var subject = game.ReadPlayerVoiceSubject();
        if (!subject.IsValid || subject.Ped != recovery.Ped)
        {
            return false;
        }

        lease = new(value.App, value.Thread, value.SavedSelection, ContactsSelection, subject);
        return true;
    }

    private static bool LeaseMatches(PhoneStockRecovery recovery, Snapshot value, PhoneStateLease lease) =>
        SameMovie(recovery, value) && value.App == lease.App && value.Thread == lease.Thread;

    public static bool TryAcquire(IGamePresentationOperations game, PhoneStockRecovery recovery, out string reason)
    {
        ArgumentNullException.ThrowIfNull(game);
        ArgumentNullException.ThrowIfNull(recovery);
        reason = "STATE_LEASE_PRECONDITION_FAILED";
        if (recovery.Lease is not { } lease || !Read(game, out var value) ||
            !LeaseMatches(recovery, value, lease) || value.State != HomeState ||
            value.Selection != recovery.Home.Selection || value.SavedSelection != lease.OriginalSavedSelection ||
            !game.IsCurrentVoiceSubject(lease.Subject))
        {
            return false;
        }

        return game.TryReplaceScriptGlobals(recovery.Edition, recovery.Build,
            [new(21649, value.Owner, value.Owner), new(21630, value.Movie, value.Movie),
                new(21648, 0, 0), new(21635, 1, 1), new(21632, 0, 0),
                new(21652, lease.App, lease.App), new(21647, lease.Thread, lease.Thread),
                new(9502, value.Flags, value.Flags), new(21650, HomeState, AddonState),
                new(21629, value.Selection, lease.OwnedSelection),
                new(21653, value.SavedSelection, lease.OwnedSelection)], out reason);
    }

    public static bool IsOwned(IGamePresentationOperations game, PhoneStockRecovery recovery, PhoneProbe probe)
    {
        ArgumentNullException.ThrowIfNull(game);
        ArgumentNullException.ThrowIfNull(recovery);
        ArgumentNullException.ThrowIfNull(probe);
        return recovery.Lease is { } lease && Identity(recovery, probe) && probe.CanInitiate && probe.ObservedPhone &&
        game.IsCurrentVoiceSubject(lease.Subject) && Read(game, out var value) &&
        LeaseMatches(recovery, value, lease) && value.State == AddonState &&
        value.Selection == lease.OwnedSelection && value.SavedSelection == lease.OwnedSelection &&
        game.IsMovieLoaded(value.Movie);
    }

    internal static bool TryRestore(IGamePresentationOperations game, PhoneStockRecovery recovery,
        PhoneProbe probe, out string reason)
    {
        reason = "STATE_LEASE_IDENTITY_CHANGED";
        if (recovery.Lease is not { } lease || !Identity(recovery, probe) ||
            !game.IsCurrentVoiceSubject(lease.Subject) || !Read(game, out var value) ||
            !LeaseMatches(recovery, value, lease) || !game.IsMovieLoaded(value.Movie) ||
            value.State is not (HomeState or AddonState) ||
            value.Selection != lease.OwnedSelection && value.Selection != recovery.Home.Selection ||
            value.SavedSelection != lease.OwnedSelection && value.SavedSelection != lease.OriginalSavedSelection)
        {
            return false;
        }

        bool restored = game.TryReplaceScriptGlobals(recovery.Edition, recovery.Build,
            [new(21649, value.Owner, value.Owner), new(21630, value.Movie, value.Movie),
                new(21648, 0, 0), new(21635, 1, 1), new(21632, 0, 0),
                new(21652, lease.App, lease.App), new(21647, lease.Thread, lease.Thread),
                new(9502, value.Flags, value.Flags), new(21629, value.Selection, recovery.Home.Selection),
                new(21653, value.SavedSelection, lease.OriginalSavedSelection),
                new(21650, value.State, HomeState)], out reason);
        if (restored && lease.PoseRequested && !game.TrySetPhoneCallPose(lease.Subject, false))
        {
            reason = "PHONE_POSE_RELEASE_REJECTED";
            return false;
        }

        return restored;
    }
}

public sealed record PhoneSmsNavigationRecovery(
    int ProcessId,
    long ProcessStartTicks,
    DateTimeOffset Created,
    string Edition,
    int Build,
    int Ped,
    PhoneSkin Skin,
    int Owner,
    int FeedId,
    bool RestoreFeedRoute,
    bool RestoreForcedText);

public static class PhoneSmsNavigation
{
    private const int OwnerIndex = 21649;
    private const int StateIndex = 21650;
    private const int ShutdownIndex = 21632;
    private const int IncomingIndex = 21648;
    private const int FeedIdIndex = 24080;
    private const int FeedRouteIndex = 24081;
    private const int SelectedRouteIndex = 24082;
    private const int HoldRouteIndex = 24083;
    private const int TextRoute = 3;
    private const int PhoneSaveArray = 114963 + 14060;
    private const int PhoneSaveStride = 20;
    private const int ForceTextOffset = 17;

    private static int ForcedTextIndex(int owner) => PhoneSaveArray + 1 + owner * PhoneSaveStride + ForceTextOffset;

    private static int OwnerFor(PhoneSkin skin) => skin switch
    {
        PhoneSkin.Badger => 1,
        PhoneSkin.Facade => 2,
        _ => 0
    };

    private static bool HiddenProfile(PhoneProbe probe) =>
        probe.Edition == "Legacy" && probe.Build == 3889 && probe.Human &&
        probe.State == PhoneObservationState.Hidden && !probe.ObservedPhone &&
        probe.ControllerThreads == 1 && !probe.StockCallActive && probe.StockApplication is null && probe.CanInitiate;

    public static bool TryDefer(IGamePresentationOperations game, PhoneProbe probe,
        Action<PhoneSmsNavigationRecovery?>? journal, out string reason)
    {
        ArgumentNullException.ThrowIfNull(game);
        ArgumentNullException.ThrowIfNull(probe);
        reason = "SMS_NAVIGATION_NOT_APPLICABLE";
        if (!HiddenProfile(probe))
        {
            return true;
        }

        int owner = OwnerFor(probe.Skin);
        int forcedIndex = ForcedTextIndex(owner);
        ReadOnlySpan<int> indices = [OwnerIndex, StateIndex, ShutdownIndex, IncomingIndex,
            FeedIdIndex, FeedRouteIndex, SelectedRouteIndex, HoldRouteIndex, forcedIndex, PhoneSaveArray];
        Span<int> values = stackalloc int[indices.Length];
        if (!game.TryReadScriptGlobals(indices, values, out reason) ||
            values[0] != owner || values[1] != 3 || values[2] != 0 || values[3] != 0 ||
            values[8] is not (0 or 1) || values[7] is not (0 or 1) || values[9] != 4)
        {
            reason = "SMS_NAVIGATION_PROFILE_NOT_VERIFIED no-write; " + reason;
            return true;
        }

        int feed = values[4];
        int source = values[5];
        int selected = values[6];
        int hold = values[7];
        bool forceText = values[8] == 1;
        bool feedText = source == TextRoute && feed >= 0 &&
            StandardNatives.THEFEED_GET_LAST_SHOWN_PHONE_ACTIVATABLE_FEED_ID() == feed;
        bool selectedText = selected == TextRoute;
        if (!forceText && !feedText && !selectedText)
        {
            reason = "SMS_NAVIGATION_NONE";
            return true;
        }

        if (journal is null || selected is not (0 or TextRoute) || hold != 0 && !selectedText)
        {
            reason = "SMS_NAVIGATION_OTHER_ROUTE_OR_JOURNAL_UNAVAILABLE";
            return false;
        }

        PhoneSmsNavigationRecovery recovery = new(Environment.ProcessId,
            StockPhoneViewRecovery.CurrentProcessStartTicks, DateTimeOffset.UtcNow,
            probe.Edition, probe.Build, probe.Ped, probe.Skin, owner, feed, feedText, forceText);
        journal(recovery);
        List<GameGlobalChange> changes =
        [
            new(OwnerIndex, owner, owner), new(StateIndex, 3, 3), new(PhoneSaveArray, 4, 4),
            new(ShutdownIndex, 0, 0), new(IncomingIndex, 0, 0),
            new(FeedIdIndex, feed, feed),
            new(FeedRouteIndex, source, feedText ? 0 : source),
            new(SelectedRouteIndex, selected, selectedText ? 0 : selected),
            new(HoldRouteIndex, hold, selectedText ? 0 : hold),
            new(forcedIndex, values[8], forceText ? 0 : values[8])
        ];
        if (!game.TryReplaceScriptGlobals(probe.Edition, probe.Build, changes, out string detail))
        {
            if (detail.StartsWith("GLOBAL_COMPARE_FAILED", StringComparison.Ordinal) ||
                detail == "GLOBAL_WRITE_CONTEXT_REJECTED")
            {
                journal(null);
            }

            reason = "SMS_NAVIGATION_DEFER_FAILED " + detail;
            return false;
        }

        reason = $"SMS_NAVIGATION_DEFERRED feed={feed}; source={feedText}; selected={selectedText}; forced={forceText}";
        return true;
    }

    public static bool TryRestore(IGamePresentationOperations game, PhoneSmsNavigationRecovery recovery,
        PhoneProbe probe, out string reason)
    {
        ArgumentNullException.ThrowIfNull(game);
        ArgumentNullException.ThrowIfNull(recovery);
        ArgumentNullException.ThrowIfNull(probe);
        if (recovery.ProcessId != Environment.ProcessId ||
            recovery.ProcessStartTicks != StockPhoneViewRecovery.CurrentProcessStartTicks ||
            recovery.Edition != "Legacy" || recovery.Build != 3889 ||
            recovery.Edition != probe.Edition || recovery.Build != probe.Build ||
            recovery.Owner is < 0 or > 2 || recovery.Owner != OwnerFor(recovery.Skin) ||
            recovery.Created > DateTimeOffset.UtcNow.AddSeconds(5) ||
            DateTimeOffset.UtcNow - recovery.Created > TimeSpan.FromMinutes(5))
        {
            reason = "SMS_NAVIGATION_RECOVERY_STALE";
            return true;
        }

        if (!HiddenProfile(probe))
        {
            reason = "SMS_NAVIGATION_RECOVERY_WAITING_HIDDEN";
            return false;
        }

        int owner = OwnerFor(probe.Skin);
        if (owner != recovery.Owner || probe.Ped != recovery.Ped)
        {
            reason = "SMS_NAVIGATION_RECOVERY_IDENTITY_CHANGED no-stale-restore";
            return true;
        }

        int forcedIndex = ForcedTextIndex(owner);
        ReadOnlySpan<int> indices = [OwnerIndex, StateIndex, ShutdownIndex, IncomingIndex,
            FeedIdIndex, FeedRouteIndex, SelectedRouteIndex, HoldRouteIndex, forcedIndex, PhoneSaveArray];
        Span<int> values = stackalloc int[indices.Length];
        if (!game.TryReadScriptGlobals(indices, values, out reason) || values[0] != owner ||
            values[1] != 3 || values[2] != 0 || values[3] != 0 || values[8] is not (0 or 1) || values[9] != 4)
        {
            reason = "SMS_NAVIGATION_RECOVERY_WAITING_PROFILE " + reason;
            return false;
        }

        if (values[4] != recovery.FeedId || values[5] is not (0 or TextRoute) || values[6] != 0 || values[7] != 0)
        {
            reason = "SMS_NAVIGATION_RECOVERY_SUPERSEDED no-stale-restore";
            return true;
        }

        bool restoreRoute = recovery.RestoreFeedRoute && values[5] == 0 && recovery.FeedId >= 0 &&
            StandardNatives.THEFEED_GET_LAST_SHOWN_PHONE_ACTIVATABLE_FEED_ID() == recovery.FeedId;
        bool restoreForced = recovery.RestoreForcedText && values[8] == 0;
        if (!restoreRoute && !restoreForced)
        {
            reason = "SMS_NAVIGATION_RECOVERY_RELINQUISHED";
            return true;
        }

        bool restored = game.TryReplaceScriptGlobals(recovery.Edition, recovery.Build,
            [new(OwnerIndex, owner, owner), new(StateIndex, 3, 3), new(PhoneSaveArray, 4, 4),
                new(ShutdownIndex, 0, 0), new(IncomingIndex, 0, 0),
                new(FeedIdIndex, recovery.FeedId, recovery.FeedId),
                new(FeedRouteIndex, values[5], restoreRoute ? TextRoute : values[5]),
                new(SelectedRouteIndex, 0, 0), new(HoldRouteIndex, 0, 0),
                new(forcedIndex, values[8], restoreForced ? 1 : values[8])], out string detail);
        reason = restored ? $"SMS_NAVIGATION_RESTORED source={restoreRoute}; forced={restoreForced}" :
            "SMS_NAVIGATION_RECOVERY_RETRY " + detail;
        return restored;
    }
}

public interface IGamePhoneRecovery
{
    bool HasStock { get; }
    bool HasSms { get; }
    bool HasDialogue { get; }
    void SaveStock(PhoneStockRecovery? value);
    void SaveSms(PhoneSmsNavigationRecovery? value);
    void SaveDialogue(PhoneDialogueRecovery? value);
    void Advance(bool surfaceIdle, bool dialogueIdle);
}

internal sealed class PhoneRecoveryService(
    IStandardNatives natives,
    IGamePresentationOperations game,
    Func<IRuntimeResourceServices?> resources,
    INativeSequence sequence,
    IRuntimeInformationSink information,
    IRuntimeDiagnosticSink diagnostics) : IGamePhoneRecovery
{
    private readonly Lock _gate = new();
    private readonly IGamePresentationOperations _game = game;
    private readonly INativeSequence _sequence = sequence;
    private readonly IRuntimeInformationSink _information = information;
    private readonly IRuntimeDiagnosticSink _diagnostics = diagnostics;
    private readonly PhoneGameProbe _probe = new(natives, game);
    private Session? _current;

    public bool HasStock { get { lock (_gate) return _current?.Stock is not null; } }
    public bool HasSms { get { lock (_gate) return _current?.Sms is not null; } }
    public bool HasDialogue { get { lock (_gate) return _current?.Dialogue is not null || _current?.Conversation is not null; } }

    private Session? GetOwner(bool create)
    {
        var owner = ScriptResourceContext.Owner;
        if (owner is null || !RuntimeExecutionContext.IsActive)
            throw new InvalidOperationException("Phone recovery requires active script ownership.");
        if (_current is { } current)
        {
            if (ReferenceEquals(current.Owner, owner))
            {
                if (create && current.Registration is { IsOpen: false })
                    throw new InvalidOperationException("Phone recovery admission is closed.");
                return current;
            }
            if (!create) return null;
            throw new InvalidOperationException("Phone recovery belongs to another script lifecycle.");
        }
        if (!create) return null;
        var session = new Session(this, owner);
        session.Registration = resources()?.Register("PhoneRecovery", session.Resolve);
        _current = session;
        return session;
    }

    private static bool CurrentProcess(int id, long start) => id == Environment.ProcessId &&
        start == StockPhoneViewRecovery.CurrentProcessStartTicks;

    public void SaveStock(PhoneStockRecovery? value)
    {
        lock (_gate)
        {
            if (value is { } next && (!CurrentProcess(next.ProcessId, next.ProcessStartTicks) ||
                next.Edition != "Legacy" || next.Build != 3889 || next.Ped <= 0 || next.Home.Handle <= 0))
                throw new InvalidOperationException("Unverified stock recovery identity.");
            if (GetOwner(value is not null) is not { } session) return;
            if (value is { } incoming && session.Stock is { } prior &&
                (prior.Created != incoming.Created || prior.Ped != incoming.Ped || prior.Home != incoming.Home))
                throw new InvalidOperationException("A previous stock view recovery is pending.");
            session.Stock = value;
            CompleteIfEmpty(session);
        }
    }

    public void SaveSms(PhoneSmsNavigationRecovery? value)
    {
        lock (_gate)
        {
            if (value is { } next && (!CurrentProcess(next.ProcessId, next.ProcessStartTicks) ||
                next.Edition != "Legacy" || next.Build != 3889 || next.Ped <= 0 || next.Owner is < 0 or > 2))
                throw new InvalidOperationException("Unverified SMS recovery identity.");
            if (GetOwner(value is not null) is not { } session) return;
            if (value is not null && session.Sms is not null && session.Sms != value)
                throw new InvalidOperationException("A previous SMS recovery is pending.");
            session.Sms = value;
            CompleteIfEmpty(session);
        }
    }

    public void SaveDialogue(PhoneDialogueRecovery? value)
    {
        lock (_gate)
        {
            if (value is { } next && (!CurrentProcess(next.ProcessId, next.ProcessStartTicks) ||
                !next.Subject.IsValid || next.Bank.Slot is < 0 or >= 20))
                throw new InvalidOperationException("Unverified dialogue recovery identity.");
            if (GetOwner(value is not null) is not { } session) return;
            if (value is null && session.Conversation is not null)
                throw new InvalidOperationException("A conversation recovery is still pending.");
            if (value is { } incoming && session.Dialogue is { } prior &&
                (prior.Subject != incoming.Subject || prior.Bank != incoming.Bank))
                throw new InvalidOperationException("A previous dialogue bank recovery is pending.");
            session.Dialogue = value;
            CompleteIfEmpty(session);
        }
    }

    internal void RegisterConversation(Guid ticket, GameVoiceSubject subject)
    {
        if (ticket == Guid.Empty || !subject.IsValid)
            throw new InvalidOperationException("Invalid conversation recovery identity.");
        lock (_gate)
        {
            Session session = GetOwner(true)!;
            if (session.Conversation is not null || session.Dialogue is { } dialogue && dialogue.Subject != subject)
                throw new InvalidOperationException("A previous conversation recovery is pending or the subject changed.");
            session.Conversation = ticket;
        }
    }

    internal void CompleteConversation(Guid ticket)
    {
        lock (_gate)
        {
            if (_current is not { } session || session.Conversation != ticket)
                throw new InvalidOperationException("Conversation recovery identity mismatch.");
            session.Conversation = null;
            CompleteIfEmpty(session);
        }
    }

    private static void CompleteIfEmpty(Session session)
    {
        if (!session.Empty) return;
        if (session.Registration is { } registration) registration.Complete();
        else session.Resolve(restore: false);
    }

    public void Advance(bool surfaceIdle, bool dialogueIdle)
    {
        if (!surfaceIdle && !dialogueIdle) return;
        lock (_gate) if (_current is null) return;
        _sequence.Run(() =>
        {
            lock (_gate)
            {
                if (GetOwner(false) is not { } session) return;
                if (session.Advance(surfaceIdle, dialogueIdle, retirement: false) == RuntimeResourceResult.Resolved)
                    CompleteIfEmpty(session);
            }
        });
    }

    private sealed class Session(PhoneRecoveryService service, IScriptResourceScope owner)
    {
        internal IScriptResourceScope Owner { get; } = owner;
        internal IRuntimeResourceRegistration? Registration;
        internal PhoneStockRecovery? Stock;
        internal PhoneSmsNavigationRecovery? Sms;
        internal PhoneDialogueRecovery? Dialogue;
        internal Guid? Conversation;
        private long _lastProbe;
        private static readonly long RetirementLimit = 30L * Stopwatch.Frequency;
        private static readonly long MaximumStep = Stopwatch.Frequency / 10;
        private long _lastRetirement;
        private long _retirementWaited;
        private string? _lastStatus;
        private bool _subtitleCleared;
        internal bool Empty => Remaining == 0;
        private int Remaining => (Stock is null ? 0 : 1) + (Sms is null ? 0 : 1) + (Dialogue is null ? 0 : 1) + (Conversation is null ? 0 : 1);

        internal RuntimeResourceResult Resolve(bool restore)
        {
            if (!restore)
            {
                lock (service._gate) return Empty ? Complete() : RuntimeResourceResult.Rejected;
            }
            RuntimeResourceResult result = RuntimeResourceResult.Pending;
            service._sequence.Run(() =>
            {
                lock (service._gate)
                {
                    result = Advance(true, true, retirement: true);
                    if (result == RuntimeResourceResult.Resolved) result = Complete();
                }
            });
            return result;
        }

        private RuntimeResourceResult Complete()
        {
            if (ReferenceEquals(service._current, this)) service._current = null;
            Registration = null;
            return RuntimeResourceResult.Resolved;
        }

        internal RuntimeResourceResult Advance(bool surfaceIdle, bool dialogueIdle, bool retirement)
        {
            if (Empty) return RuntimeResourceResult.Resolved;
            long now = Stopwatch.GetTimestamp();
            if (retirement)
            {
                if (_lastRetirement != 0) _retirementWaited += Math.Clamp(now - _lastRetirement, 0, MaximumStep);
                _lastRetirement = now;
            }
            if (_retirementWaited >= RetirementLimit)
            {
                service._diagnostics.Error("StandardGameOperations", "PHONE_RECOVERY_UNVERIFIED retirement deadline; no further native writes.");
                return RuntimeResourceResult.Unverified;
            }
            if (_lastProbe != 0 && Stopwatch.GetElapsedTime(_lastProbe, now) < TimeSpan.FromMilliseconds(250))
                return RuntimeResourceResult.Pending;
            _lastProbe = now;
            int remaining = Remaining;
            try
            {
                if (dialogueIdle && Conversation is { } ticket)
                {
                    bool released = service._game.TryReleasePhoneConversation(ticket, allowStop: retirement);
                    Report($"CALL_CONVERSATION_RECOVERY released={released}; retirement={retirement}");
                }
                if (dialogueIdle && Conversation is null && Dialogue is { } dialogue && AdvanceDialogue(dialogue))
                {
                    Dialogue = null;
                    _subtitleCleared = false;
                }
                if (surfaceIdle && Stock is not null) AdvanceStock();
                if (surfaceIdle && Stock is null && Sms is { } sms &&
                    PhoneSmsNavigation.TryRestore(service._game, sms, service._probe.Probe(true, true), out string detail))
                {
                    Report(detail);
                    Sms = null;
                }
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                Report("PHONE_RECOVERY_FAULT " + exception.GetType().Name + ": " + exception.Message);
            }
            if (Remaining < remaining) _retirementWaited = 0;
            return Empty ? RuntimeResourceResult.Resolved : RuntimeResourceResult.Pending;
        }

        private bool AdvanceDialogue(PhoneDialogueRecovery value)
        {
            if (StandardNatives.NETWORK_IS_SESSION_ACTIVE() || StandardNatives.NETWORK_IS_GAME_IN_PROGRESS() ||
                StandardNatives.GET_MISSION_FLAG() || StandardNatives.IS_CUTSCENE_ACTIVE() ||
                StandardNatives.IS_PLAYER_SWITCH_IN_PROGRESS() || StandardNatives.IS_SCRIPTED_CONVERSATION_ONGOING() ||
                StandardNatives.IS_MOBILE_PHONE_CALL_ONGOING() ||
                value.ConversationRequested && (StandardNatives.GET_IS_PRELOADED_CONVERSATION_READY() || StandardNatives.IS_SCRIPTED_CONVERSATION_LOADED()))
                return false;
            if (value.VoiceSubmitted && service._game.IsCurrentVoiceSubject(value.Subject) &&
                (service._game.IsScriptedVoicePlaying(value.Subject) || DateTimeOffset.UtcNow - value.Created < TimeSpan.FromSeconds(4)))
                return false;
            if (value.SubtitlePrinted && !_subtitleCleared && service._game.IsCurrentVoiceSubject(value.Subject))
            {
                _subtitleCleared = true;
                service._game.ClearSubtitle(value.SubtitleLabel);
            }
            if (value.Bank.Owned && !service._game.TryReleaseTextBank(value.Bank)) return false;
            Report("CALL_DIALOGUE_RECOVERY_COMPLETE no-unverified-voice-stop");
            return true;
        }

        private void AdvanceStock()
        {
            var value = Stock!;
            var probe = service._probe.Probe(true, true);
            if (value.Edition != probe.Edition || value.Build != probe.Build || value.Ped != probe.Ped ||
                value.Skin != probe.Skin || probe.State == PhoneObservationState.Hidden && !probe.ObservedPhone ||
                probe.StockApplication is not null)
            {
                Stock = null;
                Report("STOCK_RECOVERY_RELINQUISHED identity-changed-hidden-or-game-owner");
                return;
            }
            if (!probe.CanInitiate) { Report("STOCK_RECOVERY_WAITING " + probe.InitiateDetail); return; }
            if (!value.ClosePending)
            {
                if (!StockPhoneViewRecovery.TryRecover(service._game, value, probe, out string reason))
                {
                    if (probe.StockHome is not null && probe.StockHome != value.Home && value.Lease is null)
                        Stock = null;
                    Report("STOCK_RECOVERY_WAITING " + reason);
                    return;
                }
                Stock = value with { Lease = null, ClosePending = true };
                Report("STOCK_HOME_RESTORED provider-owned");
                return;
            }
            if (!StockPhoneViewRecovery.Matches(value, probe))
            {
                if (probe.StockHome is not null) Stock = null;
                Report("STOCK_RECOVERY_CLOSE_WAITING_OR_SUPERSEDED");
                return;
            }
            if (value.ClosePulseSent || !PhoneGameProbe.CanSubmitClose()) return;
            Stock = value with { ClosePulseSent = true };
            bool sent = PhoneGameProbe.SubmitClose();
            if (!sent) Stock = value;
            Report($"STOCK_RECOVERY_CLOSE_PULSE submitted={sent}");
        }

        private void Report(string status)
        {
            if (status == _lastStatus) return;
            _lastStatus = status;
            service._information.Information("[PhoneRecovery] " + status);
        }
    }
}