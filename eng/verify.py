"""Run the read-only SquirrelBox verification stages."""
import argparse
import os
from pathlib import Path
import re
import subprocess

ROOT = Path(__file__).resolve().parents[1]
SOLUTION = 'SquirrelBox.slnx'


def run(command):
    subprocess.run(command, cwd=ROOT, check=True)


def version_arguments():
    versions = {os.environ[name] for name in ('INTERNAL_VERSION', 'PUBLIC_VERSION', 'PACKAGE_VERSION')
                if os.environ.get(name)}
    if not versions:
        return []
    if len(versions) != 1:
        raise ValueError('Conflicting verification versions.')
    version = versions.pop()
    if not re.fullmatch(r'(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)(?:-[0-9A-Za-z]+(?:[.-][0-9A-Za-z]+)*)?', version):
        raise ValueError('Invalid verification version.')
    return [f'-p:Version={version}', f'-p:PackageVersion={version}',
            f'-p:MinVerVersionOverride={version}', '-p:ContinuousIntegrationBuild=true']


def test(version):
    if not os.environ.get('SQUIRRELBOX_SQLSERVER'):
        raise ValueError('SQUIRRELBOX_SQLSERVER is required for the existing SQL Server tests.')
    results = ROOT / 'artifacts/test-results'
    results.mkdir(parents=True, exist_ok=False)
    run(['dotnet', 'test', SOLUTION, '--no-build', '-c', 'Release', '--verbosity', 'normal',
         '--collect:XPlat Code Coverage', '--settings', 'coverlet.runsettings',
         '--results-directory', str(results), *version])
    run(['pwsh', '-NoProfile', '-File', 'eng/coverage/Update-CoverageBadge.ps1',
         '-CoverageRoot', str(results), '-BadgePath', 'artifacts/coverage/coverage-badge.json',
         '-SummaryPath', 'artifacts/coverage/coverage.cobertura.xml',
         '-MinimumLineCoverage', '100', '-MinimumBranchCoverage', '100'])


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('stage', choices=['restore', 'build', 'test', 'analyzers'])
    stage = parser.parse_args().stage
    version = version_arguments()
    if stage == 'restore':
        run(['dotnet', 'restore', SOLUTION, '-p:NuGetAudit=true', '-p:NuGetAuditMode=all',
             '-p:NuGetAuditLevel=low', '-warnaserror:NU1900;NU1901;NU1902;NU1903;NU1904;NU1905', *version])
    elif stage == 'test':
        test(version)
    else:
        analyzers = ['--no-incremental', '-p:RunAnalyzers=true', '-p:RunAnalyzersDuringBuild=true'] if stage == 'analyzers' else []
        run(['dotnet', 'build', SOLUTION, '-c', 'Release', '--no-restore', *analyzers, *version])


if __name__ == '__main__':
    main()
