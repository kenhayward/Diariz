using Diariz.Domain;
using Diariz.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Diariz.Api.Services;

/// <summary>The AI steps a client asked for when creating a recording. Each null means "the client did not
/// say", and is filled from the owner's <see cref="UserSettings"/> <c>DefaultAuto*</c> switches.</summary>
public record RequestedProcessing(
    bool? Summary = null, bool? Minutes = null, bool? Actions = null, bool? Tags = null, bool? Embeddings = null);

/// <summary>Sets a new recording's <c>Auto*</c> flags. Used by every path that creates a recording, so an
/// older client, the REST API, MCP, n8n and the desktop app - none of which send the options - all get the
/// owner's choice, and an owner with no settings row gets every step, as before the options existed.</summary>
public static class RecordingProcessingDefaults
{
    public static async Task ApplyAsync(
        DiarizDbContext db, Guid userId, Recording rec, RequestedProcessing requested, CancellationToken ct = default)
    {
        var defaults = await db.UserSettings.AsNoTracking()
            .Where(s => s.UserId == userId)
            .Select(s => new
            {
                s.DefaultAutoGenerateSummary, s.DefaultAutoGenerateMinutes, s.DefaultAutoExtractActions,
                s.DefaultAutoExtractTags, s.DefaultAutoGenerateEmbeddings,
            })
            .FirstOrDefaultAsync(ct);

        rec.AutoGenerateSummary = requested.Summary ?? defaults?.DefaultAutoGenerateSummary ?? true;
        rec.AutoGenerateMinutes = requested.Minutes ?? defaults?.DefaultAutoGenerateMinutes ?? true;
        rec.AutoExtractActions = requested.Actions ?? defaults?.DefaultAutoExtractActions ?? true;
        rec.AutoExtractTags = requested.Tags ?? defaults?.DefaultAutoExtractTags ?? true;
        rec.AutoGenerateEmbeddings = requested.Embeddings ?? defaults?.DefaultAutoGenerateEmbeddings ?? true;
    }
}
