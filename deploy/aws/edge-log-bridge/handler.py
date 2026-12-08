"""CloudFront real-time log (Kinesis) -> click-events (MSK) bridge.

Applies the same capture rules as the origin (src/UrlShortener.Application/Analytics/ClickEventFactory.cs):
  * event_id = x-edge-request-id  (so a duplicate log record or an origin-side capture deduplicates)
  * the full client IP never leaves this function: /24 (IPv4) or /48 (IPv6) prefix + keyed visitor hash
  * only successful redirects (GET, status 302) are clicks
Delivery: Kinesis -> Lambda is at-least-once; duplicates are removed by the worker (event_id primary key).
CloudFront delivers real-time logs best-effort; residual loss is measured by reconciling CloudFront request
metrics against ingested clicks (docs/analytics.md).
"""
import base64
import hashlib
import hmac
import ipaddress
import json
import os
from datetime import datetime, timezone

FIELDS = ["timestamp", "c-ip", "cs-method", "cs-uri-stem", "sc-status", "x-edge-request-id",
          "x-edge-result-type", "cs-user-agent", "cs-referer", "c-country"]

_producer = None
_hash_key = None


def _secret(arn):
    import boto3  # available in the Lambda runtime
    return boto3.client("secretsmanager").get_secret_value(SecretId=arn)["SecretString"]


def _init():
    global _producer, _hash_key
    if _producer is None:
        from kafka import KafkaProducer  # vendored (requirements.txt)
        creds = json.loads(_secret(os.environ["KAFKA_SECRET_ARN"]))
        _producer = KafkaProducer(
            bootstrap_servers=os.environ["KAFKA_BOOTSTRAP"].split(","),
            security_protocol="SASL_SSL", sasl_mechanism="SCRAM-SHA-512",
            sasl_plain_username=creds["username"], sasl_plain_password=creds["password"],
            acks="all", linger_ms=5, compression_type="lz4", retries=5)
        _hash_key = hashlib.sha256(_secret(os.environ["VISITOR_HASH_SECRET_ARN"]).encode()).digest()


def _dash(v):
    return None if v in (None, "", "-") else v


def truncate_ip(ip):
    try:
        addr = ipaddress.ip_address(ip)
    except ValueError:
        return None
    if addr.version == 4:
        return str(ipaddress.ip_network(f"{ip}/24", strict=False))
    return str(ipaddress.ip_network(f"{ip}/48", strict=False))


def visitor_hash(key, ip, ua):
    digest = hmac.new(key, f"{ip}|{ua or ''}".encode(), hashlib.sha256).digest()
    return int.from_bytes(digest[:8], "big")


def to_click(line, key):
    """Map one tab-separated real-time log line to the click-events JSON schema (or None if not a click)."""
    values = line.rstrip("\n").split("\t")
    if len(values) != len(FIELDS):
        return None
    r = dict(zip(FIELDS, values))
    if r["cs-method"] != "GET" or r["sc-status"] != "302":
        return None
    code = r["cs-uri-stem"].lstrip("/")
    if not code or "/" in code:
        return None
    from urllib.parse import unquote
    ua = _dash(unquote(r["cs-user-agent"]))
    ts = datetime.fromtimestamp(float(r["timestamp"]), tz=timezone.utc)
    result = r["x-edge-result-type"]
    return {
        "event_id": r["x-edge-request-id"],
        "short_code": code,
        "occurred_at": ts.isoformat().replace("+00:00", "Z"),
        "source": "edge",
        "cache_status": "hit" if result in ("Hit", "RefreshHit") else "miss",
        "ip_prefix": truncate_ip(r["c-ip"]),
        "visitor_hash": visitor_hash(key, r["c-ip"], ua),
        "user_agent": ua[:512] if ua else None,
        "referrer": (_dash(r["cs-referer"]) or None),
        "country": _dash(r["c-country"]),
        "degraded": False,
    }


def handle(event, context):
    _init()
    failures = []
    for record in event["Records"]:
        try:
            line = base64.b64decode(record["kinesis"]["data"]).decode("utf-8")
            click = to_click(line, _hash_key)
            if click:
                _producer.send(os.environ["KAFKA_TOPIC"], key=click["event_id"].encode(), value=json.dumps(click).encode())
        except Exception:  # noqa: BLE001 - report the record, let Lambda retry/bisect
            failures.append({"itemIdentifier": record["kinesis"]["sequenceNumber"]})
    _producer.flush(timeout=30)
    return {"batchItemFailures": failures}
