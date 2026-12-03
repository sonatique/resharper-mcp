#!/usr/bin/env python3
"""Checks make_non_static on a disposable solution under git, then removes what it created.

Needs a project folder whose files declare the namespace --namespace, in a solution open in the IDE with no unsaved
edits. The test adds a class, a class of static methods taking it and a class calling them, then makes those methods
non-static, or is refused.

Usage: python3 tests/live_make_non_static.py --solution McpEditTest --dir <solution folder>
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
    # New names each run: the IDE keeps deleted files in its project for a while.
    run = int(time.time())
    shape, util, user = f'NsShape{run}', f'NsUtil{run}', f'NsUser{run}'
    path = root / args.folder / f'{shape}.cs'
    lines = [
        f'namespace {args.namespace}',
        '{',
        f'    public class {shape}',
        '    {',
        '        public int Size = 2;',
        '',
        '        public int Scale(int k) => k;',
        '    }',
        '',
        f'    public static class {util}',
        '    {',
        f'        public static int Area({shape} s, int k) => s.Size * s.Size * k;',
        '',
        '        public static int Twice(int x) => x * 2;',
        '',
        f'        public static int Sum({shape} a, {shape} b) => a.Size + b.Size;',
        '',
        f'        public static int Scale({shape} s, int k) => k * 2;',
        '    }',
        '',
        f'    public class {user}',
        '    {',
        f'        public int Use({shape} s) => {util}.Area(s, 2) + {util}.Twice(1) + {util}.Sum(s, s) + {util}.Scale(s, 3);',
        '    }',
        '}',
    ]
    path.write_text('\n'.join(lines) + '\n', encoding='utf-8')
    clean = path.read_text(encoding='utf-8-sig')

    try:
        before = call('inspect_code', minSeverity='error', wait=60)
        for _ in range(24):
            dry = call('make_non_static', symbolName=f'{util}.Area', dryRun=True)
            if 'make non-static' in dry:
                break
            time.sleep(5)
        after_dry = path.read_text(encoding='utf-8-sig')
        twice = call('make_non_static', symbolName=f'{util}.Twice')
        wrong = call('make_non_static', symbolName=f'{util}.Area', thisParameter='k')
        taken = call('make_non_static', symbolName=f'{util}.Scale')
        area = call('make_non_static', symbolName=f'{util}.Area')
        total = call('make_non_static', symbolName=f'{util}.Sum', thisParameter='b')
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

    shape_class = text[text.index(f'class {shape}'):text.index(f'class {util}')] if f'class {util}' in text else ''
    cases = [
        ('dry run names the parameter and the target type and changes nothing', 'dry run: nothing changed' in dry
         and "parameter s becomes 'this'" in dry and f'moves to {args.namespace}.{shape}' in dry and after_dry == clean),
        ('a method without a parameter of a source type is refused', 'is not available' in twice),
        ('a parameter that cannot become this is refused', "'k' cannot become 'this'" in wrong and 'pass one of s.' in wrong),
        ('a member of that signature in the target type is a conflict', 'conflicts (' in taken and 'not made non-static' in taken),
        ('the method moves to the type of the parameter', 'made non-static.' in area and 'int Area(int k)' in shape_class
         and 's.Area(2)' in text and f'{util}.Area' not in text),
        ('the chosen parameter becomes this', 'made non-static.' in total and f'int Sum({shape} a)' in shape_class
         and 's.Sum(s)' in text),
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
