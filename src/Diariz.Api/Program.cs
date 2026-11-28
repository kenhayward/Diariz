using Diariz.Api.Services.Llm;
using System.Text;
using Amazon.S3;
using Amazon.Runtime;
using Microsoft.AspNetCore.DataProtection;
using Diariz.Api.Auth;
using Diariz.Api.Configuration;
using Diariz.Api.Hubs;
using Diariz.Api.Services;
using Diariz.Api.Tools;
using Diariz.Domain;
using Diariz.Domain.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using StackExchange.Redis;

// Computed before the host is built: Sentry's Release option (below, in the UseSentry block) needs it
// at host-configuration time. /health (near the bottom of this file) still reports the same value.
var appVersion = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.0.0";

var builder = WebApplication.CreateBuilder(args);

// Refuse to start on configuration that would run but should not (placeholder or missing secrets, default
// storage credentials, no persisted keyring, a non-https OAuth issuer). Development is exempt. See the class.
var startupConfig = StartupConfigValidator.Validate(builder.Configuration, builder.Environment.IsDevelopment());
if (startupConfig.Errors.Count > 0)
    throw new InvalidOperationException(
        "Refusing to start - fix these settings (usually in deploy/.env):" + Environment.NewLine + " - "
        + string.Join(Environment.NewLine + " - ", startupConfig.Errors));

// ---- Options ----
builder.Services.Configure<JwtOptions>(builder.Configuration.GetSection(JwtOptions.Section));
builder.Services.Configure<GoogleAuthOptions>(builder.Configuration.GetSection(GoogleAuthOptions.Section));
builder.Services.Configure<StorageOptions>(builder.Configuration.GetSection(StorageOptions.Section));
builder.Services.Configure<JobQueueOptions>(builder.Configuration.GetSection(JobQueueOptions.Section));
builder.Services.Configure<WorkerOptions>(builder.Configuration.GetSection(WorkerOptions.Section));
builder.Services.Configure<SummarizationOptions>(builder.Configuration.GetSection(SummarizationOptions.Section));
// The bottom of the LLM parameter layer stack. Its shipped values reproduce the request bodies that were
// hardcoded before 0.221.0, so an instance with no configured models behaves exactly as it did.
builder.Services.Configure<LlmDefaultsOptions>(builder.Configuration.GetSection(LlmDefaultsOptions.Section));
builder.Services.Configure<MeetingMinutesOptions>(builder.Configuration.GetSection(MeetingMinutesOptions.Section));
builder.Services.Configure<ActionsOptions>(builder.Configuration.GetSection(ActionsOptions.Section));
builder.Services.Configure<TagsOptions>(builder.Configuration.GetSection(TagsOptions.Section));
builder.Services.Configure<EmbeddingOptions>(builder.Configuration.GetSection(EmbeddingOptions.Section));
builder.Services.Configure<SectionSummaryOptions>(builder.Configuration.GetSection(SectionSummaryOptions.Section));
builder.Services.Configure<SectionMinutesOptions>(builder.Configuration.GetSection(SectionMinutesOptions.Section));
builder.Services.Configure<FormulaRunOptions>(builder.Configuration.GetSection(FormulaRunOptions.Section));
builder.Services.Configure<ChatOptions>(builder.Configuration.GetSection(ChatOptions.Section));
builder.Services.Configure<DictationOptions>(builder.Configuration.GetSection(DictationOptions.Section));
builder.Services.Configure<EmailOptions>(builder.Configuration.GetSection(EmailOptions.Section));
builder.Services.Configure<AppPublicOptions>(builder.Configuration.GetSection(AppPublicOptions.Section));
builder.Services.Configure<IdentificationOptions>(builder.Configuration.GetSection(IdentificationOptions.Section));
builder.Services.Configure<UploadOptions>(builder.Configuration.GetSection(UploadOptions.Section));
builder.Services.Configure<LiveCaptureOptions>(builder.Configuration.GetSection(LiveCaptureOptions.Section));
// The multipart form reader keeps its own body ceiling, enforced while binding the form and NOT raised by
// an action's [RequestSizeLimit]. Its 128 MB default sat below both nginx (1024m) and the upload endpoint's
// own 1 GiB limit, so a long recording failed with "Multipart body length limit 134217728 exceeded" before
// the action - and therefore before the app's own size check could explain itself. Every other multipart
// endpoint (attachments, screenshots, chat) stays bounded by its own smaller [RequestSizeLimit]; the
// stricter of the two always wins, so lifting this one does not loosen those.
builder.Services.Configure<FormOptions>(o => o.MultipartBodyLengthLimit = UploadOptions.MaxRequestBytes);
builder.Services.Configure<AttachmentOptions>(builder.Configuration.GetSection(AttachmentOptions.Section));
builder.Services.Configure<ScreenshotOptions>(builder.Configuration.GetSection(ScreenshotOptions.Section));
builder.Services.Configure<McpOptions>(builder.Configuration.GetSection(McpOptions.Section));
builder.Services.Configure<McpOAuthOptions>(builder.Configuration.GetSection(McpOAuthOptions.Section));
builder.Services.Configure<WebhookOptions>(builder.Configuration.GetSection(WebhookOptions.Section));
builder.Services.Configure<TelemetryOptions>(builder.Configuration.GetSection(TelemetryOptions.Section));

// Honour X-Forwarded-* from the reverse proxy (nginx/TLS terminator) so Request.Scheme/IsHttps reflect the
// browser's HTTPS — needed for the OAuth state cookie's Secure flag and any request-derived URLs. Believed only
// from loopback/private networks, where the proxy lives - see ForwardedHeadersTrust.
builder.Services.Configure<ForwardedHeadersOptions>(ForwardedHeadersTrust.Configure);

// ---- Optional error + performance reporting (GlitchTip / Sentry-compatible) ----
// Entirely absent unless a DSN is configured, matching how Summarization/Dictation are gated.
var telemetry = builder.Configuration.GetSection(TelemetryOptions.Section).Get<TelemetryOptions>()
                ?? new TelemetryOptions();
