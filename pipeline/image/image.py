#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Kiln's build image: builds it, proves it, names it. README.md says when to use which.

  image.py digest             the digest every key holds (built.toml); says so if the recipe has changed since
  image.py build [--pin]      downloads what lock.toml names, builds, compares the contents with built.toml.
                              --pin: writes the new digest into built.toml instead of comparing
  image.py verify [--list]    reads every file of the image that is here again and compares (about half a minute).
                              --list: prints one line per file, to compare two images with diff
  image.py versions           the image's tools
  image.py known [--pin] [--keep=DIR]     builds the five known steps in it and compares their outputs with known.toml;
                              --keep: and leaves the outputs in DIR

Python 3.12, standard library, Docker with buildx. The image is private (it holds Microsoft's SDK) and never pushed."""
import concurrent.futures
import hashlib
import json
import os
import pathlib
import shutil
import subprocess
import sys
import tempfile
import time
import tomllib
import urllib.request

HERE = pathlib.Path(__file__).resolve().parent
RECIPE = ("Dockerfile", "lock.toml", "tools/contents", "tools/enter", "tools/rust-tool", "tools/versions")
STORE = pathlib.Path(os.environ.get("PIPE_STORE") or pathlib.Path.home() / "kiln-store") / "image"
AGAIN = "python3 pipeline/image/image.py build"


class ImageError(Exception):
    """The text says what is wrong, where, and what to do next."""


def read_toml(path, schema=1):
    with open(path, "rb") as f:
        d = tomllib.load(f)
    if d.get("schema") != schema:
        raise ImageError(f"{path}: format {d.get('schema')!r}, this program knows {schema}")
    return d


def recipe(here=HERE):
    """The digest of what the image is made from: path and bytes of each file of the recipe."""
    h = hashlib.sha256()
    for name in RECIPE:
        data = (here / name).read_bytes()
        h.update(f"{name} {len(data)}\n".encode() + data)
    return h.hexdigest()


def pinned(here=HERE):
    """built.toml: {recipe, contents}. Raises if the recipe was changed and the image not built and pinned again."""
    try:
        b = read_toml(here / "built.toml")
    except FileNotFoundError:
        raise ImageError(f"{here / 'built.toml'} is missing: {AGAIN} --pin on one of our runners makes it") from None
    if b["recipe"] != recipe(here):
        raise ImageError("pipeline/image has changed since the image was built (built.toml names another recipe). Build it "
                         f"on one of our runners and commit the new digest: {AGAIN} --pin")
    return b


def lock(here=HERE):
    """lock.toml, checked: each file has an address, a SHA-256 and a use; names are unique and stay inside their folder."""
    d = read_toml(here / "lock.toml")
    bad, seen = [], set()
    for f in d["file"]:
        name = f.get("name", "")
        if set(f) != {"name", "url", "sha256", "why"}:
            bad.append(f"file {name!r}: has {sorted(f)}, needs name, url, sha256, why")
        elif not f["url"].startswith("https://"):
            bad.append(f"file {name!r}: the address is not https")
        elif len(f["sha256"]) != 64 or set(f["sha256"]) - set("0123456789abcdef"):
            bad.append(f"file {name!r}: sha256 is not 64 small hex digits")
        if name in seen:
            bad.append(f"file {name!r} stands there twice")
        if not name or name.startswith("/") or ".." in pathlib.PurePosixPath(name).parts:
            bad.append(f"file {name!r}: not a path inside the download folder")
        seen.add(name)
    if "@sha256:" not in d["base"]["image"]:
        bad.append("base.image is not named by digest")
    for p in d["rust"]["part"]:
        if set(p) != {"name", "version", "commit", "pinned_in", "makes"}:
            bad.append(f"rust.part {p.get('name')!r}: has {sorted(p)}, needs name, version, commit, pinned_in, makes")
    if bad:
        raise ImageError(f"{here / 'lock.toml'}:\n  " + "\n  ".join(bad))
    return d


def run(*cmd, **kw):
    kw.setdefault("check", True)
    return subprocess.run([str(c) for c in cmd], text=True, **kw)


def docker(*args, **kw):
    """docker with its output captured; an ImageError that says what Docker said."""
    try:
        r = run("docker", *args, check=False, capture_output=True, **kw)
    except FileNotFoundError:
        raise ImageError("Docker is not installed on this machine") from None
    if r.returncode:
        raise ImageError(f"docker {' '.join(map(str, args[:3]))}: {r.stderr.strip() or 'exit ' + str(r.returncode)}")
    return r.stdout


# ---------------------------------------------------------------- the image on this machine

def tag(contents):
    return f"kiln-build:{contents[:16]}"


def ready(here=HERE):
    """The image of built.toml on this machine: (image ID, contents, {tool: version}). It has been read whole and compared
    once since it came here; the record of that is kept by image ID, which Docker makes from the layers' own digests."""
    b = pinned(here)
    try:
        found = json.loads(docker("image", "inspect", tag(b["contents"])))[0]["Id"]
    except ImageError as e:
        if "No such image" not in str(e):
            raise
        raise ImageError(f"the build image {tag(b['contents'])} is not on this machine: {AGAIN}, or docker load it from a "
                         "machine that has it") from None
    try:
        rec = json.loads((STORE / f"{found.removeprefix('sha256:')}.json").read_text())
    except (FileNotFoundError, ValueError):
        rec = verify(found)
    if rec["contents"] != b["contents"]:
        raise ImageError(f"the image {tag(b['contents'])} on this machine holds other files than built.toml says "
                         f"({rec['contents'][:16]}): docker image rm {tag(b['contents'])}, then {AGAIN}")
    return found, b["contents"], rec["versions"]


def inside(image, *cmd, **kw):
    """Runs one of the image's own programs, as root (it reads every file), without a network and without any mount."""
    return docker("run", "--rm", "--network", "none", "--read-only", "--entrypoint", cmd[0], image, *cmd[1:], **kw)


def verify(image):
    """Reads the whole image and keeps what it found under the image's ID."""
    contents = inside(image, "/usr/local/lib/kiln/contents").strip()
    versions = dict(x.split(" ", 1) for x in inside(image, "/bin/cat", "/etc/kiln-image/versions.txt").splitlines())
    rec = {"contents": contents, "versions": versions, "checked": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime())}
    STORE.mkdir(parents=True, exist_ok=True)
    path = STORE / f"{image.removeprefix('sha256:')}.json"
    tmp = path.with_suffix(f".{os.getpid()}.tmp")
    tmp.write_text(json.dumps(rec, indent=1) + "\n")
    tmp.rename(path)
    return rec


