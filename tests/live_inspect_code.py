#!/usr/bin/env python3
"""Checks inspect_code on a disposable solution under git, then restores its files with git checkout.

Needs a method 'method' taking one string parameter, declared in 'file' and called with a string literal from another
file, in a solution open in the IDE with no unsaved edits, and a public member of 'file' that nothing uses. With
solution-wide analysis on, the answers come from it.

Usage: python3 tests/live_inspect_code.py --solution McpEditTest --dir <solution folder>
           --file McpEditTest/Greeter.cs --method Greet
"""
import argparse
import json
import pathlib
import subprocess
import sys
import urllib.request


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--port', type=int, default=23741)
    parser.add_argument('--solution', required=True)
    parser.add_argument('--dir', required=True, help='Solution folder, under git')
    parser.add_argument('--file', required=True, help="File declaring the method, relative to --dir")
    parser.add_argument('--method', required=True, help='Method taking one string parameter, called from another file')
    args = parser.parse_args()

    def post(name, arguments, stream=False):
        params = {'name': name, 'arguments': dict(arguments, solutionName=args.solution)}
        if stream:
            params['_meta'] = {'progressToken': 'live'}
        request = urllib.request.Request(
            f'http://127.0.0.1:{args.port}/',
            json.dumps({'jsonrpc': '2.0', 'id': 1, 'method': 'tools/call', 'params': params}).encode(),
            {'Content-Type': 'application/json', 'Accept': 'application/json, text/event-stream'},
        )
        return urllib.request.urlopen(request, timeout=700)

    def call(name, **arguments):
        with post(name, arguments) as response:
            return json.load(response)['result']['content'][0]['text']

    def stream(name, **arguments):
        """The progress messages, and the answer."""
        progress, answer = [], None
        with post(name, arguments, stream=True) as response:
            for line in response:
                line = line.decode().strip()
                if line.startswith('data:'):
                    message = json.loads(line[5:])
                    if message.get('method') == 'notifications/progress':
                        progress.append(message['params']['message'])
                    elif 'result' in message:
                        answer = message['result']['content'][0]['text']
        return progress, answer

    declaring = pathlib.Path(args.dir, args.file)
    before = call('inspect_code', minSeverity='error', wait=60)
    unknown = call('inspect_code', scope=['NoSuchProject'])
    one_file = call('inspect_code', scope=[args.file], minSeverity='hint')
    unused = call('inspect_code', scope=[args.file], minSeverity='hint', inspectionIds=['UnusedMember'])

    # The callers in other files now pass a string to an int parameter: a type error, not an unresolved name.
    text = declaring.read_text(encoding='utf-8-sig')
    declaring.write_text(text.replace(f'{args.method}(string ', f'{args.method}(int ', 1), encoding='utf-8')
    try:
        progress, after = stream('inspect_code', minSeverity='error', wait=60)
        changed = call('get_file_errors', changed=True)
    finally:
        subprocess.run(['git', '-C', args.dir, 'checkout', '--', args.file], check=True)
    restored = call('inspect_code', minSeverity='error', wait=60)

    after = after or ''
    broken = [line for line in after.splitlines() if ': error' in line and line not in before.splitlines()]
    analysis = before.startswith('solution-wide analysis')
    print('answers from', 'solution-wide analysis' if analysis else 'its own inspection', f'({len(progress)} progress messages)')
    cases = [
        ('a solution-wide run reports its counts', 'minSeverity error' in before
         and (before.startswith('inspected ') or before.startswith('solution-wide analysis: 100% of files current'))),
        ('an unknown scope is refused', 'is not a project, folder or file' in unknown),
        ('a file scope inspects that file', one_file.startswith('inspected 1 file ')),
        ('inspectionIds keeps only those ids', all(' UnusedMember.' in line for line in unused.splitlines()[1:]
                                                   if line.startswith(args.file.split('/')[0]))),
        ('with solution-wide analysis, an unused public member is found', not analysis or 'UnusedMember.Global' in unused),
        ('a waiting call streams its answer', after.startswith('inspected ') or after.startswith('solution-wide analysis: ')),
        ('a caller broken in another file is found', any(args.file.replace('/', '\\') not in line
                                                         and args.file not in line for line in broken)),
        ('get_file_errors on the changed file does not see it', 'with errors, 0 errors' in changed
         or '0 with errors' in changed),
        ('the restored file answers as before', restored.splitlines()[0] == before.splitlines()[0]
         and not any(line in restored.splitlines() for line in broken)),
    ]
    failures = 0
    for label, ok in cases:
        failures += not ok
        print(f"{'ok  ' if ok else 'FAIL'} {label}")
    if failures:
        print(after)
        print(restored)
    sys.exit(1 if failures else 0)


if __name__ == '__main__':
    main()
