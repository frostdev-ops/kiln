# SPDX-License-Identifier: MIT
"""modelcook internals: gltf (reader), geometry (normals, tangents, handedness), rendermodel (builder), validate."""
import sys
from pathlib import Path

_KFC = Path(__file__).resolve().parents[2] / "kfc"
if _KFC.is_dir() and str(_KFC) not in sys.path:
    sys.path.insert(0, str(_KFC))
_ANIMCOOK = _KFC.parent / "animcook"  # boneset.py and boneclip.py read glTF with its readers
if _ANIMCOOK.is_dir() and str(_ANIMCOOK) not in sys.path:
    sys.path.append(str(_ANIMCOOK))
