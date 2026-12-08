# Аудит Offline Chatter (2026-12)

Анализ по коду, без опоры на документацию. Пути — от `src/`, если не указано иное. Строки — на момент аудита.
Метки цены: **быстро** · **средне** · **переработка**. Статус исполнения — в [PROGRESS.md](PROGRESS.md).

## Резюме: что важнее всего

1. Загрузка: отмена или пауза во время паузы между повторами теряется, файл качается заново (`Core/Net/DownloadManager.cs:239`). **быстро**
2. Движок: отмена во время загрузки модели оставляет состояние Loading и живой процесс с занятой VRAM; нет тайм-аута старта (`Core/Engine/EngineProcess.cs:185`). **быстро**
3. Настройки меняются из фоновых потоков во время сохранения — возможна ошибка «collection modified» (`Tools/ToolRegistry.cs:154`, `App.xaml.cs:144`). **средне**
4. Автозаголовок идёт в тот же единственный слот llama-server и вытесняет KV-кэш чата: следующий ход заново обрабатывает весь промпт. **средне**
5. Стриминг: `Content += text` на каждый токен (O(n²)), полный разбор текста каждые 33 мс, полная перезапись JSON чата каждые 2 с. **средне**
6. Лента чата не виртуализирована; смена варианта пересоздаёт все сообщения. **переработка**
7. MCP stdio-процессы не в Job Object — после краха остаются висеть. **быстро**
8. Fluent убирает видимый фокус у списков, флажков и ползунков — работа с клавиатуры вслепую. **быстро**
9. Нет управления переполнением контекста и точного подсчёта токенов. **средне**
10. Документация отстала от кода: устаревшая карта архитектуры в AGENTS.md, README без скриншотов, TODO.md превратился в журнал изменений. **средне**

## 1. Механизмы

### Баги и гонки
- `Core/Net/DownloadManager.cs:239` — `Task.Delay` без токена в паузе между повторами. `Cancel()`/`Pause()` в это время отменяют токен, который никто не слушает. Загрузка начинается заново (`.part` уже удалён) и может закончиться `Completed`.
- `Core/Engine/EngineProcess.cs:181-186` — отмена в `WaitReadyAsync` молча выходит. Состояние остаётся Starting/Loading, llama-server продолжает грузить модель. Общего тайм-аута старта нет. Образец правильного поведения — `Core/Images/ImageServer.cs:317-321`.
- `EngineProcess.Stop()`, `_process` и `State` меняются из потока события Exited, цикла проверки и UI без блокировки. VM вызывают `Server.Stop()` напрямую в обход `_startGate`: `ModelsViewModel.cs:275`, `ProfilesViewModel.cs:583`, `BenchmarksViewModel.cs:125`, `LocalApiViewModel.cs:239`, `DataViewModel.cs:149`.
- `SettingsStore.Save` блокирует только запись, но не изменения. `ToolRegistry.ConnectAsync` пишет в `Consent` из пула потоков. `ApplyProviderRelay` вызывается в `Task.Run` и сохраняет настройки.
- `FreePort()` закрывает порт до того, как его займёт llama-server (гонка). Занятый фиксированный порт обнаруживается только по выходу процесса.
- `HttpService.Reconfigure` освобождает клиентов, которые ещё могут стримить (`Net/HttpService.cs:95-104`).
- `Net/UpdateChecker.cs:98` — `int.Parse` может бросить `OverflowException`, которого нет в фильтре. Пре-релизы не отфильтровываются (`:64`).

### Тайм-ауты и отмена
- У стриминга нет тайм-аута простоя: `HttpService` и `LocalHttp` используют `InfiniteTimeSpan`. Подвисший облачный стрим висит до «Стоп».
- `LegacySseTransport.SendAsync` ждёт endpoint без токена (`Mcp/McpTransports.cs:313`). Обновление списка инструментов MCP — с `CancellationToken.None` (`Mcp/McpClient.cs:184`).

### Блокировки UI-потока
- `ChatStore.LoadAll()` разбирает все чаты, включая base64-картинки, в конструкторе VM (`ChatPageViewModel.cs:243`).
- `Settings.Save()` с fsync вызывается из сеттеров свойств в UI-потоке.
- `ProfileStore.Get` перечитывает все профили с диска на каждом шаге чата (`Core/Engine/LaunchProfiles.cs:122`).
- `EngineProcess.Stop()` → `WaitForExit(5000)` в UI-потоке. При выходе MCP-серверы останавливаются последовательно (`WaitForExit(1500)` + `taskkill` 3000 мс каждый).

