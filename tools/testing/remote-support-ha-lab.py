#!/usr/bin/env python3
"""Record redacted process and viewer measurements from a disposable lab."""

import argparse
import json
import math
import os
import re
import statistics
import time
from datetime import datetime, timezone
from pathlib import Path


def bounded(low, high):
    def parse(value):
        number = int(value)
        if not low <= number <= high:
            raise argparse.ArgumentTypeError(f"expected {low} through {high}")
        return number
    return parse


def label(value):
    if not re.fullmatch(r"[a-zA-Z0-9._-]{1,64}", value):
        raise argparse.ArgumentTypeError("use a synthetic label of 1 to 64 letters, digits, dots, underscores or dashes")
    return value


def process_sample(pid, expected_start):
    process = Path(f"/proc/{pid}")
    try:
        stat = (process / "stat").read_text(encoding="utf-8")
        fields = stat[stat.rfind(")") + 2:].split()
        born = int(fields[19])
        if fields[0] == "Z":
            return {"running": False, "reason": "process_exited"}, expected_start
        if expected_start is not None and born != expected_start:
            return {"running": False, "reason": "pid_reused"}, expected_start
        with os.scandir(process / "fd") as entries:
            descriptors = sum(1 for _ in entries)
    except (FileNotFoundError, ProcessLookupError):
        return {"running": False, "reason": "process_exited"}, expected_start
    ticks = os.sysconf("SC_CLK_TCK")
    return {
        "running": True,
        "cpu_seconds": (int(fields[11]) + int(fields[12])) / ticks,
        "rss_bytes": int(fields[21]) * os.sysconf("SC_PAGE_SIZE"),
        "descriptors": descriptors,
        "start_ticks": born,
    }, born


def network_sample(interface):
    counters = Path("/sys/class/net") / interface / "statistics"
    return {key: int((counters / key).read_text(encoding="ascii")) for key in ("rx_bytes", "tx_bytes")}


def sample(args):
    started = time.monotonic()
    expected_start = None
    if args.interface in (".", ".."):
        raise ValueError("invalid network interface")
    with args.output.open("x", encoding="utf-8", buffering=1) as output:
        while True:
            elapsed = time.monotonic() - started
            process, expected_start = process_sample(args.pid, expected_start)
            row = {
                "schema": 1,
                "replica": args.replica,
                "case": args.case,
                "phase": args.phase,
                "utc": datetime.now(timezone.utc).isoformat(),
                "elapsed_seconds": round(elapsed, 3),
                "process": process,
            }
            if args.interface:
                row["interface"] = network_sample(args.interface)
            print(json.dumps(row), file=output)
            if not process["running"] or elapsed >= args.seconds:
                break
            time.sleep(min(args.interval, args.seconds - elapsed))


METRICS = ("first_frame_ms", "input_to_render_ms", "fps", "mbps", "credits_in_flight", "input_queue_depth")
RESULTS = ("admitted", "at_capacity", "failed", "not_run")


def summarize_values(values):
    if not values:
        return {"count": 0, "p50": None, "p95": None, "max": None}
    ordered = sorted(values)
    return {
        "count": len(values),
        "p50": statistics.median(ordered),
        "p95": ordered[math.ceil(0.95 * len(ordered)) - 1],
        "max": ordered[-1],
    }


def summarize(args):
    counts = dict.fromkeys(RESULTS, 0)
    readings = {key: [] for key in METRICS}
    with args.viewers.open(encoding="utf-8") as source:
        for line in source:
            row = json.loads(line)
            if not isinstance(row, dict) or row.get("result") not in RESULTS or sum(counts.values()) >= args.attempts:
                raise ValueError("invalid or excess viewer attempt")
            counts[row["result"]] += 1
            for key in METRICS:
                values = row.get(key, [])
                if not isinstance(values, list) or len(values) > 4096 or any(
                    type(value) not in (float, int) or value < 0 or not math.isfinite(value) for value in values
                ):
                    raise ValueError(f"invalid samples for {key}")
                if row["result"] != "admitted" and values:
                    raise ValueError("viewer measurements require admission")
                readings[key].extend(values)
    if sum(counts.values()) != args.attempts:
        raise ValueError("record one result per attempted session, including not_run")
    report = {
        "schema": 1,
        "attempts": args.attempts,
        "wan_profile": args.profile,
        "results": counts,
        "observed": {key: summarize_values(values) for key, values in readings.items()},
    }
    with args.output.open("x", encoding="utf-8") as output:
        json.dump(report, output, indent=2)
        output.write("\n")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)
    host = commands.add_parser("sample", help="record the selected local API process and optional lab interface")
    host.add_argument("--pid", type=bounded(1, 2**31 - 1), required=True)
    host.add_argument("--replica", choices=("A", "B", "C"), required=True)
    host.add_argument("--case", type=label, required=True)
    host.add_argument("--phase", choices=("baseline", "active", "fault", "recovered"), required=True)
    host.add_argument("--interface", type=label)
    host.add_argument("--seconds", type=bounded(1, 8 * 60 * 60), required=True)
    host.add_argument("--interval", type=bounded(1, 60), default=5)
    host.add_argument("--output", type=Path, required=True)
    host.set_defaults(run=sample)
    viewer = commands.add_parser("summarize", help="summarize actual viewer observations and admission results")
    viewer.add_argument("--viewers", type=Path, required=True)
    viewer.add_argument("--attempts", type=int, choices=(1, 10, 25), required=True)
    viewer.add_argument("--profile", choices=("lan", "50ms-5mbit", "150ms-2mbit-loss"), required=True)
    viewer.add_argument("--output", type=Path, required=True)
    viewer.set_defaults(run=summarize)
    args = parser.parse_args()
    try:
        args.run(args)
    except (OSError, ValueError, TypeError, OverflowError) as error:
        parser.exit(1, f"{type(error).__name__}: {error}\n")


if __name__ == "__main__":
    main()
