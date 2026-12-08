// k6 cross-check for the custom generator (open-loop, constant/ramping arrival rate).
// Run (Docker, pinned to the generator core, host network):
//   docker run --rm --network host --cpuset-cpus 3 -v "$PWD:/w" -w /w grafana/k6:0.57.0 run \
//     -e TARGET=http://localhost:8080 -e DATASET=results/datasets/u-50000.txt -e RATE=5000 -e DURATION=60s \
//     --summary-export results/.../k6-summary.json tools/k6/redirect.js
// Redirects are NOT followed (maxRedirects: 0): we measure the shortener, never the destination site.
import http from 'k6/http';
import { check } from 'k6';
import { SharedArray } from 'k6/data';

const codes = new SharedArray('codes', () => open(__ENV.DATASET).split('\n').filter((l) => l.length > 0));
const rate = parseInt(__ENV.RATE || '1000');
const duration = __ENV.DURATION || '60s';
const writeFraction = parseFloat(__ENV.WRITE_FRACTION || '0');
const target = __ENV.TARGET || 'http://localhost:8080';

export const options = {
  discardResponseBodies: true,
  maxRedirects: 0,
  scenarios: {
    load: {
      executor: 'constant-arrival-rate',
      rate, timeUnit: '1s', duration,
      preAllocatedVUs: parseInt(__ENV.PREALLOCATED_VUS || '500'),
      maxVUs: parseInt(__ENV.MAX_VUS || '5000'),
    },
  },
  thresholds: {
    'http_req_duration{kind:read}': [`p(95)<${__ENV.MAX_P95_MS || 100}`, `p(99)<${__ENV.MAX_P99_MS || 250}`],
    checks: ['rate>0.999'],
    dropped_iterations: ['count<1'],
  },
  summaryTrendStats: ['avg', 'min', 'med', 'p(90)', 'p(95)', 'p(99)', 'p(99.9)', 'max'],
};

export default function () {
  if (writeFraction > 0 && Math.random() < writeFraction) {
    const r = http.post(`${__ENV.API || target}/api/v1/shorten`, JSON.stringify({ long_url: `https://example.com/k6/${Math.random()}` }),
      { headers: { 'content-type': 'application/json', authorization: 'Bearer dev-key-loadtest' }, tags: { kind: 'write' } });
    check(r, { created: (x) => x.status === 201 });
    return;
  }
  const code = codes[Math.floor(Math.random() * codes.length)];
  // name tag groups all codes into one URL series (k6 otherwise creates one time series per distinct URL)
  const r = http.get(`${target}/${code}`, { tags: { kind: 'read', name: 'redirect' } });
  check(r, { redirected: (x) => x.status === 302 });
}
