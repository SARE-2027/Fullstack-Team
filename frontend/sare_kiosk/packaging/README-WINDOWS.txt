SARE Smart Kiosk — Windows Quick Start
======================================

1. Run `sare_kiosk.exe` directly (works even offline using the built-in demo engine).
2. To connect to a running SARE Backend API, pass CLI flags or set environment variables:

   sare_kiosk.exe --api-url=http://localhost:5111 --cart-id=CART_01 --cart-number=01

   Or via PowerShell environment variables:
   $env:SARE_API_URL = "http://localhost:5111"
   $env:SARE_CART_ID = "CART_01"
   .\sare_kiosk.exe

تشغيل سريع على ويندوز:
- شغّل `sare_kiosk.exe` مباشرة (يعمل حتى بدون إنترنت عبر المحرك المحلي للتجربة).
- للربط بسيرفر الباك إند، مرّر رابط الـ API كـ argument:
  sare_kiosk.exe --api-url=http://localhost:5111 --cart-id=CART_01 --cart-number=01
