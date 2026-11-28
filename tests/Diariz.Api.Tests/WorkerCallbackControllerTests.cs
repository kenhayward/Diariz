using Diariz.Api.Configuration;
using Diariz.Api.Contracts;
using Diariz.Api.Controllers;
using Diariz.Api.Services.Llm;
using Diariz.Api.Services;
using Diariz.Api.Tests.Infrastructure;
using Diariz.Domain;
using Diariz.Domain.Entities;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Diariz.Api.Tests;

public class WorkerCallbackControllerTests
{
    private const string Secret = "shared-secret";

    // Default: summarisation NOT configured, so Result leaves the recording at Transcribed.
    private static (WorkerCallbackController controller, DiarizDbContext db, FakeHubContext hub) Build(string presentedSecret)
    {
        var (controller, db, hub, _) = BuildEx(presentedSecret, summarizationEnabled: false);
        return (controller, db, hub);
    }

    private static (WorkerCallbackController controller, DiarizDbContext db, FakeHubContext hub, FakeJobQueue queue)
        BuildEx(string presentedSecret, bool summarizationEnabled, FakeSpeakerIdentification? identifier = null,
            string configuredSecret = Secret)
    {
        var db = TestDb.Create();
        var hub = new FakeHubContext();
        var queue = new FakeJobQueue();
        var summaryOpts = new SummarizationOptions { ApiBase = summarizationEnabled ? "http://llm.test/v1" : "" };
        var resolver = new LlmSettingsResolver(db, Options.Create(new LlmDefaultsOptions()), Options.Create(summaryOpts), new FakeApiKeyProtector(), new ChatModelCatalog(db, Options.Create(new LlmDefaultsOptions())));
        // Embeddings fall back to the summarisation endpoint, so they follow the same enable/disable toggle here.
        var embedding = new EmbeddingSettingsResolver(db, Options.Create(new EmbeddingOptions()), resolver);
        var controller = new WorkerCallbackController(
            db, hub, queue, resolver, embedding, identifier ?? new FakeSpeakerIdentification(new FakeSpeakerIdentifier()),
            Options.Create(new WorkerOptions { CallbackSecret = configuredSecret }),
            new CapturingWebhookPublisher(), Options.Create(new AppPublicOptions()),
            NullLogger<WorkerCallbackController>.Instance)
        {
            ControllerContext = Http.Context(headers: ("X-Worker-Secret", presentedSecret))
        };
        return (controller, db, hub, queue);
    }

    /// <summary>Give the recording's owner an explicit auto-merge preference. Absence of a row is itself a
    /// case under test, so this is opt-in rather than part of SeedQueuedRecording.</summary>
    private static async Task SeedAutoMerge(DiarizDbContext db, Guid userId, bool enabled)
    {
        db.UserSettings.Add(new UserSettings { UserId = userId, AutoMergeSpeakerSegments = enabled });
        await db.SaveChangesAsync();
    }

    private static async Task<(Guid recordingId, Guid transcriptionId)> SeedQueuedRecording(DiarizDbContext db, Guid userId)
    {
        var rec = new Recording { Id = Guid.NewGuid(), UserId = userId, Status = RecordingStatus.Queued };
        var tr = new Transcription { Id = Guid.NewGuid(), RecordingId = rec.Id, Model = "whisperx-large-v3", Version = 1 };
        db.Recordings.Add(rec);
        db.Transcriptions.Add(tr);
        await db.SaveChangesAsync();
        return (rec.Id, tr.Id);
    }

    [Fact]
    public async Task Result_PersistsWordTimingsOnEachSegment()
    {
        var (controller, db, _) = Build(Secret);
        var (_, transcriptionId) = await SeedQueuedRecording(db, Guid.NewGuid());

        await controller.Result(new TranscriptionResult(transcriptionId, "en", [
            new SegmentResult("SPEAKER_00", 1200, 2500, "Hello world",
                [new SegmentWord("Hello", 1200, 1600), new SegmentWord("world", 1700, 2500)]),
            new SegmentResult("SPEAKER_01", 3000, 3500, "Yes"),
        ]));

        var segs = db.Segments.OrderBy(s => s.Ordinal).ToList();
        Assert.Equal(2, SegmentWords.Parse(segs[0].WordsJson).Count);
        // A segment the worker sent no words for stays null, not "[]" - the split endpoint keys off null,
        // and an empty array would make an unsplittable segment look splittable.
        Assert.Null(segs[1].WordsJson);
    }

