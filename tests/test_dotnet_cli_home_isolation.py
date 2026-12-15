"""Regression tests preventing temporary DOTNET_CLI_HOME from mutating HKCU\\Environment\\Path."""
from pathlib import Path
import re
import unittest

ROOT = Path(__file__).resolve().parents[1]
SCAN_DIRS = ('TjClient.Tests', 'scripts', 'tools')
SCAN_SUFFIXES = {'.cs', '.ps1'}
CLI_HOME_ASSIGN = re.compile(r'DOTNET_CLI_HOME\s*(?:["\']\s*\]\s*=|=)')
DISABLE_PATH_MUTATION = re.compile(
    r'DOTNET_ADD_GLOBAL_TOOLS_TO_PATH\s*(?:["\']\s*\]\s*=|=)\s*["\']false["\']'
)
SKIP_FIRST_TIME = re.compile(
    r'DOTNET_SKIP_FIRST_TIME_EXPERIENCE\s*(?:["\']\s*\]\s*=|=)\s*["\']1["\']'
)


class DotnetCliHomeIsolationTests(unittest.TestCase):
    def test_every_isolated_dotnet_cli_home_disables_user_path_mutation(self):
        matched = []
        for directory in SCAN_DIRS:
            base = ROOT / directory
            if not base.is_dir():
                continue
            for path in sorted(base.rglob('*')):
                if path.suffix.lower() not in SCAN_SUFFIXES or not path.is_file():
                    continue
                text = path.read_text(encoding='utf-8-sig')
                if not CLI_HOME_ASSIGN.search(text):
                    continue
                rel = path.relative_to(ROOT).as_posix()
                matched.append(rel)
                self.assertRegex(
                    text,
                    DISABLE_PATH_MUTATION,
                    f'{rel} sets DOTNET_CLI_HOME without DOTNET_ADD_GLOBAL_TOOLS_TO_PATH=false',
                )
                self.assertRegex(
                    text,
                    SKIP_FIRST_TIME,
                    f'{rel} sets DOTNET_CLI_HOME without DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1',
                )
        self.assertIn('TjClient.Tests/RuntimeRegressionTests.cs', matched)
        self.assertIn('scripts/Test-AutoUpdateE2E.ps1', matched)

    def test_runtime_regression_checks_hkcu_path_is_not_polluted(self):
        source = (ROOT / 'TjClient.Tests/RuntimeRegressionTests.cs').read_text(encoding='utf-8-sig')
        self.assertIn('RegistryValueOptions.DoNotExpandEnvironmentNames', source)
        self.assertIn('HKCU\\\\Environment\\\\Path', source)


if __name__ == '__main__':
    unittest.main()
