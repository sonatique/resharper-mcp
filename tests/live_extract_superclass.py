#!/usr/bin/env python3
"""Checks extract_superclass on a disposable solution under git, then removes what it created.

Needs a project folder whose files declare the namespace --namespace, in a solution open in the IDE with no unsaved
edits. The test adds a class and a class using it, then extracts superclasses from them, to a new file or to the
same file, or is refused.

Usage: python3 tests/live_extract_superclass.py --solution McpEditTest --dir <solution folder>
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
    shape, user, named = f'SuperShape{run}', f'SuperUser{run}', f'Named{run}'
    path = root / args.folder / f'{shape}.cs'
    new = root / args.folder / f'{shape}Base.cs'
    lines = [
        f'namespace {args.namespace}',
        '{',
        f'    public class {shape}',
        '    {',
        '        protected int _size = 2;',
        '',
        '        public int Area() => _size * _size;',
        '',
        '        public int Area(int scale) => Area() * scale;',
        '',
        '        public string Name => "shape";',
        '',
        '        public static int Count() => 0;',
        '    }',
        '',
        f'    public class {user}',
        '    {',
        f'        public int Use({shape} s) => s.Area() + s.Name.Length;',
        '    }',
        '}',
    ]
    path.write_text('\n'.join(lines) + '\n', encoding='utf-8')
    clean = path.read_text(encoding='utf-8-sig')

    try:
        before = call('inspect_code', minSeverity='error', wait=60)
        for _ in range(24):
            dry = call('extract_superclass', symbolName=shape, members=['_size', 'Area'], dryRun=True)
            if 'extract superclass' in dry:
                break
            time.sleep(5)
        after_dry = path.read_text(encoding='utf-8-sig')
        new_after_dry = new.exists()
        invalid = call('extract_superclass', symbolName=shape, className='1Bad')
        missing = call('extract_superclass', symbolName=shape, members=['Missing'])
        static = call('extract_superclass', symbolName=shape, abstractMembers=['Count'])
        taken = call('extract_superclass', symbolName=shape, className=user)
        extracted = call('extract_superclass', symbolName=shape, members=['_size', 'Area'], abstractMembers=['Name'])
        same = call('extract_superclass', symbolName=user, className=named, members=['Use'], sameFile=True)
        again = call('extract_superclass', symbolName=shape)
        text = path.read_text(encoding='utf-8-sig')
        base = new.read_text(encoding='utf-8-sig') if new.exists() else ''
        after = call('inspect_code', minSeverity='error', wait=60)
    except BaseException:
        print(*seen, sep='\n')
        raise
    finally:
        # Visual Studio may open a changed file in an editor up to 6 s after the change, with a modal error if it is gone.
        time.sleep(10)
        for _ in range(2):
            path.unlink(missing_ok=True)
            new.unlink(missing_ok=True)
            subprocess.run(['git', '-C', args.dir, 'checkout', '--', '.'], check=True)
            # The IDE may still write what it changed a few seconds later.
            time.sleep(10)

    cases = [
        ('dry run lists the members, names the new file and changes nothing', 'dry run: nothing changed' in dry
         and '  Area  ' in dry and '  _size  ' in dry and f'{shape}Base.cs' in dry
         and after_dry == clean and not new_after_dry),
        ('an invalid name is refused', 'is not a valid class name' in invalid),
        ('a member the class does not have is refused', 'is not among the members' in missing and 'Area' in missing),
        ('a static member cannot be made abstract', 'cannot be made abstract' in static),
        ('a name the namespace has is a conflict', 'conflicts (' in taken and 'not extracted' in taken),
        ('the members move to a new base class, which declares the abstract one', 'extracted.' in extracted
         and f'class {shape}Base' in base and '_size' in base and 'int Area()' in base and 'int Area(int scale)' in base
         and 'abstract string Name' in base and f'{shape}Base' in text and 'override string Name' in text
         and 'int Area()' not in text),
        ('with sameFile, the new class goes to the file of the class', 'extracted.' in same
         and f'class {named}' in text and f'{user} : {named}' in text),
        ('a file of that name is refused', 'already exists' in again),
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
