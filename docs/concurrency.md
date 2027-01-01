# بخش‌های بحرانی — سرویس ۲ (دفترکل و موجودی)

> جلسهٔ ۱۰. پایگاه‌داده تنها چیز مشترک بین نمونه‌های سرویس است، پس تضمین هم‌زمانی در PostgreSQL است. در کد هیچ قفل درون‌برنامه‌ای برای حفظ Invariantها نیست (`SemaphoreSlim` موجود در `RabbitMqEventPublisher` فقط ارسال روی یک Channel را سریال می‌کند و به قواعد مالی ربطی ندارد).

| # | بخش بحرانی | قاعده‌های سند پروژه | سازوکار | ADR |
| --- | --- | --- | --- | --- |
| ۱ | Hold هم‌زمان روی یک حساب | FR-LDG-02، NFR-LDG-02، BR-LDG-04 | قفل بدبینانه روی ردیف `account_balances` (`FOR UPDATE`) | [ADR-0001](adr/0001-hold-concurrency.md) |
| ۲ | Capture و Release یک Hold | FR-LDG-04، BR-LDG-06 | قفل بدبینانه با ترتیب ثابت: حساب‌ها، مانده‌ها (به ترتیب UUID)، بعد ردیف `holds` | [ADR-0002](adr/0002-capture-release-concurrency.md) |

---

## بخش ۱ — Hold هم‌زمان

**قاعده:** تحت ۲۰ درخواست هم‌زمان Hold روی یک حساب، هیچ‌گاه بیش از موجودی بلوکه نمی‌شود (NFR-LDG-02)؛ موجودی قابل‌برداشت هرگز منفی نمی‌شود (BR-LDG-04).

**داده‌ٔ مشترک:** ردیف `account_balances` حساب (`balance_book`، `held_amount`). کد: `HoldService.CreateHoldAsync`.

### سناریوی Race (اگر «بخوان، بررسی کن، بنویس» بدون قفل بود)

حساب با موجودی ۱۵۰٬۰۰۰ ریال و `held_amount = 0`؛ دو درخواست Hold صد‌هزار ریالی A و B.

| زمان | درخواست A | درخواست B | `held_amount` در دیتابیس |
| --- | --- | --- | --- |
| t1 | `SELECT` مانده: book=150k، held=0 | | 0 |
| t2 | | `SELECT` مانده: book=150k، held=0 | 0 |
| t3 | بررسی: 150k − 0 ≥ 100k ✔ | | 0 |
| t4 | | بررسی: 150k − 0 ≥ 100k ✔ | 0 |
| t5 | `UPDATE held = 0 + 100k` و درج Hold | | 100k |
| t6 | | `UPDATE held = 0 + 100k` (روی مقدار قدیمی) و درج Hold | **100k**، با ۲ Hold فعال |

درخواست B دقیقاً بین «خواندن» (t2) و «نوشتن» (t6) درخواست A وارد شد. نتیجه: دو Hold صدهزار‌ریالی روی حسابی با ۱۵۰ هزار، در حالی که `held_amount` فقط ۱۰۰ هزار را نشان می‌دهد؛ یعنی رزرو دوم گم شده و موجودی دوبار خرج‌شدنی است. (اگر به‌جای مقدار قدیمی، `held = held + 100k` نوشته می‌شد، نتیجه ۲۰۰ هزار روی ۱۵۰ هزار می‌شد و BR-LDG-04 می‌شکست.)

### تست
`ConcurrencyTests.Twenty_concurrent_holds_never_reserve_more_than_the_balance` — موجودی ۱٬۰۰۰٬۰۰۰ ریال، ۲۰ درخواست Hold صدهزار‌ریالی با کلیدهای Idempotency جدا، شروع هم‌زمان با مانع. نتیجهٔ درست: دقیقاً ۱۰ پاسخ `201` و ۱۰ پاسخ `422 INSUFFICIENT_FUNDS` (کد خطای این سرویس برای «FUNDS_INSUFFICIENT» جدول تمرین)، `held_amount = 1٬000٬000`، موجودی قابل‌برداشت صفر، ۱۰ Hold فعال که مجموعشان برابر `held_amount` است.

