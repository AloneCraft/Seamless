"""Export a completed join index reservation calibration for the management reader."""
import argparse
import hashlib
import json
import statistics
from pathlib import Path

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("run", type=Path, help="Directory with sha256.json and measure-attempt")
run = parser.parse_args().run.resolve()


def read(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))

def source(path):
    return {"path": path.relative_to(run).as_posix(), "sha256": hashlib.sha256(path.read_bytes()).hexdigest()}

receipt = read(run / "measure-attempt/receipt.json")
if receipt["Outcome"] != "Passed" or receipt["Task"]["exitCode"] != 0:
    raise ValueError("An unsuccessful run cannot supply a resident result")
log = run / "measure-attempt/stdout.log"
rows = [json.loads(line) for line in log.read_text(encoding="utf-8-sig").splitlines() if line.strip()]
settings, = [r for r in rows if r["Kind"] == "settings"]
cases = []
for score in (r for r in rows if r["Kind"] == "score"):
    case = [r for r in rows if r.get("Shape") == score["Shape"]]
    rejection, = [r for r in case if r["Kind"] == "full-memory-reservation-rejected"]
    first, = [r["Result"] for r in case if r["Kind"] == "compact-first-measured"]
    steady = [r for r in case if r["Kind"] == "compact-steady"]
    if not steady or min(r["Batch"] for r in steady) < 1:
        raise ValueError("Missing repeated measurements")
    if sorted(r["Trial"] for r in steady) != list(range(settings["Trials"])):
        raise ValueError("Incomplete steady sample series")
    for r in steady:
        result = r["Result"]
        if result["Rows"] != first["Rows"] * r["Batch"] or result["SpillBytes"] != 0 or result["PeakBudgetBytes"] > settings["BudgetBytes"]:
            raise ValueError("Execution result disagrees with the verified resident query")
    measurements = {}
    for field in ["WallMs", "CpuMs", "BuildMs", "AllocatedBytes", "PeakBudgetBytes", "SpillBytes"]:
        values = [r["Result"][field] for r in steady]
        measurements[field] = {"median": statistics.median(values), "min": min(values), "max": max(values)}
    cases.append({"shape":score["Shape"],"estimatedRows":score["EstimatedRows"],"selectsPhysicalPath":False,
        "actual":{"inputRows":score["Shape"]["RightRows"],"probes":score["Shape"]["Probes"],"outputRows":first["Rows"]},
        "full":{"status":"reservation-rejected","requestedBytes":rejection["RequestedBytes"],"childLimitBytes":rejection["LimitBytes"]},
        "compact":{"status":"executed","firstMeasuredInCase":first,"steady":measurements}})
if not cases:
    raise ValueError("No measured execution paths")
snapshots = read(run / "sha256.json")
runtime, = [s for s in snapshots if Path(s["Path"]).name == "Runtime.dll"]
trial, = [s for s in snapshots if Path(s["Path"]).name == "Seamless.Core.Tests.dll"]
document = {"schemaVersion":1,"measurement":"join-payload-reservation","scope":"isolated-index", "runtimeSha256":runtime["Hash"], "trialSha256":trial["Hash"],
    "measuredAt":receipt["Task"]["creationUtc"],"affinity":receipt["Task"]["affinity"],"settings":settings,
    "calibrationApplied":False,"rawSamples":source(log),"runtimeAndFixtureManifest":source(run / "sha256.json"),"cases":cases}
(run / "boundary-summary.json").write_text(json.dumps(document, ensure_ascii=False, indent=2)+"\n",encoding="utf-8")