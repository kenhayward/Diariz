using System.Text;
using Diariz.Api.Contracts;
using Diariz.Api.Controllers;
using Diariz.Api.Tests.Infrastructure;
using Diariz.Domain;
using Diariz.Domain.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Diariz.Api.Tests;

/// <summary>
/// The live-capture lifecycle: begin, chunk, finalise. These are the ownership, permission and
/// idempotency rules - anything that needs a real unique constraint, a real blob store or a real
/// Redis stream is in <c>LiveChunkFlowTests</c> in the integration project instead.
/// </summary>
public class LiveRecordingControllerTests
{
    private static BeginLiveRecordingRequest Req(
        Guid? sessionId = null, Guid? roomId = null, Guid? sectionId = null,
        DateTimeOffset? startedAt = null, long expectedDurationMs = 30 * 60 * 1000) =>
        new("Standup", RecordingSource.Microphone, sectionId, roomId, startedAt,
            sessionId ?? Guid.NewGuid(), expectedDurationMs);

    [Fact]
    public async Task Begin_CreatesRecordingWithLiveStatus_AndPlacesItInThePersonalRoom()
    {
        using var db = TestDb.Create();
        var me = Guid.NewGuid();
        await LiveTestSupport.SeedUser(db, me);
        var controller = LiveTestSupport.Build(db, me);

        var result = await controller.BeginLive(Req());

        var dto = Assert.IsType<LiveRecordingDto>(Assert.IsType<CreatedAtActionResult>(result.Result).Value);
        var rec = await db.Recordings.SingleAsync(r => r.Id == dto.Id);
        Assert.Equal(RecordingStatus.Live, rec.Status);
        Assert.Equal(me, rec.UserId);
        // No audio has arrived, so there is nothing to point a blob key at yet.
        Assert.Equal("", rec.BlobKey);
        Assert.Equal(0, rec.SizeBytes);
        Assert.True(await db.RoomRecordings.AnyAsync(rr => rr.RecordingId == dto.Id));
    }

    [Fact]
    public async Task Begin_WithoutProcessingOptions_TakesTheOwnersDefaults()
    {
        // A calendar join or the desktop app sends no options: the owner's setting decides.
        using var db = TestDb.Create();
        var me = Guid.NewGuid();
        await LiveTestSupport.SeedUser(db, me);
        db.UserSettings.Add(new UserSettings { UserId = me, DefaultAutoGenerateSummary = false, DefaultAutoExtractTags = false });
        await db.SaveChangesAsync();

        var result = await LiveTestSupport.Build(db, me).BeginLive(Req());

        var dto = (LiveRecordingDto)((CreatedAtActionResult)result.Result!).Value!;
        var rec = await db.Recordings.SingleAsync(r => r.Id == dto.Id);
        Assert.False(rec.AutoGenerateSummary);
        Assert.False(rec.AutoExtractTags);
        Assert.True(rec.AutoGenerateMinutes);
        Assert.True(rec.AutoExtractActions);
        Assert.True(rec.AutoGenerateEmbeddings);
    }

    [Fact]
    public async Task Begin_WithProcessingOptions_UsesThem()
    {
        using var db = TestDb.Create();
        var me = Guid.NewGuid();
        await LiveTestSupport.SeedUser(db, me);

        var result = await LiveTestSupport.Build(db, me).BeginLive(Req() with
        {
            AutoGenerateSummary = false, AutoGenerateMinutes = false, AutoExtractActions = false,
            AutoExtractTags = true, AutoGenerateEmbeddings = false,
        });

        var dto = (LiveRecordingDto)((CreatedAtActionResult)result.Result!).Value!;
        var rec = await db.Recordings.SingleAsync(r => r.Id == dto.Id);
        Assert.False(rec.AutoGenerateSummary);
        Assert.False(rec.AutoGenerateMinutes);
        Assert.False(rec.AutoExtractActions);
        Assert.True(rec.AutoExtractTags);
        Assert.False(rec.AutoGenerateEmbeddings);
    }

