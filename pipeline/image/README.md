# The build image and the seal

One Linux image holds every compiler that Kiln's build needs, for Linux and for Windows files. A step that makes something
runs in it with only the files it declares, without a network, under limits of its own. So a stored result can be trusted:
what a step did not declare was not there, and what it was built with stands in its key.

The image is **private**: it holds Microsoft's CRT and Windows SDK. Everybody can build it for themselves from this folder;
it is never pushed to a registry.

| File | |
|---|---|
| `lock.toml` | every download with its address and SHA-256, the base image, the day of Ubuntu's package archive, the Rust of each part |
| `Dockerfile` | how they are put together |
| `tools/` | programs inside the image: `enter` (a container's first process), `rust-tool` (`cargo`, `rustc`, `rustdoc`), `versions`, `contents` |
| `built.toml` | the digest of the finished image. Written by `image.py build --pin` |
| `known/` | five small steps, one for each toolchain, and the bytes they have to make |
| `image.py` | builds, checks and names the image |
| `tools/pipe/seal.py` | runs one step in it |

## Commands

```
python3 pipeline/image/image.py build           builds the image here and compares it with built.toml (docker with buildx; 25 GB of free disk)
python3 pipeline/image/image.py known           the five known steps: the same bytes as in known.toml?
python3 pipeline/image/image.py versions        its tools
python3 tools/pipe/seal.py --src 'native/**' --out /tmp/x pipeline/run/some-step.sh        one script, sealed, by hand
python3 tools/pipe/seal.py --whole pipeline/run/some-step.sh        ... with everything in view: names each file it reads undeclared
python3 tools/pipe/seal.py pipeline/run/bench.sh                    how fast this machine is
```
Downloads and records lie in `~/kiln-store/image` (`PIPE_STORE`).

## Which digest

An image's own ID holds times, so two builds of the same recipe never have the same one. `built.toml` therefore names the
**contents**: the SHA-256 over path, mode, owner and SHA-256 of every file in the image. That digest is in the key of every
sealed step, and it can be read without Docker. An image is read whole and compared once when it comes to a machine.

## Changing something

1. Change `lock.toml` (or the Dockerfile). A new Rust is a manifest, `rustc`, `cargo` and two `rust-std`; take the sums from the
   manifest. The versions in `tools/release/` have to agree as long as releases are built that way too; a test compares them.
2. `image.py build --pin` and `image.py known --pin` on one of our runners. Commit `built.toml` and `known/known.toml`.
3. `image.py build` and `image.py known` on a second one: both have to agree without `--pin`.

Every key changes with the image, so everything is built anew once.

**Why the SDK is one of October 2026:** releases up to 33.33 were built with the files of Visual Studio 17.14.44. Microsoft's
current list gives others under the same SDK number, so the list itself is pinned. Its two lists (`manifest_17.json`,
`pkg_manifest_….vsman`) are the first two entries of the SDK in `lock.toml`.

**Rust.** There is no default version, because one default once built a part with the wrong compiler. `cargo` takes the
`rust-toolchain.toml` of the folder it is started in, or above it; where there is none, the step sets `KILN_RUST` to a part of
`lock.toml`. All versions are in the image, and the image is in the key; a part's own `rust-toolchain.toml` is one of its declared
files, so that is in the key too.
`pipeline/run/third-party-compiler.py PART=FILE` reads the compiler's commit out of the finished files and compares it with the part's.

## In a step

| | |
|---|---|
| `/k/src` `/k/dep/<step>` `/k/in/<name>` | declared files, read only; the step starts in `/k/src` |
| `/k/out` | its outputs; they belong to the user who started the engine |
| `/k/cache/<name>` | its object caches |
| `/tmp`, `$HOME` | empty, gone afterwards. Everything else is read only |

Paths are the same on every machine, so a path in a binary is too. The **user's number** is not: write archives with
`--owner=0 --group=0`. A file keeps the time of its checkout: do not let a time get into an output. **Windows Rust** programs differ
from build to build unless they are linked with `/Brepro` and `pipeline/run/rust-link.py` (it says why); `known/rust-windows` shows how.
`PIPE_MARK`, which is another one in every try, is therefore not in the step's environment.

A step that reads a file it does not declare fails, and the log says which file the repository has. When the engine runs a red
step once more with the whole repository in view, each file that it opens is noted by `strace`; if it is green then, the
undeclared ones are the result's message: a file of an input folder as `NAME:path`, a file of a submodule with its own path (the step
declares the submodule).

When the step's own command ends, everything it started ends with the container. The same happens when it is stopped, runs into
a limit, or the engine dies: the container's first process holds a pipe to the engine and ends when that closes. An engine that takes
over the run waits for that (`Limits.alive` stays locked as long as the container lives) and ends what is left by its label:
`docker ps -a --filter label=kiln.run=<mark>`.
