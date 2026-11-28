# Per-recording AI processing options, defaulted from a user setting

**Date:** 2026-11-28
**Status:** approved, implementing (Filcronet fork)
**Deployment surface:** server redeploy (API + web) with one EF migration. No desktop release - no `apps/desktop`
file is touched. The public API changes additively (OpenAPI snapshot and n8n node regenerated).
**Version:** 0.277.0 -> 0.278.0 (functional enhancement: Minor +1, Build reset)
**Supersedes:** the first attempt on `feature/recording-processing-options` (upstream PR #867), reworked after
that review.

## Problem

When a transcript lands, the worker callback starts every AI step it can: summary (which also names the
recording), action items, meeting minutes (chained after the actions), tags and the semantic-search index. There
is no way to say "not this one". On an installation whose LLM is a local model on CPU every step costs minutes,
and most recordings need only the transcript. The user wants to choose, per recording, which steps run - and to
set once which ones they normally want, rather than ticking five boxes before every take.

`POST /api/recordings/{id}/process-ai` (0.277.0) already covers the other half: running any step later, by hand.

## Goals

1. Five per-recording flags - summary, minutes, action items, tags, embeddings - decide which AI steps the
   transcription callback starts.
2. A per-user setting with the same five switches supplies the flags whenever a client does not send them.
3. **Nothing changes for anyone who has not opted out.** Every default is `true`, existing recordings are
   migrated to `true`, and a client that sends nothing (REST API, MCP, n8n, desktop, calendar join, recovery
   upload) gets the user's setting, which starts out all-on.
4. The recorder offers the five flags in a small popover, pre-filled from the setting, frozen for the take once
   recording starts.

## Non-goals

- Changing what any AI step does, or `process-ai`.
- Speaker voiceprints. They are part of transcription, not an AI step, and always run.
- Editing a recording's flags after it is created. Re-running steps by hand is `process-ai`.
- A platform-wide (administrator) switch. The platform default stays "all on"; the choice is the user's.

## Decisions taken during design

### Defaults come from the user, not from the column

The review of #867 rejected `false` defaults: they silently switched off every AI step for every client that did
not know about the new fields. Here the column default is `true` (so the migration keeps existing recordings
exactly as they were, re-transcriptions included), and an omitted form field or JSON property means "use my
setting". A user who wants everything off sets that once in **Settings > Recordings**.

### The callback keeps every existing guard

Each step is gated on its flag **and** on the guard it had before: summary, actions, tags and minutes still need
a configured summarisation model, embeddings still need a configured embedding endpoint. With all five flags on,
the callback enqueues exactly what it enqueued before this change. That is asserted by the existing tests, which
run with the defaults.

### Minutes keep following the actions

The minutes render the canonical action set, so when both are on the minutes are still chained by
`ActionsProcessor` after the actions settle (`ActionsJob.RunMinutesAfterActions = AutoGenerateMinutes`). Minutes
without actions are enqueued directly by the callback, against whatever actions the recording already has.
Actions without minutes chain nothing. No change to `ActionsProcessor` is needed: `RunMinutesAfterActions` was
added for `process-ai` and already does this.

### Turning the summary off also turns off auto-naming

The summary call is what names an unnamed recording. With the summary off the recording keeps its capture
title. The setting's help text says so.

### Where the flags travel

| Path | How the flags arrive |
| --- | --- |
| `POST /api/recordings` (multipart) | Five optional form fields `autoGenerateSummary`, `autoGenerateMinutes`, `autoExtractActions`, `autoExtractTags`, `autoGenerateEmbeddings` (`bool?`). Omitted = user setting |
| `POST /api/recordings/live` (JSON) | Same five optional properties on `BeginLiveRecordingRequest`. Omitted/null = user setting |
| Re-transcribe | Uses the recording's stored flags |
| Web recorder and Upload button | Send all five from the popover, pre-filled from the setting |
| Everything else (calendar join, desktop, recovery upload, API, MCP, n8n) | Send nothing, so the setting applies |

## Data model

- `Recordings`: `AutoGenerateSummary`, `AutoGenerateMinutes`, `AutoExtractActions`, `AutoExtractTags`,
  `AutoGenerateEmbeddings` - `boolean NOT NULL DEFAULT true`.
- `UserSettings`: `DefaultAutoGenerateSummary`, `DefaultAutoGenerateMinutes`, `DefaultAutoExtractActions`,
  `DefaultAutoExtractTags`, `DefaultAutoGenerateEmbeddings` - `boolean NOT NULL DEFAULT true`. A user with no
  settings row resolves to all `true`.
- Migration `AddRecordingProcessingOptions`.

## API

- `GET /api/user/settings` gains the five `Default*` booleans; `PUT /api/user/settings` accepts them as nullable
  (null = unchanged), like `AutoMergeSpeakerSegments`.
- Upload and live begin as in the table above.

## Web

- `RecordingsSection` (Settings > Recordings): a group "After transcription" with the five switches.
- `Recorder`: an "AI (n)" button opening a popover with the five checkboxes, initialised from the setting when
  the settings query resolves, disabled while recording; the values in force when Record is pressed are frozen
  for that take. The Upload button and drag-and-drop on the recorder use the same values.
- Every string through the `workspace` / `settings` catalogues (en, de, es, fr).

## Tests

- Callback: all-off enqueues nothing and leaves the recording `Transcribed`; each flag alone enqueues only its
  job; minutes without actions enqueue minutes directly; actions without minutes do not chain; embeddings off
  does not index; defaults reproduce the previous behaviour (existing tests unchanged).
- Upload and live: omitted fields take the user's setting; no settings row means all on; explicit values win.
- Settings: GET defaults, PUT partial update.
- Web: popover pre-filled from settings and frozen while recording; values passed to upload and live begin;
  settings switches save.

## Release checklist

Version mirrors, `RECENT[0]`, README Features row, `docs/features.md`, `CAPABILITIES`, `docs/Data_Schema.md`,
OpenAPI snapshot + n8n regeneration, help article for recordings settings.
