# Run from the repository root in Windows PowerShell 5.1.
$ErrorActionPreference = 'Stop'
$project = 'src/Ledger_and_Inventory_Service/Ledger and Inventory Service.csproj'
if (!(Test-Path $project)) { throw 'Run from the repository root.' }
# Only create a fresh, dedicated container; never reuse a database.
function DockerOK {
    & docker @args
    if ($LASTEXITCODE -ne 0) { throw 'Docker operation failed. Stop here; do not remove existing containers.' }
}
$name = 'cstar17-perf-postgres'
if (DockerOK ps -aq --filter 'name=^/cstar17-perf-postgres$') { throw 'Container already exists. Not modifying it.' }
$dir = New-Item -ItemType Directory -Path (Join-Path $env:TEMP ('cstar17-' + [guid]::NewGuid().ToString('N')))
$sql = Join-Path $dir.FullName 'schema.sql'
$prev = $env:TEST_CONNECTION_STRING
try {
    $env:TEST_CONNECTION_STRING = 'Host=127.0.0.1;Port=55432;Database=ledger_perf;Username=perf;Password=offline'
    dotnet ef migrations script 0 --project $project --context AppDbContext --configuration Release --no-build --output $sql -- --test
    if ($LASTEXITCODE -ne 0 -or !(Test-Path $sql)) { throw 'Offline migration script generation failed.' }
} finally { $env:TEST_CONNECTION_STRING = $prev }
$prev = $env:POSTGRES_PASSWORD
try {
    $env:POSTGRES_PASSWORD = [guid]::NewGuid().ToString('N')
    $cid = DockerOK run -d --pull=never --name $name -p 127.0.0.1:55432:5432 -e POSTGRES_USER=perf -e POSTGRES_DB=ledger_perf -e POSTGRES_PASSWORD postgres:17
} finally { $env:POSTGRES_PASSWORD = $prev }
if ($cid -notmatch '^[a-f0-9]{64}$') { throw 'Unexpected container ID.' }
Write-Host "Created $name (localhost:55432)"
for ($i=0; $i -lt 60; $i++) {
    docker exec $cid pg_isready -q -h 127.0.0.1 -U perf -d ledger_perf
    if ($LASTEXITCODE -eq 0) { break }
    Start-Sleep -Seconds 1
}
if ($i -eq 60) { throw 'PostgreSQL readiness timeout.' }
DockerOK cp $sql "${cid}:/tmp/schema.sql"
DockerOK exec $cid psql -X -q -U perf -d ledger_perf -v ON_ERROR_STOP=1 -f /tmp/schema.sql
@'
BEGIN;
WITH seeded AS (
 INSERT INTO ledger_accounts (id,account_type,currency,posting_allowed,allow_negative,created_at,updated_at)
 SELECT ('c5170000-0000-4000-8000-' || lpad(n::text,12,'0'))::uuid,'CUSTOMER','IRR',true,false,now(),now()
 FROM generate_series(1,10000) AS g(n) RETURNING id
)
INSERT INTO account_balances (account_id,balance_book,held_amount,version,updated_at)
SELECT id,0,0,0,now() FROM seeded;
COMMIT;
ANALYZE ledger_accounts;
ANALYZE account_balances;
SELECT current_database(), count(*) AS fixture_pairs FROM account_balances b JOIN ledger_accounts a ON a.id=b.account_id WHERE a.id::text LIKE 'c5170000-0000-4000-8000-%';
SELECT indexname,indexdef FROM pg_indexes WHERE schemaname='public' AND tablename IN ('ledger_accounts','account_balances');
EXPLAIN (ANALYZE, BUFFERS)
SELECT b.balance_book,b.held_amount,a.currency FROM account_balances b JOIN ledger_accounts a ON b.account_id=a.id
WHERE b.account_id='c5170000-0000-4000-8000-000000005000' LIMIT 1;
'@ | docker exec -i $cid psql -X -U perf -d ledger_perf -v ON_ERROR_STOP=1
if ($LASTEXITCODE -ne 0) { throw 'Fixture or query plan failed.' }
Write-Host 'CSTAR-17 database ready. No API load test has run yet.'
