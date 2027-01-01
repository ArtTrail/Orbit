using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace ArtTrail.Orbit {

    /// <summary>
    /// Orbit wire protocol, version 1 (see PROTOCOL.md). Plain HTTP/1.1 with JSON bodies:
    ///   GET  /orbit/v1/hello         -> <see cref="OrbitHello"/>
    ///   GET  /orbit/v1/capabilities  -> <see cref="OrbitCapabilityList"/>
    ///   POST /orbit/v1/call          <see cref="OrbitRequest"/> -> <see cref="OrbitReply"/>
    /// Every request carries the header <see cref="TokenHeader"/>.
    /// </summary>
    public static class OrbitProtocol {
        public const int Version = 1;
        public const string HelloPath = "/orbit/v1/hello";
        public const string CapabilitiesPath = "/orbit/v1/capabilities";
        public const string CallPath = "/orbit/v1/call";
        /// <summary>LAN only: exchange a pairing code for a token; give a pairing up.</summary>
        public const string PairPath = "/orbit/v1/pair";
        public const string UnpairPath = "/orbit/v1/unpair";
        public const string TokenHeader = "X-Orbit-Token";

        /// <summary>camelCase JSON, as on the wire.</summary>
        public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };
    }

    /// <summary>Who an app is. Sent with every call so both sides can log it.</summary>
    public sealed record OrbitAppInfo(string AppId, string Name, string Version) {
        public string Machine { get; init; } = Environment.MachineName;
    }

    public sealed class OrbitHello {
        public int Protocol { get; set; } = OrbitProtocol.Version;
        public string AppId { get; set; } = "";
        public string Name { get; set; } = "";
        public string Version { get; set; } = "";
        public string Machine { get; set; } = "";
    }

    public sealed class OrbitCapability {
        public string Name { get; set; } = "";
        public int Version { get; set; } = 1;
        public string Description { get; set; } = "";
    }

    public sealed class OrbitCapabilityList {
        public List<OrbitCapability> Capabilities { get; set; } = new();
    }

    public sealed class OrbitRequest {
        public string Capability { get; set; } = "";
        public int Version { get; set; } = 1;
        public OrbitAppInfo? Caller { get; set; }
        public JsonObject? Args { get; set; }
    }

    public sealed class OrbitError {
        /// <summary>One of <see cref="OrbitErrorCodes"/>.</summary>
        public string Code { get; set; } = OrbitErrorCodes.Internal;
        /// <summary>A plain sentence for the user, written by the answering app.</summary>
        public string Message { get; set; } = "";
    }

    public sealed class OrbitReply {
        public bool Ok { get; set; }
        public JsonNode? Result { get; set; }
        public OrbitError? Error { get; set; }
    }

    public static class OrbitErrorCodes {
        /// <summary>The app does not offer this capability, or not this version of it.</summary>
        public const string NotSupported = "not_supported";
        /// <summary>The request's arguments are missing or wrong.</summary>
        public const string BadArgs = "bad_args";
        /// <summary>The app understood the request but will not do it now (e.g. a master is missing).</summary>
        public const string Refused = "refused";
        /// <summary>Missing or wrong token.</summary>
        public const string Unauthorized = "unauthorized";
        /// <summary>Something went wrong inside the answering app.</summary>
        public const string Internal = "internal";
        /// <summary>Pairing asked of an app that isn't showing a pairing code (or whose code has run out).</summary>
        public const string NotPairing = "not_pairing";
    }

    /// <summary>What kind of problem an <see cref="OrbitException"/> reports (caller side).</summary>
    public enum OrbitFailure {
        /// <summary>The app is not listed as running in the Orbit file (or its process has ended).</summary>
        NotRunning,
        /// <summary>The app is listed but did not answer in time.</summary>
        NotAnswering,
        /// <summary>The app answered but does not offer the capability or version.</summary>
        NotSupported,
        /// <summary>The app refused the request (its own reason is in the message).</summary>
        Refused,
        /// <summary>The token was not accepted.</summary>
        Unauthorized,
        /// <summary>The reply could not be read, or the app reported an internal error.</summary>
        BadReply,
    }

    /// <summary>
    /// Thrown by <see cref="OrbitClient"/> and <see cref="OrbitPeer"/>. The message is written for the user,
    /// e.g. "FITS Calibrator isn't answering on Orbit."
    /// </summary>
    public sealed class OrbitException : Exception {
        public OrbitFailure Failure { get; }
        public string? ErrorCode { get; }
        public OrbitException(OrbitFailure failure, string message, string? errorCode = null, Exception? inner = null)
            : base(message, inner) {
            Failure = failure;
            ErrorCode = errorCode;
        }
    }

    /// <summary>
    /// Thrown by a capability handler on the answering side to send a clean error reply
    /// (code + message for the user) instead of an internal error.
    /// </summary>
    public sealed class OrbitRefusal : Exception {
        public string Code { get; }
        public OrbitRefusal(string message, string code = OrbitErrorCodes.Refused) : base(message) { Code = code; }
    }
}