    [Fact]
    public async Task Result_WithWrongSecret_ReturnsUnauthorized()
    {
        var (controller, db, _) = Build(presentedSecret: "not-the-secret");
        var (_, transcriptionId) = await SeedQueuedRecording(db, Guid.NewGuid());

        var result = await controller.Result(new TranscriptionResult(transcriptionId, "en", []));

        Assert.IsType<UnauthorizedResult>(result);
    }

    [Fact]
    public async Task Result_WithNoConfiguredSecret_RejectsAnEmptyHeader()
    {
        var (controller, db, _, _) = BuildEx(presentedSecret: "", summarizationEnabled: false, configuredSecret: "");
        var (_, transcriptionId) = await SeedQueuedRecording(db, Guid.NewGuid());

        var result = await controller.Result(new TranscriptionResult(transcriptionId, "en", []));

        Assert.IsType<UnauthorizedResult>(result);
    }

    [Fact]
    public async Task Result_PersistsSegments_SeedsSpeakers_AndMarksTranscribed()
    {
        var (controller, db, hub) = Build(presentedSecret: Secret);
        var userId = Guid.NewGuid();
        var (recordingId, transcriptionId) = await SeedQueuedRecording(db, userId);

        var body = new TranscriptionResult(transcriptionId, "en",
        [
            new SegmentResult("SPEAKER_00", 0, 30000, "Hello"),
            new SegmentResult("SPEAKER_01", 1000, 2000, "Hi there"),
            new SegmentResult("SPEAKER_00", 2000, 3000, "How are you"),
        ]);

        var result = await controller.Result(body);

        Assert.IsType<OkResult>(result);

        var segments = await db.Segments.Where(s => s.TranscriptionId == transcriptionId)
            .OrderBy(s => s.Ordinal).ToListAsync();
        Assert.Equal(3, segments.Count);
        Assert.Equal([0, 1, 2], segments.Select(s => s.Ordinal));
        Assert.Equal("Hello", segments[0].Original);

        // One Speaker row per distinct label, default display name = label.
        var speakers = await db.Speakers.Where(s => s.RecordingId == recordingId).ToListAsync();
        Assert.Equal(2, speakers.Count);
        Assert.All(speakers, s => Assert.Equal(s.Label, s.DisplayName));

        var rec = await db.Recordings.FindAsync(recordingId);
        Assert.Equal(RecordingStatus.Transcribed, rec!.Status);

        // The owning user was notified over SignalR.
        var msg = Assert.Single(hub.Sent);
        Assert.Equal(userId.ToString(), msg.Group);
        Assert.Equal("RecordingStatusChanged", msg.Method);
    }

    [Fact]
    public async Task Result_NormalizesSegmentText_CollapsingRepeatedLineFeeds()
    {
        var (controller, db, _) = Build(presentedSecret: Secret);
        var (_, transcriptionId) = await SeedQueuedRecording(db, Guid.NewGuid());

        var body = new TranscriptionResult(transcriptionId, "en",
        [
            new SegmentResult("SPEAKER_00", 0, 1000, "Hello\n\n\nthere"),
            new SegmentResult("SPEAKER_00", 1000, 2000, "  spaced  "),
        ]);

        Assert.IsType<OkResult>(await controller.Result(body));

        var segments = await db.Segments.Where(s => s.TranscriptionId == transcriptionId)
            .OrderBy(s => s.Ordinal).ToListAsync();
        Assert.Equal("Hello\nthere", segments[0].Original); // repeated line feeds collapsed to one, no blank line
        Assert.Equal("spaced", segments[1].Original);
    }

