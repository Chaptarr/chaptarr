#!/usr/bin/env python3
"""Resolve and announce releases; do not infer a baked image from a rolling tag."""
import argparse
import json
import os
import re
import subprocess
import time
from pathlib import Path

from version_guard import promotion_order, tagged_version

RELEASES = "repos/{owner}/{repo}/releases"


def command(*args, input_text=None):
    result = subprocess.run(args, input=input_text, capture_output=True, text=True, timeout=60)
    if result.returncode:
        raise ValueError(result.stderr.strip() or f"{args[0]} failed with exit code {result.returncode}")
    return result.stdout


def published_releases():
    pages = json.loads(command("gh", "api", "--paginate", "--slurp", RELEASES + "?per_page=100"))
    releases = [item for page in pages for item in page if not item["draft"]]
    print(f"Read {len(releases)} published release records across {len(pages)} pages")
    return releases


def remote_tag_sha(tag):
    # Support annotated as well as lightweight tags; never interpret a failed
    # network lookup as a missing tag.
    output = command("git", "ls-remote", "--tags", "origin", f"refs/tags/{tag}", f"refs/tags/{tag}^{{}}")
    refs = {ref: sha for sha, ref in (line.split() for line in output.splitlines())}
    return refs.get(f"refs/tags/{tag}^{{}}", refs.get(f"refs/tags/{tag}"))


def require_tag(tag, sha, *, allow_missing=False):
    actual = remote_tag_sha(tag)
    if actual != sha and not (actual is None and allow_missing):
        raise ValueError(f"Git tag {tag} points to {actual or '(absent)'}, expected {sha}")


def output(**values):
    with open(os.environ["GITHUB_OUTPUT"], "a", encoding="utf-8") as stream:
        for name, value in values.items():
            print(f"{name}={value}", file=stream)


def release_notes(tag):
    path = Path("release-notes") / f"{tag}.json"
    if not path.is_file():
        raise ValueError(f"Missing release notes: commit the approved notes at {path} before releasing")
    changes = json.loads(path.read_text(encoding="utf-8"))
    if (not isinstance(changes, dict) or set(changes) != {"new", "fixed"} or
            any(not isinstance(items, list) or any(not isinstance(line, str) or not line.strip() or
                "\n" in line or "\r" in line for line in items)
                for items in changes.values()) or not any(changes.values())):
        raise ValueError(f"{path} needs nonempty, single-line release notes in new/fixed lists")
    return "\n\n".join(f"## {key.title()}\n" + "\n".join(f"- {line}" for line in changes[key])
                       for key in ("new", "fixed") if changes[key])


def create_tag(tag, sha):
    release_notes(tag)
    existing = remote_tag_sha(tag)
    if existing is not None:
        require_tag(tag, sha)
        print(f"{tag} is already at {sha}")
        return
    head = command("git", "ls-remote", "origin", "refs/heads/develop").split()
    if head != [sha, "refs/heads/develop"]:
        raise ValueError(f"develop advanced while {sha} was being checked; run Release from the current develop head")
    command("git", "tag", tag, sha)
    print(command("git", "push", "origin", f"refs/tags/{tag}:refs/tags/{tag}"))
    require_tag(tag, sha)


def plan_release(tag, sha):
    release_notes(tag)
    version = tagged_version(tag)
    for item in published_releases():
        if tagged_version(item["tag_name"]) >= version:
            raise ValueError(f"Refusing to publish {tag} over newer or equal {item['tag_name']}")
    require_tag(tag, sha, allow_missing=True)
    output(tag=tag)


def plan_promotion(requested):
    requested = requested.strip()
    baked = {item["tag_name"] for item in published_releases() if item["prerelease"]}
    latest_tag = json.loads(command("gh", "api", RELEASES + "/latest"))["tag_name"]
    if requested:
        tag = requested if requested.startswith("v") else "v" + requested
    else:
        tag = max(baked, key=tagged_version, default=None)
        if not tag:
            raise ValueError("No published develop release to promote")
    order = promotion_order(tag, latest_tag)
    if order != "current" and tag not in baked:
        raise ValueError(f"{tag} is not a published develop prerelease")
    print(f"Selected {tag} ({order})")
    output(tag=tag, order=order)


def announce_release(tag, sha):
    require_tag(tag, sha)
    print(command("gh", "release", "create", tag, "--verify-tag", "--prerelease",
                  "--title", f"Chaptarr {tag}", "--notes-file", "-", input_text=release_notes(tag) + "\n"))
    require_tag(tag, sha)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    sub = parser.add_subparsers(dest="operation", required=True)
    for action in ("plan-release", "tag", "verify-tag", "announce"):
        prepare = sub.add_parser(action)
        prepare.add_argument("--tag", required=True)
        prepare.add_argument("--sha", required=True)
    candidate = sub.add_parser("plan-promotion")
    candidate.add_argument("--version", default="")
    args = parser.parse_args()
    started = time.monotonic()
    try:
        if args.operation == "plan-promotion":
            plan_promotion(args.version)
        else:
            tagged_version(args.tag)
            if not re.fullmatch(r"[0-9a-f]{40}", args.sha):
                raise ValueError("Expected the full commit SHA")
            if args.operation == "plan-release":
                plan_release(args.tag, args.sha)
            elif args.operation == "tag":
                create_tag(args.tag, args.sha)
            elif args.operation == "verify-tag":
                require_tag(args.tag, args.sha)
            else:
                announce_release(args.tag, args.sha)
    except (OSError, ValueError, KeyError, subprocess.SubprocessError) as error:
        parser.exit(1, f"Release {args.operation} failed: {error}\n")
    print(f"Release {args.operation} finished in {time.monotonic() - started:.1f}s")


if __name__ == "__main__":
    main()
