#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""The release on GitHub, through `gh`. Every command looks first and does only what is missing.

  publish_github.py draft   REPO TAG COMMIT TITLE NOTES FOLDER      one draft with exactly FOLDER's files
  publish_github.py publish REPO TAG COMMIT stable|pre              the draft becomes the release, the tag names COMMIT
  publish_github.py pointers REPO COMMIT FILE CHANNEL…               the pre-releases updates-<channel> hold FILE as latest.json
  publish_github.py save    REPO FOLDER CHANNEL…                    what the pointers hold now, as FOLDER/github-<channel>.json
  publish_github.py undraft REPO TAG                                the release becomes a draft again
With --look after the command: change nothing, exit 1 and say what is missing.
"""
import hashlib
import json
import os
import shutil
import subprocess
import sys
import time

sys.dont_write_bytecode = True
sys.path.insert(0, os.path.join(os.path.dirname(os.path.realpath(__file__)), "../../pipe"))
import release  # noqa: E402


class Fail(Exception):
    pass


class Missing(Exception):
    """--look: this is not done yet."""


def gh(*args, ok=(0,)):
    r = subprocess.run(["gh", *args], stdin=subprocess.DEVNULL, capture_output=True, text=True)
    if r.returncode not in ok:
        raise Fail(f"gh {' '.join(args[:3])} failed: {(r.stderr or r.stdout).strip()[-400:]}")
    return r.stdout


def releases(repo, tag):
    """Every release and draft of that tag. Drafts are found only in the list, never by their tag."""
    found = []
    for page in range(1, 4):  # the newest 300: a draft sorts by its commit's date
        rows = json.loads(gh("api", f"repos/{repo}/releases?per_page=100&page={page}"))
        found += [r for r in rows if r["tag_name"] == tag]
        if len(rows) < 100:
            break
    return found


def one(repo, tag):
    found = releases(repo, tag)
    if len(found) > 1:
        raise Fail(f"GitHub has {len(found)} releases or drafts of {tag} ({', '.join(r['html_url'] for r in found)}): delete the ones that are not "
                   "this release, then start again")
    return found[0] if found else None


def digest(path):
    with open(path, "rb") as f:
        return "sha256:" + hashlib.file_digest(f, "sha256").hexdigest()


def same_text(a, b):
    return (a or "").replace("\r\n", "\n").strip() == (b or "").replace("\r\n", "\n").strip()


def wrong_assets(r, want):
    """(names to upload, names to remove)"""
    have = {a["name"]: a for a in r["assets"]}
    up = [n for n, d in want.items() if n not in have or have[n].get("state", "uploaded") != "uploaded" or have[n].get("digest") != d]
    return up, [n for n in have if n not in want]


def draft(look, repo, tag, commit, title, notes, folder):
    with open(notes, encoding="utf-8") as f:
        body = f.read()
    want = {n: digest(f"{folder}/{n}") for n in sorted(os.listdir(folder))}
    r = one(repo, tag)
    if r and not r["draft"]:
        up, extra = wrong_assets(r, want)
        if up or extra or r["target_commitish"] != commit:
            raise Fail(f"{tag} is published already, with other files ({', '.join((up + extra)[:4]) or 'another commit'}): a version never gets other files. "
                       "Build the next version")
        return f"{tag} is published already, with these {len(want)} files"
    if look and not r:
        raise Missing(f"no draft of {tag}")
    if not r:
        # without files first: should this be killed, the next look finds one draft and fills it
        gh("release", "create", tag, "--repo", repo, "--draft", *(["--prerelease"] if "-" in tag else []), "--target", commit, "--title", title,
           "--notes-file", notes)
        for _ in range(30):
            r = one(repo, tag)
            if r:
                break
            time.sleep(1)
        else:
            raise Fail(f"GitHub does not list the new draft of {tag} after 30 s: look at the repository's releases")
    if r["target_commitish"] != commit or r["name"] != title or not same_text(r["body"], body):
        if look:
            raise Missing(f"the draft of {tag} has another commit, title or text")
        gh("release", "edit", tag, "--repo", repo, "--draft", "--target", commit, "--title", title, "--notes-file", notes)
    up, extra = wrong_assets(r, want)
    if look and (up or extra):
        raise Missing(f"the draft of {tag} lacks {len(up)} files and has {len(extra)} it should not have")
    for n in extra:
        gh("release", "delete-asset", tag, n, "--repo", repo, "--yes")
    if up:
        gh("release", "upload", tag, "--repo", repo, "--clobber", *(f"{folder}/{n}" for n in up))
    return f"one draft of {tag} on {commit[:10]} with {len(want)} files, every digest compared" + (f"; {len(up)} uploaded now" if up else "")


def tag_commit(repo, tag):
    """The commit the tag names, or None. gh exits 1 when there is none."""
    r = subprocess.run(["gh", "api", f"repos/{repo}/git/ref/tags/{tag}"], stdin=subprocess.DEVNULL, capture_output=True, text=True)
    if r.returncode:
        if "404" in r.stderr + r.stdout:
            return None
        raise Fail(f"gh api of the tag {tag} failed: {(r.stderr or r.stdout).strip()[-300:]}")
    return json.loads(r.stdout)["object"]["sha"]


def publish(look, repo, tag, commit, kind):
    r = one(repo, tag)
    if not r:
        raise Missing(f"no draft of {tag}") if look else Fail(f"GitHub has no draft of {tag}: pipe run release:{tag[1:]} makes it")
    if r["draft"]:
        if look:
            raise Missing(f"{tag} is still a draft")
        there = tag_commit(repo, tag)
        if there and there != commit:
            raise Fail(f"the tag {tag} exists already and names {there[:12]}, not {commit[:12]}")
        gh("release", "edit", tag, "--repo", repo, "--draft=false", "--latest" if kind == "stable" else "--prerelease")
    there = tag_commit(repo, tag)
    if there != commit:
        raise (Missing if look else Fail)(f"the tag {tag} names {there and there[:12]}, not {commit[:12]}")
    return f"{tag} is released, its tag names {commit[:10]}"


def pointer(repo, channel):
    found = releases(repo, f"updates-{channel}")
    return next((r for r in found if not r["draft"]), None)


def pointers(look, repo, commit, path, *channels):
    want = digest(path)
    asset = os.path.join(os.environ.get("TMPDIR", "/tmp"), "pointer", "latest.json")  # gh names the asset after the file
    if not look:
        os.makedirs(os.path.dirname(asset), exist_ok=True)
        shutil.copyfile(path, asset)
    for ch in channels:
        r = pointer(repo, ch)
        a = next((a for a in (r or {}).get("assets", []) if a["name"] == "latest.json"), None)
        if a and a.get("digest") == want and a.get("state", "uploaded") == "uploaded":
            continue
        if look:
            raise Missing(f"updates-{ch} on GitHub does not hold this release's latest.json")
        if not r:
            gh("release", "create", f"updates-{ch}", "--repo", repo, "--prerelease", "--target", commit, "--title", f"Kiln Launcher {ch} channel", "--notes",
               f"The {ch} channel's update manifest (latest.json), for the launcher's self-update. Not a release: the builds are in the v* releases.")
        gh("release", "upload", f"updates-{ch}", "--repo", repo, "--clobber", asset)
    return f"GitHub's {' and '.join(channels)} point at it"


def save(look, repo, folder, *channels):
    for ch in channels:
        r = pointer(repo, ch)
        if r and any(a["name"] == "latest.json" for a in r["assets"]):
            gh("release", "download", f"updates-{ch}", "--repo", repo, "--pattern", "latest.json", "--output", f"{folder}/github-{ch}.json", "--clobber")
    return "saved"


def undraft(look, repo, tag):
    r = one(repo, tag)
    if r and not r["draft"]:
        if look:
            raise Missing(f"{tag} is still released")
        gh("release", "edit", tag, "--repo", repo, "--draft=true")
    return f"{tag} is a draft" if r else f"GitHub has no {tag}"


def main(argv):
    what, *a = argv
    look = "--look" in a
    a = [x for x in a if x != "--look"]
    print({"draft": draft, "publish": publish, "pointers": pointers, "save": save, "undraft": undraft}[what](look, *a))


if __name__ == "__main__":
    try:
        main(sys.argv[1:])
    except Missing as e:
        print(e)
        sys.exit(1)
    except Fail as e:
        release.report("FAIL", str(e))
        print(f"REFUSE: {e}")
        sys.exit(1)
