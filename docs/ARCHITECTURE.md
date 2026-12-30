# Архитектура

Карта репозитория для планировщика aiflow. Держите её короткой и актуальной:
после заметных мержей обновляйте задачей `simple` «обнови ARCHITECTURE.md».

## Модули
- `.claude-plugin/` — маркетплейс репозитория; единственный плагин — `plugins/aiflow`.
- `plugins/aiflow/.claude-plugin/plugin.json` — манифест плагина. Версии в нём нет: версия — SHA коммита, каждый смерженный коммит ставится как новая версия.
- `dotnet/` — приложение `aiflow`: решение .NET `Aiflow.slnx` (CLI, очередь, ревью, служба, панель, MCP-сервер,
  нода, hub), его установщики (Velopack `Setup.exe` для Windows, `dotnet/install.sh` для Linux) и выпуски
  `<версия>` (до 2.0 — `app-v<версия>`). Карта проектов — `dotnet/README.md` и `dotnet/ARCHITECTURE.md`.
- `dotnet/src/Aiflow.Core/AppFiles/` — встроенные тексты: `prompts/` (промпты планировщика), `templates/` (файлы
  `aiflow init` и промпты ревьюера); `dotnet/src/Aiflow.Web/Panel/web/` — значки и манифесты PWA панели. Сама страница
  панели — сборка `panel/` (ниже); терминалы её консоли — PTY в службе, `Aiflow.Service/Terminal/`.
  `AppFiles/home/aiflow-home.md` — скилл координатора aiflow (`Aiflow.Queue/HomeCoordinator`: чат Claude в домашней
  папке aiflow, кнопка «Координатор» панели); пишется в `<home>/.claude/skills/aiflow-home/SKILL.md`.
  Терминалы Windows работают на встроенном ConPTY: `conpty.dll` и `x64\`/`arm64\OpenConsole.exe` лежат файлами рядом
  с `aiflow.exe` (`KeepConPtyOutOfBundle` в `Aiflow.csproj`); без них Porta.Pty берёт системный conhost, и `dotnet run`
  тоже его использует (в службе одна строка журнала называет хост).
  Вкладку консоли можно вынести в окно: `/terminal/<id>` (только локальная панель) — та же страница в режиме одной
  консоли; окно и панель договариваются через `BroadcastChannel("aiflow-terminal")`, вынесенные id — в
  `localStorage["aiflow.consoles.out"]`; закрытие окна закрывает консоль (`DELETE /api/terminal/{id}`).
  Предпросмотр интерфейса задачи (`panel/src/sections/preview/`, только локальная панель) — страница процесса
  `aiflow serve` в iframe на месте доски. Адрес всегда `http://localhost:<порт процесса>`: это другой origin, чем у
  панели, а CSP локальной панели разрешает `frame-src http://localhost:*` (CSP хаба — нет). Ответил ли порт, панель
  спрашивает действием `serve_ready`, пока показывает «запускается»; поле `at` процесса меняется при его перезапуске,
  и страница загружается снова. Своё окно — `/preview?project=…&task=…&name=…&path=…`, договаривается с панелью через
  `BroadcastChannel("aiflow-preview")`; что открыто у каждой задачи — `localStorage["aiflow.preview"]`.
  Агентские CLI машины: реестр активных CLI-плагинов и ключ `tools` файла службы — `Aiflow.Core/CliTools/`
  (`CliRegistry`, `CliToolConfig`, `CliCatalog` только для `CliStatus`/`CustomPrefix`; ключи машины `tools` и
  `tools_setup` в проекты не копируются), проверки версий, входа и моделей через `cli.detect` плагинов с кэшем на 60 с —
  `Aiflow.Service/CliTools/CliDetector`, действия карточки «Инструменты» (включая строки `upgrade_prompt: true` для
  отсутствующих CLI-плагинов) и мастера первого запуска — `Actions/PanelActions.Tools.cs`, разметка —
  `panel/src/sections/settings/` (только локальная панель).
  Порог лимита, после которого агенты ждут разрешения пользователя (`limits_approval` файла службы): паузы подписок —
  `Aiflow.Core/LimitHolds` (`<home>/limits/approval.json`, пишет только служба), их ставит `Aiflow.Service/Limits/LimitsMonitor`
  по ответам `cli.limits` CLI-плагинов (текст причин по умолчанию — `LimitStates.Note`), снимает действие `allow_limit`.
  Подписку хода определяет `Subscriptions.Of` (CLI, модель, есть ли ключ opencode Go), а `LimitGate` отвечает, ждёт ли она.
  Каждое место, которое само начинает ход, спрашивает до первого своего действия: в очереди — `HeldLaunch`/`HeldWake`/`HeldReview`
  (`Dispatch/Dispatcher.LimitHold.cs`), раунд ревью — `RoundSetup`, сообщения после сброса лимита — `WaitingMessages`. Новый
  запуск или пробуждение в очереди обязаны спросить так же: проверки внутри `Launch` и `Wake` нет, отложенный шаг — не сбой,
  его повторит следующий проход.
  Лимиты и группы проектов на сервере: снимок ноды несёт `limits` и `project_groups` (`Actions/RemoteState`, только проекты,
  открытые серверу). Одинаковую подписку двух компьютеров панель узнаёт по `account` — необратимому отпечатку
  (`Aiflow.Service/Limits/SubscriptionAccount`); сами идентификаторы и ключи компьютер не покидают, а без отпечатка блоки не
  объединяются. Хэш снимка не учитывает в `limits` то, что меняют только часы; группы, разрешение, начало и конец паузы шлют
  снимок сразу (`ServiceHost.NodeStateChanged`). Команды `project_groups` и `allow_limit` относятся ко всему компьютеру:
  `project` только называет его, остальное лежит в `value` (`NodeCommands.TryComputerValue`).
  Ручной запуск CI/CD: `manual_workflows` проекта в `/api/state` — workflow с `workflow_dispatch`, которые можно запустить
  на базовой ветке, со входами и последним запуском; читает их проход очереди с GitHub, а не из локального клона. Запускает
  действие `run_workflow` (локально и с сервера). Наличие ключа говорит странице сервера, что компьютер знает действие.
  Плагины приложения (карточка «Плагины» локальных настроек) — DLL из источников пользователя, каждая в своём процессе
  `aiflow plugin-host`; права в манифесте ограничивают только доступ к API aiflow, это не песочница. С правом
  плагин видит проекты и задачи, ставит задачи (не больше лимита незаконченных), получает события очереди, показывает
  уведомления. Критические права (`plans.approve`, `paths.allow`, `merge`, `settings.security`, у каждого своё согласие) дают
  решать вместо человека: с теми же проверками и с именем плагина в истории задачи и журнале. С правом `tab` у плагина есть вкладка в локальной панели: его страницу отдаёт процесс
  плагина на `http://localhost:<порт>/<токен>/`, панель на `127.0.0.1` показывает её во фрейме — это другой сайт, вход в
  панель ей не виден. С правом `agents.tools` плагин объявляет в манифесте инструменты для агентов (скрипт пакета или метод
  DLL). С правом `agents` у него есть свои агенты: инструкции, инструменты, проверки и схема результата лежат в пакете, запуск —
  задача очереди вида `agent`, результат читает плагин; новый пишущий агент и чужой инструмент ждут согласия. С правом `agents.shared`
  плагин запускает агентов других плагинов, у которых в манифесте `shared`: агент работает с правами своего плагина. CLI, модель и effort
  агента пользователь может выбрать сам в строке плагина; результат запуска открывается из задачи (`/api/agent_result`, только
  локально, на сервер не уходит), расход по агентам — в статистике. Код — «Плагины
  приложения» в `dotnet/ARCHITECTURE.md`, руководство автора — `docs/plugins.md`. Свои плагины этого репозитория —
  `dotnet/app-plugins/` (`RecurringTasks`: обычные задачи и агенты плагинов по расписанию; CLI-плагины API 1.6–1.8:
  `CliClaude`, `CliOpencode`, `CliCodex`, `CliQwen`, `CliCursor`, `CliAntigravity`, `CliPi`); в приложение они не
  входят, CI публикует их в ветку `app-plugins`, источник `github:tabacat/claude-plugins@app-plugins`. `aiflow plugin`
  и `<home>/plugins/` — другое: плагин aiflow для агентских CLI.
