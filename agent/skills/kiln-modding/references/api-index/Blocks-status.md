# Blocks (Kiln.Blocks): status

## StatusHold `0.2.56` — What Kiln keeps for one holder of a status with a shield or a stun (`Blocks.StatusOn`).
- `StatusHold(int? ShieldLeft, bool Held)`
- `Held { get; init; } -> bool` — A stun's hold is in place: for a creature, a Kiln.CreatureControl hold (the broker admitted it; the body stands once...
- `ShieldLeft { get; init; } -> int?` — What is left of its `StatusBlock.Absorbs` pool; null for a status with no shield.
