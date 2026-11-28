using Diariz.Api.Services.Llm;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Diariz.Api.Configuration;
using Diariz.Api.Contracts;
using Diariz.Api.Hubs;
using Diariz.Api.Services;
using Diariz.Domain.Entities;
using Microsoft.AspNetCore.SignalR;

namespace Diariz.Api.Tests.Infrastructure;

/// <summary>Canned <see cref="HttpMessageHandler"/> that records the outgoing request so tests
/// can assert the URL/headers/body and control the response.</summary>
public sealed class FakeHttpMessageHandler : HttpMessageHandler
{
    private readonly string _responseBody;
    private readonly HttpStatusCode _status;
    private readonly string _mediaType;
    public HttpRequestMessage? LastRequest { get; private set; }
    public string? LastRequestBody { get; private set; }

    /// <param name="mediaType">Response content type. Defaults to JSON; pass <c>text/event-stream</c> to
    /// exercise the streaming path, which telemetry must not buffer.</param>
    public FakeHttpMessageHandler(
        string responseBody, HttpStatusCode status = HttpStatusCode.OK, string mediaType = "application/json")
    {
        _responseBody = responseBody;
        _status = status;
        _mediaType = mediaType;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        LastRequest = request;
        if (request.Content is not null)
            LastRequestBody = await request.Content.ReadAsStringAsync(ct);
        return new HttpResponseMessage(_status)
        {
            Content = new StringContent(_responseBody, Encoding.UTF8, _mediaType)
        };
    }
}

/// <summary>Canned <see cref="HttpMessageHandler"/> that dequeues one response body per request (the last
/// repeats once drained) and records every outgoing request body, so tests can assert batched calls.</summary>
public sealed class QueuedHttpMessageHandler : HttpMessageHandler
{
    private readonly Queue<string> _responses;
    private string _last = "{}";
    public List<string> Requests { get; } = new();

    public QueuedHttpMessageHandler(Queue<string> responses) => _responses = responses;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Requests.Add(request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct));
        if (_responses.Count > 0) _last = _responses.Dequeue();
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(_last) };
    }
}

/// <summary>An SSE response whose lines arrive on a script of delays, so a test can exercise the read loop's
/// <i>inactivity</i> timeout: the gap between lines is what matters, not the total duration. A line whose
/// delay never elapses (<see cref="TimeSpan.MaxValue"/>) models an upstream that has gone silent without
/// disconnecting.</summary>
public sealed class SlowSseHttpMessageHandler(IEnumerable<(TimeSpan Delay, string Line)> script)
    : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new ScriptedStream(script.GetEnumerator()))
            {
                Headers = { ContentType = new MediaTypeHeaderValue("text/event-stream") },
            },
        });

    /// <summary>Yields each scripted line after its delay. Honours the read's CancellationToken, which is
    /// what the client's per-line idle token flows into.</summary>
    private sealed class ScriptedStream(IEnumerator<(TimeSpan Delay, string Line)> script) : Stream
    {
        private byte[] _pending = [];
        private int _offset;

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer, CancellationToken ct = default)
        {
            if (_offset >= _pending.Length)
            {
                if (!script.MoveNext()) return 0; // end of stream
                var (delay, line) = script.Current;
                await Task.Delay(delay, ct);
                _pending = Encoding.UTF8.GetBytes(line + "\n");
                _offset = 0;
            }
            var n = Math.Min(buffer.Length, _pending.Length - _offset);
            _pending.AsSpan(_offset, n).CopyTo(buffer.Span);
            _offset += n;
            return n;
        }

        /// <summary>The base implementation of this overload falls back to the synchronous <see cref="Read"/>
        /// on a thread-pool thread and drops the token, so a stalled read would block for the full scripted
        /// delay instead of cancelling. Delegate to the <see cref="Memory{T}"/> overload to keep the idle
        /// token effective whichever overload the reader picks.</summary>
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

/// <summary>An upstream that accepts the request and then never answers: it stalls before returning the
/// response at all, so nothing of the SSE body ever exists. Models the failure the read loop's per-line
/// allowance cannot see - the request/header phase (connect, TLS, request send, time-to-first-header) -
/// which is why it needs its own handler rather than a <see cref="SlowSseHttpMessageHandler"/> script.
/// Honours the send's CancellationToken, which is what the client's header allowance flows into.</summary>
public sealed class StalledHeadersHttpMessageHandler(TimeSpan? stall = null) : HttpMessageHandler
{
    /// <summary>Long enough that a working allowance of a second or two always trips first, short enough
/// that the test still finishes if it does not.</summary>
    private readonly TimeSpan _stall = stall ?? TimeSpan.FromSeconds(20);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        await Task.Delay(_stall, ct);
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("data: [DONE]\n", Encoding.UTF8, "text/event-stream"),
        };
    }
}

/// <summary>Test double for <see cref="IPlatformSettingsService"/> that returns the seeded singleton
/// <see cref="PlatformSettings"/> row from the given <see cref="DiarizDbContext"/>, rather than lazily
/// creating one - lets a test control <c>ApiAccessEnabled</c> (and other flags) up front.</summary>
public sealed class FixedPlatformSettings(
    Diariz.Domain.DiarizDbContext db, PlatformSettings? overrides = null) : IPlatformSettingsService
{
    /// <summary>Supplied settings win over the seeded row, so a test can choose an operating point without
    /// writing to a table other tests in the shared collection are reading.</summary>
    public Task<PlatformSettings> GetAsync(CancellationToken ct = default) =>
        Task.FromResult(overrides ?? db.PlatformSettings.First());
}

/// <summary>Returns a fixed LLM config and records the call kind it was asked for.</summary>
public sealed class FakeLlmSettingsResolver : ILlmSettingsResolver
{
    /// <summary>Defaults to the budget a real resolver produces for the default context window, so tests
    /// exercise production sizing rather than the record's conservative floor.</summary>
    public LlmRequestConfig Config { get; set; } =
        new("https://llm.test/v1", "sk-test", "test-model", new LlmParameters { TimeoutSeconds = 60 })
        {
            ContextCharBudget = LlmContextBudget.CharsFor(new ChatOptions().ContextLength),
        };

    /// <summary>The kind of the last call resolved. It replaced a recorded user id when configuration moved
    /// to the platform: which model serves a call now turns on the kind, so that is what callers must get
    /// right.</summary>
    public LlmCallKind? LastKind { get; private set; }

    /// <summary>The model override of the last call. Chat is the only caller that sends one, so this is how
    /// a test proves a request's ModelId actually reached the resolver - the decision about whether to
    /// honour it belongs to the real resolver, not here.</summary>
    public Guid? LastModelOverride { get; private set; }