if (telemetry.Enabled)
{
    builder.WebHost.UseSentry(o =>
    {
        o.Dsn = telemetry.Dsn;
        o.Environment = telemetry.Environment;
        o.Release = appVersion;
        o.TracesSampleRate = telemetry.TracesSampleRate;
        // Never attach request bodies, cookies or user identifiers automatically.
        o.SendDefaultPii = false;
        // Three separate hooks because they redact three different shapes at three different
        // lifecycle points. Omitting any one of them leaves a disclosure path open.
        //  - Scrub covers the SentryEvent (Extra/Tags/Request), mutated in place and returned.
        //  - ScrubTransaction covers the *transaction* envelope. BeforeSend does NOT run for
        //    transactions, so without this the whole scrub was bypassed on the path that fires on
        //    EVERY request at TracesSampleRate above - leaking the SignalR hub's ?access_token=<JWT>
        //    and, via span descriptions, the query strings of outbound webhook URLs.
        //  - Breadcrumbs (emitted for every Information+ ILogger call by Sentry.Extensions.Logging,
        //    on by default inside Sentry.AspNetCore) are immutable once attached to an event -
        //    Breadcrumb.Data has no setter and SentryEvent.Breadcrumbs exposes no replace API - so
        //    ScrubBreadcrumb runs earlier and returns a rebuilt replacement instead.
        o.SetBeforeSend(SentryScrubber.Scrub);
        o.SetBeforeSendTransaction(SentryScrubber.ScrubTransaction);
        o.SetBeforeBreadcrumb(SentryScrubber.ScrubBreadcrumb);
    });
}

var jwt = builder.Configuration.GetSection(JwtOptions.Section).Get<JwtOptions>() ?? new JwtOptions();
var storage = builder.Configuration.GetSection(StorageOptions.Section).Get<StorageOptions>() ?? new StorageOptions();
var queue = builder.Configuration.GetSection(JobQueueOptions.Section).Get<JobQueueOptions>() ?? new JobQueueOptions();

// ---- Database ----
builder.Services.AddDbContext<DiarizDbContext>(opt =>
    opt.UseNpgsql(
        builder.Configuration.GetConnectionString("Postgres"),
        o => o.UseVector()));

// ---- Identity ----
builder.Services.AddIdentityCore<ApplicationUser>(o =>
    {
        o.Password.RequiredLength = 8;
        o.Password.RequireUppercase = true;
        o.Password.RequireLowercase = true;
        o.Password.RequireDigit = true;
        o.Password.RequireNonAlphanumeric = true;
        o.User.RequireUniqueEmail = true;
        SignInLockout.Apply(o.Lockout);
    })
    .AddRoles<IdentityRole<Guid>>()
    .AddEntityFrameworkStores<DiarizDbContext>()
    .AddDefaultTokenProviders(); // one-time account-setup token

// ---- Auth (JWT + personal API key) ----
// The default authenticate scheme is a forwarding policy scheme: a `Bearer dz_api_…` personal API token
// routes to the ApiKey handler, everything else (a JWT bearer, or no Authorization header for the
// SignalR/audio/backup query-string flows) routes to JWT. This makes a personal API key satisfy every
// [Authorize] variant - including the permission policies, which resolve the caller's group membership from
// the NameIdentifier claim that both schemes emit. Named schemes (e.g. the Mcp policy on /mcp) select their
// own scheme and are unaffected.
const string SmartAuthScheme = "smart";
builder.Services.AddAuthentication(SmartAuthScheme)
    .AddPolicyScheme(SmartAuthScheme, SmartAuthScheme, o =>
    {
        o.ForwardDefaultSelector = ctx =>
        {
            string auth = ctx.Request.Headers.Authorization!;
            return !string.IsNullOrEmpty(auth)
                   && auth.StartsWith("Bearer " + Diariz.Api.Services.ApiTokenService.TokenPrefix, StringComparison.Ordinal)
                ? Diariz.Api.Auth.ApiKeyAuthenticationHandler.SchemeName
                : JwtBearerDefaults.AuthenticationScheme;
        };
    })
    .AddJwtBearer(o =>
    {
        o.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            ValidIssuer = jwt.Issuer,
            ValidAudience = jwt.Audience,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwt.Key))
        };
        // Allow SignalR to authenticate via access_token query string.
        o.Events = new JwtBearerEvents
        {
            OnMessageReceived = ctx =>
            {
                // Allow query-string auth for connections that can't set an Authorization header:
                // the SignalR WS handshake, the <audio> element streaming a recording, opening an
                // attachment in a new browser tab, and an <img> tag loading a meeting screenshot (full
                // image or thumbnail).
                var token = ctx.Request.Query["access_token"];
                var path = ctx.HttpContext.Request.Path;
                var isRecordingAsset = path.StartsWithSegments("/api/recordings")
                    && (path.Value!.EndsWith("/audio", StringComparison.OrdinalIgnoreCase)
                        || path.Value!.EndsWith("/content", StringComparison.OrdinalIgnoreCase)
                        || path.Value!.EndsWith("/thumb", StringComparison.OrdinalIgnoreCase));
                // Folder-direct attachment files open in a new tab too (same reason as recording /content).
                var isSectionAsset = path.StartsWithSegments("/api/sections")
                    && path.Value!.EndsWith("/content", StringComparison.OrdinalIgnoreCase);
                // The platform backup is downloaded via an anchor href (can't set an Authorization header).
                var isBackup = path.StartsWithSegments("/api/maintenance")
                    && path.Value!.EndsWith("/backup", StringComparison.OrdinalIgnoreCase);
                if (!string.IsNullOrEmpty(token)
                    && (path.StartsWithSegments("/hubs") || isRecordingAsset || isSectionAsset || isBackup))
                    ctx.Token = token;
                return Task.CompletedTask;
            }
        };
    })
    // MCP personal-access-token scheme, used only by the /mcp endpoint (a bearer token pasted into Claude's
    // MCP config). Independent of the JWT session.
    .AddScheme<Diariz.Api.Auth.McpAuthSchemeOptions, Diariz.Api.Auth.McpBearerAuthenticationHandler>(
        Diariz.Api.Auth.McpBearerAuthenticationHandler.SchemeName, _ => { })
    // Personal REST-API token scheme (dz_api_…), routed here by the forwarding default selector above.
    .AddScheme<Diariz.Api.Auth.ApiKeyAuthSchemeOptions, Diariz.Api.Auth.ApiKeyAuthenticationHandler>(
        Diariz.Api.Auth.ApiKeyAuthenticationHandler.SchemeName, _ => { });
