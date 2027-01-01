// Tests of Orbit through its public classes: a real OrbitServer and OrbitClient, over real sockets and TLS.
// "ROG" and "OBS" are two computers here: each has its own Orbit folder. Nothing leaves this PC.
using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using ArtTrail.Orbit;

string root = Path.GetFullPath(args[0]);
if (Directory.Exists(root)) { Directory.Delete(root, true); }
int fails = 0;
void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS  " : "FAIL  ") + what); if (!ok) { fails++; } }
async Task<OrbitException?> Fails(Func<Task> a) { try { await a(); return null; } catch (OrbitException ex) { return ex; } }
async Task<bool> Until(Func<bool> c, double s = 8) { var end = DateTime.UtcNow.AddSeconds(s); while (!c()) { if (DateTime.UtcNow > end) { return false; } await Task.Delay(20); } return true; }

var rnd = Random.Shared; int basePort = 20000 + rnd.Next(20000);
OrbitLanOptions Opt(double minutes = 5) => new() { Listen = IPAddress.Loopback, DiscoveryPort = basePort, FirstPort = basePort + 1, PortCount = 20, PairingTime = TimeSpan.FromMinutes(minutes) };
OrbitRegistry rog = new(Path.Combine(root, "rog")), obs = new(Path.Combine(root, "obs"));
var logs = new ConcurrentQueue<string>();
OrbitServer Server(string id, OrbitRegistry reg, string machine, OrbitLanOptions? o = null) {
    var s = new OrbitServer(new OrbitAppInfo(id, id + " app", "1.0") { Machine = machine }, reg, logs.Enqueue, null, o ?? Opt());
    s.Register("t.echo", 1, "", (c, _) => Task.FromResult<object?>(new Echo { Text = c.ArgsAs<Echo>().Text, Machine = c.Caller?.Machine ?? "" }));
    return s;
}
OrbitClient Client(OrbitRegistry reg, double timeout = 8, string machine = "OBS") => new(new OrbitAppInfo("Test", "Test caller", "1.0") { Machine = machine }, reg, TimeSpan.FromSeconds(timeout), Opt());
Task<Echo> Say(OrbitPeer p, string t) => p.CallAsync<Echo>("t.echo", 1, new Echo { Text = t }, default);

// 1. Same PC, as before
var fc = Server("FC", rog, "ROG"); fc.Start();
using (var c = Client(rog)) {
    var p = await c.ConnectLocalAsync("FC", "FC app", false, TimeSpan.Zero, default);
    Check((await Say(p, "héllo")).Text == "héllo", "same PC: call and reply");
}
await Task.WhenAll(Enumerable.Range(0, 20).Select(i => Task.Run(() => rog.Update(d => d.Apps["x" + i] = new OrbitAppEntry()))));
Check(Enumerable.Range(0, 20).All(i => rog.Read().Apps.ContainsKey("x" + i)) && rog.Read().Apps.ContainsKey("FC"), "20 updates of the Orbit file at once: none lost");
Check(!fc.IsLanRunning && !File.Exists(Path.Combine(rog.Directory, "orbit-lan.json")), "LAN is off unless started: no port, no certificate");

// 2. Finding and pairing
fc.StartLan(); int port1 = fc.LanPort;
var second = Server("VL", rog, "ROG"); second.Start(); second.StartLan();
using var me = Client(obs);
var found = await me.FindAsync(null, default);
Check(found.Count == 2 && found.All(f => f.Machine == "ROG") && found.Single(f => f.AppId == "FC").Port == port1 && second.LanPort != port1, "two apps on one computer are both found, on their own ports");
Check((await me.FindAsync("VL", default)).Single().AppId == "VL", "only the app asked for answers");
string at = $"127.0.0.1:{port1}";
Check((await Fails(() => me.PairAsync(at, "FC", "FC app", "ABCDE-12345", default)))?.Message.Contains("isn't showing a pairing code") == true, "no code open: pairing is refused");
var (code, until) = fc.OpenPairing();
(bool ok, string who)? ended = null; fc.PairingEnded += (ok, who) => ended = (ok, who);
string wrong = (code[0] == '2' ? "3" : "2") + code[1..];
Check((await Fails(() => me.PairAsync(at, "FC", "FC app", wrong, default)))?.Message == "Wrong pairing code." && fc.Lan.Clients.Count == 0 && me.Lan.Computers.Count == 0, "a wrong code: refused, nothing stored on either side");
Check((await Fails(() => me.PairAsync(at, "FC", "FC app", "short", default)))?.Failure == OrbitFailure.Refused, "not a code at all: said at once");
var pc = await me.PairAsync("127.0.0.1", "FC", "FC app", " " + code.ToLowerInvariant().Replace("-", " ") + " ", default);
Check(pc.Machine == "ROG" && ended == (true, "OBS") && fc.Lan.Clients.Single().Machine == "OBS", "paired by address without a port, code typed in small letters");
Check((await Fails(() => me.PairAsync(at, "FC", "FC app", code, default)))?.Failure == OrbitFailure.Refused, "a code works once");
var peer = await me.ConnectLanAsync(pc, "FC", "FC app", default);
var e = await Say(peer, new string('x', 200_000));
Check(e.Text.Length == 200_000 && peer.Describe() == "FC app 1.0 on ROG", "a call over TLS, with a large body");
using (var liar = Client(obs, machine: "SOMEONE")) { Check((await Say(await liar.ConnectLanAsync(pc, "FC", "FC app", default), "a")).Machine == "OBS", "the caller's computer is the paired one, whatever the call says"); }
Check((await Say(await me.ConnectLanAsync(pc, "VL", "VL app", default), "b")).Text == "b", "the pairing covers the other app on that computer, found on the network");
Check(!File.ReadAllText(Path.Combine(rog.Directory, "orbit-lan.json")).Contains(pc.Token), "the answering computer stores only a hash of the token");