    public Task<LlmRequestConfig> ResolveAsync(
        LlmCallKind kind, Guid? modelOverride, CancellationToken ct = default)
    {
        LastKind = kind;
        LastModelOverride = modelOverride;
        return Task.FromResult(Config);
    }
}

/// <summary>Returns a scripted model listing and records what it was asked for, so the controller's
/// filtering and import can be tested without a server to talk to.</summary>
public sealed class FakeLlmModelDiscoveryClient : ILlmModelDiscoveryClient
{
    public List<DiscoveredModel> Models { get; set; } = [];

    /// <summary>The endpoint the real client would have resolved. Defaults to a working one; set it to null
    /// to model a server that reports models but serves no OpenAI-compatible listing.</summary>
    public string? ChatApiBase { get; set; } = "http://lm.test/v1";

    public string? LastApiBase { get; private set; }
    public string? LastApiKey { get; private set; }
    public int Calls { get; private set; }

    public Task<ModelListing> ListAsync(string apiBase, string? apiKey, CancellationToken ct = default)
    {
        Calls++;
        LastApiBase = apiBase;
        LastApiKey = apiKey;
        return Task.FromResult(new ModelListing(ChatApiBase, Models));
    }
}

/// <summary>Reversible stand-in for the Data Protection key protector (prefixes instead of encrypts).</summary>
public sealed class FakeApiKeyProtector : IApiKeyProtector
{
    public string? Protect(string? plaintext) =>
        string.IsNullOrEmpty(plaintext) ? null : "enc:" + plaintext;

    public string? Unprotect(string? ciphertext) =>
        string.IsNullOrEmpty(ciphertext) ? null
        : ciphertext.StartsWith("enc:") ? ciphertext["enc:".Length..]
        : null;
}

/// <summary>Stub <see cref="ISummarizationClient"/> — returns a canned result or throws.</summary>
public sealed class FakeSummarizationClient(Action? onCall = null) : ISummarizationClient
{
    public SummaryResult Result { get; set; } = new("A concise summary.", "Auto Name");
    public Exception? ThrowOnCall { get; set; }
    public int Calls { get; private set; }
    public bool LastNeedName { get; private set; }
    public LlmRequestConfig? LastConfig { get; private set; }
    public string? LastTemplate { get; private set; }

    public Task<SummaryResult> SummarizeAsync(
        LlmRequestConfig config, IReadOnlyList<SegmentDto> segments, bool needName, string template,
        CancellationToken ct = default)
    {
        onCall?.Invoke();
        Calls++;
        LastNeedName = needName;
        LastConfig = config;
        LastTemplate = template;
        if (ThrowOnCall is not null) throw ThrowOnCall;
        return Task.FromResult(Result);
    }
}

/// <summary>Stub <see cref="IMeetingMinutesClient"/> — returns canned Markdown or throws, and records the
/// arguments it was called with.</summary>
public sealed class FakeMeetingMinutesClient(Action? onCall = null) : IMeetingMinutesClient
{
    public string Result { get; set; } = "# Meeting\n\nMinutes body.";
    public Exception? ThrowOnCall { get; set; }
    public int Calls { get; private set; }
    public LlmRequestConfig? LastConfig { get; private set; }
    public IReadOnlyList<ChatMessage>? LastMessages { get; private set; }

    /// <summary>Every call's messages, in call order (useful when a strategy makes several calls).</summary>
    public List<IReadOnlyList<ChatMessage>> AllMessages { get; } = new();

    /// <summary>Optional per-call response; when null, every call returns <see cref="Result"/>. Lets a test give
    /// each prompt block a distinct answer (to assert ordering/assembly).</summary>
    public Func<IReadOnlyList<ChatMessage>, string>? Responder { get; set; }

    public Task<string> GenerateAsync(
        LlmRequestConfig config, IReadOnlyList<ChatMessage> messages, CancellationToken ct = default)
    {
        onCall?.Invoke();
        Calls++;
        LastConfig = config;
        LastMessages = messages;
        AllMessages.Add(messages);
        if (ThrowOnCall is not null) throw ThrowOnCall;
        return Task.FromResult(Responder?.Invoke(messages) ?? Result);
    }
}

/// <summary>Stub <see cref="IMeetingTypeMinutesGenerator"/> - returns canned Markdown (or throws) and records the
/// meeting-type + actions it was handed, so the processor can be tested without the real generator/strategies.</summary>
public sealed class FakeMeetingTypeMinutesGenerator(Action? onCall = null) : IMeetingTypeMinutesGenerator
{
    public string Result { get; set; } = "# Minutes\n\nBody.";
    public Exception? ThrowOnCall { get; set; }
    public int Calls { get; private set; }
    public Guid LastOwnerId { get; private set; }
    public Guid? LastMeetingTypeId { get; private set; }
    public IReadOnlyList<ExtractedAction>? LastActions { get; private set; }
    public IReadOnlyList<MeetingNoteDto>? LastNotes { get; private set; }
    public LlmRequestConfig? LastConfig { get; private set; }

    public Task<string> GenerateAsync(
        Guid recordingOwnerId, Guid? meetingTypeId, MeetingMinutesContext context,
        IReadOnlyList<SegmentDto> segments, IReadOnlyList<ExtractedAction> actions,
        IReadOnlyList<MeetingNoteDto> notes,
        LlmRequestConfig config, CancellationToken ct = default)
    {
        onCall?.Invoke();
        Calls++;
        LastOwnerId = recordingOwnerId;
        LastMeetingTypeId = meetingTypeId;
        LastActions = actions;
        LastNotes = notes;
        LastConfig = config;
        if (ThrowOnCall is not null) throw ThrowOnCall;
        return Task.FromResult(Result);
    }
}

/// <summary>Stub <see cref="IActionsClient"/> — returns a canned action list or throws.</summary>
public sealed class FakeActionsClient(Action? onCall = null) : IActionsClient
{
    public List<ExtractedAction> Result { get; set; } = new();
    public Exception? ThrowOnCall { get; set; }
    public int Calls { get; private set; }
    public LlmRequestConfig? LastConfig { get; private set; }
    public IReadOnlyList<SegmentDto>? LastSegments { get; private set; }
    public string? LastTemplate { get; private set; }
    public DateTimeOffset? LastMeetingDate { get; private set; }
    public IReadOnlyList<string>? LastAlreadyRecorded { get; private set; }

    public Task<IReadOnlyList<ExtractedAction>> ExtractAsync(
        LlmRequestConfig config, IReadOnlyList<SegmentDto> segments, string template,
        DateTimeOffset? meetingDate, IReadOnlyList<string>? alreadyRecorded = null, CancellationToken ct = default)
    {
        onCall?.Invoke();
        Calls++;
        LastConfig = config;
        LastSegments = segments;
        LastTemplate = template;
        LastMeetingDate = meetingDate;
        LastAlreadyRecorded = alreadyRecorded;
        if (ThrowOnCall is not null) throw ThrowOnCall;
        return Task.FromResult<IReadOnlyList<ExtractedAction>>(Result);
    }
}

