#!/usr/bin/env python3
"""Checks extract_class on a disposable solution under git, then removes what it created.

Needs a project folder whose files declare the namespace --namespace, in a solution open in the IDE with no unsaved
edits. The test adds a class with an address in it and a class using it, then extracts the address into a
new class, or is refused.

Usage: python3 tests/live_extract_class.py --solution McpEditTest --dir <solution folder>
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
    # New names each run: the IDE keeps deleted files in its project for a while.
    run = int(time.time())
    order, user, part, kept = f'EcOrder{run}', f'EcUser{run}', f'EcAddress{run}', f'EcPart{run}'
    path = root / args.folder / f'{order}.cs'
    created = [root / args.folder / f'{part}.cs', root / args.folder / f'{kept}.cs']
    lines = [
        f'namespace {args.namespace}',
        '{',
        f'    public class {order}',
        '    {',
        '        private string _street = "Main";',
        '',
        '        private string _city = "Town";',
        '',
        '        public int Total;',
        '',
        '        public string Address() => _street + " " + _city;',
        '',
        '        public string Label() => Address() + Total;',
        '',
        '        public string Short() => _city;',
        '    }',
        '',
        f'    public class {user}',
        '    {',
        f'        public string Use({order} o) => o.Address() + o.Label() + o.Short();',
        '    }',
        '}',
    ]
    path.write_text('\n'.join(lines) + '\n', encoding='utf-8')
    clean = path.read_text(encoding='utf-8-sig')

    try:
        before = call('inspect_code', minSeverity='error', wait=60)
        for _ in range(24):
            dry = call('extract_class', symbolName=order, members=['_street', '_city', 'Address'], className=part, dryRun=True)
            if 'extract class' in dry:
                break
            time.sleep(5)
        after_dry = path.read_text(encoding='utf-8-sig')
        unknown = call('extract_class', symbolName=order, members=['Nope'], className=part)
        taken = call('extract_class', symbolName=order, members=['Total'], className=order)
        none = call('extract_class', symbolName=order, members=[])
        extracted = call('extract_class', symbolName=order, members=['_street', '_city', 'Address'], className=part,
                         fieldName='address')
        delegated = call('extract_class', symbolName=order, delegateMembers=['Label'], members=['Total'], className=kept)
        text = path.read_text(encoding='utf-8-sig')
        new = created[0].read_text(encoding='utf-8-sig') if created[0].exists() else ''
        new2 = created[1].read_text(encoding='utf-8-sig') if created[1].exists() else ''
        after = call('inspect_code', minSeverity='error', wait=60)
    except BaseException:
        print(*seen, sep='\n')
        raise
    finally:
        # Visual Studio may open a changed file in an editor up to 6 s after the change, with a modal error if it is gone.
        time.sleep(10)
        for _ in range(2):
            for file in [path, *created]:
                file.unlink(missing_ok=True)
            subprocess.run(['git', '-C', args.dir, 'checkout', '--', '.'], check=True)
            # The IDE may still write what it changed a few seconds later.
            time.sleep(10)

    cases = [
        ('dry run names the new file and changes nothing', 'dry run: nothing changed' in dry
         and f'{part}.cs' in dry and 'to new file' in dry and after_dry == clean
         and not created[0].exists()),
        ('an unknown member is refused', "'Nope' is not among" in unknown),
        ('a file that exists is refused', 'already exists' in taken),
        ('no member is refused', 'error' in none),
        ('the members move to the new class in its own file', 'extracted.' in extracted and f'class {part}' in new
         and 'Address()' in new and '_street' not in text and f'{part} address' in text),
        ('a delegating member stays', 'extracted.' in delegated and 'string Label()' in text and 'Label()' in new2),
        ('the changes add no compile error', after.splitlines()[0].split('minSeverity error')[1]
         == before.splitlines()[0].split('minSeverity error')[1]),
    ]
    failures = 0
    for label, ok in cases:
        failures += not ok
        print(f"{'ok  ' if ok else 'FAIL'} {label}")
    if failures:
        print(*seen, sep='\n')
        print(text, new, new2, sep='\n-----\n')
    sys.exit(1 if failures else 0)


if __name__ == '__main__':
    main()
