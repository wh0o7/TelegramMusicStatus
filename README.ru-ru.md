# TelegramMusicStatus 🎵

[![en](https://img.shields.io/badge/lang-en-blue.svg)](https://github.com/wh0o7/TelegramMusicStatus/blob/main/README.md) [![ru](https://img.shields.io/badge/lang-ru-red.svg)](https://github.com/wh0o7/TelegramMusicStatus/blob/main/README.ru-ru.md)

## Обзор 🎶

TelegramMusicStatus синхронизирует **описание профиля (bio)** в Telegram с тем, что вы сейчас слушаете. Поддерживаются **Spotify**, **Last.fm** и **Яндекс Музыка**. В паузе можно использовать запасные bio и реже опрашивать источники (режим ожидания).

**AIMP:** в старых версиях была интеграция с плеером AIMP через WebSocket-плагин ([CurrentlyPlayingInfoAIMPPlugin](https://github.com/wh0o7/CurrentlyPlayingInfoAIMPPlugin), сабмодуль в репозитории). Сейчас этот путь **снят с поддержки** — используйте Spotify, Last.fm или Яндекс Музыку.

**Требования:** [.NET 10 SDK](https://dotnet.microsoft.com/download). Версия SDK зафиксирована в [`global.json`](global.json).

## Установка 🚀

**Прокси для Telegram:** в [EXAMPLES WTelegramClient](https://github.com/wiz0u/WTelegramClient/blob/master/EXAMPLES.md#use-a-proxy-or-mtproxy-to-connect-to-telegram) описаны два варианта — здесь поддержаны оба:

1. **`MTProxyUrl` (проще всего)** — URL MTProto-прокси (`https://t.me/proxy?server=...&port=...&secret=...`). Библиотека сама подключается через `Client.MTProxyUrl`.
2. **`Socks5`** — как в документации WTelegramClient: *«SOCKS/HTTPS proxies can be used through the `client.TcpHandler` delegate and a proxy library like [StarkSoftProxy](https://www.nuget.org/packages/StarkSoftProxy/) or [xNetStandard](https://www.nuget.org/packages/xNetStandard/).»* В проекте подключён **`StarkSoftProxy`** (`Socks5ProxyClient`), настройки — блок `Socks5` в `config.json`.

Если заданы **оба** поля, используется **`MTProxyUrl`**, а `Socks5` игнорируется. Без прокси не указывайте ни одно из них.

1. Создайте `config.json` рядом с исполняемым файлом (пример — в разделе ниже). `MTProxyUrl` и/или `Socks5` — только при необходимости.

2. Запустите приложение (`dotnet run` в каталоге `TelegramMusicStatus` или собранный билд). Подключаются только настроенные источники.

## Пример настройки 🎛️

Имена полей — **PascalCase** (`System.Text.Json`). Необязательные объекты можно опустить.

```json
{
  "SpotifyApp": {
    "ClientId": "your_client_id",
    "ClientSecret": "your_client_secret"
  },
  "SpotifyAccount": {
    "BearerToken": "your_spotify_bearer_token",
    "Response": null
  },
  "TelegramAccount": {
    "ApiId": "your_api_id",
    "ApiHash": "your_api_hash",
    "PhoneNumber": "your_phone_number",
    "MfaPassword": "your_cloud_password_if_2fa",
    "MTProxyUrl": null,
    "Socks5": {
      "Host": "127.0.0.1",
      "Port": 1080,
      "User": null,
      "Password": null
    }
  },
  "Settings": {
    "IsDeployed": true,
    "IsDefaultBioOnPause": false,
    "Interval": 45,
    "WaitInterval": 90
  },
  "UserBio": ["Запасной текст 1", "Запасной текст 2"],
  "PlayingIndicator": "🎵 ",
  "LastFmApi": {
    "ApiKey": "LASTFM_API_KEY",
    "Username": "LASTFM_USERNAME"
  },
  "YandexMusicAccount": {
    "Token": "YANDEX_TOKEN"
  },
  "Bot": {
    "Token": "123456789:YOUR_BOT_TOKEN",
    "OwnerUserId": 123456789,
    "NotifyOnStateChange": true
  },
  "PublishDelaySeconds": 0,
  "AllowNonAtomicConfigWrites": false,
  "BioTemplates": {
    "Playing": "{source_icon} {artist} — {title} ({duration})",
    "Paused": "⏸ {artist} — {title}",
    "Idle": "💤 {original_bio}"
  },
  "RestoreBio": {
    "Enabled": false,
    "AfterIdleSeconds": 300,
    "OnPause": true,
    "OnShutdown": true
  }
}
```

- `SpotifyApp` 😎: учётные данные приложения Spotify (для **SpotifyBearerTokenGetter**). Основное приложение всё равно ожидает этот блок в `config.json`; при отказе от Spotify можно указать заглушки.

- `SpotifyAccount` 🎵: bearer-токен и при необходимости OAuth `Response`; для режима только токена — `"Response": null`.

- `TelegramAccount` 💬: `ApiId`, `ApiHash`, телефон; `MfaPassword` — облачный пароль при 2FA. Необязательно: `MTProxyUrl` (ссылка MTProto-прокси) или `Socks5` — см. раздел **Установка** выше.

- `Settings` ⚙️: `Interval` — интервал опроса в секундах (10–300). `WaitInterval` — интервал в режиме ожидания, когда ничего не играет (20–600). `IsDeployed` / `IsDefaultBioOnPause` — запрос при паузе и сброс bio из `UserBio`.

- `UserBio` / `PlayingIndicator`: необязательные запасные bio и префикс строки трека.

- `LastFmApi` / `YandexMusicAccount`: по желанию.

- `Bot` 🤖: необязательный бот управления — см. раздел **Бот управления** ниже. Владелец задаётся **явно через `OwnerUserId`** (ваш Telegram user id).

- `PublishDelaySeconds` ⏱️: задержка перед публикацией только что обнаруженного трека (по умолчанию `0` — сразу). Трек должен оставаться обнаруженным всю задержку; смена трека перезапускает таймер, подтверждённая остановка или `/pause` отменяют её. Ошибка провайдера **не** считается остановкой — но она **переподтверждает** задержку: после сбоя тот же трек начинает окно заново, поэтому устаревший трек не публикуется лишь потому, что прошло время.

- `AllowNonAtomicConfigWrites` 🔓: **по умолчанию `false`**. Если атомарная замена конфига (временный файл + переименование) не удалась — типичный случай одиночного file-bind-mount в Docker — исходный `config.json` остаётся нетронутым, а ошибка объясняет миграцию. Поставьте `true`, только чтобы вернуть прежнюю запись на месте (тогда параллельный писатель может потерять своё изменение). Приложение не угадывает это по окружению — вы выбираете явно.

- `BioTemplates` 🎨: необязательные шаблоны bio по состояниям (`Playing` / `Paused` / `Idle`) — см. раздел **Шаблоны bio** ниже. Пропущенные поля сохраняют старый формат `{indicator} {artist} - {title}`.

- `RestoreBio` ♻️: необязательное восстановление исходного bio (по умолчанию выключено) — см. раздел **RestoreBio** ниже.

**Живые настройки и настройки с перезапуском.** `/reload` (или правка `config.json` с последующим `/reload`) применяет сразу: интервалы, `IsDeployed`, `IsDefaultBioOnPause`, `PlayingIndicator`, `UserBio`, `Bot.OwnerUserId` / `NotifyOnStateChange`, `BioTemplates`, `RestoreBio`, `PublishDelaySeconds`, `AllowNonAtomicConfigWrites`. **Перезапуск приложения** требуется для: учётных данных и токенов провайдеров (`SpotifyApp`, `SpotifyAccount`, `LastFmApi`, `YandexMusicAccount`, `TelegramAccount`) и `Bot.Token`. Если валидация нашла критические ошибки, `/reload` сохраняет прежние настройки и перечисляет проблемы.

## Бот управления (необязательно) 🤖

Управляйте приложением из Telegram через **отдельного бота** (свой токен, создаётся в [@BotFather](https://t.me/BotFather)). Бот работает по Bot API и полностью не зависит от вашей пользовательской сессии — отвечает даже когда MTProto-сессия недоступна.

Добавьте в `config.json`:

```json
"Bot": {
  "Token": "123456789:YOUR_BOT_TOKEN",
  "OwnerUserId": 123456789,
  "NotifyOnStateChange": true
}
```

- Без `Token` бот выключен (нулевые накладные расходы).
- **`OwnerUserId`** — ваш Telegram **user id** (узнать в [@userinfobot](https://t.me/userinfobot), только цифры). Команды управления доступны только этому пользователю и только в **личке**; уведомления уходят тому же пользователю.
- **Автобиндинга больше нет.** Если `OwnerUserId` не задан или некорректен, команды управления отключаются с предупреждением в логе, а остальная часть приложения продолжает работать (отслеживание, постановка уведомлений в очередь и т.д.).
- Старый `ChatId` (id личного чата из прежнего привязывания по первому `/start`) по-прежнему работает как запасной вариант, если `OwnerUserId` отсутствует; в новых конфигах используйте `OwnerUserId`.
- `NotifyOnStateChange` — уведомления о начале/паузе воспроизведения.

| Команда | Действие |
| --- | --- |
| `/status` | текущее состояние, трек, интервал опроса, задержка публикации, RestoreBio/шаблоны, авторизация Telegram |
| `/pause` | остановить обновления, отбросить отложенные публикации; при `RestoreBio.OnPause` восстановить исходный bio |
| `/resume` | возобновить обновления (новое поколение — устаревших публикаций до паузы не будет) |
| `/setbio <текст>` | вручную выставить bio (авто-обновления встают до `/resume`; авто-обновления его не перезаписывают) |
| `/reload` | безопасное перечитывание `config.json`: валидация → применение живых настроек → отчёт; при ошибках остаются прежние настройки |
| `/interval <сек>` | интервал опроса 10–300 (сохраняется в конфиг) |
| `/help` | список команд |

Бот также сообщает владельцу о `FLOOD_WAIT` в Telegram.

> **Примечание:** бот использует Bot API по прямому HTTPS. `MTProxyUrl`/`Socks5` действуют только на пользовательскую сессию.

**Миграция со старого способа привязки:** конфиги только с `"ChatId": <id>` продолжают работать (запасной вариант). Чтобы перейти, добавьте `"OwnerUserId": <тот же id>` — это user id, который в личке совпадает с chat id, поэтому значение переносится как есть. `ChatId` можно удалить позже; `/reload` подхватит изменение сразу.

## Шаблоны bio 🎨

`BioTemplates` настраивает bio для каждого состояния воспроизведения. Любое пропущенное поле использует старый формат (`{indicator} {artist} - {title}`), поэтому достаточно указать только `Playing`. Подстановка одноэтапная: значения вставляются буквально и не интерпретируются повторно (трек `Song {artist}` останется как есть). Неизвестные плейсхолдеры остаются без изменений и попадают в предупреждение валидации. Результат ограничивается 70 символами с grapheme-безопасным `...` (эмодзи и акценты не режутся).

| Переменная | Значение | Пример |
| --- | --- | --- |
| `{artist}` | исполнитель | `Daft Punk` |
| `{title}` | название трека | `Get Lucky` |
| `{album}` | альбом (если провайдер его отдаёт) | `Random Access Memories` |
| `{source}` | метка источника | `Spotify` |
| `{source_icon}` | иконка источника | `🎧` Spotify, `📻` Last.fm, `🎵` Яндекс |
| `{duration}` | длительность `м:сс` / `ч:мм:сс` | `4:05` |
| `{original_bio}` | сохранённый исходный bio (пусто, пока не сохранён) | `Just me` |
| `{indicator}` | значение `PlayingIndicator` | `Now Playing:` |

Примеры:

```json
"BioTemplates": {
  "Playing": "{source_icon} {artist} — {title} ({duration})",
  "Paused": "⏸ {artist} — {title}",
  "Idle": "💤 {original_bio}"
}
```

Порядок приложения, когда ничего не играет: **`Paused`** (в пределах окна простоя) → **`RestoreBio`** (после окна, если включён) → **`Idle`** (после окна) → поведение по умолчанию (`IsDefaultBioOnPause` / `UserBio`).

## RestoreBio ♻️

Необязательная функция, **по умолчанию выключена**. При включении приложение один раз сохраняет текущий bio при старте (до первой автоматической публикации), а затем восстанавливает его вместо остатка от трека:

- **После `AfterIdleSeconds`** без воспроизведения (по умолчанию 300 с), **по `/pause`** (`OnPause`, по умолчанию true) и **при штатном завершении** (`OnShutdown`, по умолчанию true — второй Ctrl+C по-прежнему принудительно завершает).
- **Строгая защита:** восстановление происходит только если живой bio всё ещё равен последнему значению, установленному приложением. Если вы поправили bio сами — приложение его не трогает (и прекращает попытки до возобновления воспроизведения).
- Ограниченные попытки (3 **реально неудавшиеся записи** на эпизод воспроизведения, повтор на следующем опросе): попытка, отменённая более новой командой (superseded), или не приведшая к запросу (rate limit) **не** тратит бюджет. `FLOOD_WAIT` не порождает запросов на каждом тике, а у восстановления при завершении собственный бюджет 5 секунд.
- Состояние хранится в небольшом файле **`bio-state.json`** рядом с исполняемым файлом (`AccountId`, `OriginalBio`, `LastSet`, `LastPlayingAt` — без секретов, не попадает в git и в Docker-образ) и привязано к id вашего Telegram-аккаунта: файл другого аккаунта игнорируется и не перезаписывается. Удалите файл, чтобы начать заново.
- После аварийного завершения при следующем запуске исходный bio восстанавливается автоматически, если защита проходит.

## Docker и файлы конфигурации 🐳

Приложение пишет `config.json` атомарно (временный файл + переименование) под межпроцессной блокировкой, поэтому параллельные записи никогда не обрывают файл. Для этого в Docker **монтируйте каталог**, а не одиночный файл:

```bash
docker run -v /path/to/config:/app/config ...   # внутри — config/config.json
```

Одиночные file-bind-mount (`-v .../config.json:/app/config.json`) на некоторых связках не позволяют атомарно заменить файл через ядро. Приложение **не** угадывает окружение: при стандартном `AllowNonAtomicConfigWrites: false` исходный файл остаётся нетронутым, а ошибка содержит инструкцию по миграции; поставьте флаг в `true`, чтобы вернуть прежнюю запись на место (задокументированный компромисс: параллельный писатель может потерять изменение).

Конкурентные писатели (потоки и отдельные процессы) сериализуются постоянным файлом `<file>.lock`: блокировка живёт в открытом дескрипторе, а не в существовании файла, поэтому после аварийного завершения следующий запуск никогда не блокируется, а файл никогда не удаляется под другим процессом (он всё равно исключён из git и Docker-образа). Новые файлы состояния создаются с правами `0600` в Linux. Файлы рантайма (`config.json`, `bio-state.json`, `*.lock`, `*.tmp`) исключены из образа и из git.

## Регистрация Spotify Application 🎶

Чтобы использовать интеграцию с Spotify, создайте приложение на [Spotify Developer Dashboard](https://developer.spotify.com/dashboard/applications). Получите Client ID и Client Secret для настройки `SpotifyApp`.

## Регистрация Last.fm 🎵

Создайте API-ключ на [last.fm/api/account/create](https://www.last.fm/api/account/create) и укажите `ApiKey` и `Username` в `LastFmApi`.

## Регистрация Telegram Application 💬

Создайте приложение на [my.telegram.org](https://my.telegram.org/auth) и используйте `ApiId` и `ApiHash` в `TelegramAccount`.

## Использование 🎉

1. Заполните `config.json`.

2. Запустите **TelegramMusicStatus** (при необходимости — **SpotifyBearerTokenGetter** для обновления токена Spotify).

3. Bio в Telegram обновится по первому источнику с актуальным «сейчас играет».

## Участие 🤝

Issues и pull request'ы приветствуются: [GitHub](https://github.com/wh0o7/TelegramMusicStatus/issues).

## Вопросы или обратная связь? 🤔

Если у вас есть вопросы или вы хотите поделиться отзывами, свяжитесь со мной в чате [wh0o7 heaven](https://t.me/+D-T_xElzA003Nzcy). Давайте сделаем проект еще лучше вместе! 🎵🎉

## Используемые библиотеки 📚

- [WTelegramClient](https://github.com/wiz0u/WTelegramClient) — клиент Telegram MTProto
- [Telegram.Bot](https://github.com/TelegramBots/Telegram.Bot) — клиент Bot API для необязательного бота управления
- [StarkSoftProxy](https://www.nuget.org/packages/StarkSoftProxy/) — SOCKS5 через `TcpHandler`, если задан `Socks5`
- [SpotifyAPI-NET](https://github.com/JohnnyCrazy/SpotifyAPI-NET) — Spotify Web API
- [Yandex.Music.Api](https://github.com/K1llMan/Yandex.Music.Api) — API Яндекс Музыки
- [Last.fm](https://github.com/avatar29A/Last.fm) — клиент Last.fm
- [Improved Console](https://github.com/litolax/Improved-Console) — вывод в консоль

## Лицензия 📄

Проект работает под лицензией [MIT License](LICENSE).
