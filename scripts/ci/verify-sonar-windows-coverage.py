#!/usr/bin/env python3
"""Bind native Windows Cobertura bytes to the exact source and executed binaries."""

from __future__ import annotations

import argparse
import hashlib
import json
import re
import subprocess
import xml.etree.ElementTree as ET
from pathlib import Path, PurePosixPath

from ci_safe_xml import parse_xml_bytes

ROOT = Path(__file__).resolve().parents[2]
ASSEMBLIES = {
    "Coglatas.Domain": "src/Coglatas.Domain",
    "Coglatas.Application": "src/Coglatas.Application",
    "Coglatas.Infrastructure": "src/Coglatas.Infrastructure",
    "Coglatas.UI.Core": "src/Coglatas.UI.Core",
    "Coglatas.Web": "src/Coglatas.Web",
    "Coglatas.SecurityArchitecture": "tools/Coglatas.SecurityArchitecture",
    "Coglatas.Tests": "tests/Coglatas.Tests",
}
GUID = r"[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}"


def digest(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def owned_bytes(root: Path, relative: str) -> bytes:
    path = PurePosixPath(relative)
    if (not relative or path.is_absolute() or path.as_posix() != relative
            or any(part in (".", "..") for part in path.parts) or "\\" in relative
            or ":" in relative or "\0" in relative):
        raise ValueError("Unsafe evidence path")
    current = root
    for part in path.parts:
        current /= part
        if current.is_symlink():
            raise ValueError("Symbolic evidence path")
    current.resolve().relative_to(root.resolve())
    return current.read_bytes()


def parse_xml(raw: bytes) -> ET.Element:
    if b"<!DOCTYPE" in raw.upper() or b"<!ENTITY" in raw.upper():
        raise ValueError("XML declarations are forbidden")
    return parse_xml_bytes(raw)


def native_report(folder: Path) -> tuple[str, list[str]]:
    reports = sorted(folder.glob("**/coverage.cobertura.xml"))
    primary = [p for p in reports if p.parent.parent == folder
               and re.fullmatch(GUID, p.parent.name)]
    if len(primary) != 1:
        raise ValueError("Expected one fresh native collector report")
    selected = primary[0].relative_to(folder).as_posix()
    original = owned_bytes(folder, selected)
    copies = []
    for path in reports:
        relative = path.relative_to(folder).as_posix()
        if relative == selected:
            continue
        parts = PurePosixPath(relative).parts
        if (len(parts) != 4 or parts[1] != "In"
                or not re.fullmatch(r"[A-Za-z0-9_.-]+", parts[2]) or not re.fullmatch(
                    r"[A-Za-z0-9_.-]*_" + re.escape(parts[2])
                    + r"_\d{4}-\d{2}-\d{2}_\d{2}_\d{2}_\d{2}", parts[0])):
            raise ValueError("Unexpected additional report layout")
        if owned_bytes(folder, relative) != original:
            raise ValueError("Native VSTest copy differs")
        copies.append(relative)
    return selected, copies


# VSTest TRX format namespace identifier, not a network destination.
TRX_NAMESPACE = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"


def inspect_trx(raw: bytes, expected_assembly: str | None = None) -> tuple[ET.Element, int]:
    """Parse once and validate the original native TRX execution accounting."""
    document = parse_xml(raw)
    if document.tag != f"{{{TRX_NAMESPACE}}}TestRun":
        raise ValueError("Expected native VSTest TestRun namespace")
    ns = {"t": TRX_NAMESPACE}
    counters = document.find("./t:ResultSummary/t:Counters", ns)
    cases = document.findall("./t:Results/t:UnitTestResult", ns)
    if counters is None or not cases or any(c.get("outcome") != "Passed" for c in cases):
        raise ValueError("Actual nonempty all-passed Windows tests required")
    count = len(cases)
    if any(int(counters.get(key, "-1")) != count for key in ("total", "executed", "passed")):
        raise ValueError("TRX execution accounting differs")
    if any(int(counters.get(key, "0")) for key in ("failed", "notExecuted", "aborted", "error", "timeout")):
        raise ValueError("Incomplete Windows tests")
    if expected_assembly is not None:
        definitions = document.findall("./t:TestDefinitions/t:UnitTest", ns)
        if (not definitions or {item.get("id") for item in definitions}
                != {item.get("testId") for item in cases}):
            raise ValueError("TRX definitions do not identify executed tests")
        expected = expected_assembly.replace("\\", "/")
        for definition in definitions:
            method = definition.find("./t:TestMethod", ns)
            actual = method.get("codeBase", "").replace("\\", "/") if method is not None else ""
            # Windows paths are insensitive to case; POSIX unit fixtures are not.
            if ((actual.lower() != expected.lower()) if re.match(r"[A-Za-z]:/", expected)
                    else actual != expected):
                raise ValueError("TRX references a different executed test assembly")
    return document, count


def verify_trx(raw: bytes, expected_assembly: str | None = None) -> int:
    """Retain the existing Windows counter API over the shared TRX parser."""
    return inspect_trx(raw, expected_assembly)[1]


def verify_report(raw: bytes, source) -> dict:
    document = parse_xml(raw)
    if document.tag != "coverage" or document.findall("./sources/source"):
        raise ValueError("Expected native deterministic Cobertura paths")
    sources, lines, conditions, generated = {}, {}, {}, {}
    for item in document.findall("./packages/package/classes/class"):
        filename = item.attrib["filename"]
        if not filename.startswith("/_/") or "/obj/" in filename:
            # These compiler-generated virtual documents also occur in the
            # unchanged Linux report. Retain their original bytes and ranges,
            # but never credit them as mapped Git production source.
            normalized = filename.replace("\\", "/")
            generators = (
                r"System.Text.RegularExpressions.Generator/System.Text.RegularExpressions.Generator.RegexGenerator/RegexGenerator.g.cs",
                r"Microsoft.AspNetCore.OpenApi.SourceGenerators/Microsoft.AspNetCore.OpenApi.SourceGenerators.XmlCommentGenerator/OpenApiXmlCommentSupport.generated.cs",
            )
            pattern = (r"(?:[A-Za-z]:/[^\x00]+/|/_/)(?:(?:src|tools)/Coglatas\.[A-Za-z.]+/obj/Release/net11\.0"
                       r"|obj/Coglatas\.[A-Za-z.]+/release)/(?:"
                       + "|".join(re.escape(x) for x in generators) + r")")
            if not re.fullmatch(pattern, normalized) or "/../" in normalized or "/./" in normalized:
                raise ValueError("Nondeterministic coverage source")
            points = []
            for line in item.findall("./lines/line"):
                number, hits = int(line.attrib["number"]), int(line.attrib["hits"])
                if number < 1 or hits < 0:
                    raise ValueError("Invalid generated source range or hit count")
                points.append(dict(line.attrib))
            generated.setdefault(filename, []).extend(points)
            continue
        relative = filename[3:]
        path = PurePosixPath(relative)
        if (path.as_posix() != relative or ".." in path.parts or "\\" in relative
                or ":" in relative or "\0" in relative or path.is_absolute()
                or not path.parts or path.parts[0] not in ("src", "tools")
                or path.suffix != ".cs" or {"bin", "obj"}.intersection(path.parts)):
            raise ValueError("Non-production or unsafe coverage source")
        data = source(relative)
        sources[relative] = digest(data)
        bound = len(data.decode("utf-8-sig").splitlines())
        for line in item.findall("./lines/line"):
            number, hits = int(line.attrib["number"]), int(line.attrib["hits"])
            if number < 1 or number > bound or hits < 0:
                raise ValueError("Invalid native source range or hit count")
            key = (relative, number)
            lines[key] = max(lines.get(key, 0), hits)
            branch = line.get("branch", "false").lower()
            if branch not in ("true", "false"):
                raise ValueError("Invalid branch flag")
            if branch == "true":
                match = re.fullmatch(r"[0-9.]+% \((\d+)/(\d+)\)", line.get("condition-coverage", ""))
                if not match:
                    raise ValueError("Missing original condition accounting")
                covered, total = map(int, match.groups())
                if total < 1 or covered > total:
                    raise ValueError("Invalid condition accounting")
                if key in conditions and conditions[key] != (covered, total):
                    raise ValueError("Conflicting native condition accounting")
                conditions[key] = (covered, total)
    if not sources or not lines or not any(lines.values()):
        raise ValueError("No native executed production coverage")
    return {"sources": sources, "unmappedGeneratedSources": generated,
            "lineEntries": len(lines),
            "zeroHitLines": sum(value == 0 for value in lines.values()),
            "coveredLines": sum(value > 0 for value in lines.values()),
            "conditions": sum(v[1] for v in conditions.values()),
            "coveredConditions": sum(v[0] for v in conditions.values())}


def git_reader(root: Path, executable: Path, sha: str):
    if not executable.is_absolute() or not executable.is_file():
        raise ValueError("Explicit absolute host Git executable required")
    boundaries = {root.absolute(), root.resolve()}
    # This CI verifier accepts a direct installed file, not a linked Git entry.
    # Check every original component before resolving, so a repository link or
    # intermediate alias cannot delegate selection to an outside target.
    for location in (executable, *executable.parents):
        for boundary in boundaries:
            try:
                location.relative_to(boundary)
            except ValueError:
                continue
            raise ValueError("Repository-local Git is not trusted")
        if location.is_symlink() or getattr(location, "is_junction", lambda: False)():
            raise ValueError("Linked Git selection requires a direct host installation path")
    selected = executable.resolve(strict=True)
    for boundary in boundaries:
        try:
            selected.relative_to(boundary)
        except ValueError:
            continue
        raise ValueError("Repository-local Git is not trusted")

    def git(*args):
        return subprocess.check_output([str(selected), *args], cwd=root, timeout=30)

    if git("rev-parse", "HEAD").decode().strip() != sha:
        raise ValueError("Checkout differs from expected source SHA")
    tree = git("rev-parse", "HEAD^{tree}").decode().strip()

    def source(relative):
        original = git("show", sha + ":" + relative)
        if owned_bytes(root, relative) != original:
            raise ValueError("Coverage source bytes differ from Git")
        return original

    return tree, source


def assemblies(root: Path, folder: Path, sha: str, capture: bool) -> dict:
    result = {}
    for name, project in ASSEMBLIES.items():
        for extension in ("dll", "pdb"):
            relative = "assemblies/" + name + "." + extension
            if capture:
                output = "bin/Release/net11.0/" + name + "." + extension
                data = owned_bytes(root, project + "/" + output)
                executed = owned_bytes(root, "tests/Coglatas.Tests/" + output)
                if data != executed:
                    raise ValueError("Executed assembly differs from project output")
                destination = folder / relative
                destination.parent.mkdir(exist_ok=True)
                with destination.open("xb") as stream:
                    stream.write(data)
            data = owned_bytes(folder, relative)
            if extension == "dll" and sha.encode() not in data:
                raise ValueError("Executed assembly lacks full source revision")
            result[relative] = digest(data)
    return result


def qualify(root: Path, folder: Path, executable: Path, sha: str, run: str,
            attempt: str, capture: bool) -> dict:
    if not re.fullmatch(r"[a-f0-9]{40}", sha) or not all(
            re.fullmatch(r"[1-9][0-9]*", x) for x in (run, attempt)):
        raise ValueError("Expected provider SHA/run/attempt required")
    tree, source = git_reader(root, executable, sha)
    report, copies = native_report(folder)
    raw = owned_bytes(folder, report)
    measured = verify_report(raw, source)
    trx = owned_bytes(folder, "windows-tests.trx")
    saved = None if capture else json.loads(owned_bytes(folder, "receipt.json"))
    producer_root = str(root) if capture else saved["producerCheckoutRoot"]
    if (not isinstance(producer_root, str) or "\0" in producer_root
            or ".." in producer_root.replace("\\", "/").split("/")
            or not re.match(r"(?:[A-Za-z]:[/\\]|/)", producer_root)):
        raise ValueError("Invalid producer checkout identity")
    expected_assembly = producer_root.rstrip("/\\") + "/tests/Coglatas.Tests/bin/Release/net11.0/Coglatas.Tests.dll"
    count = verify_trx(trx, expected_assembly)
    project = source("tests/Coglatas.Tests/Coglatas.Tests.csproj")
    if b"<TargetFramework>net11.0</TargetFramework>" not in project:
        raise ValueError("Unexpected native test target framework")
    if b'Include="coverlet.collector" Version="10.1.1"' not in project:
        raise ValueError("Unexpected native collector version")
    receipt = {"schemaVersion": 1, "sourceSha": sha, "treeSha": tree,
               "runId": run, "attempt": attempt, "platform": "Windows",
               "collectorVersion": "10.1.1", "filter": "Portability=CrossPlatform",
               "producerCheckoutRoot": producer_root,
               "collectorReport": report, "identicalVSTestCopies": copies,
               "reportSha256": digest(raw), "trxSha256": digest(trx),
               "passedTests": count, "coverage": measured,
               "executedArtifacts": assemblies(root, folder, sha, capture),
               "scope": "SUPPLEMENTAL_NATIVE_WINDOWS_COVERAGE_NOT_RELEASE_ACCEPTANCE"}
    publication = folder / "verified.cobertura.xml"
    if capture:
        with publication.open("xb") as stream:
            stream.write(raw)
        with (folder / "receipt.json").open("x", encoding="utf-8") as stream:
            json.dump(receipt, stream, indent=2, sort_keys=True)
            stream.write("\n")
    else:
        if saved != receipt or owned_bytes(folder, publication.name) != raw:
            raise ValueError("Producer receipt or publication bytes differ")
    return receipt


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("mode", choices=("capture", "consume"))
    parser.add_argument("--folder", type=Path, required=True)
    parser.add_argument("--git", type=Path, required=True)
    parser.add_argument("--sha", required=True)
    parser.add_argument("--run", required=True)
    parser.add_argument("--attempt", required=True)
    args = parser.parse_args()
    result = qualify(ROOT, args.folder.resolve(), args.git, args.sha,
                     args.run, args.attempt, args.mode == "capture")
    print(json.dumps({key: result[key] for key in (
        "sourceSha", "treeSha", "runId", "attempt", "reportSha256", "passedTests")}))


if __name__ == "__main__":
    main()
