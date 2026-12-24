# Where a graph keeps its place in a clip [static] (server 27410843)

Read for "where in its clip a creature is, 0 to 1". Nothing here was run, and no Kiln code reads it yet.

## The server plays the graph too

`server_update_animation_graph_2` writes `ServerAnimationGraphComponent2.animationGraphHandle`, and the evaluator
(`speed/GraphEval`, `0x76df30`) advances the instance by its delta. So the server has a time of its own for a creature, as a
client has with `client_update_animation_graph_2`. The two are separate: neither is replicated.

## The instance

`speed/GraphBind` (in `speed/GraphWrap`) holds it in `rax`; `speed/GraphEval` gets it in `rcx`.

| offset | what |
|---|---|
| `+0x10` | base of the per-node state data |
| `+0x420` | update counter |
| `+0x480` / `+0x488` | ids of the nodes of the last update, and their count |
| `+0x4b0` | map node id to entry (lookup `0x76f300`): occupancy bits `+0x8`, capacity `+0x10` (power of two), keys `+0x28`, 16-byte values `+0x40`, count `+0x54` |
| map value `+8` / `+0xc` | u16 index of the node's definition, u32 offset of its state |
| `+0x560` / `+0xf70` | the graph resource's id and the resource system; the definition pointer is looked up each update, not kept |

## The nodes

A definition has its node count at `+0xa0` and at `+0x9c` a self-relative offset to 12-byte entries, each with a relative
pointer at `+4` to the node's description (type byte at `+4`). The evaluator starts at the root id at `+0x88` and
dispatches in `0x765fd0`. Types that matter: 2 `SampleAnimationClip` (`0x76af90`), 5 `BlendSpace_1D` (`0x767500`), 25
`StateMachine` (`0x76cdd0`), 26 `StateMachineState` (its pose child's id at description `+0x10`).

| state | the time |
|---|---|
| `BlendSpace_1D` | `+8` float: **the normalised time, 0 to 1**, shared by its clips (added to by delta over the blended duration, `0x75bac0`; wraps when the blend loops, else held at 1) |
| `SampleAnimationClip` | `+0x18` float over the description's `+0xc` (the clip's length): the same share |
| `StateMachine` | `+8`: the current state; transitions from `+0xc`, 0x28 bytes each |

## What a reading still needs

1. The offsets above as per-build symbols on both sides (only the server's 27410843 has been read).
2. Which node is "the state's": walk from the asked state's node along its pose inputs to the first clip or blend. The
   walk can be read from the graph asset (`AnimationGraphResource2_0`, which `kiln.playeranim`'s merge already parses); the
   child link of `LayerBlend`, `SelectPose*`, `Container` and `StateMachineTransition` has to be settled.
3. Entity to instance: a second subscriber on `combat.graphWrap`'s `graphBind` tap (the program row's entity is at
   `[rbp + speed/graph.server_actor]` on a server).
4. A game client in a lab: a wrong node gives a number that looks right.