builder.Services.AddAuthorization(AuthorizationDefaults.Configure);

// ---- Storage (S3: SeaweedFS in compose) ----
builder.Services.AddSingleton<IAmazonS3>(_ =>
{
    var cfg = new AmazonS3Config
    {
        ServiceURL = storage.Endpoint,
        ForcePathStyle = storage.ForcePathStyle,
        AuthenticationRegion = "us-east-1",
        UseHttp = storage.Endpoint.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
    };
    return new AmazonS3Client(new BasicAWSCredentials(storage.AccessKey, storage.SecretKey), cfg);
});
builder.Services.AddSingleton<IAudioStorage, AudioStorage>();
// Stateless process launcher; ffmpeg comes from the API image (see its Dockerfile).
builder.Services.AddSingleton<IAudioClipper, FfmpegAudioClipper>();

// ---- Platform backup/restore (shells out to pg_dump/pg_restore — installed in the API image) ----
builder.Services.AddSingleton<IDatabaseBackup>(_ =>
    new PgToolsDatabaseBackup(builder.Configuration.GetConnectionString("Postgres")!));
builder.Services.AddScoped<ISchemaVersion, EfSchemaVersion>();
// Singleton: the in-flight archive build is shared state the status endpoint reads from another request.
builder.Services.AddSingleton<IBackupProgress, BackupProgress>();
// Platform authority, resolved from the caller's group membership on every request (never from a JWT claim).
builder.Services.AddScoped<IUserPermissions, UserPermissions>();
// Whether an account may still use the platform - asked by every long-lived credential path, not only sign-in.
builder.Services.AddScoped<IActiveAccounts, ActiveAccounts>();
builder.Services.AddScoped<IAuthorizationHandler, PermissionAuthorizationHandler>();
// Rooms. Nothing consumes this yet - phases 2b-2d wire it into the controllers.
builder.Services.AddScoped<IRoomScope, RoomScope>();
builder.Services.AddScoped<IPeopleDirectory, PeopleDirectory>();

// ---- Redis job queue ----
builder.Services.AddSingleton<IConnectionMultiplexer>(_ =>
    ConnectionMultiplexer.Connect(queue.RedisConnection));
builder.Services.AddSingleton<IJobQueue, RedisJobQueue>();
builder.Services.AddSingleton<IDesktopAuthCodeStore, RedisDesktopAuthCodeStore>();

// ---- Data Protection (encrypts user-supplied API keys at rest) ----
// In Docker, point DataProtection:KeysPath at a mounted volume so the keyring survives container
// recreates — otherwise stored API keys become undecryptable. Locally the default per-user keyring is fine.
var dpKeys = builder.Configuration["DataProtection:KeysPath"];
var dataProtection = builder.Services.AddDataProtection();
if (!string.IsNullOrWhiteSpace(dpKeys))
    dataProtection.PersistKeysToFileSystem(new DirectoryInfo(dpKeys));
builder.Services.AddSingleton<IApiKeyProtector, ApiKeyProtector>();

// ---- OAuth 2.1 authorization server for the MCP web connector (OpenIddict) ----
// Makes the API a spec-compliant OAuth 2.1 AS so claude.ai (and Desktop/Code) can add Diariz as a remote
// connector via a browser consent handshake, alongside the existing static dz_mcp_ token. This registers only
// the authorization server + its endpoints/keys; the interactive authorize/consent + token controllers and the
// /mcp resource-server validation are wired in later PRs.
var mcpOAuth = builder.Configuration.GetSection(McpOAuthOptions.Section).Get<McpOAuthOptions>() ?? new McpOAuthOptions();
if (mcpOAuth.Enabled)
{
    var appPublic = builder.Configuration.GetSection(AppPublicOptions.Section).Get<AppPublicOptions>() ?? new AppPublicOptions();
    var issuer = !string.IsNullOrWhiteSpace(mcpOAuth.Issuer) ? mcpOAuth.Issuer : appPublic.PublicUrl;
    // Persist the token signing/encryption certs next to the Data Protection keyring (same mounted volume), so
    // issued tokens survive a container recreate. With no keys volume (local dev) fall back to ephemeral certs.
    var oidcKeysDir = !string.IsNullOrWhiteSpace(mcpOAuth.KeysPath) ? mcpOAuth.KeysPath : dpKeys;

    // The canonical MCP resource identifier (token audience + protected-resource metadata), shared so token
    // issuance, validation, and the metadata document all agree.
    var mcpResource = OAuthResource.Resolve(issuer, overrideValue: null);
    builder.Services.AddSingleton(new McpResourceIdentifier(mcpResource));

    builder.Services.AddDiarizMcpOAuth(mcpOAuth, issuer, oidcKeysDir, builder.Environment.IsDevelopment(), mcpResource);
    // Bridges the SPA JWT consent screen to the browser-redirect /connect/authorize step (encrypted cookie).
    builder.Services.AddSingleton<IOAuthConsentTicketProtector, OAuthConsentTicketProtector>();
}

// ---- Email (account-setup link; no-op fallback when SMTP unconfigured) ----
builder.Services.AddSingleton<IEmailSender, SmtpEmailSender>();

