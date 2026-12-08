# Журнал обновления проекта (2026-12)

**Текущий этап:** 4 (C2, C3). Этапы 1–3, 5 закрыты; C1 готов, сборка 0/0. Агенты 4 и 5 завершены (отчёты ниже). Затем U13, U14 → этап 7.
**Начато:** 2026-12-08
**План:** этот файл + [audit.md](audit.md) (находки аудита со ссылками на код).

## Как продолжить после перерыва

1. Прочитать этот файл целиком.
2. Найти первый пункт `[~]` (начат, мог остаться недоделанным) или `[ ]`. Прочитать его «Заметки».
3. Для `[~]` — открыть файлы из поля «Файлы» и проверить, что уже сделано, затем доделать.
4. Пункты `[x]` не переделывать.
5. После каждого пункта: отметить `[x]`, заполнить «Файлы / Тест / Заметки», обновить «Текущий этап».
6. Порядок этапов фиксирован: 1 баги → 2 изображения → 3 производительность → 4 контекст → 5 загрузки →
   6 UI/UX → 7 сверка → 8 скриншоты → 9 документация → 10 финальные прогоны.
7. Тесты по ходу — только по затронутым узлам: `dotnet test OfflineChatter.sln --filter "FullyQualifiedName~Имя"`.
   Полный прогон — только на этапе 10.
8. Строки UI — `src/OfflineChatter/Localization/Strings.tsv` + `pwsh tools/gen-strings.ps1`. Коммиты не делать.

Обозначения: `[ ]` не начат · `[~]` начат · `[x]` готов · `[>]` перенесён в ROADMAP (причина в заметках).

## Базовая линия
- Сборка Debug до изменений: 0 предупреждений, 0 ошибок (2026-12-08).

## Делегирование (суб-агенты Sonnet)
Независимые группы пунктов отданы суб-агентам; журнал правит только основной агент.
Пункт с пометкой «агент N» и `[~]` — агент работал над ним. Если сессия прервалась, проверить файлы пункта
и доделать вручную (или отдать заново).
- агент 1 «Загрузки»: B1, D1, D2 — `Core/Net/DownloadManager.cs` (+ тесты).
- агент 2 «Процессы»: B2, B3, B8, B9, P8 (кроме MathView), MCP-часть B7 — `EngineProcess`, `ImageServer`, `McpTransports`, `McpClient`, новый `ProcessJob`, остановка из VM через `AppServices`.
- агент 3 «Чат-ядро и настройки»: B4, B5, B6, P1, P3, P4, P7, P9 — `SettingsStore`, `ToolRegistry`, `UpdateChecker`, `ChatClient`, `SseReader`, `ChatStore`, `ChatModels`, `LaunchProfiles`, `HfClient`.
- основной агент: этап 2 (изображения), B10, кэш MathView, затем остальные пункты по порядку.
- Вторая волна (после агентов 1–3):
  - агент 4 «Модели и мастер»: D3, U11, U12, U2 в ModelsView и Welcome;
  - агент 5 «Страницы»: U9, U10, U2 в остальных Views (кроме ChatView, MainWindow, ModelsView, Welcome, ShortcutsWindow);
  - основной агент: B7 (остаток), P2, P5, P6, C1–C3;
  - после агентов 4–5: U13 (IDialogService) и U14 (токены), чтобы не пересекаться по файлам.

---

## Этап 1. Исправления багов

- [x] **B1** Загрузки: отмена или пауза во время паузы между повторами теряется (`Core/Net/DownloadManager.cs`).
  Файлы: — · Тест: — · Заметки: —
- [x] **B2** Движок: отмена или зависание при загрузке модели оставляет Loading и процесс; нет тайм-аута старта (`Core/Engine/EngineProcess.cs`).
  Файлы: — · Тест: — · Заметки: —
- [x] **B3** Движок: потокобезопасность Stop/State; остановка из VM через общий шлюз.
  Файлы: — · Тест: — · Заметки: —
- [x] **B4** Настройки: изменение из фоновых потоков во время Save (`SettingsStore.Update`).
  Файлы: — · Тест: — · Заметки: —
