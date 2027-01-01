# Orbit protocol, version 1

Orbit is the link that lets ArtTrail apps ask each other for things. This file describes what goes over the wire, so an app written in any language can join. The C# library `ArtTrail.Orbit` implements it.

Two ways in: **same PC** (loopback, next two sections) and **LAN** (paired computers, over TLS, at the end). The requests are the same.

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

Error codes: `not_supported` (capability or version not offered), `bad_args`, `refused` (understood, but won't do it now), `unauthorized`, `internal`, `not_pairing` (a pairing request to an app that isn't showing a code, or whose code ran out). The `message` is written for the user and shown as it is.

Callers ask for the capability list first and give a clear "may need updating" message when what they need is missing. A capability's version only changes when its arguments or result change in a way old callers can't handle; an app may offer several versions at once.

Both sides log every request (the answering app in its session/activity log).

If the caller closes the connection before the reply (it stopped waiting), the answering app cancels the handler's token. A handler checks that token before it commits to the job (for example before opening a session), so a timed-out call does not leave work running that no caller knows about. A call may still have taken effect if the caller gave up at the very last moment, which is why `startWatch` (below) is safe to repeat.

## LAN: other computers

Off unless the user allows it, separately from same-PC connections. An app then also listens on a TCP port of its own (first free from 47611, kept in `orbit-lan.json` so it stays the same) and answers the requests above over **TLS 1.2 or 1.3**. Callers whose address is not private or link-local are dropped, and so are more than 8 connections at once from one address. A caller has 5 seconds for the TLS handshake and 5 for its request.

### orbit-lan.json

Beside `orbit.json`, with the same lock, writing and permission rules. One pairing covers all apps of the two computers.

- `certificate`: this computer's self-signed certificate with its key (PKCS#12, base64). Its **fingerprint** is the SHA-256 of the DER certificate, upper-case hex. Names and dates in the certificate are not checked; the fingerprint is.
- `clients`: computers that may call this one: `id`, `machine`, `tokenHash` (SHA-256 of the token, upper-case hex), `pairedUtc`.
- `computers`: computers this one may call: `machine`, `fingerprint`, `address`, `token`, `ports` (by app id), `pairedUtc`.
- `ports`: LAN port of each app on this computer.

A file that is there but can't be read must not be treated as "not paired". A damaged one is set aside only when the user starts answering other computers or pairs, and the log says so.

### Finding apps

UDP port 47610, IPv4. A caller sends `{"orbit":1,"appId":"FITSCalibrator"}` (`appId` left out = every app) to the group 239.255.47.61, to 255.255.255.255, and to a typed address if there is one. Each app answers the sender with `{"appId","name","version","machine","port","fingerprint"}`. Answers are hints: nothing in them is trusted until pairing, or the stored fingerprint, has proved it. Any device can answer with someone else's fingerprint, so a caller tries every different answer, not just the first. If a paired computer doesn't answer at its last address, it is looked for by fingerprint.

Every app on a computer binds the same UDP port. Windows hands a query sent to the computer's own address (not the group or broadcast) to only one of those sockets, so an app that gets a query sent to the computer's own address answers for every app on its computer that is running and answering other computers. A query to the group or broadcast reaches every app, and each answers only for itself. Each app records its network port as `lanPort` in its orbit.json entry while it answers (0 otherwise); all apps of a computer share its certificate, so the fingerprint is the same. A caller keeps answers in the order they arrive, never sorted by what a sender says about itself, counts at most 2 answers per sending address and app (a real computer sends one per app), keeps answers from the typed or paired address itself under a separate, larger limit (512, outside the total and per-app limits), and tries them all, at most 32 at a time, that address first, stopping at the first that works, so a device that floods answers can't crowd out the real one. Apps keep fields of orbit.json they don't know when they rewrite it; an app that finds its `lanPort` missing puts it back (at most once a minute, and not while another running copy of it holds the entry); an app clears its `lanPort` when it stops answering other computers, retrying if the file is held, and when it closes. Pairing likewise tries each place that answered from the typed address, passing over any that doesn't answer or isn't showing a code; a wrong code ends it. If a typed address gives no answer, the caller may try the first port (47611); if that fails it gives the answer it got, says the port was guessed, and asks for the address with its port.

### Pairing

The answering app shows a code: 10 characters of Crockford's base 32 (50 random bits), valid once, for 5 minutes and 5 wrong tries. Typed codes ignore case, spaces and dashes; O reads as 0, I and L as 1.

Both sides derive `K = PBKDF2-HMAC-SHA256(code, "orbit-pair-v1|" + F, 200000 rounds, 32 bytes)`, where `F` is the answering computer's fingerprint **as that side sees it on this connection**. `proof(a, b, ...)` is HMAC-SHA256 with key `K`, in upper-case hex, over the parts one after the other: for each, the number of its UTF-8 bytes (4 bytes, high byte first), then those bytes.

Test vector: code `RA2C7-54BQ8`, `F` = `00` 32 times; `proof("caller", F, "abc+/=", "Süd", "")` = `52208680AC67CE91E14CD5C6C43777B41AB92FE74B6E3959A6B915A73B3E7F67`

1. `POST /orbit/v1/pair` `{"machine":m,"nonce":n,"previous":h,"proof":proof("caller",F,n,m,h)}` (no token header). `h` is the SHA-256 (upper-case hex) of the token the caller has for `F` from an earlier pairing, which the new token then replaces; `""` if none.
2. Reply `{"machine":M,"token":t,"proof":proof("answerer",F,n,t,M)}`, or an error reply. The caller stores the token only if the proof is right.

