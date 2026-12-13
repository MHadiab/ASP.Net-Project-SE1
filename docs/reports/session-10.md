# بخش‌های بحرانی سرویس S2 (دفترکل و موجودی)

بخش بحرانی جایی است که چند درخواست هم‌زمان یک داده‌ی مشترک را می‌خوانند و بر اساس آن می‌نویسند. در S2 داده‌ی مشترک
ردیف حساب در `account_balances` است (`balance_book` و `held_amount`) و ردیف `holds`.

قاعده‌ی کلی: **هیچ قفل درون‌برنامه‌ای (mutex، lock، SemaphoreSlim، متغیر سراسری) برای حفظ Invariantها نداریم.**
همه‌چیز با قفل ردیف و قید در PostgreSQL انجام می‌شود، پس با دو نمونه از سرویس هم درست کار می‌کند.
(تنها `SemaphoreSlim` در پروژه، `RabbitMqEventPublisher` است که فقط کانال AMQP را سریال می‌کند و ربطی به
Invariantهای مالی ندارد؛ درستی پول به آن بستگی ندارد.)

ترتیب قفل‌ها در مسیرهای نوشتن (مطابق کد فعلی):
- Hold: `account_balances` مبدأ (FOR UPDATE) ← درج Hold.
- Release: `account_balances` مبدأ (FOR UPDATE) ← `holds` (FOR UPDATE).
- Capture: `account_balances` همه‌ی حساب‌های درگیر به ترتیب `id` صعودی (FOR UPDATE) ← `holds` (FOR UPDATE)
  ← در `PostingService`: `ledger_accounts` (FOR SHARE) و دوباره مانده‌ها (که از قبل قفل‌اند).

---

## بخش ۱: Hold هم‌زمان روی یک حساب

**قاعده‌ها (سند پروژه):**
- LDG-NFR-02: تحت ۲۰ درخواست هم‌زمان Hold روی یک حساب، هیچ‌گاه بیش از موجودی بلوکه نمی‌شود.
- LDG-BR-04: موجودی قابل‌برداشت حساب مشتری هرگز منفی نمی‌شود.

**داده‌ی مشترک:** ردیف `account_balances` همان حساب (`held_amount`) و مجموعه‌ی Holdهای فعال آن.

### سناریوی Race (بدون قفل)

حساب: `balance_book = 1,000,000` و `held_amount = 900,000` (قابل‌برداشت ۱۰۰,۰۰۰). A و B هر کدام ۱۰۰,۰۰۰ می‌خواهند.

| زمان | درخواست A | درخواست B |
|---|---|---|
| ۱ | ردیف موجودی را می‌خواند: book=۱,۰۰۰,۰۰۰ و held=۹۰۰,۰۰۰ ← قابل‌برداشت ۱۰۰,۰۰۰ کافی است | |
| ۲ | | همان ردیف را می‌خواند (A هنوز ننوشته): قابل‌برداشت ۱۰۰,۰۰۰ کافی است |
| ۳ | Hold درج می‌کند، `held_amount = 1,000,000`، Commit | |
| ۴ | | Hold درج می‌کند، `held_amount = 900,000 + 100,000` را از خوانده‌ی قدیمی حساب می‌کند، Commit |

**نتیجه:** دو Hold فعال (جمع ۲۰۰,۰۰۰) با قابل‌برداشت فقط ۱۰۰,۰۰۰ ساخته شد. `held_amount` برابر جمع Holdهای فعال
نیست و یک ریال دوبار وعده داده شده است. درخواست B بین «خواندن در گام ۲» و «نوشتن در گام ۴» وارد شد.

### سازوکار (پنج سؤال جدول جلسه)

| سؤال | جواب |
|---|---|
| Invariant روی یک ردیف است و در یک WHERE جا می‌شود؟ | تا حدی، ولی Hold باید Idempotent هم باشد (`transfer_id` تکراری همان Hold را برگرداند) و همزمان یک ردیف `holds` درج شود؛ UPDATE شرطی تنها کافی نیست. |
| قاعده «حداکثر یکی» است؟ | برای هر `transfer_id` بله: `UNIQUE (reference_type, reference_id)` روی `holds`؛ خطای `23505` به `409 CONFLICT` تبدیل می‌شود. |
| باید خواند، حساب کرد، نوشت و رقابت زیاد است؟ | **بله ← قفل بدبینانه:** `SELECT … FROM account_balances WHERE account_id = … FOR UPDATE` در همان تراکنش. |

**انتخاب:** قفل ردیف موجودی (`LockBalanceAsync` در `HoldService`) پیش از خواندن موجودی. درخواست دوم تا Commit اولی منتظر
می‌ماند و بعد موجودی به‌روز را می‌بیند.

**قید دیتابیس (خط آخر دفاع):** `ck_account_balances_held_amount`: `held_amount >= 0`؛
`uq_holds_reference` (یکتایی `reference_type + reference_id`) و `CK_holds_amount_positive` (`amount > 0`).
قید «`held_amount <= balance_book`» را اضافه نکرده‌ایم؛ جلوی Hold بیش از موجودی فقط قفل ردیف و بررسی در کد است
(هزینه‌ی این انتخاب در ADR آمده).

