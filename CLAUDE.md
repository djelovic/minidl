# MiniDl

A mini ASP.NET Core download manager. The user enters a URL, the server downloads
the file in the background, and a progress page streams live status over
Server-Sent Events (SSE).

## Run

```
dotnet run
```

Then open `http://localhost:5000` (port configured in `Properties/launchSettings.json`).

## Configuration (`appsettings.json`)

```json
"Downloads": {
  "Paths": {
    "Movies": "./downloads/Movies",
    "Shows": "./downloads/TvShows",
    "Other": "./downloads/Other"
  },
  "VideoExtensions": [ ".mkv", ".mp4" ],
  "BasicAuth": {
    "example.com": { "Username": "...", "Password": "..." }
  }
}
```

- `Paths.Movies` / `Paths.Shows` / `Paths.Other`: destination roots.
- `VideoExtensions`: optional list deciding what counts as a video. Omitted or
  empty → `DownloadOptions.DefaultVideoExtensions`. Entries may be written with
  or without the leading dot; matching is case-insensitive.
- `BasicAuth`: keyed by host. A request to `foo.example.com` matches the
  `example.com` entry (suffix match), as does an exact match to `example.com`.

## Architecture

Razor Pages + a singleton `DownloadManager`. It holds only *running* jobs
(`_jobs`) and recent failures (`_failures`), both keyed by URL. Every other
state is derived from disk:

| Condition (checked in this order)              | Status                       |
|------------------------------------------------|------------------------------|
| in `_jobs`                                     | `Downloading` / `Retrying`   |
| destination file exists, no `.part`            | `Completed`                  |
| in `_failures`                                 | `Failed`                     |
| `.part` exists                                 | `Paused`                     |
| none of the above (including after a cancel)   | `NotStarted`                 |

So after a server restart, interrupted downloads show up as `Paused` and
finished ones as `Completed`; only failure messages are lost. Nothing restarts
automatically.

- `Pages/Index.cshtml(.cs)` — URL form. `OnPost` validates, starts the download
  via `StartAsync`, and redirects to `/Download?url=...`. If the start
  fails immediately, the error is shown on the form instead.
- `Pages/Download.cshtml(.cs)` — progress page. JS renders the `/api/events`
  stream and posts to `/api/pause`, `/api/resume` and `/api/cancel`. Computes
  the time remaining from `bytesPerSecond`. Optionally shows a browser
  notification on completion/failure. Opening the page doesn't start a download.
- `Services/DownloadManager.cs` — destination resolution, start/pause/cancel,
  status (`GetAsync` for one snapshot, `WatchAsync` for the stream), and the
  download itself: one `DownloadFileAsync` overload performs a single attempt,
  the other wraps it in the retry loop.
- `Services/DownloadJob.cs` — mutable state of a running job (bytes, total,
  `IsWaiting`, `Speed`), plus the `DownloadStatus` enum and the `JobStatus`
  record returned by the API. `GetRunningStatus()` builds the snapshot of a
  running job.
- `Services/SpeedMeter.cs` — per-job average speed over a sliding 10 s window
  (shorter right after a start/resume/retry). Internally locked; the worker
  reports sizes, status snapshots read it.
- `Services/DownloadOptions.cs` — bound to the `Downloads` config section.
  `ResolveVideoExtensions()` builds the case-insensitive extension set the
  manager caches at construction.
- `Program.cs` — DI registration and the minimal-API endpoints.

## Download semantics (`DownloadManager`)

- **Filename** comes from the URL path, URL-decoded
  (`Uri.AbsolutePath` → `WebUtility.UrlDecode` → `Path.GetFileName`).
- **Routing**: filename matched against `^(?<name>.+?)\.s(?<season>\d{2})e\d{2}`
  (case-insensitive).
  - Match → `<Paths.Shows>/<name with '.'→' '>/Season <n>/<filename>`
  - No match, video extension → `<Paths.Movies>/<filename>`
  - No match, anything else (including no extension) → `<Paths.Other>/<filename>`
