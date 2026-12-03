#!/usr/bin/env python3
"""Checks extract_interface on a disposable solution under git, then removes what it created.

Needs a project folder whose files declare the namespace --namespace, in a solution open in the IDE with no unsaved
edits. The test adds a class and a class using it, then extracts interfaces from the first, to a new file or to the
same file, or is refused.

Usage: python3 tests/live_extract_interface.py --solution McpEditTest --dir <solution folder>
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
    shape, user, named = f'ExtractShape{run}', f'ExtractUser{run}', f'INamed{run}'
    path = root / args.folder / f'{shape}.cs'
    new = root / args.folder / f'I{shape}.cs'
    lines = [
        f'namespace {args.namespace}',
        '{',
        f'    public class {shape}',
        '    {',
        '        private int _size = 2;',
        '',
        '        public int Area() => _size * _size;',
        '',
        '        public int Area(int scale) => Area() * scale;',
        '',
        '        public string Name => "shape";',
        '',
        '        public static int Count() => 0;',
        '',
        '        internal int Hidden() => 1;',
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
            dry = call('extract_interface', symbolName=shape, dryRun=True)
            if 'extract interface' in dry:
                break
            time.sleep(5)
        after_dry = path.read_text(encoding='utf-8-sig')
        new_after_dry = new.exists()
        invalid = call('extract_interface', symbolName=shape, interfaceName='1Bad')
        missing = call('extract_interface', symbolName=shape, members=['Missing'])
        taken = call('extract_interface', symbolName=shape, interfaceName=user)
        extracted = call('extract_interface', symbolName=shape)
        same = call('extract_interface', symbolName=shape, interfaceName=named, members=['Name'], sameFile=True)
        again = call('extract_interface', symbolName=shape)
        text = path.read_text(encoding='utf-8-sig')
        interface = new.read_text(encoding='utf-8-sig') if new.exists() else ''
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
        ('dry run lists the public instance members and changes nothing', 'dry run: nothing changed' in dry
         and '  Area  ' in dry and '  Name  ' in dry and 'Count' not in dry and 'Hidden' not in dry
         and after_dry == clean and not new_after_dry),
        ('an invalid name is refused', 'is not a valid interface name' in invalid),
        ('a member the type does not have is refused', 'is not among the members' in missing and 'Area' in missing),
        ('a name the namespace has is a conflict', 'conflicts (' in taken and 'not extracted' in taken),
        ('the interface goes to a new file and the type implements it', 'extracted.' in extracted
         and f'interface I{shape}' in interface and 'int Area();' in interface and 'int Area(int scale);' in interface
         and 'string Name { get; }' in interface and 'Count' not in interface and f'I{shape}' in text),
        ('with sameFile, the interface goes to the file of the type', 'extracted.' in same
         and f'interface {named}' in text and named in text[text.index(f'class {shape}'):]),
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
