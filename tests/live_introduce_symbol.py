#!/usr/bin/env python3
"""Checks introduce_symbol on a disposable solution under git, then removes what it created.

Needs a project folder whose files declare the namespace --namespace, in a solution open in the IDE with no unsaved
edits. The test adds a class with a repeated expression, a query in an expression-bodied method, a number in a method,
a method called from another class and a static method, then introduces a variable, a constant, a parameter and
fields, or is refused.

Usage: python3 tests/live_introduce_symbol.py --solution McpEditTest --dir <solution folder>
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
    probe, other = f'IntroduceForTest{run}', f'IntroduceCaller{run}'
    path = root / args.folder / f'{probe}.cs'
    lines = [
        'using System.Linq;',
        '',
        f'namespace {args.namespace}',
        '{',
        f'    public class {probe}',
        '    {',
        '        public int Area(int width, int height)',
        '        {',
        '            var total = width * height + width * height;',
        '            return total * 2;',
        '        }',
        '',
        '        public int[] Tripled(int[] items) => (from x in items select x * 3).ToArray();',
        '',
        '        public int Scaled(int value)',
        '        {',
        '            return value * 60;',
        '        }',
        '',
        '        public int Offset(int value)',
        '        {',
        '            return value + 7;',
        '        }',
        '',
        '        public int Twice(int value) => value * 2;',
        '',
        '        public static int Five(int value) => value * 5;',
        '    }',
        '',
        f'    public class {other}',
        '    {',
        f'        public int Call({probe} probe) => probe.Offset(3) + probe.Offset(4);',
        '    }',
        '}',
    ]
    path.write_text('\n'.join(lines) + '\n', encoding='utf-8')
    file = str(path.relative_to(root))
    clean = path.read_text(encoding='utf-8-sig')

    def select(needle, after=''):
        """The selection of needle in the file as it is now, on the first line holding after and needle."""
        for number, line in enumerate(path.read_text(encoding='utf-8-sig').splitlines(), 1):
            if after in line and needle in line[line.find(after):]:
                column = line.find(needle, line.find(after)) + 1
                return {'filePath': file, 'startLine': number, 'startColumn': column, 'endColumn': column + len(needle) - 1}
        raise AssertionError(f'{needle!r} not found')

    try:
        before = call('inspect_code', minSeverity='error', wait=60)
        for _ in range(24):
            dry = call('introduce_symbol', **select('width * height'), dryRun=True)
            if 'introduce variable' in dry:
                break
            time.sleep(5)
        after_dry = path.read_text(encoding='utf-8-sig')
        partial = call('introduce_symbol', **select('int width, int'))
        before_query = path.read_text(encoding='utf-8-sig')
        query = call('introduce_symbol', **select('x * 3'))
        after_query = path.read_text(encoding='utf-8-sig')
        variable = call('introduce_symbol', **select('width * height'), name='area', allOccurrences=True)
        constant = call('introduce_symbol', **select('60', 'value * '), kind='constant', name='Factor')
        before_clash = path.read_text(encoding='utf-8-sig')
        clash = call('introduce_symbol', **select('7', 'value + '), kind='parameter', name='value')
        after_clash = path.read_text(encoding='utf-8-sig')
        parameter = call('introduce_symbol', **select('7', 'value + '), kind='parameter', name='delta')
        field = call('introduce_symbol', **select('value * 2'), kind='field', name='_doubled')
        static = call('introduce_symbol', **select('value * 5'), kind='field', name='_five')
        text = path.read_text(encoding='utf-8-sig')
        after = call('inspect_code', minSeverity='error', wait=60)
    except BaseException:
        print(*seen, sep='\n')
        raise
    finally:
        path.unlink(missing_ok=True)
        subprocess.run(['git', '-C', args.dir, 'checkout', '--', '.'], check=True)
        # The IDE may still write what it changed a few seconds later.
        time.sleep(10)
        path.unlink(missing_ok=True)
        subprocess.run(['git', '-C', args.dir, 'checkout', '--', '.'], check=True)

    cases = [
        ('dry run names the variable and changes nothing', 'dry run: would introduce variable' in dry
         and after_dry == clean),
        ('a selection that is not one expression is refused', 'does not select one whole expression' in partial),
        # ReSharper's change here cuts text from the next member; should it ever succeed, the compile check covers it.
        ('a change ReSharper writes wrongly is rolled back', 'introduced variable' in query
         or ('so it was rolled back' in query and after_query == before_query)),
        ('a variable replaces every occurrence', "introduced variable 'area' for 2 occurrences" in variable
         and 'var area = width * height;' in text and 'var total = area + area;' in text),
        ('a constant replaces the number', 'introduced constant' in constant and 'private const int Factor = 60;' in text
         and 'return value * Factor;' in text),
        ('a parameter name in use refuses the change', 'conflicts (1)' in clash and 'not introduced' in clash
         and after_clash == before_clash),
        ('a parameter is passed by every call', "introduced parameter 'delta' in 'Offset'" in parameter
         and 'public int Offset(int value, int delta)' in text and 'return value + delta;' in text
         and 'probe.Offset(3, 7) + probe.Offset(4, 7)' in text),
        ('a field is assigned where the expression was', 'introduced field' in field and 'private int _doubled;' in text
         and '_doubled = value * 2;' in text),
        ('a field used by a static method is static', 'introduced field' in static
         and 'private static int _five;' in text and '_five = value * 5;' in text),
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
