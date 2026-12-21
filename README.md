# FatCatOPDS v. 0.1.0

![FatCatOPDS](assets/fatcat_logo_wide.png)

Лёгкий домашний OPDS и Web-сервер библиотеки книг для Windows (GUI + CLI) с новым двухпанельным WebGUI, аккаунтами пользователей, книжной полкой, закладками с клиентским E2EE-шифрованием прогресса, загрузкой книг, встроенным HTTPS (Let's Encrypt ACME v2), IP Firewall и SMTP.

**Автор:** `@Rid_Streenger`  
**Копирайт:** Copyright © 2026 Rid Streenger (`rid@streenger.net`)  
**Лицензия:** MIT

## Основные возможности (v. 0.1.0)
- **Новый двухпанельный WebGUI:** вкладки «Авторы», «Серии», «Жанры», «Поиск» (с флажком «Показать загруженные»), алфавитная таблица книг с сортировкой и бесконечным скроллом, карточка книги с обложкой справа.
- **Аккаунты пользователей (email + пароль):** имя отображается только для пользователя; на сервере хранится только PBKDF2-HMAC-SHA256 хэш пароля (100 000 итераций + случайная соль).
- **Полка и метки:** «Читаю», «Избранное», «На скачивание» + «Мои загрузки».
- **Читалка и закладки:** тонкая серая/белая полоса прогресса внизу, **красные точки закладок** (клик — переход, ПКМ — удаление). Прогресс и закладки шифруются в браузере паролем пользователя (`AES-256-GCM`).
- **Загрузка книг:** `.fb2` / `.fb2.zip` доступны сразу; прочие форматы складываются в `uploads/pending/` для обработки администратором.
- **Безопасность:** защита от брутфорса (**бан по IP после 100 неудачных попыток за час**), IP Firewall (`blacklist.txt`), нативный HTTPS (`SslStream` + `Certes` Let's Encrypt), SMTP-настройки для подтверждения email и сброса пароля.
- **OPDS 1.2 XML:** полная совместимость со старыми мобильными читалками по `/opds`.

## Сборка из этого релиза
В каталоге `build/` находятся готовые Release-файлы из ветки `feat/fatcatopds-webgui`:
- `TinyOPDS.exe` + `TinyOPDS.exe.config` (GUI-версия FatCatOPDS 0.1.0)
- `TinyOPDSCLI.exe` (CLI-версия)

## Благодарности и используемые проекты
- **[TinyOPDS](https://github.com/sensboston/tinyopds)** — SeNSSoFT (`sensboston`), базовый OPDS/HTTP сервер и движок каталога (MIT).
- **[Certes](https://github.com/fszlin/certes)** — fszlin и участники, HTTPS ACME v2 Let's Encrypt клиент (MIT).
- **[BouncyCastle.Crypto](https://github.com/bcgit/bc-csharp)** — Legion of the Bouncy Castle Inc., криптография TLS/ACME (MIT X11).
- **[Newtonsoft.Json](https://github.com/JamesNK/Newtonsoft.Json)** — James Newton-King, JSON-сериализация (MIT).
- **[Caddy](https://github.com/caddyserver/caddy)** — Matthew Holt и участники (опциональный внешний reverse proxy, Apache 2.0).
