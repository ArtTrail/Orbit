using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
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
        public string CallerText => Caller == null ? "an unnamed caller" : $"{Caller.Name} {Caller.Version} on {Caller.Machine}";
    }

    /// <summary>
    /// The answering side of Orbit for one app. Listens on 127.0.0.1 on a free port, lists itself in the
    /// shared Orbit file while running, and answers hello / capabilities / call requests. Every request is
    /// written to the app's log through <c>log</c>.
    ///
    /// The HTTP handling is deliberately small (one request per connection, JSON only, size limits) and runs
    /// on a plain socket rather than HttpListener, so the same code can later be wrapped in TLS for LAN
    /// connections without needing admin rights for a certificate binding.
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
        public OrbitServer(OrbitAppInfo self, OrbitRegistry? registry = null, Action<string>? log = null, string? exePath = null) {
            this.self = self;
            this.registry = registry ?? new OrbitRegistry();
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

        public async ValueTask DisposeAsync() {
            if (listener == null) { return; }
            stop.Cancel();
            try { listener.Stop(); } catch { }
            if (acceptLoop != null) { try { await acceptLoop.ConfigureAwait(false); } catch { } }
            listener = null;
            // Leave the entry (and its exe path) so a caller can start the app again; port 0 = not running.
            try {
                registry.Update(d => {
                    if (d.Apps.TryGetValue(self.AppId, out var e) && e.Pid == Environment.ProcessId) {
                        e.Port = 0; e.Pid = 0; e.UpdatedUtc = DateTime.UtcNow;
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
                try {
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                    cts.CancelAfter(ReadTimeout);
                    var stream = client.GetStream();
                    var req = await HttpLite.ReadRequestAsync(stream, MaxHeaderBytes, MaxBodyBytes, cts.Token).ConfigureAwait(false);
                    if (req == null) { return; }
                    // While the request is handled, watch the connection: if the caller gives up (its reply timeout)
                    // or goes away, the handler's token is cancelled so it can drop the job instead of doing it
                    // for nobody. HTTP/1.1 callers send nothing more until the reply, so a read that ends means gone.
                    using var callCts = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                    using var watchCts = new CancellationTokenSource();
                    var watch = WatchForHangUpAsync(stream, callCts, watchCts.Token);
                    (int status, string body) reply;
                    try {
                        reply = await Dispatch(req, callCts.Token).ConfigureAwait(false);
                    } finally {
                        watchCts.Cancel();
                        try { await watch.ConfigureAwait(false); } catch { }
                    }
                    if (callCts.IsCancellationRequested) { return; }
                    await HttpLite.WriteResponseAsync(stream, reply.status, reply.body, CancellationToken.None).ConfigureAwait(false);
                } catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException) {
                    // client went away or was too slow: nothing to answer
                } catch (HttpLiteException ex) {
                    try { await HttpLite.WriteResponseAsync(client.GetStream(), ex.Status, Error(OrbitErrorCodes.BadArgs, ex.Message), CancellationToken.None); } catch { }
                }
            }
        }

        private static async Task WatchForHangUpAsync(NetworkStream stream, CancellationTokenSource callCts, CancellationToken stopWatching) {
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
                return (200, await Call(req.Body, ct).ConfigureAwait(false));
            }
            return (404, Error(OrbitErrorCodes.NotSupported, $"Unknown Orbit request {req.Method} {req.Path}."));
        }

        private async Task<string> Call(string body, CancellationToken ct) {
            OrbitRequest? r;
            try { r = JsonSerializer.Deserialize<OrbitRequest>(body, OrbitProtocol.Json); } catch (JsonException ex) {
                log("Orbit: unreadable request: " + ex.Message);
                return Error(OrbitErrorCodes.BadArgs, "The request could not be read.");
            }
            if (r == null || string.IsNullOrWhiteSpace(r.Capability)) {
                return Error(OrbitErrorCodes.BadArgs, "The request names no capability.");
            }
            var call = new OrbitCall { Capability = r.Capability, Version = r.Version, Caller = r.Caller, Args = r.Args ?? new JsonObject() };
            if (!handlers.TryGetValue(Key(r.Capability, r.Version), out var h)) {
                log($"Orbit: {call.CallerText} asked for {r.Capability} v{r.Version} - not offered");
                return Error(OrbitErrorCodes.NotSupported, $"{self.Name} {self.Version} does not offer {r.Capability} (version {r.Version}).");
            }
            var sw = Stopwatch.StartNew();
            try {
                object? result = await h.Run(call, ct).ConfigureAwait(false);
                log($"Orbit: {call.CallerText}: {r.Capability} v{r.Version} OK ({sw.ElapsedMilliseconds} ms)");
                return JsonSerializer.Serialize(new OrbitReply {
                    Ok = true,
                    Result = result == null ? null : JsonSerializer.SerializeToNode(result, result.GetType(), OrbitProtocol.Json),
                }, OrbitProtocol.Json);
            } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
                log($"Orbit: {call.CallerText}: {r.Capability} v{r.Version} dropped - the caller stopped waiting or {self.Name} is closing ({sw.ElapsedMilliseconds} ms)");
                return Error(OrbitErrorCodes.Internal, "Cancelled.");
            } catch (OrbitRefusal ex) {
                log($"Orbit: {call.CallerText}: {r.Capability} v{r.Version} refused ({ex.Code}): {ex.Message}");
                return Error(ex.Code, ex.Message);
            } catch (Exception ex) {
                log($"Orbit: {call.CallerText}: {r.Capability} v{r.Version} FAILED: {ex}");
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
