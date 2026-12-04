#!/usr/bin/env python3
"""Checks use_base_type on a disposable solution under git, then removes what it created.

Needs a project folder whose files declare the namespace --namespace, in a solution open in the IDE with no unsaved
edits. The test adds an interface, classes implementing it and code using them, then replaces the classes with
the interface where the code allows, or is refused.

Usage: python3 tests/live_use_base_type.py --solution McpEditTest --dir <solution folder>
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
    shape, other, square, circle, user = (f'IUbShape{run}', f'IUbOther{run}', f'UbSquare{run}', f'UbCircle{run}',
                                          f'UbUser{run}')
    path = folder / f'{user}.cs'
    lines = [
        f'namespace {args.namespace}',
        '{',
        f'    public interface {shape} {{ int Area(); }}',
        '',
        f'    public interface {other} {{ }}',
        '',
        f'    public class {square} : {shape}, {other}',
        '    {',
        '        public int Side = 2;',
        '',
        '        public int Area() => Side * Side;',
        '    }',
        '',
        f'    public class {circle} : {shape}',
        '    {',
        '        public int Area() => 3;',
        '    }',
        '',
        f'    public class {user}',
        '    {',
        f'        public int Use({square} s) => s.Area();',
        '',
        f'        public int Edge({square} s) => s.Side;',
        '',
        f'        public int Round({circle} c) => c.Area();',
        '',
        f'        public int Run() => Use(new {square}()) + Edge(new {square}()) + Round(new {circle}());',
        '    }',
        '}',
    ]
    path.write_text('\n'.join(lines) + '\n', encoding='utf-8')
    clean = path.read_text(encoding='utf-8-sig')

    try:
        before = call('inspect_code', minSeverity='error', wait=60)
        for _ in range(24):
            dry = call('use_base_type', symbolName=square, baseType=shape, dryRun=True)
            if 'use base type' in dry:
                break
            time.sleep(5)
        after_dry = path.read_text(encoding='utf-8-sig')
        several = call('use_base_type', symbolName=square)
        unknown = call('use_base_type', symbolName=square, baseType='Nope')
        changed = call('use_base_type', symbolName=square, baseType=shape)
        single = call('use_base_type', symbolName=circle)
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
        ('dry run names the base type and changes nothing', 'dry run: nothing changed' in dry
         and f'use base type {args.namespace}.{shape}' in dry and after_dry == clean),
        ('several base types need baseType', "Pass the base type" in several and other in several),
        ('an unknown base type is refused', "'Nope' is not a base type" in unknown),
        ('a parameter using only the interface changes', 'changed.' in changed and f'int Use({shape} s)' in text),
        ('a parameter using more stays', f'int Edge({square} s)' in text and f'new {square}()' in text),
        ('the only base type is the default', 'changed.' in single and f'int Round({shape} c)' in text),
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
