"""Summarize native query measurements against the SQL Server inventory."""

import argparse
import csv
import hashlib
import json
import re
import xml.etree.ElementTree as ET
from collections import Counter
from datetime import datetime
from pathlib import Path
from statistics import median


MEASUREMENT = re.compile(
    r"^\S+ (.+) (sql|native) iteration=(\d+) ms=([\d.]+)"
    r"(?: cpu-ms=([\d.]+))? rows=(\d+)(.*)$"
)
COMPARISON = re.compile(r"^\S+ (.+) comparison ms=([\d.]+) equal=(True|False)\b"
                        r"(?: sql-rows=(\d+) native-rows=(\d+))?")
DATABASE_STORAGE = re.compile(r"^\S+ storage managed-limit-bytes=(\d+) logical-processors=(\d+) spill-scan=(True|False)$")
DATABASE_PHASE = re.compile(r"^\S+ (catalog-and-translation|compile|open|import) ms=([\d.]+)$")
DATABASE_PHASES = ("launcher_to_harness_start", "catalog_and_translation", "compile", "open", "import")
TABLE_STORAGE = re.compile(r"^\S+ storage table=(.+) log-buffer-bytes=(\d+) index-buckets=(\d+) page-bytes=(\d+)$")
FAILURE = re.compile(r"^\S+ (.+) failed type=(.*)$")
NATIVE_TIMEOUT = re.compile(r"^\S+ (.+) native-timeout iteration=(\d+) ms=([\d.]+)"
                            r" cpu-ms=([\d.]+) rows=(\d+)$")
DIAGNOSTIC_ERROR = re.compile(r"^\S+ (.+) (sql|sql-plan|native)-diagnostic error-type=(.*)$")
SQL_CPU = re.compile(r"^\S+ (.+) sql iteration=(\d+)\s+SQL Server (?:Execution Times|実行時間)"
                     r"[:：].*CPU (?:time|時間)\s*=\s*(\d+)\b", re.IGNORECASE)
SQL_SERVER_ELAPSED = re.compile(r"(?:elapsed time|経過時間)\s*=\s*(\d+)\b", re.IGNORECASE)
SQL_IO = re.compile(r"^\S+ (.+) sql iteration=(\d+)\s+(?:Table|テーブル) '(.+?)'\s*[.。]\s*(.*)$",
                    re.IGNORECASE)
SQL_IO_COUNTERS = {
    "scan_count": re.compile(r"\bscan count\s+([\d,]+)|スキャン数は\s*([\d,]+)", re.IGNORECASE),
    "logical_reads": re.compile(r"\blogical reads\s+([\d,]+)|論理読み取り数は\s*([\d,]+)", re.IGNORECASE),
    "physical_reads": re.compile(r"\bphysical reads\s+([\d,]+)|物理読み取り数は\s*([\d,]+)", re.IGNORECASE),
    "read_ahead_reads": re.compile(r"\bread-ahead reads\s+([\d,]+)|先読みの読み取り数は\s*([\d,]+)", re.IGNORECASE),
}
MEMORY = re.compile(r"(\S+-bytes)=(\d+)")
PROCESS_MEMORY = re.compile(r"^\S+ (.+) memory engine=(sql|native) (.*)$")
SQL_CACHE = re.compile(r"^\S+ (.+) sql-cache phase=(before|after) (.*)$")
SCAN_IO = re.compile(r"^\S+ (.+) native-scan-io iterators=(\d+) device-page-reads=(\d+)"
                     r" device-page-read-bytes=(\d+) frame-wait-ms=([\d.]+)(?: sequential-iterators=(\d+))?$")
SCAN_COST = re.compile(r"^\S+ (.+) native-scan-cost rows=(\d+) enumeration-ms=([\d.]+)"
                       r" value-read-ms=([\d.]+)(?: allocated-bytes=(\d+))?(?: completed=(True|False))?$")
DIRECT_SCAN = re.compile(r"^\S+ (.+) native-direct-scan rows=(\d+) ms=([\d.]+) allocated-bytes=(\d+)"
                         r"(?: completed=(True|False))?$")
NATIVE_PHASE = re.compile(r"^\S+ (.+) native-phase iteration=(\d+) rows=(\d+) open-ms=([\d.]+)"
                          r" enumeration-ms=([\d.]+) close-ms=([\d.]+)$")