    [Fact]
    public async Task Result_BackfillsDurationFromWorker()
    {
        var (controller, db, _) = Build(presentedSecret: Secret);
        var (recordingId, transcriptionId) = await SeedQueuedRecording(db, Guid.NewGuid());

        await controller.Result(new TranscriptionResult(transcriptionId, "en",
            [new SegmentResult("SPEAKER_00", 0, 5000, "hi")], Speakers: null, DurationMs: 5000));

        var rec = await db.Recordings.FindAsync(recordingId);
        Assert.Equal(5000, rec!.DurationMs);
    }

    [Fact]
    public async Task Result_PersistsProcessingTimeFromWorker()
    {
        var (controller, db, _) = Build(presentedSecret: Secret);
        var (_, transcriptionId) = await SeedQueuedRecording(db, Guid.NewGuid());

        await controller.Result(new TranscriptionResult(transcriptionId, "en",
            [new SegmentResult("SPEAKER_00", 0, 5000, "hi")], Speakers: null, DurationMs: 5000, ProcessingMs: 42000));

        var tr = await db.Transcriptions.FindAsync(transcriptionId);
        Assert.Equal(42000, tr!.ProcessingMs);
    }

    [Fact]
    public async Task Result_ClearsStaleErrorFromPreviousFailure()
    {
        var (controller, db, _) = Build(presentedSecret: Secret);
        var userId = Guid.NewGuid();
        var (recordingId, transcriptionId) = await SeedQueuedRecording(db, userId);

        // A prior attempt failed and left an error; a successful re-transcribe must clear it
        // so the recording does not show a stale error banner after it actually succeeds.
        var rec = await db.Recordings.FindAsync(recordingId);
        rec!.Error = "previous attempt blew up";
        await db.SaveChangesAsync();

        await controller.Result(new TranscriptionResult(transcriptionId, "en",
            [new SegmentResult("SPEAKER_00", 0, 30000, "Hello")]));

        var refreshed = await db.Recordings.FindAsync(recordingId);
        Assert.Equal(RecordingStatus.Transcribed, refreshed!.Status);
        Assert.Null(refreshed.Error);
    }

    [Fact]
    public async Task Result_BlankSpeakerLabel_StoredAsUnknown()
    {
        var (controller, db, _) = Build(presentedSecret: Secret);
        var (_, transcriptionId) = await SeedQueuedRecording(db, Guid.NewGuid());

        await controller.Result(new TranscriptionResult(transcriptionId, "en",
            [new SegmentResult("", 0, 500, "mumble")]));

        var seg = await db.Segments.SingleAsync(s => s.TranscriptionId == transcriptionId);
        Assert.Equal("UNKNOWN", seg.SpeakerLabel);
    }

    [Fact]
    public async Task Result_WhenSummarisationConfigured_MarksSummarizing_AndEnqueuesJob()
    {
        var (controller, db, hub, queue) = BuildEx(Secret, summarizationEnabled: true);
        var (recordingId, transcriptionId) = await SeedQueuedRecording(db, Guid.NewGuid());

        await controller.Result(new TranscriptionResult(transcriptionId, "en",
            [new SegmentResult("SPEAKER_00", 0, 30000, "Hello")]));

        // Transcript still persisted, but the pipeline auto-continues into summarisation.
        var rec = await db.Recordings.FindAsync(recordingId);
        Assert.Equal(RecordingStatus.Summarizing, rec!.Status);
        var job = Assert.Single(queue.SummarizationEnqueued);
        Assert.Equal(recordingId, job.RecordingId);
        Assert.Equal(transcriptionId, job.TranscriptionId);
        // Action items are extracted next; the callback no longer enqueues minutes directly — the actions
        // worker chains the minutes job when it finishes (so minutes render the canonical action set).
        var actionsJob = Assert.Single(queue.ActionsEnqueued);
        Assert.Equal(recordingId, actionsJob.RecordingId);
        Assert.Equal(transcriptionId, actionsJob.TranscriptionId);
        Assert.Empty(queue.MeetingMinutesEnqueued);
        // Tags are re-extracted on every (re)transcription — the processor replaces the previous set wholesale.
        var tagsJob = Assert.Single(queue.TagsEnqueued);
        Assert.Equal(recordingId, tagsJob.RecordingId);
        Assert.Equal(transcriptionId, tagsJob.TranscriptionId);
        // The owner is notified with the new status.
        Assert.Contains(hub.Sent, m => m.Method == "RecordingStatusChanged");
    }

