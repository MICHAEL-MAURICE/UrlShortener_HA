#!/usr/bin/env python3
"""Builds every chart in results/charts/ from raw results, and writes the exact data behind each chart to
results/charts/data/<chart>.csv. Re-runnable: charts only reflect result directories that exist.
usage: python3 scripts/bench/report.py [--results results]"""
import argparse, csv, glob, io, json, os, statistics, subprocess
import matplotlib
matplotlib.use("Agg")
import matplotlib.pyplot as plt

ap = argparse.ArgumentParser(); ap.add_argument("--results", default="results"); a = ap.parse_args()
R = a.results; CH = os.path.join(R, "charts"); DATA = os.path.join(CH, "data")
os.makedirs(DATA, exist_ok=True)
plt.rcParams.update({"figure.figsize": (9, 5), "axes.grid": True, "grid.alpha": 0.3, "font.size": 10})

def rows(path_glob):
    out = []
    for d in sorted(glob.glob(path_glob)):
        txt = subprocess.run(["python3", "scripts/bench/summarize.py", d], capture_output=True, text=True).stdout
        out += [dict(r, _dir=d) for r in csv.DictReader(io.StringIO(txt))]
    return out

def save(name, header, data):
    with open(os.path.join(DATA, name + ".csv"), "w", newline="") as f:
        w = csv.writer(f); w.writerow(header); w.writerows(data)

def f(x, default=0.0):
    try: return float(x)
    except (TypeError, ValueError): return default

def latest(pattern):
    m = sorted(glob.glob(pattern)); return m[-1] if m else None

# ---------------------------------------------------------------- stress sweeps: RPS vs latency / CPU / errors
def stress_charts(tag):
    sweeps = {}
    for d in sorted(glob.glob(f"{R}/stress/*-{tag}-*")):
        name = d.rsplit(f"-{tag}-", 1)[1]
        sweeps[name] = sorted([r for r in rows(d) if r["scenario"] != "warm"], key=lambda r: f(r["offered_rps"]))
    if not sweeps: return
    for metric, ylabel, fname, log in (("lat", "read latency (ms, from intended send time)", f"rps-vs-latency-{tag}", True),
                                       ("cpu", "host CPU busy (4 cores = 1.0)", f"rps-vs-cpu-{tag}", False),
                                       ("err", "error rate", f"rps-vs-error-rate-{tag}", False)):
        plt.figure(); data = []
        for name, rs in sweeps.items():
            x = [f(r["offered_rps"]) for r in rs]
            if metric == "lat":
                for p, style in (("p50", ":"), ("p95", "-"), ("p99", "--")):
                    y = [f(r[p]) for r in rs]; plt.plot(x, y, style, marker="o", label=f"{name} {p}")
                data += [[name, r["offered_rps"], r["achieved_rps"], r["p50"], r["p95"], r["p99"], r["p999"], r["max"], r["pass"]] for r in rs]
            elif metric == "cpu":
                plt.plot(x, [f(r["host_cpu_busy"]) for r in rs], marker="o", label=f"{name} host")
                plt.plot(x, [f(r["cpu_redirect"]) + f(r["cpu_edge"]) + f(r["cpu_lb"]) for r in rs], "--", marker=".", label=f"{name} edge+lb+redirect (cores)")
                data += [[name, r["offered_rps"], r["host_cpu_busy"], r["cpu_redirect"], r["cpu_edge"], r["cpu_lb"], r["cpu_postgres"], r["cpu_worker"], r["cpu_dynamodb"], r["cpu_redis"], r["cpu_redpanda"]] for r in rs]
            else:
                plt.plot(x, [f(r["error_rate"]) for r in rs], marker="o", label=name)
                data += [[name, r["offered_rps"], r["error_rate"], r["timeout_rate"], r["dropped"], r["kafka_lag_growth_per_s"]] for r in rs]
        if metric == "lat":
            plt.yscale("log"); plt.axhline(100, color="red", lw=0.8, ls=":"); plt.text(plt.xlim()[0], 105, "p95 SLO 100 ms", color="red", fontsize=8)
            save(fname, ["sweep", "offered_rps", "achieved_rps", "p50_ms", "p95_ms", "p99_ms", "p999_ms", "max_ms", "pass"], data)
        elif metric == "cpu":
            save(fname, ["sweep", "offered_rps", "host_cpu_busy", "redirect", "edge", "lb", "postgres", "worker", "dynamodb", "redis", "redpanda"], data)
        else:
            save(fname, ["sweep", "offered_rps", "error_rate", "timeout_rate", "dropped", "kafka_lag_growth_per_s"], data)
        plt.xlabel("offered load (requests/s, open loop)"); plt.ylabel(ylabel); plt.title(f"{fname} ({tag} optimizations)")
        plt.legend(fontsize=7); plt.tight_layout(); plt.savefig(os.path.join(CH, fname + ".png"), dpi=110); plt.close()