- [x] **B5** UpdateChecker: TryParse, пропуск пре-релизов.
  Файлы: — · Тест: — · Заметки: —
- [x] **B6** Чат: тайм-аут простоя стрима.
  Файлы: — · Тест: — · Заметки: —
- [x] **B7** Понятные ошибки (`failed: ?`, общий catch в GenerateAsync, JToken.Parse в MCP, общий фильтр исключений).
  Файлы: новый `Core/Diagnostics/ExpectedErrors.cs` (`IsRemote`, `Describe`); `AppServices.ServerErrorOrHint` и `Error_NoDetails` вместо «?» (llama-server и sd-server); `ChatPageViewModel` — фильтр `ExpectedErrors.IsRemote` в GenerateAsync/StreamStepAsync/RequestTitleAsync (раньше `TimeoutException` от B6 не ловился и обрывал генерацию), общий catch с журналом в GenerateAsync, согласие на инструмент через `Settings.Update`. Compare и QuickAsk — тот же фильтр (передано агенту 5). MCP-часть — агент 2.
- [x] **B8** Общий ProcessJob (Job Object + PID) для llama-server, sd-server и MCP stdio.
  Файлы: — · Тест: — · Заметки: —
- [x] **B9** Занятый порт: повтор с новым портом / понятная ошибка.
  Файлы: — · Тест: — · Заметки: —
- [x] **B10** Подсветка кода `--`/`#`, метка «code», возврат «Copied».
  Файлы: `Rendering/SyntaxHighlighter.cs` (регекс на семейство языков), `Rendering/MarkdownRenderer.cs` (`CodeBlockView`: таймер 2 с, `Chat_CodeBlock`, скругление токеном `ControlCornerRadius`), `Rendering/MathView.cs` (предел кэша 300 — часть P8), `Strings.tsv` (`Chat_CodeBlock`).
  Тест: — (App, проверка вручную) · Заметки: сборка ждала агента 2 (его незавершённые правки в Core).

## Этап 2. Изображения: длинная сторона по референсу

- [x] **I1** Core: `ImageInputPolicy.SizeForLongSide`, `TryParseLongSide`, `RatioText`, `LongSidePresets`, `Min/MaxLongSide` (`Core/Images/ImageInput.cs`); `ImageGenParams.LongSide` (`ImageSettings.cs`, `SizeScale` оставлен для старых параметров).
  Тест: `ImageInputTests` (+3 теории) — 41/41 зелёные.
- [x] **I2** VM: `ImagesViewModel.cs` — `LongSide`, `LongSideText` (применение на каждый символ, < 256 ждёт), `LongSideOptions` (`LongSideOption`, подсветка выбранной), `PickLongSide`/`CommitLongSide`, `SizeForRatio`, `ApplySizeFromSource` по длинной стороне, строка-итог `SizeSummary` + `SizePreviewWidth/Height`, `ShowLongSide`; `AspectOption` получил `RatioW/RatioH` (пропорция пересчитывается при смене стороны). `Is2K`/`Scales`/`ScaleOption` удалены (`ImagesViewModel.Memory.cs`), `RefLimit` — по `Math.Max(W,H) >= 1536` (`Inputs.cs`). Старый `SizeScale=2` → `LongSide = max(W,H)`.
- [x] **I3** XAML: `Views/ImagesView.xaml` — поле длинной стороны (суффикс «Авто»/«px» внутри), кнопки-фишки `ChipButton` (новый стиль в `Skins/Shared.xaml`), строка-итог с рамкой пропорций; `ImagesView.xaml.cs` — Commit при уходе фокуса. Строки `Img_LongSide*`, `Img_Px`, `Img_Orient*`, `Img_SizeFromFirstRef`, `Img_SizeFromSourceAt`; удалены `Img_Scale*`, `Img_Size2K*`; `Img_SizeHint` обновлён.
  Сборка WPF: 0 предупреждений. Просмотр вживую — на этапе 7 (демо-копия).

## Этап 3. Производительность