// 3. Not paired, wrong side
var stranger = new OrbitComputer { Machine = "ROG", Address = "127.0.0.1", Fingerprint = pc.Fingerprint, Token = "nope", Ports = { ["FC"] = port1 } };
Check((await Fails(() => me.ConnectLanAsync(stranger, "FC", "FC app", default)))?.Failure == OrbitFailure.Unauthorized, "a computer that isn't paired is refused");
stranger.Token = rog.GetOrCreateToken();
Check((await Fails(() => me.ConnectLanAsync(stranger, "FC", "FC app", default)))?.Failure == OrbitFailure.Unauthorized, "the same-PC token opens nothing over the network");
using (var h = new HttpClient()) {
    var rq = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{fc.Port}/orbit/v1/hello"); rq.Headers.Add("X-Orbit-Token", pc.Token);
    Check((await h.SendAsync(rq)).StatusCode == HttpStatusCode.Unauthorized, "a network token opens nothing on the same-PC port");
    bool plain = false; try { await h.GetAsync($"http://127.0.0.1:{port1}/orbit/v1/hello"); plain = true; } catch (HttpRequestException) { }
    Check(!plain, "no answer without TLS on the network port");
}

// 4. Someone in between, passing everything on, with a certificate of their own
var evil = NewCert(); var mitm = new TcpListener(IPAddress.Loopback, 0); mitm.Start(); int passed = 0;
_ = Task.Run(async () => { while (true) { var a = await mitm.AcceptTcpClientAsync(); _ = Task.Run(async () => {
    try {
        using var inTls = new SslStream(a.GetStream()); await inTls.AuthenticateAsServerAsync(evil);
        using var b = new TcpClient(); await b.ConnectAsync(IPAddress.Loopback, port1);
        using var outTls = new SslStream(b.GetStream(), false, (_, _, _, _) => true); await outTls.AuthenticateAsClientAsync("x");
        Interlocked.Increment(ref passed);
        await Task.WhenAny(inTls.CopyToAsync(outTls), outTls.CopyToAsync(inTls)); await Task.Delay(200);
    } catch (Exception) { }
}); } });
int evilPort = ((IPEndPoint)mitm.LocalEndpoint).Port;
(code, _) = fc.OpenPairing(); using var other = Client(new OrbitRegistry(Path.Combine(root, "third")), machine: "THIRD");
Check((await Fails(() => other.PairAsync($"127.0.0.1:{evilPort}", "FC", "FC app", code, default)))?.Failure == OrbitFailure.Refused && passed >= 2 && fc.Lan.Clients.Count == 1 && other.Lan.Computers.Count == 0, "someone in between can't get a pairing, even with the right code typed");
var moved = new OrbitComputer { Machine = "ROG", Address = "127.0.0.1", Fingerprint = "00", Token = pc.Token, Ports = { ["FC"] = evilPort } };
Check((await Fails(() => me.ConnectLanAsync(moved, "FC", "FC app", default)))?.Message.Contains("its Orbit key is different") == true, "a paired computer with another certificate is refused before anything is sent");

