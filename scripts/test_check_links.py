#!/usr/bin/env python3
"""Tests for check-links.py. Runs it as a subprocess, so nothing is imported or cached."""
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

SCRIPT = Path(__file__).resolve().with_name("check-links.py")


class CheckLinksTests(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.directory = Path(directory.name)
        self.git("init", "-q")

    def git(self, *args):
        subprocess.run(["git", "-C", str(self.directory), *args], check=True, capture_output=True)

    def write(self, name, text=""):
        path = self.directory / name
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(text, encoding="utf-8")

    def run_script(self):
        return subprocess.run(
            [sys.executable, str(SCRIPT), str(self.directory)], capture_output=True, encoding="utf-8")

    def assert_valid(self):
        result = self.run_script()
        self.assertEqual((0, ""), (result.returncode, result.stdout), result.stderr)

    def assert_broken(self, *lines):
        result = self.run_script()
        self.assertEqual((1, list(lines)), (result.returncode, result.stdout.splitlines()), result.stderr)

    def test_valid_links_of_every_kind(self):
        self.write("docs/guide.md", "# Guide\n## How a `limit_x` is chosen?\n## [Stop](#guide) _now_ ##\n"
                   "[up](../README.md#top) [root](/README.md) [self](#how-a-limit_x-is-chosen) [stop](#stop-now)\n")
        self.write("docs/a b.png")
        self.write("README.md", "# Top\n"
                   "[guide](docs/guide.md#how-a-limit_x-is-chosen \"title\") [folder](docs) [space](docs/a%20b.png)\n"
                   "![image](<docs/a b.png>) [![badge](https://example.org/b.svg)](docs/guide.md)\n"
                   "[ref][Guide] [Guide][] <img src=\"docs/a%20b.png\" width=\"96\"> <a href='#top'>top</a>\n"
                   "[web](https://example.org/missing#x) [mail](mailto:a@example.org) [host](//example.org/x)\n"
                   "<a name=\"here\"></a> [here](#here)\n\n[guide]: docs/guide.md#guide\n")
        self.assert_valid()

    def test_a_missing_file_fails(self):
        self.write("README.md", "# Top\n\n[gone](docs/gone.md) and ![image](gone.png)\n[ref]: gone.md\n[x][nowhere]\n")
        self.assert_broken("README.md:3: target does not exist: docs/gone.md",
                           "README.md:3: target does not exist: gone.png",
                           "README.md:4: target does not exist: gone.md",
                           "README.md:5: reference is not defined: nowhere")

    def test_a_missing_anchor_fails(self):
        self.write("other.md", "# Other\n```\n# Only code\n```\n")
        self.write("README.md", "# Top\n[a](#nothing)\n[b](other.md#only-code)\n[c](other.md#Other)\n")
        self.assert_broken("README.md:2: anchor does not exist: #nothing",
                           "README.md:3: anchor does not exist: other.md#only-code",
                           "README.md:4: anchor does not exist: other.md#Other")

    def test_repeated_headings_get_numbers(self):
        self.write("README.md", "## Same\n## Same\n[a](#same) [b](#same-1)\n")
        self.assert_valid()
        self.write("README.md", "## Same\n## Same\n[c](#same-2)\n")
        self.assert_broken("README.md:3: anchor does not exist: #same-2")

    def test_links_in_code_and_comments_are_ignored(self):
        self.write("README.md", "```\n[a](gone.md)\n```\n  ~~~~md\n```\n<img src=\"gone.png\">\n  ~~~~\n"
                   "`[b](gone.md)` ``<a href=\"gone.md\">``\n<!-- [c](gone.md)\n-->\n[d](gone.md)\n")
        self.assert_broken("README.md:11: target does not exist: gone.md")

    def test_a_fence_can_open_on_a_list_line(self):
        self.write("README.md", "- ```\n  [a](gone.md)\n  ```\n[b](b.md)\n> 1. ~~~\n>    [c](gone.md)\n>    ~~~\n[d](d.md)\n"
                   "```\n- ```\n[e](gone.md)\n```\n[f](f.md)\n")
        self.assert_broken("README.md:4: target does not exist: b.md",
                           "README.md:8: target does not exist: d.md",
                           "README.md:13: target does not exist: f.md")

    def test_a_broken_html_image_fails(self):
        self.write("README.md", "<p align=\"center\">\n  <img alt=\"x\"\n       src=\"docs/logo.svg\">\n</p>\n")
        self.assert_broken("README.md:3: target does not exist: docs/logo.svg")

    def test_the_spelling_must_match_and_the_target_must_be_in_the_repository(self):
        self.write(".gitignore", "ignored.md\n")
        self.write("ignored.md")
        self.write("Guide.md")
        self.write("README.md", "[a](guide.md)\n[b](ignored.md)\n[c](../outside.md)\n[d]()\n")
        self.assert_broken("README.md:1: wrong upper/lower case: guide.md (is Guide.md)",
                           "README.md:2: target does not exist: ignored.md",
                           "README.md:3: target is outside the repository: ../outside.md",
                           "README.md:4: empty link")

    def test_deleted_files_are_left_out(self):
        self.write("old.md", "[a](gone.md)\n")
        self.write("README.md", "# Top\n")
        self.git("add", "-A")
        (self.directory / "old.md").unlink()
        self.assert_valid()
        self.write("README.md", "[old](old.md)\n")
        self.assert_broken("README.md:1: target does not exist: old.md")

    def test_no_markdown_files_is_an_error(self):
        result = self.run_script()
        self.assertEqual(1, result.returncode)
        self.assertIn("no Markdown files", result.stderr)


if __name__ == "__main__":
    unittest.main()
