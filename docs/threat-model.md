# مدل تهدید سرویس S2 — دفترکل و موجودی (Ledger & Balance)

این سند فقط سرویس S2 را مدل می‌کند. S2 هیچ مشتری‌ای را مستقیم نمی‌بیند؛ فقط سرویس‌های دیگر با کلید سرویس صدایش می‌زنند، و سازنده‌ی توکن مشتری S1 است. فرانت‌اند S2 یک اپ Blazor WebAssembly در `src/Frontend` است (داشبورد توسعه که API را مستقیم از مرورگر صدا می‌زند).

## ۱. نمودار جریان داده

```mermaid
flowchart LR
  B([Blazor WASM dashboard in browser]) -- "1: HTTP, cross-origin (CORS), no credential" --> S[S2 Ledger service]
  S3([S3 payment]) -- "2: HTTP + service key: read, holds" --> S
  S1([S1 account]) -- "3: HTTP + service key: accounts, read" --> S
  S4([S4 risk]) -- "4: HTTP + service key: read" --> S
  S6([S6 reconciliation]) -- "5: HTTP + service key: reverse" --> S
  S -- "6: HTTP + approvals token: consume approval" --> S6
  S -- "7: SQL" --> D[(PostgreSQL)]
  S -- "8: entry.posted events" --> Q[(RabbitMQ)]
  subgraph "LabBank network (Compose)"
    S
    D
    Q
  end
```

مرزهای اعتماد: (الف) مرورگر (اپ Blazor، که هر چه در بسته‌اش یا `wwwroot` باشد برای همه قابل خواندن است) یا هر ماشین بیرون از شبکه‌ی Compose با S2، (ب) هر سرویس همسایه با S2 (داخل شبکه بودن هویت نیست)، (پ) S2 با PostgreSQL و RabbitMQ. جریان‌های ۱ تا ۸ همگی از یک مرز رد می‌شوند.

## ۲. داده‌های حساس

| داده | کجا نگه داشته یا جابه‌جا می‌شود | چرا حساس است | چه کسی حق دیدن یا تغییر دارد |
|---|---|---|---|
| مانده و اسناد دفتر (`journal_entries`, `journal_lines`, `account_balances`) | PostgreSQL؛ در پاسخ Endpointهای `ledger.read` | پول مشتری؛ تغییرش یعنی پول جعلی یا گم‌شده | خواندن: کلیدهای `ledger.read`. نوشتن: فقط خود S2 با Hold، Capture، Reverse و ثبت مستقیم |
| Hold (پول بلوکه‌شده) | جدول `holds` | ساخت یا آزاد کردن Hold پول مشتری را قفل یا باز می‌کند | کلید `ledger.holds` (S3) |
| کلید سرویس هر صداکننده | نزد صداکننده خام؛ نزد S2 فقط SHA-256 (جز S3، پایین‌تر) | هر کس کلید را داشته باشد جای آن سرویس درخواست می‌فرستد | هر صداکننده فقط کلید خودش |
| توکن S3 در محیط S2 (`S3_TO_S2_SERVICE_TOKEN`) | متغیر محیطی کانتینر S2؛ در حافظه هش می‌شود | همان کلید S3 به شکل خام | فقط فرایند S2؛ هرگز در ریپو یا لاگ |
| توکن Approvals (`S2_TO_S6_APPROVALS_KEY`) | متغیر محیطی S2، فرستاده‌شده به S6 | اجازه‌ی `approvals.consume` در S6 | فقط S2 |
| رمز PostgreSQL و RabbitMQ | `.env` و متغیر محیطی؛ در Staging مقدار تصادفی از `verify` | دسترسی مستقیم به همه‌ی داده‌ها | فقط S2 و دیتابیس |
| رکوردهای Idempotency (`idempotency_keys`) | PostgreSQL | بدنه‌ی درخواست و پاسخ مالی را نگه می‌دارد | فقط S2 |

## ۳. جدول STRIDE