for tag in ("before", "after"):
    stress_charts(tag)

# ---------------------------------------------------------------- before/after (stress knees + historical)
def knee(tag, name):
    d = latest(f"{R}/stress/*-{tag}-{name}")
    if not d: return None
    ok = [r for r in rows(d) if r["pass"] == "True"]
    return max(ok, key=lambda r: f(r["offered_rps"])) if ok else None
ba = []
for name in ("edge-mixed", "origin-mixed", "origin-uniform200k", "write-only"):
    b, aft = knee("before", name), knee("after", name)
    if b or aft:
        ba.append([name, b["offered_rps"] if b else "", aft["offered_rps"] if aft else "", b["p95"] if b else "", aft["p95"] if aft else ""])
if ba:
    save("before-after-max-passing-step", ["sweep", "before_max_pass_rps", "after_max_pass_rps", "before_p95_ms", "after_p95_ms"], ba)
    plt.figure(); x = range(len(ba)); wdt = 0.38
    plt.bar([i - wdt / 2 for i in x], [f(r[1]) for r in ba], wdt, label="before"); plt.bar([i + wdt / 2 for i in x], [f(r[2]) for r in ba], wdt, label="after")
    plt.xticks(list(x), [r[0] for r in ba]); plt.ylabel("highest passing step (rps): p95<100 ms, p99<250 ms, errors<0.1 %")
    plt.title("Before vs after optimizations (open loop, SUT on 3 pinned vCPUs)"); plt.legend(); plt.tight_layout()
    plt.savefig(os.path.join(CH, "before-after.png"), dpi=110); plt.close()

hist = os.path.join(R, "historical", "2026-11-18-phase1")
hb = latest(f"{R}/baseline/*-historical")
if os.path.isdir(hist) and hb:
    old = {}
    for t in ("edge", "origin"):
        for run in json.load(open(os.path.join(hist, f"load-{t}.json")))["runs"]:
            old[f"{t}-{run['scenario']}-{run['cache']}"] = run["reads"]["rps"]
    new = {}
    for r in rows(hb):
        n = r["run"].split("/")[-1]
        if n.endswith(("-r1", "-r2", "-r3", "-r4")) and "PERTURB" not in n:
            new.setdefault(n.rsplit("-r", 1)[0], []).append(f(r["redirects_per_second"]))
    perturbed = open(os.path.join(hb, "PERTURBED-RUNS.txt")).read() if os.path.exists(os.path.join(hb, "PERTURBED-RUNS.txt")) else ""
    data = []
    for k in old:
        vals = [v for i, v in enumerate(new.get(k, []), 1) if f"{k}-r{i}:" not in perturbed]
        if vals:
            data.append([k, old[k], statistics.median(vals), min(vals), max(vals), len(vals)])
    save("historical-vs-now", ["scenario", "phase1_reads_per_s", "now_median_reads_per_s", "now_min", "now_max", "repetitions"], data)
    plt.figure(figsize=(11, 5)); x = range(len(data)); wdt = 0.38
    plt.bar([i - wdt / 2 for i in x], [r[1] for r in data], wdt, label="phase 1 (Nov 2026, 1 run)")
    plt.bar([i + wdt / 2 for i in x], [r[2] for r in data], wdt, yerr=[[r[2] - r[3] for r in data], [r[4] - r[2] for r in data]], capsize=3, label="now, median of 3 (min–max)")
    plt.xticks(list(x), [r[0] for r in data], rotation=30, ha="right"); plt.ylabel("redirects/s (closed loop, 64 VUs, 20 s)")
    plt.title("Historical-equivalent baseline: phase 1 vs current code"); plt.legend(); plt.tight_layout()
    plt.savefig(os.path.join(CH, "historical-vs-now.png"), dpi=110); plt.close()

