# SPDX-License-Identifier: MIT
"""The names of the player character's bones, as `kiln skeleton player` writes them, and the groups a mod can name instead
of single bones. The C# side is Kiln.Visuals/Bones/BodyBoneNames.cs: the same table, and a test compares the two."""
import re

JOINTS = 102
WORDS = {1: "Pelvis", 3: "KneeL", 5: "FootL", 7: "KneeR", 9: "FootR", 15: "Chest", 17: "Head", 44: "HandPalmL", 64: "HandL", 66: "Block", 67: "ArmL", 74: "HandPalmR", 94: "HandR"}
GROUPS = {
    "Hips": (1,),
    "Spine": (10, 11, 12, 13, 14, 15, 98, 99),
    "Shoulders": (39, 69),
    "Neck": (16,),
    "Head": (17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31, 32, 33, 34, 35, 36, 37, 38),
    "ArmL": (40, 41, 42, 43, 67, 68),
    "ArmR": (70, 71, 72, 73, 96, 97),
    "HandL": (44, 45, 46, 47, 48, 49, 50, 51, 52, 53, 54, 55, 56, 57, 58, 59, 60, 61, 62, 63, 64, 65, 66),
    "HandR": (74, 75, 76, 77, 78, 79, 80, 81, 82, 83, 84, 85, 86, 87, 88, 89, 90, 91, 92, 93, 94, 95),
    "LegL": (2, 3, 4),
    "LegR": (6, 7, 8),
    "FootL": (5,),
    "FootR": (9,),
}
BOTH_SIDES = {"Arms": ("ArmL", "ArmR"), "Hands": ("HandL", "HandR"), "Legs": ("LegL", "LegR"), "Feet": ("FootL", "FootR")}


def name(joint):
    """j17 -> "j17_Head"."""
    return f"j{joint}_{WORDS[joint]}" if joint in WORDS else f"j{joint}"


def joints(text):
    """The joints a name stands for: one bone ("j17", "j17_Head") or a group ("Head", "Legs", "Body"). None: no such name."""
    m = re.fullmatch(r"j(0|[1-9][0-9]{0,2})(?:_(\w+))?", text, re.ASCII)
    if m:
        j = int(m[1])
        return [j] if j < JOINTS and (m[2] is None or m[2] == WORDS.get(j)) else None
    if text == "Body":
        return sorted(j for g in GROUPS.values() for j in g)
    if text in BOTH_SIDES:
        return sorted(j for g in BOTH_SIDES[text] for j in GROUPS[g])
    return list(GROUPS[text]) if text in GROUPS else None
