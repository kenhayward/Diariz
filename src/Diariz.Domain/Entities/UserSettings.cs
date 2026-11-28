namespace Diariz.Domain.Entities;

/// <summary>Per-user preferences (1:1 with <see cref="ApplicationUser"/>, shared primary key).
///
/// It used to carry the user's own LLM endpoint, key, model, context window, timeout and reasoning
/// settings. Those moved to the platform in 0.221.0 (see <see cref="LlmModel"/>) - which model answers is
/// no longer a per-user choice - and the columns were dropped rather than left unread, so nothing can
/// quietly go on writing them.</summary>
public class UserSettings
{
    public Guid UserId { get; set; }
    public ApplicationUser? User { get; set; }

    /// <summary>Master switch for chat tool calling. Null falls back to the server default
    /// (<c>Chat:ToolsEnabled</c>).</summary>
    public bool? ChatToolsEnabled { get; set; }

    /// <summary>Explicit per-tool on/off overrides, a JSON object of <c>{ "tool_name": bool }</c>. A tool
    /// absent from the map follows the server default, so tools added later default correctly. Null = no
    /// overrides.</summary>
    public string? ChatToolOverridesJson { get; set; }

    /// <summary>The user's native language (BCP-47), used as the default target when translating
    /// transcripts. Null = not set.</summary>
    public string? NativeLanguage { get; set; }

    /// <summary>The language the app UI is shown in (BCP-47). Null = follow the browser / default.</summary>
    public string? UiLanguage { get; set; }

    /// <summary>The default spoken language for this user's recordings (BCP-47). Null = let Whisper detect
    /// it per recording. Deliberately separate from <see cref="NativeLanguage"/>: that is the user's own
    /// language and the default translation target, and plenty of people record meetings in a language
    /// that is not their own.</summary>
    public string? TranscriptionLanguage { get; set; }

    /// <summary>The language the AI writes this user's recording content in - summaries and titles, minutes,
    /// action items, tags, folder summaries and formulas (BCP-47, from the supported list). Null = say nothing
    /// and let the model choose, as before the setting existed. Chat, translation and OCR are unaffected:
    /// each has its own idea of the right language. Applied by <c>LlmOutputLanguageHandler</c>.</summary>
    public string? AiOutputLanguage { get; set; }

    /// <summary>Google OAuth refresh token (offline access to the user's Calendar), encrypted at rest —
    /// never returned to clients. Null = the user hasn't connected Google data access.</summary>
    public string? GoogleRefreshTokenEncrypted { get; set; }

    /// <summary>The user granted read access to their Google Calendar.</summary>
    public bool GoogleCalendarGranted { get; set; }

    /// <summary>The user has opted in to mirroring their desktop Outlook calendar into Diariz. Off by default:
    /// installing the desktop app changes nothing until this is set, and the desktop never opens Outlook until
    /// the web app reports it. This is the <b>privacy</b> switch - it gates storing meeting bodies and attendee
    /// email addresses server-side - and is deliberately separate from the per-device
    /// <see cref="OutlookCalendarSource.Enabled"/> plumbing flag. Turning it off purges every source and, by
    /// cascade, every stored event.</summary>
    public bool OutlookSyncEnabled { get; set; }

    /// <summary>Which Google calendars to consider for recording attribution + the Calendar overlay, as a
    /// JSON array of calendar ids. Null = the user hasn't chosen (fall back to the calendars they've made
    /// visible in Google + their primary).</summary>
    public string? GoogleSelectedCalendarIdsJson { get; set; }

    // ---- Profile (free-text, user-editable) ----
    public string? JobTitle { get; set; }
    public string? CompanyName { get; set; }
    public string? JobDescription { get; set; }
    public string? CompanyDescription { get; set; }

    /// <summary>The user's LinkedIn account name / handle (not a full URL).</summary>
    public string? LinkedIn { get; set; }

    /// <summary>Preferred colour theme for the web UI (default <see cref="ThemePreference.Auto"/>).</summary>
    public ThemePreference Theme { get; set; } = ThemePreference.Auto;

    /// <summary>Where a new recording lands in the user's Personal room (default
    /// <see cref="RecordingPlacementMode.SelectedFolder"/> - the folder they had selected when they pressed
    /// Record).</summary>
    public RecordingPlacementMode RecordingPlacementMode { get; set; } = RecordingPlacementMode.SelectedFolder;