- [x] **P1** ChatClient: StringBuilder вместо `Content +=`.
- [x] **P2** Инкрементальный сброс стрима в UI (AnswerRecovery/StableBoundary/открытый блок кода).
  Заметки: инкрементальная отрисовка в `MarkdownView` уже была (готовые блоки не перерисовываются). Добавлено: `MarkdownText.StableBoundary(md, start)` — разбор с прошлой границы (тест `Stable_Boundary_From_Previous_Matches_Full_Scan` — посимвольный стрим = разбор с нуля); `MarkdownView.RenderIncremental` — адаптивный интервал 33…250 мс (стоимость отрисовки хвоста × 3), длинный незакрытый блок кода не забирает UI-поток.
- [x] **P3** ChatStore: объединение записей, пропуск неизменённых, JSON без отступов.
- [x] **P4** ChatSession.Find через индекс.
- [x] **P5** ChatStore.LoadAll в фоне.
  Файлы: `Core/Chat/ChatStore.cs` (`LoadAll` — параллельный разбор до 4 потоков, `LoadAllAsync`); `ChatPageViewModel` (`ChatsLoaded`, `LoadChatsAsync`: добавление под `DeferRefresh`, чат, созданный во время загрузки, остаётся); `App.xaml.cs` (`HandleArgs` ждёт `ChatsLoaded`, Jump List — после загрузки); `DataViewModel` (экспорт через `LoadAllAsync`). Тест: `ChatStore*` 6/6.
- [x] **P6** Виртуализация ленты чата; RebuildMessages без полного пересоздания.
  Файлы: `Views/ChatView.xaml` (`MessagesList`: VirtualizingStackPanel, ScrollUnit=Pixel, Mode=Standard, ScrollViewer в шаблоне); `ChatView.xaml.cs` (`_messagesScroll` из шаблона); `ChatPageViewModel` (`MessageViewModel.IsReasoningExpanded`, `ToolCallView.IsExpanded` — состояние раскрытия переживает прокрутку; `RebuildMessages` оставляет общее начало ветки, `CanReuse`). Проверить вручную на этапе 7: чат из 200 сообщений, прилипание к низу при стриме, прокрутка вверх во время ответа.
- [x] **P7** Кэш ProfileStore.Get.
- [x] **P8** StopAsync вне UI-потока; параллельная остановка MCP; ограниченный кэш MathView.
- [x] **P9** Дедупликация (флаги, ключи API, дерево HF, /models).

## Этап 4. Контекст и токены

- [x] **C1** Автозаголовок не вытесняет KV-кэш чата.
  Файлы: `Core/Engine/ServerLaunchOptions.cs` (`ReserveSideSlot`, `SideSlotActive`, `ChatSlot=0`/`SideSlot=1`, `CanReserveSideSlot`: при `Parallel=1` и поддержке `--kv-unified` → `--parallel 2 --kv-unified`; ручные `-np/-kvu/--no-kv-unified` в ExtraArgs — не вмешиваемся); `AppServices.LocalSlot(side)`; `ChatPageViewModel` (чат → `SlotId` 0, название → 1, только для локального сервера; `RequestTitleAsync(..., bool local)`). Старые сборки — прежнее поведение. Тест `Side_Slot_Uses_Two_Slots_On_Unified_Cache_Only_When_Supported` зелёный.
  Сборка WPF после агента 5: 0 предупреждений, 0 ошибок.
- [ ] **C2** Точный подсчёт токенов через `/tokenize`.
  Решение (не начато в коде): контекст в UI уже точный (из статистики сервера). Добавить `ChatClient.TokenizeAsync(text, ct)` (POST `{base без /v1}/tokenize` `{"content":…}` → `tokens.Count`, только llama.cpp) и показывать в строке контекста «+N» для набираемого сообщения (пауза 300 мс, кэш; для облака — `TokenEstimator` с «≈»).
