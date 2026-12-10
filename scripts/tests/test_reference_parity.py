"""Offline unit tests for the deterministic reference comparison gate."""
import importlib.util
from pathlib import Path
import unittest

spec = importlib.util.spec_from_file_location(
    "reference_parity", Path(__file__).resolve().parents[1] / "verify-reference-postgres.py")
verifier = importlib.util.module_from_spec(spec)
spec.loader.exec_module(verifier)


class ReferenceParityTests(unittest.TestCase):
    def setUp(self):
        self.rows = verifier.SNAPSHOT.read_text(encoding="utf-8").splitlines()
        self.expected = verifier.load(self.rows)
        self.log = ["PARITY_RID=osx-arm64", "PARITY_MODE=native-aot"] + [
            "PARITY " + row for row in self.rows] + ["PASS: embedded-reference-fixture"]

    def test_valid(self):
        verifier.verify_embedded(self.expected, self.log, "osx-arm64", "native-aot")

    def test_reject_wrong_runtime(self):
        for rid, mode in (("osx-x64", "native-aot"), ("osx-arm64", "jit")):
            with self.subTest(rid=rid, mode=mode), self.assertRaises(ValueError):
                verifier.verify_embedded(self.expected, self.log, rid, mode)

    def test_reject_missing_duplicate_and_changed_rows(self):
        for rows in (self.rows[:-1], self.rows + self.rows[:1],
                     ['["engine", 180000]'] + self.rows[1:]):
            with self.subTest(rows=len(rows)), self.assertRaises(ValueError):
                verifier.compare(self.expected, verifier.load(rows))

    def test_boolean_does_not_equal_integer(self):
        self.assertFalse(verifier.same(True, verifier.Decimal(1)))

    def test_decimal_precision(self):
        self.assertTrue(verifier.same(verifier.Decimal("12.340000"), verifier.Decimal("12.34")))
        self.assertFalse(verifier.same(verifier.Decimal("12.3400000000000000001"), verifier.Decimal("12.34")))


if __name__ == "__main__":
    unittest.main()