/// <summary>Stub <see cref="ITagsClient"/> — returns a canned tag list or throws.</summary>
public sealed class FakeTagsClient(Action? onCall = null) : ITagsClient
{
    public List<ExtractedTag> Result { get; set; } = new();
    public Exception? ThrowOnCall { get; set; }
    public int Calls { get; private set; }
    public LlmRequestConfig? LastConfig { get; private set; }
    public IReadOnlyList<SegmentDto>? LastSegments { get; private set; }
    public string? LastTemplate { get; private set; }

    public Task<IReadOnlyList<ExtractedTag>> ExtractAsync(
        LlmRequestConfig config, IReadOnlyList<SegmentDto> segments, string template,
        CancellationToken ct = default)
    {
        onCall?.Invoke();
        Calls++;
        LastConfig = config;
        LastSegments = segments;
        LastTemplate = template;
        if (ThrowOnCall is not null) throw ThrowOnCall;
        return Task.FromResult<IReadOnlyList<ExtractedTag>>(Result);
    }
}

/// <summary>Stub <see cref="ITranslationClient"/> — by default echoes each input prefixed with the target
/// language (so tests can assert what was translated), or throws.</summary>
public sealed class FakeTranslationClient(Action? onCall = null) : ITranslationClient
{
    /// <summary>Optional override: maps an exact input string to a fixed translation.</summary>
    public Dictionary<string, string> Map { get; } = new();
    public Exception? ThrowOnCall { get; set; }
    public int Calls { get; private set; }
    public string? LastLanguage { get; private set; }
    public LlmRequestConfig? LastConfig { get; private set; }

    public Task<IReadOnlyList<string>> TranslateAsync(
        LlmRequestConfig config, string targetLanguage, IReadOnlyList<string> texts,
        CancellationToken ct = default)
    {
        onCall?.Invoke();
        Calls++;
        LastLanguage = targetLanguage;
        LastConfig = config;
        if (ThrowOnCall is not null) throw ThrowOnCall;
        var result = texts
            .Select(t => string.IsNullOrWhiteSpace(t) ? t : Map.TryGetValue(t, out var m) ? m : $"[{targetLanguage}] {t}")
            .ToList();
        return Task.FromResult<IReadOnlyList<string>>(result);
    }
}

/// <summary>Returns a fixed embedding config and counts how many times it was asked for one.</summary>
public sealed class FakeEmbeddingSettingsResolver : IEmbeddingSettingsResolver
{
    public EmbeddingRequestConfig Config { get; set; } =
        new("https://emb.test/v1", "sk-emb", "nomic-embed-text", 768, 60, 32)
        {
            QueryPrefix = "search_query: ",
            DocumentPrefix = "search_document: ",
        };

    /// <summary>Replaced a recorded user id when embedding configuration moved to the platform: there is no
    /// longer a per-user answer to record, so the only thing worth observing is that it was consulted.</summary>
    public int Calls { get; private set; }

    public Task<EmbeddingRequestConfig> ResolveAsync(CancellationToken ct = default)
    {
        Calls++;
        return Task.FromResult(Config);
    }
}

/// <summary>Stub <see cref="IEmbeddingClient"/> — returns a deterministic unit vector per input (unless
/// <see cref="Vectors"/> overrides) and records the inputs it was asked to embed.</summary>
public sealed class FakeEmbeddingClient(Action? onCall = null) : IEmbeddingClient
{
    /// <summary>Optional exact outputs (one per input). When null, a fixed 3-d vector is returned per input.</summary>
    public IReadOnlyList<float[]>? Vectors { get; set; }
    public Exception? ThrowOnCall { get; set; }
    public int Calls { get; private set; }
    public EmbeddingRequestConfig? LastConfig { get; private set; }
    public IReadOnlyList<string>? LastInputs { get; private set; }

    public Task<IReadOnlyList<float[]>> EmbedAsync(
        EmbeddingRequestConfig config, IReadOnlyList<string> inputs, CancellationToken ct = default)
    {
        onCall?.Invoke();
        Calls++;
        LastConfig = config;
        LastInputs = inputs.ToList();
        if (ThrowOnCall is not null) throw ThrowOnCall;
        var result = Vectors ?? inputs.Select((_, i) => new[] { 1f, 0f, (float)i }).ToList();
        return Task.FromResult(result);
    }
}

/// <summary>Records emails it was asked to send; <see cref="Sent"/> toggles the return value to
/// simulate "SMTP configured" (true) vs the unconfigured fallback (false).</summary>
public sealed class FakeEmailSender : IEmailSender
{
    public bool Sent { get; set; } = true;
    public List<(string To, string Subject, string Body)> Messages { get; } = new();
    /// <summary>Attachments passed on the most recent send (empty when none).</summary>
    public List<EmailAttachment> LastAttachments { get; private set; } = new();

    public Task<bool> SendAsync(string to, string subject, string htmlBody,
        IEnumerable<EmailAttachment>? attachments = null, CancellationToken ct = default)
    {
        Messages.Add((to, subject, htmlBody));
        LastAttachments = attachments?.ToList() ?? new();
        return Task.FromResult(Sent);
    }
}

/// <summary>No-op <see cref="IWebhookPublisher"/> — records every call so a test can assert what would have
/// fired, without touching Redis or a real subscription table.</summary>
public sealed class FakeWebhookPublisher : IWebhookPublisher
{
    public List<(string EventType, Guid OwnerUserId, object Data)> Published { get; } = new();

    public Task PublishAsync(string eventType, Guid ownerUserId, object data,
        IReadOnlyList<string>? signals = null, object? platformData = null, object? dataWithContacts = null,
        object? dataWithFeedbackText = null, CancellationToken ct = default)
    {
        Published.Add((eventType, ownerUserId, data));
        return Task.CompletedTask;
    }
}

/// <summary>Stub <see cref="ISpeakerIdentifier"/> — returns a canned ranking and counts the calls, so
/// identification can be unit-tested without pgvector.
///
/// <para><see cref="Ranked"/> is the whole ranking, unfiltered by any threshold, exactly as the real one
/// returns it: what happens to those distances is <c>IdentificationRules</c>' business, and a fake that
/// pre-filtered would hide a rule that had stopped being applied.</para></summary>
public sealed class FakeSpeakerIdentifier : ISpeakerIdentifier
{
    public List<RankedCandidate> Ranked { get; set; } = [];
    public int Calls { get; private set; }

    /// <summary>The probe of the most recent call. Lets a test assert WHAT was ranked, not merely that
    /// ranking happened - the difference between "identification ran" and "identification ran on the
    /// stitched centroid rather than on whichever chunk arrived last".</summary>
    public float[]? LastProbe { get; private set; }

