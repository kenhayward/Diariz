using Diariz.Api.Services.Llm;
using System.Text;
using Diariz.Api.Controllers;
using Diariz.Api.Tests.Infrastructure;
using Diariz.Domain;
using Diariz.Domain.Entities;
using Diariz.Api.Contracts;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Diariz.Api.Configuration;
using Diariz.Api.Services;

namespace Diariz.Api.Tests;

public class RecordingsControllerTests
{
    /// <summary>An <c>.ics</c> client serving canned events, for the feeds-only matching cases.</summary>
    private sealed class FeedWith(params CalendarEvent[] events) : IIcsCalendarClient
    {
        public Task<IReadOnlyList<CalendarEvent>> ListEventsAsync(
            Guid userId, DateTimeOffset timeMin, DateTimeOffset timeMax, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<CalendarEvent>>(events);

        public Task<(bool Ok, string? Error)> ProbeAsync(string url, CancellationToken ct = default) =>
            Task.FromResult((true, (string?)null));
    }

    /// <summary>A controller whose only calendar is an <c>.ics</c> feed - no Google client at all.</summary>
    private static RecordingsController BuildWithFeedEvents(DiarizDbContext db, Guid userId, params CalendarEvent[] events)
    {
        var controller = Build(db, userId, new FakeJobQueue());
        return new RecordingsController(db, new FakeAudioStorage(), new FakeJobQueue(), new FakeHubContext(),
            new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["Transcription:DefaultModel"] = "whisperx-large-v3" }).Build(),
            new LlmSettingsResolver(db, Options.Create(new LlmDefaultsOptions()), Options.Create(new SummarizationOptions { ApiBase = "http://llm.test/v1" }),
                new FakeApiKeyProtector(), new ChatModelCatalog(db, Options.Create(new LlmDefaultsOptions()))),
            new FakeEmailSender(), new FakeSpeakerIdentification(new FakeSpeakerIdentifier()),
            new SpeakerAssignment(db, new PeopleDirectory(db)), Options.Create(new UploadOptions()),
            new RoomScope(db), new PeopleDirectory(db), new CapturingWebhookPublisher(),
            Options.Create(new AppPublicOptions()), null,
            new CalendarAggregator(new NoGoogleCalendar(), new FeedWith(events), new NoOutlookDevices(), db))
        {
            ControllerContext = controller.ControllerContext,
        };
    }

    private static RecordingsController Build(DiarizDbContext db, Guid userId, FakeJobQueue queue,
        FakeAudioStorage? storage = null, bool summarizationEnabled = true, FakeEmailSender? email = null,
        FakeSpeakerIdentification? identifier = null, UploadOptions? uploads = null, IExportLocalizer? exportLocalizer = null,
        IGoogleCalendarClient? calendar = null)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Transcription:DefaultModel"] = "whisperx-large-v3" })
            .Build();
        var resolver = new LlmSettingsResolver(
            db,
            Options.Create(new LlmDefaultsOptions()), Options.Create(new SummarizationOptions { ApiBase = summarizationEnabled ? "http://llm.test/v1" : "" }),
            new FakeApiKeyProtector(), new ChatModelCatalog(db, Options.Create(new LlmDefaultsOptions())));
        return new RecordingsController(db, storage ?? new FakeAudioStorage(), queue, new FakeHubContext(), config,
            resolver, email ?? new FakeEmailSender(), identifier ?? new FakeSpeakerIdentification(new FakeSpeakerIdentifier()),
            new SpeakerAssignment(db, new PeopleDirectory(db)),
            Options.Create(uploads ?? new UploadOptions()), new RoomScope(db), new PeopleDirectory(db), new CapturingWebhookPublisher(),
            // A real aggregator over the Google fake, so these tests exercise the actual merge and the actual
            // "has any calendar" gate rather than a stand-in for them.
            Options.Create(new AppPublicOptions()), exportLocalizer,
            new CalendarAggregator(calendar ?? new NoGoogleCalendar(), new NoIcsFeeds(), new NoOutlookDevices(), db))
        {
            ControllerContext = Http.Context(userId)
        };
    }

    /// <summary>Returns canned events and records the query window.</summary>
    private sealed class FakeCalendarClient : IGoogleCalendarClient
    {
        public IReadOnlyList<CalendarEvent>? Events { get; set; } = new List<CalendarEvent>();
        public CalendarEvent? Event { get; set; }
        public string? RequestedEventId { get; private set; }
        public DateTimeOffset? TimeMin { get; private set; }
        public DateTimeOffset? TimeMax { get; private set; }

        public Task<IReadOnlyList<CalendarEvent>?> ListEventsAsync(
            Guid userId, DateTimeOffset timeMin, DateTimeOffset timeMax, CancellationToken ct = default)
        {
            TimeMin = timeMin; TimeMax = timeMax;
            return Task.FromResult(Events);
        }

        public Task<CalendarEvent?> GetEventAsync(Guid userId, string eventId, CancellationToken ct = default)
        {
            RequestedEventId = eventId;
            return Task.FromResult(Event);
        }

        public Task<IReadOnlyList<CalendarListEntry>?> ListAllCalendarsAsync(Guid userId, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<CalendarListEntry>?>(null);
    }

    private static async Task SeedUser(DiarizDbContext db, Guid userId, long? quotaBytes = null)
    {
        var u = new ApplicationUser { Id = userId, UserName = $"{userId}@x.test", Email = $"{userId}@x.test" };
        if (quotaBytes is not null) u.QuotaBytes = quotaBytes.Value;
        db.Users.Add(u);
        await db.SaveChangesAsync();
    }

    private static async Task<Recording> SeedRecording(DiarizDbContext db, Guid userId, params int[] versions)
    {
        Users.Ensure(db, userId);
        var rec = new Recording
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            BlobKey = $"{userId}/blob.webm",
            Status = RecordingStatus.Transcribed
        };
        db.Recordings.Add(rec);
        foreach (var v in versions)
            db.Transcriptions.Add(new Transcription { Id = Guid.NewGuid(), RecordingId = rec.Id, Model = "m", Version = v });
        await db.SaveChangesAsync();
        // The recordings list is room-scoped now, so give it its main placement in the owner's personal room.
        await new RoomScope(db).PlaceInMainRoomAsync(rec.Id, userId, sectionId: null);
        return rec;
    }

    [Fact]
    public async Task Retranscribe_CreatesNextVersion_AndEnqueuesJob()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var queue = new FakeJobQueue();
        var rec = await SeedRecording(db, userId, versions: 1);
        var controller = Build(db, userId, queue);

        var result = await controller.Retranscribe(rec.Id, new RetranscribeRequest(Model: null));

        Assert.IsType<AcceptedResult>(result);

        var versions = await db.Transcriptions.Where(t => t.RecordingId == rec.Id)
            .Select(t => t.Version).OrderBy(v => v).ToListAsync();
        Assert.Equal([1, 2], versions);

        var job = Assert.Single(queue.Enqueued);
        Assert.Equal(rec.Id, job.RecordingId);
        Assert.Equal(rec.BlobKey, job.BlobKey);

        var reloaded = await db.Recordings.FindAsync(rec.Id);
        Assert.Equal(RecordingStatus.Queued, reloaded!.Status);
    }

    [Fact]
    public async Task Retranscribe_WithSpeakerHints_PersistsThem_AndCarriesInJob()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var queue = new FakeJobQueue();
        var rec = await SeedRecording(db, userId, versions: 1);
        var controller = Build(db, userId, queue);

        await controller.Retranscribe(rec.Id, new RetranscribeRequest(Model: null, Speakers: new SpeakerHints(2, null)));

        var reloaded = await db.Recordings.FindAsync(rec.Id);
        Assert.Equal(2, reloaded!.MinSpeakers);
        Assert.Null(reloaded.MaxSpeakers);
        var job = Assert.Single(queue.Enqueued);
        Assert.Equal(2, job.MinSpeakers);
        Assert.Null(job.MaxSpeakers);
    }

    [Fact]
    public async Task Retranscribe_WithoutSpeakers_PreservesExistingHints()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var queue = new FakeJobQueue();
        var rec = await SeedRecording(db, userId, versions: 1);
        rec.MinSpeakers = 3;
        await db.SaveChangesAsync();
        var controller = Build(db, userId, queue);

        // No Speakers object → the list/menu re-transcribe must not wipe the recording's hint.
        await controller.Retranscribe(rec.Id, new RetranscribeRequest(Model: null));

        Assert.Equal(3, (await db.Recordings.FindAsync(rec.Id))!.MinSpeakers);
        Assert.Equal(3, Assert.Single(queue.Enqueued).MinSpeakers);
    }

    [Fact]
    public async Task Retranscribe_MinAboveMax_ReturnsBadRequest()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var rec = await SeedRecording(db, userId, versions: 1);
        var controller = Build(db, userId, new FakeJobQueue());

        var result = await controller.Retranscribe(rec.Id, new RetranscribeRequest(null, new SpeakerHints(5, 2)));

        Assert.IsType<BadRequestObjectResult>(result);
    }

    [Fact]
    public async Task Retranscribe_NonPositiveSpeakers_ReturnsBadRequest()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var rec = await SeedRecording(db, userId, versions: 1);
        var controller = Build(db, userId, new FakeJobQueue());

        Assert.IsType<BadRequestObjectResult>(
            await controller.Retranscribe(rec.Id, new RetranscribeRequest(null, new SpeakerHints(0, null))));
    }

    [Fact]
    public async Task Retranscribe_UsesRequestedModel_WhenProvided()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var queue = new FakeJobQueue();
        var rec = await SeedRecording(db, userId, versions: 1);
        var controller = Build(db, userId, queue);

        await controller.Retranscribe(rec.Id, new RetranscribeRequest(Model: "whisperx-medium"));

        Assert.Equal("whisperx-medium", Assert.Single(queue.Enqueued).Model);
    }

    [Fact]
    public async Task Get_ReturnsNotFound_ForRecordingOwnedByAnotherUser()
    {
        using var db = TestDb.Create();
        var owner = Guid.NewGuid();
        var rec = await SeedRecording(db, owner, versions: 1);
        var controller = Build(db, userId: Guid.NewGuid(), new FakeJobQueue()); // different user

        var result = await controller.Get(rec.Id);

        Assert.IsType<NotFoundResult>(result.Result);
    }

    [Fact]
    public async Task Get_ReturnsAdoptedTagsInAdoptionOrder_AndSuggestionsByWeight_NeverDismissed()
    {
        using var db = TestDb.Create();
        var me = Guid.NewGuid();
        Users.Ensure(db, me);
        var rec = new Recording { Id = Guid.NewGuid(), UserId = me, BlobKey = "k" };
        db.Recordings.Add(rec);
        var t0 = DateTimeOffset.UtcNow.AddMinutes(-5);
        db.RecordingTags.AddRange(
            new RecordingTag
            {
                Id = Guid.NewGuid(), RecordingId = rec.Id, Tag = "second", Weight = 1.0, Ordinal = 0,
                Status = RecordingTagStatus.Adopted, AdoptedAt = t0.AddMinutes(1),
            },
            new RecordingTag
            {
                Id = Guid.NewGuid(), RecordingId = rec.Id, Tag = "first", Weight = 1.0, Ordinal = 1,
                Status = RecordingTagStatus.Adopted, AdoptedAt = t0,
            },
            new RecordingTag
            {
                Id = Guid.NewGuid(), RecordingId = rec.Id, Tag = "light", Weight = 0.2, Ordinal = 2,
                Status = RecordingTagStatus.Suggested,
            },
            new RecordingTag
            {
                Id = Guid.NewGuid(), RecordingId = rec.Id, Tag = "heavy", Weight = 0.9, Ordinal = 3,
                Status = RecordingTagStatus.Suggested,
            },
            new RecordingTag
            {
                Id = Guid.NewGuid(), RecordingId = rec.Id, Tag = "gone", Weight = 0.7, Ordinal = 4,
                Status = RecordingTagStatus.Dismissed,
            });
        await db.SaveChangesAsync();

        var dto = (await Build(db, me, new FakeJobQueue()).Get(rec.Id)).Value!;

        Assert.Equal(new[] { "first", "second" }, dto.Tags);
        Assert.Equal(new[] { "heavy", "light" }, dto.SuggestedTags);
    }

    /// <summary>Read-only tags popover: the recording's owner can always edit its tags.</summary>
    [Fact]
    public async Task Get_SetsCanEditTags_TrueForOwner()
    {
        using var db = TestDb.Create();
        var owner = Guid.NewGuid();
        var rec = await SeedRecording(db, owner, versions: 1);
        var controller = Build(db, owner, new FakeJobQueue());

        var detail = (await controller.Get(rec.Id)).Value!;

        Assert.True(detail.CanEditTags);
    }

    /// <summary>A room member holding <see cref="RoomPermission.EditOthersRecordings"/> may also edit tags -
    /// the flag must stay in lockstep with <c>GateTagWriteAsync</c>, which authorizes the same permission.</summary>
    [Fact]
    public async Task Get_SetsCanEditTags_TrueForRoomMemberWithEditOthersRecordings()
    {
        using var db = TestDb.Create();
        var owner = Guid.NewGuid();
        var member = Guid.NewGuid();
        await SeedUser(db, owner);
        Users.Ensure(db, member);
        var rec = await SeedRecording(db, owner, versions: 1);
        var scope = new RoomScope(db);
        var roomId = await scope.CreateSharedRoomAsync("Engineering", null, null, null);
        await scope.SetMemberAsync(roomId, RoomPrincipalType.User, member,
            RoomPermission.CreateRecording | RoomPermission.EditOthersRecordings);
        await scope.ShareIntoRoomAsync(rec.Id, roomId, owner, sectionId: null);

        var detail = (await Build(db, member, new FakeJobQueue()).Get(rec.Id)).Value!;

        Assert.True(detail.CanEditTags);
    }

    /// <summary>A room member who can see the recording but lacks <see cref="RoomPermission.EditOthersRecordings"/>
    /// still gets the recording back (reading is allowed) - just with the flag false, so the web renders a
    /// read-only tags popover instead of hiding the Tags pill.</summary>
    [Fact]
    public async Task Get_SetsCanEditTags_FalseForRoomMemberWithoutEditOthersRecordings()
    {
        using var db = TestDb.Create();
        var owner = Guid.NewGuid();
        var member = Guid.NewGuid();
        await SeedUser(db, owner);
        Users.Ensure(db, member);
        var rec = await SeedRecording(db, owner, versions: 1);
        var scope = new RoomScope(db);
        var roomId = await scope.CreateSharedRoomAsync("Engineering", null, null, null);
        // Every permission EXCEPT EditOthersRecordings - membership alone must not grant tag edit rights.
        await scope.SetMemberAsync(roomId, RoomPrincipalType.User, member,
            RoomPermission.ManageRoom | RoomPermission.CreateRecording | RoomPermission.RemoveOthersRecordings |
            RoomPermission.ShareOut | RoomPermission.ManageContents);
        await scope.ShareIntoRoomAsync(rec.Id, roomId, owner, sectionId: null);

        var result = await Build(db, member, new FakeJobQueue()).Get(rec.Id);

        var detail = result.Value!;
        Assert.False(detail.CanEditTags);
    }

    /// <summary>Phase 6: List(?roomId=) browses a room's recordings. A recording shared into a room shows up
    /// when a member lists that room; a non-member 404s.</summary>
    [Fact]
    public async Task List_ByRoom_ShowsRecordingsSharedIntoThatRoom()
    {
        using var db = TestDb.Create();
        var owner = Guid.NewGuid();
        var member = Guid.NewGuid();
        await SeedUser(db, owner);
        Users.Ensure(db, member);
        var rec = await SeedRecording(db, owner, versions: 1); // placed in owner's personal room
        var scope = new RoomScope(db);
        var roomId = await scope.CreateSharedRoomAsync("Engineering", null, null, null);
        await scope.SetMemberAsync(roomId, RoomPrincipalType.User, member, RoomPermission.CreateRecording);
        await scope.ShareIntoRoomAsync(rec.Id, roomId, owner, sectionId: null);

        // The member lists the shared room and sees the shared recording.
        var list = (await Build(db, member, new FakeJobQueue()).List(roomId)).Value!;
        Assert.Single(list, r => r.Id == rec.Id);

        // A stranger who isn't a member 404s.
        Users.Ensure(db, Guid.NewGuid());
        var stranger = Guid.NewGuid();
        Users.Ensure(db, stranger);
        Assert.IsType<NotFoundResult>((await Build(db, stranger, new FakeJobQueue()).List(roomId)).Result);
    }

    /// <summary>Phase 5: the detail carries who recorded it and the rooms it is placed in (home room first).</summary>
    [Fact]
    public async Task Get_ReturnsRecordedBy_AndTheRoomsItIsIn()
    {
        using var db = TestDb.Create();
        var owner = Guid.NewGuid();
        await SeedUser(db, owner);
        var rec = await SeedRecording(db, owner, versions: 1);
        var scope = new RoomScope(db);
        await scope.PlaceInMainRoomAsync(rec.Id, owner, sectionId: null);
        var sharedId = await scope.CreateSharedRoomAsync("Engineering", null, null, null);
        await scope.ShareIntoRoomAsync(rec.Id, sharedId, owner, sectionId: null);
        await scope.SetMemberAsync(sharedId, RoomPrincipalType.User, owner, RoomPermission.CreateRecording);
        var controller = Build(db, owner, new FakeJobQueue());

        var detail = (await controller.Get(rec.Id)).Value!;

        Assert.Equal(owner, detail.RecordedByUserId);
        Assert.NotNull(detail.Rooms);
        Assert.True(detail.Rooms![0].IsMain); // personal (home) room first
        Assert.Contains(detail.Rooms, r => !r.IsMain && r.Name == "Engineering");
    }

    /// <summary>Each room entry carries the folder the recording sits in *within that room*. A recording
    /// shared into several rooms is filed independently in each, so the detail page's folder chips can only
    /// be drawn from a per-room value - one shared SectionId would point the chips at a folder that does not
    /// exist in the room being viewed. Ungrouped in a room reads null there regardless of the other rooms.</summary>
    [Fact]
    public async Task Get_ReturnsThePerRoomFolderEachPlacementSitsIn()
    {
        using var db = TestDb.Create();
        var owner = Guid.NewGuid();
        await SeedUser(db, owner);
        var rec = await SeedRecording(db, owner, versions: 1);
        var scope = new RoomScope(db);

        // Filed in "Customers" at home, in "Q3 Reviews" in the shared room, so the two placements disagree.
        var homeSection = Guid.NewGuid();
        var sharedSection = Guid.NewGuid();
        var sharedId = await scope.CreateSharedRoomAsync("Engineering", null, null, null);
        await scope.PlaceInMainRoomAsync(rec.Id, owner, homeSection);
        var homeRoomId = await scope.PersonalRoomIdAsync(owner);
        db.Sections.Add(new Section { Id = homeSection, UserId = owner, RoomId = homeRoomId, Name = "Customers" });
        db.Sections.Add(new Section { Id = sharedSection, UserId = owner, RoomId = sharedId, Name = "Q3 Reviews" });
        await db.SaveChangesAsync();
        await scope.ShareIntoRoomAsync(rec.Id, sharedId, owner, sharedSection);
        await scope.SetMemberAsync(sharedId, RoomPrincipalType.User, owner, RoomPermission.CreateRecording);

        var detail = (await Build(db, owner, new FakeJobQueue()).Get(rec.Id)).Value!;

        Assert.Equal(homeSection, detail.Rooms!.Single(r => r.IsMain).SectionId);
        Assert.Equal(sharedSection, detail.Rooms!.Single(r => r.Name == "Engineering").SectionId);
    }

    /// <summary>The ungrouped case: a placement with no folder reports null rather than inheriting another
    /// room's folder.</summary>
    [Fact]
    public async Task Get_ReturnsNullFolder_ForAnUngroupedPlacement()
    {
        using var db = TestDb.Create();
        var owner = Guid.NewGuid();
        await SeedUser(db, owner);
        var rec = await SeedRecording(db, owner, versions: 1);
        var scope = new RoomScope(db);

        var homeSection = Guid.NewGuid();
        var sharedId = await scope.CreateSharedRoomAsync("Engineering", null, null, null);
        await scope.PlaceInMainRoomAsync(rec.Id, owner, homeSection);
        var homeRoomId = await scope.PersonalRoomIdAsync(owner);
        db.Sections.Add(new Section { Id = homeSection, UserId = owner, RoomId = homeRoomId, Name = "Customers" });
        await db.SaveChangesAsync();
        await scope.ShareIntoRoomAsync(rec.Id, sharedId, owner, sectionId: null); // ungrouped in the shared room
        await scope.SetMemberAsync(sharedId, RoomPrincipalType.User, owner, RoomPermission.CreateRecording);

        var detail = (await Build(db, owner, new FakeJobQueue()).Get(rec.Id)).Value!;

        Assert.Null(detail.Rooms!.Single(r => r.Name == "Engineering").SectionId);
        Assert.Equal(homeSection, detail.Rooms!.Single(r => r.IsMain).SectionId);
    }

    /// <summary>Phase 5: the recorder shares their recording from their personal room (ShareOut is implicit
    /// there) into a shared room they can record in.</summary>
    [Fact]
    public async Task Share_AddsASharedPlacement_InTheTargetRoom()
    {
        using var db = TestDb.Create();
        var owner = Guid.NewGuid();
        await SeedUser(db, owner);
        var rec = await SeedRecording(db, owner, versions: 1);
        var scope = new RoomScope(db);
        var personalRoomId = await scope.PersonalRoomIdAsync(owner);
        await scope.PlaceInMainRoomAsync(rec.Id, owner, sectionId: null);
        var target = await scope.CreateSharedRoomAsync("Engineering", null, null, null);
        await scope.SetMemberAsync(target, RoomPrincipalType.User, owner, RoomPermission.CreateRecording);
        var controller = Build(db, owner, new FakeJobQueue());

        Assert.IsType<NoContentResult>(await controller.Share(rec.Id, new ShareRecordingRequest(personalRoomId, target)));
        var shared = db.RoomRecordings.Single(p => p.RoomId == target);
        Assert.False(shared.IsMainRoom);
        Assert.Equal(owner, shared.SharedByUserId);
    }

    /// <summary>Sharing into a room the caller can't record in is a 403.</summary>
    [Fact]
    public async Task Share_IntoRoomWithoutCreateRecording_Returns403()
    {
        using var db = TestDb.Create();
        var owner = Guid.NewGuid();
        await SeedUser(db, owner);
        var rec = await SeedRecording(db, owner, versions: 1);
        var scope = new RoomScope(db);
        var personalRoomId = await scope.PersonalRoomIdAsync(owner);
        await scope.PlaceInMainRoomAsync(rec.Id, owner, sectionId: null);
        var target = await scope.CreateSharedRoomAsync("Engineering", null, null, null); // owner is not a member
        var controller = Build(db, owner, new FakeJobQueue());

        Assert.Equal(403, ((ObjectResult)await controller.Share(rec.Id, new ShareRecordingRequest(personalRoomId, target))).StatusCode);
        Assert.False(db.RoomRecordings.Any(p => p.RoomId == target));
    }

    // The "current transcription = highest version" rule depends on a filtered Include
    // (OrderByDescending(Version).Take(1)) that the database translates. The EF in-memory
    // provider does NOT honour the ordering/Take inside a filtered Include (it loads the whole
    // collection), so this behaviour can only be verified faithfully against real Postgres.
    // Belongs in the integration (Testcontainers) harness — see CLAUDE.md.
    [Fact(Skip = "Filtered-Include ordering is not emulated by the EF in-memory provider; covered by the integration harness.")]
    public async Task Get_ReturnsOnlyHighestVersionTranscription()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var rec = await SeedRecording(db, userId, versions: [1, 2, 3]);
        var controller = Build(db, userId, new FakeJobQueue());

        var result = await controller.Get(rec.Id);

        var dto = Assert.IsType<RecordingDetailDto>(result.Value);
        Assert.Equal(3, dto.Current!.Version);
    }

    // ---- Upload ----

    private static FormFile FakeAudio(byte[]? bytes = null, string fileName = "recording.webm", string contentType = "audio/webm")
    {
        bytes ??= Encoding.UTF8.GetBytes("pretend-audio");
        return new FormFile(new MemoryStream(bytes), 0, bytes.Length, "audio", fileName)
        {
            Headers = new HeaderDictionary(),
            ContentType = contentType
        };
    }

    /// <summary>Uploading creates the recording's main placement in the uploader's personal room, so it appears
    /// in their list. Before placements existed this was Recording.SectionId, defaulting to null.</summary>
    [Fact]
    public async Task Upload_CreatesTheMainPlacement_InThePersonalRoom()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        await SeedUser(db, userId);
        var scope = new RoomScope(db);
        var controller = Build(db, userId, new FakeJobQueue());

        var result = await controller.Upload(FakeAudio(Encoding.UTF8.GetBytes("audio")), title: "Standup", durationMs: 1000);

        Assert.IsType<CreatedAtActionResult>(result.Result);
        var placement = db.RoomRecordings.Single();
        Assert.Equal(await scope.PersonalRoomIdAsync(userId), placement.RoomId);
        Assert.True(placement.IsMainRoom);
        Assert.Null(placement.SectionId);
    }

    // ---- AI processing options on upload ----

    [Fact]
    public async Task Upload_WithoutProcessingOptions_AndNoSettingsRow_TurnsEveryStepOn()
    {
        // An API, MCP or n8n client that knows nothing about the options must get exactly what it got before.
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        await SeedUser(db, userId);

        await Build(db, userId, new FakeJobQueue())
            .Upload(FakeAudio(Encoding.UTF8.GetBytes("audio")), title: "Api", durationMs: 1000);

        var rec = db.Recordings.Single();
        Assert.True(rec.AutoGenerateSummary);
        Assert.True(rec.AutoGenerateMinutes);
        Assert.True(rec.AutoExtractActions);
        Assert.True(rec.AutoExtractTags);
        Assert.True(rec.AutoGenerateEmbeddings);
    }

    [Fact]
    public async Task Upload_WithoutProcessingOptions_TakesTheOwnersDefaults()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        await SeedUser(db, userId);
        db.UserSettings.Add(new UserSettings
        {
            UserId = userId, DefaultAutoGenerateSummary = false, DefaultAutoGenerateMinutes = false,
            DefaultAutoExtractActions = true, DefaultAutoExtractTags = false, DefaultAutoGenerateEmbeddings = false,
        });
        await db.SaveChangesAsync();

        await Build(db, userId, new FakeJobQueue())
            .Upload(FakeAudio(Encoding.UTF8.GetBytes("audio")), title: "Desktop", durationMs: 1000);

        var rec = db.Recordings.Single();
        Assert.False(rec.AutoGenerateSummary);
        Assert.False(rec.AutoGenerateMinutes);
        Assert.True(rec.AutoExtractActions);
        Assert.False(rec.AutoExtractTags);
        Assert.False(rec.AutoGenerateEmbeddings);
    }

    [Fact]
    public async Task Upload_WithProcessingOptions_UsesThemOverTheOwnersDefaults()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        await SeedUser(db, userId);
        db.UserSettings.Add(new UserSettings { UserId = userId, DefaultAutoGenerateSummary = false });
        await db.SaveChangesAsync();

        // Only some fields sent: the rest still come from the owner's defaults.
        await Build(db, userId, new FakeJobQueue())
            .Upload(FakeAudio(Encoding.UTF8.GetBytes("audio")), title: "Picked", durationMs: 1000,
                autoGenerateSummary: true, autoExtractTags: false);

        var rec = db.Recordings.Single();
        Assert.True(rec.AutoGenerateSummary);
        Assert.False(rec.AutoExtractTags);
        Assert.True(rec.AutoGenerateMinutes);
    }

    /// <summary>The recorder reports the wall clock it started and stopped, and both are stored normalised to
    /// UTC (Npgsql rejects a non-zero offset for a timestamptz column).</summary>
    [Fact]
    public async Task Upload_StoresTheReportedStartAndEnd_NormalisedToUtc()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        await SeedUser(db, userId);
        var controller = Build(db, userId, new FakeJobQueue());

        await controller.Upload(
            FakeAudio(Encoding.UTF8.GetBytes("audio")), title: "Standup", durationMs: 600_000,
            startedAt: DateTimeOffset.Parse("2026-07-02T10:00:00+01:00"),
            endedAt: DateTimeOffset.Parse("2026-07-02T10:10:00+01:00"));

        var rec = db.Recordings.Single();
        Assert.Equal(DateTimeOffset.Parse("2026-07-02T09:00:00Z"), rec.StartedAt);
        Assert.Equal(DateTimeOffset.Parse("2026-07-02T09:10:00Z"), rec.EndedAt);
        Assert.Equal(TimeSpan.Zero, rec.StartedAt!.Value.Offset);
    }

    /// <summary>An upload with no reported times (a file upload, or an older client) leaves both null rather
    /// than inventing a value - callers fall back to CreatedAt.</summary>
    [Fact]
    public async Task Upload_WithoutReportedTimes_LeavesThemNull()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        await SeedUser(db, userId);
        var controller = Build(db, userId, new FakeJobQueue());

        await controller.Upload(FakeAudio(Encoding.UTF8.GetBytes("audio")), title: "File", durationMs: 0);

        var rec = db.Recordings.Single();
        Assert.Null(rec.StartedAt);
        Assert.Null(rec.EndedAt);
    }

    /// <summary>A client clock that is wrong (or a hostile caller) must not poison the calendar span. A start in
    /// the future, or absurdly far in the past, is dropped rather than rejecting the upload - losing the audio
    /// over a bad timestamp would be far worse than falling back to CreatedAt.</summary>
    [Theory]
    [InlineData(48, 0)]    // starts two days in the future
    [InlineData(-24 * 400, 0)] // starts over a year ago
    public async Task Upload_WithAnImplausibleStart_DropsItAndKeepsTheAudio(int startOffsetHours, int _)
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        await SeedUser(db, userId);
        var controller = Build(db, userId, new FakeJobQueue());

        var result = await controller.Upload(
            FakeAudio(Encoding.UTF8.GetBytes("audio")), title: "Skewed", durationMs: 1000,
            startedAt: DateTimeOffset.UtcNow.AddHours(startOffsetHours));

        Assert.IsType<CreatedAtActionResult>(result.Result);
        Assert.Null(db.Recordings.Single().StartedAt);
    }

    /// <summary>An end before the start is incoherent, so it is dropped while the start is kept - recEnd then
    /// falls back to StartedAt + DurationMs rather than producing a negative span.</summary>
    [Fact]
    public async Task Upload_WithAnEndBeforeTheStart_DropsOnlyTheEnd()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        await SeedUser(db, userId);
        var controller = Build(db, userId, new FakeJobQueue());
        var started = DateTimeOffset.UtcNow.AddMinutes(-10);

        await controller.Upload(
            FakeAudio(Encoding.UTF8.GetBytes("audio")), title: "Backwards", durationMs: 1000,
            startedAt: started, endedAt: started.AddMinutes(-5));

        var rec = db.Recordings.Single();
        Assert.NotNull(rec.StartedAt);
        Assert.Null(rec.EndedAt);
    }

    /// <summary>A recording uploaded with a folder in the caller's personal room lands in that folder (the
    /// placement-preference "record into the selected folder" path).</summary>
    [Fact]
    public async Task Upload_WithSectionInPersonalRoom_FilesThePlacementThere()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        await SeedUser(db, userId);
        var roomId = await new RoomScope(db).PersonalRoomIdAsync(userId);
        var sectionId = Guid.NewGuid();
        db.Sections.Add(new Section { Id = sectionId, UserId = userId, RoomId = roomId, Name = "Projects" });
        await db.SaveChangesAsync();
        var controller = Build(db, userId, new FakeJobQueue());

        await controller.Upload(FakeAudio(Encoding.UTF8.GetBytes("audio")), "Standup", durationMs: 1000, sectionId: sectionId);

        Assert.Equal(sectionId, db.RoomRecordings.Single().SectionId);
    }

    /// <summary>A section id that doesn't belong to the caller's personal room is ignored - the recording is
    /// ungrouped rather than misfiled.</summary>
    [Fact]
    public async Task Upload_WithAlienSection_IsIgnored_AndUngrouped()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        await SeedUser(db, userId);
        var controller = Build(db, userId, new FakeJobQueue());

        await controller.Upload(FakeAudio(Encoding.UTF8.GetBytes("audio")), "Standup", durationMs: 1000, sectionId: Guid.NewGuid());

        Assert.Null(db.RoomRecordings.Single().SectionId);
    }

    /// <summary>Recording into a shared room the caller may record in creates BOTH placements: the always-main
    /// personal one (ungrouped) and a non-main shared one in the room.</summary>
    [Fact]
    public async Task Upload_IntoSharedRoom_CreatesMainPersonalAndSharedPlacements()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        await SeedUser(db, userId);
        var scope = new RoomScope(db);
        var personalId = await scope.PersonalRoomIdAsync(userId);
        var roomId = await scope.CreateSharedRoomAsync("Eng", null, null, null);
        await scope.SetMemberAsync(roomId, RoomPrincipalType.User, userId, RoomPermission.CreateRecording);
        var controller = Build(db, userId, new FakeJobQueue());

        var result = await controller.Upload(FakeAudio(Encoding.UTF8.GetBytes("audio")), "Standup", durationMs: 1000, roomId: roomId);

        Assert.IsType<CreatedAtActionResult>(result.Result);
        var main = db.RoomRecordings.Single(p => p.IsMainRoom);
        Assert.Equal(personalId, main.RoomId);
        Assert.Null(main.SectionId); // ungrouped in the personal room, per spec
        var shared = db.RoomRecordings.Single(p => !p.IsMainRoom);
        Assert.Equal(roomId, shared.RoomId);
        Assert.Equal(userId, shared.SharedByUserId);
    }

    /// <summary>Recording into a room the caller can't record in is a 403, and nothing is stored.</summary>
    [Fact]
    public async Task Upload_IntoRoomWithoutCreateRecording_Returns403_AndStoresNothing()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        await SeedUser(db, userId);
        var scope = new RoomScope(db);
        var roomId = await scope.CreateSharedRoomAsync("Eng", null, null, null); // caller is not a member
        var storage = new FakeAudioStorage();
        var controller = Build(db, userId, new FakeJobQueue(), storage);

        var result = await controller.Upload(FakeAudio(Encoding.UTF8.GetBytes("audio")), "Standup", durationMs: 1000, roomId: roomId);

        Assert.Equal(403, ((ObjectResult)result.Result!).StatusCode);
        Assert.Empty(db.Recordings);
        Assert.Empty(db.RoomRecordings);
    }

    [Fact]
    public async Task Upload_StoresBlob_PersistsRecording_AndEnqueuesFirstTranscription()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        await SeedUser(db, userId);
        var queue = new FakeJobQueue();
        var storage = new FakeAudioStorage();
        var controller = Build(db, userId, queue, storage);
        var bytes = Encoding.UTF8.GetBytes("hello-audio-bytes");

        var result = await controller.Upload(FakeAudio(bytes), title: "Standup", durationMs: 4200);

        var created = Assert.IsType<CreatedAtActionResult>(result.Result);
        var summary = Assert.IsType<RecordingSummaryDto>(created.Value);
        Assert.Equal("Standup", summary.Title);
        Assert.Equal(RecordingStatus.Queued, summary.Status);

        var rec = await db.Recordings.SingleAsync();
        Assert.Equal(userId, rec.UserId);
        Assert.Equal(4200, rec.DurationMs);
        Assert.Equal(bytes.Length, rec.SizeBytes); // audio size recorded for quota accounting
        Assert.True(storage.Objects.ContainsKey(rec.BlobKey));
        Assert.Equal(bytes, storage.Objects[rec.BlobKey]);

        var tr = await db.Transcriptions.SingleAsync(t => t.RecordingId == rec.Id);
        Assert.Equal(1, tr.Version);
        var job = Assert.Single(queue.Enqueued);
        Assert.Equal(rec.Id, job.RecordingId);
        Assert.Equal(tr.Id, job.TranscriptionId);
    }

    [Fact]
    public async Task Upload_WithCombinedSource_PersistsCombined()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        await SeedUser(db, userId);
        var controller = Build(db, userId, new FakeJobQueue(), new FakeAudioStorage());

        var result = await controller.Upload(
            FakeAudio(Encoding.UTF8.GetBytes("both-sides")), title: "Call", durationMs: 1000,
            source: RecordingSource.Combined);

        Assert.IsType<CreatedAtActionResult>(result.Result);
        var rec = await db.Recordings.SingleAsync();
        Assert.Equal(RecordingSource.Combined, rec.Source);
    }

    [Fact]
    public async Task Upload_EmptyFile_ReturnsBadRequest_AndStoresNothing()
    {
        using var db = TestDb.Create();
        var queue = new FakeJobQueue();
        var storage = new FakeAudioStorage();
        var controller = Build(db, Guid.NewGuid(), queue, storage);

        var result = await controller.Upload(FakeAudio(Array.Empty<byte>()), title: "x", durationMs: 0);

        Assert.IsType<BadRequestObjectResult>(result.Result);
        Assert.Empty(await db.Recordings.ToListAsync());
        Assert.Empty(queue.Enqueued);
        Assert.Empty(storage.Objects);
    }

    [Fact]
    public async Task Upload_BlankTitle_GetsGeneratedDefaultTitle()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        await SeedUser(db, userId);
        var controller = Build(db, userId, new FakeJobQueue());

        var result = await controller.Upload(FakeAudio(), title: null, durationMs: 1000);

        var summary = Assert.IsType<RecordingSummaryDto>(Assert.IsType<CreatedAtActionResult>(result.Result).Value);
        Assert.StartsWith("Recording ", summary.Title);
    }

    [Fact]
    public async Task Upload_OverQuota_Returns413_AndStoresNothing()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        await SeedUser(db, userId, quotaBytes: 10); // tiny quota
        var queue = new FakeJobQueue();
        var storage = new FakeAudioStorage();
        var controller = Build(db, userId, queue, storage);

        var result = await controller.Upload(FakeAudio(Encoding.UTF8.GetBytes("more-than-ten-bytes")), title: "x", durationMs: 1);

        var obj = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(413, obj.StatusCode);
        Assert.Empty(await db.Recordings.ToListAsync());
        Assert.Empty(queue.Enqueued);
        Assert.Empty(storage.Objects);
    }

    // A minimal valid WAV header ("RIFF....WAVEfmt ") so source=Upload validation passes.
    private static byte[] WavBytes() => Encoding.ASCII.GetBytes("RIFF\0\0\0\0WAVEfmt ");

    [Fact]
    public async Task Upload_SourceUpload_ValidWav_Succeeds()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        await SeedUser(db, userId);
        var storage = new FakeAudioStorage();
        var controller = Build(db, userId, new FakeJobQueue(), storage);

        var result = await controller.Upload(
            FakeAudio(WavBytes(), fileName: "memo.wav", contentType: "audio/wav"),
            title: "Memo", durationMs: 0, source: RecordingSource.Upload);

        var summary = Assert.IsType<RecordingSummaryDto>(Assert.IsType<CreatedAtActionResult>(result.Result).Value);
        Assert.Equal(RecordingSource.Upload, summary.Source);
        var rec = await db.Recordings.SingleAsync();
        Assert.True(storage.Objects.ContainsKey(rec.BlobKey));
        Assert.Equal(WavBytes(), storage.Objects[rec.BlobKey]); // whole stream stored after the head peek
    }

    [Fact]
    public async Task Upload_SourceUpload_UnsupportedBytes_Returns415_StoresNothing()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        await SeedUser(db, userId);
        var storage = new FakeAudioStorage();
        var controller = Build(db, userId, new FakeJobQueue(), storage);

        var result = await controller.Upload(
            FakeAudio(Encoding.ASCII.GetBytes("%PDF-1.7 not audio!"), fileName: "evil.wav"),
            title: "x", durationMs: 0, source: RecordingSource.Upload);

        Assert.Equal(415, Assert.IsType<ObjectResult>(result.Result).StatusCode);
        Assert.Empty(await db.Recordings.ToListAsync());
        Assert.Empty(storage.Objects);
    }

    [Fact]
    public async Task Upload_SourceUpload_M4a_RejectedWhenAacDisabled()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        await SeedUser(db, userId);
        var controller = Build(db, userId, new FakeJobQueue(), uploads: new UploadOptions { AllowAac = false });

        var result = await controller.Upload(
            FakeAudio(Encoding.ASCII.GetBytes("\0\0\0ftypM4A \0\0"), fileName: "voice.m4a"),
            title: "x", durationMs: 0, source: RecordingSource.Upload);

        Assert.Equal(415, Assert.IsType<ObjectResult>(result.Result).StatusCode);
    }

    [Fact]
    public async Task Upload_SourceUpload_OverMaxBytes_Returns413()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        await SeedUser(db, userId);
        var controller = Build(db, userId, new FakeJobQueue(), uploads: new UploadOptions { MaxBytes = 8 });

        var result = await controller.Upload(
            FakeAudio(WavBytes(), fileName: "big.wav"), // 16 bytes > 8
            title: "x", durationMs: 0, source: RecordingSource.Upload);

        Assert.Equal(413, Assert.IsType<ObjectResult>(result.Result).StatusCode);
    }

    [Fact]
    public async Task Upload_WithinQuota_CountsExistingUsage()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        await SeedUser(db, userId, quotaBytes: 100);
        // 95 bytes already used; a 10-byte upload would exceed the 100-byte quota.
        db.Recordings.Add(new Recording { Id = Guid.NewGuid(), UserId = userId, BlobKey = "k", SizeBytes = 95 });
        await db.SaveChangesAsync();
        var controller = Build(db, userId, new FakeJobQueue(), new FakeAudioStorage());

        var result = await controller.Upload(FakeAudio(new byte[10]), title: "x", durationMs: 1);

        Assert.Equal(413, Assert.IsType<ObjectResult>(result.Result).StatusCode);
    }

    // ---- The storage key must not carry the client's filename verbatim ----

    [Fact]
    public async Task Upload_keeps_an_ordinary_extension_on_the_storage_key()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        await SeedUser(db, userId);
        var storage = new FakeAudioStorage();
        var controller = Build(db, userId, new FakeJobQueue(), storage);

        await controller.Upload(FakeAudio(Encoding.UTF8.GetBytes("audio"), "standup.webm"), "x", 1000);

        Assert.EndsWith(".webm", (await db.Recordings.SingleAsync()).BlobKey);
    }

    [Fact]
    public async Task Upload_drops_an_extension_that_is_not_a_plain_suffix()
    {
        // The key reaches object storage, the worker's temp path - and so its exception text and our log -
        // and the Content-Disposition header on download. None of those should carry client punctuation.
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        await SeedUser(db, userId);
        var storage = new FakeAudioStorage();
        var controller = Build(db, userId, new FakeJobQueue(), storage);

        await controller.Upload(
            FakeAudio(Encoding.UTF8.GetBytes("audio"), "standup.webm\nINFO forged"), "x", 1000);

        var key = (await db.Recordings.SingleAsync()).BlobKey;
        Assert.Equal($"{userId}/{(await db.Recordings.SingleAsync()).Id}", key);
        Assert.DoesNotContain("\n", key);
        // Whatever the key became, the bytes still went to it - dropping the extension must not orphan them.
        Assert.True(storage.Objects.ContainsKey(key));
    }

    // ---- A pending suggestion on the Speakers panel ----

    private static async Task<SpeakerInfoDto> SpeakerOf(
        DiarizDbContext db, Guid userId, Guid recordingId)
    {
        var dto = (await Build(db, userId, new FakeJobQueue()).Get(recordingId)).Value!;
        return Assert.Single(dto.Speakers);
    }

    private static async Task<Recording> SeedSuggestion(
        DiarizDbContext db, Guid userId, bool audioDeleted)
    {
        var rec = await SeedRecording(db, userId, versions: 1);
        rec.AudioDeletedAt = audioDeleted ? DateTimeOffset.UtcNow : null;
        var person = new Person { Id = Guid.NewGuid(), CreatedByUserId = userId, Name = "Alice" };
        db.People.Add(person);
        db.Speakers.Add(new Speaker
        {
            Id = Guid.NewGuid(), RecordingId = rec.Id, Label = "SPEAKER_00", DisplayName = "SPEAKER_00",
            SuggestedPersonId = person.Id, SuggestedDistance = 0.35, SuggestedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();
        return rec;
    }

    [Fact]
    public async Task Get_offers_a_pending_suggestion_while_the_audio_is_there()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var rec = await SeedSuggestion(db, userId, audioDeleted: false);

        var speaker = await SpeakerOf(db, userId, rec.Id);

        Assert.NotNull(speaker.SuggestedPersonId);
        Assert.Equal("Alice", speaker.SuggestedPersonName);
    }

    [Fact]
    public async Task Get_withholds_a_suggestion_once_the_audio_is_gone()
    {
        // "Might be Alice - is it?" can only be answered by listening. With the audio swept there is nothing
        // to listen to, so the prompt is asking for a judgement it has made impossible. The suggestion is
        // still stored - this hides the question, it does not decide it.
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var rec = await SeedSuggestion(db, userId, audioDeleted: true);

        var speaker = await SpeakerOf(db, userId, rec.Id);

        Assert.Null(speaker.SuggestedPersonId);
        Assert.Null(speaker.SuggestedPersonName);
        Assert.Null(speaker.SuggestedDistance);
        Assert.NotNull(db.Speakers.Single(x => x.RecordingId == rec.Id).SuggestedPersonId);
    }

    // ---- RenameSpeaker ----

    [Fact]
    public async Task RenameSpeaker_UpdatesExistingSpeakerDisplayName()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var rec = await SeedRecording(db, userId, versions: 1);
        db.Speakers.Add(new Speaker { Id = Guid.NewGuid(), RecordingId = rec.Id, Label = "SPEAKER_00", DisplayName = "SPEAKER_00" });
        await db.SaveChangesAsync();
        var controller = Build(db, userId, new FakeJobQueue());

        var result = await controller.RenameSpeaker(rec.Id, new RenameSpeakerRequest("SPEAKER_00", "Alice"));

        Assert.IsType<NoContentResult>(result);
        var sp = await db.Speakers.SingleAsync(s => s.RecordingId == rec.Id && s.Label == "SPEAKER_00");
        Assert.Equal("Alice", sp.DisplayName);
    }

    [Fact]
    public async Task RenameSpeaker_DetachesFromVoiceprint()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var rec = await SeedRecording(db, userId, versions: 1);
        var profile = new Person { Id = Guid.NewGuid(), CreatedByUserId = userId, Name = "Alice" };
        db.People.Add(profile);
        db.Speakers.Add(new Speaker
        {
            Id = Guid.NewGuid(), RecordingId = rec.Id, Label = "SPEAKER_00",
            DisplayName = "Alice", PersonId = profile.Id, IdentifiedAuto = true
        });
        await db.SaveChangesAsync();
        var controller = Build(db, userId, new FakeJobQueue());

        await controller.RenameSpeaker(rec.Id, new RenameSpeakerRequest("SPEAKER_00", "Carol"));

        var sp = await db.Speakers.SingleAsync(s => s.RecordingId == rec.Id);
        Assert.Equal("Carol", sp.DisplayName);
        Assert.Null(sp.PersonId);
        Assert.False(sp.IdentifiedAuto);
    }

    [Fact]
    public async Task RenameSpeaker_CreatesSpeaker_WhenLabelNotYetPresent()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var rec = await SeedRecording(db, userId, versions: 1);
        var controller = Build(db, userId, new FakeJobQueue());

        var result = await controller.RenameSpeaker(rec.Id, new RenameSpeakerRequest("SPEAKER_07", "Bob"));

        Assert.IsType<NoContentResult>(result);
        var sp = await db.Speakers.SingleAsync(s => s.RecordingId == rec.Id);
        Assert.Equal("SPEAKER_07", sp.Label);
        Assert.Equal("Bob", sp.DisplayName);
    }

    [Fact]
    public async Task RenameSpeaker_OnAnotherUsersRecording_ReturnsNotFound()
    {
        using var db = TestDb.Create();
        var rec = await SeedRecording(db, Guid.NewGuid(), versions: 1);
        var controller = Build(db, userId: Guid.NewGuid(), new FakeJobQueue());

        var result = await controller.RenameSpeaker(rec.Id, new RenameSpeakerRequest("SPEAKER_00", "X"));

        Assert.IsType<NotFoundResult>(result);
    }

    // ---- AssignSpeaker (voiceprints) ----

    [Fact]
    public async Task AssignSpeaker_LinksSpeakerToProfile_AndSetsDisplayName()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var rec = await SeedRecording(db, userId, versions: 1);
        db.Speakers.Add(new Speaker { Id = Guid.NewGuid(), RecordingId = rec.Id, Label = "SPEAKER_00", DisplayName = "SPEAKER_00" });
        var profile = new Person { Id = Guid.NewGuid(), CreatedByUserId = userId, Name = "Alice" };
        db.People.Add(profile);
        await db.SaveChangesAsync();
        var controller = Build(db, userId, new FakeJobQueue());

        var result = await controller.AssignSpeaker(rec.Id, "SPEAKER_00", new AssignSpeakerRequest(profile.Id));

        Assert.IsType<NoContentResult>(result);
        var sp = await db.Speakers.SingleAsync(s => s.RecordingId == rec.Id);
        Assert.Equal(profile.Id, sp.PersonId);
        Assert.Equal("Alice", sp.DisplayName);
        Assert.False(sp.IdentifiedAuto); // explicit manual assignment
    }

    /// <summary>A sample the user dropped from training stays dropped when an unrelated speaker is assigned
    /// to the same person.
    ///
    /// <para>This path recomputed the centroid with its own inline arithmetic, which never learned about
    /// exclusions - so assigning any speaker quietly pulled every excluded sample back in, undoing a
    /// deliberate choice with no sign that it had happened.</para></summary>
    [Fact]
    public async Task AssignSpeaker_DoesNotResurrectAnExcludedVoiceSample()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var rec = await SeedRecording(db, userId, versions: 1);
        var profile = new Person { Id = Guid.NewGuid(), CreatedByUserId = userId, Name = "Alice" };
        var dropped = new Speaker
        {
            Id = Guid.NewGuid(), RecordingId = rec.Id, Label = "SPEAKER_01", DisplayName = "SPEAKER_01",
            Embedding = new Pgvector.Vector(new float[192]),
        };
        db.Speakers.Add(dropped);
        db.Speakers.Add(new Speaker
        {
            Id = Guid.NewGuid(), RecordingId = rec.Id, Label = "SPEAKER_00", DisplayName = "SPEAKER_00",
            Embedding = new Pgvector.Vector(new float[192]),
        });
        db.People.Add(profile);
        db.VoiceSamples.Add(new VoiceSample
        {
            Id = Guid.NewGuid(), PersonId = profile.Id, SpeakerId = dropped.Id, RecordingId = rec.Id,
            Embedding = new Pgvector.Vector(new float[192]),
            ExcludedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();
        var controller = Build(db, userId, new FakeJobQueue());

        await controller.AssignSpeaker(rec.Id, "SPEAKER_00", new AssignSpeakerRequest(profile.Id));

        // One sample trains this voiceprint: the one just assigned. The excluded one stays excluded.
        Assert.Equal(1, db.People.Single(p => p.Id == profile.Id).SampleCount);
        Assert.NotNull(db.VoiceSamples.Single(v => v.SpeakerId == dropped.Id).ExcludedAt);
    }

    /// <summary>Naming an opted-out person is allowed and still happens - saying "that was Alice" is your
    /// assertion about the meeting. Building Alice's biometric after she asked you not to is the thing she
    /// opted out of, and it must not happen on this path either.
    ///
    /// <para>This test exists because the guard shipped uncovered: the whole suite passed with it deleted,
    /// which meant nothing would have noticed a refactor quietly dropping it.</para></summary>
    [Fact]
    public async Task AssignSpeaker_ToAnOptedOutPerson_NamesThemButEnrolsNoVoiceprint()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var rec = await SeedRecording(db, userId, versions: 1);
        db.Speakers.Add(new Speaker
        {
            Id = Guid.NewGuid(), RecordingId = rec.Id, Label = "SPEAKER_00", DisplayName = "SPEAKER_00",
            // An embedding is present, so only the opt-out stands between this and an enrolment.
            Embedding = new Pgvector.Vector(new float[192]),
        });
        var profile = new Person
        {
            Id = Guid.NewGuid(), CreatedByUserId = userId, Name = "Alice", VoiceprintOptOut = true,
        };
        db.People.Add(profile);
        await db.SaveChangesAsync();
        var controller = Build(db, userId, new FakeJobQueue());

        var result = await controller.AssignSpeaker(rec.Id, "SPEAKER_00", new AssignSpeakerRequest(profile.Id));

        Assert.IsType<NoContentResult>(result);
        var sp = await db.Speakers.SingleAsync(s => s.RecordingId == rec.Id);
        Assert.Equal(profile.Id, sp.PersonId);
        Assert.Equal("Alice", sp.DisplayName);
        // The part that matters: no biometric was built.
        Assert.Empty(db.VoiceSamples.Where(v => v.PersonId == profile.Id));
        Assert.Null(db.People.Single(p => p.Id == profile.Id).Embedding);
    }

    [Fact]
    public async Task AssignSpeaker_WithNullProfile_RevertsToAnonymousLabel()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var rec = await SeedRecording(db, userId, versions: 1);
        var profile = new Person { Id = Guid.NewGuid(), CreatedByUserId = userId, Name = "Alice" };
        db.People.Add(profile);
        db.Speakers.Add(new Speaker
        {
            Id = Guid.NewGuid(), RecordingId = rec.Id, Label = "SPEAKER_00",
            DisplayName = "Alice", PersonId = profile.Id, IdentifiedAuto = true
        });
        await db.SaveChangesAsync();
        var controller = Build(db, userId, new FakeJobQueue());

        var result = await controller.AssignSpeaker(rec.Id, "SPEAKER_00", new AssignSpeakerRequest(null));

        Assert.IsType<NoContentResult>(result);
        var sp = await db.Speakers.SingleAsync(s => s.RecordingId == rec.Id);
        Assert.Null(sp.PersonId);
        Assert.Equal("SPEAKER_00", sp.DisplayName);
        Assert.False(sp.IdentifiedAuto);
    }

    /// <summary>Inverted by platform scope: anyone may label a speaker as anyone in the shared directory.
    /// Assigning is not a privileged act - it is how transcripts get named.</summary>
    [Fact]
    public async Task AssignSpeaker_ToAPersonEnrolledByAnotherUser_Succeeds()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var rec = await SeedRecording(db, userId, versions: 1);
        db.Speakers.Add(new Speaker { Id = Guid.NewGuid(), RecordingId = rec.Id, Label = "SPEAKER_00", DisplayName = "SPEAKER_00" });
        var othersProfile = new Person { Id = Guid.NewGuid(), CreatedByUserId = Guid.NewGuid(), Name = "Theirs" };
        db.People.Add(othersProfile);
        await db.SaveChangesAsync();
        var controller = Build(db, userId, new FakeJobQueue());

        var result = await controller.AssignSpeaker(rec.Id, "SPEAKER_00", new AssignSpeakerRequest(othersProfile.Id));

        Assert.IsType<NoContentResult>(result);
        Assert.Equal(othersProfile.Id, (await db.Speakers.SingleAsync(s => s.RecordingId == rec.Id)).PersonId);
    }

    [Fact]
    public async Task AssignSpeaker_OnAnotherUsersRecording_ReturnsNotFound()
    {
        using var db = TestDb.Create();
        var rec = await SeedRecording(db, Guid.NewGuid(), versions: 1);
        var controller = Build(db, userId: Guid.NewGuid(), new FakeJobQueue());

        var result = await controller.AssignSpeaker(rec.Id, "SPEAKER_00", new AssignSpeakerRequest(Guid.NewGuid()));

        Assert.IsType<NotFoundResult>(result);
    }

    [Fact]
    public async Task AssignSpeaker_UnknownLabel_ReturnsNotFound()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var rec = await SeedRecording(db, userId, versions: 1);
        var profile = new Person { Id = Guid.NewGuid(), CreatedByUserId = userId, Name = "Alice" };
        db.People.Add(profile);
        await db.SaveChangesAsync();
        var controller = Build(db, userId, new FakeJobQueue());

        var result = await controller.AssignSpeaker(rec.Id, "SPEAKER_99", new AssignSpeakerRequest(profile.Id));

        Assert.IsType<NotFoundResult>(result);
    }

    // ---- Move to section ----

    // The folder a recording sits in, read from its placement in the owner's personal room.
    private static async Task<Guid?> FolderOf(DiarizDbContext db, Guid userId, Guid recordingId)
    {
        var scope = new RoomScope(db);
        return await scope.SectionIdAsync(await scope.PersonalRoomIdAsync(userId), recordingId);
    }

    // ---- Bulk move (the cut/paste endpoint) ----

    /// <summary>The placement positions of the given recordings, in the owner's personal room.</summary>
    private static async Task<List<int>> PositionsOf(DiarizDbContext db, Guid userId, params Guid[] recordingIds)
    {
        var roomId = await new RoomScope(db).PersonalRoomIdAsync(userId);
        var byId = await db.RoomRecordings
            .Where(p => p.RoomId == roomId && recordingIds.Contains(p.RecordingId))
            .ToDictionaryAsync(p => p.RecordingId, p => p.Position);
        return recordingIds.Select(id => byId[id]).ToList();
    }

    [Fact]
    public async Task MoveManyToSection_MovesEveryListedRecording_InOneCall()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        await SeedUser(db, userId);
        var roomId = await new RoomScope(db).PersonalRoomIdAsync(userId);
        var section = new Diariz.Domain.Entities.Section { Id = Guid.NewGuid(), UserId = userId, RoomId = roomId, Name = "Work" };
        db.Sections.Add(section);
        await db.SaveChangesAsync();
        var a = await SeedRecording(db, userId, versions: 1);
        var b = await SeedRecording(db, userId, versions: 1);
        var controller = Build(db, userId, new FakeJobQueue());

        var result = await controller.MoveManyToSection(new MoveRecordingsRequest([a.Id, b.Id], section.Id));

        Assert.IsType<NoContentResult>(result);
        Assert.Equal(section.Id, await FolderOf(db, userId, a.Id));
        Assert.Equal(section.Id, await FolderOf(db, userId, b.Id));
    }

    [Fact]
    public async Task MoveManyToSection_AppendsAfterWhatIsAlreadyThere_InTheOrderGiven()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        await SeedUser(db, userId);
        var roomId = await new RoomScope(db).PersonalRoomIdAsync(userId);
        var section = new Diariz.Domain.Entities.Section { Id = Guid.NewGuid(), UserId = userId, RoomId = roomId, Name = "Work" };
        db.Sections.Add(section);
        await db.SaveChangesAsync();

        // Two recordings already sitting in the folder, at positions 0 and 1.
        var sitting = await SeedRecording(db, userId, versions: 1);
        var sitting2 = await SeedRecording(db, userId, versions: 1);
        var controller = Build(db, userId, new FakeJobQueue());
        await controller.Reorder(new ReorderRecordingsRequest(section.Id, [sitting.Id, sitting2.Id]));

        // Two more pasted in, deliberately listed in an order that is not their creation order.
        var x = await SeedRecording(db, userId, versions: 1);
        var y = await SeedRecording(db, userId, versions: 1);
        await controller.MoveManyToSection(new MoveRecordingsRequest([y.Id, x.Id], section.Id));

        var positions = await PositionsOf(db, userId, sitting.Id, sitting2.Id, y.Id, x.Id);
        // The pasted pair land after both sitting recordings, and y before x because that is how they were listed.
        Assert.True(positions[2] > positions[1], $"y ({positions[2]}) should sit after sitting2 ({positions[1]})");
        Assert.True(positions[3] > positions[2], $"x ({positions[3]}) should sit after y ({positions[2]})");
    }

    [Fact]
    public async Task MoveManyToSection_NullSection_Ungroups()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        await SeedUser(db, userId);
        var roomId = await new RoomScope(db).PersonalRoomIdAsync(userId);
        var section = new Diariz.Domain.Entities.Section { Id = Guid.NewGuid(), UserId = userId, RoomId = roomId, Name = "Work" };
        db.Sections.Add(section);
        await db.SaveChangesAsync();
        var rec = await SeedRecording(db, userId, versions: 1);
        var controller = Build(db, userId, new FakeJobQueue());
        await controller.MoveManyToSection(new MoveRecordingsRequest([rec.Id], section.Id));

        await controller.MoveManyToSection(new MoveRecordingsRequest([rec.Id], null));

        Assert.Null(await FolderOf(db, userId, rec.Id));
    }

    /// <summary>A paste moves what it can rather than being lost wholesale because one id is not in this room -
    /// a recording deleted or unshared in another tab should not cost the user the whole paste.
    ///
    /// <para>Note what gates this: the recording is skipped because it is not PLACED in the caller's room, not
    /// because of who owns it. `MoveManyToSection` deliberately carries no ownership filter, matching its
    /// single-item sibling `MoveToSection` - a shared room is meant to hold several people's recordings, so a
    /// member with ManageContents must be able to file a colleague's.</para></summary>
    [Fact]
    public async Task MoveManyToSection_SkipsIdsNotPlacedInTheRoom_RatherThanFailingTheWholeCall()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var stranger = Guid.NewGuid();
        await SeedUser(db, userId);
        await SeedUser(db, stranger);
        var roomId = await new RoomScope(db).PersonalRoomIdAsync(userId);
        var section = new Diariz.Domain.Entities.Section { Id = Guid.NewGuid(), UserId = userId, RoomId = roomId, Name = "Work" };
        db.Sections.Add(section);
        await db.SaveChangesAsync();
        var mine = await SeedRecording(db, userId, versions: 1);
        var elsewhere = await SeedRecording(db, stranger, versions: 1); // placed in the stranger's own room
        var controller = Build(db, userId, new FakeJobQueue());

        var result = await controller.MoveManyToSection(new MoveRecordingsRequest([mine.Id, elsewhere.Id], section.Id));

        Assert.IsType<NoContentResult>(result);
        Assert.Equal(section.Id, await FolderOf(db, userId, mine.Id));
        Assert.Null(await FolderOf(db, stranger, elsewhere.Id)); // untouched, and no error
    }

    /// <summary>Authorization is the ROOM's, not the recording's. A member with ManageContents can already move
    /// a colleague's recording one at a time through <c>MoveToSection</c>, so the bulk form must not be
    /// narrower - an ownership filter here would silently drop exactly the recordings a shared room exists to
    /// hold. This is the test that fails if someone reintroduces one.</summary>
    [Fact]
    public async Task MoveManyToSection_MovesARecordingOwnedBySomeoneElse_WhenItIsPlacedInTheRoom()
    {
        using var db = TestDb.Create();
        var me = Guid.NewGuid();
        var owner = Guid.NewGuid();
        await SeedUser(db, me);
        await SeedUser(db, owner);
        var scope = new RoomScope(db);
        var sharedRoomId = await scope.CreateSharedRoomAsync("Eng", null, null, null);
        await scope.SetMemberAsync(sharedRoomId, RoomPrincipalType.User, me, RoomPermission.ManageContents);
        var section = new Diariz.Domain.Entities.Section
        {
            Id = Guid.NewGuid(), UserId = owner, RoomId = sharedRoomId, Name = "Customers",
        };
        db.Sections.Add(section);
        var theirs = await SeedRecording(db, owner, versions: 1);
        await db.SaveChangesAsync();
        db.RoomRecordings.Add(new Diariz.Domain.Entities.RoomRecording
        {
            RoomId = sharedRoomId, RecordingId = theirs.Id, SectionId = null,
        });
        await db.SaveChangesAsync();
        var controller = Build(db, me, new FakeJobQueue());

        var result = await controller.MoveManyToSection(
            new MoveRecordingsRequest([theirs.Id], section.Id, sharedRoomId));

        Assert.IsType<NoContentResult>(result);
        Assert.Equal(section.Id, await scope.SectionIdAsync(sharedRoomId, theirs.Id));
    }

    [Fact]
    public async Task MoveManyToSection_DuplicateIds_AreMovedOnce()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        await SeedUser(db, userId);
        var roomId = await new RoomScope(db).PersonalRoomIdAsync(userId);
        var section = new Diariz.Domain.Entities.Section { Id = Guid.NewGuid(), UserId = userId, RoomId = roomId, Name = "Work" };
        db.Sections.Add(section);
        await db.SaveChangesAsync();
        var a = await SeedRecording(db, userId, versions: 1);
        var b = await SeedRecording(db, userId, versions: 1);
        var controller = Build(db, userId, new FakeJobQueue());

        await controller.MoveManyToSection(new MoveRecordingsRequest([a.Id, a.Id, b.Id], section.Id));

        // The repeat does not consume a position, so the two land adjacent in the order first seen.
        var positions = await PositionsOf(db, userId, a.Id, b.Id);
        Assert.Equal(positions[0] + 1, positions[1]);
    }

    [Fact]
    public async Task MoveManyToSection_EmptyList_IsANoOp()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        await SeedUser(db, userId);
        var controller = Build(db, userId, new FakeJobQueue());

        Assert.IsType<NoContentResult>(await controller.MoveManyToSection(new MoveRecordingsRequest([], null)));
    }

    [Fact]
    public async Task MoveToSection_SetsSectionId_OnOwnedRecordingAndSection()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        await SeedUser(db, userId);
        var rec = await SeedRecording(db, userId, versions: 1);
        var roomId = await new RoomScope(db).PersonalRoomIdAsync(userId);
        var section = new Diariz.Domain.Entities.Section { Id = Guid.NewGuid(), UserId = userId, RoomId = roomId, Name = "Work" };
        db.Sections.Add(section);
        await db.SaveChangesAsync();
        await new RoomScope(db).PlaceInMainRoomAsync(rec.Id, userId, sectionId: null); // main placement, ungrouped
        var controller = Build(db, userId, new FakeJobQueue());

        var result = await controller.MoveToSection(rec.Id, new MoveRecordingRequest(section.Id));

        Assert.IsType<NoContentResult>(result);
        Assert.Equal(section.Id, await FolderOf(db, userId, rec.Id));
    }

    [Fact]
    public async Task MoveToSection_NullSection_Ungroups()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        await SeedUser(db, userId);
        var roomId = await new RoomScope(db).PersonalRoomIdAsync(userId);
        var section = new Diariz.Domain.Entities.Section { Id = Guid.NewGuid(), UserId = userId, RoomId = roomId, Name = "Work" };
        var rec = await SeedRecording(db, userId, versions: 1);
        db.Sections.Add(section);
        await db.SaveChangesAsync();
        await new RoomScope(db).PlaceInMainRoomAsync(rec.Id, userId, section.Id); // placed in the folder
        var controller = Build(db, userId, new FakeJobQueue());

        await controller.MoveToSection(rec.Id, new MoveRecordingRequest(null));

        Assert.Null(await FolderOf(db, userId, rec.Id));
    }

    [Fact]
    public async Task MoveToSection_AnotherUsersSection_ReturnsNotFound()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        Users.Ensure(db, userId); // MoveToSection mints the caller's personal room to scope the section check
        var rec = await SeedRecording(db, userId, versions: 1);
        var othersSection = new Diariz.Domain.Entities.Section { Id = Guid.NewGuid(), UserId = Guid.NewGuid(), RoomId = Guid.NewGuid(), Name = "Theirs" };
        db.Sections.Add(othersSection);
        await db.SaveChangesAsync();
        var controller = Build(db, userId, new FakeJobQueue());

        var result = await controller.MoveToSection(rec.Id, new MoveRecordingRequest(othersSection.Id));

        // Rejected on the ownership check, before any placement write - nothing changed.
        Assert.IsType<NotFoundResult>(result);
    }

    [Fact]
    public async Task MoveToSection_AnotherUsersRecording_ReturnsNotFound()
    {
        using var db = TestDb.Create();
        var me = Guid.NewGuid();
        await SeedUser(db, me);
        var rec = await SeedRecording(db, Guid.NewGuid(), versions: 1); // owned by someone else, not placed in my room
        var controller = Build(db, me, new FakeJobQueue());

        var result = await controller.MoveToSection(rec.Id, new MoveRecordingRequest(null));

        Assert.IsType<NotFoundResult>(result);
    }

    [Fact]
    public async Task MoveToSection_IntoASharedRoomSection_FilesThePlacementThere()
    {
        using var db = TestDb.Create();
        var me = Guid.NewGuid();
        await SeedUser(db, me);
        var scope = new RoomScope(db);
        var rec = await SeedRecording(db, me, versions: 1);
        await scope.PlaceInMainRoomAsync(rec.Id, me, sectionId: null);
        var roomId = await scope.CreateSharedRoomAsync("Eng", null, null, null);
        await scope.SetMemberAsync(roomId, RoomPrincipalType.User, me,
            RoomPermission.ManageContents | RoomPermission.CreateRecording);
        await scope.ShareIntoRoomAsync(rec.Id, roomId, me, sectionId: null);
        var section = new Section { Id = Guid.NewGuid(), UserId = me, RoomId = roomId, Name = "Topics" };
        db.Sections.Add(section);
        await db.SaveChangesAsync();
        var controller = Build(db, me, new FakeJobQueue());

        var result = await controller.MoveToSection(rec.Id, new MoveRecordingRequest(section.Id, RoomId: roomId));

        Assert.IsType<NoContentResult>(result);
        var placement = await db.RoomRecordings.SingleAsync(p => p.RecordingId == rec.Id && p.RoomId == roomId);
        Assert.Equal(section.Id, placement.SectionId); // filed in the shared room, not the personal one
    }

    [Fact]
    public async Task MoveToSection_InSharedRoom_WithoutManageContents_Is403()
    {
        using var db = TestDb.Create();
        var me = Guid.NewGuid();
        await SeedUser(db, me);
        var scope = new RoomScope(db);
        var rec = await SeedRecording(db, me, versions: 1);
        await scope.PlaceInMainRoomAsync(rec.Id, me, sectionId: null);
        var roomId = await scope.CreateSharedRoomAsync("Eng", null, null, null);
        await scope.SetMemberAsync(roomId, RoomPrincipalType.User, me, RoomPermission.CreateRecording); // no ManageContents
        await scope.ShareIntoRoomAsync(rec.Id, roomId, me, sectionId: null);
        var controller = Build(db, me, new FakeJobQueue());

        var result = await controller.MoveToSection(rec.Id, new MoveRecordingRequest(null, RoomId: roomId));
        Assert.IsType<ForbidResult>(result);
    }

    // ---- Update segment ----

    [Fact]
    public async Task UpdateSegment_SetsRevised_PreservingOriginal()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var rec = await SeedTranscribedRecording(db, userId);
        var seg = await db.Segments.OrderBy(s => s.Ordinal).FirstAsync();
        var original = seg.Original;
        var controller = Build(db, userId, new FakeJobQueue());

        var result = await controller.UpdateSegment(rec.Id, seg.Id, new UpdateSegmentRequest("Corrected text"));

        Assert.IsType<NoContentResult>(result);
        var updated = (await db.Segments.FindAsync(seg.Id))!;
        Assert.Equal("Corrected text", updated.Revised);     // the edit lands on Revised
        Assert.Equal(original, updated.Original);            // the model's original is preserved
        Assert.Equal("Corrected text", updated.EffectiveText);
    }

    [Fact]
    public async Task UpdateSegment_NullText_ResetsRevisedToOriginal()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var rec = await SeedTranscribedRecording(db, userId);
        var seg = await db.Segments.OrderBy(s => s.Ordinal).FirstAsync();
        var controller = Build(db, userId, new FakeJobQueue());
        await controller.UpdateSegment(rec.Id, seg.Id, new UpdateSegmentRequest("an edit"));

        var result = await controller.UpdateSegment(rec.Id, seg.Id, new UpdateSegmentRequest(null));

        Assert.IsType<NoContentResult>(result);
        var updated = (await db.Segments.FindAsync(seg.Id))!;
        Assert.Null(updated.Revised);                        // revision cleared
        Assert.Equal(updated.Original, updated.EffectiveText); // shows the original again
    }

    [Fact]
    public async Task UpdateSegment_OnAnotherUsersRecording_ReturnsNotFound()
    {
        using var db = TestDb.Create();
        var rec = await SeedTranscribedRecording(db, Guid.NewGuid());
        var seg = await db.Segments.FirstAsync();
        var controller = Build(db, userId: Guid.NewGuid(), new FakeJobQueue());

        var result = await controller.UpdateSegment(rec.Id, seg.Id, new UpdateSegmentRequest("hijack"));

        Assert.IsType<NotFoundResult>(result);
        Assert.Null((await db.Segments.FindAsync(seg.Id))!.Revised); // unchanged
    }

    [Fact]
    public async Task UpdateSegment_WrongRecordingId_ReturnsNotFound()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        await SeedTranscribedRecording(db, userId);
        var seg = await db.Segments.FirstAsync();
        var controller = Build(db, userId, new FakeJobQueue());

        var result = await controller.UpdateSegment(Guid.NewGuid(), seg.Id, new UpdateSegmentRequest("x"));

        Assert.IsType<NotFoundResult>(result);
    }

    // ---- Delete segment ----

    [Fact]
    public async Task DeleteSegment_RemovesSegment_AndRenumbersOrdinals()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var rec = await SeedTranscribedRecording(db, userId); // two segments: "Hello"(0), "World"(1)
        var tr = await db.Transcriptions.SingleAsync(t => t.RecordingId == rec.Id);
        var first = await db.Segments.Where(s => s.TranscriptionId == tr.Id).OrderBy(s => s.Ordinal).FirstAsync();
        var controller = Build(db, userId, new FakeJobQueue());

        var result = await controller.DeleteSegment(rec.Id, first.Id);

        Assert.IsType<NoContentResult>(result);
        var remaining = await db.Segments.Where(s => s.TranscriptionId == tr.Id)
            .OrderBy(s => s.Ordinal).ToListAsync();
        var seg = Assert.Single(remaining);
        Assert.Equal("World", seg.Original);
        Assert.Equal(0, seg.Ordinal); // renumbered contiguously from 0
    }

    [Fact]
    public async Task DeleteSegment_OnAnotherUsersRecording_ReturnsNotFound()
    {
        using var db = TestDb.Create();
        var rec = await SeedTranscribedRecording(db, Guid.NewGuid());
        var seg = await db.Segments.FirstAsync();
        var controller = Build(db, userId: Guid.NewGuid(), new FakeJobQueue());

        var result = await controller.DeleteSegment(rec.Id, seg.Id);

        Assert.IsType<NotFoundResult>(result);
        Assert.NotNull(await db.Segments.FindAsync(seg.Id)); // untouched
    }

    [Fact]
    public async Task DeleteSegment_WrongRecordingId_ReturnsNotFound()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        await SeedTranscribedRecording(db, userId);
        var seg = await db.Segments.FirstAsync();
        var controller = Build(db, userId, new FakeJobQueue());

        var result = await controller.DeleteSegment(Guid.NewGuid(), seg.Id);

        Assert.IsType<NotFoundResult>(result);
    }

    [Fact]
    public async Task DeleteSegments_RemovesTheSet_AndRenumbersSurvivorsOnce()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var rec = await SeedTranscribedRecording(db, userId); // "Hello"(0), "World"(1)
        var tr = await db.Transcriptions.SingleAsync(t => t.RecordingId == rec.Id);
        db.Segments.Add(new Segment { Id = Guid.NewGuid(), TranscriptionId = tr.Id, SpeakerLabel = "SPEAKER_00", StartMs = 2000, EndMs = 3000, Original = "Again", Ordinal = 2 });
        await db.SaveChangesAsync();
        var hello = await db.Segments.SingleAsync(s => s.Original == "Hello");
        var again = await db.Segments.SingleAsync(s => s.Original == "Again");
        var controller = Build(db, userId, new FakeJobQueue());

        var result = await controller.DeleteSegments(rec.Id, new DeleteSegmentsRequest(new[] { hello.Id, again.Id }));

        Assert.IsType<NoContentResult>(result);
        var remaining = await db.Segments.Where(s => s.TranscriptionId == tr.Id).OrderBy(s => s.Ordinal).ToListAsync();
        var seg = Assert.Single(remaining);
        Assert.Equal("World", seg.Original);
        Assert.Equal(0, seg.Ordinal); // renumbered contiguously
    }

    [Fact]
    public async Task DeleteSegments_RemovingASpeakersLastSegment_PrunesThatSpeakerRow()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var rec = await SeedTranscribedRecording(db, userId); // "Hello"/"World" both SPEAKER_00 + Speaker SPEAKER_00
        var tr = await db.Transcriptions.SingleAsync(t => t.RecordingId == rec.Id);
        db.Speakers.Add(new Speaker { Id = Guid.NewGuid(), RecordingId = rec.Id, Label = "SPEAKER_01", DisplayName = "Bob" });
        var bob = new Segment { Id = Guid.NewGuid(), TranscriptionId = tr.Id, SpeakerLabel = "SPEAKER_01", StartMs = 4000, EndMs = 5000, Original = "Bye", Ordinal = 2 };
        db.Segments.Add(bob);
        await db.SaveChangesAsync();
        var controller = Build(db, userId, new FakeJobQueue());

        var result = await controller.DeleteSegments(rec.Id, new DeleteSegmentsRequest(new[] { bob.Id }));

        Assert.IsType<NoContentResult>(result);
        var labels = await db.Speakers.Where(s => s.RecordingId == rec.Id).Select(s => s.Label).ToListAsync();
        Assert.DoesNotContain("SPEAKER_01", labels); // its last segment is gone → row pruned
        Assert.Contains("SPEAKER_00", labels);       // still has segments → kept
    }

    [Fact]
    public async Task DeleteSegments_LeavingSomeOfASpeakersSegments_KeepsTheSpeakerRow()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var rec = await SeedTranscribedRecording(db, userId); // "Hello"/"World" both SPEAKER_00
        var hello = await db.Segments.SingleAsync(s => s.Original == "Hello");
        var controller = Build(db, userId, new FakeJobQueue());

        await controller.DeleteSegments(rec.Id, new DeleteSegmentsRequest(new[] { hello.Id }));

        var labels = await db.Speakers.Where(s => s.RecordingId == rec.Id).Select(s => s.Label).ToListAsync();
        Assert.Contains("SPEAKER_00", labels); // "World" is still SPEAKER_00 → kept
    }

    [Fact]
    public async Task DeleteSegments_OnAnotherUsersRecording_ReturnsNotFound()
    {
        using var db = TestDb.Create();
        var rec = await SeedTranscribedRecording(db, Guid.NewGuid());
        var seg = await db.Segments.FirstAsync();
        var controller = Build(db, userId: Guid.NewGuid(), new FakeJobQueue());

        var result = await controller.DeleteSegments(rec.Id, new DeleteSegmentsRequest(new[] { seg.Id }));

        Assert.IsType<NotFoundResult>(result);
        Assert.NotNull(await db.Segments.FindAsync(seg.Id)); // untouched
    }

    // ---- Multiple Speakers ----

    [Fact]
    public async Task MarkMultiSpeaker_SetsFlag_AndDetachesFromVoiceprint()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var rec = await SeedRecording(db, userId, versions: 1);
        var profileId = Guid.NewGuid();
        db.Speakers.Add(new Speaker
        {
            Id = Guid.NewGuid(), RecordingId = rec.Id, Label = "SPEAKER_00",
            DisplayName = "Alice", PersonId = profileId, IdentifiedAuto = true,
        });
        await db.SaveChangesAsync();
        var controller = Build(db, userId, new FakeJobQueue());

        var result = await controller.MarkMultiSpeaker(rec.Id, "SPEAKER_00");

        Assert.IsType<NoContentResult>(result);
        var sp = await db.Speakers.SingleAsync(s => s.RecordingId == rec.Id && s.Label == "SPEAKER_00");
        Assert.True(sp.IsMultiSpeaker);
        Assert.Null(sp.PersonId);
        Assert.False(sp.IdentifiedAuto);
        Assert.Equal(Speaker.MultiSpeakerName, sp.DisplayName);
    }

    [Fact]
    public async Task MarkMultiSpeaker_CreatesSpeaker_WhenLabelNotYetPresent()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var rec = await SeedRecording(db, userId, versions: 1);
        var controller = Build(db, userId, new FakeJobQueue());

        var result = await controller.MarkMultiSpeaker(rec.Id, "SPEAKER_07");

        Assert.IsType<NoContentResult>(result);
        var sp = await db.Speakers.SingleAsync(s => s.RecordingId == rec.Id && s.Label == "SPEAKER_07");
        Assert.True(sp.IsMultiSpeaker);
    }

    [Fact]
    public async Task MarkMultiSpeaker_OnAnotherUsersRecording_ReturnsNotFound()
    {
        using var db = TestDb.Create();
        var rec = await SeedRecording(db, Guid.NewGuid(), versions: 1);
        var controller = Build(db, userId: Guid.NewGuid(), new FakeJobQueue());

        Assert.IsType<NotFoundResult>(await controller.MarkMultiSpeaker(rec.Id, "SPEAKER_00"));
    }

    [Fact]
    public async Task AssignSpeaker_Unassign_ClearsMultiFlag()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var rec = await SeedRecording(db, userId, versions: 1);
        db.Speakers.Add(new Speaker
        {
            Id = Guid.NewGuid(), RecordingId = rec.Id, Label = "SPEAKER_00",
            DisplayName = Speaker.MultiSpeakerName, IsMultiSpeaker = true,
        });
        await db.SaveChangesAsync();
        var controller = Build(db, userId, new FakeJobQueue());

        var result = await controller.AssignSpeaker(rec.Id, "SPEAKER_00", new AssignSpeakerRequest(null));

        Assert.IsType<NoContentResult>(result);
        var sp = await db.Speakers.SingleAsync(s => s.RecordingId == rec.Id && s.Label == "SPEAKER_00");
        Assert.False(sp.IsMultiSpeaker);
        Assert.Equal("SPEAKER_00", sp.DisplayName); // reverted to the raw label
    }

    [Fact]
    public async Task RenameSpeaker_ClearsMultiFlag()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var rec = await SeedRecording(db, userId, versions: 1);
        db.Speakers.Add(new Speaker
        {
            Id = Guid.NewGuid(), RecordingId = rec.Id, Label = "SPEAKER_00",
            DisplayName = Speaker.MultiSpeakerName, IsMultiSpeaker = true,
        });
        await db.SaveChangesAsync();
        var controller = Build(db, userId, new FakeJobQueue());

        await controller.RenameSpeaker(rec.Id, new RenameSpeakerRequest("SPEAKER_00", "Bob"));

        var sp = await db.Speakers.SingleAsync(s => s.RecordingId == rec.Id && s.Label == "SPEAKER_00");
        Assert.False(sp.IsMultiSpeaker);
        Assert.Equal("Bob", sp.DisplayName);
    }

    // ---- Manual summary editing ----

    [Fact]
    public async Task UpdateSummary_CreatesSummary_WhenNone_EvenWithoutLlm()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var rec = await SeedTranscribedRecording(db, userId);
        var tr = await db.Transcriptions.SingleAsync(t => t.RecordingId == rec.Id);
        // No LLM configured — manual editing must still work.
        var controller = Build(db, userId, new FakeJobQueue(), summarizationEnabled: false);

        var result = await controller.UpdateSummary(rec.Id, new UpdateSummaryRequest("My hand-written notes."));

        Assert.IsType<NoContentResult>(result);
        var summary = await db.Summaries.SingleAsync(s => s.TranscriptionId == tr.Id);
        Assert.Equal("My hand-written notes.", summary.Text);
        Assert.True(summary.IsUserEdited);
        Assert.NotNull(summary.UpdatedAt);
        Assert.Equal(Summary.UserEditedModel, summary.Model);
    }

    [Fact]
    public async Task UpdateSummary_UpdatesExisting_AndFlagsUserEdited()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var rec = await SeedTranscribedRecording(db, userId);
        var tr = await db.Transcriptions.SingleAsync(t => t.RecordingId == rec.Id);
        db.Summaries.Add(new Summary { Id = Guid.NewGuid(), TranscriptionId = tr.Id, Model = "gpt", Text = "auto" });
        await db.SaveChangesAsync();
        var controller = Build(db, userId, new FakeJobQueue());

        await controller.UpdateSummary(rec.Id, new UpdateSummaryRequest("edited"));

        var summary = await db.Summaries.SingleAsync(s => s.TranscriptionId == tr.Id);
        Assert.Equal("edited", summary.Text);
        Assert.True(summary.IsUserEdited);
    }

    [Fact]
    public async Task UpdateSummary_OnAnotherUsersRecording_ReturnsNotFound()
    {
        using var db = TestDb.Create();
        var rec = await SeedTranscribedRecording(db, Guid.NewGuid());
        var controller = Build(db, userId: Guid.NewGuid(), new FakeJobQueue());

        Assert.IsType<NotFoundResult>(await controller.UpdateSummary(rec.Id, new UpdateSummaryRequest("x")));
    }

    [Fact]
    public async Task Summarize_ClearsUserEditedFlag_SoTheForcedResummaryOverwrites()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var rec = await SeedTranscribedRecording(db, userId);
        var tr = await db.Transcriptions.SingleAsync(t => t.RecordingId == rec.Id);
        db.Summaries.Add(new Summary
        {
            Id = Guid.NewGuid(), TranscriptionId = tr.Id, Model = "user", Text = "my edit", IsUserEdited = true,
        });
        await db.SaveChangesAsync();
        var queue = new FakeJobQueue();
        var controller = Build(db, userId, queue, summarizationEnabled: true);

        var result = await controller.Summarize(rec.Id);

        Assert.IsType<AcceptedResult>(result);
        Assert.Single(queue.SummarizationEnqueued);
        var summary = await db.Summaries.SingleAsync(s => s.TranscriptionId == tr.Id);
        Assert.False(summary.IsUserEdited); // cleared so the queued job is allowed to overwrite it
    }

    // ---- Merge segments ----

    [Fact]
    public async Task MergeSegments_CollapsesConsecutiveSameSpeaker()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var rec = await SeedTranscribedRecording(db, userId); // two consecutive SPEAKER_00 segments
        var controller = Build(db, userId, new FakeJobQueue());

        var result = await controller.MergeSegments(rec.Id);

        Assert.IsType<NoContentResult>(result);
        var tr = await db.Transcriptions.SingleAsync(t => t.RecordingId == rec.Id);
        var seg = Assert.Single(await db.Segments.Where(s => s.TranscriptionId == tr.Id).ToListAsync());
        Assert.Equal("Hello\nWorld", seg.EffectiveText); // single line break between merged sections, no blank line
        Assert.Equal(0, seg.StartMs);
        Assert.Equal(2000, seg.EndMs);
        Assert.Equal(0, seg.Ordinal);
    }

    [Fact]
    public async Task MergeSegments_DoesNotMergeAcrossANote()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var rec = await SeedTranscribedRecording(db, userId); // two consecutive SPEAKER_00 segments (0-1000, 1000-2000)
        // A note taken during the first segment sits between the two - they must stay separate.
        db.MeetingNotes.Add(new MeetingNote
        {
            Id = Guid.NewGuid(), UserId = userId, RecordingId = rec.Id, Text = "budget concern", CapturedAtMs = 500, Ordinal = 0,
        });
        await db.SaveChangesAsync();
        var controller = Build(db, userId, new FakeJobQueue());

        await controller.MergeSegments(rec.Id);

        var tr = await db.Transcriptions.SingleAsync(t => t.RecordingId == rec.Id);
        var segs = await db.Segments.Where(s => s.TranscriptionId == tr.Id).OrderBy(s => s.Ordinal).ToListAsync();
        Assert.Equal(2, segs.Count); // the note boundary kept the same-speaker segments apart
    }

    [Fact]
    public async Task MergeSegments_OnAnotherUsersRecording_ReturnsNotFound()
    {
        using var db = TestDb.Create();
        var rec = await SeedTranscribedRecording(db, Guid.NewGuid());
        var controller = Build(db, userId: Guid.NewGuid(), new FakeJobQueue());

        Assert.IsType<NotFoundResult>(await controller.MergeSegments(rec.Id));
    }

    [Fact]
    public async Task MergeSegments_MergesDifferentLabelsAssignedToTheSamePerson()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var rec = await SeedRecording(db, userId, versions: 1);
        var tr = await db.Transcriptions.SingleAsync(t => t.RecordingId == rec.Id);
        // Two consecutive segments diarized as different speakers...
        db.Segments.AddRange(
            new Segment { Id = Guid.NewGuid(), TranscriptionId = tr.Id, SpeakerLabel = "SPEAKER_00", StartMs = 0, EndMs = 1000, Original = "Hello", Ordinal = 0 },
            new Segment { Id = Guid.NewGuid(), TranscriptionId = tr.Id, SpeakerLabel = "SPEAKER_01", StartMs = 1000, EndMs = 2000, Original = "World", Ordinal = 1 });
        // ...but both reassigned to the same person.
        var profileId = Guid.NewGuid();
        db.Speakers.AddRange(
            new Speaker { Id = Guid.NewGuid(), RecordingId = rec.Id, Label = "SPEAKER_00", DisplayName = "Alice", PersonId = profileId },
            new Speaker { Id = Guid.NewGuid(), RecordingId = rec.Id, Label = "SPEAKER_01", DisplayName = "Alice", PersonId = profileId });
        await db.SaveChangesAsync();
        var controller = Build(db, userId, new FakeJobQueue());

        var result = await controller.MergeSegments(rec.Id);

        Assert.IsType<NoContentResult>(result);
        var seg = Assert.Single(await db.Segments.Where(s => s.TranscriptionId == tr.Id).ToListAsync());
        Assert.Equal("Hello\nWorld", seg.EffectiveText);
        Assert.Equal("SPEAKER_00", seg.SpeakerLabel); // keeps the first run's label
        Assert.Equal(0, seg.StartMs);
        Assert.Equal(2000, seg.EndMs);
    }

    // ---- Localized exports ----

    [Fact]
    public async Task TranscriptTxt_LocalizesHeadings_ToOwnersUiLanguage()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var rec = await SeedTranscribedRecording(db, userId, name: "Team Sync");
        db.UserSettings.Add(new Domain.Entities.UserSettings { UserId = userId, UiLanguage = "es" });
        await db.SaveChangesAsync();

        var root = Path.Combine(Path.GetTempPath(), "diariz-exp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "es"));
        await File.WriteAllTextAsync(Path.Combine(root, "es", "exports.json"),
            "{\"summary\":\"Resumen\",\"transcript\":\"Transcripción\"}");
        try
        {
            var controller = Build(db, userId, new FakeJobQueue(),
                exportLocalizer: new JsonExportLocalizer(root));

            var result = await controller.TranscriptTxt(rec.Id);

            var body = Encoding.UTF8.GetString(Assert.IsType<FileContentResult>(result).FileContents);
            Assert.Contains("Resumen", body);        // localized heading
            Assert.Contains("Transcripción", body);
            Assert.DoesNotContain("\nSummary\n", body); // the English heading is gone
        }
        finally { Directory.Delete(root, true); }
    }

    // ---- Re-identify ----

    [Fact]
    public async Task Reidentify_OnOwnedRecording_ReturnsNoContent()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var rec = await SeedTranscribedRecording(db, userId);
        var controller = Build(db, userId, new FakeJobQueue());

        Assert.IsType<NoContentResult>(await controller.Reidentify(rec.Id));
    }

    [Fact]
    public async Task Reidentify_OnAnotherUsersRecording_ReturnsNotFound()
    {
        using var db = TestDb.Create();
        var rec = await SeedTranscribedRecording(db, Guid.NewGuid());
        var controller = Build(db, userId: Guid.NewGuid(), new FakeJobQueue());

        Assert.IsType<NotFoundResult>(await controller.Reidentify(rec.Id));
    }

    // ---- Email transcript ----

    [Fact]
    public async Task EmailTranscript_SendsToUsersAddress_WithSubjectAndBody()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        await SeedUser(db, userId);
        var rec = await SeedTranscribedRecording(db, userId, name: "Team Sync");
        var email = new FakeEmailSender { Sent = true };
        var controller = Build(db, userId, new FakeJobQueue(), email: email);

        var result = await controller.EmailTranscript(rec.Id);

        Assert.IsType<OkResult>(result);
        var msg = Assert.Single(email.Messages);
        Assert.Equal($"{userId}@x.test", msg.To);
        Assert.Equal("Transcript for Team Sync", msg.Subject);
        Assert.Contains("Alice", msg.Body);            // speaker display name
        Assert.Contains("Sent from Diariz", msg.Body);
    }

    [Fact]
    public async Task EmailTranscript_WhenEmailUnconfigured_ReturnsBadRequest()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        await SeedUser(db, userId);
        var rec = await SeedTranscribedRecording(db, userId, name: "X");
        var controller = Build(db, userId, new FakeJobQueue(), email: new FakeEmailSender { Sent = false });

        Assert.IsType<BadRequestObjectResult>(await controller.EmailTranscript(rec.Id));
    }

    [Fact]
    public async Task EmailTranscript_OnAnotherUsersRecording_ReturnsNotFound()
    {
        using var db = TestDb.Create();
        var rec = await SeedTranscribedRecording(db, Guid.NewGuid(), name: "X");
        var controller = Build(db, userId: Guid.NewGuid(), new FakeJobQueue());

        Assert.IsType<NotFoundResult>(await controller.EmailTranscript(rec.Id));
    }

    // ---- Summarize ----

    [Fact]
    public async Task Summarize_SetsStatusSummarizing_AndEnqueuesJob()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var queue = new FakeJobQueue();
        var rec = await SeedRecording(db, userId, versions: 1);
        var tr = await db.Transcriptions.SingleAsync(t => t.RecordingId == rec.Id);
        var controller = Build(db, userId, queue);

        var result = await controller.Summarize(rec.Id);

        Assert.IsType<AcceptedResult>(result);
        var reloaded = await db.Recordings.FindAsync(rec.Id);
        Assert.Equal(RecordingStatus.Summarizing, reloaded!.Status);
        var job = Assert.Single(queue.SummarizationEnqueued);
        Assert.Equal(rec.Id, job.RecordingId);
        Assert.Equal(tr.Id, job.TranscriptionId);
    }

    [Fact]
    public async Task Summarize_WhenAlreadySummarizing_DoesNotDoubleEnqueue()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var queue = new FakeJobQueue();
        var rec = await SeedRecording(db, userId, versions: 1);
        rec.Status = RecordingStatus.Summarizing;
        await db.SaveChangesAsync();
        var controller = Build(db, userId, queue);

        var result = await controller.Summarize(rec.Id);

        Assert.IsType<AcceptedResult>(result);
        Assert.Empty(queue.SummarizationEnqueued);
    }

    [Fact]
    public async Task Summarize_WhenNotConfigured_ReturnsBadRequest_AndDoesNotEnqueue()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var queue = new FakeJobQueue();
        var rec = await SeedRecording(db, userId, versions: 1);
        var controller = Build(db, userId, queue, summarizationEnabled: false);

        var result = await controller.Summarize(rec.Id);

        Assert.IsType<BadRequestObjectResult>(result);
        Assert.Empty(queue.SummarizationEnqueued);
        var reloaded = await db.Recordings.FindAsync(rec.Id);
        Assert.NotEqual(RecordingStatus.Summarizing, reloaded!.Status);
    }

    [Fact]
    public async Task Summarize_AllowedWhenAPlatformModelExists_EvenIfServerEmpty()
    {
        // The platform-model path has to stand on its own: a deployment that configures models in the admin
        // page and never sets Summarization__ApiBase must still be able to summarise. Until 0.221.0 the
        // equivalent test configured a per-user endpoint, which no longer exists.
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var queue = new FakeJobQueue();
        var rec = await SeedRecording(db, userId, versions: 1);
        var model = new LlmModel
        {
            Id = Guid.NewGuid(), Name = "platform-model", ApiBase = "https://mine/v1", ContextLength = 8192,
            CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
        };
        db.LlmModels.Add(model);
        db.PlatformSettings.Add(new PlatformSettings
        {
            Id = PlatformSettings.SingletonId, DefaultLlmModelId = model.Id,
        });
        await db.SaveChangesAsync();
        var controller = Build(db, userId, queue, summarizationEnabled: false); // server ApiBase empty

        var result = await controller.Summarize(rec.Id);

        Assert.IsType<AcceptedResult>(result);
        Assert.Single(queue.SummarizationEnqueued);
    }

    [Fact]
    public async Task Summarize_NoTranscription_ReturnsNotFound()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var rec = await SeedRecording(db, userId); // no transcription versions
        var controller = Build(db, userId, new FakeJobQueue());

        Assert.IsType<NotFoundResult>(await controller.Summarize(rec.Id));
    }

    [Fact]
    public async Task Summarize_OnAnotherUsersRecording_ReturnsNotFound()
    {
        using var db = TestDb.Create();
        var rec = await SeedRecording(db, Guid.NewGuid(), versions: 1);
        var controller = Build(db, userId: Guid.NewGuid(), new FakeJobQueue());

        Assert.IsType<NotFoundResult>(await controller.Summarize(rec.Id));
    }

    // ---- Process existing transcription with selected AI operations (process-ai) ----

    private static ProcessExistingAiRequest Ai(
        bool summary = false, bool minutes = false, bool actions = false, bool tags = false,
        bool embeddings = false, bool overwrite = false) =>
        new(summary, minutes, actions, tags, embeddings, overwrite);

    private static async Task AddSummary(DiarizDbContext db, Guid recId, bool userEdited)
    {
        var tr = await db.Transcriptions.FirstAsync(t => t.RecordingId == recId);
        db.Summaries.Add(new Summary
        {
            Id = Guid.NewGuid(), TranscriptionId = tr.Id, Model = userEdited ? "user" : "m", Text = "s",
            IsUserEdited = userEdited,
        });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task ProcessAi_WithNothingSelected_ReturnsBadRequest()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var rec = await SeedTranscribedRecording(db, userId);

        Assert.IsType<BadRequestObjectResult>(
            await Build(db, userId, new FakeJobQueue()).ProcessExistingAi(rec.Id, Ai()));
    }

    [Fact]
    public async Task ProcessAi_OnAnotherUsersRecording_ReturnsNotFound_AndQueuesNothing()
    {
        using var db = TestDb.Create();
        var rec = await SeedTranscribedRecording(db, Guid.NewGuid());
        var queue = new FakeJobQueue();

        var result = await Build(db, Guid.NewGuid(), queue).ProcessExistingAi(rec.Id, Ai(tags: true));

        Assert.IsType<NotFoundResult>(result);
        Assert.Empty(queue.TagsEnqueued);
    }

    [Fact]
    public async Task ProcessAi_WithoutSegments_ReturnsBadRequest()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var rec = await SeedRecording(db, userId, versions: 1); // a transcription with no segments

        Assert.IsType<BadRequestObjectResult>(
            await Build(db, userId, new FakeJobQueue()).ProcessExistingAi(rec.Id, Ai(tags: true)));
    }

    [Fact]
    public async Task ProcessAi_WhenTheLlmIsNotConfigured_ReturnsBadRequest_AndQueuesNothing()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var rec = await SeedTranscribedRecording(db, userId);
        var queue = new FakeJobQueue();

        var result = await Build(db, userId, queue, summarizationEnabled: false).ProcessExistingAi(rec.Id, Ai(tags: true));

        Assert.IsType<BadRequestObjectResult>(result);
        Assert.Empty(queue.TagsEnqueued);
    }

    [Fact]
    public async Task ProcessAi_QueuesOnlyWhatWasAskedFor_AndLeavesTheStatusAlone()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var rec = await SeedTranscribedRecording(db, userId);
        var tr = await db.Transcriptions.SingleAsync(t => t.RecordingId == rec.Id);
        var queue = new FakeJobQueue();

        var result = await Build(db, userId, queue).ProcessExistingAi(rec.Id, Ai(tags: true, embeddings: true));

        Assert.IsType<AcceptedResult>(result);
        Assert.Equal(tr.Id, Assert.Single(queue.TagsEnqueued).TranscriptionId);
        Assert.Equal(tr.Id, Assert.Single(queue.EmbeddingEnqueued).TranscriptionId);
        Assert.Empty(queue.SummarizationEnqueued);
        Assert.Empty(queue.ActionsEnqueued);
        Assert.Empty(queue.MeetingMinutesEnqueued);
        Assert.Equal(RecordingStatus.Transcribed, (await db.Recordings.FindAsync(rec.Id))!.Status);
    }

    [Fact]
    public async Task ProcessAi_ActionsAlone_ForcesExtraction_WithoutChainingMinutes()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var rec = await SeedTranscribedRecording(db, userId);
        var queue = new FakeJobQueue();

        await Build(db, userId, queue).ProcessExistingAi(rec.Id, Ai(actions: true));

        var job = Assert.Single(queue.ActionsEnqueued);
        Assert.True(job.Force);
        Assert.False(job.RunMinutesAfterActions);
        Assert.Empty(queue.MeetingMinutesEnqueued);
    }

    [Fact]
    public async Task ProcessAi_ActionsAndMinutes_ChainsTheMinutesBehindTheActions_RatherThanQueueingThemTwice()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var rec = await SeedTranscribedRecording(db, userId);
        var queue = new FakeJobQueue();

        await Build(db, userId, queue).ProcessExistingAi(rec.Id, Ai(actions: true, minutes: true));

        Assert.True(Assert.Single(queue.ActionsEnqueued).RunMinutesAfterActions);
        Assert.Empty(queue.MeetingMinutesEnqueued); // ActionsProcessor queues them once the actions settle
    }

    [Fact]
    public async Task ProcessAi_Summary_MarksSummarizing_AndQueuesTheJob()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var rec = await SeedTranscribedRecording(db, userId);
        var queue = new FakeJobQueue();

        var result = await Build(db, userId, queue).ProcessExistingAi(rec.Id, Ai(summary: true));

        Assert.IsType<AcceptedResult>(result);
        Assert.Single(queue.SummarizationEnqueued);
        Assert.Equal(RecordingStatus.Summarizing, (await db.Recordings.FindAsync(rec.Id))!.Status);
    }

    [Fact]
    public async Task ProcessAi_Summary_WhileOneIsAlreadyRunning_ReturnsConflict_AndQueuesNothing()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var rec = await SeedTranscribedRecording(db, userId);
        rec.Status = RecordingStatus.Summarizing;
        await db.SaveChangesAsync();
        var queue = new FakeJobQueue();

        var result = await Build(db, userId, queue).ProcessExistingAi(rec.Id, Ai(summary: true, tags: true));

        Assert.IsType<ConflictObjectResult>(result);
        Assert.Empty(queue.SummarizationEnqueued);
        Assert.Empty(queue.TagsEnqueued);
    }

    [Fact]
    public async Task ProcessAi_HandEditedSummary_WithoutConsent_ReturnsConflict_AndKeepsItProtected()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var rec = await SeedTranscribedRecording(db, userId);
        await AddSummary(db, rec.Id, userEdited: true);
        var queue = new FakeJobQueue();

        var result = await Build(db, userId, queue).ProcessExistingAi(rec.Id, Ai(summary: true));

        Assert.IsType<ConflictObjectResult>(result);
        Assert.Empty(queue.SummarizationEnqueued);
        Assert.True((await db.Summaries.SingleAsync()).IsUserEdited);
    }

    [Fact]
    public async Task ProcessAi_HandEditedSummaryAndMinutes_WithConsent_ClearTheProtection_AndQueue()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var rec = await SeedTranscribedRecording(db, userId);
        await AddSummary(db, rec.Id, userEdited: true);
        await AddMinutes(db, rec.Id, "mine", userEdited: true);
        var queue = new FakeJobQueue();

        var result = await Build(db, userId, queue)
            .ProcessExistingAi(rec.Id, Ai(summary: true, minutes: true, overwrite: true));

        Assert.IsType<AcceptedResult>(result);
        Assert.Single(queue.SummarizationEnqueued);
        Assert.Single(queue.MeetingMinutesEnqueued);
        Assert.False((await db.Summaries.SingleAsync()).IsUserEdited);
        Assert.False((await db.MeetingMinutes.SingleAsync()).IsUserEdited);
    }

    // Summarizing is a one-way door: only the summariser clears it, and POST /summarize no-ops while it is set.
    // If the job never reaches the queue, the status and the cleared protection must both be put back, or the
    // recording is stuck and the user's hand-edited text is left unprotected for the next automatic run.
    [Fact]
    public async Task ProcessAi_WhenTheSummaryCannotBeQueued_RollsBackTheStatusAndTheProtection()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var rec = await SeedTranscribedRecording(db, userId);
        await AddSummary(db, rec.Id, userEdited: true);
        var queue = new FakeJobQueue { ThrowOnSummarizationEnqueue = new InvalidOperationException("redis down") };

        var result = await Build(db, userId, queue).ProcessExistingAi(rec.Id, Ai(summary: true, overwrite: true));

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, Assert.IsAssignableFrom<ObjectResult>(result).StatusCode);
        Assert.Equal(RecordingStatus.Transcribed, (await db.Recordings.FindAsync(rec.Id))!.Status);
        Assert.True((await db.Summaries.SingleAsync()).IsUserEdited);
    }

    [Fact]
    public async Task ProcessAi_WhenTheMinutesCannotBeQueued_RestoresTheirProtection_AndThatOfTheSummaryBehindThem()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var rec = await SeedTranscribedRecording(db, userId);
        await AddSummary(db, rec.Id, userEdited: true);
        await AddMinutes(db, rec.Id, "mine", userEdited: true);
        var queue = new FakeJobQueue { ThrowOnMeetingMinutesEnqueue = new InvalidOperationException("redis down") };

        var result = await Build(db, userId, queue)
            .ProcessExistingAi(rec.Id, Ai(summary: true, minutes: true, overwrite: true));

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, Assert.IsAssignableFrom<ObjectResult>(result).StatusCode);
        Assert.Empty(queue.SummarizationEnqueued); // queued last, so never reached
        Assert.Equal(RecordingStatus.Transcribed, (await db.Recordings.FindAsync(rec.Id))!.Status);
        Assert.True((await db.Summaries.SingleAsync()).IsUserEdited);
        Assert.True((await db.MeetingMinutes.SingleAsync()).IsUserEdited);
    }

    // ---- Rename recording ----

    [Fact]
    public async Task Rename_SetsName_OnOwnedRecording()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var rec = await SeedRecording(db, userId, versions: 1);
        var controller = Build(db, userId, new FakeJobQueue());

        var result = await controller.Rename(rec.Id, new RenameRecordingRequest("Weekly Standup"));

        Assert.IsType<NoContentResult>(result);
        var reloaded = await db.Recordings.FindAsync(rec.Id);
        Assert.Equal("Weekly Standup", reloaded!.Name);
    }

    [Fact]
    public async Task Rename_BlankName_ClearsToNull()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var rec = await SeedRecording(db, userId, versions: 1);
        rec.Name = "Old name";
        await db.SaveChangesAsync();
        var controller = Build(db, userId, new FakeJobQueue());

        await controller.Rename(rec.Id, new RenameRecordingRequest("   "));

        var reloaded = await db.Recordings.FindAsync(rec.Id);
        Assert.Null(reloaded!.Name);
    }

    [Fact]
    public async Task Rename_OnAnotherUsersRecording_ReturnsNotFound()
    {
        using var db = TestDb.Create();
        var rec = await SeedRecording(db, Guid.NewGuid(), versions: 1);
        var controller = Build(db, userId: Guid.NewGuid(), new FakeJobQueue());

        var result = await controller.Rename(rec.Id, new RenameRecordingRequest("X"));

        Assert.IsType<NotFoundResult>(result);
    }

    // ---- Delete recording ----

    [Fact]
    public async Task Delete_RemovesRecording_AndBlob()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var storage = new FakeAudioStorage();
        var rec = await SeedRecording(db, userId, versions: 1);
        storage.Objects[rec.BlobKey] = Encoding.UTF8.GetBytes("audio");
        var controller = Build(db, userId, new FakeJobQueue(), storage);

        var result = await controller.Delete(rec.Id);

        Assert.IsType<NoContentResult>(result);
        Assert.Null(await db.Recordings.FindAsync(rec.Id));
        Assert.False(storage.Objects.ContainsKey(rec.BlobKey));
    }

    /// <summary>Deleting a recording takes its speakers, and with them any voice samples they contributed to
    /// someone's voiceprint. Nothing used to recompute afterwards, so a person kept a SampleCount for samples
    /// that no longer existed - and a centroid built from audio that no longer existed.
    ///
    /// This asserts the controller *invokes* the recompute: the person is seeded deliberately out of step
    /// (SampleCount 5 against one real sample), so only a recompute can bring it back to the truth. The
    /// cascade itself is not enforced by the in-memory provider, so the end-to-end version of this lives in
    /// RecordingDeletionVoiceprintTests in the integration project.</summary>
    [Fact]
    public async Task Delete_RecomputesTheVoiceprintOfEveryPersonItContributedTo()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var rec = await SeedRecording(db, userId, versions: 1);

        var person = new Person { Id = Guid.NewGuid(), Name = "Enrolled", SampleCount = 5 };
        db.People.Add(person);
        var speaker = new Speaker
        {
            Id = Guid.NewGuid(), RecordingId = rec.Id, Label = "SPEAKER_00",
            DisplayName = "Enrolled", PersonId = person.Id,
        };
        db.Speakers.Add(speaker);
        db.VoiceSamples.Add(new VoiceSample
        {
            Id = Guid.NewGuid(), PersonId = person.Id, SpeakerId = speaker.Id, RecordingId = rec.Id,
        });
        await db.SaveChangesAsync();

        var result = await controllerFor(db, userId).Delete(rec.Id);

        Assert.IsType<NoContentResult>(result);
        var reloaded = await db.People.SingleAsync(p => p.Id == person.Id);
        Assert.NotEqual(5, reloaded.SampleCount);
        Assert.Equal(await db.VoiceSamples.CountAsync(v => v.PersonId == person.Id), reloaded.SampleCount);

        RecordingsController controllerFor(DiarizDbContext ctx, Guid uid) =>
            Build(ctx, uid, new FakeJobQueue());
    }

    [Fact]
    public async Task Delete_OnAnotherUsersRecording_ReturnsNotFound_AndKeepsBlob()
    {
        using var db = TestDb.Create();
        var storage = new FakeAudioStorage();
        var rec = await SeedRecording(db, Guid.NewGuid(), versions: 1);
        storage.Objects[rec.BlobKey] = Encoding.UTF8.GetBytes("audio");
        var controller = Build(db, userId: Guid.NewGuid(), new FakeJobQueue(), storage);

        var result = await controller.Delete(rec.Id);

        Assert.IsType<NotFoundResult>(result);
        Assert.NotNull(await db.Recordings.FindAsync(rec.Id));
        Assert.True(storage.Objects.ContainsKey(rec.BlobKey));
    }

    [Fact]
    public async Task Delete_AlsoFreesFileAttachmentBlobs_LeavingUrlAttachments()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var storage = new FakeAudioStorage();
        var rec = await SeedRecording(db, userId, versions: 1);
        storage.Objects[rec.BlobKey] = Encoding.UTF8.GetBytes("audio");
        var f1 = $"{userId}/attachments/{Guid.NewGuid()}.pdf";
        var f2 = $"{userId}/attachments/{Guid.NewGuid()}.docx";
        db.Attachments.AddRange(
            new Attachment { Id = Guid.NewGuid(), RecordingId = rec.Id, Kind = AttachmentKind.File, Name = "a.pdf", BlobKey = f1, Ordinal = 0 },
            new Attachment { Id = Guid.NewGuid(), RecordingId = rec.Id, Kind = AttachmentKind.File, Name = "b.docx", BlobKey = f2, Ordinal = 1 },
            new Attachment { Id = Guid.NewGuid(), RecordingId = rec.Id, Kind = AttachmentKind.Url, Name = "link", Url = "https://x.test", Ordinal = 2 });
        storage.Objects[f1] = Encoding.UTF8.GetBytes("pdf");
        storage.Objects[f2] = Encoding.UTF8.GetBytes("doc");
        await db.SaveChangesAsync();
        var controller = Build(db, userId, new FakeJobQueue(), storage);

        var result = await controller.Delete(rec.Id);

        Assert.IsType<NoContentResult>(result);
        Assert.Null(await db.Recordings.FindAsync(rec.Id));
        Assert.False(storage.Objects.ContainsKey(rec.BlobKey)); // audio freed
        Assert.False(storage.Objects.ContainsKey(f1));          // file-attachment blobs freed (no leak)
        Assert.False(storage.Objects.ContainsKey(f2));
    }

    [Fact]
    public async Task Delete_RemovesScreenshotBlobsToo()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var storage = new FakeAudioStorage();
        var rec = await SeedRecording(db, userId, versions: 1);
        storage.Objects[rec.BlobKey] = Encoding.UTF8.GetBytes("audio");
        db.MeetingScreenshots.Add(new MeetingScreenshot
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            RecordingId = rec.Id,
            CapturedAtMs = 0,
            BlobKey = "shot.png",
            ThumbBlobKey = "shot.thumb.jpg",
            SizeBytes = 10,
        });
        storage.Objects["shot.png"] = [];
        storage.Objects["shot.thumb.jpg"] = [];
        await db.SaveChangesAsync();
        var controller = Build(db, userId, new FakeJobQueue(), storage);

        var result = await controller.Delete(rec.Id);

        Assert.IsType<NoContentResult>(result);
        Assert.False(storage.Objects.ContainsKey("shot.png"));
        Assert.False(storage.Objects.ContainsKey("shot.thumb.jpg"));
        Assert.Empty(storage.Objects); // nothing left orphaned - audio and both screenshot blobs gone
    }

    // ---- Transcript download ----


    // ---- Word timings: hasWords on the transcript, and the per-segment words endpoint ----

    /// <summary>Give a seeded recording's first segment word timings, leaving the second without.</summary>
    private static async Task<(Guid firstSegmentId, Guid secondSegmentId)> AddWordsToFirstSegment(
        DiarizDbContext db, Recording rec)
    {
        var segs = await db.Segments.Include(s => s.Transcription)
            .Where(s => s.Transcription!.RecordingId == rec.Id)
            .OrderBy(s => s.Ordinal).ToListAsync();
        segs[0].WordsJson = SegmentWords.Serialize(
            [new SegmentWord("Hel", 0, 400), new SegmentWord("lo", 500, 1000)]);
        await db.SaveChangesAsync();
        return (segs[0].Id, segs[1].Id);
    }

    /// <summary>The transcript says which segments can be split, without carrying the words themselves -
    /// roughly 10k per recording would dominate a payload that also feeds exports, MCP and the n8n node.</summary>
    [Fact]
    public async Task Get_ReportsHasWordsPerSegment()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var rec = await SeedTranscribedRecording(db, userId);
        await AddWordsToFirstSegment(db, rec);
        var controller = Build(db, userId, new FakeJobQueue());

        var dto = (await controller.Get(rec.Id)).Value!;

        var segs = dto.Current!.Segments;
        Assert.True(segs[0].HasWords);
        Assert.False(segs[1].HasWords);
    }

    [Fact]
    public async Task Words_ReturnsTheSegmentsWords()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var rec = await SeedTranscribedRecording(db, userId);
        var (withWords, _) = await AddWordsToFirstSegment(db, rec);
        var controller = Build(db, userId, new FakeJobQueue());

        var result = Assert.IsType<OkObjectResult>(await controller.Words(rec.Id, withWords));

        var words = Assert.IsAssignableFrom<IReadOnlyList<SegmentWord>>(result.Value);
        Assert.Equal([new SegmentWord("Hel", 0, 400), new SegmentWord("lo", 500, 1000)], words);
    }

    [Fact]
    public async Task Words_ForASegmentWithNone_IsEmptyRatherThanAnError()
    {
        // Every recording transcribed before word timings existed is in this state. The editor asks first
        // and disables itself; a 404 here would be indistinguishable from a bad segment id.
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var rec = await SeedTranscribedRecording(db, userId);
        var (_, withoutWords) = await AddWordsToFirstSegment(db, rec);
        var controller = Build(db, userId, new FakeJobQueue());

        var result = Assert.IsType<OkObjectResult>(await controller.Words(rec.Id, withoutWords));

        Assert.Empty(Assert.IsAssignableFrom<IReadOnlyList<SegmentWord>>(result.Value));
    }

    [Fact]
    public async Task Words_ForAnotherUsersRecording_IsNotFound()
    {
        // Ownership on every recording endpoint, and a 404 rather than a 403 so it does not confirm that
        // the id exists.
        using var db = TestDb.Create();
        var rec = await SeedTranscribedRecording(db, Guid.NewGuid());
        var (withWords, _) = await AddWordsToFirstSegment(db, rec);
        var controller = Build(db, Guid.NewGuid(), new FakeJobQueue());

        Assert.IsType<NotFoundResult>(await controller.Words(rec.Id, withWords));
    }

    [Fact]
    public async Task Words_ForASegmentOfADifferentRecording_IsNotFound()
    {
        // The segment id is not scoped by the route on its own; without this check a caller could read
        // any segment's words by pairing it with a recording they do own.
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var mine = await SeedTranscribedRecording(db, userId);
        var theirs = await SeedTranscribedRecording(db, userId);
        var (theirSegment, _) = await AddWordsToFirstSegment(db, theirs);
        var controller = Build(db, userId, new FakeJobQueue());

        Assert.IsType<NotFoundResult>(await controller.Words(mine.Id, theirSegment));
    }


    // ---- Splitting a segment at a word boundary ----

    /// <summary>A recording whose middle segment is splittable, so the renumbering of the segment after it
    /// is exercised too. Segments: "One"(0), "Hello world again"(1, with words), "Three"(2).</summary>
    private static async Task<(Recording rec, Guid splittableId)> SeedSplittableRecording(
        DiarizDbContext db, Guid userId, string? revised = null, bool withWords = true)
    {
        var rec = await SeedRecording(db, userId, versions: 1);
        var tr = await db.Transcriptions.SingleAsync(t => t.RecordingId == rec.Id);
        var middle = new Segment
        {
            Id = Guid.NewGuid(), TranscriptionId = tr.Id, SpeakerLabel = "SPEAKER_00",
            StartMs = 900, EndMs = 2600, Original = "Hello world again", Revised = revised, Ordinal = 1,
            WordsJson = withWords
                ? SegmentWords.Serialize([
                    new SegmentWord("Hello", 1000, 1400),
                    new SegmentWord("world", 1500, 1900),
                    new SegmentWord("again", 2100, 2500)])
                : null,
        };
        db.Segments.AddRange(
            new Segment { Id = Guid.NewGuid(), TranscriptionId = tr.Id, SpeakerLabel = "SPEAKER_00", StartMs = 0, EndMs = 800, Original = "One", Ordinal = 0 },
            middle,
            new Segment { Id = Guid.NewGuid(), TranscriptionId = tr.Id, SpeakerLabel = "SPEAKER_00", StartMs = 2700, EndMs = 3500, Original = "Three", Ordinal = 2 });
        db.Speakers.Add(new Speaker { Id = Guid.NewGuid(), RecordingId = rec.Id, Label = "SPEAKER_00", DisplayName = "Alice" });
        await db.SaveChangesAsync();
        return (rec, middle.Id);
    }

    [Fact]
    public async Task SplitSegment_ReplacesTheSegmentWithTwoAndRenumbers()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var (rec, splittableId) = await SeedSplittableRecording(db, userId);
        var controller = Build(db, userId, new FakeJobQueue());

        Assert.IsType<NoContentResult>(
            await controller.SplitSegment(rec.Id, splittableId, new SplitSegmentRequest(WordIndex: 2)));

        var segs = await db.Segments.Include(s => s.Transcription)
            .Where(s => s.Transcription!.RecordingId == rec.Id).OrderBy(s => s.Ordinal).ToListAsync();
        Assert.Equal(4, segs.Count);
        Assert.Equal([0, 1, 2, 3], segs.Select(s => s.Ordinal));
        // The halves land where the original was, and the segment after it shifts along - not to the end.
        Assert.Equal(["One", "Hello world", "again", "Three"], segs.Select(s => s.Original));
    }

    [Fact]
    public async Task SplitSegment_GivesBothHalvesTheSameSpeakerAndTheirOwnWords()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var (rec, splittableId) = await SeedSplittableRecording(db, userId);
        var controller = Build(db, userId, new FakeJobQueue());

        await controller.SplitSegment(rec.Id, splittableId, new SplitSegmentRequest(2));

        var segs = await db.Segments.Include(s => s.Transcription)
            .Where(s => s.Transcription!.RecordingId == rec.Id).OrderBy(s => s.Ordinal).ToListAsync();
        Assert.Equal("SPEAKER_00", segs[1].SpeakerLabel);
        Assert.Equal("SPEAKER_00", segs[2].SpeakerLabel);
        Assert.Equal(2, SegmentWords.Parse(segs[1].WordsJson).Count);
        Assert.Single(SegmentWords.Parse(segs[2].WordsJson));
    }

    [Fact]
    public async Task SplitSegment_LeavesTheInterWordGapInNeitherHalf()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var (rec, splittableId) = await SeedSplittableRecording(db, userId);
        var controller = Build(db, userId, new FakeJobQueue());

        await controller.SplitSegment(rec.Id, splittableId, new SplitSegmentRequest(2));

        var segs = await db.Segments.Include(s => s.Transcription)
            .Where(s => s.Transcription!.RecordingId == rec.Id).OrderBy(s => s.Ordinal).ToListAsync();
        Assert.Equal(900, segs[1].StartMs);   // the original row's start, unchanged
        Assert.Equal(1900, segs[1].EndMs);    // end of "world"
        Assert.Equal(2100, segs[2].StartMs);  // start of "again"
        Assert.Equal(2600, segs[2].EndMs);    // the original row's end, unchanged
    }

    [Fact]
    public async Task SplitSegment_WithoutWords_IsConflict()
    {
        // Every recording transcribed before word timings were kept. Estimating a cut point instead would
        // slice the wrong audio, which is what a split exists to avoid.
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var (rec, splittableId) = await SeedSplittableRecording(db, userId, withWords: false);
        var controller = Build(db, userId, new FakeJobQueue());

        Assert.IsType<ConflictObjectResult>(
            await controller.SplitSegment(rec.Id, splittableId, new SplitSegmentRequest(1)));
        Assert.Equal(3, await db.Segments.CountAsync());
    }

    [Fact]
    public async Task SplitSegment_OfARevisedSegment_WithoutDiscardFlag_IsConflictAndChangesNothing()
    {
        // The API must not throw away a correction on an unconfirmed call. The web asks first and then
        // sends the flag; a client that forgets gets a refusal, not silent data loss.
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var (rec, splittableId) = await SeedSplittableRecording(db, userId, revised: "my correction");
        var controller = Build(db, userId, new FakeJobQueue());

        Assert.IsType<ConflictObjectResult>(
            await controller.SplitSegment(rec.Id, splittableId, new SplitSegmentRequest(2)));
        Assert.Equal("my correction", (await db.Segments.SingleAsync(s => s.Id == splittableId)).Revised);
    }

    [Fact]
    public async Task SplitSegment_OfARevisedSegment_WithDiscardFlag_DropsTheRevisionFromBothHalves()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var (rec, splittableId) = await SeedSplittableRecording(db, userId, revised: "my correction");
        var controller = Build(db, userId, new FakeJobQueue());

        Assert.IsType<NoContentResult>(await controller.SplitSegment(
            rec.Id, splittableId, new SplitSegmentRequest(2, DiscardRevision: true)));

        var segs = await db.Segments.Include(s => s.Transcription)
            .Where(s => s.Transcription!.RecordingId == rec.Id).OrderBy(s => s.Ordinal).ToListAsync();
        Assert.Equal(4, segs.Count);
        Assert.All(segs, s => Assert.Null(s.Revised));
        // Both halves take their text from the model's Original, which is what the words describe.
        Assert.Equal("Hello world", segs[1].Original);
        Assert.Equal("again", segs[2].Original);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public async Task SplitSegment_AtAnIndexThatWouldLeaveAHalfEmpty_IsConflict(int wordIndex)
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var (rec, splittableId) = await SeedSplittableRecording(db, userId);
        var controller = Build(db, userId, new FakeJobQueue());

        Assert.IsType<ConflictObjectResult>(
            await controller.SplitSegment(rec.Id, splittableId, new SplitSegmentRequest(wordIndex)));
        Assert.Equal(3, await db.Segments.CountAsync());
    }

    [Fact]
    public async Task SplitSegment_ForAnotherUsersRecording_IsNotFound()
    {
        using var db = TestDb.Create();
        var (rec, splittableId) = await SeedSplittableRecording(db, Guid.NewGuid());
        var controller = Build(db, Guid.NewGuid(), new FakeJobQueue());

        Assert.IsType<NotFoundResult>(
            await controller.SplitSegment(rec.Id, splittableId, new SplitSegmentRequest(2)));
        Assert.Equal(3, await db.Segments.CountAsync());
    }


    // ---- Moving one segment to a different speaker ----

    /// <summary>Two speakers, two segments each, so a reassignment can be checked without also emptying a
    /// label. Returns the id of SPEAKER_00's first segment.</summary>
    private static async Task<(Recording rec, Guid segmentId)> SeedTwoSpeakers(DiarizDbContext db, Guid userId)
    {
        var rec = await SeedRecording(db, userId, versions: 1);
        var tr = await db.Transcriptions.SingleAsync(t => t.RecordingId == rec.Id);
        var first = new Segment { Id = Guid.NewGuid(), TranscriptionId = tr.Id, SpeakerLabel = "SPEAKER_00", StartMs = 0, EndMs = 1000, Original = "A", Ordinal = 0 };
        db.Segments.AddRange(
            first,
            new Segment { Id = Guid.NewGuid(), TranscriptionId = tr.Id, SpeakerLabel = "SPEAKER_00", StartMs = 1000, EndMs = 2000, Original = "B", Ordinal = 1 },
            new Segment { Id = Guid.NewGuid(), TranscriptionId = tr.Id, SpeakerLabel = "SPEAKER_01", StartMs = 2000, EndMs = 3000, Original = "C", Ordinal = 2 });
        db.Speakers.AddRange(
            new Speaker { Id = Guid.NewGuid(), RecordingId = rec.Id, Label = "SPEAKER_00", DisplayName = "Alice" },
            new Speaker { Id = Guid.NewGuid(), RecordingId = rec.Id, Label = "SPEAKER_01", DisplayName = "Bob" });
        await db.SaveChangesAsync();
        return (rec, first.Id);
    }

    [Fact]
    public async Task AssignSegmentSpeaker_MovesOneSegmentToAnExistingLabel()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var (rec, segmentId) = await SeedTwoSpeakers(db, userId);
        var controller = Build(db, userId, new FakeJobQueue());

        var result = Assert.IsType<OkObjectResult>(await controller.AssignSegmentSpeaker(
            rec.Id, segmentId, new AssignSegmentSpeakerRequest("SPEAKER_01")));

        Assert.Equal("SPEAKER_01", Assert.IsType<SegmentSpeakerDto>(result.Value).Label);
        Assert.Equal("SPEAKER_01", (await db.Segments.SingleAsync(s => s.Id == segmentId)).SpeakerLabel);
    }

    [Fact]
    public async Task AssignSegmentSpeaker_MarksBothLabelsStale()
    {
        // The audio behind each embedding changed: one speaker lost a segment, the other gained one.
        // Marking only the receiver would leave the donor's voiceprint quietly describing audio that is
        // no longer theirs.
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var (rec, segmentId) = await SeedTwoSpeakers(db, userId);
        var controller = Build(db, userId, new FakeJobQueue());

        await controller.AssignSegmentSpeaker(rec.Id, segmentId, new AssignSegmentSpeakerRequest("SPEAKER_01"));

        var speakers = await db.Speakers.Where(s => s.RecordingId == rec.Id).ToListAsync();
        Assert.Equal(2, speakers.Count);
        Assert.All(speakers, s => Assert.True(s.EmbeddingStale));
    }

    [Fact]
    public async Task AssignSegmentSpeaker_ToTheSpeakerItAlreadyHas_ChangesNothing()
    {
        // A no-op must not mark a voiceprint stale, or reassigning by mistake and undoing it would leave
        // both speakers permanently flagged.
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var (rec, segmentId) = await SeedTwoSpeakers(db, userId);
        var controller = Build(db, userId, new FakeJobQueue());

        Assert.IsType<OkObjectResult>(await controller.AssignSegmentSpeaker(
            rec.Id, segmentId, new AssignSegmentSpeakerRequest("SPEAKER_00")));

        Assert.All(await db.Speakers.Where(s => s.RecordingId == rec.Id).ToListAsync(),
            s => Assert.False(s.EmbeddingStale));
    }

    [Fact]
    public async Task AssignSegmentSpeaker_WithNullLabel_MintsTheNextFreeSpeaker()
    {
        // The interrupting voice often has no diarization slot of its own. The client asks; the API
        // allocates, so nothing writes into the worker's label namespace.
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var (rec, segmentId) = await SeedTwoSpeakers(db, userId);
        var controller = Build(db, userId, new FakeJobQueue());

        var result = Assert.IsType<OkObjectResult>(await controller.AssignSegmentSpeaker(
            rec.Id, segmentId, new AssignSegmentSpeakerRequest(null)));

        Assert.Equal("SPEAKER_02", Assert.IsType<SegmentSpeakerDto>(result.Value).Label);
        var minted = await db.Speakers.SingleAsync(s => s.RecordingId == rec.Id && s.Label == "SPEAKER_02");
        Assert.Equal("SPEAKER_02", minted.DisplayName);
        Assert.Null(minted.PersonId);
    }

    [Fact]
    public async Task AssignSegmentSpeaker_DropsASpeakerLeftWithNoSegments()
    {
        // Same rule DeleteSegment already applies: a label with nothing under it is not a speaker in this
        // recording, and leaving it puts an empty row in the Speakers panel.
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var rec = await SeedRecording(db, userId, versions: 1);
        var tr = await db.Transcriptions.SingleAsync(t => t.RecordingId == rec.Id);
        var only = new Segment { Id = Guid.NewGuid(), TranscriptionId = tr.Id, SpeakerLabel = "SPEAKER_00", StartMs = 0, EndMs = 1000, Original = "A", Ordinal = 0 };
        db.Segments.AddRange(only,
            new Segment { Id = Guid.NewGuid(), TranscriptionId = tr.Id, SpeakerLabel = "SPEAKER_01", StartMs = 1000, EndMs = 2000, Original = "B", Ordinal = 1 });
        db.Speakers.AddRange(
            new Speaker { Id = Guid.NewGuid(), RecordingId = rec.Id, Label = "SPEAKER_00", DisplayName = "Alice" },
            new Speaker { Id = Guid.NewGuid(), RecordingId = rec.Id, Label = "SPEAKER_01", DisplayName = "Bob" });
        await db.SaveChangesAsync();
        var controller = Build(db, userId, new FakeJobQueue());

        await controller.AssignSegmentSpeaker(rec.Id, only.Id, new AssignSegmentSpeakerRequest("SPEAKER_01"));

        Assert.DoesNotContain(await db.Speakers.Where(s => s.RecordingId == rec.Id).ToListAsync(),
            s => s.Label == "SPEAKER_00");
    }

    [Fact]
    public async Task AssignSegmentSpeaker_ToAnUnknownLabel_IsNotFound()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var (rec, segmentId) = await SeedTwoSpeakers(db, userId);
        var controller = Build(db, userId, new FakeJobQueue());

        Assert.IsType<NotFoundResult>(await controller.AssignSegmentSpeaker(
            rec.Id, segmentId, new AssignSegmentSpeakerRequest("SPEAKER_99")));
    }

    [Fact]
    public async Task AssignSegmentSpeaker_ForAnotherUsersRecording_IsNotFound()
    {
        using var db = TestDb.Create();
        var (rec, segmentId) = await SeedTwoSpeakers(db, Guid.NewGuid());
        var controller = Build(db, Guid.NewGuid(), new FakeJobQueue());

        Assert.IsType<NotFoundResult>(await controller.AssignSegmentSpeaker(
            rec.Id, segmentId, new AssignSegmentSpeakerRequest("SPEAKER_01")));
        Assert.Equal("SPEAKER_00", (await db.Segments.SingleAsync(s => s.Id == segmentId)).SpeakerLabel);
    }

    [Fact]
    public async Task Get_ReportsWhichSpeakersNeedRecomputing()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var (rec, segmentId) = await SeedTwoSpeakers(db, userId);
        var controller = Build(db, userId, new FakeJobQueue());
        await controller.AssignSegmentSpeaker(rec.Id, segmentId, new AssignSegmentSpeakerRequest("SPEAKER_01"));

        var dto = (await controller.Get(rec.Id)).Value!;

        Assert.All(dto.Speakers, s => Assert.True(s.EmbeddingStale));
    }

    private static async Task<Recording> SeedTranscribedRecording(
        DiarizDbContext db, Guid userId, string? name = null)
    {
        var rec = await SeedRecording(db, userId, versions: 1);
        rec.Name = name;
        var tr = await db.Transcriptions.SingleAsync(t => t.RecordingId == rec.Id);
        db.Segments.AddRange(
            new Segment { Id = Guid.NewGuid(), TranscriptionId = tr.Id, SpeakerLabel = "SPEAKER_00", StartMs = 0, EndMs = 1000, Original = "Hello", Ordinal = 0 },
            new Segment { Id = Guid.NewGuid(), TranscriptionId = tr.Id, SpeakerLabel = "SPEAKER_00", StartMs = 1000, EndMs = 2000, Original = "World", Ordinal = 1 });
        db.Speakers.Add(new Speaker { Id = Guid.NewGuid(), RecordingId = rec.Id, Label = "SPEAKER_00", DisplayName = "Alice" });
        await db.SaveChangesAsync();
        return rec;
    }

    private static async Task AddMinutes(DiarizDbContext db, Guid recId, string text, bool userEdited = false)
    {
        var tr = await db.Transcriptions.OrderByDescending(t => t.Version)
            .FirstAsync(t => t.RecordingId == recId);
        db.MeetingMinutes.Add(new MeetingMinutes
        {
            Id = Guid.NewGuid(), TranscriptionId = tr.Id, Model = userEdited ? "user" : "m", Text = text,
            IsUserEdited = userEdited,
        });
        await db.SaveChangesAsync();
    }

    // ---- Meeting minutes ----

    [Fact]
    public async Task GenerateMeetingMinutes_EnqueuesJob_WhenConfigured()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var queue = new FakeJobQueue();
        var rec = await SeedRecording(db, userId, versions: 1);
        var tr = await db.Transcriptions.SingleAsync(t => t.RecordingId == rec.Id);
        var controller = Build(db, userId, queue);

        var result = await controller.GenerateMeetingMinutes(rec.Id);

        Assert.IsType<AcceptedResult>(result);
        var job = Assert.Single(queue.MeetingMinutesEnqueued);
        Assert.Equal(rec.Id, job.RecordingId);
        Assert.Equal(tr.Id, job.TranscriptionId);
    }

    [Fact]
    public async Task GenerateMeetingMinutes_ClearsUserEditedFlag_SoTheForcedRecreateOverwrites()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var rec = await SeedRecording(db, userId, versions: 1);
        await AddMinutes(db, rec.Id, "hand edit", userEdited: true);
        var controller = Build(db, userId, new FakeJobQueue());

        await controller.GenerateMeetingMinutes(rec.Id);

        var minutes = await db.MeetingMinutes.SingleAsync();
        Assert.False(minutes.IsUserEdited); // cleared, so the queued job may overwrite it
    }

    [Fact]
    public async Task GenerateMeetingMinutes_WhenNotConfigured_ReturnsBadRequest_AndDoesNotEnqueue()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var queue = new FakeJobQueue();
        var rec = await SeedRecording(db, userId, versions: 1);
        var controller = Build(db, userId, queue, summarizationEnabled: false);

        Assert.IsType<BadRequestObjectResult>(await controller.GenerateMeetingMinutes(rec.Id));
        Assert.Empty(queue.MeetingMinutesEnqueued);
    }

    [Fact]
    public async Task UpdateMeetingMinutes_CreatesRow_MarksUserEdited()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var rec = await SeedRecording(db, userId, versions: 1);
        var controller = Build(db, userId, new FakeJobQueue());

        var result = await controller.UpdateMeetingMinutes(rec.Id, new UpdateMeetingMinutesRequest("# My minutes"));

        Assert.IsType<NoContentResult>(result);
        var minutes = await db.MeetingMinutes.SingleAsync();
        Assert.Equal("# My minutes", minutes.Text);
        Assert.True(minutes.IsUserEdited);
        Assert.Equal(MeetingMinutes.UserEditedModel, minutes.Model);
    }

    [Fact]
    public async Task EmailMeetingMinutes_SendsMinutesOnly_ToUser()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        await SeedUser(db, userId);
        var rec = await SeedTranscribedRecording(db, userId, name: "Team Sync");
        await AddMinutes(db, rec.Id, "# Team Sync\n\n## Overview\n\nWe met.");
        var email = new FakeEmailSender { Sent = true };
        var controller = Build(db, userId, new FakeJobQueue(), email: email);

        var result = await controller.EmailMeetingMinutes(rec.Id, new EmailMeetingMinutesRequest(false));

        Assert.IsType<OkResult>(result);
        var msg = Assert.Single(email.Messages);
        Assert.Equal($"{userId}@x.test", msg.To);
        Assert.Equal("Meeting minutes for Team Sync", msg.Subject);
        Assert.Contains("Overview", msg.Body);        // rendered from the Markdown
        Assert.DoesNotContain("Alice", msg.Body);     // NOT the transcript — minutes only
        Assert.Empty(email.LastAttachments);
    }

    [Fact]
    public async Task EmailMeetingMinutes_WhenNoMinutes_ReturnsBadRequest()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        await SeedUser(db, userId);
        var rec = await SeedTranscribedRecording(db, userId, name: "X");
        var controller = Build(db, userId, new FakeJobQueue(), email: new FakeEmailSender());

        Assert.IsType<BadRequestObjectResult>(
            await controller.EmailMeetingMinutes(rec.Id, new EmailMeetingMinutesRequest(false)));
    }

    [Fact]
    public async Task EmailMeetingMinutes_IncludeAttachments_AttachesRecordingFiles()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        await SeedUser(db, userId);
        var rec = await SeedTranscribedRecording(db, userId, name: "X");
        await AddMinutes(db, rec.Id, "# X");
        var storage = new FakeAudioStorage();
        storage.Objects[$"{userId}/attachments/doc.pdf"] = Encoding.UTF8.GetBytes("PDFBYTES");
        db.Attachments.Add(new Attachment
        {
            Id = Guid.NewGuid(), RecordingId = rec.Id, Kind = AttachmentKind.File, Name = "doc.pdf",
            BlobKey = $"{userId}/attachments/doc.pdf", ContentType = "application/pdf", SizeBytes = 8, Ordinal = 0,
        });
        await db.SaveChangesAsync();
        var email = new FakeEmailSender { Sent = true };
        var controller = Build(db, userId, new FakeJobQueue(), storage: storage, email: email);

        var result = await controller.EmailMeetingMinutes(rec.Id, new EmailMeetingMinutesRequest(true));

        Assert.IsType<OkResult>(result);
        var attachment = Assert.Single(email.LastAttachments);
        Assert.Equal("doc.pdf", attachment.FileName);
        Assert.Equal("application/pdf", attachment.ContentType);
        Assert.Equal("PDFBYTES", Encoding.UTF8.GetString(attachment.Content));
    }

    // ---- Calendar match ----

    private static async Task<Recording> SeedRecordingAt(
        DiarizDbContext db, Guid userId, DateTimeOffset createdAt, long durationMs,
        DateTimeOffset? startedAt = null, DateTimeOffset? endedAt = null)
    {
        Users.Ensure(db, userId);
        var rec = new Recording
        {
            Id = Guid.NewGuid(), UserId = userId, BlobKey = "k", CreatedAt = createdAt, DurationMs = durationMs,
            StartedAt = startedAt, EndedAt = endedAt,
        };
        db.Recordings.Add(rec);
        await db.SaveChangesAsync();
        await new RoomScope(db).PlaceInMainRoomAsync(rec.Id, userId, sectionId: null); // list is room-scoped now
        return rec;
    }

    private static void GrantCalendar(DiarizDbContext db, Guid userId) =>
        db.UserSettings.Add(new Domain.Entities.UserSettings { UserId = userId, GoogleCalendarGranted = true });

    [Fact]
    public async Task CalendarMatch_WhenCalendarNotGranted_ReturnsBadRequest()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        await SeedUser(db, userId);
        var rec = await SeedRecordingAt(db, userId, DateTimeOffset.Parse("2026-07-02T09:00:00Z"), 3_600_000);
        var cal = new FakeCalendarClient();
        var controller = Build(db, userId, new FakeJobQueue(), calendar: cal);

        Assert.IsType<BadRequestObjectResult>(await controller.CalendarMatch(rec.Id, default));
        Assert.Null(cal.TimeMin); // never reached the Calendar client
    }

    [Fact]
    public async Task CalendarMatch_ReturnsBestOverlappingEvent_AndPadsTheWindow()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        await SeedUser(db, userId);
        var rec = await SeedRecordingAt(db, userId, DateTimeOffset.Parse("2026-07-02T09:00:00Z"), 3_600_000); // 09:00–10:00
        GrantCalendar(db, userId);
        await db.SaveChangesAsync();
        var cal = new FakeCalendarClient
        {
            Events = new List<CalendarEvent>
            {
                new("early", "Earlier", DateTimeOffset.Parse("2026-07-02T08:00:00Z"), DateTimeOffset.Parse("2026-07-02T09:05:00Z"), null),
                new("main", "Planning", DateTimeOffset.Parse("2026-07-02T09:00:00Z"), DateTimeOffset.Parse("2026-07-02T10:00:00Z"), "https://cal/main"),
            },
        };
        var controller = Build(db, userId, new FakeJobQueue(), calendar: cal);

        var ok = Assert.IsType<OkObjectResult>(await controller.CalendarMatch(rec.Id, default));
        var json = System.Text.Json.JsonSerializer.Serialize(ok.Value);
        Assert.Contains("Planning", json);
        Assert.Contains("https://cal/main", json);
        // Window padded ±30 min around the recording span.
        Assert.Equal(DateTimeOffset.Parse("2026-07-02T08:30:00Z"), cal.TimeMin);
        Assert.Equal(DateTimeOffset.Parse("2026-07-02T10:30:00Z"), cal.TimeMax);
    }

    // The bug this whole field exists for: CreatedAt is when the *upload* landed, so a recorded meeting's span
    // was a full recording-length late and had zero overlap with its own event. PickBest requires overlap > 0,
    // and the ±30 min pad only widens the fetch - it is not applied to the span PickBest scores - so the event
    // was fetched and then never picked.
    [Fact]
    public async Task CalendarMatch_SpansFromStartedAt_NotUploadTime()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        await SeedUser(db, userId);
        // A 09:00-10:00 meeting, uploaded at 10:00 the moment it stopped.
        var rec = await SeedRecordingAt(
            db, userId, createdAt: DateTimeOffset.Parse("2026-07-02T10:00:00Z"), durationMs: 3_600_000,
            startedAt: DateTimeOffset.Parse("2026-07-02T09:00:00Z"));
        GrantCalendar(db, userId);
        await db.SaveChangesAsync();
        var cal = new FakeCalendarClient
        {
            Events = new List<CalendarEvent>
            {
                new("main", "Planning", DateTimeOffset.Parse("2026-07-02T09:00:00Z"), DateTimeOffset.Parse("2026-07-02T10:00:00Z"), "https://cal/main"),
            },
        };
        var controller = Build(db, userId, new FakeJobQueue(), calendar: cal);

        var ok = Assert.IsType<OkObjectResult>(await controller.CalendarMatch(rec.Id, default));
        Assert.Contains("Planning", System.Text.Json.JsonSerializer.Serialize(ok.Value));
        // The fetch window is padded around the true span, not the upload time.
        Assert.Equal(DateTimeOffset.Parse("2026-07-02T08:30:00Z"), cal.TimeMin);
        Assert.Equal(DateTimeOffset.Parse("2026-07-02T10:30:00Z"), cal.TimeMax);
    }

    // Rows predating the field (and uploaded files, which have no reliable start) keep the old behaviour rather
    // than guessing - so the same meeting genuinely does not match.
    [Fact]
    public async Task CalendarMatch_WithoutStartedAt_FallsBackToCreatedAt()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        await SeedUser(db, userId);
        var rec = await SeedRecordingAt(
            db, userId, createdAt: DateTimeOffset.Parse("2026-07-02T10:00:00Z"), durationMs: 3_600_000);
        GrantCalendar(db, userId);
        await db.SaveChangesAsync();
        var cal = new FakeCalendarClient
        {
            Events = new List<CalendarEvent>
            {
                new("main", "Planning", DateTimeOffset.Parse("2026-07-02T09:00:00Z"), DateTimeOffset.Parse("2026-07-02T10:00:00Z"), "https://cal/main"),
            },
        };
        var controller = Build(db, userId, new FakeJobQueue(), calendar: cal);

        var ok = Assert.IsType<OkObjectResult>(await controller.CalendarMatch(rec.Id, default));
        Assert.Contains("\"match\":null", System.Text.Json.JsonSerializer.Serialize(ok.Value));
    }

    // DurationMs is captured-audio length: it excludes paused time, so a take paused for 20 minutes ends 20
    // minutes later than StartedAt + DurationMs suggests. EndedAt is the wall clock the client actually saw.
    [Fact]
    public async Task CalendarMatch_UsesEndedAt_WhenTheTakeWasPaused()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        await SeedUser(db, userId);
        // Ran 09:00-10:00 on the clock, but only 40 minutes of audio was captured (20 minutes paused).
        var rec = await SeedRecordingAt(
            db, userId, createdAt: DateTimeOffset.Parse("2026-07-02T10:00:00Z"), durationMs: 2_400_000,
            startedAt: DateTimeOffset.Parse("2026-07-02T09:00:00Z"),
            endedAt: DateTimeOffset.Parse("2026-07-02T10:00:00Z"));
        GrantCalendar(db, userId);
        await db.SaveChangesAsync();
        var cal = new FakeCalendarClient
        {
            // Only overlaps the part of the meeting after the pause - unreachable from StartedAt + DurationMs.
            Events = new List<CalendarEvent>
            {
                new("late", "Second half", DateTimeOffset.Parse("2026-07-02T09:45:00Z"), DateTimeOffset.Parse("2026-07-02T10:00:00Z"), null),
            },
        };
        var controller = Build(db, userId, new FakeJobQueue(), calendar: cal);

        var ok = Assert.IsType<OkObjectResult>(await controller.CalendarMatch(rec.Id, default));
        Assert.Contains("Second half", System.Text.Json.JsonSerializer.Serialize(ok.Value));
        Assert.Equal(DateTimeOffset.Parse("2026-07-02T10:30:00Z"), cal.TimeMax);
    }

    [Fact]
    public async Task CalendarMatch_WhenNothingOverlaps_ReturnsNullMatch()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        await SeedUser(db, userId);
        var rec = await SeedRecordingAt(db, userId, DateTimeOffset.Parse("2026-07-02T09:00:00Z"), 600_000);
        GrantCalendar(db, userId);
        await db.SaveChangesAsync();
        var cal = new FakeCalendarClient
        {
            Events = new List<CalendarEvent>
            {
                new("far", "Way earlier", DateTimeOffset.Parse("2026-07-02T06:00:00Z"), DateTimeOffset.Parse("2026-07-02T06:30:00Z"), null),
            },
        };
        var controller = Build(db, userId, new FakeJobQueue(), calendar: cal);

        var ok = Assert.IsType<OkObjectResult>(await controller.CalendarMatch(rec.Id, default));
        Assert.Contains("\"match\":null", System.Text.Json.JsonSerializer.Serialize(ok.Value));
    }

    [Fact]
    public async Task CalendarMatch_NeverSuggestsAnAllDayEvent()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        await SeedUser(db, userId);
        var rec = await SeedRecordingAt(db, userId, DateTimeOffset.Parse("2026-07-02T09:00:00Z"), 600_000);
        GrantCalendar(db, userId);
        await db.SaveChangesAsync();
        var cal = new FakeCalendarClient
        {
            // An all-day entry covers the recording completely, but it is not the meeting it came from.
            Events = new List<CalendarEvent>
            {
                new("holiday", "Company holiday", DateTimeOffset.Parse("2026-07-02T00:00:00Z"),
                    DateTimeOffset.Parse("2026-07-03T00:00:00Z"), null, AllDay: true),
            },
        };
        var controller = Build(db, userId, new FakeJobQueue(), calendar: cal);

        var ok = Assert.IsType<OkObjectResult>(await controller.CalendarMatch(rec.Id, default));
        Assert.Contains("\"match\":null", System.Text.Json.JsonSerializer.Serialize(ok.Value));
    }

    [Fact]
    public async Task CalendarMatch_WhenTokenExpired_ReturnsBadRequest()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        await SeedUser(db, userId);
        var rec = await SeedRecordingAt(db, userId, DateTimeOffset.Parse("2026-07-02T09:00:00Z"), 600_000);
        GrantCalendar(db, userId);
        await db.SaveChangesAsync();
        var cal = new FakeCalendarClient { Events = null }; // refresh token revoked/expired
        var controller = Build(db, userId, new FakeJobQueue(), calendar: cal);

        Assert.IsType<BadRequestObjectResult>(await controller.CalendarMatch(rec.Id, default));
    }

    /// <summary>...but only when Google is their <b>only</b> calendar. With a feed also connected, that feed
    /// legitimately answers the question, so a broken Google connection must degrade quietly rather than
    /// failing a match the user could otherwise have got.</summary>
    [Fact]
    public async Task CalendarMatch_WhenGoogleIsBrokenButAFeedIsConnected_StillAnswers()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        await SeedUser(db, userId);
        var rec = await SeedRecordingAt(db, userId, DateTimeOffset.Parse("2026-07-02T09:00:00Z"), 600_000);
        GrantCalendar(db, userId);
        db.IcsCalendarSources.Add(new Domain.Entities.IcsCalendarSource
        {
            Id = Guid.NewGuid(), UserId = userId, Name = "Team", Url = "https://x.test/f.ics", Enabled = true,
        });
        await db.SaveChangesAsync();
        var cal = new FakeCalendarClient { Events = null }; // Google revoked
        var controller = Build(db, userId, new FakeJobQueue(), calendar: cal);

        var ok = Assert.IsType<OkObjectResult>(await controller.CalendarMatch(rec.Id, default));
        Assert.Contains("\"match\":null", System.Text.Json.JsonSerializer.Serialize(ok.Value));
    }

    /// <summary>The gap this refactor closes: matching used to demand a Google grant outright, so someone whose
    /// calendar was entirely `.ics` feeds could never have a recording matched - even though their events were
    /// already drawn on the Calendar tab.</summary>
    [Fact]
    public async Task CalendarMatch_WorksForAFeedsOnlyUser_WithNoGoogleGrant()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        await SeedUser(db, userId);
        var rec = await SeedRecordingAt(db, userId, DateTimeOffset.Parse("2026-07-02T09:00:00Z"), 3_600_000);
        db.IcsCalendarSources.Add(new Domain.Entities.IcsCalendarSource
        {
            Id = Guid.NewGuid(), UserId = userId, Name = "Team", Url = "https://x.test/f.ics", Enabled = true,
        });
        await db.SaveChangesAsync();

        var controller = BuildWithFeedEvents(db, userId,
            new CalendarEvent("ics:1:a", "Team sync",
                DateTimeOffset.Parse("2026-07-02T09:00:00Z"), DateTimeOffset.Parse("2026-07-02T10:00:00Z"), null));

        var ok = Assert.IsType<OkObjectResult>(await controller.CalendarMatch(rec.Id, default));
        Assert.Contains("Team sync", System.Text.Json.JsonSerializer.Serialize(ok.Value));
    }

    // ---- Calendar link (persisted) ----

    private static CalendarEvent SampleEvent(string id = "evt1") => new(
        id, "Planning", DateTimeOffset.Parse("2026-07-02T09:00:00Z"), DateTimeOffset.Parse("2026-07-02T10:00:00Z"),
        "https://cal/evt1", CalendarId: "team@group.calendar.google.com", Color: "#0B8043");

    [Fact]
    public async Task LinkCalendar_WhenNotGranted_ReturnsBadRequest()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        await SeedUser(db, userId);
        var rec = await SeedRecordingAt(db, userId, DateTimeOffset.Parse("2026-07-02T09:00:00Z"), 600_000);
        var cal = new FakeCalendarClient { Event = SampleEvent() };
        var controller = Build(db, userId, new FakeJobQueue(), calendar: cal);

        Assert.IsType<BadRequestObjectResult>(await controller.LinkCalendar(rec.Id, new("evt1", true), default));
        Assert.Null(cal.RequestedEventId); // never reached the Calendar client
    }

    [Fact]
    public async Task LinkCalendar_WhenRecordingNotOwned_ReturnsNotFound()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        await SeedUser(db, userId);
        GrantCalendar(db, userId);
        await db.SaveChangesAsync();
        var cal = new FakeCalendarClient { Event = SampleEvent() };
        var controller = Build(db, userId, new FakeJobQueue(), calendar: cal);

        Assert.IsType<NotFoundResult>(await controller.LinkCalendar(Guid.NewGuid(), new("evt1", true), default));
    }

    [Fact]
    public async Task LinkCalendar_WhenEventNotFound_ReturnsBadRequest()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        await SeedUser(db, userId);
        var rec = await SeedRecordingAt(db, userId, DateTimeOffset.Parse("2026-07-02T09:00:00Z"), 600_000);
        GrantCalendar(db, userId);
        await db.SaveChangesAsync();
        var cal = new FakeCalendarClient { Event = null }; // event deleted / not reachable
        var controller = Build(db, userId, new FakeJobQueue(), calendar: cal);

        Assert.IsType<BadRequestObjectResult>(await controller.LinkCalendar(rec.Id, new("evt1", true), default));
    }

    [Fact]
    public async Task LinkCalendar_StoresSnapshot_AndDetailAndListCarryIt()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        await SeedUser(db, userId);
        var rec = await SeedRecordingAt(db, userId, DateTimeOffset.Parse("2026-07-02T09:00:00Z"), 600_000);
        GrantCalendar(db, userId);
        await db.SaveChangesAsync();
        var cal = new FakeCalendarClient { Event = SampleEvent() };
        var controller = Build(db, userId, new FakeJobQueue(), calendar: cal);

        var ok = Assert.IsType<OkObjectResult>(await controller.LinkCalendar(rec.Id, new("evt1", true), default));
        var dto = Assert.IsType<CalendarLinkDto>(ok.Value);
        Assert.Equal("evt1", dto.EventId);
        Assert.Equal("Planning", dto.Summary);
        Assert.True(dto.LinkedManually);
        Assert.Equal("team@group.calendar.google.com", dto.CalendarId); // stored the event's calendar
        Assert.Equal("#0B8043", dto.Color);
        Assert.Equal("evt1", cal.RequestedEventId);

        var detail = (await controller.Get(rec.Id)).Value!;
        Assert.Equal("evt1", detail.CalendarLink!.EventId);
        Assert.Equal("team@group.calendar.google.com", detail.CalendarLink.CalendarId);

        var list = (await controller.List()).Value!;
        var summary = Assert.Single(list);
        Assert.Equal("evt1", summary.CalendarEventId);
        Assert.Equal("#0B8043", summary.CalendarColor);
    }

    [Fact]
    public async Task LinkCalendar_AdoptsPreMeetingEventNotes()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        await SeedUser(db, userId);
        var rec = await SeedRecordingAt(db, userId, DateTimeOffset.Parse("2026-07-02T09:00:00Z"), 600_000);
        GrantCalendar(db, userId);
        // A pre-meeting note anchored to the event (on the calendar the sample event reports).
        db.MeetingNotes.Add(new MeetingNote
        {
            Id = Guid.NewGuid(), UserId = userId,
            CalendarId = "team@group.calendar.google.com", EventId = "evt1", Text = "prep note", Ordinal = 0,
        });
        await db.SaveChangesAsync();
        var controller = Build(db, userId, new FakeJobQueue(), calendar: new FakeCalendarClient { Event = SampleEvent() });

        Assert.IsType<OkObjectResult>(await controller.LinkCalendar(rec.Id, new("evt1", true), default));

        var note = await db.MeetingNotes.SingleAsync();
        Assert.Equal(rec.Id, note.RecordingId); // adopted onto the recording
        Assert.Null(note.CalendarId);
        Assert.Null(note.EventId);
    }

    [Fact]
    public async Task LinkCalendar_Relinking_OverwritesTheExistingSnapshot()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        await SeedUser(db, userId);
        var rec = await SeedRecordingAt(db, userId, DateTimeOffset.Parse("2026-07-02T09:00:00Z"), 600_000);
        GrantCalendar(db, userId);
        await db.SaveChangesAsync();
        var cal = new FakeCalendarClient { Event = SampleEvent() };
        var controller = Build(db, userId, new FakeJobQueue(), calendar: cal);
        await controller.LinkCalendar(rec.Id, new("evt1", false), default);

        cal.Event = new("evt2", "Retro", DateTimeOffset.Parse("2026-07-03T09:00:00Z"),
            DateTimeOffset.Parse("2026-07-03T10:00:00Z"), "https://cal/evt2");
        var ok = Assert.IsType<OkObjectResult>(await controller.LinkCalendar(rec.Id, new("evt2", true), default));
        var dto = Assert.IsType<CalendarLinkDto>(ok.Value);
        Assert.Equal("evt2", dto.EventId);
        Assert.True(dto.LinkedManually);
        Assert.Single(db.RecordingCalendarLinks); // still exactly one link row
    }

    [Fact]
    public async Task UnlinkCalendar_RemovesTheLink()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        await SeedUser(db, userId);
        var rec = await SeedRecordingAt(db, userId, DateTimeOffset.Parse("2026-07-02T09:00:00Z"), 600_000);
        GrantCalendar(db, userId);
        await db.SaveChangesAsync();
        var cal = new FakeCalendarClient { Event = SampleEvent() };
        var controller = Build(db, userId, new FakeJobQueue(), calendar: cal);
        await controller.LinkCalendar(rec.Id, new("evt1", true), default);

        Assert.IsType<NoContentResult>(await controller.UnlinkCalendar(rec.Id, default));
        Assert.Empty(db.RecordingCalendarLinks);
        var detail = (await controller.Get(rec.Id)).Value!;
        Assert.Null(detail.CalendarLink);
    }

    [Fact]
    public async Task EmailTranscript_IncludesMeetingMinutes_WhenPresent()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        await SeedUser(db, userId);
        var rec = await SeedTranscribedRecording(db, userId, name: "Team Sync");
        await AddMinutes(db, rec.Id, "## Overview\n\nWe met and agreed.");
        var email = new FakeEmailSender { Sent = true };
        var controller = Build(db, userId, new FakeJobQueue(), email: email);

        await controller.EmailTranscript(rec.Id);

        var msg = Assert.Single(email.Messages);
        Assert.Contains("Meeting Minutes", msg.Body);   // the section label
        Assert.Contains("We met and agreed.", msg.Body); // rendered minutes
        Assert.Contains("Alice", msg.Body);              // still carries the transcript
    }

    [Fact]
    public async Task TranscriptMd_IncludesMeetingMinutes_WhenPresent()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var rec = await SeedTranscribedRecording(db, userId, name: "Team Sync");
        await AddMinutes(db, rec.Id, "## Overview\n\nKey points.");
        var controller = Build(db, userId, new FakeJobQueue());

        var result = await controller.TranscriptMd(rec.Id);

        var file = Assert.IsType<FileContentResult>(result);
        var md = Encoding.UTF8.GetString(file.FileContents);
        Assert.Contains("## Meeting Minutes", md);
        Assert.Contains("Key points.", md);
    }

    [Fact]
    public async Task TranscriptTxt_ReturnsTextFile_WithSpeakerNames_AndSlugFilename()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var rec = await SeedTranscribedRecording(db, userId, name: "Team Sync");
        var controller = Build(db, userId, new FakeJobQueue());

        var result = await controller.TranscriptTxt(rec.Id);

        var file = Assert.IsType<FileContentResult>(result);
        Assert.Equal("text/plain", file.ContentType);
        Assert.Equal("team-sync.txt", file.FileDownloadName);
        var text = Encoding.UTF8.GetString(file.FileContents);
        Assert.Contains("Transcript Name\nTeam Sync", text); // mirrors the emailed layout
        Assert.Contains("Summary\n—", text);
        Assert.Contains("[00:00] Alice\nHello", text);
        Assert.Contains("[00:01] Alice\nWorld", text);
    }

    [Fact]
    public async Task TranscriptMd_ReturnsMarkdownTable()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var rec = await SeedTranscribedRecording(db, userId, name: "Team Sync");
        var controller = Build(db, userId, new FakeJobQueue());

        var file = Assert.IsType<FileContentResult>(await controller.TranscriptMd(rec.Id));
        Assert.Equal("text/markdown", file.ContentType);
        Assert.Equal("team-sync.md", file.FileDownloadName);
        var md = Encoding.UTF8.GetString(file.FileContents);
        Assert.Contains("# Team Sync", md);
        Assert.Contains("| Time | Speaker | Text |", md);
        Assert.Contains("| 00:00 | Alice | Hello |", md);
    }

    [Fact]
    public async Task TranscriptRtf_ReturnsRtfDocument()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var rec = await SeedTranscribedRecording(db, userId, name: "Team Sync");
        var controller = Build(db, userId, new FakeJobQueue());

        var file = Assert.IsType<FileContentResult>(await controller.TranscriptRtf(rec.Id));
        Assert.Equal("application/rtf", file.ContentType);
        Assert.Equal("team-sync.rtf", file.FileDownloadName);
        Assert.StartsWith("{\\rtf1", Encoding.UTF8.GetString(file.FileContents));
    }

    [Fact]
    public async Task TranscriptSrt_ReturnsSubripFile()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var rec = await SeedTranscribedRecording(db, userId, name: "Team Sync");
        var controller = Build(db, userId, new FakeJobQueue());

        var result = await controller.TranscriptSrt(rec.Id);

        var file = Assert.IsType<FileContentResult>(result);
        Assert.Equal("application/x-subrip", file.ContentType);
        Assert.Equal("team-sync.srt", file.FileDownloadName);
        Assert.StartsWith("1\n00:00:00,000 --> 00:00:01,000\nAlice: Hello\n", Encoding.UTF8.GetString(file.FileContents));
    }

    [Fact]
    public async Task TranscriptTxt_NoSegments_ReturnsNotFound()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var rec = await SeedRecording(db, userId, versions: 1); // transcription row but no segments
        var controller = Build(db, userId, new FakeJobQueue());

        Assert.IsType<NotFoundResult>(await controller.TranscriptTxt(rec.Id));
    }

    [Fact]
    public async Task TranscriptTxt_OnAnotherUsersRecording_ReturnsNotFound()
    {
        using var db = TestDb.Create();
        var rec = await SeedTranscribedRecording(db, Guid.NewGuid(), name: "x");
        var controller = Build(db, userId: Guid.NewGuid(), new FakeJobQueue());

        Assert.IsType<NotFoundResult>(await controller.TranscriptTxt(rec.Id));
    }

    // ---- AudioUrl (same-origin streaming URL) ----

    private static string UrlOf(Microsoft.AspNetCore.Mvc.ActionResult<object> result) =>
        (string)result.Value!.GetType().GetProperty("url")!.GetValue(result.Value)!;

    [Fact]
    public async Task AudioUrl_ReturnsSameOriginStreamingUrl_ForOwnedRecording()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var rec = await SeedRecording(db, userId, versions: 1);
        var controller = Build(db, userId, new FakeJobQueue());

        var result = await controller.AudioUrl(rec.Id);

        Assert.Null(result.Result); // not a NotFound
        Assert.StartsWith($"/api/recordings/{rec.Id}/audio?access_token=", UrlOf(result));
        Assert.DoesNotContain("download=true", UrlOf(result));
    }

    [Fact]
    public async Task AudioUrl_WithDownload_AddsDownloadFlag()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var rec = await SeedRecording(db, userId, versions: 1);
        var controller = Build(db, userId, new FakeJobQueue());

        Assert.Contains("download=true", UrlOf(await controller.AudioUrl(rec.Id, download: true)));
    }

    [Fact]
    public async Task AudioUrl_OnAnotherUsersRecording_ReturnsNotFound()
    {
        using var db = TestDb.Create();
        var rec = await SeedRecording(db, Guid.NewGuid(), versions: 1);
        var controller = Build(db, userId: Guid.NewGuid(), new FakeJobQueue());

        Assert.IsType<NotFoundResult>((await controller.AudioUrl(rec.Id)).Result);
    }

    // ---- GetAudio (streaming) ----

    [Fact]
    public async Task GetAudio_StreamsWholeBlob_WithAcceptRanges()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var storage = new FakeAudioStorage();
        var rec = await SeedRecording(db, userId, versions: 1);
        var bytes = Encoding.UTF8.GetBytes("hello-audio-data");
        storage.Objects[rec.BlobKey] = bytes;
        rec.SizeBytes = bytes.Length;
        await db.SaveChangesAsync();
        var controller = Build(db, userId, new FakeJobQueue(), storage);
        var body = new MemoryStream();
        controller.ControllerContext.HttpContext.Response.Body = body;

        var result = await controller.GetAudio(rec.Id);

        Assert.IsType<EmptyResult>(result);
        Assert.Equal(bytes, body.ToArray());
        var resp = controller.ControllerContext.HttpContext.Response;
        Assert.Equal(200, resp.StatusCode);
        Assert.Equal("bytes", resp.Headers.AcceptRanges.ToString());
        Assert.Equal(bytes.Length, resp.ContentLength);
    }

    [Fact]
    public async Task GetAudio_WithRange_Returns206PartialContent()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var storage = new FakeAudioStorage();
        var rec = await SeedRecording(db, userId, versions: 1);
        storage.Objects[rec.BlobKey] = Encoding.UTF8.GetBytes("0123456789");
        rec.SizeBytes = 10;
        await db.SaveChangesAsync();
        var controller = Build(db, userId, new FakeJobQueue(), storage);
        var http = controller.ControllerContext.HttpContext;
        http.Request.Headers.Range = "bytes=2-5";
        var body = new MemoryStream();
        http.Response.Body = body;

        await controller.GetAudio(rec.Id);

        Assert.Equal(206, http.Response.StatusCode);
        Assert.Equal("bytes 2-5/10", http.Response.Headers.ContentRange.ToString());
        Assert.Equal("2345", Encoding.UTF8.GetString(body.ToArray()));
    }

    [Fact]
    public async Task GetAudio_Download_SetsAttachmentFilename()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var storage = new FakeAudioStorage();
        var rec = await SeedRecording(db, userId, versions: 1);
        rec.Name = "Demo";
        rec.SizeBytes = 3;
        storage.Objects[rec.BlobKey] = Encoding.UTF8.GetBytes("abc");
        await db.SaveChangesAsync();
        var controller = Build(db, userId, new FakeJobQueue(), storage);
        controller.ControllerContext.HttpContext.Response.Body = new MemoryStream();

        await controller.GetAudio(rec.Id, download: true);

        Assert.Contains("demo.webm",
            controller.ControllerContext.HttpContext.Response.Headers.ContentDisposition.ToString());
    }

    [Fact]
    public async Task GetAudio_OnAnotherUsersRecording_ReturnsNotFound()
    {
        using var db = TestDb.Create();
        var rec = await SeedRecording(db, Guid.NewGuid(), versions: 1);
        var controller = Build(db, userId: Guid.NewGuid(), new FakeJobQueue());

        Assert.IsType<NotFoundResult>(await controller.GetAudio(rec.Id));
    }

    // ---- Delete audio (keep the transcript) ----

    [Fact]
    public async Task DeleteAudio_RemovesBlob_FlagsDeleted_AndFreesQuota()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var storage = new FakeAudioStorage();
        var rec = await SeedRecording(db, userId, versions: 1);
        rec.SizeBytes = 1234;
        storage.Objects[rec.BlobKey] = Encoding.UTF8.GetBytes("audio");
        await db.SaveChangesAsync();
        var controller = Build(db, userId, new FakeJobQueue(), storage);

        var result = await controller.DeleteAudio(rec.Id);

        Assert.IsType<NoContentResult>(result);
        var reloaded = (await db.Recordings.FindAsync(rec.Id))!;
        Assert.NotNull(reloaded.AudioDeletedAt);   // flagged
        Assert.False(reloaded.HasAudio);
        Assert.Equal(0, reloaded.SizeBytes);       // stops counting toward quota
        Assert.False(storage.Objects.ContainsKey(rec.BlobKey)); // blob gone
        Assert.NotNull(await db.Transcriptions.SingleOrDefaultAsync(t => t.RecordingId == rec.Id)); // transcript kept
    }

    [Fact]
    public async Task DeleteAudio_WhenAlreadyDeleted_IsNoOpSuccess()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var rec = await SeedRecording(db, userId, versions: 1);
        rec.AudioDeletedAt = DateTimeOffset.UtcNow.AddMinutes(-5);
        rec.SizeBytes = 0;
        await db.SaveChangesAsync();
        var stamp = rec.AudioDeletedAt;
        var controller = Build(db, userId, new FakeJobQueue());

        Assert.IsType<NoContentResult>(await controller.DeleteAudio(rec.Id));
        Assert.Equal(stamp, (await db.Recordings.FindAsync(rec.Id))!.AudioDeletedAt); // unchanged
    }

    [Fact]
    public async Task DeleteAudio_OnAnotherUsersRecording_ReturnsNotFound_AndKeepsBlob()
    {
        using var db = TestDb.Create();
        var storage = new FakeAudioStorage();
        var rec = await SeedRecording(db, Guid.NewGuid(), versions: 1);
        storage.Objects[rec.BlobKey] = Encoding.UTF8.GetBytes("audio");
        var controller = Build(db, userId: Guid.NewGuid(), new FakeJobQueue(), storage);

        Assert.IsType<NotFoundResult>(await controller.DeleteAudio(rec.Id));
        Assert.True(storage.Objects.ContainsKey(rec.BlobKey));
        Assert.True((await db.Recordings.FindAsync(rec.Id))!.HasAudio);
    }

    [Fact]
    public async Task DeleteAudioBulk_DeletesOwnedWithAudio_SkipsRest()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var storage = new FakeAudioStorage();
        var withAudio = await SeedRecording(db, userId, versions: 1);
        withAudio.SizeBytes = 500;
        var alreadyGone = await SeedRecording(db, userId, versions: 1);
        alreadyGone.AudioDeletedAt = DateTimeOffset.UtcNow;
        var othersRec = await SeedRecording(db, Guid.NewGuid(), versions: 1);
        storage.Objects[withAudio.BlobKey] = Encoding.UTF8.GetBytes("a");
        storage.Objects[othersRec.BlobKey] = Encoding.UTF8.GetBytes("b");
        await db.SaveChangesAsync();
        var controller = Build(db, userId, new FakeJobQueue(), storage);

        var result = await controller.DeleteAudioBulk(
            new DeleteAudioRequest([withAudio.Id, alreadyGone.Id, othersRec.Id]));

        Assert.IsType<NoContentResult>(result);
        Assert.False((await db.Recordings.FindAsync(withAudio.Id))!.HasAudio);
        Assert.Equal(0, (await db.Recordings.FindAsync(withAudio.Id))!.SizeBytes);
        Assert.False(storage.Objects.ContainsKey(withAudio.BlobKey));
        Assert.True(storage.Objects.ContainsKey(othersRec.BlobKey)); // other user's blob untouched
        Assert.True((await db.Recordings.FindAsync(othersRec.Id))!.HasAudio);
    }

    [Fact]
    public async Task GetAudio_AfterDelete_ReturnsNotFound()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var rec = await SeedRecording(db, userId, versions: 1);
        rec.AudioDeletedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();
        var controller = Build(db, userId, new FakeJobQueue());

        Assert.IsType<NotFoundResult>(await controller.GetAudio(rec.Id));
        Assert.IsType<NotFoundResult>((await controller.AudioUrl(rec.Id)).Result);
    }

    [Fact]
    public async Task Get_ReflectsHasAudio_FalseAfterDelete()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var rec = await SeedRecording(db, userId, versions: 1);
        rec.AudioDeletedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();
        var controller = Build(db, userId, new FakeJobQueue());

        var dto = Assert.IsType<RecordingDetailDto>((await controller.Get(rec.Id)).Value);
        Assert.False(dto.HasAudio);
    }

    // ---- Audio-deletion protection ----

    [Fact]
    public async Task SetAudioProtection_Protect_StampsProtectedAt()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var rec = await SeedRecording(db, userId, versions: 1);
        var controller = Build(db, userId, new FakeJobQueue());

        var result = await controller.SetAudioProtection(rec.Id, new SetAudioProtectionRequest(true));

        Assert.IsType<NoContentResult>(result);
        Assert.NotNull((await db.Recordings.FindAsync(rec.Id))!.AudioProtectedAt);
    }

    [Fact]
    public async Task SetAudioProtection_Unprotect_ClearsProtectedAt()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var rec = await SeedRecording(db, userId, versions: 1);
        rec.AudioProtectedAt = DateTimeOffset.UtcNow.AddDays(-1);
        await db.SaveChangesAsync();
        var controller = Build(db, userId, new FakeJobQueue());

        var result = await controller.SetAudioProtection(rec.Id, new SetAudioProtectionRequest(false));

        Assert.IsType<NoContentResult>(result);
        Assert.Null((await db.Recordings.FindAsync(rec.Id))!.AudioProtectedAt);
    }

    [Fact]
    public async Task SetAudioProtection_OnAnotherUsersRecording_ReturnsNotFound()
    {
        using var db = TestDb.Create();
        var rec = await SeedRecording(db, Guid.NewGuid(), versions: 1);
        var controller = Build(db, userId: Guid.NewGuid(), new FakeJobQueue());

        Assert.IsType<NotFoundResult>(
            await controller.SetAudioProtection(rec.Id, new SetAudioProtectionRequest(true)));
        Assert.Null((await db.Recordings.FindAsync(rec.Id))!.AudioProtectedAt);
    }

    [Fact]
    public async Task Get_Surfaces_AudioProtectedAt_AndAudioDeletedAt()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var rec = await SeedRecording(db, userId, versions: 1);
        var protectedAt = DateTimeOffset.UtcNow.AddDays(-2);
        var deletedAt = DateTimeOffset.UtcNow.AddDays(-1);
        rec.AudioProtectedAt = protectedAt;
        rec.AudioDeletedAt = deletedAt;
        await db.SaveChangesAsync();
        var controller = Build(db, userId, new FakeJobQueue());

        var dto = Assert.IsType<RecordingDetailDto>((await controller.Get(rec.Id)).Value);
        Assert.Equal(protectedAt, dto.AudioProtectedAt);
        Assert.Equal(deletedAt, dto.AudioDeletedAt);
    }

    [Fact]
    public async Task Get_ProjectsAudioScheduledDeletion_WhenAutoDeleteEnabledAndEligible()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        db.PlatformSettings.Add(new Diariz.Domain.Entities.PlatformSettings
        {
            Id = Diariz.Domain.Entities.PlatformSettings.SingletonId,
            AutoDeleteAudioEnabled = true, AudioRetentionDays = 30,
        });
        var rec = await SeedRecording(db, userId, versions: 1); // Status = Transcribed (eligible)
        var created = DateTimeOffset.UtcNow.AddDays(-2);
        rec.CreatedAt = created;
        await db.SaveChangesAsync();
        var controller = Build(db, userId, new FakeJobQueue());

        var dto = Assert.IsType<RecordingDetailDto>((await controller.Get(rec.Id)).Value);
        Assert.Equal(created.AddDays(30), dto.AudioScheduledDeletionAt);
    }

    [Fact]
    public async Task Get_NoAudioScheduledDeletion_WhenProtected()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        db.PlatformSettings.Add(new Diariz.Domain.Entities.PlatformSettings
        {
            Id = Diariz.Domain.Entities.PlatformSettings.SingletonId,
            AutoDeleteAudioEnabled = true, AudioRetentionDays = 30,
        });
        var rec = await SeedRecording(db, userId, versions: 1);
        rec.AudioProtectedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();
        var controller = Build(db, userId, new FakeJobQueue());

        var dto = Assert.IsType<RecordingDetailDto>((await controller.Get(rec.Id)).Value);
        Assert.Null(dto.AudioScheduledDeletionAt);
    }

    [Fact]
    public async Task Get_NoAudioScheduledDeletion_WhenAutoDeleteDisabled()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        // No PlatformSettings row seeded (auto-delete effectively off).
        var rec = await SeedRecording(db, userId, versions: 1);
        var controller = Build(db, userId, new FakeJobQueue());

        var dto = Assert.IsType<RecordingDetailDto>((await controller.Get(rec.Id)).Value);
        Assert.Null(dto.AudioScheduledDeletionAt);
    }

    [Fact]
    public async Task DeleteAudio_WhenProtected_ReturnsConflict_AndKeepsBlob()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var storage = new FakeAudioStorage();
        var rec = await SeedRecording(db, userId, versions: 1);
        rec.AudioProtectedAt = DateTimeOffset.UtcNow;
        rec.SizeBytes = 500;
        storage.Objects[rec.BlobKey] = Encoding.UTF8.GetBytes("audio");
        await db.SaveChangesAsync();
        var controller = Build(db, userId, new FakeJobQueue(), storage);

        var result = await controller.DeleteAudio(rec.Id);

        Assert.IsType<ConflictObjectResult>(result);
        var reloaded = (await db.Recordings.FindAsync(rec.Id))!;
        Assert.True(reloaded.HasAudio);                       // not deleted
        Assert.Equal(500, reloaded.SizeBytes);
        Assert.True(storage.Objects.ContainsKey(rec.BlobKey)); // blob kept
    }

    [Fact]
    public async Task DeleteAudioBulk_SkipsProtected()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var storage = new FakeAudioStorage();
        var unprotected = await SeedRecording(db, userId, versions: 1);
        var protectedRec = await SeedRecording(db, userId, versions: 1);
        unprotected.BlobKey = $"{userId}/unprotected.webm"; // SeedRecording reuses one key per user
        protectedRec.BlobKey = $"{userId}/protected.webm";
        protectedRec.AudioProtectedAt = DateTimeOffset.UtcNow;
        storage.Objects[unprotected.BlobKey] = Encoding.UTF8.GetBytes("a");
        storage.Objects[protectedRec.BlobKey] = Encoding.UTF8.GetBytes("b");
        await db.SaveChangesAsync();
        var controller = Build(db, userId, new FakeJobQueue(), storage);

        await controller.DeleteAudioBulk(new DeleteAudioRequest([unprotected.Id, protectedRec.Id]));

        Assert.False(storage.Objects.ContainsKey(unprotected.BlobKey)); // deleted
        Assert.True(storage.Objects.ContainsKey(protectedRec.BlobKey));  // protected, kept
        Assert.True((await db.Recordings.FindAsync(protectedRec.Id))!.HasAudio);
    }

    // ---- Merge transcripts (+ audio concatenation) ----

    private static async Task<Recording> SeedMergeable(
        DiarizDbContext db, Guid userId, DateTimeOffset createdAt, long durationMs, string text,
        DateTimeOffset? startedAt = null, DateTimeOffset? endedAt = null)
    {
        var rec = new Recording
        {
            Id = Guid.NewGuid(), UserId = userId, BlobKey = $"{userId}/{Guid.NewGuid():N}.webm",
            Status = RecordingStatus.Transcribed, CreatedAt = createdAt, DurationMs = durationMs,
            StartedAt = startedAt, EndedAt = endedAt,
        };
        var tr = new Transcription { Id = Guid.NewGuid(), RecordingId = rec.Id, Model = "m", Version = 1 };
        db.Recordings.Add(rec);
        db.Transcriptions.Add(tr);
        db.Segments.Add(new Segment { Id = Guid.NewGuid(), TranscriptionId = tr.Id, SpeakerLabel = "SPEAKER_00", StartMs = 0, EndMs = durationMs, Original = text, Ordinal = 0 });
        db.Speakers.Add(new Speaker { Id = Guid.NewGuid(), RecordingId = rec.Id, Label = "SPEAKER_00", DisplayName = "SPEAKER_00" });
        await db.SaveChangesAsync();
        return rec;
    }

    [Fact]
    public async Task Merge_FewerThanTwo_ReturnsBadRequest()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var rec = await SeedMergeable(db, userId, DateTimeOffset.UtcNow, 1000, "a");
        var controller = Build(db, userId, new FakeJobQueue());

        Assert.IsType<BadRequestObjectResult>(await controller.Merge(new MergeRecordingsRequest([rec.Id])));
    }

    [Fact]
    public async Task Merge_NotAllOwned_ReturnsNotFound()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var mine = await SeedMergeable(db, userId, DateTimeOffset.UtcNow, 1000, "a");
        var theirs = await SeedMergeable(db, Guid.NewGuid(), DateTimeOffset.UtcNow, 1000, "b");
        var controller = Build(db, userId, new FakeJobQueue());

        Assert.IsType<NotFoundResult>(await controller.Merge(new MergeRecordingsRequest([mine.Id, theirs.Id])));
    }

    [Fact]
    public async Task Merge_WhenOneSourceHasNoAudio_StillEnqueues_WithOnlyAudioPresentBlobs()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var queue = new FakeJobQueue();
        var early = await SeedMergeable(db, userId, DateTimeOffset.UtcNow.AddMinutes(-5), 1000, "Hello"); // has audio
        var later = await SeedMergeable(db, userId, DateTimeOffset.UtcNow, 2000, "World");
        later.AudioDeletedAt = DateTimeOffset.UtcNow; later.SizeBytes = 0; // audio gone — transcript only
        await db.SaveChangesAsync();
        var controller = Build(db, userId, queue);

        var result = await controller.Merge(new MergeRecordingsRequest([later.Id, early.Id]));

        Assert.IsType<AcceptedResult>(result);
        var survivor = (await db.Recordings.FindAsync(early.Id))!;
        Assert.Equal(RecordingStatus.Merging, survivor.Status);
        // The transcript still lays both end-to-end (offset by the audio-less source's retained duration)...
        var merged = await db.Transcriptions.Where(t => t.RecordingId == early.Id).OrderByDescending(t => t.Version).FirstAsync();
        var segs = await db.Segments.Where(s => s.TranscriptionId == merged.Id).OrderBy(s => s.Ordinal).ToListAsync();
        Assert.Equal(["Hello", "World"], segs.Select(s => s.Original));
        // ...but only the audio-present source's blob is concatenated.
        var job = Assert.Single(queue.AudioMergeEnqueued);
        Assert.Equal([early.BlobKey], job.BlobKeys);
        Assert.Equal([later.Id], job.DeleteRecordingIds);
    }

    /// <summary>The merged recording spans the whole set: earliest start to latest end. Also pins the survivor
    /// choice to capture order rather than upload order - a long take started first can upload after a short one
    /// started later, which by CreatedAt would fold the parts together backwards.</summary>
    [Fact]
    public async Task Merge_SurvivorSpansEveryPart_OrderedByCaptureNotUpload()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var queue = new FakeJobQueue();
        // Started 09:00, ran an hour, so it only uploaded at 10:00.
        var early = await SeedMergeable(
            db, userId, DateTimeOffset.Parse("2026-07-02T10:00:00Z"), 3_600_000, "Hello",
            startedAt: DateTimeOffset.Parse("2026-07-02T09:00:00Z"),
            endedAt: DateTimeOffset.Parse("2026-07-02T10:00:00Z"));
        // Started later but was short, so it uploaded FIRST - ordering by CreatedAt would make this the survivor.
        var later = await SeedMergeable(
            db, userId, DateTimeOffset.Parse("2026-07-02T09:35:00Z"), 300_000, "World",
            startedAt: DateTimeOffset.Parse("2026-07-02T09:30:00Z"),
            endedAt: DateTimeOffset.Parse("2026-07-02T09:35:00Z"));
        var controller = Build(db, userId, queue);

        var result = await controller.Merge(new MergeRecordingsRequest([later.Id, early.Id]));

        Assert.IsType<AcceptedResult>(result);
        var survivor = (await db.Recordings.FindAsync(early.Id))!;   // the one that started first
        Assert.Equal(DateTimeOffset.Parse("2026-07-02T09:00:00Z"), survivor.StartedAt);
        Assert.Equal(DateTimeOffset.Parse("2026-07-02T10:00:00Z"), survivor.EndedAt);
        // And the transcript is laid out in capture order, not upload order.
        var merged = await db.Transcriptions.Where(t => t.RecordingId == early.Id).OrderByDescending(t => t.Version).FirstAsync();
        var segs = await db.Segments.Where(s => s.TranscriptionId == merged.Id).OrderBy(s => s.Ordinal).ToListAsync();
        Assert.Equal(["Hello", "World"], segs.Select(s => s.Original));
    }

    [Fact]
    public async Task Merge_WhenNoSourceHasAudio_FinishesSynchronously_AndDeletesSources()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var queue = new FakeJobQueue();
        var early = await SeedMergeable(db, userId, DateTimeOffset.UtcNow.AddMinutes(-5), 1000, "Hello");
        var later = await SeedMergeable(db, userId, DateTimeOffset.UtcNow, 2000, "World");
        foreach (var r in new[] { early, later }) { r.AudioDeletedAt = DateTimeOffset.UtcNow; r.SizeBytes = 0; }
        await db.SaveChangesAsync();
        var controller = Build(db, userId, queue);

        var result = await controller.Merge(new MergeRecordingsRequest([later.Id, early.Id]));

        Assert.IsType<AcceptedResult>(result);
        Assert.Empty(queue.AudioMergeEnqueued);                          // no audio to stitch
        var survivor = (await db.Recordings.FindAsync(early.Id))!;
        Assert.Equal(RecordingStatus.Transcribed, survivor.Status);      // settled immediately
        Assert.Null(await db.Recordings.FindAsync(later.Id));            // source deleted synchronously
        var merged = await db.Transcriptions.Where(t => t.RecordingId == early.Id).OrderByDescending(t => t.Version).FirstAsync();
        var segs = await db.Segments.Where(s => s.TranscriptionId == merged.Id).OrderBy(s => s.Ordinal).ToListAsync();
        Assert.Equal(["Hello", "World"], segs.Select(s => s.Original));
    }

    [Fact]
    public async Task Merge_SyncPath_MovesSourceAttachmentsOntoSurvivor_WithoutFreeingBlobs()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var storage = new FakeAudioStorage();
        // No audio on either → synchronous merge that deletes the source row.
        var early = await SeedMergeable(db, userId, DateTimeOffset.UtcNow.AddMinutes(-5), 1000, "Hello");
        var later = await SeedMergeable(db, userId, DateTimeOffset.UtcNow, 2000, "World");
        foreach (var r in new[] { early, later }) { r.AudioDeletedAt = DateTimeOffset.UtcNow; r.SizeBytes = 0; }
        var sKey = $"{userId}/attachments/{Guid.NewGuid()}.pdf";  // survivor's own attachment
        var m1 = $"{userId}/attachments/{Guid.NewGuid()}.pdf";    // source file attachment
        db.Attachments.Add(new Attachment { Id = Guid.NewGuid(), RecordingId = early.Id, Kind = AttachmentKind.File, Name = "survivor.pdf", BlobKey = sKey, Ordinal = 0 });
        db.Attachments.AddRange(
            new Attachment { Id = Guid.NewGuid(), RecordingId = later.Id, Kind = AttachmentKind.File, Name = "src1.pdf", BlobKey = m1, Ordinal = 0 },
            new Attachment { Id = Guid.NewGuid(), RecordingId = later.Id, Kind = AttachmentKind.Url, Name = "link", Url = "https://x.test", Ordinal = 1 });
        storage.Objects[sKey] = Encoding.UTF8.GetBytes("a");
        storage.Objects[m1] = Encoding.UTF8.GetBytes("b");
        await db.SaveChangesAsync();
        var controller = Build(db, userId, new FakeJobQueue(), storage);

        var result = await controller.Merge(new MergeRecordingsRequest([later.Id, early.Id]));

        Assert.IsType<AcceptedResult>(result);
        Assert.Null(await db.Recordings.FindAsync(later.Id));                 // source removed
        // The source's attachments now hang off the survivor, appended after its own — nothing orphaned.
        var moved = await db.Attachments.Where(a => a.RecordingId == early.Id).OrderBy(a => a.Ordinal).ToListAsync();
        Assert.Equal(["survivor.pdf", "src1.pdf", "link"], moved.Select(a => a.Name));
        Assert.Equal([0, 1, 2], moved.Select(a => a.Ordinal));
        Assert.Empty(await db.Attachments.Where(a => a.RecordingId == later.Id).ToListAsync());
        Assert.True(storage.Objects.ContainsKey(sKey)); // blobs kept (still referenced by the survivor)
        Assert.True(storage.Objects.ContainsKey(m1));
    }

    [Fact]
    public async Task Merge_SyncPath_FreesSourceScreenshotBlobs_ButLeavesSurvivorsScreenshotsAlone()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var storage = new FakeAudioStorage();
        // No audio on either → synchronous merge that deletes the source row.
        var early = await SeedMergeable(db, userId, DateTimeOffset.UtcNow.AddMinutes(-5), 1000, "Hello");
        var later = await SeedMergeable(db, userId, DateTimeOffset.UtcNow, 2000, "World");
        foreach (var r in new[] { early, later }) { r.AudioDeletedAt = DateTimeOffset.UtcNow; r.SizeBytes = 0; }

        // A screenshot still hanging off the merged-away source must have both its blobs freed.
        var laterFullKey = $"{userId}/screenshots/{Guid.NewGuid()}.png";
        var laterThumbKey = $"{userId}/screenshots/{Guid.NewGuid()}-thumb.jpg";
        db.MeetingScreenshots.Add(new MeetingScreenshot
        {
            Id = Guid.NewGuid(), UserId = userId, RecordingId = later.Id,
            BlobKey = laterFullKey, ThumbBlobKey = laterThumbKey, CapturedAtMs = 1500,
        });

        // The survivor's own screenshot blobs must NOT be touched by the merge.
        var earlyFullKey = $"{userId}/screenshots/{Guid.NewGuid()}.png";
        var earlyThumbKey = $"{userId}/screenshots/{Guid.NewGuid()}-thumb.jpg";
        db.MeetingScreenshots.Add(new MeetingScreenshot
        {
            Id = Guid.NewGuid(), UserId = userId, RecordingId = early.Id,
            BlobKey = earlyFullKey, ThumbBlobKey = earlyThumbKey, CapturedAtMs = 500,
        });
        await db.SaveChangesAsync();

        storage.Objects[laterFullKey] = Encoding.UTF8.GetBytes("png");
        storage.Objects[laterThumbKey] = Encoding.UTF8.GetBytes("jpg");
        storage.Objects[earlyFullKey] = Encoding.UTF8.GetBytes("png2");
        storage.Objects[earlyThumbKey] = Encoding.UTF8.GetBytes("jpg2");
        var controller = Build(db, userId, new FakeJobQueue(), storage);

        var result = await controller.Merge(new MergeRecordingsRequest([later.Id, early.Id]));

        Assert.IsType<AcceptedResult>(result);
        Assert.Null(await db.Recordings.FindAsync(later.Id));           // source removed synchronously
        Assert.False(storage.Objects.ContainsKey(laterFullKey));        // source screenshot's full image freed
        Assert.False(storage.Objects.ContainsKey(laterThumbKey));       // source screenshot's thumbnail freed
        Assert.True(storage.Objects.ContainsKey(earlyFullKey));         // survivor's screenshot untouched
        Assert.True(storage.Objects.ContainsKey(earlyThumbKey));        // survivor's thumbnail untouched
    }

    [Fact]
    public async Task Merge_AsyncPath_MovesSourceAttachmentsOntoSurvivor_BeforeEnqueue()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var queue = new FakeJobQueue();
        var early = await SeedMergeable(db, userId, DateTimeOffset.UtcNow.AddMinutes(-5), 1000, "Hello"); // has audio
        var later = await SeedMergeable(db, userId, DateTimeOffset.UtcNow, 2000, "World");                 // has audio
        var m1 = $"{userId}/attachments/{Guid.NewGuid()}.pdf";
        db.Attachments.Add(new Attachment { Id = Guid.NewGuid(), RecordingId = later.Id, Kind = AttachmentKind.File, Name = "src1.pdf", BlobKey = m1, Ordinal = 0 });
        await db.SaveChangesAsync();
        var controller = Build(db, userId, queue);

        var result = await controller.Merge(new MergeRecordingsRequest([later.Id, early.Id]));

        Assert.IsType<AcceptedResult>(result);
        Assert.Single(queue.AudioMergeEnqueued); // async (worker still deletes the source row later)
        // The reassignment happens in the controller, so by callback time the source has no attachments to orphan.
        Assert.Equal("src1.pdf", (await db.Attachments.SingleAsync(a => a.RecordingId == early.Id)).Name);
        Assert.Empty(await db.Attachments.Where(a => a.RecordingId == later.Id).ToListAsync());
    }

    [Fact]
    public async Task Merge_AppendsActionItemsFromTheOtherSources()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var early = await SeedMergeable(db, userId, DateTimeOffset.UtcNow.AddMinutes(-5), 1000, "Hello");
        var later = await SeedMergeable(db, userId, DateTimeOffset.UtcNow, 2000, "World");
        db.RecordingActions.Add(new RecordingAction { Id = Guid.NewGuid(), RecordingId = early.Id, Text = "Survivor task", Ordinal = 0 });
        db.RecordingActions.Add(new RecordingAction { Id = Guid.NewGuid(), RecordingId = later.Id, Text = "Folded-in task", Ordinal = 0 });
        await db.SaveChangesAsync();
        var controller = Build(db, userId, new FakeJobQueue());

        await controller.Merge(new MergeRecordingsRequest([later.Id, early.Id]));

        var actions = await db.RecordingActions.Where(a => a.RecordingId == early.Id).OrderBy(a => a.Ordinal).ToListAsync();
        Assert.Equal(["Survivor task", "Folded-in task"], actions.Select(a => a.Text));
        Assert.NotNull((await db.Recordings.FindAsync(early.Id))!.ActionsExtractedAt);
    }

    [Fact]
    public async Task Merge_CarriesThePinnedFlagOntoTheSurvivor()
    {
        // A pinned action must not vanish from the Actions tab because the user merged two halves of one
        // meeting. Merging is a filing operation, not a reason to reopen curation.
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var early = await SeedMergeable(db, userId, DateTimeOffset.UtcNow.AddMinutes(-5), 1000, "Hello");
        var later = await SeedMergeable(db, userId, DateTimeOffset.UtcNow, 2000, "World");
        db.RecordingActions.Add(new RecordingAction
        {
            Id = Guid.NewGuid(), RecordingId = later.Id, Text = "Book the room", Ordinal = 0, Pinned = true,
        });
        db.RecordingActions.Add(new RecordingAction
        {
            Id = Guid.NewGuid(), RecordingId = later.Id, Text = "Chase the invoice", Ordinal = 1,
        });
        await db.SaveChangesAsync();

        await Build(db, userId, new FakeJobQueue()).Merge(new MergeRecordingsRequest([later.Id, early.Id]));

        var moved = await db.RecordingActions.Where(a => a.RecordingId == early.Id).ToListAsync();
        Assert.True(moved.Single(a => a.Text == "Book the room").Pinned);
        Assert.False(moved.Single(a => a.Text == "Chase the invoice").Pinned);
    }

    [Fact]
    public async Task Merge_CarriesSource_AndDropsCapturedAtFromTheOtherClock()
    {
        // CapturedAtMs is an offset into the recording it was typed in. The folded-in recording's clock is not
        // the survivor's, so its offsets would point at the wrong moment - they are dropped. Source is a fact
        // about the action and travels with it.
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var early = await SeedMergeable(db, userId, DateTimeOffset.UtcNow.AddMinutes(-5), 1000, "Hello");
        var later = await SeedMergeable(db, userId, DateTimeOffset.UtcNow, 2000, "World");
        db.RecordingActions.Add(new RecordingAction
        {
            Id = Guid.NewGuid(), RecordingId = later.Id, Text = "Send the deck", Ordinal = 0,
            Source = ActionSource.Live, CapturedAtMs = 42_000, Pinned = true,
        });
        await db.SaveChangesAsync();

        await Build(db, userId, new FakeJobQueue()).Merge(new MergeRecordingsRequest([later.Id, early.Id]));

        var moved = await db.RecordingActions.SingleAsync(a => a.RecordingId == early.Id);
        Assert.Equal(ActionSource.Live, moved.Source);
        Assert.Null(moved.CapturedAtMs);
    }

    [Fact]
    public async Task Merge_CarriesCompletionOntoTheSurvivor()
    {
        // Merging two halves of one meeting is a filing operation, so it must not reopen work someone has
        // already finished. Losing the tick is not merely a display fault on one panel: the action re-enters
        // the cross-meeting Actions tab as outstanding, where "Hide completed" no longer hides it, so the
        // user is told they still owe something they have done.
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var early = await SeedMergeable(db, userId, DateTimeOffset.UtcNow.AddMinutes(-5), 1000, "Hello");
        var later = await SeedMergeable(db, userId, DateTimeOffset.UtcNow, 2000, "World");
        var doneAt = DateTimeOffset.UtcNow.AddMinutes(-2);
        db.RecordingActions.Add(new RecordingAction
        {
            Id = Guid.NewGuid(), RecordingId = later.Id, Text = "Book the room", Ordinal = 0,
            Completed = true, CompletedAt = doneAt,
        });
        db.RecordingActions.Add(new RecordingAction
        {
            Id = Guid.NewGuid(), RecordingId = later.Id, Text = "Chase the invoice", Ordinal = 1,
        });
        await db.SaveChangesAsync();

        await Build(db, userId, new FakeJobQueue()).Merge(new MergeRecordingsRequest([later.Id, early.Id]));

        var moved = await db.RecordingActions.Where(a => a.RecordingId == early.Id).ToListAsync();
        var done = moved.Single(a => a.Text == "Book the room");
        Assert.True(done.Completed);
        // The date travels with the tick. A completed action carrying no date reads as finished at no
        // particular time, and the panel shows a tick with nothing beside it.
        Assert.Equal(doneAt, done.CompletedAt);
        // And an action nobody ticked must not arrive completed - the copy has to carry the real value,
        // not simply default everything to done.
        var open = moved.Single(a => a.Text == "Chase the invoice");
        Assert.False(open.Completed);
        Assert.Null(open.CompletedAt);
    }

    [Fact]
    public async Task Merge_IntoEarliest_BuildsMergedTranscript_SetsMerging_AndEnqueuesJob()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var queue = new FakeJobQueue();
        // 'later' is selected first but 'early' (older) must become the survivor.
        var later = await SeedMergeable(db, userId, DateTimeOffset.UtcNow, 2000, "World");
        var early = await SeedMergeable(db, userId, DateTimeOffset.UtcNow.AddMinutes(-5), 1000, "Hello");
        var controller = Build(db, userId, queue);

        var result = await controller.Merge(new MergeRecordingsRequest([later.Id, early.Id]));

        Assert.IsType<AcceptedResult>(result);

        // Survivor = earliest; gets a new (v2) transcription whose segments are laid end-to-end.
        var survivor = (await db.Recordings.FindAsync(early.Id))!;
        Assert.Equal(RecordingStatus.Merging, survivor.Status);
        var merged = await db.Transcriptions.Where(t => t.RecordingId == early.Id).OrderByDescending(t => t.Version).FirstAsync();
        Assert.Equal(2, merged.Version);
        var segs = await db.Segments.Where(s => s.TranscriptionId == merged.Id).OrderBy(s => s.Ordinal).ToListAsync();
        Assert.Equal(["Hello", "World"], segs.Select(s => s.Original));
        Assert.Equal(0, segs[0].StartMs);
        Assert.Equal(1000, segs[1].StartMs); // shifted by the survivor's 1000 ms duration
        Assert.Equal(["S1-SPEAKER_00", "S2-SPEAKER_00"], segs.Select(s => s.SpeakerLabel));

        var job = Assert.Single(queue.AudioMergeEnqueued);
        Assert.Equal(early.Id, job.RecordingId);
        Assert.Equal([early.BlobKey, later.BlobKey], job.BlobKeys); // chronological
        Assert.Equal([later.Id], job.DeleteRecordingIds);           // only the non-survivors
        Assert.StartsWith($"{userId}/{early.Id}-merged-", job.OutputKey);
    }

    // ---- apply meeting type ----

    private static async Task<(Guid recId, Guid trId)> SeedRecWithTranscription(DiarizDbContext db, Guid userId)
    {
        var rec = new Recording { Id = Guid.NewGuid(), UserId = userId, BlobKey = "k", Status = RecordingStatus.Summarized };
        var tr = new Transcription { Id = Guid.NewGuid(), RecordingId = rec.Id, Model = "w", Version = 1 };
        db.AddRange(rec, tr);
        await db.SaveChangesAsync();
        return (rec.Id, tr.Id);
    }

    private static Guid AddPlatformType(DiarizDbContext db)
    {
        var t = new MeetingType
        {
            Id = Guid.NewGuid(), UserId = null, GroupName = "Standard", Title = "Cadence",
            Icon = "refresh", Color = "#F09300",
        };
        db.MeetingTypes.Add(t);
        db.SaveChanges();
        return t.Id;
    }

    [Fact]
    public async Task ApplyMeetingType_SetsType_AndEnqueuesMinutes()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var (recId, trId) = await SeedRecWithTranscription(db, userId);
        var typeId = AddPlatformType(db);
        var queue = new FakeJobQueue();

        var result = await Build(db, userId, queue).ApplyMeetingType(recId, new ApplyMeetingTypeRequest(typeId));

        Assert.IsType<AcceptedResult>(result);
        Assert.Equal(typeId, (await db.Recordings.FindAsync(recId))!.MeetingTypeId);
        Assert.Equal(trId, Assert.Single(queue.MeetingMinutesEnqueued).TranscriptionId);
    }

    [Fact]
    public async Task ApplyMeetingType_Null_ResetsToDefault_AndEnqueues()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var (recId, _) = await SeedRecWithTranscription(db, userId);
        (await db.Recordings.FindAsync(recId))!.MeetingTypeId = AddPlatformType(db);
        await db.SaveChangesAsync();
        var queue = new FakeJobQueue();

        var result = await Build(db, userId, queue).ApplyMeetingType(recId, new ApplyMeetingTypeRequest(null));

        Assert.IsType<AcceptedResult>(result);
        Assert.Null((await db.Recordings.FindAsync(recId))!.MeetingTypeId);
        Assert.Single(queue.MeetingMinutesEnqueued);
    }

    [Fact]
    public async Task ApplyMeetingType_UnusableType_ReturnsNotFound_AndDoesNotEnqueue()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var (recId, _) = await SeedRecWithTranscription(db, userId);
        // A Personal type owned by someone else.
        var other = new MeetingType
        {
            Id = Guid.NewGuid(), UserId = Guid.NewGuid(), GroupName = "G", Title = "T",
            Icon = "document", Color = "#5C6BC0",
        };
        db.MeetingTypes.Add(other);
        await db.SaveChangesAsync();
        var queue = new FakeJobQueue();

        var result = await Build(db, userId, queue).ApplyMeetingType(recId, new ApplyMeetingTypeRequest(other.Id));

        Assert.IsType<NotFoundResult>(result);
        Assert.Empty(queue.MeetingMinutesEnqueued);
        Assert.Null((await db.Recordings.FindAsync(recId))!.MeetingTypeId);
    }

    [Fact]
    public async Task ApplyMeetingType_NotOwnedRecording_ReturnsNotFound()
    {
        using var db = TestDb.Create();
        var (recId, _) = await SeedRecWithTranscription(db, Guid.NewGuid()); // owned by someone else
        var result = await Build(db, Guid.NewGuid(), new FakeJobQueue())
            .ApplyMeetingType(recId, new ApplyMeetingTypeRequest(null));
        Assert.IsType<NotFoundResult>(result);
    }

    // ---- Pinned transcription language ----
    //
    // Whisper detects the spoken language from the opening of the audio. A short or quiet recording can
    // come back as a language nobody spoke - a 2 m English test recording was detected as Welsh - and the
    // transcript is then aligned (or not) for the wrong language. Pinning it removes the guess.

    [Fact]
    public async Task Retranscribe_WithLanguage_PersistsItAndCarriesItInTheJob()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var queue = new FakeJobQueue();
        var rec = await SeedRecording(db, userId, versions: 1);
        var controller = Build(db, userId, queue);

        await controller.Retranscribe(rec.Id, new RetranscribeRequest(Model: null, Language: new LanguageChoice("en")));

        Assert.Equal("en", (await db.Recordings.FindAsync(rec.Id))!.TranscriptionLanguage);
        Assert.Equal("en", Assert.Single(queue.Enqueued).Language);
    }

    /// <summary>The job carries a Whisper code, not the platform's BCP-47 tag: the worker passes it
    /// straight to Whisper, which would not recognise "pt-BR".</summary>
    [Fact]
    public async Task Retranscribe_WithRegionalLanguage_SendsTheWhisperCodeToTheWorker()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var queue = new FakeJobQueue();
        var rec = await SeedRecording(db, userId, versions: 1);

        await Build(db, userId, queue)
            .Retranscribe(rec.Id, new RetranscribeRequest(Model: null, Language: new LanguageChoice("pt-BR")));

        Assert.Equal("pt-BR", (await db.Recordings.FindAsync(rec.Id))!.TranscriptionLanguage); // stored as chosen
        Assert.Equal("pt", Assert.Single(queue.Enqueued).Language);                            // sent as Whisper knows it
    }

    /// <summary>Tri-state, like the speaker hints: a present choice with a null code means "go back to
    /// auto-detect", which is how a user undoes a wrong pin.</summary>
    [Fact]
    public async Task Retranscribe_WithNullLanguageCode_ClearsThePinAndAutoDetects()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var queue = new FakeJobQueue();
        var rec = await SeedRecording(db, userId, versions: 1);
        rec.TranscriptionLanguage = "de";
        await db.SaveChangesAsync();

        await Build(db, userId, queue)
            .Retranscribe(rec.Id, new RetranscribeRequest(Model: null, Language: new LanguageChoice(null)));

        Assert.Null((await db.Recordings.FindAsync(rec.Id))!.TranscriptionLanguage);
        Assert.Null(Assert.Single(queue.Enqueued).Language);
    }

    [Fact]
    public async Task Retranscribe_WithoutLanguage_PreservesTheExistingPin()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var queue = new FakeJobQueue();
        var rec = await SeedRecording(db, userId, versions: 1);
        rec.TranscriptionLanguage = "de";
        await db.SaveChangesAsync();

        // No Language object - the list/menu re-transcribe must not wipe the recording's pin.
        await Build(db, userId, queue).Retranscribe(rec.Id, new RetranscribeRequest(Model: null));

        Assert.Equal("de", (await db.Recordings.FindAsync(rec.Id))!.TranscriptionLanguage);
        Assert.Equal("de", Assert.Single(queue.Enqueued).Language);
    }

    [Fact]
    public async Task Retranscribe_WithUnsupportedLanguage_ReturnsBadRequest()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var queue = new FakeJobQueue();
        var rec = await SeedRecording(db, userId, versions: 1);

        var result = await Build(db, userId, queue)
            .Retranscribe(rec.Id, new RetranscribeRequest(Model: null, Language: new LanguageChoice("cy")));

        Assert.IsType<BadRequestObjectResult>(result);
        Assert.Empty(queue.Enqueued);
        Assert.Null((await db.Recordings.FindAsync(rec.Id))!.TranscriptionLanguage);
    }

    /// <summary>A user who always records in one language sets it once in their preferences; every
    /// recording they make is then pinned without touching each one.</summary>
    [Fact]
    public async Task Enqueue_UsesTheOwnersDefaultLanguage_WhenTheRecordingHasNoPin()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var queue = new FakeJobQueue();
        var rec = await SeedRecording(db, userId, versions: 1);
        db.UserSettings.Add(new UserSettings { UserId = userId, TranscriptionLanguage = "de" });
        await db.SaveChangesAsync();

        await Build(db, userId, queue).Retranscribe(rec.Id, new RetranscribeRequest(Model: null));

        Assert.Equal("de", Assert.Single(queue.Enqueued).Language);
        // The default is not copied onto the recording: changing the preference later must still apply.
        Assert.Null((await db.Recordings.FindAsync(rec.Id))!.TranscriptionLanguage);
    }

    [Fact]
    public async Task Enqueue_PrefersTheRecordingsOwnLanguageOverTheOwnersDefault()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var queue = new FakeJobQueue();
        var rec = await SeedRecording(db, userId, versions: 1);
        rec.TranscriptionLanguage = "fr";
        db.UserSettings.Add(new UserSettings { UserId = userId, TranscriptionLanguage = "de" });
        await db.SaveChangesAsync();

        await Build(db, userId, queue).Retranscribe(rec.Id, new RetranscribeRequest(Model: null));

        Assert.Equal("fr", Assert.Single(queue.Enqueued).Language);
    }

    [Fact]
    public async Task Enqueue_LeavesTheLanguageUnsetWhenNeitherTheRecordingNorTheOwnerPinsOne()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var queue = new FakeJobQueue();
        var rec = await SeedRecording(db, userId, versions: 1);

        await Build(db, userId, queue).Retranscribe(rec.Id, new RetranscribeRequest(Model: null));

        Assert.Null(Assert.Single(queue.Enqueued).Language);
    }

    /// <summary>The detail payload has to report the pin, or the re-transcribe dialog cannot show what is
    /// currently set and would silently offer "auto-detect" over a pinned recording.</summary>
    [Fact]
    public async Task Get_ReportsThePinnedTranscriptionLanguage()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        var rec = await SeedRecording(db, userId, versions: 1);
        rec.TranscriptionLanguage = "es";
        await db.SaveChangesAsync();

        var res = await Build(db, userId, new FakeJobQueue()).Get(rec.Id);

        Assert.Equal("es", res.Value!.TranscriptionLanguage);
    }
}
