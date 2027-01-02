# Примітки до оновлення: звітні набори (`rpt.ds_<Код>`), етап 1 — сервер

Джерело рішень: `docs/design/report-datasets/PLAN.md` (варіант В), контракт — `docs/build/02-contracts.md`, розділ
«Звітні набори». Екрана редактора в цьому оновленні немає: набір заводять файлом опису через API.

## Що це

Звітний набір — вʼюха `rpt.ds_<Код>` зі сталим переліком і типами колонок, яку читає зовнішній звіт (SSRS). Вона зібрана
з таблиць шаблону, структура яких змінюється між версіями: «стара таблиця до місяця X, нова — з місяця X». Звіт читає
одну вʼюху й не знає, що таблиць було дві.

Набір рядків не зберігає і нічого не пише в документи (`doc.*`) чи архів (`arc.*`): це лише опис у `cfg.*` і вʼюха
поверх стабільних вʼюх таблиць (`rpt.v_<Шаблон>_<Аркуш>_<Таблиця>`).

## Зміни бази

**Міграція `RDS01ReportDatasets`** — пʼять нових таблиць: `cfg.ReportDataset`, `cfg.ReportDatasetRevision`,
`cfg.ReportDatasetColumn`, `cfg.ReportDatasetSource`, `cfg.ReportDatasetMap`. Наявних таблиць міграція не чіпає.

**Новий скрипт `17-rpt-datasets.sql`** (виконується після `05-rpt-views.sql`; порядок у `tools/deploy-ecr.ps1` та
інструкції встановлення оновлено): функція `rpt.fn_DatasetSourceView`, тригери незмінності опублікованої редакції,
процедури `rpt.usp_GenerateDatasetViews`, `rpt.usp_DescribeDatasetSource`, `rpt.usp_PreviewDataset`,
`rpt.usp_DatasetViewState`, `rpt.usp_DatasetOutOfRangeRows`, `rpt.usp_GenerateRegistryViews` (широкі вʼюхи типів
дозволів `rpt.pt_<Тип>`, `rpt.pt_<Тип>_<Таблиця>` і реєстрів `rpt.reg_<Код>` — рядок на запис, колонка на поле; будуються
фоновою задачею вʼюх після оновлення), `rpt.usp_GenerateHeaderViews` (вʼюхи шапки документа `rpt.hdr_<Шаблон>` — рядок на
документ, колонка на поле шапки), `rpt.usp_DescribeDatasetJoin` (колонки вʼюхи приєднання для редактора),
`rpt.usp_CheckDatasetJoin` (кратність приєднання: рядків джерела, без пари, розмножених), довідкова вʼюха
`rpt.v_DatasetColumn`. Скрипт ідемпотентний і сумісний із SQL Server 2016.

**Нові права облікового запису служби** — видати після оновлення (повний скрипт прав — в інструкції встановлення):

```sql
GRANT EXECUTE ON OBJECT::rpt.usp_GenerateDatasetViews TO [<SERVICE_ACCOUNT>];
GRANT EXECUTE ON OBJECT::rpt.usp_DescribeDatasetSource TO [<SERVICE_ACCOUNT>];
GRANT EXECUTE ON OBJECT::rpt.usp_PreviewDataset TO [<SERVICE_ACCOUNT>];
GRANT EXECUTE ON OBJECT::rpt.usp_DatasetViewState TO [<SERVICE_ACCOUNT>];
GRANT EXECUTE ON OBJECT::rpt.usp_DatasetOutOfRangeRows TO [<SERVICE_ACCOUNT>];
GRANT EXECUTE ON OBJECT::rpt.usp_GenerateRegistryViews TO [<SERVICE_ACCOUNT>];
GRANT EXECUTE ON OBJECT::rpt.usp_GenerateHeaderViews TO [<SERVICE_ACCOUNT>];
GRANT EXECUTE ON OBJECT::rpt.usp_DescribeDatasetJoin TO [<SERVICE_ACCOUNT>];
GRANT EXECUTE ON OBJECT::rpt.usp_CheckDatasetJoin TO [<SERVICE_ACCOUNT>];
```

Усі чотири процедури — `WITH EXECUTE AS OWNER`: прав на DDL служба не отримує. Обліковому запису, яким звіти (SSRS)
читають `rpt.v_*`, потрібне те саме право читання й на `rpt.ds_*`: якщо `SELECT` видано на схему `rpt` або через
`db_datareader` — додаткових дій немає; якщо на окремі вʼюхи — видати `SELECT` на кожен набір, який читає звіт.