NATIVE_PHASES = ("open_ms", "enumeration_ms", "close_ms")
COUNTERS = re.compile(r"([a-z-]+)=(\d+)")
PROCESS_MEMORY_FIELDS = (
    "before-working-set-bytes", "peak-working-set-bytes", "after-working-set-bytes",
    "before-private-bytes", "peak-private-bytes", "after-private-bytes", "samples",
)
SQL_CACHE_FIELDS = ("configured-max-mib", "database-cache-bytes")
SQL_SPEED_TOLERANCE = 1.10


def inventory(path):
    expected = {}
    for line in path.read_text(encoding="utf-8-sig").splitlines():
        fields = line.split("|")
        if len(fields) != 5 or fields[1] not in {"view", "scan"}:
            continue
        database, kind, schema, name, pages = fields
        expected[(database, schema + "." + name)] = {
            "kind": kind,
            "used_pages": int(pages) if kind == "scan" else None,
        }
    if ("AdventureWorksDW2016", "dbo.FactInternetSales") not in expected:
        expected[("AdventureWorksDW2016", "dbo.FactInternetSales")] = {
            "kind": "scan", "used_pages": None,
        }
    return expected


def measure(root, expected):
    latest = {}
    for path in root.rglob("measurements.txt"):
        if not path.parent.name.startswith("native-query-performance-"):
            continue
        lines = path.read_text(encoding="utf-8-sig").splitlines()
        if not lines or " database name=" not in lines[0]:
            continue
        started, database = lines[0].split(" database name=", 1)
        if database not in latest or started > latest[database][0]:
            latest[database] = (started, path, lines[1:])

    workloads = {}
    for database, (started, path, lines) in latest.items():
        database_storage = None
        database_phases_ms = {}
        process_start = path.parent.parent / "attempt" / "process-start.json"
        if process_start.is_file():
            start = json.loads(process_start.read_text(encoding="utf-8-sig"))["Task"]["creationUtc"]
            elapsed = (datetime.fromisoformat(started) - datetime.fromisoformat(start)).total_seconds()
            if elapsed >= 0:
                database_phases_ms["launcher_to_harness_start"] = round(elapsed * 1000, 3)
        table_storage = {}
        verification_only = False
        for line in lines:
            if line.endswith(" verification-only"):
                verification_only = True
                continue
            if phase := DATABASE_PHASE.match(line):
                database_phases_ms[phase[1].replace("-", "_")] = float(phase[2])
                continue
            if storage := DATABASE_STORAGE.match(line):
                database_storage = {
                    "managed_limit_bytes": int(storage[1]), "logical_processors": int(storage[2]),
                    "spill_scan": storage[3] == "True",
                }
                continue
            if storage := TABLE_STORAGE.match(line):
                name = storage[1]
                unsuffixed = re.sub(r"_[0-9A-F]{8}$", "", name)
                if (database, name) not in expected and (database, unsuffixed) in expected:
                    name = unsuffixed
                table_storage[name] = {
                    "log_buffer_bytes": int(storage[2]), "index_buckets": int(storage[3]),
                    "page_bytes": int(storage[4]),
                }
                continue
            match = (MEASUREMENT.match(line) or COMPARISON.match(line) or FAILURE.match(line)
                     or SQL_CPU.match(line) or SQL_IO.match(line) or PROCESS_MEMORY.match(line) or SQL_CACHE.match(line)
                     or SCAN_IO.match(line) or SCAN_COST.match(line) or DIRECT_SCAN.match(line) or NATIVE_PHASE.match(line)
                     or NATIVE_TIMEOUT.match(line) or DIAGNOSTIC_ERROR.match(line))
            if not match:
                continue
            key = (database, match[1])
            # Early logs used the generated C# table name with an eight-digit suffix.
            if key not in expected and re.search(r"_[0-9A-F]{8}$", key[1]):
                original = (database, key[1][:-9])
                if expected.get(original, {}).get("kind") == "scan":
                    key = original
            record = workloads.setdefault(key, {"log": str(path), "runs": {"sql": {}, "native": {}}})
            if verification_only:
                record["verification_only"] = True
            if database_storage is not None:
                record["database_storage"] = database_storage
            if database_phases_ms:
                record["database_phases_ms"] = database_phases_ms
            if key[1] in table_storage:
                record["table_storage"] = table_storage[key[1]]
            if match.re is MEASUREMENT:
                _, engine, iteration, elapsed, cpu, count, extra = match.groups()
                record["runs"][engine][int(iteration)] = {
                    "ms": float(elapsed), "cpu_ms": None if cpu is None else float(cpu),
                    "rows": int(count), **{name: int(value) for name, value in MEMORY.findall(extra)},
                }
            elif match.re is COMPARISON:
                record["equal"] = match[3] == "True"
                record["comparison"] = {
                    "ms": float(match[2]),
                    "sql_rows": int(match[4]) if match[4] is not None else None,
                    "native_rows": int(match[5]) if match[5] is not None else None,
                }
            elif match.re is FAILURE:
                record["failure"] = match[2]
            elif match.re is NATIVE_TIMEOUT:
                record["native_timeout"] = {
                    "iteration": int(match[2]), "ms": float(match[3]), "cpu_ms": float(match[4]),
                    "rows": int(match[5]),
                }
            elif match.re is DIAGNOSTIC_ERROR:
                record.setdefault("diagnostic_errors", {})[match[2]] = match[3]
            elif match.re is SQL_CPU:
                iteration = int(match[2])
                run = record["runs"]["sql"].get(iteration)
                if run is not None:
                    run["cpu_ms"] = int(match[3])
                    if elapsed := SQL_SERVER_ELAPSED.search(line, match.end()):
                        run["server_elapsed_ms"] = int(elapsed[1])
            elif match.re is SQL_IO:
                iteration = int(match[2])
                run = record["runs"]["sql"].get(iteration)
                if run is not None:
                    counters = {"table": match[3]}
                    for name, pattern in SQL_IO_COUNTERS.items():
                        count = pattern.search(match[4])
                        if count:
                            counters[name] = int((count[1] or count[2]).rstrip(",").replace(",", ""))
                    run.setdefault("io", []).append(counters)
            elif match.re is SCAN_IO:
                record["native_scan_io"] = {
                    "iterators": int(match[2]), "device_page_reads": int(match[3]),
                    "device_page_read_bytes": int(match[4]), "frame_wait_ms": float(match[5]),
                    "sequential_iterators": int(match[6]) if match[6] is not None else None,
                }
            elif match.re is SCAN_COST:
                record["native_scan_cost"] = {
                    "rows": int(match[2]), "enumeration_ms": float(match[3]), "value_read_ms": float(match[4]),
                    "allocated_bytes": int(match[5]) if match[5] is not None else None,
                    "completed": match[6] != "False",
                }
            elif match.re is DIRECT_SCAN:
                record["native_direct_scan"] = {
                    "rows": int(match[2]), "ms": float(match[3]), "allocated_bytes": int(match[4]),
                    "completed": match[5] != "False",
                }
            elif match.re is NATIVE_PHASE:
                record.setdefault("native_phase_runs", {})[int(match[2])] = {
                    "rows": int(match[3]),
                    **dict(zip(NATIVE_PHASES, map(float, match.groups()[3:]))),
                }
            else:
                kind = "process_memory" if match.re is PROCESS_MEMORY else "sql_cache"
                record.setdefault(kind, {})[match[2]] = {
                    name: int(value) for name, value in COUNTERS.findall(match[3])
                }
        if table_storage:
            fingerprint = hashlib.sha256(json.dumps(table_storage, sort_keys=True).encode("utf-8")).hexdigest()
            for (record_database, _), record in workloads.items():
                if record_database == database:
                    record["table_storage_fingerprint"] = fingerprint
        for plan in path.parent.glob("*.sqlplan"):
            record = workloads.get((database, plan.stem))
            if record is not None:
                record["sql_plan"] = str(plan)
                try:
                    nodes = ET.parse(plan).iterfind(".//{*}QueryPlan[@DegreeOfParallelism]")
                    record["sql_plan_actual_dop"] = [int(node.attrib["DegreeOfParallelism"]) for node in nodes]
                except (ET.ParseError, ValueError):
                    record["sql_plan_parse_failed"] = True
    return workloads


