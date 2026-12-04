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

## Чого ще немає

Екран редактора й переліку наборів, нічна звірка покриття періодів — наступні кроки плану. Приєднання (шапка документа,
шапка й таблиця дозволу, реєстр) у сервері є: опис джерела, вʼюха, перевірка, кратність; у редакторі їх ще немає.
Приєднання «інша таблиця документа», дозвіл «чинний на кінець місяця» й автоматичний вибір ключа дозволу — пізніше.
