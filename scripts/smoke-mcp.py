#!/usr/bin/env python3
"""Smoke-test the built Imperium MCP stdio server with no desktop actions."""

import argparse
import json
from pathlib import Path
import subprocess
import sys


def smoke(executable, *, expected_pid=None):
    messages = [
        {"id": 1, "method": "initialize", "params": {
            "protocolVersion": "2024-11-05",
            "clientInfo": {"name": "imperium-smoke", "version": "1"},
            "capabilities": {},
        }},
        {"method": "notifications/initialized"},
        {"id": 2, "method": "ping"},
        {"id": 3, "method": "tools/list"},
    ]
    if expected_pid is not None:
        messages.append({"id": 4, "method": "tools/call", "params": {
            "name": "imperium_status", "arguments": {},
        }})

    payload = "".join(json.dumps({"jsonrpc": "2.0", **msg}) + "\n" for msg in messages)
    process = subprocess.run(
        [str(Path(executable).resolve()), "--mcp"], input=payload,
        capture_output=True, encoding="utf-8", timeout=25,
    )
    if process.returncode != 0 or process.stderr.strip():
        raise ValueError(f"MCP exited {process.returncode} (stderr: {process.stderr.strip()[:500]})")
    replies = [json.loads(line) for line in process.stdout.splitlines()]
    expected_ids = [message["id"] for message in messages if "id" in message]
    if [reply.get("id") for reply in replies] != expected_ids:
        raise ValueError("unexpected MCP response IDs (including notification responses)")
    if any(reply.get("jsonrpc") != "2.0" or "error" in reply or "result" not in reply for reply in replies):
        raise ValueError("expected a JSON-RPC 2.0 result for every request")

    init, ping, listing = [reply["result"] for reply in replies[:3]]
    if (init["serverInfo"]["name"] != "imperium" or init["protocolVersion"] != "2024-11-05"
            or "tools" not in init["capabilities"] or ping != {}):
        raise ValueError("unexpected initialize or ping result")
    tools = listing["tools"]
    names = {tool["name"] for tool in tools}
    required = {"imperium_status", "imperium_snapshot", "imperium_click", "imperium_pending_status"}
    if len(names) != len(tools) or not required <= names:
        raise ValueError("duplicate tool names or required tools missing")
    if any(tool["inputSchema"]["type"] != "object" for tool in tools):
        raise ValueError("tool input schema must be an object")

    status = None
    if expected_pid is not None:
        call = replies[3]["result"]
        status = json.loads(call["content"][0]["text"])
        if call.get("isError") is not False or status.get("ok") is not True:
            raise ValueError(f"imperium_status failed ({status.get('code', 'unknown')})")
        if status["data"]["pid"] != expected_pid:
            raise ValueError("imperium_status connected to a different daemon PID")

    print(f"MCP {init['protocolVersion']}: initialize, ping, tools/list OK ({len(tools)} tools)")
    if status is not None:
        data = status["data"]
        print(f"imperium_status: pid={data['pid']}, working_set_bytes={data['working_set_bytes']}, "
              f"memory_over_limit={data['memory_over_limit']}")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("executable", nargs="?", default="dist/imperium.exe")
    parser.add_argument("--expect-daemon-pid", type=int, help=(
        "Also call imperium_status and require this PID. Uses the ordinary client, "
        "which may auto-start the daemon; run only in a desktop test session."
    ))
    args = parser.parse_args()
    try:
        smoke(args.executable, expected_pid=args.expect_daemon_pid)
    except (OSError, ValueError, KeyError, TypeError, IndexError, subprocess.TimeoutExpired) as exc:
        print(f"MCP smoke failed: {exc}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
