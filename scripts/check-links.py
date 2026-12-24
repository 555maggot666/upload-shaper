#!/usr/bin/env python3
"""Checks relative links, images and anchors in the Markdown files of the repository.

Usage: check-links.py [root]

Checked are all *.md files that git tracks or would track. A target must be such a file (or a folder with one) with
exactly this spelling, an anchor must be a heading of the target as GitHub names it. Fenced code blocks, inline code,
comments and external URLs are ignored.
"""
import html
import posixpath
import re
import subprocess
import sys
from pathlib import Path
from urllib.parse import unquote

FENCE = re.compile(r"[ \t>]*(`{3,}|~{3,})(.*)")
# A fence can open on the line of a list item; a closing fence cannot.
LIST_MARKERS = re.compile(r"^(?:[ \t>]*(?:[-*+]|\d{1,9}[.)])(?=[ \t]))+")
CODE_SPAN = re.compile(r"(?<!`)(`+)(?!`)((?:(?!\n[ \t]*\n).)+?)(?<!`)\1(?!`)", re.DOTALL)
COMMENT = re.compile(r"<!--.*?-->", re.DOTALL)
HEADING = re.compile(r"^ {0,3}#{1,6}(?:[ \t]+(.*?))??(?:[ \t]+#+)?[ \t]*$", re.MULTILINE)
INLINE_LINK = re.compile(
    r"""\]\(\s*(<[^<>\n]*>|(?:[^\s()]|\([^\s()]*\))*)(?:\s+(?:"[^"]*"|'[^']*'|\([^()]*\)))?\s*\)""")
DEFINITION = re.compile(r"^ {0,3}\[([^\]^][^\]]*)\]:[ \t]*(<[^<>\n]*>|\S+)", re.MULTILINE)
REFERENCE = re.compile(r"(?<!\\)\[([^\[\]]+)\]\[([^\[\]]*)\]")
TAG = re.compile(r"""<[a-zA-Z][^\s/>]*(?:\s+[^\s"'=<>/]+(?:\s*=\s*(?:"[^"]*"|'[^']*'|[^\s"'<>]+))?)*\s*/?>""")
ATTRIBUTE = re.compile(r"""\s([a-zA-Z-]+)\s*=\s*(?:"([^"]*)"|'([^']*)'|([^\s"'<>]+))""")


def blank(match):
    """Removes a match but keeps its line breaks, so that line numbers stay right."""
    return re.sub(r"[^\n]", " ", match[0])


def without_fences(text):
    lines, fence = [], None
    for line in text.split("\n"):
        match = FENCE.match(line if fence else LIST_MARKERS.sub("", line))
        if fence:
            if match and match[1].startswith(fence) and not match[2].strip():
                fence = None
            line = ""
        elif match and not (match[1][0] == "`" and "`" in match[2]):
            fence = match[1]
            line = ""
        lines.append(line)
    return "\n".join(lines)


def attributes(text):
    """Yields (position, name, value) of the attributes of all HTML tags."""
    for tag in TAG.finditer(text):
        for match in ATTRIBUTE.finditer(tag[0]):
            value = next(group for group in match.groups()[1:] if group is not None)
            yield tag.start() + match.start(1), match[1].lower(), html.unescape(value)


def slug(heading):
    """The anchor that GitHub gives a heading."""
    codes = []

    def keep(match):
        codes.append(match[2].strip())
        return f"\0{len(codes) - 1}\0"

    text = CODE_SPAN.sub(keep, heading)
    text = re.sub(r"!\[[^\]]*\]\([^)]*\)", "", text)
    text = re.sub(r"\[([^\]]*)\](?:\([^)]*\)|\[[^\]]*\])", r"\1", text)
    text = TAG.sub("", text)
    text = re.sub(r"</[^>]*>", "", text)
    # Underscores around a word are emphasis, inside a word they stay.
    text = re.sub(r"(?<![^\W_])_+(?=[^\W_])|(?<=[^\W_])_+(?![^\W_])", "", text)
    text = re.sub(r"\0(\d+)\0", lambda match: codes[int(match[1])], text)
    return re.sub(r"[^\w\- ]", "", html.unescape(text).strip().lower()).replace(" ", "-")


