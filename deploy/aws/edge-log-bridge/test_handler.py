"""Run: python3 deploy/aws/edge-log-bridge/test_handler.py  (no AWS or Kafka needed)."""
import hashlib
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from handler import to_click, truncate_ip  # noqa: E402

KEY = hashlib.sha256(b"k").digest()
LINE = "\t".join(["1795000000.123", "203.0.113.77", "GET", "/AbC1234", "302", "reqid-1", "Hit",
                  "Mozilla/5.0%20(iPhone)", "https://news.example/x", "DE"])

c = to_click(LINE, KEY)
assert c["event_id"] == "reqid-1" and c["short_code"] == "AbC1234"
assert c["ip_prefix"] == "203.0.113.0/24" and "203.0.113.77" not in str(c)
assert c["cache_status"] == "hit" and c["country"] == "DE" and c["user_agent"] == "Mozilla/5.0 (iPhone)"
assert c["occurred_at"].endswith("Z")
assert to_click(LINE.replace("\t302\t", "\t404\t"), KEY) is None
assert to_click(LINE.replace("\tGET\t", "\tHEAD\t"), KEY) is None
assert truncate_ip("2001:db8:1:2::5") == "2001:db8:1::/48"
print("edge-log-bridge: all assertions passed")
