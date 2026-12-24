# What a flying creature collides with

Read in the server 27410843 and the client 27410447 for `FlightTakeOff.Body` and `FlightReading.Contact`
(0.2.0-dev.33.28). "Read" means seen in the game's code; nothing on this page was measured in a running game unless it
says so. Addresses are the server's.

## The step

`rules/ResolveActorCollider` (0x96910) runs once per creature and server step, in the air as on the ground. The velocity
is applied before it. It

1. builds an upright shape from the template's `MovementColliderConfig` (0x3b110), centred over the feet and never turned;
2. sweeps that shape from the old to the new position (0x647820), in several passes: up to the first surface, then along it;
3. pushes a shape that is inside something out of it, by a fifth of the depth in each pass;
4. casts one ray down below the middle of the body (0x71030), from the step height above the feet to the step height below;
5. writes what it found to `MovementCollider.results`.

There is no limit of speed in it. A wall 1 m thick held at 90 m/s (measured in a lab).

### The shape

| | across | bottom above the feet | top above the feet |
|---|---|---|---|
| rule | `width` - 0.005 | the step height - 0.005, at least 0.095 | `height` - 0.01, or the bottom + 0.25 if that is more |

The step height is `maxStepHeightVoxels` against terrain and buildings and `maxStepHeightProps` against everything else, so
each pass casts twice, with two shapes. Taller than wide the shape is a capsule, otherwise a flat cylinder. The one against
props is 0.8 times as wide. Both are moved up by `MovementCollider`'s first float, which the step smooths.

The float after the height in the shape's descriptor is the step height the shape was built with. For a creature that stands
in soft ground it is `ServerSubmerge.submergeDepth` + 0.1 when that is more. `server_submerge` (0x91600) keeps the depth at 0
or more, and at 0 in the air. So it is at least 0.1 for both shapes, with the component or without it.

A third shape belongs to a jump (0x3b010): 0.6 m tall, its middle 0.6 m above the feet, as wide as the first one, and 0
where the other two have their step height. It is cast once, before the passes, while the actor's state has bit 1 and
neither bit 0 nor bit 38, so also in the first steps of a flight that begins out of a leap. As wide as a horse it is a flat cylinder.
When it hits, the step looks for a ledge there (0x6adc50). With one it lifts the body onto it, and writes the normal and
`hasSpheroidCollision` (0x976a1); without one it goes on as if the cast had found nothing. So Kiln leaves the cast as it is
and doesn't count its hits: `FlightReading.Contact` then has the game's normal, but no kind and no place.

The search takes the shape's offset and axis turned by the **end pose's rotation**, which the step always leaves at none.
That is what makes a turned capsule possible without a cast of Kiln's own.

### The ground ray

The ray's hit is `results.groundNormal`, `groundDistance` (the feet minus the ground: zero or less when they reached it),
`groundVoxelType` and `hasGroundCollision` (not set when the ground is a player). In the air the step only lifts a body
whose feet are below the ground, by at most what the step moved it down. The ray looks at the template's step height, so
over flat ground it holds a body whose shape begins higher up.

`attachmentEntityId` names a creature or prop under the feet only in some cases, not for every creature in the air.

## The velocity afterwards

The program `movement_collider_velocity_actor` (0x100a50) runs after the step and changes `Velocity`:

- **At the ground:** when `hasGroundCollision` is set and `groundDistance` is below 1.19e-7, the part of the velocity that
  goes into the ground is taken out (0xe8520). The normal is `DynamicLocomotion.floorNormal`, which
  `resolve_actor_collider` (0x90de0) has set in the same step from `results.groundNormal`, smoothed for a creature with a
  `SlopeAlignment`. On level ground the speed along it stays whole. On a slope another rule (0xe8a70) mixes in, and from 35
  degrees on it alone counts; it hasn't been read to the end.
- **At a surface of the sweep:** when `hasSpheroidCollision` is set, the part along `results.spheroidNormal` is taken out
  (0xe90a0). That normal is the way the shape was pushed back, not always the surface's own. The flag stays off for a graze
  that cost less than a tenth of the step's way (0x648e00).

Kiln orders a new velocity in the next step, so a creature that is still sent into a wall runs into it again.

## The step an order acts in

Read in Kiln's own code for `FlightReading.PositionAhead` and `FlightVelocity.Place` (0.2.0-dev.33.31). One server step
runs Kiln's tick tasks, then the `Pre` subscribers in the order they subscribed, then the game's own step, which moves the
bodies. `creature_control` subscribes when its service starts, before the .NET host that runs mods' ticks. So:

- an order a mod gives in step N is turned into the engine's velocity by `flight_pre` of step N + 1, and moves the body in
  that step;
- what a mod reads of the body's place in step N + 1 is from before that movement, so a velocity worked out from it takes
  no account of the order of step N: the same distance is made up twice;
- `flight_pre` has both the body's place before the movement and the step's length (at most 0.05 s of it move the body),
  so a velocity it works out there from a place ends there, with nothing in the way.

### How the game moves the body

Read in the server 27410843 (addresses are its own) and compared with the client 27410447 where it hosts. Not measured in a
running game.

**The length of a step** (0x6755e0, client 0x9dc780): whole clocks of 16,666,667 ns that have passed since the last step,
three at most, so 0.05 s. The rest of a longer pause moves nothing. That is Kiln's `min(clock_delta / 60, 0.05)`. No step
runs while no clock has passed or the world is paused.

