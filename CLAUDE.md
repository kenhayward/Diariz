# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Fork Filcronet (read first - overrides the workflow rules below)

This checkout is the **Filcronet fork** `marcocrotti69/Diariz`. Since 2026-11-28 all work happens **only on
the fork**: the upstream maintainer does not take our features, so nothing is proposed upstream any more.

- **Remotes:** `fork` = `https://github.com/marcocrotti69/Diariz.git` (ours: push here, issues and PRs here);
  `origin` = `kenhayward/Diariz` (upstream: **fetch only**, to pull in upstream changes - never push, never
  open issues or PRs there).
- **Where the rules below say `origin`, `main`, "open a PR" or "open an issue", read the fork:** branch from
  the fork's `main`, `git push -u fork <branch>`, PR into `marcocrotti69/Diariz:main`, issues on the fork.
  `gh` is not installed on the dev box: PRs and issues are opened from the browser
  (`https://github.com/marcocrotti69/Diariz/compare/main...<branch>`). Never commit, push, merge or open a PR
  without the user's go-ahead.
- **The engineering rules still apply unchanged:** TDD, i18n for every UI string, one release per PR with the
  version bump and release-notes entry, docs kept in lockstep (`docs/features.md`, README, `CAPABILITIES`,
  `docs/Data_Schema.md`, OpenAPI snapshot + n8n regeneration when the public API changes).
- **Release notes:** a fork release carries `fork: true` next to `pr:` in `apps/web/src/lib/releaseNotes/current.ts`,
  and `pr` is the **fork's** PR number (the fork's numbering started again from 1). Releases without `fork` are
  upstream ones and link to upstream PRs (`pullRequestUrl` in `apps/web/src/lib/appInfo.ts`). `GITHUB_URL` is the
  fork - the About box's source link must point at the code that is running (AGPL).
- **Issues:** the "every fix starts as an issue" rule applies on the fork; Issues must be enabled in the fork's
  GitHub settings first. Until they are, describe the symptom in the PR body instead.
