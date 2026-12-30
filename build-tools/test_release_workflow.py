import contextlib
import io
import json
from pathlib import Path
import unittest
from unittest import mock

import release_images as images
import release_workflow as workflow
from version_guard import promotion_order

BAKED = "sha256:" + "a" * 64
OTHER = "sha256:" + "b" * 64
MAIN = "sha256:" + "c" * 64
SHA = "1" * 40
NAMES = ["a/chaptarr", "b/chaptarr"]


class FakeHub:
    def __init__(self):
        self.refs = {(name, digest): digest for name in NAMES for digest in (BAKED, MAIN)}
        self.manifests = {}
        self.writes = []
        self.broken = None

    def read(self, image, tag):
        return self.refs.get((image, tag))

    def inspect(self, image, digest):
        return self.manifests[image, digest]

    def copy(self, image, digest, tags):
        if image == self.broken:
            raise ValueError("fixture registry permission error")
        self.writes.append((image, tuple(tags)))
        self.refs.update({(image, tag): digest for tag in tags})


def release(version, *, prerelease=True, draft=False):
    return {"tag_name": version, "draft": draft, "prerelease": prerelease}


class ReleaseWorkflowTests(unittest.TestCase):
    def test_release_build_and_verification_precede_git_tag_and_publication(self):
        release_yaml = Path(".github/workflows/release.yml").read_text(encoding="utf-8")
        self.assertIn("\n  image:\n    needs: [preflight, validate]\n", release_yaml)
        self.assertIn("\n  tag:\n    needs: [preflight, image]\n", release_yaml)
        self.assertIn("\n  publish:\n    needs: [preflight, image, tag]\n", release_yaml)
        publish_yaml = Path(".github/workflows/docker-publish.yml").read_text(encoding="utf-8")
        build, _, retag = publish_yaml.partition("\n  retag:\n")
        self.assertIn("release_images.py verify-build", build)
        self.assertNotIn("release_workflow.py verify-tag", build)
        self.assertIn("release_workflow.py verify-tag", retag)

    def test_neither_immutable_version_tag_can_be_replaced_in_either_namespace(self):
        for name in NAMES:
            for tag in ("0.9.1001", "0.9.1001-main"):
                with self.subTest(name=name, tag=tag):
                    hub = FakeHub()
                    hub.refs[name, tag] = OTHER
                    with self.assertRaisesRegex(ValueError, f"Refusing to overwrite {name}:{tag}"):
                        images.publish(hub, NAMES, "0.9.1001", BAKED, MAIN)
                    self.assertEqual(hub.writes, [])

    def test_publish_requires_both_built_digests_in_both_namespaces_before_any_write(self):
        hub = FakeHub()
        del hub.refs[NAMES[1], MAIN]
        with self.assertRaisesRegex(ValueError, f"Built image {NAMES[1]}@{MAIN} is not available"):
            images.publish(hub, NAMES, "0.9.1001", BAKED, MAIN)
        self.assertEqual(hub.writes, [])

    def test_partial_publication_reuses_immutable_tags_and_only_advances_develop(self):
        hub = FakeHub()
        hub.refs.update({(name, tag): OTHER for name in NAMES for tag in ("develop", "latest", "main")})
        hub.broken = NAMES[1]
        with contextlib.redirect_stdout(io.StringIO()):
            with self.assertRaisesRegex(ValueError, "fixture registry permission error"):
                images.publish(hub, NAMES, "0.9.1001", BAKED, MAIN)
            self.assertEqual(hub.writes, [(NAMES[0], ("0.9.1001",))])
            hub.broken = None
            hub.writes.clear()
            images.publish(hub, NAMES, "0.9.1001", BAKED, MAIN)
            self.assertEqual(hub.writes, [(NAMES[1], ("0.9.1001",))] +
                             [(name, ("0.9.1001-main",)) for name in NAMES] +
                             [(name, ("develop",)) for name in NAMES])
            for name in NAMES:
                self.assertEqual(hub.refs[name, "0.9.1001"], BAKED)
                self.assertEqual(hub.refs[name, "0.9.1001-main"], MAIN)
                self.assertEqual(hub.refs[name, "develop"], BAKED)
                self.assertEqual(hub.refs[name, "latest"], OTHER)
                self.assertEqual(hub.refs[name, "main"], OTHER)
            hub.writes.clear()
            images.publish(hub, NAMES, "0.9.1001", BAKED, MAIN)
            self.assertEqual(hub.writes, [])

    def test_build_verification_checks_shared_layers_per_platform_and_ignores_attestations(self):
        hub = FakeHub()
        platforms = {"linux/amd64", "linux/arm64", "linux/arm/v7"}
        descriptors = [{"os": "linux", "architecture": "amd64"},
                       {"os": "linux", "architecture": "arm64", "variant": "v8"},
                       {"os": "linux", "architecture": "arm", "variant": "v7"}]
        for channel, digest in (("develop", BAKED), ("main", MAIN)):
            manifests = [{"platform": {"os": "unknown", "architecture": "unknown"},
                          "annotations": {"vnd.docker.reference.type": "attestation-manifest"}}]
            for platform in descriptors:
                arch = platform["architecture"]
                child = f"{channel}-{arch}"
                manifests.append({"platform": platform, "digest": child})
                hub.manifests[NAMES[0], child] = {"layers": [{"digest": arch}, {"digest": channel}]}
            hub.manifests[NAMES[0], digest] = {"manifests": manifests}
        with contextlib.redirect_stdout(io.StringIO()) as log:
            images.verify_build(hub, NAMES, "0.9.1001", BAKED, MAIN, platforms)
            for platform in platforms:
                self.assertIn(f"distinct channel layer for {platform}", log.getvalue())
        main_arm = hub.manifests[NAMES[0], "main-arm"]
        main_arm["layers"][0]["digest"] = "wrong application layer"
        with self.assertRaisesRegex(ValueError, "linux/arm/v7 must differ only in the final package_info layer"):
            images.verify_build(hub, NAMES, "0.9.1001", BAKED, MAIN, platforms)
        hub.manifests[NAMES[0], MAIN]["manifests"].pop()
        with self.assertRaisesRegex(ValueError, "expected.*linux/arm/v7"):
            images.verify_build(hub, NAMES, "0.9.1001", BAKED, MAIN, platforms)
        self.assertEqual(hub.writes, [])

    def test_stable_candidate_must_exist_in_both_namespaces_and_agree_before_any_copy(self):
        hub = FakeHub()
        hub.refs.update({(name, "0.9.1001"): BAKED for name in NAMES})
        for check_only in (False, True):
            with self.assertRaisesRegex(ValueError, "Stable candidate 0.9.1001-main.*both update channels"):
                images.promote(hub, NAMES, "0.9.1001", check_only=check_only)
        hub.refs[NAMES[0], "0.9.1001-main"] = MAIN
        with self.assertRaisesRegex(ValueError, "must exist and agree"):
            images.promote(hub, NAMES, "0.9.1001")
        hub.refs[NAMES[1], "0.9.1001-main"] = OTHER
        with self.assertRaisesRegex(ValueError, "must exist and agree"):
            images.promote(hub, NAMES, "0.9.1001")
        self.assertEqual(hub.writes, [])

    def test_half_completed_promotion_retries_only_the_unfinished_namespace(self):
        hub = FakeHub()
        hub.refs.update({(name, "0.9.1001-main"): MAIN for name in NAMES})
        hub.refs.update({(name, "0.9.1001"): BAKED for name in NAMES})
        hub.broken = NAMES[1]
        with contextlib.redirect_stdout(io.StringIO()):
            with self.assertRaisesRegex(ValueError, "fixture registry permission error"):
                images.promote(hub, NAMES, "0.9.1001")
            self.assertEqual(hub.writes, [(NAMES[0], ("latest", "main"))])
            hub.broken = None
            hub.writes.clear()
            images.promote(hub, NAMES, "0.9.1001")
            self.assertEqual(hub.writes, [(NAMES[1], ("latest", "main"))])
            self.assertTrue(all(hub.refs[name, tag] == MAIN for name in NAMES for tag in ("latest", "main")))
            hub.writes.clear()
            images.promote(hub, NAMES, "0.9.1001", check_only=True)
            self.assertEqual(hub.writes, [])
            hub.refs[NAMES[1], "latest"] = OTHER
            with self.assertRaisesRegex(ValueError, "Current stable tags disagree"):
                images.promote(hub, NAMES, "0.9.1001", check_only=True)
            self.assertEqual(hub.writes, [])

    def test_promote_is_numeric_and_never_rolls_back(self):
        with contextlib.redirect_stderr(io.StringIO()) as stderr:
            with self.assertRaises(SystemExit):
                promotion_order("v0.9.999", "v0.9.1000")
            self.assertIn("current stable v0.9.1000 is newer", stderr.getvalue())
        self.assertEqual(promotion_order("v0.9.1000", "v0.9.999"), "newer")
        self.assertEqual(promotion_order("v0.9.1000", "v0.9.1000"), "current")

    def test_blank_promotion_refuses_historical_rollback(self):
        stable = release("v0.9.1000", prerelease=False)
        legacy = release("v0.9.999")
        with mock.patch.object(workflow, "published_releases", return_value=[stable, legacy]), \
             mock.patch.object(workflow, "command", return_value=json.dumps(stable)):
            with contextlib.redirect_stderr(io.StringIO()) as stderr:
                with self.assertRaises(SystemExit):
                    workflow.plan_promotion("")
                self.assertIn("current stable v0.9.1000 is newer", stderr.getvalue())

    def test_promotion_can_retry_resolution_then_revalidate_the_pinned_version(self):
        stable = release("v0.9.1000", prerelease=False)
        published = [stable, release("v0.9.999"), release("v0.9.1001")]
        newer = [*published, release("v0.9.1002")]
        with mock.patch.object(workflow, "published_releases",
                               side_effect=[ValueError("GitHub unavailable"), published, newer, newer]), \
             mock.patch.object(workflow, "command", return_value=json.dumps(stable)), mock.patch.object(workflow, "output") as outputs, \
             contextlib.redirect_stdout(io.StringIO()):
            with self.assertRaisesRegex(ValueError, "GitHub unavailable"):
                workflow.plan_promotion("")
            outputs.assert_not_called()
            workflow.plan_promotion("")
            selected = outputs.call_args.kwargs["tag"]
            self.assertEqual(selected, "v0.9.1001")
            workflow.plan_promotion(selected)
            workflow.plan_promotion("")
            self.assertEqual(outputs.call_args_list, [mock.call(tag="v0.9.1001", order="newer")] * 2 +
                             [mock.call(tag="v0.9.1002", order="newer")])

    def test_explicit_latest_only_verifies_the_current_stable_release(self):
        stable = release("v0.9.1000", prerelease=False)
        old = release("v0.9.999")
        with mock.patch.object(workflow, "published_releases", return_value=[stable, old]), \
             mock.patch.object(workflow, "command", return_value=json.dumps(stable)), mock.patch.object(workflow, "output") as outputs, \
             contextlib.redirect_stdout(io.StringIO()):
            workflow.plan_promotion("0.9.1000")
            outputs.assert_called_once_with(tag="v0.9.1000", order="current")

    def test_explicit_promotion_rejects_an_unpublished_version(self):
        stable = release("v0.9.1000", prerelease=False)
        published = [stable, release("v0.9.1001")]
        for extra in ([], [release("v0.9.1010", draft=True)]):
            with self.subTest(has_draft=bool(extra)), \
                 mock.patch.object(workflow, "command", side_effect=[json.dumps([published + extra]), json.dumps(stable)]), \
                 mock.patch.object(workflow, "output") as outputs:
                with self.assertRaisesRegex(ValueError, "v0.9.1010 is not a published develop prerelease"):
                    workflow.plan_promotion("0.9.1010")
                outputs.assert_not_called()

    def test_release_rejects_equal_or_higher_published_versions_on_any_page(self):
        older = release("v0.9.1000", prerelease=False)
        for existing in (release("v0.9.1001", prerelease=False), release("v0.9.1002")):
            with mock.patch.object(workflow, "command", return_value=json.dumps([[older], [existing]])), \
                 mock.patch.object(workflow, "require_tag") as check_tag, mock.patch.object(workflow, "output") as outputs:
                with self.assertRaisesRegex(ValueError, "newer or equal"):
                    workflow.plan_release("v0.9.1001", SHA)
                check_tag.assert_not_called()
                outputs.assert_not_called()

    def test_release_accepts_a_version_above_the_published_floor(self):
        older = release("v0.9.1000", prerelease=False)
        with mock.patch.object(workflow, "command", return_value=json.dumps([[older, release("v0.9.999")]])), \
             mock.patch.object(workflow, "require_tag") as check_tag, mock.patch.object(workflow, "output") as outputs:
            workflow.plan_release("v0.9.1001", SHA)
            check_tag.assert_called_once_with("v0.9.1001", SHA, allow_missing=True)
            outputs.assert_called_once_with(tag="v0.9.1001")

    def test_latest_read_failure_stops_release_resolution(self):
        with mock.patch.object(workflow, "command", side_effect=["[[]]", ValueError("gh: Not Found (HTTP 404)")]):
            with self.assertRaisesRegex(ValueError, "HTTP 404"):
                workflow.plan_promotion("")

    def test_announce_uses_just_the_notes_and_the_existing_git_tag(self):
        with mock.patch.object(workflow, "command", return_value="") as command, \
             mock.patch.object(workflow, "require_tag") as tag, \
             mock.patch.object(workflow, "release_notes", return_value="Approved changes"), \
             contextlib.redirect_stdout(io.StringIO()):
            tag.side_effect = ValueError("Git tag mismatch")
            with self.assertRaisesRegex(ValueError, "Git tag mismatch"):
                workflow.announce_release("v0.9.1001", SHA)
            command.assert_not_called()
            tag.reset_mock(side_effect=True)
            workflow.announce_release("v0.9.1001", SHA)
            command.assert_called_once_with("gh", "release", "create", "v0.9.1001",
                                            "--verify-tag", "--prerelease", "--title", "Chaptarr v0.9.1001",
                                            "--notes-file", "-", input_text="Approved changes\n")
            self.assertEqual(tag.call_args_list, [mock.call("v0.9.1001", SHA), mock.call("v0.9.1001", SHA)])

    def test_shared_notes_render_before_tagging_and_missing_version_creates_no_tag(self):
        source = json.loads(Path("release-notes/v0.9.1001.json").read_text(encoding="utf-8"))
        self.assertEqual(workflow.release_notes("v0.9.1001").split("\n\n"), [
            "\n".join(["## New", *["- " + item for item in source["new"]]]),
            "\n".join(["## Fixed", *["- " + item for item in source["fixed"]]]),
        ])
        with mock.patch.object(workflow, "command") as command:
            with self.assertRaisesRegex(ValueError, "Missing release notes"):
                workflow.create_tag("v99.99.99", SHA)
            command.assert_not_called()


if __name__ == "__main__":
    unittest.main()
