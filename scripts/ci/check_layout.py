"""Check the tracked backend sources against the area registry in AGENTS.md."""

from collections import defaultdict
from pathlib import Path, PurePosixPath
import posixpath
import re
import subprocess
import sys
from urllib.parse import unquote, urlsplit

ROOT = Path(__file__).resolve().parents[2]
PROJECTS = {"Casazen.BrowserHost", "Casazen.Core", "Casazen.Infrastructure", "Casazen.ScriptHost", "Casazen.Web", "Casazen.Tests"}
# A program with one task keeps its sources at the root of the project.
FLAT_PROJECTS = {"Casazen.BrowserHost", "Casazen.ScriptHost"}
TEST_KINDS = {"Unit", "Integration"}
TEST_SUPPORT = {"Fixtures", "Qualification"}
TEST_AREAS = {"Unit": {"Architecture"}, "Integration": {"Acceptance", "Architecture", "Fakes", "Postgres"}}


def registered_areas():
    guide = (ROOT / "AGENTS.md").read_text(encoding="utf-8")
    registry = guide.partition("<!-- areas:start -->")[2].partition("<!-- areas:end -->")
    areas = set(re.findall(r"`([A-Z][A-Za-z0-9]*)`", registry[0]))
    if not registry[1] or not areas:
        raise ValueError("Registro delle aree mancante in AGENTS.md")
    return areas


def check(paths, areas):
    errors = []
    seen = {}
    siblings = defaultdict(set)
    parts = set()
    for path in paths:
        if len(path.parts) < 2:
            continue
        project, *folders, name = path.parts
        if project not in PROJECTS:
            continue
        key = str(path).casefold()
        if key in seen:
            errors.append(f"{path}: collisione con {seen[key]}")
        seen[key] = path

        if project in FLAT_PROJECTS:
            if folders:
                errors.append(f"{path}: {project} non ha sottocartelle")
        elif project == "Casazen.Tests":
            if folders and folders[0] in TEST_SUPPORT:
                continue
            if len(folders) < 2 or folders[0] not in TEST_KINDS:
                errors.append(f"{path}: usare Unit/<Area> o Integration/<Area>")
                continue
            kind, area = folders[:2]
            if area not in areas | TEST_AREAS[kind]:
                errors.append(f"{path}: area di test non registrata")
        else:
            if str(path) == "Casazen.Web/Program.cs":
                continue
            if project == "Casazen.Infrastructure" and folders[:1] == ["Migrations"]:
                continue
            if not folders or folders[0] not in areas:
                errors.append(f"{path}: scegliere un'area registrata in AGENTS.md")
                continue
            if project == "Casazen.Web":
                for suffix, role in (("Controller", "Controllers"),
                                     ("ServiceCollectionExtensions", "DependencyInjection"),
                                     ("HostedService", "HostedServices")):
                    if name.split(".")[0].endswith(suffix) and folders[1:2] != [role]:
                        errors.append(f"{path}: usare {folders[0]}/{role}/")
            if name.endswith("Repository.cs") and folders[1:2] != ["Repositories"]:
                errors.append(f"{path}: usare {folders[0]}/Repositories/")

        # A plain filename can occur in two namespaces. Only inspect multipart families.
        family = (project, name.split(".")[0])
        siblings[family].add(path.parent)
        if "." in path.stem:
            parts.add(family)

    for project, stem in sorted(parts):
        parents = siblings[project, stem]
        if len(parents) > 1:
            errors.append(f"{project}: verificare le parti di {stem} in {', '.join(sorted(map(str, parents)))}")
    return errors


def check_document_links(tracked):
    # A local checkout can retain empty directories after a move. Only Git paths count.
    targets = tracked | {parent for path in tracked for parent in path.parents}
    for path in sorted(tracked):
        if path.suffix != ".md":
            continue
        for number, line in enumerate((ROOT / path).read_text(encoding="utf-8").splitlines(), 1):
            for raw in re.findall(r"\]\((<[^>]+>|[^\s)]+)", line):
                url = urlsplit(raw.strip("<>"))
                if url.scheme or url.netloc or not url.path:
                    continue
                target = path.parent / unquote(url.path)
                if PurePosixPath(posixpath.normpath(target)) not in targets:
                    yield f"{path}:{number}: destinazione non versionata {raw}"


def check_project_references(tracked):
    # Include source comments, configuration, CI output and instructions, not just Markdown links.
    result = subprocess.run(
        ["git", "grep", "-nI", "-F", "docs/", "--", ".", ":!*.pdf"],
        cwd=ROOT, capture_output=True, text=True,
    )
    if result.returncode not in (0, 1):
        raise RuntimeError(result.stderr)
    reference = re.compile(r"(?<![\w/])(?P<file>docs/[\w./-]+\.md)\b(?:#(?P<anchor>[\w-]+))?")
    index = PurePosixPath("docs/README.md")
    if index not in tracked:
        yield f"{index}: indice mancante"
        return
    links = re.findall(r"\]\(([^)#]+\.md)(?:#[^)]*)?\)", (ROOT / index).read_text(encoding="utf-8"))
    indexed = {index} | {index.parent / link for link in links}
    headings = {}
    for line in result.stdout.splitlines():
        path, number, content = line.split(":", 2)
        for match in reference.finditer(content):
            target = PurePosixPath(match["file"])
            if target not in tracked or target not in indexed:
                yield f"{path}:{number}: riferimento esterno all'indice di progetto {target}"
            elif match["anchor"]:
                if target not in headings:
                    text = (ROOT / target).read_text(encoding="utf-8")
                    headings[target] = {
                        re.sub(r"[^\w -]", "", title.lower()).replace(" ", "-")
                        for title in re.findall(r"^#+ (.+)$", text, re.MULTILINE)
                    }
                if match["anchor"] not in headings[target]:
                    yield f"{path}:{number}: sezione inesistente {match[0]}"


def main():
    files = subprocess.check_output(["git", "ls-files", "-z"], cwd=ROOT)
    tracked = {PurePosixPath(name) for name in files.decode().split("\0") if name}
    paths = sorted(path for path in tracked if path.suffix == ".cs")
    errors = check(paths, registered_areas())
    errors.extend(check_document_links(tracked))
    errors.extend(check_project_references(tracked))
    if errors:
        print("\n".join(errors), file=sys.stderr)
        return 1
    print(f"Struttura verificata per {len(paths)} sorgenti C# e collegamenti Markdown locali.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
