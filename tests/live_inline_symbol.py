#!/usr/bin/env python3
"""Checks inline_symbol on a disposable solution under git, then removes what it created.

Needs a project folder whose files declare the namespace --namespace, in a solution open in the IDE with no unsaved
edits. The test adds a class with a method, a constant, a local variable and a method that reads a private field
from another class, then inlines them or is refused.

Usage: python3 tests/live_inline_symbol.py --solution McpEditTest --dir <solution folder>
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
    probe, other = f'InlineForTest{run}', f'InlineReader{run}'
    path = root / args.folder / f'{probe}.cs'
    lines = [
        f'namespace {args.namespace}',
        '{',
        f'    public class {probe}',
        '    {',
        '        private const int Factor = 3;',
        '        private int _secret = 4;',
        '',
        '        public int Twice(int value) => value * 2;',
        '',
        '        public int Secret() => _secret;',
        '',
        '        public int Use(int input)',
        '        {',
        '            var doubled = Twice(input);',
        '            return doubled + Factor;',
        '        }',
        '    }',
        '',
        f'    public class {other}',
        '    {',
        f'        public int Read({probe} probe) => probe.Secret();',
        '    }',
        '}',
    ]
    path.write_text('\n'.join(lines) + '\n', encoding='utf-8')
    file = str(path.relative_to(root))
    clean = path.read_text(encoding='utf-8-sig')
    try:
        before = call('inspect_code', minSeverity='error', wait=60)
        for _ in range(24):
            dry = call('inline_symbol', symbolName=f'{probe}.Twice', dryRun=True)
            if 'inline method' in dry:
                break
            time.sleep(5)
        after_dry = path.read_text(encoding='utf-8-sig')
        refused = call('inline_symbol', symbolName=f'{probe}.Secret')
        after_refused = path.read_text(encoding='utf-8-sig')
        parameter = call('inline_symbol', filePath=file, line=8, column=32)
        variable = call('inline_symbol', filePath=file, line=14, column=17)
        method = call('inline_symbol', symbolName=f'{probe}.Twice')
        constant = call('inline_symbol', symbolName=f'{probe}.Factor')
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
        ('dry run names the method and changes nothing', 'dry run: nothing changed' in dry
         and f'inline method {probe}.Twice' in dry and after_dry == clean),
        ('a private field the call site cannot read refuses the inline',
         'conflicts (1)' in refused and '_secret' in refused and 'not inlined: resolve the conflicts' in refused
         and after_refused == clean),
        ('a parameter is refused', 'Inline is not available for parameter' in parameter),
        ('the local variable, the method and the constant are inlined', all('inlined.' in result for result in (
            variable, method, constant)) and 'return input * 2 + 3;' in text and 'Twice' not in text
         and 'Factor' not in text),
        ('the inlines add no compile error', after.splitlines()[0].split('minSeverity error')[1]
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