## Права користувачів

Чотири нові права групи `ReportDataset`, усі глобальні (опис набору спільний для проєктів):

| Право | Що дозволяє |
|---|---|
| `ReportDataset.View` | перелік наборів, опис, перевірка, історія редакцій, експорт опису |
| `ReportDataset.Edit` | створити набір, зберегти чернетку |
| `ReportDataset.Publish` | опублікувати редакцію — змінює вʼюху, яку читають звіти |
| `ReportDataset.PreviewData` | переглянути рядки набору |

`ReportDataset.PreviewData` — **небезпечне**: перегляд показує рядки даних незалежно від прав на окремі документи.
Жодній ролі воно не видане (шаблон «усі права» адміністратора його не охоплює), видається свідомо. Перегляд вимагає
обрати проєкт, і кожен перегляд записується в журнал безпеки (`ReportDatasetPreviewed`).

## Поведінка, про яку варто знати

- **Опублікована редакція незмінна.** Правка — нова чернетка й нова публікація з причиною. Прибрати колонку чи звузити її
  тип у новій редакції не можна: звіт, що читає набір, зламався б.
- **Вʼюха зʼявляється після публікації**, а далі перебудовується фоновою задачею вʼюх (після публікації версії шаблону
  і на старті). Якщо опис не збирається (таблиці джерела ще немає, колонку прибрали) — вʼюха лишається ПОПЕРЕДНЬОЮ,
  причина — у відповіді публікації та в журналі застосунку (Warning `ReportViewsJob`).
- **Картка `reportdatasets` на сторінці стану** (`/health/ready`) жовта, коли опублікована редакція набору не має своєї
  вʼюхи: вʼюхи немає, вона від попередньої редакції або імʼя зайняте чужим обʼєктом. Картка називає набори.
- **Імʼя зайняте.** Обʼєкт `rpt.ds_<Код>`, якого генератор не створював, він не чіпає (результат `Blocked`).
- **Ручний повтор:** `EXEC rpt.usp_GenerateDatasetViews;` — результат: рядок на набір (`ViewName`, `Action`, `Warning`).

## Доповнення 05.12: дозвіл у часі, «факт за дозволом», редактор

- **Міграція `RDS02PermitFactShape`** розширює перевірку `CK_ReportDatasetSource_Shape` значенням `2`. Даних не чіпає.
- **Нова форма джерела «факт за дозволом»** — вʼюха `rpt.<вʼюха таблиці>_p` поверх `rpt.v_DocumentCellsByPermit`: рядок
  на числову клітинку й дозвіл, місяць, поділений між дозволами, — рядок на частину. Будує її
  `rpt.usp_GeneratePermitFactView`; викликають її лише `rpt.usp_DescribeDatasetSource` і
  `rpt.usp_GenerateDatasetViews` (обидві `EXECUTE AS OWNER`), тож **нових прав обліковому запису служби не треба**.
  Обсяги на великих документах не міряно: перед звітом на такій формі варто подивитись час запиту.
- **Ключ дозволу «чинний на кінець місяця»** (`asOf: "periodEnd"` у ключі приєднання дозволу): набір бере дозвіл,
  чинний в останній день місяця рядка (`doc.PermitSegment`), а не той, що записаний у рядку. Старі описи без `asOf`
  працюють як раніше.
- **Редактор:** смуга часу джерел; у матриці — кілька клітинок (Shift / Ctrl + клік), Ctrl+C / Ctrl+V відповідностей,
  Delete, перетягування рядка. Тексти — `seed/features/RDS-report-datasets-as-of.sql` (en / ru / kz, нові ключі).

Правила режиму «чинний на кінець місяця» (перевірка опису їх тримає, редактор не дає поставити інакше):

- режим ставиться лише на ключ самого дозволу (`_EntryId` чи `_PermitId`); на ключі речовини чи іншої колонки таблиці
  дозволу — помилка `rds.check.joinKeyAsOf`;
- у джерелі «факт за дозволом» режим заборонено (`rds.check.joinKeyAsOfFact`): факт уже розкладає клітинку за дозволом на
  дату, режим переписав би частини поділеного місяця на один дозвіл;
- у джерелі «місяць — рядок» дата береться з місяця рядка; до першої зміни в історії діє дозвіл, записаний у рядку.

