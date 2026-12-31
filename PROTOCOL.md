# Orbit protocol, version 1

Orbit is the link that lets ArtTrail apps ask each other for things. This file describes what goes over the wire, so an app written in any language can join. The C# library `ArtTrail.Orbit` implements it.

Status: **same PC** works. **LAN** (pairing, TLS, discovery) is the next step and will add to this document without changing what is here.

## The Orbit file

`orbit.json` in the user's application-data folder:

| OS | Folder |
|---|---|
| Windows | `%AppData%\Orbit\` |
| macOS / Linux | `~/.config/Orbit/` |

The environment variable `ORBIT_DIR` moves the folder; tests use it so they never touch the real file.

```json
{
  "version": 1,
  "token": "<random, base64 of 32 bytes>",
  "apps": {
    "FITSCalibrator": {
      "name": "FITS Calibrator",
      "version": "3.2.0",
      "port": 50123,
      "pid": 4242,
      "processStartUtc": "2026-12-29T02:59:58Z",
      "exe": "C:\\Program Files\\FITS Calibrator\\FITSCalibrator.exe",
      "updatedUtc": "2026-12-29T03:00:00Z"
    }
  }
}
```

- An app with Orbit connections allowed adds or updates its entry when it starts listening, and sets `port` and `pid` to 0 when it stops. It keeps `exe`, so a caller on the same PC can start it later.
- An entry whose `pid` is no longer running counts as not running. A crashed app leaves its entry behind. Because process ids are reused, an entry also counts as not running when the process with that id started at a different time from `processStartUtc` (more than 2 s apart).
- Writers take an exclusive lock on `orbit.lock` in the same folder, read, change and write to a temporary file, then replace `orbit.json`. The lock file is never deleted.
- A writer that can't read the current file (held by another program) retries and then gives up; it never writes over entries it could not read. A file whose JSON is damaged is renamed `orbit.json.bad` and started afresh.
- Only the user's own account may read the file. On macOS/Linux the folder is `0700` and the file `0600`.
- The token is created by the first app that writes the file. Every app on the PC uses the same token.

## Requests

HTTP/1.1 to `127.0.0.1:<port>`, one request per connection, JSON bodies with a `Content-Length`. Chunked bodies are refused. Every request carries the header `X-Orbit-Token: <token>`. A missing or wrong token gets `401`.

| Request | Reply |
|---|---|
| `GET /orbit/v1/hello` | `{"protocol":1,"appId":"FITSCalibrator","name":"FITS Calibrator","version":"3.2.0","machine":"OBS-PC"}` |
| `GET /orbit/v1/capabilities` | `{"capabilities":[{"name":"calibration.startWatch","version":1,"description":"..."}]}` |
| `POST /orbit/v1/call` | see below |

A call:

```json
{ "capability": "calibration.startWatch", "version": 1,
  "caller": { "appId": "LiveCalibration", "name": "Live Calibration (NINA)", "version": "1.0.0", "machine": "ASTROPC" },
  "args": { "name": "HD 260655", "watchFolder": "D:\\NINA Acquisitions\\HD 260655", "outputFolder": "W:\\Calibrated", "includeSubfolders": true } }
```

The reply is always HTTP 200 for a call that was read:

```json
{ "ok": true,  "result": { "sessionId": "S1", "summary": "..." } }
{ "ok": false, "error": { "code": "refused", "message": "Can't open D:\\NINA Acquisitions\\HD 260655." } }
```

Error codes: `not_supported` (capability or version not offered), `bad_args`, `refused` (understood, but won't do it now), `unauthorized`, `internal`. The `message` is written for the user and shown as it is.

Callers ask for the capability list first and give a clear "may need updating" message when what they need is missing. A capability's version only changes when its arguments or result change in a way old callers can't handle; an app may offer several versions at once.

Both sides log every request (the answering app in its session/activity log).

If the caller closes the connection before the reply (it stopped waiting), the answering app cancels the handler's token. A handler checks that token before it commits to the job (for example before opening a session), so a timed-out call does not leave work running that no caller knows about. A call may still have taken effect if the caller gave up at the very last moment, which is why `startWatch` (below) is safe to repeat.

## Capabilities

### FITS Calibrator (`appId` `FITSCalibrator`), ArtTrail/FITS-Calibrator#35

| Capability | Arguments | Result |
|---|---|---|
| `calibration.startWatch` v1 | `name`, `watchFolder`, `outputFolder`, `includeSubfolders`, `newFramesOnly` | `sessionId`, `summary`, `existingIgnored` |
| `calibration.endSession` v1 | `sessionId` | `wasOpen`, `message`; returns at once, the session finishes its queue |
| `calibration.status` v1 | none | `sessions`: `sessionId`, `name`, `watchFolder`, `outputFolder`, `startedUtc`, `calibrated`, `solved`, `failed`, `queued`, `state` |

Folders are paths as the answering app's PC sees them.

`newFramesOnly` (must be `true` in v1; a server refuses `false` with `bad_args` rather than silently ignoring it): calibrate only frames that appear after the session starts. When the session opens, FITS Calibrator lists the FITS files already under the watch folder and ignores them for the whole session; `existingIgnored` (required in the reply) says how many. It is a list of files, not a time cut-off, so clock differences between PCs and files copied in with old dates don't matter. A target's folder usually holds earlier nights' dated folders, and these must never be recalibrated by a live session. A session must not scan existing frames the way a Batch row does. If `startWatch` is repeated and returns the open session, its list is kept as it was.

`calibration.startWatch` is safe to repeat: if a session with the same `watchFolder` and `outputFolder` is already open, FITS Calibrator returns that session's `sessionId` (its `summary` says it was already open) instead of opening a second one.