def anchors(text):
    text = COMMENT.sub(blank, without_fences(text))
    result, counts = set(), {}
    for match in HEADING.finditer(text):
        base = slug(match[1] or "")
        name = base
        while name in result:
            counts[base] = counts.get(base, 0) + 1
            name = f"{base}-{counts[base]}"
        result.add(name)
    explicit = attributes(CODE_SPAN.sub(blank, text))
    return result | {value for _, name, value in explicit if name in ("id", "name")}


def links(text):
    """Yields (line, target, problem) for every link; problem is set if there is no target to check."""
    text = COMMENT.sub(blank, CODE_SPAN.sub(blank, without_fences(text)))

    def line(position):
        return text.count("\n", 0, position) + 1

    for match in INLINE_LINK.finditer(text):
        yield line(match.start()), match[1].strip("<>"), None
    defined = set()
    for match in DEFINITION.finditer(text):
        defined.add(" ".join(match[1].split()).lower())
        yield line(match.start()), match[2].strip("<>"), None
    for match in REFERENCE.finditer(text):
        label = " ".join((match[2] or match[1]).split())
        if label.lower() not in defined:
            yield line(match.start()), None, f"reference is not defined: {label}"
    for position, name, value in attributes(text):
        if name in ("href", "src"):
            yield line(position), value, None


def check(source, target, files, folders, read_anchors):
    """Returns why the link from source to target is broken, or None."""
    if re.match(r"[a-zA-Z][a-zA-Z0-9+.-]+:|//", target):
        return None
    if not target:
        return "empty link"
    path, _, fragment = target.partition("#")
    path = unquote(path.partition("?")[0])
    if path.startswith("/"):
        path = posixpath.normpath(path.lstrip("/") or ".")
    elif path:
        path = posixpath.normpath(posixpath.join(posixpath.dirname(source), path))
    else:
        path = source
    if path == ".." or path.startswith("../"):
        return f"target is outside the repository: {target}"
    if path not in files and path not in folders:
        spelled = next((name for name in sorted(files | folders) if name.lower() == path.lower()), None)
        return f"wrong upper/lower case: {target} (is {spelled})" if spelled else f"target does not exist: {target}"
    if not fragment:
        return None
    if path in folders:
        path = posixpath.normpath(posixpath.join(path, "README.md"))
    if path.lower().endswith(".md") and (path not in files or unquote(fragment) not in read_anchors(path)):
        return f"anchor does not exist: {target}"
    return None


def main():
    root = Path(sys.argv[1]) if len(sys.argv) > 1 else Path(__file__).resolve().parent.parent
    listed = subprocess.run(
        ["git", "-C", str(root), "ls-files", "-z", "--cached", "--others", "--exclude-standard"],
        stdout=subprocess.PIPE, check=True).stdout.decode("utf-8").split("\0")
    files = {name for name in listed if name and (root / name).is_file()}
    folders = {"."} | {"/".join(name.split("/")[:end]) for name in files for end in range(1, name.count("/") + 1)}
    documents = sorted(name for name in files if name.lower().endswith(".md"))
    if not documents:
        sys.exit(f"no Markdown files found in {root}")

    cache = {}

    def read_anchors(name):
        if name not in cache:
            cache[name] = anchors((root / name).read_text(encoding="utf-8"))
        return cache[name]

    problems, count = [], 0
    for source in documents:
        for line, target, problem in links((root / source).read_text(encoding="utf-8")):
            count += 1
            problem = problem or check(source, target, files, folders, read_anchors)
            if problem:
                problems.append((source, line, problem))
    for source, line, problem in sorted(problems):
        print(f"{source}:{line}: {problem}")
    print(f"{len(documents)} Markdown files, {count} links, {len(problems)} broken", file=sys.stderr)
    sys.exit(1 if problems else 0)


if __name__ == "__main__":
    main()
