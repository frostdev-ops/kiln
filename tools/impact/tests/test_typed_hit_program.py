# SPDX-License-Identifier: MIT
"""Kiln's typed hit program (managed/services/Kiln.Abilities/TypedHits/programs, Combat.DamageOfKind, since
0.2.0-dev.33.23): the .kimp assembles to the committed .bin that Kiln.Abilities embeds, passes the linter kiln.abilities'
verifier follows, has the GUID and the variables TypedHits sets through RunProgram's configs (a 4-byte target, a 52-byte
damage setup with nothing in it until the call puts the amount in its kind's place, the hit reaction and the push-back),
and calls the game's applyDamage at the target, from the root (the attacker) with no attacker scaling. A blockable hit
(DamageOptions.Blockable) is struck by the program's own entity instead, spawned where the blow comes from, so the game's
guard check has a direction and the attacker's stats stay out of it; the game's wasBlocked answer goes into a variable
Kiln reads. No game files.

    python3 -m unittest discover -s tools/impact/tests -p 'test_typed_hit_program.py' -v
"""
import re
import sys
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parent))
sys.path.insert(0, str(HERE.parent.parent / "kfc"))

from impact import asm, catalog, disasm, lint, program as P  # noqa: E402

PROGRAMS = HERE.parents[2] / "managed" / "services" / "Kiln.Abilities" / "TypedHits" / "programs"
TYPED_CS = PROGRAMS.parent / "TypedHits.cs"
CAT = catalog.Catalog.default()
GUID = "6b696c6e-7479-7064-8000-000000000001"  # TypedHits.Program


def build():
    src = (PROGRAMS / "typed_hit.kimp").read_text()
    return asm.assemble(src, CAT, src="typed_hit.kimp")


class TypedHitProgram(unittest.TestCase):
    def test_only_the_typed_hit_program_is_there(self):
        self.assertEqual(["typed_hit"], sorted(p.stem for p in PROGRAMS.glob("*.kimp")))
        self.assertEqual(["typed_hit"], sorted(p.stem for p in PROGRAMS.glob("*.bin")))

    def test_the_committed_blob_is_the_assembled_source(self):
        self.assertEqual(P.encode(build()), (PROGRAMS / "typed_hit.bin").read_bytes(),
                         "typed_hit.bin is stale: python3 tools/impact/impact.py asm typed_hit.kimp -o typed_hit.bin")

    def test_lint_passes_with_the_guid_and_id_kiln_expects(self):
        p = build()
        self.assertEqual(GUID, str(p.guid).lower())
        self.assertEqual(P.program_id(p.guid), p.id)
        rep = lint.lint(p, CAT)
        self.assertTrue(rep.ok, [f"{f.code} {f.msg}" for f in rep.errors])
        self.assertLessEqual(max(rep.max_depth.values()), 31)

    def test_the_guid_and_the_variables_are_the_ones_TypedHits_names(self):
        cs = TYPED_CS.read_text()
        self.assertIn(f'Program = new("{GUID}")', cs)
        m = re.search(r'TargetVariable = "([^"]+)", DamageVariable = "([^"]+)",\s*ReactionVariable = "([^"]+)", PushBackVariable = "([^"]+)"', cs)
        self.assertIsNotNone(m, "TypedHits.cs names its four config variables")
        p = build()
        target, damage, reaction, push = (p.variables[p.var_index(name)] for name in m.groups())
        self.assertEqual(4, target.size)    # an EntityId
        self.assertEqual(52, damage.size)   # impact.DamageSetup: 9 floats, 4 whole numbers
        # no damage compiled in: the call's amount is the only number in it
        self.assertEqual(bytes(52), p.data[damage.offset:damage.offset + 52])
        self.assertEqual(bytes(reaction.size), p.data[reaction.offset:reaction.offset + reaction.size])  # None
        self.assertEqual(bytes(push.size), p.data[push.offset:push.offset + push.size])                  # None

    def apply_damage_args(self):
        text = disasm.disassemble(build(), CAT)
        calls = [line.strip() for line in text.splitlines() if "applyDamage(" in line]
        self.assertEqual(1, len(calls), text)
        args = [a.strip() for a in calls[0].split("applyDamage(", 1)[1].rsplit(")", 1)[0].split(",")]
        self.assertEqual(25, len(args))
        return text, args

    def test_the_hit_is_the_games_applyDamage_from_the_striker_at_the_target(self):
        text, args = self.apply_damage_args()
        self.assertEqual(["$Hit::wasBlocked", "$Striker::entityId", "$Target::value", "$Target::position"], args[0:4])
        self.assertEqual(["$Pushback::value", "$HitReaction::value", "$Hit::damageSetup"], args[12:15])
        # no attack/stamina/noise factor, no damage scale attribute (the attacker's stats do not scale it)
        self.assertEqual(["_"] * 6, args[6:12])
        # the attack category and the game's guard input, nothing else: no weapon category, material, crit or visceral input
        self.assertEqual("$AttackCategory::value", args[15])
        self.assertEqual(["_"] * 3, args[16:19])
        self.assertEqual("$CanBeBlocked::value", args[19])
        self.assertEqual(["_"] * 5, args[20:25])
        # the striker is the root (the attacker); a blockable hit takes the program's own entity instead
        self.assertEqual(["getRoot", "getSelf", "getTransform", "applyDamage"], re.findall(r"ecall\s+(\w+)\(", text))
        self.assertRegex(text, r"ecall getRoot\(\$Striker::entityId\)[^\n]*\s+pop\s+gload \$StandIn::value\s+brf \w+\s+ecall getSelf\(\$Striker::entityId\)")
        self.assertIn("dself", text)

    def test_unset_the_hit_is_as_it_was(self):
        """What the game reads of the category and the guard input when a call sets nothing: what unconnected inputs gave
        (category Other, a guard counts), and the striker is the root."""
        p = build()

        def value(name):
            v = p.variables[p.var_index(name)]
            return bytes(p.data[v.offset:v.offset + v.size])

        self.assertEqual(b"\x10", value("AttackCategory::value"))  # impact.AttackCategoryMask [Other]
        self.assertEqual(b"\x01", value("CanBeBlocked::value"))
        self.assertEqual(b"\x00", value("StandIn::value"))
        self.assertEqual(b"\x00", value("Hit::wasBlocked"))

    def test_the_guard_variables_are_the_ones_TypedHits_names(self):
        m = re.search(r'CategoryVariable = "([^"]+)", CanBeBlockedVariable = "([^"]+)",\s*StandInVariable = "([^"]+)", BlockedVariable = "([^"]+)"', TYPED_CS.read_text())
        self.assertIsNotNone(m, "TypedHits.cs names its guard variables")
        p = build()
        for name in m.groups():
            self.assertEqual(1, p.variables[p.var_index(name)].size, name)


if __name__ == "__main__":
    unittest.main()
