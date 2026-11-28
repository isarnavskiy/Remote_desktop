<div align="center">

<img src="docs/assets/logo.svg" width="120" alt="RemoteDesk"/>

# RemoteDesk

**Свой удалённый рабочий стол: Windows 11 у вас в кармане.**
Хост для ПК и Android-приложение для Samsung Galaxy S26 (и любого Android 8+).

<p>
  <a href="https://github.com/isarnavskiy/Remote_desktop/releases/latest/download/RemoteDesk.apk">
    <img src="https://img.shields.io/badge/Скачать_APK-Android-3DDC84?style=for-the-badge&logo=android&logoColor=white" alt="Скачать APK" height="44"/>
  </a>
  &nbsp;
  <a href="https://github.com/isarnavskiy/Remote_desktop/releases/latest/download/RemoteDeskHost-win-x64.zip">
    <img src="https://img.shields.io/badge/Скачать_хост-Windows_11-0078D4?style=for-the-badge&logo=windows11&logoColor=white" alt="Скачать хост для Windows" height="44"/>
  </a>
</p>

<p>
  <a href="https://github.com/isarnavskiy/Remote_desktop/actions/workflows/build.yml"><img src="https://github.com/isarnavskiy/Remote_desktop/actions/workflows/build.yml/badge.svg" alt="Build"/></a>
  <img src="https://img.shields.io/badge/шифрование-TLS_1.3-success" alt="TLS"/>
  <img src="https://img.shields.io/badge/видео-H.264_аппаратно-informational" alt="H.264"/>
  <img src="https://img.shields.io/badge/Android-8.0%2B-3DDC84" alt="Android 8+"/>
</p>

