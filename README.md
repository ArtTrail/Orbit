# Orbit

Orbit is a small shared library that lets ArtTrail apps talk to each other at a
higher level than command-line (headless) options: one app asks another to do a
job ("start calibrating this folder") and gets a structured answer back.
The group of apps connected this way is called a *constellation*.

- **Status:** 0.2.0: apps on the same PC, and on paired computers on the local
  network (pairing code, TLS, discovery). Both are off until the user allows them.
- **Target framework:** .NET 8, no dependencies.
- **Wire format:** see [PROTOCOL.md](PROTOCOL.md).

## Pieces

| File | What it does |
|---|---|
| `OrbitRegistry.cs` | The shared `%AppData%\Orbit\orbit.json`: which apps are running, on which port, and the shared token. |
| `OrbitServer.cs` | Lets an app answer requests (for example FITS Calibrator). |
| `OrbitClient.cs` | Lets an app find another app, start it if needed, see what it can do and call it. |
| `OrbitLan.cs` | Other computers: certificate, pairings (`orbit-lan.json`), pairing proof, finding apps on the network. |
| `OrbitFile.cs` | Reading and changing a shared JSON file safely. |
| `HttpLite.cs` | The minimal HTTP/1.1 used on both connections. |
| `Contracts/` | Request and reply types shared by both sides of each capability (FITS Calibrator, VariLab). |

## Using it

Apps include this repository as a git submodule and reference
`src/ArtTrail.Orbit/ArtTrail.Orbit.csproj`.

## Tests

`dotnet run --project tests -- <scratch folder>` runs a real server and client over
TLS on the loopback address. Nothing is opened to the network.

## License

MIT, see [LICENSE](LICENSE).