// ---- Speaker identification (match recording speakers to enrolled voiceprints) ----
builder.Services.AddScoped<ISpeakerIdentifier, SpeakerIdentifier>();
builder.Services.AddScoped<ISpeakerIdentification, SpeakerIdentification>();
builder.Services.AddScoped<ISpeakerAssignment, SpeakerAssignment>();
builder.Services.AddScoped<IdentificationRescan>();

// ---- Summarisation (OpenAI-compatible endpoint + background consumer) ----
// Every LLM client disables HttpClient's own 100s timeout so the per-request timeout is the authority -
// otherwise a configured timeout above 100s was silently capped and slow local models timed out. That
// timeout is resolved per call (UserSettings.LlmTimeoutSeconds ?? PlatformSettings.LlmTimeoutSeconds ??
// the server option) and applied via a linked CTS in each client, so a user's override really does govern
// the call. Above the app, the proxy must allow at least as long - see apps/web/nginx.conf.
static void NoHttpTimeout(HttpClient c) => c.Timeout = System.Threading.Timeout.InfiniteTimeSpan;

// Where LLM calls may connect: never link-local/cloud-metadata addresses, and never the API's own loopback outside
// Development (a local `dotnet run` legitimately talks to a model server on localhost). LAN addresses stay allowed.
// Applied to every LLM client and to model discovery - see LlmEndpointGuard.
var llmAllowLoopback = builder.Environment.IsDevelopment();
SocketsHttpHandler GuardedLlmPrimaryHandler(bool allowAutoRedirect = true) => new()
{
    AllowAutoRedirect = allowAutoRedirect,
    ConnectCallback = LlmEndpointGuard.ConnectCallback(llmAllowLoopback),
};

// Every LLM client goes through AddLlmClient below rather than AddHttpClient directly, so LlmTelemetryHandler
// times the call and records its token usage. Registering it once here - instead of instrumenting each client -
// means a client added later is measured for free, which is the failure mode that matters: the gap this closes
// existed because nothing outside the ASP.NET request pipeline was ever instrumented at all.
builder.Services.AddSingleton<ILlmTrace, SentryLlmTrace>();
builder.Services.AddSingleton<ChannelLlmUsageSink>();
builder.Services.AddSingleton<ILlmUsageSink>(sp => sp.GetRequiredService<ChannelLlmUsageSink>());
builder.Services.AddHostedService<LlmUsageWriter>();
builder.Services.AddTransient<LlmTelemetryHandler>();
builder.Services.AddTransient<LlmRetryHandler>();
builder.Services.AddSingleton<IOutputLanguageResolver, OutputLanguageResolver>();
builder.Services.AddTransient<LlmOutputLanguageHandler>();

/// <param name="retry">Whether a refusal likely to clear on its own is tried again - see
/// <see cref="LlmRetryHandler"/>. On for everything that runs unattended, where a one-second blip used to
/// cost a recording its summary until somebody re-ran it by hand. Off for the administrator's connection
/// test, which exists to report exactly what the endpoint did, once.</param>
IHttpClientBuilder AddLlmClient<TClient, TImplementation>(
    Action<HttpClient>? configure = null, bool retry = true)
    where TClient : class where TImplementation : class, TClient
{
    var http = (configure is null
            ? builder.Services.AddHttpClient<TClient, TImplementation>()
            : builder.Services.AddHttpClient<TClient, TImplementation>(configure))
        .ConfigurePrimaryHttpMessageHandler(() => GuardedLlmPrimaryHandler());

    // The destination check goes OUTERMOST, so a refused endpoint is neither retried nor recorded as a call.
    http = http.AddHttpMessageHandler(() => new LlmEndpointGuardHandler(llmAllowLoopback));

    // Break letter runs a model's tokenizer cannot split (issue #841) - OUTSIDE the retry, so a retried
    // attempt resends the rewritten body, and outside telemetry, so the usage log records what was sent.
    http = http.AddHttpMessageHandler(() => new LongLetterRunHandler());

    // Write recording content in the user's chosen language (UserSettings.AiOutputLanguage). Also outside the
    // retry, so a retried attempt resends the instruction, and outside telemetry, which records what was sent.
    http = http.AddHttpMessageHandler<LlmOutputLanguageHandler>();

    // Retry OUTSIDE telemetry (added first = outermost), so each attempt is timed and recorded as its own
    // row. A retry that hid its attempts would make the usage log understate what the platform spent.
    if (retry) http = http.AddHttpMessageHandler<LlmRetryHandler>();
    return http.AddHttpMessageHandler<LlmTelemetryHandler>();
}

AddLlmClient<ISummarizationClient, SummarizationClient>(NoHttpTimeout);
AddLlmClient<IDictationClient, DictationClient>(NoHttpTimeout);
AddLlmClient<IActionsClient, ActionsClient>(NoHttpTimeout);
AddLlmClient<ITranslationClient, TranslationClient>(NoHttpTimeout);
AddLlmClient<IOcrClient, OcrClient>(NoHttpTimeout);
// The administrator's connection test. Registered like every other LLM client so its calls are timed and
// logged by LlmTelemetryHandler - a test that spent tokens invisibly would be the one call an admin could
// not account for. The one client with retry OFF: "Run test" answers the question "what does this endpoint
// do with these settings", and quietly trying twice more would both hide an intermittent endpoint and
// triple the cost of a button an admin presses while iterating on parameters.
AddLlmClient<ILlmTestProbe, LlmTestProbe>(NoHttpTimeout, retry: false);
// Model discovery: the one outbound call that takes an administrator-supplied URL. Auto-redirect OFF so a
// cooperating host cannot 3xx its way to a different (possibly internal) address after the administrator
// named a benign one - the same reasoning as the "webhooks" and "url-attachments" clients below. NOT an
// LLM client: it spends no tokens, so LlmTelemetryHandler would only ever record an empty call.
builder.Services.AddHttpClient<ILlmModelDiscoveryClient, LlmModelDiscoveryClient>()
    .ConfigurePrimaryHttpMessageHandler(() => GuardedLlmPrimaryHandler(allowAutoRedirect: false))
    .AddHttpMessageHandler(() => new LlmEndpointGuardHandler(llmAllowLoopback));