| # | جریان یا جزء | دسته | تهدید | راهکار | محل در کد | آزمون |
|---|---|---|---|---|---|---|
| 1 | جریان 2 تا 5 | Spoofing | هر Container دیگر در شبکه می‌تواند به جای S3، S1، S4 یا S6 درخواست بفرستد (یا بدون کلید، یا با کلید حدسی) | کلید جدا برای هر صداکننده؛ فقط هش SHA-256 نزد S2؛ مقایسه‌ی زمان-ثابت؛ انقضا؛ پاسخ ۴۰۱ یکسان برای همه‌ی علت‌ها (علت فقط در لاگ) | `src/Ledger_and_Inventory_Service/Security/ServiceTokenHandler.cs` | `No_key_is_401_for_every_policy`، `Unknown_key_is_401_for_every_policy`، `Malformed_credentials_are_401`، `Expired_key_is_401`، `The_401_body_never_says_what_was_wrong` |
| 2 | جریان 1 تا 5 | Spoofing | توکن مشتری (JWT) یا JWT با `alg: none` به‌جای کلید سرویس فرستاده شود | S2 اصلاً JWT نمی‌گیرد؛ فقط توکن مات که هشش در فهرست باشد | `Security/ServiceTokenHandler.cs` | `Customer_jwt_cannot_create_a_hold`، `Jwt_with_alg_none_cannot_create_a_hold` |
| 3 | همه‌ی Endpointها | Elevation of privilege | کلیدی با دسترسی کم (مثلاً S4 فقط خواندن) Hold بسازد، سند ثبت کند یا Reverse بزند؛ یا S3 با Scope اضافه Reverse بزند | پنج Policy (`ledger.accounts/holds/read/post/reverse`) روی هر Endpoint؛ Reverse علاوه بر Scope هویت S6 هم می‌خواهد؛ آزمون ساختاری که هر Endpoint قاعده‌ی دسترسی دارد | `Security/ServiceAuthentication.cs`، `[Authorize(Policy=...)]` در `Controllers/*.cs` | `Valid_key_without_the_needed_scope_is_403_and_changes_nothing`، `EndpointSecurityTests.Every_endpoint_declares_its_access_rule` |
| 4 | جریان 2، 3 | Tampering | مبلغ منفی، صفر، اعشاری، رشته یا بزرگ‌تر از int64 برای ساخت Hold یا ثبت سند؛ سرریز جمع سطرها | `long` اکید در JSON (۱۰٫۵ و `"1000"` رد می‌شود)، `GreaterThan(0)`، `checked` در جمع سند؛ پاسخ ۴۰۰ بدون تکرار مقدار | `Validators/CreateHoldValidator.cs`، `Validators/JournalEntryValidator.cs`، `Program.cs` (`InvalidModelStateResponseFactory`) | `Bad_amount_is_400_without_echoing_the_value_and_creates_no_hold`، `Wrong_currency_is_400_and_creates_no_hold` |
| 5 | جریان 3 | Tampering | Mass Assignment: فرستادن `posting_allowed`، `allow_negative`، `system_code` یا `account_type: SYSTEM` در بدنه‌ی ساخت حساب | DTO فقط سه فیلد دارد؛ نوع حساب باید `CUSTOMER` باشد؛ فیلد اضافه نادیده گرفته می‌شود | `DTOs/LedgerAccountDto.cs`، `Validators/CreateLedgerAccountValidator.cs` | `Extra_fields_in_the_create_account_body_are_ignored`، `System_account_cannot_be_created_through_the_api` |
| 6 | همه‌ی جریان‌های ورودی | Denial of service | بدنه‌ی چند ده مگابایتی یا `limit=100000` سرویس و دیتابیس را اشغال کند | سقف بدنه ۱ مگابایت با ۴۱۳ پیش از احراز هویت؛ `limit` فقط ۱ تا ۲۰۰ | `Security/BodySizeLimit.cs`، `Errors/GlobalExceptionHandler.cs`، `Validators/HoldListQueryValidator.cs`، `Validators/StatementQueryValidator.cs` | `Body_over_one_megabyte_is_413_and_creates_no_hold`، `Limit_above_200_or_below_1_is_400` |
| 7 | جریان 1 تا 5 | Information disclosure | پیام ۴۰۱ بگوید «کلید منقضی است» یا «ناشناخته»؛ Stack Trace در خطا؛ Swagger کل سطح API را فاش کند | ۴۰۱ و ۴۰۳ عمومی؛ ۵۰۰ بدون جزئیات؛ Swagger فقط در Development یا با `Swagger:Enabled` | `Security/ServiceTokenHandler.cs`، `Errors/GlobalExceptionHandler.cs`، `Program.cs` | `The_401_body_never_says_what_was_wrong`، `Swagger_is_not_served_outside_development` |
| 8 | جریان 1 | Information disclosure | صفحه‌ی بدخواه در مرورگر توسعه‌دهنده پاسخ S2 را با CORS بخواند | CORS فقط برای مبدأ اپ Blazor که از تنظیم `Cors:AllowedOrigins` می‌آید (فهرست خالی یعنی هیچ‌کس)؛ `*` در راه‌اندازی رد می‌شود | `Program.cs` (سیاست `Frontend`) | `Unknown_origin_gets_no_cors_header`، `Preflight_from_unknown_origin_gets_no_cors_header`، `Origin_that_is_not_configured_gets_no_cors_header_even_if_it_looks_local` |
| 9 | مخزن داده‌ی 7 | Tampering | تغییر یا حذف سند ثبت‌شده‌ی دفتر (حتی توسط خود برنامه) | Interceptor در EF و Trigger در PostgreSQL، رد `UPDATE` و `DELETE` روی اسناد | `Data/JournalImmutabilityInterceptor.cs`، `Migrations/20261212120000_EnforceJournalImmutability.cs` | `JournalImmutabilityTests`، `JournalImmutabilityInterceptorTests` (از قبل) |

