using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;

namespace Anaximander.LiveMap.Relay
{
    /// <summary>Producer keys: SHA-256 digests compared in fixed time, as the tile server's /updateregion does.</summary>
    internal sealed class KeyCheck
    {
        private readonly IReadOnlyList<byte[]> _digests;

        public KeyCheck(IReadOnlyList<byte[]> digests) => _digests = digests;

        /// <summary>Exactly one nonblank Authorization header whose raw value is a configured key.</summary>
        public bool Accepts(HttpRequest request)
        {
            var values = request.Headers.Authorization;
            if (values.Count != 1 || string.IsNullOrWhiteSpace(values[0]))
            {
                return false;
            }

            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(values[0]));
            bool accepted = false;
            foreach (var digest in _digests)
            {
                accepted |= CryptographicOperations.FixedTimeEquals(hash, digest);
            }

            return accepted;
        }
    }

    /// <summary>
    /// Client address for per-address limits: IPv4, or the /64 prefix of an IPv6 address. Behind trusted proxies (review 02, L-7) the
    /// client is the rightmost address of the forwarding chain that is not itself a trusted proxy, read from exactly one header, the one
    /// the proxies set (<c>Listener.ForwardedHeader</c>: <c>X-Forwarded-For</c> by default, or RFC 7239 <c>Forwarded</c>); the other is
    /// ignored entirely, so a header a client sends and the proxy passes through never chooses the key (review 03, M-3). Ports and
    /// brackets are stripped; obfuscated or unparsable entries end the walk.
    /// </summary>
    internal static class ClientAddress
    {
        public const string XForwardedFor = "X-Forwarded-For";
        public const string Forwarded = "Forwarded";

        public static string Of(HttpContext context, IReadOnlyList<IPAddress> trustedProxies, string header = XForwardedFor) => Of(context, trustedProxies, header, out _);

        public static string Of(HttpContext context, IReadOnlyList<IPAddress> trustedProxies, string header, out bool untrustedForwarding)
        {
            var remote = Normal(context.Connection.RemoteIpAddress ?? IPAddress.None);
            var headers = context.Request.Headers;
            bool any = headers.ContainsKey(Forwarded) || headers.ContainsKey(XForwardedFor);
            untrustedForwarding = any && !IsTrusted(remote, trustedProxies);
            if (!untrustedForwarding && headers.ContainsKey(header))
            {
                string value = headers[header].ToString();
                var chain = header.Equals(Forwarded, StringComparison.OrdinalIgnoreCase) ? ParseForwarded(value) : ParseXForwardedFor(value);
                remote = Resolve(remote, chain, trustedProxies);
            }

            return Key(remote);
        }

        /// <summary>Walks the chain from the right over trusted proxies; the first other address is the client (null entries stop the walk).</summary>
        internal static IPAddress Resolve(IPAddress peer, IReadOnlyList<IPAddress> chain, IReadOnlyList<IPAddress> trusted)
        {
            var current = peer;
            for (int i = chain.Count - 1; i >= 0; i--)
            {
                if (!IsTrusted(current, trusted))
                {
                    break;
                }

                if (chain[i] == null)
                {
                    break; // obfuscated or unparsable: keep the last trusted hop's view
                }

                current = chain[i];
            }

            return current;
        }

        internal static bool IsTrusted(IPAddress a, IReadOnlyList<IPAddress> trusted) => trusted.Any(p => Normal(p).Equals(a));

        internal static IReadOnlyList<IPAddress> ParseXForwardedFor(string value) =>
            value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(ParseNode).ToList();

        internal static IReadOnlyList<IPAddress> ParseForwarded(string value)
        {
            var list = new List<IPAddress>();
            foreach (string element in value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                IPAddress node = null;
                foreach (string pair in element.Split(';', StringSplitOptions.TrimEntries))
                {
                    int eq = pair.IndexOf('=');
                    if (eq > 0 && pair.Substring(0, eq).Trim().Equals("for", StringComparison.OrdinalIgnoreCase))
                    {
                        node = ParseNode(pair.Substring(eq + 1).Trim().Trim('"'));
                    }
                }

                list.Add(node);
            }

            return list;
        }

        /// <summary>An address from "1.2.3.4", "1.2.3.4:80", "[2001:db8::1]:443" or "2001:db8::1"; null for "unknown", "_hidden" or garbage.</summary>
        internal static IPAddress ParseNode(string node)
        {
            node = node.Trim().Trim('"');
            if (node.StartsWith('['))
            {
                int close = node.IndexOf(']');
                if (close < 0) { return null; }
                node = node.Substring(1, close - 1);
            }
            else if (node.Count(ch => ch == ':') == 1)
            {
                node = node.Substring(0, node.IndexOf(':')); // IPv4 with a port
            }

            return IPAddress.TryParse(node, out var a) ? Normal(a) : null;
        }

        private static IPAddress Normal(IPAddress a) => a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a;

        /// <summary>
        /// The unit of the outbound shares (review 03, L-4): IPv4 addresses as they are, IPv6 by /56 (a typical end-site delegation), so
        /// one site's /48 counts as 256 units at most instead of 65,536 /64s. Takes a <see cref="Key"/> string.
        /// </summary>
        internal static string ShareKey(string key)
        {
            int slash = key.IndexOf('/');
            if (slash < 0 || !IPAddress.TryParse(key.Substring(0, slash), out var a) || a.AddressFamily != AddressFamily.InterNetworkV6)
            {
                return key;
            }

            byte[] b = a.GetAddressBytes();
            Array.Clear(b, 7, 9);
            return new IPAddress(b) + "/56";
        }

        internal static string Key(IPAddress remote)
        {
            if (remote.AddressFamily == AddressFamily.InterNetworkV6)
            {
                byte[] b = remote.GetAddressBytes();
                Array.Clear(b, 8, 8);
                return new IPAddress(b) + "/64";
            }

            return remote.ToString();
        }
    }

    /// <summary>
    /// The provisional upgrade limits of protocol.md, "Limits": one producer upgrade per region per address per interval, and a bound on
    /// rejected keys per address per minute. Bounded: entries expire with their window, and a full table refuses new entries (429).
    /// </summary>
    internal sealed class AttemptLimiter
    {
        private const int MaxEntries = 65_536;
        private readonly object _gate = new object();
        private readonly Dictionary<(string Address, Guid Region), long> _attempts = new Dictionary<(string, Guid), long>();
        private readonly Dictionary<string, Queue<long>> _rejections = new Dictionary<string, Queue<long>>();
        private readonly int _intervalMs;
        private readonly int _rejectionsPerMinute;
        private long _lastPrune;

        public AttemptLimiter(int intervalMs, int rejectionsPerMinute)
        {
            _intervalMs = intervalMs;
            _rejectionsPerMinute = rejectionsPerMinute;
        }

        /// <summary>Whether the address has used up its rejected keys; the seconds to wait when it has.</summary>
        public bool RejectionsExhausted(string address, long now, out int retryAfterSeconds)
        {
            lock (_gate)
            {
                Prune(now);
                retryAfterSeconds = 0;
                if (_rejections.TryGetValue(address, out var q) && q.Count >= _rejectionsPerMinute)
                {
                    retryAfterSeconds = Seconds(q.Peek() + 60_000 - now);
                    return true;
                }

                return false;
            }
        }

        public void RecordRejection(string address, long now)
        {
            lock (_gate)
            {
                if (!_rejections.TryGetValue(address, out var q))
                {
                    if (_rejections.Count >= MaxEntries) { return; }
                    _rejections[address] = q = new Queue<long>();
                }

                q.Enqueue(now);
                while (q.Count > _rejectionsPerMinute) { q.Dequeue(); }
            }
        }

        /// <summary>Records an upgrade attempt for a region; false (with the wait) when the previous one is too recent or the table is full.</summary>
        public bool TryAttempt(string address, Guid region, long now, out int retryAfterSeconds)
        {
            retryAfterSeconds = 0;
            if (_intervalMs <= 0)
            {
                return true;
            }

            lock (_gate)
            {
                Prune(now);
                var key = (address, region);
                if (_attempts.TryGetValue(key, out long last) && now - last < _intervalMs)
                {
                    retryAfterSeconds = Seconds(last + _intervalMs - now);
                    return false;
                }

                if (!_attempts.ContainsKey(key) && _attempts.Count >= MaxEntries)
                {
                    retryAfterSeconds = Seconds(_intervalMs);
                    return false;
                }

                _attempts[key] = now;
                return true;
            }
        }

        private void Prune(long now)
        {
            if (now - _lastPrune < 1000)
            {
                return;
            }

            _lastPrune = now;
            foreach (var k in _attempts.Where(kv => now - kv.Value >= _intervalMs).Select(kv => kv.Key).ToList())
            {
                _attempts.Remove(k);
            }

            foreach (var kv in _rejections.ToList())
            {
                while (kv.Value.Count > 0 && now - kv.Value.Peek() >= 60_000) { kv.Value.Dequeue(); }
                if (kv.Value.Count == 0) { _rejections.Remove(kv.Key); }
            }
        }

        private static int Seconds(long ms) => (int)Math.Max(1, (ms + 999) / 1000);
    }

    /// <summary>Connection counts, total and per address (subscriber caps).</summary>
    internal sealed class ConnectionCounter
    {
        private readonly object _gate = new object();
        private readonly Dictionary<string, int> _perAddress = new Dictionary<string, int>();
        private readonly int _total;
        private readonly int _perAddressLimit;
        private int _count;

        public ConnectionCounter(int total, int perAddress)
        {
            _total = total;
            _perAddressLimit = perAddress;
        }

        public int Count { get { lock (_gate) { return _count; } } }

        public bool TryAcquire(string address)
        {
            lock (_gate)
            {
                _perAddress.TryGetValue(address, out int n);
                if (_count >= _total || n >= _perAddressLimit)
                {
                    return false;
                }

                _perAddress[address] = n + 1;
                _count++;
                return true;
            }
        }

        public void Release(string address)
        {
            lock (_gate)
            {
                if (_perAddress.TryGetValue(address, out int n))
                {
                    if (n <= 1) { _perAddress.Remove(address); } else { _perAddress[address] = n - 1; }
                    _count--;
                }
            }
        }
    }

    /// <summary>Text that came from a producer, safe for one log line: printable ASCII only, at most 64 characters.</summary>
    internal static class LogText
    {
        public static string Untrusted(string s)
        {
            if (string.IsNullOrEmpty(s))
            {
                return "-";
            }

            var b = new StringBuilder(Math.Min(s.Length, 64));
            foreach (char c in s)
            {
                if (b.Length >= 64) { break; }
                b.Append(c >= 0x20 && c < 0x7f ? c : '?');
            }

            return b.ToString();
        }
    }
}
