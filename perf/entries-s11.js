import http from 'k6/http';
import exec from 'k6/execution';
import { check } from 'k6';
const rate = Number(__ENV.RATE);
export const options = {
  scenarios: { entries: {executor:'constant-arrival-rate',rate,timeUnit:'1s',duration:__ENV.LENGTH,preAllocatedVUs:80,maxVUs:200,gracefulStop:'12s'} },
  summaryTrendStats: ['med','p(95)','p(99)','max'],
  thresholds: {http_req_duration:['p(95)<200'],http_req_failed:['rate==0'],checks:['rate==1']},
  systemTags:['method','status','name','scenario','expected_response','error_code']
};
export default function () {
  const i = 1 + (exec.scenario.iterationInTest * 733) % 1999;
  const id = '11000000-0000-4000-8000-' + ('000000000000'+i).slice(-12);
  const r = http.get('http://127.0.0.1:8082/api/v1/accounts/'+id+'/entries?limit=100', {
    headers:{Authorization:'Bearer '+__ENV.S11_BEARER},tags:{name:'GET account entries'},timeout:'10s',redirects:0
  });
  check(r,{'correct account and 100 items': resp=>{
    if(resp.status!==200) return false;
    try {const b=resp.json();return b.account_id===id && Array.isArray(b.items) && b.items.length===100;} catch(_){return false;}
  }});
}
export function handleSummary(d) {
  const m=d.metrics, t=m.http_req_duration.values;
  const row={target_rps:rate,duration:__ENV.LENGTH,p50_ms:t.med,p95_ms:t['p(95)'],p99_ms:t['p(99)'],throughput_rps:m.http_reqs.values.rate,requests:m.http_reqs.values.count,error_rate:m.http_req_failed.values.rate,invalid:m.checks.values.fails,dropped:m.dropped_iterations?m.dropped_iterations.values.count:0};
  const result={stdout:JSON.stringify(row)+'\n'};
  result[__ENV.RESULT_FILE]=JSON.stringify({row,metrics:m},null,2);
  return result;
}