// The single rule for which models chat may use. Both LLM resolvers and the picker endpoint read it, so
// that "offered for chat" cannot mean three slightly different things.
builder.Services.AddScoped<IChatModelCatalog, ChatModelCatalog>();
builder.Services.AddScoped<ILlmSettingsResolver, LlmSettingsResolver>();
builder.Services.AddHostedService<SummarizationWorker>();
builder.Services.AddScoped<IFormulaRunner, FormulaRunner>();

// ---- Meeting minutes (shares the per-user summarisation config; its own stream + consumer) ----
AddLlmClient<IMeetingMinutesClient, MeetingMinutesClient>(NoHttpTimeout);
// Template-driven generation: two strategies (per-section vs single-call), chosen per run by the platform mode.
builder.Services.AddScoped<IMeetingTypeMinutesStrategy, PerSectionMinutesStrategy>();
builder.Services.AddScoped<IMeetingTypeMinutesStrategy, SingleCallMinutesStrategy>();
builder.Services.AddScoped<IMeetingTypeMinutesGenerator, MeetingTypeMinutesGenerator>();
builder.Services.AddHostedService<MeetingMinutesWorker>();
// Folder-level (section) roll-ups: their own streams/workers, reusing the per-user summarisation config +
// the arbitrary-prompt IMeetingMinutesClient to combine the included recordings' summaries/minutes.
builder.Services.AddHostedService<SectionSummaryWorker>();
builder.Services.AddHostedService<SectionMinutesWorker>();
// Async formula runs: run a saved formula over a recording (its own stream/worker), reusing the per-user
// summarisation config + IChatStreamClient to stream the completion.
builder.Services.AddHostedService<FormulaRunWorker>();
// Action extraction also runs in the pipeline (its own stream/worker), reusing IActionsClient (registered above).
builder.Services.AddHostedService<ActionsWorker>();
// Tag-cloud extraction runs in the pipeline too (its own stream/worker), sharing the per-user summarisation
// config; TagBackfillService enqueues jobs once at startup for recordings that predate the feature.
AddLlmClient<ITagsClient, TagsClient>(NoHttpTimeout);
builder.Services.AddHostedService<TagsWorker>();
builder.Services.AddHostedService<TagBackfillService>();

// ---- Semantic-search (RAG, M3) embeddings: its own endpoint/model config, stream + consumer, and a
// one-time startup backfill that indexes the existing library once an embeddings endpoint is configured. ----
AddLlmClient<IEmbeddingClient, EmbeddingClient>(NoHttpTimeout);
builder.Services.AddScoped<IEmbeddingSettingsResolver, EmbeddingSettingsResolver>();
builder.Services.AddHostedService<EmbeddingWorker>();
builder.Services.AddHostedService<EmbeddingBackfillService>();

// ---- Editable LLM prompt templates (summarise / extract-actions / meeting-minutes) ----
// Prefer the content root's prompts/ (dev + published output), else the app base dir. Read per use so edits
// apply without an API restart; a missing file falls back to the built-in default in code.
var promptsDir = Directory.Exists(Path.Combine(builder.Environment.ContentRootPath, "prompts"))
    ? Path.Combine(builder.Environment.ContentRootPath, "prompts")
    : Path.Combine(AppContext.BaseDirectory, "prompts");
builder.Services.AddSingleton<IPromptTemplateProvider>(_ => new FilePromptTemplateProvider(promptsDir));

// Scoped, not singleton: it holds a DbContext. Builds the real per-group prompt for the model editor's
// test call, from the same templates the pipeline reads above.
builder.Services.AddScoped<ILlmTestPromptFactory, LlmTestPromptFactory>();

// Prefer the content root's formulas/ (dev + published output), else the app base dir. Loaded once at boot.
var formulasDir = Directory.Exists(Path.Combine(builder.Environment.ContentRootPath, "formulas"))
    ? Path.Combine(builder.Environment.ContentRootPath, "formulas")
    : Path.Combine(AppContext.BaseDirectory, "formulas");

// The standard minutes templates, in the same markdown format. Loaded once at boot into MeetingTypeSeeder.
var meetingTypesDir = Directory.Exists(Path.Combine(builder.Environment.ContentRootPath, "meeting-types"))
    ? Path.Combine(builder.Environment.ContentRootPath, "meeting-types")
    : Path.Combine(AppContext.BaseDirectory, "meeting-types");

// ---- Localized export/email labels (runtime JSON, not compiled .resx) ----
// Prefer the content root's locales/ (present in dev and copied to the published output), falling back to
// the app base directory.
var exportLocalesRoot = Directory.Exists(Path.Combine(builder.Environment.ContentRootPath, "locales"))
    ? Path.Combine(builder.Environment.ContentRootPath, "locales")
    : Path.Combine(AppContext.BaseDirectory, "locales");
builder.Services.AddSingleton<IExportLocalizer>(_ => new JsonExportLocalizer(exportLocalesRoot));

// ---- Chat (streaming, reuses the per-user summarisation LLM config) ----
AddLlmClient<IChatStreamClient, ChatStreamClient>(NoHttpTimeout);
builder.Services.AddScoped<IChatContextResolver, ChatContextResolver>();
builder.Services.AddSingleton<IAttachmentExtractor, AttachmentExtractor>();
// Scoped, NOT singleton: it depends on IUrlFetcher, which is scoped. A singleton capturing a scoped service
// is a captive dependency and DI validation refuses it at startup.
builder.Services.AddScoped<IAttachmentTextResolver, AttachmentTextResolver>();
// Rescales a screen capture for a vision-model chat attachment. Stateless over IAudioStorage, so singleton.
builder.Services.AddSingleton<IVisionImageEncoder, VisionImageEncoder>();
builder.Services.AddSingleton<IOcrImageEncoder, OcrImageEncoder>();
// URL-attachment fetcher: a named client with auto-redirect OFF so each hop is re-checked against the
// SSRF guard (see UrlFetcher).
builder.Services.AddHttpClient("url-attachments")
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
builder.Services.AddScoped<IUrlFetcher, UrlFetcher>();
builder.Services.AddSingleton<IWebhookUrlValidator, WebhookUrlValidator>();
builder.Services.AddSingleton<IWebhookSecretProtector, WebhookSecretProtector>();
builder.Services.AddScoped<IWebhookPublisher, WebhookPublisher>();
builder.Services.AddScoped<WebhookDeliveryProcessor>();
// Auto-redirect OFF so a delivery target can't 3xx its way to a different (possibly internal) host after
// the SSRF guard already approved the subscription's URL.
builder.Services.AddHttpClient("webhooks", c => c.Timeout = TimeSpan.FromSeconds(10))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddHostedService<WebhookDeliveryWorker>();

