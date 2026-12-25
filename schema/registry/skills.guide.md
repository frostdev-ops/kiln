## Edit it from a data pack

A node's id is `game:skill_<its node id>` (`game:skill_4475e8dd` is Airborne Architect, the glider build node). `cost`, `amount`
and `amountPerLevel` are editable (skills 0.1.1): the other fields tell the node's kind and class, what it unlocks and which nodes
it is linked with, and select nodes by trait (`active`: it unlocks an ability; `leveled`: it has levels; `gives`: it has an
amount; `grows`: its amount grows with its level).

- `"field": "cost", "op": 0` or `{"add": -1, "min": 0}`. A node with levels charges its cost again for each level.
- `"field": "amount", "op": {"mul": 2}`: what the node gives (an attribute node's +1, a passive's 0.2 for 20 %); `amountPerLevel`
  how much more a node with levels gives at each level (its `amount` is 0). The game reads them when the node's effect starts:
  when a character unlocks the node and when the character comes into a world. A node without the value (a root, most active
  skills; six of the 65 attribute nodes) reads `null`: select `"has": ["gives"]` for `amount` and `"has": ["grows"]` for
  `amountPerLevel`, since a relative op over a selection with such a node is refused whole. A whole-number amount refuses a
  fraction (`not_exact`).
- `links` lists the nodes a node is linked with: it can be unlocked once one of them is. An added node is given its own at its add.
  On a game node (0.2.0-dev.32): `{"list": {"remove": ["game:skill_..."]}}` takes a link away now, on the server's tree, where
  every node the tree reaches from a root is still reached without it; one that would cut a node off every root is refused with
  that reason (a character with such a node unlocked would get the game's free reset of the whole tree at the next join). An
  `append` adds a link between two game nodes in the tree Kiln's skill-tree service builds when the game starts; added after the
  start it is refused as RestartRequired until the next start. A link is in both nodes: the other node's `links` value does not
  list the change, the game does. A joined client's skill screen still draws a link taken away (its own tree); the server's
  unlock check decides.
- Raw game paths are refused here.
- **Entry add** (0.2.0-dev.32, GameStart only): `{"registry": "skills", "entry": "add", "id": "<mod>:<name>", "like":
  "game:skill_cfa5985b", "fields": {"links": ["game:skill_cfa5985b"], "cost": 2}}` (C# `Skills.AddLike(id, like, links, ...)`) is a
  kiln.skills node like the game node (its effect, kind, class and levels), built into the tree when the world loads
  ([skills service](../../services/skills.md)); its 32-bit node id is FNV-1a of its GUID. Without `links` it is linked as its like
  node is. A node like a root is refused. Nodes a mod defines through kiln.skills itself (`skills/*.json`, `GameTree.Define`) stay
  that service's definitions.

## Edit it from C#

```csharp
registry.Alter(stage =>
{
    stage.Skills["game:skill_4475e8dd"].Cost = 0;                       // Airborne Architect is free
    foreach (var node in stage.Skills.Select())
        if (node.Kind == SkillNodeKind.Active) node.Cost = Math.Max(0, node.Cost - 1);
});
```

`stage.Skills` is a `RegistryEntries<SkillNodeEntry>`; `Cost`, `Amount` and `AmountPerLevel` are writable (`MaxLevel`, `Kind`,
`Class`, `Unlocks` and `Links` read the node; a node without an amount reads 0 there: tell such nodes by `Kind` or id). [RegistryEdits sample](../../../../mods/samples/RegistryEdits/RegistryEditsMod.cs).

## Views

`RegistryViews.Find("skills")` is the stable view (243 nodes on the current server build); `unlocks` is a `Ref` to the `items`
view (the ability item the node unlocks) ([views.md](views.md)).

## Worked example

Airborne Architect costs nothing, and every node that unlocks an ability costs one point less, never less than nothing:

```json
{
  "format": 1,
  "registry": {
    "alter": [
      { "registry": "skills", "select": { "id": "game:skill_4475e8dd" }, "field": "cost", "op": 0 },
      { "registry": "skills", "select": { "id": "*", "has": ["active"] }, "field": "cost", "op": { "add": -1, "min": 0 } }
    ]
  }
}
```

This is [`mods/samples/SkillCosts`](../../../../mods/samples/SkillCosts/content/skill-costs.json).

## In multiplayer

`cost` is `now`: the server's edit is kiln.gamedata's skills slot of that node, which the content sync carries. A Kiln client
writes it into its own skill tree resource, so its skill screen and its point count follow at the next draw; a vanilla client keeps
the game's costs on its screen while the server's unlock check decides. A pack of skill-cost edits is `clients: kiln`
([choosing clients](README.md#registry-only-packs-choosing-clients)). `amount` and `amountPerLevel` go the same way. The other
fields are `serverOnly` and read-only.

## Known limits

- A character in a save whose unlocked nodes now cost more than their skill points **gives back levels** at their next join, one
  at a time, until the rest is paid for ([how](../../services/skills.md#a-tree-over-its-skill-points-since-100); before Kiln
  1.0.0 the game reset the whole tree). Raising a cost warns
  ([edits that change existing saves](README.md#edits-that-change-existing-saves)); lowering is safe.
- `maxLevel` is read-only: a saved level above it would reset the tree at the next join.
- An effect that is already running keeps the amount it started with until the next unlock or join; the skill screen's text does
  not follow the amount (these configs have no tooltip row).
- Links between game nodes: taken away live only where nothing is cut off from a root; added only at the start (above).
- Not yet seen in a real game: a joined client's skill screen after a server edit, a changed amount or growth on a character.
