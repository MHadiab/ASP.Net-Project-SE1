# Local balance benchmark

Run from repository root on Windows PowerShell 5.1 with Docker, postgres:17 already pulled, .NET 10 SDK, dotnet-ef 10 and k6 2.4.0. Reserve loopback ports 55432 and 5187. Review scripts first. Use a separate PowerShell process as shown, not dot-sourcing. Do not use a development database.

```powershell
dotnet build 'src/Ledger_and_Inventory_Service/Ledger and Inventory Service.csproj' -c Release
# Only once, after a successful build. Skip if the dedicated fixture is already ready.
powershell.exe -NoProfile -File .\tests\performance\Setup-CSTAR17.ps1
# Confirm the fixture contains 10000 pairs before continuing.
$fixtureId = docker inspect --format '{{.Id}}' cstar17-perf-postgres
powershell.exe -NoProfile -File .\tests\performance\Run-CSTAR17.ps1 -ContainerId $fixtureId
```

Setup generates migration SQL offline and applies it inside a new named container. A failure may leave a partial fixture; inspect it before proceeding. The runner uses the existing Release output, creates temporary local credentials, starts and stops its own API and prints the k6 summary path under TEMP. Keep secrets and generated artifacts out of Git. The database is retained for repeat runs. See [results and thresholds](../../docs/performance/balance-performance.md).