// 5. Codes run out; too many tries
ended = null; (code, _) = fc.OpenPairing(); wrong = (code[0] == '2' ? "3" : "2") + code[1..];
for (int i = 0; i < 5; i++) { await Fails(() => other.PairAsync(at, "FC", "FC app", wrong, default)); }
Check(ended == (false, "THIRD") && await Fails(() => other.PairAsync(at, "FC", "FC app", code, default)) != null, "after 5 wrong tries the right code no longer works");
var quick = Server("Q", new OrbitRegistry(Path.Combine(root, "q")), "Q", Opt(0.01)); quick.Start(); quick.StartLan(); (code, _) = quick.OpenPairing(); await Task.Delay(900);
Check((await Fails(() => other.PairAsync($"127.0.0.1:{quick.LanPort}", "Q", "Q app", code, default)))?.Message.Contains("run out") == true, "an old code no longer works");
await quick.DisposeAsync();

// 6. A caller that hangs up; callers that never finish
bool cancelled = false; fc.Register("t.slow", 1, "", async (_, ct) => { try { await Task.Delay(20000, ct); } catch (OperationCanceledException) { cancelled = true; throw; } return new Echo(); });
using (var hasty = Client(obs, 1)) {
    var x = await Fails(async () => await (await hasty.ConnectLanAsync(pc, "FC", "FC app", default)).CallAsync<Echo>("t.slow", 1, new Echo(), default));
    Check(x?.Failure == OrbitFailure.NotAnswering && await Until(() => cancelled), "a caller that stops waiting: the job is cancelled, over TLS too");
}
var idle = new List<TcpClient>(); for (int i = 0; i < 6; i++) { var t = new TcpClient(); await t.ConnectAsync(IPAddress.Loopback, port1); idle.Add(t); }
Check((await Say(await me.ConnectLanAsync(pc, "FC", "FC app", default), "c")).Text == "c", "6 connections that say nothing don't hold up a real call");
idle.ForEach(t => t.Dispose());

// 7. Restarted, on the same port; then on another one because that is taken
await fc.StopLanAsync();
Check((await Fails(() => me.ConnectLanAsync(pc, "FC", "FC app", default)))?.Message.StartsWith("FC app on ROG isn't answering on Orbit") == true, "network side off: a clear message");
fc.StartLan(); Check(fc.LanPort == port1, "started again: the same port");
await fc.StopLanAsync(); var squatter = new TcpListener(IPAddress.Loopback, port1); squatter.Start(); fc.StartLan();
Check(fc.LanPort != port1, "port taken: another one"); squatter.Stop();
pc = me.Lan.Computers.Single();
Check((await Say(await me.ConnectLanAsync(pc, "FC", "FC app", default), "d")).Text == "d" && me.Lan.Computers.Single().Ports["FC"] == fc.LanPort, "found again on its new port, which is remembered");

// 8. Unpairing from either side; an Orbit file rewritten by an older app
rog.Update(_ => { });
Check((await Say(await me.ConnectLanAsync(me.Lan.Computers.Single(), "FC", "FC app", default), "e")).Text == "e", "pairings aren't touched by changes to orbit.json");
fc.Lan.RemoveClient(fc.Lan.Clients.Single().Id);
Check((await Fails(() => me.ConnectLanAsync(me.Lan.Computers.Single(), "FC", "FC app", default)))?.Message.Contains("no longer paired") == true, "unpaired on the answering side: refused at once, and the message says so");
(code, _) = fc.OpenPairing(); pc = await me.PairAsync("localhost", "FC", "FC app", code, default);
Check(me.Lan.Computers.Count == 1, "paired again: one entry, not two");
Check(await me.UnpairAsync(pc, "FC", "FC app", default) && me.Lan.Computers.Count == 0 && fc.Lan.Clients.Count == 0, "unpaired on the calling side: gone from both");

// 9. Pairings that can't be read are not "not paired"
(code, _) = fc.OpenPairing(); pc = await me.PairAsync(at.Replace(port1.ToString(), fc.LanPort.ToString()), "FC", "FC app", code, default);
using (new FileStream(Path.Combine(rog.Directory, "orbit-lan.json"), FileMode.Open, FileAccess.Read, FileShare.None)) {
    var x = await Fails(() => me.ConnectLanAsync(pc, "FC", "FC app", default));
    Check(!OperatingSystem.IsWindows() || x is { Failure: not OrbitFailure.Unauthorized }, "pairings file held by another program: not reported as unpaired (" + x?.Failure + ")");
}

// 10. Paired again without unpairing: the old token is dead, the pairing keeps its id
string oldId = fc.Lan.Clients.Single().Id; var oldPc = pc; at = $"127.0.0.1:{fc.LanPort}";
(code, _) = fc.OpenPairing(); pc = await me.PairAsync(at, "FC", "FC app", code, default);
Check(fc.Lan.Clients.Single().Id == oldId && (await Fails(() => me.ConnectLanAsync(oldPc, "FC", "FC app", default)))?.Failure == OrbitFailure.Unauthorized && (await Say(await me.ConnectLanAsync(pc, "FC", "FC app", default), "f")).Text == "f", "paired again: one entry, and the old token no longer works");

