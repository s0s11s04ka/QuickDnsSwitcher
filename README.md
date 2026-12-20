# QuickDnsSwitcher

[![Release](https://img.shields.io/github/v/release/s0s11s04ka/QuickDnsSwitcher?style=flat-square&color=111111&label=Release)](https://github.com/s0s11s04ka/QuickDnsSwitcher/releases/latest)
[![Build](https://img.shields.io/github/actions/workflow/status/s0s11s04ka/QuickDnsSwitcher/release.yml?style=flat-square&label=Build)](https://github.com/s0s11s04ka/QuickDnsSwitcher/actions/workflows/release.yml)
[![License](https://img.shields.io/github/license/s0s11s04ka/QuickDnsSwitcher?style=flat-square&label=License)](LICENSE)
![Platform](https://img.shields.io/badge/Windows-10%20%2F%2011%20x64-2b2b2b?style=flat-square)
![DotNet](https://img.shields.io/badge/.NET-8.0%20WPF-2b2b2b?style=flat-square)

Минималистичная утилита для Windows 10/11 (.NET 8 WPF), объединяющая в одном окне **Split-DNS**, **Zapret v1/v2 (DPI-обход)**, **Telegram MTProto→WS Proxy** и **Глобальный DNS с Windows 11 DoH**.

## Основные возможности

- **Отдельные сервисы (Split-DNS через Windows NRPT + локальный DoH-релей)** — точечная маршрутизация только нужных сервисов (**ChatGPT / OpenAI**, **Claude**, **Gemini / AI Studio**, **Google Antigravity**, **GitHub Copilot**, **Microsoft Copilot**, **Grok**, **Perplexity AI**, **Cursor / Windsurf**, **Notion**, **JetBrains**, **Spotify**, **Discord / YouTube (DoH + DPI)**, **Telegram (веб и t.me)** с Telegram Edge fallback и свои домены) через встроенный релей `127.0.0.63:53` с **Авто-пулом** (`MagicDNS`, `Pereval.top`, `Malw.link` и др.), проверкой TCP:443, подавлением AAAA/HTTPS и живым журналом. Остальной интернет работает через обычный DNS.
- **Встроенный Zapret v1/v2 (`Flowseal/zapret-discord-youtube` — `winws.exe` / `winws2.exe`)** — скачивание и обновление пакета с GitHub или подключение существующей папки (v1 или v2), все стратегии `general*.bat`, запуск как фоновый процесс или системная служба Windows, **Game Filter**, **IPSet Filter**, **YouTube WS**, **Active Fakes**, обновление `ipset`/`hosts`, редактор пользовательских списков, диагностика и автоподбор стратегий с детальным статусом по каждому узлу.
- **Встроенный Telegram Proxy (`MTProto → WebSocket`)** — нативная C#-реализация без Python и отдельных консольных окон: тёплый пул WS/CF-соединений (`kws*.web.telegram.org`), TLS SNI Fronting, параллельная гонка Cloudflare-доменов и TCP fallback для быстрой загрузки медиа, живой журнал трафика и подключение Telegram Desktop в 1 клик (`tg://proxy?...`).
- **Весь интернет (Global DNS + Windows 11 DoH)** — переключение DNS сетевого адаптера в 1 клик (или из трея), нативная настройка DNS-over-HTTPS (`DohInterfaceSettings`) со строгим режимом без отката на UDP/53 (`udpfallback=no`) и предупреждением при утечке через IPv6 DNS.
- **Проверка задержки и глубокая диагностика** — встроенный RFC 1035 UDP + HTTP/2 DoH клиент с сортировкой по пингу, проверка доступности ИИ-сервисов с детектом заглушек и `Google /sorry/index`.
- **Обновление IP Smart DNS** — резолв свежих публичных IP-адресов через DoH и сброс к заводским (ПКМ по кнопке `Обновить IP`).
- **Системный трей и Single-Instance** — управление Split-DNS, Zapret, Telegram Proxy и глобальными DNS из трея; защита от запуска второй копии.
- **Безопасное автообновление с GitHub** — фоновая проверка релизов с верификацией SHA-256 через `SHA256SUMS.txt`.

---

## Скачать или собрать

### Готовый `.exe` (Releases)
На странице [Latest Release](https://github.com/s0s11s04ka/QuickDnsSwitcher/releases/latest) выложен единый автономный файл:
- **`QuickDnsSwitcher.exe`** (~70 МБ) — portable-сборка для Windows 10/11 x64 (.NET 8 уже встроен, ничего устанавливать не нужно).

### Сборка из исходников
```powershell
dotnet build QuickDnsSwitcher.csproj -c Release
```

Сборка единого portable `.exe`:
```powershell
dotnet publish QuickDnsSwitcher.csproj -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true `
  -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:EnableCompressionInSingleFile=true `
  -p:DebugType=none `
  -p:DebugSymbols=false `
  -p:Deterministic=true `
  -o publish
```

Самопроверка сетевых резолверов и локального релея без изменения настроек системы:
```powershell
.\publish\QuickDnsSwitcher.exe --self-test
```

---

## Встроенные серверы

### Smart DNS

| Провайдер | IPv4 (Осн. / Рез.) | DoH URL | DoT Host |
|---|---|---|---|
| **Pereval.top DNS** | `153.80.200.170` | `https://free.pereval.top/dns-query` | `free.pereval.top` |
| **Malw.link DNS** | `179.254.166.171` / `164.5.224.81` | `https://dns.malw.link/dns-query` | `dns.malw.link` |
| **Comss.one DNS** | `45.8.146.108` / `45.8.146.110` | `https://dns.comss.one/dns-query` | `dns.comss.one` |
| **Comss.one (Резерв)** | `212.109.221.20` / `91.107.124.176` | `https://dns.comss.one/dns-query` | `dns.comss.one` |
| **MagicDNS** | `217.144.190.216` / `109.120.187.249` | `https://dns.magicdns.ru/dns-query` | `dns.magicdns.ru` |
| **GeoHide DNS** | `37.221.93.141` / `143.20.64.192` | `https://dns.geohide.ru/dns-query` | `dns.geohide.ru` |
| **Xbox DNS** | `111.88.96.57` / `111.88.96.56` | `https://xbox-dns.ru/dns-query` | `xbox-dns.ru` |
| **AstraCat DNS** | `135.106.217.200` / `77.239.113.0` | `https://dns.astracat.ru/dns-query` | `dns.astracat.ru` |

### Публичные DNS

| Провайдер | IPv4 (Осн. / Рез.) | DoH URL |
|---|---|---|
| **Cloudflare DNS** | `1.1.1.1` / `1.0.0.1` | `https://cloudflare-dns.com/dns-query` |
| **Google Public DNS** | `8.8.8.8` / `8.8.4.4` | `https://dns.google/dns-query` |
| **Quad9 (Security)** | `9.9.9.9` / `149.112.112.112` | `https://dns.quad9.net/dns-query` |
| **Quad9 (Без фильтров)** | `9.9.9.10` / `149.112.112.10` | `https://dns10.quad9.net/dns-query` |
| **OpenDNS (Cisco)** | `208.67.222.222` / `208.67.220.220` | `https://doh.opendns.com/dns-query` |
| **DNS.SB** | `185.222.222.222` / `45.11.45.11` | `https://doh.dns.sb/dns-query` |
| **Яндекс DNS (Базовый)** | `77.88.8.8` / `77.88.8.1` | `https://common.dot.dns.yandex.net/dns-query` |

### Приватность и AdBlock

| Провайдер | IPv4 (Осн. / Рез.) | DoH URL |
|---|---|---|
| **AdGuard DNS (AdBlock)** | `94.140.14.14` / `94.140.15.15` | `https://dns.adguard-dns.com/dns-query` |
| **AdGuard DNS (Без фильтров)** | `94.140.14.140` / `94.140.14.141` | `https://unfiltered.adguard-dns.com/dns-query` |
| **Cloudflare Malware Block** | `1.1.1.2` / `1.0.0.2` | `https://security.cloudflare-dns.com/dns-query` |
| **Mullvad DNS (AdBlock)** | `194.242.2.3` / `194.242.2.2` | `https://adblock.dns.mullvad.net/dns-query` |
| **Control D Free (Без фильтров)** | `76.76.2.0` / `76.76.10.0` | `https://freedns.controld.com/p0` |
| **Control D Free (AdBlock + Malware)** | `76.76.2.2` / `76.76.10.2` | `https://freedns.controld.com/p2` |
| **CleanBrowsing (Security)** | `185.228.168.9` / `185.228.169.9` | `https://doh.cleanbrowsing.org/doh/security-filter/` |

---

## Горячие клавиши
- `Ctrl+F` — фокус на строку поиска
- `Esc` — очистить строку поиска
- `F5` — обновить список сетевых адаптеров

## Примечания
- Изменение DNS сетевых адаптеров, DoH и правил NRPT требует прав администратора (приложение запросит UAC при применении либо может быть перезапущено кнопкой **«Админ»**).
- Для работы Split-DNS в браузерах (Chrome / Edge / Vivaldi / Brave / Firefox) отключите в настройках браузера встроенный **«Безопасный DNS (DoH)»**, чтобы запросы шли через системный резолвер Windows.
- На Windows 10 нативный системный DoH адаптера не поддерживается, поэтому опция `DoH (Windows 11)` автоматически отключается (локальный DoH-релей Split-DNS работает и на Windows 10, и на Windows 11).

## Лицензия
[MIT](LICENSE)
