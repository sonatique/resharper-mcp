#!/usr/bin/env python3
"""Checks apply_quick_fix, format_file, generate_members and apply_suggestions on a disposable solution under git,
then removes what it created.

Needs a project folder whose files declare the namespace --namespace, in a solution open in the IDE with no unsaved
edits. The test adds a class with a missing using directive and untidy code, then fixes, formats and generates
members in it, reading the file from disk after each change.

Usage: python3 tests/live_file_tools.py --solution McpEditTest --dir <solution folder>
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
    sys.stdout.reconfigure(errors='replace')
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
    # New names each run: the IDE keeps deleted files in its project for a while.
    name = f'FileTools{int(time.time())}'
    rel = f'{args.folder}/{name}.cs'
    path = root / rel
    lines = [
        f'namespace {args.namespace}',
        '{',
        f'    public class {name}',
        '    {',
        '        private  int   _size ;',
        '        private string _name;',
        '',
        '        public string Text() => new StringBuilder().Append(_name).ToString();',
        '',
        '        public int Size() => this._size;',
        '    }',
        '}',
    ]

    def disk():
        return path.read_text(encoding='utf-8-sig')

    try:
        before = call('inspect_code', minSeverity='error', wait=60)
        path.write_text('\n'.join(lines) + '\n', encoding='utf-8')
        for _ in range(24):
            fixes = call('list_quick_fixes', filePath=rel, line=8, column=40)
            if 'ImportTypeFix' in fixes:
                break
            time.sleep(5)
        fixed = call('apply_quick_fix', filePath=rel, line=8, column=40, fixId='ImportTypeFix')
        after_fix = disk()
        formatted = call('format_file', filePath=rel)
        after_format = disk()
        generated = call('generate_members', symbolName=name, kind='constructor')
        after_generate = disk()
        ids = call('apply_suggestions', filePath=rel)
        dry = call('apply_suggestions', filePath=rel, inspectionIds='ArrangeThisQualifier', dryRun=True)
        after_dry = disk()
        suggested = call('apply_suggestions', filePath=rel, inspectionIds='ArrangeThisQualifier')
        after_suggest = disk()
        after = call('inspect_code', minSeverity='error', wait=60)
    except BaseException:
        print(*seen, sep='\n')
        raise
    finally:
        # Visual Studio may open a changed file in an editor up to 6 s after the change, with a modal error if it is gone.
        time.sleep(10)
        for _ in range(2):
            path.unlink(missing_ok=True)
            subprocess.run(['git', '-C', args.dir, 'checkout', '--', '.'], check=True)
            # The IDE may still write what it changed a few seconds later.
            time.sleep(10)

    cases = [
        ('the quick-fix imports the type and is saved', '"applied": true' in fixed and 'using System.Text;' in after_fix
         and '\nsaved ' in fixed),
        ('format_file tidies the file and saves it', 'private int _size;' in after_format and '\nsaved ' in formatted),
        ('generate_members adds a constructor and saves it', f'public {name}(int size, string name)' in after_generate
         and '\nsaved ' in generated),
        ('apply_suggestions lists the inspections it can fix', 'ArrangeThisQualifier' in ids),
        ('a dry run changes nothing', 'dry run' in dry and after_dry == after_generate),
        ('apply_suggestions applies one inspection and saves it', 'applied 1 fix type' in suggested
         and 'this.' not in after_suggest and '\nsaved ' in suggested),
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