### Ошибки
- Прерванный старт показывает «…failed: ?» (`AppServices.cs:622`).
- `GenerateAsync` ловит пять типов исключений, остальные уходят в обработчик диспетчера (`ChatPageViewModel.cs:783`).
- `JToken.Parse` в MCP `Dispatch` без защиты (`Mcp/McpTransports.cs:244`).
- Один и тот же список фильтров исключений повторяется 5 раз.

### Производительность
- `result.Content += text` (`Core/Chat/ChatClient.cs:294,510,516`) — O(n²) на длинных ответах.
- Сброс каждые 33 мс: `ToString()`, `AnswerRecovery.Separate` и `StableBoundary` по всему тексту (`ChatPageViewModel.cs:886-931`). Незакрытый блок кода перерисовывается целиком 30 раз в секунду (`Rendering/MarkdownView.cs:150-181`).
- Контрольная точка раз в 2 с: глубокая копия чата и полная перезапись JSON с отступами и fsync, вместе с base64-вложениями. Очередь записей не объединяется (`Core/Chat/ChatStore.cs:107-136`).
- `ChatSession.Find` — линейный поиск, `ActivePath`/`Siblings` — O(n²) (`Core/Chat/ChatModels.cs:197-215`).

### Процессы
- llama-server и sd-server в Job Object + PID-файл. MCP stdio — нет (`Mcp/McpTransports.cs:43-72`).
- `KillAfterFailure` не закрывает handle задания (`EngineProcess.cs:222-238`).
- Ключ llama-server передаётся в командной строке и виден другим процессам пользователя.

### Архитектура
- `AppServices` (778 строк, в WPF-проекте) смешивает оркестрацию серверов, прокси, relay, обновления, MCP, перешифровку секретов. Самая рискованная логика (`EnsureServerAsync`, `ResolveChatClientAsync`) не в Core и без тестов.
- Агентный цикл и подтверждение инструментов живут в `ChatPageViewModel`.
- Дублирование: Job Object/PID/хвост лога/опрос готовности (`EngineProcess` и `ImageServer`); `GetFlagsAsync`/`GetImageFlagsAsync`; `EnsureApiKey`/`EnsureImageApiKey`; разбор дерева HF (`Models/HfClient.cs:188` и `:223`); `/models` (`ChatClient.cs:622` и `:677`).
- Крупнейшие файлы: `ImagesViewModel` (~1970 строк с partial), `ChatPageViewModel` 1256, `AppServices` 778, `ImageEngineViewModel` 715, `LatexMath` 705, `ChatClient` 694.

### Тесты
Нет тестов на:
- запуск, остановку, отмену и очистку `EngineProcess`; `EnsureServerAsync`;
- TLS-эскалацию `HttpService`, `ManagedTlsHandler`, `AuthProxy`, `ProviderRelay`;
- транспорты MCP HTTP/SSE;
- паузу и отмену загрузки во время повтора;
- конкурентный доступ к `SettingsStore`;
- агентный цикл.

### Возможности
| Возможность | Состояние |
|---|---|
| Управление переполнением контекста | нет — всегда отправляется вся ветка |
| Точный подсчёт токенов | нет — оценка по символам (`Chat/TokenEstimator.cs`) |
| Слоты и кэш промпта | частично: `cache_prompt` есть; `--slot-save-path` передаётся, но не используется |
| KV-кэш после первого ответа | ломается автозаголовком (один слот) |
| Поиск по чатам | есть, без индекса и без размышлений |
| RAG по файлам | нет |
| Подбор кванта по VRAM | нет, фиксированный Q4_K_M |
| Докачка | есть; очередь теряется при перезапуске; нет If-Range |
| Несколько моделей, router | нет; смена модели перезапускает сервер |
| Генерация в нескольких чатах сразу | нет |
| Structured output | нет |
| MCP resources/prompts/sampling, переподключение | нет |

## 2. Интерфейс и UX

### Доступность
- Fluent убирает FocusVisualStyle у ListBoxItem, CheckBox, ComboBoxItem, Slider, RadioButton, заголовка Expander и не даёт замены (`Skins/Fluent.xaml:197,296,324,533,572,606`). То же у ListBoxItem в `Skins/Native.xaml:15`.
- У кнопок-иконок только ToolTip, без `AutomationProperties.Name`: в ChatView 11 кнопок и 3 имени; в CommandPalette, McpView, LogsView и диалогах — ни одного.
- Действия под сообщением при `Opacity=0` всё равно получают фокус; на сенсорном экране их не видно (`Views/ChatView.xaml:139`).