    [Fact]
    public async Task Result_WhenSummarisationEnqueueFails_LeavesRecordingTranscribed()
    {
        // Committing Summarizing before the job exists is a one-way door: nothing but that job clears the
        // status, POST /summarize is a no-op while it is set, and the recording is stuck until someone
        // re-transcribes it. A Redis blip in this window must leave the recording in a status the user can
        // act on instead - Transcribed, from which Summarize works normally.
        var (controller, db, _, queue) = BuildEx(Secret, summarizationEnabled: true);
        var (recordingId, transcriptionId) = await SeedQueuedRecording(db, Guid.NewGuid());
        queue.ThrowOnSummarizationEnqueue = new InvalidOperationException("redis down");

        await Assert.ThrowsAsync<InvalidOperationException>(() => controller.Result(
            new TranscriptionResult(transcriptionId, "en",
                [new SegmentResult("SPEAKER_00", 0, 30000, "Hello")])));

        // The transcript itself is durable - the segments are the expensive part and must survive.
        var rec = await db.Recordings.FindAsync(recordingId);
        Assert.Equal(RecordingStatus.Transcribed, rec!.Status);
        Assert.Single(await db.Segments.Where(s => s.TranscriptionId == transcriptionId).ToListAsync());
    }

    [Fact]
    public async Task Result_WhenSummarisationNotConfigured_StaysTranscribed_AndDoesNotEnqueue()
    {
        var (controller, db, _, queue) = BuildEx(Secret, summarizationEnabled: false);
        var (recordingId, transcriptionId) = await SeedQueuedRecording(db, Guid.NewGuid());

        await controller.Result(new TranscriptionResult(transcriptionId, "en",
            [new SegmentResult("SPEAKER_00", 0, 30000, "Hello")]));

        Assert.Equal(RecordingStatus.Transcribed, (await db.Recordings.FindAsync(recordingId))!.Status);
        Assert.Empty(queue.SummarizationEnqueued);
        Assert.Empty(queue.ActionsEnqueued);
        Assert.Empty(queue.TagsEnqueued);
    }

    // A transcription that yields no segments means the audio held no recognisable speech - the commonest
    // cause being a capture that silently recorded nothing (e.g. sharing a screen on Linux, where Chromium
    // does not implement system-audio capture, so the stream carries no sound). That is a dead end for the
    // whole downstream pipeline, and it used to surface as the summariser's internal complaint
    // ("Transcription has no segments to summarise"), which describes the summariser's problem rather than
    // the user's. Fail it here, in the user's terms, and don't queue work that cannot succeed.
    [Fact]
    public async Task Result_WithNoSegments_MarksFailedWithNoSpeechMessage()
    {
        var (controller, db, hub, _) = BuildEx(Secret, summarizationEnabled: true);
        var (recordingId, transcriptionId) = await SeedQueuedRecording(db, Guid.NewGuid());

        var result = await controller.Result(new TranscriptionResult(transcriptionId, "en", []));

        Assert.IsType<OkResult>(result);
        var rec = await db.Recordings.FindAsync(recordingId);
        Assert.Equal(RecordingStatus.Failed, rec!.Status);
        Assert.Equal("No speech was detected in this recording.", rec.Error);
        // The owner still gets told, so the UI leaves its "transcribing" state.
        Assert.Contains(hub.Sent, m => m.Method == "RecordingStatusChanged");
    }

    [Fact]
    public async Task Result_WithNoSegments_DoesNotEnqueueDownstreamJobs()
    {
        var (controller, db, _, queue) = BuildEx(Secret, summarizationEnabled: true);
        var (_, transcriptionId) = await SeedQueuedRecording(db, Guid.NewGuid());

        await controller.Result(new TranscriptionResult(transcriptionId, "en", []));

        Assert.Empty(queue.SummarizationEnqueued);
        Assert.Empty(queue.ActionsEnqueued);
        Assert.Empty(queue.TagsEnqueued);
        Assert.Empty(queue.MeetingMinutesEnqueued);
    }

