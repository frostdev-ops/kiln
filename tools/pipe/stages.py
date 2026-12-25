# SPDX-License-Identifier: MIT
"""Input folders that still grow (--stages DIR): a build beside the engine makes them stage by stage, and lists the files of each stage once
they are finished. A step starts when the stages are listed whose files it reads.

DIR/<stage>.json, written under another name and renamed when its files lie in the input folders under their final names:
{"schema": 1, "stage": "runtime", "commit": "…", "inputs": {"release": [["runtime/x.zip", "644", "<sha256>"], …]}}
A listed file never changes again: one that does, or that a later list names with other content, ends the run (INFRA)."""
import json
import os
import re

import formats
from formats import PipeError, infra


def reads(step, every):
    """The stages that must be listed before this step can start. every: all there are."""
    if step.stages:
        return step.stages
    if step.problem or sum(len(paths) for _, paths in step.inputs) > step.found:
        return every
    return ()   # nothing of the build, or only the one file that discover found, and that is listed


def startable(steps, stages):
    """Those of these steps (dependencies first) that can start by now, as far as the build beside the engine goes."""
    names, out = set(), []
    for s in steps:
        if not set(reads(s, stages.names)) & set(stages.open) and set(s.deps) <= names:
            names.add(s.name)
            out.append(s)
    return out


class Stages:
    def __init__(self, folder, names, folders):
        """names: every stage of pipeline/steps.toml; folders: {input: keys.Folder}, which get the files as they are listed."""
        if not os.path.isdir(folder):
            raise PipeError(f"--stages {folder}: no such folder")
        if not names:
            raise PipeError("--stages: pipeline/steps.toml has no [stage.NAME]")
        self.folder, self.names, self.folders = os.path.realpath(folder), tuple(names), folders
        self.open = list(self.names)
        self.listed = {k: {} for k in folders}   # input -> path -> [mode, sha256]
        self.commit = None

    def news(self):
        """Takes the lists that are new. Returns their stages."""
        there = {n.removesuffix(".json") for n in os.listdir(self.folder) if n.endswith(".json")}
        if there - set(self.names):
            raise PipeError(f"{self.folder} lists the stage {min(there - set(self.names))!r}, which pipeline/steps.toml does not have")
        new = [n for n in self.open if n in there]
        for n in new:
            self._take(n)
            self.open.remove(n)
        if new:
            self.unchanged()
        return new

    def _take(self, stage):
        at = f"{self.folder}/{stage}.json"
        with open(at, "rb") as f:
            try:
                d = json.loads(f.read())
            except ValueError as e:
                raise infra(f"{at} is not JSON ({e}): it must be written under another name and renamed") from None
        if not isinstance(d, dict) or d.get("schema") != formats.STAGE_SCHEMA:
            raise PipeError(f"{at}: format {d.get('schema') if isinstance(d, dict) else d!r}, this pipe knows {formats.STAGE_SCHEMA}")
        try:
            rows = [(k, *row) for k, files in d["inputs"].items() for row in files] if set(d) == {"schema", "stage", "commit", "inputs"} else [()]
        except (AttributeError, TypeError):
            rows = [()]
        if d.get("stage") != stage or any(len(r) != 4 or r[0] not in self.folders or not formats.inside(r[1]) or r[2] not in ("644", "755") or
                                          not re.fullmatch("[0-9a-f]{64}", str(r[3])) for r in rows):
            raise PipeError(f"{at} must hold schema, stage ({stage}), commit and inputs: {{NAME: [[path, 644 or 755, sha256], …]}}, NAME one of "
                            f"{', '.join(self.folders)}")
        if self.commit not in (None, d["commit"]):
            raise infra(f"{at} is of the commit {d['commit']}, the stages before it of {self.commit}: let the build make its lists anew")
        self.commit = d["commit"]
        for name, path, mode, sha in rows:
            if self.listed[name].setdefault(path, [mode, sha]) != [mode, sha]:
                raise infra(f"{name}:{path} is another file in the list of {stage} than in an earlier one, and steps may have read it: start again "
                            "when the build is done, without --stages")
            self.folders[name].add(path)
            if self.folders[name].files[path][0] != mode:
                raise infra(f"{name}:{path} has the mode {self.folders[name].files[path][0]}, its list says {mode}")

    def hash(self, steps, threads):
        """Reads the files that these steps name. Each must be what its list says."""
        for name in self.folders:
            paths = sorted({p for s in steps for k, found in s.inputs if k == name for p in found})
            self.folders[name].hash(paths, threads)
            wrong = next((p for p in paths if self.folders[name].sums[p] != self.listed[name][p][1]), None)
            if wrong:
                raise infra(f"{os.path.join(self.folders[name].path, wrong)} is not the file that its stage listed")

    def unchanged(self):
        """Every listed file is as it was; and once all stages are listed, nothing else is in the folders."""
        for name, folder in self.folders.items():
            changed = folder.changed(folder.files)
            if changed:
                raise infra(f"{os.path.join(folder.path, changed[0])} changed after its stage had listed it, and steps may have read it: start again "
                            "when the build is done, without --stages")
            more = [] if self.open else sorted(set(folder.walk()) - set(folder.files))
            if more:
                raise infra(f"{os.path.join(folder.path, more[0])}: no stage listed this file, so no step would look at it")


class Growing:
    """What the engine asks: which steps can start by now."""

    def __init__(self, stages, load, threads, tell):
        """load(): the target's steps with the files that are listed now, dependencies first. tell(steps, new): writes down what is known now."""
        self.stages, self.load, self.threads, self.tell = stages, load, threads, tell

    @property
    def open(self):
        return self.stages.open

    def look(self):
        """(stages listed since the last look, the steps that can start by now), or None if there is nothing new."""
        new = self.stages.news()
        if not new:
            return None
        steps = self.load()
        can = startable(steps, self.stages)
        self.stages.hash(can, self.threads)
        self.tell(steps, new)
        return new, can

    def later(self, old, new):
        """The first file that a step names now and did not name when it could start; else what else is not the same."""
        was = {(k, p) for k, paths in old.inputs for p in paths}
        more = sorted(f"{k}:{p}" for k, paths in new.inputs for p in paths if (k, p) not in was)
        return more[0] if more else "another command"
