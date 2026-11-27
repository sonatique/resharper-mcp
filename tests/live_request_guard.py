#!/usr/bin/env python3
"""Checks that a running server refuses requests a browser page from another site could send.

Usage: python3 tests/live_request_guard.py [--port 23741]
"""
import argparse
import http.client
import sys

BODY = '{"jsonrpc":"2.0","id":1,"method":"tools/list","params":{}}'


def status(port, headers):
    connection = http.client.HTTPConnection("127.0.0.1", port, timeout=10)
    connection.putrequest("POST", "/", skip_host=True)
    for name, value in {"Host": f"127.0.0.1:{port}", "Content-Type": "application/json", **headers}.items():
        connection.putheader(name, value)
    connection.putheader("Content-Length", str(len(BODY)))
    connection.endheaders(BODY.encode())
    return connection.getresponse().status


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--port", type=int, default=23741)
    port = parser.parse_args().port

    cases = [
        ({}, 200),
        ({"Host": f"localhost:{port}"}, 200),
        ({"Origin": "http://localhost:6274"}, 200),
        ({"Host": "evil.example"}, 403),
        ({"Host": f"evil.example:{port}"}, 403),
        ({"Origin": "https://evil.example"}, 403),
        ({"Origin": "null"}, 403),
        ({"Sec-Fetch-Site": "cross-site"}, 403),
        ({"Sec-Fetch-Site": "none"}, 200),
    ]
    failures = 0
    for headers, expected in cases:
        actual = status(port, headers)
        ok = actual == expected
        failures += not ok
        print(f"{'ok  ' if ok else 'FAIL'} {headers or 'plain'}: {actual}, expected {expected}")
    sys.exit(1 if failures else 0)


if __name__ == "__main__":
    main()
