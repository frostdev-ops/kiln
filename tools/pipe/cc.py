#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""A compiler launcher with an object cache, for clang-cl (Kiln's DLLs) and g++ or clang++ (its native tests).

    cc.py COMPILER ARG…           runs that compile, or takes its object from the cache. For CMake:
                                  CMAKE_CXX_COMPILER_LAUNCHER="python3;-IS;…/cc.py"
    cc.py --sum LOG               what the calls in LOG did, as JSON
    cc.py --trim GB               drops the objects that were not used for the longest time, until the cache is that small

    CC_CACHE   the cache's folder. Without it every call just runs the compiler
    CC_FIXED   folders, with ":" between them, whose files need no look, because the cache's own name says what is in them (/opt in the
               build image: a step's cache lies under the image's digest)
    CC_LOG     a file that gets a line for each call
    PIPE_CORES or CMAKE_BUILD_PARALLEL_LEVEL: no more compilers than that at once, whoever starts them, as far as they share TMPDIR

A unit is the compiler (its content), the arguments as they stand, the folder it runs in and the environment values that the compiler
reads. For each unit the cache holds the last few results, and with each the compiler's own list of the files it read (-MD),
with their SHA-256. A result counts only while
  - every file on that list still has the same bytes. So also a change in a comment compiles again: line numbers and the
    checksums of the sources are in the debug information;
  - no file has appeared that the compiler would have found first: for every #include, the places where it looks before the one where
    it found the file; and what __has_include asked for is there, or not there, as it was.
