#!/usr/bin/env python3
"""Checks convert on a disposable solution under git, then removes what it created.

Needs a project folder whose files declare the namespace --namespace, in a solution open in the IDE with no unsaved
edits. The test adds members, constructors and types for each conversion and code using them, then converts
each one, or is refused.

Usage: python3 tests/live_convert.py --solution McpEditTest --dir <solution folder>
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
    r = int(time.time())
    box, made, prim, shape, sq, named, nm, ext, user = (f'CvBox{r}', f'CvMade{r}', f'CvPrim{r}', f'CvShape{r}',
                                                        f'CvSq{r}', f'ICvNamed{r}', f'CvNamed{r}', f'CvExt{r}', f'CvUser{r}')
    path = folder / f'{user}.cs'
    part = folder / f'CvPart{r}.Extra.cs'
    lines = [
        f'namespace {args.namespace}',
        '{',
        f'    public class {box}',
        '    {',
        '        private int _size = 1;',
        '',
        '        public int Size { get { return _size; } set { _size = value; } }',
        '',
        '        public int GetCount() => 3;',
        '',
        '        public string Name => "box";',
        '',
        '        public int At(int i) => i;',
        '',
        '        public int this[string key] => key.Length;',
        '    }',
        '',
        f'    public class {made}',
        '    {',
        f'        public {made}(int a) {{ A = a; }}',
        '',
        '        public int A;',
        '    }',
        '',
        f'    public class {prim}',
        '    {',
        '        private readonly int _b;',
        '',
        f'        public {prim}(int b) {{ _b = b; }}',
        '',
        '        public int B => _b;',
        '    }',
        '',
        f'    public abstract class {shape} {{ public abstract int Area(); }}',
        '',
        f'    public class {sq} : {shape} {{ public override int Area() => 4; }}',
        '',
        f'    public interface {named} {{ string Label(); }}',
        '',
        f'    public class {nm} : {named} {{ public string Label() => "n"; }}',
        '',
        f'    public class CvPart{r}',
        '    {',
        '        public int Alpha() => 1;',
        '',
        '        public int Beta() => 2;',
        '    }',
        '',
        f'    public static class {ext}',
        '    {',
        '        public static int Twice(int x) => x * 2;',
        '',
        '        public static int Thrice(this int x) => x * 3;',
        '    }',
        '',
        f'    public class {user}',
        '    {',
        f'        public int Use({box} b)',
        '        {',
        '            b.Size = 2;',
        f'            return b.Size + b.GetCount() + b.Name.Length + b.At(1) + b["k"] + new {made}(1).A + new {prim}(2).B',
        f'                   + new {sq}().Area() + new {nm}().Label().Length + {ext}.Twice(1) + 2.Thrice();',
        '        }',
        '    }',
        '}',
    ]
    path.write_text('\n'.join(lines) + '\n', encoding='utf-8')
    clean = path.read_text(encoding='utf-8-sig')

    def at(fragment, offset=0):
        for number, line in enumerate(path.read_text(encoding='utf-8-sig').splitlines(), 1):
            if fragment in line:
                return {'filePath': str(path), 'line': number, 'column': line.index(fragment) + 1 + offset}
        raise AssertionError(fragment)

    results = {}
    try:
        before = call('inspect_code', minSeverity='error', wait=60)
        for _ in range(24):
            dry = call('convert', symbolName=f'{box}.GetCount', to='property', dryRun=True)
            if 'convert ' in dry:
                break
            time.sleep(5)
        after_dry = path.read_text(encoding='utf-8-sig')
        bad = call('convert', symbolName=f'{box}.GetCount', to='struct')
        wrong = call('convert', symbolName=f'{box}.GetCount', to='interface')
        results['property'] = call('convert', symbolName=f'{box}.GetCount', to='property')
        results['method'] = call('convert', symbolName=f'{box}.Name', to='method')
        results['indexer to method'] = call('convert', to='method', name='Measure', **at('this[string', 4))
        results['indexer'] = call('convert', symbolName=f'{box}.At', to='indexer')
        results['auto_property'] = call('convert', symbolName=f'{box}.Size', to='auto_property')
        results['factory_method'] = call('convert', to='factory_method', name='Create', **at(f'public {made}(', 7))
        results['interface'] = call('convert', symbolName=shape, to='interface')
        results['abstract_class'] = call('convert', symbolName=named, to='abstract_class')
        results['extension'] = call('convert', symbolName=f'{ext}.Twice', to='extension')
        results['static'] = call('convert', symbolName=f'{ext}.Thrice', to='static')
        no_members = call('convert', symbolName=f'CvPart{r}', to='partial')
        part_dry = call('convert', symbolName=f'CvPart{r}', to='partial', members=['Beta'], fileName=part.name, dryRun=True)
        part_after_dry = part.exists()
        results['partial'] = call('convert', symbolName=f'CvPart{r}', to='partial', members=['Beta'], fileName=part.name)
        new = part.read_text(encoding='utf-8-sig') if part.exists() else ''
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
            part.unlink(missing_ok=True)
            subprocess.run(['git', '-C', args.dir, 'checkout', '--', '.'], check=True)
            # The IDE may still write what it changed a few seconds later.
            time.sleep(10)

    flat = ' '.join(text.split())
    expect = {
        'property': 'GetCount' not in text and 'b.Count' in flat,
        'method': 'b.GetName()' in flat,
        'indexer to method': 'this[string' not in text and 'b.Measure("k")' in flat,
        'indexer': 'this[int i]' in text and 'b[1]' in flat,
        'auto_property': '_size' not in text and 'int Size { get; set; }' in text,
        'factory_method': f'{made}.Create(1)' in flat,
        'interface': f'interface {shape}' in text,
        'abstract_class': f'abstract class {named}' in text,
        'extension': 'Twice(this int x)' in text and '1.Twice()' in flat,
        'static': f'{ext}.Thrice(2)' in flat,
        'partial': f'partial class CvPart{r}' in text and 'Alpha()' in text and 'Beta()' not in text
                   and f'partial class CvPart{r}' in new and 'Beta()' in new,
    }
    cases = [
        ('dry run changes nothing', 'dry run: nothing changed' in dry and after_dry == clean),
        ('an unknown target is refused', "'to' must be one of" in bad),
        ('a target the symbol cannot become is refused', 'it needs an abstract class' in wrong),
        ('partial without members is refused', "in 'members'" in no_members),
        ('partial dry run creates no file', 'dry run: nothing changed' in part_dry and not part_after_dry),
        *((f'to {key}', 'converted.' in results[key] and ok) for key, ok in expect.items()),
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
