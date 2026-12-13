# Каталог потоків розрахунку (integ-calc-pi-2 AC-S)

`Apply-CalcStreams.ps1 -Catalog <файл> -Database <база> [-Mode Shadow|Switch]` застосовує каталог потоків ідемпотентно за
кодом (`apply-streams.sql`). Повтор того самого каталогу — `Unchanged`; потік без джерела, сутності чи методології — `Skipped`
з причиною (код виходу 2).

**Чому не сід:** каталог — конфігурація замовника (вʼюхи AF, локації, прапорці дозволів, тексти RTQP), а файли сіду
(`Sql/seed/features/*.sql`) — лише тексти інтерфейсу (`SeedSplitLayoutTests`); справжній каталог, як і
`flert-subjects.json` (рішення людини 10.12), живе поза git, у git — вигаданий `example/streams.json`.

## Формат

```jsonc
{ "streams": [ {
  "code": "…", "name": "…",
  "dataSource": "<ext.DataSource.Code>", "sourceEntity": "<ext.SourceEntity.Code у джерелі>",
  "methodology": "<calc.Methodology.Code>" | null,          // null — довідковий потік (після міграції CalcSubjectReferenceStreams)
  "grain": "Event|Day|Month", "keyColumns": ["…"], "dateColumn": "…", "eventIdColumn": "…",
  "modifiedColumn": "…", "rangeColumn": "…", "scheduleCron": null, "isActive": true,
  "permitFormColumn": "…", "permitTypeCode": "…",
  "unpack": { "kind": "None|SplitSlots", "columnPattern": "A*", "separator": ";", "dropWithoutSeparator": true, "keySlots": "…" },
  "slots": [ { "name": "…", "dataType": "Text|Number|Date" } ],
  "rowMethodologies": [ { "column": "…", "op": "Equals|StartsWith|Contains|IsEmpty|Any", "value": "…", "methodology": "<код>" } ],
  "permitRules": [ { "op": "…", "value": "…", "flag": "<Bool-поле шапки дозволу>" } ],   // перше за порядком, що збіглося
  "viewColumns": [ { "kind": "Input|Output|Permit|Service", "source": "…", "name": "…", "dataType": "…", "visible": true } ],
  "query": "SELECT … WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd",  // необовʼязково; немає — типовий запит вʼюхи
  "projects": [ { "code": "<doc.Project.Code>", "offsetBeforeDays": 0, "offsetAfterDays": 0,
                  "filters": [ { "column": "…", "op": "…", "value": "…" } ] } ]   // необовʼязково; немає ключа — звʼязки не чіпає
} ] }
```

✎ fx-calc-streams-live-ready (AC-1): `query` — частина визначення потоку: пишеться в `calc.CalcSubject.SourceQuery` і
редагується на екрані «Зовнішні розрахунки» (поле «Запит потоку»). Синк читає ним і рядки, і ID-звірку (AC-2: той самий
набір вʼюх, фільтрів і псевдонімів, ID — колонка `eventIdColumn` результату запиту). Запит мусить мати `@PeriodStart` і
`@PeriodEnd`; `@Modified` (водяний знак) — необовʼязково. Ключ `Secrets:PiSqlClient:<джерело>:Sql:CalcSubject:<код>` лишився
лише ПЕРЕВИЗНАЧЕННЯМ (має перевагу над запитом у базі); без запиту і без ключа — `SELECT * FROM <вʼюха> WHERE <rangeColumn> …`.

**Режими (AC-3, DESIGN §8):**
- `Shadow` (типово) — наявний суб'єкт із тим самим кодом, що НЕ є потоком (старий розрахунок із запитом на кожен прогін, як
  живі `FLERT_*` 11–15), не чіпається: потік пишеться тіньовим суб'єктом `<код>_PI` (назва з позначкою «PI shadow») і
  рахується з PI паралельно — звітні набори й SSRS і далі читають старий. Тінь (`X_PI`, доки існує `X`) НЕ йде у звіти:
  її немає в `rpt.v_FlaringResults`, експорті «Факели», `rpt.v_CalcSubjectRow`, `rpt.cs_*` і джерелах звітних наборів, а
  погодити її період не можна; звіряти — на екрані «Зовнішні розрахунки» (вкладка «Періоди й рядки»). Код `X_PI` при
  наявному `X` каталог власним потоком не займає (пропуск із причиною). Тінь бере `SourceProjectId` старого суб'єкта
  (проєкт `DOCVALUE`, напр. HSE400 для FG); порожній проєкт уже записаної тіні заповнює повторне застосування. Запуск
читає проєкт `DOCVALUE` із записів на рік (`calc.CalcSubjectSourceProject`) — тінь бере й записи років старого суб'єкта. Запит
  потоку має віддавати ті поля, які читає методологія (`row.<поле>`), з тими самими іменами й типами, що й старий запит.
- `Switch` — **окремий крок лише після зеленої звірки паритету** (`tools/calc-parity.ps1`): потік пишеться під своїм кодом
  (старий суб'єкт стає потоком, його `SourceQuery` замінюється запитом каталогу), тіньовий `<код>_PI` вимикається.
- Звʼязки з проєктами (`projects`) застосовуються до цілі запису; без звʼязку потік нічого не читає («linked to no project»).

⛔ Подія факела належить місяцю свого `StartTime`, як у legacy (рішення людини 11.12, ПОСТІЙНЕ): у потоках факелів
(INT і CONT) `dateColumn` і `rangeColumn` — `StartTime`, не `EndTime` (інакше подія 31.10 00:00 → 01.11 00:00 потрапляє в
листопад). Довідники as-of методологія читає на час події, як і раніше. Тіньовий потік (`Shadow`) рахує
місяць за `StartTime` одразу; старий суб'єкт із тим самим кодом оновлюється лише кроком `Switch` (MERGE за `Code`), і після
нього перерахунок відкритих місяців (крім погоджених) виправляє розподіл.

Без ключа `projects` звʼязки потоку з проєктами скрипт не чіпає — їх веде адміністратор на екрані потоку. Після
застосування — `rpt.usp_GenerateCalcSubjectViews` для кожного потоку (вʼюхи `rpt.cs_<Code>`).

## Перед-перевірка правила «один потік — один об'єкт» (project-window, етап 4)

`precheck-stream-enforcement.sql` — звіт **лише для читання** перед увімкненням `doc.Project.StreamEnforcement = 1`:

```
sqlcmd -S <сервер> -E -d <база> -I -b -f i:65001 -i tools/calc-streams/precheck-stream-enforcement.sql
```

1. пари проєктів одного потоку (крім довідкових — без методології), чиї дати `PeriodStart…PeriodEnd` перетинаються або
   які стоять у різних часових поясах;
2. проєкти з прив'язками й кількість порушень (`Violations = 0` — правило можна вмикати);
3. прив'язки із заповненим фільтром об'єкта (`calc.CalcSubjectProjectFilter`, рішення 13-A — фільтр буде прибрано);
4. місяці зі збереженими рядками потоку без єдиного проєкту-власника (`calc.fn_StreamOwner` = `NULL`).

Правило при записі потоку на екрані (`CalcSubjectStreamService`) діє лише для пар, де хоча б один проєкт має
`StreamEnforcement = 1`. `apply-streams.sql` (каталог) перевіряє те саме: потік, серед проєктів прив'язок якого (з
`"projects"` каталогу, а без цього ключа — чинних) є така пара з перетином дат або в різних поясах, пропускається з
причиною (`projects A and B have overlapping dates…` / `…are in different time zones…`); довідкові потоки (без
методології потоку й без методологій у правилах рядка) — без перевірки.
