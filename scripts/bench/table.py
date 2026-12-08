#!/usr/bin/env python3
"""Pretty-prints CSV from stdin as an aligned table (portable replacement for `column -s, -t`)."""
import csv, sys
rows = list(csv.reader(sys.stdin))
if rows:
    w = [max(len(r[i]) if i < len(r) else 0 for r in rows) for i in range(len(rows[0]))]
    for r in rows:
        print("  ".join((r[i] if i < len(r) else "").ljust(w[i]) for i in range(len(w))))
