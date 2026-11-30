using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Logging;

namespace Anaximander.LiveMap.Relay
{
    internal enum ClaimResult { Ok, Held, Limited }

    /// <summary>
    /// Which session holds which region, and which region holds which grid coordinates (protocol.md, "Takeover"). A region is held by at
    /// most one session; a connection being upgraded or handshaking holds it too, so two simultaneous upgrades cannot both proceed.
    /// Lock order: the registry, then a region.
    /// </summary>
    internal sealed class RegionRegistry
    {
        private sealed class Slot
        {
            public ProducerConnection Current;
            public ProducerConnection Pending;
            public RegionHub Hub;
        }

        private readonly RelayCore _core;
        private readonly object _gate = new object();
        private readonly Dictionary<Guid, Slot> _slots = new Dictionary<Guid, Slot>();
        private readonly Dictionary<(uint, uint), RegionHub> _byGrid = new Dictionary<(uint, uint), RegionHub>();
        private volatile RegionHub[] _published = Array.Empty<RegionHub>();
        private int _connections;

        public RegionRegistry(RelayCore core) => _core = core;

        private RegionHub[] Sorted() => _byGrid.Values.OrderBy(h => h.GridY).ThenBy(h => h.GridX).ToArray();

        /// <summary>The regions subscribers can see (live or stale), as a snapshot, sorted south to north then west to east.</summary>
        public RegionHub[] Published => _published;

        public int ProducerConnections { get { lock (_gate) { return _connections; } } }

        /// <summary>Upgrade checks for a region, in the specification's order: held by a live session (409), then the attempt and connection limits (429).</summary>
        public ClaimResult TryClaim(Guid region, string address, long now, Func<long, ProducerConnection> create, out ProducerConnection connection, out int retryAfterSeconds)
        {
            connection = null;
            retryAfterSeconds = 0;
            lock (_gate)
            {
                _slots.TryGetValue(region, out var slot);
                if (slot != null && (slot.Pending != null || (slot.Current != null && slot.Current.IsLive(now))))
                {
                    return ClaimResult.Held;
                }

                if (!_core.Attempts.TryAttempt(address, region, now, out retryAfterSeconds))
                {
                    return ClaimResult.Limited;
                }

                if (_connections >= _core.Options.MaxProducerConnections)
                {
                    retryAfterSeconds = 5;
                    return ClaimResult.Limited;
                }

                if (slot == null)
                {
                    _slots[region] = slot = new Slot();
                }

                connection = create(_core.NextGeneration());
                slot.Pending = connection;
                _connections++;
                return ClaimResult.Ok;
            }
        }

        /// <summary>The producer's hello was accepted: the connection takes the region (an older session is superseded with 4001). False for 4005.</summary>
        public bool Activate(ProducerConnection connection, ProducerHello hello)
        {
            ProducerConnection old = null;
            RegionHub moved = null;
            bool appeared = false;
            List<SubRegion> notify;
            lock (_gate)
            {
                if (!_slots.TryGetValue(connection.RegionId, out var slot) || slot.Pending != connection)
                {
                    return false;
                }

                var key = (hello.GridX, hello.GridY);
                if (_byGrid.TryGetValue(key, out var other) && other.RegionId != connection.RegionId)
                {
                    slot.Pending = null;
                    return false;
                }

                old = slot.Current;
                var hub = slot.Hub;
                if (hub != null && (hub.GridX, hub.GridY) != key)
                {
                    // A region that moves is a region that went away and another that appeared.
                    _byGrid.Remove((hub.GridX, hub.GridY));
                    moved = hub;
                    hub = null;
                }

                if (hub == null)
                {
                    hub = new RegionHub(connection.RegionId, hello.GridX, hello.GridY, _core.Options);
                    _byGrid[key] = hub;
                    slot.Hub = hub;
                    appeared = true;
                }

                connection.Hub = hub;
                slot.Current = connection;
                slot.Pending = null;
                notify = hub.BeginSession(connection.Generation);
                if (moved != null || appeared)
                {
                    _published = Sorted();
                }
            }

            if (old != null)
            {
                _core.Log.LogInformation("Producer for region {Region} superseded by a new session", connection.RegionId);
                old.Socket.Close(CloseCodes.Superseded, "superseded");
            }

            if (moved != null)
            {
                RelayCore.Wake(moved.MarkGone());
            }

            if (moved != null || appeared)
            {
                _core.MembershipChanged();
            }

            RelayCore.Wake(notify);
            return true;
        }

        /// <summary>A producer connection ended (any reason).</summary>
        public void End(ProducerConnection connection, bool clean, long now)
        {
            List<SubRegion> notify = null;
            bool gone = false;
            lock (_gate)
            {
                _connections--;
                if (!_slots.TryGetValue(connection.RegionId, out var slot))
                {
                    return;
                }

                if (slot.Pending == connection)
                {
                    slot.Pending = null;
                }

                if (slot.Current == connection)
                {
                    slot.Current = null;
                    if (slot.Hub != null && slot.Hub.EndSession(connection.Generation, clean, now, out notify))
                    {
                        RemoveHub(slot);
                        gone = true;
                    }
                }

                if (slot.Current == null && slot.Pending == null && slot.Hub == null)
                {
                    _slots.Remove(connection.RegionId);
                }
            }

            if (gone)
            {
                _core.MembershipChanged();
            }

            RelayCore.Wake(notify);
        }

        private void RemoveHub(Slot slot)
        {
            var hub = slot.Hub;
            slot.Hub = null;
            _byGrid.Remove((hub.GridX, hub.GridY));
            _published = Sorted();
            hub.MarkGone();
        }

        /// <summary>Stale regions whose grace has passed are gone.</summary>
        public void Tick(long now)
        {
            bool changed = false;
            lock (_gate)
            {
                foreach (var kv in _slots.ToList())
                {
                    var slot = kv.Value;
                    if (slot.Current == null && slot.Hub != null && slot.Hub.CurrentGen == 0 && now >= slot.Hub.GoneAt)
                    {
                        RemoveHub(slot);
                        changed = true;
                        if (slot.Pending == null)
                        {
                            _slots.Remove(kv.Key);
                        }
                    }
                }
            }

            if (changed)
            {
                _core.MembershipChanged();
            }
        }

        /// <summary>The live session of a region, if any (tests and the control plumbing).</summary>
        public ProducerConnection CurrentSession(Guid region)
        {
            lock (_gate)
            {
                return _slots.TryGetValue(region, out var slot) ? slot.Current : null;
            }
        }

        public RegionHub HubAt(uint x, uint y)
        {
            lock (_gate)
            {
                return _byGrid.TryGetValue((x, y), out var h) ? h : null;
            }
        }
    }
}