# ---------------------------------------------------------------- building it

def fetch(files, folder):
    """Downloads into the store (by SHA-256: a file that is there is not fetched again) and links them into folder."""
    dl = STORE / "dl"
    dl.mkdir(parents=True, exist_ok=True)

    def one(f):
        have = dl / f["sha256"]
        for attempt in range(3):
            if have.exists():
                with open(have, "rb") as h:
                    if hashlib.file_digest(h, "sha256").hexdigest() == f["sha256"]:
                        break
                have.unlink()
            tmp = dl / f"{f['sha256']}.{os.getpid()}.tmp"
            try:
                req = urllib.request.Request(f["url"], headers={"User-Agent": "curl/8"})
                with urllib.request.urlopen(req, timeout=60) as r, open(tmp, "wb") as w:
                    shutil.copyfileobj(r, w, 1 << 20)
                with open(tmp, "rb") as h:
                    got = hashlib.file_digest(h, "sha256").hexdigest()
                if got != f["sha256"]:
                    raise ImageError(f"{f['name']}: {f['url']} gives a file with SHA-256 {got}, lock.toml says "
                                     f"{f['sha256']}. Somebody replaced it: find out who before you change lock.toml")
                tmp.rename(have)
            except OSError as e:
                if attempt == 2:
                    raise ImageError(f"{f['name']}: cannot download {f['url']}: {e}") from None
                time.sleep(3 * (attempt + 1))
            finally:
                tmp.unlink(missing_ok=True)
        to = folder / f["name"]
        to.parent.mkdir(parents=True, exist_ok=True)
        os.link(have, to)

    with concurrent.futures.ThreadPoolExecutor(8) as pool:
        for done in [pool.submit(one, f) for f in files]:
            done.result()


def context(d, folder):
    """The build context "dl": the files of lock.toml under their names, and what is written from it."""
    fetch(d["file"], folder)
    (folder / "rust-parts.txt").write_text("".join(f"{p['name']} {p['version']} {p['commit']}\n" for p in d["rust"]["part"]))
    for f in d["file"]:  # rustup asks its server for the sum of a release's manifest first
        if f["name"].startswith("rust/dist/channel-rust-"):
            (folder / f"{f['name']}.sha256").write_text(f"{f['sha256']}  {pathlib.PurePosixPath(f['name']).name}\n")


