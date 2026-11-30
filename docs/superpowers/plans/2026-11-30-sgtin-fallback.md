# Повторный поиск SGTIN — ExecPlan

План поддерживается согласно `.agent/PLANS.md`.

## Purpose / Big Picture

Пользователь вводит SGTIN без AI 01/21. Приложение сначала запрашивает исходный код; только явный errorCode=404 разрешает одну попытку с 01+GTIN+21+серия. Это работает для обычного и массового поиска, TXT/подготовленного импорта БД и дерева агрегации. Выгрузки содержат найденный КИ; исходный ввод сохраняется. Переключателей нет.

## Progress

- [x] (2026-11-30) Согласованы алгоритм, дерево и выгрузка найденных КИ.
- [x] (2026-11-30) Проверены текущие обработчики, потоковый reader, хранилища и контракт True API v733 §5.1.2; написаны первые тесты кандидата.
- [x] Общий buffered lookup, модели и представление.
- [x] Потоковое дерево, транзакционные сопоставления и миграция.
- [x] Полная проверка Release, Mock browser, документация и Graphify.

## Context and Orientation

Репозиторий — .NET 10 / Blazor, SQLite EF Core 10.0.11. Domain содержит DTO/порты; Application вызывает ITrueApiClient; Infrastructure хранит файлы и дерево. TrueApiCodeInfoHandler, TrueApiBulkCodeInfoHandler и BulkCodeJobProcessor получают buffered ответы. AggregationTreeJobProcessor использует ExecuteToStreamAsync и AggregationTreeResponseReader без материализации массивов детей. Все прежние незакоммиченные изменения принадлежат пользователю и сохраняются.

## Plan of Work

Добавить общий механизм поиска в Application и helper кандидата в MarkingCodeInput. Подключить только read-only поиск; создание документов, коррекция и СУЗ не меняются. Первичный запрос остаётся исходным после прежнего GS trimming. Кандидат: raw18..34, первые14 ASCII digits, серия4..20 из существующего допустимого алфавита. Уже нормализованные и bracketed/частичные AI не исправлять. Повторять только отдельные явные404, объединять запросы кандидатов, использовать успешный ответ по полному КИ из той же партии. Сохранять порядок и кратность исходных строк.

Добавить необязательный OriginalCode в результат и файловую запись. КИ результата/экспорта — найденный canonical. Показывать исходный ввод и отметку преобразования. Сохранять обе технические попытки с одним correlation ID и штатным маскированием.

В дереве сохранять job-scoped aliases исходного и найденного кода; публикация алиасов, узлов и рёбер атомарна. Aliases не являются рёбрами упаковок. Сходящиеся исходные SGTIN/полные КИ дают один узел. Сохранять streaming/spooling и ограничения памяти. Добавочная миграция проверяется на тестовой базе предыдущей схемы.

## Decision Log

2026-11-30: пользователь выбрал original-first lookup вместо переключателя; дополнительные запросы только после явного404, чтобы не изменять существующие табачные/упаковочные коды. Пользователь включил дерево и выбрал экспорт найденного КИ. Минимум исходной строки18 сохраняется по текущему transport contract; серия не фиксируется на13. Ошибки второй стадии не маскируются под404. Фоновая партия публикуется только после полного ответа; штатная пауза401/403 и retry429 остаются.

## Surprises & Discoveries

Reader дерева ранее объединял все ошибки в один NotFound и отвергал cis!=requestedCis. Для подтверждённого fallback требуется явное сопоставление и отдельное распознавание404. Bulk exports использовали requestedCis, поэтому сохранить только canonical в cis недостаточно.

## Concrete Steps

Из корня выполнить dotnet build src/CrptWorkbench.Web/CrptWorkbench.Web.csproj --no-restore -m:1 -p:UseSharedCompilation=false и dotnet build tests/CrptWorkbench.Tests/CrptWorkbench.Tests.csproj -c Release --no-restore -m:1 -p:UseSharedCompilation=false. Тесты запускать вне sandbox: dotnet test --project tests/CrptWorkbench.Tests/CrptWorkbench.Tests.csproj -c Release --no-build --no-ansi --no-progress --output Detailed. Затем Edge Mock browser suite из tests/browser и artifacts/graphify/graphify.cmd update . один раз.

## Validation and Acceptance

Проверить original success без retry, fallback success, double404, серии6/7/13/20, позиционные AI, GS, смешанные партии/дубли/порядок, ошибки/429/401/403/отмену, паузу/restart, полные выгрузки и owner/status filters. Дерево проверяет canonical merge, связь parent-child, migration/recovery и большие streaming ответы. Старые история и файлы читаются. Debug/Release builds требуют0 warnings/errors, полный suite0 failures/skips; Mock UI показывает отметку и canonical exports. Настоящие интеграции/рабочая база/установленная служба не используются.

## Idempotence and Recovery

Незавершённые партии возобновляются штатно; не публиковать промежуточный результат как окончательный404. Старые записи не переписываются. Миграция добавочная, только на изолированных тестовых базах. Коммиты и развёртывание не запрошены.

## Interfaces and Dependencies

ITrueApiClient transport contract неизменен. CodeInfoItem/BulkCodeEntry получают optional OriginalCode; IAggregationTreeRepository расширяется подготовкой aliases. Новых пакетов/endpoint/глобального кэша нет. Версия1.41.0.

## Outcomes & Retrospective

Реализован общий поиск, canonical exports, backward-compatible OriginalCode и транзакционные aliases дерева. Debug/Release builds:0 warnings/errors. Итоговый полный Release994/994,0failed/skipped,2m30.163s. Edge13/13 за1.2m; одно ObjectDisposedException при закрытии circuit Mercury требует отдельного разбора и не позволило заявить чистые клиентские логи. Graphify5065nodes/16878edges. Рабочая база/служба/реальныеинтеграции не менялись.

Revision 2026-11-30: создан исполняемый план после одобрения пользователем.
