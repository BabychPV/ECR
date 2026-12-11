# Примітки до оновлення: рядки потоків із дозволом і вʼюхи `rpt.cs_<Code>` для SSRS (зовнішні розрахунки, PR-2b)

Джерело рішень: рішення людини 10.12 (SSRS отримує РЯДКИ через `rpt.cs_<Code>`: вхід із PI + виходи методології +
дозвіл; шару агрегації немає; дозвіл TOx — прапорцем за правилом дозволу потоку, а не за NAE), дизайн
`integ-calc-universal-pi` §5.

## Зміни бази

**`17-rpt-datasets.sql`** (дописано в кінець; окремий файл означав би ще п'ять списків розгортання):

- вʼюха `rpt.v_CalcSubjectRow` — рядок потоку (`calc.CalcSubjectSourceRow`) + період і його стан + дозвіл. Дозвіл
  визначає ЛИШЕ конфігурація потоку: перше за `Ordinal` правило `calc.CalcSubjectPermitRule`, що збіглося зі значенням
  колонки форми рядка, дає поле-прапорець; вікно — `rpt.fn_PermitWindows(<тип дозволу потоку>, <прапорець>)` на дату
  рядка. Жодне правило / поза вікнами → `PermitLabel = 'Unknown permit'`, `PermitUnknown = 1` (рядок не губиться).
  Поточний прогін періоду — `CalculationRunId`.
- функція `rpt.fn_CalcSubjectPermitRule` (перше правило дозволу потоку, що збіглося) і вʼюха `rpt.v_CalcSubjectPermitWindow`
  (вікна дозволів раз на пару тип×прапорець) — спільні для `rpt.v_CalcSubjectRow` і `rpt.cs_*`; нових прав не потребують
  (SELECT — роль db_datareader / rpt_reader схеми rpt). Згенеровані `rpt.cs_*` позначено розширеною властивістю
  `Ecr_CalcSubjectId`: процедура прибирає лише свої вʼюхи (зміна коду потоку → стара вʼюха видаляється), чужі `rpt.cs_*` не чіпає.
- процедура `rpt.usp_GenerateCalcSubjectViews @CalcSubjectId int = NULL` (`EXECUTE AS OWNER`) — будує
  `rpt.cs_<Code>` (імʼя — `rpt.fn_SafeViewName(N'cs_' + Code)`: недозволені символи → «_», як шукає PR-3) строго за `calc.CalcSubjectViewColumn` (видимі, за `Ordinal`): службові `_RowKey`, `_PeriodKey`,
  `_PeriodStatus`, `_PermitId`, `ProjectId`, `ProjectCode`, далі вхід (ключ JSON без регістру), вихід поточного прогону,
  поле дозволу, службове поле. Колонка з невідомим джерелом чи дубль імені — пропуск із рядком `Warning`; без
  параметра — усі потоки й прибирання вʼюх зниклих. Викликається застосунком після збереження потоку і на старті.

Міграції в цій частині немає; скрипт ідемпотентний (`CREATE OR ALTER`).

**Нове право облікового запису служби** — видати після оновлення (повний скрипт прав — в інструкції встановлення):

```sql
GRANT EXECUTE ON OBJECT::rpt.usp_GenerateCalcSubjectViews TO [<SERVICE_ACCOUNT>];
```

`rpt.v_CalcSubjectRow` і `rpt.cs_*` читаються правом `db_datareader` (служба) і `SELECT ON SCHEMA::rpt` (`rpt_reader`,
SSRS) — нових прав на читання не треба.

## Ланцюг потоку

«Ланцюг» потоку (адміністрування → потоки) показує нові кроки: `permitMatched` / `permitUnknown` за полем-прапорцем
(порожній підпис — жодне правило не збіглося) і `reportView` — ім'я вʼюхи `rpt.cs_<Code>` або «не згенеровано».
Повтор генерації вручну: `EXEC rpt.usp_GenerateCalcSubjectViews;`.

## Міграція `CalcSubjectReferenceStreams`

- `calc.CalcSubject.MethodologyId` стає необовʼязковою (`NULL`) з перевіркою `CK_CalcSubject_Methodology`
  (`MethodologyId IS NOT NULL OR SourceEntityId IS NOT NULL`): потік без методології — **довідковий** (наприклад, ліміти
  TOX): синк пише його рядки й знімає брудні періоди без прогону; прогін відмовляє `err.ECR-CALC-0409.calcSubjectReference`;
  інші методології читають рядки функцією `STREAMVALUE` (зміна рядків робить залежні відкриті періоди застарілими, погоджені
  лише позначаються). Наявні суб'єкти не змінюються (у всіх методологія є).
- `calc.CalcSubjectSourceRow.LocalDate date NULL` — місцевий день рядка (дата рядка або день події в поясі проєкту);
  за ним `rpt.v_CalcSubjectRow` / `rpt.cs_*` зіставляють вікно дозволу (подія 31.03 20:00 UTC у UTC+5 — це 01.04).
  Рядки, записані до міграції, мають `NULL` і зіставляються за UTC-датою, доки синк не перепише рядок (зміна значень).
- Нових прав не потрібно (`db_datareader` / `db_datawriter` служби покривають колонку).