def sql_read_pages(run):
    if run and run.get("io") and all("physical_reads" in table and "read_ahead_reads" in table for table in run["io"]):
        return sum(table["physical_reads"] + table["read_ahead_reads"] for table in run["io"])
    return None


def scan_read_conditions(record):
    sql_runs = [entry for iteration, entry in record["runs"]["sql"].items() if iteration > 0]
    first_reads = sql_read_pages(record["runs"]["sql"].get(0))
    sql_first = "unmeasured"
    if first_reads is not None:
        sql_first = "physical_or_read_ahead_reads" if first_reads else "no_physical_or_read_ahead_reads"
    sql_io = [sql_read_pages(run) for run in sql_runs]
    sql = "unmeasured"
    if len(sql_io) == 5 and all(reads is not None for reads in sql_io):
        if not any(sql_io):
            sql = "no_physical_or_read_ahead_reads"
        elif all(sql_io):
            sql = "physical_or_read_ahead_reads"
        else:
            sql = "mixed"
    native = "unmeasured"
    if io := record.get("native_scan_io"):
        if io["device_page_reads"] > 0:
            native = "device_reads"
        elif record.get("native_scan_cost", {}).get("completed"):
            native = "no_device_reads"
    return {"sql_first": sql_first, "sql_steady": sql, "native_diagnostic": native}


