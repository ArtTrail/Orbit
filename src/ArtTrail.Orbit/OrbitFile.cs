using System;
using System.IO;
using System.Text.Json;
using System.Threading;

namespace ArtTrail.Orbit {

    /// <summary>The file is there, but its contents are damaged.</summary>
    public sealed class OrbitDamagedFileException : IOException {
        public OrbitDamagedFileException(string path, Exception inner) : base($"The Orbit pairings of this computer can't be read, because their file is damaged ({path}). Pair the computers again.", inner) { }
    }

    /// <summary>A JSON file in the Orbit folder that several apps read and change.</summary>
    internal sealed class OrbitFile<T> where T : class, new() {

        private const string LockName = "orbit.lock";
        private string Directory { get; }
        private string FilePath { get; }

        private readonly bool keepDamaged;

        /// <param name="keepDamaged">Never start afresh over a damaged file by itself: reading and changing it throw
        /// <see cref="OrbitDamagedFileException"/> until <see cref="SetAsideIfDamaged"/>.</param>
        public OrbitFile(string directory, string name, bool keepDamaged = false) {
            Directory = directory; FilePath = Path.Combine(directory, name); this.keepDamaged = keepDamaged;
        }

        /// <summary>
        /// Current contents, for looking up an app. A missing file reads as empty (nothing running). A file that
        /// is briefly held (a virus scanner, another app's write) is retried for up to a second before it too
        /// reads as empty; a reader only ever loses a lookup, never anyone's entry.
        /// </summary>
        public T Read() {
            var until = DateTime.UtcNow.AddSeconds(1);
            while (true) {
                try {
                    return ReadStrict() ?? new T();
                } catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) {
                    if (DateTime.UtcNow >= until) { return new T(); }
                    Thread.Sleep(20);
                } catch (JsonException) {
                    return new T();
                }
            }
        }

        /// <summary>Like <see cref="Read"/>, but a file that is there and can't be opened (or, with keepDamaged, is damaged) throws.</summary>
        public T ReadOrThrow() {
            var until = DateTime.UtcNow.AddSeconds(1);
            while (true) {
                try { return ReadStrict() ?? new T(); }
                catch (JsonException ex) { if (keepDamaged) { throw new OrbitDamagedFileException(FilePath, ex); } return new T(); }
                catch (UnauthorizedAccessException ex) when (DateTime.UtcNow >= until) { throw new IOException(ex.Message, ex); }
                catch (Exception ex) when ((ex is IOException || ex is UnauthorizedAccessException) && DateTime.UtcNow < until) { Thread.Sleep(20); }
            }
        }

        /// <summary>The file as it is: null if missing; throws on I/O errors and on unreadable JSON.</summary>
        private T? ReadStrict() {
            if (!File.Exists(FilePath)) { return null; }
            using var fs = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return JsonSerializer.Deserialize<T>(fs, OrbitProtocol.Json);
        }

        /// <summary>
        /// Change the file under a lock (so two apps starting together don't lose each other's entries) and
        /// replace it in one step. Creates the folder.
        ///
        /// Under the lock the file is read strictly: if it is held by something else it is retried, and if it
        /// still can't be read the update fails rather than writing over the other apps' entries.
        /// Only a file whose JSON is damaged is set aside (as orbit.json.bad) and started afresh, since no app
        /// can use it anyway.
        /// </summary>
        public T Update(Action<T> change) {
            CreatePrivateDirectory(Directory);
            using var lck = AcquireLock();
            var data = ReadForUpdate();
            change(data);
            string tmp = FilePath + "." + Environment.ProcessId + ".tmp";
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None)) {
                JsonSerializer.Serialize(fs, data, new JsonSerializerOptions(OrbitProtocol.Json) { WriteIndented = true });
                fs.Flush(flushToDisk: true);     // or a power cut just after the move could leave an empty file
            }
            MakePrivate(tmp);
            File.Move(tmp, FilePath, overwrite: true);
            return data;
        }

        /// <summary>Moves the file aside if it is damaged; returns its new path, or null if there was nothing to do.</summary>
        public string? SetAsideIfDamaged() {
            if (!File.Exists(FilePath)) { return null; }
            using var lck = AcquireLock();
            try { ReadForUpdate(); return null; } catch (OrbitDamagedFileException) { }
            string bad = $"{FilePath}.{DateTime.Now:yyyyMMdd_HHmmss}.bad";
            File.Move(FilePath, bad, overwrite: true);
            return bad;
        }

        private T ReadForUpdate() {
            var until = DateTime.UtcNow.AddSeconds(10);
            while (true) {
                try {
                    return ReadStrict() ?? new T();
                } catch (Exception ex) when ((ex is IOException || ex is UnauthorizedAccessException) && DateTime.UtcNow < until) {
                    Thread.Sleep(20);
                } catch (JsonException ex) {
                    if (keepDamaged) { throw new OrbitDamagedFileException(FilePath, ex); }
                    try { File.Move(FilePath, FilePath + ".bad", overwrite: true); } catch (Exception) { }
                    return new T();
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
}