    [Fact]
    public async Task Result_StoresSpeakerEmbedding_AndAutoIdentifies()
    {
        var profileId = Guid.NewGuid();
        var inner = new FakeSpeakerIdentifier();
        inner.Nearest(profileId, "Alice", 0.1);
        var identifier = new FakeSpeakerIdentification(inner);
        var (controller, db, _, _) = BuildEx(Secret, summarizationEnabled: false, identifier);
        var (recordingId, transcriptionId) = await SeedQueuedRecording(db, Guid.NewGuid());

        await controller.Result(new TranscriptionResult(transcriptionId, "en",
            [new SegmentResult("SPEAKER_00", 0, 30000, "Hello")],
            Speakers: [new SpeakerEmbeddingResult("SPEAKER_00", [0.1f, 0.2f, 0.3f])]));

        var sp = await db.Speakers.SingleAsync(s => s.RecordingId == recordingId && s.Label == "SPEAKER_00");
        Assert.NotNull(sp.Embedding);
        Assert.Equal(profileId, sp.PersonId);
        Assert.Equal("Alice", sp.DisplayName);
        Assert.True(sp.IdentifiedAuto);
    }

    [Fact]
    public async Task Result_NoMatch_LeavesSpeakerAnonymous()
    {
        // An empty ranking: nobody in the gallery at all.
        var identifier = new FakeSpeakerIdentification(new FakeSpeakerIdentifier());
        var (controller, db, _, _) = BuildEx(Secret, summarizationEnabled: false, identifier);
        var (recordingId, transcriptionId) = await SeedQueuedRecording(db, Guid.NewGuid());

        await controller.Result(new TranscriptionResult(transcriptionId, "en",
            [new SegmentResult("SPEAKER_00", 0, 30000, "Hello")],
            Speakers: [new SpeakerEmbeddingResult("SPEAKER_00", [0.1f, 0.2f])]));

        var sp = await db.Speakers.SingleAsync(s => s.RecordingId == recordingId);
        Assert.Null(sp.PersonId);
        Assert.Equal("SPEAKER_00", sp.DisplayName);
        Assert.False(sp.IdentifiedAuto);
        Assert.NotNull(sp.Embedding); // embedding still stored for later enrolment
    }

    [Fact]
    public async Task Result_DoesNotOverrideManuallyNamedSpeaker()
    {
        var inner = new FakeSpeakerIdentifier();
        inner.Nearest(Guid.NewGuid(), "Alice", 0.1);
        var identifier = new FakeSpeakerIdentification(inner);
        var (controller, db, _, _) = BuildEx(Secret, summarizationEnabled: false, identifier);
        var (recordingId, transcriptionId) = await SeedQueuedRecording(db, Guid.NewGuid());
        // Pre-existing manual rename.
        db.Speakers.Add(new Speaker { Id = Guid.NewGuid(), RecordingId = recordingId, Label = "SPEAKER_00", DisplayName = "Bob" });
        await db.SaveChangesAsync();

        await controller.Result(new TranscriptionResult(transcriptionId, "en",
            [new SegmentResult("SPEAKER_00", 0, 30000, "Hello")],
            Speakers: [new SpeakerEmbeddingResult("SPEAKER_00", [0.1f])]));

        var sp = await db.Speakers.SingleAsync(s => s.RecordingId == recordingId);
        Assert.Equal("Bob", sp.DisplayName); // manual name preserved
        Assert.False(sp.IdentifiedAuto);
        Assert.NotNull(sp.Embedding); // embedding refreshed
    }

