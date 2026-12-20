# TelegramMusicStatus 🎵

[![en](https://img.shields.io/badge/lang-en-blue.svg)](https://github.com/wh0o7/TelegramMusicStatus/blob/main/README.md) [![ru](https://img.shields.io/badge/lang-ru-red.svg)](https://github.com/wh0o7/TelegramMusicStatus/blob/main/README.ru-ru.md)

## Overview 🎶

TelegramMusicStatus updates your **Telegram profile bio** with the track you are playing. It supports **Spotify**, **Last.fm**, and **Yandex Music**. When nothing is playing you can fall back to saved bios and use a slower **wait** polling interval.

**AIMP:** older releases integrated with the AIMP player via a WebSocket plugin ([CurrentlyPlayingInfoAIMPPlugin](https://github.com/wh0o7/CurrentlyPlayingInfoAIMPPlugin) / submodule). That path is **no longer supported** in this repository — use Spotify, Last.fm, or Yandex Music instead.

**Requirements:** [.NET 10 SDK](https://dotnet.microsoft.com/download). SDK version is pinned in [`global.json`](global.json).

## Installation 🚀

**Telegram through a proxy:** [WTelegramClient’s EXAMPLES](https://github.com/wiz0u/WTelegramClient/blob/master/EXAMPLES.md#use-a-proxy-or-mtproxy-to-connect-to-telegram) describe two approaches — this app supports both:

1. **`MTProxyUrl` (simplest)** — set it to a Telegram MTProto proxy URL (`https://t.me/proxy?server=...&port=...&secret=...`). WTelegramClient handles this natively (`Client.MTProxyUrl`).
2. **`Socks5`** — same as upstream: *“SOCKS/HTTPS proxies can be used through the `client.TcpHandler` delegate and a proxy library like [StarkSoftProxy](https://www.nuget.org/packages/StarkSoftProxy/) or [xNetStandard](https://www.nuget.org/packages/xNetStandard/).”* This project uses **`StarkSoftProxy`** (`Socks5ProxyClient`) and your `Socks5` block in `config.json`.

If both are set, **`MTProxyUrl` takes precedence** and `Socks5` is ignored. Omit both for a direct connection.

1. Create `config.json` next to the executable (see the configuration example below). Add `MTProxyUrl` and/or `Socks5` only if you need a proxy.

2. Run the app (`dotnet run` in `TelegramMusicStatus` or a published build). Only configured sources are used.

## Configuration Example 🎛️

JSON uses **PascalCase** property names (`System.Text.Json`). Optional objects can be omitted.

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
  "UserBio": ["Default bio line 1", "Default bio line 2"],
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
    "NotifyOnStateChange": true,
    "Language": "en"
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

- `SpotifyApp` 😎: Spotify API app credentials (also for **SpotifyBearerTokenGetter**). The main app still expects this block; use placeholders if you only use other sources.

- `SpotifyAccount` 🎵: Bearer token and/or OAuth `Response`. Use `"Response": null` for token-only mode.

- `TelegramAccount` 💬: `ApiId`, `ApiHash`, phone; `MfaPassword` is the Telegram cloud password if 2FA is enabled. Optional: `MTProxyUrl` (MTProto proxy URL) or `Socks5` — see **Installation** above.

- `Settings` ⚙️: `Interval` — poll interval in seconds (10–300; out-of-range falls back to ~30s). `WaitInterval` — seconds between checks in wait mode when idle (20–600). `IsDeployed` / `IsDefaultBioOnPause` control pause prompts and resetting bio from `UserBio`.

- `UserBio` / `PlayingIndicator`: optional default bios and prefix for the track line.

- `LastFmApi` / `YandexMusicAccount`: optional integrations.

- `Bot` 🤖: optional control bot — see **Control Bot** below. The owner is the **explicit `OwnerUserId`** (your Telegram user id).

- `PublishDelaySeconds` ⏱️: delay before a newly detected track is published (default `0` = immediately). The track must stay detected for the whole delay; a track change restarts the timer, a confirmed stop or `/pause` cancels it. Provider errors are **not** treated as a stop — but they do **re-confirm** the delay: after an outage (no source reported playing) the same track starts its window from scratch, so a stale track is never published just because time passed. An error from one source while another source keeps reporting the track does not reset the window.

  **Stop detection with several sources:** a stop is confirmed only when no healthy source failed. A source that keeps failing for at least 5 polls **and** the idle window (`RestoreBio.AfterIdleSeconds`, default 300 s) — expired token, revoked access — is treated as unhealthy and no longer blocks the stop the other sources confirm; it counts again as soon as it answers. Shorter outages and ad breaks stay "unknown". If every source fails, nothing is ever treated as a stop.

- `AllowNonAtomicConfigWrites` 🔓: **default `false`**. When the atomic config replace (temp file + rename) fails — typical for single-file Docker bind mounts — the original `config.json` is left untouched and the error explains the migration. Set `true` only to restore the legacy in-place overwrite (a concurrent writer may then lose its change). The app never guesses this from the environment; you choose it explicitly.

- `BioTemplates` 🎨: optional per-state bio templates (`Playing` / `Paused` / `Idle`) — see **Bio Templates** below. Omitted fields keep the legacy `{indicator} {artist} - {title}` format.

- `RestoreBio` ♻️: optional restoration of your original bio (off by default) — see **RestoreBio** below.

**Live vs restart-required settings.** `/reload` (or editing `config.json` and sending `/reload`) applies immediately: intervals, `IsDeployed`, `IsDefaultBioOnPause`, `PlayingIndicator`, `UserBio`, `Bot.OwnerUserId` / `NotifyOnStateChange` / `Language`, `BioTemplates`, `RestoreBio`, `PublishDelaySeconds`, `AllowNonAtomicConfigWrites`. Changes that need an **app restart**: any provider credentials/tokens (`SpotifyApp`, `SpotifyAccount`, `LastFmApi`, `YandexMusicAccount`, `TelegramAccount`) and `Bot.Token`. If validation finds critical errors, `/reload` keeps the previous settings and reports the problems.

## Control Bot (optional) 🤖

Control the app from Telegram with a **separate bot** (its own token, created via [@BotFather](https://t.me/BotFather)). The bot talks to Telegram over the Bot API and is fully independent of your user session, so it keeps answering even when the MTProto session has issues.

Add to `config.json`:

```json
"Bot": {
  "Token": "123456789:YOUR_BOT_TOKEN",
  "OwnerUserId": 123456789,
  "NotifyOnStateChange": true,
  "Language": "en"
}
```

- Without `Token` the bot stays disabled (zero overhead).
- **`OwnerUserId`** is your Telegram **user id** (get it from [@userinfobot](https://t.me/userinfobot) — digits only). Only this user, only in a **private chat**, can use management commands; notifications go to the same user.
- **There is no auto-binding anymore.** If `OwnerUserId` is missing or invalid, management commands are disabled with a warning in the log while the rest of the app keeps working (tracking, notifications queueing, etc.).
- Legacy `ChatId` (a private chat id from the old first-`/start` binding) still works as a fallback when `OwnerUserId` is absent; new setups should use `OwnerUserId`.
- `NotifyOnStateChange` — notify the owner when playback starts or pauses.
- `Language` — language of the bot's messages, buttons and command menu: `"en"` (default when absent) or `"ru"`. The owner can switch it at runtime with `/lang`; the choice is saved back to `config.json`. An unknown value gives a warning and falls back to English. Console logs stay in English.

| Command | Action |
| --- | --- |
| `/status` | current state, track, polling interval, publish delay, RestoreBio/templates, Telegram auth |
| `/current` | track card with buttons: 🔗 **Link** (Spotify / Last.fm / Yandex Music page), ℹ️ **Info** (title, artist, album, duration, source), 📝 **Lyrics** (the lyrics text itself), 🔎 **Lyrics search** (Genius search link), 🔄 **Refresh** |
| `/pause` | stop bio updates, drop pending delayed publications; with `RestoreBio.OnPause` restores the original bio |
| `/resume` | resume updates (a fresh generation — no stale publications from before the pause) |
| `/setbio <text>` | set the bio manually (auto-updates pause until `/resume`; never overwritten by auto-updates) |
| `/reload` | safe re-read of `config.json`: validate → apply live settings → report; on errors the old settings stay |
| `/interval <seconds>` | set the polling interval 10–300 (saved to config, then applied through the same validation as `/reload`) |
| `/lang [en\|ru]` | bot language: without an argument shows 🇬🇧/🇷🇺 buttons, with one switches at once. Saved to `Bot.Language` in `config.json` (same validated reload as `/interval`); if the file cannot be written, the language still applies until a restart or the next successful `/reload` |
| `/help` | command list |

The bot also notifies the owner about Telegram `FLOOD_WAIT`. At startup the command menu is registered for the owner's chat; editing an already sent command message does not run it again.

**`/current` details.** The card shows the playing track, otherwise the paused one, otherwise the last played one. Buttons act on the track **shown on the card** (not on whatever plays when you press them); 🔄 Refresh updates the card in place. The bot remembers the 32 most recent cards in memory — a button on an older card (or after a restart) answers "card expired, send /current again". Links come from the provider's own metadata; when a provider gives none, the bot says so. 📝 **Lyrics** sends the lyrics text from [LRCLIB](https://lrclib.net) — a free, open lyrics database that needs **no API key or token**. Only the track's title, artist, album and duration are sent to lrclib.net, and only when you press the button. The bot first asks for an exact match (title + artist + album + duration), then falls back to a strict search (same title and artist, duration within 3 s) — it would rather say "not found" than show another song's lyrics. Long lyrics are split into at most 3 messages; instrumentals are reported as such; found lyrics are cached per track (up to 32), so pressing again sends no new request, while "not found" is retried next time. When nothing is found or LRCLIB is unreachable, the reply includes the Genius search link. 🔎 **Lyrics search** always gives just that link. Buttons follow the same owner-only / private-chat rule as the commands.

> **Note:** the bot uses the Bot API over direct HTTPS. `MTProxyUrl`/`Socks5` apply to your user session only.

**Migration from the old owner binding:** configs with only `"ChatId": <id>` keep working (fallback). To switch, add `"OwnerUserId": <same id>` — it is your user id, which for private chats equals the chat id, so the value carries over. Remove `ChatId` whenever convenient; `/reload` picks the change up immediately.

## Bio Templates 🎨

`BioTemplates` customises the bio per playback state. Any omitted field falls back to the legacy format (`{indicator} {artist} - {title}`), so adding only `Playing` is fine. Substitution is single-pass: values are inserted literally and never re-interpreted (a track called `Song {artist}` stays intact). Unknown placeholders are left as-is and reported as a validation warning. Results are capped at 70 characters with a grapheme-safe `...` (never splits emoji or accents).

| Variable | Meaning | Example |
| --- | --- | --- |
| `{artist}` | track artist | `Daft Punk` |
| `{title}` | track title | `Get Lucky` |
| `{album}` | album (when the provider supplies it) | `Random Access Memories` |
| `{source}` | source label | `Spotify` |
| `{source_icon}` | icon per source | `🎧` Spotify, `📻` Last.fm, `🎵` Yandex |
| `{duration}` | track length `m:ss` / `h:mm:ss` | `4:05` |
| `{original_bio}` | your captured original bio (empty until captured) | `Just me` |
| `{indicator}` | `PlayingIndicator` value | `Now Playing:` |

Examples:

```json
"BioTemplates": {
  "Playing": "{source_icon} {artist} — {title} ({duration})",
  "Paused": "⏸ {artist} — {title}",
  "Idle": "💤 {original_bio}"
}
```

Order of precedence when nothing is playing: **`Paused`** (while inside the idle window) → **`RestoreBio`** (after the window, when enabled) → **`Idle`** (after the window) → default behaviour (`IsDefaultBioOnPause` / `UserBio`).

## RestoreBio ♻️

Optional, **off by default**. When enabled, the app captures your current bio once at startup (before the first automatic publication) and later restores it instead of leaving a track status behind:

- **After `AfterIdleSeconds`** of no playback (default 300 s), **on `/pause`** (`OnPause`, default true) and **on clean shutdown** (`OnShutdown`, default true — Ctrl+C and SIGTERM, i.e. `docker stop` / systemd, both shut down cleanly; a second Ctrl+C or signal still force-quits). Keep the stop timeout at the default 10 s or more: the restore and the default bio each get up to 5 s.
- **Strict guard:** the restore only happens while the live bio still equals the last value the app set. If you edited the bio yourself, the app leaves it alone (and stops trying until playback resumes).
- Bounded attempts (3 **real failed writes** per playing episode, retried on the next poll): a superseded attempt (a newer command won) or a rate-limited one (no request went out) does **not** consume the budget. `FLOOD_WAIT` never triggers per-tick requests (neither writes nor the guard read), and the shutdown restore has its own 5-second budget; if it has not finished by then, the default bio is not written over it.
- If Telegram is not logged in yet at startup (`FLOOD_WAIT`, no network), the original is captured after login instead of being skipped for the whole session (up to 3 failed reads are retried); the state file is loaded only once the account id is known. If the app has already written a status by the time it can read the bio, that bio is **not** taken as the original — restore then stays off for the session rather than restoring a stale status.
- State lives in a small **`bio-state.json`** next to the executable (`AccountId`, `OriginalBio`, `LastSet`, `LastPlayingAt` — no secrets, not committed, excluded from Docker images) and is bound to your Telegram account id: a state file from another account is ignored, never overwritten. Delete it to re-baseline.
- After a crash, the next start restores the original automatically when the guard passes.

## Docker & config files 🐳

The app writes `config.json` atomically (temp file + rename) under a cross-process lock, so concurrent writes never truncate it. For that to work with Docker, **bind-mount a directory**, not a single file:

```bash
docker run -v /path/to/config:/app/config ...   # config/config.json inside
```

Single-file bind mounts (`-v .../config.json:/app/config.json`) cannot be replaced atomically by the kernel on some setups. The app does **not** guess your environment: with the default `AllowNonAtomicConfigWrites: false` it leaves the original file untouched and reports the error with migration instructions; set the flag to `true` to opt into the legacy in-place overwrite (documented trade-off: a concurrent writer may lose its change).

Concurrent writers (threads and separate processes) are serialised by a persistent `<file>.lock` file: the lock lives in the open file handle, never in the file's existence, so a crash can never block a later run and the file is never deleted out from under another process (it is excluded from git/Docker images anyway). New state files are created with `0600` permissions on Linux. Runtime files (`config.json`, `bio-state.json`, `*.lock`, `*.tmp`) are excluded from the image and from git.

## Spotify Application Registration 🎶

To blend in with Spotify, create an app on the [Spotify Developer Dashboard](https://developer.spotify.com/dashboard/applications). Get your Client ID and Client Secret for `SpotifyApp` setup.

## Last.fm Application Registration 🎵

To integrate with Last.fm, you'll need to create an application on the [Last.fm Developer Account Registration](https://www.last.fm/api/account/create) page. Once registered, you'll receive your API key for `Last.fm` setup. This key will allow your application to access Last.fm's API for various music-related functionalities.

## Telegram Application Registration 💬

Create an app on [my.telegram.org](https://my.telegram.org/auth) and use `ApiId` and `ApiHash` in `TelegramAccount`.

## Usage 🎉

1. Fill in `config.json`.

2. Run **TelegramMusicStatus** (and **SpotifyBearerTokenGetter** when you need a new Spotify token).

3. Your Telegram bio updates from the first source that reports "now playing".

## Contributing 🤝

Open to suggestions! Feel free to raise issues or make pull requests on [GitHub](https://github.com/wh0o7/TelegramMusicStatus/issues).

## Questions or Feedback? 🤔

If you have any questions or want to provide feedback, you can reach out to me in the [wh0o7 heaven chat](https://t.me/+D-T_xElzA003Nzcy). Let's make the project even better together! 🎵🎉

## Used Libraries 📚

- [WTelegramClient](https://github.com/wiz0u/WTelegramClient) — Telegram MTProto client
- [Telegram.Bot](https://github.com/TelegramBots/Telegram.Bot) — Bot API client for the optional control bot
- [StarkSoftProxy](https://www.nuget.org/packages/StarkSoftProxy/) — SOCKS5 via `TcpHandler` when `Socks5` is set
- [SpotifyAPI-NET](https://github.com/JohnnyCrazy/SpotifyAPI-NET) — Spotify Web API
- [Yandex.Music.Api](https://github.com/K1llMan/Yandex.Music.Api) — Yandex Music API
- [Last.fm](https://github.com/avatar29A/Last.fm) — Last.fm client
- [Improved Console](https://github.com/litolax/Improved-Console) — console logging helpers

## License 📄

This project rocks the [MIT License](LICENSE).
