"""Run one compiled product mutation at a time in a detached disposable worktree."""
import argparse
import hashlib
import json
from pathlib import Path
import shutil
import subprocess
import xml.etree.ElementTree as ET


MATCHER = "src/Flow.Model/AnnotationMatcher.cs"
EVIDENCE = "src/Flow.Model/AnnotationEvidence.cs"
TESTS = "tests/Flow.Tests/Flow.Tests.csproj"
SUITE = "FullyQualifiedName~Flow.Tests.AnnotationMatcherTests"
MUTANTS = [
    ("raw-id", MATCHER, "if (!current.Index.Unique(target))", """
            if (current.Index.ById.ContainsKey(id))
                return new(id, kind, AnnotationDisposition.Applied, id);
            if (!current.Index.Unique(target))""",
     "ReusedDisplayIds_SuppressedTransfer_AndSelection_AreIndependent"),
    ("offset-only", MATCHER, "if (!current.Index.ByAnchor.TryGetValue(anchor, out var target))", """
            var target = current.Index.ById.Values.FirstOrDefault(n => n.Anchor?.Offset == anchor.Offset);
            if (target is null)""", "RoleRangeResolutionAndFullSlice_DisambiguateWithoutDisplayLabels"),
    ("first-duplicate", EVIDENCE, "sites[(anchor.Offset, anchor.Length, anchor.Kind)] == 1",
     "sites[(anchor.Offset, anchor.Length, anchor.Kind)] >= 1", "RoleRangeResolutionAndFullSlice_DisambiguateWithoutDisplayLabels"),
    ("skip-input-and-context", MATCHER, "if (saved.Scope != current.Scope)",
     "if (false)", "SameSourceAndUniqueNodes_DoNotImplySameOwnerInputOrContext"),
    ("promote-partial-condition", MATCHER, "if (!current.Index.ByAnchor.TryGetValue(anchor, out var target))", """
            if (anchor.Kind == NodeKind.Condition && current.Index.ById.Values.FirstOrDefault(v =>
                v.Anchor is { Kind: NodeKind.Condition } a && a.Offset <= anchor.Offset &&
                (long)a.Offset + a.Length >= (long)anchor.Offset + anchor.Length) is { } merged)
                return new(id, kind, AnnotationDisposition.Applied, merged.Id);
            if (!current.Index.ByAnchor.TryGetValue(anchor, out var target))""", "MergedOrSplitConditionsHoldPartialReview"),
    ("promote-derived", MATCHER, "return new(roots, selected, viewport, decisions.ToArray());", """
        roots.Marked.UnionWith(roots.VisibleMarks(current.Graph));
        roots.GrayRoots.UnionWith(roots.GrayNodes(current.Graph));
        return new(roots, selected, viewport, decisions.ToArray());""", "SuppressExpansionOfDominatorsOrGrayRegion_KeepOnlyExplicitRoots"),
    ("skip-derived-check", MATCHER, "if (!Covered(source, target, kind, oldGraph, previous, current, token))",
     "if (false)", "SuppressExpansionOfDominatorsOrGrayRegion_KeepOnlyExplicitRoots"),
    ("skip-control-check", MATCHER, "if (!controlCompatible.Value)",
     "if (false)", "PolarityEntryAndReachabilityAreCheckedEvenWhenRootAndMarkedSetsSurvive"),
    ("stale-viewport", MATCHER, "var viewport = sameLayout &&", "var viewport =",
     "ReusedDisplayIds_SuppressedTransfer_AndSelection_AreIndependent"),
]


