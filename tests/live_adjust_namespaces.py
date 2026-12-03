#!/usr/bin/env python3
"""Checks adjust_namespaces on a disposable solution under git, then removes what it created.

Needs a project folder whose files declare the namespace --namespace, in a solution open in the IDE with no unsaved
edits. The test adds a subfolder with a file whose namespace does not match it and one part of a partial class whose
other part stays outside, then adjusts the subfolder (a conflict) and the file alone.

Usage: python3 tests/live_adjust_namespaces.py --solution McpEditTest --dir <solution folder>
           --folder McpEditTest --namespace McpEditTest
"""
import argparse
import json
import pathlib
import shutil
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

    def call(name, **arguments):
        request = urllib.request.Request(
            f'http://127.0.0.1:{args.port}/',
            json.dumps({
                'jsonrpc': '2.0', 'id': 1, 'method': 'tools/call',
                'params': {'name': name, 'arguments': dict(arguments, solutionName=args.solution)},
            }).encode(),
            {'Content-Type': 'application/json'},
        )
        with urllib.request.urlopen(request, timeout=200) as response:
            text = json.load(response)['result']['content'][0]['text']
        seen.append(f'{name} {json.dumps(arguments)}\n{text}')
        return text

    def texts():
        return [(root / path).read_text(encoding='utf-8-sig') for path in (moved, part, other)] + [
            subprocess.run(['git', '-C', args.dir, 'diff', '--', '.', ':!*/obj/*'], capture_output=True, text=True).stdout]

    def write(path, text):
        path.write_text(f'namespace {args.namespace}\n{{\n{text}\n}}\n', encoding='utf-8')

    root = pathlib.Path(args.dir)
    # New names each run: the IDE keeps deleted files in its project for a while.
    run = int(time.time())
    sub = pathlib.Path(args.folder) / f'AdjustForTest{run}'
    moved, part, other = sub / 'Moved.cs', sub / 'Part.cs', pathlib.Path(args.folder) / f'PartOther{run}.cs'
    expected = f'{args.namespace}.{sub.name}'
    (root / sub).mkdir()
    write(root / moved, f'    public class MovedForAdjust{run}\n    {{\n    }}')
    write(root / part, f'    public partial class PartForAdjust{run}\n    {{\n    }}')
    write(root / other, f'    public partial class PartForAdjust{run}\n    {{\n        public MovedForAdjust{run} Moved;\n    }}')
    clean = texts()
    try:
        before = call('inspect_code', minSeverity='error', wait=60)
        for _ in range(24):
            dry = call('adjust_namespaces', scope=[str(sub)], dryRun=True)
            if 'Part.cs' in dry and 'index still building' not in dry:
                break
            time.sleep(5)
        after_dry = texts()
        refused = call('adjust_namespaces', scope=[str(sub)])
        after_refused = texts()
        changed = call('adjust_namespaces', scope=[str(moved)])
        moved_text = (root / moved).read_text(encoding='utf-8-sig')
        other_text = (root / other).read_text(encoding='utf-8-sig')
        after = call('inspect_code', minSeverity='error', wait=60)
        again = call('adjust_namespaces', scope=[str(moved)])
        unknown = call('adjust_namespaces', scope=['NoSuchProjectForTest'])
    except BaseException:
        print(*seen, sep='\n')
        raise
    finally:
        shutil.rmtree(root / sub, ignore_errors=True)
        (root / other).unlink(missing_ok=True)
        subprocess.run(['git', '-C', args.dir, 'checkout', '--', '.'], check=True)
        # The IDE may still write what it changed a few seconds later.
        time.sleep(10)
        subprocess.run(['git', '-C', args.dir, 'checkout', '--', '.'], check=True)

    cases = [
        ('dry run lists both files, their new namespace and the partial conflict, and changes nothing',
         'dry run: nothing changed' in dry and f'becomes {expected}' in dry and 'Part.cs' in dry
         and 'conflicts (1)' in dry and after_dry == clean),
        ('the conflict refuses the change', 'not changed: resolve the conflicts' in refused and clean == after_refused),
        ('the file alone changes, and the other file gets a using directive', 'changed.' in changed
         and f'namespace {expected}' in moved_text and f'using {expected};' in other_text),
        ('the change adds no compile error', after.splitlines()[0].split('minSeverity error')[1]
         == before.splitlines()[0].split('minSeverity error')[1]),
        ('a scope that already matches says so', 'already match' in again),
        ('an unknown scope is refused', 'is not a project, folder or file' in unknown),
    ]
    failures = 0
    for label, ok in cases:
        failures += not ok
        print(f"{'ok  ' if ok else 'FAIL'} {label}")
    if failures:
        print(*seen, sep='\n')
    sys.exit(1 if failures else 0)


if __name__ == '__main__':
    main()
