using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace ArtTrail.Orbit {

    /// <summary>Ports and addresses of the LAN side. The defaults are the protocol's; tests use their own.</summary>
    public sealed class OrbitLanOptions {
        /// <summary>UDP port of the "who is there?" query.</summary>
        public int DiscoveryPort { get; init; } = 47610;
        /// <summary>First TCP port tried for an app's LAN listener; the next <see cref="PortCount"/> are tried in turn.</summary>
        public int FirstPort { get; init; } = 47611;
        public int PortCount { get; init; } = 40;
        /// <summary>Address listened on. Tests use the loopback address, so nothing is open to the network; the environment
        /// variable ORBIT_LAN_LISTEN sets it for a whole app.</summary>
        public IPAddress Listen { get; init; } =
            IPAddress.TryParse(Environment.GetEnvironmentVariable("ORBIT_LAN_LISTEN"), out var a) ? a : IPAddress.Any;
        public TimeSpan PairingTime { get; init; } = TimeSpan.FromMinutes(5);
        public static readonly IPAddress Group = IPAddress.Parse("239.255.47.61");
    }

    /// <summary>A computer that may call the apps on this one.</summary>
    public sealed class OrbitLanClient {
        public string Id { get; set; } = "";
        public string Machine { get; set; } = "";
        /// <summary>SHA-256 of its token (hex); the token itself is only on that computer.</summary>
        public string TokenHash { get; set; } = "";
        public DateTime PairedUtc { get; set; }
    }

    /// <summary>A computer this one is paired with and may call.</summary>
    public sealed class OrbitComputer {
        public string Machine { get; set; } = "";
        /// <summary>SHA-256 of its certificate (hex). Identifies the computer whatever its address is.</summary>
        public string Fingerprint { get; set; } = "";
        /// <summary>Host name or IP address that last worked.</summary>
        public string Address { get; set; } = "";
        public string Token { get; set; } = "";
        /// <summary>LAN port of each app there, as last seen.</summary>
        public Dictionary<string, int> Ports { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public DateTime PairedUtc { get; set; }
    }

    /// <summary>An app that answered the network query. Only a hint: nothing in it is trusted until pairing
    /// (or the stored fingerprint) has proved it.</summary>
    public sealed class OrbitFound {
        public string AppId { get; set; } = "";
        public string Name { get; set; } = "";
        public string Version { get; set; } = "";
        public string Machine { get; set; } = "";
        public int Port { get; set; }
        public string Fingerprint { get; set; } = "";
        /// <summary>Where the answer came from (filled in by the asker).</summary>
        public string Address { get; set; } = "";
    }

    public sealed class OrbitLanData {
        public int Version { get; set; } = 1;
        /// <summary>This computer's certificate with its private key (PKCS#12, base64).</summary>
        public string? Certificate { get; set; }
        public List<OrbitLanClient> Clients { get; set; } = new();
        public List<OrbitComputer> Computers { get; set; } = new();
        /// <summary>LAN port each app on this computer used last, so it stays the same.</summary>
        public Dictionary<string, int> Ports { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// <c>orbit-lan.json</c>, beside orbit.json: this computer's certificate and its pairings, both ways. One
    /// pairing covers every app of the two computers. A file of its own, so an app built with an Orbit library
    /// from before LAN rewrites orbit.json without losing it.
    /// </summary>
    public sealed class OrbitLanStore {
        private readonly OrbitFile<OrbitLanData> file;

        public OrbitLanStore(OrbitRegistry? registry = null) {
            file = new OrbitFile<OrbitLanData>((registry ?? new OrbitRegistry()).Directory, "orbit-lan.json", keepDamaged: true);
        }

        /// <summary>
        /// A damaged file is moved aside, which loses this computer's key and its pairings: only for when the user
        /// is about to pair, or starts answering other computers, and is told. Returns its new name, or null.
        /// </summary>
        internal string? SetAsideIfDamaged() => file.SetAsideIfDamaged();

        /// <summary>Throws an IOException if the file is there but can't be read: that must not look like
        /// "not paired".</summary>
        public OrbitLanData Read() => file.ReadOrThrow();
        internal OrbitLanData Update(Action<OrbitLanData> change) => file.Update(change);

        /// <summary>Computers that may call this one.</summary>
        public IReadOnlyList<OrbitLanClient> Clients => Read().Clients;
        /// <summary>Computers this one can call.</summary>
        public IReadOnlyList<OrbitComputer> Computers => Read().Computers;

        /// <summary>Unpair a computer that may call this one. Takes effect with its next request.</summary>
        public void RemoveClient(string id) => Update(d => d.Clients.RemoveAll(c => c.Id == id));
        /// <summary>Forget a computer this one can call.</summary>
        public void RemoveComputer(string fingerprint) => Update(d => d.Computers.RemoveAll(c => c.Fingerprint == fingerprint));

        /// <summary>This computer's certificate, made on first use.</summary>
        internal X509Certificate2 Certificate() {
            var d = Read();
            if (string.IsNullOrEmpty(d.Certificate)) {
                d = Update(x => { if (string.IsNullOrEmpty(x.Certificate)) { x.Certificate = Convert.ToBase64String(OrbitLanCrypto.NewCertificate()); } });
            }
            return new X509Certificate2(Convert.FromBase64String(d.Certificate!), (string?)null, X509KeyStorageFlags.DefaultKeySet);
        }
    }

    internal static class OrbitLanCrypto {
        // No 0/O or 1/I/L confusion: Crockford's base 32.
        private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
        private const int CodeLength = 10;      // 50 bits
        private const int Rounds = 200_000;

        /// <summary>A self-signed certificate. Trust comes from its fingerprint, exchanged at pairing, so its name
        /// and dates are not checked.</summary>
        public static byte[] NewCertificate() {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var req = new CertificateRequest("CN=ArtTrail Orbit", key, HashAlgorithmName.SHA256);
            req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
            using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-2), DateTimeOffset.UtcNow.AddYears(30));
            return cert.Export(X509ContentType.Pkcs12);
        }

        public static string Fingerprint(X509Certificate cert) => Convert.ToHexString(SHA256.HashData(cert.GetRawCertData()));
        public static string TokenHash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
        public static string NewToken() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

        public static string NewCode() {
            var c = new char[CodeLength];
            for (int i = 0; i < c.Length; i++) { c[i] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)]; }
            var s = new string(c);
            return s[..5] + "-" + s[5..];
        }

        /// <summary>The code as typed, without dashes and spaces; null if it can't be a code.</summary>
        public static string? CleanCode(string? typed) {
            var s = new string((typed ?? "").ToUpperInvariant().Where(char.IsLetterOrDigit)
                .Select(ch => ch switch { 'O' => '0', 'I' or 'L' => '1', _ => ch }).ToArray());
            return s.Length == CodeLength && s.All(ch => Alphabet.Contains(ch)) ? s : null;
        }

        /// <summary>
        /// The key both sides derive from the code. It includes the answering computer's fingerprint as each side
        /// sees it, so a computer in between (which has another certificate) can't pass one side's proof on to the
        /// other. The many rounds keep a captured proof from being searched for the code while the code is valid.
        /// </summary>
        public static byte[] PairingKey(string cleanCode, string fingerprint)
            => Rfc2898DeriveBytes.Pbkdf2(Encoding.ASCII.GetBytes(cleanCode), Encoding.ASCII.GetBytes("orbit-pair-v1|" + fingerprint), Rounds, HashAlgorithmName.SHA256, 32);

        /// <summary>Proof of knowing the key: over the UTF-8 bytes of each part, with their count before them (4 bytes, high
        /// byte first), so no two lists read the same.</summary>
        public static string Proof(byte[] key, params string[] parts) {
            using var h = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, key);
            var count = new byte[4];
            foreach (var p in parts) {
                var b = Encoding.UTF8.GetBytes(p);
                BinaryPrimitives.WriteInt32BigEndian(count, b.Length);
                h.AppendData(count); h.AppendData(b);
            }
            return Convert.ToHexString(h.GetHashAndReset());
        }

        public static bool Same(string? a, string? b)
            => a != null && b != null && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));
    }

    internal sealed class OrbitPairRequest {
        public string Machine { get; set; } = "";
        public string Nonce { get; set; } = "";
        /// <summary>Paired before: the hash of the token it had, which the new one replaces. "" = none.</summary>
        public string Previous { get; set; } = "";
        public string Proof { get; set; } = "";
    }

    internal sealed class OrbitPairReply {
        public string Machine { get; set; } = "";
        public string Token { get; set; } = "";
        public string Proof { get; set; } = "";
    }

    internal sealed class OrbitFindQuery {
        public int Orbit { get; set; }
        /// <summary>Only this app should answer; null = every app.</summary>
        public string? AppId { get; set; }
    }

    internal static class OrbitText {
        /// <summary>Text from a caller, fit for one line of a log.</summary>
        public static string OneLine(string s, int max = 200) {
            var t = new string(s.Take(max).Select(c => char.IsControl(c) || c is '\u2028' or '\u2029' ? ' ' : c).ToArray()).Trim();
            return s.Length > max ? t + "..." : t;
        }
    }

    internal static class OrbitNet {
        /// <summary>This computer's IPv4 addresses on networks that are up.</summary>
        public static List<IPAddress> OwnAddresses(bool loopback) {
            var list = new List<IPAddress>();
            try {
                foreach (var n in NetworkInterface.GetAllNetworkInterfaces()) {
                    if (n.OperationalStatus != OperationalStatus.Up) { continue; }
                    if ((n.NetworkInterfaceType == NetworkInterfaceType.Loopback) != loopback) { continue; }
                    list.AddRange(n.GetIPProperties().UnicastAddresses.Select(a => a.Address).Where(a => a.AddressFamily == AddressFamily.InterNetwork));
                }
            } catch (NetworkInformationException) { }
            return list;
        }

        /// <summary>Private and link-local addresses only: Orbit never answers the internet, even if a router
        /// were set to pass its port on.</summary>
        public static bool IsLocalNetwork(IPAddress a) {
            if (a.IsIPv4MappedToIPv6) { a = a.MapToIPv4(); }
            if (IPAddress.IsLoopback(a)) { return true; }
            if (a.AddressFamily != AddressFamily.InterNetwork) { return a.IsIPv6LinkLocal || a.IsIPv6UniqueLocal; }
            var b = a.GetAddressBytes();
            return b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254);
        }
    }

    /// <summary>Answers the "who is there?" query for one app. Each app on a computer has its own responder on the
    /// same UDP port.</summary>
    internal sealed class OrbitResponder : IDisposable {
        private readonly Socket socket;
        private readonly OrbitLanOptions options;
        private readonly Func<string?, bool, IReadOnlyList<OrbitFound>> answer;
        private readonly CancellationTokenSource stop = new();
        private readonly HashSet<IPAddress> joined = new();
        private readonly HashSet<IPAddress> own = new();     // this computer's addresses, joined to the group or not

        /// <param name="answer">The answers for the app asked for (null = all). The flag is true when the query was sent
        /// to this computer's own address: then only one of the apps' sockets gets it, so it answers for the other apps
        /// here too. A query to the group or broadcast reaches every app, and each answers for itself.</param>
        public OrbitResponder(OrbitLanOptions options, Func<string?, bool, IReadOnlyList<OrbitFound>> answer) {
            this.options = options;
            this.answer = answer;
            socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            try {
                socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.PacketInformation, true);     // to see where a query was sent
                socket.Bind(new IPEndPoint(options.Listen, options.DiscoveryPort));
            } catch { socket.Dispose(); throw; }
            Join();
            NetworkChange.NetworkAddressChanged += OnNetworkChanged;
            _ = Task.Run(Loop);
        }

        private void OnNetworkChanged(object? sender, EventArgs e) => Join();

        /// <summary>Listens to the group on every network, also one that came up after the app started.</summary>
        private void Join() {
            lock (joined) {
                var now = OrbitNet.OwnAddresses(IPAddress.IsLoopback(options.Listen));
                own.Clear(); own.UnionWith(now);
                joined.IntersectWith(now);      // a network that went away and came back is joined again
                foreach (var a in now.Where(a => !joined.Contains(a))) {
                    try { socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership, new MulticastOption(OrbitLanOptions.Group, a)); joined.Add(a); }
                    catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { }
                }
            }
        }

        private async Task Loop() {
            var buf = new byte[2048];
            while (!stop.IsCancellationRequested) {
                try {
                    var r = await socket.ReceiveMessageFromAsync(buf, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), stop.Token).ConfigureAwait(false);
                    if (!OrbitNet.IsLocalNetwork(((IPEndPoint)r.RemoteEndPoint).Address)) { continue; }
                    var q = JsonSerializer.Deserialize<OrbitFindQuery>(buf.AsSpan(0, r.ReceivedBytes), OrbitProtocol.Json);
                    if (q?.Orbit != OrbitProtocol.Version) { continue; }
                    var to = r.PacketInformation.Address;
                    bool toThisComputer;
                    lock (joined) { toThisComputer = own.Contains(to) || IPAddress.IsLoopback(to); }
                    foreach (var me in answer(q.AppId, toThisComputer)) {
                        await socket.SendToAsync(JsonSerializer.SerializeToUtf8Bytes(me, OrbitProtocol.Json), SocketFlags.None, r.RemoteEndPoint, stop.Token).ConfigureAwait(false);
                    }
                } catch (OperationCanceledException) {
                    return;
                } catch (ObjectDisposedException) {
                    return;
                } catch (Exception ex) when (ex is SocketException or JsonException) {
                    // not ours, or an asker that has gone (Windows reports that here)
                }
            }
        }

        public void Dispose() {
            NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
            stop.Cancel();
            socket.Dispose();
        }
    }

    internal static class OrbitFinder {
        /// <summary>Asks on every network of this computer (and <paramref name="host"/>, if given) and collects the
        /// answers until <paramref name="wait"/> is over. Anyone can answer with anything, so every different answer is
        /// kept (<paramref name="fingerprint"/>: only those that claim to be that computer) for the caller to try.</summary>
        public static async Task<List<OrbitFound>> FindAsync(string? appId, string? host, TimeSpan wait, OrbitLanOptions o, string? fingerprint, CancellationToken ct) {
            var query = JsonSerializer.SerializeToUtf8Bytes(new OrbitFindQuery { Orbit = OrbitProtocol.Version, AppId = appId }, OrbitProtocol.Json);
            // Answers are kept in the order they came, never sorted by what a sender says about itself. One address
            // counts for at most MostPerApp answers about one app (a real computer sends one per app) and MostPerAddress
            // in all, and answers from the typed or paired address itself always get a place, so a device that floods
            // answers, even from many addresses, can't crowd out the real computer.
            // The typed or paired address has a larger limit of its own (MostFromHost), since a forger could send with it.
            const int MostAnswers = 256, MostPerApp = 2, MostPerAddress = 64, MostFromHost = 512;
            var found = new List<OrbitFound>();
            var keys = new HashSet<string>();
            var perAddress = new Dictionary<string, int>();
            var perApp = new Dictionary<string, int>();
            using var done = CancellationTokenSource.CreateLinkedTokenSource(ct);
            done.CancelAfter(wait);

            var direct = new List<IPAddress>();
            if (host != null) {
                try { direct.AddRange((await Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, done.Token).ConfigureAwait(false))); }
                catch (Exception ex) when (ex is SocketException or ArgumentException or OperationCanceledException) { ct.ThrowIfCancellationRequested(); }
            }
            var hostAddresses = direct.Select(a => a.ToString()).ToHashSet();

            async Task Ask(IPAddress from) {
                using var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                var to = new List<IPAddress>(direct);
                try {
                    s.Bind(new IPEndPoint(from, 0));
                    if (!Equals(from, IPAddress.Any)) {
                        s.EnableBroadcast = true;
                        s.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 1);
                        s.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, from.GetAddressBytes());
                        to = new List<IPAddress> { OrbitLanOptions.Group };
                        if (!IPAddress.IsLoopback(from)) { to.Add(IPAddress.Broadcast); }
                    }
                } catch (SocketException) { return; }

                async Task Send() {
                    // Twice: a datagram may be lost, and a Wi-Fi card may just be waking up.
                    for (int i = 0; i < 2; i++) {
                        foreach (var t in to) {
                            try { await s.SendToAsync(query, SocketFlags.None, new IPEndPoint(t, o.DiscoveryPort), done.Token).ConfigureAwait(false); }
                            catch (SocketException) { }
                        }
                        await Task.Delay(300, done.Token).ConfigureAwait(false);
                    }
                }
                var sending = Send();
                var buf = new byte[4096];
                while (true) {
                    try {
                        var r = await s.ReceiveFromAsync(buf, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), done.Token).ConfigureAwait(false);
                        var f = JsonSerializer.Deserialize<OrbitFound>(buf.AsSpan(0, r.ReceivedBytes), OrbitProtocol.Json);
                        if (f == null || f.Port is <= 0 or > 65535 || string.IsNullOrEmpty(f.Fingerprint) || string.IsNullOrEmpty(f.AppId)) { continue; }
                        if (fingerprint != null && f.Fingerprint != fingerprint) { continue; }
                        f.Name = OrbitText.OneLine(f.Name ?? "", 64); f.Version = OrbitText.OneLine(f.Version ?? "", 64); f.Machine = OrbitText.OneLine(f.Machine ?? "", 64);
                        f.Address = ((IPEndPoint)r.RemoteEndPoint).Address.ToString();
                        if (appId != null && !f.AppId.Equals(appId, StringComparison.OrdinalIgnoreCase)) { continue; }
                        lock (found) {
                            string key = $"{f.Address}:{f.Port}|{f.Fingerprint}|{f.AppId}", app = $"{f.Address}|{f.AppId.ToUpperInvariant()}";
                            if (keys.Contains(key)) { continue; }
                            bool fromHost = hostAddresses.Contains(f.Address);
                            if (!fromHost && found.Count >= MostAnswers) { continue; }
                            perAddress.TryGetValue(f.Address, out int n); perApp.TryGetValue(app, out int m);
                            // The typed or paired address is exempt from the per-app limit: answers forged with it as
                            // sender could otherwise take its places before the real one arrives.
                            if (fromHost ? n >= MostFromHost : (n >= MostPerAddress || m >= MostPerApp)) { continue; }
                            perAddress[f.Address] = n + 1; perApp[app] = m + 1;
                            keys.Add(key);
                            found.Add(f);
                        }
                    } catch (OperationCanceledException) { break; }
                    catch (Exception ex) when (ex is SocketException or JsonException) { }
                }
                try { await sending.ConfigureAwait(false); } catch (OperationCanceledException) { }
            }

            var from = OrbitNet.OwnAddresses(IPAddress.IsLoopback(o.Listen));
            if (direct.Count > 0) { from.Add(IPAddress.Any); }
            await Task.WhenAll(from.Select(Ask)).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            lock (found) { return found.ToList(); }
        }
    }
}
