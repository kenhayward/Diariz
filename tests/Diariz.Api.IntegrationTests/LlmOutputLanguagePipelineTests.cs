using Diariz.Api.IntegrationTests.Infrastructure;
using Diariz.Api.Services;
using Diariz.Api.Services.Llm;
using Microsoft.Extensions.DependencyInjection;

namespace Diariz.Api.IntegrationTests;

/// <summary>Recording content is written in the user's chosen language only if the real <c>Program.cs</c>
/// host puts <see cref="LlmOutputLanguageHandler"/> in every client that writes it - and OUTSIDE the retry
/// handler, so a retried attempt still carries the instruction. Listed by hand like
/// <see cref="LlmLongLetterRunPipelineTests"/>: a client added later must be added here too.</summary>
[Collection(IntegrationCollection.Name)]
public class LlmOutputLanguagePipelineTests(ContainersFixture fx)
{
    [Theory]
    [InlineData(nameof(ISummarizationClient))]
    [InlineData(nameof(IActionsClient))]
    [InlineData(nameof(IMeetingMinutesClient))]
    [InlineData(nameof(ITagsClient))]
    public void ContentClients_ApplyTheOutputLanguage_BeforeAnyRetry(string clientName)
    {
        using var factory = new DiarizWebAppFactory(fx);
        var handler = factory.Services.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(clientName);

        var chain = new List<Type>();
        for (var h = handler as DelegatingHandler; h is not null; h = h.InnerHandler as DelegatingHandler)
            chain.Add(h.GetType());

        var language = chain.IndexOf(typeof(LlmOutputLanguageHandler));
        Assert.True(language >= 0, $"{clientName} pipeline: {string.Join(" -> ", chain.Select(t => t.Name))}");
        Assert.True(language < chain.IndexOf(typeof(LlmRetryHandler)),
            $"{clientName} pipeline: {string.Join(" -> ", chain.Select(t => t.Name))}");
    }
}