    /// <summary>Convenience for the common "one candidate at this distance" case.</summary>
    public void Nearest(Guid personId, string name, double distance) =>
        Ranked = [new RankedCandidate(personId, name, distance)];

    public Task<IReadOnlyList<RankedCandidate>> RankAsync(
        Pgvector.Vector embedding, int take = 2, CancellationToken ct = default)
    {
        Calls++;
        LastProbe = embedding.ToArray();
        return Task.FromResult<IReadOnlyList<RankedCandidate>>(Ranked.Take(Math.Max(1, take)).ToList());
    }
}

/// <summary>Stub <see cref="ISpeakerIdentification"/> that runs the real rules against a fake identifier and
/// a chosen operating point, so a controller test can exercise identification without a settings row.</summary>
public sealed class FakeSpeakerIdentification(
    FakeSpeakerIdentifier identifier, IdentificationThresholds? thresholds = null) : ISpeakerIdentification
{
    public FakeSpeakerIdentifier Identifier { get; } = identifier;
    public IdentificationThresholds Thresholds { get; set; } =
        thresholds ?? new IdentificationThresholds(0.30, 0.40, 0.05, 3000);

    /// <summary>Pairs a test can pre-decline, to exercise the rejected-pair guard without a database.</summary>
    public HashSet<(Guid SpeakerId, Guid PersonId)> Rejected { get; } = [];

    public Task ApplyAsync(
        IEnumerable<Diariz.Domain.Entities.Speaker> speakers,
        IReadOnlyDictionary<string, long> speechByLabel,
        CancellationToken ct = default) =>
        SpeakerLabeling.ApplyAsync(speakers, Identifier, Thresholds, speechByLabel, Rejected, ct);
}

/// <summary>Stub <see cref="IChatStreamClient"/> — yields a canned token sequence or throws. For the
/// tool-calling path, <see cref="ChunkRounds"/> scripts one delta list per model call (sequentially); when
/// empty, <see cref="StreamChunksAsync"/> falls back to streaming <see cref="Tokens"/> as content deltas.</summary>
public sealed class FakeChatStreamClient(Action? onCall = null) : IChatStreamClient
{
    public List<string> Tokens { get; set; } = ["Project", " Kickoff", " Recap"];
    public Exception? ThrowOnCall { get; set; }
    public int Calls { get; private set; }
    public LlmRequestConfig? LastConfig { get; private set; }
    public List<ChatMessage>? LastMessages { get; private set; }

    /// <summary>Scripted token output per <see cref="StreamAsync"/> call, joined to form that call's completion
    /// (the last entry repeats once drained). When empty, every call streams <see cref="Tokens"/>. Lets a
    /// map-reduce test give each call a distinct answer (to assert which output the row ended up with).</summary>
    public List<string> StreamRounds { get; set; } = new();
    /// <summary>The messages passed to each <see cref="StreamAsync"/> call, in call order.</summary>
    public List<IReadOnlyList<ChatMessage>> AllStreamMessages { get; } = new();
    private int _streamCall;

    /// <summary>Scripted output per <see cref="StreamChunksAsync"/> call (the last entry repeats).</summary>
    public List<List<ChatStreamDelta>> ChunkRounds { get; set; } = new();
    /// <summary>The messages passed to each <see cref="StreamChunksAsync"/> call.</summary>
    public List<IReadOnlyList<object>> ChunkCallMessages { get; } = new();
    /// <summary>The tool specs passed to each <see cref="StreamChunksAsync"/> call (null = none offered).</summary>
    public List<IReadOnlyList<object>?> ChunkCallTools { get; } = new();
    private int _chunkCall;

    public async IAsyncEnumerable<string> StreamAsync(
        LlmRequestConfig config, IReadOnlyList<ChatMessage> messages,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        onCall?.Invoke();
        Calls++;
        LastConfig = config;
        LastMessages = messages.ToList();
        AllStreamMessages.Add(messages.ToList());
        var round = _streamCall;
        _streamCall++;
        if (ThrowOnCall is not null) throw ThrowOnCall;
        var tokens = StreamRounds.Count > 0
            ? new List<string> { StreamRounds[Math.Min(round, StreamRounds.Count - 1)] }
            : Tokens;
        foreach (var t in tokens)
        {
            ct.ThrowIfCancellationRequested();
            yield return t;
            await Task.Yield();
        }
    }

    public async IAsyncEnumerable<ChatStreamDelta> StreamChunksAsync(
        LlmRequestConfig config, IReadOnlyList<object> messages,
        IReadOnlyList<object>? tools,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        onCall?.Invoke();
        Calls++;
        LastConfig = config;
        ChunkCallMessages.Add(messages.ToList());
        ChunkCallTools.Add(tools);
        // Mirror the pre-shaped {role, content} objects into LastMessages so tests can inspect the prompt
        // the same way they do for StreamAsync.
        LastMessages = messages.Select(ToChatMessage).ToList();
        if (ThrowOnCall is not null) throw ThrowOnCall;

        var deltas = ChunkRounds.Count > 0
            ? ChunkRounds[Math.Min(_chunkCall, ChunkRounds.Count - 1)]
            : Tokens.Select(t => new ChatStreamDelta(t, null, null)).ToList();
        _chunkCall++;

        foreach (var d in deltas)
        {
            ct.ThrowIfCancellationRequested();
            yield return d;
            await Task.Yield();
        }
    }

    /// <summary>Reads role/content off a pre-shaped message object (anonymous { role, content }).</summary>
    private static ChatMessage ToChatMessage(object m)
    {
        var t = m.GetType();
        var role = t.GetProperty("role")?.GetValue(m) as string ?? "";
        var content = t.GetProperty("content")?.GetValue(m) as string ?? "";
        return new ChatMessage(role, content);
    }
}

/// <summary>Stub <see cref="IChatToolSettingsResolver"/> — returns a fixed set of active tools (none by
/// default), so the chat controller behaves as the no-tools path unless a test opts in.</summary>
public sealed class FakeChatToolSettingsResolver : IChatToolSettingsResolver
{
    public List<Diariz.Api.Tools.IChatTool> ActiveTools { get; set; } = new();
    public bool MasterEnabled { get; set; }

    public Task<ChatToolSettings> ResolveAsync(Guid userId, CancellationToken ct = default) =>
        Task.FromResult(new ChatToolSettings(MasterEnabled, ActiveTools, []));
}

/// <summary>Stub <see cref="ITranscriptSearch"/> — returns canned results and records the arguments each
/// tool passed, so the tools can be unit-tested without a database.</summary>
public sealed class FakeTranscriptSearch : ITranscriptSearch
{
    public List<TranscriptHit> Hits { get; set; } = new();
    public List<RecordingHit> Recordings { get; set; } = new();
    public List<SpeakerCount> Counts { get; set; } = new();
    public List<SpeakerDuration> TalkTime { get; set; } = new();

