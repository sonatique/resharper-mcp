#!/usr/bin/env python3
"""Checks safe_delete_folder on a disposable solution under git, then removes what it created.

Needs a project folder whose files declare the namespace --namespace, in a solution open in the IDE with no unsaved
edits. The test adds a folder whose class is used elsewhere and one whose class is not, then deletes them.

Usage: python3 tests/live_safe_delete_folder.py --solution McpEditTest --dir <solution folder>
           --folder McpEditTest --namespace McpEditTest
"""
import argparse
import json
import pathlib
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
    used, free, user = folder / f'SdUsed{run}', folder / f'SdFree{run}', f'SdUser{run}'
    for directory, name in ((used, f'SdA{run}'), (free, f'SdB{run}')):
        directory.mkdir()
        (directory / f'{name}.cs').write_text('\n'.join([
            f'namespace {args.namespace}.{directory.name}',
            '{',
            f'    public class {name} {{ }}',
            '}',
        ]) + '\n', encoding='utf-8')
    (folder / f'{user}.cs').write_text('\n'.join([
        f'namespace {args.namespace}',
        '{',
        f'    public class {user}',
        '    {',
        f'        public object Make() => new {args.namespace}.SdUsed{run}.SdA{run}();',
        '    }',
        '}',
    ]) + '\n', encoding='utf-8')

    try:
        for _ in range(24):
            dry = call('safe_delete_folder', paths=[str(free)], dryRun=True)
            if 'safe delete' in dry:
                break
            time.sleep(5)
        before = call('inspect_code', minSeverity='error', wait=60)
        after_dry = free.exists()
        missing = call('safe_delete_folder', paths=[str(folder / 'NoSuchFolder')])
        refused = call('safe_delete_folder', paths=[str(used)])
        deleted = call('safe_delete_folder', paths=[str(free)])
        time.sleep(3)
        gone, kept = not free.exists(), used.exists()
        after = call('inspect_code', minSeverity='error', wait=60)
    except BaseException:
        print(*seen, sep='\n')
        raise
    finally:
        # Visual Studio may open a changed file in an editor up to 6 s after the change, with a modal error if it is gone.
        time.sleep(10)
        for _ in range(2):
            for p in folder.glob(f'*{run}*'):
                shutil.rmtree(p, ignore_errors=True) if p.is_dir() else p.unlink(missing_ok=True)
            subprocess.run(['git', '-C', args.dir, 'checkout', '--', '.'], check=True)
            # The IDE may still write what it changed a few seconds later.
            time.sleep(10)

    cases = [
        ('dry run changes nothing', 'dry run: nothing changed' in dry and after_dry),
        ('an unknown path is refused', 'is not a folder or file of a project' in missing),
        ('a folder used elsewhere is refused with the usage', 'not deleted' in refused and f'{user}.cs:5:' in refused and kept),
        ('an unused folder is deleted from disk', 'deleted.' in deleted and gone),
        ('the changes add no compile error', after.splitlines()[0].split('minSeverity error')[1]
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
