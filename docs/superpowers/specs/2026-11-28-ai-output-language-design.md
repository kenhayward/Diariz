# Language of AI content, as a user setting

**Date:** 2026-11-28
**Status:** approved, implementing (Filcronet fork)
**Deployment surface:** server redeploy (API + web) with one EF migration. No desktop release. The profile
endpoint gains one optional field (OpenAPI snapshot and n8n node regenerated).
**Version:** 0.278.0 -> 0.279.0 (functional enhancement)
**Replaces:** the hardcoded "always write in Italian" line the first attempt (upstream PR #867) added to the
summary prompt for everyone.

## Problem

No prompt says which language to write in, so the model chooses. A local model given an Italian meeting
often answers in English, and does so differently for the summary, the minutes, the action items and the
tags. The user wants all of it in Italian; other users want something else or nothing at all.

## Goals

1. One per-user setting, **Language of AI content**, in the profile next to the other languages.
2. When set, every model call that writes content about a recording or folder - summary and title, meeting
   minutes (both strategies), folder summary and minutes, action items, tags, formulas - is told to write its
   natural-language text in that language, keeping names, acronyms and any required structure (JSON keys,
   labels, markers) as they are.
3. When not set, every request is byte-for-byte what it was. Nothing changes for anyone who has not chosen.

## Non-goals

- Chat (answers in the language it is asked in), translation (has its own target), screenshot OCR (reads what
  is there), embeddings, dictation, the administrator's model test.
- Changing any prompt template. Administrators' custom prompts keep working untouched.
- Re-using `NativeLanguage`: it is the translation target, and setting it must not start changing summaries.

## Decisions taken during design

### One handler instead of eight prompt builders

That content comes from more than eight prompt builders with their own clients. Threading a language through
each would touch every builder, client, processor and their tests, and a builder added later could forget it.
Every LLM client already goes through `AddLlmClient`, and `LlmCallScope` already carries the user and the call
kind. So `LlmOutputLanguageHandler` sits in that pipeline - next to `LongLetterRunHandler`, the existing
precedent for rewriting the body on its way out - and, for the covered kinds, appends the instruction to the
system message (or adds one when there is none). It sits outside the retry handler (a retried attempt resends
it) and outside telemetry (the usage log records what was sent).

### Read per call, no cache

`OutputLanguageResolver` reads `UserSettings.AiOutputLanguage` in a DI scope of its own (the handler outlives
any job scope): one primary-key read next to a model call that takes seconds to minutes, and a changed setting
applies to the very next call.

### Content already generated stays as it is

The setting applies to what is generated from now on. Regenerate AI re-runs any step on an existing recording
in the new language.

## Data model

`UserSettings.AiOutputLanguage` - text, nullable, BCP-47 from `SupportedLanguages`. Migration
`AddAiOutputLanguage`.

## API

`GET /api/user/profile` returns `aiOutputLanguage`; `PUT /api/user/profile` accepts it (blank clears, an
unsupported code is a 400), like `transcriptionLanguage`. The profile PUT is a full replacement, as before.

## Tests

Rewrite (string, array and missing system message; non-chat bodies untouched), the covered kinds, the handler
(rewrites only a covered kind with a user who chose a language; never looks the language up otherwise),
the resolver, the profile round-trip and validation, the real host's pipeline order, and the profile UI.