    public (Guid UserId, string Phrase, string? Speaker, IReadOnlyList<Guid>? Scope, int Limit, Guid? RoomId)? LastSearch { get; private set; }
    /// <summary>How many times the engine was actually asked. Lets a test assert the caller *short-circuited*
    /// rather than searching - "returned nothing" and "never searched" are very different bugs.</summary>
    public int SearchCalls { get; private set; }
    public (Guid UserId, DateTimeOffset? From, DateTimeOffset? To, string? Name, string? Speaker, string? Contains, int Limit)? LastList { get; private set; }
    public (Guid UserId, string Phrase, string? Speaker, IReadOnlyList<Guid>? Scope)? LastCount { get; private set; }
    public (Guid UserId, IReadOnlyList<Guid>? Scope)? LastTalkTime { get; private set; }

    public Task<IReadOnlyList<TranscriptHit>> SearchAsync(
        Guid userId, string phrase, string? speakerName,
        IReadOnlyList<Guid>? recordingScope, int limit, Guid? roomId = null, CancellationToken ct = default)
    {
        SearchCalls++;
        LastSearch = (userId, phrase, speakerName, recordingScope, limit, roomId);
        return Task.FromResult<IReadOnlyList<TranscriptHit>>(Hits);
    }

    public Task<IReadOnlyList<RecordingHit>> ListRecordingsAsync(
        Guid userId, DateTimeOffset? from, DateTimeOffset? to, string? name, string? speaker,
        string? contains, int limit, CancellationToken ct = default)
    {
        LastList = (userId, from, to, name, speaker, contains, limit);
        return Task.FromResult<IReadOnlyList<RecordingHit>>(Recordings);
    }

    public Task<IReadOnlyList<SpeakerCount>> CountMentionsAsync(
        Guid userId, string phrase, string? speakerName,
        IReadOnlyList<Guid>? recordingScope, CancellationToken ct = default)
    {
        LastCount = (userId, phrase, speakerName, recordingScope);
        return Task.FromResult<IReadOnlyList<SpeakerCount>>(Counts);
    }

    public Task<IReadOnlyList<SpeakerDuration>> SpeakerTalkTimeAsync(
        Guid userId, IReadOnlyList<Guid>? recordingScope, CancellationToken ct = default)
    {
        LastTalkTime = (userId, recordingScope);
        return Task.FromResult<IReadOnlyList<SpeakerDuration>>(TalkTime);
    }
}

/// <summary>Records the jobs that would have been pushed onto the Redis stream.</summary>
/// <summary>Records what was enqueued. Not sealed, and the enqueue methods are virtual, so a test
/// can subclass it to make one queue fail - `new` would not do, since callers hold an IJobQueue
/// and a hidden method is never reached through the interface.</summary>
public class FakeJobQueue : IJobQueue
{
    public List<TranscriptionJob> Enqueued { get; } = new();
    public List<SummarizationJob> SummarizationEnqueued { get; } = new();
    public List<MeetingMinutesJob> MeetingMinutesEnqueued { get; } = new();
    public List<ActionsJob> ActionsEnqueued { get; } = new();
    public List<AudioMergeJob> AudioMergeEnqueued { get; } = new();
    public List<LiveChunkJob> LiveChunkEnqueued { get; } = new();
    public List<VoiceprintJob> VoiceprintJobs { get; } = new();
    public List<EmbeddingJob> EmbeddingEnqueued { get; } = new();
    public List<TagsJob> TagsEnqueued { get; } = new();
    public List<SectionSummaryJob> SectionSummaryEnqueued { get; } = new();
    public List<SectionMinutesJob> SectionMinutesEnqueued { get; } = new();
    public List<FormulaRunJob> FormulaRunJobs { get; } = new();

    /// <summary>The last value written to the worker-visible live-transcription flag, or null if never written.</summary>
    public bool? LiveTranscriptionEnabled { get; private set; }

    public virtual Task SetLiveTranscriptionEnabledAsync(bool enabled, CancellationToken ct = default)
    {
        LiveTranscriptionEnabled = enabled;
        return Task.CompletedTask;
    }

    public virtual Task EnqueueLiveChunkAsync(LiveChunkJob job, CancellationToken ct = default)
    {
        LiveChunkEnqueued.Add(job);
        return Task.CompletedTask;
    }

    public Task EnqueueAsync(TranscriptionJob job, CancellationToken ct = default)
    {
        Enqueued.Add(job);
        return Task.CompletedTask;
    }

    public Task EnqueueVoiceprintAsync(VoiceprintJob job, CancellationToken ct = default)
    {
        VoiceprintJobs.Add(job);
        return Task.CompletedTask;
    }

    /// <summary>Makes the summarisation enqueue fail, standing in for Redis being briefly unreachable.
    /// That window matters: whoever commits <c>Summarizing</c> alongside it must not leave the recording
    /// in a status only the (now non-existent) job could clear.</summary>
    public Exception? ThrowOnSummarizationEnqueue { get; set; }

    public Task EnqueueSummarizationAsync(SummarizationJob job, CancellationToken ct = default)
    {
        if (ThrowOnSummarizationEnqueue is not null) throw ThrowOnSummarizationEnqueue;
        SummarizationEnqueued.Add(job);
        return Task.CompletedTask;
    }

    /// <summary>Makes the minutes enqueue fail, for the same reason as <see cref="ThrowOnSummarizationEnqueue"/>:
    /// a caller that cleared a protection flag ahead of queueing must put it back when the queue refuses.</summary>
    public Exception? ThrowOnMeetingMinutesEnqueue { get; set; }

    public Task EnqueueMeetingMinutesAsync(MeetingMinutesJob job, CancellationToken ct = default)
    {
        if (ThrowOnMeetingMinutesEnqueue is not null) throw ThrowOnMeetingMinutesEnqueue;
        MeetingMinutesEnqueued.Add(job);
        return Task.CompletedTask;
    }

    public Task EnqueueActionsAsync(ActionsJob job, CancellationToken ct = default)
    {
        ActionsEnqueued.Add(job);
        return Task.CompletedTask;
    }

    public virtual Task EnqueueAudioMergeAsync(AudioMergeJob job, CancellationToken ct = default)
    {
        AudioMergeEnqueued.Add(job);
        return Task.CompletedTask;
    }

    public Task EnqueueEmbeddingAsync(EmbeddingJob job, CancellationToken ct = default)
    {
        EmbeddingEnqueued.Add(job);
        return Task.CompletedTask;
    }

    public Task EnqueueTagsAsync(TagsJob job, CancellationToken ct = default)
    {
        TagsEnqueued.Add(job);
        return Task.CompletedTask;
    }

