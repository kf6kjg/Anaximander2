using System;

namespace Anaximander.LiveMap
{
    /// <summary>The error classes of the conformance vectors (README.md, "Conformance vectors").</summary>
    public enum ErrorClass
    {
        /// <summary>Not a valid protobuf message of the expected type (close 1007).</summary>
        Decode,
        /// <summary>A size or count limit (close 1008 or 1009).</summary>
        Limit,
        /// <summary>A semantic rule of the protocol (close 4000).</summary>
        Semantic,
        /// <summary>A violation inside one subscriber region update: discard that region and send Resync; no close.</summary>
        Region,
    }

    /// <summary>A protocol violation: its class, the WebSocket close code (null for a region discard), the stable rule id and a human reason.</summary>
    public sealed class Violation
    {
        public Violation(ErrorClass errorClass, int? closeCode, string rule, string reason)
        {
            Class = errorClass;
            CloseCode = closeCode;
            Rule = rule;
            Reason = reason;
        }

        public ErrorClass Class { get; }
        public int? CloseCode { get; }
        /// <summary>Stable identifier of the rule that failed (for tests and logs).</summary>
        public string Rule { get; }
        public string Reason { get; }

        public static Violation Decode(string rule, string reason) => new Violation(ErrorClass.Decode, 1007, rule, reason);
        public static Violation TooBig(string rule, string reason) => new Violation(ErrorClass.Limit, 1009, rule, reason);
        public static Violation Count(string rule, string reason) => new Violation(ErrorClass.Limit, 1008, rule, reason);
        public static Violation Semantic(string rule, string reason) => new Violation(ErrorClass.Semantic, 4000, rule, reason);
        public static Violation RegionLevel(string rule, string reason) => new Violation(ErrorClass.Region, null, rule, reason);
        public static Violation RateLimit(string rule, string reason) => new Violation(ErrorClass.Semantic, 4004, rule, reason);
        public static Violation Timeout(string rule, string reason) => new Violation(ErrorClass.Semantic, 4003, rule, reason);

        public override string ToString() => $"{Class} {CloseCode?.ToString() ?? "-"} [{Rule}] {Reason}";
    }

    public sealed class ProtocolViolationException : Exception
    {
        public ProtocolViolationException(Violation violation) : base(violation.ToString()) => Violation = violation;
        public Violation Violation { get; }
    }

    /// <summary>The four WebSocket message directions (protocol.md, Transport).</summary>
    public enum Direction
    {
        ProducerToRelay,
        RelayToProducer,
        SubscriberToRelay,
        RelayToSubscriber,
    }

    public static class EntityKind
    {
        public const uint Avatar = 1, Physical = 2, Vehicle = 3, Emitter = 4;

        /// <summary>The bit of a kind (1 to 4) in a kinds mask.</summary>
        public static uint Bit(uint kind) => kind >= 1 && kind <= 4 ? 1u << (int)(kind - 1) : 0;
        public const uint AllKinds = 15;
    }

    public static class AvatarRole
    {
        public const uint Unknown = 0, Person = 1, Bot = 2;
    }

    public static class Op
    {
        public const uint Added = 1, Updated = 2, Hidden = 3, Removed = 4;
    }

    public static class FrameKind
    {
        public const uint Delta = 0, Snapshot = 1, Aggregate = 2;
    }

    public static class Limits
    {
        public const int ProducerMessageBytes = 262_144;
        public const int RelayToProducerBytes = 4_096;
        public const int SubscriberMessageBytes = 1_024;
        public const int RelayToSubscriberBytes = 1_048_576;
        public const int PerFrameCount = 4_096;       // states, motion records, live entities per stream
        public const int SoftwareBytes = 64;
        public const int MaxDataMessagesPerSecond = 20;

        public static int MaxMessageBytes(Direction d) => d switch
        {
            Direction.ProducerToRelay => ProducerMessageBytes,
            Direction.RelayToProducer => RelayToProducerBytes,
            Direction.SubscriberToRelay => SubscriberMessageBytes,
            _ => RelayToSubscriberBytes,
        };
    }

    /// <summary>Close codes of protocol.md, "Errors and close codes".</summary>
    public static class CloseCodes
    {
        public const int Normal = 1000, GoingAway = 1001, ProtocolError = 1002, Text = 1003, BadPayload = 1007, CountLimit = 1008, TooBig = 1009;
        public const int Violation = 4000, Superseded = 4001, Timeout = 4003, RateLimit = 4004, GridConflict = 4005;
    }

    public static class Constants
    {
        public const string Subprotocol = "anax-live.v1";
        /// <summary>The minor version of protocol.md this code implements (1.1: the sprite feature and orientation records).</summary>
        public const uint MinorVersion = 1;
        public const string ProducerPathPrefix = "live/v1/producer/";
        public const string SubscriberPath = "live/v1/subscriber";
        public const uint RegionSizeM = 256;
        public const int HeartbeatMaxSilenceMs = 5_000;
        public const int ProducerSilenceCloseMs = 15_000;
        public const int HelloDeadlineMs = 5_000;
        public const int BackoffInitialMs = 1_000, BackoffMaxMs = 60_000;
        public const int ApplyControlWithinMs = 1_000;
        /// <summary>The live threshold for faces and particles (visibility.md): provisional.</summary>
        public const int LiveAlphaThreshold = 64;
        public const int LiveAlphaProduct = 64 * 255; // 16320
    }
}