**The movement** is the program `velocity` (0x96680, client 0x285f20), once per step: `Velocity` times the length of the step
in 32-bit floats, cut to 1/2^32 m and added to the position, which is 32.32 fixed point. No limit of speed, no damping, no
smaller steps within it. **A way of 0.5 mm or less on every axis is dropped,** and nothing keeps it for the next step. So a
velocity under 3 cm/s at 60 steps a second (1 cm/s at 20) never moves a body, while an order with a place catches up as soon
as more than 0.5 mm is missing: a held body stands within 0.5 mm on each axis.

**What else touches the place or the velocity of a flying body,** in the order the programs run. Kiln's two velocity stores
are in `locomotion_execution` (0x1dfd50), the last of its writes to `Velocity`:

| Program | For a flying body |
|---|---|
| `teleport`, `lerp_transform` | before the stores: a teleport, or an action that moves the body along a line |
| `gravity_calculate_actor`, `gravity_apply_velocity_actor` | nothing: gravity and its top speed are off with the flag `Flying` |
| `locomotion_friction` | nothing: only for things without an `Actor` |
| `apply_pure_root_motion` | takes `Velocity` over while a clip moves the body by its root; the stores are skipped then too |
| `velocity` | the movement |
| `hook_pull_impulse`, `locomotion_impulse` | after it, straight to the place: a grapple's pull, and the push of a hit (0x1e28d0) |
| `locomotion_falling_force_field` | after it: a player who falls onto the body |
| `resolve_actor_collider` | after it: the sweep from the old place to the new one, and the push out of what it is inside |

So in a step without one of these the body is where `flight_pre` worked it out. With one it is off by that step's push alone,
because the next `Pre` works the way out from the place the body really has. The sweep covers the whole way however long it
is; no limit of its length was found. What it does over land that isn't loaded was not read.

**The clip.** The engine's flying step takes any move direction at all (more than 1e-20 on an axis) as flying and none as
hovering, and starts `Flying.flyingSequence` or `hoverSequence` anew when that changes (0x1da090). So Kiln gives a held body
no direction from less than 1 mm on until it goes at 0.2 m/s: with one bound, a target that creeps at 2 to 6 cm/s changes it
in nearly every step.

**The velocity afterwards.** `Velocity` stays on the body, and a step to a place writes the way over the step's length there:
60 m/s for one metre. `flight_pre` goes on from the velocity before it. When the flight ends in that same step nobody does, and
the engine goes on from what is there.

## Kiln's body for a flight

`FlightBody` is one capsule in the creature's own space. Nothing is hooked before the first flight that has one or is read.
For a creature that Kiln follows and that has the state flag `Flying`:

- **before the step** it gets a copy of its config that is as large as the capsule, so the game makes a capsule and not a
  flat cylinder. The template is never written, and the ground ray keeps reading the template's step height;
- **in each cast** (`creature-flight/BodySweep`, server 0x647c44, client 0x9aee44: the same bytes) Kiln writes the
  capsule's end, axis and radius to the sweep's frame and the rotation to both poses, and hands on a copy of the shape's
  descriptor with the turned centre, which the sweep's hit filter reads.

Kiln first checks that the frame holds what the descriptor says. If it doesn't, nothing is written into that cast, and the log
says once which value differs. After 128 such casts in a row `creature_control.flight.body` goes off for the session. Sliding, pushing out and the cut of the velocity stay the game's.

**About which point it turns.** The engine turns a creature about its origin, between the feet, and has no other point. For
`FlightVelocity.Pivot` P Kiln adds `(R_before * P - R_after * P) / dt` to the velocity of the step in which it writes
`R_after`, with `dt` as the engine moves the body: the step's length, at most 0.05 s. The capsule needs nothing of its own for
that: at the end of the step it stands at the new origin with the new rotation, so it has turned about P too. On the way
there it begins at the old origin with the new rotation, because the sweep has one rotation for both poses. That is away
from its real place by the feet's swing of one step: with P 2 m up, 5 cm at 90 degrees a second and 21 cm at 360. When the body
can't be turned (no stage, or its write refused), nothing is added.

One capsule and not two: each further one costs one more cast in each pass. The landing check goes on using the template's
size, because that is what the creature stands with.

## What it hit

The sweep has its hits in a list on its frame, one entry of `queries/hit.stride` bytes each: the entity (0 for terrain and
buildings, 1 to 1023 for players), the way travelled with a flag, the surface normal, the point, and a voxel type with a
flag. Kiln reads the list at the place that already takes a creature's own riders out of it (`world/RiderContactSweep`),
after that. The nearest hit of a pass counts, and of the passes and the ground the one hit hardest.

| What the game says | `FlightContactKind` |
|---|---|
| no entity, voxel type 1 to 127 | `Terrain` |
| no entity, voxel type 128 to 255 | `Building` |
| entity 1 to 1023 | `Player` |
| an entity with an `Actor` component | `Creature` |
| another entity that exists | `Prop` |
| anything else | `Unknown` |

An object under the feet is usually `Unknown`: the ground ray names it only in some cases.

Whether there was a contact at all is the game's own answer, `hasSpheroidCollision` or the feet on the ground, never Kiln's.
