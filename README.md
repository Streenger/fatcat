# FatCatOPDS v. 1.1.0.1

Легковесный **OPDS- и веб-сервер** для домашней электронной библиотеки (FB2 / EPUB) под Windows (.NET Framework 4.8).
Разработан как развитие проекта [TinyOPDS](https://github.com/sensboston/tinyopds) (SeNSSoFT / sensboston, MIT).

Автор: **Rid Streenger** (`@Rid_Streenger`, `rid@streenger.net`) · Лицензия: [MIT](LICENSE) · [История версий](CHANGELOG.md)

---

## Основные особенности

- **Двухпанельный WebGUI** (светлая и тёмная тема): навигация по авторам, сериям, жанрам и полнотекстовому поиску (SQLite FTS5), быстрый просмотр карточек и обложек.
- **Встроенная читалка FB2**: прогресс-бар чтения, красные маркеры закладок, автосохранение позиции.
- **Личные аккаунты (email + пароль)**:
  - книжная полка с независимыми метками **«Читаю»**, **«Избранное»**, **«На скачивание»**;
  - загрузка книг пользователями (FB2 доступен сразу, остальные форматы идут в очередь обработки администратора);
  - **E2EE-шифрование прогресса и закладок** в браузере паролем пользователя (`PBKDF2-HMAC-SHA256` + `AES-256-GCM`) — на сервере хранится только хэш пароля.
- **Безопасность**:
  - защита от подбора пароля (бан IP после **100** неудачных попыток за 1 час);
  - **IP Firewall** по чёрному списку (`blacklist.txt`, IPv4/IPv6/CIDR, автоперезагрузка без рестарта), **автобан** деструктивных запросов (`wp-*`, `.php`, `.env`, `.git`, `xmlrpc`, `../` и др.) и агрессивных ботов (`PetalBot`, `Meta-ExternalAgent`, `GPTBot`, `ClaudeBot`, сканеры), плюс опциональная фоновая проверка новых IP через **htmlweb.ru** (DPAPI API key, TTL-кэш `24 ч`);
  - **SMTP** для подтверждения email и восстановления пароля;
  - опциональный встроенный **HTTPS/ACME** (Let's Encrypt через Certes), либо внешний **Caddy** / ручной `.pfx`.
- **Разделённые базы данных**:
  - `books.sqlite` — каталог книг, авторов, серий, жанров (WAL + FTS5);
  - `users.sqlite` — пользователи, сессии, полки, закладки, загрузки (переиндексация каталога не задевает данные пользователей).
- **Высокая производительность на больших архивах**:
  - протестировано на коллекции **774 419** архивов FB2 (`681 940` активных книг, `219 598` авторов, `66 596` серий);
  - медиана записи батча из `1 000` книг: **`3,0 с`** (~`21 000–22 400 кн/мин` при парсинге, **`0` ошибок вставки**);
  - защита от мусорных заголовков (`Unknown`, `upload`, `Заголовок книги`) с разбором первых 100 строк `<body>`;
  - расширенный справочник жанров (**467** поджанров / **441** уникальный тег) с автолинковкой дублей и разбиением склеенных тегов.

## Скриншоты

### Веб-интерфейс (WebGUI)
![WebGUI — библиотека](docs/screenshots/06-webgui.jpg)
![WebGUI — справка и благодарности](docs/screenshots/07-webgui-about.jpg)

### Интерфейс сервера (WinGUI)
| Сканер | Сервер |
| :---: | :---: |
| ![Сканер](docs/screenshots/01-scanner.png) | ![Сервер](docs/screenshots/02-server.png) |

| Авторизация | Безопасность |
| :---: | :---: |
| ![Авторизация](docs/screenshots/03-auth.png) | ![Безопасность](docs/screenshots/04-security.png) |

![О программе](docs/screenshots/05-about.png)

## Состав архива (портативный режим)

- `FCopds.exe` + `FCopds.exe.config` — GUI-сервер FatCatOPDS `1.1.0.1`
- `FCopdsCLI.exe` — консольная версия
- `README.txt` — памятка (также создаётся автоматически при первом запуске `FCopds.exe`)
- `README.md`, `CHANGELOG.md`, `LICENSE`

При первом запуске рядом создаются: `FCopds.cfg` (с автомиграцией из `TinyOPDS.config`), `FCopds.log`, `books.sqlite`, `users.sqlite`, `README.txt`.

## Быстрый старт

1. Распакуйте архив в удобную папку и запустите `FCopds.exe`.
2. На вкладке **«Сканер»** укажите папку с библиотекой (`.fb2`, `.epub`, `.zip`) и нажмите **«Начать сканирование»**.
3. На вкладке **«Сервер»** проверьте порт — WebGUI откроется на `http://127.0.0.1:<порт>/`, OPDS — на `http://127.0.0.1:<порт>/opds`.
4. Для публикации по HTTPS через внешний обратный прокси **Caddy** пробросьте `TCP 80` и `TCP 443` на ПК с Caddy и снимите галочку **«Включить»** в блоке `HTTPS / SSL` на вкладке **«Безопасность»**.

## Благодарности

- **TinyOPDS** — SeNSSoFT (`sensboston`): https://github.com/sensboston/tinyopds (MIT)
- **Certes** — fszlin & contributors: https://github.com/fszlin/certes (MIT)
- **BouncyCastle.Crypto** — Legion of the Bouncy Castle: https://github.com/bcgit/bc-csharp (MIT X11)
- **Newtonsoft.Json** — James Newton-King: https://github.com/JamesNK/Newtonsoft.Json (MIT)
- **SharpCompress** — Adam Hathcock & contributors: https://github.com/adamhathcock/sharpcompress (MIT)
- **Caddy** (опциональный внешний прокси) — https://github.com/caddyserver/caddy (Apache 2.0)
