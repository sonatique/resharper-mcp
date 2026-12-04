#!/usr/bin/env python3
"""Checks transform_parameters on a disposable solution under git, then removes what it created.

Needs a project folder whose files declare the namespace --namespace, in a solution open in the IDE with no unsaved
edits. The test adds a class whose methods and constructor take several parameters, and their callers, then
replaces the parameters with a new type, or is refused.

Usage: python3 tests/live_transform_parameters.py --solution McpEditTest --dir <solution folder>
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
    ship, user = f'TpShip{run}', f'TpUser{run}'
    path = folder / f'{ship}.cs'
    lines = [
        f'namespace {args.namespace}',
        '{',
        f'    public class {ship}',
        '    {',
        f'        public {ship}(string name, int size) {{ Name = name + size; }}',
        '',
        '        public string Name;',
        '',
        '        public string Send(string to, int count, bool fast) => to + count + fast;',
        '',
        '        public int Area(int width, int height) => width * height;',
        '',
        '        public void Grow(ref int size, int by) => size += by;',
        '    }',
        '',
        f'    public class {user}',
        '    {',
        f'        public string Use() => new {ship}("a", 1).Send("b", 2, true) + new {ship}("c", 3).Area(4, 5);',
        '    }',
        '}',
    ]
    path.write_text('\n'.join(lines) + '\n', encoding='utf-8')
    clean = path.read_text(encoding='utf-8-sig')
    existing = set(folder.glob('*.cs'))

    try:
        before = call('inspect_code', minSeverity='error', wait=60)
        for _ in range(24):
            dry = call('transform_parameters', symbolName=f'{ship}.Send', dryRun=True)
            if 'transform parameters' in dry:
                break
            time.sleep(5)
        after_dry = path.read_text(encoding='utf-8-sig')
        unknown = call('transform_parameters', symbolName=f'{ship}.Send', parameters=['nope'])
        bad = call('transform_parameters', symbolName=f'{ship}.Send', **{'as': 'struct'})
        byref = call('transform_parameters', symbolName=f'{ship}.Grow', parameters=['size', 'by'])
        taken = call('transform_parameters', symbolName=f'{ship}.Area', className=user, dryRun=True)
        field = call('transform_parameters', symbolName=f'{ship}.Name')
        sent = call('transform_parameters', symbolName=f'{ship}.Send', parameters=['to', 'count'])
        area = call('transform_parameters', symbolName=f'{ship}.Area', **{'as': 'record'})
        # Earlier changes move the constructor.
        at = next(i for i, l in enumerate(path.read_text(encoding='utf-8-sig').splitlines(), 1) if f'public {ship}(' in l)
        built = call('transform_parameters', filePath=str(path), line=at, column=16)
        text = path.read_text(encoding='utf-8-sig')
        added = [file for file in folder.glob('*.cs') if file not in existing]
        new = ''.join(file.read_text(encoding='utf-8-sig') for file in added)
        after = call('inspect_code', minSeverity='error', wait=60)
    except BaseException:
        print(*seen, sep='\n')
        raise
    finally:
        # Visual Studio may open a changed file in an editor up to 6 s after the change, with a modal error if it is gone.
        time.sleep(10)
        for _ in range(2):
            for file in [path, *(file for file in folder.glob('*.cs') if file not in existing)]:
                file.unlink(missing_ok=True)
            subprocess.run(['git', '-C', args.dir, 'checkout', '--', '.'], check=True)
            # The IDE may still write what it changed a few seconds later.
            time.sleep(10)

    both = text + new
    cases = [
        ('dry run names the parameters and changes nothing', 'dry run: nothing changed' in dry
         and 'to, count, fast into class SendParameters' in dry and after_dry == clean),
        ('an unknown parameter is refused', "has no parameter 'nope'" in unknown),
        ('an unknown kind is refused', "'as' must be one of" in bad),
        ('a ref parameter is refused', "'size' is not passed by value" in byref),
        ('a class name in use is not taken', 'transformed' not in taken and ('conflicts' in taken or 'error' in taken)),
        ('a field is refused', 'is not a method or constructor' in field),
        ('two parameters go into a new class', 'transformed.' in sent and 'class SendParameters' in both
         and 'Send(SendParameters' in text and 'bool fast' in text),
        ('parameters become a record', 'transformed.' in area and 'record AreaParameters' in both and 'Area(AreaParameters' in text),
        ('a constructor gets a type named after its class', 'transformed.' in built and f'class {ship}Parameters' in both),
        ('the changes add no compile error', after.splitlines()[0].split('minSeverity error')[1]
         == before.splitlines()[0].split('minSeverity error')[1]),
    ]
    failures = 0
    for label, ok in cases:
        failures += not ok
        print(f"{'ok  ' if ok else 'FAIL'} {label}")
    if failures:
        print(*seen, sep='\n')
        print(text, new, sep='\n-----\n')
    sys.exit(1 if failures else 0)


if __name__ == '__main__':
    main()
