using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Diariz.Api.Services;
using Diariz.Api.Services.Llm;
using Diariz.Api.Tests.Infrastructure;
using Diariz.Domain;
using Diariz.Domain.Entities;
using Microsoft.Extensions.DependencyInjection;

namespace Diariz.Api.Tests;

/// <summary>The language instruction itself: where it lands in a chat body, and what it says.</summary>
public class LlmOutputLanguageRewriteTests
{
    private const string Instruction = "Write it in Italian.";

    private static JsonArray Messages(string json) => (JsonArray)JsonNode.Parse(json)!["messages"]!;

    [Fact]
    public void AppendsTheInstructionToTheSystemMessage()
    {
        var body = """{"model":"m","messages":[{"role":"system","content":"Summarise."},{"role":"user","content":"Transcript"}]}""";

        var messages = Messages(LlmOutputLanguage.Rewrite(body, Instruction)!);

        Assert.Equal("Summarise.\n\nWrite it in Italian.", messages[0]!["content"]!.GetValue<string>());
        // The transcript is data and is never touched.
        Assert.Equal("Transcript", messages[1]!["content"]!.GetValue<string>());
    }

    [Fact]
    public void AddsASystemMessageWhenThereIsNone()
    {
        var body = """{"model":"m","messages":[{"role":"user","content":"Transcript"}]}""";

        var messages = Messages(LlmOutputLanguage.Rewrite(body, Instruction)!);

        Assert.Equal(2, messages.Count);
        Assert.Equal("system", messages[0]!["role"]!.GetValue<string>());
        Assert.Equal(Instruction, messages[0]!["content"]!.GetValue<string>());
    }

    [Fact]
    public void AppendsATextPartToAnArraySystemMessage()
    {
        var body = """{"messages":[{"role":"system","content":[{"type":"text","text":"Summarise."}]}]}""";

        var parts = (JsonArray)Messages(LlmOutputLanguage.Rewrite(body, Instruction)!)[0]!["content"]!;

        Assert.Equal(2, parts.Count);
        Assert.Equal(Instruction, parts[1]!["text"]!.GetValue<string>());
    }

    [Fact]
    public void LeavesANonChatBodyAlone()
    {
        Assert.Null(LlmOutputLanguage.Rewrite("""{"model":"e","input":["chunk"]}""", Instruction));
        Assert.Null(LlmOutputLanguage.Rewrite("not json", Instruction));
    }

    [Fact]
    public void TheInstructionNamesTheLanguage_AndKeepsStructuredOutputIntact()
    {
        var text = LlmOutputLanguage.InstructionFor("it")!;

        Assert.Contains("Italian", text);
        Assert.Contains("JSON", text);
        Assert.Null(LlmOutputLanguage.InstructionFor("xx-unknown"));
        Assert.Null(LlmOutputLanguage.InstructionFor(null));
    }

    [Theory]
    [InlineData(LlmCallKind.Summarize, true)]
    [InlineData(LlmCallKind.SectionSummary, true)]
    [InlineData(LlmCallKind.MeetingMinutes, true)]
    [InlineData(LlmCallKind.SectionMinutes, true)]
    [InlineData(LlmCallKind.MeetingTypeMinutes, true)]
    [InlineData(LlmCallKind.ExtractActions, true)]
    [InlineData(LlmCallKind.Tags, true)]
    [InlineData(LlmCallKind.FormulaRun, true)]
    // Chat answers in the language it is asked in, translation has its own target, OCR reads what is there.
    [InlineData(LlmCallKind.ChatMessage, false)]
    [InlineData(LlmCallKind.ChatTitle, false)]
    [InlineData(LlmCallKind.Translation, false)]
    [InlineData(LlmCallKind.ScreenshotOcr, false)]
    [InlineData(LlmCallKind.Embedding, false)]
    [InlineData(LlmCallKind.AdminTest, false)]
    [InlineData(LlmCallKind.Unknown, false)]
    public void AppliesOnlyToContentAboutARecording(LlmCallKind kind, bool applies) =>
        Assert.Equal(applies, LlmOutputLanguage.AppliesTo(kind));
}

/// <summary>The handler: it rewrites only the calls it should, for the user the call is made for.</summary>
public class LlmOutputLanguageHandlerTests
{
    private sealed class CapturingHandler : HttpMessageHandler
    {
        public string? Body { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        }
    }

    private sealed class FixedResolver(string? language) : IOutputLanguageResolver
    {
        public Guid? AskedFor { get; private set; }
        public Task<string?> ResolveAsync(Guid userId, CancellationToken ct = default)
        {
            AskedFor = userId;
            return Task.FromResult(language);
        }
    }

    private const string ChatBody =
        """{"model":"m","messages":[{"role":"system","content":"Summarise."},{"role":"user","content":"T"}]}""";

    private static async Task<(string? sent, FixedResolver resolver)> Send(string? language, LlmCallScope? scope)
    {
        var inner = new CapturingHandler();
        var resolver = new FixedResolver(language);
        using var http = new HttpClient(new LlmOutputLanguageHandler(resolver) { InnerHandler = inner });
        using (scope)
            await http.PostAsync("http://llm.test/v1/chat/completions",
                new StringContent(ChatBody, Encoding.UTF8, "application/json"));
        return (inner.Body, resolver);
    }

    [Fact]
    public async Task ASummaryForAUserWithALanguage_CarriesTheInstruction()
    {
        var userId = Guid.NewGuid();

        var (sent, resolver) = await Send("it", LlmCallScope.Push(LlmCallKind.Summarize, userId));

        Assert.Equal(userId, resolver.AskedFor);
        Assert.Contains("Italian", sent);
    }

    [Fact]
    public async Task AUserWithNoLanguage_SendsTheBodyUnchanged()
    {
        var (sent, _) = await Send(null, LlmCallScope.Push(LlmCallKind.Summarize, Guid.NewGuid()));

        Assert.Equal(ChatBody, sent);
    }

    [Fact]
    public async Task AChatTurn_IsNotRewritten_AndDoesNotLookTheLanguageUp()
    {
        var (sent, resolver) = await Send("it", LlmCallScope.Push(LlmCallKind.ChatMessage, Guid.NewGuid()));

        Assert.Equal(ChatBody, sent);
        Assert.Null(resolver.AskedFor);
    }

    [Fact]
    public async Task ACallWithNoScopeOrNoUser_IsNotRewritten()
    {
        Assert.Equal(ChatBody, (await Send("it", null)).sent);
        Assert.Equal(ChatBody, (await Send("it", LlmCallScope.Push(LlmCallKind.Summarize))).sent);
    }
}

/// <summary>Reads the language from the user's settings, in a scope of its own (the handler is long-lived).</summary>
public class OutputLanguageResolverTests
{
    private static OutputLanguageResolver Build(DiarizDbContext db)
    {
        var services = new ServiceCollection();
        services.AddSingleton(db);
        return new OutputLanguageResolver(services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>());
    }

    [Fact]
    public async Task ReturnsTheSavedLanguage()
    {
        using var db = TestDb.Create();
        var userId = Guid.NewGuid();
        db.UserSettings.Add(new UserSettings { UserId = userId, AiOutputLanguage = "it" });
        await db.SaveChangesAsync();

        Assert.Equal("it", await Build(db).ResolveAsync(userId));
    }

    [Fact]
    public async Task ReturnsNull_WithNoSettingsRow()
    {
        using var db = TestDb.Create();

        Assert.Null(await Build(db).ResolveAsync(Guid.NewGuid()));
    }
}