Not kept, but compiled each time: what asks for the time of day (__DATE__), what includes a file by the value of a macro (unless an option
gives it: -DCONFIG="x.h"), calls with options that read or write more files than these lists say (PASS_GNU, PASS_CL), and a file that
changed while it was compiled. A result is an object with the messages that belonged to it; its bytes are checked before they are used."""
import fcntl
import hashlib
import json
import os
import re
import shutil
import subprocess
import sys
import time

FORMAT = 1
KEEP = 4             # results for each unit
TICK = 10_000_000    # nanoseconds by which a file's time may be behind the clock
# what the compilers read from the environment
ENV = ("CL", "_CL_", "INCLUDE", "EXTERNAL_INCLUDE", "CPATH", "C_INCLUDE_PATH", "CPLUS_INCLUDE_PATH", "CCC_OVERRIDE_OPTIONS", "GCC_EXEC_PREFIX",
       "COMPILER_PATH", "LANG", "LANGUAGE", "LC_ALL", "LC_CTYPE", "LC_MESSAGES", "DEPENDENCIES_OUTPUT", "SUNPRO_DEPENDENCIES", "GCC_COMPARE_DEBUG", "CLANG_NO_DEFAULT_CONFIG")
# options with more inputs or outputs than an object and the list of read files
MORE = (r"save-temps|gsplit-dwarf|ftime-trace|ftest-coverage|-coverage|fprofile|fauto-profile|fplugin|fmodule|fpch|include-pch|emit-|fsyntax-only|dump|"
        r"fdump|aux-info|specs|wrapper|imacros|fsanitize-|fembed|foptimization-record|fsave-optimization-record|fdiagnostics-format|###")
PASS_GNU = re.compile(rf"@|--config|-(?:E$|S$|M|{MORE})")
PASS_CL = re.compile(rf"@|--config|[-/](?:Y[cu]|F[pAaRrx]|P$|EP?$|ifc|sourceDependencies|analyze|exportHeader|headerUnit|reference|scanDependencies|"
                     rf"showIncludes)|(?:[-/]clang:)?-(?:{MORE})|[-/]clang:-(?:E$|S$|M)")
BY_ITSELF = ("stdc-predef.h",)  # what gcc includes without being told
SOURCES = (".cpp", ".cc", ".cxx", ".c")
# the folders that are searched, in this order: iquote (only for "x"), I, then the systems' own
SEARCH = re.compile(r"(?:[-/]clang:-|[-/])(I|imsvc|external:I|isystem|iquote|idirafter)(.*)", re.S)
ORDER = {"iquote": 0, "I": 1, "external:I": 2, "isystem": 2, "imsvc": 3, "idirafter": 4}
INCLUDE = re.compile(rb"(?m)^[ \t]*#[ \t]*(?:include|include_next|import)\b[ \t]*(?:(\"[^\"\n]+)\"|(<[^>\n]+)>|([A-Za-z_]\w*)|([/\\$\x80-\xff?]))")
HAS_INCLUDE = re.compile(rb"__has_include(?:_next)?\b(?:\s*\(\s*(\"[^\"\n]+|<[^>\n]+)[>\"]\s*\))?")
ASKS_IF_KNOWN = re.compile(rb"(?:defined\s*\(?|#\s*ifn?def)\s*__has_include(?:_next)?\b")
CLOCK = re.compile(rb"\b(?:__DATE__|__TIME__|__TIMESTAMP__)\b")
DEFINED = re.compile(r"(?:[-/]clang:)?[-/]D([A-Za-z_]\w*)=(\"[^\"\\]+)\"")   # not <x.h>: x may be a macro itself
EMBED = re.compile(rb"(?m)^\s*#\s*embed\b|\b__has_embed\b")


class Call:
    """One compile of one source: cmd runs it, obj and dep are the files it writes. search: [(folder, only for "x")]. stack: whether "x" is
    also looked for beside the files that include the one it stands in, as Microsoft's compiler does. why: the reason not to look into
    the cache. unit: the arguments that its key is made of."""

    def __init__(self, cmd, source, obj, dep, search, stack=False, why="", unit=None):
        self.cmd, self.source, self.obj, self.dep, self.search, self.stack, self.why = cmd, source, obj, dep, search, stack, why
        self.unit = unit or cmd


def folders(args):
    found, rest = [], iter(args)
    for a in rest:
        m = SEARCH.fullmatch(a)
        if m:
            found.append((ORDER[m[1]], (m[2] or next(rest, "")).rstrip("/")))
    return [(d, order == 0) for order, d in sorted(found, key=lambda x: x[0]) if d]


def cl_call(compiler, args):
    objs = [a[3:] for a in args if a[:3] in ("/Fo", "-Fo")]
    deps = [a[len("/clang:-MF"):] for a in args if a[1:].startswith("clang:-MF")]
    rest = [a for a in args if not a[1:].startswith(("clang:-MF", "clang:-MD", "clang:-MT"))]
    # a source can look like an option here ("/src/a.cpp"), so it is found first
    sources = [a for a in rest if a.lower().endswith(SOURCES) and not a.startswith("-") and a[:3] != "/Fo"]
    why = next((f"option {a}" for a in rest if a not in sources and PASS_CL.match(a)), "")
    if len(sources) != 1 or len(objs) != 1 or not objs[0] or objs[0].endswith(("/", "\\")) or not any(a in ("/c", "-c") for a in args):
        why = why or "not one source into one object"
    if len(deps) != 1 or not any(a[1:] == "clang:-MD" for a in args):
        why = why or "no list of the files it reads (/clang:-MD /clang:-MF…)"
    return Call([compiler, *args], (sources or [""])[0], (objs or [""])[0], (deps or [""])[0], folders(rest), True, why)


VALUE = {"-I", "-D", "-U", "-include", "-isystem", "-iquote", "-idirafter", "-Xlinker", "-L", "-l", "-Xclang", "-target", "-T", "-u", "-z",
         "-Xassembler", "-Xpreprocessor", "-arch", "-framework", "-imultilib", "-isysroot", "-iprefix", "-iwithprefix", "-iwithprefixbefore"}


def gnu_calls(compiler, args, tmp):
    """(the compiles, one per source, the link or None, the reason why the whole must run as it is)"""
    flags, link, sources, out, i = [], [], [], "", 0
    while i < len(args):
        a = args[i]
        if a in ("-x", "-") or PASS_GNU.match(a):
            return [], None, f"option {a}"
        if a == "-o":
            out = args[i + 1]
            i += 2
            continue
        if a in VALUE:
            (link if a in ("-Xlinker", "-L", "-l", "-T", "-u", "-z") else flags).extend(args[i:i + 2])
            i += 2
            continue
        if not a.startswith("-") and a.endswith(SOURCES):
            link.append(len(sources))
            sources.append(a)
        elif not a.startswith("-") or a.startswith(("-Wl,", "-l", "-L")):
            link.append(a)
        elif a != "-c":
            flags.append(a)
        i += 1
    only = "-c" in args
    if not sources or only and (len(sources) > 1 or any(isinstance(x, str) for x in link)):
        return [], None, "not one source into one object"
    search = folders(flags)
    calls = []
    for n, s in enumerate(sources):
        obj = (out or os.path.basename(s).rpartition(".")[0] + ".o") if only else f"{tmp}/{n}.o"
        # g++ does not write the object's name into it, clang-cl does
        unit = [compiler, *flags, "-c", s]
        calls.append(Call([*unit, "-o", obj, "-MD", "-MF", f"{tmp}/{n}.d"], s, obj, f"{tmp}/{n}.d", search, unit=unit))
    if only:
        return calls, None, ""
    return calls, [compiler, *flags, *(calls[x].obj if isinstance(x, int) else x for x in link), *(["-o", out] if out else [])], ""


# ---------------------------------------------------------------- files

class Files:
    """What is in a file, asked once per change of it: kept below TMPDIR for the other calls of the same build."""

    def __init__(self, tmp):
        self.memo = f"{tmp}/files"
        os.makedirs(self.memo, exist_ok=True)
        self.fixed = tuple(p.rstrip("/") + "/" for p in os.environ.get("CC_FIXED", "").split(":") if p)
        self.lists = {}

    def is_fixed(self, path):
        return bool(self.fixed) and path.startswith(self.fixed) and "/../" not in path

    def look(self, path):
        """{"sha", "names": what it includes, "asks": what it asks for with __has_include (each with its " or < in front), "macros": what stands
        in place of a name in an #include, "odd": why its units cannot be kept} or None if it is not there."""
        try:
            s = os.stat(path)
        except OSError:
            return None
        mark = [os.path.abspath(path), s.st_size, s.st_mtime_ns, s.st_ctime_ns, s.st_ino]
        memo = f"{self.memo}/{hashlib.sha256(mark[0].encode('utf-8', 'surrogateescape')).hexdigest()}"
        try:
            with open(memo, encoding="utf-8") as f:
                had, info = json.load(f)
            if had == mark:
                return info
        except (OSError, ValueError):
            pass
        try:
            with open(path, "rb") as f:
                data = f.read()
        except OSError:
            return None
        info = {"sha": hashlib.sha256(data).hexdigest(), "names": [], "asks": [], "macros": [], "odd": ""}
        if len(data) < 32 << 20 and b"\0" not in data[:4096]:
            known = len(ASKS_IF_KNOWN.findall(data))
            found, asked = INCLUDE.findall(data), HAS_INCLUDE.findall(data)
            info["names"], info["asks"], info["macros"] = (sorted({x.decode("utf-8", "surrogateescape") for x in xs if x})
                                                           for xs in ([a or b for a, b, _, _ in found], asked, [m for _, _, m, _ in found]))
            if sum(1 for x in asked if not x) > known:
                info["odd"] = "__has_include with a name that is not written out"
            elif any(other for _, _, _, other in found):
                info["odd"] = "#include with a name that is not written out"
            elif CLOCK.search(data):
                info["odd"] = "it asks for the time"
            elif EMBED.search(data):
                info["odd"] = "#embed"
        # changed within the last moments, so perhaps again without a new time: not remembered
        if time.time_ns() - max(s.st_mtime_ns, s.st_ctime_ns) > 5 * TICK:
            write(memo, json.dumps([mark, info]).encode("utf-8", "surrogateescape"))
        return info

    def exists(self, folder, name):
        """folder/name, mostly answered from one listing per folder."""
        if folder not in self.lists:
            try:
                self.lists[folder] = frozenset(os.listdir(folder or "."))
            except OSError:
                self.lists[folder] = frozenset()
        first = name.partition("/")[0]
        return (first in ("", ".", "..") or first in self.lists[folder]) and os.path.isfile(join(folder, name))


def write(path, data):
    part = f"{path}.{os.getpid()}.tmp"
    with open(part, "wb") as f:
        f.write(data)
    os.replace(part, path)


def read_list(dep):
    """The files in a list that a compiler wrote with -MD, as it wrote them."""
    with open(dep, encoding="utf-8", errors="surrogateescape") as f:
        text = f.read().replace("\\\r\n", " ").replace("\\\n", " ")
    _, _, text = text.partition(": ")
    out = []
    for word in re.findall(r"(?:\\[ #\\]|\$\$|[^\s])+", text):
        out.append(re.sub(r"\\([ #])", r"\1", word).replace("$$", "$"))
    return list(dict.fromkeys(out))


def join(folder, name):
    return f"{folder}/{name}" if folder and not name.startswith("/") else name


def valued(macros, call, listed):
    """(the first of these macros that something gives a value nobody can tell from here: a file that was read, an option, the environment;
    {macro: the name of a file that an option gives it, with its " in front}). Without a value an `#include NAME` cannot have been
    reached: it would be an error. And that stays so while files, options and environment are the same."""
    given = {}
    for m in macros:
        for a in (*call.cmd, *(os.environ.get(n, "") for n in ENV)):
            if m in a:
                d = DEFINED.fullmatch(a)
                if not d or d[1] != m or given.setdefault(m, d[2]) != d[2]:
                    return m, {}
        if m.startswith("__"):
            return m, {}
    define = re.compile(rb"(?m)^\s*(?:#|%:|\?\?=)[^\S\n]*define\s+(" + b"|".join(re.escape(m.encode()) for m in macros) + rb")\b") if macros else None
    for p in listed if macros else ():
        with open(p, "rb") as f:
            data = re.sub(rb"(?:\\|\?\?/)\r?\n", b"", f.read())
        if any(m.encode() in data for m in macros):
            m = define.search(data) or define.search(re.sub(rb"(?s)/\*.*?\*/", b" ", data))
            if m:
                return m[1].decode(), {}
    return "", given


def guards(call, listed, files, given):
    """What must stay as it is for the compiler to find the same files again: ({folder: names that are not there}, [files that are], [files of
    the list that none of the #includes explains]). given: the files that stand in macros (valued)."""
    def names(p):
        return [*files.look(p)["names"], *(given[m] for m in files.look(p)["macros"] if m in given)]

    chosen = {os.path.normpath(p): p for p in listed}
    absent, present = {}, set()
    above = {}  # file -> the files that include it
    seen_there = set()  # files that a __has_include finds: clang has them on its list even if nothing includes them
    asked = []

    def walk(at, name, ask, dirs):
        """Looks for a name as the compiler does and notes every place before the one where it is."""
        passed = []
        for d in dirs:
            if files.exists(d, name):
                p = os.path.normpath(join(d, name))
                if ask:
                    present.add(join(d, name))
                    seen_there.add(p)
                    break
                if p in chosen:
                    above.setdefault(p, set()).add(at)
                    break
            else:
                passed.append(d)  # one that is there and was not taken stands below an #if that is off, or is no matter
        for d in passed:
            if not files.is_fixed(f"{d}/"):
                absent.setdefault(d, set()).add(name)

    quoted, angled = [d for d, _ in call.search], [d for d, only in call.search if not only]
    for n in BY_ITSELF:
        if any(os.path.basename(p) == n for p in listed):
            walk(os.path.normpath(call.source), n, False, angled)
    for at, p in chosen.items():
        if files.is_fixed(p):
            # not read: its name is what is left of its path below the folder where it was found
            for n, d in enumerate(quoted):
                if p.startswith(f"{d}/"):
                    for e in quoted[:n]:
                        if not files.is_fixed(f"{e}/") and not files.exists(e, p[len(d) + 1:]):
                            absent.setdefault(e, set()).add(p[len(d) + 1:])
                    break
            continue
        for ask, found in ((False, names(p)), (True, files.look(p)["asks"])):
            for n in found:
                if n[0] == "<":
                    walk(at, n[1:], ask, angled)
                else:
                    asked.append((at, n[1:], ask))
    # beside the file itself, then beside those that include it, which are known once all others are found
    for at, name, ask in asked:
        if files.exists(os.path.dirname(chosen[at]), name) or not call.stack:
            walk(at, name, ask, [os.path.dirname(chosen[at]), *quoted])
    if call.stack:
        for at, name, ask in asked:
            seen, todo = {at}, [at]
            for f in todo:
                todo += [x for x in above.get(f, ()) if x not in seen]
                seen.update(todo)
            walk(at, name, ask, dict.fromkeys([*(os.path.dirname(chosen[f]) for f in todo), *quoted]))
    # Every file of the list has an #include or __has_include that leads to it. In the compiler's own folders, which no option names, one
    # with that name will do
    ends = {re.sub(r"^(?:\.\.?/)+", "", os.path.normpath(n[1:])) for p in chosen.values() if not files.is_fixed(p) for n in names(p)} | set(BY_ITSELF)
    here, lost = [f"{os.path.abspath(d)}/" for d in (os.path.dirname(call.source), *quoted)], []
    for at, p in chosen.items():
        full = os.path.abspath(p)
        if at in above or at in seen_there or files.is_fixed(p) or full == os.path.abspath(call.source) or any(a.endswith(p) for a in call.cmd):
            continue
        parts = full.split("/")
        if full.startswith(tuple(here)) or not any("/".join(parts[n:]) in ends for n in range(1, len(parts))):
            lost.append(p)
    return {d: sorted(names) for d, names in absent.items()}, sorted(present), lost


# ---------------------------------------------------------------- the cache

class Cache:
    def __init__(self, root, files):
        self.root, self.files = root, files

    def unit(self, call):
        real = shutil.which(call.cmd[0]) or call.cmd[0]
        info = self.files.look(real)
        what = [FORMAT, os.path.realpath(real), info["sha"] if info else None, call.unit, os.getcwd(), {n: os.environ.get(n) for n in ENV},
                self.files.fixed]
        key = hashlib.sha256(json.dumps(what, sort_keys=True).encode("utf-8", "surrogateescape")).hexdigest()
        return f"{self.root}/{key[:2]}/{key[2:]}"

    def results(self, unit):
        """The names of a unit's results, the last used first."""
        found = []
        try:
            for n in os.listdir(unit):
                if n.endswith(".json"):
                    found.append((-os.stat(f"{unit}/{n}").st_mtime_ns, f"{unit}/{n[:-5]}"))
        except OSError:
            pass
        return [p for _, p in sorted(found)]

    def stale(self, said):
        """Why a result does not count any more, or ""."""
        for p, sha in said["deps"]:
            info = self.files.look(p)
            if not info or info["sha"] != sha:
                return f"{p} {'changed' if info else 'is gone'}"
        for d, names in said["absent"].items():
            for n in names:
                if self.files.exists(d, n):
                    return f"{join(d, n)} is new"
        return next((f"{p} is gone" for p in said["present"] if not os.path.isfile(p)), "")

    def find(self, unit):
        """(result, what it says, "") or (None, None, why there is none)"""
        why = "not seen before"
        for r in self.results(unit):
            try:
                with open(f"{r}.json", encoding="utf-8", errors="surrogateescape") as f:
                    said = json.load(f)
            except (OSError, ValueError):
                continue
            no = self.stale(said)
            if not no:
                return r, said, ""
            why = no if why == "not seen before" else why
        return None, None, why

    def take(self, result, said, call):
        """Puts the object and the list where the compiler would have. False if they are damaged or gone."""
        try:
            with open(f"{result}.o", "rb") as f:
                obj = f.read()
            if hashlib.sha256(obj).hexdigest() != said["obj"]:
                return False
            os.utime(f"{result}.json")
        except OSError:
            return False
        write(call.obj, obj)
        write(call.dep, said["list"].encode("utf-8", "surrogateescape"))
        return True

    def keep(self, unit, call, began, out, err):
        """Keeps what the compiler just made. Returns why not, or ""."""
        listed = read_list(call.dep)
        ours = [p for p in listed if not self.files.is_fixed(p)]
        deps = []
        for p in ours:
            info = self.files.look(p)
            if not info:
                return f"{p} is gone"
            s = os.stat(p)
            if max(s.st_mtime_ns, s.st_ctime_ns) >= began - TICK:
                return f"{p} changed while it was compiled"
            if info["odd"]:
                return f"{p}: {info['odd']}"
            deps.append([p, info["sha"]])
        if not any(os.path.abspath(p) == os.path.abspath(call.source) for p in ours):
            return "the source is not on the compiler's own list"
        # a file that an option names and the compiler does not list
        known = {os.path.abspath(p) for p in listed}
        for a in call.cmd[1:]:
            for x in (a, a.rpartition("=")[2], a.rpartition(":")[2]):
                if x and os.path.isfile(x) and os.path.abspath(x) not in known | {os.path.abspath(call.obj), os.path.abspath(call.dep)}:
                    return f"{x}, named by an option, is not on the compiler's own list"
        name, given = valued(sorted({m for p in ours for m in self.files.look(p)["macros"]}), call, listed)
        if name:
            return f"#include with a name that is not written out: {name}"
        absent, present, lost = guards(call, listed, self.files, given)
        if lost:
            return f"{lost[0]} was read, and no #include of it was found"
        with open(call.obj, "rb") as f:
            obj = f.read()
        with open(call.dep, encoding="utf-8", errors="surrogateescape") as f:
            text = f.read()
        said = {"schema": FORMAT, "source": call.source, "deps": deps, "absent": absent, "present": present, "list": text,
                "obj": hashlib.sha256(obj).hexdigest(), "out": out.decode("utf-8", "surrogateescape"), "err": err.decode("utf-8", "surrogateescape")}
        os.makedirs(unit, exist_ok=True)
        # the name says what the result was made from, so the same name is the same result on every machine (packs.py takes them along)
        name = f"{unit}/{hashlib.sha256(json.dumps([deps, absent, present], sort_keys=True).encode('utf-8', 'surrogateescape')).hexdigest()[:24]}"
        write(f"{name}.o", obj)
        write(f"{name}.json", json.dumps(said).encode("utf-8", "surrogateescape"))
        for old in self.results(unit)[KEEP:]:
            drop(old)
        return ""


def drop(result):
    for end in (".json", ".o"):
        try:
            os.unlink(result + end)
        except FileNotFoundError:
            pass


# ---------------------------------------------------------------- a call

class Turn:
    """One of as many places as the step has cores. The system gives it back when this process ends, however that happens."""

    def __init__(self, tmp):
        n = os.environ.get("PIPE_CORES") or os.environ.get("CMAKE_BUILD_PARALLEL_LEVEL") or ""
        self.places = [f"{tmp}/place.{i}" for i in range(int(n))] if n.isdigit() else []
        self.fd = None

    def __enter__(self):
        pause = 0.002
        while self.places:
            for p in self.places:
                fd = os.open(p, os.O_RDWR | os.O_CREAT, 0o600)
                try:
                    fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
                    self.fd = fd
                    return
                except BlockingIOError:
                    os.close(fd)
            time.sleep(pause)
            pause = min(pause * 1.5, 0.1)

    def __exit__(self, *_):
        if self.fd is not None:
            os.close(self.fd)


def environment():
    """Ours, without what Python itself put there: where no language is set it sets one, and the compiler would write other quotes."""
    env = dict(os.environ)
    if env.get("LC_CTYPE", "").replace("-", "").lower() in ("c.utf8", "utf8"):
        with open("/proc/self/environ", "rb") as f:
            if not any(x.startswith(b"LC_CTYPE=") for x in f.read().split(b"\0")):
                del env["LC_CTYPE"]
    return env


def run(cmd, tmp, catch=True):
    """(exit, stdout, stderr, CPU seconds)"""
    with Turn(tmp):
        before = os.times()
        r = subprocess.run(cmd, env=environment(), stdin=subprocess.DEVNULL if catch else None, stdout=subprocess.PIPE if catch else None, stderr=subprocess.PIPE if catch else None)
        after = os.times()
    return r.returncode, r.stdout or b"", r.stderr or b"", after.children_user + after.children_system - before.children_user - before.children_system


def say(out, err):
    sys.stdout.buffer.write(out)
    sys.stdout.buffer.flush()
    sys.stderr.buffer.write(err)
    sys.stderr.buffer.flush()


def log(**what):
    if os.environ.get("CC_LOG"):
        with open(os.environ["CC_LOG"], "a", encoding="utf-8", errors="surrogateescape") as f:
            f.write(json.dumps(what) + "\n")  # one write of a short line at the end: lines of several calls do not mix


def compile_one(call, cache, tmp, began, tell_failure=True):
    if not call.why:
        unit = cache.unit(call)
        result, said, why = cache.find(unit)
        if result and cache.take(result, said, call):
            say(said["out"].encode("utf-8", "surrogateescape"), said["err"].encode("utf-8", "surrogateescape"))
            log(did="taken", source=call.source, cpu=0.0, own=own(), wall=time.time() - began)
            return 0
    start = time.time_ns()
    rc, out, err, cpu = run(call.cmd, tmp)
    if rc == 0 or tell_failure:
        say(out, err)
    kept = call.why
    if not kept and rc == 0:
        kept = cache.keep(unit, call, start, out, err)
    log(did="compiled", source=call.source, cpu=cpu, own=own(), wall=time.time() - began, rc=rc, why=call.why or why or "the kept object is damaged", unkept=kept)
    return rc


def own():
    t = os.times()
    return t.user + t.system


def main(argv):
    if argv[:1] == ["--sum"]:
        return total(argv[1])
    if argv[:1] == ["--trim"]:
        return trim(os.environ["CC_CACHE"], float(argv[1]))
    if not argv or argv[0].startswith("-"):
        sys.exit(__doc__)
    began = time.time()
    compiler, args = argv[0], argv[1:]
    root = os.environ.get("CC_CACHE")
    tmp = f"{os.environ.get('TMPDIR') or '/tmp'}/cc-{os.getuid()}"
    os.makedirs(tmp, mode=0o700, exist_ok=True)
    if not root:
        return run(argv, tmp, catch=False)[0]
    cache = Cache(root, Files(tmp))
    if re.search(r"clang-cl|(^|/)cl(\.exe)?$", compiler):
        return compile_one(cl_call(compiler, args), cache, tmp, began)
    mine = f"{tmp}/call.{os.getpid()}"
    os.makedirs(mine, exist_ok=True)
    try:
        calls, link, why = gnu_calls(compiler, args, mine)
        if not why and link:
            # side by side, each in its own process and turn; the first failure is told by the whole command below, in its own words
            kids = []
            for c in calls:
                pid = os.fork()
                if not pid:
                    code = 1
                    try:
                        code = compile_one(c, cache, tmp, began, tell_failure=False)
                    finally:
                        os._exit(code)
                kids.append(pid)
            if any([os.waitpid(k, 0)[1] for k in kids]):
                why = "a source did not compile"
            else:
                rc, _, _, cpu = run(link, tmp, catch=False)
                log(did="linked", source=link[-1], cpu=cpu, own=own(), wall=time.time() - began, rc=rc)
                return rc
        elif not why:
            return compile_one(calls[0], cache, tmp, began)
        rc, _, _, cpu = run(argv, tmp, catch=False)
        log(did="passed", source=" ".join(args)[-80:], cpu=cpu, own=own(), wall=time.time() - began, rc=rc, why=why)
        return rc
    finally:
        shutil.rmtree(mine, ignore_errors=True)


def total(path):
    rows = []
    if os.path.exists(path):
        with open(path, encoding="utf-8", errors="surrogateescape") as f:
            rows = [json.loads(line) for line in f]
    made = [r for r in rows if r["did"] != "taken" and r["did"] != "linked"]
    print(json.dumps({"taken": sum(r["did"] == "taken" for r in rows), "compiled": len(made),
                      "compiler_cpu_s": round(sum(r["cpu"] for r in rows), 1), "launcher_cpu_s": round(sum(r["own"] for r in rows), 1),
                      "not_kept": sum(bool(r.get("unkept")) for r in made), "not_kept_why": sorted({f"{r['source']}: {r['unkept']}" for r in made if r.get("unkept")})[:20],
                      "which": sorted({r["source"] for r in made})[:80], "why": sorted({r.get("why", "") for r in made})[:20]}))
    return 0


def trim(root, gb):
    found, size = [], 0
    for base, _, names in os.walk(root):
        for n in names:
            p = os.path.join(base, n)
            try:
                s = os.stat(p)
            except FileNotFoundError:
                continue
            if n.endswith(".tmp"):
                if time.time() - s.st_mtime > 86400:
                    os.unlink(p)
            elif n.endswith(".json"):
                try:
                    both = s.st_size + os.stat(p[:-5] + ".o").st_size
                except FileNotFoundError:
                    both = s.st_size
                size += both
                found.append((s.st_mtime_ns, p[:-5], both))
    for _, p, both in sorted(found):
        if size <= gb * (1 << 30):
            break
        drop(p)
        size -= both
    print(f"cc: {len(found)} objects, {size / (1 << 30):.1f} GB kept")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
