#!/usr/bin/env python3
"""Checks safe_delete on a disposable solution under git, then restores its files with git checkout.

Needs a method used from another file and a method used nowhere, in a solution open in the IDE with no unsaved edits.

Usage: python3 tests/live_safe_delete.py --solution McpEditTest --dir <solution folder>
           --used McpEditTest.Greeter.Greet --unused McpEditTest.Greeter.Unused
"""
import argparse
import json
import pathlib
import subprocess
import sys
import urllib.request


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--port', type=int, default=23741)
    parser.add_argument('--solution', required=True)
    parser.add_argument('--dir', required=True, help='Solution folder, under git')
    parser.add_argument('--used', required=True, help='A method with usages')
    parser.add_argument('--unused', required=True, help='A method with no usages')
    args = parser.parse_args()

    def call(**arguments):
        request = urllib.request.Request(
            f'http://127.0.0.1:{args.port}/',
            json.dumps({
                'jsonrpc': '2.0', 'id': 1, 'method': 'tools/call',
                'params': {'name': 'safe_delete', 'arguments': dict(arguments, solutionName=args.solution)},
            }).encode(),
            {'Content-Type': 'application/json'},
        )
        with urllib.request.urlopen(request, timeout=130) as response:
            return json.load(response)['result']['content'][0]['text']

    def changed():
        return subprocess.run(['git', '-C', args.dir, 'diff', '--name-only', '--', '*.cs'],
                              capture_output=True, text=True).stdout.split()

    unused_name = args.unused.rsplit('.', 1)[1]
    dry = call(symbolName=args.used, dryRun=True)
    refused = call(symbolName=args.used)
    after_refusal = changed()
    deleted = call(symbolName=args.unused)
    after_delete = changed()
    declared = '\n'.join(path.read_text(encoding='utf-8-sig') for path in pathlib.Path(args.dir).rglob('*.cs')
                         if 'obj' not in path.parts and 'bin' not in path.parts)
    subprocess.run(['git', '-C', args.dir, 'checkout', '--', '*.cs'], check=True)

    cases = [
        ('dry run reports the conflict', 'conflicts (' in dry and 'dry run: nothing changed' in dry),
        ('a used method is refused and nothing changes', 'not deleted' in refused and after_refusal == []),
        ('an unused method is deleted and saved', 'deleted.' in deleted and '\nsaved ' in deleted
         and len(after_delete) == 1 and f' {unused_name}(' not in declared),
    ]
    failures = 0
    for label, ok in cases:
        failures += not ok
        print(f"{'ok  ' if ok else 'FAIL'} {label}")
    sys.exit(1 if failures else 0)


if __name__ == '__main__':
    main()