    [Fact]
    public async Task Failure_RecordsErrorAndMarksFailed()
    {
        var (controller, db, hub) = Build(presentedSecret: Secret);
        var (recordingId, transcriptionId) = await SeedQueuedRecording(db, Guid.NewGuid());

        var result = await controller.Failure(new TranscriptionFailure(transcriptionId, "model exploded"));

        Assert.IsType<OkResult>(result);
        var rec = await db.Recordings.FindAsync(recordingId);
        Assert.Equal(RecordingStatus.Failed, rec!.Status);
        Assert.Equal("model exploded", rec.Error);
        Assert.Single(hub.Sent);
    }

    // ---- Auto-merge (UserSettings.AutoMergeSpeakerSegments) ----

    /// <summary>The whole feature: with the owner opted in, the transcript arrives already collapsed.</summary>
    [Fact]
    public async Task Result_WithAutoMergeOn_CollapsesConsecutiveSameSpeakerSegments()
    {
        var (controller, db, _) = Build(presentedSecret: Secret);
        var userId = Guid.NewGuid();
        var (_, transcriptionId) = await SeedQueuedRecording(db, userId);
        await SeedAutoMerge(db, userId, enabled: true);

        await controller.Result(new TranscriptionResult(transcriptionId, "en",
        [
            new SegmentResult("SPEAKER_00", 0, 30000, "Hello"),
            new SegmentResult("SPEAKER_00", 1000, 2000, "World"),
            new SegmentResult("SPEAKER_01", 2000, 3000, "Hi there"),
        ]));

        var segs = await db.Segments.Where(s => s.TranscriptionId == transcriptionId)
            .OrderBy(s => s.Ordinal).ToListAsync();
        Assert.Equal(2, segs.Count);
        Assert.Equal("Hello\nWorld", segs[0].EffectiveText);
        Assert.Equal(0, segs[0].StartMs);
        Assert.Equal(2000, segs[0].EndMs);
        Assert.Equal("Hi there", segs[1].EffectiveText);
    }

    /// <summary>Pins the default. Every existing user must see byte-identical behaviour to before.</summary>
    [Fact]
    public async Task Result_WithAutoMergeOff_KeepsSegmentsGranular()
    {
        var (controller, db, _) = Build(presentedSecret: Secret);
        var userId = Guid.NewGuid();
        var (_, transcriptionId) = await SeedQueuedRecording(db, userId);
        await SeedAutoMerge(db, userId, enabled: false);

        await controller.Result(new TranscriptionResult(transcriptionId, "en",
        [
            new SegmentResult("SPEAKER_00", 0, 30000, "Hello"),
            new SegmentResult("SPEAKER_00", 1000, 2000, "World"),
        ]));

        Assert.Equal(2, await db.Segments.CountAsync(s => s.TranscriptionId == transcriptionId));
    }

    /// <summary>The settings row is created lazily, so plenty of owners have none. Absent means off.</summary>
    [Fact]
    public async Task Result_WithNoUserSettingsRow_KeepsSegmentsGranular()
    {
        var (controller, db, _) = Build(presentedSecret: Secret);
        var (_, transcriptionId) = await SeedQueuedRecording(db, Guid.NewGuid());

        await controller.Result(new TranscriptionResult(transcriptionId, "en",
        [
            new SegmentResult("SPEAKER_00", 0, 30000, "Hello"),
            new SegmentResult("SPEAKER_00", 1000, 2000, "World"),
        ]));

        Assert.Equal(2, await db.Segments.CountAsync(s => s.TranscriptionId == transcriptionId));
    }

