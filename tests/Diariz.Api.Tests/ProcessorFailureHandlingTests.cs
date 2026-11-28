using Diariz.Api.Contracts;
using Diariz.Api.Services;
using Diariz.Api.Services.Llm;
using Diariz.Api.Tests.Infrastructure;
using Diariz.Api.Webhooks;
using Diariz.Domain;
using Diariz.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Diariz.Api.Tests;

/// <summary>What the post-transcription processors do when something around the model call goes wrong: a newer
/// transcription landing mid-call, an embedding service returning a partial answer, minutes that never got
/// written, a SignalR nudge that fails. In each case the good data already stored must survive, and work that
/// does not depend on the failed part must still happen.</summary>
public class ProcessorFailureHandlingTests
{
    private static async Task<(Recording rec, Transcription tr)> Seed(DiarizDbContext db, int segments = 2)
    {
        var rec = new Recording
        {
            Id = Guid.NewGuid(), UserId = Guid.NewGuid(), Name = "Named", Title = "R", BlobKey = "k",
            Status = RecordingStatus.Summarized,
        };
        var tr = new Transcription { Id = Guid.NewGuid(), RecordingId = rec.Id, Model = "whisperx", Version = 1 };
        db.Recordings.Add(rec);
        db.Transcriptions.Add(tr);
        db.Speakers.Add(new Speaker { Id = Guid.NewGuid(), RecordingId = rec.Id, Label = "SPEAKER_00", DisplayName = "Alice" });
        for (var i = 0; i < segments; i++)
            db.Segments.Add(new Segment
            {
                Id = Guid.NewGuid(), TranscriptionId = tr.Id, SpeakerLabel = "SPEAKER_00",
                StartMs = i * 1000, EndMs = i * 1000 + 900, Original = $"We agreed on the budget, part {i}.", Ordinal = i,
            });
        await db.SaveChangesAsync();
        return (rec, tr);
    }

    /// <summary>A re-transcription that finishes while an older job is waiting on the model.</summary>
    private static Action AddNewerTranscription(DiarizDbContext db, Guid recordingId) => () =>
    {
        db.Transcriptions.Add(new Transcription
        {
            Id = Guid.NewGuid(), RecordingId = recordingId, Model = "whisperx", Version = 2,
        });
        db.SaveChanges();
    };

    // ---- Tags ----

    [Fact]
    public async Task Tags_DiscardTheResult_WhenANewerTranscriptionLandsDuringTheCall()
    {
        using var db = TestDb.Create();
        var (rec, tr) = await Seed(db);
        db.RecordingTags.Add(new RecordingTag
        {
            Id = Guid.NewGuid(), RecordingId = rec.Id, Tag = "Earlier", Weight = 0.5, Status = RecordingTagStatus.Suggested,
        });
        await db.SaveChangesAsync();
        var client = new FakeTagsClient(onCall: AddNewerTranscription(db, rec.Id))
        {
            Result = { new ExtractedTag("Stale Result", 0.9) },
        };

        await TagsProcessor.ProcessAsync(db, client, new FakeLlmSettingsResolver(), new FakeHubContext(),
            new TagsJob(rec.Id, tr.Id), TagsPrompt.DefaultTemplate, NullLogger.Instance,
            new CapturingWebhookPublisher(), "");

        // The old job's answer describes a transcript that is no longer current: it must not replace anything,
        // and the marker stays unset so the newer transcription's own job is the one that settles it.
        var tags = await db.RecordingTags.Where(t => t.RecordingId == rec.Id).Select(t => t.Tag).ToListAsync();
        Assert.Equal(["Earlier"], tags);
        Assert.Null((await db.Recordings.FindAsync(rec.Id))!.TagsExtractedAt);
    }

    [Fact]
    public async Task Tags_StillPublishTheWebhook_WhenTheBrowserNudgeFails()
    {
        using var db = TestDb.Create();
        var (rec, tr) = await Seed(db);
        var webhooks = new CapturingWebhookPublisher();

        await TagsProcessor.ProcessAsync(db, new FakeTagsClient { Result = { new ExtractedTag("Budget", 0.9) } },
            new FakeLlmSettingsResolver(), new FakeHubContext { ThrowOnSend = new InvalidOperationException("hub down") },
            new TagsJob(rec.Id, tr.Id), TagsPrompt.DefaultTemplate, NullLogger.Instance, webhooks, "");

        // The tags are committed before the nudge; a disconnected browser must not swallow the event an
        // integration is waiting for.
        Assert.Single(await db.RecordingTags.Where(t => t.RecordingId == rec.Id).ToListAsync());
        Assert.Contains(webhooks.Published, p => p.EventType == WebhookEventTypes.RecordingTagsReady);
    }

    // ---- Embeddings ----

    [Fact]
    public async Task Embeddings_KeepTheExistingIndex_WhenTheServiceReturnsTooFewVectors()
    {
        using var db = TestDb.Create();
        var (rec, tr) = await Seed(db, segments: 120); // enough text for several chunks
        var resolver = new FakeEmbeddingSettingsResolver();
        await EmbeddingProcessor.ProcessAsync(db, new FakeEmbeddingClient(), resolver,
            new EmbeddingJob(rec.Id, tr.Id), NullLogger.Instance);
        var before = await db.TranscriptChunks.Where(c => c.RecordingId == rec.Id).Select(c => c.Id).ToListAsync();
        Assert.True(before.Count > 1);

        // A struggling endpoint answers with one vector for many inputs.
        var partial = new FakeEmbeddingClient { Vectors = [new[] { 1f, 0f, 0f }] };
        await Assert.ThrowsAsync<InvalidOperationException>(() => EmbeddingProcessor.ProcessAsync(
            db, partial, resolver, new EmbeddingJob(rec.Id, tr.Id), NullLogger.Instance));

        // Replacing a working index with chunks most of which cannot be found by meaning would be worse than
        // leaving it: the previous chunks stay.
        var after = await db.TranscriptChunks.Where(c => c.RecordingId == rec.Id).Select(c => c.Id).ToListAsync();
        Assert.Equal(before.OrderBy(x => x), after.OrderBy(x => x));
    }

