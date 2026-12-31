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
        private const string LockName = "orbit.lock";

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
        }

        /// <summary>
        /// Current contents, for looking up an app. A missing file reads as empty (nothing running). A file that
        /// is briefly held (a virus scanner, another app's write) is retried for up to a second before it too
        /// reads as empty; a reader only ever loses a lookup, never anyone's entry.
        /// </summary>
        public OrbitRegistryData Read() {
            var until = DateTime.UtcNow.AddSeconds(1);
            while (true) {
                try {
                    return ReadStrict() ?? new OrbitRegistryData();
                } catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) {
                    if (DateTime.UtcNow >= until) { return new OrbitRegistryData(); }
                    Thread.Sleep(20);
                } catch (JsonException) {
                    return new OrbitRegistryData();
                }
            }
        }

        /// <summary>The file as it is: null if missing; throws on I/O errors and on unreadable JSON.</summary>
        private OrbitRegistryData? ReadStrict() {
            if (!File.Exists(FilePath)) { return null; }
            using var fs = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return JsonSerializer.Deserialize<OrbitRegistryData>(fs, OrbitProtocol.Json);
        }

        /// <summary>
        /// Change the file under a lock (so two apps starting together don't lose each other's entries) and
        /// replace it in one step. Creates the folder, and the token if there is none yet.
        ///
        /// Under the lock the file is read strictly: if it is held by something else it is retried, and if it
        /// still can't be read the update fails rather than writing over the other apps' entries and token.
        /// Only a file whose JSON is damaged is set aside (as orbit.json.bad) and started afresh, since no app
        /// can use it anyway.
        /// </summary>
        public OrbitRegistryData Update(Action<OrbitRegistryData> change) {
            CreatePrivateDirectory(Directory);
            using var lck = AcquireLock();
            var data = ReadForUpdate();
            if (string.IsNullOrEmpty(data.Token)) { data.Token = NewToken(); }
            change(data);
            data.Version = 1;
            string tmp = FilePath + "." + Environment.ProcessId + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(data, new JsonSerializerOptions(OrbitProtocol.Json) { WriteIndented = true }));
            MakePrivate(tmp);
            File.Move(tmp, FilePath, overwrite: true);
            return data;
        }

        private OrbitRegistryData ReadForUpdate() {
            var until = DateTime.UtcNow.AddSeconds(10);
            while (true) {
                try {
                    return ReadStrict() ?? new OrbitRegistryData();
                } catch (Exception ex) when ((ex is IOException || ex is UnauthorizedAccessException) && DateTime.UtcNow < until) {
                    Thread.Sleep(20);
                } catch (JsonException) {
                    try { File.Move(FilePath, FilePath + ".bad", overwrite: true); } catch (Exception) { }
                    return new OrbitRegistryData();
                }
            }
        }

        /// <summary>On macOS/Linux the folder is made owner-only (0700); on Windows %AppData% already is.</summary>
        private static void CreatePrivateDirectory(string dir) {
            if (OperatingSystem.IsWindows()) { System.IO.Directory.CreateDirectory(dir); return; }
            System.IO.Directory.CreateDirectory(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        /// <summary>On macOS/Linux the file is made owner-only (0600) before it replaces orbit.json.</summary>
        private static void MakePrivate(string file) {
            if (OperatingSystem.IsWindows()) { return; }
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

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

        /// <summary>
        /// Exclusive lock on orbit.lock. The file is kept (not deleted on close): a file that is being deleted
        /// is "delete pending" for a moment, and Windows then answers another opener with access denied rather
        /// than a sharing violation - found by the 20-way parallel update test. Access denied is also retried
        /// because a virus scanner can hold the file briefly.
        /// </summary>
        private FileStream AcquireLock() {
            string path = Path.Combine(Directory, LockName);
            var until = DateTime.UtcNow.AddSeconds(10);
            while (true) {
                try {
                    return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                } catch (Exception ex) when ((ex is IOException || ex is UnauthorizedAccessException) && DateTime.UtcNow < until) {
                    Thread.Sleep(20);
                }
            }
        }
    }

    public sealed class OrbitRegistryData {
        public int Version { get; set; } = 1;
        public string? Token { get; set; }
        public Dictionary<string, OrbitAppEntry> Apps { get; set; } = new(StringComparer.OrdinalIgnoreCase);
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
    }
}