- `plugins/aiflow/cli/` — общий `AIFLOW.md` для агентских CLI; навыки — общие `plugins/aiflow/skills/`. Файлы
  интеграций отдельных CLI (`codex`, `opencode`, `qwen`, `antigravity`, `cursor`, `claude`) перенесены в их
  CLI-плагины (`dotnet/app-plugins/Cli*`), а `gemini` удалён. Приложение встраивает общие файлы с префиксом `plugin/`
  (`AppFiles.PluginFiles`) и раскладывает их в `<home>/plugins/shared/` (`Aiflow.Service/Harness/PluginStage.StageShared`)
  для CLI-плагинов. Все харнессы приходят из CLI-плагинов (`Harnesses.Resolve` → `PluginHarness`); `aiflow plugin install|update`,
  `aiflow mcp install` проверяют операцию харнесса. Хуки плагина — `aiflow hook <имя> --cli <cli> --plugin`
  (`Hooks/HookCommand.cs`): в сессии aiflow (`AIFLOW_SESSION`) выходят сразу, все `--cli <cli>` идут через `CliRegistry` →
  `RunPluginHook`. Встроенный мультиязычный LSP MCP-сервер — `aiflow lsp-mcp [--cwd <dir>] [--plugin]`
  (`Aiflow.Service/Lsp/`: `LspConfig`, `LspProcess`, `LspClient`, `LspPool`, `LspMcpServer`): ленивый LRU-пул языковых
  серверов (TS/JS, C#, Python, Go, Rust + опциональный `lsp.json`) с резолвом подпроектов монорепо, Win32 Job Object для
  очистки дерева процессов и шагом в сторону при `--plugin` в управляемой сессии (`AIFLOW_SESSION`). Строка плагина в
  «Инструментах» — `CliDetector.PluginHarness`, действия `install_plugin`/`update_plugin`.
- `desktop/` — окно aiflow для Windows: оболочка Electron над локальной панелью (TypeScript, `npm test`,
  `npm run package`). Окно без рамки, заголовок — шапка панели (`titleBarOverlay`), один экземпляр, страница
  ожидания, пока служба не отвечает, внешние ссылки — в браузер; новое окно открывают только вынесенная консоль
  (`/terminal/<id>`, `isTerminalWindow`) и предпросмотр (`/preview`, `isPreviewWindow`), оно переживает главное. Закрытие главного окна его прячет (панель
  остаётся загруженной); спрятанная оболочка пингует службу и выходит, когда та не отвечает. CI кладёт её в пакет Velopack как
  `current\desktop\aiflow-desktop.exe`; `ServiceState.OpenWindow` открывает её первой.
  Панель требует входа: перед каждой загрузкой оболочка берёт у службы одноразовую ссылку (`panel_link`), а ссылку
  из `--url` (панель одного проекта) использует один раз.
  Проверка или замер оболочки скриптом — только с `--background` и своим `--home`: окна прозрачные, без фокуса и без
  кнопки на панели задач, а страница работает и рисуется как в обычном окне.
  Список перехода кнопки панели задач (`src/jumplist.ts`): частые проекты и «Добавить проект». Проекты и их открытия сообщает
  панель (`setProjects`, `projectOpened`), счёт — в `<home>/desktop/projects.json`; пункт запускает оболочку с `--project=<ключ>` или
  `--add-project`, и панель один раз получает `#chat=1&project=…` или `#add-project=1`. Меню значка у часов рисует скрипт `Tray.cs`.
  Одна служба на домашнюю папку: мьютекс `Global\aiflow-service-<ключ>` и канал `aiflow-<ключ>` (ключ — начало
  SHA-256 пути домашней папки); клиенты и оболочка не открывают окно сами, а шлют службе `show` (`ping`, `stop`,
  `panel_link`).
- `panel/` — страница панели на Svelte 5 (TypeScript, Vite, Storybook). Сборка `Aiflow.Web` сама собирает её на Node 24.2+ и
  встраивает `panel/dist` в приложение (`Aiflow.Web/Panel.targets`; повторно — только после изменений в `panel/`; готовую
  сборку даёт `-p:PanelDist=<папка>`, так делают Dockerfile). Команды, папки, правила разделов и Storybook — в `panel/README.md`.
- `tools/readme-shots/` — скрипт, который снимает скриншоты панели для README с демо-панели.
- `dotnet/protocol/` — контракт протокола нода ↔ сервер v2: JSON Schema, примеры, векторы криптографии (проверяют тесты hub в `dotnet/tests`).
- `plugins/aiflow/` — плагин, только тексты: без бинарника и скриптов, хуки и мониторы вызывают `aiflow` из PATH.
- `plugins/aiflow/agents/` — агенты: orchestrator, designer, planner, worker, session, explorer, researcher (`worker.md` встроен в приложение).
- `plugins/aiflow/skills/` — скиллы intake, discuss, resume, ui (`intake/SKILL.md` встроен в приложение).
- `plugins/aiflow/hooks/hooks.json`, `monitors/monitors.json`, `.mcp.json` — регистрация хуков, мониторов и MCP-сервера плагина.
- `docs/` — документация и скриншоты для README.

## Соглашения
- Тесты: из `dotnet/` — `dotnet test`. `tests/Aiflow.Testing` даёт подделки `claude` и `gh`, временный проект и
  часы; тест падает, если запустил бы настоящий `claude`, `gh` или `opencode`.
- Проверки: `dotnet format --verify-no-changes`, `dotnet build -warnaserror`. CI (`.github/workflows/dotnet.yml`)
  проверяет формат на Linux, гоняет сборку и тесты на Windows и Linux и сквозной тест `dotnet/e2e`; push в `master`
  ещё собирает и устанавливает пакеты приложения и публикует выпуск `<версия>` (тег и название — сама версия, как и тег образа hub).
- Интерфейс двуязычный (ru/en, `AIFLOW_LANG`): новые строки — через `L(ru, en)`. Исключение — справка CLI (`aiflow -h`, `aiflow <команда> -h`): только английский, без `L(ru, en)`.
- Проход очереди: местные события (конец хода сессии задачи, конец ревью, команды очереди) будят проект сразу через
  канал службы; периодический проход по `tick_seconds` остаётся только для опроса GitHub и времени.
- Публичный репозиторий: никаких личных путей, логинов и почт в файлах и коммитах.

## Внешние зависимости
- `gh` — PR, метки, CI. Без него проход очереди выполняет только команды очереди и падает с причиной.
- Все агентские CLI (`claude`, `opencode`, `codex`, `qwen`, `cursor`, `antigravity`, `pi` и др.) подключаются как
  CLI-плагины приложения (API 1.6–1.8, `dotnet/app-plugins/Cli*`), а пользовательские CLI (`custom-…`) — через
  `CustomSessionCli`. Встроенных интеграций CLI в ядре приложения нет; сохранённые без плагина `*_tool` или включённые
  `tools.<id>` получают строку `upgrade_prompt: true` в `get_tools` (без тихой установки).
- Сессии ведёт сам aiflow (`Aiflow.Tools/Sessions/`: `SessionClis`, `HostedSessions`, `HostedCli`, `PluginHolderCli`,
  `CustomSessionCli`; чтение логов — `HostedEvents`, `HostedEventReaders`, архивные читатели `LegacyEvents`,
  `Transcripts`, `OpencodeMessages`; ход пользовательского CLI — `aiflow agent-host <sid>`), запись сессии помнит свой
  CLI. Карта сессий строится из файлов, поэтому проход очереди идёт и без установленных CLI. Перед запуском
  координатора и сессий `PluginHolderCli.CheckLaunch` вызывает `cli.check_launch` (API 1.8), отличая недоверенную
  папку (`untrusted` → `NotTrustedError`, `home_trusted: false`) от отсутствующего или устаревшего CLI. Списки моделей
  кешируются по папке в `Aiflow.Service/Desktop/PluginCliModels` (`cli.models` с `work_folder`, TTL 600 с, таймаут >= 90 с).
- Ревьюер (`reviewer_tool`, `reviewer_model`) и проверка плана работают на любом CLI-плагине с флагом `SupportsReviews`
  или пользовательском CLI: либо как сессия держателя (`Queue/Review/Reviewer.Hosted.cs`, `PluginHolderCli.ReviewerLaunch`
  с `launch_fixed` и правами только на чтение; следующий раунд продолжает ту же сессию по `hosted_sid` из `reviewer.json`),
  либо как один неинтерактивный запуск только для чтения (`Queue/Review/OneShotCommand.cs`, `Reviewer.OneShot.cs`,
  например через `aiflow-holder once`). Свои инструкции проекта (`.opencode/aiflow-reviewer.md`,
  `.opencode/aiflow-plan-reviewer.md`) берутся из `origin/<base_branch>`, а правила проекта ревьюер читает оттуда же
  (`ReviewTexts.ProjectRules`). В панели ревьюер открывается чатом только для чтения; для внешнего терминала —
  `aiflow session-events <sid> --follow`. Тесты настоящие CLI не запускают.
- Управляемые сессии CLI-плагинов держит отдельная программа `aiflow-holder` (`holder/`, TypeScript на Bun, по одной на
  сессию, `HolderCli`). У неё два адаптера (`launch.harness`):
  - `adapter` (`holder/src/stdio.ts`, протокол `aiflow-adapter/1` по stdio) — для плагинов со своим адаптером
    (`CliClaude`, `CliOpencode`, `CliCodex`, `CliCursor`, `CliAntigravity`, `CliPi`);
  - `acp` (`holder/src/acp.ts`, декларативный `launch.acp`) — для стандартных ACP-CLI (`CliQwen` и др.).
  Держатель пишет единый лог событий `aiflow-events/1` (схема — `dotnet/protocol/session-events/`) и статус записи,
  принимает команды по каналу `aiflow-holder-<sid>` (сообщение, ответ на вопрос, прерывание, порог сжатия) и переживает
  перезапуск сервиса. Сервис запускает держателя напрямую (`DetachedProcess`), сам читает его вывод и пишет его в
  `service.log` с id сессии: других писателей у лога нет. Конец процесса он видит сразу: сессия, чей держатель не
  поднялся или умер посреди хода, тут же получает `failed` с кодом и последними строками, а очередь проекта — проход.
  Старт держателя сервис занимает заявкой `starting` в записи (`HolderStart`), а сообщения агенту лежат в `pending`, пока
  он их не примет. Дополнение к задаче ждёт в `queued` (`with_answer`) и уходит сразу после ответа (`Dispatcher.SyncHeld`).
  «Отправить сейчас» (`send_now`) снимает вопрос или прерывает ход. При лимите использования держатель возвращает
  сообщения в `pending` и пишет `limit_wait`; `WaitingMessages` поднимает сессию после сброса (до 3 попыток подряд).
  Сжатие контекста по порогу `window` (`session_window`), смена модели и effort между ходами (`session_model`,
  `session_models`), перевод чата в другой CLI (`ChatMove`, `Sessions/Handover.cs`), правка остановленного сообщения
  (`session_edit`, rewind или поправка), и закрытие по простою (`session_idle_minutes`) работают одинаково для всех
  плагинов через их capabilities в `CliRegistry`. Панель читает лог через `GET /api/session/<sid>/history` и `/api/live`
  (на хабе — `Aiflow.Web/Chats`, `panel/src/lib/hub-chats.ts`). Хуки — `aiflow hook <имя> --cli <tool>`
  (`Hooks/HookCommand.cs` через `CliRegistry` → `RunPluginHook`). Gemini CLI убран: сохранённое `gemini` — неизвестный CLI.
