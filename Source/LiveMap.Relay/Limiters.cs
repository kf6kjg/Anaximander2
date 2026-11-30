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

    /// <summary>Client address for per-address limits: IPv4, or the /64 prefix of an IPv6 address; behind a trusted proxy, the X-Forwarded-For client.</summary>
    internal static class ClientAddress
    {
        public static string Of(HttpContext context, IReadOnlyList<IPAddress> trustedProxies)
        {
            var remote = context.Connection.RemoteIpAddress ?? IPAddress.None;
            if (remote.IsIPv4MappedToIPv6) { remote = remote.MapToIPv4(); }
            if (trustedProxies.Count > 0 && trustedProxies.Any(p => p.Equals(remote)))
            {
                // The rightmost entry is the one the trusted proxy added.
                var forwarded = context.Request.Headers["X-Forwarded-For"].ToString().Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                if (forwarded.Length > 0 && IPAddress.TryParse(forwarded[^1], out var client))
                {
                    remote = client.IsIPv4MappedToIPv6 ? client.MapToIPv4() : client;
                }
            }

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
