# S2 Frontend

Run these commands from `frontend/`:

```powershell
npm.cmd ci
npm.cmd run gen:api
npm.cmd run build
npm.cmd run dev
```

`gen:api` generates `src/api/schema.d.ts` from the tracked contract at
`../src/Ledger_and_Inventory_Service/OpenApi/OpenApi_LedgerAndInventory.yaml`.
Commit the generated file and regenerate it whenever the contract changes.
Capture the successful `gen:api` output for the Session 4 report.

Use the typed `api` export from `src/api/client.ts` for backend requests.
Contract paths already include `/api/v1`, so the client uses `/` as its base URL.
The Vite development server proxies `/api` to `http://localhost:8082`;
start the backend separately. Production hosting must configure its own API routing.

TypeScript 5.9 is used to satisfy the installed OpenAPI generator's peer dependency.
The Session 9 page creates holds through the typed API client. It uses one
`crypto.randomUUID()` idempotency key and correlation ID per form. It saves the
draft, original request, and successful response in `sessionStorage` for the
current tab. Reloading the page keeps the same request identity.

The submit button is disabled while a request is in flight, with a synchronous
guard against repeated submits. After the first attempt, the original body is
frozen. Network errors, timeouts (10 seconds), and HTTP 503/504 show an unknown
outcome; retry sends the same key and body. A new form cannot be opened while
the outcome is unknown. A definitive client error allows an explicit new form.
Only an explicit new form creates another key.

Hold states ACTIVE, CAPTURED, RELEASED, and EXPIRED are displayed as states.
After success, a GET request can refresh the hold status without posting again.
The UI displays the last received status, since replaying creation may return
an older saved response. Amounts are restricted to positive JavaScript safe
integers so that sending JSON does not silently change the amount.

## Original Template Notes

This template provides a minimal setup to get React working in Vite with HMR and some Oxlint rules.

Currently, two official plugins are available:

- [@vitejs/plugin-react](https://github.com/vitejs/vite-plugin-react/blob/main/packages/plugin-react) uses [Oxc](https://oxc.rs)
- [@vitejs/plugin-react-swc](https://github.com/vitejs/vite-plugin-react/blob/main/packages/plugin-react-swc) uses [SWC](https://swc.rs/)

## React Compiler

The React Compiler is not enabled on this template because of its impact on dev & build performances. To add it, see [this documentation](https://react.dev/learn/react-compiler/installation).

## Expanding the Oxlint configuration

If you are developing a production application, we recommend enabling type-aware lint rules by installing `oxlint-tsgolint` and editing `.oxlintrc.json`:

```json
{
  "$schema": "./node_modules/oxlint/configuration_schema.json",
  "plugins": ["react", "typescript", "oxc"],
  "options": {
    "typeAware": true
  },
  "rules": {
    "react/rules-of-hooks": "error",
    "react/only-export-components": ["warn", { "allowConstantExport": true }]
  }
}
```

See the [Oxlint rules documentation](https://oxc.rs/docs/guide/usage/linter/rules) for the full list of rules and categories.
