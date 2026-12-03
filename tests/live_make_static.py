#!/usr/bin/env python3
"""Checks make_static on a disposable solution under git, then removes what it created.

Needs a project folder whose files declare the namespace --namespace, in a solution open in the IDE with no unsaved
edits. The test adds a class and a class using it, then makes its members static, or is refused.

Usage: python3 tests/live_make_static.py --solution McpEditTest --dir <solution folder>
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
    shape, user = f'StatShape{run}', f'StatUser{run}'
    path = root / args.folder / f'{shape}.cs'
    lines = [
        f'namespace {args.namespace}',
        '{',
        f'    public class {shape}',
        '    {',
        '        private int _size = 2;',
        '',
        '        public int Area() => _size * _size;',
        '',
        '        public int Twice(int x) => x * 2;',
        '',
        '        public int Scaled(int k) => Area() * k;',
        '',
        '        public virtual int Virt() => 1;',
        '',
        '        public int Size => _size;',
        '',
        '        public int Unit => 1;',
        '    }',
        '',
        f'    public class {user}',
        '    {',
        f'        public int Use({shape} s) => s.Twice(3) + s.Area() + s.Scaled(2) + s.Virt() + s.Size + s.Unit;',
        '    }',
        '}',
    ]
    path.write_text('\n'.join(lines) + '\n', encoding='utf-8')
    clean = path.read_text(encoding='utf-8-sig')

    try:
        before = call('inspect_code', minSeverity='error', wait=60)
        for _ in range(24):
            dry = call('make_static', symbolName=f'{shape}.Twice', dryRun=True)
            if 'make static' in dry:
                break
            time.sleep(5)
        after_dry = path.read_text(encoding='utf-8-sig')
        virtual = call('make_static', symbolName=f'{shape}.Virt')
        bogus = call('make_static', symbolName=f'{shape}.Twice', option='bogus')
        invalid = call('make_static', symbolName=f'{shape}.Scaled', thisParameterName='1x')
        offered = call('make_static', symbolName=f'{shape}.Twice', option='addParameters')
        values = call('make_static', symbolName=f'{shape}.Area', option='addParameters', dryRun=True)
        prop_option = call('make_static', symbolName=f'{shape}.Size', option='addThis')
        twice = call('make_static', symbolName=f'{shape}.Twice')
        scaled = call('make_static', symbolName=f'{shape}.Scaled', thisParameterName='shape')
        unit = call('make_static', symbolName=f'{shape}.Unit')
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
        ('dry run of a method that uses no instance adds no parameter and changes nothing',
         'dry run: nothing changed' in dry and '  no parameters' in dry and after_dry == clean),
        ('a virtual method is refused', 'is not available' in virtual),
        ('an unknown option is refused', 'is not an option' in bogus),
        ('an invalid parameter name is refused', 'is not a valid parameter name' in invalid),
        ('an option ReSharper does not offer is refused', 'does not offer' in offered),
        ('parameters can replace the instance values the body uses', 'a parameter for each instance value' in values
         and 'dry run: nothing changed' in values),
        ('a property takes no option', 'made static as is' in prop_option),
        ('a method becomes static and its callers call it on the type', 'made static.' in twice
         and 'public static int Twice(int x)' in text and f'{shape}.Twice(3)' in text),
        ('a parameter replaces this', 'made static.' in scaled and 'parameter shape replaces' in scaled
         and f'static int Scaled({shape} shape, int k)' in text and 'shape.Area()' in text and f'{shape}.Scaled(s, 2)' in text),
        ('a property becomes static', 'made static.' in unit and 'public static int Unit' in text and f'{shape}.Unit' in text),
        ('the changes add no compile error', after.splitlines()[0].split('minSeverity error')[1]
         == before.splitlines()[0].split('minSeverity error')[1]),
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