    /// <summary>Pins where the hook sits: after voiceprint identification, not before it. Two diarization
    /// labels that the identifier resolved to one person are the same speaker, so they must merge - which
    /// only holds if the merge runs once SpeakerLabeling has assigned PersonId.</summary>
    [Fact]
    public async Task Result_WithAutoMergeOn_MergesTwoLabelsIdentifiedAsTheSamePerson()
    {
        var inner = new FakeSpeakerIdentifier();
        inner.Nearest(Guid.NewGuid(), "Alice", 0.1);
        var identifier = new FakeSpeakerIdentification(inner);
        var (controller, db, _, _) = BuildEx(Secret, summarizationEnabled: false, identifier);
        var userId = Guid.NewGuid();
        var (_, transcriptionId) = await SeedQueuedRecording(db, userId);
        await SeedAutoMerge(db, userId, enabled: true);

        // Both labels carry an embedding, so both go through identification and both land on Alice.
        var embedding = new float[192];
        await controller.Result(new TranscriptionResult(transcriptionId, "en",
            [
                new SegmentResult("SPEAKER_00", 0, 30000, "Hello"),
                new SegmentResult("SPEAKER_01", 30000, 60000, "World"),
            ],
            Speakers:
            [
                new SpeakerEmbeddingResult("SPEAKER_00", embedding),
                new SpeakerEmbeddingResult("SPEAKER_01", embedding),
            ]));

        var seg = Assert.Single(await db.Segments.Where(s => s.TranscriptionId == transcriptionId).ToListAsync());
        Assert.Equal("Hello\nWorld", seg.EffectiveText);
        Assert.Equal("SPEAKER_00", seg.SpeakerLabel); // the first label of the run is kept
    }

    // ---- Per-recording AI processing options (Recording.Auto*) ----
    // Every flag defaults to true, which is what the tests above run with: they pin that a recording nobody
    // opted out on is processed exactly as before. These pin what each flag switches off.

    private static async Task<(Guid recordingId, Guid transcriptionId)> SeedQueuedRecordingWith(
        DiarizDbContext db, Action<Recording> configure)
    {
        var rec = new Recording { Id = Guid.NewGuid(), UserId = Guid.NewGuid(), Status = RecordingStatus.Queued };
        configure(rec);
        var tr = new Transcription { Id = Guid.NewGuid(), RecordingId = rec.Id, Model = "whisperx-large-v3", Version = 1 };
        db.Recordings.Add(rec);
        db.Transcriptions.Add(tr);
        await db.SaveChangesAsync();
        return (rec.Id, tr.Id);
    }

    private static void AllOff(Recording r)
    {
        r.AutoGenerateSummary = false;
        r.AutoGenerateMinutes = false;
        r.AutoExtractActions = false;
        r.AutoExtractTags = false;
        r.AutoGenerateEmbeddings = false;
    }

    private static Task ResultHello(WorkerCallbackController controller, Guid transcriptionId) =>
        controller.Result(new TranscriptionResult(transcriptionId, "en",
            [new SegmentResult("SPEAKER_00", 0, 30000, "Hello")]));

    [Fact]
    public void NewRecording_DefaultsEveryProcessingFlagOn()
    {
        var rec = new Recording();
        Assert.True(rec.AutoGenerateSummary);
        Assert.True(rec.AutoGenerateMinutes);
        Assert.True(rec.AutoExtractActions);
        Assert.True(rec.AutoExtractTags);
        Assert.True(rec.AutoGenerateEmbeddings);
    }

    [Fact]
    public async Task Result_WithEveryProcessingFlagOff_StaysTranscribed_AndEnqueuesNoAiJob()
    {
        var (controller, db, _, queue) = BuildEx(Secret, summarizationEnabled: true);
        var (recordingId, transcriptionId) = await SeedQueuedRecordingWith(db, AllOff);

        await ResultHello(controller, transcriptionId);

        Assert.Equal(RecordingStatus.Transcribed, (await db.Recordings.FindAsync(recordingId))!.Status);
        Assert.Empty(queue.SummarizationEnqueued);
        Assert.Empty(queue.ActionsEnqueued);
        Assert.Empty(queue.MeetingMinutesEnqueued);
        Assert.Empty(queue.TagsEnqueued);
        Assert.Empty(queue.EmbeddingEnqueued);
    }

    [Fact]
    public async Task Result_WithDefaults_EnqueuesEmbeddings_AndActionsChainTheMinutes()
    {
        var (controller, db, _, queue) = BuildEx(Secret, summarizationEnabled: true);
        var (_, transcriptionId) = await SeedQueuedRecording(db, Guid.NewGuid());

        await ResultHello(controller, transcriptionId);

        Assert.True(Assert.Single(queue.ActionsEnqueued).RunMinutesAfterActions);
        Assert.Single(queue.EmbeddingEnqueued);
    }

