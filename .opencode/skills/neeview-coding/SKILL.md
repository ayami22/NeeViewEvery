---
name: NeeView Coding
description: Apply NeeView architecture, threading, lifecycle, persistence, database, and verification rules when changing this repository
---

# NeeView Coding Skill

Use this skill for every NeeView code change. Preserve the existing feature-directory organization, nullable reference types, WPF conventions, event-based integration, and `IDisposable` lifecycle patterns.

## Required workflow

1. Read the target type and its callers before editing.
2. Identify ownership for every cancellation token, thread/task, event subscription, collection, stream, and database connection touched by the change.
3. Keep the patch focused on the requested behavior. Do not perform unrelated architecture cleanup.
4. Run a targeted build/test first, then the broadest practical verification.
5. Report any pre-existing or environment-dependent failures separately from regressions.
6. Before completion, inspect the diff and create a focused Git commit when the user requests a rollback point.

## Async and cancellation

- Business methods should return `Task`/`Task<T>`; use `async void` only for framework event callbacks.
- Do not add `.Wait()`, `.Result`, or synchronous blocking to an async call chain.
- A background operation must capture its own immutable parameters and `CancellationToken` in local variables. Do not read a replaceable `CancellationTokenSource` field from a delayed lambda.
- Cancel the previous operation before replacing its source. Dispose the source only when no operation can access it.
- Distinguish normal cancellation from failures. Never use an empty catch for an operation whose failure affects user-visible state or diagnostics.

## WPF and collection threading

- Calculate expensive results off the UI thread, but commit WPF-bound collections and observable properties on the UI dispatcher.
- Associate asynchronous results with a request/version number. A stale request must not overwrite a newer request.
- Event subscribers may run on the thread that raised the event; dispatch explicitly when UI state is involved.
- Do not rely on a subscriber's dispatcher wrapper to make the source collection thread-safe.

## Worker and disposal lifecycle

The shutdown order for a worker/service is:

```text
stop accepting work -> cancel -> wake waiters -> wait for execution to exit -> unsubscribe -> dispose synchronization resources
```

- `Dispose` must be idempotent.
- Do not dispose a `CancellationTokenSource`, event, stream, or connection while a worker can still use it.
- `Cancel` must remain safe during repeated cancellation and disposal races.
- If a worker owns a `Thread`, `Task`, or async loop, disposal must provide a completion boundary and wait for it before releasing dependencies.

## Persistence and database

- Update a file stamp only after the corresponding save or restore succeeds.
- Each persisted file must update its own stamp; never assign a quick-access stamp to folder configuration state or vice versa.
- Keep existing process locks, backup behavior, and atomic-save behavior unless the task explicitly changes them.
- A shared SQLite connection requires one explicit concurrency policy. Serialize all access or use independent short-lived connections; do not mix uncoordinated background readers and writers.
- Stop all database users before closing the connection.

## Testing and review gates

- Tests must not depend on a developer machine's absolute path, current language, current user settings, or execution order.
- For concurrency fixes, cover cancellation, repeated request replacement, stale-result suppression, disposal during work, and completion before dependency disposal where practical.
- Check `git diff --check`, inspect the final diff, and run the affected project build.
- Do not claim a test passed when it was blocked by restore, missing SDKs, missing framework packs, or environment-specific fixtures.

## Change checklist

- [ ] Target callers and lifecycle owners inspected
- [ ] No stale async result can overwrite current state
- [ ] UI-bound mutation occurs on the dispatcher
- [ ] Cancellation and disposal are race-safe
- [ ] Correct persistence state is updated after success
- [ ] No unrelated files changed
- [ ] Build/tests and `git diff --check` run
- [ ] Focused rollback commit created if requested
