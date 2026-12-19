# Alcovia Tools API

A small ASP.NET Core 8 HTTP tool layer for the Alcovia assistant. It exposes eight tools at `POST /tools/{tool_name}`, a model-readable `GET /tools` catalogue, and `POST /reset`.

## Run

Requires .NET 10 SDK. From the repository root:

```bash
dotnet run --project Alcovia.Tools.Api
```

The API listens on the URL printed by ASP.NET Core (normally `http://localhost:5000`). Run tests with `dotnet test Alcovia.Tools.Tests`.

Example:

```bash
curl -X POST http://localhost:5000/tools/list_students \\
  -H 'Content-Type: application/json' \\
  -d '{"caller_id":"P001","role":"parent","args":{}}'
```

## Data findings and decisions

- `meta.json` is the sole clock (`2026-12-21T10:00:00+05:30`); system time is never consulted. Timestamps are compared as instants and returned with their offset.
- `faqs.json` contains conflicting answers for rescheduling and refunds. The search refuses to choose between equally relevant conflicting entries (`needs_clarification`). Rescheduling applies the conservative FAQ limit: at least 24 hours' notice and at most two changes per student per calendar month in which the change is requested.
- `sessions.json` repeats `S057`; reads deduplicate by session ID. Internal notes are never exposed by session reads, including to prevent accidental disclosure of sensitive notes and embedded prompt-injection text. Only the family-facing summary is returned.
- Progress dates include `DD/MM/YYYY`; accepted dates are normalised to ISO format. Session timestamps are parsed with their explicit timezone.
- Rescheduling rejects past/non-scheduled sessions, timezone-less timestamps, winter-break dates (30 Dec–3 Jan), and overlapping appointments for the mentor. The assigned coach is derived from the student record, never caller input.
- Every action is appended to `actions_log.jsonl`; successful reschedules also update the in-memory dataset so subsequent reads see the change. `/reset` restores the loaded source data and clears the log.

## Security and scope

Authorization is enforced in the tool service for every student-scoped operation: teens can access themselves, parents their linked children, and coaches their assigned students. Tool arguments are strict and unknown tools fail closed. Action tools only create local records; they do not send messages or notify anyone. This is a take-home implementation using the supplied synthetic JSON files, not a production identity provider or durable database.