    [Fact]
    public async Task Result_WithOnlySummaryOn_SummarisesAndNothingElse()
    {
        var (controller, db, _, queue) = BuildEx(Secret, summarizationEnabled: true);
        var (recordingId, transcriptionId) = await SeedQueuedRecordingWith(db, r => { AllOff(r); r.AutoGenerateSummary = true; });

        await ResultHello(controller, transcriptionId);

        Assert.Equal(RecordingStatus.Summarizing, (await db.Recordings.FindAsync(recordingId))!.Status);
        Assert.Single(queue.SummarizationEnqueued);
        Assert.Empty(queue.ActionsEnqueued);
        Assert.Empty(queue.MeetingMinutesEnqueued);
        Assert.Empty(queue.TagsEnqueued);
        Assert.Empty(queue.EmbeddingEnqueued);
    }

    [Fact]
    public async Task Result_WithOnlyTagsOn_ExtractsTagsWithoutSummarising()
    {
        var (controller, db, _, queue) = BuildEx(Secret, summarizationEnabled: true);
        var (recordingId, transcriptionId) = await SeedQueuedRecordingWith(db, r => { AllOff(r); r.AutoExtractTags = true; });

        await ResultHello(controller, transcriptionId);

        // Tags do not own the recording status: without a summary it settles on Transcribed.
        Assert.Equal(RecordingStatus.Transcribed, (await db.Recordings.FindAsync(recordingId))!.Status);
        Assert.Single(queue.TagsEnqueued);
        Assert.Empty(queue.SummarizationEnqueued);
        Assert.Empty(queue.ActionsEnqueued);
    }

    [Fact]
    public async Task Result_WithActionsButNotMinutes_ExtractsActionsWithoutChainingMinutes()
    {
        var (controller, db, _, queue) = BuildEx(Secret, summarizationEnabled: true);
        var (_, transcriptionId) = await SeedQueuedRecordingWith(db, r => { AllOff(r); r.AutoExtractActions = true; });

        await ResultHello(controller, transcriptionId);

        Assert.False(Assert.Single(queue.ActionsEnqueued).RunMinutesAfterActions);
        Assert.Empty(queue.MeetingMinutesEnqueued);
    }

    [Fact]
    public async Task Result_WithMinutesButNotActions_EnqueuesTheMinutesDirectly()
    {
        var (controller, db, _, queue) = BuildEx(Secret, summarizationEnabled: true);
        var (recordingId, transcriptionId) = await SeedQueuedRecordingWith(db, r => { AllOff(r); r.AutoGenerateMinutes = true; });

        await ResultHello(controller, transcriptionId);

        // No actions job to chain them, so the callback queues the minutes itself.
        Assert.Empty(queue.ActionsEnqueued);
        var job = Assert.Single(queue.MeetingMinutesEnqueued);
        Assert.Equal(recordingId, job.RecordingId);
        Assert.Equal(transcriptionId, job.TranscriptionId);
    }

    [Fact]
    public async Task Result_WithMinutesOn_ButNoSummarisationModel_DoesNotEnqueueTheMinutes()
    {
        var (controller, db, _, queue) = BuildEx(Secret, summarizationEnabled: false);
        var (_, transcriptionId) = await SeedQueuedRecordingWith(db, r => { AllOff(r); r.AutoGenerateMinutes = true; });

        await ResultHello(controller, transcriptionId);

        Assert.Empty(queue.MeetingMinutesEnqueued);
    }

    [Fact]
    public async Task Result_WithEmbeddingsOff_DoesNotIndexTheTranscript()
    {
        var (controller, db, _, queue) = BuildEx(Secret, summarizationEnabled: true);
        var (_, transcriptionId) = await SeedQueuedRecordingWith(db, r => r.AutoGenerateEmbeddings = false);

        await ResultHello(controller, transcriptionId);

        Assert.Empty(queue.EmbeddingEnqueued);
        // The other steps are unaffected.
        Assert.Single(queue.SummarizationEnqueued);
        Assert.Single(queue.TagsEnqueued);
    }
}
