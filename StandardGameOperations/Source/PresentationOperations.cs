using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using Alloc8orStandardNatives.Source;
using CommunityScriptHookVDotNetCore.Source;
using LocalNativeMemories.Source;

namespace StandardGameOperations.Source;

public readonly record struct GameColor(byte R, byte G, byte B, byte A)
{
    public static GameColor Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length is not (7 or 9) || text[0] != '#' ||
            !uint.TryParse(text.AsSpan(1), NumberStyles.AllowHexSpecifier,
                CultureInfo.InvariantCulture, out uint n))
        {
            throw new FormatException("Color must be #RRGGBB or #RRGGBBAA.");
        }

        if (text.Length == 7)
        {
            n = (n << 8) | 255;
        }

        return new((byte)(n >> 24), (byte)(n >> 16), (byte)(n >> 8), (byte)n);
    }
}

public readonly record struct GameTexture(string Dictionary, string Name)
{
    public static GameTexture Parse(string dictionary, string? name = null) => new(
        GamePresentationOperations.AssetName(dictionary),
        GamePresentationOperations.AssetName(name ?? dictionary));
}

public enum MovieArgumentKind
{
    Integer,
    Float,
    Boolean,
    String,
    Label,
    TextureName
}

public readonly record struct MovieArgument(MovieArgumentKind Kind, object Value)
{
    public static MovieArgument Int(int value) => new(MovieArgumentKind.Integer, value);
    public static MovieArgument Float(float value) => new(MovieArgumentKind.Float, value);
    public static MovieArgument Bool(bool value) => new(MovieArgumentKind.Boolean, value);
    public static MovieArgument Text(string value) => new(MovieArgumentKind.String, value);
    public static MovieArgument Label(string value) => new(MovieArgumentKind.Label, value);
    public static MovieArgument TextureName(string value) => new(MovieArgumentKind.TextureName, value);
}

public enum LoadedMovieStatus
{
    Unsupported,
    NotLoaded,
    Available,
    Faulted
}

public readonly record struct MovieLookupObservation(
    bool? FilenameLoaded,
    bool? NamedFound,
    int? RawHandle,
    bool? OutputChanged,
    bool? HandleLoaded,
    LoadedMovieStatus Status);

public readonly record struct PhoneRenderTargetObservation(
    bool Supported,
    int? RawId,
    int? DefaultId,
    bool? OutputChanged = null)
{
    public bool Usable => Supported && RawId is > 0 && DefaultId is >= 0 && RawId != DefaultId;
}

public readonly record struct GameVoiceSubject(int Ped, uint Model)
{
    public bool IsValid => Ped > 0 && Model != 0;
}

public enum GameTextBankSource
{
    BaseGame,
    DownloadableContent
}

public enum GameTextBankState
{
    Invalid,
    Ready,
    Streaming,
    Empty,
    Replaced
}

public readonly record struct GameTextBank(string Name, int Slot, bool Owned,
    GameTextBankSource Source = GameTextBankSource.BaseGame);

public sealed record GameDialoguePopulation(bool Complete, GameVoiceSubject? Living,
    IReadOnlyList<GameVoiceSubject> Dead, bool PlayerMatches);

public readonly record struct GameGlobalChange(int Index, int Expected, int Replacement);

public enum SubtitleSubmissionStatus
{
    Submitted,
    PreferenceDisabled,
    LabelUnavailable,
    InvalidDuration,
    InvalidHistoryList
}

public readonly record struct GameConversationLine(
    int SpeakerIndex,
    string Actor,
    string Voice,
    string Subtitle,
    int ListenerIndex,
    string? ListenerActor,
    int VolumeType,
    bool Interruptible,
    bool DucksRadio,
    bool DucksScore,
    int Audibility,
    bool Headset,
    bool DontInterruptForSpecialAbility,
    bool IsPadSpeakerRoute,
    bool IsPause = false);

public enum GameConversationRoute
{
    Phone,
    SpatialPed,
    SpatialEntity
}

public readonly record struct GameConversationObservation(
    bool Tracked,
    bool Ready,
    bool Loaded,
    bool Ongoing,
    bool PhoneCall,
    bool Participant,
    int? Line,
    bool PlayerSpeech = false,
    bool RemoteSpeech = false);

public interface IGamePresentationOperations
{
    IGamePhoneRecovery PhoneRecovery { get; }
    GameVoiceSubject ReadPlayerVoiceSubject();
    bool IsCurrentVoiceSubject(GameVoiceSubject subject);
    bool IsVoiceBusy(GameVoiceSubject subject);
    bool IsConversationBusy { get; }
    bool IsPedSpeechBusy(GameVoiceSubject subject);
    bool TrySubmitScriptedVoice(GameVoiceSubject subject, string voice, string speaker,
        string? voiceGroup, out string reason);
    bool IsScriptedVoicePlaying(GameVoiceSubject subject);
    bool TryStopScriptedVoice(GameVoiceSubject subject);
    bool TryAcquireTextBank(string name, out GameTextBank bank, out string reason);
    bool TryAcquireTextBank(string name, out GameTextBank bank, out string reason, GameTextBankSource source);
    bool TryAcquirePhoneTextBank(string name, GameTextBankSource source, GameVoiceSubject subject,
        string subtitle, out GameTextBank bank, out string reason);
    GameTextBankState ObserveTextBank(GameTextBank bank);
    GameDialoguePopulation InspectDialoguePopulation(GameVoiceSubject subject, uint model);
    bool TryDeleteDeadDialoguePed(GameVoiceSubject remote, bool owned, out string reason);
    bool IsTextBankReady(GameTextBank bank);
    bool TryReleaseTextBank(GameTextBank bank);
    bool TryPrintSubtitle(string label, int milliseconds);
    SubtitleSubmissionStatus SubmitSubtitle(string label, int milliseconds,
        bool saveToHistory, int? historyList = null, bool drawImmediately = true);
    bool TryPreloadPhoneConversation(GameVoiceSubject subject, GameConversationLine line,
        string? voiceGroup, bool firstFlag, bool secondFlag, out Guid ticket, out string reason);
    bool TryPreloadRoutedConversation(GameVoiceSubject subject, GameConversationLine line,
        string? voiceGroup, GameVoiceSubject? remoteSpeaker, GameConversationRoute route,
        bool isRemoteLine, int playerIndex, string playerActor, bool firstFlag, bool secondFlag, bool thirdFlag,
        bool groupFlag, bool audioControlledByAnimation, bool audioPlaceholder,
        out Guid ticket, out string reason);
    bool TryPreloadRoutedConversationGroup(GameVoiceSubject subject, IReadOnlyList<GameConversationLine> lines,
        string? voiceGroup, GameVoiceSubject? remoteSpeaker, GameConversationRoute route,
        bool isRemoteLine, int playerIndex, string playerActor, bool firstFlag, bool secondFlag, bool thirdFlag,
        bool groupFlag, bool audioControlledByAnimation, bool audioPlaceholder,
        out Guid ticket, out string reason);
    bool TryReadDialogueDistance(GameVoiceSubject subject, GameVoiceSubject remote, out float distance);
    bool TryCreateDialoguePed(IScriptResourceScope scope, GameVoiceSubject subject,
        uint model, float distance, out GameVoiceSubject remote, out string reason);
    bool TrySetNpcPhonePose(GameVoiceSubject remote, bool active);
    bool IsNpcPhonePoseActive(GameVoiceSubject remote);
    GameConversationObservation ObservePhoneConversation(Guid ticket);
    bool TryStartPhoneConversation(Guid ticket);
    bool IsOwnedPhoneConversation(Guid ticket, int ped);
    bool TryReleasePhoneConversation(Guid ticket, bool allowStop);
    void ClearSubtitle(string label);
    string? ResolveLabel(string label);
    int Language { get; }
    bool IsTextureLoaded(GameTexture texture);
    void DrawLoadedTexture(GameTexture texture, float x, float y, float width, float height, GameColor color);
    void Rectangle(float x, float y, float width, float height, GameColor color);
    void Text(string text, float x, float y, float scale, int font, GameColor color, bool centered);
    IScriptNativeResourceLease RequestMovie(IScriptNativeResourceScope scope, string name);
    bool IsMovieLoaded(int handle);
    bool CallMovie(int handle, string method, params MovieArgument[] arguments);
    void DrawMovie(int handle, float x, float y, float width, float height);
    IScriptNativeResourceLease PlayFrontendSound(IScriptNativeResourceScope scope, string sound, string soundSet);
    bool TryReadPhoneRenderId(out int renderId);
    PhoneRenderTargetObservation ReadPhoneRenderTarget();
    bool TryReadPhonePosition(out Vector3 position);
    int DefaultRenderId { get; }
    void DrawToRenderTarget(int renderId, int drawOrder, Action draw);
    void TextBounded(string text, float left, float right, float y, float scale,
        int font, GameColor color, bool centered);
    LoadedMovieStatus FindLoadedMovie(string name, out int handle);
    MovieLookupObservation InspectLoadedMovie(string name);
    bool TryReadScriptGlobals(ReadOnlySpan<int> indices, Span<int> values, out string status);
    bool TryReplaceScriptGlobals(string edition, int build, IReadOnlyList<GameGlobalChange> changes, out string status);
    bool TrySetPhoneCallPose(GameVoiceSubject subject, bool active);
    bool SubtitlePreferenceEnabled { get; }
    string InspectInt32Output();
    bool TryBeginMovieIntQuery(int handle, string method, out int ticket);
    bool TryReadMovieIntQuery(int ticket, out int value);
    IScriptTextureResourceLease RequestTexture(IScriptTextureResourceScope scope, GameTexture texture);
}

