#!/usr/bin/env python3
"""Checks move_into_matching_files on a disposable solution under git, then removes what it created.

Needs a project folder whose files declare the namespace --namespace, in a solution open in the IDE with no unsaved
edits. The test adds a file with two classes and a file named after no class in it, then moves the classes into matching files.

Usage: python3 tests/live_move_into_matching_files.py --solution McpEditTest --dir <solution folder>
           --folder McpEditTest --namespace McpEditTest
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
    parser.add_argument('--folder', required=True, help='Project folder, relative to --dir')
    parser.add_argument('--namespace', required=True, help='The namespace of that folder')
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

    root = pathlib.Path(args.dir)
    folder = root / args.folder
    # New names each run: the IDE keeps deleted files in its project for a while.
    run = int(time.time())
    first, second, right = f'MmFirst{run}', f'MmSecond{run}', f'MmRight{run}'
    mixed, wrong = folder / f'{first}.cs', folder / f'MmWrong{run}.cs'
    mixed.write_text('\n'.join([
        'using System.Text;',
        '',
        f'namespace {args.namespace}',
        '{',
        f'    public class {first}',
        '    {',
        f'        public {second} Next = new {second}();',
        '    }',
        '',
        f'    public class {second}',
        '    {',
        '        public string Show() => new StringBuilder().ToString();',
        '    }',
        '}',
    ]) + '\n', encoding='utf-8')
    wrong.write_text('\n'.join([
        f'namespace {args.namespace}',
        '{',
        f'    public class {right} {{ }}',
        '}',
    ]) + '\n', encoding='utf-8')

    def files():
        return sorted(p.name for p in folder.glob(f'*{run}*.cs'))

    created = files()
    try:
        for _ in range(24):
            dry = call('move_into_matching_files', scope=[str(mixed), str(wrong)], dryRun=True)
            if 'move into matching files' in dry:
                break
            time.sleep(5)
        before = call('inspect_code', minSeverity='error', wait=60)
        after_dry = files()
        none = call('move_into_matching_files', scope=['NoSuchProject'])
        moved = call('move_into_matching_files', scope=[str(mixed), str(wrong)])
        time.sleep(3)
        after_move = files()
        first_text = mixed.read_text(encoding='utf-8-sig')
        second_path = folder / f'{second}.cs'
        second_text = second_path.read_text(encoding='utf-8-sig') if second_path.exists() else ''
        again = call('move_into_matching_files', scope=[str(mixed), str(second_path), str(folder / f'{right}.cs')])
        after = call('inspect_code', minSeverity='error', wait=60)
    except BaseException:
        print(*seen, sep='\n')
        raise
    finally:
        # Visual Studio may open a changed file in an editor up to 6 s after the change, with a modal error if it is gone.
        time.sleep(10)
        for _ in range(2):
            for p in folder.glob(f'*{run}*.cs'):
                p.unlink(missing_ok=True)
            subprocess.run(['git', '-C', args.dir, 'checkout', '--', '.'], check=True)
            # The IDE may still write what it changed a few seconds later.
            time.sleep(10)

    cases = [
        ('dry run lists the moves and changes nothing', 'dry run: nothing changed' in dry and second in dry
         and right in dry and after_dry == created),
        ('an unknown scope is refused', 'is not a project, folder or file' in none),
        ('each class gets a file of its name', 'moved.' in moved
         and after_move == sorted([f'{first}.cs', f'{second}.cs', f'{right}.cs'])),
        ('the moved class keeps its usings', f'public class {second}' in second_text and 'using System.Text;' in second_text
         and f'class {second}' not in first_text),
        ('nothing is left to move', 'already in a file of its name' in again),
        ('the changes add no compile error', after.splitlines()[0].split('minSeverity error')[1]
         == before.splitlines()[0].split('minSeverity error')[1]),
    ]
    failures = 0
    for label, ok in cases:
        failures += not ok
        print(f"{'ok  ' if ok else 'FAIL'} {label}")
    if failures:
        print(*seen, sep='\n')
        print(after_move)
    sys.exit(1 if failures else 0)


if __name__ == '__main__':
    main()
