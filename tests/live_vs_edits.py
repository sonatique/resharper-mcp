#!/usr/bin/env python3
"""Checks that edit tools in Visual Studio save what they change to disk.

Renames a method in a disposable solution and back, and reads the files from disk after each step. Use a solution
under git with one method called from another file, open in Visual Studio with no unsaved edits.

Usage: python3 tests/live_vs_edits.py --solution McpEditTest --dir <solution folder> --symbol McpEditTest.Greeter.Greet
"""
import argparse
import json
import pathlib
import sys
import urllib.request


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--port', type=int, default=23741)
    parser.add_argument('--solution', required=True)
    parser.add_argument('--dir', required=True, help='Solution folder, to read the files from disk')
    parser.add_argument('--symbol', required=True, help="Method to rename, e.g. 'Namespace.Type.Method'")
    args = parser.parse_args()

    def call(name, **arguments):
        request = urllib.request.Request(
            f'http://127.0.0.1:{args.port}/',
            json.dumps({
                'jsonrpc': '2.0', 'id': 1, 'method': 'tools/call',
                'params': {'name': name, 'arguments': dict(arguments, solutionName=args.solution)},
            }).encode(),
            {'Content-Type': 'application/json'},
        )
        with urllib.request.urlopen(request, timeout=130) as response:
            return json.load(response)['result']['content'][0]['text']

    def disk():
        return '\n'.join(path.read_text(encoding='utf-8-sig') for path in pathlib.Path(args.dir).rglob('*.cs')
                         if 'obj' not in path.parts and 'bin' not in path.parts)

    namespace_type, old = args.symbol.rsplit('.', 1)
    new = old + 'Renamed'
    before = disk().count(old + '(')

    dry = call('rename_symbol', symbolName=args.symbol, newName=new, dryRun=True)
    after_dry = disk()
    renamed = call('rename_symbol', symbolName=args.symbol, newName=new)
    after_rename = disk()
    back = call('rename_symbol', symbolName=f'{namespace_type}.{new}', newName=old)
    after_back = disk()

    def saved_files(text):
        line = next((line for line in text.splitlines() if line.startswith('saved ')), '')
        return {name.strip().replace('\\', '/').rsplit('/', 1)[-1] for name in line[len('saved '):].split(',') if name.strip()}

    def changed_files(text):
        body = json.loads(text[:text.index('\n\n')] if '\n\n' in text else text)
        return {item['fileName'] for item in body['changedFiles']}

    cases = [
        ('dry run changes nothing on disk', new not in after_dry and '"applied": false' in dry),
        ('rename saves exactly the files it changed, even after a dry run',
         saved_files(renamed) == changed_files(renamed) and 'could not save' not in renamed),
        ('rename reaches every file on disk', after_rename.count(new + '(') == before and old + '(' not in after_rename),
        ('rename back restores the disk', new not in after_back and after_back.count(old + '(') == before
         and '\nsaved ' in back),
    ]
    failures = 0
    for label, ok in cases:
        failures += not ok
        print(f"{'ok  ' if ok else 'FAIL'} {label}")
    sys.exit(1 if failures else 0)


if __name__ == '__main__':
    main()