    [Fact]
    public async Task Begin_TellsTheClientWhereToCutItsChunks()
    {
        // Sent with the session rather than fetched, and sent at all so the latency/diarization
        // trade-off is a deployment setting: shorter chunks put the transcript closer to the room and
        // give the diarizer less to cluster speakers in. A client that had to be redeployed to change it
        // could not be retuned against a real meeting.
        using var db = TestDb.Create();
        var me = Guid.NewGuid();
        await LiveTestSupport.SeedUser(db, me);

        var result = await LiveTestSupport.Build(db, me).BeginLive(Req());

        var dto = (LiveRecordingDto)((CreatedAtActionResult)result.Result!).Value!;
        Assert.NotNull(dto.ChunkLimits);
        // Milliseconds on the wire; the setting is in seconds, because that is how a person thinks
        // about "how far behind the room am I willing to be".
        Assert.Equal(6_000, dto.ChunkLimits!.MinMs);
        Assert.Equal(12_000, dto.ChunkLimits.MaxMs);
        Assert.Equal(700, dto.ChunkLimits.PauseMs);
    }

    [Fact]
    public async Task Begin_IntoASharedRoomWithoutCreateRecording_Returns403()
    {
        // Exactly the gate Upload applies. A second entry point that quietly dropped it would be a
        // permission bypass, so this is the guard that matters most in this file.
        using var db = TestDb.Create();
        var me = Guid.NewGuid();
        await LiveTestSupport.SeedUser(db, me);
        var room = await LiveTestSupport.SeedSharedRoomWithoutPermission(db, me);
        var controller = LiveTestSupport.Build(db, me);

        var result = await controller.BeginLive(Req(roomId: room));

        var status = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(StatusCodes.Status403Forbidden, status.StatusCode);
        Assert.False(await db.Recordings.AnyAsync(r => r.UserId == me));
    }

    [Fact]
    public async Task Begin_WhenTheEstimateWouldExceedQuota_Returns413()
    {
        using var db = TestDb.Create();
        var me = Guid.NewGuid();
        await LiveTestSupport.SeedUser(db, me, quotaBytes: 1024);
        var controller = LiveTestSupport.Build(db, me);

        var result = await controller.BeginLive(Req(expectedDurationMs: 60 * 60 * 1000));

        Assert.Equal(413, Assert.IsType<ObjectResult>(result.Result).StatusCode);
        Assert.False(await db.Recordings.AnyAsync(r => r.UserId == me));
    }

    [Fact]
    public async Task Begin_WithAnImplausibleStartedAt_FallsBackToCreatedAt()
    {
        // A skewed or hostile clock must not poison calendar matching, but it must never cost the
        // user their recording either - the same rule Upload applies.
        using var db = TestDb.Create();
        var me = Guid.NewGuid();
        await LiveTestSupport.SeedUser(db, me);
        var controller = LiveTestSupport.Build(db, me);

        var result = await controller.BeginLive(Req(startedAt: DateTimeOffset.UtcNow.AddYears(5)));

        var dto = Assert.IsType<LiveRecordingDto>(Assert.IsType<CreatedAtActionResult>(result.Result).Value);
        var rec = await db.Recordings.SingleAsync(r => r.Id == dto.Id);
        Assert.Null(rec.StartedAt);
    }

    [Fact]
    public async Task Begin_StoresTheClientSessionId()
    {
        // The session id is what stops a second device interleaving its chunks into this recording,
        // so it has to survive the round trip rather than being echoed back from the request.
        using var db = TestDb.Create();
        var me = Guid.NewGuid();
        await LiveTestSupport.SeedUser(db, me);
        var controller = LiveTestSupport.Build(db, me);
        var session = Guid.NewGuid();

        var result = await controller.BeginLive(Req(sessionId: session));

        var dto = Assert.IsType<LiveRecordingDto>(Assert.IsType<CreatedAtActionResult>(result.Result).Value);
        var rec = await db.Recordings.SingleAsync(r => r.Id == dto.Id);
        Assert.Equal(session, rec.LiveSessionId);
        Assert.Equal(session, dto.SessionId);
    }

    // ---- PUT /api/recordings/{id}/chunks/{sequence} ----

    private static FormFile Chunk(string body = "chunk-bytes") =>
        new(new MemoryStream(Encoding.UTF8.GetBytes(body)), 0, Encoding.UTF8.GetByteCount(body),
            "chunk", "chunk.webm")
        {
            Headers = new HeaderDictionary(),
            ContentType = "audio/webm",
        };

