param([ValidateSet('before','after')][string]$Phase='before',[ValidateRange(1,10000)][int]$Rate=20)
$ErrorActionPreference='Stop'
if ((k6 version) -notmatch 'v0\.54\.0\b') {throw 'Use k6 v0.54.0'}
$dir="perf/results/$Phase-$Rate-$(Get-Date -Format yyyyMMdd-HHmmss)"
New-Item -ItemType Directory $dir | Out-Null
$old=$env:S11_BEARER
function Snapshot($name) {
  $sql="SELECT queryid,calls,total_exec_time,rows,shared_blks_hit,shared_blks_read,temp_blks_written FROM pg_stat_statements WHERE dbid=(SELECT oid FROM pg_database WHERE datname=current_database()) AND query ILIKE '%journal_lines%' AND query NOT ILIKE '%pg_stat_statements%' ORDER BY calls DESC;"
  dc11 exec -T db psql -X -U s11 -d ledger_s11 --csv -c $sql | Set-Content "$dir/$name.csv" -Encoding UTF8
  if ($LASTEXITCODE) {throw 'SQL snapshot failed'}
}
try {
  $line=Get-Content .env | Where-Object {$_ -match '^S3_TO_S2_SERVICE_TOKEN='} | Select-Object -First 1
  if (!$line) {throw 'Missing local service token'}
  $env:S11_BEARER=($line -split '=',2)[1].Trim()
  $id='11000000-0000-4000-8000-000000000001'
  $b=Invoke-RestMethod "http://127.0.0.1:8082/api/v1/accounts/$id/entries?limit=100" -Headers @{Authorization="Bearer $env:S11_BEARER"} -TimeoutSec 10
  if ($b.account_id -ne $id -or $b.items.Count -ne 100) {throw 'Unexpected account response'}
  git rev-parse HEAD | Set-Content "$dir/commit.txt"
  $rows=@()
  foreach ($i in 1..3) {
    if ($i -gt 1) {Start-Sleep 10}
    foreach ($mode in 'warm','run') {
      $len=if ($mode -eq 'warm') {'30s'} else {'180s'}
      $file="$dir/$mode-$i.json"
      Write-Host "$Phase $i/3 $mode $len at $Rate RPS" -ForegroundColor Cyan
      if ($mode -eq 'run') {Snapshot "start-$i"}
      k6 run --quiet --no-usage-report --include-system-env-vars -e "RATE=$Rate" -e "LENGTH=$len" -e "RESULT_FILE=$file" perf/entries-s11.js
      $code=$LASTEXITCODE
      if ($code -notin 0,99) {throw "k6 exit $code"}
      $r=(Get-Content $file -Raw | ConvertFrom-Json).row
      if ($mode -eq 'run') {Snapshot "end-$i"; $rows+=$r}
      if ($r.invalid -or $r.error_rate -or $r.dropped -or !$r.requests) {throw "Invalid load or responses: see $file"}
    }
  }
  $med=[ordered]@{}
  foreach ($key in 'p50_ms','p95_ms','p99_ms','throughput_rps','error_rate','dropped') {
    $med[$key]=($rows | ForEach-Object {$_.$key} | Sort-Object)[1]
  }
  $summary=[pscustomobject]$med
  $summary | ConvertTo-Json | Set-Content "$dir/median.json" -Encoding UTF8
  Write-Host "MEDIAN $dir" -ForegroundColor Green
  $summary | Format-List
} finally {$env:S11_BEARER=$old}
