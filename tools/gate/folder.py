# SPDX-License-Identifier: MIT
"""The source files a rule looks at: what is in the folder, not what git already knows."""
import os
import subprocess


def files(root, folders):
    """The files below these folders of root, sorted. In a git checkout the tracked ones and the new ones that .gitignore does not
    name: a file nobody has added yet is judged like the others. In an exported tree (no .git of its own) every file."""
    found = _git(root, folders)
    if found is None:
        found = []
        for folder in folders:
            for base, dirs, names in os.walk(os.path.join(root, folder)):
                dirs[:] = [d for d in dirs if d != '.git']
                found += [os.path.relpath(os.path.join(base, n), root).replace(os.sep, '/') for n in names]
    found = sorted({f for f in found if os.path.isfile(os.path.join(root, f))})
    if not found:  # a rule that looked at nothing has not passed
        raise FileNotFoundError('no file under %s of %s: is the root right?' % (', '.join(folders), root))
    return found


def _git(root, folders):
    try:
        top = subprocess.run(['git', '-C', root, 'rev-parse', '--show-toplevel'], capture_output=True, text=True)
    except FileNotFoundError:
        return None
    if top.returncode or os.path.realpath(top.stdout.strip()) != os.path.realpath(root):
        return None  # no checkout, or a folder inside somebody else's
    out = subprocess.run(['git', '-C', root, 'ls-files', '-z', '-co', '--exclude-standard', '--', *folders], capture_output=True, check=True)
    return os.fsdecode(out.stdout).split('\0')[:-1]
