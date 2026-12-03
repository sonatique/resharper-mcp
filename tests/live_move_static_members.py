#!/usr/bin/env python3
"""Checks move_static_members on a disposable solution under git, then removes what it created.

Needs a project folder whose files declare the namespace --namespace, in a solution open in the IDE with no unsaved
edits. The test adds a static class whose public method uses a private field, a target class and a file that calls
the method, then moves the method alone (a conflict) and with the field.

Usage: python3 tests/live_move_static_members.py --solution McpEditTest --dir <solution folder>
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

    def call(name, **arguments):
        request = urllib.request.Request(
            f'http://127.0.0.1:{args.port}/',
            json.dumps({
                'jsonrpc': '2.0', 'id': 1, 'method': 'tools/call',
                'params': {'name': name, 'arguments': dict(arguments, solutionName=args.solution)},
            }).encode(),
            {'Content-Type': 'application/json'},
        )
        with urllib.request.urlopen(request, timeout=200) as response:
            text = json.load(response)['result']['content'][0]['text']
        seen.append(f'{name} {json.dumps(arguments)}\n{text}')
        return text

    def texts():
        return [path.read_text(encoding='utf-8-sig') for path in files]

    def write(path, text):
        path.write_text(f'namespace {args.namespace}\n{{\n{text}\n}}\n', encoding='utf-8')

    root = pathlib.Path(args.dir)
    # New names each run: the IDE keeps deleted files in its project for a while.
    run = int(time.time())
    source, target, user = f'StaticFrom{run}', f'StaticTo{run}', f'StaticUser{run}'
    files = [root / args.folder / f'{name}.cs' for name in (source, target, user)]
    write(files[0], f'    public static class {source}\n    {{\n        private static int _count;\n\n'
                    f'        public static int Next() => ++_count;\n    }}')
    write(files[1], f'    public class {target}\n    {{\n        public int Instance() => 1;\n    }}')
    write(files[2], f'    public class {user}\n    {{\n        public int Use() => {source}.Next();\n    }}')
    clean = texts()
    try:
        before = call('inspect_code', minSeverity='error', wait=60)
        for _ in range(24):
            dry = call('move_static_members', symbolName=f'{source}.Next', targetType=target, dryRun=True)
            if 'move to' in dry:
                break
            time.sleep(5)
        after_dry = texts()
        refused = call('move_static_members', symbolName=f'{source}.Next', targetType=target)
        after_refused = texts()
        same = call('move_static_members', symbolName=f'{source}.Next', targetType=source)
        instance = call('move_static_members', symbolName=f'{target}.Instance', targetType=source)
        moved = call('move_static_members', symbols=[f'{source}.Next', f'{source}._count'], targetType=target)
        source_text, target_text, user_text = texts()
        after = call('inspect_code', minSeverity='error', wait=60)
    except BaseException:
        print(*seen, sep='\n')
        raise
    finally:
        for path in files:
            path.unlink(missing_ok=True)
        subprocess.run(['git', '-C', args.dir, 'checkout', '--', '.'], check=True)
        # The IDE may still write what it changed a few seconds later.
        time.sleep(10)
        for path in files:
            path.unlink(missing_ok=True)
        subprocess.run(['git', '-C', args.dir, 'checkout', '--', '.'], check=True)

    cases = [
        ('dry run lists the target, the member and the field it would lose, and changes nothing',
         'dry run: nothing changed' in dry and f'move to {args.namespace}.{target}' in dry and '.Next' in dry
         and 'conflicts (1)' in dry and '_count' in dry and after_dry == clean),
        ('the conflict refuses the move', 'not moved: resolve the conflicts' in refused and after_refused == clean),
        ('the type that declares the members is refused as target', 'cannot take the members' in same),
        ('an instance member is refused', 'cannot be moved' in instance),
        ('the method and its field move together, and the caller goes through the target', 'moved.' in moved
         and 'Next' not in source_text and 'Next()' in target_text and '_count' in target_text
         and f'{target}.Next()' in user_text),
        ('the move adds no compile error', after.splitlines()[0].split('minSeverity error')[1]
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