def summarize(record, kind):
    if record is None:
        return {"status": "missing"}
    result = {key: value for key, value in record.items() if key != "runs"}
    if kind == "scan":
        result["scan_read_conditions"] = scan_read_conditions(record)
    memory = record.get("process_memory", {})
    peak_metric = "peak-working-set-bytes"
    sql_peak = memory.get("sql", {}).get(peak_metric)
    native_peak = memory.get("native", {}).get(peak_metric)
    result["measured_memory_status"] = "unmeasured"
    if sql_peak and native_peak:
        result["native_to_sql_peak_working_set_ratio"] = native_peak / sql_peak
        result["measured_memory_status"] = (
            "within_tolerance" if 9 * sql_peak <= 10 * native_peak <= 11 * sql_peak
            else "outside_tolerance"
        )
    for engine, runs in record["runs"].items():
        steady = [entry for iteration, entry in sorted(runs.items()) if iteration > 0]
        summary = {"first": runs.get(0), "steady": steady, "steady_count": len(steady)}
        if len(steady) == 5:
            times = [entry["ms"] for entry in steady]
            summary.update(median_ms=median(times), min_ms=min(times), max_ms=max(times))
            working_sets = [entry["working-set-bytes"] for entry in steady if "working-set-bytes" in entry]
            if len(steady) == len(working_sets) == 5:
                summary["max_steady_end_working_set_bytes"] = max(working_sets)
            cpu = [entry["cpu_ms"] for entry in steady if entry["cpu_ms"] is not None]
            if len(cpu) == len(steady):
                summary["median_cpu_ms"] = median(cpu)
            allocations = [entry["allocated-bytes"] for entry in steady if "allocated-bytes" in entry]
            if len(allocations) == len(steady):
                summary.update(median_allocated_bytes=median(allocations), min_allocated_bytes=min(allocations),
                               max_allocated_bytes=max(allocations))
            for key, name in (("server_elapsed_ms", "server_elapsed_ms"), ("received-bytes", "received_bytes")):
                samples = [entry[key] for entry in steady if key in entry]
                if len(steady) == len(samples) == 5:
                    summary[f"median_{name}"] = median(samples)
            for counter in ("logical_reads", "physical_reads", "read_ahead_reads"):
                if all(entry.get("io") and all(counter in table for table in entry["io"]) for entry in steady):
                    summary[f"median_{counter}"] = median(
                        sum(table[counter] for table in entry["io"]) for entry in steady
                    )
        result[engine] = summary
    complete = all(set(runs) == set(range(6)) for runs in record["runs"].values())
    result["all_timed_iterations_completed"] = complete
    comparison = record.get("comparison", {})
    sql_rows = comparison.get("sql_rows")
    native_rows = comparison.get("native_rows")
    comparable_counts = sql_rows is not None and native_rows is not None
    counts_match = comparable_counts and sql_rows == native_rows and all(
        entry["rows"] == sql_rows for runs in record["runs"].values() for entry in runs.values()
    )
    phase_runs = record.get("native_phase_runs", {})
    if set(phase_runs) == set(range(1, 6)) and all(entry["rows"] == native_rows for entry in phase_runs.values()):
        result["native_phase_medians"] = {
            phase: median(entry[phase] for entry in phase_runs.values()) for phase in NATIVE_PHASES
        }
    result["status"] = "incomplete"
    if ("failure" in record or "native_timeout" in record or record.get("equal") is False
            or (comparable_counts and not counts_match)):
        result["status"] = "failed"
    elif record.get("equal") is True and counts_match:
        if complete:
            result["status"] = "verified"
        elif record.get("verification_only"):
            result["status"] = "comparison_verified"
    if complete and result["sql"]["median_ms"] > 0:
        result["native_to_sql_ratio"] = result["native"]["median_ms"] / result["sql"]["median_ms"]
        result["gap_ms"] = result["native"]["median_ms"] - result["sql"]["median_ms"]
        if result["sql"]["min_ms"] > 0:
            fastest = result["native"]["min_ms"] / result["sql"]["max_ms"]
            slowest = result["native"]["max_ms"] / result["sql"]["min_ms"]
            result["observed_ratio_range"] = [fastest, slowest]
            if result["status"] == "verified":
                if slowest <= SQL_SPEED_TOLERANCE:
                    result["observed_speed_status"] = "within_tolerance"
                elif fastest > SQL_SPEED_TOLERANCE:
                    result["observed_speed_status"] = "slower"
                else:
                    result["observed_speed_status"] = "variation_crosses_tolerance"
    return result


