#!/usr/bin/env python3
"""Checks get_call_hierarchy against this repository's own code.

Open ReSharperMcp.sln, then run: python3 tests/live_call_hierarchy.py [--port 23741]
"""
import argparse
import json
import sys
import urllib.request


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--port', type=int, default=23741)
    port = parser.parse_args().port

    def call(**arguments):
        request = urllib.request.Request(
            f'http://127.0.0.1:{port}/',
            json.dumps({
                'jsonrpc': '2.0', 'id': 1, 'method': 'tools/call',
                'params': {'name': 'get_call_hierarchy', 'arguments': dict(arguments, solutionName='ReSharperMcp')},
            }).encode(),
            {'Content-Type': 'application/json'},
        )
        with urllib.request.urlopen(request, timeout=130) as response:
            return json.load(response)['result']['content'][0]['text']

    callers = call(symbolName='PsiHelpers.ResolveFromArgs', direction='incoming', maxDepth=1)
    through_interface = call(symbolName='ValueTrackingTool.Execute', direction='incoming', maxDepth=2)
    callees = call(symbolName='McpServerComponent.ExecuteAsync', direction='outgoing', maxDepth=2)
    libraries = call(symbolName='McpServerComponent.ExecuteAsync', direction='outgoing', maxDepth=1, includeLibraries=True)

    cases = [
        ('one line per caller', 'FindUsagesTool.ExecuteSingle' in callers and callers.count('\n  ') >= 10),
        ('callers through an interface method', 'McpServerComponent.ExecuteAsync' in through_interface),
        ('implementations of an interface call', 'implementation ValueTrackingTool.Name (get)' in callees),
        ('compiled callees counted, not listed', 'calls into compiled code not listed' in callees
         and 'Lifetime.Define' not in callees),
        ('includeLibraries lists them', 'Lifetime.Define' in libraries),
        ('same output on every call', callees == call(symbolName='McpServerComponent.ExecuteAsync', direction='outgoing', maxDepth=2)),
        ('local functions named inside their member', 'McpServerComponent.ExecuteAsync.RunAsync' in callees),
    ]
    failures = 0
    for label, ok in cases:
        failures += not ok
        print(f"{'ok  ' if ok else 'FAIL'} {label}")
    sys.exit(1 if failures else 0)


if __name__ == '__main__':
    main()