# ---------------------------------------------------------------- scaling
def host_of(d):
    for e in sorted(glob.glob(f"{d}/n*/rate-*/environment.txt")):
        for line in open(e):
            if line.startswith("cpu_model="): return line.split("=", 1)[1].strip().replace("Intel(R) Xeon(R) Processor ", "Xeon ")
    return "unknown host"

for kind in ("fixed", "expansion"):
    # One line per complete series (>= 3 replica counts). Series from different hosts are never merged: the VM was
    # restarted onto a slower host between the 1-8 series and the 1-16 series (results/scaling/*/NOTES.txt).
    series = []
    for d in sorted(glob.glob(f"{R}/scaling/*-redirect-{kind}")):
        if not os.path.exists(f"{d}/scaling.csv"): continue
        sc = [r for r in csv.DictReader(open(f"{d}/scaling.csv")) if f(r["max_sustainable_rps"]) > 0]
        if len(list(csv.DictReader(open(f"{d}/scaling.csv")))) >= 3 and sc: series.append((d, sc))
    if not series: continue
    data = []
    fig, ax = plt.subplots(1, 2, figsize=(12, 4.5))
    for d, sc in series:
        label = f"{os.path.basename(d)[:8]} ({host_of(d)})"
        base = f(sc[0]["max_sustainable_rps"]); n0 = int(sc[0]["replicas"])
        rows_ = [[r["replicas"], r["cpus_total"], r["max_sustainable_rps"], round(f(r["max_sustainable_rps"]) / base, 2),
                  round(f(r["max_sustainable_rps"]) / base / (int(r["replicas"]) / n0) * 100, 1), r["p95_at_max"], r["redirect_cpu_at_max"], r["lb_cpu_at_max"], d] for r in sc]
        data += rows_
        n = [int(r[0]) for r in rows_]
        ax[0].plot(n, [f(r[2]) for r in rows_], marker="o", label=label)
        ax[1].plot(n, [r[4] for r in rows_], marker="s", label=label)
    ax[0].set_xlabel("redirect replicas"); ax[0].set_ylabel("max sustainable requests/s"); ax[0].legend(fontsize=8); ax[0].set_xscale("log", base=2)
    ax[1].axhline(100, color="gray", ls=":"); ax[1].set_xlabel("redirect replicas"); ax[1].set_ylabel("scaling efficiency % (vs first count)")
    ax[1].set_xscale("log", base=2); ax[1].legend(fontsize=8)
    save(f"scaling-{kind}", ["replicas", "cpus_total", "max_sustainable_rps", "speedup", "scaling_efficiency_pct", "p95_ms_at_max", "redirect_cpu_cores", "lb_cpu_cores", "source_dir"], data)
    fig.suptitle(f"Redirect tier scaling — {kind}-resource experiment (one 4-vCPU VM per series)"); fig.tight_layout()
    fig.savefig(os.path.join(CH, f"scaling-{kind}.png"), dpi=110); plt.close(fig)

# ---------------------------------------------------------------- analytics
for d in sorted(glob.glob(f"{R}/analytics/*")):
    if not os.path.exists(f"{d}/drain.csv"): continue
    name = os.path.basename(d)
    dr = list(csv.DictReader(open(f"{d}/drain.csv")))
    if not dr: continue
    save(f"analytics-{name}", list(dr[0].keys()), [list(r.values()) for r in dr])
    fig, ax = plt.subplots(1, 2, figsize=(12, 4.5))
    ax[0].bar([r["workers"] for r in dr], [f(r["throughput_processing_eps"]) for r in dr])
    ax[0].set_xlabel("workers"); ax[0].set_ylabel("events persisted / s"); ax[0].set_title("drain throughput")
    for r in dr:
        lp = f"{d}/workers-{r['workers']}/lag.csv"
        if os.path.exists(lp):
            pts = [(f(x["t_s"]), f(x["lag"])) for x in csv.DictReader(open(lp)) if x["lag"]]
            ax[1].plot([p[0] for p in pts], [p[1] for p in pts], label=f"{r['workers']} worker(s)")
    ax[1].set_xlabel("seconds since workers started"); ax[1].set_ylabel("consumer lag (events)"); ax[1].legend(); ax[1].set_title("backlog drain")
    fig.suptitle(f"Analytics pipeline — {name}"); fig.tight_layout(); fig.savefig(os.path.join(CH, f"analytics-{name}.png"), dpi=110); plt.close(fig)