**رفتار در Conflict:** موجودی کافی نیست ← `422 INSUFFICIENT_FUNDS`؛ `transfer_id` تکراری با مشخصات متفاوت ← `409 CONFLICT`؛
هیچ خطای PostgreSQL به ۵۰۰ نمی‌رسد.

**تست:** `ConcurrencyTests.Twenty_concurrent_holds_never_reserve_more_than_the_balance`
(۲۰ Hold ۱۰۰,۰۰۰ روی حساب یک‌میلیون‌ریالی؛ دقیقاً ۱۰ موفق و ۱۰ تا `INSUFFICIENT_FUNDS`؛ قابل‌برداشت صفر).

---

## بخش ۲: Capture و Release هم‌زمان روی یک Hold

**قاعده‌ها:**
- LDG-FR-04: Capture کردن Hold و ثبت سند انتقال به حساب مقصد، و آزادسازی Hold.
- LDG-BR-06: مجموع موجودی همه‌ی حساب‌های دفترکل در هر لحظه صفر است.

**داده‌ی مشترک:** ردیف Hold (`status`) و ردیف موجودی حساب مبدأ (`held_amount`).

### سناریوی Race (بدون قفل)

Hold فعال ۵۰۰,۰۰۰. C یک Capture و R یک Release است.

| زمان | Capture (C) | Release (R) |
|---|---|---|
| ۱ | Hold را می‌خواند: `ACTIVE` | |
| ۲ | | Hold را می‌خواند: `ACTIVE` |
| ۳ | | Hold را `RELEASED` می‌کند، `held_amount -= 500,000`، Commit، پاسخ ۲۰۰ |
| ۴ | سند انتقال ثبت می‌کند (بدهکار مبدأ، بستانکار مقصد)، Hold را `CAPTURED` می‌کند، `held_amount -= 500,000`، Commit | |

**نتیجه:** پول جابه‌جا شد در حالی که S3 جواب «آزاد شد» گرفته بود؛ `held_amount` دو بار کم شد (پول بلوکه‌ی Holdهای دیگر هم
آزاد می‌شود)؛ وضعیت نهایی `CAPTURED` است ولی Release هم ۲۰۰ داده بود. C بین «خواندن در گام ۱» و «نوشتن در گام ۴» وارد R شد.

### سازوکار

| سؤال | جواب |
|---|---|
| Invariant روی یک ردیف و یک WHERE؟ | نه؛ Capture چند ردیف را عوض می‌کند (دو حساب، سند و ردیف‌ها، Hold). |
| «حداکثر یکی» است؟ | بله، ولی جلوی سند دوم برای یک Hold قفل ردیف Hold و بازخوانی وضعیت است، نه `UNIQUE` روی `hold_id` (قید `UNIQUE` فقط روی `entry_number` و `reverses_entry_id` داریم). |
| باید خواند و بعد نوشت و رقابت زیاد است؟ | **بله ← قفل بدبینانه** با ترتیب ثابت. |

**انتخاب:** هر دو مسیر اول `account_balances` را `FOR UPDATE` قفل می‌کنند (Release فقط مبدأ، Capture همه‌ی حساب‌های درگیر به ترتیب `id`) و بعد ردیف Hold را `FOR UPDATE`.
بعد از گرفتن قفل، وضعیت Hold **دوباره** خوانده می‌شود (`ReloadAsync`)، چون EF ممکن است نسخه‌ی قدیمی را نگه داشته باشد.
Capture داخلی دو حساب را به ترتیب `id` قفل می‌کند تا دو Capture هم‌زمان Deadlock نکنند.

**قید دیتابیس:** `CHECK held_amount >= 0`، سند و ردیف‌های سند تغییرناپذیرند (Migration
`EnforceJournalImmutability`)، `UNIQUE` روی `reverses_entry_id`.

**رفتار در Conflict:**
- Capture روی Hold غیرفعال ← `409` (`HOLD_ALREADY_CAPTURED`، `HOLD_NOT_ACTIVE`، `HOLD_EXPIRED`).
- Release روی Hold کپچرشده ← `409 HOLD_ALREADY_CAPTURED`.
- Release تکراری روی Hold آزادشده ← `200` (مطابق US-4، Idempotent). **تفاوت با جدول تمرین:** اگر Release برنده شود،
  هر ۱۰ Release جواب ۲۰۰ می‌گیرند و ۱۰ Capture همه ۴۰۹ می‌شوند، نه «یکی از ۲۰ موفق». اگر Capture برنده شود، دقیقاً یک
  Capture ۲۰۰ می‌گیرد و ۱۹ تای دیگر ۴۰۹ می‌شوند. در هر دو حالت **یک و فقط یک نتیجه‌ی نهایی** برای Hold ثبت می‌شود.

**تست:** `ConcurrencyTests.Ten_captures_and_ten_releases_on_one_hold_end_in_exactly_one_outcome`.