def write_summary(tree, results):
    witness = json.loads((results / "inputs.json").read_text(encoding="utf-8"))
    runs = json.loads((results / "runs.json").read_text(encoding="utf-8"))
    for row in runs:
        name = row["run"]
        row["logSha256"] = {
            ending: hashlib.sha256((results / (name + ending)).read_bytes()).hexdigest()
            for ending in [".build.log", ".test.log", ".trx"]
        }
    result = {**witness, "sdk": subprocess.check_output(["dotnet", "--version"], cwd=tree, text=True).strip(),
              "configuration": "Release", "runs": runs}
    (results / "matcher-results.json").write_text(json.dumps(result, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")


def run(args):
    tree = args.worktree.resolve()
    results = args.results.resolve()
    source = Path(__file__).resolve().parents[4]
    if source == tree or subprocess.run(["git", "-C", tree, "symbolic-ref", "-q", "HEAD"]).returncode != 1:
        raise SystemExit("Use a separate detached worktree for the negative controls.")
    inputs = [MATCHER, EVIDENCE, "src/Flow.Model/Diagram.cs", "tests/Flow.Tests/AnnotationMatcherTests.cs"]
    # Git can check out C# source with CRLF while the editing worktree contains LF.
    # Compare source text accounting for this one checkout conversion and record both byte hashes below.
    for name in inputs:
        if (tree / name).read_bytes().replace(b"\r\n", b"\n") != (source / name).read_bytes().replace(b"\r\n", b"\n"):
            raise SystemExit(f"Candidate and control source differ: {name}")
    results.mkdir(parents=True, exist_ok=False)
    witness = {"candidateHead": subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=source, text=True).strip(),
               "controlHead": subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=tree, text=True).strip(),
               "sourceSha256": {name: hashlib.sha256((tree / name).read_bytes()).hexdigest() for name in inputs},
               "candidateSourceSha256": {name: hashlib.sha256((source / name).read_bytes()).hexdigest() for name in inputs}}
    (results / "inputs.json").write_text(json.dumps(witness, indent=2), encoding="utf-8")
    report = []

    def command(argv, log):
        with (results / log).open("wb") as output:
            return subprocess.run(argv, cwd=tree, stdout=output, stderr=subprocess.STDOUT).returncode

    def check(name, method=None, failure=False):
        # The mutations change only method bodies. Build the unmodified test program once and replace
        # its Flow.Model dependency with the DLL actually produced by each subsequent Release build.
        project = TESTS if name == "baseline" else "src/Flow.Model/Flow.Model.csproj"
        if command(["dotnet", "build", project, "-c", "Release"], name + ".build.log") != 0:
            raise RuntimeError(name + " did not build")
        product = tree / "src/Flow.Model/bin/Release/net9.0/Flow.Model.dll"
        test_dir = tree / "tests/Flow.Tests/bin/Release/net9.0"
        shutil.copyfile(product, test_dir / "Flow.Model.dll")
        filter_ = SUITE if method is None else f"FullyQualifiedName=Flow.Tests.AnnotationMatcherTests.{method}"
        code = command(["dotnet", "vstest", str(test_dir / "Flow.Tests.dll"), "--TestCaseFilter:" + filter_,
                        "--ResultsDirectory:" + str(results), f"--Logger:trx;LogFileName={name}.trx"], name + ".test.log")
        assertions = ET.parse(results / (name + ".trx")).findall(".//{*}UnitTestResult")
        if not assertions or any(a.get("outcome") != ("Failed" if failure else "Passed") for a in assertions):
            raise RuntimeError(f"Unexpected assertion results in {name}.trx")
        if failure and (len(assertions) != 1 or assertions[0].get("testName") != method):
            raise RuntimeError(name + " must fail the named assertion")
        if bool(code) != failure:
            raise RuntimeError(name + " returned an unexpected exit code")
        error = assertions[0].findtext(".//{*}Message", "") if failure else ""
        report.append(dict(run=name, tests=len(assertions), expectedFailure=failure, message=error,
                           modelSha256=hashlib.sha256(product.read_bytes()).hexdigest()))
        (results / "runs.json").write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")
        print(name, "failed as expected" if failure else "passed", flush=True)

    check("baseline")
    for name, filename, pattern, replacement, method in MUTANTS:
        product = tree / filename
        original = product.read_bytes()
        source_text = original.decode("utf-8-sig")
        if source_text.count(pattern) != 1:
            raise RuntimeError("Mutation location must be unique: " + name)
        try:
            product.write_bytes(source_text.replace(pattern, replacement).encode("utf-8"))
            check(name, method, failure=True)
        finally:
            product.write_bytes(original)
        check(name + "-restored", method)
    write_summary(tree, results)
    print("Model SHA-256", hashlib.sha256((tree / MATCHER).read_bytes()).hexdigest())


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--worktree", type=Path, required=True)
    parser.add_argument("--results", type=Path, required=True)
    run(parser.parse_args())
