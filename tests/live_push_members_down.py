#!/usr/bin/env python3
"""Checks push_members_down on a disposable solution under git, then removes what it created.

Needs a project folder whose files declare the namespace --namespace, in a solution open in the IDE with no unsaved
edits. The test adds two interfaces, one inheriting the other, an abstract class with two derived classes and a class
using them, then pushes members down to the derived classes or the inheriting interface, or is refused.

Usage: python3 tests/live_push_members_down.py --solution McpEditTest --dir <solution folder>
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
    shape, polygon, base = f'IPushShape{run}', f'IPushPolygon{run}', f'PushBase{run}'
    square, circle, user = f'PushSquare{run}', f'PushCircle{run}', f'PushUser{run}'
    path = root / args.folder / f'{base}.cs'
    lines = [
        f'namespace {args.namespace}',
        '{',
        f'    public interface {shape}',
        '    {',
        '        int Sides();',
        '',
        '        int Corners();',
        '    }',
        '',
        f'    public interface {polygon} : {shape}',
        '    {',
        '    }',
        '',
        f'    public abstract class {base}',
        '    {',
        '        protected int _size = 2;',
        '',
        '        public int Area() => _size * _size;',
        '',
        '        public virtual string Name => "shape";',
        '',
        '        public int Doubled() => Area() * 2;',
        '',
        '        public int Half() => _size / 2;',
        '    }',
        '',
        f'    public class {square} : {base}',
        '    {',
        '    }',
        '',
        f'    public class {circle} : {base}',
        '    {',
        '    }',
        '',
        f'    public class {user}',
        '    {',
        f'        public int Use({base} b) => b.Doubled() + b.Name.Length;',
        '',
        f'        public int UseSquare({square} s) => s.Half();',
        '    }',
        '}',
    ]
    path.write_text('\n'.join(lines) + '\n', encoding='utf-8')
    clean = path.read_text(encoding='utf-8-sig')

    def section(text, start, end):
        """The text from the declaration of start to the declaration of end."""
        return text[text.index(start):text.index(end)]

    try:
        before = call('inspect_code', minSeverity='error', wait=60)
        for _ in range(24):
            dry = call('push_members_down', symbolName=f'{base}.Area', dryRun=True)
            if 'push down from' in dry:
                break
            time.sleep(5)
        after_dry = path.read_text(encoding='utf-8-sig')
        wrong = call('push_members_down', symbolName=f'{base}.Half', targetTypes=[user])
        field = call('push_members_down', symbolName=f'{base}._size', makeAbstract=True)
        leaf = call('push_members_down', symbolName=f'{user}.Use')
        half = call('push_members_down', symbolName=f'{base}.Half', targetTypes=[square])
        name = call('push_members_down', symbolName=f'{base}.Name', makeAbstract=True)
        corners = call('push_members_down', symbolName=f'{shape}.Corners')
        text = path.read_text(encoding='utf-8-sig')
        after = call('inspect_code', minSeverity='error', wait=60)
    except BaseException:
        print(*seen, sep='\n')
        raise
    finally:
        # Visual Studio may open a changed file in an editor up to 6 s after the change, with a modal error if it is gone.
        time.sleep(10)
        path.unlink(missing_ok=True)
        subprocess.run(['git', '-C', args.dir, 'checkout', '--', '.'], check=True)
        # The IDE may still write what it changed a few seconds later.
        time.sleep(10)
        path.unlink(missing_ok=True)
        subprocess.run(['git', '-C', args.dir, 'checkout', '--', '.'], check=True)

    in_shape = section(text, f'interface {shape}', f'interface {polygon}')
    in_polygon = section(text, f'interface {polygon}', f'class {base}')
    in_base = section(text, f'class {base}', f'class {square}')
    in_square = section(text, f'class {square}', f'class {circle}')
    in_circle = section(text, f'class {circle}', f'class {user}')
    cases = [
        ('dry run lists a usage left behind and changes nothing', 'conflicts (' in dry
         and 'dry run: nothing changed' in dry and after_dry == clean),
        ('a type that is not an inheritor is refused', 'is not a direct inheritor' in wrong and square in wrong),
        ('a field cannot be made abstract', 'cannot be made abstract' in field),
        ('a type without inheritors is refused', 'has no direct inheritor' in leaf),
        ('a member goes only to the inheritor named', 'pushed down.' in half and 'int Half() => _size / 2;' in in_square
         and 'Half' not in in_base and 'Half' not in in_circle),
        ('made abstract, the type keeps an abstract declaration and each inheritor overrides it', 'pushed down.' in name
         and 'public abstract string Name' in in_base and 'public override string Name => "shape";' in in_square
         and 'public override string Name => "shape";' in in_circle),
        ('from an interface, the inheriting interface gets the member', 'pushed down.' in corners
         and 'int Corners();' in in_polygon and 'Corners' not in in_shape),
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
