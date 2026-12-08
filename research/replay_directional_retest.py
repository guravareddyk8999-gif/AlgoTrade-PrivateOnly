"""Replay the price component of ENTRY_SCENARIO.md on exported Kite minute bars."""
import argparse
import json
from collections import Counter, defaultdict
from datetime import datetime
from pathlib import Path


def aggregate(bars):
    return max(b["high"] for b in bars), min(b["low"] for b in bars), bars[-1]["close"]


def first_call(session):
    high, low, _ = aggregate(session[:30])
    pending = None
    for end in range(30, 345, 5):  # bars ending 09:45 to 14:55, entry at next open
        bar_high, bar_low, close = aggregate(session[end-5:end])
        if pending:
            side, age = pending
            if side == "Bullish" and bar_low <= high < close:
                return side, session[end]["open"]
            if side == "Bearish" and bar_high >= low > close:
                return side, session[end]["open"]
            pending = (side, age + 1) if age < 3 else None
        if pending:
            continue
        last = end // 15 * 15
        h1, l1, _ = aggregate(session[last-30:last-15])
        h2, l2, _ = aggregate(session[last-15:last])
        previous = session[end-6]["close"]
        if h2 > h1 and l2 > l1 and previous <= high < close:
            pending = "Bullish", 1
        elif h2 < h1 and l2 < l1 and previous >= low > close:
            pending = "Bearish", 1
    return None


def replay(folder, index):
    days = defaultdict(dict)
    files = sorted(folder.glob(f"{index}-*.json"))
    if not files:
        raise ValueError(f"No {index} minute-bar files in {folder}")
    for path in files:
        for bar in json.loads(path.read_text(encoding="utf-8-sig")):
            t = datetime.fromisoformat(bar["start"])
            day = t.date().isoformat()
            if "2024-12-01" <= day <= "2026-11-30":
                days[day][t.hour * 60 + t.minute] = bar
    counts = defaultdict(Counter)
    for day, bars in sorted(days.items()):
        if not all(t in bars for t in range(555, 930)):
            continue
        period = "earlier" if day < "2025-12-01" else "later"
        result = counts[period]
        result["sessions"] += 1
        signal = first_call([bars[t] for t in range(555, 930)])
        if signal:
            side, entry = signal
            move = bars[910]["open"] - entry
            result[side] += 1
            result[side + " correct"] += (move > 0 if side == "Bullish" else move < 0)
    return counts


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("folder", type=Path)
    parser.add_argument("--index", default="NIFTY")
    args = parser.parse_args()
    print(json.dumps(replay(args.folder, args.index), indent=2))
