"""Summarize paired synthetic pulse timestamps from a common lab clock."""
import argparse
import csv
import math
from pathlib import Path


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("pairs", type=Path)
    parser.add_argument("--profile", required=True, choices=("LAN", "WAN"))
    args = parser.parse_args()
    with args.pairs.open(encoding="utf-8-sig", newline="") as rows:
        reader = csv.DictReader(rows)
        if reader.fieldnames != ["sent_ms", "heard_ms"]:
            parser.error("Expected sent_ms,heard_ms columns from one direction and profile")
        delays = []
        for row in reader:
            delay = float(row["heard_ms"]) - float(row["sent_ms"])
            if not math.isfinite(delay) or delay < 0:
                parser.error("Invalid timestamp pair, check the clock")
            delays.append(delay)
    if not delays:
        parser.error("No pulse pairs")
    delays.sort()

    def percentile(percent):
        return delays[math.ceil(len(delays) * percent / 100) - 1]

    print(f"{args.profile} n={len(delays)} p50={percentile(50):.1f} ms p95={percentile(95):.1f} ms")
    if args.profile == "LAN" and percentile(95) >= 250:
        raise SystemExit("LAN latency target missed")


if __name__ == "__main__":
    main()