**Repudiation:** هر سند `CreatedBy` و `correlation_id` دارد، Reverse فقط با تأیید انسانی S6 (`approval.consume`) انجام می‌شود، و حالا هر ردشدن کلید (با علت) در لاگ سرویس ثبت می‌شود. تهدید جدی دیگری ندارد و آزمون حمله‌ی جدا برایش نوشته نشده؛ آزمون‌های Reverse از قبل در `ReversalApprovalIntegrationTests` هست.

## ۴. تصمیم‌ها

- **دسترسی به شیء دیگران:** S2 مشتری ندارد و شیء «مال مشتری» را تشخیص نمی‌دهد؛ حساب‌ها با شناسه‌ی S1 نگه داشته می‌شوند. کلیدی که Scope دارد به همه‌ی اشیای آن نوع دسترسی دارد، و بررسی اینکه حساب مال کدام مشتری است کار S1 و S3 است قبل از صدا زدن S2. پس BOLA به شکل «مشتری A شیء B را بخواند» در S2 موضوع ندارد (در ریسک‌ها نوشته شده). قاعده‌ی پاسخ: کلید معتبر بدون Scope **۴۰۳**؛ شناسه‌ی ناموجود **۴۰۴**. چون صداکننده سرویس مورد اعتماد است و شناسه‌ها UUID هستند، حدس زدن وجود شیء خطری ندارد و ۴۰۳ برای اشکال‌یابی یکپارچگی مفیدتر است. در همه‌ی Endpointها همین یکسان است.
- **هویت صداکننده‌ها:** توکن مشتری را S2 اصلاً نمی‌گیرد. هر سرویس همسایه یک کلید تصادفی مات (حداقل ۳۲ کاراکتر) دارد؛ S2 فقط SHA-256 آن را نگه می‌دارد (برای S3 از توکن خام محیطی که در حافظه هش می‌شود)، با `CryptographicOperations.FixedTimeEquals` مقایسه می‌کند، انقضا دارد، و هر کلید فقط Scope خودش را می‌گیرد. Reverse علاوه بر Scope هویت S6 را هم می‌خواهد.

