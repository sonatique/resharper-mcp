#!/usr/bin/env python3
"""Checks change_signature on a disposable solution under git, then restores its files with git checkout.

Needs a method 'method' with one parameter 'parameter' used in its body and called from another file, in a solution
open in the IDE with no unsaved edits. With --review, also needs that class to declare, and call:
  Four(int a, int b, int c, int d), Doc(int x, int y) documenting both and returning y, Opt(int a, int b = 0),
  Many(int n, params int[] xs).
With --override, a member with a parameter 'factor' that overrides another one.

Usage: python3 tests/live_change_signature.py --solution McpEditTest --dir <solution folder>
           --method McpEditTest.Greeter.Greet --parameter name
           [--review McpEditTest.Review] [--override McpEditTest.Derived.Scale]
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
    parser.add_argument('--method', required=True)
    parser.add_argument('--parameter', required=True, help='Its parameter, used in its body')
    parser.add_argument('--review', help='Class with Four, Doc, Opt and Many')
    parser.add_argument('--override', help='A member that overrides or implements another one')
    args = parser.parse_args()

    def call(**arguments):
        request = urllib.request.Request(
            f'http://127.0.0.1:{args.port}/',
            json.dumps({
                'jsonrpc': '2.0', 'id': 1, 'method': 'tools/call',
                'params': {'name': 'change_signature', 'arguments': dict(arguments, solutionName=args.solution)},
            }).encode(),
            {'Content-Type': 'application/json'},
        )
        with urllib.request.urlopen(request, timeout=130) as response:
            return json.load(response)['result']['content'][0]['text']

    def changed():
        return subprocess.run(['git', '-C', args.dir, 'diff', '--name-only', '--', '*.cs'],
                              capture_output=True, text=True).stdout.split()

    def code():
        return '\n'.join(path.read_text(encoding='utf-8-sig') for path in pathlib.Path(args.dir).rglob('*.cs')
                         if 'obj' not in path.parts and 'bin' not in path.parts)

    def restore():
        subprocess.run(['git', '-C', args.dir, 'checkout', '--', '*.cs'], check=True)
        # The IDE reloads restored files late; edit tools refuse until it has.
        time.sleep(20)

    new_name = args.method.rsplit('.', 1)[1] + 'Changed'
    renamed = args.parameter + 'Renamed'
    wanted = [{'name': 'added', 'type': 'int', 'value': '7'}, {'name': args.parameter, 'newName': renamed}]

    started = time.monotonic()
    dry = call(symbolName=args.method, name=new_name, parameters=wanted, dryRun=True)
    dry_seconds = time.monotonic() - started
    after_dry = changed()
    refused = call(symbolName=args.method, parameters=[])
    after_refusal = changed()
    applied = call(symbolName=args.method, name=new_name, parameters=wanted)
    after_change = changed()
    applied_code = code()
    restore()

    cases = [
        ('dry run shows the new signature, changes nothing, and is fast',
         f'{new_name}(int added' in dry and 'dry run: nothing changed' in dry and after_dry == [] and dry_seconds < 5),
        ('removing a parameter the body uses is refused', 'still used in the body' in refused
         and 'not changed' in refused and after_refusal == []),
        ('the change reaches declaration and calls, and is saved', 'changed.' in applied and '\nsaved ' in applied
         and len(after_change) >= 2 and f'{new_name}(7, ' in applied_code and 'int added, ' in applied_code
         and renamed in applied_code),
    ]

    if args.review:
        review = args.review
        reordered = call(symbolName=f'{review}.Four', parameters=[{'name': n} for n in 'dcba'])
        reordered_code = code()
        restore()
        documented = call(symbolName=f'{review}.Doc', parameters=[{'name': 'y'}], dryRun=True)
        bad_type = call(symbolName=f'{review}.Four', dryRun=True,
                        parameters=[{'name': n} for n in 'abcd'] + [{'name': 'e', 'type': 'Nope<', 'value': '1'}])
        bad_value = call(symbolName=f'{review}.Four', dryRun=True,
                         parameters=[{'name': n} for n in 'abcd'] + [{'name': 'e', 'type': 'int', 'value': '1 +'}])
        optional_first = call(symbolName=f'{review}.Opt', parameters=[{'name': 'b'}, {'name': 'a'}], dryRun=True)
        params_first = call(symbolName=f'{review}.Many', parameters=[{'name': 'xs'}, {'name': 'n'}], dryRun=True)
        value_on_existing = call(symbolName=f'{review}.Opt', dryRun=True,
                                 parameters=[{'name': 'a', 'value': '3'}, {'name': 'b'}])
        cases += [
            ('reordering moves declaration and arguments', 'changed.' in reordered
             and 'Four(int d, int c, int b, int a)' in reordered_code and 'Four(4, 3, 2, 1)' in reordered_code),
            ('removing a parameter used only in doc comments and named arguments is allowed',
             'still used in the body' not in documented and 'dry run: nothing changed' in documented),
            ('a type that does not parse is refused', 'Nope<' in bad_type and 'error' in bad_type),
            ('a value that is not an expression is refused', 'not a valid expression' in bad_value),
            ('a required parameter after an optional one is refused', 'cannot follow optional' in optional_first),
            ('a params parameter not last is refused', 'must be the last' in params_first),
            ('value on an existing parameter is refused', 'only for new parameters' in value_on_existing),
        ]

    if args.override:
        overridden = call(symbolName=args.override, parameters=[{'name': 'factor', 'newName': 'times'}])
        overridden_code = code()
        restore()
        cases.append(('an override changes from the member it overrides, with every override',
                      'changed.' in overridden and overridden_code.count('int times') >= 2
                      and 'int factor' not in overridden_code))

    failures = 0
    for label, ok in cases:
        failures += not ok
        print(f"{'ok  ' if ok else 'FAIL'} {label}")
    sys.exit(1 if failures else 0)


if __name__ == '__main__':
    main()
