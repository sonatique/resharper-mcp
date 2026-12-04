#!/usr/bin/env python3
"""Checks inline_parameter on a disposable solution under git, then removes what it created.

Needs a project folder whose files declare the namespace --namespace, in a solution open in the IDE with no unsaved
edits. The test adds a class whose methods take parameters, and their callers, then inlines a parameter, or is
refused.

Usage: python3 tests/live_inline_parameter.py --solution McpEditTest --dir <solution folder>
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
    calc, user, sub = f'IpCalc{run}', f'IpUser{run}', f'IpSub{run}'
    path = folder / f'{calc}.cs'
    lines = [
        f'namespace {args.namespace}',
        '{',
        f'    public class {calc}',
        '    {',
        '        public int Scale(int x, int factor) => x * factor;',
        '',
        '        public int Mixed(int a, int b) => a + b;',
        '',
        '        public int Opt(int a, int b = 5) => a - b;',
        '',
        '        public virtual int Virt(int a, int b) => a * b;',
        '',
        '        public int Many(int a, params int[] rest) => a + rest.Length;',
        '    }',
        '',
        f'    public class {sub} : {calc}',
        '    {',
        '        public override int Virt(int a, int b) => a - b;',
        '    }',
        '',
        f'    public class {user}',
        '    {',
        f'        public int Use({calc} c) => c.Scale(2, 10) + c.Scale(3, 10) + c.Mixed(1, 1) + c.Mixed(1, 2) + c.Opt(1)'
        '+ c.Virt(1, 2) + c.Many(1, 2);',
        '    }',
        '}',
    ]
    path.write_text('\n'.join(lines) + '\n', encoding='utf-8')
    clean = path.read_text(encoding='utf-8-sig')

    try:
        before = call('inspect_code', minSeverity='error', wait=60)
        for _ in range(24):
            dry = call('inline_parameter', symbolName=f'{calc}.Scale', parameter='factor', dryRun=True)
            if 'inline parameter' in dry:
                break
            time.sleep(5)
        after_dry = path.read_text(encoding='utf-8-sig')
        missing = call('inline_parameter', symbolName=f'{calc}.Scale')
        unknown = call('inline_parameter', symbolName=f'{calc}.Scale', parameter='nope')
        many = call('inline_parameter', symbolName=f'{calc}.Many', parameter='a')
        mixed = call('inline_parameter', symbolName=f'{calc}.Mixed', parameter='b')
        scaled = call('inline_parameter', symbolName=f'{calc}.Scale', parameter='factor')
        at = next(i for i, l in enumerate(path.read_text(encoding='utf-8-sig').splitlines(), 1) if 'int Opt(' in l)
        col = path.read_text(encoding='utf-8-sig').splitlines()[at - 1].index('int b') + 5
        virt = call('inline_parameter', symbolName=f'{sub}.Virt', parameter='b')
        opt = call('inline_parameter', filePath=str(path), line=at, column=col)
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

    flat = ' '.join(text.split())
    cases = [
        ('dry run names the value and changes nothing', 'dry run: nothing changed' in dry
         and 'value: 10' in dry and after_dry == clean),
        ('a method without parameter is refused', "in 'parameter'" in missing),
        ('an unknown parameter is refused', "has no parameter 'nope'" in unknown),
        ('a params method is refused', 'not available' in many),
        ('calls passing different values are refused', 'pass different values' in mixed and 'int Mixed(int a, int b)' in text),
        ('an override and its base both lose the parameter', 'inlined.' in virt and 'virtual int Virt(int a) => a * 2' in text
         and 'override int Virt(int a) => a - 2' in text and 'c.Virt(1)' in flat),
        ('the value moves into the body', 'inlined.' in scaled and 'int Scale(int x)' in text
         and 'c.Scale(2)' in flat and 'c.Scale(3)' in flat),
        ('a default value moves into the body', 'inlined.' in opt and 'int Opt(int a)' in text and 'c.Opt(1)' in flat),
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
