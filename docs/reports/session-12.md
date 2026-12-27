# گزارش جلسه ۱۲ — S2 دفترکل و موجودی

> جزئیات در `docs/threat-model.md` و `docs/security.md`.

## ۱. پنج تهدید اصلی

| تهدید | دسته‌ی STRIDE | راهکار | آزمون حمله |
|---|---|---|---|
| درخواست بدون کلید، کلید ناشناخته، منقضی یا بدشکل از یک Container همسایه | Spoofing | کلید جدا برای هر صداکننده، فقط هش SHA-256، مقایسه‌ی زمان-ثابت، انقضا، ۴۰۱ یکسان | `No_key_is_401_for_every_policy`، `Unknown_key_is_401_for_every_policy`، `Expired_key_is_401` |
| کلید با دسترسی کم Hold بسازد، سند ثبت کند یا Reverse بزند | Elevation of privilege | پنج Policy؛ Reverse فقط با هویت S6؛ `ledger.reverse` از S3 برداشته شد | `Valid_key_without_the_needed_scope_is_403_and_changes_nothing` |
| مبلغ منفی، صفر، اعشاری، رشته یا بزرگ‌تر از int64 | Tampering | `long` اکید، `GreaterThan(0)`، ۴۰۰ بدون تکرار مقدار | `Bad_amount_is_400_without_echoing_the_value_and_creates_no_hold` |
| بدنه‌ی بزرگ یا `limit` بزرگ | Denial of service | سقف ۱ مگابایت با ۴۱۳، `limit` فقط ۱ تا ۲۰۰ | `Body_over_one_megabyte_is_413_and_creates_no_hold`، `Limit_above_200_or_below_1_is_400` |
| توکن مشتری یا JWT با `alg: none` به‌جای کلید سرویس؛ لو رفتن علت در ۴۰۱ | Spoofing، Information disclosure | S2 فقط توکن مات می‌گیرد؛ ۴۰۱ همیشه یک جمله؛ علت فقط در لاگ | `Customer_jwt_cannot_create_a_hold`، `Jwt_with_alg_none_cannot_create_a_hold`، `The_401_body_never_says_what_was_wrong` |

## ۲. آزمون‌های حمله

فایل `tests/Ledger.Tests/SecurityAttackTests.cs` (دسته‌ی `Attack`) در `ci.yml` روی هر Pull Request اجرا می‌شود: بدون کلید / کلید ناشناخته برای هر پنج Policy، کلید بدشکل و منقضی، یکسان بودن بدنه‌ی ۴۰۱، JWT مشتری و `alg: none`، ۴۰۳ برای کلید بدون Scope (از جمله کلید Read روی ساخت Hold) و برای Reverse بدون هویت S6، کنترل مثبت برای کلیدهای درست، مبلغ نامعتبر (شش حالت)، ارز اشتباه، `limit`، بدنه‌ی بزرگ (۴۱۳)، Mass Assignment، حساب `SYSTEM`، CORS از مبدأ ناشناخته (و کنترل مثبت برای مبدأ تنظیم‌شده‌ی اپ Blazor)، `nosniff`، و Swagger غیرفعال. هر آزمون جز کد پاسخ اثر نداشتن را هم (تعداد Hold، حساب و سند) می‌سنجد. لینک اجرای سبز CI: 
https://github.com/MHadiab/ASP.Net-Project-SE1/actions/runs/52164786026/job/161305813552?pr=49
https://github.com/MHadiab/ASP.Net-Project-SE1/actions/runs/52164786025/job/161305813316?pr=49

## ۳. gitleaks و اسکن وابستگی

| | پیش | پس |
|---|---|---|
| یافته‌های gitleaks (کل تاریخچه) | 6 | 0 |
| آسیب‌پذیری بالا یا بحرانی در وابستگی‌های NuGet (سرویس، Blazor، تست‌ها) | 0 | 0 |
| آسیب‌پذیری بالا یا بحرانی در پوشه‌ی React قدیمی `frontend/` (`vite`) | 1 | حذف شد (پوشه‌ی بلااستفاده بود؛ فرانت‌اند ما Blazor است) |

از ۶ یافته‌ی gitleaks، دو تا Secret واقعی بودند (`.env`، Commit `b8b0d6f`، فقط رمز دیتابیس محلی): رمز عوض شد و اثر انگشتشان با توضیح در `.gitleaksignore` ماند، چون Commit از تاریخچه پاک نمی‌شود. چهار تای دیگر هشدار اشتباه در `ReversalPostingTests.cs` بودند و با توضیح نادیده گرفته شدند. هیچ آسیب‌پذیری وابستگی‌ای نادیده گرفته نشد.

## ۴. دو تصمیم

- **دسترسی به شیء دیگران:** S2 مشتری ندارد؛ کلید بدون Scope ۴۰۳ می‌گیرد و شناسه‌ی ناموجود ۴۰۴، در همه‌ی Endpointها یکسان. چون صداکننده سرویس مورد اعتماد است و مالکیت مشتری را S1 و S3 پیش از صدا زدن S2 بررسی می‌کنند، خطر حدس وجود شیء ندارد.
- **هویت صداکننده‌ها:** توکن مشتری را S2 نمی‌گیرد. هر سرویس یک کلید تصادفی مات دارد؛ S2 SHA-256 آن را با مقایسه‌ی زمان-ثابت و انقضا بررسی می‌کند و هر کلید فقط Scope خودش را می‌گیرد (Reverse علاوه بر آن هویت S6 می‌خواهد).

## ۵. ریسک‌های پذیرفته‌شده

- ترافیک داخل Compose HTTP ساده است؛ HSTS هم به همین دلیل نیست.
- فرانت‌اند Blazor (`src/Frontend`) را nginx سرو نمی‌کند (داشبورد توسعه)؛ CSP و `Referrer-Policy` نداریم، فقط `nosniff` از API. اپ توکن یا Secret ندارد.
- `ledger.read` برای S1 و S4 همه‌ی خواندن‌ها را باز می‌کند؛ جدا کردنش Scope جدید و تغییر هماهنگ سه تیم می‌خواست.
- S2 مالکیت مشتری را بررسی نمی‌کند و به S1 و S3 اعتماد دارد.
- توکن خام S3 در محیط کانتینر S2 است (در حافظه هش می‌شود)، و چرخش یا لغو کلید راه‌اندازی دوباره می‌خواهد.