internal sealed class GamePresentationOperations(
    IStandardNatives natives,
    IKnownNativeInvoker known,
    INativeSequence sequence,
    ILocalMemory memory,
    IPedOperations peds,
    Func<IRuntimeResourceServices?> resources,
    IRuntimeInformationSink information,
    IRuntimeDiagnosticSink diagnostics) : IGamePresentationOperations
{
    private PhoneRecoveryService? _phoneRecovery;
    private PhoneRecoveryService Recovery => LazyInitializer.EnsureInitialized(ref _phoneRecovery,
        () => new PhoneRecoveryService(natives, this, resources, sequence, information, diagnostics));
    public IGamePhoneRecovery PhoneRecovery => Recovery;
    private sealed class ConversationReservation(Guid ticket, GameVoiceSubject subject,
        GameVoiceSubject? remote, GameConversationRoute route)
    {
        internal Guid Ticket { get; } = ticket;
        internal GameVoiceSubject Subject { get; } = subject;
        internal GameVoiceSubject? Remote { get; } = remote;
        internal GameConversationRoute Route { get; } = route;
        internal bool Started;
        internal bool StopRequested;
        internal bool StopSubmitted;
        internal bool ActivityObserved;
        internal long? IdleSince;
    }
    private ConversationReservation? _conversation;

    internal static string AssetName(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        if (value.Length > 100 || value.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '_')))
        {
            throw new ArgumentException("Invalid resource name.", nameof(value));
        }

        return value.ToLowerInvariant();
    }

    public string? ResolveLabel(string label)
    {
        string key = AssetName(label).ToUpperInvariant();
        if (!StandardNatives.DOES_TEXT_LABEL_EXIST(key))
        {
            return null;
        }

        string? value = StandardNatives.GET_FILENAME_FOR_AUDIO_CONVERSATION(key);
        return string.IsNullOrEmpty(value) || value == "NULL" ? null : value;
    }

    public GameVoiceSubject ReadPlayerVoiceSubject()
    {
        var ped = StandardNatives.PLAYER_PED_ID();
        var entity = new Alloc8orStandardNatives.Source.Entity(ped.Value);
        if (ped.Value <= 0 || !StandardNatives.DOES_ENTITY_EXIST(entity) ||
            !StandardNatives.IS_PED_HUMAN(ped) || StandardNatives.IS_ENTITY_DEAD(entity, false) ||
            StandardNatives.IS_PED_INJURED(ped))
        {
            return default;
        }

        return new(ped.Value, StandardNatives.GET_ENTITY_MODEL(entity));
    }

    public bool IsCurrentVoiceSubject(GameVoiceSubject subject) =>
        subject.IsValid && ReadPlayerVoiceSubject() == subject;

    public bool IsConversationBusy => _conversation is not null ||
        StandardNatives.IS_SCRIPTED_CONVERSATION_ONGOING() ||
        StandardNatives.IS_MOBILE_PHONE_CALL_ONGOING() ||
        StandardNatives.GET_IS_PRELOADED_CONVERSATION_READY() ||
        StandardNatives.IS_SCRIPTED_CONVERSATION_LOADED();

    public bool IsPedSpeechBusy(GameVoiceSubject subject) =>
        IsValidDialoguePed(subject) &&
        StandardNatives.IS_ANY_SPEECH_PLAYING(new Alloc8orStandardNatives.Source.Ped(subject.Ped));

    public bool IsVoiceBusy(GameVoiceSubject subject) =>
        !IsCurrentVoiceSubject(subject) || IsConversationBusy || IsPedSpeechBusy(subject);

    public bool TrySubmitScriptedVoice(GameVoiceSubject subject, string voice, string speaker,
        string? voiceGroup, out string reason)
    {
        string line = AssetName(voice).ToUpperInvariant();
        string actor = AssetName(speaker).ToUpperInvariant();
        string? group = voiceGroup is null ? null : AssetName(voiceGroup);
        bool submitted = false;
        string detail = "VOICE_SUBJECT_CHANGED_OR_BUSY";

        sequence.Run(() =>
        {
            if (_conversation is not null || !ConversationContextAvailable() || IsVoiceBusy(subject) ||
                StandardNatives.GET_IS_PRELOADED_CONVERSATION_READY())
            {
                return;
            }

            var ped = new Alloc8orStandardNatives.Source.Ped(subject.Ped);
            if (group is not null)
            {
                uint groupHash = StandardNatives.GET_HASH_KEY(group);
                if (groupHash == 0)
                {
                    detail = "VOICE_GROUP_HASH_INVALID";
                    return;
                }

                StandardNatives.SET_PED_VOICE_GROUP(ped, groupHash);
            }

            if (!IsCurrentVoiceSubject(subject))
            {
                detail = "VOICE_SUBJECT_CHANGED";
                return;
            }

            StandardNatives.INTERRUPT_CONVERSATION(ped, line, actor);
            submitted = true;
            detail = "VOICE_NATIVE_SUBMITTED";
        });

        reason = detail;
        return submitted;
    }

    public bool IsScriptedVoicePlaying(GameVoiceSubject subject) =>
        IsCurrentVoiceSubject(subject) &&
        StandardNatives.IS_SCRIPTED_SPEECH_PLAYING(new Alloc8orStandardNatives.Source.Ped(subject.Ped));

    public bool TryStopScriptedVoice(GameVoiceSubject subject)
    {
        if (!IsScriptedVoicePlaying(subject) || StandardNatives.IS_SCRIPTED_CONVERSATION_ONGOING() ||
            StandardNatives.IS_MOBILE_PHONE_CALL_ONGOING())
        {
            return false;
        }

        StandardNatives.STOP_CURRENT_PLAYING_SPEECH(new Alloc8orStandardNatives.Source.Ped(subject.Ped));
        return true;
    }

    public bool TryAcquireTextBank(string name, out GameTextBank bank, out string reason) =>
        TryAcquireTextBank(name, out bank, out reason, GameTextBankSource.BaseGame);

    public bool TryAcquireTextBank(string name, out GameTextBank bank, out string reason, GameTextBankSource source) =>
        TryAcquireTextBankCore(name, out bank, out reason, source, null, null);

    public bool TryAcquirePhoneTextBank(string name, GameTextBankSource source, GameVoiceSubject subject,
        string subtitle, out GameTextBank bank, out string reason)
    {
        if (PhoneRecovery.HasDialogue || !IsCurrentVoiceSubject(subject))
        {
            bank = default;
            reason = "TEXT_BANK_SUBJECT_OR_RECOVERY_UNAVAILABLE";
            return false;
        }
        return TryAcquireTextBankCore(name, out bank, out reason, source, subject, AssetName(subtitle).ToUpperInvariant());
    }

    private bool TryAcquireTextBankCore(string name, out GameTextBank bank, out string reason,
        GameTextBankSource source, GameVoiceSubject? subject, string? subtitle)
    {
        name = AssetName(name).ToUpperInvariant();
        bank = default;
        if (!Enum.IsDefined(source) || !StandardNatives.DOES_TEXT_BLOCK_EXIST(name))
        {
            reason = "TEXT_BANK_MISSING_OR_INVALID_SOURCE";
            return false;
        }

        void ReservePhoneBank(GameTextBank candidate)
        {
            if (subject is { } voice)
                PhoneRecovery.SaveDialogue(new(Environment.ProcessId, StockPhoneViewRecovery.CurrentProcessStartTicks,
                    DateTimeOffset.UtcNow, voice, candidate, subtitle!, false, false));
        }

        GameTextBank acquired = default;
        string detail = "TEXT_BANK_NO_FREE_SLOT";
        bool success = false;
        sequence.Run(() =>
        {
            for (int slot = 0; slot < 20; slot++)
            {
                if (StandardNatives.HAS_THIS_ADDITIONAL_TEXT_LOADED(name, slot))
                {
                    acquired = new(name, slot, false, source);
                    ReservePhoneBank(acquired);
                    detail = "TEXT_BANK_BORROWED";
                    success = true;
                    return;
                }
            }

            int[] candidates = source == GameTextBankSource.DownloadableContent
                ? [15, 14] : [19, 18, 17, 16];
            foreach (int slot in candidates)
            {
                if (StandardNatives.HAS_ADDITIONAL_TEXT_LOADED(slot) ||
                    StandardNatives.IS_STREAMING_ADDITIONAL_TEXT(slot))
                {
                    continue;
                }

                GameTextBank candidate = new(name, slot, true, source);
                ReservePhoneBank(candidate);
                if (source == GameTextBankSource.DownloadableContent)
                {
                    StandardNatives.REQUEST_ADDITIONAL_TEXT_FOR_DLC(name, slot);
                }
                else
                {
                    StandardNatives.REQUEST_ADDITIONAL_TEXT(name, slot);
                }

                acquired = candidate;
                detail = "TEXT_BANK_REQUESTED";
                success = true;
                return;
            }
        });
        bank = acquired;
        reason = detail;
        return success;
    }

    public GameTextBankState ObserveTextBank(GameTextBank bank)
    {
        if (bank.Slot is < 0 or >= 20 || string.IsNullOrWhiteSpace(bank.Name))
        {
            return GameTextBankState.Invalid;
        }

        if (StandardNatives.IS_STREAMING_ADDITIONAL_TEXT(bank.Slot))
        {
            return GameTextBankState.Streaming;
        }

        if (StandardNatives.HAS_THIS_ADDITIONAL_TEXT_LOADED(bank.Name, bank.Slot))
        {
            return GameTextBankState.Ready;
        }

        return StandardNatives.HAS_ADDITIONAL_TEXT_LOADED(bank.Slot)
            ? GameTextBankState.Replaced : GameTextBankState.Empty;
    }

    public bool IsTextBankReady(GameTextBank bank) => ObserveTextBank(bank) == GameTextBankState.Ready;

    public bool TryReleaseTextBank(GameTextBank bank)
    {
        if (!bank.Owned)
        {
            return true;
        }

        bool released = false;
        sequence.Run(() =>
        {
            switch (ObserveTextBank(bank))
            {
                case GameTextBankState.Empty:
                case GameTextBankState.Replaced:
                    released = true;
                    break;
                case GameTextBankState.Ready:
                    StandardNatives.CLEAR_ADDITIONAL_TEXT(bank.Slot, false);
                    released = ObserveTextBank(bank) is GameTextBankState.Empty or GameTextBankState.Replaced;
                    break;
            }
        });
        return released;
    }

    public bool TryPrintSubtitle(string label, int milliseconds) =>
        milliseconds is >= 1 and <= 5000 &&
        SubmitSubtitle(label, milliseconds, saveToHistory: false) == SubtitleSubmissionStatus.Submitted;

    public SubtitleSubmissionStatus SubmitSubtitle(string label, int milliseconds,
        bool saveToHistory, int? historyList = null, bool drawImmediately = true)
    {
        string key = AssetName(label).ToUpperInvariant();
        if (milliseconds is < 1 or > 30000)
        {
            return SubtitleSubmissionStatus.InvalidDuration;
        }

        if (historyList is not (null or 1) || historyList is not null && !saveToHistory)
        {
            return SubtitleSubmissionStatus.InvalidHistoryList;
        }

        var status = SubtitleSubmissionStatus.PreferenceDisabled;
        sequence.Run(() =>
        {
            if (!StandardNatives.IS_SUBTITLE_PREFERENCE_SWITCHED_ON())
            {
                return;
            }

            if (!StandardNatives.DOES_TEXT_LABEL_EXIST(key))
            {
                status = SubtitleSubmissionStatus.LabelUnavailable;
                return;
            }

            StandardNatives.ADD_NEXT_MESSAGE_TO_PREVIOUS_BRIEFS(saveToHistory);
            if (historyList is { } list)
            {
                StandardNatives.FORCE_NEXT_MESSAGE_TO_PREVIOUS_BRIEFS_LIST(list);
            }

            StandardNatives.BEGIN_TEXT_COMMAND_PRINT(key);
            StandardNatives.END_TEXT_COMMAND_PRINT(milliseconds, drawImmediately);
            status = SubtitleSubmissionStatus.Submitted;
        });
        return status;
    }

    private static bool ConversationContextAvailable() =>
        !StandardNatives.NETWORK_IS_SESSION_ACTIVE() && !StandardNatives.NETWORK_IS_GAME_IN_PROGRESS() &&
        !StandardNatives.GET_MISSION_FLAG() && !StandardNatives.IS_CUTSCENE_ACTIVE() &&
        !StandardNatives.IS_PLAYER_SWITCH_IN_PROGRESS();

    public bool TryPreloadPhoneConversation(GameVoiceSubject subject, GameConversationLine line,
        string? voiceGroup, bool firstFlag, bool secondFlag, out Guid ticket, out string reason) =>
        TryPreloadRoutedConversation(subject, line, voiceGroup, null, GameConversationRoute.Phone,
            false, line.SpeakerIndex, line.Actor, firstFlag, secondFlag, false, true, false, false, out ticket, out reason);

    private static bool IsValidDialoguePed(GameVoiceSubject subject)
    {
        if (!subject.IsValid)
        {
            return false;
        }

        var entity = new Alloc8orStandardNatives.Source.Entity(subject.Ped);
        var ped = new Alloc8orStandardNatives.Source.Ped(subject.Ped);
        return StandardNatives.DOES_ENTITY_EXIST(entity) && StandardNatives.IS_ENTITY_A_PED(entity) &&
            StandardNatives.GET_ENTITY_MODEL(entity) == subject.Model && StandardNatives.IS_PED_HUMAN(ped) &&
            !StandardNatives.IS_PED_INJURED(ped) && !StandardNatives.IS_ENTITY_DEAD(entity, false);
    }

    public bool TryReadDialogueDistance(GameVoiceSubject subject, GameVoiceSubject remote, out float distance)
    {
        distance = float.PositiveInfinity;
        if (!IsCurrentVoiceSubject(subject) || remote.Ped == subject.Ped || !IsValidDialoguePed(remote))
        {
            return false;
        }

        var a = StandardNatives.GET_ENTITY_COORDS(new Alloc8orStandardNatives.Source.Entity(subject.Ped), true);
        var b = StandardNatives.GET_ENTITY_COORDS(new Alloc8orStandardNatives.Source.Entity(remote.Ped), true);
        distance = Vector3.Distance(a, b);
        return float.IsFinite(distance);
    }

    public GameDialoguePopulation InspectDialoguePopulation(GameVoiceSubject subject, uint model)
    {
        if (!ConversationContextAvailable() || !IsCurrentVoiceSubject(subject) || model == 0)
        {
            return new(false, null, [], false);
        }

        var population = peds.CapturePopulation();
        var statistics = peds.GetPopulationStatistics();
        bool complete = population.IsFullyResolved && statistics.Available &&
            statistics.ActiveCount == population.ActiveCount;
        GameVoiceSubject? living = null;
        float nearest = float.PositiveInfinity;
        List<GameVoiceSubject> dead = [];
        bool playerMatches = subject.Model == model;
        Vector3 origin = StandardNatives.GET_ENTITY_COORDS(new Alloc8orStandardNatives.Source.Entity(subject.Ped), true);
        foreach (var candidate in population.Peds.Span)
        {
            var entity = new Alloc8orStandardNatives.Source.Entity(candidate.Value);
            if (!StandardNatives.DOES_ENTITY_EXIST(entity))
            {
                complete = false;
                continue;
            }

            if (StandardNatives.GET_ENTITY_MODEL(entity) != model)
            {
                continue;
            }

            if (!StandardNatives.IS_ENTITY_A_PED(entity))
            {
                complete = false;
                continue;
            }

            var ped = new Alloc8orStandardNatives.Source.Ped(candidate.Value);
            if (candidate.Value == subject.Ped || StandardNatives.IS_PED_A_PLAYER(ped))
            {
                playerMatches = true;
                continue;
            }

            GameVoiceSubject found = new(candidate.Value, model);
            if (StandardNatives.IS_ENTITY_DEAD(entity, false))
            {
                dead.Add(found);
                continue;
            }

            float distance = Vector3.DistanceSquared(origin, StandardNatives.GET_ENTITY_COORDS(entity, true));
            if (living is null || float.IsFinite(distance) && distance < nearest)
            {
                living = found;
                nearest = distance;
            }
        }

        return new(complete, living, dead.AsReadOnly(), playerMatches);
    }

    public bool TryDeleteDeadDialoguePed(GameVoiceSubject remote, bool owned, out string reason)
    {
        reason = "NPC_DELETE_IDENTITY_OR_OWNERSHIP_REJECTED";
        if (!owned || !remote.IsValid || !ConversationContextAvailable() ||
            ScriptResourceContext.Owner is not IScriptResourceOperations operations) return false;
        var entity = new Alloc8orStandardNatives.Source.Entity(remote.Ped);
        if (StandardNatives.DOES_ENTITY_EXIST(entity) &&
            (!StandardNatives.IS_ENTITY_A_PED(entity) || StandardNatives.GET_ENTITY_MODEL(entity) != remote.Model ||
             !StandardNatives.IS_ENTITY_DEAD(entity, false))) return false;
        bool resolved = operations.ResolveEntity(ScriptOwnedEntityKind.Ped, remote.Ped, false);
        reason = resolved ? "NPC_DEAD_RESOLVED" : "NPC_DELETE_UNCONFIRMED";
        return resolved;
    }

    public bool TryCreateDialoguePed(IScriptResourceScope scope, GameVoiceSubject subject,
        uint model, float distance, out GameVoiceSubject remote, out string reason)
    {
        ArgumentNullException.ThrowIfNull(scope);
        remote = default;
        reason = "NPC_CONTEXT_OR_MODEL_NOT_READY";
        if (!ConversationContextAvailable() || !IsCurrentVoiceSubject(subject) ||
            !float.IsFinite(distance) || distance is < 2f or > 20f ||
            !StandardNatives.IS_MODEL_IN_CDIMAGE(model) || !StandardNatives.IS_MODEL_A_PED(model) ||
            !StandardNatives.HAS_MODEL_LOADED(model) ||
            !StandardNatives.IS_PED_ON_FOOT(new Alloc8orStandardNatives.Source.Ped(subject.Ped)))
        {
            return false;
        }

        var entity = new Alloc8orStandardNatives.Source.Entity(subject.Ped);
        var build = natives.GameBuild.Current;
        if (!natives.Catalog.TryGet("GET_SAFE_COORD_FOR_PED", out var descriptor) ||
            !descriptor.Supports(build) || descriptor.GetVariant(build.Edition) is not
            {
                ReturnType: NativeAbiType.Boolean32,
                Parameters: [{ Type: NativeAbiType.Float32 }, { Type: NativeAbiType.Float32 },
                    { Type: NativeAbiType.Float32 }, { Type: NativeAbiType.Boolean32 },
                    { Type: NativeAbiType.Vector3Pointer }, { Type: NativeAbiType.Int32 }]
            })
        {
            reason = "NPC_SAFE_COORD_NATIVE_UNSUPPORTED";
            return false;
        }

        Vector3 origin = StandardNatives.GET_ENTITY_COORDS(entity, true);
        Vector3 point = StandardNatives.GET_OFFSET_FROM_ENTITY_IN_WORLD_COORDS(entity, distance, 0f, 0f);
        KnownNativeVector3Output output = new();
        if (!known.Invoke(descriptor.Hash, [KnownNativeArgument.Float32(point.X),
                KnownNativeArgument.Float32(point.Y), KnownNativeArgument.Float32(point.Z),
                KnownNativeArgument.Boolean(false), KnownNativeArgument.Vector3Output(output),
                KnownNativeArgument.Int32(0)]).AsBoolean())
        {
            reason = "NPC_SAFE_COORD_NOT_FOUND";
            return false;
        }

        Vector3 position = output.Value;
        float actualDistance = Vector3.Distance(origin, position);
        if (!float.IsFinite(actualDistance) || actualDistance is < 2f or > 20f ||
            MathF.Abs(position.Z - origin.Z) > 3f)
        {
            reason = "NPC_SAFE_COORD_OUT_OF_RANGE";
            return false;
        }

        if (!ReferenceEquals(scope, ScriptResourceContext.Owner)) return false;
        Alloc8orStandardNatives.Source.Ped ped;
        try
        {
            ped = StandardNatives.CREATE_PED(4, model, position.X, position.Y, position.Z,
                StandardNatives.GET_ENTITY_HEADING(entity), false, true);
        }
        catch (NativeExecutionException) { reason = "NPC_CREATE_NOT_ADMITTED"; return false; }
        if (ped.Value <= 0)
        {
            reason = "NPC_CREATE_FAILED";
            return false;
        }

        scope.TrackEntity(ScriptOwnedEntityKind.Ped, ped.Value);
        remote = new(ped.Value, model);
        if (!IsValidDialoguePed(remote))
        {
            reason = "NPC_CREATE_POSTCONDITION_FAILED";
            return false;
        }

        StandardNatives.SET_PED_DEFAULT_COMPONENT_VARIATION(ped);
        StandardNatives.SET_BLOCKING_OF_NON_TEMPORARY_EVENTS(ped, true);
        reason = "NPC_CREATED";
        return true;
    }

    public bool TrySetNpcPhonePose(GameVoiceSubject remote, bool active)
    {
        if (!ConversationContextAvailable() || !IsValidDialoguePed(remote) ||
            StandardNatives.PLAYER_PED_ID().Value == remote.Ped)
        {
            return false;
        }

        var ped = new Alloc8orStandardNatives.Source.Ped(remote.Ped);
        StandardNatives.TASK_USE_MOBILE_PHONE(ped, active, 1);
        return true;
    }

    public bool IsNpcPhonePoseActive(GameVoiceSubject remote) =>
        IsValidDialoguePed(remote) &&
        StandardNatives.IS_PED_RUNNING_MOBILE_PHONE_TASK(new Alloc8orStandardNatives.Source.Ped(remote.Ped));

    public bool TryPreloadRoutedConversation(GameVoiceSubject subject, GameConversationLine line,
        string? voiceGroup, GameVoiceSubject? remoteSpeaker, GameConversationRoute route,
        bool isRemoteLine, int playerIndex, string playerActor, bool firstFlag, bool secondFlag, bool thirdFlag,
        bool groupFlag, bool audioControlledByAnimation, bool audioPlaceholder,
        out Guid ticket, out string reason) =>
        TryPreloadRoutedConversationGroup(subject, [line], voiceGroup, remoteSpeaker, route,
            isRemoteLine, playerIndex, playerActor, firstFlag, secondFlag, thirdFlag, groupFlag,
            audioControlledByAnimation, audioPlaceholder, out ticket, out reason);

    public bool TryPreloadRoutedConversationGroup(GameVoiceSubject subject, IReadOnlyList<GameConversationLine> lines,
        string? voiceGroup, GameVoiceSubject? remoteSpeaker, GameConversationRoute route,
        bool isRemoteLine, int playerIndex, string playerActor, bool firstFlag, bool secondFlag, bool thirdFlag,
        bool groupFlag, bool audioControlledByAnimation, bool audioPlaceholder,
        out Guid ticket, out string reason)
    {
        ArgumentNullException.ThrowIfNull(lines);
        ticket = Guid.Empty;
        reason = "CONVERSATION_INVALID_GROUP";
        if (lines.Count is < 1 or > 70 || !lines.Any(line => !line.IsPause))
        {
            return false;
        }

        var first = lines.First(line => !line.IsPause);
        string actor = AssetName(first.Actor).ToUpperInvariant();
        string playerCast = AssetName(playerActor).ToUpperInvariant();
        string? group = voiceGroup is null ? null : AssetName(voiceGroup);
        if (first.SpeakerIndex is < 0 or > 15 || !Enum.IsDefined(route) ||
            !isRemoteLine && route != GameConversationRoute.Phone ||
            route != GameConversationRoute.Phone && remoteSpeaker is not { IsValid: true } ||
            playerIndex is < 0 or > 15 || isRemoteLine && first.SpeakerIndex == playerIndex)
        {
            reason = "CONVERSATION_INVALID_PARTICIPANTS";
            return false;
        }

        List<GameConversationLine> normalized = [];
        Dictionary<int, string> listeners = [];
        foreach (var line in lines)
        {
            string voice = AssetName(line.Voice).ToUpperInvariant();
            string subtitle = AssetName(line.Subtitle).ToUpperInvariant();
            string? listener = line.ListenerActor is null ? null : AssetName(line.ListenerActor).ToUpperInvariant();
            if (line.SpeakerIndex is < 0 or > 15 || line.ListenerIndex is < -1 or > 15 ||
                line.VolumeType is < -1 or > 35 || line.Audibility is < 0 or > 3 ||
                line.ListenerIndex == line.SpeakerIndex || (listener is not null && line.ListenerIndex < 0))
            {
                reason = "CONVERSATION_INVALID_LINE " + voice;
                return false;
            }

            if (line.IsPause)
            {
                const string prefix = "SFX_PAUSE_";
                if (line.SpeakerIndex != 0 || line.ListenerActor is not null ||
                    !voice.StartsWith(prefix, StringComparison.Ordinal) || voice != subtitle ||
                    !int.TryParse(voice.AsSpan(prefix.Length), out int delay) || delay is < 1 or > 30000)
                {
                    reason = "CONVERSATION_INVALID_PAUSE " + voice;
                    return false;
                }
            }
            else if (line.SpeakerIndex != first.SpeakerIndex ||
                !string.Equals(AssetName(line.Actor), actor, StringComparison.OrdinalIgnoreCase))
            {
                reason = "CONVERSATION_GROUP_SPEAKER_MISMATCH " + voice;
                return false;
            }

            if (listener is not null)
            {
                if (line.ListenerIndex == first.SpeakerIndex ||
                    isRemoteLine && line.ListenerIndex == playerIndex && listener != playerCast ||
                    listeners.TryGetValue(line.ListenerIndex, out string? prior) && prior != listener)
                {
                    reason = "CONVERSATION_LISTENER_CONFLICT " + voice;
                    return false;
                }

                listeners[line.ListenerIndex] = listener;
            }

            normalized.Add(line with { Voice = voice, Subtitle = subtitle, ListenerActor = listener });
        }

        var reservation = new ConversationReservation(Guid.NewGuid(), subject, remoteSpeaker, route);
        string detail = "CONVERSATION_BUSY_OR_CONTEXT_CHANGED";
        bool submitted = false;
        try
        {
            sequence.Run(() =>
            {
                if (!ConversationContextAvailable() || !IsCurrentVoiceSubject(subject) || IsConversationBusy ||
                    !isRemoteLine && IsPedSpeechBusy(subject))
                {
                    return;
                }

                if (route != GameConversationRoute.Phone &&
                    (remoteSpeaker is not { } remote || !IsValidDialoguePed(remote) || remote.Ped == subject.Ped ||
                     IsPedSpeechBusy(remote)))
                {
                    detail = "CONVERSATION_SPATIAL_SOURCE_LOST_OR_BUSY";
                    return;
                }

                foreach (var line in normalized)
                {
                    if (!line.IsPause && !StandardNatives.DOES_TEXT_LABEL_EXIST(line.Subtitle))
                    {
                        detail = "CONVERSATION_SUBTITLE_MISSING " + line.Subtitle;
                        return;
                    }
                }

                var ped = new Alloc8orStandardNatives.Source.Ped(subject.Ped);
                if (!isRemoteLine && group is not null)
                {
                    uint hash = StandardNatives.GET_HASH_KEY(group);
                    if (hash == 0)
                    {
                        detail = "VOICE_GROUP_HASH_INVALID";
                        return;
                    }

                    StandardNatives.SET_PED_VOICE_GROUP(ped, hash);
                }

                if (!IsCurrentVoiceSubject(subject))
                {
                    detail = "VOICE_SUBJECT_CHANGED";
                    return;
                }

                Recovery.RegisterConversation(reservation.Ticket, subject);
                _conversation = reservation;
                StandardNatives.CREATE_NEW_SCRIPTED_CONVERSATION();
                if (isRemoteLine)
                {
                    StandardNatives.ADD_PED_TO_CONVERSATION(playerIndex, ped, playerCast);
                    int source = route == GameConversationRoute.SpatialPed && remoteSpeaker is { } sourcePed
                        ? sourcePed.Ped : 0;
                    StandardNatives.ADD_PED_TO_CONVERSATION(first.SpeakerIndex,
                        new Alloc8orStandardNatives.Source.Ped(source), actor);
                    if (route == GameConversationRoute.SpatialEntity && remoteSpeaker is { } sourceEntity)
                    {
                        StandardNatives.SET_ENTITY_FOR_NULL_CONV_PED(first.SpeakerIndex,
                            new Alloc8orStandardNatives.Source.Entity(sourceEntity.Ped));
                    }
                }
                else
                {
                    StandardNatives.ADD_PED_TO_CONVERSATION(first.SpeakerIndex, ped, actor);
                }

                foreach (var (index, name) in listeners)
                {
                    if (!isRemoteLine || index != playerIndex)
                    {
                        StandardNatives.ADD_PED_TO_CONVERSATION(index,
                            new Alloc8orStandardNatives.Source.Ped(0), name);
                    }
                }

                foreach (var line in normalized)
                {
                    StandardNatives.ADD_LINE_TO_CONVERSATION(line.SpeakerIndex, line.Voice, line.Subtitle,
                        line.ListenerIndex, line.VolumeType, false, line.Interruptible, line.DucksRadio,
                        line.DucksScore, line.Audibility, line.Headset, line.DontInterruptForSpecialAbility,
                        line.IsPadSpeakerRoute);
                }

                StandardNatives.SET_CONVERSATION_AUDIO_CONTROLLED_BY_ANIM(audioControlledByAnimation);
                StandardNatives.SET_CONVERSATION_AUDIO_PLACEHOLDER(audioPlaceholder);
                if (route == GameConversationRoute.Phone)
                {
                    StandardNatives.PRELOAD_SCRIPT_PHONE_CONVERSATION(firstFlag, secondFlag);
                }
                else
                {
                    StandardNatives.PRELOAD_SCRIPT_CONVERSATION(firstFlag, secondFlag, thirdFlag, groupFlag);
                }

                submitted = true;
                detail = "CONVERSATION_PRELOAD_SUBMITTED";
            });
        }
        catch (Exception exception)
        {
            detail = "CONVERSATION_PRELOAD_FAULT " + exception.GetType().Name + ": " + exception.Message;
        }

        ticket = _conversation?.Ticket == reservation.Ticket ? reservation.Ticket : Guid.Empty;
        reason = detail;
        return submitted;
    }

    public GameConversationObservation ObservePhoneConversation(Guid ticket)
    {
        if (_conversation is not { } current || current.Ticket != ticket)
        {
            return default;
        }

        bool ready = StandardNatives.GET_IS_PRELOADED_CONVERSATION_READY();
        bool loaded = StandardNatives.IS_SCRIPTED_CONVERSATION_LOADED();
        bool ongoing = StandardNatives.IS_SCRIPTED_CONVERSATION_ONGOING();
        bool phone = StandardNatives.IS_MOBILE_PHONE_CALL_ONGOING();
        bool subjectCurrent = IsCurrentVoiceSubject(current.Subject);
        bool participant = subjectCurrent &&
            (StandardNatives.IS_PED_IN_CURRENT_CONVERSATION(new Alloc8orStandardNatives.Source.Ped(current.Subject.Ped)) ||
             current.Route == GameConversationRoute.SpatialPed && current.Remote is { } remote &&
             IsValidDialoguePed(remote) && StandardNatives.IS_PED_IN_CURRENT_CONVERSATION(
                 new Alloc8orStandardNatives.Source.Ped(remote.Ped)));
        if (subjectCurrent && (participant && (ready || loaded || ongoing || phone) ||
            !ongoing && !phone && (ready || loaded)))
            Volatile.Write(ref current.ActivityObserved, true);
        int? activeLine = ongoing || current.Started && phone && !ready
            ? StandardNatives.GET_CURRENT_SCRIPTED_CONVERSATION_LINE() : null;
        bool playerSpeech = IsScriptedVoicePlaying(current.Subject);
        bool remoteSpeech = current.Route != GameConversationRoute.Phone && current.Remote is { } source &&
            IsValidDialoguePed(source) && StandardNatives.IS_SCRIPTED_SPEECH_PLAYING(
                new Alloc8orStandardNatives.Source.Ped(source.Ped));
        return new(true, ready, loaded, ongoing, phone, participant, activeLine, playerSpeech, remoteSpeech);
    }

    public bool TryStartPhoneConversation(Guid ticket)
    {
        bool started = false;
        sequence.Run(() =>
        {
            if (_conversation is not { Started: false, StopRequested: false } current || current.Ticket != ticket ||
                !ConversationContextAvailable() || !IsCurrentVoiceSubject(current.Subject))
            {
                return;
            }

            var observation = ObservePhoneConversation(ticket);
            if (!observation.Ready || observation.Ongoing && !observation.Participant)
            {
                return;
            }

            current.Started = true;
            StandardNatives.START_PRELOADED_CONVERSATION();
            started = true;
        });
        return started;
    }

    public bool IsOwnedPhoneConversation(Guid ticket, int ped)
    {
        if (_conversation is not { } current || current.Ticket != ticket || current.Subject.Ped != ped ||
            !ConversationContextAvailable() || !IsCurrentVoiceSubject(current.Subject))
        {
            return false;
        }

        var observed = ObservePhoneConversation(ticket);
        return observed.Participant || !current.Started && (!observed.Ongoing || observed.Ready) ||
            current.Started && !observed.Ongoing && (observed.Loaded || observed.Ready);
    }

    public bool TryReleasePhoneConversation(Guid ticket, bool allowStop)
    {
        bool released = false;
        sequence.Run(() =>
        {
            if (_conversation is not { } current || current.Ticket != ticket)
            {
                return;
            }

            current.StopRequested |= allowStop;
            var observed = ObservePhoneConversation(ticket);
            if (CanConfirmConversationEnded(current, observed))
            {
                CompleteConversation(current);
                released = true;
                return;
            }

            if (!current.StopRequested || current.StopSubmitted || !ConversationContextAvailable() ||
                !IsCurrentVoiceSubject(current.Subject) || !observed.Participant ||
                !(observed.Ongoing || observed.PhoneCall || observed.Ready || observed.Loaded))
            {
                return;
            }

            current.StopSubmitted = true;
            _ = StandardNatives.STOP_SCRIPTED_CONVERSATION(false);
            observed = ObservePhoneConversation(ticket);
            if (CanConfirmConversationEnded(current, observed))
            {
                CompleteConversation(current);
                released = true;
            }
        });
        return released;
    }

    private static bool CanConfirmConversationEnded(ConversationReservation current, GameConversationObservation observed)
    {
        if (!observed.Tracked || !Volatile.Read(ref current.ActivityObserved) || observed.Ongoing ||
            observed.PhoneCall || observed.Ready || observed.Loaded ||
            observed.Participant && (observed.PlayerSpeech || observed.RemoteSpeech))
        {
            current.IdleSince = null;
            return false;
        }
        long now = Stopwatch.GetTimestamp();
        current.IdleSince ??= now;
        return Stopwatch.GetElapsedTime(current.IdleSince.Value, now) >= TimeSpan.FromMilliseconds(250);
    }

    private void CompleteConversation(ConversationReservation current)
    {
        Recovery.CompleteConversation(current.Ticket);
        _conversation = null;
    }

    public void ClearSubtitle(string label) =>
        StandardNatives.CLEAR_THIS_PRINT(AssetName(label).ToUpperInvariant());

    public int Language => StandardNatives.GET_CURRENT_LANGUAGE();

    public int DefaultRenderId => StandardNatives.GET_DEFAULT_SCRIPT_RENDERTARGET_RENDER_ID();

    public void DrawToRenderTarget(int renderId, int drawOrder, Action draw)
    {
        ArgumentNullException.ThrowIfNull(draw);
        if (renderId <= 0 || drawOrder is < 0 or > 7)
        {
            throw new ArgumentOutOfRangeException(nameof(renderId));
        }

        sequence.Run(() =>
        {
            int defaultId = DefaultRenderId;
            if (defaultId < 0 || renderId == defaultId)
            {
                throw new InvalidOperationException("Expected a non-HUD render target.");
            }

            try
            {
                StandardNatives.SET_TEXT_RENDER_ID(renderId);
                StandardNatives.RESET_SCRIPT_GFX_ALIGN();
                StandardNatives.SET_SCRIPT_GFX_DRAW_ORDER(drawOrder);
                draw();
            }
            finally
            {
                try
                {
                    StandardNatives.SET_TEXT_RENDER_ID(defaultId);
                }
                finally
                {
                    StandardNatives.SET_SCRIPT_GFX_DRAW_ORDER(1);
                    StandardNatives.RESET_SCRIPT_GFX_ALIGN();
                }
            }
        });
    }

    public void TextBounded(
        string text,
        float left,
        float right,
        float y,
        float scale,
        int font,
        GameColor color,
        bool centered)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (!float.IsFinite(left) || !float.IsFinite(right) ||
            !float.IsFinite(y) || !float.IsFinite(scale) ||
            left < 0f || right > 1f || left >= right || scale <= 0f)
        {
            throw new ArgumentException("Invalid text bounds.");
        }

        sequence.Run(() =>
        {
            StandardNatives.SET_TEXT_FONT(font);
            StandardNatives.SET_TEXT_SCALE(scale, scale);
            StandardNatives.BEGIN_TEXT_COMMAND_GET_SCREEN_WIDTH_OF_DISPLAY_TEXT("STRING");
            StandardNatives.ADD_TEXT_COMPONENT_SUBSTRING_PLAYER_NAME(text);
            float width = StandardNatives.END_TEXT_COMMAND_GET_SCREEN_WIDTH_OF_DISPLAY_TEXT(true);
            float available = right - left;
            float fitted = float.IsFinite(width) && width > available
                ? scale * available / width
                : scale;

            StandardNatives.SET_TEXT_SCALE(fitted, fitted);
            StandardNatives.SET_TEXT_COLOUR(color.R, color.G, color.B, color.A);
            StandardNatives.SET_TEXT_RIGHT_JUSTIFY(false);
            StandardNatives.SET_TEXT_CENTRE(centered);
            StandardNatives.SET_TEXT_WRAP(left, right);
            StandardNatives.BEGIN_TEXT_COMMAND_DISPLAY_TEXT("STRING");
            StandardNatives.ADD_TEXT_COMPONENT_SUBSTRING_PLAYER_NAME(text);
            StandardNatives.END_TEXT_COMMAND_DISPLAY_TEXT(centered ? (left + right) / 2f : left, y, 0);
        });
    }

    public IScriptTextureResourceLease RequestTexture(
        IScriptTextureResourceScope scope,
        GameTexture texture)
    {
        ArgumentNullException.ThrowIfNull(scope);
        Check("REQUEST_STREAMED_TEXTURE_DICT");
        Check("SET_STREAMED_TEXTURE_DICT_AS_NO_LONGER_NEEDED");
        return scope.AcquireTexture(AssetName(texture.Dictionary));
    }

    public bool TryReadScriptGlobals(ReadOnlySpan<int> indices, Span<int> values, out string status)
    {
        if (indices.Length is < 1 or > 64 || values.Length != indices.Length)
        {
            status = "INVALID_GLOBAL_READ_REQUEST";
            return false;
        }

        values.Clear();
        if (!natives.GameBuild.Current.IsSupported || StandardNatives.NETWORK_IS_SESSION_ACTIVE() ||
            StandardNatives.NETWORK_IS_GAME_IN_PROGRESS())
        {
            status = "LOCAL_STORY_MODE_REQUIRED";
            return false;
        }

        for (int index = 0; index < indices.Length; index++)
        {
            var result = memory.ReadScriptGlobalInt32(indices[index]);
            if (!result.IsSuccess)
            {
                values.Clear();
                status = $"global={indices[index]}; status={result.Status}";
                return false;
            }

            values[index] = result.Value;
        }

        status = "Success";
        return true;
    }

    public bool TryReplaceScriptGlobals(string edition, int build, IReadOnlyList<GameGlobalChange> changes, out string status)
    {
        ArgumentNullException.ThrowIfNull(changes);
        var current = natives.GameBuild.Current;
        if (!current.IsSupported || current.Edition.ToString() != edition || current.Build != build ||
            changes.Count is < 1 or > 32 || changes.Select(change => change.Index).Distinct().Count() != changes.Count ||
            StandardNatives.NETWORK_IS_SESSION_ACTIVE() || StandardNatives.NETWORK_IS_GAME_IN_PROGRESS() ||
            StandardNatives.GET_MISSION_FLAG() || StandardNatives.IS_CUTSCENE_ACTIVE() ||
            StandardNatives.IS_PLAYER_SWITCH_IN_PROGRESS())
        {
            status = "GLOBAL_WRITE_CONTEXT_REJECTED";
            return false;
        }

        var batch = changes.ToArray();
        bool success = false;
        string detail = "GLOBAL_WRITE_NOT_SUBMITTED";
        sequence.Run(() =>
        {
            foreach (var change in batch)
            {
                var observed = memory.ReadScriptGlobalInt32(change.Index);
                if (!observed.IsSuccess || observed.Value != change.Expected)
                {
                    detail = $"GLOBAL_COMPARE_FAILED index={change.Index}; expected={change.Expected}; observed={observed.Value}; status={observed.Status}";
                    return;
                }
            }

            List<GameGlobalChange> applied = [];
            foreach (var change in batch.Where(change => change.Expected != change.Replacement))
            {
                var result = memory.TryReplaceScriptGlobalInt32(change.Index, change.Expected, change.Replacement);
                if (result != LocalDataStatus.Success)
                {
                    bool rollback = true;
                    var observed = memory.ReadScriptGlobalInt32(change.Index);
                    if (observed.IsSuccess && observed.Value == change.Replacement)
                    {
                        applied.Add(change);
                    }

                    for (int i = applied.Count - 1; i >= 0; i--)
                    {
                        var previous = applied[i];
                        rollback &= memory.TryReplaceScriptGlobalInt32(previous.Index, previous.Replacement, previous.Expected) == LocalDataStatus.Success;
                    }

                    detail = $"GLOBAL_WRITE_FAILED index={change.Index}; status={result}; rollback={rollback}";
                    return;
                }

                applied.Add(change);
            }

            success = true;
            detail = "GLOBAL_WRITE_VERIFIED";
        });

        status = detail;
        return success;
    }

    public bool TrySetPhoneCallPose(GameVoiceSubject subject, bool active)
    {
        if (!IsCurrentVoiceSubject(subject) || StandardNatives.IS_MOBILE_PHONE_CALL_ONGOING() ||
            StandardNatives.NETWORK_IS_SESSION_ACTIVE() || StandardNatives.NETWORK_IS_GAME_IN_PROGRESS() ||
            StandardNatives.GET_MISSION_FLAG() || StandardNatives.IS_CUTSCENE_ACTIVE() ||
            StandardNatives.IS_PLAYER_SWITCH_IN_PROGRESS())
        {
            return false;
        }

        var ped = new Alloc8orStandardNatives.Source.Ped(subject.Ped);
        StandardNatives.TASK_USE_MOBILE_PHONE(ped, active, 1);
        return true;
    }

    public bool SubtitlePreferenceEnabled => StandardNatives.IS_SUBTITLE_PREFERENCE_SWITCHED_ON();

    public string InspectInt32Output()
    {
        var build = natives.GameBuild.Current;
        if (!natives.Catalog.TryGet("GET_ACTUAL_SCREEN_RESOLUTION", out var descriptor) ||
            !descriptor.Supports(build) ||
            descriptor.GetVariant(build.Edition) is not
            {
                ReturnType: NativeAbiType.Void,
                Parameters: [{ Type: NativeAbiType.Int32Pointer }, { Type: NativeAbiType.Int32Pointer }]
            })
        {
            return "resolutionNative=unsupported";
        }

        KnownNativeInt32Output width = new(int.MinValue);
        KnownNativeInt32Output height = new(int.MinValue + 1);
        known.Invoke(descriptor.Hash, [KnownNativeArgument.Int32Output(width), KnownNativeArgument.Int32Output(height)]);
        return $"resolution={width.Value}x{height.Value}; widthChanged={width.Changed}; heightChanged={height.Changed}";
    }

    public LoadedMovieStatus FindLoadedMovie(string name, out int handle)
    {
        var result = InspectLoadedMovie(name);
        handle = result.Status == LoadedMovieStatus.Available ? result.RawHandle.GetValueOrDefault() : 0;
        return result.Status;
    }

    public MovieLookupObservation InspectLoadedMovie(string name)
    {
        string movie = AssetName(name);
        var build = natives.GameBuild.Current;
        bool? filename = null;
        if (natives.Catalog.TryGet("HAS_SCALEFORM_MOVIE_FILENAME_LOADED", out var filenameDescriptor) &&
            filenameDescriptor.Supports(build) && filenameDescriptor.GetVariant(build.Edition) is
            {
                ReturnType: NativeAbiType.Boolean32,
                Parameters: [{ Type: NativeAbiType.ConstCharPointer }]
            })
        {
            filename = known.Invoke(filenameDescriptor.Hash, [KnownNativeArgument.Text(movie)]).AsBoolean();
        }

        if (!natives.Catalog.TryGet("_HAS_SCALEFORM_MOVIE_NAMED_LOADED", out var descriptor) ||
            !descriptor.Supports(build) || descriptor.GetVariant(build.Edition) is not
            {
                ReturnType: NativeAbiType.Boolean32,
                Parameters: [{ Type: NativeAbiType.Int32Pointer }, { Type: NativeAbiType.ConstCharPointer }]
            })
        {
            return new(filename, null, null, null, null, LoadedMovieStatus.Unsupported);
        }

        KnownNativeInt32Output output = new(int.MinValue);
        bool found = known.Invoke(descriptor.Hash,
            [KnownNativeArgument.Int32Output(output), KnownNativeArgument.Text(movie)]).AsBoolean();
        bool loaded = output.Changed && output.Value > 0 && IsMovieLoaded(output.Value);
        return new(filename, found, output.Value, output.Changed, loaded,
            found && loaded ? LoadedMovieStatus.Available : LoadedMovieStatus.NotLoaded);
    }

    public bool IsTextureLoaded(GameTexture texture) =>
        StandardNatives.HAS_STREAMED_TEXTURE_DICT_LOADED(texture.Dictionary);

    public void DrawLoadedTexture(GameTexture texture, float x, float y, float w, float h, GameColor c)
    {
        if (!IsTextureLoaded(texture))
        {
            throw new InvalidOperationException("Texture dictionary has not been loaded by its owner.");
        }

        StandardNatives.DRAW_SPRITE(
            texture.Dictionary, texture.Name, x, y, w, h,
            0f, c.R, c.G, c.B, c.A, false, new NativeAny(0));
    }

    public void Rectangle(float x, float y, float w, float h, GameColor c) =>
        StandardNatives.DRAW_RECT(x, y, w, h, c.R, c.G, c.B, c.A, false);

    public void Text(string text, float x, float y, float scale, int font, GameColor c, bool centered)
    {
        ArgumentNullException.ThrowIfNull(text);
        sequence.Run(() =>
        {
            StandardNatives.SET_TEXT_FONT(font);
            StandardNatives.SET_TEXT_SCALE(scale, scale);
            StandardNatives.SET_TEXT_COLOUR(c.R, c.G, c.B, c.A);
            StandardNatives.SET_TEXT_CENTRE(centered);
            StandardNatives.SET_TEXT_RIGHT_JUSTIFY(false);
            StandardNatives.SET_TEXT_WRAP(0f, 1f);
            StandardNatives.BEGIN_TEXT_COMMAND_DISPLAY_TEXT("STRING");
            StandardNatives.ADD_TEXT_COMPONENT_SUBSTRING_PLAYER_NAME(text);
            StandardNatives.END_TEXT_COMMAND_DISPLAY_TEXT(x, y, 0);
        });
    }

    private ulong Check(string name)
    {
        if (!natives.Catalog.TryGet(name, out var descriptor))
        {
            throw new NotSupportedException($"Missing native: {name}");
        }

        known.Validate(descriptor.Hash);
        return descriptor.Hash;
    }

    public IScriptNativeResourceLease RequestMovie(IScriptNativeResourceScope scope, string name)
    {
        Check("REQUEST_SCALEFORM_MOVIE_INSTANCE");
        Check("SET_SCALEFORM_MOVIE_AS_NO_LONGER_NEEDED");
        return scope.AcquireMovie(AssetName(name));
    }

    public bool IsMovieLoaded(int handle) =>
        handle > 0 && StandardNatives.HAS_SCALEFORM_MOVIE_LOADED(handle);

    public bool CallMovie(int handle, string method, params MovieArgument[] arguments)
    {
        if (handle <= 0 || !IsMovieLoaded(handle))
        {
            return false;
        }

        if (method.Length == 0 || method.Length > 100 ||
            method.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '_')) || arguments.Length > 32)
        {
            throw new ArgumentException("Invalid Scaleform invocation.");
        }

        foreach (var a in arguments)
        {
            bool valid = a.Kind switch
            {
                MovieArgumentKind.Integer => a.Value is int,
                MovieArgumentKind.Float => a.Value is float f && float.IsFinite(f),
                MovieArgumentKind.Boolean => a.Value is bool,
                MovieArgumentKind.String or MovieArgumentKind.Label or MovieArgumentKind.TextureName =>
                    a.Value is string s && s.Length <= 512 && !s.Contains('\0', StringComparison.Ordinal),
                _ => false
            };

            if (!valid)
            {
                throw new ArgumentException("Invalid Scaleform argument.");
            }
        }

        bool success = false;
        sequence.Run(() =>
        {
            if (!StandardNatives.BEGIN_SCALEFORM_MOVIE_METHOD(handle, method))
            {
                return;
            }

            try
            {
                foreach (var argument in arguments)
                {
                    switch (argument)
                    {
                        case { Kind: MovieArgumentKind.Integer, Value: int integer }:
                            StandardNatives.SCALEFORM_MOVIE_METHOD_ADD_PARAM_INT(integer);
                            break;
                        case { Kind: MovieArgumentKind.Float, Value: float number }:
                            StandardNatives.SCALEFORM_MOVIE_METHOD_ADD_PARAM_FLOAT(number);
                            break;
                        case { Kind: MovieArgumentKind.Boolean, Value: bool boolean }:
                            StandardNatives.SCALEFORM_MOVIE_METHOD_ADD_PARAM_BOOL(boolean);
                            break;
                        case { Kind: MovieArgumentKind.TextureName, Value: string texture }:
                            StandardNatives.SCALEFORM_MOVIE_METHOD_ADD_PARAM_TEXTURE_NAME_STRING(texture);
                            break;
                        case { Kind: MovieArgumentKind.Label, Value: string label }:
                            StandardNatives.BEGIN_TEXT_COMMAND_SCALEFORM_STRING(label.ToUpperInvariant());
                            StandardNatives.END_TEXT_COMMAND_SCALEFORM_STRING();
                            break;
                        case { Kind: MovieArgumentKind.String, Value: string text }:
                            StandardNatives.BEGIN_TEXT_COMMAND_SCALEFORM_STRING("STRING");
                            StandardNatives.ADD_TEXT_COMPONENT_SUBSTRING_PLAYER_NAME(text);
                            StandardNatives.END_TEXT_COMMAND_SCALEFORM_STRING();
                            break;
                        default:
                            throw new ArgumentException("Invalid Scaleform argument.", nameof(arguments));
                    }
                }

                success = true;
            }
            finally
            {
                StandardNatives.END_SCALEFORM_MOVIE_METHOD();
            }
        });
        return success;
    }

    public void DrawMovie(int handle, float x, float y, float w, float h) =>
        StandardNatives.DRAW_SCALEFORM_MOVIE(handle, x, y, w, h, 255, 255, 255, 255, 0);

    public IScriptNativeResourceLease PlayFrontendSound(
        IScriptNativeResourceScope scope, string sound, string soundSet)
    {
        Check("GET_SOUND_ID");
        Check("STOP_SOUND");
        Check("RELEASE_SOUND_ID");
        var lease = scope.AcquireSound();
        try
        {
            StandardNatives.PLAY_SOUND_FRONTEND(lease.Handle, sound, soundSet, true);
            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    public bool TryBeginMovieIntQuery(int handle, string method, out int ticket)
    {
        ticket = 0;
        ArgumentException.ThrowIfNullOrWhiteSpace(method);
        if (method.Length > 100 || method.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '_')))
        {
            throw new ArgumentException("Invalid Scaleform method.", nameof(method));
        }

        Check("BEGIN_SCALEFORM_MOVIE_METHOD");
        Check("END_SCALEFORM_MOVIE_METHOD_RETURN_VALUE");
        Check("IS_SCALEFORM_MOVIE_METHOD_RETURN_VALUE_READY");
        Check("GET_SCALEFORM_MOVIE_METHOD_RETURN_VALUE_INT");
        int pending = 0;
        sequence.Run(() =>
        {
            if (IsMovieLoaded(handle) && StandardNatives.BEGIN_SCALEFORM_MOVIE_METHOD(handle, method))
            {
                pending = StandardNatives.END_SCALEFORM_MOVIE_METHOD_RETURN_VALUE();
            }
        });

        ticket = pending;
        return ticket > 0;
    }

    public bool TryReadMovieIntQuery(int ticket, out int value)
    {
        value = 0;
        if (ticket <= 0)
        {
            return false;
        }

        bool ready = false;
        int result = 0;
        sequence.Run(() =>
        {
            if (StandardNatives.IS_SCALEFORM_MOVIE_METHOD_RETURN_VALUE_READY(ticket))
            {
                result = StandardNatives.GET_SCALEFORM_MOVIE_METHOD_RETURN_VALUE_INT(ticket);
                ready = true;
            }
        });

        value = result;
        return ready;
    }

    public bool TryReadPhonePosition(out Vector3 position)
    {
        position = default;
        var build = natives.GameBuild.Current;
        if (!natives.Catalog.TryGet("GET_MOBILE_PHONE_POSITION", out var descriptor) ||
            !descriptor.Supports(build) ||
            descriptor.GetVariant(build.Edition) is not
            {
                ReturnType: NativeAbiType.Void,
                Parameters: [{ Type: NativeAbiType.Vector3Pointer }]
            })
        {
            return false;
        }

        KnownNativeVector3Output output = new();
        known.Invoke(descriptor.Hash, [KnownNativeArgument.Vector3Output(output)]);
        position = output.Value;
        return float.IsFinite(position.X) && float.IsFinite(position.Y) && float.IsFinite(position.Z);
    }

    public PhoneRenderTargetObservation ReadPhoneRenderTarget()
    {
        var build = natives.GameBuild.Current;
        if (!natives.Catalog.TryGet("GET_MOBILE_PHONE_RENDER_ID", out var descriptor) ||
            !descriptor.Supports(build) ||
            descriptor.GetVariant(build.Edition) is not
            {
                ReturnType: NativeAbiType.Void,
                Parameters: [{ Type: NativeAbiType.Int32Pointer }]
            })
        {
            return new(false, null, null);
        }

        KnownNativeInt32Output output = new(int.MinValue);
        known.Invoke(descriptor.Hash, [KnownNativeArgument.Int32Output(output)]);
        return new(true, output.Value, DefaultRenderId, output.Changed);
    }

    public bool TryReadPhoneRenderId(out int renderId)
    {
        var observation = ReadPhoneRenderTarget();
        renderId = observation.RawId ?? -1;
        return observation.Usable;
    }
}