    public Task EnqueueSectionSummaryAsync(SectionSummaryJob job, CancellationToken ct = default)
    {
        SectionSummaryEnqueued.Add(job);
        return Task.CompletedTask;
    }

    public Task EnqueueSectionMinutesAsync(SectionMinutesJob job, CancellationToken ct = default)
    {
        SectionMinutesEnqueued.Add(job);
        return Task.CompletedTask;
    }

    public Task EnqueueFormulaRunAsync(FormulaRunJob job, CancellationToken ct = default)
    {
        FormulaRunJobs.Add(job);
        return Task.CompletedTask;
    }
}

/// <summary>In-memory stand-in for the S3 store. Records uploads as byte arrays.</summary>
public class FakeAudioStorage : IAudioStorage
{
    public Dictionary<string, byte[]> Objects { get; } = new();

    /// <summary>Every key handed to <see cref="OpenReadAsync"/> or <see cref="OpenAsync"/>, in order.
    ///
    /// <para>Exists so a test can assert a code path did NOT touch storage - "this request was rejected
    /// before any blob was read" is otherwise unobservable, and a version that reads first and rejects
    /// afterwards passes every assertion about the response.</para></summary>
    public List<string> Reads { get; } = new();

    public Task EnsureBucketAsync(CancellationToken ct = default) => Task.CompletedTask;

    public async Task UploadAsync(string key, Stream content, string contentType, CancellationToken ct = default)
    {
        using var ms = new MemoryStream();
        await content.CopyToAsync(ms, ct);
        Objects[key] = ms.ToArray();
        // Like AWSSDK.S3: the uploaded stream is disposed, so a caller that touches it afterwards fails here too.
        await content.DisposeAsync();
    }

    public Task<Stream> OpenReadAsync(string key, CancellationToken ct = default)
    {
        Reads.Add(key);
        return Task.FromResult<Stream>(new MemoryStream(Objects[key]));
    }

    public Task<AudioBlob?> OpenAsync(string key, long? from = null, long? to = null, CancellationToken ct = default)
    {
        Reads.Add(key);
        if (!Objects.TryGetValue(key, out var bytes)) return Task.FromResult<AudioBlob?>(null);
        var start = (int)Math.Clamp(from ?? 0, 0, Math.Max(0, bytes.Length - 1));
        var end = (int)Math.Clamp(to ?? bytes.Length - 1, start, bytes.Length - 1);
        var len = end - start + 1;
        return Task.FromResult<AudioBlob?>(new AudioBlob(new MemoryStream(bytes, start, len), len, "audio/webm"));
    }

    public Task<long?> GetSizeAsync(string key, CancellationToken ct = default) =>
        Task.FromResult(Objects.TryGetValue(key, out var bytes) ? bytes.Length : (long?)null);

    public virtual Task DeleteAsync(string key, CancellationToken ct = default)
    {
        Objects.Remove(key);
        return Task.CompletedTask;
    }

    /// <summary>A recognisable stand-in. Nothing under test fetches it - the clipper is faked too - so this
    /// only has to be a stable, obviously-not-real string a test can assert was passed through.</summary>
    public Task<string> GetPresignedReadUrlAsync(
        string key, TimeSpan lifetime, CancellationToken ct = default) =>
        Task.FromResult($"https://fake.invalid/{key}");

    /// <summary>Called as each key is handed to the consumer. Lets a test observe state mid-enumeration -
    /// e.g. sampling backup progress while the archive is still being assembled.</summary>
    public Action<string>? OnKeyListed { get; set; }

    public async IAsyncEnumerable<string> ListKeysAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        foreach (var key in Objects.Keys.ToList())
        {
            OnKeyListed?.Invoke(key);
            yield return key;
        }
        await Task.CompletedTask;
    }
}

/// <summary>In-memory stand-in for the Postgres dump/restore. Records calls and round-trips bytes so the
/// MaintenanceController's archive/restore orchestration can be tested without pg_dump/pg_restore.</summary>
public sealed class FakeDatabaseBackup : IDatabaseBackup
{
    public byte[] DumpBytes { get; set; } = System.Text.Encoding.UTF8.GetBytes("FAKE-PG-DUMP");
    public byte[]? RestoredDump { get; private set; }
    public bool DumpCalled { get; private set; }
    public bool RestoreCalled { get; private set; }

    /// <summary>Thrown from <see cref="DumpToAsync"/> when set, to exercise a build that dies mid-archive.</summary>
    public Exception? DumpFailure { get; set; }

    public async Task DumpToAsync(Stream destination, CancellationToken ct = default)
    {
        DumpCalled = true;
        if (DumpFailure is not null) throw DumpFailure;
        await destination.WriteAsync(DumpBytes, ct);
    }

    public async Task RestoreFromAsync(Stream dump, CancellationToken ct = default)
    {
        RestoreCalled = true;
        using var ms = new MemoryStream();
        await dump.CopyToAsync(ms, ct);
        RestoredDump = ms.ToArray();
    }
}

/// <summary>Fixed schema version for tests (no EF migrations on the in-memory provider).</summary>
public sealed class FakeSchemaVersion(string current = "20260615111923_InitialCreate") : ISchemaVersion
{
    public string Current { get; set; } = current;
    /// <summary>The ordered migration list this "build" knows. Defaults to just the baseline.</summary>
    public List<string> Known { get; set; } = new() { current };
    /// <summary>Set true when <see cref="MigrateToCurrentAsync"/> is called - lets tests assert a forward-migrate ran.</summary>
    public bool Migrated { get; private set; }

    /// <summary>The mutating calls in order ("migrate", "reload-types"), so tests can assert sequencing.</summary>
    public List<string> Calls { get; } = new();

    public Task<string> CurrentAsync(CancellationToken ct = default) => Task.FromResult(Current);
    public IReadOnlyList<string> KnownMigrations => Known;
    public Task MigrateToCurrentAsync(CancellationToken ct = default)
    {
        Migrated = true;
        Calls.Add("migrate");
        return Task.CompletedTask;
    }
    public Task ReloadTypesAsync(CancellationToken ct = default) { Calls.Add("reload-types"); return Task.CompletedTask; }
}

/// <summary>Stub URL fetcher: returns canned text per URL (or null for "blocked/unreachable").</summary>
public sealed class FakeUrlFetcher : IUrlFetcher
{
    public Dictionary<string, string?> Texts { get; } = new();
    public List<string> Requested { get; } = new();

    public Task<string?> FetchTextAsync(string url, CancellationToken ct = default)
    {
        Requested.Add(url);
        return Task.FromResult(Texts.TryGetValue(url, out var text) ? text : null);
    }
}

/// <summary>In-memory <see cref="IDesktopAuthCodeStore"/> for unit tests: deterministic codes
/// (code-1, code-2, …) and one-shot redemption, mirroring the Redis GETDEL contract.</summary>
public sealed class FakeDesktopAuthCodeStore : IDesktopAuthCodeStore
{
    private readonly Dictionary<string, DesktopAuthTicket> _codes = new();
    private int _seq;