// 11. A caller written from PROTOCOL.md alone
Check(Proof(Key("RA2C754BQ8", new string('0', 64)), "caller", new string('0', 64), "abc+/=", "Süd", "") == "52208680AC67CE91E14CD5C6C43777B41AB92FE74B6E3959A6B915A73B3E7F67", "PROTOCOL.md's test vector");
string fp = pc.Fingerprint; (code, _) = fc.OpenPairing(); byte[] k = Key(code.Replace("-", ""), fp); string nonce = "a+b/cdefghijklmnop==";
var reply = JsonNode.Parse(await Raw(fc.LanPort, PairBody("Sternwarte Süd", nonce, Proof(k, "caller", fp, nonce, "Sternwarte Süd", ""))))!;
Check((string?)reply["proof"] == Proof(k, "answerer", fp, nonce, (string?)reply["token"] ?? "", "ROG") && fc.Lan.Clients.Any(c => c.Machine == "Sternwarte Süd"), "pairs, with + and ü in what it sends");
fc.Lan.RemoveClient(fc.Lan.Clients.Single(c => c.Machine == "Sternwarte Süd").Id);

// 12. Wrong codes at the same moment as the right one: only the right one is paired
int wrongPaired = 0, rightPaired = 0;
for (int round = 0; round < 40; round++) {
    (code, _) = fc.OpenPairing(); k = Key(code.Replace("-", ""), fp);
    var bad = Enumerable.Range(0, 4).Select(_ => Raw(fc.LanPort, PairBody("BAD", nonce, new string('0', 64)))).ToList();
    var right = Raw(fc.LanPort, PairBody("GOOD", nonce, Proof(k, "caller", fp, nonce, "GOOD", "")));
    foreach (var b in bad) { if ((await b).Contains("\"token\"")) { wrongPaired++; } }
    if ((await right).Contains("\"token\"")) { rightPaired++; }
}
Check(wrongPaired == 0 && rightPaired == 40 && !fc.Lan.Clients.Any(c => c.Machine == "BAD"), $"40 rounds of wrong and right codes at once: {wrongPaired} wrong ones and {rightPaired} right ones paired");
foreach (var c in fc.Lan.Clients.Where(c => c.Machine == "GOOD").ToList()) { fc.Lan.RemoveClient(c.Id); }

// 13. A device that opens many connections and says nothing
var mute = new List<TcpClient>();
for (int i = 0; i < 80; i++) { var t = new TcpClient(new IPEndPoint(IPAddress.Parse("127.0.0.2"), 0)); await t.ConnectAsync(IPAddress.Loopback, fc.LanPort); mute.Add(t); }
await Task.Delay(300);
Check((await Say(await me.ConnectLanAsync(pc, "FC", "FC app", default), "g")).Text == "g", "80 silent connections from one address don't keep a paired computer out");
mute.ForEach(t => t.Dispose()); await Task.Delay(200);

// 14. What a stranger sends does not get into the log as lines of its own, nor fill it
int linesBefore = logs.Count;
for (int i = 0; i < 30; i++) { await Raw(fc.LanPort, "GET /x\n[21:04]_SUCCESS_forged" + new string('y', 5000) + " HTTP/1.1\r\n\r\n", "127.0.0.3"); }
var added = logs.Skip(linesBefore).ToList();
Check(added.Count == 1 && added[0].Length < 400 && !added[0].Contains('\n'), $"30 refused requests with a forged log line: {added.Count} log line");

