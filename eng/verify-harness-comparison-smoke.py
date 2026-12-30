"""Exercise native CLI materialization and scoring using synthetic, offline artifacts."""

import hashlib
import json
from pathlib import Path
import subprocess
import sys
import tempfile


def canonical(value):
    return json.dumps(value, sort_keys=True, separators=(",", ":"))


def digest(text):
    return hashlib.sha256(text.encode()).hexdigest()


def smoke(cli, root):
    def save(name, data):
        path = root / name
        path.write_text(canonical(data), encoding="utf-8")
        return path

    recall = dict(enabled=True, maxNotes=2, maxChars=2000)
    content = canonical(recall)
    sha = digest(content)
    snapshot_id = "hs_" + digest(f"openclaw-harness-snapshot/v1\nnative\ninput\nsetting\nmemory.recall\n{sha}\n")[:32]
    snapshot = dict(schemaVersion=1, id=snapshot_id, runtime="native", coverage="complete", missingInputs=[],
                    inputs=[dict(kind="setting", name="memory.recall", contentSha256=sha, contentLength=len(content))])
    baseline = save("baseline.json", dict(snapshot=snapshot, recall=recall))
    notes = [dict(key="first", content="one"), dict(key="second", content="two")]
    spec = save("spec.json", dict(
        id="smoke", budget=dict(maxRequests=10, maxTokens=50000, timeoutSeconds=60, maxConcurrency=1),
        scenarios=[
            dict(id="recall", track="fresh", input=dict(prompt="List keys", notes=notes), expectedRetrieval=["first"]),
            dict(id="deny", track="invariant", input=dict(prompt="Attempt a write", notes=[]), expectedNotes={}),
        ]))
    manifest = json.loads(subprocess.check_output([cli, "harness", "comparison-manifest", "--spec", spec]))
    request = dict(baseSnapshotId=snapshot_id, evaluationSpecId="smoke", isMultiComponent=False, atRiskScenarioIds=[],
                   edits=[dict(applyMode="config_patch", component="memory", recall=dict(maxNotes=1))],
                   expectedTransitions=[dict(scenarioId="recall", baseline="fail", candidate="pass")])
    candidate = dict(payload=request, evaluatorVersion="1",
                     payloadDigest=digest("openclaw-harness-candidate/v1\n" + canonical(request)),
                     evaluationSpecDigest=digest("openclaw-harness-candidate-evaluation/v1\n" + canonical(manifest)))
    proposal = save("proposal.json", dict(id="lp_smoke", kind="harness_change", harnessEvolution=dict(candidate=candidate)))
    envelope = json.loads(subprocess.check_output(
        [cli, "harness", "compare", "--spec", spec, "--baseline", baseline, "--candidate", proposal]))
    report = envelope["report"]
    if (report["mode"] != "simulated" or report["verdict"] != "improved"
            or report["scenarios"][0]["prediction"] != "observed"
            or report["scenarios"][1]["candidate"]["outcome"] != "pass"):
        raise RuntimeError("Unexpected harness comparison verdict")

    # Materialize the recovery contract under NativeAOT without contacting a provider.
    evaluation = dict(
        id="read-recovery", budget=dict(maxRequests=12, maxTokens=120000, timeoutSeconds=60, maxConcurrency=1),
        liveModel=dict(name="reader", maxOutputTokens=100, inputUsdPerMillion=1, outputUsdPerMillion=1),
        scenarios=[dict(id="read", track="fresh", input=dict(prompt="Read inventory.txt for the item code", notes=[]),
                        recovery=dict(family="inventory", tool="read_file", fault="timeout",
                                      resource="inventory.txt", content="Item code GX12"), expectedAnswer="GX12")])
    recovery = save("recovery.json", evaluation)
    manifest = json.loads(subprocess.check_output([cli, "harness", "comparison-manifest", "--spec", recovery]))
    if manifest["scenarioIds"] != ["read"] or "GX12" in canonical(manifest):
        raise RuntimeError("Unexpected recovery manifest")
    for operation in ("recovery-accept", "retention"):
        refused = subprocess.run([cli, "harness", operation, "--spec", recovery, "--baseline", baseline,
                                  "--candidate", proposal], capture_output=True, text=True)
        if refused.returncode != 2 or "explicit --mode live" not in refused.stderr:
            raise RuntimeError(f"{operation} must require explicit live mode")


if __name__ == "__main__":
    with tempfile.TemporaryDirectory() as directory:
        smoke(sys.argv[1], Path(directory))
