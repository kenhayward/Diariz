using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Diariz.Api.Localization;
using Diariz.Domain;
using Diariz.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Diariz.Api.Services.Llm;

/// <summary>Tells the model which language to write a user's recording content in
/// (<see cref="UserSettings.AiOutputLanguage"/>). Pure parts here; <see cref="LlmOutputLanguageHandler"/> applies
/// them on the way out.</summary>
public static class LlmOutputLanguage
{
    private static readonly HashSet<LlmCallKind> Kinds =
    [
        LlmCallKind.Summarize, LlmCallKind.SectionSummary, LlmCallKind.MeetingMinutes, LlmCallKind.SectionMinutes,
        LlmCallKind.MeetingTypeMinutes, LlmCallKind.ExtractActions, LlmCallKind.Tags, LlmCallKind.FormulaRun,
    ];

    private static readonly JsonSerializerOptions Relaxed = new()
    {
        // A request body, never HTML: keep non-ASCII text as itself (see LongLetterRunHandler).
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>Whether a call of this kind writes content about a recording or folder, which is what the
    /// setting is about. Chat answers in the language it is asked in, translation has its own target, OCR reads
    /// what is on the screen, and the administrator's model test reports what the endpoint does.</summary>
    public static bool AppliesTo(LlmCallKind kind) => Kinds.Contains(kind);

    /// <summary>The instruction for a supported language code, or null for none or an unknown one.</summary>
    public static string? InstructionFor(string? code)
    {
        if (SupportedLanguages.Find(code) is not { } lang) return null;
        var name = lang.EnglishName == lang.NativeName ? lang.EnglishName : $"{lang.EnglishName} ({lang.NativeName})";
        return $"Output language: write all natural-language text in your answer in {name}, whatever language the "
            + "transcript or these instructions are written in - titles, headings, summaries, sentences, action "
            + "items and tags alike. Keep names of people, companies and products, acronyms and technical terms as "
            + "they are. If a structured format is required above (JSON keys, field names, labels, markers or "
            + $"codes), keep it exactly as specified; only the text values are written in {lang.EnglishName}.";
    }

    /// <summary>The chat body with <paramref name="instruction"/> appended to its system message (or a system
    /// message added in front when there is none), or null when the body is not a chat request.</summary>
    public static string? Rewrite(string json, string instruction)
    {
        JsonNode? root;
        try { root = JsonNode.Parse(json); }
        catch (JsonException) { return null; }
        if (root is not JsonObject obj || obj["messages"] is not JsonArray messages) return null;

        var system = messages.OfType<JsonObject>()
            .FirstOrDefault(m => m["role"] is JsonValue r && r.TryGetValue<string>(out var role) && role == "system");
        switch (system?["content"])
        {
            case JsonValue v when v.TryGetValue<string>(out var text):
                system["content"] = text + "\n\n" + instruction;
                break;
            case JsonArray parts:
                parts.Add(new JsonObject { ["type"] = "text", ["text"] = instruction });
                break;
            default:
                messages.Insert(0, new JsonObject { ["role"] = "system", ["content"] = instruction });
                break;
        }
        return root.ToJsonString(Relaxed);
    }
}

/// <summary>Looks up a user's <see cref="UserSettings.AiOutputLanguage"/>.</summary>
public interface IOutputLanguageResolver
{
    Task<string?> ResolveAsync(Guid userId, CancellationToken ct = default);
}

/// <summary>Reads the setting in a DI scope of its own: the handler that calls it outlives any request or job
/// scope. One primary-key read per model call, which is nothing next to the call itself, and means a changed
/// setting applies to the very next call.</summary>
public sealed class OutputLanguageResolver(IServiceScopeFactory scopes) : IOutputLanguageResolver
{
    public async Task<string?> ResolveAsync(Guid userId, CancellationToken ct = default)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DiarizDbContext>();
        return await db.UserSettings.AsNoTracking()
            .Where(s => s.UserId == userId)
            .Select(s => s.AiOutputLanguage)
            .FirstOrDefaultAsync(ct);
    }
}

/// <summary>Adds the output-language instruction to every model call that writes recording content for a user
/// who chose a language.
///
/// <para>WHY A HANDLER: that content comes from more than eight prompt builders (summary, minutes in two
/// strategies, folder summary and minutes, actions, tags, formulas), each with its own client. Every LLM client
/// goes through <c>AddLlmClient</c>, and <see cref="LlmCallScope"/> already says who the call is for and what
/// kind it is, so this is the one place that sees them all, including prompts added later - the reasoning
/// behind <see cref="LongLetterRunHandler"/>.</para>
///
/// <para>A call with no scope, no user, a kind the setting does not cover, or a user who chose nothing is sent
/// byte for byte as the client built it.</para></summary>
public sealed class LlmOutputLanguageHandler(IOutputLanguageResolver resolver) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (LlmCallScope.Active is { UserId: { } userId } scope
            && LlmOutputLanguage.AppliesTo(scope.Kind)
            && request.Content?.Headers.ContentType?.MediaType is "application/json"
            && LlmOutputLanguage.InstructionFor(await resolver.ResolveAsync(userId, ct)) is { } instruction)
        {
            var original = await request.Content.ReadAsStringAsync(ct);
            if (LlmOutputLanguage.Rewrite(original, instruction) is { } rewritten)
            {
                var content = new StringContent(rewritten, Encoding.UTF8);
                content.Headers.ContentType = MediaTypeHeaderValue.Parse(request.Content.Headers.ContentType!.ToString());
                request.Content = content;
            }
        }
        return await base.SendAsync(request, ct);
    }
}
