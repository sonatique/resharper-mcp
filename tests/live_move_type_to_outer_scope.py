#!/usr/bin/env python3
"""Checks move_type_to_outer_scope on a disposable solution under git, then removes what it created.

Needs a project folder whose files declare the namespace --namespace, in a solution open in the IDE with no unsaved
edits. The test adds a class with a nested class used inside and outside it, then moves the nested class out.

Usage: python3 tests/live_move_type_to_outer_scope.py --solution McpEditTest --dir <solution folder>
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
    order, user, taken, line_name = f'MoOrder{run}', f'MoUser{run}', f'MoTaken{run}', f'MoLine{run}'
    path = folder / f'{order}.cs'
    lines = [
        f'namespace {args.namespace}',
        '{',
        f'    public class {order}',
        '    {',
        '        public class Line',
        '        {',
        '            public int Count { get; set; }',
        '        }',
        '',
        '        public Line First { get; } = new Line();',
        '    }',
        '',
        f'    public class {taken} {{ }}',
        '',
        f'    public class {user}',
        '    {',
        f'        public int Use({order}.Line line) => line.Count + new {order}().First.Count;',
        '    }',
        '}',
    ]
    path.write_text('\n'.join(lines) + '\n', encoding='utf-8')
    clean = path.read_text(encoding='utf-8-sig')

    try:
        before = call('inspect_code', minSeverity='error', wait=60)
        for _ in range(24):
            dry = call('move_type_to_outer_scope', symbolName=f'{order}.Line', name=line_name, dryRun=True)
            if 'move type to outer scope' in dry:
                break
            time.sleep(5)
        after_dry = path.read_text(encoding='utf-8-sig')
        top = call('move_type_to_outer_scope', symbolName=order)
        clash = call('move_type_to_outer_scope', symbolName=f'{order}.Line', name=taken)
        after_clash = path.read_text(encoding='utf-8-sig')
        moved = call('move_type_to_outer_scope', symbolName=f'{order}.Line', name=line_name)
        text = path.read_text(encoding='utf-8-sig')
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
        ('dry run changes nothing', 'dry run: nothing changed' in dry and after_dry == clean),
        ('a type that is not nested is refused', 'is not a nested type' in top),
        ('a name taken in the namespace is refused', 'not moved' in clash and after_clash == clean),
        ('the nested type moves out under its new name', 'moved.' in moved and f'public class {line_name}' in text
         and 'public class Line' not in text),
        ('usages follow', f'public {line_name} First' in text and f'Use({line_name} line)' in text),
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