    [Fact]
    public async Task Embeddings_DoNotOverwriteANewerTranscriptionsIndex_WithAnOlderJobsResult()
    {
        using var db = TestDb.Create();
        var (rec, tr) = await Seed(db);
        var client = new FakeEmbeddingClient(onCall: AddNewerTranscription(db, rec.Id));

        await EmbeddingProcessor.ProcessAsync(db, client, new FakeEmbeddingSettingsResolver(),
            new EmbeddingJob(rec.Id, tr.Id), NullLogger.Instance);

        Assert.Empty(await db.TranscriptChunks.Where(c => c.RecordingId == rec.Id).ToListAsync());
    }

    [Fact]
    public async Task Embeddings_StillClearTheIndex_ForATranscriptWithNoText()
    {
        using var db = TestDb.Create();
        var (rec, tr) = await Seed(db);
        var resolver = new FakeEmbeddingSettingsResolver();
        await EmbeddingProcessor.ProcessAsync(db, new FakeEmbeddingClient(), resolver,
            new EmbeddingJob(rec.Id, tr.Id), NullLogger.Instance);
        var empty = new Transcription { Id = Guid.NewGuid(), RecordingId = rec.Id, Model = "whisperx", Version = 2 };
        db.Transcriptions.Add(empty);
        await db.SaveChangesAsync();

        await EmbeddingProcessor.ProcessAsync(db, new FakeEmbeddingClient(), resolver,
            new EmbeddingJob(rec.Id, empty.Id), NullLogger.Instance);

        // Chunks of a transcript that has been replaced would surface text the recording no longer has.
        Assert.Empty(await db.TranscriptChunks.Where(c => c.RecordingId == rec.Id).ToListAsync());
    }

    // ---- Minutes ----

    private static async Task<Formula> AttachAdditionalFormulaAsync(DiarizDbContext db, Recording rec)
    {
        var formula = new Formula
        {
            Id = Guid.NewGuid(), Scope = FormulaScope.Platform, Name = "Follow-up email",
            ContentJson = TemplateContent.FromPrompt("Draft the follow-up.").Serialize(),
            Context = FormulaContext.Transcript, Enabled = true,
        };
        db.Formulas.Add(formula);
        var type = MeetingTypes.With(db, TemplateContent.FromPrompt("Minutes."), title: "T");
        await db.SaveChangesAsync();
        db.MeetingTypeFormulas.Add(new MeetingTypeFormula
        {
            Id = Guid.NewGuid(), MeetingTypeId = type.Id, FormulaId = formula.Id, Ordinal = 0,
        });
        rec.MeetingTypeId = type.Id;
        await db.SaveChangesAsync();
        return formula;
    }

    [Fact]
    public async Task Minutes_ThatFailToGenerate_DoNotStartTheTypesAdditionalFormulas()
    {
        using var db = TestDb.Create();
        var (rec, tr) = await Seed(db);
        await AttachAdditionalFormulaAsync(db, rec);
        var queue = new FakeJobQueue();

        await MeetingMinutesProcessor.ProcessAsync(
            db, new FakeMeetingTypeMinutesGenerator { ThrowOnCall = new InvalidOperationException("LLM down") },
            new FakeLlmSettingsResolver(), new FakeHubContext(), queue, new MeetingMinutesJob(rec.Id, tr.Id),
            NullLogger.Instance, new CapturingWebhookPublisher(), "");

        // An additional formula may read the minutes, and on a struggling model it would only fail the same way:
        // with no minutes written, none is started.
        Assert.Empty(queue.FormulaRunJobs);
        Assert.Empty(await db.FormulaResults.Where(r => r.RecordingId == rec.Id).ToListAsync());
    }

    [Fact]
    public async Task Minutes_StillStartTheAdditionalFormulas_AndTheWebhook_WhenTheBrowserNudgeFails()
    {
        using var db = TestDb.Create();
        var (rec, tr) = await Seed(db);
        var formula = await AttachAdditionalFormulaAsync(db, rec);
        var queue = new FakeJobQueue();
        var webhooks = new CapturingWebhookPublisher();

        await MeetingMinutesProcessor.ProcessAsync(
            db, new FakeMeetingTypeMinutesGenerator { Result = "# Minutes" }, new FakeLlmSettingsResolver(),
            new FakeHubContext { ThrowOnSend = new InvalidOperationException("hub down") }, queue,
            new MeetingMinutesJob(rec.Id, tr.Id), NullLogger.Instance, webhooks, "");

        Assert.Equal("# Minutes", (await db.MeetingMinutes.SingleAsync()).Text);
        Assert.Equal([formula.Id], queue.FormulaRunJobs.Select(j => j.FormulaId));
        Assert.Contains(webhooks.Published, p => p.EventType == WebhookEventTypes.RecordingMinutesReady);
    }
}
