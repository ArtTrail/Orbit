using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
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
        public OrbitClient(OrbitAppInfo self, OrbitRegistry? registry = null, TimeSpan? timeout = null) {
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
                resp = await http.SendAsync(msg, ct).ConfigureAwait(false);
            } catch (OperationCanceledException) when (!ct.IsCancellationRequested) {
                throw new OrbitException(OrbitFailure.NotAnswering, $"{peer.Name} isn't answering on Orbit (no reply within {http.Timeout.TotalSeconds:0} s).");
            } catch (HttpRequestException ex) {
                throw new OrbitException(OrbitFailure.NotAnswering, $"{peer.Name} isn't answering on Orbit ({Inner(ex)}).", inner: ex);
            }
            using (resp) {
                string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                if ((int)resp.StatusCode == 401) {
                    throw new OrbitException(OrbitFailure.Unauthorized, $"{peer.Name} did not accept this app's Orbit token.", OrbitErrorCodes.Unauthorized);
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

        public void Dispose() => http.Dispose();
    }

    /// <summary>A connected app: its hello, its capabilities, and <see cref="CallAsync"/>.</summary>
    public sealed class OrbitPeer {
        private readonly OrbitClient client;
        public string Name { get; private set; }
        internal Uri BaseUri { get; }
        internal string Token { get; }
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
