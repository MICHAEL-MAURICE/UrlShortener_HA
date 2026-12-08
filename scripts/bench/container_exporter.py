#!/usr/bin/env python3
"""Per-container CPU/memory exporter for hosts where cAdvisor cannot see containers (cgroup v1 + Docker with the
containerd snapshotter, as in the benchmark VM). Reads /sys/fs/cgroup directly, maps container ids to compose
service names, and serves cAdvisor-compatible metric names on :9338/metrics so the Grafana dashboard and
scripts/bench/collect.py work unchanged. Also supports cgroup v2 (/sys/fs/cgroup/system.slice/docker-<id>.scope).

Runs as the compose service "container-exporter" (monitoring profile) with /sys/fs/cgroup and the Docker socket
mounted read-only, or directly on a host: container_exporter.py [--port 9338] [--cgroup-root /sys/fs/cgroup]
"""
import argparse, http.client, http.server, json, socket, threading, time

ap = argparse.ArgumentParser()
ap.add_argument("--port", type=int, default=9338)
ap.add_argument("--cgroup-root", default="/sys/fs/cgroup")
ap.add_argument("--docker-socket", default="/var/run/docker.sock")
a = ap.parse_args()
containers = {}  # full id -> (name, service)
lock = threading.Lock()

class UnixHTTPConnection(http.client.HTTPConnection):
    def __init__(self, path):
        super().__init__("localhost", timeout=10)
        self.path = path
    def connect(self):
        self.sock = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
        self.sock.connect(self.path)

def refresh():
    """Maps container ids to compose service names via the Docker Engine API (GET /containers/json)."""
    while True:
        try:
            c = UnixHTTPConnection(a.docker_socket)
            c.request("GET", "/containers/json")
            items = json.loads(c.getresponse().read())
            with lock:
                containers.clear()
                for it in items:
                    name = (it.get("Names") or ["/?"])[0].lstrip("/")
                    containers[it["Id"]] = (name, it.get("Labels", {}).get("com.docker.compose.service", name))
        except Exception:  # noqa: BLE001
            pass
        time.sleep(5)

def read(path):
    try:
        with open(path) as f:
            return f.read()
    except OSError:
        return None

def sample():
    lines = ["# TYPE container_cpu_usage_seconds_total counter", "# TYPE container_memory_working_set_bytes gauge"]
    with lock:
        items = list(containers.items())
    for cid, (name, svc) in items:
        lbl = f'name="{name}",service="{svc}",container_label_com_docker_compose_service="{svc}"'
        v1 = f"{a.cgroup_root}/cpuacct/docker/{cid}/cpuacct.usage"
        v2 = f"{a.cgroup_root}/system.slice/docker-{cid}.scope"
        cpu = read(v1)
        if cpu is not None:
            usage = int(cpu) / 1e9
            mem = int(read(f"{a.cgroup_root}/memory/docker/{cid}/memory.usage_in_bytes") or 0)
            stat = read(f"{a.cgroup_root}/memory/docker/{cid}/memory.stat") or ""
            inactive = next((int(l.split()[1]) for l in stat.splitlines() if l.startswith("total_inactive_file ")), 0)
        else:
            st = read(f"{v2}/cpu.stat") or ""
            usage = next((int(l.split()[1]) / 1e6 for l in st.splitlines() if l.startswith("usage_usec ")), 0)
            mem = int(read(f"{v2}/memory.current") or 0)
            ms = read(f"{v2}/memory.stat") or ""
            inactive = next((int(l.split()[1]) for l in ms.splitlines() if l.startswith("inactive_file ")), 0)
        lines.append(f"container_cpu_usage_seconds_total{{{lbl}}} {usage:.6f}")
        lines.append(f"container_memory_working_set_bytes{{{lbl}}} {max(0, mem - inactive)}")
    return "\n".join(lines) + "\n"

class H(http.server.BaseHTTPRequestHandler):
    def do_GET(self):
        body = sample().encode()
        self.send_response(200); self.send_header("Content-Type", "text/plain; version=0.0.4"); self.end_headers(); self.wfile.write(body)
    def log_message(self, *args): pass

threading.Thread(target=refresh, daemon=True).start()
time.sleep(1)
http.server.ThreadingHTTPServer(("0.0.0.0", a.port), H).serve_forever()