- [ ] **C3** Переполнение окна: `ContextWindow.Fit`, настройка, «Сжать историю».
  Решение (не начато): `Core/Chat/ContextWindow.Fit(messages, budget, count)` — режет целыми ходами (ход = user + ответы/инструменты до следующего user, чтобы роли чередовались); всегда оставляет ведущие system и последний ход; затем первый ход, затем ходы с конца, пока влезают; возвращает список, `Dropped`, `Overflow`. Счётчик — `TokenEstimator`, откалиброванный отношением `PromptTokens` последнего ответа к оценке тех же сообщений. Бюджет = контекст − MaxTokens − инструменты. Настройка «Обрезать старые / Остановиться с ошибкой», тихая строка «Старые сообщения не отправлены: N». «Сжать историю» — пересказ в `ChatSession.ContextSummary` + id последнего охваченного сообщения, вставляется system-сообщением; если не хватит сил — в ROADMAP с причиной.

## Этап 5. Загрузки и модели

- [x] **D1** (агент 1; см. отчёт) Очередь загрузок переживает перезапуск.
- [x] **D2** If-Range (ETag / Last-Modified) при докачке.
- [x] **D3** (агент 4) Рекомендуемый квант по ОЗУ/VRAM.

## Этап 6. UI/UX

- [x] **U1** Видимый фокус с клавиатуры: FluentFocusVisual в Skins/Fluent.xaml (ComboBoxItem, ListBoxItem, CheckBox, Slider, RadioButton; WPF показывает только при работе с клавиатуры); в Native.xaml у ListBoxItem убрано обнуление — родная пунктирная рамка.
- [x] **U2** AutomationProperties.Name у кнопок-иконок. Сделано: ChatView (17 кнопок), окно горячих клавиш, кнопка палитры. Агент 5: все остальные Views, кроме ModelsView/Welcome (их делает агент 4).
- [x] **U3** Действия под сообщением видимы при фокусе; у пользователя — слабо всегда.
- [x] **U4** Отклик «Скопировано».
- [x] **U5** Удаление сообщения с «Отменить».
- [x] **U6** Кнопка палитры Ctrl+K в боковой панели; F1 — горячие клавиши.
  Файлы: новое `Views/ShortcutsWindow.xaml(.cs)` (список зависит от `SendWithCtrlEnter` и `QuickAskHotkey`), `MainWindow.xaml(.cs)` (`ShowShortcuts`/`ShowPalette`, F1, кнопка `IconCommand` рядом со «Свернуть»), `CommandPalette.xaml.cs` (пункт «Горячие клавиши», открытие после закрытия палитры), `Skins/Shared.xaml` (`IconCommand`), строки `Shortcuts_*`.
- Заметки к U3–U5, U8: U3 — `ChatView.xaml` (действия: пользователь 0.35, наведение/фокус с клавиатуры 1); U4/U5 — `ChatPageViewModel` (`Notice`, `CanUndoNotice`, `ShowNotice`, `UndoNoticeCommand`; «Скопировано» 2 с; удаление с «Отменить» 6 с, отмена только если ветка не менялась и нет генерации), строки `Chat_Copied`, `Chat_MessageDeleted`, `Common_Undo`; U8 — `Core/Chat/HistoryGroups.cs` + `HistoryGroupsTests`, группировка в `ChatPageViewModel` (перегруппировка только при смене группы), заголовки групп в `MainWindow.xaml`, строки `History_*`.
- [x] **U7** Переименование чата: ChatListItem.IsEditing/EditTitle, команды RenameChat/CommitRename/CancelRename (ChatPageViewModel.cs); поле в списке истории (MainWindow.xaml), фокус и сохранение при уходе (MainWindow.xaml.cs), F2 (OnShortcut), пункт палитры (CommandPalette.xaml.cs), строки Chat_Rename*. Ручное название сбрасывает TitlePending.
- [x] **U8** История по группам дат (`HistoryGroups`).
- [x] **U9** (агент 5) Compare на узком окне; пустые состояния MCP/Benchmarks/Compare.
- [x] **U10** (агент 5) Поиск в настройках; UiDetail в Settings и MCP.
- [x] **U11** (агент 4) Models: вкладки.
- [x] **U12** (агент 4) Мастер: сумма размера, отмена, повтор, GPU по рекомендации.
- [ ] **U13** IDialogService вместо MessageBox в VM.
- [ ] **U14** Токены: EnumItemTemplate в Shared, скругления Fluent, именованные размеры.

