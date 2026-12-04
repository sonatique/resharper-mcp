#!/usr/bin/env python3
"""Checks invert_boolean on a disposable solution under git, then removes what it created.

Needs a project folder whose files declare the namespace --namespace, in a solution open in the IDE with no unsaved
edits. The test adds a class with boolean members and code using them, then inverts them.

Usage: python3 tests/live_invert_boolean.py --solution McpEditTest --dir <solution folder>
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
    door = f'IbDoor{run}'
    path = folder / f'{door}.cs'
    lines = [
        f'namespace {args.namespace}',
        '{',
        f'    public class {door}',
        '    {',
        '        public bool IsOpen { get; set; } = true;',
        '',
        '        public bool CanPass() => IsOpen;',
        '',
        '        public string Show(bool loud)',
        '        {',
        '            if (loud) return "OPEN";',
        '            return CanPass() ? "open" : "shut";',
        '        }',
        '',
        '        public string Run() => Show(true) + Show(IsOpen);',
        '',
        '        private bool _locked = true;',
        '',
        '        public string Lock() => _locked ? "locked" : "free";',
        '    }',
        '}',
    ]
    path.write_text('\n'.join(lines) + '\n', encoding='utf-8')
    clean = path.read_text(encoding='utf-8-sig')

    try:
        before = call('inspect_code', minSeverity='error', wait=60)
        for _ in range(24):
            dry = call('invert_boolean', symbolName=f'{door}.IsOpen', name='IsClosed', dryRun=True)
            if 'invert boolean' in dry:
                break
            time.sleep(5)
        after_dry = path.read_text(encoding='utf-8-sig')
        noname = call('invert_boolean', symbolName=f'{door}.IsOpen', name='')
        notbool = call('invert_boolean', symbolName=f'{door}.Show', name='Hide')
        prop = call('invert_boolean', symbolName=f'{door}.IsOpen', name='IsClosed')
        method = call('invert_boolean', symbolName=f'{door}.CanPass', name='IsBlocked')
        param = call('invert_boolean', name='quiet', filePath=str(path), line=9, column=lines[8].index('loud') + 1)
        field = call('invert_boolean', symbolName=f'{door}._locked', name='_unlocked')
        text = path.read_text(encoding='utf-8-sig')
        after = call('inspect_code', minSeverity='error', wait=60)
    except BaseException:
        print(*seen, sep='\n')
        raise
    finally:
        # Visual Studio may open a changed file in an editor up to 6 s after the change, with a modal error if it is gone.
        time.sleep(10)
        for _ in range(2):
            path.unlink(missing_ok=True)
            subprocess.run(['git', '-C', args.dir, 'checkout', '--', '.'], check=True)
            # The IDE may still write what it changed a few seconds later.
            time.sleep(10)

    cases = [
        ('dry run changes nothing', 'dry run: nothing changed' in dry and after_dry == clean),
        ('a missing name is refused', "Pass the new name" in noname),
        ('a non-boolean member is refused', 'not available' in notbool),
        ('a property gets the new name and the opposite value', 'inverted.' in prop
         and 'public bool IsClosed { get; set; } = false;' in text and 'IsOpen' not in text),
        ('a method returns the opposite', 'inverted.' in method and 'public bool IsBlocked() => IsClosed;' in text),
        ('a parameter is refused', 'is a parameter' in param and 'Show(bool loud)' in text),
        ('a field gets the opposite initializer', 'inverted.' in field and 'private bool _unlocked = false;' in text
         and '!_unlocked ? "locked"' in text),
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
