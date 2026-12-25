# SPDX-License-Identifier: MIT
# Makes the fixtures of body_regions_test.cpp: a made-up head as the game keeps a model (resource + renderData blob, two LODs
# of one vertex group, one blend shape of its own) and the two region files tools/modelcook/cook/region.py writes for it.
# No game data. From the repository root: python3 -I native/services/visuals/tests/data/make_body_regions.py [out directory]
import os
import sys

sys.path.insert(0, "tools/modelcook/tests")
import test_region as T  # noqa: E402  (it puts modelcook and kfc on the path)
from cook import region as RG, rendermodel as RM  # noqa: E402
from kfc import mesh as M  # noqa: E402


def prim(step):
    p = T.ball(step=step, lat=16, lon=24)
    p["morphs"] = {"Female": [(0.0, 0.01, 0.0) if i % 7 == 0 else (0.0, 0.0, 0.0) for i in range(len(p["positions"]))]}
    return dict(RM.prepare(p), material_slot=0)


out = sys.argv[1] if len(sys.argv) > 1 else os.path.dirname(os.path.abspath(__file__))
desc, blob = RM.build([[prim(1)], [prim(2)]], [T.MATERIAL], T.TW.BASE, "head", None,
                      skin={"hierarchy": T.HIERARCHY, "hierarchyJointCount": 102, "globalScale": 1.0}, morphs=["Female"])
model = M.RenderModel(guid=T.HEAD_A, desc=desc, data=blob)
assert len({x["vertexDataByteOffset"] for x in desc["meshes"]}) == 1, "the two LODs share their vertices"
files = {"body_regions_head.model": RM.encode(T.TW.TYPES, desc), "body_regions_head.blob": blob}
for name, spec in (("sides", dict(volumes=[T.SIDES])),
                   ("top", dict(volumes=[{"center": [0.0, 1.8, 0.0], "radii": [0.05, 0.03, 0.05]}]))):
    region = T.parsed(name=name, **spec)
    patch = RG.patch(model, region, T.hierarchy())
    assert not isinstance(patch, str), patch
    files[f"body_regions_head_{name}.region"] = RG.encode(T.HEAD_A, region.shape_id(), model, patch)
for name, data in files.items():
    with open(os.path.join(out, name), "wb") as f:
        f.write(data)
    print(name, len(data))
