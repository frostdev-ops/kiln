# The bone layer: what was read in the game (0.2.0-dev.33.34)

Behind `native/services/visuals/bone_layer.{cpp,h}`, `bone_layer_core.h`, `body_proportions_core.h` and
`sigdb/symbols/{client,server}.d/bone-layer.json`. Addresses are those of client 27410447. Static reading only:
**nothing here is seen in a running game yet.** `native/services/visuals/tests/bone_layer_sigdb_test.py` checks the
addresses on the six measured clients and five measured servers.

## The tap (`anim/GraphPoseReady`, `combat.graphEval.poseReady`)

- The graph evaluator `0x935870` takes the instance (`rcx`), the pass (`r8b`) and dt. Near its end, at `0x935c61`, it
  calls `0x92b3f0`, which builds the 36 attachment slots from the frame on top of the pose stack. The callers copy the
  stack to the finished joints (`instance+0x630`) after the evaluator returns. So a change made to the top frame at the
  call is seen by the slots and by the drawing.
- The block from its two guarding tests to the call is the same, instruction for instruction, on the client and the
  server (`0x76e321` on 27410843). Registers: `rdi` instance, `rcx` pose stack, `r14` graph, `r15b` pass.

## Once a frame: the last pass only

- The animation jobs run the evaluator with pass 0 (`0x94de80`) and, for instances on the two-pass list, again with
  pass 1 (`0x94e0d0`). `instance+0x508` says which an instance is; it is set when the instance is made (`0x93b7e0`) and
  by the preview's setter (`0x948260`), from whether the graph has a second root.
- So the layer acts when `pass == (instance[0x508] ? 1 : 0)`.
- Node type 59 (`0x92de2c`) starts from the last finished joints. In the player's graph the two passes' trees have no
  node in common and the post process input is only in pass 1, so a change made in the last pass is not fed back into
  the next frame.
- The evaluator returns early for a pose nothing changed (`instance+0x428`, not `instance+0xf52`, the same input hash)
  and clears `instance+0xf52` as it starts (`0x93595c`). Kiln sets that byte on the instances in its table, and in the
  first of two passes.

## The pose stack (`anim/PoseStackTop`, `0x93e370`)

Depth at `+0x30`, joints `+0x38`, frame size `+0x28`, buffer `+0x18`; the top frame is
`buffer + (depth - 1) * frame`, three arrays of 16-byte elements: turns, places (`16n`), sizes (`32n`). At depth 0 the
game reads static tables instead: Kiln leaves it. A hierarchy has its joint count at `+0x30` and its parents (`u16`,
`0xffff` for the root) at `+0x18` as a relative offset.

## The instance of a graph handle (`anim/GraphInstance`, `0x941920`)

The program `client_update_animation_graph_2` passes its `AnimationGraphSystem` to `0x2886b0`, which calls
`0x941880`, one of two identical copies of "system, handle → instance". It takes the system's lock, so Kiln calls the
other copy instead of reading the table.

## The pose store and the matrices

- `anim/PoseSubmit` (`0x114920`) shows how a render pose handle names a record: index in the low 16 bits, shard and
  slot by the store's shift and mask, record at `slot * stride` of the shard. The record has the joints' first index and
  count into the store's local joints (48 bytes each) and model matrices (64 bytes each). The store is
  `RenderScene+0xa0` (`+0x98` on 26430625). The submit leaves a pose clean when its local joints did not change.
- `anim/PoseMatrices` (`0x173dd0`: out span, in span, hierarchy) makes the model matrices, child times parent. A
  matrix's first three rows are the joint's X, Y and Z axes times its size, the fourth its place. Thickness therefore
  scales rows after it: a bone's own two other axes, nothing handed to its children's size.

## The player's skeleton

102 joints, X runs along a bone. 1 pelvis, 2 to 5 and 6 to 9 the legs (hip, knee, ankle, toe), 17 head with 18 to 38
under it, 39 and 69 the shoulders, 100 and 101 helpers. Sets of a mod's own bones put theirs after joint 101.

## Not done

The character screen's and the barber's previews are a second instance of the graph without an entity of the client's
world; `kiln.visuals` does not reach it, so they show the game's body.