## Этап 7. Сверка
- [ ] Сборка без новых предупреждений.
- [ ] Все пункты 1–6 закрыты или перенесены с причиной.
- [ ] Ручной просмотр UI на демо-копии (Fluent светлая/тёмная, Aero; 760 и 1440 px).

## Этап 8. Скриншоты
- [ ] `tools/readme-shots.ps1` + `tools/demo-data/{ru,en}`.
- [ ] Кадры RU в `docs/images/ru/`.
- [ ] Кадры EN в `docs/images/en/`.

## Этап 9. Документация
- [ ] README.md, README.en.md
- [ ] CONTRIBUTING.md, SECURITY.md, CLAUDE.md
- [ ] docs/architecture.md, docs/release.md, docs/notes/theming.md, docs/testing-matrix.md
- [ ] AGENTS.md (сверка, что ни одно правило не потеряно)
- [ ] TODO.md → CHANGELOG.md + ROADMAP.md (+ сверка числа пунктов), удалить TODO.md
- [ ] docs/web-tools.md: 4.1, fenced-образцы

## Этап 10. Финальные прогоны
- [ ] gen-strings, сборка Debug и Release (размер exe), полный `dotnet test`
- [ ] Проверка ссылок в md
- [ ] Итоговая сводка

---

## Отчёты агентов (детали сделанного)

### Агент 1 — загрузки (B1, D1, D2)
- `Core/Net/DownloadManager.cs`: пауза между повторами отменяема и вне `catch`; `BeginAttempt` проверяет Canceled/Paused перед каждой попыткой (нельзя вернуться в Running/Completed); отмена между проверкой SHA и переносом не даёт Completed. Чтение потока закрывает поток при отмене (на net48 `ReadAsync` не слушает токен при молчащем сервере).
- D1: конструктор `DownloadManager(http, settings, stateFile)`; файл `cache/downloads.json` (атомарно, с паузой 400 мс, `Flush()` в `AppServices.Dispose`); восстановление как Paused; токен не пишется — флаг `UsesAuth` + `AuthHeaderProvider` (= `Hf.AuthHeaders`).
- D2: ETag/Last-Modified сохраняются; при докачке `If-Range` (слабые `W/` пропускаются); ответ 200 на Range — `.part` перезаписывается.
- Тесты: `DownloadResilienceTests` (5) + `DownloadManagerTests` (5) — 10/10.
- Доработка (готово): сохраняются только задания `Resumable` (GGUF-модели: `ModelsViewModel.DownloadAsync`, `WelcomeViewModel`); восстановленные помечены `Restored`; после докачки группы — событие `RestoredGroupCompleted` → `AppServices.OnRestoredModelGroupCompleted` регистрирует модель (`ModelRegistry.AddOrUpdate` идемпотентен по пути) и делает её активной через `Settings.Update`. Тесты `DownloadResilienceTests` — 11/11.

### Агент 2 — процессы (B2, B3, B8, B9, P8, MCP-часть B7)
- Новый `Core/Engine/ProcessJob.cs`: Job Object kill-on-close + PID-файл, `KillLeftover`; `Attach` возвращает false при ошибке. Используется в `EngineProcess`, `ImageServer`, MCP `StdioTransport`.
- `EngineProcess`: внутренний `RunAsync(ProcessStartInfo)`; отмена убивает процесс → Stopped и пробрасывает OCE; `DefaultStartupTimeout` 10 мин → Failed с хвостом лога; ранний выход → Failed; единая блокировка `_sync`; `Stop` идемпотентен; `StopAsync` (и у `ImageServer`); `IsBindFailure` → до 3 повторов со случайным портом, фиксированный порт → «Port N is already in use…».
- `AppServices.StopServerAsync()` — во всех VM (Profiles, Benchmarks, Data, Engine, LocalApi, Models), палитре и Relocation. `EngineManager.Remove` пока вызывает синхронный `Stop()`.
- MCP: `McpClient.DisposeAll(clients, cap)` — параллельно, `AppServices.Dispose` ждёт не дольше 4 с; `ParseMessages` пропускает не-JSON строки; LegacySse слушает токен; обновление `list_changed` с тайм-аутом.
- Риск проверен: `EnsureServerAsync` при отмене бросает OCE — вызывающие (Chat, Compare, QuickAsk, Benchmarks) его ловят; `StartPublicApiAsync` и `ProfilesViewModel` идут с `CancellationToken.None`.
- Тесты: `ProcessLifecycleTests` (15) + McpStdio; 188/188 на момент сдачи.

