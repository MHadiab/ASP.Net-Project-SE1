param([Parameter(Mandatory=$true)][ValidatePattern('^[0-9a-f]{64}$')][string]$ContainerId)
$ErrorActionPreference='Stop'
$js=Join-Path $PSScriptRoot 'balance.k6.js'
$bin=Resolve-Path 'src/Ledger_and_Inventory_Service/bin/Release/net10.0'
if (!(Test-Path $js)) { throw 'Place balance.k6.js next to this script.' }
$k6=(Get-Command k6.exe).Source
$cid=$ContainerId
if ((docker inspect --format '{{.Name}}' $cid) -ne '/cstar17-perf-postgres') {throw 'Unexpected container'}
$state = docker inspect --format '{{.State.Status}}' $cid
if ($LASTEXITCODE -ne 0) { throw 'Cannot inspect performance database container.' }
if ($state -eq 'exited') { throw 'Performance database stopped. Run: docker start cstar17-perf-postgres' }
if ($state -ne 'running') { throw "Unexpected database container state: $state" }
$ports = @(docker port $cid 5432/tcp)
if ($LASTEXITCODE -ne 0 -or $ports.Count -ne 1 -or $ports[0] -ne '127.0.0.1:55432') { throw 'Unexpected DB mapping' }
docker exec $cid pg_isready -q -h 127.0.0.1 -U perf -d ledger_perf
if ($LASTEXITCODE -ne 0) { throw 'PostgreSQL not ready. Check pg_isready before retrying.' }
if (Get-NetTCPConnection -LocalPort 5187 -State Listen -ErrorAction SilentlyContinue) {throw 'Port 5187 in use'}
$dir=New-Item -ItemType Directory -Path (Join-Path $env:TEMP ('cstar17-'+[guid]::NewGuid().ToString('N')))
for ($d=$dir; $null -ne $d; $d=$d.Parent) {if(Test-Path (Join-Path $d.FullName '.env')) {throw 'Unexpected .env in temp path'}}
Copy-Item "$bin\*" $dir.FullName -Recurse -Exclude '.env','appsettings*.json'
$pw=docker exec $cid printenv POSTGRES_PASSWORD
if ($pw -notmatch '^[0-9a-f]{32}$') {throw 'Unexpected fixture config'}
$token=[guid]::NewGuid().ToString('N')+[guid]::NewGuid().ToString('N')
$sha=[Security.Cryptography.SHA256]::Create()
$hash=[BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($token))).Replace('-','')
$sha.Dispose()
$base='http://127.0.0.1:5187'
$psi=New-Object System.Diagnostics.ProcessStartInfo
$psi.FileName=(Get-Command dotnet.exe).Source
$psi.Arguments='"Ledger and Inventory Service.dll"'
$psi.WorkingDirectory=$dir.FullName
$psi.UseShellExecute=$false
$e=$psi.EnvironmentVariables
$e.Clear()
foreach($key in 'SystemRoot','WINDIR','TEMP','TMP','PATH','USERPROFILE','LOCALAPPDATA','ProgramFiles','DOTNET_ROOT') {if([Environment]::GetEnvironmentVariable($key)) {$e[$key]=[Environment]::GetEnvironmentVariable($key)}}
$e['ASPNETCORE_URLS']=$base
$e['ASPNETCORE_ENVIRONMENT']='Production'
$e['ConnectionStrings__Default']="Host=127.0.0.1;Port=55432;Database=ledger_perf;Username=perf;Password=$pw"
$e['ServiceAuth__Enabled']='true'
$e['ServiceAuth__Clients__0__ClientId']='cstar17'
$e['ServiceAuth__Clients__0__TokenSha256']=$hash
$e['ServiceAuth__Clients__0__Scopes__0']='ledger.read'
$e['Outbox__Enabled']='false'
$e['SeedDemo']='false'
$e['Logging__LogLevel__Default']='Warning'
$api=[Diagnostics.Process]::Start($psi)
try {
 for($i=0;$i -lt 60;$i++) {
  if($api.HasExited){throw 'API exited during startup'}
  if(Get-NetTCPConnection -LocalAddress 127.0.0.1 -LocalPort 5187 -State Listen -OwningProcess $api.Id -ErrorAction SilentlyContinue){break}
  Start-Sleep -Milliseconds 500
 }
 if($i -eq 60){throw 'API startup timeout'}
 $id='c5170000-0000-4000-8000-000000005000'
 $url="$base/api/v1/ledger-accounts/$id/balance"
 $r=Invoke-WebRequest -UseBasicParsing -Uri $url -Headers @{Authorization="Bearer $token"} -MaximumRedirection 0 -TimeoutSec 15
 $b=$r.Content | ConvertFrom-Json
 if($r.StatusCode -ne 200 -or $b.account_id -ne $id){throw 'Smoke test failed: unexpected account'}
 foreach($field in 'book','held','available'){if($b.$field.currency -ne 'IRR' -or $b.$field.amount -ne 0){throw 'Unexpected balance'}}
 Write-Host 'Smoke PASS: HTTP 200, correct account, zero IRR balances.'
 $env:PERF_TOKEN=$token
 $env:BASE_URL=$base
 $summary=Join-Path $dir.FullName 'summary.json'
 Write-Host "Summary path: $summary"
 & $k6 run --quiet --summary-mode=full --summary-export $summary $js
 if($LASTEXITCODE -ne 0){throw "k6 exit code $LASTEXITCODE; review output"}
} finally {
 if(!$api.HasExited){$api.Kill();$api.WaitForExit()}
 Write-Host 'Test API stopped. Database retained.'
}
