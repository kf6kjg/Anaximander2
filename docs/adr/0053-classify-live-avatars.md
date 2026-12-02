# 0053. Classify live avatars and omit emitters from the demos

- Status: Accepted
- Date: 2026-12-01
- Kind: Change
- Extends: [0040](0040-live-map-wire-protocol.md) and [0052](0052-linked-2d-map-demos.md)
- Superseded in part by: [0055](0055-limit-classic-to-firestorm-world-map.md)

## Decision

Add optional protobuf field `avatar_role` to added and updated avatar states.
Its values are unknown (the wire default), person, and simulator-classified
bot. The demo uses distinct symbols for people and bots. Receivers that skip
this field still see an avatar, and a demo receiving a feed without the field
shows unclassified avatars in gray. The classification carries no identity
and uses the existing avatar visibility, opt-out, and aggregate rules.

Both demos request avatars, physical objects, and vehicles through the
existing subscriber kind mask. The synthetic demo publishes those categories.
The wire retains kind 4 for compatibility with other subscribers. Density
cells continue to combine activity and the avatar aggregate includes each role.

## Evidence

The browser acceptance run used the synthetic producer through the real
relay. Chrome 156 drew separate person and bot markers and kept the bot
visible when the person opted out. The codec tests exercise the optional
field and its validation. The JavaScript subscriber test checks the demo's
kind mask on subscribe and reconnect. The existing conformance vectors
still verify the unclassified-avatar case. Real classification depends on
the live-map producer supplying the role from the simulator.
