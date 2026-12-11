# Каталог потоків розрахунку (integ-calc-pi-2 AC-S)

`Apply-CalcStreams.ps1 -Catalog <файл> -Database <база>` застосовує каталог потоків ідемпотентно за кодом
(`apply-streams.sql`). Повтор того самого каталогу — `Unchanged`; потік без джерела, сутності чи методології — `Skipped`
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
  "query": "SELECT … WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd"  // необовʼязково
} ] }
```

`query` — не рядок бази, а налаштування розгортання: скрипт друкує ключі `Secrets:PiSqlClient:<джерело>:Sql:CalcSubject:<код>`
(їх читає синк потоку) і з `-SettingsOut` пише фрагмент `appsettings`; без ключа синк бере
`SELECT * FROM <вʼюха> WHERE <rangeColumn> >= @PeriodStart …`.

⛔ Подія факела належить місяцю свого `StartTime`, як у legacy (рішення людини 11.12, ПОСТІЙНЕ): у потоках факелів
(INT і CONT) `dateColumn` і `rangeColumn` — `StartTime`, не `EndTime` (інакше подія 31.10 00:00 → 01.11 00:00 потрапляє в
листопад). Довідники as-of методологія читає на час події, як і раніше. Застосування каталогу оновлює й старі суб'єкти з тим
самим кодом (MERGE за `Code`), тож після нього перерахунок відкритих місяців виправляє розподіл.

Звʼязки потоків із проєктами скрипт не чіпає — їх веде адміністратор на екрані потоку. Після застосування —
`rpt.usp_GenerateCalcSubjectViews` для кожного потоку (вʼюхи `rpt.cs_<Code>`).