### رفع
- داخل یک تراکنش، `SELECT * FROM account_balances WHERE account_id = @id FOR UPDATE` قبل از بررسی موجودی؛ درخواست‌های رقیب پشت این قفل صف می‌کشند و مقدار به‌روز را می‌بینند.
- بررسی موجودی با کسر Holdهای منقضی از `held_amount`، افزایش مقدار ذخیره‌شده و درج Hold در همان تراکنش. Worker بعداً مقدار ذخیره‌شده را اصلاح می‌کند.
- قفل `FOR SHARE` روی `ledger_accounts` برای ثابت‌ماندن `posting_allowed` و ارز تا پایان تراکنش.
- Idempotency: `INSERT ... ON CONFLICT (operation, key) DO NOTHING` در `idempotency_keys` در همان تراکنش.

### قید پایگاه‌داده (خط آخر دفاع)
- `ck_account_balances_held_amount`: `held_amount >= 0`
- `CK_holds_amount_positive`: `amount > 0`
- `uq_holds_reference` (UNIQUE روی `reference_type, reference_id`): برای یک انتقال فقط یک Hold.

### رفتار در Conflict
`23505` روی Hold در `HoldService` به `409 CONFLICT` تبدیل می‌شود و در `GlobalExceptionHandler` هم برای `23505`، `40001` و `40P01` نگاشت سراسری به `409 CONFLICT` هست (بدون Retry)؛ پس هیچ‌کدام به ۵۰۰ نمی‌رسد. نبود موجودی `422 INSUFFICIENT_FUNDS` است. همه به قالب Problem Details با فیلد `code` برمی‌گردند.

### هزینه
درخواست‌های Hold روی یک حساب سریال می‌شوند و منتظر می‌مانند؛ حساب‌های مختلف از هم مستقل‌اند. Deadlock نداریم چون ترتیب قفل‌ها در این مسیر همیشه یکی است: حساب (`FOR SHARE`) و بعد مانده (`FOR UPDATE`). تماس بیرونی داخل تراکنش نیست؛ رخداد با Outbox ثبت می‌شود.

---

## بخش ۲ — Capture و آزادسازی یک Hold

**قاعده:** Capture کردن Hold و ثبت سند انتقال، و آزادسازی Hold (FR-LDG-04)؛ مجموع موجودی همهٔ حساب‌ها در هر لحظه صفر است (BR-LDG-06).

**داده‌ٔ مشترک:** ردیف `holds` (وضعیت)، ردیف‌های `account_balances` مبدأ و مقصد، سند و خطوط دفترکل. کد: `CaptureService.CaptureAsync`، `HoldService.ReleaseHoldAsync`، `HoldExpiryService`.

### سناریوی Race (اگر وضعیت Hold بدون قفل خوانده می‌شد)

Hold فعال ۵۰۰٬۰۰۰ ریالی؛ Capture (A) و Release (B) هم‌زمان.

| زمان | A: Capture | B: Release | وضعیت Hold | `held_amount` مبدأ |
| --- | --- | --- | --- | --- |
| t1 | می‌خواند: Hold = ACTIVE | | ACTIVE | 500k |
| t2 | | می‌خواند: Hold = ACTIVE | ACTIVE | 500k |
| t3 | `held −= 500k`، ثبت سند انتقال (مبدأ −500k، مقصد +500k)، Hold = CAPTURED | | CAPTURED | 0 |
| t4 | | `held −= 500k` (دومین کسر) | RELEASED یا CAPTURED | **−500k** (یا کسر از رزرو Holdهای دیگر) |

درخواست B دقیقاً بین «خواندن وضعیت» (t2) و «نوشتن» (t4) درخواست A وارد شد. پول هم منتقل شده و هم رزرو آن آزاد شده است؛ رزرو دوباره‌کسرشده از Holdهای دیگر همان حساب کم می‌کند یا قید `held_amount >= 0` شکسته می‌شود.

### تست
`ConcurrencyTests.Capture_and_release_racing_on_one_hold_settle_exactly_once` — Hold فعال ۵۰۰٬۰۰۰ ریالی، ۱۰ Capture و ۱۰ Release هم‌زمان با کلیدهای متفاوت.