    private static async Task<(Guid RecordingId, Guid SessionId)> BeginAsync(
        DiarizDbContext db, Guid userId, RecordingsController controller)
    {
        var session = Guid.NewGuid();
        var result = await controller.BeginLive(Req(sessionId: session));
        var dto = (LiveRecordingDto)((CreatedAtActionResult)result.Result!).Value!;
        return (dto.Id, session);
    }

    [Fact]
    public async Task PutChunk_StoresTheBlobAndCreatesTheRow()
    {
        using var db = TestDb.Create();
        var me = Guid.NewGuid();
        await LiveTestSupport.SeedUser(db, me);
        var storage = new FakeAudioStorage();
        var controller = LiveTestSupport.Build(db, me, storage: storage);
        var (id, session) = await BeginAsync(db, me, controller);

        var result = await controller.PutChunk(id, 0, Chunk(), session, startMs: 0, endMs: 30_000);

        Assert.IsType<NoContentResult>(result);
        var chunk = await db.RecordingChunks.SingleAsync(c => c.RecordingId == id);
        Assert.Equal(0, chunk.Sequence);
        Assert.Equal(30_000, chunk.EndMs);
        // Zero-padded so a plain object-store listing sorts into capture order.
        Assert.EndsWith("/chunks/00000.webm", chunk.BlobKey);
        Assert.True(storage.Objects.ContainsKey(chunk.BlobKey));
    }

    [Fact]
    public async Task PutChunk_Twice_IsIdempotent()
    {
        // The retry path. Every flaky network in production exercises this, and a version that
        // appended would break finalise's contiguity check as well as double-charging quota.
        using var db = TestDb.Create();
        var me = Guid.NewGuid();
        await LiveTestSupport.SeedUser(db, me);
        var storage = new FakeAudioStorage();
        var controller = LiveTestSupport.Build(db, me, storage: storage);
        var (id, session) = await BeginAsync(db, me, controller);

        await controller.PutChunk(id, 0, Chunk("first-attempt"), session, 0, 30_000);
        await controller.PutChunk(id, 0, Chunk("retry-wins"), session, 0, 30_000);

        var chunk = Assert.Single(await db.RecordingChunks.Where(c => c.RecordingId == id).ToListAsync());
        Assert.Equal("retry-wins", Encoding.UTF8.GetString(storage.Objects[chunk.BlobKey]));
        Assert.Equal(Encoding.UTF8.GetByteCount("retry-wins"), chunk.SizeBytes);
        var rec = await db.Recordings.SingleAsync(r => r.Id == id);
        Assert.Equal(Encoding.UTF8.GetByteCount("retry-wins"), rec.SizeBytes);
    }

    [Fact]
    public async Task PutChunk_ForAnotherUsersRecording_Returns404()
    {
        // 404 rather than 403: confirming the id exists would leak that it does.
        using var db = TestDb.Create();
        var me = Guid.NewGuid();
        var other = Guid.NewGuid();
        await LiveTestSupport.SeedUser(db, me);
        await LiveTestSupport.SeedUser(db, other);
        var (id, session) = await BeginAsync(db, other, LiveTestSupport.Build(db, other));

        var result = await LiveTestSupport.Build(db, me).PutChunk(id, 0, Chunk(), session, 0, 30_000);

        Assert.IsType<NotFoundResult>(result);
        Assert.False(await db.RecordingChunks.AnyAsync());
    }

    [Fact]
    public async Task PutChunk_WithAMismatchedSessionId_Returns409()
    {
        // A second device signed in as the same user. Interleaving its chunks would silently corrupt
        // the recording, so it is refused rather than merged.
        using var db = TestDb.Create();
        var me = Guid.NewGuid();
        await LiveTestSupport.SeedUser(db, me);
        var controller = LiveTestSupport.Build(db, me);
        var (id, _) = await BeginAsync(db, me, controller);

        var result = await controller.PutChunk(id, 0, Chunk(), Guid.NewGuid(), 0, 30_000);

        Assert.Equal(StatusCodes.Status409Conflict, Assert.IsType<ObjectResult>(result).StatusCode);
        Assert.False(await db.RecordingChunks.AnyAsync());
    }

