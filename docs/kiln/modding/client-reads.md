# Client reads: what a mod can know on a joined client

Since 1.0, game client only. Everything here works hosting or joined, and needs neither Kiln nor your mod on the server.
Kiln looks at nothing until a mod asks.

When this client does not know something, the read says **unknown**. Never take unknown for "no": a dedicated server, a
Kiln before 1.0, a game build Kiln has not measured and the first moment in a world all answer unknown.

> **Not checked in a real game yet.** These reads are covered by host tests and by checks of the game's code. Tell us what
> you see.

## What the player is doing

`Client.Activity` gives one answer: playing, typing, in a menu, on the map, dead, loading or in the main menu, and whether
the world round the player has finished loading. A mod that opens something on a key asks for `Playing` and nothing else.

```csharp
var now = Client.Activity;
if (now.Kind == ClientActivityKind.Playing && now.AreaLoaded == true)
    ShowMyHud();
else if (now.Kind != ClientActivityKind.Unknown)
    HideMyHud();
```

| `Kind` | When |
|---|---|
| `MainMenu` | the main menu, the screen before it, the credits |
| `Loading` | a loading screen, the story film, or the world round the player still loading |
| `Playing` | in the world with the game's HUD (also with the interface hidden): the keys move the character |
| `Typing` | a text field of the game or of Kiln has the keyboard |
| `Menu` | a window is open: inventory, chest, pause menu, settings, or one of Kiln's |
| `Map` | the world map, as its own screen or as the tabbed menu's map tab |
| `Dead` | the character is dead and not back yet |
| `Unknown` | Kiln cannot tell |

`AreaLoaded` is the game's own "ready for gameplay" mark round the player: true, false, or null when Kiln cannot tell.

On a game build where Kiln has measured the screens and not the rest (the capability `ui.activity_game` is off), a text
field of the game is not seen, so the map answers `Unknown`; the tabbed menu's map tab answers `Menu`; and `AreaLoaded` is
null.

## The base the player stands in

`ClientBases` is the client's own copy of the base list: every base it knows, its box, the containers its flame altar
lists for crafting from storage, and which one the player stands in. A server mod has `Bases`.

```csharp
var where = ClientBases.Standing(out var home);
if (where == ClientBaseState.Inside)
    foreach (var chest in home!.CraftingStorage)
        Show(chest, ClientItems.Read(chest), ClientItems.ContainerName(chest));
else if (where == ClientBaseState.Outside)
    HideStorage();
```

`Standing` answers `Unknown` until the player is in a world (and for the first frame after the first call of the game);
`TryGetAll` answers false then. Both read the game's memory when called, on the game's main thread (`Client.Tick`,
`Client.Post`). `CraftingStorage` is what the altar lists: the Magic storage chests and the refilling trees and bushes
players planted. A small flame altar lists none, and ordinary chests are never listed: find those with
`ClientItems.FindInventories` and `ClientBase.InBox`. A chest the server has not sent this client reads as null: unknown,
not empty.
