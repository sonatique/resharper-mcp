#!/usr/bin/env python3
"""Checks change_nullability on a disposable solution under git, then removes what it created.

Needs a project folder whose files declare the namespace --namespace, in a solution open in the IDE with no unsaved
edits. The test adds an interface with a string property, implemented and read elsewhere, then makes it nullable.

Usage: python3 tests/live_change_nullability.py --solution McpEditTest --dir <solution folder>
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
    order, user, noted = f'NnOrder{run}', f'NnUser{run}', f'INnNoted{run}'
    path = folder / f'{order}.cs'
    lines = [
        '#nullable enable',
        f'namespace {args.namespace}',
        '{',
        f'    public interface {noted} {{ string Note {{ get; set; }} }}',
        '',
        f'    public class {order} : {noted}',
        '    {',
        '        public string Note { get; set; } = "";',
        '',
        '        public int Size() => 3;',
        '    }',
        '',
        f'    public class {user}',
        '    {',
        f'        public string Show({order} order)',
        '        {',
        '            string note = order.Note;',
        '            return note;',
        '        }',
        '    }',
        '}',
    ]
    path.write_text('\n'.join(lines) + '\n', encoding='utf-8')
    clean = path.read_text(encoding='utf-8-sig')

    try:
        before = call('inspect_code', minSeverity='error', wait=60)
        for _ in range(24):
            dry = call('change_nullability', symbolName=f'{noted}.Note', dryRun=True)
            if 'change nullability' in dry:
                break
            time.sleep(5)
        after_dry = path.read_text(encoding='utf-8-sig')
        value = call('change_nullability', symbolName=f'{order}.Size')
        nullable = call('change_nullability', symbolName=f'{noted}.Note')
        text = path.read_text(encoding='utf-8-sig')
        again = call('change_nullability', symbolName=f'{noted}.Note')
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
        ('dry run changes nothing', 'dry run: nothing changed' in dry and 'from string' in dry and after_dry == clean),
        ('a value type is refused', 'not available' in value),
        ('the interface member becomes nullable', 'changed.' in nullable and '{ string? Note { get; set; } }' in text),
        ('the implementation is left as it is', 'public string Note' in text),
        ('readers are left as they are', 'string note = order.Note;' in text),
        ('a nullable type is refused', 'already nullable' in again),
        ('the changes add no compile error', after.splitlines()[0].split('minSeverity error')[1]
         == before.splitlines()[0].split('minSeverity error')[1]),
    ]
    failures = 0
    for label, ok in cases:
        failures += not ok
        print(f"{'ok  ' if ok else 'FAIL'} {label}")
    if failures:
        print(*seen, sep='\n')
        print(text)
    sys.exit(1 if failures else 0)


if __name__ == '__main__':
    main()
