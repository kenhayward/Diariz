using Diariz.Api.IntegrationTests.Infrastructure;
using Diariz.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Diariz.Api.IntegrationTests;

/// <summary>Real-Postgres check of the AI-step flags' store defaults. They default to true in the database
/// with a sentinel of true, so the only thing that can go wrong is EF leaving a <c>false</c> out of the INSERT
/// and Postgres filling in the default - an opted-out recording silently opted back in (issue #680 was the
/// same trap on an enum). The in-memory provider has no store defaults, so this can only be pinned here.</summary>
[Collection(IntegrationCollection.Name)]
public class RecordingProcessingFlagsTests(ContainersFixture fx)
{
    [Fact]
    public async Task OptedOutFlags_AreWrittenAsFalse_AndUntouchedOnesStoreTrue()
    {
        Guid userId = Guid.NewGuid(), recordingId = Guid.NewGuid();
        await using (var db = fx.CreateDbContext())
        {
            db.Users.Add(new ApplicationUser { Id = userId, Email = $"{userId}@t.test", UserName = $"{userId}@t.test" });
            db.Recordings.Add(new Recording
            {
                Id = recordingId, UserId = userId, Title = "t", BlobKey = "k", Status = RecordingStatus.Queued,
                AutoGenerateSummary = false, AutoExtractTags = false,
            });
            db.UserSettings.Add(new UserSettings { UserId = userId, DefaultAutoGenerateMinutes = false });
            await db.SaveChangesAsync();
        }

        await using (var db = fx.CreateDbContext())
        {
            var rec = await db.Recordings.AsNoTracking().SingleAsync(r => r.Id == recordingId);
            Assert.False(rec.AutoGenerateSummary);
            Assert.False(rec.AutoExtractTags);
            Assert.True(rec.AutoGenerateMinutes);
            Assert.True(rec.AutoExtractActions);
            Assert.True(rec.AutoGenerateEmbeddings);

            var settings = await db.UserSettings.AsNoTracking().SingleAsync(s => s.UserId == userId);
            Assert.False(settings.DefaultAutoGenerateMinutes);
            Assert.True(settings.DefaultAutoGenerateSummary);
        }
    }
}