# ---------------------------------------------------------------- caching
layer_dirs = [x for x in sorted(glob.glob(f"{R}/caching/*")) if glob.glob(f"{x}/layers-*")]
d = layer_dirs[-1] if layer_dirs else None
if d:
    cr = [r for r in rows(d) if r["scenario"].startswith(("layers-", "edge-", "stampede-", "negative-"))]
    data = [[r["scenario"], r["achieved_rps"], r["p50"], r["p95"], r["p99"], r["edge_hit_ratio"], r["layer_local"], r["layer_redis"], r["layer_store"],
             r["cpu_dynamodb"], r["cpu_redis"], r["cpu_redirect"], r["error_rate"]] for r in cr]
    save("cache-layers", ["scenario", "achieved_rps", "p50_ms", "p95_ms", "p99_ms", "edge_hit_ratio", "served_l1", "served_redis", "served_store",
                          "cpu_dynamodb", "cpu_redis", "cpu_redirect", "error_rate"], data)
    lay = [r for r in data if r[0].startswith("layers-")]
    if lay:
        fig, ax = plt.subplots(1, 2, figsize=(13, 5)); labels = [r[0].replace("layers-", "") for r in lay]
        tot = [max(1, f(r[6]) + f(r[7]) + f(r[8])) for r in lay]
        b1 = [f(r[6]) / t for r, t in zip(lay, tot)]; b2 = [f(r[7]) / t for r, t in zip(lay, tot)]; b3 = [f(r[8]) / t for r, t in zip(lay, tot)]
        ax[0].barh(labels, b1, label="L1 (in-process)"); ax[0].barh(labels, b2, left=b1, label="Redis")
        ax[0].barh(labels, b3, left=[x + y for x, y in zip(b1, b2)], label="DynamoDB"); ax[0].set_xlabel("share of origin lookups"); ax[0].legend(fontsize=8)
        ax[1].barh(labels, [f(r[3]) for r in lay]); ax[1].set_xlabel("read p95 (ms)")
        fig.suptitle("Cache-layer contribution at a fixed offered rate (origin, no edge)"); fig.tight_layout()
        fig.savefig(os.path.join(CH, "cache-hit-ratios.png"), dpi=110); plt.close(fig)

# ---------------------------------------------------------------- analytics: worker scaling by partition-key strategy
ws = []
for label, pat in (("key = event_id (before)", "*-worker-scaling"), ("key = short code (KeySpread 1)", "*-worker-scaling-keyspread1"),
                   ("KeySpread 4", "*-worker-scaling-keyspread4")):
    d = latest(f"{R}/analytics/{pat}")
    if not d: continue
    for r in csv.DictReader(open(f"{d}/drain.csv")):
        invalid = os.path.exists(f"{d}/workers-{r['workers']}/INVALID.txt")
        ws.append([label, r["workers"], r["throughput_processing_eps"], r["lost"], "invalid" if invalid else "ok"])
if ws:
    save("analytics-worker-scaling", ["partition_key", "workers", "events_per_s", "lost", "status"], ws)
    plt.figure()
    for label in dict.fromkeys(r[0] for r in ws):
        pts = [(int(r[1]), f(r[2])) for r in ws if r[0] == label and r[4] == "ok"]
        plt.plot([p[0] for p in pts], [p[1] for p in pts], marker="o", label=label)
    plt.xscale("log", base=2); plt.xlabel("analytics workers"); plt.ylabel("events persisted / s (300k-event drain)")
    plt.title("Analytics throughput vs workers (worker + PostgreSQL on a shared 4-vCPU VM)"); plt.legend(); plt.tight_layout()
    plt.savefig(os.path.join(CH, "analytics-worker-scaling.png"), dpi=110); plt.close()

# ---------------------------------------------------------------- timelines (spike, chaos)
def timeline(d):
    p = f"{d}/timeline.csv"
    return list(csv.DictReader(open(p))) if os.path.exists(p) else []

