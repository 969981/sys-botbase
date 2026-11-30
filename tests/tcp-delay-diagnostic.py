#!/usr/bin/env python3
"""TCP small-response diagnostic, localhost Linux only; not a Switch benchmark."""
import argparse
import itertools
import json
import math
import socket
import threading
import time
from pathlib import Path


def percentile(values, p):
    return sorted(values)[max(0, math.ceil(len(values) * p) - 1)]


def read_exact(sock, count):
    data = bytearray()
    while len(data) < count:
        chunk = sock.recv(count - len(data))
        if not chunk:
            raise EOFError("incomplete fixture response")
        data.extend(chunk)
    return bytes(data)


def trial(count, payload_size, no_delay, ack_hint, split, sleep_ms):
    # Use new connections for each condition, not reuse ACK state across trials.
    # Request and response bytes are synthetic legacy-style ASCII frames.
    command = f"peekAbsolute 0x1000 {payload_size}\r\n".encode("ascii")
    response = bytes(i % 256 for i in range(payload_size)).hex().upper().encode("ascii") + b"\n"
    errors = []
    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as listener:
        listener.bind(("127.0.0.1", 0))
        listener.listen(1)
        listener.settimeout(5)

        def server():
            try:
                with listener.accept()[0] as peer:
                    peer.settimeout(5)
                    peer.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, int(no_delay))
                    if peer.getsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY) != int(no_delay):
                        raise RuntimeError("TCP_NODELAY setting mismatch")
                    for i in range(count + 4):
                        if read_exact(peer, len(command)) != command:
                            raise ValueError("fixture command mismatch")
                        if split:
                            peer.sendall(response[:1])
                            # Force distinct write calls, not necessarily distinct packets.
                            time.sleep(0.001)
                            peer.sendall(response[1:])
                        else:
                            peer.sendall(response)
                        if sleep_ms and i + 1 < count + 4:
                            time.sleep(sleep_ms / 1000)
            except BaseException as exc:
                errors.append(exc)

        thread = threading.Thread(target=server, daemon=True)
        thread.start()
        samples = []
        try:
            with socket.create_connection(listener.getsockname(), timeout=5) as client:
                client.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
                for i in range(count + 4):
                    if ack_hint != "default":
                        # Linux hint, not a persistent or guaranteed ACK schedule.
                        client.setsockopt(socket.IPPROTO_TCP, socket.TCP_QUICKACK,
                                          int(ack_hint == "quick"))
                    start = time.perf_counter_ns()
                    client.sendall(command)
                    actual = read_exact(client, len(response))
                    elapsed = (time.perf_counter_ns() - start) / 1e6
                    if actual != response:
                        raise ValueError("fixture response mismatch")
                    if i >= 4:
                        samples.append(elapsed)
        finally:
            thread.join(timeout=6)
        if thread.is_alive():
            raise RuntimeError("fixture server did not terminate")
        if errors:
            raise RuntimeError("fixture server failed") from errors[0]
    return {
        "payloadBytes": payload_size, "serverTcpNoDelay": no_delay,
        "clientTcpNoDelay": True, "clientAckHint": ack_hint,
        "responseWrites": 2 if split else 1,
        "intentionalSplitDelayMs": 1 if split else 0,
        "serverPostResponseSleepMs": sleep_ms, "samples": len(samples),
        "p50Ms": percentile(samples, 0.50), "p95Ms": percentile(samples, 0.95),
        "p99Ms": percentile(samples, 0.99), "maxMs": max(samples),
        "atLeast30Ms": sum(x >= 30 for x in samples),
        "atLeast40Ms": sum(x >= 40 for x in samples),
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--count", type=int, default=32)
    parser.add_argument("--report", type=Path, required=True)
    args = parser.parse_args()
    if not 8 <= args.count <= 256:
        parser.error("count must be 8..256")
    if not hasattr(socket, "TCP_QUICKACK"):
        raise RuntimeError("Linux TCP_QUICKACK is required for this diagnostic")
    rows = []
    for size, nodelay, ack, split in itertools.product(
            (8, 448), (False, True), ("default", "delayed", "quick"), (False, True)):
        rows.append(trial(args.count, size, nodelay, ack, split, 0))
    # Separate known application-side delay from the TCP hint matrix.
    for nodelay in (False, True):
        rows.append(trial(args.count, 8, nodelay, "default", False, 50))
    for row in rows:
        print("TCP diagnostic:", json.dumps(row, separators=(",", ":")), flush=True)
    report = {
        "scope": "Linux localhost synthetic legacy-style frames; no Switch, libnx or physical network",
        "warning": "TCP_QUICKACK is a transient hint; latency is descriptive, not an acceptance threshold. Split writes do not guarantee separate TCP packets.",
        "cases": rows,
        "verifiedResponses": sum(row["samples"] for row in rows),
        "warmupPerCase": 4,
    }
    args.report.parent.mkdir(parents=True, exist_ok=True)
    args.report.write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
    print(f"TCP diagnostic: {len(rows)} cases, {report['verifiedResponses']} measured byte-exact responses; timing descriptive only.")


if __name__ == "__main__":
    main()
