# QuickDnsSwitcher

[![Release](https://img.shields.io/github/v/release/s0s11s04ka/QuickDnsSwitcher?style=flat-square&color=111111&label=Release)](https://github.com/s0s11s04ka/QuickDnsSwitcher/releases/latest)
[![Build](https://img.shields.io/github/actions/workflow/status/s0s11s04ka/QuickDnsSwitcher/release.yml?style=flat-square&label=Build)](https://github.com/s0s11s04ka/QuickDnsSwitcher/actions/workflows/release.yml)
[![License](https://img.shields.io/github/license/s0s11s04ka/QuickDnsSwitcher?style=flat-square&label=License)](LICENSE)
![Platform](https://img.shields.io/badge/Windows-10%20%2F%2011%20x64-2b2b2b?style=flat-square)
![DotNet](https://img.shields.io/badge/.NET-8.0%20WPF-2b2b2b?style=flat-square)

Минималистичная утилита для Windows 10/11 (.NET 8 WPF) для быстрого переключения системного DNS и **Smart DNS** (для доступа к зарубежным ИИ-сервисам и обхода геоблокировок) в один клик или из системного трея.

## Основные возможности

- **Переключение в 1 клик** (или двойным кликом по строке) для выбранного сетевого адаптера с защитой от параллельных операций.
- **Нативный DoH в Windows 11** — автоматическая настройка `netsh dns` и пер-интерфейсных параметров `DohInterfaceSettings` с поддержкой строгого режима без отката на UDP/53 (`udpfallback=no`) и индикацией потенциальной утечки через IPv6 DNS.
- **Проверка задержки и ответа** — встроенный RFC 1035 UDP + HTTP/2 DoH клиент с сортировкой по пингу и предупреждением при ответе `0.0.0.0`.
- **Обновление IP Smart DNS** — резолв свежих публичных IP-адресов через DoH (`cloudflare-dns.com` / `dns.google`) и возможность сброса к заводским (ПКМ по кнопке `Обновить IP`).
- **Системный трей и Single-Instance** — быстрое переключение профилей, сброс на DHCP, очистка кэша DNS; нельзя открыть вторую копию приложения (повторный запуск активирует уже открытое окно, включая окно с правами администратора).
- **Безопасное автообновление с GitHub** — фоновая проверка релизов после запуска с ненавязчивой кнопкой «Обновить до v...», строгой fail-closed проверкой `SHA256SUMS.txt` и заменой `.exe` через изолированный staging-каталог в `%LOCALAPPDATA%` с автоматическим откатом при ошибке.
- **Удобный UX** — раздельные кликабельные плашки Primary/Secondary IPv4, контекстное меню строки (клонирование пресета, копирование, сайт провайдера), горячие клавиши (`Ctrl+F`, `Esc`, `F5`), свои профили и атомарный импорт/экспорт JSON.

---

## Скачать или собрать

### Готовый `.exe` (Releases)
На странице [Latest Release](https://github.com/s0s11s04ka/QuickDnsSwitcher/releases/latest) доступны два варианта:
- **`QuickDnsSwitcher.exe`** (~68 МБ) — автономная portable-сборка для Windows 10/11 x64 (не требует установки .NET).
- **`QuickDnsSwitcher-lite.exe`** (~1–2 МБ) — облегчённая сборка (требуется установленный .NET 8 Desktop Runtime x64).

### Сборка и тесты из исходников
```powershell
dotnet build QuickDnsSwitcher.sln -c Release
dotnet test QuickDnsSwitcher.sln -c Release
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
  -p:ContinuousIntegrationBuild=true `
  -o publish
```

Самопроверка сетевых резолверов без изменения настроек системы:
```powershell
.\publish\QuickDnsSwitcher.exe --self-test
```

---

## Встроенные серверы

### Smart DNS

| Провайдер | IPv4 (Осн. / Рез.) | DoH URL | DoT Host |
|---|---|---|---|
| **Malw.link DNS** | `179.254.166.171` / `164.5.224.81` | `https://dns.malw.link/dns-query` | `dns.malw.link` |
| **Comss.one DNS** | `45.8.146.108` / `45.8.146.110` | `https://dns.comss.one/dns-query` | `dns.comss.one` |
| **Comss.one (Резерв)** | `212.109.221.20` / `91.107.124.176` | `https://dns.comss.one/dns-query` | `dns.comss.one` |
| **MagicDNS** | `109.120.187.249` / `217.144.190.216` | `https://dns.magicdns.ru/dns-query` | `dns.magicdns.ru` |
| **GeoHide DNS** | `5.175.161.3` / `37.221.93.141` | `https://dns.geohide.ru/dns-query` | `dns.geohide.ru` |
| **Xbox DNS** | `111.88.96.54` / `111.88.96.56` | `https://xbox-dns.ru/dns-query` | `xbox-dns.ru` |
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
- Изменение DNS сетевых адаптеров и параметров DoH требует прав администратора (приложение запросит UAC при применении либо может быть перезапущено кнопкой **«Админ»**).
- На Windows 10 нативный системный DoH не поддерживается, поэтому опция `DoH (Windows 11)` автоматически отключается.
- При использовании сторонних Smart DNS провайдеров учитывайте, что DNS-запросы (и трафик проксируемых доменов) проходят через их инфраструктуру.

## Лицензия
[MIT](LICENSE)