def plot_timeline(ax, tl, title, marks=()):
    t = [int(r["second"]) for r in tl]
    ax.plot(t, [f(r["ok"]) for r in tl], label="2xx/3xx per s", color="tab:green")
    ax.plot(t, [f(r["errors"]) for r in tl], label="errors per s", color="tab:red")
    ax.plot(t, [f(r["offered"]) for r in tl], ":", label="offered per s", color="gray")
    ax2 = ax.twinx(); ax2.plot(t, [f(r["p99_ms"]) for r in tl], color="tab:purple", lw=0.8, label="p99 ms")
    ax2.set_yscale("symlog", linthresh=10); ax2.set_ylabel("p99 ms (per second)")
    for m in marks: ax.axvline(m, color="black", ls="--", lw=0.7)
    ax.set_title(title, fontsize=9); ax.set_xlabel("second")

for d in sorted(glob.glob(f"{R}/spike/*/*/")):
    tl = timeline(d)
    if not tl: continue
    name = "spike-" + os.path.basename(os.path.dirname(d.rstrip("/"))) .split("-", 1)[-1] + "-" + os.path.basename(d.rstrip("/"))
    fig, ax = plt.subplots(figsize=(10, 4.5)); plot_timeline(ax, tl, name); ax.legend(fontsize=7, loc="upper left")
    fig.tight_layout(); fig.savefig(os.path.join(CH, name + ".png"), dpi=110); plt.close(fig)
    save(name, list(tl[0].keys()), [list(r.values()) for r in tl])

def invalid_in(d):
    p = os.path.join(d, "INVALID-RUNS.txt")
    return open(p).read() if os.path.exists(p) else ""

# Latest valid run per experiment (runs listed as INVALID in their directory's INVALID-RUNS.txt are skipped; after-fix
# directories, marked AFTER-FIX.txt, get their own chart so the main grid shows the pre-fix build consistently).
chaos_dirs = sorted(glob.glob(f"{R}/chaos/2*Z"))
latest_valid = {}
for cdir in chaos_dirs:
    if os.path.exists(f"{cdir}/AFTER-FIX.txt"): continue
    inv = invalid_in(cdir)
    for e in sorted(glob.glob(f"{cdir}/*/")):
        name = os.path.basename(e.rstrip("/"))
        if not timeline(e) or f"- {name}: INVALID" in inv or f"- {name}, \"after\" phase: INVALID" in inv: continue
        latest_valid[name] = e
