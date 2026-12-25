#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Writes the game's own type tables (sigdb/types/<side>/<sha>.json) as C++ arrays for a host test, so that production code
that looks types, fields and enum values up by name runs against what the game really has.

    types_inc.py <repo> <out.inc> <qualified type>...

Every dump that has the first type is written (older partial dumps are left out), with everything those types reach."""
import json
import pathlib
import sys


def closure(types: dict, roots: list[str]) -> list[str]:
    seen, todo = [], [r for r in roots if r in types]
    known = set(todo)
    while todo:
        t = types[todo.pop()]
        seen.append(t["qualifiedName"])
        for name in [t.get("inner")] + [f["type"] for f in t.get("fields", [])]:
            if name in types and name not in known:
                known.add(name)
                todo.append(name)
    return seen


def main() -> int:
    repo, out, roots = pathlib.Path(sys.argv[1]), pathlib.Path(sys.argv[2]), sys.argv[3:]
    lines, builds = [], []
    for path in sorted(repo.glob("sigdb/types/*/*.json")):
        types = {t["qualifiedName"]: t for t in json.loads(path.read_text())["types"]}
        if roots[0] not in types:
            continue
        names = closure(types, roots)
        index = {n: i for i, n in enumerate(names)}
        b = len(builds)
        rows = []
        for i, n in enumerate(names):
            t = types[n]
            fields, values = t.get("fields", []), t.get("values", [])
            if fields:
                body = ", ".join(f'{{"{f["name"]}", {f["offset"]}, {index.get(f["type"], -1)}}}' for f in fields)
                lines.append(f"const Field f{b}_{i}[] = {{{body}}};")
            if values:
                body = ", ".join(f'{{"{v["name"]}", {v["value"]}ll}}' for v in values)
                lines.append(f"const Value v{b}_{i}[] = {{{body}}};")
            rows.append(f'{{"{n}", {t["kind"]}, {t["size"]}, {len(fields) or len(values)}, {index.get(t.get("inner"), -1)}, '
                        f'{f"f{b}_{i}" if fields else "nullptr"}, {f"v{b}_{i}" if values else "nullptr"}}}')
        lines.append(f"KilnType t{b}[] = {{" + ",\n    ".join(rows) + "};")
        builds.append(f'{{"{path.parent.name}/{path.stem[:12]}", t{b}, std::size(t{b})}}')
    if not builds:
        print(f"no type dump in {repo} has {roots[0]}", file=sys.stderr)
        return 1
    lines.append("const Build kBuilds[] = {" + ", ".join(builds) + "};")
    out.write_text("\n".join(lines) + "\n")
    return 0


if __name__ == "__main__":
    sys.exit(main())