// ---- Chat tool calling (built-in transcript tools) ----
builder.Services.AddScoped<ITranscriptSearch, TranscriptSearch>();
builder.Services.AddScoped<IChatTool, WhoSaidThatTool>();
builder.Services.AddScoped<IChatTool, WhatDidTheySayTool>();
builder.Services.AddScoped<IChatTool, ListRecordingsTool>();
builder.Services.AddScoped<IChatTool, SearchTranscriptsTool>();
builder.Services.AddScoped<IChatTool, WhenWasDiscussedTool>();
builder.Services.AddScoped<IChatTool, CountMentionsTool>();
builder.Services.AddScoped<IChatTool, ListActionItemsTool>();
builder.Services.AddScoped<IChatTool, GetRecordingSummaryTool>();
builder.Services.AddScoped<IChatTool, WhoAttendedTool>();
builder.Services.AddScoped<IChatTool, SpeakerTalkTimeTool>();
builder.Services.AddScoped<IChatTool, GetSegmentContextTool>();
// Single-recording read tools (also exposed over MCP): full transcript, minutes, and metadata.
builder.Services.AddScoped<IChatTool, GetTranscriptTool>();
builder.Services.AddScoped<IChatTool, GetMeetingMinutesTool>();
builder.Services.AddScoped<IChatTool, GetRecordingDetailsTool>();
// A write tool (emails the signed-in user their own address). On by default like the others; a user or
// operator can turn it off in Settings / Chat:DisabledTools.
builder.Services.AddScoped<IChatTool, SendEmailTool>();
// A write tool that saves prepared content to a transcript as a Markdown attachment (client resolves which).
builder.Services.AddScoped<IChatTool, AddAsAttachmentTool>();
// A write tool that runs a saved Formula over a recording and persists the result (also exposed over MCP).
builder.Services.AddScoped<IChatTool, RunFormulaTool>();
builder.Services.AddScoped<IChatToolRegistry, ChatToolRegistry>();
builder.Services.AddScoped<IChatToolSettingsResolver, ChatToolSettingsResolver>();
builder.Services.AddScoped<IChatToolOrchestrator, ChatToolOrchestrator>();

// ---- Google sign-in + data access (server-side OAuth; inert unless GoogleAuth is configured) ----
builder.Services.AddHttpClient<IGoogleAuthService, GoogleAuthService>();
builder.Services.AddScoped<IGoogleSignInHandler, GoogleSignInHandler>();
builder.Services.AddSingleton<IGoogleTokenProtector, GoogleTokenProtector>();
builder.Services.AddScoped<IGoogleTokenProvider, GoogleTokenProvider>();
builder.Services.AddScoped<IGoogleCalendarSelectionStore, GoogleCalendarSelectionStore>();
builder.Services.AddMemoryCache();
builder.Services.AddHttpClient<IGoogleCalendarClient, GoogleCalendarClient>();

// ---- External .ics calendar feeds (fetched behind an SSRF guard; auto-redirect OFF so each hop is
// re-checked against the resolved-IP allow-list, like the URL-attachment fetcher above). ----
builder.Services.AddHttpClient(IcsCalendarClient.HttpClientName)
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
builder.Services.AddScoped<IIcsCalendarClient, IcsCalendarClient>();

// ---- Desktop Outlook mirror. Unlike the two above there is nothing to fetch: only the user's own PC can
// read their local Outlook, so the desktop app pushes the window and this reads it back from our tables. ----
builder.Services.AddScoped<IOutlookCalendarStore, OutlookCalendarStore>();

// ---- The one place the three calendar sources are combined. Both the Calendar tab and recording-to-meeting
// matching go through this, so they can never again disagree about what calendars the user has. ----
builder.Services.AddScoped<ICalendarAggregator, CalendarAggregator>();

