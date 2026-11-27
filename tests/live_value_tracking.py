#!/usr/bin/env python3
"""Checks value_origin and value_destination against this repository's own code.

Open ReSharperMcp.sln, then run: python3 tests/live_value_tracking.py [--port 23741]
"""
import argparse
import json
import sys
import urllib.request


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--port', type=int, default=23741)
    port = parser.parse_args().port

    def call(name, **arguments):
        request = urllib.request.Request(
            f'http://127.0.0.1:{port}/',
            json.dumps({
                'jsonrpc': '2.0', 'id': 1, 'method': 'tools/call',
                'params': {'name': name, 'arguments': dict(arguments, solutionName='ReSharperMcp')},
            }).encode(),
            {'Content-Type': 'application/json'},
        )
        with urllib.request.urlopen(request, timeout=130) as response:
            return json.loads(json.load(response)['result']['content'][0]['text'])

    def texts(node):
        yield node['text']
        for child in node.get('children', []):
            yield from texts(child)

    origin = call('value_origin', symbolName='McpShellComponent._primaryPort', maxDepth=6)
    destination = call('value_destination', symbolName='McpShellComponent.GetPort')
    compiled = call('value_origin', symbolName='System.String.Empty')
    type_ = call('value_origin', symbolName='McpShellComponent')

    cases = [
        ('origin reaches the DefaultPort constant', '23741' in texts(origin['root'])),
        ('destination reaches the field', '_primaryPort = basePort' in texts(destination['root'])),
        ('compiled symbol refused', 'not declared in a source file' in compiled.get('error', '')),
        ('type refused', 'not available' in type_.get('error', '')),
    ]
    failures = 0
    for label, ok in cases:
        failures += not ok
        print(f"{'ok  ' if ok else 'FAIL'} {label}")
    sys.exit(1 if failures else 0)


if __name__ == '__main__':
    main()
