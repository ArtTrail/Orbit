using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ArtTrail.Orbit {

    internal sealed class HttpLiteRequest {
        public string Method { get; init; } = "";
        public string Path { get; init; } = "";
        public Dictionary<string, string> Headers { get; } = new(StringComparer.OrdinalIgnoreCase);
        public string Body { get; set; } = "";
        public string? Header(string name) => Headers.TryGetValue(name, out var v) ? v : null;
    }

    internal sealed class HttpLiteException : Exception {
        public int Status { get; }
        public HttpLiteException(int status, string message) : base(message) { Status = status; }
    }

    /// <summary>
    /// Just enough HTTP/1.1 for Orbit (RFC 9112): one request per connection, a request line, header lines
    /// ending in CR LF, an empty line, then a body of exactly Content-Length bytes (no chunked bodies; .NET's
    /// HttpClient sends Content-Length for the string bodies Orbit uses). Every response closes the connection.
    /// </summary>
    internal static class HttpLite {

        public static async Task<HttpLiteRequest?> ReadRequestAsync(Stream s, int maxHeader, int maxBody, CancellationToken ct) {
            var head = new MemoryStream();
            var one = new byte[1];
            // Read byte by byte up to the blank line; headers are small and this never reads into the body.
            int matched = 0;
            while (true) {
                int n = await s.ReadAsync(one.AsMemory(0, 1), ct).ConfigureAwait(false);
                if (n == 0) { return head.Length == 0 ? null : throw new HttpLiteException(400, "The request ended early."); }
                head.WriteByte(one[0]);
                if (head.Length > maxHeader) { throw new HttpLiteException(431, "The request headers are too large."); }
                // look for CR LF CR LF
                matched = (one[0], matched) switch {
                    ((byte)'\r', 0) or ((byte)'\r', 2) => matched + 1,
                    ((byte)'\n', 1) or ((byte)'\n', 3) => matched + 1,
                    ((byte)'\r', _) => 1,
                    _ => 0,
                };
                if (matched == 4) { break; }
            }

            var lines = Encoding.ASCII.GetString(head.ToArray()).Split("\r\n");
            var first = lines[0].Split(' ');
            if (first.Length != 3 || !first[2].StartsWith("HTTP/1.", StringComparison.Ordinal)) {
                throw new HttpLiteException(400, "Not an HTTP/1.x request.");
            }
            string path = first[1];
            int q = path.IndexOf('?');
            if (q >= 0) { path = path[..q]; }
            var req = new HttpLiteRequest { Method = first[0].ToUpperInvariant(), Path = path };
            for (int i = 1; i < lines.Length; i++) {
                if (lines[i].Length == 0) { continue; }
                int c = lines[i].IndexOf(':');
                if (c <= 0) { throw new HttpLiteException(400, "A header line could not be read."); }
                req.Headers[lines[i][..c].Trim()] = lines[i][(c + 1)..].Trim();
            }

            if (req.Header("Transfer-Encoding") is string te && !te.Equals("identity", StringComparison.OrdinalIgnoreCase)) {
                throw new HttpLiteException(411, "Orbit needs a Content-Length body.");
            }
            int len = 0;
            if (req.Header("Content-Length") is string cl) {
                if (!int.TryParse(cl, NumberStyles.None, CultureInfo.InvariantCulture, out len) || len < 0) {
                    throw new HttpLiteException(400, "Bad Content-Length.");
                }
                if (len > maxBody) { throw new HttpLiteException(413, "The request body is too large."); }
            }
            var body = new byte[len];
            int got = 0;
            while (got < len) {
                int n = await s.ReadAsync(body.AsMemory(got, len - got), ct).ConfigureAwait(false);
                if (n == 0) { throw new HttpLiteException(400, "The request body ended early."); }
                got += n;
            }
            req.Body = Encoding.UTF8.GetString(body);
            return req;
        }

        public static async Task WriteResponseAsync(Stream s, int status, string jsonBody, CancellationToken ct) {
            var body = Encoding.UTF8.GetBytes(jsonBody);
            string reason = status switch {
                200 => "OK", 400 => "Bad Request", 401 => "Unauthorized", 404 => "Not Found",
                411 => "Length Required", 413 => "Content Too Large", 431 => "Request Header Fields Too Large",
                _ => "Error",
            };
            var head = Encoding.ASCII.GetBytes(
                $"HTTP/1.1 {status} {reason}\r\n" +
                "Content-Type: application/json; charset=utf-8\r\n" +
                $"Content-Length: {body.Length}\r\n" +
                "Connection: close\r\n\r\n");
            await s.WriteAsync(head, ct).ConfigureAwait(false);
            await s.WriteAsync(body, ct).ConfigureAwait(false);
            await s.FlushAsync(ct).ConfigureAwait(false);
        }
    }
}