def summarize_databases(results):
    by_database = {}
    for row in results:
        by_database.setdefault(row["database"], []).append(row)
    output = []
    for database, rows in by_database.items():
        counts = Counter(row["kind"] for row in rows)
        report = {"database": database, "expected": dict(counts), "kinds": {}}
        report["database_phases_ms"] = {
            version: next((row[version]["database_phases_ms"] for row in rows
                           if "database_phases_ms" in row.get(version, {})), {})
            for version in ("baseline", "candidate") if version in rows[0]
        }
        condition_fields = (
            "database_storage", "table_storage", "sql_cache", "process_memory", "measured_memory_status",
            "native_to_sql_peak_working_set_ratio", "native_scan_io", "scan_read_conditions", "sql_plan_actual_dop", "log",
        )
        report["scan_conditions"] = [
            {"object": row["object"], "native_settings_status": row.get("native_settings_status"), **{
                version: {field: row[version][field] for field in condition_fields if field in row[version]}
                for version in ("baseline", "candidate") if version in row
            }}
            for row in rows if row["kind"] == "scan"
        ]
        for kind in sorted(counts):
            entries = [row for row in rows if row["kind"] == kind]
            work = [key for key in ("baseline", "candidate") if key in entries[0]]
            matched = [row for row in entries if all(row[key]["status"] == "verified" for key in work)]
            report["kinds"][kind] = {
                "verified_workloads_in_totals": len(matched),
                **{
                    key: {
                        "statuses": dict(Counter(row[key]["status"] for row in entries)),
                        "matched_workload_sql_median_total_ms": sum(row[key]["sql"]["median_ms"] for row in matched),
                        "matched_workload_native_median_total_ms": sum(row[key]["native"]["median_ms"] for row in matched),
                    }
                    for key in work
                },
            }
        output.append(report)
    return output


