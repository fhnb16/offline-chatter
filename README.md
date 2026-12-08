# Offline Chatter

Лёгкая нативная оболочка для [llama.cpp](https://github.com/ggml-org/llama.cpp) и OpenAI-совместимых API — один exe (~6 МБ) на .NET Framework 4.8.
Работает на Windows 7 SP1 и новее и на каждой версии выглядит как родное приложение:
Aero Glass на Win7, Aero2 на 8/8.1, Fluent с Acrylic на Win10, Mica / Mica Alt / Acrylic на Win11.

> Статус и оставшиеся задачи — [TODO.md](TODO.md).

## Возможности

- **Первый запуск** — мастер: определяет железо, ставит llama.cpp (CPU по умолчанию, GPU-сборка опцией) и модель по умолчанию одной кнопкой.
- **Движок** — релизы с GitHub с выбором версии и бэкенда (CPU, Vulkan, CUDA 12/13 + cudart, ROCm, SYCL, OpenVINO, ARM64), фильтр по ОС и драйверу, проверка SHA-256, распаковка в `engine/`, самопроверка и диагностика (нет CRT, слишком старая ОС, не те инструкции CPU). Можно подключить **свою папку** с llama.cpp. При запуске проверяется, нет ли новой сборки того же бэкенда, — обновление в один клик; «Очистить старые сборки» оставляет две последние и активную. На Windows 7 по умолчанию используются совместимые сборки из [fhnb16/win7.llama.cpp](https://github.com/fhnb16/win7.llama.cpp).
- **Профили запуска** — «Быстро / Баланс / Качество» и свои: контекст, слои на GPU (`--fit` или своя оценка VRAM), потоки, батчи, KV-кэш, flash-attn, черновая модель, произвольные аргументы; превью командной строки, «скопировать как .bat», сравнение профилей, оценка «влезет ли».
- **Модели** — поиск GGUF на Hugging Face (фильтры «vision», «влезет в мою память»), выбор кванта с оценкой ОЗУ/VRAM (метаданные GGUF читаются удалённо до скачивания), шарды, автоматический mmproj, gated-модели с токеном, докачка, зеркала. **Свой GGUF с любого диска** без копирования; поиск уже скачанного (кэш HF, LM Studio). Модель по умолчанию: [NotCherry/Qwen3.5-0.8B-weight-space-programming-GGUF](https://huggingface.co/NotCherry/Qwen3.5-0.8B-weight-space-programming-GGUF).
- **Чат** — стриминг, Markdown, формулы LaTeX (`$`, `$$`, `\(`, `\[`), подсветка кода, таблицы; сворачиваемые рассуждения с таймером и режим размышлений; изображения (кнопка, перетаскивание, Ctrl+V), текстовые файлы и DOCX; ветвление (правка, варианты ответа n/m), стоп, системный промпт и **пресеты промптов**; живая статистика и индикатор контекста; озвучивание. Изображения перед отправкой уменьшаются и сжимаются (настраивается).
- **Экспорт изображений** — результат правки предлагает при сохранении исходное имя первого референса с суффиксом `.edited`; формат можно выбрать в диалоге. Внутренние имена в `images\` остаются по времени и зерну. Во время генерации живое превью можно приближать, отдалять и перемещать; масштаб и позиция сохраняются между шагами и сбрасываются после завершения, отмены или ошибки.
- **Локальный API для других программ** — запущенный llama-server доступен по OpenAI-совместимому API на заданном порту с постоянным секретом (по желанию — из локальной сети).
- **API** — OpenAI, Gemini, OpenRouter, Anthropic (OpenAI-compat), DeepSeek, Groq, Mistral, LM Studio, Ollama, vLLM, удалённый llama.cpp, любой свой; учёт особенностей каждого API.
- **Инструменты** — встроенные (точный калькулятор, единицы, дата и время, файлы из песочницы, загрузка страниц, поиск SearXNG), встроенный коннектор `fhnb-tools` и **MCP-серверы** (stdio, Streamable HTTP, SSE; формат `mcpServers` как у Claude Desktop, импорт оттуда); подтверждение вызовов, агентный цикл.
- **Сравнение моделей** — один промпт двум моделям рядом.
- **Бенчмарки** — `llama-bench` и chat-bench (медиана, p95), отчёты со снимком системы, сравнение, экспорт HTML/MD/CSV/JSON.
- **Экспорт** — DOCX (формулы Word — OMML), DOC (Word 97–2003) и RTF, HTML (MathML), Markdown, JSON, печать.
- **Сеть на старых системах** — TLS 1.2 на Win7; при ошибке — вшитые корневые сертификаты; затем собственный TLS 1.2/1.3 (BouncyCastle). Выбор сетевого интерфейса (маршрут Windows или адаптер VPN), прокси HTTP / SOCKS5 / SOCKS5h (поля или ссылка `socks5h://user:pass@host:port`), зеркала, «Проверить сеть». **Офлайн-режим**: программа не обращается к сети вообще.
- **Данные** — экспорт и импорт чатов (JSON, понимает и списки сообщений OpenAI), резервная копия настроек, профилей, провайдеров, MCP и пресетов (zip) с восстановлением.
- **Обновления** — проверка релизов [fhnb16/offline-chatter](https://github.com/fhnb16/offline-chatter/releases) при запуске, установка в один клик: скачивается zip, проверяется SHA-256, exe подменяется, программа перезапускается.
- **Журнал и диагностика** — JSONL с ротацией, просмотрщик, ресурсы llama-server (CPU, ОЗУ, VRAM), архив диагностики без секретов.
- **Удобство** — компактный режим (только чат, Ctrl+Shift+M), боковая панель сворачивается до иконок (Ctrl+B), вкладки настроек, резиновая вёрстка от узкого окна до полного экрана, настраиваемая боковая панель (лишние разделы скрываются), палитра команд (Ctrl+K), быстрый вопрос (Ctrl+Alt+Space), трей, Jump List, RU/EN, светлая/тёмная тема, свой акцентный цвет, High Contrast, Per-Monitor DPI, ключи через DPAPI или мастер-пароль (для переноса портативной папки).

## Требования

| | |
|---|---|
| ОС | Windows 7 SP1 / 8.1 / 10 / 11, x64 или ARM64 (x86 не поддерживается) |
| Рантайм | .NET Framework 4.8. Уже есть в Win10 1903+ и Win11. На чистой Win7 SP1 x64 для установки 4.8 нужны KB4490628 (servicing stack), KB4474419 (SHA-2) и корневой сертификат Microsoft Root Certificate Authority 2011 |
| Движок на Win7 | UCRT (KB2999226) и VC++ 2015–2022 x64 — программа проверяет сама; сборки канала Win7-compat от VC++ не зависят |

## Сборка

Нужен .NET SDK 8+ (подойдёт и новее). Developer Pack для 4.8 не обязателен — reference assemblies приходят из NuGet.

```powershell
dotnet build OfflineChatter.sln -c Release   # → src/OfflineChatter/bin/Release/net48/OfflineChatter.exe (один файл)
dotnet test  OfflineChatter.sln              # офлайн-тесты Core
$env:OC_NET_TESTS=1; dotnet test             # + сетевые (GitHub, Hugging Face, все уровни TLS)
$env:OC_E2E=1; dotnet test                   # + сквозной: установка llama.cpp, модель, сервер, ответ
```

Строки интерфейса правятся в `src/OfflineChatter/Localization/Strings.tsv`, затем `pwsh tools/gen-strings.ps1`.

Релизы публикует GitHub Actions (`.github/workflows/build.yml`): каждый push в `master` собирает программу, прогоняет тесты и создаёт релиз `vX.Y.N` вместе с тегом (X.Y — из `Directory.Build.props`, N — номер запуска). Чтобы не публиковать коммит, добавьте в сообщение `[skip release]`.

В релизе:

| Файл | Что это |
|---|---|
| `OfflineChatter.zip`, `.rar` | папка `OfflineChatter\` с exe и готовой структурой: `models\` (сюда — свои GGUF), `engine\`, `chats\`, README |
| `OfflineChatter-Setup.exe` | установщик: по умолчанию для текущего пользователя в `%LOCALAPPDATA%\Programs\OfflineChatter`, без прав администратора; ярлык в «Пуск» |
| `OfflineChatter-Setup-NET48.exe` | тот же установщик со встроенным офлайн-установщиком .NET Framework 4.8 и x64-обновлениями KB для Windows 7 (~180 МБ до сжатия) — для Windows 7 SP1 / 8.1 и машин без сети. .NET ставится, только если его нет (один запрос прав администратора). На Windows 7 x64 при необходимости сначала устанавливаются KB4490628 и KB4474419; если нужна перезагрузка, установщик остановится — после перезапуска компьютера его нужно запустить повторно. При отсутствии корневого сертификата Microsoft Root Certificate Authority 2011 он добавляется перед установкой .NET ([рекомендация Microsoft](https://learn.microsoft.com/en-us/previous-versions/dotnet/framework/install/on-windows-7)) |
| `SHA256SUMS.txt` | контрольные суммы |

Версии в именах файлов нет — поэтому постоянные ссылки на последний релиз не устаревают:

- https://github.com/fhnb16/offline-chatter/releases/latest/download/OfflineChatter-Setup.exe
- https://github.com/fhnb16/offline-chatter/releases/latest/download/OfflineChatter-Setup-NET48.exe
- https://github.com/fhnb16/offline-chatter/releases/latest/download/OfflineChatter.zip

Версия видна в названии релиза, в свойствах exe и установщика («Свойства → Подробно») и в «Настройки → О программе». Workflow не опубликует релиз, если в имени файла окажется номер версии.

Голый exe в релиз не кладётся: и обновление внутри программы скачивает zip (Windows 11 и антивирусы спокойнее относятся к архивам). Если запустить программу из «Загрузок», с рабочего стола или прямо из архива, она предложит перенести себя в `%LOCALAPPDATA%\Programs\OfflineChatter`. Локально поставка собирается так: `pwsh tools/package.ps1 -BinDir src/OfflineChatter/bin/Release/net48 -Version 0.1.0 -Out out`. Для варианта с .NET дополнительно нужны официальные x64 `.msu` для KB4490628 и KB4474419, а также `NDP48-x86-x64-AllOS-ENU.exe`; пути передаются компилятору Inno Setup через `/DKB4490628=...`, `/DKB4474419=...` и `/DNet48=...`.

### Подпись (Authenticode)

CI подписывает `OfflineChatter.exe` до упаковки (в zip и rar он уже подписан), установщик и деинсталлятор (Inno Setup `SignTool` + `SignedUninstaller`). Подпись — SHA-256 с меткой времени RFC 3161: она остаётся действительной и после истечения срока сертификата. Подписывает `tools/sign.ps1` (signtool из Windows SDK, без него — `Set-AuthenticodeSignature`). Pull request'ы не подписываются.

Сертификат задаётся в Settings → Secrets and variables → Actions:

| Имя | Вид | Что это |
|---|---|---|
| `SIGN_PFX_BASE64` | секрет | PFX в base64: `[Convert]::ToBase64String([IO.File]::ReadAllBytes('cert.pfx'))` |
| `SIGN_PFX_PASSWORD` | секрет | пароль к PFX |
| `SIGN_CERT_THUMBPRINT` | секрет | вместо PFX: отпечаток сертификата в хранилище `CurrentUser\My` / `LocalMachine\My` (токен или смарт-карта на self-hosted runner) |
| `SIGN_TIMESTAMP_URL` | переменная | сервер меток времени, по умолчанию `http://timestamp.digicert.com` |

Без сертификата сборка проходит, файлы остаются неподписанными. Проверить цепочку можно самоподписанным сертификатом: `pwsh tools/new-test-cert.ps1 -Out test.pfx -Password <пароль>`. Windows ему не доверяет, поэтому SmartScreen и «Неизвестный издатель» он не убирает — для этого нужен сертификат удостоверяющего центра:

- бесплатно для открытых проектов: [SignPath Foundation](https://signpath.org/), сертификат Certum Open Source Code Signing (недорого);
- [Azure Artifact Signing](https://learn.microsoft.com/azure/artifact-signing/) (бывший Trusted Signing) — по подписке, доступность зависит от страны;
- обычные OV/EV-сертификаты с 2023 года выдаются только на токене или в HSM: PFX из них не выгрузить, поэтому — `SIGN_CERT_THUMBPRINT` на своём runner'е или облачный сервис подписи (тогда шаг подписи в `build.yml` заменяется его action'ом).

Обновление внутри программы проверяет подпись скачанного exe (`WinVerifyTrust`, без проверки отзыва — на Win7 без сети она зависает):

| Подпись скачанной версии | Что происходит |
|---|---|
| повреждена (файл изменён после подписания) | отказ, всегда |
| действительна (Windows доверяет цепочке) | ставится, даже если сменились сертификат или издатель |
| нет подписи / недоверенный или другой самоподписанный сертификат, а текущая подписана | окно с вопросом «всё равно установить?» — обновления не останавливаются, если сертификат истёк или пропал |
| текущая версия не подписана или подписана тем же самоподписанным сертификатом | ставится |

Файл в любом случае совпадает с SHA-256 из официального API GitHub. При установке в Program Files повышенный процесс сверяет SHA-256 файла с тем, что проверила и одобрила обычная копия (файл могли подменить, пока ждали UAC), и ещё раз проверяет подпись. Состояние подписи видно в «Настройки → О программе».

## Локальные MCP-серверы

Откройте «Инструменты → MCP-серверы → Добавить сервер». Укажите имя и команду, например `uv run --script "C:\MCP servers\blender.py"`. Для Blender MCP можно использовать `uvx blender-mcp`. Исполняемый файл должен быть в `PATH`. В поле команды также можно указать его полный путь. Рабочая папка нужна, если сервер использует относительные пути.

Тот же сервер можно добавить в `config/mcp.json` или импортировать из настроек Claude Desktop. Ниже пример для локального Python-скрипта с `uv`.

```json
{
  "mcpServers": {
    "blender": {
      "command": "uv",
      "args": ["run", "--script", "blender.py"],
      "cwd": "C:\\MCP servers",
      "timeoutSeconds": 600
    }
  }
}
```

В `mcp.json` можно задать переменные окружения через `env`. Локальные серверы запускаются и в офлайн-режиме Offline Chatter. Для запуска `uv` из уже загруженного кэша добавьте `"env": {"UV_OFFLINE": "1"}`. По умолчанию локальный сервер получает до пяти минут на запрос. Поле `timeoutSeconds` позволяет увеличить время для долгого рендера.

Изображения из ответов MCP появляются под вызовом инструмента в чате. Для stdio подходят файлы изображений, на которые сервер сослался в результате. Поддерживаются абсолютный путь Windows, `file:///` и путь относительно заданной рабочей папки. Например, инструмент Blender может сохранить PNG и вернуть его полный путь. Нажмите миниатюру, чтобы открыть изображение, изменить масштаб, скопировать или сохранить файл. Снимок сохраняется в истории чата.

## Командная строка

| Ключ | Действие |
|---|---|
| `--page Models` | открыть раздел (Chat, Models, Engine, Providers, Mcp, Compare, Benchmarks, Logs, Settings, Welcome) |
| `--prompt "текст"` | новый чат и сразу отправить сообщение |
| `--new`, `--chat <id>`, `--quick` | новый чат, открыть чат, быстрый вопрос |
| `--section Network` | открыть вкладку настроек (General, Appearance, Chat, Network, LocalApi, Privacy, Data, About) |

Повторный запуск передаёт ключи уже открытому окну.

## Папки рядом с exe

```
OfflineChatter.exe
engine/<tag>-<backend>/   сборки llama.cpp (+ help.txt, engine.json)
config/                   settings.json, profiles/, providers.json, mcp.json, models.json, certs/
models/                   GGUF (папка настраивается; свои модели могут лежать где угодно)
chats/                    чаты (JSON на каждый)
reports/                  отчёты бенчмарков
logs/                     app*.jsonl, engine*.jsonl, crash-*.log
cache/                    загрузки, KV-слоты, кэш --help
```

Если в папку с exe нельзя писать (например, `Program Files`), данные хранятся в `%LOCALAPPDATA%\OfflineChatter`.
Файл `portable.flag` рядом с exe принудительно включает портативный режим.

## Исходники

```
src/OfflineChatter.Core/   без WPF: Net, Engine, Models, Chat, Mcp, Tools, Formulas, Export, Benchmarks, Storage, Diagnostics
src/OfflineChatter/        WPF: Theming, Skins, Rendering (Markdown, формулы), Views, ViewModels, Shell (трей, горячие клавиши)
tests/                     xUnit-тесты Core
tools/                     gen-strings.ps1, make-icon.ps1, screenshot.ps1
.github/workflows/         сборка приложения; сборка llama.cpp для Win7
```

Правила для разработчиков и ИИ-агентов — [AGENTS.md](AGENTS.md).

## Лицензия

[Apache 2.0](LICENSE)
