#!/usr/bin/env python3
"""Checks remove_unused_references on a disposable solution under git, then restores the project file.

Needs a project, in a solution open in the IDE, whose code does not use Newtonsoft.Json, with that package in the local
NuGet cache. The test adds it to the project file, then removes it with the tool.

Usage: python3 tests/live_remove_unused_references.py --solution McpEditTest --dir <solution folder>
           --project McpEditTest/McpEditTest.csproj
"""
import argparse
import json
import pathlib
import subprocess
import sys
import time
import urllib.request


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--port', type=int, default=23741)
    parser.add_argument('--solution', required=True)
    parser.add_argument('--dir', required=True, help='Solution folder, under git')
    parser.add_argument('--project', required=True, help='Project file, relative to --dir')
    args = parser.parse_args()
    seen = []

    def call(tool, **arguments):
        request = urllib.request.Request(
            f'http://127.0.0.1:{args.port}/',
            json.dumps({
                'jsonrpc': '2.0', 'id': 1, 'method': 'tools/call',
                'params': {'name': tool, 'arguments': dict(arguments, solutionName=args.solution)},
            }).encode(),
            {'Content-Type': 'application/json'},
        )
        with urllib.request.urlopen(request, timeout=200) as response:
            text = json.load(response)['result']['content'][0]['text']
        seen.append(f'{tool} {json.dumps(arguments)}\n{text}')
        return text

    project = pathlib.Path(args.dir) / args.project
    name = project.stem
    original = project.read_text(encoding='utf-8-sig')
    project.write_text(original.replace(
        '</Project>', '  <ItemGroup><PackageReference Include="Newtonsoft.Json" Version="13.0.3" /></ItemGroup>\n</Project>'),
        encoding='utf-8')
    subprocess.run(['dotnet', 'restore', str(project)], check=True, capture_output=True)
    try:
        for _ in range(24):
            dry = call('remove_unused_references', projects=[name], dryRun=True)
            if 'package Newtonsoft.Json' in dry:
                break
            time.sleep(5)
        after_dry = project.read_text(encoding='utf-8-sig')
        unknown = call('remove_unused_references', projects=['NoSuchProject'])
        not_listed = call('remove_unused_references', projects=[name], references=['NoSuchReference'])
        removed = call('remove_unused_references', projects=[name], references=['newtonsoft.json'])
        time.sleep(3)
        after = project.read_text(encoding='utf-8-sig')
        again = call('remove_unused_references', projects=[name], dryRun=True)
    except BaseException:
        print(*seen, sep='\n')
        raise
    finally:
        subprocess.run(['git', '-C', args.dir, 'checkout', '--', '.'], check=True)

    cases = [
        ('the unused package is listed', f'{name}: package Newtonsoft.Json' in dry),
        ('dry run changes nothing', 'dry run: nothing changed' in dry and 'Newtonsoft.Json' in after_dry),
        ('an unknown project is refused', 'No project named' in unknown),
        ('a name not listed is refused', 'not in the list: NoSuchReference' in not_listed),
        ('the package is removed from the project file', 'removed 1.' in removed and 'Newtonsoft.Json' not in after),
        ('nothing is left to remove', 'package Newtonsoft.Json' not in again),
    ]
    failures = 0
    for label, ok in cases:
        failures += not ok
        print(f"{'ok  ' if ok else 'FAIL'} {label}")
    if failures:
        print(*seen, sep='\n')
        print(after)
    sys.exit(1 if failures else 0)


if __name__ == '__main__':
    main()