### Обнаруживаемость
- Ctrl+K упоминается только в двух подсказках настроек. Списка горячих клавиш нет. Ctrl+F, Esc (стоп) и ↑ (правка последнего) нигде не описаны.
- Чат нельзя переименовать. История не сгруппирована по датам.

### Плотность
- Settings — около 45 строк, 27 ComboBox и 24 TextBox, без поиска. Уровень детализации (Пошагово/Обычный/Эксперт) в Settings и MCP не применяется.
- Models — одна длинная прокручиваемая страница.

### Мастер первого запуска
- Нет отмены (загрузки с `CancellationToken.None`), нет «Повторить», нет суммы размера загрузки. GPU-сборка — только флажок.

### Обратная связь
- «Копировать» без отклика. «Copied» у блока кода не возвращается (`Rendering/MarkdownRenderer.cs:311`).
- Удаление сообщения без подтверждения и без отмены.
- 17 вызовов `MessageBox.Show` внутри ViewModel.

### Согласованность и токены
- Литеральные скругления 4/6 в Fluent.xaml (28 мест). Фиксированные 820/640/300/880/460.
- `EnumItemTemplate` скопирован в 5 видах.
- Compare не перестраивается на узком окне. Нет пустых состояний у MCP, Benchmarks и Compare.
- Метка «code» не локализована.

### Чат
- Подсветка: `--` и `#` в C-подобном коде съедают остаток строки (`Rendering/SyntaxHighlighter.cs:62-65`).
- Кэш формул `MathView` — неограниченный статический словарь.
- Картинки в Markdown показываются как `[alt]`.
- Нет «Продолжить» и «Ветку в новый чат».

## 3. Репозиторий и документация
- README:
  - только на русском и без скриншотов;
  - не упоминает генерацию изображений и вход через ChatGPT;
  - нет страницы `Images` и ключа `--appearance`; нет папок `engine-sd/` и `images/`; из 7 скриптов `tools/` названы 3;
  - заявлено «~6 МБ», а Release exe весит 6,49 МБ;
  - сборка, подпись и упаковка — внутри текста для пользователей.
- AGENTS.md:
  - карта архитектуры сильно устарела: `Providers/`, `Math/` и ~12 несуществующих классов; нет `Chat/`, `Tools/`, `Text/`, `Formulas/`;
  - `Win10Blur/Win10Acrylic` вместо `Blur/Acrylic`;
  - AvalonEdit в зависимостях не используется; нет System.Memory;
  - правила перемешаны с историей отладки (Mica For Everyone, SWCA) и подробностями поставки.
- TODO.md: 183 `[x]` и 55 `[ ]`. Из открытых около 45 — ручные проверки и около 8 — функции. Фактически это журнал изменений. Цифра «438 тестов» устарела.
- docs/web-tools.md: нет раздела 4.1; образцы ответов с заголовками `#` ломают оглавление.
- Нет: CONTRIBUTING, SECURITY, CHANGELOG, `.editorconfig`, `global.json`, шаблонов issue, CLAUDE.md, `TreatWarningsAsErrors`.
- CI:
  - нет кэша NuGet;
  - нет проверки размера exe;
  - нет отчёта тестов;
  - `contents: write` и на PR;
  - нет `concurrency: cancel-in-progress`;
  - `llama-win7.yml:6` противоречит README в том, куда публикуются сборки.
- `artifacts/` (в .gitignore) — временные копии exe и данных. Пустая папка `src/OfflineChatter.Core/Math/`.

## 4. Отложено (ROADMAP)
- RAG по папке документов.
- Router-режим llama-server и выгрузка модели по простою.
- MCP resources/prompts/sampling, автопереподключение.
- Structured output (JSON schema / grammar).
- Генерация в нескольких чатах одновременно.
- Перенос `EnsureServerAsync`/агентного цикла из App в Core (`ServerOrchestrator`, `AgentRunner`) с тестами.
- Ключ llama-server не в командной строке (через файл или переменную окружения, если движок поддерживает).
- Картинки Markdown внутри ответа; «Продолжить»; «Ветка в новый чат».
- CI: кэш NuGet, проверка размера, отчёт тестов, `concurrency`, права PR, Dependabot.