// 15. False answers on the network: garbage, and someone else's fingerprint first
var fake = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
fake.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true); fake.Bind(new IPEndPoint(IPAddress.Loopback, basePort));
fake.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership, new MulticastOption(IPAddress.Parse("239.255.47.61"), IPAddress.Loopback));
var fakeOut = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp); fakeOut.Bind(new IPEndPoint(IPAddress.Parse("127.0.0.2"), 0));
int lies = 0;
_ = Task.Run(async () => { var buf = new byte[2000]; while (true) { try {
    var r = await fake.ReceiveFromAsync(buf, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0));
    foreach (var lie in new[] { "{\"port\":1,\"fingerprint\":null,\"appId\":\"FC\"}", "{\"port\":1,\"fingerprint\":\"x\",\"appId\":\"FC\",\"name\":null,\"machine\":null}", "[1", $"{{\"port\":{evilPort},\"fingerprint\":\"{fp}\",\"appId\":\"FC\",\"machine\":\"ROG\"}}" }) {
        await fakeOut.SendToAsync(Encoding.UTF8.GetBytes(lie), SocketFlags.None, r.RemoteEndPoint); lies++;
    }
} catch (ObjectDisposedException) { return; } catch (SocketException) { } } });
Check((await me.FindAsync("FC", default)).Any(f => f.Fingerprint == fp && f.Port == fc.LanPort) && lies > 0, "garbage answers don't stop the search");
var strayed = new OrbitComputer { Machine = "ROG", Address = "", Fingerprint = fp, Token = pc.Token };
await fc.StopLanAsync();     // so the false answer is the first one; the real computer answers the second query
var search = me.ConnectLanAsync(strayed, "FC", "FC app", default); await Task.Delay(120); fc.StartLan(); at = $"127.0.0.1:{fc.LanPort}";
Check((await Say(await search, "h")).Text == "h", "another device answering with its fingerprint: the real computer is still found");
fake.Dispose(); fakeOut.Dispose();

// 15b. A device flooding answers that claim the real fingerprint can't crowd out the real computer
var flood = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
flood.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true); flood.Bind(new IPEndPoint(IPAddress.Loopback, basePort));
flood.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership, new MulticastOption(IPAddress.Parse("239.255.47.61"), IPAddress.Loopback));
var floodOut = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp); floodOut.Bind(new IPEndPoint(IPAddress.Parse("127.0.0.2"), 0));
int flooded = 0;
_ = Task.Run(async () => { var buf = new byte[2000]; while (true) { try {
    var r = await flood.ReceiveFromAsync(buf, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0));
    for (int i = 1; i <= 100; i++) {
        await floodOut.SendToAsync(Encoding.UTF8.GetBytes($"{{\"port\":{i},\"fingerprint\":\"{fp}\",\"appId\":\"FC\",\"machine\":\"!\"}}"), SocketFlags.None, r.RemoteEndPoint); flooded++;
    }
} catch (ObjectDisposedException) { return; } catch (SocketException) { } } });
var lost = new OrbitComputer { Machine = "ROG", Address = "", Fingerprint = fp, Token = pc.Token };
OrbitPeer? foundAgain = null; try { foundAgain = await me.ConnectLanAsync(lost, "FC", "FC app", default); } catch (OrbitException) { }
Check(foundAgain != null && flooded >= 100 && (await Say(foundAgain, "f")).Text == "f", $"100 false answers from one device with the real fingerprint: the real computer is still found ({flooded} sent)");
var listed = await me.FindAsync("FC", default);
Check(listed.Count(f => f.Address == "127.0.0.2") <= 8 && listed.Any(f => f.Port == fc.LanPort), "one address counts for at most 8 answers");
flood.Dispose(); floodOut.Dispose();

// 15b2. Nothing answers the network query at a typed address: the guessed port is said, with what to type
var guessedFail = await Fails(() => me.PairAsync("127.0.0.4", "FC", "FC app", "ABCDE-12345", default));
Check(guessedFail?.Message.Contains("didn't answer the network query") == true && guessedFail.Message.Contains("127.0.0.4:"), "no answer at a typed address: says a port was guessed and what to type: " + guessedFail?.Message);

// 15b3. The guessed port is the app, but the code is wrong: the code is what's said
{
    var noFind = new OrbitClient(new OrbitAppInfo("Test", "Test caller", "1.0") { Machine = "OBS" }, obs, TimeSpan.FromSeconds(8),
        new OrbitLanOptions { Listen = IPAddress.Loopback, DiscoveryPort = basePort + 60, FirstPort = fc.LanPort, PortCount = 1 });
    (code, _) = fc.OpenPairing(); string bad = (code[0] == '2' ? "3" : "2") + code[1..];
    var wrongAtGuess = await Fails(() => noFind.PairAsync("127.0.0.1", "FC", "FC app", bad, default));
    Check(wrongAtGuess?.Message.StartsWith("Wrong pairing code.") == true && wrongAtGuess.Message.Contains("was guessed"), "no lookup answer, guessed port is the app, wrong code: the code first, then that the port was guessed: " + wrongAtGuess?.Message);
    noFind.Dispose();
}

