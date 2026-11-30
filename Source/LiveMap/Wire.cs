using System;
using System.IO;
using ProtoBuf;

namespace Anaximander.LiveMap
{
    /// <summary>
    /// Encoding and decoding of the four top-level WebSocket message types (protocol.md, "Transport" and "Decoding").
    /// Decoding enforces the size limit before touching the bytes, maps every parser failure to close code 1007 and applies
    /// the oneof rule (exactly one member, otherwise close 4000).
    /// </summary>
    public static class Wire
    {
        public static byte[] Encode<T>(T message) where T : class
        {
            using var ms = new MemoryStream();
            Serializer.Serialize(ms, message);
            return ms.ToArray();
        }

        /// <summary>The size limit of a direction, checked before decoding. Null when within the limit.</summary>
        public static Violation CheckSize(Direction direction, long length) =>
            length > Limits.MaxMessageBytes(direction)
                ? Violation.TooBig("message-size", $"message over {Limits.MaxMessageBytes(direction):N0} bytes")
                : null;

        public static Direction DirectionOf<T>() =>
            typeof(T) == typeof(ProducerMessage) ? Direction.ProducerToRelay
            : typeof(T) == typeof(RelayMessage) ? Direction.RelayToProducer
            : typeof(T) == typeof(SubscriberMessage) ? Direction.SubscriberToRelay
            : typeof(T) == typeof(RelayToSubscriber) ? Direction.RelayToSubscriber
            : throw new ArgumentException("not a top-level message type: " + typeof(T).Name);

        /// <summary>Decode one WebSocket message of the type its direction uses.</summary>
        public static bool TryDecode<T>(ReadOnlyMemory<byte> data, out T message, out Violation violation) where T : class
        {
            message = null;
            violation = CheckSize(DirectionOf<T>(), data.Length);
            if (violation != null)
            {
                return false;
            }

            T decoded;
            try
            {
                decoded = Serializer.Deserialize<T>(data);
            }
            catch (Exception e)
            {
                violation = Violation.Decode("decode", e.GetType().Name + ": " + e.Message);
                return false;
            }

            if (decoded == null)
            {
                violation = Violation.Decode("decode", "no message");
                return false;
            }

            violation = CheckBody(decoded);
            if (violation != null)
            {
                return false;
            }

            message = decoded;
            return true;
        }

        public static T Decode<T>(ReadOnlyMemory<byte> data) where T : class
        {
            if (!TryDecode<T>(data, out var m, out var v))
            {
                throw new ProtocolViolationException(v);
            }

            return m;
        }

        /// <summary>The oneof rule: both or neither member is a protocol violation (4000).</summary>
        public static Violation CheckBody(object message)
        {
            int members = message switch
            {
                ProducerMessage m => (m.Hello != null ? 1 : 0) + (m.Data != null ? 1 : 0),
                RelayMessage m => (m.Hello != null ? 1 : 0) + (m.Control != null ? 1 : 0),
                SubscriberMessage m => (m.Subscribe != null ? 1 : 0) + (m.Resync != null ? 1 : 0),
                _ => 1,
            };
            return members == 1 ? null : Violation.Semantic("exactly-one-body", "exactly one body");
        }
    }
}