def build(pin=False, jobs=None):
    d, r = lock(), recipe()
    want = None if pin else pinned()["contents"]
    jobs = jobs or int(os.environ.get("PIPE_CORES") or os.cpu_count() or 4)
    STORE.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=STORE) as tmp:  # beside the downloads: they are linked, not copied
        t0 = time.monotonic()
        context(d, pathlib.Path(tmp))
        t1 = time.monotonic()
        print(f"image: {len(d['file'])} files of lock.toml are here and right ({t1 - t0:.0f} s)", flush=True)
        name = f"kiln-build:recipe-{r[:16]}"
        try:
            run("docker", "buildx", "build", "--load", "--platform", "linux/amd64", "--progress", "plain", "--provenance", "false",
                "--build-arg", f"BASE={d['base']['image']}", "--build-arg", f"APT_SNAPSHOT={d['base']['apt_snapshot']}",
                "--build-arg", f"JOBS={jobs}", "--build-context", f"dl={tmp}", "--build-context", f"tools={HERE / 'tools'}",
                "--label", f"kiln.image.recipe={r}", "--tag", name, "-f", HERE / "Dockerfile", HERE / "tools")
        except subprocess.CalledProcessError as e:
            raise ImageError(f"docker buildx build ended with {e.returncode}: the failed step is in the output above") from None
    image = json.loads(docker("image", "inspect", name))[0]
    print(f"image: built in {time.monotonic() - t1:.0f} s, {image['Size'] / 1e9:.1f} GB", flush=True)
    rec = verify(image["Id"])
    print("\n".join(f"image: {k} {v}" for k, v in rec["versions"].items()))
    print(f"image: contents {rec['contents']}")
    if pin:
        (HERE / "built.toml").write_text(
            "# Written by image.py build --pin; not by hand. contents is the digest that every key of a sealed step holds.\n"
            f'schema = 1\nrecipe = "{r}"\ncontents = "{rec["contents"]}"\n')
        print("image: written into built.toml: commit it")
    elif rec["contents"] != want:
        raise ImageError(f"this build gave other files than built.toml says ({want[:16]}). Compare the two images: "
                         "image.py verify --list on both machines, then diff. If the change is wanted: build --pin")
    docker("tag", image["Id"], tag(rec["contents"]))
    print(f"image: ready as {tag(rec['contents'])} ({image['Id']})")


def main(argv):
    keep = next((a.removeprefix("--keep=") for a in argv[1:] if a.startswith("--keep=")), None) if argv[:1] == ["known"] else None
    cmd, flags = (argv[0] if argv else ""), {a for a in argv[1:] if keep is None or not a.startswith("--keep=")}
    allowed = {"digest": set(), "build": {"--pin"}, "verify": {"--list"}, "versions": set(), "known": {"--pin"}}
    if cmd not in allowed or flags - allowed[cmd]:
        print(__doc__, file=sys.stderr)
        return 4
    try:
        if cmd == "digest":
            print(pinned()["contents"])
        elif cmd == "build":
            build(pin="--pin" in flags)
        elif cmd == "versions":
            print("\n".join(f"{k} {v}" for k, v in ready()[2].items()))
        elif cmd == "known":
            ready()  # says what is missing before anything starts
            sys.path.insert(0, str(HERE / "known"))
            import known
            return known.main(pin="--pin" in flags, keep=keep)
        elif cmd == "verify":
            b = pinned()
            image = json.loads(docker("image", "inspect", tag(b["contents"])))[0]["Id"]
            if "--list" in flags:
                print(inside(image, "/usr/local/lib/kiln/contents", "--list"), end="")
                return 0
            got = verify(image)["contents"]
            if got != b["contents"]:
                raise ImageError(f"{tag(b['contents'])} holds other files than built.toml says: {got}")
            print(f"image: {tag(got)} is what built.toml says")
    except ImageError as e:
        print(f"image: {e}", file=sys.stderr)
        return 3 if cmd != "digest" else 4
    return 0


if __name__ == "__main__":
    sys.modules["image"] = sys.modules["__main__"]  # known.py and seal.py import this file: one ImageError, not two
    sys.exit(main(sys.argv[1:]))
