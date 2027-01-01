# Funding an S1 account for integration testing

This is an explicit operator-only operation for a **Staging** database. It does not create an S1 account or expose a new HTTP endpoint. S1 must create the customer account and provision the same UUID in S2 first. The operator must have database access and must verify the connection string points to the intended isolated test database. Never point this command at production data. The tool refuses to run outside the Staging environment, but the environment name does not prove which database is configured.

From the repository root in PowerShell, set `STAGING_FUNDING_CONNECTION_STRING` to the staging S2 database connection string in the current process. This dedicated variable is required; the command does not fall back to the normal application database. Do not paste credentials into chat or commit them. Then run:

```powershell
$env:ASPNETCORE_ENVIRONMENT = 'Staging'
$accountId = '<account UUID provided by S1>'
$operationId = [guid]::NewGuid().ToString()
Write-Host "Keep this operation ID for retries: $operationId"
dotnet run --project '.\src\Ledger_and_Inventory_Service\Ledger and Inventory Service.csproj' --no-launch-profile -- `
  --StagingFunding:Run=true `
  "--StagingFunding:AccountId=$accountId" `
  '--StagingFunding:Amount=2500000' `
  "--StagingFunding:OperationId=$operationId"
```

The amount is a positive integer in IRR. Re-run with the **same** account, amount and operation ID after an uncertain result; the existing idempotency receipt replays the result for at least 24 hours, while changing the request under the same ID is rejected. After response cleanup, a retry returns `IDEMPOTENCY_RESPONSE_EXPIRED` without repeating the funding. Reconcile the original operation rather than creating a new operation ID. The command outputs the journal entry ID and number on success.

The operation ensures system accounts exist, then uses `PostingService` to debit `CASH_ISSUANCE` and credit the existing customer account in one transaction with an idempotency receipt and `EntryPosted` outbox message. It does not directly edit balances. A blocked account, missing account, failed posting or database error must be investigated before retrying. Schema migrations run on startup unless `Database__MigrateOnStartup=false` is explicitly configured.

S3 can use the funded account for transfer tests after S1 and S2 provisioning is confirmed. This tool requires operator access to the staging database: it does not grant S3 the unrestricted `ledger.post` permission or expose database credentials to other teams. For self-service, agree on a separate restricted staging-only provisioning mechanism and its authorization first.

## Shared Docker Compose environment

After the image containing this change is published and selected as `LEDGER_IMAGE`, an operator can run the following from the `labbank-platform` repository root in Bash. First check that `env/ledger.env` points to the isolated staging database, that `ledger-db` is running, and that S1 has already registered the source account in S2. This command runs a separate one-shot container; it does not replace the running Ledger service.

```bash
. scripts/lib.sh
export FUNDING_ACCOUNT_ID=0192a7e4-6b1d-7c3e-9a41-2f5d8e0b7c11
export FUNDING_AMOUNT=2500000
export FUNDING_OPERATION_ID="$(cat /proc/sys/kernel/random/uuid)"
printf 'Save this operation ID for retries: %s\n' "$FUNDING_OPERATION_ID"
compose run --rm --no-deps --entrypoint /bin/sh \
  -e ASPNETCORE_ENVIRONMENT=Staging \
  -e FUNDING_ACCOUNT_ID -e FUNDING_AMOUNT -e FUNDING_OPERATION_ID ledger -c '
    export STAGING_FUNDING_CONNECTION_STRING="$ConnectionStrings__Default"
    exec dotnet "Ledger and Inventory Service.dll" \
      --Database:MigrateOnStartup=false --StagingFunding:Run=true \
      --StagingFunding:AccountId="$FUNDING_ACCOUNT_ID" \
      --StagingFunding:Amount="$FUNDING_AMOUNT" \
      --StagingFunding:OperationId="$FUNDING_OPERATION_ID"
  '
```

For retries, restore the saved `FUNDING_OPERATION_ID` instead of generating another one, and keep the same account and amount. This example relies on the platform's configured Ledger connection string; confirm its target before running. It does not validate that the referenced database is isolated from production.