    public Task<string> MintAsync(Guid userId, string challenge, TimeSpan ttl)
    {
        var code = $"code-{++_seq}";
        _codes[code] = new DesktopAuthTicket(userId, challenge);
        return Task.FromResult(code);
    }

    public Task<DesktopAuthTicket?> RedeemAsync(string code)
    {
        if (code is not null && _codes.Remove(code, out var ticket))
            return Task.FromResult<DesktopAuthTicket?>(ticket);
        return Task.FromResult<DesktopAuthTicket?>(null);
    }
}

/// <summary>Stub <see cref="IFormulaRunner"/> — returns a canned <see cref="FormulaResult"/> or throws a
/// preset exception, and records the arguments it was called with, so <c>FormulasController.Run</c> can be
/// unit-tested without the LLM/context-assembly pipeline.</summary>
public sealed class FakeFormulaRunner : IFormulaRunner
{
    public FormulaResult Result { get; set; } = new()
    {
        Id = Guid.NewGuid(), RecordingId = Guid.NewGuid(), Name = "Result", Text = "Generated text.",
    };
    /// <summary>The formula <see cref="ValidateRecordingRunAsync"/> returns on the success path (the async
    /// controller reads its Id/Name to seed the pending result row).</summary>
    public Formula ValidatedFormula { get; set; } = new() { Id = Guid.NewGuid(), Name = "Result" };
    public Exception? ThrowOnCall { get; set; }
    public int Calls { get; private set; }
    public (Guid UserId, Guid RecordingId, Guid FormulaId)? LastCall { get; private set; }
    /// <summary>The (userId, formulaId) of the most recent <see cref="ValidateFormulaRunAccessAsync"/> call
    /// (the section run controller has no recording to record in <see cref="LastCall"/>).</summary>
    public (Guid UserId, Guid FormulaId)? LastFormulaAccessCall { get; private set; }

    public Task<FormulaResult> RunAsync(Guid userId, Guid recordingId, Guid formulaId, CancellationToken ct = default)
    {
        Calls++;
        LastCall = (userId, recordingId, formulaId);
        if (ThrowOnCall is not null) throw ThrowOnCall;
        return Task.FromResult(Result);
    }

    public Task<Formula> ValidateRecordingRunAsync(Guid userId, Guid recordingId, Guid formulaId, CancellationToken ct = default)
    {
        Calls++;
        LastCall = (userId, recordingId, formulaId);
        if (ThrowOnCall is not null) throw ThrowOnCall;
        return Task.FromResult(ValidatedFormula);
    }

    public Task<Formula> ValidateFormulaRunAccessAsync(Guid userId, Guid formulaId, CancellationToken ct = default)
    {
        Calls++;
        LastFormulaAccessCall = (userId, formulaId);
        if (ThrowOnCall is not null) throw ThrowOnCall;
        return Task.FromResult(ValidatedFormula);
    }
}

/// <summary>
/// No-op <see cref="IHubContext{THub}"/> that records every message sent so tests can assert
/// which SignalR notifications a controller pushed, without a real hub connection.
/// </summary>
public sealed class FakeHubContext : IHubContext<TranscriptionHub>
{
    private readonly FakeHubClients _clients;
    public FakeHubContext() => _clients = new FakeHubClients(() => ThrowOnSend);
    public List<SentMessage> Sent => _clients.Sent;

    /// <summary>When set, every send throws it - a SignalR backplane that is down, so a test can pin that a
    /// failed browser nudge does not cost the work that came before or after it.</summary>
    public Exception? ThrowOnSend { get; set; }

    public IHubClients Clients => _clients;
    public IGroupManager Groups { get; } = new FakeGroupManager();

    public sealed record SentMessage(string? Group, string Method, object?[] Args);

    private sealed class FakeHubClients(Func<Exception?> throwOnSend) : IHubClients
    {
        public List<SentMessage> Sent { get; } = new();
        private IClientProxy Proxy(string? group) => new FakeClientProxy(group, Sent, throwOnSend);

        public IClientProxy All => Proxy(null);
        public IClientProxy AllExcept(IReadOnlyList<string> excluded) => Proxy(null);
        public IClientProxy Client(string connectionId) => Proxy(null);
        public IClientProxy Clients(IReadOnlyList<string> connectionIds) => Proxy(null);
        public IClientProxy Group(string groupName) => Proxy(groupName);
        public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excluded) => Proxy(groupName);
        public IClientProxy Groups(IReadOnlyList<string> groupNames) => Proxy(null);
        public IClientProxy User(string userId) => Proxy(null);
        public IClientProxy Users(IReadOnlyList<string> userIds) => Proxy(null);
    }

    private sealed class FakeClientProxy(string? group, List<SentMessage> sink, Func<Exception?> throwOnSend) : IClientProxy
    {
        public Task SendCoreAsync(string method, object?[] args, CancellationToken ct = default)
        {
            if (throwOnSend() is { } ex) throw ex;
            sink.Add(new SentMessage(group, method, args));
            return Task.CompletedTask;
        }
    }

    private sealed class FakeGroupManager : IGroupManager
    {
        public Task AddToGroupAsync(string connectionId, string groupName, CancellationToken ct = default) => Task.CompletedTask;
        public Task RemoveFromGroupAsync(string connectionId, string groupName, CancellationToken ct = default) => Task.CompletedTask;
    }
}

/// <summary>Records every publish a controller makes, without touching the database.</summary>
public sealed class CapturingWebhookPublisher : IWebhookPublisher
{
    public readonly List<(string EventType, Guid Owner, object Data, IReadOnlyList<string> Signals,
        object? PlatformData, object? DataWithContacts)> Published = new();

    public Task PublishAsync(string eventType, Guid ownerUserId, object data,
        IReadOnlyList<string>? signals = null, object? platformData = null, object? dataWithContacts = null,
        object? dataWithFeedbackText = null, CancellationToken ct = default)
    {
        Published.Add((eventType, ownerUserId, data, signals ?? Array.Empty<string>(), platformData, dataWithContacts));
        return Task.CompletedTask;
    }
}

/// <summary>Records the spans an <see cref="ILlmTrace"/> caller opened, so telemetry can be asserted
/// without initialising the Sentry SDK. Follows the project's fakes-not-mocks convention.</summary>
public sealed class FakeLlmTrace : ILlmTrace
{
    public sealed class Recorded
    {
        public string Op { get; init; } = "";
        public string Description { get; init; } = "";
        public bool Finished { get; set; }
        public int? StatusCode { get; set; }
        public LlmUsage? Usage { get; set; }
    }

    public List<Recorded> Spans { get; } = new();

