# امنیت سرویس S2 — دفترکل و موجودی

مقدار هیچ Secret‌ی در این فایل نیست؛ فقط نام آن‌ها.

## ۱. خروجی gitleaks

| زمان | تعداد یافته | توضیح |
|---|---|---|
| پیش از این تمرین | 6 | `gitleaks git . --redact -v` روی تاریخچه‌ی کل ریپو. ۴ یافته‌ی `generic-api-key` در `tests/Ledger.Tests/ReversalPostingTests.cs` (خط ۱۴۲ و ۱۴۶ در دو Commit: `605d5cc` و `843d31d`)، و ۲ یافته‌ی `generic-api-key` در `.env` (خط ۲ و ۴ در Commit `b8b0d6f`) |
| بعد از این تمرین | 0 | هر ۶ اثر انگشت با توضیح در `.gitleaksignore` است: ۴ هشدار اشتباه و ۲ Secret واقعی که قبلاً عوض شده (بخش ۲ و ۴) |

## ۲. Secret‌های عوض‌شده

| نام متغیر | کجا لو رفته بود (فایل و Commit) | کجا استفاده می‌شد | کی عوض شد |
|---|---|---|---|
| `POSTGRES_PASSWORD` و مقدار مرتبط با آن (دو یافته‌ی `.env`، خط ۲ و ۴) | `.env`، Commit `b8b0d6f` (و Commit `f47b4fd` که `.env` را تغییر داده است) | فقط PostgreSQL محلی Compose هر عضو تیم (سرویس `db`، پورت `127.0.0.1:5433`). در Staging استفاده نمی‌شد: آنجا `LEDGER_DB_PASSWORD` تصادفی را `verify` یا `STAGING_ENV` می‌سازد | پیش از تحویل جلسه‌ی ۱۲. هر عضو تیم رمز تازه‌ی تصادفی در `.env` محلی خودش گذاشت و دیتابیس محلی را از نو ساخت. `.env` در `.gitignore` است و نسخه‌ی تازه Commit نشد |

مقدار `S3_JWT_SECRET` مال S3 است و در ریپوی S2 نیست؛ در این ریپو هیچ فایلی آن را ندارد.

## ۳. اسکن وابستگی

| بسته‌ها | قبل | بعد |
|---|---|---|
| NuGet همه‌ی پروژه‌ها، از جمله فرانت‌اند Blazor `src/Frontend` (`dotnet list <csproj> package --vulnerable --include-transitive`) | بدون آسیب‌پذیری بالا یا بحرانی | بدون تغییر، بدون آسیب‌پذیری |
| npm: پوشه‌ی React قدیمی `frontend/` (`vite`، آسیب‌پذیری بحرانی GHSA-p4f5-76q4-ffq7) | ۱ آسیب‌پذیری بحرانی | پوشه حذف شد |

پوشه‌ی `frontend/` (اپ React) بقایای یک نسخه‌ی قدیمی بود و فرانت‌اند واقعی ما اپ Blazor در `src/Frontend` است. این پوشه هیچ‌جا استفاده نمی‌شد، پس به‌جای به‌روزرسانی وابستگی‌هایش حذف شد.

## ۴. موارد نادیده‌گرفته

| اثر انگشت | دلیل | تا کی |
|---|---|---|
| `605d5cc...:tests/Ledger.Tests/ReversalPostingTests.cs:generic-api-key:142` و `:146` | هشدار اشتباه: رشته‌ی ساختگی (کلید Idempotency آزمایشی) داخل تست، نه Secret | تا وقتی این Commit در تاریخچه است |
| `843d31d...:tests/Ledger.Tests/ReversalPostingTests.cs:generic-api-key:142` و `:146` | هشدار اشتباه: همان رشته‌ی آزمایشی در Commit دیگر | تا وقتی این Commit در تاریخچه است |
| `b8b0d6f...:.env:generic-api-key:2` و `:4` | Secret واقعی بود (رمز دیتابیس محلی) و عوض شده؛ مقدار قدیمی دیگر هیچ‌جا معتبر نیست. Commit را نمی‌شود از تاریخچه پاک کرد، پس فقط برای اینکه Check هر بار قرمز نشود نادیده گرفته شد | دائمی، چون Commit در تاریخچه می‌ماند |

