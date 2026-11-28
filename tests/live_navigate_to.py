#!/usr/bin/env python3
"""Checks navigate_to against this repository's own code.

Open ReSharperMcp.sln, then run: python3 tests/live_navigate_to.py [--port 23741]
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
                'params': {'name': 'navigate_to', 'arguments': dict(arguments, solutionName='ReSharperMcp')},
            }).encode(),
            {'Content-Type': 'application/json'},
        )
        with urllib.request.urlopen(request, timeout=130) as response:
            return json.load(response)['result']['content'][0]['text']

    available = call(symbolName='ValueTrackingTool')
    base = call(symbolName='ValueTrackingTool.Execute', target='base')
    derived = call(symbolName='IMcpTool.Execute', target=['derived'])
    overloads = call(symbolName='CompilationContexts.For', kind='method', target='overloads')
    apis = call(symbolName='SolutionRoot', kind='type', target='exposing_apis,consuming_apis')
    referenced = call(symbolName='PsiHelpers.ResolveFromArgs', target='referenced_code')
    related = call(symbolName='ValueTrackingTool', target='related_files')
    unknown = call(symbolName='ValueTrackingTool', target='nope')

    cases = [
        ('lists available targets', 'available targets: base, derived' in available),
        ('base of an interface implementation', 'IMcpTool.Execute' in base),
        ('derived of an interface member', 'ValueTrackingTool.Execute' in derived and derived.count('\n  ') >= 20),
        ('overloads', 'CompilationContexts.cs' in overloads and 'overloads (1)' in overloads),
        ('exposing and consuming APIs', 'SolutionRoot.Of' in apis and 'FileArguments.Absolute' in apis),
        ('referenced code lists symbols', 'PsiHelpers.ResolveSymbolByName' in referenced
         and 'in compiled code' in referenced),
        ('related files', 'IMcpTool.cs' in related),
        ('unknown target refused', 'Unknown target' in unknown),
    ]
    failures = 0
    for label, ok in cases:
        failures += not ok
        print(f"{'ok  ' if ok else 'FAIL'} {label}")
    sys.exit(1 if failures else 0)


if __name__ == '__main__':
    main()
