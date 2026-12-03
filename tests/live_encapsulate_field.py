#!/usr/bin/env python3
"""Checks encapsulate_field on a disposable solution under git, then removes what it created.

Needs a project folder whose files declare the namespace --namespace, in a solution open in the IDE with no unsaved
edits. The test adds a class with fields and a class using them, then encapsulates the fields, or is refused.

Usage: python3 tests/live_encapsulate_field.py --solution McpEditTest --dir <solution folder>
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
    shape, user = f'EncShape{run}', f'EncUser{run}'
    path = root / args.folder / f'{shape}.cs'
    lines = [
        f'namespace {args.namespace}',
        '{',
        f'    public class {shape}',
        '    {',
        '        public int _size = 2;',
        '',
        '        public int _count;',
        '',
        '        private int _seen;',
        '',
        '        public int Seen => _seen;',
        '',
        '        public int Area() => _size * _size;',
        '    }',
        '',
        f'    public class {user}',
        '    {',
        f'        public int Use({shape} s)',
        '        {',
        '            s._size = 3;',
        '            s._count++;',
        '            return s._size + s._count + s.Seen;',
        '        }',
        '    }',
        '}',
    ]
    path.write_text('\n'.join(lines) + '\n', encoding='utf-8')
    clean = path.read_text(encoding='utf-8-sig')

    try:
        before = call('inspect_code', minSeverity='error', wait=60)
        for _ in range(24):
            dry = call('encapsulate_field', symbolName=f'{shape}._size', dryRun=True)
            if 'encapsulate field' in dry:
                break
            time.sleep(5)
        after_dry = path.read_text(encoding='utf-8-sig')
        invalid = call('encapsulate_field', symbolName=f'{shape}._size', propertyName='1Bad')
        existing = call('encapsulate_field', symbolName=f'{shape}._seen', dryRun=True)
        renamed = call('encapsulate_field', symbolName=f'{shape}._seen', propertyName='Other')
        taken = call('encapsulate_field', symbolName=f'{shape}._size', propertyName='Area')
        encapsulated = call('encapsulate_field', symbolName=f'{shape}._size', autoProperty=False)
        auto = call('encapsulate_field', symbolName=f'{shape}._count', propertyName='Count', autoProperty=True)
        text = path.read_text(encoding='utf-8-sig')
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
        ('dry run names the new property and changes nothing', 'dry run: nothing changed' in dry
         and 'property Size' in dry and after_dry == clean),
        ('an invalid name is refused', 'is not a valid property name' in invalid),
        ('a property that returns the field is used', 'with existing property Seen' in existing),
        ('another name for a field a property returns is refused', "already returned by property 'Seen'" in renamed),
        ('a name the type has is a conflict', 'conflicts (' in taken and 'not encapsulated' in taken),
        ('the property wraps the field and the usages use it', 'encapsulated.' in encapsulated
         and 'in property Size' in encapsulated and 'int _size' in text and 'int Size' in text and 's.Size = 3;' in text and 's.Size + ' in text),
        ('an auto-property replaces the field', 'encapsulated.' in auto and 'int Count { get; set; }' in text
         and '_count' not in text and 's.Count++;' in text),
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
