#!/usr/bin/env python3
"""Checks copy_type on a disposable solution under git, then removes what it created.

Needs a project folder whose files declare the namespace --namespace, in a solution open in the IDE with no unsaved
edits. The test adds classes, then copies one under new names, in its namespace and in another.

Usage: python3 tests/live_copy_type.py --solution McpEditTest --dir <solution folder>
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
    order, other, copy, moved = f'CtOrder{run}', f'CtOther{run}', f'CtCopy{run}', f'CtMoved{run}'
    path = folder / f'{order}.cs'
    lines = [
        'using System.Text;',
        '',
        f'namespace {args.namespace}',
        '{',
        f'    public class {order}',
        '    {',
        '        public int Total { get; set; }',
        '',
        '        public string Show() => new StringBuilder().Append(Total).ToString();',
        '    }',
        '',
        f'    public class {other} {{ }}',
        '}',
    ]
    path.write_text('\n'.join(lines) + '\n', encoding='utf-8')
    clean = path.read_text(encoding='utf-8-sig')

    def created():
        return sorted(p.name for p in folder.glob(f'*{run}*.cs') if p != path)

    try:
        before = call('inspect_code', minSeverity='error', wait=60)
        for _ in range(24):
            dry = call('copy_type', symbolName=order, name=copy, dryRun=True)
            if 'copy type' in dry:
                break
            time.sleep(5)
        time.sleep(3)
        after_dry = created()
        noname = call('copy_type', symbolName=order, name='')
        clash = call('copy_type', symbolName=order, name=other)
        copied = call('copy_type', symbolName=order, name=copy)
        elsewhere = call('copy_type', symbolName=order, name=moved, namespace=f'{args.namespace}.Copies')
        time.sleep(3)
        files = created()
        copy_text = (folder / f'{copy}.cs').read_text(encoding='utf-8-sig') if (folder / f'{copy}.cs').exists() else ''
        moved_text = (folder / f'{moved}.cs').read_text(encoding='utf-8-sig') if (folder / f'{moved}.cs').exists() else ''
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
        ('dry run names the copy and creates no file', 'dry run: nothing changed' in dry
         and f'as {args.namespace}.{copy}' in dry and after_dry == []),
        ('a missing name is refused', 'Pass the name of the copy' in noname),
        ('a name taken in the namespace is refused', 'not copied' in clash and f'class {other} {{ }}' in text
         and text.count(f'class {other}') == 1),
        ('the copy gets its own file with the usings', 'copied.' in copied and f'public class {copy}' in copy_text
         and 'using System.Text;' in copy_text and other not in copy_text),
        ('the original is unchanged', text == clean),
        ('another namespace is honored', 'copied.' in elsewhere
         and f'namespace {args.namespace}.Copies' in moved_text and f'public class {moved}' in moved_text),
        ('only the two copies are created', files == sorted([f'{copy}.cs', f'{moved}.cs'])),
        ('the changes add no compile error', after.splitlines()[0].split('minSeverity error')[1]
         == before.splitlines()[0].split('minSeverity error')[1]),
    ]
    failures = 0
    for label, ok in cases:
        failures += not ok
        print(f"{'ok  ' if ok else 'FAIL'} {label}")
    if failures:
        print(*seen, sep='\n')
        print(copy_text, moved_text, files)
    sys.exit(1 if failures else 0)


if __name__ == '__main__':
    main()
