using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;

namespace ArtTrail.Orbit {

    /// <summary>
    /// The shared Orbit file, <c>orbit.json</c>, in the user's application-data folder
    /// (Windows: %AppData%\Orbit; macOS/Linux: the .NET ApplicationData folder, ~/.config/Orbit).
    /// It lists the apps that are running with Orbit switched on (their port and process id) and holds the
    /// same-PC token every request must carry. Only the user's own account can read it (Windows: the
    /// profile's own permissions; macOS/Linux: folder 0700, file 0600).
    ///
    /// The environment variable ORBIT_DIR moves the folder (tests use it so they never touch the real file).
    /// </summary>
    public sealed class OrbitRegistry {

        public const string FileName = "orbit.json";
        private readonly OrbitFile<OrbitRegistryData> file;

        public static string DefaultDirectory {
            get {
                var env = Environment.GetEnvironmentVariable("ORBIT_DIR");
                if (!string.IsNullOrWhiteSpace(env)) { return env; }
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Orbit");
            }
        }

        public string Directory { get; }
        public string FilePath => Path.Combine(Directory, FileName);

        public OrbitRegistry(string? directory = null) {
            Directory = string.IsNullOrWhiteSpace(directory) ? DefaultDirectory : directory!;
            file = new OrbitFile<OrbitRegistryData>(Directory, FileName);
        }

        /// <summary>Current contents, for looking up an app. A missing or unreadable file reads as empty.</summary>
        public OrbitRegistryData Read() => file.Read();

        /// <summary>Change the file under a lock and replace it in one step (see <see cref="OrbitFile{T}"/>). Creates the
        /// token if there is none yet.</summary>
        public OrbitRegistryData Update(Action<OrbitRegistryData> change) => file.Update(d => {
            if (string.IsNullOrEmpty(d.Token)) { d.Token = NewToken(); }
            change(d);
            d.Version = 1;
        });

        /// <summary>The same-PC token, created if missing.</summary>
        public string GetOrCreateToken() {
            var t = Read().Token;
            return string.IsNullOrEmpty(t) ? Update(_ => { }).Token! : t!;
        }

        /// <summary>
        /// The entry for <paramref name="appId"/> if its process is still alive; null otherwise
        /// (an app that crashed leaves its entry behind).
        /// </summary>
        public OrbitAppEntry? FindRunning(string appId) {
            var data = Read();
            if (!data.Apps.TryGetValue(appId, out var e) || e.Port <= 0) { return null; }
            return IsAlive(e.Pid, e.ProcessStartUtc) ? e : null;
        }

        /// <summary>The entry as listed, alive or not (for its exe path when starting the app).</summary>
        public OrbitAppEntry? FindListed(string appId)
            => Read().Apps.TryGetValue(appId, out var e) ? e : null;

        /// <summary>
        /// True if process <paramref name="pid"/> is running and, when <paramref name="startedUtc"/> is known, it
        /// is the same process that wrote the entry (Windows reuses process ids, so a crashed app's id can later
        /// belong to an unrelated program).
        /// </summary>
        internal static bool IsAlive(int pid, DateTime? startedUtc = null) {
            if (pid <= 0) { return false; }
            try {
                using var p = Process.GetProcessById(pid);
                if (p.HasExited) { return false; }
                if (startedUtc == null) { return true; }
                try {
                    return Math.Abs((p.StartTime.ToUniversalTime() - startedUtc.Value).TotalSeconds) < 2;
                } catch (Exception ex) when (ex is System.ComponentModel.Win32Exception || ex is InvalidOperationException || ex is NotSupportedException) {
                    return true;    // can't read its start time; trust the id
                }
            } catch (ArgumentException) {
                return false;   // no such process
            } catch (InvalidOperationException) {
                return false;
            } catch (System.ComponentModel.Win32Exception) {
                return true;    // exists but we may not inspect it
            }
        }

        /// <summary>This process's start time (UTC), recorded in its entry; null if it can't be read.</summary>
        internal static DateTime? CurrentProcessStartUtc() {
            try { using var p = Process.GetCurrentProcess(); return p.StartTime.ToUniversalTime(); }
            catch (Exception) { return null; }
        }

        private static string NewToken() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    }

    public sealed class OrbitRegistryData {
        public int Version { get; set; } = 1;
        public string? Token { get; set; }
        public Dictionary<string, OrbitAppEntry> Apps { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>Fields written by a newer Orbit library, kept as they are when this one rewrites the file.</summary>
        [System.Text.Json.Serialization.JsonExtensionData] public Dictionary<string, JsonElement>? Other { get; set; }
    }

    public sealed class OrbitAppEntry {
        public string Name { get; set; } = "";
        public string Version { get; set; } = "";
        /// <summary>Same-PC port on 127.0.0.1; 0 when the app is not running.</summary>
        public int Port { get; set; }
        public int Pid { get; set; }
        /// <summary>When that process started (UTC), so a reused process id is not taken for the app.</summary>
        public DateTime? ProcessStartUtc { get; set; }
        /// <summary>The app's executable, kept after it closes so a caller on the same PC can start it.</summary>
        public string? Exe { get; set; }
        public DateTime UpdatedUtc { get; set; }
        /// <summary>Network (LAN) port while the app answers other computers; 0 otherwise. Lets each app's responder
        /// answer network queries for the other apps on this computer too (Windows hands a query sent to one address
        /// to only one of the sockets sharing the discovery port).</summary>
        public int LanPort { get; set; }
        /// <summary>Fields written by a newer Orbit library, kept as they are when this one rewrites the file.</summary>
        [System.Text.Json.Serialization.JsonExtensionData] public Dictionary<string, JsonElement>? Other { get; set; }
    }
}