// ---- MCP server (in-process Streamable-HTTP /mcp endpoint; per-user token auth) ----
// The token services back both the management controller (JWT) and the /mcp bearer scheme.
builder.Services.AddSingleton<IMcpTokenService, McpTokenService>();
builder.Services.AddScoped<IMcpTokenAuthenticator, McpTokenAuthenticator>();
builder.Services.AddSingleton<IApiTokenService, ApiTokenService>();
builder.Services.AddScoped<IApiTokenAuthenticator, ApiTokenAuthenticator>();
builder.Services.AddScoped<IMcpResourceService, McpResourceService>();
var mcpOptions = builder.Configuration.GetSection(McpOptions.Section).Get<McpOptions>() ?? new McpOptions();
if (mcpOptions.Enabled)
{
    builder.Services.AddHttpContextAccessor();
    // The handler reads the current request's user/services via IHttpContextAccessor (its backing store is a
    // static AsyncLocal, so a plain instance captured here sees the live request). MapMcp runs it in-pipeline.
    var mcpHandlers = new Diariz.Api.Mcp.DiarizMcpHandlers(new HttpContextAccessor());
    var mcpVersion = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.0.0";
    // Shown to the user by MCP clients (the connector card / description banner) and to the model. Plain text,
    // no fancy dashes.
    const string mcpDescription =
        "Search and read your own Diariz meeting transcripts. Find who said what, when a topic came up, and how "
        + "long each person spoke; get a recording's summary, meeting minutes, action items, and attendees; and "
        + "email yourself a summary. Everything is scoped to your account.";
    const string mcpInstructions =
        "This server connects to the signed-in user's private Diariz meeting-transcription account. Use its "
        + "tools to answer questions about the user's OWN recordings: search transcripts, find who said a phrase "
        + "or when a topic was discussed, count mentions, list recordings, and read a recording's full "
        + "transcript, summary, meeting minutes, action items, attendees, or per-speaker talk time. Tool results "
        + "include markdown links back to the exact moment in a transcript - keep them so the user can click "
        + "through. The server can also email the user a message it composes, but only ever to their own "
        + "registered address. All access is scoped to the signed-in user; there is no access to other users' "
        + "data. Prefer these tools over guessing whenever the user asks about their meetings.";
    // The connector card icon points at the web app's logo (served at {PublicUrl}/logo.png). Only advertise it
    // when the public origin resolves to a reachable absolute URL; otherwise omit it (the client shows no icon).
    //
    // NOTE (claude.ai, verified Jul 2026): claude.ai's *custom* connector card does NOT render serverInfo.Icons
    // or serverInfo.Description at all - it shows a generic globe + the connector URL (see anthropics/claude-ai-mcp
    // #152, still open, and anthropics/claude-code #44675, closed-not-planned). First-party/directory connectors get
    // their icon+description from Anthropic's curated directory, not from this handshake. The one field that DOES
    // take effect is ServerInstructions below (it steers Claude's tool use even though it's never shown in the UI).
    //
    // We keep Icons/Description anyway: they're spec-correct (MCP 2025-11-25 / SEP-973) and light up automatically
    // if claude.ai ever honors them. The *only* thing that brands a custom connector today is a favicon trick:
    // claude.ai fetches https://www.google.com/s2/favicons?domain=<eTLD+1 of the connector URL>, so the icon is the
    // REGISTRABLE domain's apex favicon (shared across all its subdomains), not serverInfo.Icons and not a subdomain
    // favicon. On this deployment the connector lives under stocks-hayward.com, whose apex serves no favicon, so we
    // get the globe. When Diariz moves to its own domain (e.g. diariz.app), serve the Diariz logo as that domain's
    // APEX favicon and host /mcp under it - then the mark appears on the next (fresh-hostname) connector add.
    var mcpPublicUrl = (builder.Configuration.GetSection(AppPublicOptions.Section).Get<AppPublicOptions>()?.PublicUrl ?? "").TrimEnd('/');
    var mcpIcons = Uri.TryCreate($"{mcpPublicUrl}/logo.png", UriKind.Absolute, out var logoUri) && logoUri.Scheme is "http" or "https"
        ? new List<ModelContextProtocol.Protocol.Icon> { new() { Source = logoUri.ToString(), MimeType = "image/png", Sizes = ["616x616"] } }
        : null;
    builder.Services.AddMcpServer(o =>
        {
            o.ServerInfo = new ModelContextProtocol.Protocol.Implementation
            {
                Name = "Diariz",
                Title = "Diariz - Meeting Transcripts",
                Version = mcpVersion,
                Description = mcpDescription,
                // TODO: swap to the marketing site once it exists; GitHub for now.
                WebsiteUrl = "https://github.com/kenhayward/Diariz",
                Icons = mcpIcons,
            };
            o.ServerInstructions = mcpInstructions;
            o.Capabilities = new ModelContextProtocol.Protocol.ServerCapabilities
            {
                Tools = new ModelContextProtocol.Protocol.ToolsCapability(),
                Resources = new ModelContextProtocol.Protocol.ResourcesCapability(),
                Prompts = new ModelContextProtocol.Protocol.PromptsCapability(),
            };
            o.Handlers.ListToolsHandler = mcpHandlers.ListToolsAsync;
            o.Handlers.CallToolHandler = mcpHandlers.CallToolAsync;
            o.Handlers.ListResourcesHandler = mcpHandlers.ListResourcesAsync;
            o.Handlers.ReadResourceHandler = mcpHandlers.ReadResourceAsync;
            o.Handlers.ListPromptsHandler = mcpHandlers.ListPromptsAsync;
            o.Handlers.GetPromptHandler = mcpHandlers.GetPromptAsync;
        })
        // Stateless: no server-initiated messages, so each POST is self-contained (no session id / SSE stream).
        .WithHttpTransport(t => t.Stateless = true);
}

// ---- App services ----
builder.Services.AddScoped<ITokenService, TokenService>();
builder.Services.AddScoped<IPlatformSettingsService, PlatformSettingsService>();
builder.Services.AddScoped<IStorageUsage, StorageUsage>();
// One-time backfill of legacy recordings' SizeBytes (HEAD each blob), runs once after startup.
builder.Services.AddHostedService<StorageBackfillService>();
// Nightly audio-retention job: deletes audio blobs of old, transcribed, unprotected recordings when the
// Platform Administrator has opted in (off by default). Runs at the configured server-local time of day.
builder.Services.AddHostedService<AudioRetentionWorker>();
// Finalises live captures whose client vanished mid-meeting (see LiveRecordingReaper).
builder.Services.AddHostedService<LiveRecordingReaper>();
// Nightly LLM usage-log retention sweep: deletes LlmCall rows older than LlmUsageRetentionDays (0 = keep
// forever). Reuses AudioRetentionSchedule's server-local time of day.
builder.Services.AddHostedService<LlmUsageRetentionWorker>();
// Hourly check for indexes Postgres is maintaining but will never use (indisvalid = false), which a failed
// CREATE INDEX / REINDEX CONCURRENTLY leaves behind. Reports at Error level, so GlitchTip raises it - see
// InvalidIndexMonitor for why nothing else would ever notice. Postgres-only; a no-op elsewhere.
builder.Services.AddHostedService<InvalidIndexMonitorWorker>();
// Daily XTRIM of every job stream by MINID. Redis keeps an acknowledged stream entry forever, so without
// this all twelve streams grow without bound, in memory and in the AOF replayed at every restart. The
// window is deliberately a week - see StreamRetention for why trimming too eagerly is the worse failure.
builder.Services.AddHostedService<StreamRetentionWorker>();