عددهای جدول تمرین («دقیقاً یکی از ۲۰ موفق») را با طراحی خودمان تطبیق دادیم: در این سرویس Release روی Hold که قبلاً آزاد شده، idempotent است و `200` می‌گیرد (تست `ReleaseHoldTests.Concurrent_releases_free_funds_once`). پس نتیجهٔ درست یکی از دو حالت قطعی است:
- **Capture برنده شد:** یک Capture `200`، ۹ Capture دیگر `409`، هر ۱۰ Release `409 HOLD_ALREADY_CAPTURED`؛ دقیقاً یک سند انتقال؛ مبدأ ۵۰۰٬۰۰۰ و مقصد ۵۰۰٬۰۰۰.
- **Release برنده شد:** هر ۱۰ Capture `409`، هر ۱۰ Release `200`؛ هیچ سندی؛ مبدأ ۱٬۰۰۰٬۰۰۰ و مقصد صفر.

در هر دو حالت: `held_amount = 0`، پاسخ ۵۰۰ نداریم و جمع `balance_book` همهٔ حساب‌ها قبل و بعد برابر است.

### رفع
قفل بدبینانه با ترتیب ثابت، همه در یک تراکنش:
1. قفل Advisory تراکنشی روی کلید Idempotency (یک کلید، یک اجرا در هر لحظه).
2. `FOR SHARE` روی `ledger_accounts` مبدأ و مقصد، به ترتیب UUID.
3. `FOR UPDATE` روی `account_balances` مبدأ و مقصد، به ترتیب UUID.
4. `FOR UPDATE` روی ردیف `holds` و **خواندن دوبارهٔ وضعیت بعد از گرفتن قفل**؛ فقط `ACTIVE` ادامه می‌دهد.

Release و مسیر انقضای خودکار هم همین ترتیب را رعایت می‌کنند (مانده، بعد Hold). انقضا با `FOR UPDATE SKIP LOCKED` درخواست در حال اجرا را رد می‌کند و وضعیت را دوباره می‌سنجد.

### قید پایگاه‌داده
- `ck_account_balances_held_amount`: `held_amount >= 0` — کسر دوباره از رزرو را رد می‌کند.
- برای تکرار Capture محافظ اصلی قفل ردیف و بررسی مجدد وضعیت است. Capture با کلید تکراری پاسخ قبلی را از جدول `idempotency_keys` با محدودهٔ `capture` برمی‌گرداند.

### رفتار در Conflict
Hold غیرفعال به `409` با کدهای `HOLD_ALREADY_CAPTURED`، `HOLD_EXPIRED` یا `HOLD_NOT_ACTIVE` تبدیل می‌شود. `23505`، `40001` و `40P01` غیرمنتظره در `GlobalExceptionHandler` به `409 CONFLICT` نگاشت می‌شوند (در `CaptureService` خطای گذرای Npgsql پیش‌تر `503` می‌شود). Release تکراری `200` می‌گیرد؛ Release روی Hold گرفته‌شده `409 HOLD_ALREADY_CAPTURED`.

### هزینه
Captureها و Releaseهای یک Hold و Holdهای یک حساب پشت هم صف می‌کشند. چون هر مسیر قفل‌ها را با همین ترتیب می‌گیرد، چرخهٔ انتظار (Deadlock) ایجاد نمی‌شود. تماس بیرونی داخل تراکنش نداریم؛ سند و رخداد `EntryPosted` در همان تراکنش و با Outbox ثبت می‌شوند.

---

## Key-Idempotency هم‌زمان
`POST /api/v1/holds` از `IdempotencyService` استفاده می‌کند: قفل Advisory روی `operation:key`، `INSERT ... ON CONFLICT (operation, key) DO NOTHING` در همان تراکنشی که اثر تجاری ثبت می‌شود، و پاسخ ذخیره‌شده برای تکرار. درخواست هم‌زمان با همان کلید منتظر می‌ماند و بعد از Commit همان پاسخ اول را می‌گیرد. تست: `ConcurrencyTests.Ten_concurrent_hold_requests_with_one_key_create_one_hold`.
