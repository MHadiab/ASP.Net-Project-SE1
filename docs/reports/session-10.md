# گزارش جلسهٔ ۱۰ — سرویس ۲: دفترکل و موجودی


## ۱. جدول بخش‌های بحرانی

| قاعده | نام تست | اجرای قرمز | اجرای سبز | سازوکار | ADR |
| --- | --- | --- | --- | --- | --- |
| تحت ۲۰ Hold هم‌زمان بیش از موجودی بلوکه نمی‌شود (NFR-LDG-02، BR-LDG-04) | `ConcurrencyTests.Twenty_concurrent_holds_never_reserve_more_than_the_balance` | خطاها پیش از ایجاد Pull Request برطرف شد | ۱۰ تکرار، هر ۱۰ سبز | قفل بدبینانه `FOR UPDATE` روی `account_balances` | [ADR-0001](../adr/0001-hold-concurrency.md) |
| Capture و Release یک Hold فقط یک بار اثر دارد (FR-LDG-04، BR-LDG-06) | `ConcurrencyTests.Capture_and_release_racing_on_one_hold_settle_exactly_once` | خطاها پیش از ایجاد Pull Request برطرف شد | ۱۰ تکرار، هر ۱۰ سبز | قفل بدبینانه با ترتیب ثابت: مانده‌ها (به ترتیب UUID)، بعد `holds`؛ بررسی مجدد وضعیت بعد از قفل | [ADR-0002](../adr/0002-capture-release-concurrency.md) |

**اجرای سبز:** `dotnet test` روی PostgreSQL واقعی (Testcontainers، `postgres:17`) با ۱۰ تکرار برای هر تست: ۳۰ اجرا، ۳۰ موفق، بدون شکست و بدون Skip، در ۳۸٫۳ ثانیه. تعداد تکرار با متغیر `RACE_ITERATIONS` تنظیم می‌شود.

نتیجهٔ درست هر تست از پیش مشخص است (جزئیات در [`docs/concurrency.md`](../concurrency.md)):
- **Hold:** از ۲۰ درخواست دقیقاً ۱۰ تا `201` و ۱۰ تا `422 INSUFFICIENT_FUNDS`؛ `held_amount` برابر موجودی و موجودی قابل‌برداشت صفر.
- **Capture/Release:** چون Release تکراری روی Hold آزادشده در این سرویس idempotent است و `200` می‌گیرد، به‌جای «دقیقاً یکی از ۲۰ موفق» دو حالت قطعی بررسی می‌شود. اگر Capture ببرد: یک Capture `200`، بقیه `409`، دقیقاً یک سند انتقال. اگر Release ببرد: هر Capture `409` و هیچ سندی. در هر دو حالت `held_amount = 0` و جمع `balance_book` همهٔ حساب‌ها قبل و بعد برابر است.

تست‌ها شش شرط تمرین را رعایت می‌کنند: PostgreSQL واقعی، بدون تراکنش دور تست (هر درخواست HTTP تراکنش خودش را Commit می‌کند)، شروع هم‌زمان پشت مانع، Pool کافی (پیش‌فرض Npgsql برابر ۱۰۰ است)، خواندن Invariant مستقیم از دیتابیس و تکرار.

## ۲. دو نمونه از سرویس

اجرای دو نمونه روی Compose در این جلسه انجام نشد؛ `docker-compose.yaml` فعلی فقط یک سرویس `ledger` دارد. تضمین هم‌زمانی در PostgreSQL است و به حافظهٔ یک نمونه تکیه ندارد: قفل‌های `FOR UPDATE`/`FOR SHARE` روی ردیف‌ها، قفل Advisory تراکنشی و `INSERT ... ON CONFLICT DO NOTHING` همگی در دیتابیس اجرا می‌شوند، و در کد قفل درون‌برنامه‌ای برای قواعد مالی وجود ندارد. تست‌های بخش ۱ هم درخواست‌ها را از مسیر HTTP و روی PostgreSQL واقعی اجرا می‌کنند. با این حال، این جایگزین اجرای واقعی با دو نمونه نیست.

پرس‌وجوهایی که تست‌ها پس از پایان درخواست‌ها مستقیم از دیتابیس می‌خوانند:

```sql
SELECT balance_book, held_amount, balance_book - held_amount AS available
FROM account_balances WHERE account_id = '<account>';

SELECT count(*) AS active_holds, coalesce(sum(amount), 0) AS held_sum
FROM holds WHERE account_id = '<account>' AND status = 'Active';

SELECT count(*) FROM journal_entries WHERE hold_id = '<hold>';

SELECT sum(balance_book) FROM account_balances;   -- BR-LDG-06
```

## ۳. ۵۰۰، Deadlock یا رفتار غیرمنتظره

در اجرای تست‌ها هیچ پاسخ ۵۰۰ و هیچ Deadlock دیده نشد: هر سه تست وجود پاسخ `5xx` را رد می‌کنند و هر ۳۰ اجرا موفق بود. در `GlobalExceptionHandler` خطاهای PostgreSQL با کدهای `23505`، `40001` و `40P01` به `409 CONFLICT` نگاشت می‌شوند (بدون Retry)، پس هیچ‌کدام به ۵۰۰ نمی‌رسند. ترتیب قفل‌ها در همهٔ مسیرها ثابت است (حساب، مانده‌ها به ترتیب UUID، سپس Hold) و از Serializable استفاده نمی‌کنیم؛ بنابراین `40001` و `40P01` انتظار نمی‌رود.

## ۴. Key-Idempotency هم‌زمان

- **تست:** `ConcurrencyTests.Ten_concurrent_hold_requests_with_one_key_create_one_hold` — ۱۰ درخواست هم‌زمان `POST /api/v1/holds` با یک کلید و یک بدنه، ۱۰ تکرار، هر ۱۰ سبز. نتیجهٔ درست و مشاهده‌شده: دقیقاً یک Hold در دیتابیس برای آن `transfer_id`، `held_amount` برابر مبلغ همان یک Hold، هیچ ۵۰۰، و همهٔ پاسخ‌های موفق دقیقاً همان پاسخ اول (شناسهٔ دومی ساخته نمی‌شود).
- **خطی از کد که جلوی اثر دوم را می‌گیرد** (`Services/IdempotencyService.cs`):

```sql
INSERT INTO idempotency_keys (operation, key, request_hash, status_code, created_at, retain_until)
VALUES (...) ON CONFLICT (operation, key) DO NOTHING
```

  کلید اصلی `(operation, key)` داور است. پیش از آن `pg_advisory_xact_lock` روی `operation:key` درخواست‌های هم‌کلید را پشت هم می‌چیند؛ درخواستی که کلید را نگرفت بعد از Commit رقیب همان پاسخ ذخیره‌شده را می‌خواند. لاگ SQL اجرا همین ترتیب را نشان می‌دهد: قفل Advisory، درج با `ON CONFLICT DO NOTHING`، خواندن ردیف کلید، و در پایان شمارش Holdهای همان `transfer_id`.

## ۵. فرانت‌اند

فرانت پروژه ما عقب هست و به این بخش نرسیده در هفته آینده تکمیل خواهد شد