[Установка за 5 минут](docs/SETUP.md) · [Как это устроено](docs/ARCHITECTURE.md) · [Протокол](docs/PROTOCOL.md) · [Все версии](https://github.com/isarnavskiy/Remote_desktop/releases)

</div>

---

## ✨ Возможности

| | |
|---|---|
| ⚡ **Низкая задержка** | Захват через Desktop Duplication API, кодирование видеокартой (NVIDIA NVENC, AMD AMF, Intel QuickSync), аппаратное декодирование на телефоне. Кадр уходит сразу после кодирования, без буферизации. |
| 🔒 **Безопасность** | TLS 1.3 и сертификат ПК, закреплённый по отпечатку. Пароль никогда не передаётся (challenge-response + PBKDF2), после неудачных попыток вход блокируется. Каждое подключение видно в уведомлениях Windows. |
| 📷 **Подключение по QR-коду** | Никаких паролей, IP-адресов и сверки отпечатков: QR-код на экране ПК содержит всё, включая ключ именно этого телефона. Отвязать телефон можно из трея. |
| 🌍 **Дома и вне дома** | Дома подключение идёт по Wi-Fi, по 4G/5G через интернет. ПК сам открывает порт на роутере (UPnP) и сообщает телефону внешний адрес. Никаких VPN и сторонних приложений. Из интернета пускаются только телефоны, привязанные по QR-коду. |
| 👆 **Удобное управление** | Режимы «тачпад» и «прямое касание», жесты: клик, правый клик, прокрутка двумя пальцами, перетаскивание, масштаб щипком. |
| ⌨️ **Полноценная клавиатура** | Русский и английский ввод, панель с Ctrl / Alt / Win / Esc / F1–F12 и стрелками, залипающие модификаторы, Bluetooth-клавиатура и мышь, DeX. |
| 📋 **Общий буфер обмена** | Текст копируется в обе стороны автоматически. |
| 🖥️ **Несколько мониторов** | Переключение между экранами прямо из приложения. |
| ⏰ **Wake-on-LAN** | Включение ПК из той же сети одной кнопкой. |
| 🛡️ **Окна администратора и UAC** | Хост работает с повышенными правами, поэтому окна администратора и (по желанию) запросы UAC управляются с телефона. |

## 🚀 Быстрый старт — 3 шага, без паролей и адресов

1. **ПК:** скачайте [хост для Windows](https://github.com/isarnavskiy/Remote_desktop/releases/latest/download/RemoteDeskHost-win-x64.zip), распакуйте и запустите `RemoteDeskHost.exe`. Откроется окно с **QR-кодом**. Там же видно, открыт ли доступ по мобильной сети, и одной кнопкой включается автозапуск.
2. **Телефон:** установите [APK](https://github.com/isarnavskiy/Remote_desktop/releases/latest/download/RemoteDesk.apk) и нажмите **«Сканировать QR-код»**.
3. Готово: ПК на экране. **Дома** приложение подключается по Wi-Fi, **вне дома** через интернет, само выбирая путь.

> Для доступа по мобильной сети нужен роутер с включённым UPnP (обычно включён по умолчанию) и «белый» IP от провайдера. Если провайдер выдаёт «серый» IP (CGNAT), окно на ПК так и скажет; для этого случая готовится свой сервер-ретранслятор.

Подробности и решение проблем: **[docs/SETUP.md](docs/SETUP.md)**.

## 👆 Жесты

| Жест | Тачпад (по умолчанию) | Прямое касание |
|---|---|---|
| Касание | Левый клик | Клик в точке касания |
| Двойное касание | Двойной клик | Двойной клик |
| Ведение пальцем | Двигает курсор | Перетаскивание |
| Касание + ведение | Перетаскивание | — |
| Долгое нажатие | Правый клик | Правый клик в точке |
| Касание двумя пальцами | Правый клик | Правый клик |
| Два пальца вверх/вниз/вбок | Прокрутка | Прокрутка |
| Щипок | Масштаб картинки | Масштаб картинки |
| Касание тремя пальцами | Клавиатура | Клавиатура |
| Плавающая кнопка **☰** | Меню: клавиатура, режим, монитор, качество, масштаб, буфер, сочетания клавиш, статистика вкл/выкл, отключение. Кнопку можно перетащить к любому краю | |

## 🧱 Как устроено

```
 Samsung S26 (Kotlin)                                Windows 11 (C# / .NET 8)
┌──────────────────────┐   TLS 1.3 · TCP 47800    ┌──────────────────────────────┐
│ MediaCodec (H.264) ◄─┼──── видео (Annex-B) ─────┼─ ffmpeg: ddagrab → NVENC/AMF │
│ TextureView + зум    │                          │          /QSV/x264 → FLV     │
│ Жесты, клавиатура  ──┼──── мышь, клавиши ──────►┼─ SendInput                   │
│ Буфер обмена       ◄─┼──── текст ──────────────►┼─ Буфер обмена Windows        │
│ Keystore (пароли)    │                          │ Трей, автозапуск, брандмауэр │
└──────────────────────┘                          └──────────────────────────────┘
           └──── по Wi-Fi или через интернет (UPnP на роутере) ────┘
```

Подробности и обоснование решений: [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md).

## 🛠 Сборка из исходников

APK и хост собираются автоматически в [GitHub Actions](https://github.com/isarnavskiy/Remote_desktop/actions) при каждом пуше в `main`, и релиз `v<VERSION>` с кнопками выше обновляется сам.

```bash
# Android (JDK 17 + Android SDK)
cd android && ./gradlew assembleRelease

# Windows-хост (.NET 8 SDK)
dotnet publish host/RemoteDesk.Host -c Release -o out
# и положите ffmpeg.exe рядом с RemoteDeskHost.exe
```

Новая версия: поменяйте число в файле [`VERSION`](VERSION) и запушьте.

## ⚠️ Ограничения текущей версии

- Экран блокировки Windows и Ctrl+Alt+Del удалённо недоступны (это защищённый рабочий стол, нужна системная служба, она есть в [планах](docs/ARCHITECTURE.md#дорожная-карта)). Пока не блокируйте ПК вручную и отключите запрос пароля после сна, если планируете подключаться.
- Звук пока не передаётся.
- Аппаратные кодеры работают в родном разрешении монитора. Ограничение ширины действует только для программного x264.

---

<div align="center">
<sub>Личный проект. Хост использует <a href="https://ffmpeg.org">FFmpeg</a> (сборка <a href="https://github.com/BtbN/FFmpeg-Builds">BtbN</a>, GPL).</sub>
</div>