after_fix = sorted(os.path.dirname(p) for p in glob.glob(f"{R}/chaos/*/AFTER-FIX.txt"))
after_fix_exps = sorted(glob.glob(after_fix[-1] + "/*/")) if after_fix else []
for title, fname, exps in (("Failure injection under 2,000 rps — pre-fix build, latest valid run per experiment", "chaos-timelines", sorted(latest_valid.values(), key=lambda e: os.path.basename(e.rstrip("/")))),
                           ("After the invalidation-publish deadline fix", "chaos-redis-fix", after_fix_exps)):
    exps = [e for e in exps if timeline(e)]
    save(fname + "-runs", ["experiment_dir"], [[e] for e in exps])
    if exps:
        cols = 2; rws = (len(exps) + 1) // 2
        fig, axs = plt.subplots(rws, cols, figsize=(14, 3.2 * rws), squeeze=False)
        marks = []
        for i, e in enumerate(exps):
            meta = {}
            if os.path.exists(f"{e}/chaos.json"): meta = json.load(open(f"{e}/chaos.json"))
            mk = [meta.get("inject_s"), meta.get("recover_s")]
            plot_timeline(axs[i // cols][i % cols], timeline(e), os.path.basename(e.rstrip("/")), [m for m in mk if m is not None])
        axs[0][0].legend(fontsize=7, loc="lower left")
        for j in range(len(exps), rws * cols): axs[j // cols][j % cols].axis("off")
        fig.suptitle(title + " (dashed lines: inject / recover)"); fig.tight_layout()
        fig.savefig(os.path.join(CH, fname + ".png"), dpi=100); plt.close(fig)

# ---------------------------------------------------------------- soak: per-minute latency, lag, memory
for d in sorted(glob.glob(f"{R}/soak/*/")):
    tl = timeline(d)
    if not tl: continue
    name = "soak-" + os.path.basename(d.rstrip("/")).split("-", 1)[-1]
    per_min = {}
    for r in tl:
        per_min.setdefault(int(r["second"]) // 60, []).append(r)
    data = [[m, round(statistics.median(f(x["p95_ms"]) for x in v), 2), max(f(x["p99_ms"]) for x in v), sum(f(x["errors"]) for x in v),
             sum(f(x["ok"]) for x in v) / len(v)] for m, v in sorted(per_min.items())]
    res = {}
    if os.path.exists(f"{d}/resources.csv"):
        for r in csv.DictReader(open(f"{d}/resources.csv")):
            res.setdefault((r["metric"], r["label"]), []).append((int(r["unix_time"]), f(r["value"])))
    lag = res.get(("kafka_consumer_lag", ""), []) or next((v for k, v in res.items() if k[0] == "kafka_consumer_lag"), [])
    mem = next((v for k, v in res.items() if k[0] == "memory_bytes_by_service" and "redirect" in k[1]), [])
    save(name, ["minute", "median_p95_ms", "max_p99_ms", "errors", "ok_per_s"], data)
    fig, ax = plt.subplots(1, 3, figsize=(15, 4))
    ax[0].plot([x[0] for x in data], [x[1] for x in data], marker=".", label="median per-second p95")
    ax[0].plot([x[0] for x in data], [x[2] for x in data], marker=".", label="max per-second p99"); ax[0].set_yscale("log")
    ax[0].set_xlabel("minute"); ax[0].set_ylabel("ms"); ax[0].legend(fontsize=7); ax[0].set_title("latency")
    if lag:
        t0 = lag[0][0]; ax[1].plot([(t - t0) / 60 for t, _ in lag], [v for _, v in lag]); ax[1].set_title("Kafka consumer lag (events)"); ax[1].set_xlabel("minute")
    if mem:
        t0 = mem[0][0]; ax[2].plot([(t - t0) / 60 for t, _ in mem], [v / 2**20 for _, v in mem]); ax[2].set_title("redirect memory (MiB, sum of replicas)"); ax[2].set_xlabel("minute")
    fig.suptitle(name); fig.tight_layout(); fig.savefig(os.path.join(CH, name + ".png"), dpi=110); plt.close(fig)

# ---------------------------------------------------------------- final knee: 3 repetitions per path, median and range
knee_rows = {}
for d in sorted(glob.glob(f"{R}/stress/*-final-*-mixed-r*")):
    path = "edge" if "-final-edge-" in d else "origin"; rep = d.rsplit("-r", 1)[-1]
    for r in rows(d):
        if r["scenario"] == "warm": continue
        knee_rows.setdefault(path, []).append([path, rep, r["offered_rps"], r["achieved_rps"], r["p50"], r["p95"], r["p99"],
                                               r["error_rate"], r["dropped"], r["kafka_lag_growth_per_s"], r["pass"]])
if knee_rows:
    save("final-knee", ["path", "rep", "offered_rps", "achieved_rps", "p50_ms", "p95_ms", "p99_ms", "error_rate", "dropped",
                        "kafka_lag_growth_per_s", "pass"], [x for v in knee_rows.values() for x in v])
    fig, ax = plt.subplots(1, 2, figsize=(13, 4.5))
    for i, (path, rs) in enumerate(sorted(knee_rows.items())):
        by_rate = {}
        for x in rs: by_rate.setdefault(round(f(x[2]) / 500) * 500, []).append(x)
        rates = sorted(by_rate)
        for col, label, style in ((5, "p95", "-"), (6, "p99", "--")):
            med = [statistics.median(f(x[col]) for x in by_rate[r]) for r in rates]
            ax[i].plot(rates, med, style, marker="o", label=f"{label} median of {len(by_rate[rates[0]])}")
            ax[i].fill_between(rates, [min(f(x[col]) for x in by_rate[r]) for r in rates], [max(f(x[col]) for x in by_rate[r]) for r in rates], alpha=0.15)
        for r in rates:
            ax[i].annotate(f"{sum(x[10] == 'True' for x in by_rate[r])}/{len(by_rate[r])} pass", (r, 0.03), xycoords=("data", "axes fraction"), fontsize=8, ha="center")
        ax[i].axhline(100, color="red", lw=0.8, ls=":"); ax[i].set_yscale("log"); ax[i].set_xlabel("offered rps (open loop, mixed 100:1)")
        ax[i].set_ylabel("read latency ms (min–max band)"); ax[i].set_title(f"{path} path — final build"); ax[i].legend(fontsize=8)
    fig.tight_layout(); fig.savefig(os.path.join(CH, "final-knee.png"), dpi=110); plt.close(fig)

print("charts:", sorted(os.path.basename(p) for p in glob.glob(f"{CH}/*.png")))
