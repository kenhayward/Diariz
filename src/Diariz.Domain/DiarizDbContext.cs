using Diariz.Domain.Entities;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Diariz.Domain;

public class DiarizDbContext(DbContextOptions<DiarizDbContext> options)
    : IdentityDbContext<ApplicationUser, IdentityRole<Guid>, Guid>(options)
{
    /// <summary>Splits collection Includes into one statement each, app-wide.
    ///
    /// Several entities hang collections off <c>Recording</c> - Speakers, Actions, Tags, and Transcriptions
    /// with their Segments - and EF's default single-query mode returns the CARTESIAN PRODUCT of every
    /// sibling collection an <c>Include</c> chain names. The results are identical either way, because EF
    /// de-duplicates the product back into the right object graph, so this is invisible in behaviour and in
    /// any results-based test. It shows up only as row count and sort spill: measured on production, one
    /// recording detail query returned 104,720 rows for 334 rows of real data and spilled 207 MB to disk
    /// (0.228.2), and an MCP read of the same recording returned 517,825 rows and spilled 1.97 GB (0.228.3).
    /// It compounds rather than plateauing, because the row count is a product - every action item extracted
    /// onto a recording multiplies the whole result again.
    ///
    /// That was fixed twice by hand, site by site, and both times the audit missed sites: nine of them across
    /// six files, found only when production traffic happened to hit one. So the default is inverted here
    /// instead of relying on anyone remembering <c>.AsSplitQuery()</c> on the next query they write.
    ///
    /// <para><b>Why here and not at <c>AddDbContext</c>:</b> there are a dozen <c>UseNpgsql</c> call sites
    /// across <c>Program.cs</c>, the design-time factory and the test suite. "Remember to add it at every call
    /// site" is precisely the failure mode this is meant to end. <c>OnConfiguring</c> runs for every context
    /// however its options were built.</para>
    ///
    /// <para><b>The trade-off:</b> split queries run as separate statements with no shared snapshot, so a
    /// collection could in principle be read either side of a concurrent write. Every read here is a user
    /// reading their own recording, so that window is theoretical; the alternative was gigabyte sort spills
    /// that were demonstrably not. A query that genuinely needs one statement can still opt out with
    /// <c>.AsSingleQuery()</c>.</para>
    ///
    /// <para>Guarded on the provider being relational: the unit-test suite runs on the in-memory provider,
    /// where <c>UseNpgsql</c> would register a second provider and throw. Same reasoning as the
    /// <c>Database.IsNpgsql()</c> guards in <see cref="OnModelCreating"/>.</para></summary>
    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        base.OnConfiguring(optionsBuilder);

        if (optionsBuilder.Options.Extensions.OfType<RelationalOptionsExtension>().Any())
            optionsBuilder.UseNpgsql(o => o.UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery));
    }

    public DbSet<Recording> Recordings => Set<Recording>();
    public DbSet<RecordingChunk> RecordingChunks => Set<RecordingChunk>();
    public DbSet<Transcription> Transcriptions => Set<Transcription>();
    public DbSet<Segment> Segments => Set<Segment>();
    public DbSet<TranscriptChunk> TranscriptChunks => Set<TranscriptChunk>();
    public DbSet<Speaker> Speakers => Set<Speaker>();
    public DbSet<Summary> Summaries => Set<Summary>();
    public DbSet<MeetingMinutes> MeetingMinutes => Set<MeetingMinutes>();
    public DbSet<UserSettings> UserSettings => Set<UserSettings>();
    public DbSet<Section> Sections => Set<Section>();
    public DbSet<SectionSummary> SectionSummaries => Set<SectionSummary>();
    public DbSet<SectionMinutes> SectionMinutes => Set<SectionMinutes>();
    public DbSet<SectionAttachment> SectionAttachments => Set<SectionAttachment>();
    public DbSet<ChatSession> ChatSessions => Set<ChatSession>();
    /// <summary>The people directory. Backed by the <c>SpeakerProfiles</c> table - see the mapping note in
    /// <c>OnModelCreating</c> for why the table name did not follow the rename.</summary>
    public DbSet<Person> People => Set<Person>();
    public DbSet<VoiceSample> VoiceSamples => Set<VoiceSample>();
    public DbSet<SpeakerIdentityDecision> SpeakerIdentityDecisions => Set<SpeakerIdentityDecision>();
    public DbSet<RecordingAction> RecordingActions => Set<RecordingAction>();
    public DbSet<RecordingTag> RecordingTags => Set<RecordingTag>();
    public DbSet<MeetingNote> MeetingNotes => Set<MeetingNote>();
    public DbSet<MeetingScreenshot> MeetingScreenshots => Set<MeetingScreenshot>();
    public DbSet<Attachment> Attachments => Set<Attachment>();
    public DbSet<RecordingCalendarLink> RecordingCalendarLinks => Set<RecordingCalendarLink>();
    public DbSet<IcsCalendarSource> IcsCalendarSources => Set<IcsCalendarSource>();
    public DbSet<OutlookCalendarSource> OutlookCalendarSources => Set<OutlookCalendarSource>();
    public DbSet<OutlookCalendarEvent> OutlookCalendarEvents => Set<OutlookCalendarEvent>();
    public DbSet<PlatformSettings> PlatformSettings => Set<PlatformSettings>();

    // ---- Platform LLM model management (0.221.0) ----
    public DbSet<LlmModel> LlmModels => Set<LlmModel>();
    public DbSet<LlmModelParameters> LlmModelParameters => Set<LlmModelParameters>();
    public DbSet<LlmCallAssignment> LlmCallAssignments => Set<LlmCallAssignment>();
    public DbSet<McpAccessToken> McpAccessTokens => Set<McpAccessToken>();
    public DbSet<ApiAccessToken> ApiAccessTokens => Set<ApiAccessToken>();
    public DbSet<MeetingType> MeetingTypes => Set<MeetingType>();
    public DbSet<MeetingTypeFormula> MeetingTypeFormulas => Set<MeetingTypeFormula>();
    public DbSet<UserGroup> UserGroups => Set<UserGroup>();
    public DbSet<UserGroupMember> UserGroupMembers => Set<UserGroupMember>();
    public DbSet<Room> Rooms => Set<Room>();
    public DbSet<RoomMember> RoomMembers => Set<RoomMember>();
    public DbSet<RoomRecording> RoomRecordings => Set<RoomRecording>();
    public DbSet<Formula> Formulas => Set<Formula>();
    public DbSet<FormulaResult> FormulaResults => Set<FormulaResult>();
    public DbSet<SectionFormulaResult> SectionFormulaResults => Set<SectionFormulaResult>();
    public DbSet<FormulaSubscription> FormulaSubscriptions => Set<FormulaSubscription>();
    public DbSet<WebhookSubscription> Webhooks => Set<WebhookSubscription>();
    public DbSet<WebhookDelivery> WebhookDeliveries => Set<WebhookDelivery>();
    public DbSet<WorkflowSignal> WorkflowSignals => Set<WorkflowSignal>();
    public DbSet<FormulaWorkflowSignal> FormulaWorkflowSignals => Set<FormulaWorkflowSignal>();
    public DbSet<Feedback> Feedback => Set<Feedback>();
    public DbSet<LlmCall> LlmCalls => Set<LlmCall>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);

        // OAuth 2.1 authorization-server tables (applications/authorizations/scopes/tokens) for the MCP web
        // connector. Provider-agnostic (plain relational columns, no vector) so it stays outside the Npgsql
        // guard below and loads under the in-memory test provider too.
        builder.UseOpenIddict();

        // Platform authority: a user's permissions are the union of the flags on the groups they belong to.
        // Provider-agnostic (no vector, no Postgres-only types), so it stays outside the Npgsql guard below.
        builder.Entity<UserGroup>(e =>
        {
            e.Property(g => g.Name).HasMaxLength(128).IsRequired();
            e.HasIndex(g => g.Name).IsUnique();
        });

        builder.Entity<UserGroupMember>(e =>
        {
            e.HasKey(m => new { m.GroupId, m.UserId });
            e.HasOne(m => m.Group).WithMany(g => g.Members)
                .HasForeignKey(m => m.GroupId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(m => m.User).WithMany()
                .HasForeignKey(m => m.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        // Rooms: the workspace a recording, folder, voiceprint or chat belongs to. Provider-agnostic config
        // here; the two filtered unique indexes are relational-only and live in the Npgsql block below.
        builder.Entity<Room>(e =>
        {
            e.Property(r => r.Name).HasMaxLength(128).IsRequired();
            e.HasOne(r => r.Owner).WithMany()
                .HasForeignKey(r => r.OwnerUserId)
                // A deleted user ORPHANS their personal room; its recordings survive in shared rooms.
                .OnDelete(DeleteBehavior.SetNull);
        });

        builder.Entity<RoomMember>(e =>
        {
            e.HasKey(m => new { m.RoomId, m.PrincipalType, m.PrincipalId });
            e.HasOne(m => m.Room).WithMany(r => r.Members)
                .HasForeignKey(m => m.RoomId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(m => new { m.PrincipalType, m.PrincipalId });
        });

        // The placement of a recording in a room. The folder (SectionId) belongs to the placement, so the same
        // recording can sit in different folders in different rooms.
        builder.Entity<RoomRecording>(e =>
        {
            e.HasKey(p => new { p.RoomId, p.RecordingId });
            e.HasOne(p => p.Room).WithMany()
                .HasForeignKey(p => p.RoomId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(p => p.Recording).WithMany()
                .HasForeignKey(p => p.RecordingId).OnDelete(DeleteBehavior.Cascade);
            // Deleting a folder ungroups its recordings; it never removes them from the room.
            e.HasOne(p => p.Section).WithMany()
                .HasForeignKey(p => p.SectionId).OnDelete(DeleteBehavior.SetNull);
            e.HasIndex(p => new { p.RoomId, p.SectionId });
        });

        // The vector column and pgvector extension only exist on Postgres. Under other
        // providers (e.g. the EF in-memory provider used by unit tests) the embedding is
        // unmapped — it is unused before Milestone 3 anyway.
        var isNpgsql = Database.IsNpgsql();

        // pgvector extension; embedding dimension is for typical local embedding models
        // (e.g. nomic-embed-text = 768). Adjust the migration if a different model is chosen.
        if (isNpgsql)
            builder.HasPostgresExtension("vector");

        // Filtered unique indexes are relational-only, so the in-memory test provider never sees them.
        if (isNpgsql)
        {
            // One personal room per user, and any number of orphaned ones (OwnerUserId null).
            builder.Entity<Room>()
                .HasIndex(r => r.OwnerUserId)
                .IsUnique()
                .HasFilter("\"OwnerUserId\" IS NOT NULL");

            // Shared room names are identifiers; personal room names are display labels (the owner's name),
            // and two users may legitimately share a name.
            builder.Entity<Room>()
                .HasIndex(r => r.Name)
                .IsUnique()
                .HasFilter("\"Kind\" = 1");

            // Exactly one main room per recording. Two would be unrepresentable, not merely wrong.
            builder.Entity<RoomRecording>()
                .HasIndex(p => p.RecordingId)
                .IsUnique()
                .HasFilter("\"IsMainRoom\"");

            // A main placement is nobody's share: you cannot share a recording into its own home.
            builder.Entity<RoomRecording>()
                .ToTable(t => t.HasCheckConstraint(
                    "CK_RoomRecordings_MainRoomHasNoSharer",
                    "NOT \"IsMainRoom\" OR (\"SharedByUserId\" IS NULL AND \"SharedAt\" IS NULL)"));
        }

        builder.Entity<Recording>(e =>
        {
            e.HasIndex(r => new { r.UserId, r.CreatedAt });
            // Calendar matching and the Calendar tab's day grouping span from StartedAt, so give them an index
            // rather than making them scan the CreatedAt one and re-sort.
            e.HasIndex(r => new { r.UserId, r.StartedAt });
            e.Ignore(r => r.HasAudio); // computed from AudioDeletedAt, not stored
            e.Ignore(r => r.IsAudioProtected); // computed from AudioProtectedAt, not stored
            e.Property(r => r.Title).HasMaxLength(512);
            e.Property(r => r.Name).HasMaxLength(512);
            // The AI-step flags are real column defaults of true, so the migration that adds them leaves every
            // existing recording (and its re-transcriptions) processed exactly as before. The sentinel is true,
            // not the CLR default false: EF omits a column on INSERT only when the value equals the sentinel, so
            // a recording that opted out (false) is always written and never silently turned back on by the
            // store default - the trap issue #680 hit with RecordingPlacementMode.
            ProcessingFlag(e.Property(r => r.AutoGenerateSummary));
            ProcessingFlag(e.Property(r => r.AutoGenerateMinutes));
            ProcessingFlag(e.Property(r => r.AutoExtractActions));
            ProcessingFlag(e.Property(r => r.AutoExtractTags));
            ProcessingFlag(e.Property(r => r.AutoGenerateEmbeddings));
            e.HasMany(r => r.Transcriptions)
                .WithOne(t => t.Recording!)
                .HasForeignKey(t => t.RecordingId)
                .OnDelete(DeleteBehavior.Cascade);
            e.HasMany(r => r.Speakers)
                .WithOne(s => s.Recording!)
                .HasForeignKey(s => s.RecordingId)
                .OnDelete(DeleteBehavior.Cascade);
            e.HasMany(r => r.Actions)
                .WithOne(a => a.Recording!)
                .HasForeignKey(a => a.RecordingId)
                .OnDelete(DeleteBehavior.Cascade);
            e.HasMany(r => r.Tags)
                .WithOne(t => t.Recording!)
                .HasForeignKey(t => t.RecordingId)
                .OnDelete(DeleteBehavior.Cascade);
            e.HasMany(r => r.Attachments)
                .WithOne(a => a.Recording!)
                .HasForeignKey(a => a.RecordingId)
                .OnDelete(DeleteBehavior.Cascade);
            // The recording's folder lives on its RoomRecording placement now, not on the recording. Deleting a
            // section ungroups the placement (RoomRecording.SectionId is ON DELETE SET NULL).
            // 1:1 calendar link, shared primary key; cascade-deleted with the recording.
            e.HasOne(r => r.CalendarLink)
                .WithOne(l => l.Recording!)
                .HasForeignKey<RecordingCalendarLink>(l => l.RecordingId)
                .OnDelete(DeleteBehavior.Cascade);
            // Chosen meeting type; deleting the type drops recordings back to the General default (SetNull).
            e.HasOne(r => r.MeetingType)
                .WithMany()
                .HasForeignKey(r => r.MeetingTypeId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        builder.Entity<RecordingCalendarLink>(e =>
        {
            e.HasKey(l => l.RecordingId);
            e.Property(l => l.EventId).HasMaxLength(1024);
            e.Property(l => l.CalendarId).HasMaxLength(1024);
            e.Property(l => l.SeriesId).HasMaxLength(1024);
            e.Property(l => l.Summary).HasMaxLength(1024);
            e.Property(l => l.HtmlLink).HasMaxLength(2048);
            e.Property(l => l.Color).HasMaxLength(32);
        });

        builder.Entity<Section>(e =>
        {
            e.HasIndex(s => new { s.UserId, s.Name });
            e.HasIndex(s => new { s.RoomId, s.Name });
            e.Property(s => s.Name).HasMaxLength(128);
            // Explicit cascade so deleting a user removes their sections (the FK was only implicit before).
            e.HasOne(s => s.User)
                .WithMany()
                .HasForeignKey(s => s.UserId)
                .OnDelete(DeleteBehavior.Cascade);
            // RoomId is a plain column for now (no FK / navigation): the Rooms FK + cascade land in the phase
            // that drops UserId, once every fixture sets a room. Until then a bad RoomId can't break section
            // seeding across the whole suite mid-migration.
            // Self-referential parent for one level of nesting. Deleting a parent cascades to its
            // sub-sections; each sub-section's recordings then drop to Ungrouped via the SetNull FK above.
            e.HasOne(s => s.Parent)
                .WithMany(s => s.Children)
                .HasForeignKey(s => s.ParentId)
                .OnDelete(DeleteBehavior.Cascade);
            // Folder-level LLM artifacts, 1:1, cascade-deleted with the section (and, transitively, with a
            // parent section). Provider-agnostic (no vector/jsonb), so kept outside the Npgsql guard.
            e.HasOne(s => s.Summary)
                .WithOne(x => x.Section!)
                .HasForeignKey<SectionSummary>(x => x.SectionId)
                .OnDelete(DeleteBehavior.Cascade);
            e.HasOne(s => s.Minutes)
                .WithOne(x => x.Section!)
                .HasForeignKey<SectionMinutes>(x => x.SectionId)
                .OnDelete(DeleteBehavior.Cascade);
            // Folder-direct attachments (many per folder), cascade-deleted with the section.
            e.HasMany(s => s.Attachments)
                .WithOne(a => a.Section!)
                .HasForeignKey(a => a.SectionId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<SectionMinutes>(e =>
        {
            // The folder's chosen template; deleting the type falls back to the General default (SetNull).
            e.HasOne(m => m.MeetingType)
                .WithMany()
                .HasForeignKey(m => m.MeetingTypeId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        builder.Entity<RecordingAction>(e =>
        {
            e.HasIndex(a => new { a.RecordingId, a.Ordinal });
        });

        // Tag-cloud tags: LLM suggestions plus the tags the user adopted (see RecordingTagStatus). Plain
        // columns only (no vector/jsonb), so the entity itself stays outside the Npgsql guard and loads
        // under the in-memory test provider.
        builder.Entity<RecordingTag>(e =>
        {
            e.HasIndex(t => new { t.RecordingId, t.Ordinal });
            e.Property(t => t.Tag).HasMaxLength(64);
        });

        // One row per tag per recording, case-insensitively: promotion flips an existing suggestion rather
        // than inserting, so a duplicate here means a race between two room members. A functional index on
        // lower(Tag) is Postgres-only, hence the guard - the in-memory provider cannot enforce it, which is
        // why RecordingTagStatusIntegrationTests covers it instead.
        if (Database.IsNpgsql())
        {
            // The NAME is load-bearing, not cosmetic. EF cannot express a functional index, so the model
            // declares it on (RecordingId, Tag) while the AddRecordingTagStatus migration creates the real
            // thing on (RecordingId, lower("Tag")) in raw SQL, deliberately sharing this name. The model
            // snapshot therefore describes an index the database does not have, and that is the accepted
            // trade: do NOT rename this or "correct" it to match the snapshot. A future migration that
            // touches the Tag column may emit a DropIndex/CreateIndex pair from the model definition here,
            // which would silently downgrade the functional index to a plain unique one on the raw text and
            // let "Metadata" and "metadata" coexist on one recording again - review any generated migration
            // that mentions this name and re-create it with the raw SQL. What catches the downgrade is
            // RecordingTagStatusIntegrationTests.CaseVariantDuplicate_OnTheSameRecording_IsRejected.
            builder.Entity<RecordingTag>()
                .HasIndex(t => new { t.RecordingId, t.Tag })
                .HasDatabaseName("IX_RecordingTags_RecordingId_TagLower")
                .IsUnique();
        }

        builder.Entity<MeetingNote>(e =>
        {
            e.HasIndex(n => new { n.RecordingId, n.Ordinal });
            e.HasIndex(n => new { n.UserId, n.CalendarId, n.EventId });
            e.Property(n => n.Text).HasMaxLength(2048);
            e.Property(n => n.CalendarId).HasMaxLength(256);
            e.Property(n => n.EventId).HasMaxLength(256);
            e.HasOne(n => n.User).WithMany().HasForeignKey(n => n.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(n => n.Recording).WithMany().HasForeignKey(n => n.RecordingId).OnDelete(DeleteBehavior.Cascade);
        });

        // Screen captures taken during a recording from the desktop client. Provider-agnostic (plain
        // columns, no vector/jsonb), so it stays outside the Npgsql guard and loads under the in-memory
        // test provider too.
        builder.Entity<MeetingScreenshot>(e =>
        {
            e.HasIndex(s => new { s.RecordingId, s.CapturedAtMs });
            e.Property(s => s.BlobKey).HasMaxLength(512);
            e.Property(s => s.ThumbBlobKey).HasMaxLength(512);
            e.HasOne(s => s.User).WithMany().HasForeignKey(s => s.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(s => s.Recording).WithMany().HasForeignKey(s => s.RecordingId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<Attachment>(e =>
        {
            e.HasIndex(a => new { a.RecordingId, a.Ordinal });
            e.Property(a => a.Name).HasMaxLength(512);
        });

        // Slices of a capture still in progress. Provider-agnostic (plain columns), so it stays outside
        // the Npgsql guard and loads under the in-memory test provider too. The unique index is what
        // makes the chunk upload idempotent - a retried sequence collides rather than duplicating - so
        // it is load-bearing behaviour, not a tidiness constraint.
        builder.Entity<RecordingChunk>(e =>
        {
            e.HasIndex(c => new { c.RecordingId, c.Sequence }).IsUnique();
            e.Property(c => c.BlobKey).HasMaxLength(512);
            e.HasOne(c => c.Recording).WithMany(r => r.Chunks)
                .HasForeignKey(c => c.RecordingId).OnDelete(DeleteBehavior.Cascade);
        });

        // Folder-direct attachments. Provider-agnostic (plain columns, no vector/jsonb), so it stays outside
        // the Npgsql guard and loads under the in-memory test provider too.
        builder.Entity<SectionAttachment>(e =>
        {
            e.HasIndex(a => new { a.SectionId, a.Ordinal });
            e.HasIndex(a => a.UploadedByUserId);
            e.Property(a => a.Name).HasMaxLength(512);
        });

        // Saved template + chosen context, run over a recording to produce a Markdown result. Personal formulas
        // have an OwnerUserId; Platform/Diariz scopes have none. Provider-agnostic (plain columns) apart from
        // ContentJson, so it otherwise stays outside the Npgsql guard and loads under the in-memory test provider.
        builder.Entity<Formula>(e =>
        {
            e.Property(f => f.Name).HasMaxLength(256);
            e.Property(f => f.Description).HasMaxLength(1024);
            e.Property(f => f.Enabled).HasDefaultValue(true);
            // jsonb on Postgres, plain text elsewhere - same treatment as MeetingType.ContentJson.
            if (isNpgsql)
                e.Property(f => f.ContentJson).HasColumnType("jsonb");
            // Cascade: a Personal formula belongs to its owner, so deleting the account deletes it. Platform/
            // Diariz formulas have a null OwnerUserId and are unaffected. This is the only cascade path from
            // User to Formula, so there is no conflict.
            e.HasOne(f => f.Owner)
                .WithMany()
                .HasForeignKey(f => f.OwnerUserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // A subscriber's live link to a shared Personal formula. Two cascade paths (formula + user) are safe
        // on Postgres (see the FormulaResult block). Unique per (FormulaId, UserId) so a user can't add the
        // same formula twice; the controller is also idempotent.
        builder.Entity<FormulaSubscription>(e =>
        {
            e.HasIndex(s => new { s.FormulaId, s.UserId }).IsUnique();
            e.HasOne(s => s.Formula).WithMany()
                .HasForeignKey(s => s.FormulaId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(s => s.User).WithMany()
                .HasForeignKey(s => s.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        // The Markdown document produced by running a Formula over a recording. Cascades with the recording;
        // SET NULL (not deleted) when its source Formula is later removed. Provider-agnostic (plain columns).
        builder.Entity<FormulaResult>(e =>
        {
            e.HasIndex(r => new { r.RecordingId, r.Ordinal });
            e.Property(r => r.Name).HasMaxLength(256);
            e.HasOne(r => r.Recording)
                .WithMany()
                .HasForeignKey(r => r.RecordingId)
                .OnDelete(DeleteBehavior.Cascade);
            e.HasOne(r => r.Formula)
                .WithMany()
                .HasForeignKey(r => r.FormulaId)
                .OnDelete(DeleteBehavior.SetNull);
            // SetNull, not Cascade: a result authored by user A can live on user B's shared recording. If A's
            // account is deleted we keep B's document and merely drop the attribution (CreatedByUserId is
            // nullable). Postgres permits multiple cascade paths, so this is a deliberate retention choice,
            // not a workaround for a path conflict.
            e.HasOne(r => r.CreatedBy)
                .WithMany()
                .HasForeignKey(r => r.CreatedByUserId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        // The Markdown document produced by running a Formula over a folder (section). Cascades with the
        // section (deleting a folder removes its results); SET NULL (not deleted) when its source Formula is
        // later removed. Mirrors the FormulaResult block, section-scoped. Provider-agnostic (plain columns).
        builder.Entity<SectionFormulaResult>(e =>
        {
            e.HasIndex(r => new { r.SectionId, r.Ordinal });
            e.Property(r => r.Name).HasMaxLength(256);
            e.HasOne(r => r.Section)
                .WithMany()
                .HasForeignKey(r => r.SectionId)
                .OnDelete(DeleteBehavior.Cascade);
            e.HasOne(r => r.Formula)
                .WithMany()
                .HasForeignKey(r => r.FormulaId)
                .OnDelete(DeleteBehavior.SetNull);
            // SetNull, not Cascade: a result authored by user A can live on a folder shared with user B. If A's
            // account is deleted we keep the document and merely drop the attribution (CreatedByUserId is
            // nullable). Postgres permits multiple cascade paths, so this is a deliberate retention choice.
            e.HasOne(r => r.CreatedBy)
                .WithMany()
                .HasForeignKey(r => r.CreatedByUserId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        builder.Entity<ApplicationUser>(e =>
        {
            e.Property(u => u.FullName).HasMaxLength(256);
            // Default backfills existing rows on migration and any user created without an explicit quota.
            e.Property(u => u.QuotaBytes).HasDefaultValue(Entities.PlatformSettings.DefaultStarterQuotaBytes);
            // Google linkage: one Google identity maps to at most one user. Nullable, so multiple NULLs
            // (password-only accounts) coexist under a unique index in Postgres.
            e.Property(u => u.GoogleSubject).HasMaxLength(256);
            e.HasIndex(u => u.GoogleSubject).IsUnique();
            e.Property(u => u.PictureUrl).HasMaxLength(1024);
        });

        // Platform-wide settings: a single seeded row (Id = 1).
        builder.Entity<PlatformSettings>(e =>
        {
            e.Property(s => s.MinutesGenerationMode).HasDefaultValue(MinutesGenerationMode.SingleCall);
            e.Property(s => s.AutoDeleteAudioEnabled).HasDefaultValue(false);
            e.Property(s => s.AudioRetentionDays)
                .HasDefaultValue(Entities.PlatformSettings.DefaultAudioRetentionDays);
            e.Property(s => s.AudioDeletionTimeOfDay).HasDefaultValue(new TimeOnly(3, 0));
            e.Property(s => s.LlmTimeoutSeconds)
                .HasDefaultValue(Entities.PlatformSettings.DefaultLlmTimeoutSeconds);
            e.Property(s => s.LlmUsageLoggingEnabled).HasDefaultValue(true);
            e.Property(s => s.LlmUsageRetentionDays)
                .HasDefaultValue(Entities.PlatformSettings.DefaultLlmUsageRetentionDays);
            e.Property(s => s.LlmStreamUsageEnabled).HasDefaultValue(true);
            // Real column defaults, not the CLR zero EF would otherwise scaffold. A threshold of 0 matches
            // nothing at all, so a row that picked up the zero would silently switch identification off - and
            // restoring an older backup does exactly that, recreating the table from the dump and letting the
            // migration re-add these columns with their column default.
            e.Property(s => s.IdentificationThreshold)
                .HasDefaultValue(Entities.PlatformSettings.DefaultIdentificationThreshold);
            e.Property(s => s.IdentificationConfirmBand)
                .HasDefaultValue(Entities.PlatformSettings.DefaultIdentificationConfirmBand);
            e.Property(s => s.IdentificationMargin)
                .HasDefaultValue(Entities.PlatformSettings.DefaultIdentificationMargin);
            e.Property(s => s.IdentificationMinSpeechMs)
                .HasDefaultValue(Entities.PlatformSettings.DefaultIdentificationMinSpeechMs);
            // On by default, for the same reason as the thresholds above: a restored older backup must not
            // come back with live transcription silently switched off.
            e.Property(s => s.LiveTranscriptionEnabled).HasDefaultValue(true);
            e.HasData(new PlatformSettings
            {
                Id = Entities.PlatformSettings.SingletonId,
                StarterQuotaBytes = Entities.PlatformSettings.DefaultStarterQuotaBytes,
                MaxQuotaBytes = Entities.PlatformSettings.DefaultMaxQuotaBytes,
                MinutesGenerationMode = MinutesGenerationMode.SingleCall,
                AutoDeleteAudioEnabled = false,
                AudioRetentionDays = Entities.PlatformSettings.DefaultAudioRetentionDays,
                AudioDeletionTimeOfDay = new TimeOnly(3, 0),
                LlmTimeoutSeconds = Entities.PlatformSettings.DefaultLlmTimeoutSeconds,
            });
        });

        builder.Entity<Transcription>(e =>
        {
            e.HasIndex(t => new { t.RecordingId, t.Version }).IsUnique();
            e.HasMany(t => t.Segments)
                .WithOne(s => s.Transcription!)
                .HasForeignKey(s => s.TranscriptionId)
                .OnDelete(DeleteBehavior.Cascade);
            e.HasOne(t => t.Summary)
                .WithOne(s => s.Transcription!)
                .HasForeignKey<Summary>(s => s.TranscriptionId)
                .OnDelete(DeleteBehavior.Cascade);
            e.HasOne(t => t.MeetingMinutes)
                .WithOne(m => m.Transcription!)
                .HasForeignKey<MeetingMinutes>(m => m.TranscriptionId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<Segment>(e =>
        {
            e.HasIndex(s => new { s.TranscriptionId, s.Ordinal });
            if (isNpgsql)
            {
                e.Property(s => s.Embedding).HasColumnType("vector(768)");
                // jsonb on Postgres, plain text elsewhere - the same treatment as MeetingType.ContentJson.
                e.Property(s => s.WordsJson).HasColumnType("jsonb");
            }
            else
            {
                e.Ignore(s => s.Embedding);
            }
        });

        // Windowed retrieval chunks (Milestone 3 RAG). Provider-agnostic except the vector column, which is
        // Postgres-only (ignored under the in-memory test provider, like Segment.Embedding). The (UserId,
        // RecordingId) index backs the owner-scoped pre-filter; chunks cascade-delete with their transcription.
        builder.Entity<TranscriptChunk>(e =>
        {
            e.HasIndex(c => new { c.UserId, c.RecordingId });
            e.HasIndex(c => c.TranscriptionId);
            e.Property(c => c.SpeakerLabels).HasMaxLength(1024);
            e.HasOne(c => c.Transcription)
                .WithMany()
                .HasForeignKey(c => c.TranscriptionId)
                .OnDelete(DeleteBehavior.Cascade);
            if (isNpgsql)
            {
                e.Property(c => c.Embedding).HasColumnType("vector(768)");
                // ANN index for the semantic search arm. Without it every search sequentially scans every
                // chunk AND detoasts every vector: a vector(768) is 3,076 bytes and pgvector declares the
                // type STORAGE = external, so each embedding lives out-of-line and costs ~12 buffer reads
                // to reassemble before a single distance is computed (5,265 chunks measured at ~503 MB of
                // buffer traffic per query). See issue #594.
                //
                // The opclass MUST stay vector_cosine_ops: TranscriptSearch orders by <=> (cosine), and an
                // index built for a different operator is simply never used. m/ef_construction are pgvector's
                // defaults - the corpus is far from the scale where tuning them pays.
                //
                // HNSW is APPROXIMATE and pgvector POST-filters, so this index is only safe to plan onto when
                // the caller can see most of the corpus. TranscriptSearch decides that per query and fences
                // the planner off this index when it cannot - see BuildSemanticSql.
                e.HasIndex(c => c.Embedding)
                    .HasMethod("hnsw")
                    .HasOperators("vector_cosine_ops");
            }
            else
            {
                e.Ignore(c => c.Embedding);
            }
        });

        builder.Entity<SpeakerIdentityDecision>(e =>
        {
            // Read once per speaker on every re-scan, to skip a pair someone has already declined. Without
            // the index that is a sequential scan of the whole log inside a loop over every speaker.
            e.HasIndex(d => new { d.SpeakerId, d.PersonId });
            // Same column-naming exception as everywhere else that points at a person.
            e.Property(d => d.PersonId).HasColumnName("ProfileId");
            e.HasOne(d => d.Speaker)
                .WithMany()
                .HasForeignKey(d => d.SpeakerId)
                .OnDelete(DeleteBehavior.Cascade);
            e.HasOne(d => d.Person)
                .WithMany()
                .HasForeignKey(d => d.PersonId)
                .OnDelete(DeleteBehavior.Cascade);
            // Who decided is provenance; losing the account must not throw away the labelled pair.
            e.HasOne<ApplicationUser>()
                .WithMany()
                .HasForeignKey(d => d.DecidedByUserId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        builder.Entity<Speaker>(e =>
        {
            e.HasIndex(s => new { s.RecordingId, s.Label }).IsUnique();
            e.Property(s => s.DisplayName).HasMaxLength(256);
            // The CLR property is PersonId; the column stays "ProfileId" (see the Person mapping below).
            e.Property(s => s.PersonId).HasColumnName("ProfileId");
            if (isNpgsql)
                e.Property(s => s.Embedding).HasColumnType("vector(192)"); // ECAPA-TDNN dimension
            else
                e.Ignore(s => s.Embedding);
            e.Property(s => s.SuggestedPersonId).HasColumnName("SuggestedProfileId");
            // Deleting the person withdraws the suggestion rather than the speaker: the recording still has
            // that voice in it, it just no longer has anyone to suggest.
            e.HasOne<Person>()
                .WithMany()
                .HasForeignKey(s => s.SuggestedPersonId)
                .OnDelete(DeleteBehavior.SetNull);
            // Identifying a speaker links it to a person; deleting the person just unlinks (SetNull).
            e.HasOne(s => s.Person)
                .WithMany()
                .HasForeignKey(s => s.PersonId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        // The people directory. Platform-wide, and the voiceprint is optional: Embedding is nullable, so a
        // person added by hand (or one who opted out) is a first-class row. The centroid is a pgvector
        // column on Postgres; ignored under the in-memory test provider (matching is integration-tested).
        //
        // NAMING: the CLR type is Person but the table stays "SpeakerProfiles", and Person.CreatedByUserId
        // stays column "UserId". Renaming either would be a destructive rename, which forces a
        // MaintenanceController.CurrentFormat bump and hard-rejects every older backup archive with no
        // conversion path. Beware in raw SQL: "UserId" is who *enrolled* the person, "LinkedUserId" is the
        // account the person *is*. See docs/Data_Schema.md.
        builder.Entity<Person>(e =>
        {
            e.ToTable("SpeakerProfiles");
            e.Property(p => p.CreatedByUserId).HasColumnName("UserId");
            e.HasIndex(p => p.CreatedByUserId);
            e.HasIndex(p => p.Email);
            e.Property(p => p.Name).HasMaxLength(256);
            e.Property(p => p.Title).HasMaxLength(128);
            e.Property(p => p.CompanyName).HasMaxLength(256);
            e.Property(p => p.Email).HasMaxLength(256);
            e.Property(p => p.Phone).HasMaxLength(64);
            if (isNpgsql)
            {
                e.Property(p => p.Embedding).HasColumnType("vector(192)");
                // One account is one person. Filtered so the many unlinked people (clients, guests) do not
                // collide on null - same shape as the Room.OwnerUserId index above.
                e.HasIndex(p => p.LinkedUserId).IsUnique().HasFilter("\"LinkedUserId\" IS NOT NULL");
            }
            else
            {
                e.Ignore(p => p.Embedding);
            }

            // Both links cascade, matching what deleting a user has always done to their voiceprints. It is
            // also the honest GDPR answer: SetNull would leave an orphan row still holding the deleted
            // person's name, email and phone, which is the opposite of erasure. Whether an *externally*
            // enrolled person should outlive the colleague who enrolled them is a real question, but it
            // belongs with the platform-scope change, not here.
            e.HasOne(p => p.CreatedBy)
                .WithMany()
                .HasForeignKey(p => p.CreatedByUserId)
                .OnDelete(DeleteBehavior.Cascade);
            e.HasOne(p => p.LinkedUser)
                .WithMany()
                .HasForeignKey(p => p.LinkedUserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<VoiceSample>(e =>
        {
            e.ToTable("ProfileContributions");
            e.Property(v => v.PersonId).HasColumnName("ProfileId");
            e.HasIndex(v => v.PersonId);
            if (isNpgsql)
            {
                e.Property(v => v.Embedding).HasColumnType("vector(192)");
                // jsonb on Postgres, plain text elsewhere - the same treatment as Segment.WordsJson.
                e.Property(v => v.SpansJson).HasColumnType("jsonb");
            }
            else
            {
                e.Ignore(v => v.Embedding);
            }
            e.HasOne(v => v.Person)
                .WithMany(p => p.VoiceSamples)
                .HasForeignKey(v => v.PersonId)
                .OnDelete(DeleteBehavior.Cascade);
            // The contributing speaker; deleting the recording's speaker drops the sample.
            e.HasOne(v => v.Speaker)
                .WithMany()
                .HasForeignKey(v => v.SpeakerId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // Per-user settings: 1:1 with the user via a shared primary key (UserId). Provider-agnostic
        // (no vector column), so it must stay outside the Npgsql guard or the in-memory test model breaks.
        builder.Entity<UserSettings>(e =>
        {
            e.HasKey(s => s.UserId);
            e.Property(s => s.GoogleCalendarGranted).HasDefaultValue(false);
            e.Property(s => s.Theme).HasDefaultValue(ThemePreference.Auto);
            // The sentinel is what makes "the user chose Ungrouped" distinguishable from "nobody set this".
            // Ungrouped is 0, the CLR default for the enum, so without one EF omits the column on INSERT and
            // Postgres applies the default below - silently turning a first-time user's Ungrouped choice into
            // SelectedFolder (issue #680). Only the first save is an INSERT, which is what made it look
            // intermittent. -1 is outside the enum, so the property never holds it and the column is always
            // written; the store default stays for the migration that added this column to existing rows.
            e.Property(s => s.RecordingPlacementMode)
                .HasDefaultValue(RecordingPlacementMode.SelectedFolder)
                .HasSentinel((RecordingPlacementMode)(-1));
            // Column defaults, not just C# initialisers: these columns are added to a table that already has
            // rows, and an int column defaulting to 0 would mean "stop the moment recording starts" / "end on
            // zero seconds of silence" for every existing user.
            e.Property(s => s.CalendarAutoStopEnabled).HasDefaultValue(false);
            e.Property(s => s.CalendarAutoStopAfterMinutes)
                .HasDefaultValue(Entities.UserSettings.DefaultCalendarAutoStopAfterMinutes);
            e.Property(s => s.CalendarSilenceStopSeconds)
                .HasDefaultValue(Entities.UserSettings.DefaultCalendarSilenceStopSeconds);
            // Same rule as the Recording.Auto* flags they seed: true by default, and a false always written.
            ProcessingFlag(e.Property(s => s.DefaultAutoGenerateSummary));
            ProcessingFlag(e.Property(s => s.DefaultAutoGenerateMinutes));
            ProcessingFlag(e.Property(s => s.DefaultAutoExtractActions));
            ProcessingFlag(e.Property(s => s.DefaultAutoExtractTags));
            ProcessingFlag(e.Property(s => s.DefaultAutoGenerateEmbeddings));
            e.Property(s => s.JobTitle).HasMaxLength(256);
            e.Property(s => s.CompanyName).HasMaxLength(256);
            e.Property(s => s.LinkedIn).HasMaxLength(256);
            e.Property(s => s.JobDescription).HasMaxLength(2048);
            e.Property(s => s.CompanyDescription).HasMaxLength(2048);
            if (isNpgsql)
            {
                e.Property(s => s.ChatToolOverridesJson).HasColumnType("jsonb");
                e.Property(s => s.GoogleSelectedCalendarIdsJson).HasColumnType("jsonb");
            }
            e.HasOne(s => s.User)
                .WithOne(u => u.Settings)
                .HasForeignKey<UserSettings>(s => s.UserId)
                .OnDelete(DeleteBehavior.Cascade);
            // SetNull, unlike the Restrict on LlmCallAssignment and PlatformSettings.DefaultLlmModelId
            // below. Those two express "the platform is using this model, refuse the delete". A user's pick
            // is a preference, and blocking an administrator's delete because one user once chose that
            // model would make models effectively undeletable. So LlmModelsController.Delete must NOT grow
            // a check for this column - the user simply falls back to the platform's chat model.
            e.HasOne<LlmModel>()
                .WithMany()
                .HasForeignKey(s => s.ChatModelId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        // ---- Platform LLM model management ----
        // Only the jsonb column type sits behind the Npgsql guard; the entities themselves stay outside it
        // so the in-memory provider can build the model for unit tests.
        builder.Entity<LlmModel>(e =>
        {
            e.HasKey(m => m.Id);
            e.HasIndex(m => m.Name).IsUnique();
            e.Property(m => m.Name).IsRequired().HasMaxLength(256);
            e.Property(m => m.ApiBase).IsRequired().HasMaxLength(512);
            e.Property(m => m.DisplayName).HasMaxLength(128);
            e.Property(m => m.Description).HasMaxLength(200);
            // A column default, not just the C# initialiser: the column is added to a table that already
            // has rows, and those must come out of the migration as "not offered in chat".
            e.Property(m => m.ChatEnabled).HasDefaultValue(false);
            e.Ignore(m => m.Label);   // computed in C#; there is no column behind it
        });

        builder.Entity<LlmModelParameters>(e =>
        {
            e.HasKey(p => p.Id);
            // Group is non-nullable with ModelBase = 0 precisely so this index works: Postgres treats NULLs
            // as distinct, so a nullable "this is the base" marker would permit two base rows per model.
            e.HasIndex(p => new { p.LlmModelId, p.Group }).IsUnique();
            e.HasOne(p => p.Model)
                .WithMany(m => m.Parameters)
                .HasForeignKey(p => p.LlmModelId)
                .OnDelete(DeleteBehavior.Cascade);
            if (isNpgsql) e.Property(p => p.ParametersJson).HasColumnType("jsonb");
        });

        builder.Entity<LlmCallAssignment>(e =>
        {
            e.HasKey(a => a.Group);
            // Restrict, not SetNull: deleting a model that is in use should fail loudly with the groups
            // named, rather than silently re-routing those call types to the default model.
            e.HasOne(a => a.Model)
                .WithMany()
                .HasForeignKey(a => a.LlmModelId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<PlatformSettings>()
            .HasOne(p => p.DefaultLlmModel)
            .WithMany()
            .HasForeignKey(p => p.DefaultLlmModelId)
            .OnDelete(DeleteBehavior.Restrict);

        // Saved chat conversations. The thread + context are JSON blobs (jsonb on Postgres; plain text
        // under the in-memory test provider). Provider-agnostic shape stays outside the Npgsql guard.
        builder.Entity<ChatSession>(e =>
        {
            e.HasIndex(c => new { c.UserId, c.UpdatedAt });
            e.Property(c => c.Title).HasMaxLength(256);
            if (isNpgsql)
            {
                e.Property(c => c.MessagesJson).HasColumnType("jsonb");
                e.Property(c => c.ContextJson).HasColumnType("jsonb");
            }
            e.HasOne(c => c.User)
                .WithMany(u => u.ChatSessions)
                .HasForeignKey(c => c.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // Per-user external .ics calendar feeds. Events are fetched live and never stored; deleting a user
        // removes their feeds. Provider-agnostic shape.
        builder.Entity<IcsCalendarSource>(e =>
        {
            e.HasKey(s => s.Id);
            e.HasIndex(s => s.UserId);
            e.Property(s => s.Name).HasMaxLength(128);
            e.Property(s => s.Url).HasMaxLength(2048);
            e.Property(s => s.Color).HasMaxLength(32);
            e.HasOne(s => s.User)
                .WithMany()
                .HasForeignKey(s => s.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // Desktop Outlook connectors, one row per (user, device). Unlike Google and .ics - both fetched live at
        // read time - Outlook is only reachable from the user's own PC, so its events are pushed and stored.
        builder.Entity<OutlookCalendarSource>(e =>
        {
            e.HasKey(s => s.Id);
            e.HasIndex(s => s.UserId);
            // A repeat push from the same machine must update its own source, never create a second one.
            e.HasIndex(s => new { s.UserId, s.DeviceId }).IsUnique();
            e.Property(s => s.DeviceId).HasMaxLength(64).IsRequired();
            e.Property(s => s.DeviceName).HasMaxLength(128);
            e.Property(s => s.MailboxName).HasMaxLength(256);
            e.Property(s => s.DisplayName).HasMaxLength(128);
            e.Property(s => s.Color).HasMaxLength(32);
            e.Property(s => s.LastError).HasMaxLength(512);
            e.HasOne(s => s.User)
                .WithMany()
                .HasForeignKey(s => s.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<OutlookCalendarEvent>(e =>
        {
            e.HasKey(x => x.Id);
            // The hot read is "this user's events overlapping a window"; the sweep and the per-source listing
            // both go by source.
            e.HasIndex(x => new { x.UserId, x.StartsAt });
            e.HasIndex(x => new { x.SourceId, x.StartsAt });
            e.HasIndex(x => new { x.SourceId, x.Uid }).IsUnique();
            e.Property(x => x.Uid).HasMaxLength(512).IsRequired();
            e.Property(x => x.Subject).HasMaxLength(512);
            e.Property(x => x.StartDate).HasMaxLength(10);
            e.Property(x => x.EndDate).HasMaxLength(10);
            e.Property(x => x.TimeZoneId).HasMaxLength(128);
            e.Property(x => x.WindowsTimeZoneId).HasMaxLength(128);
            e.Property(x => x.Location).HasMaxLength(1024);
            e.Property(x => x.OnlineMeetingUrl).HasMaxLength(2048);
            e.Property(x => x.Categories).HasMaxLength(512);
            e.Property(x => x.OrganizerName).HasMaxLength(256);
            e.Property(x => x.OrganizerEmail).HasMaxLength(256);
            e.HasOne(x => x.Source)
                .WithMany(s => s.Events)
                .HasForeignKey(x => x.SourceId)
                .OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.User)
                .WithMany()
                .HasForeignKey(x => x.UserId)
                .OnDelete(DeleteBehavior.Cascade);
            // The only Postgres-only line here, so the in-memory provider can still build the model.
            if (isNpgsql) e.Property(x => x.AttendeesJson).HasColumnType("jsonb");
        });

        // Meeting types (minutes templates). UserId null = a shared Platform type; non-null = a user's Personal
        // type (cascade-deleted with the user). Key is a stable slug for the seeded standards (unique; multiple
        // NULLs coexist for user-created types under the Postgres unique index). A type carries no prompts of its
        // own - it points at the Formula whose template generates the minutes.
        builder.Entity<MeetingType>(e =>
        {
            e.HasIndex(m => m.UserId);
            e.HasIndex(m => m.Key).IsUnique();
            e.Property(m => m.Key).HasMaxLength(64);
            e.Property(m => m.GroupName).HasMaxLength(128);
            e.Property(m => m.Title).HasMaxLength(256);
            e.Property(m => m.Icon).HasMaxLength(64);
            e.Property(m => m.Color).HasMaxLength(32);
            e.HasOne(m => m.User)
                .WithMany()
                .HasForeignKey(m => m.UserId)
                .OnDelete(DeleteBehavior.Cascade);
            // RESTRICT: deleting a formula that a template uses as its primary would silently leave that template
            // producing no minutes, for everyone. The controller turns the violation into a 400 naming the
            // templates, so an admin repoints first.
            e.HasOne(m => m.PrimaryFormula)
                .WithMany()
                .HasForeignKey(m => m.PrimaryFormulaId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        // Formulas a meeting type runs alongside the minutes. Cascade on both sides: unlike the primary, an
        // additional formula going away is not a broken template - the link just disappears with it.
        builder.Entity<MeetingTypeFormula>(e =>
        {
            e.HasIndex(f => new { f.MeetingTypeId, f.FormulaId }).IsUnique();
            e.HasOne(f => f.MeetingType)
                .WithMany(m => m.AdditionalFormulas)
                .HasForeignKey(f => f.MeetingTypeId)
                .OnDelete(DeleteBehavior.Cascade);
            e.HasOne(f => f.Formula)
                .WithMany()
                .HasForeignKey(f => f.FormulaId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // Per-user MCP personal access tokens. Only the SHA-256 hash is stored (unique, so incoming tokens
        // can be looked up by hash); deleting a user removes their tokens. Provider-agnostic shape.
        builder.Entity<McpAccessToken>(e =>
        {
            e.HasIndex(t => t.TokenHash).IsUnique();
            e.HasIndex(t => t.UserId);
            e.Property(t => t.Name).HasMaxLength(128);
            e.Property(t => t.TokenHash).HasMaxLength(64);
            e.Property(t => t.Prefix).HasMaxLength(32);
            e.HasOne(t => t.User)
                .WithMany()
                .HasForeignKey(t => t.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<ApiAccessToken>(e =>
        {
            e.HasIndex(t => t.TokenHash).IsUnique();
            e.HasIndex(t => t.UserId);
            e.Property(t => t.Name).HasMaxLength(128);
            e.Property(t => t.TokenHash).HasMaxLength(64);
            e.Property(t => t.Prefix).HasMaxLength(32);
            e.HasOne(t => t.User)
                .WithMany()
                .HasForeignKey(t => t.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // A user-registered outbound webhook ("Automation") and its delivery/retry queue. Provider-agnostic
        // (plain columns, no vector/jsonb - PayloadJson stays plain text so a later task can HMAC-sign the
        // exact bytes), so both stay outside the Npgsql guard and load under the in-memory test provider too.
        builder.Entity<WebhookSubscription>(e =>
        {
            e.Property(s => s.Name).HasMaxLength(200);
            e.Property(s => s.Url).HasMaxLength(2048);
            e.Property(s => s.SignalFilter).HasMaxLength(1024);
            e.HasIndex(s => s.OwnerUserId);
            e.HasOne(s => s.Owner).WithMany().HasForeignKey(s => s.OwnerUserId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<WebhookDelivery>(e =>
        {
            e.Property(d => d.EventId).HasMaxLength(64);
            e.Property(d => d.EventType).HasMaxLength(64);
            e.HasIndex(d => new { d.Status, d.NextAttemptAt }); // the worker's due-poll index
            e.HasOne(d => d.Subscription).WithMany().HasForeignKey(d => d.SubscriptionId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // Admin-defined named routing keys a formula author can attach to a formula ("Send to Slack"). Provider-
        // agnostic (plain columns), so it stays outside the Npgsql guard and loads under the in-memory test
        // provider too.
        builder.Entity<WorkflowSignal>(e =>
        {
            e.Property(s => s.Key).HasMaxLength(64);
            e.Property(s => s.Label).HasMaxLength(200);
            e.HasIndex(s => s.Key).IsUnique();
        });

        // Join: a formula carries zero or more Workflow Signals. Cascade on both sides: deleting a signal removes
        // the link but not the formula; deleting a formula removes the link.
        builder.Entity<FormulaWorkflowSignal>(e =>
        {
            e.HasKey(x => new { x.FormulaId, x.WorkflowSignalId });
            e.HasOne(x => x.Formula).WithMany().HasForeignKey(x => x.FormulaId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.WorkflowSignal).WithMany().HasForeignKey(x => x.WorkflowSignalId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // A user's "Provide Feedback" report + client-side trail. User-authored content, so it is
        // cascade-deleted with the user like everything else they own. Provider-agnostic (plain
        // columns), so it stays outside the Npgsql guard and loads under the in-memory test provider too.
        builder.Entity<Feedback>(e =>
        {
            e.HasOne(f => f.User).WithMany().HasForeignKey(f => f.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // LLM usage log: one row per outbound model call. Provider-agnostic (plain columns, no
        // vector/jsonb), so it stays outside the Npgsql guard and loads under the in-memory test
        // provider too.
        builder.Entity<LlmCall>(e =>
        {
            e.HasIndex(c => c.StartedAt).IsDescending();
            e.HasIndex(c => new { c.UserId, c.StartedAt }).IsDescending(false, true);
            e.HasIndex(c => c.OperationId);

            // SET NULL, not CASCADE: deleting a user or a recording must not erase the usage history.
            // The denormalised snapshot columns are what keep the orphaned row readable.
            e.HasOne<ApplicationUser>().WithMany()
                .HasForeignKey(c => c.UserId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne<Recording>().WithMany()
                .HasForeignKey(c => c.RecordingId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne<Section>().WithMany()
                .HasForeignKey(c => c.SectionId).OnDelete(DeleteBehavior.SetNull);
        });
    }

    /// <summary>An AI-step switch that is on unless explicitly turned off: store default true, sentinel true
    /// (see the Recording configuration for why the sentinel matters).</summary>
    private static void ProcessingFlag(Microsoft.EntityFrameworkCore.Metadata.Builders.PropertyBuilder<bool> property) =>
        property.HasDefaultValue(true).HasSentinel(true);
}