    [Fact]
    public async Task PutChunk_WhenTheRecordingIsNotLive_Returns409()
    {
        using var db = TestDb.Create();
        var me = Guid.NewGuid();
        await LiveTestSupport.SeedUser(db, me);
        var controller = LiveTestSupport.Build(db, me);
        var (id, session) = await BeginAsync(db, me, controller);
        (await db.Recordings.SingleAsync(r => r.Id == id)).Status = RecordingStatus.Transcribed;
        await db.SaveChangesAsync();

        var result = await controller.PutChunk(id, 0, Chunk(), session, 0, 30_000);

        Assert.Equal(StatusCodes.Status409Conflict, Assert.IsType<ObjectResult>(result).StatusCode);
    }

    [Fact]
    public async Task PutChunk_WithAnEmptyBody_Returns400()
    {
        using var db = TestDb.Create();
        var me = Guid.NewGuid();
        await LiveTestSupport.SeedUser(db, me);
        var controller = LiveTestSupport.Build(db, me);
        var (id, session) = await BeginAsync(db, me, controller);

        var result = await controller.PutChunk(id, 0, Chunk(""), session, 0, 30_000);

        Assert.IsType<BadRequestObjectResult>(result);
    }

    // ---- DELETE /api/recordings/{id}/live ----

    [Fact]
    public async Task DiscardLive_RemovesTheRecordingAndItsChunkBlobs()
    {
        // Called when a take is stopped while the begin call was still in flight. The reaper would
        // collect it eventually, but the user would see a stray recording in their list first.
        using var db = TestDb.Create();
        var me = Guid.NewGuid();
        await LiveTestSupport.SeedUser(db, me);
        var storage = new FakeAudioStorage();
        var controller = LiveTestSupport.Build(db, me, storage: storage);
        var (id, session) = await BeginAsync(db, me, controller);
        await controller.PutChunk(id, 0, Chunk(), session, 0, 30_000);
        var chunkKey = (await db.RecordingChunks.SingleAsync(c => c.RecordingId == id)).BlobKey;

        var result = await controller.DiscardLive(id);

        Assert.IsType<NoContentResult>(result);
        Assert.False(await db.Recordings.AnyAsync(r => r.Id == id));
        Assert.False(await db.RecordingChunks.AnyAsync(c => c.RecordingId == id));
        Assert.False(storage.Objects.ContainsKey(chunkKey), "the chunk blob should be freed, not orphaned");
    }

    [Fact]
    public async Task DiscardLive_ForAnotherUsersRecording_Returns404()
    {
        using var db = TestDb.Create();
        var me = Guid.NewGuid();
        var other = Guid.NewGuid();
        await LiveTestSupport.SeedUser(db, me);
        await LiveTestSupport.SeedUser(db, other);
        var (id, _) = await BeginAsync(db, other, LiveTestSupport.Build(db, other));

        Assert.IsType<NotFoundResult>(await LiveTestSupport.Build(db, me).DiscardLive(id));
        Assert.True(await db.Recordings.AnyAsync(r => r.Id == id));
    }

    [Fact]
    public async Task DiscardLive_RefusesARecordingThatIsNoLongerLive()
    {
        // Once finalise has started, the chunks are the worker's input. Deleting them from under it
        // would fail the merge rather than tidy anything.
        using var db = TestDb.Create();
        var me = Guid.NewGuid();
        await LiveTestSupport.SeedUser(db, me);
        var controller = LiveTestSupport.Build(db, me);
        var (id, _) = await BeginAsync(db, me, controller);
        (await db.Recordings.SingleAsync(r => r.Id == id)).Status = RecordingStatus.Merging;
        await db.SaveChangesAsync();

        var result = await controller.DiscardLive(id);

        Assert.Equal(StatusCodes.Status409Conflict, Assert.IsType<ObjectResult>(result).StatusCode);
        Assert.True(await db.Recordings.AnyAsync(r => r.Id == id));
    }

    [Fact]
    public async Task DeleteRecording_ForALiveCaptureWithNoBlobYet_Succeeds()
    {
        // A live recording has no canonical blob until finalise, and one that failed at the merge never
        // gets one. Before live capture existed every recording always had a key, so the delete path
        // handed object storage whatever BlobKey held - which for these is the empty string. Found by
        // deleting a failed capture on a real stack and getting a 500.
        using var db = TestDb.Create();
        var me = Guid.NewGuid();
        await LiveTestSupport.SeedUser(db, me);
        var storage = new ThrowsOnEmptyKeyStorage();
        var controller = LiveTestSupport.Build(db, me, storage: storage);
        var (id, _) = await BeginAsync(db, me, controller);

        var result = await controller.Delete(id);

        Assert.IsType<NoContentResult>(result);
        Assert.False(await db.Recordings.AnyAsync(r => r.Id == id));
    }

