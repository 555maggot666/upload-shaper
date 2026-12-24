#!/usr/bin/env python3
"""Tests for update-manifest.py. Runs it as a subprocess, so nothing is imported or cached."""
import hashlib
import json
import subprocess
import sys
import tempfile
import unittest
import zipfile
from pathlib import Path

SCRIPT = Path(__file__).resolve().with_name("update-manifest.py")
GUID = "11111111-2222-3333-4444-555555555555"


class UpdateManifestTests(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.directory = Path(directory.name)
        self.manifest = self.directory / "manifest.json"
        self.manifest.write_text("[]\n", encoding="utf-8")

    def build_file(self, version, name="Plugin", changelog='changelog: "Release."'):
        path = self.directory / "build.yaml"
        values = {
            "guid": GUID, "name": name, "version": version, "targetAbi": "12.2.0.0",
            "owner": "owner", "overview": "Overview", "category": "General",
            "imageUrl": "https://example.invalid/catalog.png",
        }
        lines = [f"{key}: {json.dumps(value)}" for key, value in values.items()]
        lines += ["description: >", "  First line", "  second line.", "artifacts:", '  - "Plugin.dll"', changelog]
        path.write_text("\n".join(lines) + "\n", encoding="utf-8")
        return path

    def zip_file(self, version, content="dll"):
        path = self.directory / f"plugin_{version}.zip"
        meta = {"guid": GUID, "version": version, "targetAbi": "12.2.0.0", "timestamp": "2026-01-02T03:04:05Z"}
        with zipfile.ZipFile(path, "w") as archive:
            # A fixed entry time, so that the same content always gives the same checksum.
            for name, data in (("meta.json", json.dumps(meta)), ("Plugin.dll", content)):
                archive.writestr(zipfile.ZipInfo(name, date_time=(2026, 1, 2, 3, 4, 4)), data)
        return path

    def run_script(self, *args):
        return subprocess.run([sys.executable, str(SCRIPT), *map(str, args)], capture_output=True, encoding="utf-8")

    def add(self, version, content="dll", zip_version=None, **build):
        archive = self.zip_file(zip_version or version, content)
        return self.run_script(
            archive, f"https://example.invalid/{archive.name}",
            "--manifest", self.manifest, "--build-file", self.build_file(version, **build))

    def plugin(self, result):
        self.assertEqual(0, result.returncode, result.stderr)
        (plugin,) = json.loads(self.manifest.read_text(encoding="utf-8"))
        return plugin

    def test_empty_array_and_empty_versions_get_one_complete_version(self):
        for start in ("[]", json.dumps([{"guid": GUID, "versions": []}])):
            with self.subTest(start=start):
                self.manifest.write_text(start, encoding="utf-8")
                plugin = self.plugin(self.add("1.0.0.0"))
                archive = self.directory / "plugin_1.0.0.0.zip"
                self.assertEqual(
                    {"guid": GUID, "name": "Plugin", "description": "First line second line.",
                     "overview": "Overview", "owner": "owner", "category": "General",
                     "imageUrl": "https://example.invalid/catalog.png",
                     "versions": [{
                         "version": "1.0.0.0", "changelog": "Release.", "targetAbi": "12.2.0.0",
                         "sourceUrl": "https://example.invalid/plugin_1.0.0.0.zip",
                         "checksum": hashlib.md5(archive.read_bytes()).hexdigest(),
                         "timestamp": "2026-01-02T03:04:05Z"}]},
                    plugin)

    def test_newer_versions_come_first_numerically_and_old_ones_are_kept(self):
        old = self.plugin(self.add("1.9.0.0"))["versions"][0]
        versions = self.plugin(self.add("1.10.0.0"))["versions"]
        self.assertEqual(["1.10.0.0", "1.9.0.0"], [v["version"] for v in versions])
        self.assertEqual(json.dumps(old), json.dumps(versions[1]))

    def test_the_same_version_is_replaced(self):
        first = self.plugin(self.add("1.0.0.0"))["versions"][0]
        before = self.manifest.read_bytes()
        self.plugin(self.add("1.0.0.0"))
        self.assertEqual(before, self.manifest.read_bytes())
        (second,) = self.plugin(self.add("1.0.0.0", content="other"))["versions"]
        self.assertNotEqual(first["checksum"], second["checksum"])

    def test_an_older_version_does_not_change_the_plugin_texts(self):
        self.plugin(self.add("2.0.0.0", name="New name"))
        plugin = self.plugin(self.add("1.0.0.0", name="Old name"))
        self.assertEqual("New name", plugin["name"])
        self.assertEqual(["2.0.0.0", "1.0.0.0"], [v["version"] for v in plugin["versions"]])

    def test_changelog_characters_and_lines_survive(self):
        text = '- Says "hello" from C:\\temp\n- Gr\u00fc\u00dfe'
        changelog = "changelog: |\n" + "".join(f"  {line}\n" for line in text.split("\n"))
        plugin = self.plugin(self.add("1.0.0.0", changelog=changelog))
        self.assertEqual(text, plugin["versions"][0]["changelog"])
        printed = self.run_script("--changelog", "--build-file", self.directory / "build.yaml")
        self.assertEqual((0, text + "\n"), (printed.returncode, printed.stdout))

    def test_the_build_yaml_of_the_repository_is_complete(self):
        result = self.run_script("--changelog")
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertTrue(result.stdout.strip())

    def test_empty_lines_in_a_folded_block_stay_line_breaks(self):
        changelog = "changelog: >\n  One\n  two.\n\n  Three.\n\n\n  Four.\n"
        plugin = self.plugin(self.add("1.0.0.0", changelog=changelog))
        self.assertEqual("One two.\nThree.\n\nFour.", plugin["versions"][0]["changelog"])

    def test_unsupported_lines_stop_with_the_line(self):
        # The changelog starts on line 14 of the generated build.yaml.
        cases = (
            ("changelog: >\n  First\nnot indented", "line 16 is not supported: 'not indented'"),
            ("changelog: >-\n  Text", "line 14 is not supported: 'changelog: >-'"),
            ("changelog: Release.", "line 14 is not supported: 'changelog: Release.'"),
            ('changelog: "Release."\nversion: 2.0.0.0', "line 15 is not supported: 'version: 2.0.0.0'"),
            ("changelog: >\n  Changes:\n    - one", "line 14: 'changelog' has extra indentation"),
        )
        for changelog, message in cases:
            with self.subTest(changelog=changelog):
                self.build_file("1.0.0.0", changelog=changelog)
                result = self.run_script("--changelog", "--build-file", self.directory / "build.yaml")
                self.assertEqual((1, ""), (result.returncode, result.stdout))
                self.assertIn(message, result.stderr)

    def test_the_changelog_is_only_printed_for_a_complete_build_file(self):
        path = self.build_file("1.0.0.0")
        path.write_text(path.read_text(encoding="utf-8").replace('owner: "owner"\n', ""), encoding="utf-8")
        result = self.run_script("--changelog", "--build-file", path)
        self.assertEqual((1, ""), (result.returncode, result.stdout))
        self.assertIn("'owner' is missing", result.stderr)

    def test_failures_leave_the_manifest_unchanged(self):
        cases = (
            ("[]\n", {"zip_version": "1.0.1.0"}, "version differs"),
            ("{broken", {}, "JSONDecodeError"),
            ("{}\n", {}, "not a JSON array"),
            ("[]\n", {"changelog": ""}, "'changelog' is missing"),
        )
        for content, arguments, message in cases:
            with self.subTest(message=message):
                self.manifest.write_text(content, encoding="utf-8")
                result = self.add("1.0.0.0", **arguments)
                self.assertNotEqual(0, result.returncode)
                self.assertIn(message, result.stderr)
                self.assertEqual(content, self.manifest.read_text(encoding="utf-8"))


if __name__ == "__main__":
    unittest.main()