    public ILlmSpan StartSpan(string op, string description)
    {
        var rec = new Recorded { Op = op, Description = description };
        Spans.Add(rec);
        return new Span(rec);
    }

    private sealed class Span : ILlmSpan
    {
        private readonly Recorded _rec;
        public Span(Recorded rec) => _rec = rec;
        public void SetStatusCode(int statusCode) => _rec.StatusCode = statusCode;
        public void SetUsage(LlmUsage usage) => _rec.Usage = usage;
        public void Dispose() => _rec.Finished = true;
    }
}

/// <summary>An <c>.ics</c> client that owns no feeds - for tests about something else entirely, so they do not
/// have to care that the calendar has three sources.</summary>
public sealed class NoIcsFeeds : IIcsCalendarClient
{
    public Task<IReadOnlyList<CalendarEvent>> ListEventsAsync(
        Guid userId, DateTimeOffset timeMin, DateTimeOffset timeMax, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<CalendarEvent>>([]);

    public Task<(bool Ok, string? Error)> ProbeAsync(string url, CancellationToken ct = default) =>
        Task.FromResult((true, (string?)null));
}

/// <summary>An Outlook store with no connected devices. Companion to <see cref="NoIcsFeeds"/>.</summary>
public sealed class NoOutlookDevices : IOutlookCalendarStore
{
    public Task<IReadOnlyList<CalendarEvent>> ListEventsAsync(
        Guid userId, DateTimeOffset timeMin, DateTimeOffset timeMax, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<CalendarEvent>>([]);

    public Task<CalendarEvent?> GetEventAsync(Guid userId, string eventId, CancellationToken ct = default) =>
        Task.FromResult<CalendarEvent?>(null);

    public Task<bool> HasEnabledSourceAsync(Guid userId, CancellationToken ct = default) => Task.FromResult(false);
}

/// <summary>A Google client that is not connected - <c>ListEventsAsync</c> returns null, which is how the real
/// one signals "no grant / token revoked" as distinct from "no events".</summary>
public sealed class NoGoogleCalendar : IGoogleCalendarClient
{
    public Task<IReadOnlyList<CalendarEvent>?> ListEventsAsync(
        Guid userId, DateTimeOffset timeMin, DateTimeOffset timeMax, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<CalendarEvent>?>(null);

    public Task<CalendarEvent?> GetEventAsync(Guid userId, string eventId, CancellationToken ct = default) =>
        Task.FromResult<CalendarEvent?>(null);

    public Task<IReadOnlyList<CalendarListEntry>?> ListAllCalendarsAsync(Guid userId, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<CalendarListEntry>?>(null);
}

/// <summary>Records what the telemetry handler decided to log, so the handler can be tested without a
/// database or a channel.</summary>
public sealed class FakeLlmUsageSink : ILlmUsageSink
{
    public List<LlmCall> Calls { get; } = new();
    public void Record(LlmCall call) => Calls.Add(call);
}

/// <summary>Records the config a test call was made with, and returns a canned outcome.
///
/// The point of capturing the config is that the endpoint's job is RESOLUTION - which endpoint, which key,
/// which parameters after the layer walk - and that is invisible in the outcome it returns.</summary>
public sealed class FakeLlmTestProbe : ILlmTestProbe
{
    private readonly LlmTestOutcome _outcome;

    public FakeLlmTestProbe(LlmTestOutcome? outcome = null) =>
        _outcome = outcome ?? new LlmTestOutcome(
            true, 200, 10, 100, 1, 2, null, 3, "stop", "ok", "{}", null, null, null);

    public LlmRequestConfig? LastConfig { get; private set; }
    public IReadOnlyList<ChatMessage>? LastMessages { get; private set; }
    public int? LastMaxResponseChars { get; private set; }

    public Task<LlmTestOutcome> RunAsync(
        LlmRequestConfig config, IReadOnlyList<ChatMessage> messages, int maxResponseChars,
        CancellationToken ct = default)
    {
        LastConfig = config;
        LastMessages = messages;
        LastMaxResponseChars = maxResponseChars;
        return Task.FromResult(_outcome);
    }
}

/// <summary>Returns canned OCR text and records the config it was handed, so a controller test can prove
/// the resolved prompt and cap actually reached the client without a model to talk to.</summary>
public sealed class FakeOcrClient(string text = "Extracted text") : IOcrClient
{
    public string Text { get; set; } = text;
    public int Calls { get; private set; }
    public LlmRequestConfig? LastConfig { get; private set; }
    public string? LastDataUrl { get; private set; }

    public Task<string> ExtractAsync(LlmRequestConfig config, string dataUrl, CancellationToken ct = default)
    {
        Calls++;
        LastConfig = config;
        LastDataUrl = dataUrl;
        return Task.FromResult(Text);
    }
}

/// <summary>Hands back a fixed data URL without touching storage or Skia. The encoding itself is covered
/// by OcrImageBoundsTests and the integration suite; a controller test only cares that something was
/// encoded and passed on.</summary>
public sealed class FakeOcrImageEncoder : IOcrImageEncoder
{
    public int? LastMaxEdge { get; private set; }

    public Task<string> EncodeAsync(MeetingScreenshot shot, int maxEdge, CancellationToken ct = default)
    {
        LastMaxEdge = maxEdge;
        return Task.FromResult("data:image/png;base64,AAAA");
    }
}

/// <summary>Records what the controller asked ffmpeg for, so a test can assert the span and the source URL
/// without ffmpeg being installed. The bytes are a bare RIFF header - nothing under test decodes them.</summary>
public sealed class FakeAudioClipper : IAudioClipper
{
    public List<(string Url, long FromMs, long ToMs)> Calls { get; } = [];
    public byte[] Bytes { get; set; } = [0x52, 0x49, 0x46, 0x46]; // "RIFF"

    public Task<byte[]> ClipAsync(string sourceUrl, long fromMs, long toMs, CancellationToken ct = default)
    {
        Calls.Add((sourceUrl, fromMs, toMs));
        return Task.FromResult(Bytes);
    }
}

/// <summary>Records what was actually written to the log, rendered the way a text sink would render it.
///
/// <para>Exists so "this value is sanitised before it is logged" can be asserted rather than read. The
/// suites otherwise pass <c>NullLogger</c>, which discards the very thing under test - a log-forging guard
/// verified only by eye is a guard that can be deleted without any test noticing.</para></summary>
public sealed class CapturingLogger<T> : Microsoft.Extensions.Logging.ILogger<T>
{
    public List<(Microsoft.Extensions.Logging.LogLevel Level, string Message)> Entries { get; } = [];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

    public void Log<TState>(
        Microsoft.Extensions.Logging.LogLevel logLevel,
        Microsoft.Extensions.Logging.EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter) =>
        Entries.Add((logLevel, formatter(state, exception)));
}