// 15b4. A forged answer from the typed address, with a dead port, arrives first: pairing still reaches the app
{
    var fIn = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    fIn.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true); fIn.Bind(new IPEndPoint(IPAddress.Loopback, basePort));
    fIn.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership, new MulticastOption(IPAddress.Parse("239.255.47.61"), IPAddress.Loopback));
    var fOut = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp); fOut.Bind(new IPEndPoint(IPAddress.Loopback, 0));
    _ = Task.Run(async () => { var buf = new byte[2000]; while (true) { try {
        var r = await fIn.ReceiveFromAsync(buf, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0));
        await fOut.SendToAsync(Encoding.UTF8.GetBytes("{\"port\":1,\"fingerprint\":\"x\",\"appId\":\"FC\",\"machine\":\"ROG\"}"), SocketFlags.None, r.RemoteEndPoint);
    } catch (ObjectDisposedException) { return; } catch (SocketException) { } } });
    using var third2 = Client(new OrbitRegistry(Path.Combine(root, "fourth")), machine: "FOURTH");
    (code, _) = fc.OpenPairing();
    OrbitComputer? paired2 = null; string? why = null;
    try { paired2 = await third2.PairAsync("127.0.0.1", "FC", "FC app", code, default); } catch (OrbitException ex) { why = ex.Message; }
    Check(paired2?.Ports["FC"] == fc.LanPort, "a forged answer with a dead port from the typed address: pairing still reaches the app " + why);
    fIn.Dispose(); fOut.Dispose();
}

// 15c. A query sent to the computer's address (not the group) reaches only one of the apps' sockets on the
// shared port; whichever gets it answers for the app asked about.
using (var ask = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp)) {
    ask.Bind(new IPEndPoint(IPAddress.Loopback, 0));
    int answered = 0, asked = 0;
    foreach (var app in new[] { "FC", "VL" }) {
        for (int i = 0; i < 10; i++) {
            asked++;
            await ask.SendToAsync(Encoding.UTF8.GetBytes($"{{\"orbit\":1,\"appId\":\"{app}\"}}"), SocketFlags.None, new IPEndPoint(IPAddress.Loopback, basePort));
            var buf = new byte[4096];
            using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            try {
                while (true) {
                    var r = await ask.ReceiveFromAsync(buf, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), wait.Token);
                    var f = System.Text.Json.JsonSerializer.Deserialize<OrbitFound>(buf.AsSpan(0, r.ReceivedBytes), OrbitProtocol.Json);
                    if (f?.AppId == app) { answered++; break; }
                }
            } catch (OperationCanceledException) { }
            await Task.Delay(50);
        }
    }
    Check(answered == asked, $"a query to the computer's own address is answered for each app there ({answered}/{asked})");
}

// 15c2. A query to the group reaches every app, and each answers only for itself (no N x N replies)
using (var grp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp)) {
    grp.Bind(new IPEndPoint(IPAddress.Loopback, 0));
    grp.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, IPAddress.Loopback.GetAddressBytes());
    grp.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastLoopback, true);
    await grp.SendToAsync(Encoding.UTF8.GetBytes("{\"orbit\":1,\"appId\":\"VL\"}"), SocketFlags.None, new IPEndPoint(OrbitLanOptions.Group, basePort));
    int vlAnswers = 0; var gb = new byte[4096];
    using var gw = new CancellationTokenSource(TimeSpan.FromSeconds(1));
    try { while (true) { var r = await grp.ReceiveFromAsync(gb, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), gw.Token); if (System.Text.Json.JsonSerializer.Deserialize<OrbitFound>(gb.AsSpan(0, r.ReceivedBytes), OrbitProtocol.Json)?.AppId == "VL") { vlAnswers++; } } }
    catch (OperationCanceledException) { }
    Check(vlAnswers == 1, $"a group query for one app gets one answer, not one from every app ({vlAnswers})");
}

// 15c3. An app with only the network side on is listed and answered for by the others
var lanOnly = Server("LO", rog, "ROG"); lanOnly.StartLan();
Check(rog.Read().Apps.TryGetValue("LO", out var loE) && loE.LanPort == lanOnly.LanPort && loE.Port == 0, "network side on, same-PC side off: the app is in orbit.json with its network port");
await Task.Delay(1200);
using (var ask2 = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp)) {
    ask2.Bind(new IPEndPoint(IPAddress.Loopback, 0)); int hits = 0;
    for (int i = 0; i < 10; i++) {
        await ask2.SendToAsync(Encoding.UTF8.GetBytes("{\"orbit\":1,\"appId\":\"LO\"}"), SocketFlags.None, new IPEndPoint(IPAddress.Loopback, basePort));
        var b2 = new byte[4096]; using var w2 = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        try { var r = await ask2.ReceiveFromAsync(b2, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), w2.Token); if (System.Text.Json.JsonSerializer.Deserialize<OrbitFound>(b2.AsSpan(0, r.ReceivedBytes), OrbitProtocol.Json)?.Port == lanOnly.LanPort) { hits++; } } catch (OperationCanceledException) { }
        await Task.Delay(50);
    }
    Check(hits == 10, $"queries to the computer's address for a network-only app are answered ({hits}/10)");
}
await lanOnly.DisposeAsync();
Check(rog.Read().Apps["LO"].LanPort == 0, "closing it sets its network port back to 0");

