SARE Smart Kiosk — Linux & Raspberry Pi Quick Start
===================================================

Runtime prerequisite (Ubuntu / Debian / Raspberry Pi OS):
  sudo apt-get update && sudo apt-get install -y libgtk-3-0 liblzma5

1. Extract the archive:
   tar -xzf sare_kiosk-*.tar.gz
   cd sare_kiosk-*

2. Run directly (works offline with built-in demo engine, or connected to backend):
   ./run-kiosk.sh

   With custom backend URL & cart identity:
   ./run-kiosk.sh --api-url=http://sare.local:5111 --cart-id=CART_01 --cart-number=01

   Or configure permanently on Raspberry Pi in `/etc/sare/config.json`.

تشغيل سريع على لينكس / Raspberry Pi:
- فك الضغط بـ `tar -xzf sare_kiosk-*.tar.gz` ثم شغّل `./run-kiosk.sh`.
- للربط بالباك إند مرّر `--api-url=http://<server-ip>:5111 --cart-id=CART_01`.
