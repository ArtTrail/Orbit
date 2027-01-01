using System.Collections.Generic;

namespace ArtTrail.Orbit.Contracts {

    /// <summary>
    /// VariLab's batch capabilities (ArtTrail/VariLab#155, used by TransitLab's Field Scan "Send to VariLab",
    /// ArtTrail/TransitLab#105). Shared here so both sides use the same names and fields.
    ///
    /// The stars load as a batch that the VariLab user checks and starts: nothing is processed by the call.
    /// If VariLab already has work open (a batch list, comp stars or results, or a different frames folder chosen in this session), it asks its user first, so
    /// <see cref="LoadStars"/> may answer "Waiting"; the caller then asks <see cref="LoadStatus"/> until the
    /// answer is final, and may withdraw the stars with <see cref="CancelLoad"/> while VariLab is still asking.
    /// </summary>
    public static class VariLabBatch {
        public const string AppId = "VariLab";
        public const string AppName = "VariLab";

        /// <summary>Load stars as a batch: <see cref="LoadStarsArgs"/> -> <see cref="LoadStarsResult"/>.</summary>
        public const string LoadStars = "batch.loadStars";
        /// <summary>Where a load stands: <see cref="LoadIdArgs"/> -> <see cref="LoadStatusResult"/>.</summary>
        public const string LoadStatus = "batch.loadStatus";
        /// <summary>Withdraw a load VariLab is still asking about: <see cref="LoadIdArgs"/> -> <see cref="LoadStatusResult"/>.
        /// A load that has already been answered is not changed.</summary>
        public const string CancelLoad = "batch.cancelLoad";
        public const int Version1 = 1;

        /// <summary>Values of <see cref="LoadStarsResult.State"/> and <see cref="LoadStatusResult.State"/>.</summary>
        public static class States {
            /// <summary>The stars are VariLab's batch list, ready for its user to check and start.</summary>
            public const string Loaded = "Loaded";
            /// <summary>VariLab is asking its user whether to replace the work it has open.</summary>
            public const string Waiting = "Waiting";
            /// <summary>VariLab's user chose to keep their own work; nothing was changed.</summary>
            public const string Declined = "Declined";
            /// <summary>The caller withdrew the stars before VariLab's user answered.</summary>
            public const string Withdrawn = "Withdrawn";
            /// <summary>Nobody answered in time (10 minutes), or VariLab became busy or closed while asking.</summary>
            public const string Expired = "Expired";
            /// <summary>Loading did not finish (VariLab's user has been told to check its batch list).</summary>
            public const string Failed = "Failed";
            /// <summary>No such load (VariLab was restarted, or the id is wrong).</summary>
            public const string Unknown = "Unknown";
        }
    }

    public sealed class LoadStarsArgs {
        /// <summary>What sent the stars, shown to VariLab's user, e.g. "TransitLab Field Scan".</summary>
        public string Source { get; set; } = "";
        /// <summary>The night's own target in the sending app, e.g. "TOI-1234".</summary>
        public string Target { get; set; } = "";
        /// <summary>The calibrated, plate-solved frames, as VariLab's computer sees them.</summary>
        public string FramesFolder { get; set; } = "";
        /// <summary>Other paths to the same frames (for example a shared-folder path for a VariLab on another
        /// computer), tried in order when <see cref="FramesFolder"/> can't be reached.</summary>
        public List<string> OtherFramesFolders { get; set; } = new();
        /// <summary>AAVSO filter code of the frames, e.g. "V". Used when VariLab offers it.</summary>
        public string Filter { get; set; } = "";
        /// <summary>The night, yyyy-MM-dd (local date of the evening), shown to the user.</summary>
        public string ObservationDate { get; set; } = "";
        public List<SentStar> Stars { get; set; } = new();
    }

    /// <summary>One star of a load.</summary>
    public sealed class SentStar {
        /// <summary>VSX name, else "Gaia DR3 &lt;source id&gt;". Also the batch target's name.</summary>
        public string Name { get; set; } = "";
        /// <summary>ICRS degrees. A star without a position is not loaded.</summary>
        public double? Ra { get; set; }
        public double? Dec { get; set; }
        /// <summary>Decimal year the position is for; null = 2000.0 (a catalog position).</summary>
        public double? Epoch { get; set; }
        public string? GaiaId { get; set; }
        public double? GaiaG { get; set; }
        public double? BpRp { get; set; }
        public string? Tic { get; set; }
        /// <summary>What the sending app found, one line for the user, e.g. "dip 0.012 mag at 03:41 UT".</summary>
        public string? Findings { get; set; }
        /// <summary>Pixel position on the sending app's reference frame (FITS, 1-based), for information.</summary>
        public double? X { get; set; }
        public double? Y { get; set; }
    }

    public sealed class LoadStarsResult {
        /// <summary>For <see cref="VariLabBatch.LoadStatus"/> and <see cref="VariLabBatch.CancelLoad"/>.</summary>
        public string LoadId { get; set; } = "";
        /// <summary>One of <see cref="VariLabBatch.States"/>: Loaded or Waiting.</summary>
        public string State { get; set; } = "";
        /// <summary>Stars that will be (or were) loaded.</summary>
        public int Accepted { get; set; }
        public List<RejectedStar> Rejected { get; set; } = new();
        /// <summary>The frames folder used, as VariLab's computer sees it.</summary>
        public string FramesFolder { get; set; } = "";
        /// <summary>A sentence or two for the sending app's user.</summary>
        public string Message { get; set; } = "";
    }

    public sealed class RejectedStar {
        public string Name { get; set; } = "";
        /// <summary>Why, for the user, e.g. "no position" or "outside the frames".</summary>
        public string Reason { get; set; } = "";
    }

    public sealed class LoadIdArgs {
        public string LoadId { get; set; } = "";
    }

    public sealed class LoadStatusResult {
        public string LoadId { get; set; } = "";
        /// <summary>One of <see cref="VariLabBatch.States"/>.</summary>
        public string State { get; set; } = "";
        public string Message { get; set; } = "";
    }
}