### Агент 3 — чат-ядро и настройки (B4, B5, B6, P1, P3, P4, P7, P9)
- B4: `SettingsStore.Update(Action<AppSettings>, bool save = true)` — изменение и запись под `_gate`; `Save` — тоже под ним (`SaveLocked`). `ToolRegistry` получил `mutate` (согласие MCP пишется через `Settings.Update`); `ApplyProviderRelay` — через `Update`. Тест `SettingsStoreTests.ParallelUpdateAndSave_DoNotThrow_AndFileParses`.
- B5: `UpdateChecker.ParseVersion` через `TryParse`; `Pick` всегда пропускает `prerelease`. Тесты `UpdateCheckerParseTests`.
- B6: `Chat/IdleTimeoutStream.cs`; `ChatClient.IdleTimeout` (120 с) и `FirstChunkTimeout` (null → 600 с для llama.cpp, иначе `IdleTimeout`); только SSE-ветки. Риск: облачные reasoning-модели, молчащие > 120 с до первого чанка. Тесты `ChatIdleTimeoutTests`.
- P1: `ChatResult.Content/Reasoning` на StringBuilder (ленивый кэш строки); аргументы tool-call — тоже (`ToolAcc`).
- P3: `ChatStore` переписан — ожидающая запись заменяется новым снимком, хэш `Stamp` пропускает неизменённые, JSON без отступов (старые читаются). Тесты `ChatStoreCoalesceTests`.
- P4: индекс в `ChatSession` (перестраивается при смене списка/количества, промах → линейный поиск).
- P7: кэш `ProfileStore.List/Get` со сбросом при Save/Delete и отпечатком каталога; наружу — клоны. Тесты `ProfileStoreCacheTests`.
- P9: `HfClient.GetTreeFilesAsync`, `ChatClient.SendModelsRequestAsync`.
- Итог агента: 623/624; упавший `ProcessLifecycleTests.Loading_State_Is_Reported_While_Health_Returns_503` при повторном прогоне зелёный (агент 2 правил `EngineProcess` параллельно) — перепроверить в финальном прогоне.

### Агент 5 — страницы (U9, U10, U2, фильтр ошибок в Compare/QuickAsk)
- Compare: на ширине содержимого < 640 px колонки складываются в одну (переключение в `CompareView.xaml.cs`, не ResponsiveGrid — ломал колонки на всю высоту); подсказка в поле (`Compare_PromptHint`); пустое состояние в каждой карточке (`HasCompared`).
- Новый контрол `Controls/EmptyState.xaml(.cs)`; пустые состояния MCP (кнопка импорта из Claude Desktop, ключ `Mcp_None` больше не используется — удалить на этапе 10) и Benchmarks (`HasReports`).
- UiDetail в MCP и Settings (33 подсказки → `UiHintVisibility`, редкие блоки в StackPanel с `UiAdvancedVisibility`).
- Поиск в настройках: при вводе вкладки скрываются, показываются все совпавшие разделы с заголовком; Esc очищает, Ctrl+F — фокус. Логика `Core/Text/SettingsSearch.cs` (слова запроса, регистр, ё=е), тесты `SettingsSearchTests` 12/12.
- AutomationProperties.Name у кнопок-иконок во всех своих Views (+ ImagesView).
- `CompareViewModel`, `QuickAskWindow.xaml.cs` — `ExpectedErrors.IsRemote/Describe`, отмена без текста ошибки.
- Строки: `Compare_PromptHint`, `Compare_Empty*`, `Mcp_Empty*`, `Bench_Empty*`, `Settings_Search`, `Settings_SearchEmpty`.
- Проверить вручную: 760 px / весь экран, Fluent и Aero, светлая/тёмная; поиск RU/EN («прокси»/«proxy»); смена UiDetail на Settings и MCP.
### Агент 4 — модели и мастер (D3, U11, U12, U2)
- D3: `QuantCatalog.Assess` (оценка из `ModelsViewModel.FillQuants` перенесена в Core) и `QuantCatalog.Recommend` → `QuantRecommendation(Group, Kind, Fit)`. Правила:
  - лучший квант с вердиктом Fits, не выше Q8_0;
  - целиком на GPU при качестве ≥ IQ4_XS — приоритет;
  - если ничего не влезает — самый маленький, без метки;
  - если память неизвестна — Q4_K_M.
  Рекомендуемый выбран по умолчанию; метка — нейтральный `StatusPill` с подсказкой. Мастер выбирает так же. Тесты `QuantRecommendTests` 14/14. Строки `Models_Recommended*`.