builder.Services.AddControllers()
    .AddJsonOptions(o => JsonConfig.Apply(o.JsonSerializerOptions));
builder.Services.AddSignalR();
// Publish a curated OpenAPI document: only user-facing REST endpoints (api/* minus api/oauth), with a bearer
// security scheme declared so the in-app reference's Authorize works. See OpenApiCuration.
builder.Services.AddOpenApi("v1", options =>
{
    options.ShouldInclude = desc => Diariz.Api.OpenApi.OpenApiCuration.ShouldInclude(desc.RelativePath);
    options.AddDocumentTransformer<Diariz.Api.OpenApi.OpenApiCuration.SecuritySchemeTransformer>();
    options.AddDocumentTransformer<Diariz.Api.OpenApi.OpenApiCuration.TagDescriptionsTransformer>();
});

// Per-address budgets on the anonymous sign-in and OAuth routes; everything else is unlimited. See AuthRateLimits.
var authRateLimits = builder.Configuration.GetSection(AuthRateLimitOptions.Section).Get<AuthRateLimitOptions>()
                     ?? new AuthRateLimitOptions();
builder.Services.AddRateLimiter(o =>
{
    o.GlobalLimiter = AuthRateLimits.CreateLimiter(authRateLimits);
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.OnRejected = (context, _) =>
    {
        if (context.Lease.TryGetMetadata(System.Threading.RateLimiting.MetadataName.RetryAfter, out var retryAfter))
            context.HttpContext.Response.Headers.RetryAfter = ((int)Math.Ceiling(retryAfter.TotalSeconds)).ToString();
        return ValueTask.CompletedTask;
    };
});

builder.Services.AddCors(o => o.AddDefaultPolicy(p => p
    .WithOrigins(builder.Configuration.GetSection("Cors:Origins").Get<string[]>() ?? ["http://localhost:5173"])
    .AllowAnyHeader().AllowAnyMethod().AllowCredentials()));

var app = builder.Build();
foreach (var warning in startupConfig.Warnings) app.Logger.LogWarning("Configuration: {Warning}", warning);

// ---- Startup: migrate, seed, ensure bucket ----
await using (var scope = app.Services.CreateAsyncScope())
{
    var sp = scope.ServiceProvider;
    var db = sp.GetRequiredService<DiarizDbContext>();
    // Wait for Postgres rather than dying on it. On a redeploy the API and the database restart
    // together, and the API can reach this line first - measured at 0.9 seconds early on a real one,
    // where the resulting 57P03 propagated out of Main and killed the process. Docker restarted it
    // five seconds later, so it looked like a blip, but every request in that window failed.
    //
    // The compose healthcheck does not cover this: pg_isready polls every five seconds, so Postgres
    // can pass a check and still be starting when this connects. Only the migration is wrapped - once
    // it succeeds the database is demonstrably up, and the seeding below needs no waiting of its own.
    await StartupDatabaseWait.RunAsync(() => db.Database.MigrateAsync(), logger: app.Logger);
    await sp.GetRequiredService<IAudioStorage>().EnsureBucketAsync();
    await Seeder.SeedRolesAsync(sp);
    var seedUserId = await Seeder.SeedDefaultUserAsync(sp, app.Configuration);
    // Groups exist with their flags, and the seed user is always a Platform Administrator. Existing role
    // holders were moved into groups once, by the AddUserGroups migration - never on boot, or a demoted user
    // would be silently re-promoted from their stale AspNetUserRoles row.
    await Seeder.SeedPlatformAuthorityAsync(db, seedUserId);
    await Seeder.SeedFormulasAsync(db, BuiltInFormulaCatalog.LoadFrom(formulasDir, app.Logger));
    MeetingTypeSeeder.UseStandards(MeetingTypeCatalog.LoadFrom(meetingTypesDir, app.Logger));
    await MeetingTypeSeeder.SeedAsync(db);
    // Reconciles voiceprints holding a sample whose speaker no longer names that person. Convergent in
    // effect, so it is safe unconditionally and costs one query per boot once everything agrees.
    await VoiceprintRebuild.RunAsync(db, sp.GetRequiredService<IPeopleDirectory>(), app.Logger);
}

// Must run before auth/cookie handling so the pipeline sees the real client scheme.
app.UseForwardedHeaders();
// After forwarded headers (the budget is per CLIENT address) and before authentication (OpenIddict answers
// /connect/token there, without ever reaching an endpoint).
app.UseRateLimiter();

// The curated OpenAPI document, served in every environment under /api (so the existing nginx proxy covers
// it) and requiring auth - it backs the in-app API reference at /developers/api.
app.MapOpenApi("/api/openapi/{documentName}.json").RequireAuthorization();

app.UseCors();
app.UseAuthentication();
app.UseMiddleware<Diariz.Api.Auth.ApiTokenScopeMiddleware>();
app.UseAuthorization();
app.MapControllers();
app.MapHub<TranscriptionHub>("/hubs/transcription");
// MCP endpoint (Streamable HTTP), authenticated with the per-user MCP token scheme only.
if (mcpOptions.Enabled)
    app.MapMcp("/mcp").RequireAuthorization(Diariz.Api.Auth.McpBearerAuthenticationHandler.SchemeName);
app.MapGet("/health", () => Results.Ok(new { status = "ok", version = appVersion })).AllowAnonymous();

app.Run();

// Exposes the top-level-statement entry point to WebApplicationFactory<Program> in
// Diariz.Api.IntegrationTests (top-level statements otherwise generate an internal Program class that is
// invisible outside this assembly). Purely a testability marker - no runtime behavior.
public partial class Program;

