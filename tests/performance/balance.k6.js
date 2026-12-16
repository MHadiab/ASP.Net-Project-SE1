import http from 'k6/http';
import { check } from 'k6';
import exec from 'k6/execution';

const base = __ENV.BASE_URL || 'http://127.0.0.1:5187';
if (!/^http:\/\/127\.0\.0\.1:\d+$/.test(base) || !__ENV.PERF_TOKEN) {
  throw new Error('Use a local test API and set PERF_TOKEN.');
}
const load = { executor: 'constant-arrival-rate', rate: 50, timeUnit: '1s', preAllocatedVUs: 20, maxVUs: 60, gracefulStop: '4s' };
export const options = {
  scenarios: {
    warmup: { ...load, duration: '15s' },
    measure: { ...load, startTime: '19s', duration: '120s' },
  },
  systemTags: ['scenario', 'name', 'status', 'method', 'expected_response', 'check', 'error_code'],
  summaryTrendStats: ['med', 'p(95)', 'p(99)', 'max'],
  thresholds: {
    'http_req_duration{scenario:measure}': ['p(95)<=100'],
    'http_req_failed{scenario:measure}': ['rate==0'],
    'checks{scenario:measure}': ['rate==1'],
    'dropped_iterations{scenario:measure}': ['count==0'],
    'http_reqs{scenario:measure}': ['count>=6000'],
  },
};

export default function () {
  // Match the deterministic 10,000-account performance fixture (1..10000).
  const n = 1 + ((exec.scenario.iterationInTest * 7919) % 10000);
  const id = `c5170000-0000-4000-8000-${String(n).padStart(12, '0')}`;
  const response = http.get(`${base}/api/v1/ledger-accounts/${id}/balance`, {
    headers: { Authorization: `Bearer ${__ENV.PERF_TOKEN}` },
    redirects: 0, timeout: '3s', tags: { name: 'GET ledger balance' },
  });
  check(response, { '200 for requested account': r => {
    if (r.status !== 200) return false;
    try { const body = r.json(); return (body.accountId || body.account_id) === id; }
    catch (_) { return false; }
  } });
}
