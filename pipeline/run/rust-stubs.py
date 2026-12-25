#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Empty files in the place of sources that a step has not got, so that cargo can work with the manifests alone.

    rust-stubs.py write           for each package of Kiln that a manifest here names: its library, programs, build script and named
                                  tests, each only if the file is not there. An empty main() in a program and a build script,
                                  nothing in a library
    rust-stubs.py only [FILE...]  the same for these files and the named tests. Any other source that is not there is an error: a
                                  forgotten build script would otherwise be a program without its icon, and nobody would hear of it
    rust-stubs.py names           the names of Kiln's packages, one a line

Run in the folder of the workspace's Cargo.toml. Kiln's packages are the workspace's members and what they name by a path."""
import os
import sys
import tomllib


def packages(root="."):
    """[(folder, manifest)], the members first, then what they and the others name by a path."""
    with open(f"{root}/Cargo.toml", "rb") as f:
        todo = [os.path.normpath(f"{root}/{m}") for m in tomllib.load(f)["workspace"]["members"]]
    found = {}
    while todo:
        folder = todo.pop(0)
        if folder in found:
            continue
        with open(f"{folder}/Cargo.toml", "rb") as f:
            found[folder] = manifest = tomllib.load(f)
        for table in (manifest, *manifest.get("target", {}).values()):
            for kind in ("dependencies", "build-dependencies", "dev-dependencies"):
                todo += [os.path.normpath(f"{folder}/{d['path']}") for d in table.get(kind, {}).values() if isinstance(d, dict) and "path" in d]
    return list(found.items())


def tests(manifest):
    """The tests, examples and benches that a manifest names: never compiled here, but cargo asks for each of their files."""
    return {b.get("path", f"{folder}/{b['name']}.rs"): "fn main() {}\n"
            for kind, folder in (("test", "tests"), ("example", "examples"), ("bench", "benches")) for b in manifest.get(kind, ())}


def wanted(manifest):
    """{path in the package's folder: text}: what cargo compiles of it in a plain build."""
    out, package = {}, manifest["package"]
    if "lib" in manifest or package.get("autolib", True):
        out[manifest.get("lib", {}).get("path", "src/lib.rs")] = ""
    for b in manifest.get("bin", ()):
        out[b.get("path", "src/main.rs")] = "fn main() {}\n"
    # A build script without crates of its own changes nothing for the crates of others: it may stay away
    if manifest.get("build-dependencies") or isinstance(package.get("build"), str):
        out[package.get("build", "build.rs")] = "fn main() {}\n"
    return out


def write(root=".", only=None):
    """Writes the empty files, returns their paths. only: these alone, and the tests; a SystemExit names what else is not there."""
    made, missing = [], []
    for folder, manifest in packages(root):
        for path, text in {**tests(manifest), **wanted(manifest)}.items():
            file = os.path.normpath(f"{folder}/{path}")
            if os.path.lexists(file):
                continue
            if only is not None and path not in tests(manifest) and os.path.relpath(file, root) not in only:
                missing.append(os.path.relpath(file, root))
                continue
            os.makedirs(os.path.dirname(file), exist_ok=True)
            with open(file, "w", encoding="ascii") as f:
                f.write(text)
            made.append(file)
    if missing:
        sys.exit(f"rust-stubs: not among the sources of this step: {', '.join(missing)}")
    return made


if __name__ == "__main__":
    if sys.argv[1:] == ["write"]:
        print("empty in place of a source:", *write())
    elif sys.argv[1:2] == ["only"]:
        print("empty in place of a source:", *write(only=sys.argv[2:]))
    elif sys.argv[1:] == ["names"]:
        print(*(m["package"]["name"] for _, m in packages()), sep="\n")
    else:
        sys.exit(__doc__)