    [Fact]
    public async Task DeleteAudio_ForALiveCapture_Returns409_RatherThanTouchingStorage()
    {
        // "Delete the audio to reclaim space" is meaningless for a capture that is still running, and
        // the empty BlobKey would reach object storage on the way to finding that out.
        using var db = TestDb.Create();
        var me = Guid.NewGuid();
        await LiveTestSupport.SeedUser(db, me);
        var storage = new ThrowsOnEmptyKeyStorage();
        var controller = LiveTestSupport.Build(db, me, storage: storage);
        var (id, _) = await BeginAsync(db, me, controller);

        var result = await controller.DeleteAudio(id);

        Assert.Equal(StatusCodes.Status409Conflict, Assert.IsType<ObjectResult>(result).StatusCode);
        Assert.Null((await db.Recordings.SingleAsync(r => r.Id == id)).AudioDeletedAt);
    }

    [Fact]
    public async Task Retranscribe_ForALiveCapture_Returns409_AndLeavesTheCaptureRunning()
    {
        // A live capture has no canonical blob until finalise, so the job would carry an empty key and
        // fail in the worker. Worse, queuing it flips the recording out of Live, after which every chunk
        // and the finalise itself are refused - the capture stops and the reaper never collects it
        // (issue #838).
        using var db = TestDb.Create();
        var me = Guid.NewGuid();
        await LiveTestSupport.SeedUser(db, me);
        var queue = new FakeJobQueue();
        var controller = LiveTestSupport.Build(db, me, queue);
        var (id, _) = await BeginAsync(db, me, controller);

        var result = await controller.Retranscribe(id, new RetranscribeRequest(Model: null));

        Assert.Equal(StatusCodes.Status409Conflict, Assert.IsType<ObjectResult>(result).StatusCode);
        Assert.Empty(queue.Enqueued);
        Assert.False(await db.Transcriptions.AnyAsync(t => t.RecordingId == id));
        Assert.Equal(RecordingStatus.Live, (await db.Recordings.SingleAsync(r => r.Id == id)).Status);
    }

    [Fact]
    public async Task Retranscribe_WhileTheChunksAreBeingMerged_Returns409()
    {
        // Merging still has no blob, and the merge callback queues the transcription itself.
        using var db = TestDb.Create();
        var me = Guid.NewGuid();
        await LiveTestSupport.SeedUser(db, me);
        var queue = new FakeJobQueue();
        var controller = LiveTestSupport.Build(db, me, queue);
        var (id, _) = await BeginAsync(db, me, controller);
        (await db.Recordings.SingleAsync(r => r.Id == id)).Status = RecordingStatus.Merging;
        await db.SaveChangesAsync();

        var result = await controller.Retranscribe(id, new RetranscribeRequest(Model: null));

        Assert.Equal(StatusCodes.Status409Conflict, Assert.IsType<ObjectResult>(result).StatusCode);
        Assert.Empty(queue.Enqueued);
        Assert.Equal(RecordingStatus.Merging, (await db.Recordings.SingleAsync(r => r.Id == id)).Status);
    }

    /// <summary>Rejects an empty key the way a real object store does, so a test cannot pass by handing
    /// one to a fake that shrugs.</summary>
    private sealed class ThrowsOnEmptyKeyStorage : FakeAudioStorage
    {
        public override Task DeleteAsync(string key, CancellationToken ct = default)
        {
            if (string.IsNullOrEmpty(key)) throw new InvalidOperationException("empty object key");
            return base.DeleteAsync(key, ct);
        }
    }

    // ---- live transcription is queued from the chunk upload ----

