#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Runs a command in a container without a network, with this machine's own programs: a lab's server runs mods and the programs of the last release, and none
of them has anything to look for outside, nor in the folders of the release that is built beside it.

  no-net.py COMMAND [ARG]...

It sees /usr, /etc and /opt of this machine, read-only; of the step its sources and what it depends on, read-only; and it writes only into the folder that
holds both the store's parts and the step's own files (one mount for both: the lab links files from one to the other), the step's outputs and its report.
Without Docker's --init: that program would have to go into /sbin, which is this machine's.
It ends with the command's exit code, and with 3 when Docker could not start it. Nothing in the container outlives this program, however it ends."""
import importlib.util
import json
import os
import signal
import subprocess
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
PROGRAMS = ("/usr", "/etc", "/opt")
NOT_STARTED = 125   # what `docker run` ends with when there was no container


def images():
    spec = importlib.util.spec_from_file_location("image", f"{HERE}/../image/image.py")
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


def inside(path, folder):
    return path == folder or path.startswith(folder.rstrip("/") + "/")


def mounts(env, cwd):
    """[(folder, whether it is read-only)], the wide ones first. No folder is named twice, and none that lies in one that may be written."""
    parts = env.get("PIPE_PARTS") or os.path.expanduser(env.get("PIPE_STORE") or "~/kiln-store")
    own = env["TMPDIR"] if env.get("PIPE_PARTS") else os.path.expanduser(env.get("PIPE_RUNS") or "~/kiln-runs")
    both = os.path.commonpath([os.path.realpath(parts), os.path.realpath(own)])
    if both.count("/") < 2:   # "/", "/home": that is no folder of a build
        raise SystemExit(f"no-net: the store ({parts}) and the step's own folder ({own}) have only {both} in common, and files are linked between them: set PIPE_STORE and "
                         "PIPE_RUNS to folders beside each other")
    out = [(both, False)]
    for name, readonly in (("PIPE_OUT", False), ("PIPE_REPORT", False), ("PIPE_SRC", True), ("PIPE_DEP", True), ("PIPE_IN", True), ("", True)):
        at = os.path.realpath(env[name] if name in env else cwd if not name else both)
        at = os.path.dirname(at) if name == "PIPE_REPORT" and name in env else at
        if not any(inside(at, folder) for folder, _ in out):
            out.append((at, readonly))
    return out


def command(words, image, name, env, cwd, parent=()):
    """`docker run` for these words."""
    ram = env.get("PIPE_RAM_GB")
    cmd = ["docker", "run", "--rm", "--interactive", "--pull", "never", "--name", name, "--label", f"kiln.run={env.get('PIPE_MARK', '').rpartition('-')[0]}",
           "--network", "none", "--hostname", "lab", "--log-driver", "none", "--ulimit", "nofile=65536:65536", *parent, *(["--memory", f"{ram}g"] if ram else []),
           "--read-only", "--cap-drop", "ALL", "--security-opt", "no-new-privileges", "--user", f"{os.getuid()}:{os.getgid()}", "--workdir", cwd,
           "--shm-size", "2g", "--tmpfs", "/tmp:exec,mode=1777"]   # Wine keeps what its programs share in /dev/shm: with Docker's own 64 MB the game dies
    if os.path.exists("/dev/ntsync"):
        cmd += ["--device", "/dev/ntsync"]
    for folder in PROGRAMS:
        cmd += ["--mount", f"type=bind,src={folder},dst={folder},readonly"]
    for folder, readonly in mounts(env, cwd):
        if "," in folder:
            raise SystemExit(f"no-net: {folder}: Docker cannot mount a path with a comma")
        cmd += ["--mount", f"type=bind,src={folder},dst={folder}" + (",readonly" if readonly else "")]
    for k in sorted(env):
        cmd += ["--env", k]   # the value comes from this program's own environment: no command line shows it
    return [*cmd, "--env", f"HOME={env.get('TMPDIR') if env.get('PIPE_PARTS') else '/tmp'}", "--entrypoint", "bash", image,
            os.path.normpath(f"{HERE}/../../tools/release/linux-build/ends-with-caller.sh"), *words]


def main(words):
    if not words:
        raise SystemExit(__doc__)
    signal.signal(signal.SIGTERM, lambda *_: sys.exit(143))
    image = images()
    try:
        at, parent = image.ready()[0], image.cgroup_parent()
        held = image.hold(at)   # nobody removes it meanwhile
    except image.ImageError as exc:
        print(f"no-net: {exc}", file=sys.stderr)
        return 3
    name = f"kiln-lab-{os.urandom(6).hex()}"
    read, write = os.pipe()   # the container lives as long as this program holds the other end
    env = dict(os.environ)
    try:
        code = subprocess.run(command(words, at, name, env, os.getcwd(), parent), stdin=read, env=env).returncode
    finally:
        os.close(write)
        subprocess.run(["docker", "rm", "-f", name], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    if code == NOT_STARTED:
        print("no-net: Docker did not start the container (above)", file=sys.stderr)
        if path := env.get("PIPE_REPORT"):
            with open(path, "w", encoding="utf-8") as f:
                json.dump(dict(verdict="INFRA", message="Docker did not start the lab's container, see the log"), f)
        return 3
    del held
    return code


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