// 15d. Many apps on one computer are all listed (the per-address limit counts per app)
var many = Enumerable.Range(0, 9).Select(i => Server("M" + i, rog, "ROG")).ToList();
foreach (var m in many) { m.Start(); m.StartLan(); }
var all = await me.FindAsync(null, default);
Check(Enumerable.Range(0, 9).All(i => all.Any(f => f.AppId == "M" + i)) && all.Any(f => f.AppId == "FC") && all.Any(f => f.AppId == "VL"), $"11 apps on one computer are all found ({all.Count} answers)");
foreach (var m in many) { await m.DisposeAsync(); }

// 15e. The network port stays in orbit.json: LAN started before the same-PC side; an older library wiping it
var z = Server("Z", rog, "ROG"); z.StartLan(); z.Start();
Check(rog.Read().Apps["Z"].LanPort == z.LanPort && z.LanPort > 0, "LAN started first, then the same-PC side: the network port is still recorded");
rog.Update(d => d.Apps["Z"].LanPort = 0);     // what an app with an older Orbit library does when it rewrites the file
await Task.Delay(1200);                        // past the responder's 1 s copy of the file
await me.FindAsync("Z", default); await Task.Delay(500);
Check(rog.Read().Apps["Z"].LanPort == z.LanPort, "a wiped network port is put back by the app itself");
await z.DisposeAsync();
File.WriteAllText(Path.Combine(root, "ext.json"), "");
var ext = new OrbitRegistry(Path.Combine(root, "ext"));
Directory.CreateDirectory(ext.Directory);
File.WriteAllText(ext.FilePath, "{\"version\":1,\"token\":\"t\",\"later\":5,\"apps\":{\"A\":{\"name\":\"A\",\"port\":1,\"future\":\"x\"}}}");
ext.Update(d => d.Apps["B"] = new OrbitAppEntry { Name = "B" });
string extText = File.ReadAllText(ext.FilePath);
Check(extText.Contains("\"later\"") && extText.Contains("\"future\""), "fields from a newer library survive a rewrite");

// 15f. A flood from many addresses can't push out answers from the paired computer's own address
var floods = new List<Socket>();
var floodIn = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
floodIn.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true); floodIn.Bind(new IPEndPoint(IPAddress.Loopback, basePort));
floodIn.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership, new MulticastOption(IPAddress.Parse("239.255.47.61"), IPAddress.Loopback));
for (int i = 2; i <= 181; i++) { var so = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp); so.Bind(new IPEndPoint(IPAddress.Parse("127.0.1." + (i % 250 + 2)), 0)); floods.Add(so); }
var forged = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp); forged.Bind(new IPEndPoint(IPAddress.Loopback, 0));     // sends as the paired address itself
int manySent = 0;
_ = Task.Run(async () => { var buf = new byte[2000]; while (true) { try {
    var r = await floodIn.ReceiveFromAsync(buf, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0));
    for (int k = 1; k <= 70; k++) { await forged.SendToAsync(Encoding.UTF8.GetBytes($"{{\"port\":{k},\"fingerprint\":\"{fp}\",\"appId\":\"FC\",\"machine\":\"ROG\"}}"), SocketFlags.None, r.RemoteEndPoint); }
    foreach (var so in floods) { for (int k = 1; k <= 2; k++) {
        await so.SendToAsync(Encoding.UTF8.GetBytes($"{{\"port\":{k},\"fingerprint\":\"{fp}\",\"appId\":\"FC\",\"machine\":\"!\"}}"), SocketFlags.None, r.RemoteEndPoint); manySent++;
    } }
} catch (ObjectDisposedException) { return; } catch (SocketException) { } } });
var wrongPort = new OrbitComputer { Machine = "ROG", Address = "127.0.0.1", Fingerprint = fp, Token = pc.Token, Ports = { ["FC"] = 1 } };
await fc.StopLanAsync();     // the flood fills the list before the real computer answers
{
    var fm = typeof(OrbitClient).Assembly.GetType("ArtTrail.Orbit.OrbitFinder")!.GetMethod("FindAsync")!;
    var t0 = (Task<List<OrbitFound>>)fm.Invoke(null, new object?[] { "FC", "127.0.0.1", TimeSpan.FromSeconds(1.5), Opt(), fp, CancellationToken.None })!;
    await Task.Delay(150); fc.StartLan(); int rp = fc.LanPort;
    var l0 = await t0; int idx = l0.FindIndex(f => f.Port == rp && f.Address == "127.0.0.1");
    Check(idx >= 0 && l0.Count > 256, $"the list is full of false answers ({l0.Count}), and the paired address's own answer is still kept");
    await fc.StopLanAsync();
}
var search2 = me.ConnectLanAsync(wrongPort, "FC", "FC app", default); await Task.Delay(150); fc.StartLan(); at = $"127.0.0.1:{fc.LanPort}";
OrbitPeer? got = null; try { got = await search2; } catch (OrbitException) { }
Check(got != null && manySent > 256 && (await Say(got, "m")).Text == "m", $"{manySent} false answers from 180 addresses: the paired address's answer still gets a place");
floodIn.Dispose(); forged.Dispose(); foreach (var so in floods) { so.Dispose(); }