    [Fact]
    public async Task PutChunk_QueuesTheChunkForLiveTranscription()
    {
        using var db = TestDb.Create();
        var me = Guid.NewGuid();
        await LiveTestSupport.SeedUser(db, me);
        var queue = new FakeJobQueue();
        var controller = LiveTestSupport.Build(db, me, queue);
        var (id, session) = await BeginAsync(db, me, controller);

        await controller.PutChunk(id, 0, Chunk(), session, 0, 30_000);
        await controller.PutChunk(id, 1, Chunk(), session, 30_000, 60_000);

        Assert.Equal(2, queue.LiveChunkEnqueued.Count);
        var second = queue.LiveChunkEnqueued[1];
        Assert.Equal(1, second.Sequence);
        Assert.EndsWith("/chunks/00000.webm", second.PrevBlobKey);
        Assert.True(second.OverlapMs > 0, "later chunks prepend the previous tail");
        // Sequence 0 has nothing before it, so no overlap to correct for.
        Assert.Null(queue.LiveChunkEnqueued[0].PrevBlobKey);
        Assert.Equal(0, queue.LiveChunkEnqueued[0].OverlapMs);
    }

    [Fact]
    public async Task TheOverlapIsThePreviousChunksRealDuration_NotAFixedWindow()
    {
        // The worker prepends the WHOLE previous chunk - a WebM fragment cannot be byte-sliced mid
        // cluster, so there is no way to hand it just the last few seconds. The overlap it is told to
        // trim must therefore be that chunk's real duration. A fixed 3s constant made every segment
        // after the first chunk land 27s late in the transcript, and the old assertion here - merely
        // that the overlap was positive - was satisfied by exactly that wrong constant.
        using var db = TestDb.Create();
        var me = Guid.NewGuid();
        await LiveTestSupport.SeedUser(db, me);
        var queue = new FakeJobQueue();
        var controller = LiveTestSupport.Build(db, me, queue);
        var (id, session) = await BeginAsync(db, me, controller);

        await controller.PutChunk(id, 0, Chunk(), session, 0, 30_000);
        // Deliberately not 30s: a chunk boundary follows the speech, so they are not all equal.
        await controller.PutChunk(id, 1, Chunk(), session, 30_000, 47_500);
        await controller.PutChunk(id, 2, Chunk(), session, 47_500, 77_500);

        Assert.Equal(30_000, queue.LiveChunkEnqueued[1].OverlapMs);
        Assert.Equal(17_500, queue.LiveChunkEnqueued[2].OverlapMs);
    }

    [Fact]
    public async Task ChunksPastTheSecond_CarryTheFirstChunksKey_SoTheWindowCanBeDecoded()
    {
        // Only chunk 0 holds the WebM/EBML header. From sequence 2 on, prev and current are both
        // headerless and ffmpeg refuses the pair outright, so the job has to name the chunk whose
        // header can be prepended. Sequence 1 does not need it - its previous chunk IS chunk 0.
        using var db = TestDb.Create();
        var me = Guid.NewGuid();
        await LiveTestSupport.SeedUser(db, me);
        var queue = new FakeJobQueue();
        var controller = LiveTestSupport.Build(db, me, queue);
        var (id, session) = await BeginAsync(db, me, controller);

        await controller.PutChunk(id, 0, Chunk(), session, 0, 30_000);
        await controller.PutChunk(id, 1, Chunk(), session, 30_000, 60_000);
        await controller.PutChunk(id, 2, Chunk(), session, 60_000, 90_000);

        Assert.EndsWith("/chunks/00000.webm", queue.LiveChunkEnqueued[2].FirstBlobKey);
    }

    [Fact]
    public async Task PutChunk_StillSucceeds_WhenLiveTranscriptionCannotBeQueued()
    {
        // The promise of the whole feature: the live transcript is optional, the recording is not. A
        // queue hiccup must not turn a successful upload into a failure the recorder has to retry.
        using var db = TestDb.Create();
        var me = Guid.NewGuid();
        await LiveTestSupport.SeedUser(db, me);
        var controller = LiveTestSupport.Build(db, me, new ThrowingLiveQueue());
        var (id, session) = await BeginAsync(db, me, controller);

        var result = await controller.PutChunk(id, 0, Chunk(), session, 0, 30_000);

        Assert.IsType<NoContentResult>(result);
        Assert.Single(await db.RecordingChunks.Where(c => c.RecordingId == id).ToListAsync());
    }

    private sealed class ThrowingLiveQueue : FakeJobQueue
    {
        public override Task EnqueueLiveChunkAsync(LiveChunkJob job, CancellationToken ct = default) =>
            throw new InvalidOperationException("redis down");
    }
}