- **Skip-if-already-downloaded**: if the destination file exists and there is
  no `.part`, starting reports `Completed` without contacting the server. To
  re-download, delete the file first.
- **Start = resume**: `StartAsync` and `ResumeAsync` are the same operation. It
  returns the live state if already running; otherwise it clears any recorded
  failure and spawns a worker.
- **One job per destination**: starting a URL whose destination path matches a
  running job for another URL returns `Failed` with an error naming that URL.
  Nothing is recorded in `_failures`. Pausing or cancelling such a URL returns
  the same error and leaves the running job's `.part` alone. Only running jobs count: a `.part` left by
  a paused download isn't tied to a URL, so another URL with the same
  destination continues from it.
- **Partial files**: data is written to `<finalPath>.part`. If it is non-empty,
  the request carries `Range: bytes=<existing-length>-`. If the server doesn't
  answer 206, the partial is truncated and the download restarts from zero.
- **416 on resume** means the `.part` already holds the whole file (a previous
  run stopped before the rename), so it is completed. Exception: if the
  response's `Content-Range: bytes */<size>` differs from the `.part` size, it
  fails like any other 4xx.
- **Total bytes**: prefer the `Content-Range` total, else `Content-Length`
  (plus the resume offset when the server returned 206). For jobs that aren't
  running, the total comes from a HEAD request; if that fails it is null.
- **Retry policy**: 4xx (other than the 416 above) → fail immediately (`PermanentDownloadException`).
  Anything else (5xx, network errors, IO errors) → log a warning, sleep
  `min(30s, 2^min(attempt,5)s)` with status `Retrying`, retry. Gives up after
  `_maxAttempts` (5); the count is per start/resume and isn't reset by progress.
- **Failures** are kept in `_failures` for a day (`_failureRetention`), or until
  the URL is started, paused or cancelled.
- **Pause vs cancel**: both go through `StopAsync`, which cancels the worker's
  token and awaits its exit. Cancel then deletes the `.part`; pause keeps it.
- **Completion**: any existing destination file is deleted, then the `.part`
  is renamed to the final path.

## API surface

All endpoints take `?url=<url>` and use this JSON (`JobStatus`):
`{ url, fileName, destinationPath, bytesDownloaded, totalBytes, status, error,
bytesPerSecond }`. `status` is one of `NotStarted | Downloading | Retrying |
Completed | Failed | Paused`. `bytesPerSecond` is null unless downloading with
enough data to average.

- `GET /api/status` → a single snapshot. No side effects.
- `GET /api/events` → SSE stream of snapshots. Checks once a second, sends only
  on change, and ends after `Completed` or `Failed`.
- `POST /api/start`, `POST /api/resume` → start or resume the download.
- `POST /api/pause` → stop, keeping the `.part`. Idempotent.
- `POST /api/cancel` → stop and delete the `.part`. Idempotent.

The POST endpoints return the resulting snapshot. They are query-string–bound
minimal APIs, so no antiforgery applies to them. The Index form POST goes to the
Razor Page handler, which uses the framework's default antiforgery.

## Things worth knowing before editing

- `HttpClient.Timeout` is set to `Timeout.InfiniteTimeSpan` for the
  `"download"` client because the cancellation token is the only thing that
  should stop a long download.
- `_jobs` and `_failures` may only be touched while holding `_lock`, a
  `SemaphoreSlim` taken with `using var _ = await _lock.LockAsync(ct)`. It is
  not reentrant. `StopAsync` holds it while awaiting the worker, so the worker
  must never take it; `TrackCompletion` does the post-run bookkeeping instead.
- `DownloadJob`'s fields are read by status requests while the worker writes
  them, without a lock. On 64-bit runtimes `long` reads/writes are atomic,
  which is good enough for a progress counter; don't add invariants that
  require two fields to be consistent without a lock.
- `WatchAsync` detects changes by comparing `JobStatus` records, so any field
  added to the record that changes constantly will cause an event every second.
- `Url` is the job key. Two requests for the same URL share one job. A
  different URL that resolves to the same destination path is refused while
  that job is running (see "One job per destination").
