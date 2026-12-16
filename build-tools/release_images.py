#!/usr/bin/env python3
"""Publish aliases for a previously built multi-platform Docker Hub index."""
import argparse
import json
import os
import re
import subprocess
import time
import urllib.error
import urllib.parse
import urllib.request

from version_guard import tagged_version

DIGEST = re.compile(r"sha256:[0-9a-f]{64}")
INDEX_TYPES = (
    "application/vnd.oci.image.index.v1+json",
    "application/vnd.docker.distribution.manifest.list.v2+json",
)


class DockerHub:
    def __init__(self):
        self.tokens = {}

    def read(self, image, reference):
        # These are public repositories. Only an explicit registry 404 means
        # missing; a failed login, 429 or failed network read is not permission to write.
        if image not in self.tokens:
            query = urllib.parse.urlencode({"service": "registry.docker.io", "scope": f"repository:{image}:pull"})
            with urllib.request.urlopen(f"https://auth.docker.io/token?{query}", timeout=15) as response:
                self.tokens[image] = json.load(response)["token"]
        request = urllib.request.Request(f"https://registry-1.docker.io/v2/{image}/manifests/{reference}", method="HEAD",
                                         headers={"Accept": ", ".join(INDEX_TYPES), "Authorization": f"Bearer {self.tokens[image]}"})
        try:
            with urllib.request.urlopen(request, timeout=15) as response:
                digest = response.headers.get("Docker-Content-Digest", "")
                if response.headers.get_content_type() not in INDEX_TYPES or not DIGEST.fullmatch(digest):
                    raise ValueError(f"{image}:{reference} did not resolve to a multi-platform image index")
                return digest
        except urllib.error.HTTPError as error:
            if error.code != 404:
                raise
            return None

    def copy(self, image, digest, tags):
        command = ["docker", "buildx", "imagetools", "create", "--prefer-index=false"]
        for tag in tags:
            command += ["--tag", f"docker.io/{image}:{tag}"]
        subprocess.run([*command, f"docker.io/{image}@{digest}"], check=True, timeout=180)


def plan_tag_changes(previous, digest, *, write_once=False, check_only=False):
    changes = {}
    for (image, tag), current in previous.items():
        if current == digest:
            continue
        if write_once and current is not None:
            raise ValueError(f"Refusing to overwrite {image}:{tag}: {current} != {digest}")
        if check_only:
            raise ValueError(f"Current stable tags disagree with {digest}: {image}:{tag} is {current}")
        changes.setdefault(image, []).append(tag)
    return changes


def matching_version_digest(actual):
    digest = next(iter(actual.values()), None)
    if not digest or any(current != digest for current in actual.values()):
        raise ValueError(f"Version tags must exist and agree in both namespaces: {actual}")
    return digest


def apply_tag_changes(registry, previous, changes, digest):
    for image, pending in changes.items():
        for tag in pending:
            print(f"{image}:{tag} {previous[image, tag] or '(absent)'} -> {digest}", flush=True)
        registry.copy(image, digest, pending)
        for tag in pending:
            if registry.read(image, tag) != digest:
                raise ValueError(f"Read-back failed for {image}:{tag}; expected {digest}")


def move_tags(registry, images, tags, digest, *, check_only=False):
    # Snapshot both namespaces before mutating either. There is no transaction
    # across Docker Hub namespaces: a retry converges only unfinished aliases.
    previous = {(image, tag): registry.read(image, tag) for image in images for tag in tags}
    apply_tag_changes(registry, previous, plan_tag_changes(previous, digest, check_only=check_only), digest)


def publish(registry, images, version, digest):
    existing = {(image, version): registry.read(image, version) for image in images}
    changes = plan_tag_changes(existing, digest, write_once=True)
    for image in images:
        if registry.read(image, digest) != digest:
            raise ValueError(f"Built image {image}@{digest} is not available")
    apply_tag_changes(registry, existing, changes, digest)
    move_tags(registry, images, ["develop"], digest)


def promote(registry, images, version, *, check_only=False):
    actual = {image: registry.read(image, version) for image in images}
    digest = matching_version_digest(actual)
    print(f"Pinned version {version} to {digest}", flush=True)
    move_tags(registry, images, ["latest", "main"], digest, check_only=check_only)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("operation", choices=["publish", "promote", "check-stable"])
    parser.add_argument("--tag", required=True)
    parser.add_argument("--digest", help="Built digest (publish only)")
    args = parser.parse_args()
    tagged_version(args.tag)
    if args.operation == "publish":
        if not DIGEST.fullmatch(args.digest or ""):
            parser.error("Publish requires a SHA-256 digest")
    elif args.digest is not None:
        parser.error("Promote resolves the digest from the exact version tags")
    images = os.environ["IMAGE_NAMES"].split()
    if len(set(images)) != 2 or len(images) != 2 or not all(re.fullmatch(r"[a-z0-9_-]+/[a-z0-9_-]+", image) for image in images):
        parser.error("Expected both Docker Hub namespaces in IMAGE_NAMES")
    registry = DockerHub()
    started = time.monotonic()
    try:
        if args.operation == "publish":
            publish(registry, images, args.tag[1:], args.digest)
        else:
            promote(registry, images, args.tag[1:], check_only=args.operation == "check-stable")
    except (OSError, ValueError, KeyError, subprocess.SubprocessError) as error:
        parser.exit(1, f"Image {args.operation} failed: {error}\n")
    print(f"Image {args.operation} verified {len(images)} namespaces for {args.tag} in {time.monotonic() - started:.1f}s")


if __name__ == "__main__":
    main()
