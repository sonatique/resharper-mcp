#!/usr/bin/env python3
"""Checks move_to_file on a disposable solution under git, then restores its files with git checkout.

Needs a type that shares its file with other types, and a type alone in its file, in a solution open in the IDE with
no unsaved edits. The test moves the first to a new file and renames the file of the second, then removes the new files.

Usage: python3 tests/live_move_to_file.py --solution McpEditTest --dir <solution folder>
           --type McpEditTest.Circle --alone McpEditTest.Review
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
    parser.add_argument('--type', required=True, help='Type declared in a file with other types')
    parser.add_argument('--alone', required=True, help='Type alone in its file')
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

    def status():
        return subprocess.run(['git', '-C', args.dir, 'status', '--porcelain', '--untracked-files=all', '--', '*.cs', '*.csproj', ':!*/obj/*'],
                              capture_output=True, text=True).stdout.split('\n')

    def declared(path, name):
        return path.exists() and f'class {name}' in path.read_text(encoding='utf-8-sig')

    def located(text):
        return root / text.split('  ')[1].rsplit(':', 1)[0]

    root = pathlib.Path(args.dir)
    short, alone = args.type.rsplit('.', 1)[1], args.alone.rsplit('.', 1)[1]
    # New names each run: the IDE keeps a deleted file in its project for a while.
    run = int(time.time())
    created = []
    clean = status()

    try:
        before = call('inspect_code', minSeverity='error', wait=60)
        dry = call('move_to_file', symbolName=args.type, dryRun=True)
        after_dry = status()
        source = located(dry)
        own = call('move_to_file', symbolName=args.alone)
        alone_file = root / json.loads(own)['error'].split("'")[3]
        taken = call('move_to_file', symbolName=args.type, fileName=alone_file.name)
        path_refused = call('move_to_file', symbolName=args.type, fileName='a/b.cs')
        new_file = source.parent / f'{short}{run}{source.suffix}'
        created.append(new_file)
        moved = call('move_to_file', symbolName=args.type, fileName=new_file.stem)
        after = call('inspect_code', minSeverity='error', wait=60)
        renamed_file = alone_file.parent / f'{alone}{run}{alone_file.suffix}'
        created.append(renamed_file)
        renamed = call('move_to_file', symbolName=args.alone, fileName=renamed_file.name)
        results = [declared(new_file, short), declared(source, short), declared(renamed_file, alone), alone_file.exists()]
    except BaseException:
        print(*seen, sep='\n')
        raise
    finally:
        subprocess.run(['git', '-C', args.dir, 'checkout', '--', '.'], check=True)
        for path in created:
            path.unlink(missing_ok=True)
        # The IDE may still write what it changed a few seconds later.
        time.sleep(10)
        subprocess.run(['git', '-C', args.dir, 'checkout', '--', '.'], check=True)

    in_new, in_source, in_renamed, alone_left = results
    cases = [
        ('dry run names the new file after the type and changes nothing', 'dry run: nothing changed' in dry
         and 'to new file' in dry and f'{short}{source.suffix}' in dry and after_dry == clean),
        ('a file name the folder already has is refused', 'already exists' in taken),
        ('a path is refused', 'not a file name' in path_refused),
        ('a type alone in its file named after it is refused', 'already in' in own),
        ('the type moves to the new file and leaves the old one', 'moved.' in moved and in_new and not in_source),
        ('the move adds no compile error', after.splitlines()[0].split('minSeverity error')[1]
         == before.splitlines()[0].split('minSeverity error')[1]),
        ('the file of a type alone in it is renamed', 'is renamed to' in renamed and 'moved.' in renamed
         and in_renamed and not alone_left),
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