def native_settings_status(before, after):
    fields = ("database_storage", "table_storage_fingerprint")
    if any(field in before and field in after and before[field] != after[field] for field in fields):
        return "different_logged_settings"
    if all(field in before and field in after for field in fields):
        return "matching_logged_settings"
    return "unmeasured"


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("inventory", type=Path)
    parser.add_argument("baseline", type=Path)
    parser.add_argument("--candidate", type=Path)
    parser.add_argument("--kind", choices=("view", "scan"))
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--database-output", type=Path)
    parser.add_argument("--csv-output", type=Path)
    args = parser.parse_args()
    expected = inventory(args.inventory)
    if args.kind:
        expected = {key: workload for key, workload in expected.items() if workload["kind"] == args.kind}
    baseline = measure(args.baseline, expected)
    candidate = measure(args.candidate, expected) if args.candidate else None
    results = []
    for (database, name), details in sorted(expected.items()):
        key = (database, name)
        row = {"database": database, "object": name, **details, "baseline": summarize(baseline.get(key), details["kind"])}
        if candidate is not None:
            row["candidate"] = summarize(candidate.get(key), details["kind"])
            before, after = row["baseline"], row["candidate"]
            row["native_settings_status"] = native_settings_status(before, after)
            if (row["native_settings_status"] == "matching_logged_settings"
                    and before["status"] == after["status"] == "verified" and after["native"]["median_ms"] > 0):
                row["speedup"] = before["native"]["median_ms"] / after["native"]["median_ms"]
        results.append(row)
    args.output.write_text(json.dumps(results, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    if args.database_output:
        args.database_output.write_text(
            json.dumps(summarize_databases(results), ensure_ascii=False, indent=2) + "\n", encoding="utf-8")


    if args.csv_output:
        write_csv(args.csv_output, results, include_candidate=candidate is not None)


def write_csv(path, results, include_candidate):
    base_columns = ("database", "object", "kind", "used_pages", "speedup", "native_settings_status")
    columns = list(base_columns)
    timings = ("median_ms", "min_ms", "max_ms", "median_cpu_ms")
    allocations = ("median_allocated_bytes", "min_allocated_bytes", "max_allocated_bytes")
    diagnostics = ("status", "all_timed_iterations_completed", "equal", "failure", "observed_speed_status", "measured_memory_status", "sql_plan_actual_dop",
                   "native_to_sql_ratio", "native_to_sql_peak_working_set_ratio", "sql_plan", "log")
    groups = {
        "comparison": ("ms", "sql_rows", "native_rows"),
        "database_phases_ms": DATABASE_PHASES,
        "database_storage": ("managed_limit_bytes", "logical_processors", "spill_scan"),
        "table_storage": ("log_buffer_bytes", "index_buckets", "page_bytes"),
        "scan_read_conditions": ("sql_first", "sql_steady", "native_diagnostic"),
        "native_scan_io": ("device_page_reads", "device_page_read_bytes", "frame_wait_ms", "sequential_iterators"),
        "native_scan_cost": ("rows", "enumeration_ms", "value_read_ms", "allocated_bytes", "completed"),
        "native_direct_scan": ("rows", "ms", "allocated_bytes", "completed"),
        "native_phase_medians": NATIVE_PHASES,
        "native_timeout": ("iteration", "ms", "cpu_ms", "rows"),
    }
    versions = ("baseline", "candidate") if include_candidate else ("baseline",)
    for version in versions:
        columns.extend(f"{version}_{field}" for field in diagnostics)
        columns.extend(f"{version}_{group}_{field}" for group, fields in groups.items() for field in fields)
        for engine in ("sql", "native"):
            columns.extend(f"{version}_{engine}_{field}" for field in timings)
            columns.extend(f"{version}_{engine}_{field}" for field in (
                "first_ms", "first_rows", "steady_count", "max_steady_end_working_set_bytes",
            ))
            columns.extend(f"{version}_{engine}_{field.replace('-', '_')}" for field in PROCESS_MEMORY_FIELDS)
        columns.extend(f"{version}_native_{field}" for field in (*allocations, "first_allocated_bytes"))
        columns.extend(f"{version}_sql_cache_{phase}_{field.replace('-', '_')}"
                       for phase in ("before", "after") for field in SQL_CACHE_FIELDS)
        columns.extend(f"{version}_sql_median_{name}" for name in (
            "server_elapsed_ms", "received_bytes", "logical_reads", "physical_reads", "read_ahead_reads",
        ))
    with path.open("w", encoding="utf-8-sig", newline="") as file:
        writer = csv.DictWriter(file, fieldnames=columns)
        writer.writeheader()
        for result in results:
            row = {field: result.get(field) for field in base_columns}
            for version in versions:
                measurement = result[version]
                for field in diagnostics:
                    row[f"{version}_{field}"] = measurement.get(field)
                for group, fields in groups.items():
                    for field in fields:
                        row[f"{version}_{group}_{field}"] = measurement.get(group, {}).get(field)
                for engine in ("sql", "native"):
                    prefix = f"{version}_{engine}_"
                    runs = measurement.get(engine, {})
                    for field in (*timings, "steady_count", "max_steady_end_working_set_bytes"):
                        row[prefix + field] = runs.get(field)
                    first = runs.get("first") or {}
                    row[prefix + "first_ms"] = first.get("ms")
                    row[prefix + "first_rows"] = first.get("rows")
                    engine_memory = measurement.get("process_memory", {}).get(engine, {})
                    for field in PROCESS_MEMORY_FIELDS:
                        row[prefix + field.replace("-", "_")] = engine_memory.get(field)
                    if engine == "native":
                        for field in allocations:
                            row[prefix + field] = runs.get(field)
                        row[prefix + "first_allocated_bytes"] = first.get("allocated-bytes")
                for phase in ("before", "after"):
                    cache = measurement.get("sql_cache", {}).get(phase, {})
                    for field in SQL_CACHE_FIELDS:
                        row[f"{version}_sql_cache_{phase}_{field.replace('-', '_')}"] = cache.get(field)
                for name in ("server_elapsed_ms", "received_bytes", "logical_reads", "physical_reads", "read_ahead_reads"):
                    row[f"{version}_sql_median_{name}"] = measurement.get("sql", {}).get(f"median_{name}")
            writer.writerow(row)


if __name__ == "__main__":
    main()
