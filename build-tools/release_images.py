#!/usr/bin/env python3
"""Verify builds, publish versioned develop and main images, promote a release to the stable tags or check the stable tags."""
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
MAIN_SUFFIX = "-main"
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

    def inspect(self, image, digest):
        result = subprocess.run(["docker", "buildx", "imagetools", "inspect", "--raw", f"docker.io/{image}@{digest}"],
                                check=True, stdout=subprocess.PIPE, timeout=180)
        return json.loads(result.stdout)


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


def matching_version_digest(actual, tag):
    digest = next(iter(actual.values()), None)
    if not digest or any(current != digest for current in actual.values()):
        raise ValueError(f"Stable candidate {tag} must exist and agree in both namespaces: {actual}. "
                         "Promotion requires a release built with both update channels.")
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


def plan_version_tags(registry, images, version, digest, main_digest):
    if digest == main_digest:
        raise ValueError("The develop and main images must have different digests")
    plans = []
    for tag, target in [(version, digest), (version + MAIN_SUFFIX, main_digest)]:
        existing = {(image, tag): registry.read(image, tag) for image in images}
        plans.append((existing, plan_tag_changes(existing, target, write_once=True), target))
    for image in images:
        for target in (digest, main_digest):
            if registry.read(image, target) != target:
                raise ValueError(f"Built image {image}@{target} is not available")
    return plans


def platform_layers(registry, image, digest, platforms):
    manifests = {}
    for descriptor in registry.inspect(image, digest)["manifests"]:
        if descriptor.get("annotations", {}).get("vnd.docker.reference.type") == "attestation-manifest":
            continue
        platform = descriptor["platform"]
        name = f"{platform['os']}/{platform['architecture']}"
        variant = platform.get("variant")
        # OCI descriptors can spell the default arm64 variant explicitly.
        if variant and (name, variant) != ("linux/arm64", "v8"):
            name += f"/{variant}"
        if name in manifests:
            raise ValueError(f"Image {digest} has duplicate manifests for {name}")
        manifests[name] = descriptor["digest"]
    if manifests.keys() != platforms:
        raise ValueError(f"Image {digest} has platforms {sorted(manifests)}; expected {sorted(platforms)}")
    return {name: [layer["digest"] for layer in registry.inspect(image, child)["layers"]]
            for name, child in manifests.items()}


def verify_build(registry, images, version, digest, main_digest, platforms):
    plan_version_tags(registry, images, version, digest, main_digest)
    # Both namespaces resolve to these same content-addressed indexes.
    develop = platform_layers(registry, images[0], digest, platforms)
    main = platform_layers(registry, images[0], main_digest, platforms)
    for name in sorted(platforms):
        layers = develop[name]
        main_layers = main[name]
        if len(layers) < 2 or layers[:-1] != main_layers[:-1] or layers[-1] == main_layers[-1]:
            raise ValueError(f"Channel images for {name} must differ only in the final package_info layer")
        print(f"Verified shared application layers and distinct channel layer for {name}", flush=True)


def publish(registry, images, version, digest, main_digest):
    for existing, changes, target in plan_version_tags(registry, images, version, digest, main_digest):
        apply_tag_changes(registry, existing, changes, target)
    move_tags(registry, images, ["develop"], digest)


def promote(registry, images, version, *, check_only=False):
    tag = version + MAIN_SUFFIX
    actual = {image: registry.read(image, tag) for image in images}
    digest = matching_version_digest(actual, tag)
    print(f"Pinned stable candidate {tag} to {digest}", flush=True)
    move_tags(registry, images, ["latest", "main"], digest, check_only=check_only)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("operation", choices=["verify-build", "publish", "promote", "check-stable"])
    parser.add_argument("--tag", required=True)
    parser.add_argument("--digest", help="Built develop index digest")
    parser.add_argument("--main-digest", help="Built main index digest")
    parser.add_argument("--platforms", help="Comma-separated build platforms (verify-build only)")
    args = parser.parse_args()
    tagged_version(args.tag)
    if args.operation in ("verify-build", "publish"):
        if not all(DIGEST.fullmatch(digest or "") for digest in (args.digest, args.main_digest)):
            parser.error("Build verification and publication require both SHA-256 digests")
    elif args.digest is not None or args.main_digest is not None:
        parser.error("promote and check-stable use the version's -main tag. Omit --digest and --main-digest.")
    if bool(args.platforms) != (args.operation == "verify-build"):
        parser.error("verify-build requires --platforms. Omit --platforms for all other operations.")
    images = os.environ["IMAGE_NAMES"].split()
    if len(set(images)) != 2 or len(images) != 2 or not all(re.fullmatch(r"[a-z0-9_-]+/[a-z0-9_-]+", image) for image in images):
        parser.error("Expected both Docker Hub namespaces in IMAGE_NAMES")
    registry = DockerHub()
    started = time.monotonic()
    try:
        if args.operation == "verify-build":
            verify_build(registry, images, args.tag[1:], args.digest, args.main_digest, set(args.platforms.split(",")))
        elif args.operation == "publish":
            publish(registry, images, args.tag[1:], args.digest, args.main_digest)
        else:
            promote(registry, images, args.tag[1:], check_only=args.operation == "check-stable")
    except (OSError, ValueError, KeyError, subprocess.SubprocessError) as error:
        parser.exit(1, f"Image {args.operation} failed: {error}\n")
    print(f"Image {args.operation} verified {len(images)} namespaces for {args.tag} in {time.monotonic() - started:.1f}s")


if __name__ == "__main__":
    main()
