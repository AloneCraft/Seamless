"""Run with the repository's Invoke-LocalProcess.ps1 on Windows."""
import argparse
import json
import os
from pathlib import Path
import statistics
import subprocess


METHODS = ["memory", "scoped", "sets", "hash", "keys", "ranges", "packed"]
MIB = 1024**2
CASES = {
    "resident": ("resident", 4096, 16, 31, 16*MIB, "uniform", "int", 8),
    "boundary": ("resident", 4096, 16, 31, 4*MIB, "skew", "int", 8),
    "evicted": ("evicted", 4096, 16, 31, 4*MIB, "uniform", "int", 8),
    "evicted-many": ("evicted", 4096, 4096, 31, 4*MIB, "uniform", "int", 8),
    "string-short": ("resident", 4096, 1024, 31, 4*MIB, "uniform", "string", 8),
    "string-long": ("resident", 4096, 1024, 31, 4*MIB, "uniform", "string", 128),
    "capacity-few": ("evicted", 40960, 16, 895, 8*MIB, "uniform", "string", 8),
    "capacity-many": ("evicted", 40960, 40960, 895, 8*MIB, "uniform", "string", 8),
}
DEFAULT_CASES = list(CASES)
for cardinality in (512, 2048, 3072):
    CASES[f"evicted-{cardinality}"] = ("evicted", 4096, cardinality, 31, 4*MIB, "uniform", "int", 8)


def execute(root, dll, label, arguments, heap=None, timeout=120):
    attempt = root / label
    attempt.mkdir()
    environment = os.environ.copy()
    environment.pop("DOTNET_GCHeapHardLimit", None)
    environment["TEMP"] = environment["TMP"] = str(attempt)
    if heap is not None:
        environment["DOTNET_GCHeapHardLimit"] = f"{heap:x}"
    with (attempt / "stdout.log").open("wb") as out, (attempt / "stderr.log").open("wb") as err:
        try:
            exit_code = subprocess.run(
                ["dotnet", str(dll), *map(str, arguments)], env=environment,
                stdout=out, stderr=err, timeout=timeout, check=False,
            ).returncode
        except subprocess.TimeoutExpired:
            return {"label": label, "status": "timeout", "timeout": timeout}
    records = [json.loads(line) for line in (attempt / "stdout.log").read_text(encoding="utf-8").splitlines()
               if line.startswith("{")]
    failure = next((row for row in records if row.get("eventName") == "failure"), None)
    status = "passed" if exit_code == 0 else (failure or {}).get("status", "failed")
    if exit_code:
        error = (attempt / "stderr.log").read_text(encoding="utf-8", errors="replace")
        if "OutOfMemoryException" in error or "Out of memory." in error:
            status = "oom"
        elif failure and "OperationCanceledException" in failure.get("error", "") and "WaitForFrameLoadCompletion" in failure["error"]:
            status = "input-canceled"
    return {"label": label, "status": status, "exitCode": exit_code, "records": records}


def measurement(result):
    return next((row for row in result.get("records", []) if row.get("eventName") == "measurement"), {})


def run_case(root, dll, name, repetitions, timeout, case_methods, full_replay):
    fields = CASES[name]
    heap = 64*MIB if name.startswith("capacity") else None
    oracle = execute(root, dll, f"{name}-oracle", ["--group-storage", "oracle", *fields], timeout=timeout)
    save(root, oracle)
    expected = measurement(oracle).get("digest")
    if oracle["status"] != "passed" or expected is None:
        raise RuntimeError(f"Invalid oracle for {name}")
    for repeat in range(repetitions):
        shift = repeat % len(case_methods)
        for method in case_methods[shift:] + case_methods[:shift]:
            arguments = ["--group-storage",method,*fields]
            if full_replay:
                arguments.append("full-replay")
            result = execute(root,dll,f"{name}-{method}-{repeat+1}",arguments,heap,timeout)
            observed = measurement(result)
            if result["status"] == "passed" and (observed.get("digest") != expected or observed.get("rows") != fields[1]):
                result["status"] = "mismatch"
            result.update(case=name,method=method,repetition=repeat+1)
            save(root,result)


def save(root, result):
    with (root / "samples.jsonl").open("a", encoding="utf-8") as output:
        output.write(json.dumps(result) + "\n")
    measured = measurement(result)
    print(result["label"], result["status"], round(measured.get("totalMs", 0), 2), flush=True)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("output", type=Path)
    parser.add_argument("--cases", nargs="+", choices=CASES, default=DEFAULT_CASES)
    parser.add_argument("--methods", nargs="+", default=METHODS)
    parser.add_argument("--repetitions", type=int, default=5)
    parser.add_argument("--timeout", type=int, default=120)
    parser.add_argument("--fusion", action="store_true")
    parser.add_argument("--full-replay", action="store_true")
    parser.add_argument("--follow-up", type=Path,
                        help="Earlier samples.jsonl used to select packed variants and noisy leaders")
    args = parser.parse_args()
    root = args.output.resolve()
    root.mkdir(parents=True,exist_ok=False)
    dll = Path(__file__).resolve().parent / "bin/Release/net10.0/Probe.dll"
    case_methods = {case: args.methods for case in args.cases}
    if args.follow_up:
        case_methods = follow_up(args.follow_up, args.cases)
    for case, methods in case_methods.items():
        if methods:
            run_case(root,dll,case,args.repetitions,args.timeout,methods,args.full_replay)
    if args.fusion:
        for kind in ("few","unique"):
            save(root,execute(root,dll,f"fusion-{kind}",["--capacity",kind,40960,896],64*MIB,args.timeout))
    if not (root / "samples.jsonl").exists():
        (root / "summary.json").write_text("[]\n",encoding="utf-8")
        return
    records = [json.loads(line) for line in (root / "samples.jsonl").read_text(encoding="utf-8").splitlines()]
    summary = []
    for case, methods in case_methods.items():
        for method in methods:
            attempts = [r for r in records if r.get("case") == case and r.get("method") == method]
            hits = [measurement(r) for r in attempts if r["status"] == "passed"]
            summary.append(dict(case=case,method=method,statuses=[r["status"] for r in attempts],
                           median={field:statistics.median(h[field] for h in hits)
                                   for field in ("totalMs","totalTwiceMs","buildMs","firstMs","secondMs")} if hits else {}))
    (root / "summary.json").write_text(json.dumps(summary,indent=2),encoding="utf-8")


def follow_up(path, cases):
    rows = [json.loads(line) for line in path.read_text(encoding="utf-8").splitlines()]
    selected = {}
    for case in cases:
        hits = {}
        for method in METHODS:
            attempts = [row for row in rows if row.get("case") == case and row.get("method") == method]
            if len(attempts) >= 5 and all(row["status"] == "passed" for row in attempts):
                hits[method] = [measurement(row)["totalMs"] for row in attempts]
        methods = []
        if "ranges" in hits and "packed" in hits and statistics.median(hits["packed"]) < statistics.median(hits["ranges"]):
            methods.extend(["hash-packed", "keys-packed"])
        eligible = [key for key in hits if key != "memory"]
        leaders = sorted(eligible, key=lambda key: statistics.median(hits[key]))[:2]
        if len(leaders) == 2 and max(min(hits[key]) for key in leaders) <= min(max(hits[key]) for key in leaders):
            methods.extend(leaders)
        selected[case] = methods
    return selected


if __name__ == "__main__":
    main()