Швидкість: вʼюха `_p` бере службові колонки рядка одним зʼєднанням наборів за рядком (пошук на рядок лишився тільки для
клітинки, чийого рядка немає у вʼюсі таблиці); базовий дозвіл для «місяць — рядок» — так само одним зʼєднанням. Замір на
копії даних Land (05.12, найбільша таблиця, 22,8 тис. рядків, вʼюха таблиці зʼєднана сама з собою тією самою формою
запиту): 1,5 с; попередній пошук на кожен рядок — 2 тис. рядків за 3,3 с. На базі з реальною історією дозволів замір ще
не робився — такої бази локально немає.

Видалення: прибране джерело знімає виділення в матриці й вибір на шкалі; зниклий запис дозволу чи зміна історії
(`doc.PermitSegment`) дають порожні колонки приєднання або дозвіл «як записано», а не помилку вʼюхи.

Швидкість вводу в редакторі (05.12, знайдено на стенді): у наборі на дві сотні колонок кожне натискання клавіші в
будь-якому полі перемальовувало всю матрицю й список колонок редактора клітинки. Тепер поле оновлюється одразу, матриця —
слідом; рядок матриці й редактор клітинки малюються лише коли змінилися їхні власні дані. Замір на наборі з 232 колонок
(збірка для розробки, чистий час скрипта на одне натискання): поля набору й джерела — з ≈ 500 мс до ≈ 25 мс, код нової
колонки — до ≈ 6 мс, стрілки по клітинках — зі ≈ 150 мс до менш ніж 50 мс, поля діалогу приєднань — зі ≈ 100 до ≈ 50 мс.

## Доповнення (lane integ-b47-rds): видалення й архів наборів, виправлення за тестом 05.12

- **Нове право служби — видати після оновлення** (повний скрипт прав — `docs/build/11-install-guide.md`, п. 4):

  ```sql
  GRANT EXECUTE ON OBJECT::rpt.usp_ArchiveDataset TO [<SERVICE_ACCOUNT>];
  ```

  Процедура `rpt.usp_ArchiveDataset` — `WITH EXECUTE AS OWNER` (`17-rpt-datasets.sql`, ідемпотентна). Міграції немає: архів —
  `cfg.ReportDataset.IsActive = 0`.
- **Видалити набір, який ніколи не публікувався:** `DELETE /api/v1/report-datasets/{id}` (право `ReportDataset.Edit`) —
  зникають чернетка, колонки, джерела, мапінг і сам набір. Опублікований набір — `409` (`ECR-RDS-0409`, `published`).
- **Архівувати опублікований:** `POST /api/v1/report-datasets/{id}/archive` з причиною. Вʼюха `rpt.ds_<Код>` прибирається,
  редакції й журнал лишаються, код не віддається новому набору. Якщо вʼюху читає інший обʼєкт бази
  (`sys.sql_expression_dependencies`: вʼюха, процедура чи функція звіту) — `409` (`inUse`) зі списком `dependants`, нічого не
  змінюється. Архівний набір не редагується й не публікується; у переліку його ховає фільтр «Архівні» (`?includeArchived=true`).
- **«Рядок немісячних колонок» (`_Month = 0`) у наборі «місяць — рядок».** Службове значення `@Month` для такого рядка
  тепер `0`, а не місяць періоду: у річному документі (період 202601) рядок річних колонок дублював місяць 1. Річні значення
  не множаться на місяці: рядок `_Month = 0` лишається окремим «відром» (рішення за дизайном `05-rpt-views.sql`: сума по
  вʼюсі `_m` не подвоює річних значень). Вʼюхи наборів перегенеруються самі (текст вʼюхи змінився).
- **Хибне «колонки немає в останній версії шаблону»** для місячної родини `<Код>_M01…_M12` у джерелі «місяць — рядок»: тепер
  родина враховується.

## Чого ще немає

Екран редактора й переліку наборів, нічна звірка покриття періодів — наступні кроки плану. Приєднання (шапка документа,
шапка й таблиця дозволу, реєстр) у сервері є: опис джерела, вʼюха, перевірка, кратність; у редакторі їх ще немає.
Приєднання «інша таблиця документа», дозвіл «чинний на кінець місяця» й автоматичний вибір ключа дозволу — пізніше.

## A year sheet in the "Table rows" form: one row a year

- A table of a year sheet gave its rows twelve times, once for each month, so a sum in a report was twelve times too large. Now it gives one
  row a year, with the first period of the year as its `_PeriodKey`; a copy of a sheet has numbers of its own in every month and keeps them all.
  "Rows by month" was right before and does not change; monthly templates and the
  views `rpt.v_*` do not change either. The views `rpt.ds_*` are rebuilt by themselves.
