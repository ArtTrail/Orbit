using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace ArtTrail.Orbit {

    /// <summary>
    /// The calling side of Orbit. <see cref="ConnectLocalAsync"/> finds another app on this PC through the
    /// shared Orbit file, optionally starts it, says hello and reads its capability list. All failures are
    /// <see cref="OrbitException"/>s with a message written for the user.
    /// </summary>
    public sealed class OrbitClient : IDisposable {

        private readonly OrbitAppInfo self;
        private readonly OrbitRegistry registry;
        private readonly HttpClient http;

        /// <param name="self">This app (sent with every call).</param>
        /// <param name="registry">The Orbit file (null = the default one).</param>
        /// <param name="timeout">How long one request may take before the app counts as not answering.</param>
        /// <param name="lanOptions">LAN ports (null = the protocol's).</param>
        public OrbitClient(OrbitAppInfo self, OrbitRegistry? registry = null, TimeSpan? timeout = null, OrbitLanOptions? lanOptions = null) {
            this.lanOptions = lanOptions ?? new OrbitLanOptions();
            this.self = self;
            this.registry = registry ?? new OrbitRegistry();
            http = new HttpClient(new SocketsHttpHandler { UseProxy = false, PooledConnectionLifetime = TimeSpan.Zero }) {
                Timeout = timeout ?? TimeSpan.FromSeconds(15),
            };
        }

        /// <summary>
        /// Connect to <paramref name="appId"/> on this PC.
        /// </summary>
        /// <param name="displayName">Name for messages if the app has never run with Orbit on (e.g. "FITS Calibrator").</param>
        /// <param name="startIfNotRunning">Start the app (from the exe it last listed) and wait for it.</param>
        /// <param name="startWait">How long to wait for a started app to come up on Orbit.</param>
        public async Task<OrbitPeer> ConnectLocalAsync(string appId, string displayName, bool startIfNotRunning,
                                                       TimeSpan startWait, CancellationToken ct) {
            var entry = registry.FindRunning(appId);
            if (entry == null && startIfNotRunning) {
                entry = await StartAndWaitAsync(appId, displayName, startWait, ct).ConfigureAwait(false);
            }
            if (entry == null) {
                throw new OrbitException(OrbitFailure.NotRunning,
                    $"{displayName} isn't running with Orbit connections allowed on this PC.");
            }
            string name = string.IsNullOrWhiteSpace(entry.Name) ? displayName : entry.Name;
            var peer = new OrbitPeer(this, name, new Uri($"http://127.0.0.1:{entry.Port}"), registry.GetOrCreateToken());
            await peer.LoadAsync(ct).ConfigureAwait(false);
            return peer;
        }

        // ---- Other computers (LAN) ----

        private static readonly TimeSpan LanConnectTimeout = TimeSpan.FromSeconds(5);
        private static readonly TimeSpan FindTime = TimeSpan.FromSeconds(2);
        private readonly OrbitLanOptions lanOptions;
        private readonly List<HttpClient> lanHttp = new();

        /// <summary>The pairings of this computer.</summary>
        public OrbitLanStore Lan => new(registry);

        /// <summary>Apps on the local network that answer other computers.</summary>
        /// <param name="appId">Only this app; null = all.</param>
        public async Task<List<OrbitFound>> FindAsync(string? appId, CancellationToken ct)
            // Sorted only for showing to the user; the names are what the senders say.
            => (await OrbitFinder.FindAsync(appId, null, FindTime, lanOptions, null, ct).ConfigureAwait(false))
               .OrderBy(f => f.Machine, StringComparer.OrdinalIgnoreCase).ThenBy(f => f.Name).ToList();

        /// <summary>
        /// Pair with the computer at <paramref name="address"/> (host name or IP address, with :port if the network
        /// query is blocked), using the code <paramref name="appId"/> shows there. Replaces an earlier pairing with it.
        /// </summary>
        public async Task<OrbitComputer> PairAsync(string address, string appId, string displayName, string code, CancellationToken ct) {
            string? clean = OrbitLanCrypto.CleanCode(code);
            if (clean == null) { throw new OrbitException(OrbitFailure.Refused, $"The pairing code is 10 letters and digits, as {displayName} shows it."); }
            var (host, port) = SplitAddress(address);
            if (host.Length == 0) { throw new OrbitException(OrbitFailure.Refused, "Enter the other computer's name or IP address."); }
            bool guessed = false;
            var places = new List<(string Host, int Port)>();
            if (port != 0) { places.Add((host, port)); }
            else {
                var found = await OrbitFinder.FindAsync(appId, host, FindTime, lanOptions, null, ct).ConfigureAwait(false);
                var there = await AddressesAsync(host, ct).ConfigureAwait(false);
                // A name this network can't look up may still be one that answered.
                var hits = there.Count == 0 ? found.Where(f => f.Machine.Equals(host, StringComparison.OrdinalIgnoreCase)) : found.Where(f => there.Contains(f.Address));
                places.AddRange(hits.Select(f => (f.Address, f.Port)).Distinct().Take(8));
                if (places.Count == 0) { places.Add((host, lanOptions.FirstPort)); guessed = true; }
            }
            // Anyone can answer a query, so each place that answered is tried until one takes the pairing request;
            // a place that doesn't answer, or isn't showing a code, is passed over. A wrong code ends it.
            OrbitException? last = null;
            foreach (var (h, p) in places) {
                try {
                    return await PairAtAsync(h, p, appId, displayName, clean, ct).ConfigureAwait(false);
                } catch (OrbitException ex) when (places.Count > 1 && (ex.Failure == OrbitFailure.NotAnswering || ex.ErrorCode == OrbitErrorCodes.NotPairing)) {
                    last = ex;
                } catch (OrbitException ex) { last = ex; break; }
            }
            host = places[^1].Host; port = places[^1].Port;
            try {
                throw last!;
            } catch (OrbitException ex) when (guessed && !ct.IsCancellationRequested) {
                // What went wrong first, as it was said (a wrong code stays a wrong code), then that the port was only a
                // guess: another app, or one with an older Orbit, may have it.
                throw new OrbitException(ex.Failure,
                    $"{ex.Message} ({host} didn't answer the network query for {displayName}, so port {port} was guessed. "
                    + $"If that isn't {displayName}'s Orbit port there, type the address as {host}:port.)", ex.ErrorCode, ex);
            }
        }

        private async Task<OrbitComputer> PairAtAsync(string host, int port, string appId, string displayName, string clean, CancellationToken ct) {
            string seen = "";
            using var web = NewLanHttp(fp => { seen = fp; return true; });     // not trusted yet: the proofs below decide
            var peer = new OrbitPeer(this, $"{displayName} on {host}", LanUri(host, port), "") { Http = web };
            // A first request only to see the certificate, since the proof has to name it.
            try { await SendAsync(peer, HttpMethod.Get, OrbitProtocol.HelloPath, null, ct).ConfigureAwait(false); }
            catch (OrbitException ex) when (ex.Failure == OrbitFailure.Unauthorized) { }
            string expected = seen;
            byte[] key = await Task.Run(() => OrbitLanCrypto.PairingKey(clean, expected), ct).ConfigureAwait(false);
            string nonce = OrbitLanCrypto.NewToken();
            Lan.SetAsideIfDamaged();     // pairing anew is what mends it
            string previous = Lan.Computers.FirstOrDefault(x => x.Fingerprint == expected) is { } before ? OrbitLanCrypto.TokenHash(before.Token) : "";
            using var pinned = NewLanHttp(fp => fp == expected);
            peer.Http = pinned;
            string body = await SendAsync(peer, HttpMethod.Post, OrbitProtocol.PairPath, JsonSerializer.Serialize(new OrbitPairRequest {
                Machine = self.Machine, Nonce = nonce, Previous = previous, Proof = OrbitLanCrypto.Proof(key, "caller", expected, nonce, self.Machine, previous),
            }, OrbitProtocol.Json), ct).ConfigureAwait(false);
            OrbitPairReply? r; OrbitReply? no;
            try { r = JsonSerializer.Deserialize<OrbitPairReply>(body, OrbitProtocol.Json); no = JsonSerializer.Deserialize<OrbitReply>(body, OrbitProtocol.Json); }
            catch (JsonException ex) { throw new OrbitException(OrbitFailure.BadReply, $"{peer.Name}'s Orbit reply could not be read.", inner: ex); }
            if (no?.Error != null) { throw new OrbitException(OrbitFailure.Refused, no.Error.Message, no.Error.Code); }
            if (r == null || r.Token.Length == 0 || !OrbitLanCrypto.Same(r.Proof, OrbitLanCrypto.Proof(key, "answerer", expected, nonce, r.Token, r.Machine))) {
                throw new OrbitException(OrbitFailure.BadReply, $"{peer.Name} could not prove that it knows the pairing code, so it was not paired.");
            }
            var c = new OrbitComputer { Machine = r.Machine, Fingerprint = expected, Address = host, Token = r.Token, PairedUtc = DateTime.UtcNow };
            c.Ports[appId] = port;
            Lan.Update(d => { d.Computers.RemoveAll(x => x.Fingerprint == expected); d.Computers.Add(c); });
            return c;
        }

        /// <summary>End the pairing. The other computer is told if it answers; it is forgotten here in any case.
        /// False = it could not be told, so it still lists this one.</summary>
        public async Task<bool> UnpairAsync(OrbitComputer computer, string appId, string displayName, CancellationToken ct) {
            bool told = false;
            try {
                var peer = await ConnectLanAsync(computer, appId, displayName, ct).ConfigureAwait(false);
                await SendAsync(peer, HttpMethod.Post, OrbitProtocol.UnpairPath, "{}", ct).ConfigureAwait(false);
                told = true;
            } catch (OrbitException ex) { told = ex.Failure == OrbitFailure.Unauthorized; }
            Lan.RemoveComputer(computer.Fingerprint);
            return told;
        }

        /// <summary>
        /// Connect to <paramref name="appId"/> on a paired computer. If it isn't where it was last time (a new address
        /// or port), it is looked for on the network. It can't be started from here.
        /// </summary>
        public async Task<OrbitPeer> ConnectLanAsync(OrbitComputer computer, string appId, string displayName, CancellationToken ct) {
            string name = $"{displayName} on {computer.Machine}";
            bool other = false;
            var web = NewLanHttp(fp => { bool ok = fp == computer.Fingerprint; other |= !ok; return ok; });
            lock (lanHttp) { lanHttp.Add(web); }

            async Task<OrbitPeer?> Try(string host, int port, CancellationToken tct) {
                var peer = new OrbitPeer(this, name, LanUri(host, port), computer.Token) { Http = web };
                try { await peer.LoadAsync(tct).ConfigureAwait(false); }
                catch (OrbitException ex) when (ex.Failure == OrbitFailure.NotAnswering) { return null; }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }     // another try won
                // Another app of that computer may have the port now.
                return peer.Hello.AppId.Equals(appId, StringComparison.OrdinalIgnoreCase) ? peer : null;
            }

            if (computer.Address.Length > 0 && computer.Ports.TryGetValue(appId, out int last) && await Try(computer.Address, last, ct).ConfigureAwait(false) is { } p) { return p; }
            bool otherThere = other;
            var found = await OrbitFinder.FindAsync(appId, computer.Address.Length > 0 ? computer.Address : null, FindTime, lanOptions, computer.Fingerprint, ct).ConfigureAwait(false);
            // Any device can claim to be that computer; only the real one has its certificate. Every answer is tried
            // (the finder already limits how many one address can send), the computer's own last address first, all
            // at once, so false ones that don't answer cost no extra time.
            var known = computer.Address.Length > 0 ? await AddressesAsync(computer.Address, ct).ConfigureAwait(false) : new HashSet<string>();
            // At most 32 at a time, in that order; the first that works ends the others.
            var order = found.OrderBy(f => known.Contains(f.Address) ? 0 : 1).ToList();
            using var won = CancellationTokenSource.CreateLinkedTokenSource(ct);
            using var gate = new SemaphoreSlim(32);
            async Task<(OrbitFound F, OrbitPeer? Q)> One(OrbitFound f) {
                try { await gate.WaitAsync(won.Token).ConfigureAwait(false); } catch (OperationCanceledException) { return (f, null); }
                try { return (f, await Try(f.Address, f.Port, won.Token).ConfigureAwait(false)); } finally { gate.Release(); }
            }
            var running = order.Select(One).ToList();
            while (running.Count > 0) {
                var doneTry = await Task.WhenAny(running).ConfigureAwait(false);
                running.Remove(doneTry);
                var (f, q) = await doneTry.ConfigureAwait(false);
                if (q == null) { continue; }
                won.Cancel();
                try {
                    Lan.Update(d => {
                        if (d.Computers.FirstOrDefault(x => x.Fingerprint == computer.Fingerprint) is { } x) { x.Address = f.Address; x.Ports[appId] = f.Port; }
                    });
                } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }     // found again next time
                return q;
            }
            ct.ThrowIfCancellationRequested();
            throw new OrbitException(OrbitFailure.NotAnswering, otherThere
                ? $"The computer at {computer.Address} is not the {computer.Machine} this one was paired with (its Orbit key is different). If it was reinstalled, pair again."
                : $"{name} isn't answering on Orbit. Check that the computer is on, that {displayName} is open there with Orbit connections from other computers allowed, and that its firewall lets it through.");
        }

        private HttpClient NewLanHttp(Func<string, bool> accept) => new(new SocketsHttpHandler {
            UseProxy = false, AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.Zero, ConnectTimeout = http.Timeout < LanConnectTimeout ? http.Timeout : LanConnectTimeout,
            SslOptions = new SslClientAuthenticationOptions { RemoteCertificateValidationCallback = (_, cert, _, _) => cert != null && accept(OrbitLanCrypto.Fingerprint(cert)) },
        }) { Timeout = http.Timeout };

        private static Uri LanUri(string host, int port) => new UriBuilder("https", host, port).Uri;

        /// <summary>"OBS-PC", "192.168.1.20" or either with ":47611"; port 0 = none given.</summary>
        internal static (string Host, int Port) SplitAddress(string? address) {
            string a = (address ?? "").Trim().TrimStart('\\').TrimEnd('/');
            int c = a.LastIndexOf(':');
            if (c > 0 && a.IndexOf(':') == c && int.TryParse(a[(c + 1)..], out int port) && port is > 0 and <= 65535) { return Check(a[..c], port); }
            return Check(a, 0);
            static (string, int) Check(string h, int p) => Uri.CheckHostName(h) is UriHostNameType.Dns or UriHostNameType.IPv4
                ? (h, p) : h.Length == 0 ? ("", 0) : throw new OrbitException(OrbitFailure.Refused, $"'{h}' is not a computer name or IP address.");
        }

        private static async Task<HashSet<string>> AddressesAsync(string host, CancellationToken ct) {
            try { return (await System.Net.Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false)).Select(x => x.ToString()).ToHashSet(); }
            catch (SocketException) { return new HashSet<string>(); }
        }

        private async Task<OrbitAppEntry?> StartAndWaitAsync(string appId, string displayName, TimeSpan wait, CancellationToken ct) {
            var listed = registry.FindListed(appId);
            string? exe = listed?.Exe;
            if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe)) {
                throw new OrbitException(OrbitFailure.NotRunning,
                    $"{displayName} isn't running, and it can't be started from here because it has not yet been run with Orbit connections allowed on this PC.");
            }
            // Already open (still starting, or open with Orbit off): don't start a second copy, but still wait
            // for it, since an app that is starting up lists itself a moment later.
            bool alreadyOpen = IsExeRunning(exe);
            if (!alreadyOpen) {
                try {
                    Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(exe) ?? "" })?.Dispose();
                } catch (Exception ex) {
                    throw new OrbitException(OrbitFailure.NotRunning, $"{displayName} could not be started: {ex.Message}", inner: ex);
                }
            }
            var until = DateTime.UtcNow + wait;
            while (DateTime.UtcNow < until) {
                await Task.Delay(500, ct).ConfigureAwait(false);
                var e = registry.FindRunning(appId);
                if (e != null) { return e; }
            }
            if (alreadyOpen) {
                throw new OrbitException(OrbitFailure.NotRunning,
                    $"{displayName} is open, but didn't come up on Orbit within {wait.TotalSeconds:0} s. Check that Orbit connections are allowed in its settings. It was not started a second time.");
            }
            throw new OrbitException(OrbitFailure.NotAnswering,
                $"{displayName} was started but didn't come up on Orbit within {wait.TotalSeconds:0} s. Check that Orbit connections are allowed in its settings.");
        }

        /// <summary>
        /// True if a process is running from <paramref name="exe"/> (same file name, and the same path where it can
        /// be read; a process whose path can't be read counts as a match, so a second copy is never started).
        /// </summary>
        internal static bool IsExeRunning(string exe) {
            string full;
            try { full = Path.GetFullPath(exe); } catch (Exception) { full = exe; }
            Process[] procs;
            try { procs = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(exe)); } catch (Exception) { return false; }
            bool found = false;
            foreach (var p in procs) {
                using (p) {
                    if (found) { continue; }
                    try {
                        string? path = p.MainModule?.FileName;
                        found = path == null || string.Equals(Path.GetFullPath(path), full, StringComparison.OrdinalIgnoreCase);
                    } catch (Exception) {
                        found = true;
                    }
                }
            }
            return found;
        }

        internal async Task<string> SendAsync(OrbitPeer peer, HttpMethod method, string path, string? jsonBody, CancellationToken ct) {
            using var msg = new HttpRequestMessage(method, new Uri(peer.BaseUri, path));
            msg.Headers.TryAddWithoutValidation(OrbitProtocol.TokenHeader, peer.Token);
            if (jsonBody != null) { msg.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json"); }
            HttpResponseMessage resp;
            try {
                resp = await (peer.Http ?? http).SendAsync(msg, ct).ConfigureAwait(false);
            } catch (OperationCanceledException) when (!ct.IsCancellationRequested) {
                throw new OrbitException(OrbitFailure.NotAnswering, $"{peer.Name} isn't answering on Orbit (no reply within {http.Timeout.TotalSeconds:0} s).");
            } catch (HttpRequestException ex) {
                throw new OrbitException(OrbitFailure.NotAnswering, $"{peer.Name} isn't answering on Orbit ({Inner(ex)}).", inner: ex);
            }
            using (resp) {
                string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                if ((int)resp.StatusCode == 401) {
                    throw new OrbitException(OrbitFailure.Unauthorized, peer.Http != null
                        ? $"{peer.Name} is no longer paired with this computer. Pair them again."
                        : $"{peer.Name} did not accept this app's Orbit token.", OrbitErrorCodes.Unauthorized);
                }
                return body;
            }
        }

        internal OrbitAppInfo Self => self;

        private static string Inner(Exception ex) {
            var e = ex;
            while (e.InnerException != null) { e = e.InnerException; }
            return e is SocketException se ? se.SocketErrorCode.ToString() : e.Message;
        }

        public void Dispose() {
            http.Dispose();
            lock (lanHttp) { foreach (var h in lanHttp) { h.Dispose(); } lanHttp.Clear(); }
        }
    }

    /// <summary>A connected app: its hello, its capabilities, and <see cref="CallAsync"/>.</summary>
    public sealed class OrbitPeer {
        private readonly OrbitClient client;
        public string Name { get; private set; }
        internal Uri BaseUri { get; }
        internal string Token { get; }
        /// <summary>For another computer: checks its certificate. Null = this PC.</summary>
        internal HttpClient? Http { get; set; }
        public OrbitHello Hello { get; private set; } = new();
        public IReadOnlyList<OrbitCapability> Capabilities { get; private set; } = Array.Empty<OrbitCapability>();

        internal OrbitPeer(OrbitClient client, string name, Uri baseUri, string token) {
            this.client = client; Name = name; BaseUri = baseUri; Token = token;
        }

        internal async Task LoadAsync(CancellationToken ct) {
            Hello = Read<OrbitHello>(await client.SendAsync(this, HttpMethod.Get, OrbitProtocol.HelloPath, null, ct).ConfigureAwait(false));
            if (!string.IsNullOrWhiteSpace(Hello.Name)) { Name = Hello.Name; }
            if (Hello.Protocol != OrbitProtocol.Version) {
                throw new OrbitException(OrbitFailure.NotSupported,
                    $"{Name} {Hello.Version} speaks Orbit protocol {Hello.Protocol}; this app speaks {OrbitProtocol.Version}. Update the older of the two.");
            }
            Capabilities = Read<OrbitCapabilityList>(await client.SendAsync(this, HttpMethod.Get, OrbitProtocol.CapabilitiesPath, null, ct).ConfigureAwait(false)).Capabilities;
        }

        public bool Supports(string capability, int version)
            => Capabilities.Any(c => c.Name == capability && c.Version == version);

        /// <summary>"FITS Calibrator 3.2.0 on OBS-PC".</summary>
        public string Describe() => $"{Name} {Hello.Version} on {Hello.Machine}";

        /// <summary>
        /// Call a capability and return its result. Checks the capability list first, so an app that is too
        /// old gets a clear "update it" message rather than an error from deep inside.
        /// </summary>
        public async Task<TResult> CallAsync<TResult>(string capability, int version, object args, CancellationToken ct) {
            if (!Supports(capability, version)) {
                throw new OrbitException(OrbitFailure.NotSupported,
                    $"{Describe()} does not offer {capability} (version {version}). It may need updating.", OrbitErrorCodes.NotSupported);
            }
            var req = new OrbitRequest {
                Capability = capability, Version = version, Caller = client.Self,
                Args = JsonSerializer.SerializeToNode(args, args.GetType(), OrbitProtocol.Json) as JsonObject ?? new JsonObject(),
            };
            var reply = Read<OrbitReply>(await client.SendAsync(this, HttpMethod.Post, OrbitProtocol.CallPath,
                JsonSerializer.Serialize(req, OrbitProtocol.Json), ct).ConfigureAwait(false));
            if (!reply.Ok) {
                var err = reply.Error ?? new OrbitError();
                var kind = err.Code switch {
                    OrbitErrorCodes.NotSupported => OrbitFailure.NotSupported,
                    OrbitErrorCodes.Refused or OrbitErrorCodes.BadArgs => OrbitFailure.Refused,
                    OrbitErrorCodes.Unauthorized => OrbitFailure.Unauthorized,
                    _ => OrbitFailure.BadReply,
                };
                string text = string.IsNullOrWhiteSpace(err.Message) ? $"{Name} reported an error ({err.Code})." : err.Message;
                throw new OrbitException(kind, text, err.Code);
            }
            try {
                return reply.Result == null ? default! : reply.Result.Deserialize<TResult>(OrbitProtocol.Json)!;
            } catch (JsonException ex) {
                throw new OrbitException(OrbitFailure.BadReply, $"{Name}'s reply to {capability} could not be read.", inner: ex);
            }
        }

        private T Read<T>(string body) where T : new() {
            try {
                return JsonSerializer.Deserialize<T>(body, OrbitProtocol.Json) ?? new T();
            } catch (JsonException ex) {
                throw new OrbitException(OrbitFailure.BadReply, $"{Name}'s Orbit reply could not be read.", inner: ex);
            }
        }
    }
}
