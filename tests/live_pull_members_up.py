#!/usr/bin/env python3
"""Checks pull_members_up on a disposable solution under git, then removes what it created.

Needs a project folder whose files declare the namespace --namespace, in a solution open in the IDE with no unsaved
edits. The test adds an interface, an abstract class implementing it and a class deriving from that, then pulls the
class's members up to the abstract class or the interface, or is refused.

Usage: python3 tests/live_pull_members_up.py --solution McpEditTest --dir <solution folder>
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
    shape, base, square, user = f'IPullShape{run}', f'PullBase{run}', f'PullSquare{run}', f'PullUser{run}'
    path = root / args.folder / f'{square}.cs'
    lines = [
        f'namespace {args.namespace}',
        '{',
        f'    public interface {shape}',
        '    {',
        '        int Sides();',
        '    }',
        '',
        f'    public abstract class {base} : {shape}',
        '    {',
        '        public abstract int Sides();',
        '    }',
        '',
        f'    public class {square} : {base}',
        '    {',
        '        private int _size = 2;',
        '',
        '        public override int Sides() => 4;',
        '',
        '        public int Area() => _size * _size;',
        '',
        '        public int Perimeter() => Sides() * _size;',
        '',
        '        public string Name => "square";',
        '',
        '        public int Diagonal() => _size * 3 / 2;',
        '    }',
        '',
        f'    public class {user}',
        '    {',
        f'        public int Use({square} s) => s.Area() + s.Perimeter() + s.Diagonal() + s.Name.Length;',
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
            dry = call('pull_members_up', symbolName=f'{square}.Area', targetType=base, dryRun=True)
            if 'pull up to' in dry:
                break
            time.sleep(5)
        after_dry = path.read_text(encoding='utf-8-sig')
        wrong = call('pull_members_up', symbolName=f'{square}.Area', targetType=user)
        field = call('pull_members_up', symbolName=f'{square}._size', targetType=base, makeAbstract=True)
        name = call('pull_members_up', symbolName=f'{square}.Name', targetType=base)
        abstract = call('pull_members_up', symbolName=f'{square}.Perimeter', targetType=base, makeAbstract=True)
        interface = call('pull_members_up', symbolName=f'{square}.Diagonal', targetType=shape)
        together = call('pull_members_up', symbols=[f'{square}.Area', f'{square}._size'], targetType=base)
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

    in_shape = section(text, f'interface {shape}', f'class {base}')
    in_base = section(text, f'class {base}', f'class {square}')
    in_square = section(text, f'class {square}', f'class {user}')
    cases = [
        ('dry run lists a member left behind and changes nothing', 'will not be accessible' in dry
         and 'dry run: nothing changed' in dry and after_dry == clean),
        ('a type that is not a base type is refused', 'is not a base type' in wrong and base in wrong),
        ('a field cannot be made abstract', 'cannot be made abstract' in field),
        ('a property moves to the base class', 'pulled up.' in name and 'public string Name => "square";' in in_base
         and 'Name' not in in_square),
        ('made abstract, the base declares it and the member overrides it', 'public abstract int Perimeter();' in in_base
         and 'public override int Perimeter() => Sides() * _size;' in in_square),
        ('to an interface, the interface and the abstract class declare it', 'int Diagonal();' in in_shape
         and 'public abstract int Diagonal();' in in_base and 'public override int Diagonal()' in in_square),
        ('members pulled up together keep using each other', 'pulled up.' in together
         and 'int Area() => _size * _size;' in in_base and '_size = 2;' in in_base and 'Area' not in in_square),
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