- Each month column of the year row comes from its own month and the shared columns from the month that keeps them. `_RecalculatedAfterSubmission`
  is 1 when any month with a value was recalculated; a permit "in force at the end of the period" is that of the last month with a value.
- `_Status` of the year row is the lowest status of all months that give it a value: approved (2) only when all of them are. A value entered for
  a month without a table counts for the month whose row keeps it, a calculated total of the year for every month of the table with a value, and
  a column from another table of the document for the months of that table.
- A month whose table was not opened yet has its entered values, if there are any, but no calculated ones.
- A published data set whose bounds lie inside a year keeps its old view when its template becomes a year sheet, and the state of the view says
  to set the bounds from January to December. Without this the year would have disappeared from the report.
- A filter by period (`_PeriodKey BETWEEN 202601 AND 202612`) or by year is applied before the tables are read, also without a project: the
  other years cost nothing.
- ⚠ A report that filters such a data set by one month finds nothing for the other months. Take "Rows by month" for it, if that form splits the months of the table. The check of a data
  set refuses bounds inside a year for such a table, and the preview says the same.

## Report views that are being rebuilt (F336)

After a publication, a move to another version and an update of the program the report views are built again in the background. Until this
ends, new documents may be missing in reports. The page of the report datasets, the preview and `/health/ready` (`reportdatasets`) now say so,
with the time it began. If the rebuild failed, was cancelled or its process was killed, they say that it did not finish; the page Jobs has the
reason and the restart, and the next start of the program builds what is missing. The views that reports read and the datasets are built first,
the views of older template versions last. The job writes how long each step took: `ReportViewsJob: template10: stable views took 41.0 s.`

No new rights: the new function `rpt.fn_ReportViewRebuilds` is read through `db_datareader`. SSRS views are not changed.

## Sources that start from a permit, a registry or the gas composition (F399, portion 1)

- The description of a dataset can keep four more kinds of source: a permit, a table of a permit, a registry, and the gas composition by flow,
  variant or component. They are kept by codes, exported and read from a file with the rest.
- Two things are always asked and never guessed: what to do with drafts, and what to do with rows not in force (and on which day). A draft of a
  dataset may wait for the answers; the check says which one is missing.
- Such rows have no month and no project. Bounds of months on them are refused when the dataset is saved or read from a file, because the rows would
  vanish without a word.
- A dataset that starts from a permit can be published and previewed: one row is one permit of the chosen type, with the fields of its header, whether
  it is a draft, and its days in force. Drafts and permits not in force come or not as the author said; the day is today by the clock of the database
  server, one date, or any day of a range. A permit is in force from its first day up to, and not on, the day kept as its end. Deleted permits
  never come. The preview shows these rows whatever months are chosen. If a source shows drafts, the check and the publication warn that every reader
  of the reports will see them. The column `_PermitStatus` of the view is `Draft`, `NotStarted`, `Active` or `Expired` on the
  day the source asks about (today if none). For a range, a permit has expired if it ended by its first day and has not started if it begins after its
  last. The end is the earlier of the end of validity and the actual end, as in the list of permits; the list shows a permit that has not started as
  `Active`. "Only those in force" looks at the end of validity alone, as the calculations do, so a permit with an earlier actual end comes as `Expired`. The names in every
  language are in `rpt.v_StateName`, kind `Permit`. Only datasets with such a source have the column. The journal of publications keeps which sources show drafts or permits not in force.
  To check, preview or publish such a dataset a person must be able to view the permits of that type.
- Before a field of a registry is retired, the published datasets that take it from a permit or from a table of a permit are named too, not only those that join the registry.
- A source can start from a table of a permit, a registry or a level of the gas composition too, and the editor offers them all. For the gas composition
  one row is one flow, one variant or one component; its registries are found by their roles, so their codes don't matter, and the rows come from the
  tables of the composition. To check, preview or publish such a dataset a person must be able to view the registry of that level. Datasets and files made
  before are not changed.
- On the left of "New source" and "New dataset" is everything a source can start from, with a search by name and code: the tables of
  documents, permits with their tables, registries, the levels of the gas composition and external calculations. The heading says what one
  row is. An author who may not read one of the lists types the code on the right, as before.
- **Migration `RDS04DatasetBases`** adds the column `cfg.ReportDatasetSource.BaseJson` and widens the checks of the table; no row is changed. The way back
  refuses while a dataset has such a source and names the datasets.
