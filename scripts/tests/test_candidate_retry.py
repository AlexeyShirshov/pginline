"""Guard the partial-rerun artifact/version contract without a hosted runner."""
from pathlib import Path
import re
import unittest

ROOT = Path(__file__).resolve().parents[2]
WORKFLOWS = ROOT / ".github" / "workflows"


class CandidateRetryTests(unittest.TestCase):
    def test_ci_version_does_not_change_between_attempts(self):
        source = (WORKFLOWS / "native-smoke.yml").read_text()
        versions = re.findall(r"^\s+version:\s+(0\.0\.0-ci\..+)$", source, re.M)
        self.assertEqual(versions, ["0.0.0-ci.${{ github.run_id }}"])
        def expand(attempt):
            return versions[0].replace("${{ github.run_id }}", "48354322922").replace(
                "${{ github.run_attempt }}", str(attempt))
        self.assertEqual(expand(1), expand(2))
        self.assertEqual(expand(2), "0.0.0-ci.48354322922")

    def test_retry_keeps_candidate_name_and_version_input(self):
        source = (WORKFLOWS / "native-candidate.yml").read_text()
        names = re.findall(r"^\s+name:\s+(\$\{\{ inputs\.artifact_prefix \}\}-nupkg[^\n]*)$", source, re.M)
        self.assertGreaterEqual(len(names), 5)
        self.assertEqual(set(names), {"${{ inputs.artifact_prefix }}-nupkg"})
        self.assertIn("PACKAGE_VERSION: ${{ inputs.version }}", source)
        self.assertNotIn("overwrite: true", source)

    def test_attempt_specific_diagnostic_evidence(self):
        source = (WORKFLOWS / "native-candidate.yml").read_text()
        names = re.findall(r"^\s+name:\s+(\$\{\{ inputs\.artifact_prefix \}\}-\w+-evidence-[^\n]+)$",
                           source, re.M)
        self.assertGreaterEqual(len(names), 6)
        for name in names:
            self.assertTrue(name.endswith("-attempt-${{ github.run_attempt }}"), name)
        standalone = (WORKFLOWS / "macos-port.yml").read_text()
        self.assertIn("name: macos-port-evidence-${{ matrix.rid }}-attempt-${{ github.run_attempt }}",
                      standalone)


if __name__ == "__main__":
    unittest.main()
