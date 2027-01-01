using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace ArtTrail.Orbit {

    /// <summary>A request as a capability handler sees it.</summary>
    public sealed class OrbitCall {
        public string Capability { get; init; } = "";
        public int Version { get; init; }
        public OrbitAppInfo? Caller { get; init; }
        public JsonObject Args { get; init; } = new();
        /// <summary>For a call from another computer: the id of its pairing (<see cref="OrbitLanClient.Id"/>). Null = this one.</summary>
        public string? PairedId { get; init; }

        /// <summary>The arguments as a typed object (camelCase JSON). Bad JSON becomes a bad_args reply.</summary>
        public T ArgsAs<T>() {
            try {
                return Args.Deserialize<T>(OrbitProtocol.Json)
                       ?? throw new OrbitRefusal("The request has no arguments.", OrbitErrorCodes.BadArgs);
            } catch (JsonException ex) {
                throw new OrbitRefusal("The request's arguments could not be read: " + ex.Message, OrbitErrorCodes.BadArgs);
            }
        }

        /// <summary>"LiveCalibration 1.0.0 on ASTROPC", for logs.</summary>
        public string CallerText => Caller == null ? "an unnamed caller" : OrbitText.OneLine($"{Caller.Name} {Caller.Version} on {Caller.Machine}");
    }

    /// <summary>
    /// The answering side of Orbit for one app. Listens on 127.0.0.1 on a free port, lists itself in the
    /// shared Orbit file while running, and answers hello / capabilities / call requests. Every request is
    /// written to the app's log through <c>log</c>.
    ///
    /// The HTTP handling is deliberately small (one request per connection, JSON only, size limits) and runs
    /// on a plain socket rather than HttpListener, so the same code can later be wrapped in TLS for LAN
    /// connections without needing admin rights for a certificate binding.
    ///
    /// <see cref="StartLan"/> also answers other computers: the same requests, over TLS, on a port of its own, from
    /// computers paired with a code (<see cref="OpenPairing"/>) only.
    /// </summary>
    public sealed class OrbitServer : IAsyncDisposable {

        private const int MaxHeaderBytes = 16 * 1024;
        private const int MaxBodyBytes = 1024 * 1024;
        private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(15);

        private sealed record Handler(OrbitCapability Info, Func<OrbitCall, CancellationToken, Task<object?>> Run);

        private readonly OrbitAppInfo self;
        private readonly OrbitRegistry registry;
        private readonly Action<string> log;
        private readonly string? exePath;
        private readonly ConcurrentDictionary<string, Handler> handlers = new(StringComparer.Ordinal);
        private CancellationTokenSource stop = new();
        private TcpListener? listener;
        private Task? acceptLoop;
        private byte[] token = Array.Empty<byte>();

        public int Port { get; private set; }
        public bool IsRunning => listener != null;

        /// <param name="self">This app.</param>
        /// <param name="registry">The Orbit file (null = the default one).</param>
        /// <param name="log">Where to write one line per request (the app's session/activity log).</param>
        /// <param name="exePath">This app's executable, recorded so callers on the same PC can start it.
        /// Null = the current process's main module.</param>
        /// <param name="lanOptions">LAN ports (null = the protocol's).</param>
        public OrbitServer(OrbitAppInfo self, OrbitRegistry? registry = null, Action<string>? log = null, string? exePath = null, OrbitLanOptions? lanOptions = null) {
            this.self = self;
            this.registry = registry ?? new OrbitRegistry();
            this.lanOptions = lanOptions ?? new OrbitLanOptions();
            Lan = new OrbitLanStore(this.registry);
            this.log = log ?? (_ => { });
            this.exePath = exePath ?? Environment.ProcessPath;
        }

        /// <summary>
        /// Offer a capability. The handler returns the result object (serialised as camelCase JSON), or throws
        /// <see cref="OrbitRefusal"/> for a clean error reply. Register before or after <see cref="Start"/>.
        /// The token is cancelled if the caller hangs up (stops waiting) or the server stops: check it before
        /// committing to work, so a timed-out call does not leave a job running that nobody knows about.
        /// </summary>
        public void Register(string name, int version, string description, Func<OrbitCall, CancellationToken, Task<object?>> run) {
            handlers[Key(name, version)] = new Handler(new OrbitCapability { Name = name, Version = version, Description = description }, run);
        }

        /// <summary>
        /// Start listening and list this app in the Orbit file. If listing fails (the file is held too long)
        /// this throws and leaves the server stopped, so calling Start again later retries cleanly.
        /// </summary>
        public void Start() {
            if (listener != null) { return; }
            var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            int port = ((IPEndPoint)l.LocalEndpoint).Port;
            try {
                var data = registry.Update(d => d.Apps[self.AppId] = new OrbitAppEntry {
                    Name = self.Name, Version = self.Version, Port = port, Pid = Environment.ProcessId,
                    ProcessStartUtc = OrbitRegistry.CurrentProcessStartUtc(), Exe = exePath, UpdatedUtc = DateTime.UtcNow,
                    LanPort = lan?.Port ?? 0,
                });
                token = Encoding.UTF8.GetBytes(data.Token!);
            } catch {
                try { l.Stop(); } catch { }
                throw;
            }
            if (stop.IsCancellationRequested) { stop.Dispose(); stop = new CancellationTokenSource(); }
            Port = port;
            listener = l;
            acceptLoop = Task.Run(AcceptLoop);
            log($"Orbit: listening on 127.0.0.1:{Port} ({handlers.Count} capabilities)");
        }

        // ---- Other computers (LAN) ----

        private const int MaxLanConnections = 64;
        /// <summary>So one device can't take every place.</summary>
        private const int MaxPerAddress = 8;
        /// <summary>Per step until a caller has shown who it is.</summary>
        private static readonly TimeSpan LanReadTimeout = TimeSpan.FromSeconds(5);
        private const int PairingTries = 5;

        private sealed class LanSide {
            public required TcpListener Listener;
            public required X509Certificate2 Certificate;
            public required string Fingerprint;
            public required int Port;
            public readonly CancellationTokenSource Stop = new();
            private readonly Dictionary<IPAddress, int> open = new();
            private int total;
            public bool Enter(IPAddress from) {
                lock (open) {
                    int n = open.GetValueOrDefault(from);
                    if (n >= MaxPerAddress || total >= MaxLanConnections) { return false; }
                    open[from] = n + 1; total++;
                    return true;
                }
            }
            public void Leave(IPAddress from) {
                lock (open) { total--; if (--open[from] == 0) { open.Remove(from); } }
            }
            public OrbitResponder? Responder;
            public Task? Loop;
        }

        private sealed class Pairing {
            public required byte[] Key;
            public required DateTime UntilUtc;
            public int TriesLeft = PairingTries;
        }

        private readonly OrbitLanOptions lanOptions;
        private readonly object lanGate = new();
        private volatile LanSide? lan;
        private int reassertQueued;
        private DateTime reassertUtc = DateTime.MinValue;
        private Pairing? pairing;

        /// <summary>The pairings of this computer.</summary>
        public OrbitLanStore Lan { get; }
        public bool IsLanRunning => lan != null;
        /// <summary>Port other computers use; 0 when LAN is off.</summary>
        public int LanPort => lan?.Port ?? 0;
        /// <summary>A pairing ended: true = a computer was paired (its name), false = the code was closed after
        /// too many wrong tries. Raised on any thread.</summary>
        public event Action<bool, string>? PairingEnded;
        /// <summary>A paired computer ended its pairing (the id it had). Raised on any thread.</summary>
        public event Action<string>? Unpaired;

        /// <summary>
        /// Also answer paired computers on the local network. Keeps the port it had last time if that is free.
        /// Windows asks the user about the firewall the first time an app listens like this.
        /// </summary>
        public void StartLan() {
            if (lan != null) { return; }
            if (Lan.SetAsideIfDamaged() is { } bad) {
                log($"Orbit: the file with this computer's pairings was damaged, so all computers have to be paired again. The damaged file was kept as {bad}.");
            }
            var cert = Lan.Certificate();
            Lan.Read().Ports.TryGetValue(self.AppId, out int last);
            TcpListener? l = null;
            foreach (int port in Enumerable.Range(lanOptions.FirstPort, lanOptions.PortCount).Prepend(last).Where(x => x is > 0 and <= 65535)) {
                var t = new TcpListener(lanOptions.Listen, port);
                // Without this, on Windows another program could listen on the same port and take the calls.
                if (OperatingSystem.IsWindows()) { t.ExclusiveAddressUse = true; }
                try { t.Start(); l = t; break; } catch (SocketException) { t.Stop(); }
            }
            if (l == null) { cert.Dispose(); throw new IOException($"No free network port between {lanOptions.FirstPort} and {lanOptions.FirstPort + lanOptions.PortCount - 1}."); }
            var side = new LanSide { Listener = l, Certificate = cert, Fingerprint = OrbitLanCrypto.Fingerprint(cert), Port = ((IPEndPoint)l.LocalEndpoint).Port };
            try { if (side.Port != last) { Lan.Update(d => d.Ports[self.AppId] = side.Port); } } catch { l.Stop(); cert.Dispose(); throw; }
            try {
                side.Responder = new OrbitResponder(lanOptions, (asked, toThisComputer) => Answers(side, asked, toThisComputer));
            } catch (SocketException ex) {
                log($"Orbit: other computers can't find this one by themselves ({ex.SocketErrorCode}); they can still connect to its address with port {side.Port}.");
            }
            lan = side;
            SetLanPort(side.Port, side);
            side.Loop = Task.Run(() => LanLoop(side));
            log($"Orbit: answering paired computers on port {side.Port}");
        }

        public async Task StopLanAsync() {
            var side = lan;
            if (side == null) { return; }
            lan = null;
            ClosePairing();
            side.Stop.Cancel();
            side.Responder?.Dispose();
            if (!SetLanPort(0)) {
                // Otherwise the other apps here would go on giving out a port nobody listens on.
                _ = Task.Run(async () => {
                    for (int i = 0; i < 6 && lan == null; i++) {
                        await Task.Delay(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                        if (SetLanPort(0, onlyWhileStopped: true)) { return; }
                    }
                });
            }
            try { side.Listener.Stop(); } catch { }
            if (side.Loop != null) { try { await side.Loop.ConfigureAwait(false); } catch { } }
            side.Certificate.Dispose();
            log("Orbit: no longer answering other computers");
        }

        /// <summary>
        /// Opens pairing and returns the code to show the user, who types it on the other computer. Valid once, for
        /// a few minutes and a few tries. An earlier code no longer works.
        /// </summary>
        public (string Code, DateTime UntilUtc) OpenPairing() {
            var side = lan ?? throw new InvalidOperationException("Orbit isn't answering other computers.");
            string code = OrbitLanCrypto.NewCode();
            var p = new Pairing { Key = OrbitLanCrypto.PairingKey(OrbitLanCrypto.CleanCode(code)!, side.Fingerprint), UntilUtc = DateTime.UtcNow + lanOptions.PairingTime };
            lock (lanGate) { pairing = p; }
            return (code, p.UntilUtc);
        }

        public void ClosePairing() { lock (lanGate) { pairing = null; } }

        private async Task LanLoop(LanSide side) {
            while (!side.Stop.IsCancellationRequested) {
                TcpClient client;
                try { client = await side.Listener.AcceptTcpClientAsync(side.Stop.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
                catch (ObjectDisposedException) { return; }
                catch (SocketException) { if (side.Stop.IsCancellationRequested) { return; } continue; }
                IPAddress? from = null;
                try { from = (client.Client.RemoteEndPoint as IPEndPoint)?.Address; } catch (SocketException) { }     // gone already
                if (from == null || !OrbitNet.IsLocalNetwork(from) || !side.Enter(from)) { client.Dispose(); continue; }
                _ = Task.Run(async () => {
                    try { await ServeLan(client, from.ToString(), side).ConfigureAwait(false); } finally { side.Leave(from); }
                });
            }
        }

        private async Task ServeLan(TcpClient client, string from, LanSide side) {
            using (client) {
                try {
                    using var tls = new SslStream(client.GetStream());
                    using (var cts = CancellationTokenSource.CreateLinkedTokenSource(side.Stop.Token)) {
                        cts.CancelAfter(LanReadTimeout);
                        await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions {
                            ServerCertificate = side.Certificate, EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                        }, cts.Token).ConfigureAwait(false);
                    }
                    await ServeStream(tls, side.Stop.Token, LanReadTimeout, (req, ct) => DispatchLan(req, from, side, ct)).ConfigureAwait(false);
                    await tls.ShutdownAsync().ConfigureAwait(false);
                } catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException or AuthenticationException or ObjectDisposedException or InvalidOperationException) {
                    // not an Orbit caller, or it went away
                }
            }
        }

        private async Task<(int status, string body)> DispatchLan(HttpLiteRequest req, string from, LanSide side, CancellationToken ct) {
            if (req.Method == "POST" && req.Path == OrbitProtocol.PairPath) { return Pair(req.Body, from, side); }
            OrbitLanClient? who;
            try {
                string hash = OrbitLanCrypto.TokenHash(req.Header(OrbitProtocol.TokenHeader) ?? "");
                who = Lan.Clients.FirstOrDefault(c => OrbitLanCrypto.Same(c.TokenHash, hash));
            } catch (IOException ex) {
                LogRefusal(from, "the pairings could not be read: " + ex.Message);
                return (200, Error(OrbitErrorCodes.Internal, $"{self.Name} could not read its Orbit pairings. Try again."));
            }
            if (who == null) {
                LogRefusal(from, $"refused {OrbitText.OneLine(req.Method + " " + req.Path)} from {from} (not a paired computer)");
                return (401, Error(OrbitErrorCodes.Unauthorized, "This computer is not paired."));
            }
            if (req.Method == "POST" && req.Path == OrbitProtocol.UnpairPath) {
                Lan.RemoveClient(who.Id);
                log($"Orbit: {who.Machine} ended its pairing with this computer");
                Unpaired?.Invoke(who.Id);
                return (200, Ser(new OrbitReply { Ok = true }));
            }
            return await Answer(req, who, ct).ConfigureAwait(false);
        }

        // Anyone on the network can cause these lines, so at most one a minute for each address.
        private readonly Dictionary<string, (DateTime At, int More)> refusals = new();
        private void LogRefusal(string from, string text) {
            var now = DateTime.UtcNow;
            int more;
            lock (refusals) {
                bool known = refusals.TryGetValue(from, out var last);
                if (known && now - last.At < TimeSpan.FromMinutes(1)) { refusals[from] = (last.At, last.More + 1); return; }
                if (!known && refusals.Count >= 100) {
                    foreach (var old in refusals.Where(r => now - r.Value.At >= TimeSpan.FromMinutes(1)).Select(r => r.Key).ToList()) { refusals.Remove(old); }
                    if (refusals.Count >= 100) { return; }
                }
                more = last.More;
                refusals[from] = (now, 0);
            }
            log($"Orbit: {text}" + (more > 0 ? $"; {more} more from there since the last such line" : ""));
        }

        private (int status, string body) Pair(string body, string from, LanSide side) {
            OrbitPairRequest? r = null;
            try { r = JsonSerializer.Deserialize<OrbitPairRequest>(body, OrbitProtocol.Json); } catch (JsonException) { }
            if (r?.Nonce == null || r.Machine == null || r.Previous == null || r.Nonce.Length < 16) { return (200, Error(OrbitErrorCodes.BadArgs, "The pairing request could not be read.")); }
            string machine = OrbitText.OneLine(r.Machine, 64);
            if (machine.Length == 0) { machine = from; }
            Pairing p;
            bool right, closed = false;     // this request's own outcome: another one may use the code right after
            lock (lanGate) {
                if (pairing == null || DateTime.UtcNow > pairing.UntilUtc) {
                    pairing = null;
                    return (200, Error(OrbitErrorCodes.NotPairing, $"{self.Name} on {self.Machine} isn't showing a pairing code now, or it has run out. Ask it for a new code."));
                }
                p = pairing;
                right = OrbitLanCrypto.Same(r.Proof, OrbitLanCrypto.Proof(p.Key, "caller", side.Fingerprint, r.Nonce, r.Machine, r.Previous));
                if (right) { pairing = null; }     // used
                else if (--p.TriesLeft <= 0) { pairing = null; closed = true; }
            }
            if (!right) {
                log($"Orbit: {machine} ({from}) tried to pair with a wrong code" + (closed ? "; the code is closed after too many tries" : ""));
                if (closed) { PairingEnded?.Invoke(false, machine); }
                return (200, Error(OrbitErrorCodes.Refused, closed ? "Wrong pairing code, too many times. Ask for a new code." : "Wrong pairing code."));
            }
            string token = OrbitLanCrypto.NewToken();
            try {
                Lan.Update(d => {
                    // Paired again: the new token takes the place of the old one, which no longer works.
                    var old = d.Clients.FirstOrDefault(c => OrbitLanCrypto.Same(c.TokenHash, r.Previous));
                    if (old != null) { d.Clients.Remove(old); }
                    d.Clients.Add(new OrbitLanClient { Id = old?.Id ?? Guid.NewGuid().ToString("N"), Machine = machine, TokenHash = OrbitLanCrypto.TokenHash(token), PairedUtc = DateTime.UtcNow });
                });
            } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                log("Orbit: the pairing could not be saved: " + ex.Message);
                PairingEnded?.Invoke(false, machine);
                return (200, Error(OrbitErrorCodes.Internal, "The pairing could not be saved: " + ex.Message));
            }
            log($"Orbit: paired with {machine} ({from})");
            PairingEnded?.Invoke(true, machine);
            return (200, Ser(new OrbitPairReply { Machine = self.Machine, Token = token, Proof = OrbitLanCrypto.Proof(p.Key, "answerer", side.Fingerprint, r.Nonce, token, self.Machine) }));
        }

        /// <summary>Record this app's network port in orbit.json (0 = not answering other computers). With
        /// <paramref name="onlyWhile"/>, only while that is still the running network side, checked under the file's
        /// lock, so a late write can't undo a stop. Adds this app's entry if it has none (network side on, same-PC side off).</summary>
        /// <returns>False if the file could not be written.</returns>
        private bool SetLanPort(int port, LanSide? onlyWhile = null, bool onlyWhileStopped = false) {
            try {
                registry.Update(d => {
                    if (onlyWhile != null && lan != onlyWhile) { return; }
                    if (onlyWhileStopped && lan != null) { return; }
                    if (d.Apps.TryGetValue(self.AppId, out var e) && e.Pid == Environment.ProcessId) { e.LanPort = port; return; }
                    if (port == 0) { return; }
                    if (e != null && e.Pid != 0 && OrbitRegistry.IsAlive(e.Pid, e.ProcessStartUtc)) { return; }     // another copy of this app has it
                    d.Apps[self.AppId] = new OrbitAppEntry {
                        Name = self.Name, Version = self.Version, Port = 0, Pid = Environment.ProcessId,
                        ProcessStartUtc = OrbitRegistry.CurrentProcessStartUtc(), Exe = exePath ?? e?.Exe, UpdatedUtc = DateTime.UtcNow, LanPort = port,
                    };
                });
            } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                log("Orbit: could not note the network port in the Orbit file (other apps here won't answer for this one): " + ex.Message);
                return false;
            }
            return true;
        }

        private Dictionary<string, OrbitAppEntry>? snapshot;
        private DateTime snapshotUtc;

        /// <summary>orbit.json's apps, read at most once a second (every query on the network would read it otherwise).</summary>
        private Dictionary<string, OrbitAppEntry> Snapshot() {
            if (snapshot == null || DateTime.UtcNow - snapshotUtc > TimeSpan.FromSeconds(1)) {
                snapshot = registry.Read().Apps;
                snapshotUtc = DateTime.UtcNow;
            }
            return snapshot;
        }

        /// <summary>
        /// This app, plus every other app on this computer that is running and answering other computers, for a query
        /// about <paramref name="asked"/> (null = all). All apps of a computer share its certificate.
        /// </summary>
        private IReadOnlyList<OrbitFound> Answers(LanSide side, string? asked, bool toThisComputer) {
            var list = new List<OrbitFound>();
            bool Wanted(string id) => asked == null || asked.Equals(id, StringComparison.OrdinalIgnoreCase);
            if (Wanted(self.AppId)) {
                list.Add(new OrbitFound { AppId = self.AppId, Name = self.Name, Version = self.Version, Machine = self.Machine, Port = side.Port, Fingerprint = side.Fingerprint });
            }
            try {
                var apps = Snapshot();
                // An app built with an older Orbit library may have rewritten orbit.json without this app's port: put it
                // back, once (not once per query), and only while the network side is still on.
                // Not when another running copy of this app holds the entry, and at most once a minute.
                apps.TryGetValue(self.AppId, out var own);
                bool mine = own != null && own.Pid == Environment.ProcessId;
                bool otherCopy = own != null && !mine && own.Pid != 0 && OrbitRegistry.IsAlive(own.Pid, own.ProcessStartUtc);
                if ((!mine || own!.LanPort != side.Port) && !otherCopy && lan == side && DateTime.UtcNow - reassertUtc > TimeSpan.FromMinutes(1)
                    && Interlocked.CompareExchange(ref reassertQueued, 1, 0) == 0) {
                    reassertUtc = DateTime.UtcNow;
                    _ = Task.Run(() => { try { SetLanPort(side.Port, side); } finally { snapshot = null; Volatile.Write(ref reassertQueued, 0); } });
                }
                if (!toThisComputer) { return list; }
                foreach (var (id, e) in apps) {
                    if (id.Equals(self.AppId, StringComparison.OrdinalIgnoreCase) || !Wanted(id) || e.LanPort is <= 0 or > 65535) { continue; }
                    if (!OrbitRegistry.IsAlive(e.Pid, e.ProcessStartUtc)) { continue; }
                    list.Add(new OrbitFound { AppId = id, Name = e.Name, Version = e.Version, Machine = self.Machine, Port = e.LanPort, Fingerprint = side.Fingerprint });
                }
            } catch (Exception) {
                // the Orbit file can't be read just now: answer for this app only
            }
            return list;
        }

        public async ValueTask DisposeAsync() {
            await StopLanAsync().ConfigureAwait(false);
            if (listener == null) { return; }
            stop.Cancel();
            try { listener.Stop(); } catch { }
            if (acceptLoop != null) { try { await acceptLoop.ConfigureAwait(false); } catch { } }
            listener = null;
            // Leave the entry (and its exe path) so a caller can start the app again; port 0 = not running.
            try {
                registry.Update(d => {
                    if (d.Apps.TryGetValue(self.AppId, out var e) && e.Pid == Environment.ProcessId) {
                        e.Port = 0; e.Pid = 0; e.LanPort = 0; e.UpdatedUtc = DateTime.UtcNow;
                    }
                });
            } catch (Exception ex) {
                log("Orbit: could not update the Orbit file on stop: " + ex.Message);
            }
            log("Orbit: stopped");
        }

        private async Task AcceptLoop() {
            while (!stop.IsCancellationRequested) {
                TcpClient client;
                try {
                    client = await listener!.AcceptTcpClientAsync(stop.Token).ConfigureAwait(false);
                } catch (OperationCanceledException) {
                    return;
                } catch (ObjectDisposedException) {
                    return;
                } catch (SocketException) {
                    if (stop.IsCancellationRequested) { return; }
                    continue;
                }
                _ = Task.Run(() => Serve(client));
            }
        }

        private async Task Serve(TcpClient client) {
            using (client) {
                try { await ServeStream(client.GetStream(), stop.Token, ReadTimeout, Dispatch).ConfigureAwait(false); }
                catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException or InvalidOperationException) {
                    // client went away or was too slow: nothing to answer
                }
            }
        }

        private static async Task ServeStream(Stream stream, CancellationToken stopping, TimeSpan readTimeout, Func<HttpLiteRequest, CancellationToken, Task<(int status, string body)>> dispatch) {
            try {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(stopping);
                cts.CancelAfter(readTimeout);
                var req = await HttpLite.ReadRequestAsync(stream, MaxHeaderBytes, MaxBodyBytes, cts.Token).ConfigureAwait(false);
                if (req == null) { return; }
                // While the request is handled, watch the connection: if the caller gives up (its reply timeout)
                // or goes away, the handler's token is cancelled so it can drop the job instead of doing it
                // for nobody. HTTP/1.1 callers send nothing more until the reply, so a read that ends means gone.
                using var callCts = CancellationTokenSource.CreateLinkedTokenSource(stopping);
                using var watchCts = new CancellationTokenSource();
                var watch = WatchForHangUpAsync(stream, callCts, watchCts.Token);
                try {
                    var reply = await dispatch(req, callCts.Token).ConfigureAwait(false);
                    if (callCts.IsCancellationRequested) { return; }
                    // The watch ends after the reply is out: a TLS stream whose read was cancelled can't be used further.
                    using var slow = new CancellationTokenSource(ReadTimeout);
                    await HttpLite.WriteResponseAsync(stream, reply.status, reply.body, slow.Token).ConfigureAwait(false);
                } finally {
                    watchCts.Cancel();
                    try { await watch.ConfigureAwait(false); } catch { }
                }
            } catch (HttpLiteException ex) {
                using var slow = new CancellationTokenSource(ReadTimeout);
                await HttpLite.WriteResponseAsync(stream, ex.Status, Error(OrbitErrorCodes.BadArgs, ex.Message), slow.Token).ConfigureAwait(false);
            }
        }

        private static async Task WatchForHangUpAsync(Stream stream, CancellationTokenSource callCts, CancellationToken stopWatching) {
            var one = new byte[1];
            try {
                int n = await stream.ReadAsync(one.AsMemory(0, 1), stopWatching).ConfigureAwait(false);
                if (n == 0) { callCts.Cancel(); }
            } catch (OperationCanceledException) {
                // finished normally
            } catch (Exception ex) when (ex is IOException || ex is SocketException || ex is ObjectDisposedException) {
                callCts.Cancel();
            }
        }

        private async Task<(int status, string body)> Dispatch(HttpLiteRequest req, CancellationToken ct) {
            if (!TokenOk(req.Header(OrbitProtocol.TokenHeader))) {
                log($"Orbit: refused {req.Method} {req.Path} (token not accepted)");
                return (401, Error(OrbitErrorCodes.Unauthorized, "The Orbit token was not accepted."));
            }
            return await Answer(req, null, ct).ConfigureAwait(false);
        }

        /// <param name="paired">The computer the call comes from; null = this one.</param>
        private async Task<(int status, string body)> Answer(HttpLiteRequest req, OrbitLanClient? paired, CancellationToken ct) {
            if (req.Method == "GET" && req.Path == OrbitProtocol.HelloPath) {
                return (200, Ser(new OrbitHello { AppId = self.AppId, Name = self.Name, Version = self.Version, Machine = self.Machine }));
            }
            if (req.Method == "GET" && req.Path == OrbitProtocol.CapabilitiesPath) {
                var list = new OrbitCapabilityList {
                    Capabilities = handlers.Values.Select(h => h.Info).OrderBy(c => c.Name).ThenBy(c => c.Version).ToList(),
                };
                return (200, Ser(list));
            }
            if (req.Method == "POST" && req.Path == OrbitProtocol.CallPath) {
                return (200, await Call(req.Body, paired, ct).ConfigureAwait(false));
            }
            return (404, Error(OrbitErrorCodes.NotSupported, $"Unknown Orbit request {req.Method} {req.Path}."));
        }

        private async Task<string> Call(string body, OrbitLanClient? paired, CancellationToken ct) {
            OrbitRequest? r;
            try { r = JsonSerializer.Deserialize<OrbitRequest>(body, OrbitProtocol.Json); } catch (JsonException ex) {
                log("Orbit: unreadable request: " + ex.Message);
                return Error(OrbitErrorCodes.BadArgs, "The request could not be read.");
            }
            if (r == null || string.IsNullOrWhiteSpace(r.Capability)) {
                return Error(OrbitErrorCodes.BadArgs, "The request names no capability.");
            }
            var call = new OrbitCall { Capability = r.Capability, Version = r.Version, Caller = paired != null && r.Caller != null ? r.Caller with { Machine = paired.Machine } : r.Caller, Args = r.Args ?? new JsonObject(), PairedId = paired?.Id };
            string asked = $"{OrbitText.OneLine(r.Capability)} v{r.Version}";
            if (!handlers.TryGetValue(Key(r.Capability, r.Version), out var h)) {
                log($"Orbit: {call.CallerText} asked for {asked} - not offered");
                return Error(OrbitErrorCodes.NotSupported, $"{self.Name} {self.Version} does not offer {r.Capability} (version {r.Version}).");
            }
            var sw = Stopwatch.StartNew();
            try {
                object? result = await h.Run(call, ct).ConfigureAwait(false);
                log($"Orbit: {call.CallerText}: {asked} OK ({sw.ElapsedMilliseconds} ms)");
                return JsonSerializer.Serialize(new OrbitReply {
                    Ok = true,
                    Result = result == null ? null : JsonSerializer.SerializeToNode(result, result.GetType(), OrbitProtocol.Json),
                }, OrbitProtocol.Json);
            } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
                log($"Orbit: {call.CallerText}: {asked} dropped - the caller stopped waiting or {self.Name} is closing ({sw.ElapsedMilliseconds} ms)");
                return Error(OrbitErrorCodes.Internal, "Cancelled.");
            } catch (OrbitRefusal ex) {
                log($"Orbit: {call.CallerText}: {asked} refused ({ex.Code}): {ex.Message}");
                return Error(ex.Code, ex.Message);
            } catch (Exception ex) {
                log($"Orbit: {call.CallerText}: {asked} FAILED: {ex}");
                return Error(OrbitErrorCodes.Internal, $"{self.Name} hit an error: {ex.Message}");
            }
        }

        private bool TokenOk(string? given) {
            if (string.IsNullOrEmpty(given)) { return false; }
            var g = Encoding.UTF8.GetBytes(given);
            return CryptographicOperations.FixedTimeEquals(g, token);
        }

        private static string Key(string name, int version) => name + "#" + version;
        private static string Ser<T>(T o) => JsonSerializer.Serialize(o, OrbitProtocol.Json);
        private static string Error(string code, string message)
            => JsonSerializer.Serialize(new OrbitReply { Ok = false, Error = new OrbitError { Code = code, Message = message } }, OrbitProtocol.Json);
    }
}
