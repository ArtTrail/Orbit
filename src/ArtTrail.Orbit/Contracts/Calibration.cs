using System;
using System.Collections.Generic;

namespace ArtTrail.Orbit.Contracts {

    /// <summary>
    /// FITS Calibrator's watch-session capabilities (ArtTrail/FITS-Calibrator#35, used by the NINA plugin
    /// LiveCalibration, ArtTrail/NINA-Plugins#7). Shared here so both sides use the same names and fields.
    /// </summary>
    public static class Calibration {
        public const string AppId = "FITSCalibrator";
        public const string AppName = "FITS Calibrator";

        /// <summary>
        /// Open a watch session: <see cref="StartWatchArgs"/> -> <see cref="StartWatchResult"/>. Safe to repeat: if a
        /// session with the same watch and output folders is open, its id is returned instead of opening another.
        /// The handler checks its cancellation token before opening the session (the caller may have stopped waiting).
        /// </summary>
        public const string StartWatch = "calibration.startWatch";
        /// <summary>End a session: <see cref="EndSessionArgs"/> -> <see cref="EndSessionResult"/>. Returns at once.</summary>
        public const string EndSession = "calibration.endSession";
        /// <summary>Open sessions: no arguments -> <see cref="StatusResult"/>.</summary>
        public const string Status = "calibration.status";
        public const int Version1 = 1;
    }

    public sealed class StartWatchArgs {
        /// <summary>Shown in FITS Calibrator and its log, e.g. the NINA target name.</summary>
        public string Name { get; set; } = "";
        /// <summary>Folder to watch, as FITS Calibrator's PC sees it. Subfolders are watched too.</summary>
        public string WatchFolder { get; set; } = "";
        /// <summary>Where calibrated frames go, as FITS Calibrator's PC sees it. Blank = FITS Calibrator's own live
        /// output folder setting, in a subfolder named after <see cref="Name"/>; the reply says which folder.</summary>
        public string OutputFolder { get; set; } = "";
        /// <summary>Watch subfolders (NINA puts frames in date and filter folders). Always true from LiveCalibration.</summary>
        public bool IncludeSubfolders { get; set; } = true;
        /// <summary>
        /// Calibrate only frames that appear after the session starts. FITS Calibrator lists the files already under
        /// the watch folder when the session opens and ignores them (a list, not file dates, so clock differences
        /// between PCs and copied-in files don't matter). Earlier nights' dated folders under a target's folder are
        /// therefore never recalibrated. Only true is supported in v1: a server refuses false (bad_args).
        /// </summary>
        public bool NewFramesOnly { get; set; } = true;
    }

    public sealed class StartWatchResult {
        public string SessionId { get; set; } = "";
        /// <summary>One line on what will be done, e.g. "Calibrating with Current masters (scaled darks, flat library); RICE_1 output".</summary>
        public string Summary { get; set; } = "";
        /// <summary>With NewFramesOnly: how many frames were already under the watch folder and are ignored.</summary>
        public int? ExistingIgnored { get; set; }
        /// <summary>The output folder used, as FITS Calibrator's PC sees it (filled in when the request left it blank).</summary>
        public string? OutputFolder { get; set; }
    }

    public sealed class EndSessionArgs {
        public string SessionId { get; set; } = "";
    }

    public sealed class EndSessionResult {
        /// <summary>False if no such session was open (already ended, e.g. by the idle-time safety net).</summary>
        public bool WasOpen { get; set; }
        public string Message { get; set; } = "";
    }

    public sealed class StatusResult {
        public List<SessionStatus> Sessions { get; set; } = new();
    }

    public sealed class SessionStatus {
        public string SessionId { get; set; } = "";
        public string Name { get; set; } = "";
        public string WatchFolder { get; set; } = "";
        public string OutputFolder { get; set; } = "";
        public DateTime StartedUtc { get; set; }
        public int Calibrated { get; set; }
        public int Solved { get; set; }
        public int Failed { get; set; }
        public int Queued { get; set; }
        /// <summary>"Watching", "Finishing" (end requested, queue draining), "Stopped" (header mismatch).</summary>
        public string State { get; set; } = "";
    }
}
