import subprocess
import unittest
from pathlib import Path


class ShellCheckoutTests(unittest.TestCase):
    def test_comparison_helpers_use_lf_in_windows_checkouts(self):
        directory = Path(__file__).resolve().parent
        repository = directory.parents[2]
        helpers = sorted(directory.glob("*.sh"))
        self.assertTrue(helpers)

        for helper in helpers:
            with self.subTest(helper=helper.name):
                relative = helper.relative_to(repository).as_posix()
                attributes = subprocess.check_output(
                    ["git", "check-attr", "-z", "eol", "--", relative],
                    cwd=repository,
                )
                self.assertEqual(attributes.split(b"\0")[2], b"lf")
                self.assertNotIn(b"\r", helper.read_bytes())


if __name__ == "__main__":
    unittest.main()