A computer in between has another certificate, so the two sides derive different keys and neither accepts the other.

Afterwards the caller sends its token in `X-Orbit-Token` and refuses to talk to any certificate but `F`. A token that is not in `clients` gets `401`. The same-PC token is not accepted here, nor a LAN token on the same-PC port. The caller's `machine` in a call is replaced by the name it was paired under.

`POST /orbit/v1/unpair` (with the token) removes the caller from `clients`.

### Tests

`ORBIT_LAN_LISTEN` sets the address listened on; tests use 127.0.0.1.

## Capabilities

### FITS Calibrator (`appId` `FITSCalibrator`), ArtTrail/FITS-Calibrator#35

| Capability | Arguments | Result |
|---|---|---|
| `calibration.startWatch` v1 | `name`, `watchFolder`, `outputFolder`, `includeSubfolders`, `newFramesOnly` | `sessionId`, `summary`, `existingIgnored`, `outputFolder` |
| `calibration.endSession` v1 | `sessionId` | `wasOpen`, `message`; returns at once, the session finishes its queue |
| `calibration.status` v1 | none | `sessions`: `sessionId`, `name`, `watchFolder`, `outputFolder`, `startedUtc`, `calibrated`, `solved`, `failed`, `queued`, `state` |

Folders are paths as the answering app's PC sees them.

`outputFolder` may be blank: FITS Calibrator then uses its own live output folder setting (chosen in FITS Calibrator, so on its own PC), in a subfolder named after `name` (characters not allowed in a folder name replaced). The reply's `outputFolder` gives the folder used, always. If no live output folder is set, a blank `outputFolder` is refused with `refused` and a message saying where to set it. Callers show the folder from the reply.

`newFramesOnly` (must be `true` in v1; a server refuses `false` with `bad_args` rather than silently ignoring it): calibrate only frames that appear after the session starts. When the session opens, FITS Calibrator lists the FITS files already under the watch folder and ignores them for the whole session; `existingIgnored` (required in the reply) says how many. It is a list of files, not a time cut-off, so clock differences between PCs and files copied in with old dates don't matter. A target's folder usually holds earlier nights' dated folders, and these must never be recalibrated by a live session. A session must not scan existing frames the way a Batch row does. If `startWatch` is repeated and returns the open session, its list is kept as it was.

`calibration.startWatch` is safe to repeat: if a session with the same `watchFolder` and `outputFolder` (after a blank one is filled in) is already open, FITS Calibrator returns that session's `sessionId` (its `summary` says it was already open) instead of opening a second one. If its calibration setup or master files have changed since, a new session takes over from the old one. A start whose folder overlaps another open session's is refused.

### VariLab (`appId` `VariLab`), ArtTrail/VariLab#155

For TransitLab's Field Scan "Send to VariLab" (ArtTrail/TransitLab#105). Types: `Contracts/VariLab.cs`.

| Capability | Arguments | Result |
|---|---|---|
| `batch.loadStars` v1 | `source`, `target`, `framesFolder`, `otherFramesFolders`, `filter`, `observationDate`, `stars` | `loadId`, `state`, `accepted`, `rejected` (`name`, `reason`), `framesFolder`, `message` |
| `batch.loadStatus` v1 | `loadId` | `loadId`, `state`, `message` |
| `batch.cancelLoad` v1 | `loadId` | `loadId`, `state`, `message` |

Each star: `name` (VSX name, else `Gaia DR3 <id>`; a blank name with a `gaiaId` becomes that), `ra`, `dec` (ICRS degrees, required), `epoch` (decimal year of the position; blank = 2000.0), `gaiaId`, `gaiaG`, `bpRp`, `tic`, `findings` (one line for the user), `x`, `y` (FITS pixel on the sender's reference frame, for information). Send catalog positions for epoch 2000, or positions for the frames' own date with that `epoch`; any other epoch is used as 2000.0.

The stars load as VariLab's batch, all Auto, for its user to check and start: nothing is processed by the call. VariLab:

- uses the first of `framesFolder`, then `otherFramesFolders`, that it can open and that holds FITS frames (folders are paths as VariLab's computer sees them; send a shared-folder path too when VariLab may be on another computer). None: `refused`, with a message naming the folders tried.
- leaves out, and lists in `rejected`, a star with no name, no position, the same name twice (case ignored), or a position outside the frames' plate solution. If none is left: `refused`, with the reasons.
- refuses (`refused`) while Comp Stars, Photometry, a Batch run or an Archive is running, and while it is already asking its user about an earlier load. More than 2000 stars: `bad_args`.
- takes the filter from the frames' FILTER header; `filter` is used only when the frames have none.
- puts the stars in place before it answers `Loaded`. `Failed`: loading did not finish part-way (rare); VariLab's user is told to check the batch list. Once the user has answered Load Batch, `batch.cancelLoad` is too late: the state stays `Waiting` until the stars are in place.
- answers `state` `Loaded` when nothing was open. If its user has a batch list, comp stars or results, or a different frames folder chosen in this session, it asks them and answers `Waiting`. The caller asks `batch.loadStatus` until the state is final (`Loaded`, `Declined`, `Withdrawn`, `Expired`, `Failed`), every few seconds, and may withdraw with `batch.cancelLoad` while it is `Waiting`. A question with no answer after 10 minutes ends as `Expired`; so does one answered after a job started. `Unknown`: no such load (VariLab restarted).
- when no catalog knows a star's name at run time (VSX, NASA Exoplanet Archive, SIMBAD), uses the position sent with it.