سطح دسترسی هر صداکننده (AP-07):

| صداکننده | Scopeها | به چه Endpointهایی می‌رسد | تغییر در این جلسه |
|---|---|---|---|
| S3 | `ledger.read`، `ledger.holds` | ساخت/خواندن/Capture/Release Hold، خواندن موجودی، فهرست Hold و عملیات | `ledger.reverse` از `env/ledger.env` مخزن `labbank-platform` برداشته شد (S3 هرگز Reverse نمی‌زند؛ Reverse مال S6 است) |
| S1 | `ledger.accounts`، `ledger.read` | ساخت حساب و تغییر وضعیت و Permission، خواندن | بدون تغییر |
| S4 | `ledger.read` | فقط خواندن | بدون تغییر (ریسک پذیرفته‌شده ۳) |
| S6 | `ledger.read`، `ledger.reverse` | خواندن دفترکل و تراز آزمایشی، Reverse و فهرست تلاش‌های معلق (با هویت S6) | فقط مجوزهای موردنیاز تطبیق و برگشت |
| هیچ‌کس | `ledger.post` | ثبت مستقیم سند | به هیچ صداکننده‌ای داده نشده؛ فقط برای عملیات دستی اپراتور |

## ۵. ریسک‌های پذیرفته‌شده

1. **ترافیک داخل Compose با HTTP ساده است، نه HTTPS:** هر کسی روی همان شبکه بدنه و کلید را می‌بیند. HTTPS در این ترم نیست و `Strict-Transport-Security` هم فقط روی HTTPS اثر دارد، پس نگذاشته شد.
2. **اپ Blazor را nginx سرو نمی‌کند:** یک داشبورد توسعه‌ی محلی است. CSP (برای Blazor WebAssembly باید `wasm-unsafe-eval` هم داشته باشد) و `frame-ancestors` و `Referrer-Policy` تنظیم نشد؛ فقط `X-Content-Type-Options: nosniff` از خود API می‌آید. اپ هیچ توکن یا Secret‌ی ندارد (`wwwroot/appsettings.json` فقط `BaseUrl` است)، و روی Staging منتشر نمی‌شود؛ پس با `ServiceAuth` روشن فقط ۴۰۱ می‌گیرد و باید روی Development با احراز هویت خاموش کار کند. پوشه‌ی React قدیمی (`frontend/`) که فرانت‌اند ما نبود حذف شد.
3. **`ledger.read` برای S1 و S4 همه‌ی خواندن‌ها را باز می‌کند** (دفتر، فهرست Hold، تراز آزمایشی)، حتی وقتی S4 فقط موجودی و صورتحساب لازم دارد. جدا کردنش یک Scope جدید و تغییر هماهنگ تنظیمات S1، S3 و S4 می‌خواهد و در این هفته جا نشد.
4. **S2 مالکیت مشتری را بررسی نمی‌کند** و به S1 و S3 اعتماد دارد. کلید لو رفته‌ی S3 روی هر حساب Hold می‌سازد؛ کاهش: Scope محدود، کلید جدا برای هر سرویس، انقضا و چرخش دستی.
5. **توکن خام S3 در محیط کانتینر S2 است** (`S3_TO_S2_SERVICE_TOKEN`)، نه فقط هش. به درخواست داوران همین‌طور شد؛ هر کس به کانتینر S2 برسد از قبل به کل دیتابیس هم رسیده است. هش در حافظه ساخته می‌شود و توکن در ریپو و لاگ نیست.
6. **چرخش یا لغو کلید نیاز به راه‌اندازی دوباره‌ی S2 دارد** (تنظیمات از متغیر محیطی خوانده می‌شود).
7. **`AllowedHosts` برابر `*` است:** سرآیند Host محدود نشده، چون سرویس پشت شبکه‌ی داخلی است.
