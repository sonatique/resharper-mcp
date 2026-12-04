#!/usr/bin/env python3
"""Checks convert_using on a disposable solution under git, then removes what it created.

Needs a project folder whose files declare the namespace --namespace, in a solution open in the IDE with no unsaved
edits. The test adds two files with the same using, makes it global, then local again.

Usage: python3 tests/live_convert_using.py --solution McpEditTest --dir <solution folder>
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
    first, second, globals_name = f'CuFirst{run}', f'CuSecond{run}', f'CuGlobal{run}'
    paths = [folder / f'{first}.cs', folder / f'{second}.cs']
    for name, path in zip((first, second), paths):
        path.write_text('\n'.join([
            'using System.Text;',
            '',
            f'namespace {args.namespace}',
            '{',
            f'    public class {name}',
            '    {',
            '        public string Show() => new StringBuilder().ToString();',
            '    }',
            '}',
        ]) + '\n', encoding='utf-8')
    globals_path = folder / f'{globals_name}.cs'
    clean = [p.read_text(encoding='utf-8-sig') for p in paths]

    def errors(result):
        return int(result.splitlines()[0].split('minSeverity error: ')[1].split(' ')[0].replace('no', '0'))

    try:
        for _ in range(24):
            dry = call('convert_using', filePath=str(paths[0]), namespace='System.Text', to='global', fileName=globals_name, dryRun=True)
            if 'convert using' in dry:
                break
            time.sleep(5)
        before = call('inspect_code', minSeverity='error', wait=60)
        time.sleep(3)
        after_dry = [p.read_text(encoding='utf-8-sig') for p in paths], globals_path.exists()
        missing = call('convert_using', filePath=str(paths[0]), namespace='System.Linq', to='global')
        made_global = call('convert_using', filePath=str(paths[0]), namespace='System.Text', to='global', fileName=globals_name)
        time.sleep(3)
        global_texts = [p.read_text(encoding='utf-8-sig') for p in paths]
        globals_text = globals_path.read_text(encoding='utf-8-sig') if globals_path.exists() else ''
        middle = call('inspect_code', minSeverity='error', wait=60)
        made_local = call('convert_using', filePath=str(globals_path), namespace='System.Text', to='local')
        time.sleep(3)
        local_texts = [p.read_text(encoding='utf-8-sig') for p in paths]
        globals_after = globals_path.read_text(encoding='utf-8-sig') if globals_path.exists() else ''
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
        ('dry run changes nothing', 'dry run: nothing changed' in dry
         and after_dry == (clean, False)),
        ('a using the file lacks is refused', "has no using of 'System.Linq'" in missing),
        ('the using becomes global in the given file', 'converted.' in made_global and 'global using System.Text;' in globals_text),
        ('every file loses it', all('using System.Text;' not in text for text in global_texts)),
        ('global: no new compile error', errors(middle) <= errors(before)),
        ('back to local', 'converted.' in made_local and 'global using System.Text;' not in globals_after
         and all('using System.Text;' in text for text in local_texts)),
        ('local: no new compile error', errors(after) <= errors(before)),
    ]
    failures = 0
    for label, ok in cases:
        failures += not ok
        print(f"{'ok  ' if ok else 'FAIL'} {label}")
    if failures:
        print(*seen, sep='\n')
        print(globals_text, global_texts, local_texts, sep='\n')
    sys.exit(1 if failures else 0)


if __name__ == '__main__':
    main()
