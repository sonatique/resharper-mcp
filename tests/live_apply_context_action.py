#!/usr/bin/env python3
"""Checks apply_context_action on a disposable solution under git, then removes what it created.

Needs a project folder whose files declare the namespace --namespace, in a solution open in the IDE with no unsaved
edits. The test adds a file with a type alias, then introduces and inlines type aliases through context actions.

Usage: python3 tests/live_apply_context_action.py --solution McpEditTest --dir <solution folder>
           --folder McpEditTest --namespace McpEditTest
"""
import argparse
import json
import re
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
    name, alias = f'CaAlias{run}', f'CaNames{run}'
    path = folder / f'{name}.cs'
    path.write_text('\n'.join([
        'using System.Collections.Generic;',
        f'using {alias} = System.Collections.Generic.List<string>;',
        '',
        f'namespace {args.namespace}',
        '{',
        f'    public class {name}',
        '    {',
        '        public List<int> Numbers() => new List<int>();',
        f'        public {alias} Names() => new {alias}();',
        '    }',
        '}',
    ]) + '\n', encoding='utf-8')

    def text():
        return path.read_text(encoding='utf-8-sig')

    created = text()
    try:
        for _ in range(24):
            on_alias = call('apply_context_action', filePath=str(path), line=2, column=8)
            if 'InlineUsingAliasAction' in on_alias:
                break
            time.sleep(5)
        before = call('inspect_code', minSeverity='error', wait=60)
        on_method = call('apply_context_action', filePath=str(path), line=8, column=26)
        unknown = call('apply_context_action', filePath=str(path), line=2, column=8, action='NoSuchAction')
        after_unknown = text()
        introduced = call('apply_context_action', filePath=str(path), line=8, column=16, endLine=8, endColumn=25,
                          action='IntroduceTypeAliasAction')
        time.sleep(3)
        after_introduce = text()
        inlined = call('apply_context_action', filePath=str(path), line=2, column=8, action='Inline type alias')
        time.sleep(3)
        after_inline = text()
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
        ('the actions at a position are listed', 'InlineUsingAliasAction: Inline type alias' in on_alias
         and 'UseTypeAliasAction' in on_alias),
        ('actions that open a dialog are left out', 'BodyExpressionToStatementAction' in on_method
         and '…' not in on_method and 'Change signature' not in on_method),
        ('an unknown action is refused', f'No context action' in unknown and after_unknown == created),
        # The alias gets ReSharper's suggested name.
        ('a type alias is introduced on a selection', 'applied.' in introduced
         and re.search(r'using (\w+) = List<int>;[\s\S]*public \1 Numbers\(\) => new \1\(\);', after_introduce) is not None),
        ('a type alias is inlined', 'applied.' in inlined and alias not in after_inline
         and 'public List<string> Names() => new List<string>();' in after_inline),
        ('the changes add no compile error', after.splitlines()[0].split('minSeverity error')[1]
         == before.splitlines()[0].split('minSeverity error')[1]),
    ]
    failures = 0
    for label, ok in cases:
        failures += not ok
        print(f"{'ok  ' if ok else 'FAIL'} {label}")
    if failures:
        print(*seen, sep='\n')
        print(after_introduce, after_inline, sep='\n')
    sys.exit(1 if failures else 0)


if __name__ == '__main__':
    main()
