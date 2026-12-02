#!/usr/bin/env python3
"""Checks move_to_folder on a disposable solution under git, then restores its files with git checkout.

Needs a file declaring a type used from another file of the same namespace, in a solution open in the IDE with no
unsaved edits. The test moves the file to a new folder and back, adds a file of the same name in another folder to
check that it cannot replace the moved one, and removes what it created at the end.

Usage: python3 tests/live_move_to_folder.py --solution McpEditTest --dir <solution folder>
           --file McpEditTest/Greeter.cs --user McpEditTest/Caller.cs
"""
import argparse
import json
import pathlib
import re
import shutil
import subprocess
import sys
import time
import urllib.request


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--port', type=int, default=23741)
    parser.add_argument('--solution', required=True)
    parser.add_argument('--dir', required=True, help='Solution folder, under git')
    parser.add_argument('--file', required=True, help='File declaring a type used from --user, relative to --dir')
    parser.add_argument('--user', required=True, help='File using that type, relative to --dir')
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
            text = json.load(response)['result']['content'][0]['text']
        seen.append(f'{name} {json.dumps(arguments)}\n{text}')
        return text

    seen = []

    def status():
        return subprocess.run(['git', '-C', args.dir, 'status', '--porcelain', '--untracked-files=all', '--', '*.cs', '*.csproj', ':!*/obj/*'],
                              capture_output=True, text=True).stdout.split('\n')

    root = pathlib.Path(args.dir)
    source = pathlib.Path(args.file).parent
    name = pathlib.Path(args.file).name
    # New names each run: the IDE keeps a deleted folder in its project for a while.
    run = int(time.time())
    target = source / f'MovedForTest{run}'
    other = source / f'OtherForTest{run}'
    user = root / args.user
    original_user = user.read_text(encoding='utf-8-sig')
    namespace = re.search(r'namespace\s+([\w.]+)', (root / args.file).read_text(encoding='utf-8-sig')).group(1)
    expected = f'{namespace}.{target.name}'
    clean = status()

    before = call('inspect_code', minSeverity='error', wait=60)
    dry = call('move_to_folder', filePath=args.file, folder=str(target), dryRun=True)
    after_dry = status()
    folder_refused = call('move_to_folder', filePath=str(source), folder=str(target))
    same = call('move_to_folder', filePath=args.file, folder=str(source))
    outside = call('move_to_folder', filePath=args.file, folder='C:/NotAProjectForTest')
    try:
        moved = call('move_to_folder', filePath=args.file, folder=str(target))
        moved_text = (root / target / name).read_text(encoding='utf-8-sig') if (root / target / name).exists() else ''
        user_after = user.read_text(encoding='utf-8-sig')
        after = call('inspect_code', minSeverity='error', wait=60)

        (root / other).mkdir()
        (root / other / name).write_text('namespace ForTest\n{\n    public class SameFileNameForTest\n    {\n    }\n}\n', encoding='utf-8')
        for _ in range(24):
            clash = call('move_to_folder', filePath=str(other / name), folder=str(target), force=True)
            if 'not a file of a project' not in clash:
                break
            time.sleep(5)
        clash_kept = (root / target / name).exists() and (root / target / name).read_text(encoding='utf-8-sig') == moved_text
        (root / other / name).unlink()

        back = call('move_to_folder', filePath=str(target / name), folder=str(source))
        user_back = user.read_text(encoding='utf-8-sig')
    except BaseException:
        print(*seen, sep='\n')
        raise
    finally:
        subprocess.run(['git', '-C', args.dir, 'checkout', '--', '.'], check=True)
        for folder in (target, other):
            shutil.rmtree(root / folder, ignore_errors=True)
        # The IDE writes the emptied folder into the project file a few seconds later.
        time.sleep(10)
        subprocess.run(['git', '-C', args.dir, 'checkout', '--', '.'], check=True)

    cases = [
        ('dry run into a new folder leaves no trace', 'dry run: nothing changed' in dry and '(new folder)' in dry
         and after_dry == clean),
        ('a folder is refused', 'is a folder' in folder_refused),
        ('the current folder is refused', 'already in' in same),
        ('a folder outside every project is refused', 'not inside a project directory' in outside),
        ('the move changes the namespace and the user gets a using directive', 'moved.' in moved
         and f'namespace {expected}' in moved_text and f'using {expected};' in user_after),
        ('the move adds no compile error', after.splitlines()[0].split('minSeverity error')[1]
         == before.splitlines()[0].split('minSeverity error')[1]),
        ('a file name the target has is refused, even with force', 'already has' in clash and clash_kept),
        ('moving back restores the user and names the emptied folder', 'moved.' in back
         and user_back == original_user and 'is empty now' in back),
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
