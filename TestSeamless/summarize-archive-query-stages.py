"""Report scan, join and DISTINCT measurements for the archive query fixture."""

import argparse
import json
import runpy
from pathlib import Path


def metrics(run, rows):
    if run['status'] != 'verified' or run['comparison']['native_rows'] != rows:
        raise ValueError(f"Exact comparison failed for {run.get('log')}")
    native = run['native']
    if native['steady_count'] != 5 or 'median_allocated_bytes' not in native:
        raise ValueError(f"Five allocation samples are required for {run['log']}")
    return {
        'rows': rows, 'elapsed_ms': native['median_ms'], 'elapsed_range_ms': [native['min_ms'], native['max_ms']],
        'cpu_ms': native['median_cpu_ms'], 'cpu_ns_per_output_row': native['median_cpu_ms'] * 1_000_000 / rows,
        'allocated_bytes': native['median_allocated_bytes'],
        'allocated_range_bytes': [native['min_allocated_bytes'], native['max_allocated_bytes']],
        'allocated_bytes_per_output_row': native['median_allocated_bytes'] / rows,
        'sql_elapsed_ms': run['sql']['median_ms'], 'sql_cpu_ms': run['sql']['median_cpu_ms'],
        'result_exact': run['comparison'], 'scan_reads': run.get('scan_read_conditions'), 'log': run['log'],
        'steady': [{name: sample[name] for name in ('ms', 'cpu_ms', 'rows', 'allocated-bytes')} for sample in native['steady']],
    }


def increment(after, before, source_rows):
    cpu = after['cpu_ms'] - before['cpu_ms']
    allocated = after['allocated_bytes'] - before['allocated_bytes']
    return {'cpu_ms': cpu, 'allocated_bytes': allocated,
            'cpu_ns_per_source_row': cpu * 1_000_000 / source_rows,
            'allocated_bytes_per_source_row': allocated / source_rows}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('root', type=Path)
    args = parser.parse_args()
    root = args.root.resolve()
    analysis = runpy.run_path(Path(__file__).with_name('summarize-native-query-performance.py'))
    fixture = json.loads((root / 'fixtures.json').read_text(encoding='utf-8-sig'))
    if sorted(fixture['Databases'].values()) != [10000, 100000]:
        raise ValueError('Both fixture sizes are required.')
    report = {'fixture': fixture, 'sizes': {}}
    for database, source_rows in sorted(fixture['Databases'].items(), key=lambda item: item[1]):
        suite = root / str(source_rows)
        targets = {'ArchiveRows': source_rows, 'MatchedRows': source_rows * 8 // 10, 'JoinRows': source_rows * 8 // 10,
                   'DistinctRows': source_rows * 4 // 10, 'JoinBytes': source_rows * 8 // 10,
                   'DistinctBytes': source_rows * 4 // 10}
        keys = {name: (database, f'dbo.{name}') for name in targets}
        expected = {key: {'kind': 'scan' if name == 'ArchiveRows' else 'view'} for name, key in keys.items()}
        measurements = {}
        for version in ('control', 'candidate'):
            root_path = suite / version / 'Warm' / database
            receipt = json.loads((root_path / 'attempt/receipt.json').read_text(encoding='utf-8-sig'))
            if receipt['Outcome'] != 'Passed':
                raise ValueError(f"Runner did not pass for {database} {version}")
            runs = analysis['measure'](root_path, expected)
            measurements[version] = {name: analysis['summarize'](runs.get(key), expected[key]['kind'])
                                     for name, key in keys.items()}
        sizes = report['sizes'][str(source_rows)] = {}
        for name, expected_rows in targets.items():
            before, after = (measurements[version][name] for version in ('control', 'candidate'))
            if analysis['native_settings_status'](before, after) != 'matching_logged_settings':
                raise ValueError(f'Different native storage conditions for {database} {name}')
            sizes[name] = {'control': metrics(before, expected_rows), 'candidate': metrics(after, expected_rows)}
        for version in ('control', 'candidate'):
            stages = {name: sizes[name][version] for name in targets}
            sizes[version + '_stage_deltas'] = {
                'join_after_scan': increment(stages['JoinRows'], stages['ArchiveRows'], source_rows),
                'join_versus_equivalent_filter': increment(stages['JoinRows'], stages['MatchedRows'], source_rows),
                'distinct_without_payload': increment(stages['DistinctRows'], stages['JoinRows'], source_rows),
                'distinct_with_payload': increment(stages['DistinctBytes'], stages['JoinBytes'], source_rows),
            }
    report['scope'] = 'Stage differences include the cost of consuming differing output row counts and columns.'
    (root / 'stage-summary.json').write_text(json.dumps(report, indent=2, ensure_ascii=False) + '\n', encoding='utf-8')


if __name__ == '__main__':
    main()
