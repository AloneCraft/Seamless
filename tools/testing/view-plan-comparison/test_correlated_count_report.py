import json
import tempfile
import unittest
from pathlib import Path

from correlated_count_report import ARMS, VIEW, summarize_fixed_arms


class CorrelatedCountReportTests(unittest.TestCase):
    def setUp(self):
        scratch = Path(__file__).resolve().parents[3] / "bin"
        scratch.mkdir(exist_ok=True)
        self.root = Path(self.enterContext(tempfile.TemporaryDirectory(dir=scratch)))
        self.routes = {}
        for arm in ARMS:
            run = self.root / arm / "native-query-performance-fixture"
            run.mkdir(parents=True)
            enabled = arm.startswith("enabled")
            measurements = [
                f"time {VIEW} {engine} iteration={iteration} ms={elapsed} rows=4"
                for engine, elapsed in (("sql", 2), ("native", 1 if enabled else 4))
                for iteration in range(9)
            ]
            measurements.append(f"time {VIEW} comparison ms=1 equal=True sql-rows=4 native-rows=4")
            (run / "measurements.txt").write_text("\n".join(measurements), encoding="utf-8")
            route = run / f"{VIEW}.lookup-routes.json"
            self.routes[arm] = route
            if enabled:
                route.write_text(json.dumps({
                    "DroppedDecisions": 0,
                    "Decisions": [{
                        "Kind": "CorrelatedIntegerCount",
                        "ActualRoute": "SortedKeys",
                        "Reason": "KnownRowsAndReserved",
                        "Calibration": [{"Name": "ReservedBytes", "Value": 32}],
                    }],
                }), encoding="utf-8")
            else:
                route.write_text("null", encoding="utf-8")

    def test_completed_profiles_without_decisions_confirm_disabled_arms(self):
        report = summarize_fixed_arms(self.root)
        self.assertEqual(report["observedRoutes"]["disabled"], [])
        self.assertTrue(report["fixedRouteImprovedInBothBlocks"])
        self.assertFalse(report["automaticSelectionMeasured"])

    def test_missing_profile_does_not_confirm_disabled_arm(self):
        self.routes["disabled"].unlink()
        report = summarize_fixed_arms(self.root)
        self.assertIsNone(report["observedRoutes"]["disabled"])
        self.assertFalse(report["fixedRouteConfirmed"])

    def test_completed_profile_without_decisions_does_not_confirm_enabled_arm(self):
        self.routes["enabled"].write_text("null", encoding="utf-8")
        report = summarize_fixed_arms(self.root)
        self.assertFalse(report["fixedRouteConfirmed"])


if __name__ == "__main__":
    unittest.main()
