# Orbit

Orbit is a small shared library that lets ArtTrail apps talk to each other at a
higher level than command-line (headless) options: one app asks another to do a
job ("start calibrating this folder") and gets a structured answer back.
The group of apps connected this way is called a *constellation*.

- **Status:** 0.1.0, same-PC connections only. Connections between computers on a
  LAN (pairing code, encryption, discovery) come next.
- **Target framework:** .NET 8, no dependencies.
- **Wire format:** see [PROTOCOL.md](PROTOCOL.md).

## Pieces

| File | What it does |
|---|---|
| `OrbitRegistry.cs` | The shared `%AppData%\Orbit\orbit.json`: which apps are running, on which port, and the shared token. |
| `OrbitServer.cs` | Lets an app answer requests (for example FITS Calibrator). |
| `OrbitClient.cs` | Lets an app find another app, start it if needed, see what it can do and call it. |
| `HttpLite.cs` | The minimal HTTP/1.1 used on the loopback connection. |
| `Contracts/` | Request and reply types shared by both sides of each capability. |

## Using it

Apps include this repository as a git submodule and reference
`src/ArtTrail.Orbit/ArtTrail.Orbit.csproj`.

## License

MIT, see [LICENSE](LICENSE).
