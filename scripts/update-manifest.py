#!/usr/bin/env python3
"""Adds a built plugin ZIP to manifest.json (Jellyfin plugin repository format).

Usage: update-manifest.py <zip> <source-url> [--manifest PATH]
       update-manifest.py --changelog

All plugin texts come from build.yaml. The same version is replaced, versions are
sorted newest first, and the plugin texts follow the newest version only.
"""
import argparse
import hashlib
import json
import os
import re
import sys
import textwrap
import zipfile
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
PLUGIN_KEYS = ("guid", "name", "description", "overview", "owner", "category", "imageUrl")
RELEASE_KEYS = PLUGIN_KEYS + ("version", "targetAbi", "changelog")
BUILD_PART = re.compile(
    r'(?:---|[ \t]*#.*)?[ \t]*\n'
    r'|(\w+):[ \t]*(?:(".*")[ \t]*\n|([>|])[ \t]*\n((?:(?:[ \t]+.*)?\n)*)|\n(?:[ \t]+- .*\n)+)')


def read_build(path):
    """Reads the parts of YAML that build.yaml uses and stops at any other line.

    Supported: ---, comments, key: "value", key: > and key: | blocks, and key: with a list below it.
    """
    text = path.read_text(encoding="utf-8") + "\n"
    values, position = {}, 0
    while position < len(text):
        line = text.count("\n", 0, position) + 1
        match = BUILD_PART.match(text, position)
        if not match:
            sys.exit(f"build.yaml line {line} is not supported: {text[position:].splitlines()[0]!r}")
        position = match.end()
        key, quoted, style, block = match.groups()
        if quoted:
            values[key] = json.loads(quoted)
        elif style:
            value = "\n".join(part.rstrip() for part in textwrap.dedent(block).strip().splitlines())
            if style == ">":
                if re.search(r"(?m)^[ \t]", value):
                    sys.exit(f"build.yaml line {line}: '{key}' has extra indentation in a > block, use |")
                # As in YAML: a line break becomes a space, each empty line stays a line break.
                value = re.sub(r"\n+", lambda breaks: "\n" * (len(breaks[0]) - 1) or " ", value)
            values[key] = value
    return values


def require(values, keys):
    for key in keys:
        if not values.get(key):
            sys.exit(f"Value '{key}' is missing in build.yaml")


def version_key(entry):
    return tuple(int(part) for part in entry["version"].split("."))


def update(zip_path, source_url, manifest_path, build):
    with zipfile.ZipFile(zip_path) as archive:
        meta = json.loads(archive.read("meta.json"))
    for key in ("guid", "version", "targetAbi"):
        if meta.get(key) != build[key]:
            sys.exit(f"{key} differs: ZIP has {meta.get(key)!r}, build.yaml has {build[key]!r}")

    plugins = json.loads(manifest_path.read_text(encoding="utf-8"))
    if not isinstance(plugins, list):
        sys.exit(f"{manifest_path} is not a JSON array")
    plugin = next((p for p in plugins if p["guid"] == build["guid"]), None)
    if plugin is None:
        plugin = {key: build[key] for key in PLUGIN_KEYS}
        plugins.append(plugin)

    release = {
        "version": build["version"],
        "changelog": build["changelog"],
        "targetAbi": build["targetAbi"],
        "sourceUrl": source_url,
        "checksum": hashlib.md5(Path(zip_path).read_bytes()).hexdigest(),
        # From the ZIP, not "now": the same ZIP gives the same manifest.
        "timestamp": meta["timestamp"],
    }
    others = [v for v in plugin.get("versions", []) if version_key(v) != version_key(release)]
    plugin["versions"] = sorted(others + [release], key=version_key, reverse=True)
    if plugin["versions"][0] is release:
        plugin.update({key: build[key] for key in PLUGIN_KEYS})

    temporary = manifest_path.with_name(manifest_path.name + ".tmp")
    temporary.write_text(json.dumps(plugins, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
    os.replace(temporary, manifest_path)


def main():
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("zip", nargs="?", help="plugin ZIP containing meta.json")
    parser.add_argument("source_url", nargs="?", help="public download URL of the ZIP")
    parser.add_argument("--manifest", type=Path, default=ROOT / "manifest.json")
    parser.add_argument("--build-file", type=Path, default=ROOT / "build.yaml")
    parser.add_argument("--changelog", action="store_true", help="print the changelog of build.yaml and exit")
    args = parser.parse_args()

    build = read_build(args.build_file)
    # Also for --changelog: the release is created from it, so the catalog entry must be possible.
    require(build, RELEASE_KEYS)
    if args.changelog:
        print(build["changelog"])
        return
    if not args.zip or not args.source_url:
        parser.error("zip and source-url are required")
    update(args.zip, args.source_url, args.manifest, build)
    print(f"manifest updated: {args.manifest}", file=sys.stderr)


if __name__ == "__main__":
    main()
