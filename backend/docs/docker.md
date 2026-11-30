# تشغيل SARE Backend وقاعدة البيانات عبر Docker

هذا الدليل يشرح أسرع طريقة لتشغيل الباك إند وPostgreSQL لكل أعضاء الفريق (فرونت، هاردوير، باك إند) بأمر واحد فقط.

---

## 1. لفريق الفرونت والهاردوير (بدون تثبيت .NET SDK أو PostgreSQL أو Build محلي!)

كل اللي تحتاجه هو تثبيت **Docker Desktop** فقط، ثم تشغيل ملف `docker-compose.prebuilt.yml` (يسحب صورة الباك إند المبنية مسبقًا من GitHub Container Registry `ghcr.io` — وتدعم Windows/Linux x64 وMac Apple Silicon وRaspberry Pi ARM64):

```powershell
# من جذر المستودع (أو حتى بتحميل ملف docker-compose.prebuilt.yml وحده!)
docker compose -f docker-compose.prebuilt.yml pull
docker compose -f docker-compose.prebuilt.yml up -d
```

خلال ثوانٍ:
- قاعدة البيانات PostgreSQL 16 تقوم وتطبّق جميع الـ **Migrations** تلقائيًا.
- يتم زرع الأدمن الافتراضي (`admin@sare.com` / `Admin@123456`) ومنتجات التجربة والـ 7 طرق دفع تلقائيًا.
- **الـ API وSwagger UI:** `http://localhost:5000/swagger`
- **Health Check:** `http://localhost:5000/health`
- **تطبيق الكشك (`sare_kiosk.exe`):** يشتغل مباشرة مع `http://localhost:5000` بدون أي إعدادات إضافية!

> **ملاحظة لصاحب المستودع أول مرة بعد النشر على `ghcr.io`:**
> بعد أول تشغيل لـ Workflow `Publish SARE Backend Docker Image`، ادخل على **Packages ← `sare-api` ← Package settings** على GitHub وتأكد أن الصلاحية **Public** (أو مربوطة بالـ repo)، عشان أعضاء التيم يسحبوا الصورة مباشرة بدون الحاجة لـ `docker login ghcr.io`.

---

## 2. لفريق الباك إند (البناء والتجربة من الكود المحلي)

```powershell
# بناء وتشغيل الكود المحلي + PostgreSQL
docker compose up --build -d

# متابعة السجلات
docker compose logs -f api

# تشغيل pgAdmin أيضًا لفتح الداتابيز من المتصفح (http://localhost:5050)
docker compose --profile tools up -d

# إيقاف الحاويات مع الاحتفاظ بالبيانات
docker compose down

# إيقاف الحاويات ومسح الداتابيز والصور للبدء من الصفر
docker compose down -v
```

لتخصيص البورتات أو كلمات المرور أو الأسرار، انسخ `.env.example` إلى `.env` وعدّل القيم كما تشاء.

---

## 3. توصيل Admin Frontend لاحقًا

عند إضافة مشروع لوحة الأدمن داخل `frontend/sare_admin` مع `Dockerfile`، أزل التعليق عن خدمة `admin-web` في `docker-compose.yml` ليعمل مع `api` و`db` بنفس أمر `docker compose up -d`.
