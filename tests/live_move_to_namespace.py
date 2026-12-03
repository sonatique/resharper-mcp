#!/usr/bin/env python3
"""Checks move_to_namespace on a disposable solution under git, then restores its files with git checkout.

Needs a type used from a file of the same namespace, in a solution open in the IDE with no unsaved edits. The test
adds a file next to the user declaring a type of the same name in another namespace, and removes it at the end.

Usage: python3 tests/live_move_to_namespace.py --solution McpEditTest --dir <solution folder>
           --type McpEditTest.Greeter --user McpEditTest/Caller.cs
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
    parser.add_argument('--type', required=True, help='Fully qualified type with a user in another file')
    parser.add_argument('--user', required=True, help='File using the type, relative to --dir')
    args = parser.parse_args()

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
            return json.load(response)['result']['content'][0]['text']

    def changed():
        return subprocess.run(['git', '-C', args.dir, 'diff', '--name-only', '--', '*.cs'],
                              capture_output=True, text=True).stdout.split()

    namespace, short = args.type.rsplit('.', 1)
    target = f'{namespace}.Moved'
    clash_file = pathlib.Path(args.dir, args.user).parent / 'ClashForMoveTest.cs'
    # The IDE may still be indexing what an earlier test changed.
    for _ in range(24):
        dry = call('move_to_namespace', symbolName=args.type, namespace=target, dryRun=True)
        if 'move of' in dry:
            break
        time.sleep(5)
    before = call('inspect_code', minSeverity='error', wait=60)
    invalid = call('move_to_namespace', symbolName=args.type, namespace='Not..Valid')
    same = call('move_to_namespace', symbolName=args.type, namespace=namespace)

    clash_file.write_text(f'namespace {namespace}.Clash\n{{\n    public class {short}\n    {{\n    }}\n}}\n', encoding='utf-8')
    try:
        for _ in range(12):
            if f'{namespace}.Clash' in call('search_symbol', query=short):
                break
            time.sleep(5)
        clash = call('move_to_namespace', symbolName=args.type, namespace=f'{namespace}.Clash')
        after_clash = changed()
    finally:
        clash_file.unlink()

    try:
        moved = call('move_to_namespace', symbolName=args.type, namespace=target)
        after_move = changed()
        user = pathlib.Path(args.dir, args.user).read_text(encoding='utf-8-sig')
        after = call('inspect_code', minSeverity='error', wait=60)
    finally:
        subprocess.run(['git', '-C', args.dir, 'checkout', '--', '*.cs'], check=True)

    cases = [
        ('dry run changes nothing', 'dry run: nothing changed' in dry),
        ('an invalid name is refused', 'not a valid namespace name' in invalid),
        ('the current namespace is refused', 'is already in namespace' in same),
        ('a type of the same name in the target is a conflict', 'already has a type' in clash
         and 'not moved' in clash and after_clash == []),
        ('the move is saved and the user gets a using directive', 'moved.' in moved and '\nsaved ' in moved
         and len(after_move) == 2 and f'using {target};' in user),
        ('the move adds no compile error', after.splitlines()[0].split('minSeverity error')[1]
         == before.splitlines()[0].split('minSeverity error')[1]),
    ]
    failures = 0
    for label, ok in cases:
        failures += not ok
        print(f"{'ok  ' if ok else 'FAIL'} {label}")
    if failures:
        print(dry, invalid, same, clash, moved, after, sep='\n')
    sys.exit(1 if failures else 0)


if __name__ == '__main__':
    main()