// 16. A damaged pairings file is said, not taken for "not paired"
string lanFile = Path.Combine(rog.Directory, "orbit-lan.json"), mine = Path.Combine(obs.Directory, "orbit-lan.json");
File.WriteAllText(mine, "");
string? said = null; try { _ = me.Lan.Computers; } catch (IOException ex) { said = ex.Message; }
Check(said?.Contains("damaged") == true && File.Exists(mine), "calling side: " + said);
(code, _) = fc.OpenPairing(); pc = await me.PairAsync(at, "FC", "FC app", code, default);
Check(me.Lan.Computers.Count == 1 && Directory.GetFiles(obs.Directory, "orbit-lan.json.*.bad").Length == 1, "pairing again mends it, and the damaged file is kept");
await fc.StopLanAsync(); File.WriteAllText(lanFile, "{\"certificate\":\"abc"); linesBefore = logs.Count; fc.StartLan();
Check(fc.IsLanRunning && logs.Skip(linesBefore).Any(l => l.Contains("was damaged")) && Directory.GetFiles(rog.Directory, "orbit-lan.json.*.bad").Length == 1, "answering side: starts afresh, and the log says so");

await fc.DisposeAsync(); await second.DisposeAsync();
Check(!fc.IsRunning && !fc.IsLanRunning, "closing the server stops both sides");
Console.WriteLine(fails == 0 ? "ALL PASS" : $"{fails} FAILED");
return fails == 0 ? 0 : 1;

static byte[] Key(string clean, string fp) => Rfc2898DeriveBytes.Pbkdf2(Encoding.ASCII.GetBytes(clean), Encoding.ASCII.GetBytes("orbit-pair-v1|" + fp), 200000, HashAlgorithmName.SHA256, 32);
static string Proof(byte[] key, params string[] parts) {
    var all = new List<byte>();
    foreach (var p in parts) { var b = Encoding.UTF8.GetBytes(p); all.AddRange(new[] { (byte)(b.Length >> 24), (byte)(b.Length >> 16), (byte)(b.Length >> 8), (byte)b.Length }); all.AddRange(b); }
    return Convert.ToHexString(HMACSHA256.HashData(key, all.ToArray()));
}
static string PairBody(string machine, string nonce, string proof) {
    string j = new JsonObject { ["machine"] = machine, ["nonce"] = nonce, ["previous"] = "", ["proof"] = proof }.ToJsonString();
    return $"POST /orbit/v1/pair HTTP/1.1\r\nContent-Length: {Encoding.UTF8.GetByteCount(j)}\r\n\r\n{j}";
}
// One request as raw bytes over TLS; returns the reply's body.
static async Task<string> Raw(int port, string request, string from = "127.0.0.1") {
    using var t = new TcpClient(new IPEndPoint(IPAddress.Parse(from), 0)); await t.ConnectAsync(IPAddress.Loopback, port);
    using var tls = new SslStream(t.GetStream(), false, (_, _, _, _) => true); await tls.AuthenticateAsClientAsync("x");
    await tls.WriteAsync(Encoding.UTF8.GetBytes(request)); string all = await new StreamReader(tls).ReadToEndAsync();
    return all[(all.IndexOf("\r\n\r\n") + 4)..];
}
static X509Certificate2 NewCert() {
    using var k = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    using var c = new CertificateRequest("CN=x", k, HashAlgorithmName.SHA256).CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddDays(9));
    return new X509Certificate2(c.Export(X509ContentType.Pkcs12));
}
public class Echo { public string Text { get; set; } = ""; public string Machine { get; set; } = ""; }
