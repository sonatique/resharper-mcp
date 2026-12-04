#!/usr/bin/env python3
"""Checks inline_class on a disposable solution under git, then removes what it created.

Needs a project folder whose files declare the namespace --namespace, in a solution open in the IDE with no unsaved
edits. The test adds a class in its own file and a class holding it in a field, then inlines the first into the second.

Usage: python3 tests/live_inline_class.py --solution McpEditTest --dir <solution folder>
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
    order, pricing = f'IcOrder{run}', f'IcPricing{run}'
    path, pricing_path = folder / f'{order}.cs', folder / f'{pricing}.cs'
    path.write_text('\n'.join([
        f'namespace {args.namespace}',
        '{',
        f'    public class {order}',
        '    {',
        f'        private readonly {pricing} _pricing = new {pricing}();',
        '',
        '        public int Total(int count) => _pricing.Price(count);',
        '    }',
        '}',
    ]) + '\n', encoding='utf-8')
    pricing_path.write_text('\n'.join([
        f'namespace {args.namespace}',
        '{',
        f'    public class {pricing}',
        '    {',
        '        public int Rate = 3;',
        '',
        '        public int Price(int count) => count * Rate;',
        '    }',
        '}',
    ]) + '\n', encoding='utf-8')
    clean = path.read_text(encoding='utf-8-sig')

    try:
        before = call('inspect_code', minSeverity='error', wait=60)
        for _ in range(24):
            dry = call('inline_class', symbolName=f'{order}._pricing', dryRun=True)
            if 'inline class' in dry:
                break
            time.sleep(5)
        time.sleep(3)
        after_dry = path.read_text(encoding='utf-8-sig'), pricing_path.exists()
        method = call('inline_class', symbolName=f'{order}.Total')
        inlined = call('inline_class', symbolName=f'{order}._pricing')
        time.sleep(3)
        text = path.read_text(encoding='utf-8-sig')
        left = pricing_path.read_text(encoding='utf-8-sig') if pricing_path.exists() else ''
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
        ('dry run changes nothing', 'dry run: nothing changed' in dry and f'inline class {args.namespace}.{pricing}' in dry
         and after_dry == (clean, True)),
        ('a method is refused', 'is not a field or property' in method),
        ('the members move into the holder', 'inlined.' in inlined and 'int Price(int count)' in text
         and 'Rate' in text and '_pricing' not in text and pricing not in text),
        ('the class is deleted from its file', 'class' not in left),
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
