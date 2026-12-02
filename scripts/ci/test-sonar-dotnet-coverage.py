#!/usr/bin/env python3
"""Positive and negative controls for real OpenCover production evidence."""

from __future__ import annotations

import importlib.util
import io
import json
from contextlib import redirect_stdout
import subprocess
import tempfile
import unittest
import xml.etree.ElementTree as ET
from pathlib import Path

SCRIPT = Path(__file__).with_name("verify-sonar-dotnet-coverage.py")
SPEC = importlib.util.spec_from_file_location("sonar_coverage", SCRIPT)
if not (SPEC and SPEC.loader):
    raise AssertionError
MODULE = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(MODULE)


class CoverageTests(unittest.TestCase):
    def setUp(self) -> None:
        self.work = tempfile.TemporaryDirectory()
        self.addCleanup(self.work.cleanup)
        self.root = Path(self.work.name)
        self.source = self.root / "src/App/Logic.cs"
        self.source.parent.mkdir(parents=True)
        self.source.write_text("public class Logic {}", encoding="utf-8")
        self.report = self.root / "coverage.opencover.xml"

    def write_report(self, *, path: Path | None = None, visits: str = "2",
                     fileid: str = "1") -> None:
        document = ET.Element("CoverageSession")
        module = ET.SubElement(ET.SubElement(document, "Modules"), "Module")
        files = ET.SubElement(module, "Files")
        ET.SubElement(files, "File", uid="1", fullPath=str(path or self.source))
        points = ET.SubElement(module, "SequencePoints")
        ET.SubElement(points, "SequencePoint", fileid=fileid, vc=visits)
        ET.SubElement(points, "SequencePoint", fileid="1", vc="0")
        ET.ElementTree(document).write(self.report, encoding="utf-8")

    def test_visited_and_unvisited_production_points_are_retained(self) -> None:
        self.write_report()
        result = MODULE.verify_report(self.report, self.root)
        self.assertEqual(result["productionFiles"], 1)
        self.assertEqual(result["sequencePoints"], 2)
        self.assertEqual(result["visitedSequencePoints"], 1)
        self.assertEqual(len(result["reportSha256"]), 64)

    def test_empty_or_summary_only_report_fails(self) -> None:
        self.report.write_text('<CoverageSession><Summary visitedSequencePoints="42"/></CoverageSession>')
        with self.assertRaises(ValueError):
            MODULE.verify_report(self.report, self.root)

    def test_deterministic_paths_bind_to_checkout_without_rewriting_native_bytes(self) -> None:
        self.write_report()
        document = ET.parse(self.report)
        document.find("./Modules/Module/Files/File").set("fullPath", "/_/src/App/Logic.cs")
        document.write(self.report, encoding="utf-8")
        original = self.report.read_bytes()
        result = MODULE.verify_report(self.report, self.root)
        self.assertEqual(result["productionFiles"], 1)
        self.assertEqual(result["sequencePoints"], 2)
        self.assertEqual(result["visitedSequencePoints"], 1)
        self.assertEqual(self.report.read_bytes(), original)

    def test_deterministic_paths_reject_aliases_missing_sources_and_test_credit(self) -> None:
        for path in ("/_/src/../App/Logic.cs", "/_/src//App/Logic.cs",
                     "/_/src/App/Missing.cs", "/_/tests/PassingTests.cs",
                     "/_/src/App/obj/Generated.cs", "/_/src/App/Logic.cs/../Logic.cs"):
            with self.subTest(path=path):
                self.write_report()
                document = ET.parse(self.report)
                document.find("./Modules/Module/Files/File").set("fullPath", path)
                document.write(self.report, encoding="utf-8")
                with self.assertRaises(ValueError):
                    MODULE.verify_report(self.report, self.root)

    def test_all_unvisited_points_fail(self) -> None:
        self.write_report(visits="0")
        with self.assertRaises(ValueError):
            MODULE.verify_report(self.report, self.root)

    def test_tests_only_coverage_cannot_satisfy_production_evidence(self) -> None:
        self.write_report(path=self.root / "tests/PassingTests.cs")
        with self.assertRaises(ValueError):
            MODULE.verify_report(self.report, self.root)

    def test_unknown_file_reference_cannot_supply_visits(self) -> None:
        self.write_report(fileid="99")
        with self.assertRaises(ValueError):
            MODULE.verify_report(self.report, self.root)

    def test_missing_production_source_fails(self) -> None:
        self.write_report(path=self.root / "src/App/Missing.cs")
        with self.assertRaises(ValueError):
            MODULE.verify_report(self.report, self.root)

    def test_another_checkout_cannot_supply_source_paths(self) -> None:
        self.write_report(path=self.root.parent / "other-checkout/src/Logic.cs")
        with self.assertRaises(ValueError):
            MODULE.verify_report(self.report, self.root)

    def test_malformed_or_wrong_format_report_fails(self) -> None:
        for content in ("broken", "<coverage/>"):
            with self.subTest(content=content):
                self.report.write_text(content)
                with self.assertRaises((ValueError, ET.ParseError)):
                    MODULE.verify_report(self.report, self.root)

    def test_generated_points_cannot_supply_production_visits(self) -> None:
        generated = self.root / "src/App/obj/Release/Generated.cs"
        generated.parent.mkdir(parents=True)
        generated.write_text("// generated", encoding="utf-8")
        self.write_report(path=generated)
        with self.assertRaises(ValueError):
            MODULE.verify_report(self.report, self.root)

    def test_missing_or_multiple_reports_fail_before_receipt(self) -> None:
        original_root = MODULE.ROOT
        self.addCleanup(setattr, MODULE, "ROOT", original_root)
        MODULE.ROOT = self.root
        with self.assertRaises(ValueError):
            MODULE.main()
        self.write_report()
        for folder in ("a", "b"):
            destination = self.root / "artifacts/sonar-dotnet" / folder
            destination.mkdir(parents=True)
            (destination / "coverage.opencover.xml").write_bytes(self.report.read_bytes())
        with self.assertRaises(ValueError):
            MODULE.main()
        self.assertFalse((self.root / "artifacts/sonar-dotnet/receipt.json").exists())

    def test_receipt_binds_real_report_and_git_checkout(self) -> None:
        original_root = MODULE.ROOT
        self.addCleanup(setattr, MODULE, "ROOT", original_root)
        MODULE.ROOT = self.root
        for args in (["init", "--quiet"], ["add", "src"],
                     ["-c", "user.name=Coverage control", "-c",
                      "user.email=coverage@example.test", "-c", "commit.gpgsign=false",
                      "commit", "--quiet", "-m", "Synthetic coverage fixture"]):
            subprocess.run(["git", *args], cwd=self.root, check=True, capture_output=True)
        self.write_report()
        destination = self.root / "artifacts/sonar-dotnet/993ff674-8ddf-4916-ac9a-b6f614e902a2"
        destination.mkdir(parents=True)
        (destination / "coverage.opencover.xml").write_bytes(self.report.read_bytes())
        output = io.StringIO()
        with redirect_stdout(output):
            MODULE.main()
        result = json.loads((destination.parent / "receipt.json").read_text())
        self.assertEqual(json.loads(output.getvalue()), result)
        expected_sha = subprocess.check_output(
            ["git", "rev-parse", "HEAD"], cwd=self.root, text=True).strip()
        self.assertEqual(result["sourceSha"], expected_sha)
        self.assertEqual(len(result["treeSha"]), 40)
        self.assertEqual(result["visitedSequencePoints"], 1)
        self.assertEqual(result["identicalVSTestCopies"], 0)
        self.assertEqual((destination.parent / "verified.opencover.xml").read_bytes(), self.report.read_bytes())
        self.assertEqual(result["reportSha256"], MODULE.verify_report(self.report, self.root)["reportSha256"])
        self.assertEqual(result["scope"], "DOTNET_COVERAGE_IMPORT_ONLY_NOT_RELEASE_ACCEPTANCE")

    def collector_fixture(self) -> tuple[Path, Path, Path]:
        self.write_report()
        folder = self.root / "artifacts/sonar-dotnet"
        primary = folder / "993ff674-8ddf-4916-ac9a-b6f614e902a2/coverage.opencover.xml"
        attachment = folder / "_runner_2026-10-28_22_40_45/In/runner/coverage.opencover.xml"
        for path in (primary, attachment):
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(self.report.read_bytes())
        return folder, primary, attachment

    def test_native_vstest_identical_attachment_is_not_a_second_collector(self) -> None:
        folder, primary, _ = self.collector_fixture()
        self.assertEqual(MODULE.select_collector_report(folder), (primary, 1))

    def test_changed_vstest_attachment_fails(self) -> None:
        folder, _, attachment = self.collector_fixture()
        attachment.write_bytes(attachment.read_bytes() + b" ")
        with self.assertRaisesRegex(ValueError, "differs"):
            MODULE.select_collector_report(folder)

    def test_two_collectors_fail_even_with_identical_bytes(self) -> None:
        folder, primary, _ = self.collector_fixture()
        second = folder / "22222222-2222-4222-8222-222222222222/coverage.opencover.xml"
        second.parent.mkdir()
        second.write_bytes(primary.read_bytes())
        with self.assertRaisesRegex(ValueError, "one fresh"):
            MODULE.select_collector_report(folder)

    def test_attachment_without_collector_fails(self) -> None:
        folder, primary, _ = self.collector_fixture()
        primary.unlink()
        with self.assertRaisesRegex(ValueError, "one fresh"):
            MODULE.select_collector_report(folder)

    def test_unexpected_nested_report_fails_even_with_identical_bytes(self) -> None:
        folder, primary, _ = self.collector_fixture()
        extra = folder / "unrecognized/coverage.opencover.xml"
        extra.parent.mkdir()
        extra.write_bytes(primary.read_bytes())
        with self.assertRaisesRegex(ValueError, "layout"):
            MODULE.select_collector_report(folder)

    def test_attachment_runner_identity_must_match_directory(self) -> None:
        folder, _, attachment = self.collector_fixture()
        wrong = folder / "_other_2026-10-28_22_40_45/In/runner/coverage.opencover.xml"
        wrong.parent.mkdir(parents=True)
        wrong.write_bytes(attachment.read_bytes())
        with self.assertRaisesRegex(ValueError, "layout"):
            MODULE.select_collector_report(folder)

    def test_invalid_visit_counts_fail(self) -> None:
        for visits in ("-1", "invalid"):
            with self.subTest(visits=visits):
                self.write_report(visits=visits)
                with self.assertRaises(ValueError):
                    MODULE.verify_report(self.report, self.root)


    def parallel_fixture(self):
        for args in (["init", "--quiet"], ["add", "src"],
                     ["-c", "user.name=Coverage control", "-c",
                      "user.email=coverage@example.test", "-c", "commit.gpgsign=false",
                      "commit", "--quiet", "-m", "Synthetic coverage fixture"]):
            subprocess.run(["git", *args], cwd=self.root, check=True, capture_output=True)
        sha = subprocess.check_output(["git", "rev-parse", "HEAD"],
                                      cwd=self.root, text=True).strip()
        tree = subprocess.check_output(["git", "rev-parse", "HEAD^{tree}"],
                                       cwd=self.root, text=True).strip()
        native = MODULE._native_verifier()
        folder = self.root / "artifacts/sonar-dotnet"
        folder.mkdir(parents=True)
        self.write_report()
        report = folder / "verified.opencover.xml"
        report.write_bytes(self.report.read_bytes())
        receipt = MODULE.verify_report(report, self.root)
        receipt.update(sourceSha=sha, treeSha=tree,
                       scope="DOTNET_COVERAGE_IMPORT_ONLY_NOT_RELEASE_ACCEPTANCE")
        (folder / "receipt.json").write_text(json.dumps(receipt))
        trx = b"synthetic TRX fixture for handoff binding"
        mapping = b"synthetic source mapping"
        (folder / "backend-tests.trx").write_bytes(trx)
        (folder / "deterministic-source-roots.original").write_bytes(mapping)
        digests = {}
        for name, project in native.ASSEMBLIES.items():
            for ext in ("dll", "pdb"):
                output = "bin/Release/net11.0/" + name + "." + ext
                data = (name + ext + sha).encode()
                for prefix in (project, "tests/Coglatas.Tests"):
                    path = self.root / prefix / output
                    path.parent.mkdir(parents=True, exist_ok=True)
                    path.write_bytes(data)
                digests["assemblies/" + name + "." + ext] = native.digest(data)
        mapping_path = self.root / "tests/Coglatas.Tests/bin/Release/net11.0/CoverletSourceRootsMapping_Coglatas.Tests"
        mapping_path.write_bytes(mapping)
        (folder / "pre-test-rebuild").mkdir()
        (folder / "pre-test-rebuild/outputs.json").write_text(
            json.dumps(dict(sourceSha=sha, artifacts=digests)))
        executed = dict(sourceSha=sha, runId="100", attempt="1",
                        productionBinariesUnchanged=True,
                        trxSha256=native.digest(trx), sourceMappingSha256=native.digest(mapping),
                        executedArtifacts=digests.copy())
        executed["executedArtifacts"]["assemblies/Coglatas.Tests.dll"] = "0" * 64
        (folder / "binary-provenance.json").write_text(json.dumps(executed))
        return folder, sha

    def test_parallel_handoff_requires_exact_execution_and_scanner_build(self):
        folder, sha = self.parallel_fixture()
        MODULE.verify_parallel_handoff(self.root, folder, sha, "100", "1")
        MODULE.verify_parallel_handoff(self.root, folder, sha, "100", "1", compare_build=True)
        for identity in (("0" * 40, "100", "1"), (sha, "101", "1"),
                         (sha, "100", "2"), (sha, "0", "1")):
            with self.subTest(identity=identity), self.assertRaises(ValueError):
                MODULE.verify_parallel_handoff(self.root, folder, *identity)

    def test_parallel_handoff_rejects_receipt_and_native_evidence_changes(self):
        folder, sha = self.parallel_fixture()
        for name in ("verified.opencover.xml", "backend-tests.trx",
                     "deterministic-source-roots.original", "receipt.json",
                     "pre-test-rebuild/outputs.json", "binary-provenance.json"):
            path = folder / name
            original = path.read_bytes()
            with self.subTest(name=name):
                path.write_bytes(b"")
                with self.assertRaises(ValueError):
                    MODULE.verify_parallel_handoff(self.root, folder, sha, "100", "1")
                path.write_bytes(original)
        for name in ("verified.opencover.xml", "backend-tests.trx",
                     "deterministic-source-roots.original"):
            path = folder / name
            original = path.read_bytes()
            with self.subTest(name=name):
                path.write_bytes(original + b" ")
                with self.assertRaises(ValueError):
                    MODULE.verify_parallel_handoff(self.root, folder, sha, "100", "1")
                path.write_bytes(original)
        path = folder / "binary-provenance.json"
        original = path.read_bytes()
        for key, replacement in (
            ("productionBinariesUnchanged", False),
            ("executedArtifacts", {}),
            ("sourceMappingSha256", "1" * 64),
            ("executedArtifacts", json.loads(original)["executedArtifacts"] |
             {"assemblies/Coglatas.Domain.dll": "1" * 64}),
        ):
            with self.subTest(key=key):
                value = json.loads(original)
                value[key] = replacement
                path.write_text(json.dumps(value))
                with self.assertRaises(ValueError):
                    MODULE.verify_parallel_handoff(self.root, folder, sha, "100", "1")
        path.write_bytes(original)
        MODULE.verify_parallel_handoff(self.root, folder, sha, "100", "1")

    def test_parallel_handoff_rejects_scanner_binary_copy_and_mapping_mismatches(self):
        folder, sha = self.parallel_fixture()
        paths = (
            "src/Coglatas.Domain/bin/Release/net11.0/Coglatas.Domain.dll",
            "tests/Coglatas.Tests/bin/Release/net11.0/Coglatas.Domain.pdb",
            "tests/Coglatas.Tests/bin/Release/net11.0/CoverletSourceRootsMapping_Coglatas.Tests",
        )
        for name in paths:
            path = self.root / name
            original = path.read_bytes()
            with self.subTest(name=name):
                path.write_bytes(original + b"changed")
                with self.assertRaises(ValueError):
                    MODULE.verify_parallel_handoff(self.root, folder, sha, "100", "1", compare_build=True)
                path.write_bytes(original)
        MODULE.verify_parallel_handoff(self.root, folder, sha, "100", "1", compare_build=True)


    def test_scanner_compatible_fixture_binds_prebuild_and_fresh_physical_inputs(self):
        import importlib.util

        spec = importlib.util.spec_from_file_location(
            "scanner_trial_test", SCRIPT.with_name("verify-sonar-scanner-identity-trial.py"))
        trial = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(trial)
        reproduction = trial.reproduction()
        native = trial.native()
        folder = self.root / "artifacts/sonar-dotnet"
        archive = folder / "compiler-identity"
        archive.mkdir(parents=True)
        identity = {"sourceSha": "a" * 40, "treeSha": "b" * 40,
                    "runId": "100", "attempt": "1", "workspace": str(self.root)}
        keys = {"assemblies/" + name + "." + ext
                for name in native.ASSEMBLIES for ext in ("dll", "pdb")}
        for name in keys:
            path = archive / name
            path.parent.mkdir(exist_ok=True)
            path.write_bytes(("fixture " + name).encode())
        mapping = b"original deterministic mapping"
        (archive / "mapping.original").write_bytes(mapping)
        inventory = ("PROBE\n" + reproduction.FIXTURE_PREFIX + "1.xml\n" +
                     reproduction.FIXTURE_PREFIX + "2.xml\n")
        for name in reproduction.PROJECTS:
            target = archive / name
            target.mkdir()
            (target / reproduction.GENERATOR).write_bytes(b"fixture generated source")
            (target / "inputs.txt").write_text(inventory, encoding="utf-8")
        hashes = reproduction.manifest(archive)
        before = {name: hashes[name] for name in keys}
        receipt = dict(identity, xmlCount=2, hashes=hashes, assemblies=before)
        (archive / "receipt.json").write_text(json.dumps(receipt), encoding="utf-8")
        physical = folder / "physical-compiler-inputs.txt"
        physical.write_text(inventory, encoding="utf-8")
        physical_map = folder / "physical-test-source-roots.original"
        physical_map.write_bytes(b"physical mapping")
        result = MODULE.scanner_compatible_fixture(self.root, folder, identity, before, mapping)
        self.assertEqual(result["fixtureXmlCount"], 2)
        self.assertEqual(result["physicalCompilerInputsSha256"], native.digest(physical.read_bytes()))
        for invalid in (
            identity | {"attempt": "2"},
            identity | {"sourceSha": "c" * 40},
        ):
            with self.assertRaises(ValueError):
                MODULE.scanner_compatible_fixture(self.root, folder, invalid, before, mapping)
        with self.assertRaises(ValueError):
            MODULE.scanner_compatible_fixture(self.root, folder, identity, before, b"changed mapping")
        with self.assertRaises(ValueError):
            MODULE.scanner_compatible_fixture(self.root, folder, identity, before | {next(iter(keys)): "0" * 64}, mapping)
        original = physical.read_bytes()
        physical.write_text("PROBE\n" + reproduction.FIXTURE_PREFIX + "1.xml\n", encoding="utf-8")
        with self.assertRaises(ValueError):
            MODULE.scanner_compatible_fixture(self.root, folder, identity, before, mapping)
        physical.write_bytes(original)
        physical_map.write_bytes(b"")
        with self.assertRaises(ValueError):
            MODULE.scanner_compatible_fixture(self.root, folder, identity, before, mapping)

    def shard_trial_fixture(self):
        native = MODULE._native_verifier()
        identity = {"sourceSha": "a" * 40, "treeSha": "b" * 40,
                    "runId": "100", "attempt": "1", "workspace": str(self.root)}
        hashes = {"assemblies/" + name + "." + ext: "c" * 64
                  for name in native.ASSEMBLIES for ext in ("dll", "pdb")}
        receipt = dict(sourceSha=identity["sourceSha"], treeSha=identity["treeSha"],
                       runId="100", attempt="1", scope=MODULE.DOTNET_SHARD_SCOPE,
                       scannerCompatibleFixtureXmlCount=2, passedTests=8,
                       sequencePoints=4, sequenceVisited=3, branchPoints=4, branchVisited=2,
                       preRebuildAssemblyDigests=hashes, executedAssemblyDigests=hashes,
                       generatedSourceDigests={"Coglatas.Web": "d" * 64, "Coglatas.Tests": "e" * 64},
                       deterministicSourceMappingSha256="f" * 64,
                       physicalSourceMappingSha256="f" * 64,
                       physicalCompilerInputsSha256="f" * 64, lanes={})
        for lane in MODULE.SHARD_LANES:
            path = self.root / ("artifacts/sonar-dotnet-shard-proof/sonar-dotnet-shard-proof-" + lane + "-1")
            path.mkdir(parents=True)
            report, trx = ("native report fixture " + lane).encode(), ("TRX fixture " + lane).encode()
            (path / "verified.opencover.xml").write_bytes(report)
            (path / "backend-tests.trx").write_bytes(trx)
            receipt["lanes"][lane] = dict(tests=8 if lane == "baseline" else 2,
                                          reportSha256=native.digest(report), trxSha256=native.digest(trx))
        (self.root / "artifacts/sonar-dotnet-shard-equivalence.json").write_text(
            json.dumps(receipt), encoding="utf-8")
        return identity, receipt

    def test_trial_handoff_binds_exact_original_shard_reports_and_trx(self):
        identity, receipt = self.shard_trial_fixture()
        digest = MODULE.stage_shard_handoff(self.root, identity)
        folder = self.root / MODULE.DOTNET_SHARD_INPUTS
        self.assertEqual(MODULE.verify_shard_handoff(self.root, identity, digest), receipt)
        self.assertTrue((folder / "baseline/verified.opencover.xml").is_file())
        self.assertTrue((folder / "baseline/backend-tests.trx").is_file())
        baseline = folder / "baseline/verified.opencover.xml"
        raw = baseline.read_bytes()
        try:
            baseline.write_bytes(raw + b" changed")
            with self.assertRaises(ValueError):
                MODULE.verify_shard_handoff(self.root, identity, digest)
        finally:
            baseline.write_bytes(raw)
        for invalid in ("", "0" * 64):
            with self.assertRaises(ValueError):
                MODULE.verify_shard_handoff(self.root, identity, invalid)
        for key in ("sourceSha", "treeSha", "runId", "attempt", "workspace"):
            with self.assertRaises(ValueError):
                MODULE.verify_shard_handoff(self.root, identity | {key: "other"}, digest)
        path = folder / "files-db/verified.opencover.xml"
        original = path.read_bytes()
        for invalid in (b"", original + b"tampered"):
            path.write_bytes(invalid)
            with self.assertRaises(ValueError):
                MODULE.verify_shard_handoff(self.root, identity, digest)
        path.unlink()
        with self.assertRaises(ValueError):
            MODULE.verify_shard_handoff(self.root, identity, digest)
        other = self.root / "substitution"
        other.write_bytes(original)
        path.symlink_to(other)
        with self.assertRaises(ValueError):
            MODULE.verify_shard_handoff(self.root, identity, digest)
        path.unlink()
        path.write_bytes(original)
        extra = folder / "unexpected"
        extra.mkdir()
        with self.assertRaises(ValueError):
            MODULE.verify_shard_handoff(self.root, identity, digest)
        extra.rmdir()
        MODULE.verify_shard_handoff(self.root, identity, digest)

    def test_actual_scanner_identity_must_match_the_proof_not_only_itself(self):
        import copy

        identity, proof = self.shard_trial_fixture()
        scanner = dict(identity, scope="DIAGNOSTIC_ONLY_SCANNER_NATIVE_TESTS_REMAIN_REQUIRED",
                       byteIdentical=True, mappingIdentical=True, changedAssemblyFiles=[],
                       scannerAssemblyDigests=proof["preRebuildAssemblyDigests"].copy(),
                       producerAssemblyDigests=proof["preRebuildAssemblyDigests"].copy(),
                       generated={})
        for name, digest in proof["generatedSourceDigests"].items():
            scanner["generated"][name] = dict(
                identical=True, scannerSha256=digest, producerSha256=digest,
                scannerInputs={"scannerTargetsImported": True, "additionalFileCount": 2,
                               "xmlCount": 2, "knownSonarXmlCounts": {
                                   "sonarlint.xml": 1, "sonarprojectconfig.xml": 1},
                               "otherXmlCount": 0, "nonXmlCount": 0})
        MODULE.require_actual_scanner_identity(proof, scanner, identity)
        for key, invalid in (("byteIdentical", False), ("mappingIdentical", False),
                             ("runId", "101"), ("changedAssemblyFiles", ["a.dll"]),
                             ("scannerAssemblyDigests", {}), ("producerAssemblyDigests", {}),
                             ("generated", {})):
            with self.assertRaises(ValueError):
                MODULE.require_actual_scanner_identity(proof, scanner | {key: invalid}, identity)
        changed = copy.deepcopy(scanner)
        changed["generated"]["Coglatas.Web"]["scannerSha256"] = "0" * 64
        with self.assertRaises(ValueError):
            MODULE.require_actual_scanner_identity(proof, changed, identity)
        changed = copy.deepcopy(scanner)
        changed["generated"]["Coglatas.Tests"]["scannerInputs"]["otherXmlCount"] = 1
        with self.assertRaises(ValueError):
            MODULE.require_actual_scanner_identity(proof, changed, identity)

    def actual_scanner_fixture(self):
        """Build isolated native-format fixtures, never CI publication evidence."""
        folder, sha = self.parallel_fixture()
        native = MODULE._native_verifier()
        tree = subprocess.check_output(["git", "rev-parse", "HEAD^{tree}"],
                                       cwd=self.root, text=True).strip()
        identity = dict(sourceSha=sha, treeSha=tree, runId="100", attempt="1",
                        workspace=str(self.root))
        before = native.assemblies(self.root, folder / "pre-test-rebuild", sha, True)
        # The test-only physical rebuild changes only its own assembly pair.
        for ext in ("dll", "pdb"):
            path = self.root / ("tests/Coglatas.Tests/bin/Release/net11.0/Coglatas.Tests." + ext)
            path.write_bytes(path.read_bytes() + b" physical caller paths")
        (folder / "executed-binaries").mkdir()
        after = native.assemblies(self.root, folder / "executed-binaries", sha, True)
        self.assertNotEqual(before["assemblies/Coglatas.Tests.dll"],
                            after["assemblies/Coglatas.Tests.dll"])
        mapping = (folder / "deterministic-source-roots.original").read_bytes()
        physical = b"physical mapping fixture"
        (folder / "physical-test-source-roots.original").write_bytes(physical)

        def report_bytes(hits):
            document = ET.Element("CoverageSession")
            module = ET.SubElement(ET.SubElement(document, "Modules"), "Module")
            ET.SubElement(module, "ModuleName").text = "Fixture"
            ET.SubElement(ET.SubElement(module, "Files"), "File",
                          uid="1", fullPath="/_/src/App/Logic.cs")
            cls = ET.SubElement(ET.SubElement(module, "Classes"), "Class")
            ET.SubElement(cls, "FullName").text = "Logic"
            method = ET.SubElement(ET.SubElement(cls, "Methods"), "Method")
            ET.SubElement(method, "Name").text = "Run()"
            ET.SubElement(method, "FileRef", uid="1")
            seq = ET.SubElement(method, "SequencePoints")
            branches = ET.SubElement(method, "BranchPoints")
            for index in range(2):
                ET.SubElement(seq, "SequencePoint", vc=str(hits[index]), fileid="1",
                              sl="1", el="1", sc=str(index + 1), ec=str(index + 2),
                              ordinal=str(index), uspid=str(index + 1))
                ET.SubElement(branches, "BranchPoint", vc=str(hits[index + 2]), fileid="1",
                              sl="1", offset="0", offsetend=str(index + 2),
                              path=str(index), ordinal=str(index))
            return ET.tostring(document, encoding="utf-8")

        def trx_bytes(indices):
            root = ET.Element("TestRun", xmlns=native.TRX_NAMESPACE)
            results = ET.SubElement(root, "Results")
            definitions = ET.SubElement(root, "TestDefinitions")
            for index in indices:
                key = str(index + 1)
                definition = ET.SubElement(definitions, "UnitTest", id=key)
                ET.SubElement(definition, "TestMethod", className="Fixture" + key,
                              name="Case", codeBase=str(self.root / MODULE.TEST_ASSEMBLY))
                # Two actual result rows of the same identity exercise multiplicity.
                for _ in range(2):
                    ET.SubElement(results, "UnitTestResult", testId=key,
                                  testName="Case(1)", outcome="Passed")
            summary = ET.SubElement(root, "ResultSummary", outcome="Completed")
            count = str(len(indices) * 2)
            ET.SubElement(summary, "Counters", total=count, executed=count,
                          passed=count, failed="0")
            return ET.tostring(root, encoding="utf-8")

        report = report_bytes((1, 1, 1, 0))
        trx = trx_bytes(range(4))
        primary = folder / "993ff674-8ddf-4916-ac9a-b6f614e902a2/coverage.opencover.xml"
        primary.parent.mkdir()
        primary.write_bytes(report)
        (folder / "verified.opencover.xml").write_bytes(report)
        (folder / "backend-tests.trx").write_bytes(trx)
        receipt = MODULE.verify_report(folder / "verified.opencover.xml", self.root)
        receipt.update(sourceSha=sha, treeSha=tree,
                       scope="DOTNET_COVERAGE_IMPORT_ONLY_NOT_RELEASE_ACCEPTANCE",
                       collectorReport=primary.relative_to(self.root).as_posix(),
                       identicalVSTestCopies=0)
        (folder / "receipt.json").write_text(json.dumps(receipt), encoding="utf-8")
        (folder / "pre-test-rebuild/outputs.json").write_text(
            json.dumps(dict(sourceSha=sha, artifacts=before)), encoding="utf-8")
        (folder / "binary-provenance.json").write_text(json.dumps(dict(
            sourceSha=sha, runId="100", attempt="1", productionBinariesUnchanged=True,
            trxSha256=native.digest(trx), sourceMappingSha256=native.digest(mapping),
            executedArtifacts=after)), encoding="utf-8")
        proof = dict(sourceSha=sha, treeSha=tree, runId="100", attempt="1",
                     scope=MODULE.DOTNET_SHARD_SCOPE, scannerCompatibleFixtureXmlCount=2,
                     passedTests=8, sequencePoints=2, sequenceVisited=2,
                     branchPoints=2, branchVisited=1,
                     preRebuildAssemblyDigests=before, executedAssemblyDigests=after,
                     generatedSourceDigests={"Coglatas.Web": "d" * 64, "Coglatas.Tests": "e" * 64},
                     deterministicSourceMappingSha256=native.digest(mapping),
                     physicalSourceMappingSha256=native.digest(physical),
                     physicalCompilerInputsSha256="f" * 64, lanes={
                         "baseline": dict(tests=8, reportSha256=native.digest(report),
                                          trxSha256=native.digest(trx))})
        scanner = dict(identity, scope="DIAGNOSTIC_ONLY_SCANNER_NATIVE_TESTS_REMAIN_REQUIRED",
                       byteIdentical=True, mappingIdentical=True, changedAssemblyFiles=[],
                       scannerAssemblyDigests=before, producerAssemblyDigests=before, generated={})
        for name, digest in proof["generatedSourceDigests"].items():
            scanner["generated"][name] = dict(identical=True, scannerSha256=digest,
                producerSha256=digest, scannerInputs={"scannerTargetsImported": True,
                    "additionalFileCount": 2, "xmlCount": 2, "knownSonarXmlCounts": {
                        "sonarlint.xml": 1, "sonarprojectconfig.xml": 1},
                    "otherXmlCount": 0, "nonXmlCount": 0})
        (self.root / "artifacts/sonar-scanner-identity-result.json").write_text(
            json.dumps(scanner), encoding="utf-8")
        independent = self.root / "artifacts/sonar-dotnet-shard-proof/sonar-dotnet-shard-proof-baseline-1"
        independent.mkdir(parents=True)
        (independent / "verified.opencover.xml").write_bytes(report)
        (independent / "backend-tests.trx").write_bytes(trx)
        for i, lane in enumerate(MODULE.SHARD_LANES[1:]):
            target = self.root / ("artifacts/sonar-dotnet-shard-proof/sonar-dotnet-shard-proof-" + lane + "-1")
            target.mkdir(parents=True)
            raw, results = report_bytes((int(i % 2 == 0), int(i % 2 == 1), int(i == 0), 0)), trx_bytes([i])
            (target / "verified.opencover.xml").write_bytes(raw)
            (target / "backend-tests.trx").write_bytes(results)
            proof["lanes"][lane] = dict(tests=2, reportSha256=native.digest(raw),
                                       trxSha256=native.digest(results))
        (self.root / "artifacts/sonar-dotnet-shard-equivalence.json").write_text(
            json.dumps(proof), encoding="utf-8")
        digest = MODULE.stage_shard_handoff(self.root, identity)
        return folder, primary, identity, proof, digest

    def test_actual_scanner_admission_requires_native_baseline_and_exact_executed_copies(self):
        import os
        from unittest import mock

        folder, primary, identity, proof, digest = self.actual_scanner_fixture()
        output = self.root / "artifacts/sonar-dotnet-scanner-admission.json"
        env = {"PROOF_SOURCE_SHA": identity["sourceSha"], "GITHUB_RUN_ID": "100",
               "GITHUB_RUN_ATTEMPT": "1", "GITHUB_WORKSPACE": str(self.root),
               "EXPECTED_DOTNET_SHARD_DIGEST": digest}
        with (mock.patch.object(MODULE, "ROOT", self.root),
              mock.patch.dict(os.environ, env),
              redirect_stdout(io.StringIO())):
            MODULE.shard_trial("shard-verify")
            self.assertFalse(output.exists())
            MODULE.shard_trial("shard-admit")
            admitted = json.loads(output.read_bytes())
            self.assertEqual(admitted["scope"],
                             "NATIVE_MULTI_OPENCOVER_ADMISSION_NOT_SONAR_MEASURE_EQUIVALENCE")
            self.assertEqual(admitted["passedTests"], 8)
            self.assertEqual(admitted["sequenceVisited"], 2)
            self.assertEqual(admitted["branchVisited"], 1)
            self.assertEqual(admitted["handoffDigest"], digest)
            self.assertEqual(admitted["scannerBaselineReportSha256"],
                             MODULE._native_verifier().digest(primary.read_bytes()))
            output.unlink()

            for path, message in (
                (folder / "physical-test-source-roots.original",
                 "Actual scanner pre/post-rebuild binaries or mappings differ"),
                (self.root / MODULE.TEST_ASSEMBLY, "Actual scanner executed binary changed"),
                (primary, "Actual scanner native baseline report differs"),
            ):
                with self.subTest(path=path):
                    original = path.read_bytes()
                    try:
                        path.write_bytes(original + b" ")
                        with self.assertRaisesRegex(ValueError, message):
                            MODULE.shard_trial("shard-admit")
                        self.assertFalse(output.exists())
                    finally:
                        path.write_bytes(original)
            with mock.patch.dict(os.environ, {"EXPECTED_DOTNET_SHARD_DIGEST": "0" * 64}):
                with self.assertRaises(ValueError):
                    MODULE.shard_trial("shard-admit")
                self.assertFalse(output.exists())
            MODULE.shard_trial("shard-admit")
            self.assertTrue(output.is_file())

    def test_actual_scanner_baseline_rejects_semantic_shard_mismatches(self):
        import copy

        _, _, identity, proof, _ = self.actual_scanner_fixture()
        inputs = self.root / MODULE.DOTNET_SHARD_INPUTS
        # Call the semantic comparator directly to exercise its separate
        # checks even when the outer handoff digest would reject a mutation.
        with redirect_stdout(io.StringIO()):
            MODULE.require_actual_scanner_baseline(self.root, identity, proof)
            wrong_count = copy.deepcopy(proof)
            wrong_count["lanes"]["files-db"]["tests"] = 1
            with self.assertRaisesRegex(ValueError, "Native shard TRX counter differs"):
                MODULE.require_actual_scanner_baseline(self.root, identity, wrong_count)
            with self.assertRaisesRegex(ValueError, "Actual scanner baseline comparison counters differ"):
                MODULE.require_actual_scanner_baseline(
                    self.root, identity, proof | {"sequenceVisited": 1})
            trx = inputs / "files-db/backend-tests.trx"
            original = trx.read_bytes()
            self.assertIn(b"Fixture1", original)
            try:
                trx.write_bytes(original.replace(b"Fixture1", b"Fixture9"))
                with self.assertRaisesRegex(ValueError, "Shard test identities or multiplicities differ"):
                    MODULE.require_actual_scanner_baseline(self.root, identity, proof)
            finally:
                trx.write_bytes(original)
            report = inputs / "files-db/verified.opencover.xml"
            original = report.read_bytes()
            self.assertIn(b'BranchPoint vc="1"', original)
            try:
                report.write_bytes(original.replace(b'BranchPoint vc="1"', b'BranchPoint vc="0"'))
                with self.assertRaisesRegex(ValueError, "Native source coverage differs"):
                    MODULE.require_actual_scanner_baseline(self.root, identity, proof)
            finally:
                report.write_bytes(original)
            MODULE.require_actual_scanner_baseline(self.root, identity, proof)

    def test_rebuilt_admission_requires_independent_full_baseline_without_scanner_replay(self):
        import os
        import shutil
        from unittest import mock

        folder, primary, identity, proof, digest = self.actual_scanner_fixture()
        # The scanner has built both assembly sets, but did not execute tests.
        # Only the independent native baseline and shard archive supplies TRX and OpenCover.
        shutil.rmtree(primary.parent)
        shutil.rmtree(folder / "executed-binaries")
        for name in ("verified.opencover.xml", "backend-tests.trx", "binary-provenance.json",
                     "receipt.json"):
            (folder / name).unlink()
        output = self.root / "artifacts/sonar-dotnet-scanner-admission.json"
        env = {"PROOF_SOURCE_SHA": identity["sourceSha"], "GITHUB_RUN_ID": "100",
               "GITHUB_RUN_ATTEMPT": "1", "GITHUB_WORKSPACE": str(self.root),
               "EXPECTED_DOTNET_SHARD_DIGEST": digest}
        with (mock.patch.object(MODULE, "ROOT", self.root),
              mock.patch.dict(os.environ, env),
              redirect_stdout(io.StringIO())):
            MODULE.shard_trial("shard-admit-rebuilt")
            admitted = json.loads(output.read_bytes())
            self.assertEqual(admitted["scope"],
                             "NATIVE_MULTI_OPENCOVER_REBUILT_IDENTITY_NOT_SCANNER_TEST_EXECUTION")
            self.assertFalse(admitted["scannerBaselineExecuted"])
            self.assertTrue(admitted["independentBaselineCompared"])
            self.assertEqual(admitted["passedTests"], 8)
            self.assertEqual(admitted["sequenceVisited"], 2)
            self.assertEqual(admitted["branchVisited"], 1)
            self.assertEqual(admitted["scannerRebuiltAssemblyDigests"], proof["executedAssemblyDigests"])
            self.assertEqual(admitted["independentBaselineReportSha256"],
                             proof["lanes"]["baseline"]["reportSha256"])
            output.unlink()
            inputs = self.root / MODULE.DOTNET_SHARD_INPUTS
            for path, message in (
                (folder / "physical-test-source-roots.original",
                 "Actual scanner original binaries or source mappings differ"),
                (folder / "deterministic-source-roots.original",
                 "Actual scanner original binaries or source mappings differ"),
                (inputs / "baseline/backend-tests.trx",
                 "Native shard input differs from comparison receipt"),
                (inputs / "baseline/verified.opencover.xml",
                 "Native shard input differs from comparison receipt"),
            ):
                with self.subTest(path=path):
                    original = path.read_bytes()
                    try:
                        path.write_bytes(original + b" ")
                        with self.assertRaisesRegex(ValueError, message):
                            MODULE.shard_trial("shard-admit-rebuilt")
                        self.assertFalse(output.exists())
                    finally:
                        path.write_bytes(original)
            path = self.root / MODULE.TEST_ASSEMBLY
            original = path.read_bytes()
            try:
                path.write_bytes(original + b" ")
                with self.assertRaisesRegex(ValueError, "Actual scanner rebuilt binaries differ"):
                    MODULE.shard_trial("shard-admit-rebuilt")
                self.assertFalse(output.exists())
            finally:
                path.write_bytes(original)
            path = self.root / "tests/Coglatas.Tests/bin/Release/net11.0/Coglatas.Web.dll"
            original = path.read_bytes()
            try:
                path.write_bytes(original + b" ")
                with self.assertRaisesRegex(ValueError, "Actual scanner rebuilt project and test copies differ"):
                    MODULE.shard_trial("shard-admit-rebuilt")
                self.assertFalse(output.exists())
            finally:
                path.write_bytes(original)
            # The semantic comparator also independently rejects a changed hit
            # union even when called without the outer transport digest.
            shard = inputs / "files-db/verified.opencover.xml"
            original = shard.read_bytes()
            try:
                shard.write_bytes(original.replace(b'BranchPoint vc="1"', b'BranchPoint vc="0"'))
                with self.assertRaisesRegex(ValueError, "Native source coverage differs"):
                    MODULE.require_actual_scanner_rebuild(self.root, identity, proof)
                self.assertFalse(output.exists())
            finally:
                shard.write_bytes(original)
            MODULE.shard_trial("shard-admit-rebuilt")
            self.assertTrue(output.is_file())

    def test_shard_commands_preserve_native_collector_and_unfiltered_baseline(self):
        baseline = MODULE.shard_command("baseline")
        self.assertNotIn("--filter", baseline)
        self.assertIn("XPlat Code Coverage;Format=opencover", baseline)
        self.assertIn("trx;LogFileName=backend-tests.trx", baseline)
        for lane in MODULE.SHARD_LANES[1:]:
            command = MODULE.shard_command(lane)
            self.assertEqual(command[:-2], baseline)
            self.assertEqual(command[-2:], ["--filter", MODULE.shard_filter(lane)])
        self.assertIn("FullyQualifiedName!~Coglatas.Tests.PostgreSql.",
                      MODULE.shard_filter("remaining"))
        with self.assertRaises(ValueError):
            MODULE.shard_command("unknown")

    def test_native_shard_union_rejects_missing_duplicate_extra_and_changed_coverage(self):
        from collections import Counter

        tests = Counter({("Class" + str(i), "Method", "Test" + str(i)): 2
                         for i in range(4)})
        seq = ("SequencePoint", "Module", "Class", "Method", "src/App/Logic.cs", 1)
        branch = ("BranchPoint", "Module", "Class", "Method", "src/App/Logic.cs", 1)
        baseline = {seq: True, branch: True}
        shards = {lane: (Counter({key: 2}), {seq: i == 0, branch: i == 1})
                  for i, (lane, key) in enumerate(zip(MODULE.SHARD_LANES[1:], tests))}
        result = MODULE.require_shard_equivalence(tests, baseline, shards)
        self.assertEqual(result["passedTests"], 8)
        self.assertEqual(result["branchVisited"], 1)
        self.assertEqual(result["sequenceVisited"], 1)
        lane = MODULE.SHARD_LANES[1]
        key = next(iter(tests))
        second = MODULE.SHARD_LANES[2]
        for changed in (
            {name: value for name, value in shards.items() if name != lane},
            shards | {lane: (Counter({key: 1}), shards[lane][1])},
            shards | {lane: (shards[second][0], shards[lane][1])},
            shards | {lane: (Counter({("Unexpected", "Method", "Test"): 2}), shards[lane][1])},
            shards | {lane: (shards[lane][0], {seq: False, branch: False})},
            shards | {lane: (shards[lane][0], {seq: True, branch: False, ("Extra",): False})},
        ):
            with self.assertRaises(ValueError):
                MODULE.require_shard_equivalence(tests, baseline, changed)

    def test_native_point_identity_includes_branch_and_sequence_coordinates(self):
        raw = b"""<CoverageSession><Modules><Module><ModuleName>App</ModuleName>
<Files><File uid="1" fullPath="/_/src/App/Logic.cs"/></Files>
<Classes><Class><FullName>Logic</FullName><Methods><Method><Name>Run()</Name>
<FileRef uid="1"/><SequencePoints><SequencePoint vc="1" uspid="1" ordinal="0" sl="1" sc="1" el="1" ec="3" bec="2" bev="1" fileid="1"/></SequencePoints>
<BranchPoints><BranchPoint vc="0" uspid="1" sl="1" offset="0" offsetend="2" path="0" ordinal="0" fileid="1"/>
<BranchPoint vc="1" uspid="1" sl="1" offset="0" offsetend="4" path="1" ordinal="1" fileid="1"/></BranchPoints>
</Method></Methods></Class></Classes></Module></Modules></CoverageSession>"""
        tracked = {"src/App/Logic.cs"}
        points = MODULE.native_source_points(raw, self.root, tracked)
        self.assertEqual(len(points), 3)
        self.assertEqual(sum(points.values()), 2)
        # Real pinned Coverlet reports contain no sequence-point offset.
        self.assertIn(b'ordinal="0" sl="1"', raw)
        self.assertNotIn(b'offset=', raw.split(b'</SequencePoints>')[0])
        for invalid in (raw.replace(b' uspid="1"', b'', 1),
                        raw.replace(b' offsetend="2"', b'', 1),
                        raw.replace(b'</SequencePoints>', raw.split(b'<SequencePoints>')[1]
                                    .split(b'</SequencePoints>')[0] + b'</SequencePoints>')):
            with self.assertRaises(ValueError):
                MODULE.native_source_points(invalid, self.root, tracked)
        changed = MODULE.native_source_points(raw.replace(b'path="1"', b'path="2"'),
                                               self.root, tracked)
        self.assertNotEqual(points, changed)
        with self.assertRaises(ValueError):
            MODULE.native_source_points(raw.replace(b'fileid="1"', b'fileid="9"'),
                                        self.root, tracked)
        with self.assertRaises(ValueError):
            MODULE.native_source_points(raw, self.root, set())

    def test_shard_trx_identity_preserves_theory_row_multiplicity(self):
        path = str(self.root / MODULE.TEST_ASSEMBLY)
        namespace = MODULE._native_verifier().TRX_NAMESPACE
        raw = f"""<TestRun xmlns="{namespace}">
<Results><UnitTestResult testId="1" testName="Case(1)" outcome="Passed"/>
<UnitTestResult testId="1" testName="Case(1)" outcome="Passed"/></Results>
<TestDefinitions><UnitTest id="1"><TestMethod className="Fixture" name="Case" codeBase="{path}"/></UnitTest></TestDefinitions>
<ResultSummary outcome="Completed"><Counters total="2" executed="2" passed="2" failed="0"/></ResultSummary></TestRun>""".encode()
        self.assertEqual(MODULE.trx_identities(raw, self.root)[("Fixture", "Case", "Case(1)")], 2)
        for invalid in (raw.replace(b'passed="2"', b'passed="1"'),
                        raw.replace(b'outcome="Passed"', b'outcome="Failed"'),
                        raw.replace(b'codeBase="', b'codeBase="/wrong'),
                        raw.replace(b'testId="1"', b'testId="2"'),
                        # The TRX namespace is a format identifier, not a network endpoint.
                        # Changing the standard namespace to HTTPS must not parse as TRX.
                        raw.replace(b'xmlns="http:', b'xmlns="https:', 1),
                        raw.replace(b"<TestRun ", b"<UnexpectedRun ", 1).replace(
                            b"</TestRun>", b"</UnexpectedRun>", 1)):
            with self.assertRaises(ValueError):
                MODULE.trx_identities(invalid, self.root)


    def test_full_native_shard_comparator_preserves_and_rejects_original_evidence(self):
        """Exercise the real five-lane comparator with isolated native-format fixtures."""
        import os
        import shutil
        from unittest import mock

        folder, _, identity, prior, _ = self.actual_scanner_fixture()
        native = MODULE._native_verifier()
        spec = importlib.util.spec_from_file_location(
            "scanner_trial_fixture", SCRIPT.with_name("verify-sonar-scanner-identity-trial.py"))
        trial = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(trial)
        reproduction = trial.reproduction()
        before = json.loads((folder / "pre-test-rebuild/outputs.json").read_bytes())["artifacts"]
        mapping = (folder / "deterministic-source-roots.original").read_bytes()
        archive = folder / "compiler-identity"
        archive.mkdir()
        shutil.copytree(folder / "pre-test-rebuild/assemblies", archive / "assemblies")
        (archive / "mapping.original").write_bytes(mapping)
        inventory = ("PROBE\n" + reproduction.FIXTURE_PREFIX + "1.xml\n" +
                     reproduction.FIXTURE_PREFIX + "2.xml\n")
        for name in reproduction.PROJECTS:
            target = archive / name
            target.mkdir()
            (target / reproduction.GENERATOR).write_bytes(("fixture generated " + name).encode())
            (target / "inputs.txt").write_text(inventory, encoding="utf-8")
        (archive / "receipt.json").write_text(json.dumps(dict(
            identity, xmlCount=2, hashes=reproduction.manifest(archive), assemblies=before)),
            encoding="utf-8")
        (folder / "physical-compiler-inputs.txt").write_text(inventory, encoding="utf-8")
        parent = self.root / "artifacts/sonar-dotnet-shard-proof"
        lanes = {}
        for lane in MODULE.SHARD_LANES:
            target = parent / ("sonar-dotnet-shard-proof-" + lane + "-1")
            lanes[lane] = target
            for name in ("pre-test-rebuild", "executed-binaries", "compiler-identity"):
                shutil.copytree(folder / name, target / name)
            for name in ("deterministic-source-roots.original", "physical-test-source-roots.original",
                         "physical-compiler-inputs.txt"):
                shutil.copyfile(folder / name, target / name)
            raw = (target / "verified.opencover.xml").read_bytes()
            primary = target / "993ff674-8ddf-4916-ac9a-b6f614e902a2/coverage.opencover.xml"
            primary.parent.mkdir()
            primary.write_bytes(raw)
            receipt = MODULE.verify_report(primary, self.root)
            receipt.update(sourceSha=identity["sourceSha"], treeSha=identity["treeSha"],
                           scope="DOTNET_COVERAGE_IMPORT_ONLY_NOT_RELEASE_ACCEPTANCE",
                           collectorReport="artifacts/sonar-dotnet/" + primary.relative_to(target).as_posix(),
                           identicalVSTestCopies=0)
            (target / "receipt.json").write_text(json.dumps(receipt), encoding="utf-8")
            executed = json.loads((folder / "binary-provenance.json").read_bytes())
            executed["trxSha256"] = native.digest((target / "backend-tests.trx").read_bytes())
            (target / "binary-provenance.json").write_text(json.dumps(executed), encoding="utf-8")
            fixture = MODULE.scanner_compatible_fixture(self.root, target, identity, before, mapping)
            (target / "shard-lane.json").write_text(json.dumps(dict(
                identity, lane=lane, filter=MODULE.shard_filter(lane), testSeconds=1.25,
                compilerFixture=fixture)), encoding="utf-8")
        output = self.root / "artifacts/sonar-dotnet-shard-equivalence.json"
        output.unlink()
        env = {"PROOF_SOURCE_SHA": identity["sourceSha"], "GITHUB_RUN_ID": identity["runId"],
               "GITHUB_RUN_ATTEMPT": identity["attempt"], "GITHUB_WORKSPACE": str(self.root)}
        original_reports = {lane: (target / "verified.opencover.xml").read_bytes()
                            for lane, target in lanes.items()}
        with (mock.patch.object(MODULE, "ROOT", self.root),
              mock.patch.dict(os.environ, env), redirect_stdout(io.StringIO())):
            MODULE.compare_shard_proof()
            result = json.loads(output.read_bytes())
            for key in MODULE.DOTNET_METRICS:
                self.assertEqual(result[key], prior[key], key)
            self.assertEqual(result["sourceSha"], identity["sourceSha"])
            self.assertEqual(result["treeSha"], identity["treeSha"])
            self.assertEqual(set(result["lanes"]), set(MODULE.SHARD_LANES))
            self.assertEqual(result["scope"], MODULE.DOTNET_SHARD_SCOPE)
            self.assertEqual({lane: (target / "verified.opencover.xml").read_bytes()
                              for lane, target in lanes.items()}, original_reports)
            output.unlink()

            def rejected(path, replacement, message):
                original = path.read_bytes()
                try:
                    path.write_bytes(replacement)
                    with self.assertRaisesRegex(ValueError, message):
                        MODULE.compare_shard_proof()
                    self.assertFalse(output.exists())
                finally:
                    path.write_bytes(original)

            unexpected = parent / "stale-attempt"
            unexpected.mkdir()
            try:
                with self.assertRaisesRegex(ValueError, "Missing, unexpected or stale proof artifacts"):
                    MODULE.compare_shard_proof()
                self.assertFalse(output.exists())
            finally:
                unexpected.rmdir()

            target = lanes["files-db"]
            lane_path = target / "shard-lane.json"
            lane_record = json.loads(lane_path.read_bytes())
            for key, value, message in (
                ("runId", "101", "Proof lane execution identity mismatch"),
                ("testSeconds", 0, "Invalid proof duration"),
                ("compilerFixture", {}, "Compiler fixture differs from native execution receipt"),
            ):
                with self.subTest(key=key):
                    rejected(lane_path, json.dumps(lane_record | {key: value}).encode(), message)
            primary = target / "993ff674-8ddf-4916-ac9a-b6f614e902a2/coverage.opencover.xml"
            rejected(primary, primary.read_bytes() + b"\n",
                     "Native collector bytes differ from published proof bytes")
            receipt_path = target / "receipt.json"
            receipt_raw = receipt_path.read_bytes()
            rejected(receipt_path, json.dumps(json.loads(receipt_raw) |
                     {"collectorReport": "wrong collector"}).encode(), "Native collector identity differs")
            binary = target / "pre-test-rebuild/assemblies/Coglatas.Web.dll"
            rejected(binary, binary.read_bytes() + b"changed",
                     "Retained native binaries differ from receipts")

            # Rebind a different physical source mapping within a single lane;
            # its own valid receipt must not defeat cross-lane identity.
            physical = target / "physical-test-source-roots.original"
            physical_raw = physical.read_bytes()
            lane_raw = lane_path.read_bytes()
            try:
                physical.write_bytes(physical_raw + b" different physical source roots")
                changed_fixture = MODULE.scanner_compatible_fixture(
                    self.root, target, identity, before, mapping)
                lane_path.write_text(json.dumps(lane_record | {"compilerFixture": changed_fixture}),
                                     encoding="utf-8")
                with self.assertRaisesRegex(ValueError, "Shard and baseline binaries or mapping differ"):
                    MODULE.compare_shard_proof()
                self.assertFalse(output.exists())
            finally:
                physical.write_bytes(physical_raw)
                lane_path.write_bytes(lane_raw)

            # Change only a real native-format branch hit and rebind the
            # isolated fixture's receipt. The semantic comparison must reject it.
            published = target / "verified.opencover.xml"
            raw = published.read_bytes()
            changed = raw.replace(b'BranchPoint vc="1"', b'BranchPoint vc="0"', 1)
            self.assertNotEqual(changed, raw)
            try:
                published.write_bytes(changed)
                primary.write_bytes(changed)
                receipt_path.write_text(json.dumps(json.loads(receipt_raw) |
                                       MODULE.verify_report(primary, self.root)), encoding="utf-8")
                with self.assertRaisesRegex(ValueError, "Native source coverage differs"):
                    MODULE.compare_shard_proof()
                self.assertFalse(output.exists())
            finally:
                published.write_bytes(raw)
                primary.write_bytes(raw)
                receipt_path.write_bytes(receipt_raw)
            MODULE.compare_shard_proof()
            self.assertEqual(json.loads(output.read_bytes()), result)

            # The actual comparator, not the earlier synthetic minimal receipt,
            # now provides the exact baseline compiler digest.
            shutil.rmtree(self.root / MODULE.DOTNET_SHARD_INPUTS)
            digest = MODULE.stage_shard_handoff(self.root, identity)
            compiler_output = self.root / "compiler-output"
            os.environ["EXPECTED_DOTNET_SHARD_DIGEST"] = digest
            os.environ["GITHUB_OUTPUT"] = str(compiler_output)
            baseline_archive = lanes["baseline"] / "compiler-identity"
            original_packet = reproduction.manifest(baseline_archive)
            expected = result["lanes"]["baseline"]["compilerFixture"]["compilerReceiptSha256"]
            self.assertEqual(native.digest((baseline_archive / "receipt.json").read_bytes()), expected)
            destination = self.root / "artifacts/sonar-openapi-reproduction"
            malformed = json.loads(json.dumps(result))
            del malformed["lanes"]["baseline"]["compilerFixture"]
            with self.assertRaisesRegex(ValueError, "Missing qualified baseline compiler fixture"):
                MODULE.stage_compiler_handoff(self.root, identity, malformed)
            self.assertFalse(destination.exists())
            malformed["lanes"]["baseline"]["compilerFixture"] = {"compilerReceiptSha256": "0" * 64}
            with self.assertRaisesRegex(ValueError, "Compiler receipt differs from qualified baseline"):
                MODULE.stage_compiler_handoff(self.root, identity, malformed)
            self.assertFalse(destination.exists())
            MODULE.shard_trial("shard-stage-compiler")
            self.assertEqual(compiler_output.read_text(), "digest=" + expected + "\n")
            self.assertEqual(reproduction.manifest(destination), original_packet)
            self.assertEqual((destination / "receipt.json").read_bytes(),
                             (baseline_archive / "receipt.json").read_bytes())
            os.environ["EXPECTED_RECEIPT_DIGEST"] = expected
            MODULE.shard_trial("shard-verify-compiler")
            os.environ["EXPECTED_RECEIPT_DIGEST"] = "0" * 64
            with self.assertRaisesRegex(ValueError, "Compiler handoff output digest differs"):
                MODULE.shard_trial("shard-verify-compiler")
            os.environ["EXPECTED_RECEIPT_DIGEST"] = expected
            extra = destination / "extra"
            extra.mkdir()
            try:
                with self.assertRaisesRegex(ValueError, "Unexpected compiler handoff inventory"):
                    MODULE.shard_trial("shard-verify-compiler")
            finally:
                extra.rmdir()
            mapping_file = destination / "mapping.original"
            original_mapping = mapping_file.read_bytes()
            try:
                mapping_file.write_bytes(original_mapping + b"changed")
                with self.assertRaisesRegex(ValueError, "Diagnostic producer evidence differs"):
                    MODULE.shard_trial("shard-verify-compiler")
            finally:
                mapping_file.write_bytes(original_mapping)
            MODULE.shard_trial("shard-verify-compiler")
            self.assertEqual(reproduction.manifest(baseline_archive), original_packet)
            self.assertEqual(reproduction.manifest(destination), original_packet)


if __name__ == "__main__":
    unittest.main()
