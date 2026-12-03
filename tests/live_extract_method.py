#!/usr/bin/env python3
"""Checks extract_method on a disposable solution under git, then removes what it created.

Needs a project folder whose files declare the namespace --namespace, in a solution open in the IDE with no unsaved
edits. The test adds a class with a method whose loop it extracts, after trying an expression, part of a line and a
name the class already has.

Usage: python3 tests/live_extract_method.py --solution McpEditTest --dir <solution folder>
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
    path = root / args.folder / f'ExtractForTest{run}.cs'
    lines = [
        f'namespace {args.namespace}',
        '{',
        f'    public class ExtractForTest{run}',
        '    {',
        '        public int Total(int[] values, int bonus)',
        '        {',
        '            var sum = 0;',
        '            foreach (var value in values)',
        '                sum += value;',
        '            sum += bonus;',
        '            return sum * 2 + values.Length;',
        '        }',
        '',
        '        public int Existing(int[] values) => values.Length;',
        '    }',
        '}',
    ]
    path.write_text('\n'.join(lines) + '\n', encoding='utf-8')
    file = str(path.relative_to(root))
    clean = path.read_text(encoding='utf-8-sig')
    column = lines[10].index('sum * 2') + 1
    try:
        before = call('inspect_code', minSeverity='error', wait=60)
        for _ in range(24):
            dry = call('extract_method', filePath=file, startLine=7, endLine=9, dryRun=True)
            if 'extract method' in dry:
                break
            time.sleep(5)
        expression = call('extract_method', filePath=file, startLine=11, endLine=11, startColumn=column,
                          endColumn=column + 6, dryRun=True)
        partial = call('extract_method', filePath=file, startLine=11, endLine=11, startColumn=column,
                       endColumn=column + 4)
        clash = call('extract_method', filePath=file, startLine=7, endLine=9, name='Existing')
        after_refusals = path.read_text(encoding='utf-8-sig')
        extracted = call('extract_method', filePath=file, startLine=7, endLine=9, name='SumOf')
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
        ('dry run shows the new method, taking the array and returning the sum, and changes nothing',
         'dry run: nothing changed' in dry and 'from the statements' in dry and 'int[] values)' in dry
         and 'return sum;' in dry),
        ('an expression selected by columns can be extracted', 'from the expression' in expression
         and 'return sum * 2;' in expression),
        ('part of an expression is refused', 'does not select whole statements or one whole expression' in partial),
        ('a name the class has with the same parameters is refused',
         "already has a method 'Existing' with the same parameters" in clash and 'not extracted' in clash
         and after_refusals == clean),
        ('the statements become a call to the new method', 'extracted: SumOf' in extracted
         and 'var sum = SumOf(values);' in text and 'int SumOf(int[] values)' in text),
        ('the extraction adds no compile error', after.splitlines()[0].split('minSeverity error')[1]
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