- U11: вкладки «Мои модели / Поиск / Изображения» (`TabStrip`), загрузки над вкладками; `ModelsViewModel.SelectedTabIndex`, `ShowImageModels()` открывает «Поиск». Блок «Параметры» (папка, токен HF) — во вкладке «Поиск» (решение агента, спросить пользователя). `Models_NoneYet` переформулирован, `Models_TabSearch` новый.
- U12: `TotalSizeText` (сумма того, что ещё не скачано); отмена через свой `CancellationTokenSource` + `CancelGroup`; `HasFailed` + «Повторить» (`Common_Retry`); GPU-сборка отмечается по `AssetMatcher.Recommend` один раз; исправлено определение mmproj у разбитых на части квантов. Строки `Welcome_TotalSize`, `Welcome_Cancelling`, `Welcome_Cancelled`.
- Осталось: `WelcomeViewModel.PrepareAsync` — списки GitHub/HF ещё с `CancellationToken.None` (доделать в U13/сверке). Риск: мастер на мощной машине скачает квант крупнее прежнего Q4_K_M — вынести на решение пользователя.
- Проверить вручную: вкладки Models (Fluent/Aero, 760 px), метка «Рекомендуется», мастер на чистом профиле (размер, отмена, повтор без сети).

## Доп. запросы пользователя (после сборки)
- [x] Экспорт изображения: PNG/JPEG/BMP/TIFF/GIF встроенными кодировщиками WPF (`ImagesViewModel.ExportImage`).
- [x] WebP — модуль в «Настройки → Общие → Модули»: `Core/Images/WebpPlugin.cs` скачивает официальный libwebp 1.6.0 x64 через HttpService, сверяет SHA-256, извлекает только `cwebp.exe` в `plugins/webp`; при установленном модуле в окне сохранения появляется WebP (`cwebp -q 90 -alpha_q 100`). Тесты `WebpPluginTests`. Не проверено: запуск cwebp.exe (автопроверка заблокирована), работа на Win7.
- [x] Экспорт правки предлагает basename исходного изображения из соседнего JSON с суффиксом `.edited`; формат выбирается в диалоге, а имя файла в `images/` остаётся временным. Покрыто `ImageExportTests`.
- [x] Зум live-preview во время генерации: zoom in/out/reset и drag-to-pan; масштаб и позиция сохраняются между кадрами и сбрасываются после завершения, отмены или ошибки.
- [x] CI run 48148985852: Release build успешен; один из 686 тестов отменился по локальному 15-секундному CTS в `McpStdioTests` (остальные 685 прошли). Локальный повтор stdio-набора прошёл за 1 с; тестовый timeout увеличен до 60 с. При повторе — собрать время старта PowerShell и обмена MCP на runner, не пропускать тест.
- Проверка изменений: `dotnet build OfflineChatter.sln -c Release -nologo` — 0 предупреждений и ошибок; полный офлайн-набор Core — 690/690. UI не проверен вручную во время живой генерации; отдельно проверить 760 px и полный экран.