    /// <summary>The fixed folder for <see cref="RecordingPlacementMode.SpecificFolder"/>. Null in the other
    /// modes (and null = Ungrouped even in SpecificFolder mode, if the chosen folder was later deleted).</summary>
    public Guid? RecordingPlacementSectionId { get; set; }

    /// <summary>The recording an administrator last chose to test an AI model against, in the model editor's
    /// test rail. Null = they have never chosen, or the recording has since been deleted.
    ///
    /// <para>Deliberately NOT a foreign key. It is resolved on read instead: an administrator's convenience
    /// setting must never be a reason a user's recording cannot be deleted, and a nullable tracked FK would
    /// not enforce anything anyway (EF nulls it before the delete).</para>
    ///
    /// <para>Per user rather than per platform: the test runs against the caller's OWN recordings, so a
    /// shared value would point most administrators at a recording they cannot use.</para></summary>
    public Guid? LlmTestRecordingId { get; set; }

    // ---- Recording started from a calendar event ----
    // These apply only to a take started by Join-and-record on a calendar event, where the meeting's end time
    // is known. A recording started from the Record button is unaffected.

    /// <summary>Whether such a recording ends by itself, rather than running until the user presses Stop.
    /// Off by default - stopping is the user's business unless they opt in. The two settings below are the
    /// conditions, and are inert while this is false.</summary>
    public bool CalendarAutoStopEnabled { get; set; }

    /// <summary>Minutes to keep recording past the invite's end time (default 3), so the wrap-up after a
    /// meeting nominally finishes is still captured.</summary>
    public int CalendarAutoStopAfterMinutes { get; set; } = DefaultCalendarAutoStopAfterMinutes;

    /// <summary>Seconds of continuous near-silence that also ends the recording (default 30) - the meeting
    /// broke up early. Only counts once something has been heard, so a recording started before anyone
    /// speaks is never killed at the outset.</summary>
    public int CalendarSilenceStopSeconds { get; set; } = DefaultCalendarSilenceStopSeconds;

    public const int DefaultCalendarAutoStopAfterMinutes = 3;
    public const int DefaultCalendarSilenceStopSeconds = 30;

    // ---- Transcript presentation ----

    /// <summary>Whether consecutive same-speaker segments are collapsed into single blocks automatically,
    /// once a recording has been transcribed and its speakers identified - the same collapse the transcript
    /// toolbar's Merge action performs on demand. Off by default: it is permanent for that transcription
    /// version, so it is opted into rather than assumed. Turning it off and re-transcribing is the way back
    /// to granular segments.</summary>
    public bool AutoMergeSpeakerSegments { get; set; }

    // ---- AI steps for new recordings ----
    // What a new recording's Recording.Auto* flags are set to when the client creating it does not say (the
    // REST API, MCP, n8n, the desktop app, a calendar join) and what the web recorder's AI popover starts from.
    // All on by default, so nothing changes for a user who never opens the setting.

    /// <summary>Summarise new recordings (which also names them).</summary>
    public bool DefaultAutoGenerateSummary { get; set; } = true;

    /// <summary>Generate meeting minutes for new recordings.</summary>
    public bool DefaultAutoGenerateMinutes { get; set; } = true;

    /// <summary>Extract action items from new recordings.</summary>
    public bool DefaultAutoExtractActions { get; set; } = true;

    /// <summary>Extract tags from new recordings.</summary>
    public bool DefaultAutoExtractTags { get; set; } = true;

    /// <summary>Index new recordings for semantic search and chat.</summary>
    public bool DefaultAutoGenerateEmbeddings { get; set; } = true;

    // ---- Chat ----

    /// <summary>The model this user last chose in the chat picker, or null to follow the platform's chat
    /// routing. FK to <see cref="LlmModel"/> with <c>ON DELETE SET NULL</c>: deleting a model must not be
    /// blocked because one user once picked it, and those users simply fall back to the default. That is
    /// the opposite of the Restrict on the routing table, where "in use" really should refuse the delete.
    ///
    /// Un-ticking a model's <see cref="LlmModel.ChatEnabled"/> does NOT clear this. The value is left
    /// pointing at the model and ignored while it is not offered, so re-ticking restores everyone's pick -
    /// a cleanup pass would have destroyed it.</summary>
    public Guid? ChatModelId { get; set; }
}
