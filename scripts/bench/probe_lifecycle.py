#!/usr/bin/env python3
"""Invalidation / expiry correctness under load.

probe_lifecycle.py --edge http://localhost:8080 --origin http://localhost:8081 --out DIR [--links 20] [--rate-per-link 50]
1. creates N links (owner dev-key-loadtest) + N links that expire after EXPIRE_S seconds;
2. hammers all of them through the edge (each link ~rate-per-link rps) in background threads;
3. disables the first group via the API, then records for every link the time from the disable (or expiry) to the
   first 404 at the edge and at the origin, and counts any 302 served after +EdgeMaxTtl (= correctness violation).
"""
import datetime, argparse, json, os, threading, time, urllib.error, urllib.request

ap = argparse.ArgumentParser()
ap.add_argument("--edge", default="http://localhost:8080"); ap.add_argument("--origin", default="http://localhost:8081")
ap.add_argument("--api", default="http://localhost:8080"); ap.add_argument("--out", required=True)
ap.add_argument("--links", type=int, default=20); ap.add_argument("--rate-per-link", type=float, default=50)
ap.add_argument("--expire-s", type=int, default=20); ap.add_argument("--bound-s", type=float, default=60)
a = ap.parse_args()
os.makedirs(a.out, exist_ok=True)
opener = urllib.request.build_opener(urllib.request.ProxyHandler({}), type("NoRedirect", (urllib.request.HTTPRedirectHandler,), {"redirect_request": lambda *x: None})())

def call(method, url, body=None, key="dev-key-loadtest"):
    req = urllib.request.Request(url, method=method, data=json.dumps(body).encode() if body is not None else None,
                                 headers={"content-type": "application/json", "authorization": f"Bearer {key}"})
    try:
        with opener.open(req, timeout=5) as r: return r.status, r.read()
    except urllib.error.HTTPError as e: return e.code, e.read()
    except Exception: return 0, b""

expires_at = {}
def create(expires=None):
    body = {"long_url": f"https://example.com/probe/{time.time_ns()}"}
    if expires: body["expires_in_seconds"] = expires
    s, b = call("POST", f"{a.api}/api/v1/shorten", body)
    assert s == 201, (s, b)
    j = json.loads(b)
    if j.get("expires_at"):   # the link's own expiry instant (same host clock as this probe)
        expires_at[j["short_code"]] = datetime.datetime.fromisoformat(j["expires_at"].replace("Z", "+00:00")).timestamp()
    return j["short_code"]

disable = [create() for _ in range(a.links)]
expire = [create(a.expire_s) for _ in range(a.links)]
created_at = time.time()
stats = {c: {"first404_edge": None, "first404_origin": None, "late302": 0, "requests": 0} for c in disable + expire}
event_time = {}
stop = threading.Event()

def hammer(code):
    interval = 1.0 / a.rate_per_link
    while not stop.is_set():
        for base, key in ((a.edge, "first404_edge"), (a.origin, "first404_origin")):
            s, _ = call("GET", f"{base}/{code}")
            st = stats[code]; st["requests"] += 1
            t0 = event_time.get(code)
            if t0 is not None and s == 404 and st[key] is None: st[key] = time.time() - t0
            if t0 is not None and s == 302 and time.time() - t0 > a.bound_s: st["late302"] += 1
        time.sleep(interval)

threads = [threading.Thread(target=hammer, args=(c,), daemon=True) for c in disable + expire]
for t in threads: t.start()
time.sleep(5)                                    # warm all caches (edge, L1, Redis)
for c in disable:
    s, _ = call("POST", f"{a.api}/api/v1/links/{c}/disable", {"reason": "probe"})
    event_time[c] = time.time()
for c in expire:
    event_time[c] = expires_at.get(c, created_at + a.expire_s)
deadline = max(created_at + a.expire_s, time.time()) + a.bound_s + 10
while time.time() < deadline and any(v["first404_edge"] is None or v["first404_origin"] is None for v in stats.values()):
    time.sleep(0.5)
time.sleep(3); stop.set()
def summarize(codes, key):
    vals = sorted(stats[c][key] for c in codes if stats[c][key] is not None)
    missing = sum(1 for c in codes if stats[c][key] is None)
    return {"n": len(codes), "observed": len(vals), "never_404": missing, "p50_s": vals[len(vals)//2] if vals else None, "max_s": vals[-1] if vals else None}
res = {"disable_to_404_edge": summarize(disable, "first404_edge"), "disable_to_404_origin": summarize(disable, "first404_origin"),
       "expiry_to_404_edge": summarize(expire, "first404_edge"), "expiry_to_404_origin": summarize(expire, "first404_origin"),
       "late_302_after_bound": sum(v["late302"] for v in stats.values()), "probe_requests": sum(v["requests"] for v in stats.values()),
       "bound_s": a.bound_s, "per_link": stats}
json.dump(res, open(os.path.join(a.out, "lifecycle-probe.json"), "w"), indent=1)
print(json.dumps({k: v for k, v in res.items() if k != "per_link"}, indent=1))
