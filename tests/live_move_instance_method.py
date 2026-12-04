#!/usr/bin/env python3
"""Checks move_instance_method on a disposable solution under git, then removes what it created.

Needs a project folder whose files declare the namespace --namespace, in a solution open in the IDE with no unsaved
edits. The test adds a class, a class of instance methods taking it and a class calling them, then moves those methods
to it, or is refused.

Usage: python3 tests/live_move_instance_method.py --solution McpEditTest --dir <solution folder>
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
    shape, calc, user, face = f'MimShape{run}', f'MimCalc{run}', f'MimUser{run}', f'IMimFace{run}'
    path = root / args.folder / f'{shape}.cs'
    lines = [
        f'namespace {args.namespace}',
        '{',
        f'    public class {shape}',
        '    {',
        '        public int Size = 2;',
        '',
        '        public int Scale(int k) => k;',
        '    }',
        '',
        f'    public interface {face}',
        '    {',
        f'        int Get({shape} s);',
        '    }',
        '',
        f'    public class {calc} : {face}',
        '    {',
        '        private int _factor = 3;',
        '',
        '        public int Factor { get; } = 3;',
        '',
        f'        public {shape} Main = new {shape}();',
        '',
        f'        public int Area({shape} s, int k) => s.Size * s.Size * k * Factor;',
        '',
        '        public static int Twice(int x) => x * 2;',
        '',
        f'        public int Scale({shape} s, int k) => k * 2;',
        '',
        '        public int Grow() => Main.Size + 1;',
        '',
        f'        public int Priv({shape} s) => s.Size * _factor;',
        '',
        f'        public virtual int Virt({shape} s) {{ return s.Size; }}',
        '',
        f'        public virtual int Short({shape} s) => s.Size;',
        '',
        '        public int Wide(int k) => Main.Size * k * Factor;',
        '',
        f'        public int Get({shape} s) {{ return s.Size; }}',
        '    }',
        '',
        f'    public class {user}',
        '    {',
        f'        public int Use({calc} c, {shape} s) => c.Area(s, 2) + {calc}.Twice(1) + c.Scale(s, 3) + c.Grow() + c.Virt(s) + c.Get(s) + c.Priv(s) + c.Short(s) + c.Wide(2);',
        '    }',
        '}',
    ]
    path.write_text('\n'.join(lines) + '\n', encoding='utf-8')
    clean = path.read_text(encoding='utf-8-sig')

    try:
        before = call('inspect_code', minSeverity='error', wait=60)
        for _ in range(24):
            dry = call('move_instance_method', symbolName=f'{calc}.Area', dryRun=True)
            if 'move instance method' in dry:
                break
            time.sleep(5)
        after_dry = path.read_text(encoding='utf-8-sig')
        twice = call('move_instance_method', symbolName=f'{calc}.Twice')
        wrong = call('move_instance_method', symbolName=f'{calc}.Area', target='k')
        private = call('move_instance_method', symbolName=f'{calc}.Priv', force=True)
        taken = call('move_instance_method', symbolName=f'{calc}.Scale')
        area = call('move_instance_method', symbolName=f'{calc}.Area')
        grow = call('move_instance_method', symbolName=f'{calc}.Grow', target='Main')
        virt = call('move_instance_method', symbolName=f'{calc}.Virt')
        face_impl = call('move_instance_method', symbolName=f'{calc}.Get')
        short = call('move_instance_method', symbolName=f'{calc}.Short')
        wide = call('move_instance_method', symbolName=f'{calc}.Wide')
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

    shape_class = text[text.index(f'class {shape}'):text.index(f'interface {face}')] if f'interface {face}' in text else ''
    calc_class = text[text.index(f'class {calc}'):text.index(f'class {user}')] if f'class {user}' in text else ''
    cases = [
        ('dry run names the target and changes nothing', 'dry run: nothing changed' in dry
         and f'to {args.namespace}.{shape}, the type of parameter s' in dry and after_dry == clean),
        ('a static method is refused', 'is not available' in twice),
        ('a name that is not a target is refused', "'k' cannot receive" in wrong and 'pass one of s' in wrong),
        ('a virtual method is refused', 'can be overridden' in virt and 'can be overridden' in short),
        ('an interface implementation is refused', 'implements another member' in face_impl),
        ('a member of that signature in the target type is a conflict', 'conflicts (' in taken and 'not moved' in taken),
        ('the method moves to the type of the parameter', 'moved.' in area and 'int Area(' in shape_class
         and 'int Area(' not in calc_class),
        ('a non-public field it uses is wrapped in a property', 'Field will be encapsulated' in private
         and 'moved.' in private and 'int Priv(' in shape_class),
        ('a field can be the target', 'moved.' in grow and 'the type of field Main' in grow and 'int Grow(' in shape_class),
        ('a method moved to a field gets the old type as an argument', 'moved.' in wide and 'c.Main.Wide(2, c)' in text),
        ('the changes add no compile error', after.splitlines()[0].split('minSeverity error')[1]
         == before.splitlines()[0].split('minSeverity error')[1]),
    ]
    failures = 0
    for label, ok in cases:
        failures += not ok
        print(f"{'ok  ' if ok else 'FAIL'} {label}")
    if failures:
        print(*seen, sep='\n')
        print(text)
    sys.exit(1 if failures else 0)


if __name__ == '__main__':
    main()