- **Feature documentation lives in `docs/`** of this repo, next to the upstream docs: a design spec per feature
  in `docs/superpowers/specs/YYYY-MM-DD-<topic>-design.md` (the upstream's own convention), plus the usual
  `docs/features.md` / README / `CAPABILITIES` updates. The project's
  requirements, decisions and open questions (Italian, Filcronet standard) live in the separate documentation
  folder `E:\progetti\Microsoft\Diariz\Documentation` (`requisiti.md`, `decisioni.md`, `aperti.md`).
- **Never commit** `deploy/docker-compose.yml` local changes (Ollama service) or `start-diariz.ps1`: they are
  this machine's installation, not product code.

## What this is

Diariz is a multi-user voice/meeting transcription platform: record audio → upload → transcribe
server-side with **speaker diarization** + word-level timestamps → view speaker-labeled segments.

**Scope is well past the original M1.** Shipped: capture/transcribe/view (M1); multi-user auth +
RBAC, LLM summaries, meeting minutes, action items, tags, export and re-transcribe (M2); chat across
transcripts with **semantic (RAG) search** over pgvector fused with keyword search, and **speaker
identification** from enrolled voiceprints (M3); and **integrations** in both directions - a scoped
REST API with expiring personal tokens, an **MCP server** (with its own OAuth 2.1 server for the
claude.ai web connector), outbound webhooks ("Automations") and Workflow Signals. **M4 is in
progress**: the Windows desktop app has shipped and macOS is an unsigned beta; mobile, packaging and
live streaming are not built. Treat any "milestone N is not built" claim in older notes as stale -
see `README.md`'s roadmap and `docs/Overall_Synopsis_of_Platform.md` for the current truth.

For a one-screen picture of the runtime - components, the primary request path, external
dependencies and trust boundaries - open **`docs/Runtime_Architecture.html`** (generated from
`docs/Runtime_Architecture.archify.json`; see "Architecture diagram" below).

## Architecture & data flow

Four deployables, a shared domain library compiled into the API, and one published npm package -
communicating across process/language boundaries:

| Component | Stack | Path |
|---|---|---|
| API / auth / orchestration | ASP.NET Core (**.NET 10**) + EF Core + SignalR + OpenIddict | `src/Diariz.Api` |
| Domain model + migrations (library) | EF Core + Postgres/pgvector | `src/Diariz.Domain` |
| Transcription worker | Python: WhisperX (large-v3) + pyannote 4 + SpeechBrain ECAPA, GPU | `src/Diariz.Worker` |
| Web UI | React 19 + TS + Vite + Tailwind v4 | `apps/web` |
| Desktop shell | Electron (mic + system audio; Windows tray + macOS beta menu-bar) | `apps/desktop` |
| n8n community node (published to npm, not deployed here) | TypeScript, zero runtime deps | `integrations/n8n-nodes-diariz` |

**End-to-end flow:** client records → `POST /api/recordings` (multipart) → API stores the blob in
the S3 store (SeaweedFS) and a `Recording` row in Postgres → API creates a `Transcription` row (versioned) and
**enqueues a job on a Redis Stream** → Python worker `XREADGROUP`s the job, downloads the blob,
runs WhisperX→align→pyannote, and **POSTs segments back** to `internal/transcriptions/result` →
API persists `Segment`s + seeds `Speaker` rows → notifies the browser over **SignalR**
(`RecordingStatusChanged`) → the detail page refetches.

### Cross-boundary contracts (the non-obvious glue)

- **Redis Stream job queues - there are twelve, not one.** `RedisJobQueue` (`Api/Services/JobQueue.cs`)
  enqueues onto **12** streams (count the `StreamAddAsync` calls; the doc has twice said a number the code
  had outgrown). **Four** are consumed by the Python worker under consumer group `workers`:
  `transcription-jobs`, `audio-merge-jobs`, `voiceprint-jobs` and `live-chunk-jobs` (`worker/config.py`,
  which reads live chunks in a mode of its own so they cannot queue behind an hour of audio). The other
  **eight** are drained **in-process by the API's own `BackgroundService`s** - summarization, meeting minutes, section summary, section minutes, actions,
  tags, formula runs and embeddings (each `*Worker.cs` in `Api/Services` calls `StreamReadGroupAsync`).
  So "the worker" in a stack trace may mean either process: check which stream the job is on.
  `Program.cs` registers 18 `AddHostedService`s in total - the eight stream consumers, plus backfills
  (tag, embedding, storage), retention (audio, LLM usage), the webhook delivery worker, the live-capture
  reaper, the invalid-index monitor, the job-stream trimmer and the LLM usage writer. (That count has
  drifted twice - it said 15 while omitting the webhook worker and the reaper. If you add one, make the
  list add up to the number.)
- **Transcription job payload.** The job payload is JSON with **PascalCase**
  keys (`TranscriptionId`, `BlobKey`, `Model`) — produced by .NET, consumed by Python. The worker's
  callback bodies are also PascalCase so .NET model binding works. Keep both sides in sync when
  changing `TranscriptionJob` / `TranscriptionResult` / `Segment` shapes.
- **Worker → API callback** uses route `internal/transcriptions/*` and is authenticated by a shared
  secret header `X-Worker-Secret` (= `CALLBACK_SECRET`), **not** JWT. It is not user-facing.
- **Speaker identification (voiceprints).** The worker also emits a per-speaker **ECAPA embedding**
  (SpeechBrain `spkrec-ecapa-voxceleb`, 192-d) in the callback's `Speakers: [{Speaker, Embedding}]`
  (gated by `ENABLE_SPEAKER_EMBEDDINGS`; `pipeline._speaker_embeddings` pools each speaker's segment audio
  and L2-normalises). `WorkerCallbackController` stores it on `Speaker.Embedding` (`vector(192)`) and
  **auto-identifies** via `ISpeakerIdentifier` — but never overrides a manually-named speaker.
  Enrolment/reassignment/erasure live in `PeopleController` + `RecordingsController` (the `vector(192)`
  cosine match is Postgres-only, so it's faked in unit tests and verified in integration).
- **Identification is platform-wide, and so is every voiceprint.** `ISpeakerIdentifier.RankAsync` takes an
  embedding and nothing else: it scans **every** `Person` with an embedding who has not opted out, with no
  owner filter, and `PeopleDirectory.RecomputeVoiceprintAsync` averages **every** `VoiceSample` for that
  person, again with no owner filter. One person is one record and one centroid, however many colleagues
  contributed to it — which is what makes an erasure request a single deletion.
  The consequence is load-bearing and easy to miss: **an ordinary user, with no permission at all, changes
  recognition for the whole platform** whenever they name a speaker on their own transcript or confirm one
  in Review Voice Matches (both go through `ISpeakerAssignment.AssignAsync`, which enrols a sample and
  rebuilds the shared centroid). That is deliberate — only someone who was in the meeting can answer
  who a voice is — but it means any change to enrolment, exclusion or centroid maths is a change to
  everyone's recognition, not one user's. The counterweights are that automatic matches never enrol, an
  opted-out person can never be enrolled, and dropping a sample excludes rather than deletes it.
- **The four identification settings live on `PlatformSettings`**, not config: `IdentificationThreshold`
  (accept at or below), `IdentificationConfirmBand` (ask up to), `IdentificationMargin` (clear air over the
  runner-up) and `IdentificationMinSpeechMs`. They replace the compiled `Identification:Threshold`, and the
  decision is three-way — accept / suggest / ignore, per `IdentificationRules.Decide` — not a single
  cut-off. `Identification:Enabled` remains a server-level master switch.
- **Summarisation queue (in-process).** The archetype for all eight in-process streams above:
  `summarization-jobs` (consumer group `summarizers`) is **produced and consumed entirely within the
  API** — `RedisJobQueue.EnqueueSummarizationAsync`
  enqueues, and `Services/SummarizationWorker` (a `BackgroundService`; one of the API's eight stream consumers)
  reads it, calls an OpenAI-compatible `/chat/completions` endpoint (`SummarizationClient`), and writes the
  `Summary` (+ an auto-generated `Name` when the recording has none). It is a singleton, so it opens a DI
  scope per job; it XACKs even on failure (records a `Failed` status) to avoid poison-message loops.
- **Per-user summarisation config.** Config is resolved per recording-owner by
  `SummarizationSettingsResolver`: each field is the user's `UserSettings` value (table is 1:1 with the user;
  the API key is encrypted at rest via ASP.NET Data Protection — `IApiKeyProtector`, keyring persisted to the
  `DataProtection:KeysPath` volume) **?? the server `Summarization` defaults** (`SUMMARY_API_BASE`/`SUMMARY_API_KEY`/`SUMMARY_MODEL`).
  The resolved config flows into `SummarizationClient` (no longer reads `IOptions`). The Summarize endpoint
  returns 400 when neither user nor server has an endpoint; the worker **always listens** (so per-user-only
  configs work). Users manage their endpoint/model/key in the web Settings modal (`api/user/settings`); the
  key is **write-only** (GET returns only `hasApiKey`).
- **SignalR auth.** The hub (`/hubs/transcription`) requires JWT; browsers can't set Authorization
  headers on the WS handshake, so the token is passed as the `access_token` query string and picked
  up in `Program.cs` `OnMessageReceived`. Clients are auto-joined to a per-user group (group name =
  user GUID) so status events are scoped per user.

### Domain model notes

- **Transcriptions are versioned per recording** (`(RecordingId, Version)` unique). `Retranscribe`
  bumps the version; `GET /api/recordings/{id}` returns only the highest-version transcription (and its
  `Summary`, if any).
- **Recording naming.** `Recording.Title` is the auto descriptor; `Recording.Name` (nullable) is the
  user-editable display name (the UI shows `Name ?? Title`) and is also auto-filled by the summariser when
  unset. `Recording.Source` (`Microphone`/`System`/`Upload`) is captured at upload — **append only, never
  renumber** (ints in Postgres). `RecordingStatus` gained `Summarizing = 6` — same append-only rule.
- **File uploads** (the web "Upload" button) reuse `POST /api/recordings` with `source=Upload`. Only that
  source is gated: `AudioFormats` (pure, magic-byte sniff — never trusts the client extension/MIME) +
  `UploadOptions` (`Uploads:MaxBytes` 500 MB, `Uploads:AllowAac` — M4A/AAC is patented, so toggleable;
  royalty-free formats + MP3 always pass). Decoding is ffmpeg in the worker, so no new formats need worker
  changes. Uploads carry no client duration: the worker measures it (`pipeline._duration_ms`) and returns
  `TranscriptionResult.DurationMs`, which the callback backfills onto `Recording.DurationMs`; the worker also
  rejects audio over `MAX_AUDIO_SECONDS`.
- **Speaker renames are preserved across re-transcribes.** Worker emits diarization labels
  (`SPEAKER_00`...); the callback seeds a `Speaker` row per new label with `DisplayName = label`,
  and the UI's rename updates `DisplayName` only.
- **pgvector** search column is `vector(768)` on **`TranscriptChunk.Embedding`** (sized for `nomic-embed-text`),
  one row per windowed retrieval chunk. `Segment.Embedding` also exists but is a **legacy, always-null** slot,
  kept only to avoid a drop migration - do not count it to check whether search is indexed.
  Embeddings/RAG are **live**, not dormant: `EmbeddingWorker` fills `TranscriptChunks` off the `embedding-jobs`
  stream and chat/search read it (semantic results fused with keyword). Changing the embed model means
  a migration to resize the column **and** a re-embed of existing rows - the dimension is server-pinned
  (`Embedding__Dimension`) and must match the column, so a mismatch fails at query time, not at startup.
  `OnModelCreating` applies the pgvector extension + column **only when the provider is Npgsql**
  (`Database.IsNpgsql()`); under other providers (the in-memory test provider) the property is
  `Ignore`d. Keep new Postgres-only model config behind that same guard so unit tests can build the model.
- **Split queries are the app-wide default — you do not need `.AsSplitQuery()`.**
  `DiarizDbContext.OnConfiguring` sets `QuerySplittingBehavior.SplitQuery` (0.228.4), guarded on the provider
  being relational for the same reason as the `Database.IsNpgsql()` guards above — the in-memory unit provider
  would otherwise get a second provider registered and throw. Several collections hang off `Recording`
  (`Speakers`, `Actions`, `Tags`, `Transcriptions`→`Segments`), and EF's *own* default returns the **cartesian
  product** of every sibling collection an `Include` chain names. The results are identical either way — EF
  de-duplicates the product back into the right object graph — so it is invisible to behaviour and to any
  results-based test, and shows up only as row count and sort spill. Measured on prod before the fix: a
  recording-detail query returned 104,720 rows for 334 rows of real data and spilled 207 MB (0.228.2); an MCP
  read of the same recording returned 517,825 rows and spilled 1.97 GB (0.228.3). It compounds rather than
  plateauing, because the count is a *product* — each new action item multiplies the whole result again.
  It was fixed by hand twice, and both audits missed sites (nine across six files), which is why the default is
  inverted rather than left to discipline. Three things follow:
  - **Writing a query:** just write the `Include`s. The explicit `.AsSplitQuery()` calls still in
    `RecordingsController` and the MCP tools are redundant belt-and-braces, not a pattern to copy.
  - **Opting out:** `.AsSingleQuery()` where one statement is genuinely needed. The trade-off the default
    accepts is that split queries run as separate statements with no shared snapshot, so a collection could in
    principle be read either side of a concurrent write.
  - **The one real caveat:** a row-limiting operation (`Skip`/`Take`) on a query that also `Include`s a
    collection needs a deterministic `OrderBy`, or the separate statements can disagree. Nothing in the app
    does this today (every paged query projects with `Select` instead), so check it if you add one.
  `SplitQueryIntegrationTests`, `SplitQueryEverywhereIntegrationTests` and `GlobalSplitQueryIntegrationTests`
  pin all of the above; the last one asserts the real `Program.cs` host resolves a context with the default on,
  since a test proving only that *test-built* contexts get it would be a false positive.
- All user-scoped queries filter by `UserId` from the JWT `NameIdentifier` claim — preserve this
  ownership check on every recording endpoint.

### Architecture diagram

`docs/Runtime_Architecture.html` is a standalone, self-contained page (open it in a browser - no build,
no network) showing the 10 core runtime components, the primary capture → transcript path, external
dependencies and the trust boundaries. It is **generated**, not hand-edited: the source of truth is
`docs/Runtime_Architecture.archify.json`, rendered with the `archify` skill. To change it, edit the
JSON and re-render - never edit the HTML:

```bash
node <archify>/bin/archify.mjs deliver architecture \
  docs/Runtime_Architecture.archify.json docs/Runtime_Architecture.html \
  --quality showcase --repo-root . --json
```

The spec pins a **commit SHA** in `meta.repository.revision` and cites source files per component;
rendering **fails** if a cited path does not exist at that revision, so re-pin the revision when you
regenerate. The diagram deliberately carries supporting detail in its cards rather than extra edges -
add facts to a card, not a new arrow. It is a **reference doc, not a release-checklist target**: refresh
it when the component topology actually changes (a new deployable, queue, datastore or external
dependency), not for ordinary feature work.

## Test-driven development (required)

**This project uses TDD. Write the failing test first, watch it fail, then write the minimal code
to pass.** No production code without a failing test that preceded it. This applies to new features,
bug fixes, and behavior changes. When fixing a bug, first add a test that reproduces it (red), then
fix (green). Exceptions (throwaway spikes, generated code, pure config) need a human's sign-off.

Keep test output pristine — a passing run has no errors or warnings.

**The web suite enforces that, and you cannot check it locally on Windows.** `src/test-setup.ts` hooks
`console.error` and **fails any test that breaks the `act(...)` contract**, naming the source line. It
catches both of React's messages, which are the same defect wearing different clothes: *not wrapped in
act* (an update with no scope around it) and *not configured to support act* (a scope running while the
act environment is off, which is what awaiting a testing-library query **inside** an `act` scope does -
resolve the element first, then act on it). The second is intermittent, so it hid behind the first for a
release. A test that provokes an error on purpose declares it with `expectsConsoleError(/.../)` from the
same file rather than spying on `console.error` - a spy would take the console away from that guard for
the length of the test.

A local run now shows that output, but only because `vitest.config.ts` names its reporter explicitly.
Left implicit, vitest printed **nothing** a test logged on the Windows dev box while the identical run on
Linux printed all of it (issue #667) - which is how 143 `act()` warnings survived long enough to become
issue #665, with every local run looking pristine. **Do not remove `reporters: ["default"]`**, and treat a
silent local run with suspicion if you ever do: the failure mode is invisible by construction.

To reproduce exactly what CI sees, run the suite on Linux - mount the repo read-only into `node:24`, `tar`
everything except `node_modules` into the container, `npm ci`, then `npx vitest run`. The counts match CI.

## Versioning & release notes (required)

**`main` is branch-protected: every change lands through a Pull Request that passes CI - never commit or
push to `main` directly, and never merge locally.** So the **default way to finish any branch is to push it
and open a PR** (`git push -u origin <branch>` + `gh pr create`), not a local merge - do this without asking
unless the user says otherwise. Each PR must satisfy the release + docs rules below before it can merge.

**Every fix starts as a GitHub issue and ends with the PR closing it.** When the user asks for a bug or
problem to be fixed, **open a GitHub issue first** (`gh issue create`, before writing the fix) describing the
symptom, and then make the PR that fixes it **close that issue automatically** by putting a closing keyword in
the **PR body** - `Fixes #<n>` (or `Closes #<n>`) on its own line. Do this without asking. Notes:
- **Scope:** fixes only. A new feature, chore, refactor, or docs-only change does not need an issue unless the
  user asks for one - and if the user is *already* pointing at an existing issue, reuse that number instead of
  opening a duplicate.
- Write the issue from the **user-visible symptom** (what went wrong, how to reproduce, what was expected), not
  from the fix you are about to write - it is the record of the bug, and the PR is the record of the fix.
- **The issue consumes a number from the same sequence as PRs**, so the PR number is usually the issue number
  + 1 - but confirm it rather than assuming (it feeds the `pr:` field in
  `apps/web/src/lib/releaseNotes/current.ts`, which has to be written before `gh pr create` exists to
  report the real number).
- The closing keyword must be in the **PR body**; GitHub only auto-closes from the PR description or from a
  commit on the default branch, not from a PR title or a later comment. Verify the issue actually closed after
  the merge, and close it by hand if it did not.

**Every PR ships exactly one release: bump the version and add one release-notes entry.** The scheme
is **Major.Minor.Build** (currently `0.x`).

- **Bump rule:** a **functional enhancement** bumps **Minor +1 and resets Build to 0** (e.g. `0.1.2`
  → `0.2.0`); any other PR (fix / chore / docs / refactor) bumps **Build +1** (e.g. `0.2.0` → `0.2.1`).
  **Only bump Major when the user explicitly asks.**
- **The canonical version is `/version.json`, and seven files repeat it.** Bump them in lockstep:
  `apps/web/package.json`, `apps/desktop/package.json`, `src/Diariz.Api/Diariz.Api.csproj` (`<Version>`),
  `integrations/n8n-nodes-diariz/package.json` (which is what npm publishes under, so a stale one cannot be
  corrected after the fact), **and all three `package-lock.json` files** - web, desktop and n8n - each of
  which carries the version **twice**, at the top level and again in `packages[""]`. The lock files are the
  easy ones to forget: nothing reads them at runtime, so a stale value breaks nothing until `npm install`
  rewrites it and turns an unrelated dependency bump into a surprise version diff. Two of them sat at
  `0.197.4` for roughly sixty releases because the guard covered only the web one (issue #593).
  The web build injects the version (`__APP_VERSION__` via `vite.config.ts`/`vitest.config.ts`) and the API
  reports it at `GET /health`. `RECENT[0].version` in `apps/web/src/lib/releaseNotes/current.ts`
  **must equal** `version.json` (asserted by `releaseNotes/releases.test.ts`), and `versionMirrors.test.ts`
  asserts every mirror above.
- **Add a release entry** to the top of `RECENT` in **`apps/web/src/lib/releaseNotes/current.ts`** with:
  `version`, `date`, `pr` (the GitHub PR number), `headline`, a **PR-level prose `summary`** (enough for a
  user to understand the impact), and `added`/`changed`/`fixed` bullet lists as applicable. **That file is
  the only release-notes file an ordinary PR touches** - see "The release notes are epochs over an archive"
  below for what the other four are and why you must not import them.
- **When the app's scope changes**, update the About-box `CAPABILITIES` summary in
  **`apps/web/src/lib/appInfo.ts`** - it moved there in 0.260.0 so the eager About box and Help pages
  stop dragging the release history into the initial bundle - and the disclaimers list in
  `apps/web/src/components/AboutModal.tsx` if a new third-party library/model is introduced.
  `CAPABILITIES` is a **concise two-column markdown table** (`| Feature | Description |`, one line per
  feature) — add/edit a row, don't reintroduce long prose (the About box renders it via
  `renderMarkdown`; `.chat-md` table CSS in `apps/web/src/index.css` styles it).
- **Keep `README.md` current.** When a PR changes what the app does — a new user-facing feature, a stack
  change, or a shipped roadmap milestone — update the README in the same PR (it mirrors the
  `CAPABILITIES`/release-notes edits above). The README's **Features** section is a **two-column table**
  (`| Feature | Description |`, one concise line each) that links to **`docs/features.md`** — the canonical
  **full prose** feature list. On a feature change, update **all three in lockstep**: the README Features
  table row, the matching `docs/features.md` bullet, and the About-box `CAPABILITIES` table row (plus
  **Architecture**/**Roadmap** in the README when relevant). The README deliberately does **not** carry a
  version number (it would drift) — the version lives only in `version.json` / `releaseNotes/current.ts`.
- **The release notes are epochs over an archive, and summarisation is additive.** As of 0.260.0
  (PR #675) the history lives in `apps/web/src/lib/releaseNotes/`, split five ways, and **none of it is
  in the initial bundle any more** - that is most of what the PR was for (-197 KB gzip, -22%). Nothing
  enforces that but **who imports what**, which is why there is a test on the module graph itself.

  | File | Holds | Ends up in |
  |---|---|---|
  | `current.ts` | `RECENT` - releases since the last closed epoch. **The file every PR edits.** | both release-notes chunks |
  | `epochs.ts` | `EPOCHS` (the named spans) + `ARCHIVED_SPINE` (version+date for every archived release) | both release-notes chunks |
  | `epochSpan.ts` | derives an epoch's release count and date span from the spine | summary-page chunk |
  | `archive.ts` | `ARCHIVE` - every release already covered by an epoch, ~170 KB gzip | **drill-down chunk only** |
  | `index.ts` | barrel: types + `RECENT`. Deliberately does **not** re-export `ARCHIVE` | - |

  Both pages (`pages/ReleaseNotes.tsx`, `pages/EpochDetail.tsx`) are `lazy()` routes in `App.tsx`, and
  nothing eager imports `lib/releaseNotes` at all. The About box and Help read `lib/appInfo.ts` instead,
  which is why `CAPABILITIES` lives there and not with the releases.

  The page opens on the epoch cards, newest first, with an open "current" card for `RECENT`; clicking one
  lists **every release in that span verbatim**. So an epoch summary is a *chapter heading over an intact
  archive*, never a rewrite of it - nothing is merged, condensed, or dropped, and the drill-down is
  lossless. If you ever find yourself editing an existing `Release` entry to make an epoch summary read
  better, you have the direction backwards.

  Four rules that are invisible when broken:
  - **Only `pages/EpochDetail.tsx` may import `./archive`**, and the barrel must not re-export it. Adding
    `import { ARCHIVE }` to any eager module type-checks, renders correctly, and passes every other test
    while putting the whole history back on every page load. `bundleBoundary.test.ts` asserts the module
    graph directly, because nothing else would catch it.
  - **The epoch ranges must tile the archive** - every archived release in exactly one epoch, no gaps, no
    overlaps. A release falling between two epochs is simply never listed: no 404, no error. `epochs.test.ts`
    asserts this as **one equality over the whole archive**; per-epoch checks are the trap, since every
    epoch can be well-formed while the set leaves a hole.
  - **`ARCHIVED_SPINE` must mirror `ARCHIVE` exactly**, in the same order. It exists so the summary page can
    derive counts and date spans without loading the archive. An epoch stores **no** count or date span -
    both are derived (`epochSpan`), because a stored copy would be a second derivation agreeing only by luck.
  - **`current` is a reserved epoch id** (`OPEN_EPOCH_ID`), serving `/release-notes/current`. A real epoch
    taking it would silently shadow the newest releases.

  The directory is `releaseNotes/`, **not** `releases/`: `.gitignore` carries the Visual Studio rule
  `[Rr]eleases/`, which would silently omit the whole directory from the commit while everything still
  built and passed locally.

- **Closing an epoch is a deliberate, separate PR - not something an ordinary release PR does.** Leave
  `RECENT` growing; `releases.test.ts` fails above 80 entries, but that is a safety net, not the trigger.
  Close one when an **arc of work finishes** (the historical 30 epochs average ~16 releases, range 6-25),
  which is a judgement about narrative, not a count - so **ask the user** rather than closing one
  unprompted. Boundaries are chosen by **theme**, never by version or date: the minor version bumps on
  nearly every release, and the cadence is a flat 30-50 releases a week, so either would cut arcs in half.
  An epoch is a narrative, not a taxonomy - its range may contain a release its summary never mentions,
  which is fine precisely because the drill-down is lossless. To close one:
  1. Add the `Epoch` record at the **top** of `EPOCHS` in `epochs.ts` (`id`, `title`, `from`, `to`,
     prose `summary`; `from`/`to` are **inclusive** version bounds).
  2. Move those entries from `current.ts` to the **top** of `archive.ts`, unchanged and in order.
  3. Extend `ARCHIVED_SPINE` with the same `{ version, date }` pairs, in the same order.

  Get the order wrong between (2) and (3) and `epochs.test.ts` catches it; skip (3) entirely and the epoch
  card renders with a count of zero.

- **User help articles are NOT a fourth sync target.** `apps/web/src/content/help/**` is task-oriented
  "how do I / what happens if" prose written for a user inside the app; the README table,
  `docs/features.md`, and `CAPABILITIES` are *inventories* of what exists. Different genres, deliberately
  not kept in lockstep line for line. Update a help article when the **behaviour a user relies on**
  changes, not merely because a feature row changed. Content is **ASCII only** and each article carries a
  `title` / `summary` / `group` / `order` front-matter block; the `summary` is what the contextual `?`
  popover shows, so keep it to two or three sentences. `content/help/helpContent.test.ts` enforces all of
  that, and fails the build if a `<HelpButton topic="...">` points at an article that does not exist.
- **Keep the architecture & schema docs current.** Two reference docs must not be allowed to drift:
  `docs/Overall_Synopsis_of_Platform.md` (components, data flow, cross-boundary contracts, deployment) and
  `docs/Data_Schema.md` (every Postgres table + column/key/index/cascade, the pgvector columns/dimensions, the
  enums, and the S3 bucket/key layout). When a PR makes a **relevant change, update the matching doc in the
  same PR**:
  - **Schema / storage** (any new or changed entity, column, index, FK/cascade, migration, vector dimension,
    JSON blob, S3 bucket/key/lifecycle) → update **`Data_Schema.md`** (and its migration-history table).
  - **Architecture / major feature** (a new component or deployable, a new queue/stream or cross-boundary
    contract, a new external dependency or LLM/worker flow, an auth/RBAC change, a shipped milestone, a port
    change) → update **`Overall_Synopsis_of_Platform.md`**.

  A change can touch both (e.g. a feature that adds a table). Pure cosmetic/UI tweaks and bug fixes don't
  require a doc edit. These are internal docs (no version number) — like the README, they don't gate the
  version bump, but they must be accurate.
- **State the deployment surface in every PR.** When opening a PR, say whether shipping it needs a
  **desktop release** (a new installer, cut by pushing a `v*` tag) or just a **server redeploy**. The
  desktop app is a thin shell that loads the web app from the server origin, so it only needs a new release
  when the PR touches the **desktop shell** — `apps/desktop/src/**`, `apps/desktop/build/**`,
  `electron-builder.config.js`, or desktop dependencies. A desktop release now covers both the **Windows
  installer** and the **macOS `.dmg`** (built on a Mac). **Web (`apps/web`) and API (`src/Diariz.Api`)
  changes ship by redeploying the server** and
  are picked up by installed desktop apps automatically. A lockstep version bump to `apps/desktop/package.json`
  alone does **not** require a desktop release (desktop version numbers may skip). Docs/CI-only PRs need
  neither — say so.

- **Release checklist (run this for every user-facing PR).** Update all of these **in lockstep, in the same
  PR** (details for each are in the bullets above):
  1. `version.json` **and** its seven mirrors: `apps/web/package.json`, `apps/desktop/package.json`,
     `src/Diariz.Api/Diariz.Api.csproj`, `integrations/n8n-nodes-diariz/package.json`, and the three
     `package-lock.json` files (web, desktop, n8n - **two `version` fields in each**). Edit the lock files
     by hand rather than regenerating them; regenerating churns dependency resolution for no reason.
     `apps/web/src/lib/versionMirrors.test.ts` fails the build if any of them drifts - it exists because the
     n8n node silently sat at `0.1.0` for ~70 releases, and an npm version cannot be corrected once published.
  2. The `RECENT[0]` entry in `apps/web/src/lib/releaseNotes/current.ts` (must equal `version.json`).
  3. The About-box **`CAPABILITIES`** table row in `appInfo.ts` (on a scope change) + `AboutModal.tsx`
     disclaimers (on a new third-party library/model).
  4. The **README Features** table row.
  5. The **`docs/features.md`** prose bullet - the canonical full feature list; **always** update it alongside
     the README Features row, never one without the other.
  6. **`docs/Overall_Synopsis_of_Platform.md`** whenever architecture, a cross-boundary contract, an external
     dependency, an endpoint/port, or a deployment detail changes.
  7. `docs/Data_Schema.md` whenever schema/storage changes (see the schema bullet above).

  A pure bug-fix / cosmetic PR still does 1-2; it only touches 3-7 when the corresponding thing actually
  changed. A **docs/CI-only PR** skips 1-3 (no version bump) but keeps 4-7 accurate - say so in the PR.

- **Exclusion: `omi/` is out of scope for the whole release checklist.** `omi/` is a vendored copy of the
  open-source Omi wearable firmware + hardware (BasedHardware/omi, MIT), kept here as the base for an
  **exploratory side project**: repurposing the device for offline ambient capture that is later uploaded to
  Diariz. It is not built, tested, shipped, or referenced by any Diariz deployable. So a PR that **only**
  touches `omi/**` (including `omi/firmware/docs/**`):
  - does **not** bump `version.json` or any mirror, and adds **no** `RECENT` entry;
  - is **not** mentioned in `appInfo.ts` `CAPABILITIES`, `AboutModal.tsx`, `README.md`,
    `docs/features.md`, `docs/Overall_Synopsis_of_Platform.md`, `docs/Data_Schema.md`, or
    `apps/web/src/content/help/**`;
  - documents itself inside **`omi/firmware/docs/`** only.

  Say "omi/ only - excluded from the release checklist" in the PR body. This holds **until the side project
  produces a working device-to-Diariz path that a user can actually use**; the PR that first ships a
  user-facing capability (an upload/sync path, a settings surface, an API endpoint) is a normal Diariz PR and
  does the full checklist, and should also delete this exclusion. A PR that touches `omi/**` *and* Diariz code
  is a normal Diariz PR - the exclusion only covers the `omi/` half of the diff.

The About box (account menu → About) and the `/release-notes` page render from this data.

## Commands

### Backend (.NET API + Domain)
`Diariz.slnx` contains **only** the Api and Domain projects (the worker is Python, web/desktop are npm).

```bash
dotnet build Diariz.slnx
dotnet run --project src/Diariz.Api          # needs Postgres/Redis/S3 (SeaweedFS) reachable
```

### Tests (.NET)
Three test projects, all in `Diariz.slnx`:

| Project | Kind | Docker? |
|---|---|---|
| `tests/Diariz.Api.Tests` | Fast unit tests (xUnit) | No |
| `tests/Diariz.Api.IntegrationTests` | Integration tests (Testcontainers) | **Yes** |
| `tests/Diariz.Api.TestSupport` | Shared fakes/helpers (not a test project) | — |

```bash
dotnet test                                              # everything (needs Docker for integration)
dotnet test tests/Diariz.Api.Tests                       # fast unit tests only, no Docker
dotnet test tests/Diariz.Api.IntegrationTests            # integration only (needs Docker)
dotnet test --filter "FullyQualifiedName~WorkerCallback" # one class / name substring
dotnet test --filter "Name=Result_WithWrongSecret_ReturnsUnauthorized"  # one test
```

**Unit tests (`Diariz.Api.Tests`) — no Docker.** They use the **EF Core in-memory provider**
(`TestDb.Create()` gives each test an isolated database) and hand-rolled fakes for the external
boundaries. The fakes/helpers live in **`Diariz.Api.TestSupport`** (namespace
`Diariz.Api.Tests.Infrastructure`, shared with the integration project): `FakeJobQueue` (Redis),
`FakeAudioStorage` (the S3 store), `FakeHubContext` (SignalR — records the messages a controller pushed),
and `Http.Context(userId, headers)` (builds a `ControllerContext` with an authenticated user /
headers). **No mocking library** — add a fake to `TestSupport` rather than reaching for one.

**Integration tests (`Diariz.Api.IntegrationTests`) — needs Docker.** `ContainersFixture` (an
`ICollectionFixture`) spins up real **Postgres/pgvector, Redis, and SeaweedFS (S3)** via Testcontainers once
per run, applies EF migrations, and exposes connection strings + `CreateDbContext()`. All classes
share the `"integration"` collection so they run sequentially against one set of containers; tests
isolate via unique ids/keys rather than per-test databases. Use this layer for anything that depends
on real relational/query behavior, FK enforcement, the pgvector column, the Redis stream wire format,
or S3 round-trips.

**In-memory provider caveat:** it does not faithfully translate relational queries (e.g. it **ignores
ordering/`Take` inside a filtered `Include`**, and does not enforce FKs). Behavior like the "current =
highest-version transcription" rule in `RecordingsController.Get` is therefore `[Fact(Skip=...)]` in
the unit project and verified for real in the integration project instead. Don't "fix" a skipped unit
test by gaming the in-memory provider — move it to the integration harness.

The API **auto-runs EF migrations, seeds the default user, and ensures the S3 bucket on startup**
(`Program.cs`) — you do not run `database update` manually for normal dev.

That block **waits for Postgres rather than dying on it** (`StartupDatabaseWait`). On a redeploy the
API and the database restart together and the API can reach the migration first - measured 0.9s early on
a real one, where the resulting `57P03` propagated out of `Main` and killed the process. Docker restarted
it five seconds later so it read as a blip, but every request in that window failed. The compose
`condition: service_healthy` does not cover it: `pg_isready` polls every 5s, so Postgres can pass a check
and still be starting when the API connects. Only **availability** faults are waited on - a wrong password
or a broken migration fails immediately, because a container sitting quietly in a retry loop looks healthy
and explains nothing.

EF migrations (the `DbContext` lives in `Diariz.Domain`, but it's an ASP.NET host, so use the startup project):
```bash
dotnet ef migrations add <Name> --project src/Diariz.Domain --startup-project src/Diariz.Api
```
`DiarizDbContextFactory` exists for design-time tooling.

**Backup-restore compatibility:** platform restore accepts backups from older, forward-compatible schema
versions and migrates their data up to the current schema (see the backup/restore section in
`docs/Overall_Synopsis_of_Platform.md`). So if a new migration is **not** forward-restore-safe (a destructive
column drop/rename, a pgvector dimension change, a semantic data reshape that an older dump can't survive),
**bump `MaintenanceController.CurrentFormat` in the same PR** - that fence hard-rejects older backups instead
of silently corrupting them.

**A restore must end with `ISchemaVersion.ReloadTypesAsync()`** (`MaintenanceController.Restore` calls it after
the dump and any migration; issue #783). `pg_restore --clean` recreates the `vector` extension, so the type gets a
new OID that the running process's Npgsql type cache does not know; without the reload every query reading a
vector column throws `DataTypeName '-.-'`, and login is one of them (500 for everyone). The reload goes through
**EF's own connection** (`conn.ReloadTypesAsync()` then `NpgsqlConnection.ClearPool`) because EF owns the data
source - a separate `NpgsqlDataSource` would refresh its own cache and leave the app's stale. The guard is
`DatabaseBackupIntegrationTests.Restore_ThenVectorRead_OnADataSourceWarmedBeforeTheRestore_Succeeds`, which must
warm the data source *before* restoring: one created afterwards loads the new OID and cannot reproduce the bug.
Builds before 0.273.2 need `docker compose restart api worker web` after every restore instead. Also note that a
restore brings the old instance's **LLM endpoints** with it: `LlmModels` and
`PlatformSettings.DefaultLlmModelId` live in the database and override `SUMMARY_API_BASE` and the other `.env`
LLM settings, which only govern a fresh database.

### Worker (Python)
```bash
cd src/Diariz.Worker
pip install torch==2.7.1 torchaudio==2.7.1 --index-url https://download.pytorch.org/whl/cu128
pip install -r requirements.txt
HF_TOKEN=... REDIS_URL=redis://localhost:6379/0 API_BASE_URL=http://localhost:8080 python worker.py
```
**GPU compatibility (Blackwell / RTX 50-series, sm_120).** The worker pins the **cu128** torch
stack (CUDA 12.8 base image) because cu121/torch 2.5 only compiles kernels up to sm_90 — on a 5090
every job dies at model load with *"no kernel image is available for execution on the device"*. The stack is
**whisperx 3.8.6 + pyannote.audio 4 + torch 2.8 (cu128)**, and the pairing is deliberate: the identical
diarization pipeline on identical audio runs **~17x faster** under pyannote 4 than under 3.3.2 (measured,
one 60 s window: 32.1s -> 1.9s). Diarization was ~79% of what a live chunk cost, so this is what makes
live transcription keep up at all. A whole 60 s window went from ~40s of work to ~5s.

Pins that are still load-bearing (see `Dockerfile` / `requirements.txt`): `ctranslate2==4.6.3` is the
first version with sm_120 / CUDA 12.8 - whisperx 3.8 asks only for `>=4.5.0`, so this is now a floor
being met rather than a cap being forced, and it stays exact because a resolver free to pick 4.5.x would
silently drop Blackwell. `libpython3.10` is apt-installed for **torchcodec**, which whisperx 3.8 pulls
in and which otherwise cannot load its native library. `worker.py` still calls `torch_compat` to restore
`torch.load(weights_only=False)`, which the pyannote checkpoints need.

The `transformers` / `huggingface_hub` ceilings are **no longer about pyannote**: it was 3.3.2 passing
`use_auth_token` that forced them, and pyannote 4 does not. They remain only because whisperx 3.8.6 asks
for `huggingface-hub<1.0.0`.

**whisperx 3.8 moved two things that fail silently at import:** `DiarizationPipeline` is no longer
re-exported at `whisperx.DiarizationPipeline` (it is in `whisperx.diarize`), and its `use_auth_token`
kwarg became `token`. Both surface as an error on the first job rather than at startup, which is why
`pipeline._get_diarizer` has a test asserting the call shape rather than the import.

Diarization is gated: you **must** set `HF_TOKEN` and accept the `pyannote/speaker-diarization-3.1`
+ `pyannote/segmentation-3.0` terms on Hugging Face, or jobs fail. CPU-only: `DEVICE=cpu COMPUTE_TYPE=int8` (slow).

**ASR backend / AMD ROCm.** The Whisper step is pluggable via `ASR_BACKEND` (`config.py` → `pipeline._asr`):
`whisperx` = faster-whisper/CTranslate2 (CUDA default) or `whisper` = openai-whisper (pure PyTorch). The
PyTorch path exists so the worker can run on **AMD ROCm**, where CTranslate2 has no GPU support — see
`src/Diariz.Worker/Dockerfile.rocm` (base `rocm/pytorch`, no torch reinstall) and the standalone
`deploy/docker-compose.rocm.yml` (AMD GPU via `/dev/kfd` + `/dev/dri`, `ASR_BACKEND=whisper`). Alignment/
diarization/voiceprints are unchanged — PyTorch-ROCm keeps the **`"cuda"` device string**, so `DEVICE` stays
`cuda` on AMD. The API/web are vendor-agnostic; only the worker image differs. Initial target: Strix Halo
(gfx1151); ROCm inference is not yet hardware-validated (the ASR dispatch is unit-tested; CUDA path unchanged).

Worker tests (pytest, no GPU): `pip install -r requirements-test.txt && python -m pytest`. The suite
stubs `whisperx` (`tests/conftest.py`) so `torch`/CUDA aren't needed — it covers the callback contract
(`callback.py`), job orchestration + temp cleanup (`worker.handle`), and segment shaping
(`pipeline._shape_segments`). The shaping logic is extracted into `_shape_segments` precisely so it can
be unit-tested without the models; keep new pure transforms similarly separable from the whisperx calls.

### Web
```bash
cd apps/web
npm run dev        # http://localhost:5173, proxies /api and /hubs to :8080
npm run build      # tsc typecheck + vite build
npm test           # vitest (jsdom); npm run test:watch for the watch loop
```
Vitest config is in `vitest.config.ts` (kept separate from `vite.config.ts` so the production
build doesn't depend on vitest). Tests are `src/**/*.test.ts(x)`, excluded from the build's `tsc`
via `tsconfig.json`. Component testing is wired: `@testing-library/react` + the react plugin in
`vitest.config.ts`, with `src/test-setup.ts` booting i18n (pinned to `en`). The established pattern is
`vi.mock` of `../lib/api` / `../lib/signalr` / `../lib/rooms`, rendering inside `MemoryRouter` +
`QueryClientProvider` + `SelectionProvider` — see `components/RecordingsPanel.test.tsx`.

### Desktop (Electron — Windows system-tray + macOS menu-bar app)
```bash
cd apps/desktop && npm run dev    # DIARIZ_DEV=1 → loads the Vite dev server, skips first-run setup
npm test                          # pure unit tests (node --test, no Electron)
npm run dist                      # NSIS installer on Windows; unsigned .dmg on macOS (run on a Mac)
```
A **thin tray shell** (`apps/desktop/src/`): `main.js` owns the tray, single-instance
lock, close-to-tray, and a **first-run setup window** (`setup.html`) that stores the **server address**
(validated via `GET {url}/health`) in `electron-store`. The main window then **loads the web app from that
server origin** (so the SPA is same-origin — no bundled SPA, no API-base override needed; the old
`__DIARIZ_API_BASE__` is gone). Only the shell can capture **system audio**
(`setDisplayMediaRequestHandler` → `audio: "loopback"`; the **same** handler captures **macOS
ScreenCaptureKit** system audio on Electron 43 / macOS 13+, granted via the Screen Recording permission - no
mac-specific code needed); it exposes `window.diariz.isElectron` to enable the "System audio" recorder
option. Releases: `electron-builder` via `.github/workflows/desktop-release.yml` on a `v*` tag → GitHub
Releases (or a self-hosted feed when `DIARIZ_PUBLISH=generic`). The tag currently builds **Windows only**
(NSIS); the unsigned macOS `.dmg` is built by hand on a Mac until the signed CI job lands.

**Tray-driven recording (phase 2).** The tray menu can start/stop recording. Recording itself always
happens in the **web app's** `MediaRecorder` (the desktop has no recorder of its own), so the two sides
talk over IPC: the preload exposes `window.diariz.onTrayCommand(cb)` (tray → renderer `start`/`stop`) and
`reportRecorderState(state)` (renderer → tray phase). The web `Recorder` connects them via
`apps/web/src/lib/trayRecorder.ts` and drives the **same single recorder** as the on-screen button; it
reports `idle/recording/uploading/error` back. `main.js` keeps the recorder state machine, renders the
dynamic menu/tooltip from the **pure** `src/recorderState.js` model (`trayRecorderItems`/`trayTooltip`/
`notificationFor`, unit-tested with `node --test`), runs a 1 s ticker to keep the `Stop Recording (mm:ss)`
label live, and raises Windows `Notification`s on start/upload. The record items are disabled until the
renderer reports `ready` (loaded + signed in).

**Auto-update + launch-at-login (phase 3).** `setupAutoUpdater()` runs **only in a packaged build**
(`app.isPackaged`; it lazily `require`s `electron-updater`, so dev `npm start` never loads it) and uses the
**same publish feed** electron-builder ships in `app-update.yml` (GitHub Releases, or a fork's generic feed).
It auto-downloads in the background (on launch + every 6 h + a manual **Check for Updates…** tray item); on
`update-downloaded` it shows a notification and a **Restart to update (x.y.z)** tray item (→
`autoUpdater.quitAndInstall()`; `autoInstallOnAppQuit` also applies it on a normal quit). The user-facing
copy/menu item come from the **pure** `src/updateState.js` model (`updateRestartItem`/`notificationForUpdate`,
unit-tested) — automatic checks stay silent, manual checks always give feedback. An **Open at Login / Start
with Windows** tray checkbox (platform-aware label) toggles `app.setLoginItemSettings({ openAtLogin })` (off
by default). Builds are **unsigned** for now (code signing is deferred), so SmartScreen may warn on first
install.

**macOS (Electron — beta, unsigned).** The same shell runs on macOS as a **dock + menu-bar** app
(hide-to-menu-bar on window close). Platform branches in `main.js` (`process.platform === "darwin"`): a
minimal **app menu** (`appMenu`/`editMenu`/`windowMenu` roles - so Cmd-Q/C/V work), a **monochrome Template
menu-bar icon** (`build/trayTemplate.png` + `@2x`, a microphone glyph generated by `build/make-tray-icon.js`,
icon-only - a title made it too wide behind the notch), `setAppUserModelId` guarded to win32, and an **"Open
in Browser"** tray item. **Updates:** Squirrel.Mac can't update an unsigned app and there's no mac feed, so
on darwin `setupAutoUpdater`/`checkForUpdates` skip electron-updater and use a **manual GitHub-Releases
check** (`isNewerVersion` in `updateState.js` vs the latest tag; opens the Releases page when newer).
electron-builder `mac` block is `identity: null` (unsigned) → a `.dmg` that opens via right-click → Open.
**Deferred to later macOS milestones:** Developer ID signing + notarization + Squirrel.Mac auto-update (needs
an Apple Developer account), a `macos-14` CI job (one `v*` tag then builds both OSes), and **Sign in with
Apple**. Design: `docs/macOS_Desktop_App_Guide.md`.

### Full stack (Docker)
```bash
cd deploy
cp .env.example .env      # JWT_KEY, CALLBACK_SECRET, REDIS_PASSWORD, POSTGRES_PASSWORD, S3_ROOT_*/S3_APP_* (NewS3Keys.cmd), APP_PUBLIC_URL, HF_TOKEN
docker compose up --build # web, api, postgres, redis, s3 (SeaweedFS), GPU worker
```
Required secrets use `${VAR:?}`, so compose names a missing one instead of starting with it blank, and the API
itself refuses (outside Development) to start on a placeholder or too-short key (`StartupConfigValidator`).
Unit/integration hosts run as Development, so they are exempt. The Compose project is named **`diariz`** (top-level `name:` in `docker-compose.yml`; Docker forces
lowercase, so it is `diariz` not `Diariz`) rather than defaulting to the `deploy` directory name. The
**`web`** service builds `apps/web` (`apps/web/Dockerfile`) and serves the static SPA via nginx at
**http://localhost:8081**, proxying `/api`, `/hubs`, and `/mcp` to the `api` container (same-origin, so no CORS
needed — `apps/web/nginx.conf`). `/mcp` (the MCP server, Streamable HTTP) is proxied with `proxy_buffering off`
so the SSE stream isn't stalled; any **outer** reverse proxy in front of the web container must forward `/mcp`
(buffering off) too, or Claude can't connect. nginx resolves `api` **once, at startup** (a static
`proxy_pass http://api:8080`, no `resolver`), so whenever the `api` container is **recreated** - an `up -d` after an
env change, not a plain restart - it comes back on a new IP and every `/api` call 502s until `web` is restarted
too (`BringUpWebApi.cmd` orders this). The GPU worker needs the NVIDIA Container Toolkit on Linux (Docker Desktop
on Windows provides the GPU path itself); for CPU comment out the `deploy.resources` GPU block and set
`WORKER_DEVICE=cpu WORKER_COMPUTE_TYPE=int8`.

## Conventions & gotchas

- **No em/en dashes in user-facing text.** Use a plain hyphen `-` (not the long ones) in all UI strings,
  i18n catalogs (`apps/web/src/locales/**`, `src/Diariz.Api/locales/**`), release notes, and user-visible
  copy - user feedback on fancy dashes is negative. **Code, comments, and internal docs are exempt**, this
  file included. `apps/web/src/lib/noFancyDashes.test.ts` enforces it across all four surfaces and strips
  comments first, so a dash in a comment is fine and one in a string is not. It was previously enforced
  only for help articles (as a side effect of their ASCII rule), which is how seven reached the About box
  and the chat `/help` output (issue #673).
- **Never put production data in the repo or anywhere public.** Real people's names, email addresses,
  company names, recording titles, and transcript text from the running instance must not appear in code,
  comments, **test fixtures**, docs, commit messages, GitHub issues, or pull requests. The repo is public,
  and the people in those recordings did not consent to being named in it. This holds even when the data is
  the evidence for the change - a live query is a perfectly good reason to make a fix, and the finding is
  reported as **summary calculations**: counts, distances, percentages, how many rows fell into each
  category ("six samples across six people, three of them reassigned"). Where a table genuinely helps, use
  the *shape* (a column per category with counts) or invented placeholders, never the rows themselves.
  Invent names for fixtures - `Ada`, `Grace`, `Alice` - and never copy one out of the database.
- **Tests:** harnesses exist for all three stacks — .NET (`tests/Diariz.Api.Tests` + integration),
  web (`vitest`), and the Python worker (`pytest`, see the Worker section). No CI runs them on push yet.
- **Ports:** API `8080`; web UI (Docker/nginx) `8081`; web dev server `5173`. Two infra ports are **remapped on
  the host** to avoid clashing with other local instances: **S3 API (SeaweedFS)** `9002→8333` and **Postgres**
  `5433→5432` (the latter published only for external tooling — psql/pgAdmin/test harnesses — and overridable
  via `POSTGRES_PORT`/`POSTGRES_BIND` in `deploy/.env`). A published port bypasses the host firewall, so the API,
  Postgres and S3 ports bind **`127.0.0.1` by default** (`API_BIND`/`POSTGRES_BIND`/`S3_BIND`); only the web
  port (`WEB_BIND`) defaults to `0.0.0.0`. Redis and SeaweedFS's master/volume/filer ports are **not published** —
  the app never uses them from the host. Redis requires `REDIS_PASSWORD` (API connection string, worker
  `REDIS_URL`, GlitchTip `VALKEY_URL`), so changing it means recreating the whole stack, not just the API. In-container, services use the compose service names
  (`s3:8333`, `redis:6379`, `postgres:5432`).
- **S3 store (SeaweedFS, replaced MinIO in 0.273.1, issue #769):** `AmazonS3Config` uses `ForcePathStyle` + region
  `us-east-1`. A prior bug required removing `DisablePayloadSigning` on `PutObject` - that is AWS SDK v4 behaviour
  over HTTP, not a MinIO quirk, and SeaweedFS needed no client changes at all - so be cautious changing S3 request
  options in `Services/AudioStorage.cs`. Two traps: (1) the real SDK **disposes the stream you upload** and
  `FakeAudioStorage` does not, so never touch a stream after `UploadAsync` (a restore counter did, and only the
  SeaweedFS integration test caught it); (2) identities live in the inline compose config `s3_identities`, and
  Compose does **not** recreate a container when only that content changes - after changing a key run
  `docker compose up -d --force-recreate s3`. The GlitchTip overlay is switched on by `COMPOSE_FILE` in `.env`
  (not `-f` flags), because it also changes the `s3` service and every compose command must see the same files.
  Moving a server is a platform backup/restore (`docs/Server_Migration_Runbook.md`), never a bucket copy.
- **Error-reporting DSNs are per component:** the API reads `SENTRY_API_DSN` (`Sentry__Dsn`), the workers read
  `SENTRY_DSN`, the SPA gets `SENTRY_BROWSER_DSN` via `/api/config`. A `.env` copied between servers carries all
  three, so blank them all or the new instance reports into the old GlitchTip.
- Config binds via the options pattern (`Configuration/AppOptions.cs`): `Jwt`, `Storage`,
  `JobQueue`, `Worker` sections, settable through `__`-delimited env vars in compose.
- Worker model load is **lazy + cached** in `pipeline.py` (Whisper/align/diarizer load once and are
  reused across jobs — loading large-v3 + pyannote is expensive). The **per-job** memory is the opposite:
  `run_loop`'s `finally` calls `gpu_memory.release()` (`gc.collect()` then `torch.cuda.empty_cache()`) after every
  job, so PyTorch's caching allocator does not keep a job's peak - ~6 GB from alignment, diarization and
  voiceprints - reserved between jobs and starve an LLM sharing the card (issue #782). Keep weights cached;
  release activations. CTranslate2 (Whisper) has its own allocator and already returns its peak.
