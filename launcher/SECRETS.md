# Секреты и подпись лаунчера

В публичном исходном коде **не должно быть** рабочих токенов и секретов. Они
подставляются при сборке.

## Локальная сборка

Создай файл `%APPDATA%\FTBLauncher\build-secrets.json`
(вне папки репозитория):

```json
{
  "CommunityToken": "github_pat_...",
  "DevTokenSecret": "твой-secret"
}
```

Либо задай переменные окружения:

```powershell
$env:FTB_COMMUNITY_TOKEN = "github_pat_..."
$env:FTB_DEV_TOKEN_SECRET = "..."
```

Сборка:

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1 -Publish -RequireSecrets
```

Без секретов лаунчер тоже соберётся, но community и dev-консоль будут
недоступны. Для релиза всегда используй `-RequireSecrets`.

## GitHub Actions

В настройках публичного репозитория добавь secrets:

- `FTB_COMMUNITY_TOKEN` — fine-grained PAT с `Contents: read/write` только на
  `QuartetQ/QGCommunity`;
- `FTB_DEV_TOKEN_SECRET` — тот же секрет, что в игре (`FTBDevTokenSecret`);
- `SIGNPATH_API_TOKEN` — токен SignPath;
- `SIGNPATH_ORGANIZATION_ID` — ID организации SignPath.

Workflow: `.github/workflows/sign-launcher.yml`.

## Ротация

### Community token

1. Отозвать старый fine-grained PAT в GitHub → Settings → Developer settings.
2. Создать новый PAT с доступом `Contents: read/write` только к
   `QuartetQ/QGCommunity`.
3. Записать новый токен в `launcher.secrets.json` и в GitHub Actions secret
   `FTB_COMMUNITY_TOKEN`.
4. Пересобрать и выпустить лаунчер.

Старые версии лаунчера после отзыва токена потеряют доступ к community, пока
не обновятся. До отзыва старый токен продолжает работать, поэтому ротацию
лучше делать вместе с релизом.

### Dev token

Секрет подписи dev-сессии общий для лаунчера и игры. Если его менять:

1. Обновить `DevTokenSecret` в лаунчере (локально и в CI).
2. Обновить тот же секрет в `FTBDevSession.cpp` игры.
3. Пересобрать и выпустить и лаунчер, и игру.

Иначе dev-консоль перестанет открываться. В текущей сборке значение не
менялось, чтобы не сломать существующий dev-доступ.

## SignPath Foundation

1. Репозиторий с исходниками лаунчера должен быть публичным.
2. Лицензия MIT уже добавлена (`LICENSE`).
3. Подать заявку: https://signpath.org/apply
4. Установить GitHub App SignPath и подключить репозиторий.
5. В SignPath создать проект, signing policy и artifact configuration из
   `signpath/launcher-zip.xml` (ZIP с `QGLauncher.exe`).
6. Подставить slugs в `.github/workflows/sign-launcher.yml`:
   - `project-slug`
   - `signing-policy-slug`
   - `artifact-configuration-slug`
7. Запустить workflow и забрать подписанный `QGLauncher.exe` из артефакта
   `qglauncher-signed`.

Подписанный файл будет иметь издателя **SignPath Foundation**, а не
`QUARGAME`. Для издателя `QUARGAME` нужен платный OV/EV-сертификат.

## Legacy-пароль

В `DevAuthService` остаётся старый пароль по умолчанию — только для миграции
аккаунтов, созданных старыми сборками. Это не действующий пароль владельца,
но в публичном исходнике он будет виден. При желании миграцию можно переписать
без него.

## Важно

Секреты, встроенные в exe, всё равно можно извлечь из бинарника. Вынос из
исходников защищает от случайной публикации, но не заменяет серверную
авторизацию. Для полной безопасности community и dev-токены должны
выдаваться сервером, а не храниться в клиенте.