برای وابستگی‌ها هیچ مورد نادیده‌گرفته‌ای نداریم.

## ۵. کلیدهای مشترک با سرویس‌های دیگر

| نام در `.env.example` مخزن `labbank-platform` | صداکننده | سرویس مقصد | مقصد چه چیزی نگه می‌دارد (کلید یا هش) |
|---|---|---|---|
| `S3_TO_S2_SERVICE_TOKEN` | S3 | S2 | توکن خام در متغیر محیطی؛ S2 هنگام شروع در حافظه SHA-256 می‌گیرد و با مقایسه‌ی زمان-ثابت بررسی می‌کند |
| `S1_TO_S2_SERVICE_TOKEN` | S1 | S2 | توکن خام در محیط؛ S2 هش را در زمان شروع محاسبه می‌کند |
| `S4_TO_S2_SERVICE_TOKEN` | S4 | S2 | توکن خام در محیط؛ S2 هش را در زمان شروع محاسبه می‌کند |
| `S6_TO_S2_SERVICE_TOKEN` | S6 | S2 | توکن خام در محیط؛ S2 هش را در زمان شروع محاسبه می‌کند |
| `S2_TO_S6_APPROVALS_KEY` | S2 | S6 | توکن خام برای صدا زدن S6؛ نام قدیمی `S2_APPROVALS_TOKEN` در Compose محلی پشتیبانی می‌شود |

دسترسی پیش‌فرض هر کلید (AP-07): S3 فقط `ledger.read` و `ledger.holds`، S1 `ledger.accounts` و `ledger.read`، S4 `ledger.read`، S6 `ledger.read` و `ledger.reverse`. اگر برای مشتری از قبل scope تنظیم شده باشد، توکن محیطی فقط هش را جایگزین می‌کند و scope را تغییر نمی‌دهد؛ تنظیم S6 موجود باید صریحاً هر دو مجوز را داشته باشد. توکن‌ها باید مجزا و ۳۲ تا ۵۱۲ نویسه بدون فاصله باشند. پیکربندی پلتفرم باید مقادیر متناظر را از محیط به S2 بدهد و هش‌های ثابت قدیمی را حذف کند؛ هیچ مقدار واقعی را در مخزن قرار ندهید.

## ۶. لاگ و سرآیندها

- **لاگ:** پس از یک درخواست با کلید معتبر و یکی با کلید غلط، این دستور را روی لاگ سرویس اجرا کردیم: `docker compose logs ledger | grep -iE "password|bearer|eyJ"`. نتیجه: بدون هیچ خروجی. لاگ ردشدن کلید فقط علت کلی را می‌نویسد («unknown token»، «expired token of client X»)، نه خود توکن.
- **سرآیندها:** فرانت‌اند ما اپ Blazor WebAssembly (`src/Frontend`) است و nginx سرو نمی‌کندش (سرور توسعه)، پس CSP و `Referrer-Policy` را نداریم و در مدل تهدید ثبت شده. `X-Content-Type-Options` را خود API می‌فرستد: `curl -sI http://localhost:8082/health` سرآیند `x-content-type-options: nosniff` را نشان داد.
- **CORS:** فقط مبدأ اپ Blazor از تنظیم `Cors:AllowedOrigins` مجاز است (در Development علاوه بر آن `http://localhost:8088` برای Swagger UI). هیچ `*` وجود ندارد و در راه‌اندازی رد می‌شود. `Unknown_origin_gets_no_cors_header` و `Configured_frontend_origin_still_gets_its_cors_header` آن را در CI می‌سنجند.
- **Secret در اپ Blazor:** هر چیز داخل بسته‌ی WebAssembly و `wwwroot` را مرورگر دانلود می‌کند. `src/Frontend/wwwroot/appsettings.json` فقط `ApiSettings:BaseUrl` دارد. جست‌وجوی `MarkupString` در `src/Frontend` (معادل `dangerouslySetInnerHTML`): بدون یافته. جست‌وجوی `secret|token|password|bearer|apikey` در `src/Frontend`: بدون یافته. اپ هیچ توکنی ندارد و `localStorage` و `sessionStorage` را به کار نمی‌برد.
