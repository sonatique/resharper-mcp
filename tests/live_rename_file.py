#!/usr/bin/env python3
"""Checks rename_file on a disposable solution under git, then removes what it created.

Needs a project folder whose files declare the namespace --namespace, in a solution open in the IDE with no unsaved
edits. The test adds files with a class each, one used by the other, then renames them.

Usage: python3 tests/live_rename_file.py --solution McpEditTest --dir <solution folder>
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
    old, new, user, keep, kept = f'RfOld{run}', f'RfNew{run}', f'RfUser{run}', f'RfKeep{run}', f'RfKept{run}'
    for name, body_line in ((old, '        public int Value = 1;'),
                            (user, f'        public int Use() => new {old}().Value;'),
                            (keep, '')):
        (folder / f'{name}.cs').write_text('\n'.join([
            f'namespace {args.namespace}',
            '{',
            f'    public class {name}',
            '    {',
            body_line,
            '    }',
            '}',
        ]) + '\n', encoding='utf-8')

    def files():
        return sorted(p.name for p in folder.glob(f'*{run}*.cs'))

    created = files()
    try:
        for _ in range(24):
            dry = call('rename_file', filePath=str(folder / f'{old}.cs'), name=new, dryRun=True)
            if 'rename file' in dry:
                break
            time.sleep(5)
        before = call('inspect_code', minSeverity='error', wait=60)
        time.sleep(3)
        after_dry = files()
        taken = call('rename_file', filePath=str(folder / f'{old}.cs'), name=f'{user}.cs')
        renamed = call('rename_file', filePath=str(folder / f'{old}.cs'), name=new)
        only_file = call('rename_file', filePath=str(folder / f'{keep}.cs'), name=kept)
        time.sleep(3)
        after_files = files()
        new_text = (folder / f'{new}.cs').read_text(encoding='utf-8-sig') if (folder / f'{new}.cs').exists() else ''
        user_text = (folder / f'{user}.cs').read_text(encoding='utf-8-sig')
        kept_text = (folder / f'{kept}.cs').read_text(encoding='utf-8-sig') if (folder / f'{kept}.cs').exists() else ''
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
        ('dry run changes nothing', 'dry run: nothing changed' in dry and after_dry == created),
        ('a taken name is refused', 'already exists' in taken),
        ('the file is renamed, its type is not', 'renamed.' in renamed and f'public class {old}' in new_text
         and f'new {old}()' in user_text),
        ('another file is renamed', 'renamed.' in only_file and f'public class {keep}' in kept_text),
        ('the files are as expected', after_files == sorted([f'{new}.cs', f'{user}.cs', f'{kept}.cs'])),
        ('the changes add no compile error', after.splitlines()[0].split('minSeverity error')[1]
         == before.splitlines()[0].split('minSeverity error')[1]),
    ]
    failures = 0
    for label, ok in cases:
        failures += not ok
        print(f"{'ok  ' if ok else 'FAIL'} {label}")
    if failures:
        print(*seen, sep='\n')
        print(after_files, new_text, user_text, kept_text, sep='\n')
    sys.exit(1 if failures else 0)


if __name__ == '__main__':
    main()
