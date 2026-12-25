# Звітні набори з мапінгом (варіант В) — план змін, редакція 2

Статус: **план на рішення людини**, код не писався. 03.12.2026.
Основа: код гілки `lane/integ-b2-frommonth`, історія `main` до вирізання зрізів (`eb40d9ac4^`).
Редакція 2 додає: продуктивність (розд. 5), гнучкість інтерфейсу (розд. 7), розклад на гілки (розд. 10).

---

## 1. Проблема і мета

SSRS читає в'юхи `rpt.v_<Шаблон>_<Аркуш>_<Таблиця>`, назви й колонки яких походять від кодів шаблону. Стабільна в'юха зшиває версії лише в межах одного коду таблиці; псевдоніми є тільки для колонок (`cfg.ColumnRename`). Тому:

- нова таблиця замість старої (інший код, аркуш чи форма) дає окрему в'юху — звіт розщеплюється;
- межу «до липня стара, з липня нова» нема де записати, крім запиту кожного звіту;
- система не знає, які звіти від чого залежать, і при публікації версії шаблону мовчить.

**Мета:** SSRS прив'язується до іменованого набору з власними колонками. Як зібрати набір із таблиць різних версій — описано даними в системі.

**Не мета:** рахувати, групувати, зберігати рядки звіту, показувати звіт у застосунку.

## 2. Опорні рішення

| Рішення | Чому |
|---|---|
| Набір — **в'юха**, не збережені рядки | Рішення людини 24.11. Збережені рядки тягнуть синхронізацію зі статусами, застарівання, замки, зберігання. |
| Джерело — наявні **стабільні в'юхи** та їхні `_m` | Архів, статуси, копії аркушів, маршрутизація місяців, псевдоніми колонок уже там. |
| Перетворення — **закритий перелік видів**, не мова виразів | Мову `Report` вирізали. Перелік розширюється новим видом, а не синтаксисом. |
| В'юхи наборів — у схемі `rpt`, префікс `ds_` | `rpt_reader` уже має `SELECT` на схему: нових прав SSRS не треба. |
| Контракт набору лише розширюється; кожна колонка з **явним приведенням типу** | D-53. Тип колонки набору не «попливе», якщо джерело змінить тип. |
| Посилання на шаблон — кодами | Опис переноситься між базами, як пакет шаблону. |
| Архів лише читається | У `arc.*` і `doc.*` новий шар нічого не пише. |

## 3. Модель даних

Схема `cfg`, одна міграція EF.

**`ReportDataset`** — набір.
`Id`, `Code` (унікальний, `[A-Za-z0-9_]`, ≤ 100), `NameL10n`, `DescriptionL10n`, `Consumer` (хто читає: назва звіту, вільний текст), `IsActive`. Не видаляється.

**`ReportDatasetRevision`** — редакція опису.
`Id`, `DatasetId`, `Revision`, `Status` (чернетка / опублікована / замінена), `PublishedAt`, `PublishedByUserId`, `PublishReason`, `RowVersion`. Опублікована незмінна (застосунок + тригер, як у версії шаблону). Діє остання опублікована. Чернетка одна на набір.

**`ReportDatasetColumn`** — колонка набору.
`RevisionId`, `Ordinal`, `Code`, `Kind` (текст / число / дата / так-ні), `NameL10n`, `Note`.

**`ReportDatasetSource`** — джерело.
`RevisionId`, `Ordinal`, `Label`, `TemplateCode`, `SheetCode`, `TableCode`, `Shape` (широка / місяць-рядок), `FromYearMonth`, `ToYearMonth`, `TemplateVersions` (необов'язковий перелік), `RowFilterJson` (етап 2: простий відбір рядків).

**`ReportDatasetMap`** — відповідність «джерело × колонка».
`SourceId`, `ColumnId`, `Kind`, `ArgsJson`.

Види перетворень (`Kind`):

| Вид | Що робить | Етап |
|---|---|---|
| колонка | бере колонку джерела (включно із супутниками `_Text` / `_Id`) | 1 |
| константа | однакове значення для всіх рядків джерела | 1 |
| порожньо | `NULL` потрібного типу | 1 |
| перша непорожня | з кількох колонок джерела | 2 |
| службове значення | рік, місяць, код проєкту як колонка набору | 2 |

Відбір рядків (етап 2): «колонка = значення», «колонка в переліку», «колонка не порожня». Потрібен, коли з таблиці береться лише один тип рядків.

## 4. Згенерована в'юха і генератор

### 4.1 Форма `rpt.ds_<Код>`

`UNION ALL` гілок, по одній на джерело. Порядок колонок:

1. службові, як у стабільній в'юсі: `_ProjectId`, `_ProjectCode`, `_DocumentId`, `_DocumentKey`, `_PeriodKey`, `_Month`, `_Status`, `_RowId`, `_RowKey`, `_RowOrdinal`, `_TemplateVersion`, `_SheetCopyOrdinal`, `_SheetDisplayName`, `_IsArchived`, `_WorkflowMode`, `_RecalculatedAfterSubmission`;
2. нові службові: `_SourceOrdinal` (номер гілки), `_SourceTemplate`, `_SourceTable`;
3. колонки набору за `Ordinal`, кожна — `CAST` до оголошеного типу.

Довідкова в'юха `rpt.v_DatasetColumn` (набір, код колонки, тип, назви мовами) — щоб звіт міг брати підписи колонок із системи.

### 4.2 Межа джерела

- Широке джерело: `_PeriodKey BETWEEN від AND до`.
- Джерело «місяць-рядок»: умова за роком і `_Month` **плюс** умова на діапазон `_PeriodKey` року. Друга потрібна для швидкості (розд. 5), перша — для точності.
- Рядок `_Month = 0` (немісячні колонки) належить джерелу, якщо рік входить у межу.

### 4.3 Процедура `rpt.usp_GenerateDatasetViews @DatasetId = NULL`

За зразком `rpt.usp_GenerateStableViews`:
- `EXECUTE AS OWNER` — застосунок DDL не виконує (D-66);
- текст — чиста функція опису; однаковий не переписується; відбиток для пропуску на старті;
- замок на набір, межа очікування блокування схеми (5 с), повторюваний збій → відкладена задача;
- джерела або колонки немає в базі → **в'юха лишається попередньою**, помилка на картці стану. `NULL` замість даних мовчки не підставляється.

Допоміжні процедури (теж `EXECUTE AS OWNER`): `rpt.usp_DescribeDatasetSource` (колонки стабільної в'юхи з типами — для редактора) і `rpt.usp_PreviewDataset` (перші N рядків чернетки без створення в'юхи).

Виклик: з `ReportViewsJob` після стабільних в'юх і після публікації редакції набору.

## 5. Продуктивність

### 5.1 Звідки береться ціна

Стабільна в'юха — це дві гілки (гаряча й архівна), кожна читає `doc.TableInstance` за переліком таблиць і одним проходом збирає значення рядка з `doc.CellValue` (пошук за `PeriodKey, TableRowId`). В'юха `_m` читає широку й розгортає кожен рядок у 12–13.

Отже ціна набору ≈ сума цін його джерел. Власної роботи шар не додає, якщо фільтри доходять до джерел. Усе нижче — про те, щоб вони доходили.

### 5.2 Що закладено в генератор

| Прийом | Ефект |
|---|---|
| Межа кожної гілки — літералами по `_PeriodKey` | Запит звіту за періодом поза межею гілки не читає її зовсім. |
| Для «місяць-рядок» додаткова умова на діапазон `_PeriodKey` | Умова за `_Month` сама до таблиць не доходить; діапазон року відсікає розділи. |
| `_ProjectId`, `_ProjectCode`, `_PeriodKey`, `_Status`, `_IsArchived` — без обгорток | Фільтри звіту за ними проштовхуються крізь `UNION ALL`. |
| `_SourceOrdinal` — константа гілки | Звіт може взяти одну гілку без читання решти. |
| У гілці лише замаплені колонки | Незамаплені вирази оптимізатор відкидає. |
| `CAST` лише там, де тип справді інший | Без зайвих перетворень на кожен рядок. |
| Жодних `DISTINCT`, сортувань, з'єднань між гілками | План — проста конкатенація. |

### 5.3 Межі, які ставимо

- Джерел на набір: попередження з 6, відмова з 12 (налаштовується).
- Колонок набору: до 250.
- Генерація всіх наборів на старті — лише якщо змінився відбиток.
- Покриття рахується тільки по `cfg.*` (без читання даних) — публікацію версії шаблону не сповільнює.
- Перевірка «рядки поза межею» читає дані, тому йде окремою нічною задачею й на вимогу, не при публікації.

### 5.4 Що і як міряємо (етап 0, до розробки)

На копії з обсягом Land (6 документів, ~850 тис. значень), набір із двох джерел:

| Запит | Очікування |
|---|---|
| один проєкт, один місяць | не більше ×1,2 читань проти прямої в'юхи |
| один проєкт, рік | не більше суми двох прямих в'юх |
| місяць поза межею одного джерела | гілка цього джерела — 0 читань |
| без фільтра | довідково; у звітах забороняємо порадою |

Якщо очікування не справджуються — зупиняємось і переглядаємо форму до етапу 1.

### 5.5 Сторож і запасний хід

- Тест обсягу для набору за зразком наявного для `rpt` (план і стеля читань) — щоб пізніша правка стабільних в'юх не зламала проштовхування фільтрів.
- Якщо важкий звіт усе одно повільний: кеш і знімки виконання **самого SSRS**. Власні збережені рядки не повертаємо.
- Пам'ятка авторам звітів: завжди фільтрувати за `_ProjectCode` і `_PeriodKey`; затверджені дані — `_Status = 2`.

## 6. Правила редакції та покриття

### 6.1 Публікація редакції набору

- колонки попередньої опублікованої редакції лишилися з тим самим або ширшим типом;
- кожне джерело є в опублікованій версії шаблону, кожна колонка — у стабільній в'юсі;
- тип джерела сумісний із типом колонки набору (текст → число заборонено);
- межі джерел, позначених наступниками одне одного, не перетинаються (помилка) і не лишають дірок (попередження);
- причина обов'язкова; запис у журнал змін структури.

### 6.2 Покриття при зміні шаблону

| Ситуація | Рівень |
|---|---|
| Таблиці-джерела немає в останній версії, наступниці не задано | попередження |
| Замаплена колонка зникла в новій версії | попередження |
| Колонка має різні родини типу в старих версіях (успадкований конфлікт) | помилка |
| У таблиці-джерелі з'явились нові колонки | довідка |
| Є рядки з даними поза межею джерела (нічна перевірка) | попередження з кількістю |

Останній рядок закриває ризик «хтось вніс дані у стару таблицю після межі».

Де видно: сторінка набору, картка стану `reportdatasets`, діалог публікації версії шаблону.

## 7. Інтерфейс

Принцип: простий випадок («набір = одна таблиця») робиться за хвилину; складний («три таблиці за два роки з різною формою») — тим самим екраном без переходу в код.

### 7.1 Список `/admin/report-datasets`

Колонки: код, назва, споживач, діюча редакція, є чернетка, покриття (позначка з найгіршим рівнем), стан в'юхи, коли згенеровано. Фільтр за шаблоном («які набори читають Land»).

### 7.2 Створення

Три входи:
1. **З таблиці шаблону** — обрати шаблон → аркуш → таблицю; набір створюється з усіма її колонками, змапленими один до одного. Це основний шлях.
2. **Порожній** — колонки вручну.
3. **Імпорт файла** `ecr-report-dataset`.

### 7.3 Редактор редакції

Три зони на одному екрані:

**Смуга часу (вгорі).** Джерела як відрізки на осі місяців. Дірки й перетини підсвічені. Межу можна тягнути мишею або ввести числом. Клік по відрізку виділяє стовпець джерела в матриці.
  ✎ 05.12: зроблено показом — `SourceTimeline.tsx` (розкладка в `timelineLayout.ts`): смуга на джерело на спільній осі місяців, дірка / перетин кольором. Клік по відрізку виділяє стовпець джерела в матриці; названу межу тягнуть мишею за край відрізка (вісь на час перетягування стоїть). Відкриту межу закривають полем таблиці джерел — воно ж шлях для клавіатури.

**Матриця (центр).** Рядки — колонки набору, стовпці — джерела. Клітинка — як ця колонка береться з цього джерела: вибір колонки з пошуком, константа, порожньо. Незаповнена клітинка видна одразу.
- віртуальна прокрутка наявної сітки документів (250 колонок × 12 джерел не гальмують);
- виділення кількох клітинок і заповнення разом;
- вставка з буфера (стовпець кодів з Excel);
- перетягування рядків для порядку колонок;
- клавіатура: стрілки, Enter відкриває вибір, Esc закриває.

**Бічна панель (праворуч).** Для виділеного: властивості колонки набору або джерела, типи з обох боків, попередження сумісності, перші значення з даних.

### 7.4 Помічники

- **Автомапінг** нового джерела: за однаковим кодом → за псевдонімами `cfg.ColumnRename` → за схожістю назв. Результат — пропозиція з позначкою впевненості; користувач підтверджує.
- **«Продовжити наступницею»** — з попередження покриття: майстер із підставленою межею (перший період нової версії) і автомапінгом.
- **«Додати всі нові колонки»** — з довідки покриття.
- **Копіювати мапінг** з іншого джерела.

### 7.5 Перегляд і перевірка

- **Перегляд даних** чернетки: перші N рядків, фільтр за проєктом і періодом, перемикач «усі джерела / одне».
- **Теплова смуга**: кількість рядків за місяцями по кожному джерелу — дірки й «дані поза межею» видно оком.
- **Перевірити** — ті самі правила, що при публікації, з переходом до проблемної клітинки.

### 7.6 Публікація

Діалог показує різницю з діючою редакцією: додані колонки, змінені межі, нові джерела. Окремо — що зміниться в контракті для SSRS. Причина обов'язкова.

### 7.7 Для автора звіту й DBA

- назва в'юхи та перелік колонок із типами — кнопка «копіювати»;
- готовий `SELECT` з фільтрами-заготовками;
- текст згенерованої в'юхи (лише читання);
- експорт опису файлом.

### 7.8 Вимоги до реалізації екрана

Компоненти Mantine і `shared/ui` (вибір із пошуком, діалог), матриця — на сітці `@revolist/react-datagrid`, що вже є в застосунку; новий компонент лише один — смуга часу. Обидві теми, проходження гейтів доступності, тексти en / ru / kz у файлі сіду фічі. Наскрізний тест на стенді в тій самій гілці (правило UI-гілок).
  ✎ 05.12: матриця лишилась таблицею Mantine, не сіткою `@revolist/react-datagrid` — свідомо. Те, заради чого план клав її на сітку, зроблено на таблиці (`MappingMatrix.tsx`, `matrixSelection.ts`): виділення кількох клітинок (Shift / Ctrl + клік, Shift + стрілки), Ctrl+C / Ctrl+V відповідностей текстом (рядки й табуляція, придатне й для електронної таблиці), Delete, редактор клітинки пише в усі виділені, перетягування рядка за ручку. Немає лише віртуальної прокрутки: матриця — десятки рядків, а сітка у застосунку одна (`DocumentGrid`, тисячі рядків обвʼязки доступності й тем), друга така сама — окрема робота без видимого виграшу. Якщо набори на сотні колонок стануть нормою — переносити тоді.

## 8. API і права

Права: `ReportDataset.View`, `ReportDataset.Edit`, `ReportDataset.Publish`, `ReportDataset.PreviewData`. Сід — окремий файл фічі.

`ReportDataset.PreviewData` (рішення людини 03.12) — окреме право на перегляд рядків даних. Без нього користувач бачить структуру, покриття й текст в’юхи, але не рядки: кнопка перегляду вимкнена з поясненням, запит дає 403. Запит перегляду вимагає проєкт (без проєкту — 400), кожен виклик пишеться в журнал безпеки (хто, набір, проєкт, період, кількість рядків). Право не входить у `Edit` і `Publish` і не видається жодній ролі сідом за умовчанням.

| Метод | Шлях | Що |
|---|---|---|
| GET | `/report-datasets` | список із покриттям |
| POST | `/report-datasets` | створити (порожній / з таблиці) |
| GET / PUT | `/report-datasets/{id}/draft` | чернетка цілком, із `RowVersion` |
| POST | `/report-datasets/{id}/draft/validate` | перевірка |
| POST | `/report-datasets/{id}/draft/preview` | перші N рядків; право `ReportDataset.PreviewData`, проєкт обов’язковий |
| POST | `/report-datasets/{id}/draft/publish` | публікація з причиною |
| GET | `/report-datasets/{id}/revisions` | історія |
| GET | `/report-datasets/source-columns` | колонки джерела для редактора |
| POST | `/report-datasets/source-automap` | пропозиція мапінгу |
| GET | `/report-datasets/coverage` | покриття; параметр «для версії шаблону» |
| GET / POST | `/report-datasets/{id}/export`, `/report-datasets/import` | файл |

Коди помилок — нова група `ECR-RDS-*`.

## 9. Що беремо з вирізаних зрізів

| Беремо | Не беремо |
|---|---|
| Поділ «визначення → редакція», незмінність, публікація з причиною й журналом | Збережені рядки й усе їхнє супроводження |
| Форму опису колонки `{код, тип, назва}`, поле схеми у файлі | Форму «комірка = рядок» на виході |
| Перевірку опису під час створення (`ReportDefinitionSpec`) | Мову виразів, правила рядків, підсумки, параметри |
| Тести на гонки створення й публікації | Перегляд і експорт звіту в застосунку |
| Правило назв колонок із запасною мовою | Жорстко вшите джерело |

## 10. Етапи й гілки

**Етап 0. Перевірка форми — без розробки.** Один набір руками на справжньому звіті; заміри з розд. 5.4. Вихід: рішення йти далі й остаточний перелік службових колонок.

**Етап 1. Ядро.**

| # | Підзадача | Основні файли | Залежить | Перевірка | Режим |
|---|---|---|---|---|---|
| 1.0 | Сутності, міграція, тригер незмінності | `Ecr.Domain/…/Reporting`, конфігурації EF, міграція | — | збірка, тести моделі | послідовно |
| 1.1 | Генератор і допоміжні процедури | новий файл `Sql/17-rpt-datasets.sql` після `05`, списки порядку скриптів ×4 | 1.0 | ідемпотентність, замок, тест обсягу | паралельно |
| 1.2 | Перевірка опису, публікація, журнал | `Ecr.Application/Reporting/*` | 1.0 | правила 6.1, гонки | паралельно |
| 1.3 | API, права, коди помилок, контракт | контролер, сід фічі, `openapi`, `schema.d.ts` | 1.2 | тести HTTP | після 1.2 |
| 1.4 | Виклик із `ReportViewsJob`, картка стану | `Jobs`, `Health` | 1.1 | відкладення, стан | після 1.1 |
| 1.5 | Файл обміну | `Ecr.Application/Reporting/Package` | 1.2 | туди-назад без втрат | паралельно |
| 1.6 | Права служби, інструкції, D-595, D-53 | `ServiceAccountGrants`, `gen-install-docs`, `docs/tz` | 1.1 | сторожі документів | наприкінці |

Наскрізні тести етапу: «дві таблиці, межа в липні → 12 місяців поспіль»; «зміна на межі року»; архівні рядки видно з `_IsArchived = 1`; перевірка оновлення бази зі `stand-main`.

**Етап 2. Покриття й помічники.** Розрахунок покриття, нічна перевірка «поза межею», попередження в публікації версії шаблону, автомапінг, види «перша непорожня» і «службове значення», відбір рядків.

> **Зроблено 04.12 (нічна перевірка).** `DatasetRangeCheckJob` у нічному вікні й у наздоганянні після простою;
> підсумок — у `itg.MaintenanceRun.DetailsJson` (окремої таблиці й міграції немає), читає його
> `GET /report-datasets/{id}/range-check`, картка покриття показує його при відкритті. `QueueOutOfRangeCheckAsync`
> із §8 не знадобився: задачу ставить розклад.

**Етап 3. Екран.** 3а: список, створення з таблиці, матриця, публікація. 3б: смуга часу, перегляд, теплова смуга, помічники.

**За бажанням: псевдонім таблиці (варіант Б).**

Обсяг: етап 1 — гілка, порівнянна з пакетом шаблону; етап 2 — менша; етап 3 — дві клієнтські гілки. Точніше — після етапу 0.

## 11. Ризики

- **Швидкість `_m`.** Розгортання місяців читає весь рік рядка, навіть коли потрібен один місяць. Для таблиць «місяці в колонках» це неминуче; міряємо на етапі 0.
- **Кількість таблиць в одному запиті.** Через якусь межу версійні в'юхи не читають архів; точну межу для набору з багатьма джерелами я не перевіряв. Звідси стеля джерел на набір.
- **Споживач.** Якщо звіти SSRS поверх ECR ще не пишуться, інструмент лежатиме без діла, як зрізи. Поле `Consumer` і етап 0 — проти цього.
- **Складність екрана.** Матриця й смуга часу — найдорожча частина. Тому етап 3 поділено, а файл обміну дає робочий шлях раніше.
- **Від-місячний перенос (B2).** Межа джерела й межа версії проєкту — різні речі; набір дивиться на дані, а не на версію проєкту. Сценарій «перенос з місяця X + набір» додати в наскрізні тести.

## 12. Рішення за людиною

1. **Публікація версії шаблону, що зачіпає набір: блокувати чи попереджати?** Раджу попереджати (потрібен канал попереджень у відповіді публікації).
2. **Хто веде набори?** Раджу окремі права, типово адміністратору шаблонів.
3. **Чи починати з етапу 0?** Раджу так.
4. **Екран одразу чи спершу файл?** Раджу: етап 1 з файлом, екран — після підтвердження на справжньому звіті.
5. **Псевдонім таблиці зараз?** Раджу ні.
6. **Закривати SSRS прямий доступ до `rpt.v_*`?** Раджу ні.
7. **Хто бачить дані в перегляді набору?** (додано після звірки з кодом, розд. 15.3) Перегляд читає в'юху напряму й обходить права на документи. **Вирішено 03.12: так, окреме право `ReportDataset.PreviewData`** — з записом у журнал і обов'язковим фільтром за проєктом (розд. 8).

---

## 13. Архітектурний код: типи, методи, сигнатури

Це контракт шарів, а не реалізація. Стиль як у наявному коді: сутності з приватним конструктором EF, порти в `Ecr.Application/Ports`, обробник — клас із `const string Permission`, DDL лише через процедури `EXECUTE AS OWNER`. Імена можуть уточнитись після етапу 0.

### 13.1 Домен — `src/Ecr.Domain/Entities/Reporting/ReportDatasets.cs`

```csharp
namespace Ecr.Domain.Entities.Reporting;

public enum ReportDatasetRevisionStatus : byte { Draft = 0, Published = 1, Superseded = 2 }
public enum ReportDatasetColumnKind     : byte { Text = 0, Number = 1, Date = 2, Bool = 3, Key = 4 } // Key: bigint, супутник <Код>_Id
public enum ReportDatasetSourceShape    : byte { Wide = 0, MonthRows = 1 }
public enum ReportDatasetMapKind        : byte { Column = 0, Constant = 1, Empty = 2, FirstNonEmpty = 3, Service = 4 }

public sealed class ReportDataset
{
    public ReportDataset(string code, string nameL10n);
    public int Id { get; private set; }
    public string Code { get; private set; }             // [A-Za-z0-9_], до 100, унікальний
    public string NameL10n { get; private set; }
    public string? DescriptionL10n { get; private set; }
    public string? Consumer { get; private set; }        // хто читає набір
    public bool IsActive { get; private set; }
    public void Rename(string nameL10n, string? descriptionL10n, string? consumer);
    public void Deactivate();
}

public sealed class ReportDatasetRevision
{
    public ReportDatasetRevision(int datasetId, int revision);
    public int Id { get; private set; }
    public int DatasetId { get; private set; }
    public int Revision { get; private set; }
    public ReportDatasetRevisionStatus Status { get; private set; }
    public DateTime? PublishedAt { get; private set; }
    public int? PublishedByUserId { get; private set; }
    public string? PublishReason { get; private set; }
    public byte[] RowVersion { get; private set; }
    public void Publish(int userId, string reason, DateTime utcNow);   // Draft -> Published
    public void Supersede();                                            // Published -> Superseded
}

public sealed class ReportDatasetColumn
{
    public ReportDatasetColumn(int revisionId, int ordinal, string code, ReportDatasetColumnKind kind, string? nameL10n);
    public int Id { get; private set; }
    public int RevisionId { get; private set; }
    public int Ordinal { get; private set; }
    public string Code { get; private set; }
    public ReportDatasetColumnKind Kind { get; private set; }
    public string? NameL10n { get; private set; }
    public string? Note { get; private set; }
}

public sealed class ReportDatasetSource
{
    public ReportDatasetSource(int revisionId, int ordinal, string templateCode, string sheetCode, string tableCode,
                               ReportDatasetSourceShape shape);
    public int Id { get; private set; }
    public int RevisionId { get; private set; }
    public int Ordinal { get; private set; }
    public string? Label { get; private set; }
    public string TemplateCode { get; private set; }
    public string SheetCode { get; private set; }
    public string TableCode { get; private set; }
    public ReportDatasetSourceShape Shape { get; private set; }
    public int? FromYearMonth { get; private set; }          // yyyymm, включно
    public int? ToYearMonth { get; private set; }            // yyyymm, включно
    public string? TemplateVersionsJson { get; private set; }
    public string? RowFilterJson { get; private set; }       // етап 2
    public int? SucceedsSourceOrdinal { get; private set; }  // «наступниця джерела N»: перевірка дірок і перетинів
}

public sealed class ReportDatasetMap
{
    public ReportDatasetMap(int sourceId, int columnId, ReportDatasetMapKind kind, string? argsJson);
    public int SourceId { get; private set; }
    public int ColumnId { get; private set; }
    public ReportDatasetMapKind Kind { get; private set; }
    public string? ArgsJson { get; private set; }            // Column: {"column":"Volume_Text"}; Constant: {"value":"t"}
}
```

### 13.2 Опис набору як значення — `src/Ecr.Application/Reporting/Datasets/ReportDatasetSpec.cs`

Одна форма для API, файла обміну й перевірки.

```csharp
public sealed record ReportDatasetSpec(
    int Schema,                                   // 1
    string Code,
    IReadOnlyDictionary<string, string> Name,     // мова -> текст
    string? Consumer,
    IReadOnlyList<DatasetColumnSpec> Columns,
    IReadOnlyList<DatasetSourceSpec> Sources);

public sealed record DatasetColumnSpec(string Code, ReportDatasetColumnKind Kind,
    IReadOnlyDictionary<string, string>? Name, string? Note);

public sealed record DatasetSourceSpec(
    string? Label, string TemplateCode, string SheetCode, string TableCode, ReportDatasetSourceShape Shape,
    int? FromYearMonth, int? ToYearMonth, IReadOnlyList<string>? TemplateVersions, int? Succeeds,
    IReadOnlyList<DatasetRowFilterSpec>? RowFilter,
    IReadOnlyDictionary<string, DatasetMapSpec> Map);   // код колонки набору -> звідки брати

public sealed record DatasetMapSpec(ReportDatasetMapKind Kind, string? Column = null, string? Value = null,
    IReadOnlyList<string>? Columns = null, string? Service = null);

public sealed record DatasetRowFilterSpec(string Column, string Op, IReadOnlyList<string> Values); // eq | in | notEmpty
```

### 13.3 Перевірка — `ReportDatasetValidator.cs` (чиста, без бази)

```csharp
public sealed record DatasetSourceColumn(string Name, ReportDatasetColumnKind Kind, bool IsService, bool IsCompanion);
public sealed record DatasetSourceSchema(string ViewName, bool Exists, IReadOnlyList<DatasetSourceColumn> Columns,
    IReadOnlyList<string> PublishedVersions);
// MaxColumns: типово 1024 (було 250 — таблиця на 532 колонки не публікувалась); налаштовується ключем
// ReportDatasets:MaxColumns (1..4000, перевіряється на старті). Діюча межа не вища за 1024 − 32 службових колонок вʼюхи SQL Server.
public sealed record ReportDatasetLimits(int WarnSources = 6, int MaxSources = 12, int MaxColumns = 1024);

public static class ReportDatasetValidator
{
    // Правила 6.1: коди, дублікати, типи, межі, наступниці, стелі.
    public static IReadOnlyList<DiagnosticInfo> Validate(
        ReportDatasetSpec draft,
        ReportDatasetSpec? published,                                  // правило «контракт лише розширюється»
        IReadOnlyDictionary<int, DatasetSourceSchema> sourceSchemas,   // за номером джерела
        ReportDatasetLimits limits);

    public static bool IsWidening(ReportDatasetColumnKind from, ReportDatasetColumnKind to);
    public static string ViewName(string datasetCode);                 // ds_<Код>; правило 128 символів як у v_*
}
```

### 13.4 Порти — `src/Ecr.Application/Ports/`

```csharp
public interface IReportDatasetStore
{
    Task<IReadOnlyList<ReportDatasetListItem>> ListAsync(string? templateCode, CancellationToken ct);
    Task<ReportDatasetDetails?> GetAsync(int datasetId, CancellationToken ct);
    Task<ReportDatasetSpec?> GetPublishedSpecAsync(int datasetId, CancellationToken ct);
    Task<(ReportDatasetSpec Spec, byte[] RowVersion)?> GetDraftAsync(int datasetId, CancellationToken ct);
    Task<int> CreateAsync(ReportDatasetSpec spec, int userId, CancellationToken ct);           // набір + чернетка 1
    Task<byte[]> SaveDraftAsync(int datasetId, ReportDatasetSpec spec, byte[] rowVersion, CancellationToken ct);
    Task<int> PublishDraftAsync(int datasetId, byte[] rowVersion, int userId, string reason, CancellationToken ct);
    Task DeactivateAsync(int datasetId, int userId, string reason, CancellationToken ct);
    Task<IReadOnlyList<ReportDatasetRevisionInfo>> ListRevisionsAsync(int datasetId, CancellationToken ct);
    Task<IReadOnlyList<ReportDatasetSpec>> ListPublishedSpecsAsync(string? templateCode, CancellationToken ct); // для покриття
}

public interface IReportDatasetSourceReader            // метадані через rpt.usp_DescribeDatasetSource
{
    Task<DatasetSourceSchema> DescribeAsync(string templateCode, string sheetCode, string tableCode,
        ReportDatasetSourceShape shape, CancellationToken ct);
    Task<IReadOnlyList<DatasetTemplateTable>> ListTablesAsync(string? templateCode, CancellationToken ct);
}

public interface IReportDatasetViewGenerator           // лише ВИКЛИКАЄ процедури
{
    Task<IReadOnlyList<DatasetViewResult>> GenerateAsync(int? datasetId, bool onlyIfChanged, CancellationToken ct);
    Task<DatasetPreview> PreviewAsync(int revisionId, int? projectId, int? periodFrom, int? periodTo,
        int? sourceOrdinal, int top, CancellationToken ct);
    Task<string> GetViewTextAsync(int datasetId, CancellationToken ct);
}
public sealed record DatasetViewResult(string ViewName, string Action, string? Warning); // Created|Altered|Unchanged|Kept|Busy|Blocked

public interface IReportDatasetCoverageReader
{
    // Лише cfg.*; templateVersionId — «що буде, якщо опублікувати цю версію».
    Task<IReadOnlyList<DatasetCoverageItem>> GetAsync(int? datasetId, int? templateVersionId, CancellationToken ct);
    // Читає дані; нічна задача й на вимогу.
    Task<IReadOnlyList<DatasetOutOfRangeRows>> CountOutOfRangeAsync(int datasetId, CancellationToken ct);
}
public enum DatasetCoverageLevel : byte { Info = 0, Warning = 1, Error = 2 }
public sealed record DatasetCoverageItem(int DatasetId, string DatasetCode, int? SourceOrdinal, string? ColumnCode,
    DatasetCoverageLevel Level, string MessageKey, IReadOnlyDictionary<string, string> MessageParams);
public sealed record DatasetOutOfRangeRows(int SourceOrdinal, int PeriodKey, int Rows);

public interface IReportDatasetsJob
{
    Task QueueAsync(int? datasetId, CancellationToken ct);     // після публікації редакції; з ReportViewsJob після стабільних
    Task QueueOutOfRangeCheckAsync(CancellationToken ct);      // нічна
}
```

### 13.5 Обробники — `src/Ecr.Application/Reporting/Datasets/`

```csharp
public sealed class ReportDatasetQueries(/* store, coverage, sources, access */)
{
    public const string Permission = "ReportDataset.View";
    public Task<IReadOnlyList<ReportDatasetListItemDto>> ListAsync(string? templateCode, int userId, CancellationToken ct);
    public Task<ReportDatasetDto> GetAsync(int datasetId, int userId, CancellationToken ct);
    public Task<IReadOnlyList<ReportDatasetRevisionDto>> RevisionsAsync(int datasetId, int userId, CancellationToken ct);
    public Task<DatasetSourceSchemaDto> SourceColumnsAsync(string templateCode, string sheetCode, string tableCode,
        ReportDatasetSourceShape shape, int userId, CancellationToken ct);
    public Task<IReadOnlyList<DatasetCoverageItemDto>> CoverageAsync(int? datasetId, int? templateVersionId, int userId, CancellationToken ct);
    public Task<DatasetContractDto> ContractAsync(int datasetId, int userId, CancellationToken ct); // в'юха, колонки, заготовка SELECT
}

public sealed class SaveReportDatasetHandler(/* store, sources, generator, access */)
{
    public const string Permission = "ReportDataset.Edit";
    public Task<ReportDatasetDto> CreateAsync(CreateReportDatasetRequest request, int userId, CancellationToken ct);
    public Task<ReportDatasetDto> CreateFromTableAsync(CreateFromTableRequest request, int userId, CancellationToken ct);
    public Task<ReportDatasetDraftDto> SaveDraftAsync(int datasetId, SaveDraftRequest request, int userId, CancellationToken ct);
    public Task<DatasetValidationDto> ValidateAsync(int datasetId, int userId, CancellationToken ct);
    public Task<DatasetPreviewDto> PreviewAsync(int datasetId, DatasetPreviewRequest request, int userId, CancellationToken ct);
    public Task<DatasetAutomapDto> AutomapAsync(DatasetAutomapRequest request, int userId, CancellationToken ct);
}

public sealed class PublishReportDatasetHandler(/* store, sources, job, audit, access */)
{
    public const string Permission = "ReportDataset.Publish";
    // Перевірка -> публікація й журнал в одній транзакції -> задача генерації після коміту.
    public Task<ReportDatasetDto> PublishAsync(int datasetId, byte[] rowVersion, string reason, int userId, CancellationToken ct);
    public Task DeactivateAsync(int datasetId, string reason, int userId, CancellationToken ct);
}

public sealed class ReportDatasetPackageHandler(/* store, access */)
{
    public Task<ReportDatasetPackage> ExportAsync(int datasetId, int userId, CancellationToken ct);            // View
    public Task<ReportDatasetDto> ImportAsync(ReportDatasetPackage package, int userId, CancellationToken ct); // Edit; завжди чернетка
}
public sealed record ReportDatasetPackage(string Format /* ecr-report-dataset */, int Version, ReportDatasetSpec Dataset);

public static class ReportDatasetAutomap            // чиста
{
    public static IReadOnlyList<AutomapSuggestion> Suggest(IReadOnlyList<DatasetColumnSpec> columns,
        DatasetSourceSchema source, DatasetSourceSpec? copyFrom, IReadOnlyList<ColumnAlias> aliases);
}
public sealed record AutomapSuggestion(string ColumnCode, string? SourceColumn, string Basis /* code|alias|name */, int Confidence);

public static class ReportDatasetCoverageRules      // чиста: опис набору × історія версій -> пункти покриття
{
    public static IReadOnlyList<DatasetCoverageItem> Evaluate(ReportDatasetSpec spec, int datasetId, TemplateTableHistory history);
}
```

Що зачіпає в наявному коді:
- `PublishTemplateVersionHandler.PublishLockedAsync` — після перевірок кличе `IReportDatasetCoverageReader.GetAsync(null, templateVersionId, ct)`; результат іде в **новий** канал попереджень відповіді (рішення 1) і публікацію не блокує.
- `ReportViewsJob` — після стабільних в'юх шаблону кличе `IReportDatasetsJob.QueueAsync` для наборів, що читають цей шаблон.
- Поруч із `ReportViewsHealthCheck` — нова картка `reportdatasets`: стан в'юх і найгірший рівень покриття.

### 13.6 API — `src/Ecr.Api/Controllers/ReportDatasetsController.cs`

```csharp
[Route("api/v1/report-datasets")]
[Authorize]
public sealed class ReportDatasetsController : ControllerBase
{
    [HttpGet]                                 Task<ActionResult<IReadOnlyList<ReportDatasetListItemDto>>> List([FromQuery] string? template, CancellationToken ct);
    [HttpPost]                                Task<ActionResult<ReportDatasetDto>> Create([FromBody] CreateReportDatasetRequest body, CancellationToken ct);
    [HttpPost("from-table")]                  Task<ActionResult<ReportDatasetDto>> CreateFromTable([FromBody] CreateFromTableRequest body, CancellationToken ct);
    [HttpGet("{id:int}")]                     Task<ActionResult<ReportDatasetDto>> Get(int id, CancellationToken ct);
    [HttpGet("{id:int}/draft")]               Task<ActionResult<ReportDatasetDraftDto>> GetDraft(int id, CancellationToken ct);
    [HttpPut("{id:int}/draft")]               Task<ActionResult<ReportDatasetDraftDto>> SaveDraft(int id, [FromBody] SaveDraftRequest body, CancellationToken ct);
    [HttpPost("{id:int}/draft/validate")]     Task<ActionResult<DatasetValidationDto>> Validate(int id, CancellationToken ct);
    [HttpPost("{id:int}/draft/preview")]      Task<ActionResult<DatasetPreviewDto>> Preview(int id, [FromBody] DatasetPreviewRequest body, CancellationToken ct);
    [HttpPost("{id:int}/draft/publish")]      Task<ActionResult<ReportDatasetDto>> Publish(int id, [FromBody] PublishDatasetRequest body, CancellationToken ct);
    [HttpPost("{id:int}/deactivate")]         Task<IActionResult> Deactivate(int id, [FromBody] ReasonRequest body, CancellationToken ct);
    [HttpGet("{id:int}/revisions")]           Task<ActionResult<IReadOnlyList<ReportDatasetRevisionDto>>> Revisions(int id, CancellationToken ct);
    [HttpGet("{id:int}/contract")]            Task<ActionResult<DatasetContractDto>> Contract(int id, CancellationToken ct);
    [HttpGet("{id:int}/export")]              Task<ActionResult<ReportDatasetPackage>> Export(int id, CancellationToken ct);
    [HttpPost("import")]                      Task<ActionResult<ReportDatasetDto>> Import([FromBody] ReportDatasetPackage body, CancellationToken ct);
    [HttpGet("source-tables")]                Task<ActionResult<IReadOnlyList<DatasetTemplateTableDto>>> SourceTables([FromQuery] string? template, CancellationToken ct);
    [HttpGet("source-columns")]               Task<ActionResult<DatasetSourceSchemaDto>> SourceColumns([FromQuery] SourceRef source, CancellationToken ct);
    [HttpPost("source-automap")]              Task<ActionResult<DatasetAutomapDto>> Automap([FromBody] DatasetAutomapRequest body, CancellationToken ct);
    [HttpGet("coverage")]                     Task<ActionResult<IReadOnlyList<DatasetCoverageItemDto>>> Coverage([FromQuery] int? datasetId, [FromQuery] int? templateVersionId, CancellationToken ct);
    [HttpPost("{id:int}/out-of-range-check")] Task<IActionResult> QueueOutOfRangeCheck(int id, CancellationToken ct);
}
```

Коди помилок (група `ECR-RDS`):

| Код | HTTP | Коли |
|---|---|---|
| `ECR-RDS-0404` | 404 | набору чи чернетки немає |
| `ECR-RDS-0409.codeTaken` | 409 | код набору зайнятий |
| `ECR-RDS-0409.draftChanged` | 409 | чернетку змінив інший користувач (`RowVersion`) |
| `ECR-RDS-0409.revisionFrozen` | 409 | спроба змінити опубліковану редакцію |
| `ECR-RDS-0422.invalid` | 422 | перевірка не пройшла; `diagnostics[]` як у публікації шаблону |
| `ECR-RDS-0422.contractNarrowed` | 422 | колонка зникла або звузила тип |
| `ECR-RDS-0422.limit` | 422 | забагато джерел чи колонок |

### 13.7 База — новий файл `Sql/17-rpt-datasets.sql` (у порядку скриптів — одразу після `05-rpt-views.sql`)

```sql
-- Генерація. Результат: ViewName, Action (Created/Altered/Unchanged/Kept/Busy/Blocked), Warning.
CREATE OR ALTER PROCEDURE rpt.usp_GenerateDatasetViews
    @DatasetId        int = NULL,     -- NULL = усі активні з опублікованою редакцією
    @OnlyIfChanged    bit = 0,        -- пропуск за відбитком ecr.datasetviews.fingerprint
    @LockTimeoutMs    int = NULL,     -- замок ecr.rpt.datasetviews.<DatasetId>, типово 30000
    @DdlLockTimeoutMs int = NULL      -- очікування блокування схеми, типово 5000
WITH EXECUTE AS OWNER AS ...;

-- Колонки джерела для редактора й перевірки. Результат: ColumnName, Kind, IsService, IsCompanion, SqlType.
CREATE OR ALTER PROCEDURE rpt.usp_DescribeDatasetSource
    @TemplateCode nvarchar(64), @SheetCode nvarchar(64), @TableCode nvarchar(64), @Shape tinyint
WITH EXECUTE AS OWNER AS ...;

-- Перегляд редакції без створення в'юхи: той самий текст SELECT, що піде у в'юху, плюс TOP і фільтри.
CREATE OR ALTER PROCEDURE rpt.usp_PreviewDataset
    @RevisionId int, @ProjectId int = NULL, @PeriodFrom int = NULL, @PeriodTo int = NULL,
    @SourceOrdinal int = NULL, @Top int = 200
WITH EXECUTE AS OWNER AS ...;

-- Рядки з даними поза межею джерел. Результат: SourceOrdinal, PeriodKey, Rows.
CREATE OR ALTER PROCEDURE rpt.usp_DatasetOutOfRangeRows @DatasetId int
WITH EXECUTE AS OWNER AS ...;

-- Єдине місце, що будує текст SELECT редакції: його кличуть і генератор, і перегляд.
CREATE OR ALTER FUNCTION rpt.fn_DatasetSelectText (@RevisionId int) RETURNS nvarchar(max) AS ...;
CREATE OR ALTER FUNCTION rpt.fn_DatasetViewsFingerprint () RETURNS varchar(64) AS ...;

-- Довідник колонок для підписів у звіті.
CREATE OR ALTER VIEW rpt.v_DatasetColumn AS
SELECT DatasetCode, ViewName, ColumnCode, Ordinal, Kind, NameEn, NameRu, NameKz, Revision,
       CAST(NULL AS int) AS ProjectId, CAST(NULL AS nvarchar(64)) AS ProjectCode ...;   -- правило 30.11: кожна в'юха rpt має поле проєкту
```

Коди процедур: `50431` — ім'я в'юхи набору зайняте; `50432` — джерела чи колонки немає (в'юха лишається, `Action = Kept`); `50433` — замок набору зайнятий; `50434` — DDL не дочекався блокування схеми (повторюваний збій, задача відкладається).

Права служби: `EXECUTE` на чотири процедури — рядки в `ServiceAccountGrants` і в інструкції встановлення (генеруються скриптом). `rpt_reader` нового не потребує.

Форма згенерованого тексту для двох джерел:

```sql
CREATE OR ALTER VIEW rpt.[ds_WaterIntake] AS
-- ecr:dataset WaterIntake, revision 3. Не редагувати руками.
SELECT s.[_ProjectId], s.[_ProjectCode], s.[_DocumentId], s.[_DocumentKey], s.[_PeriodKey], s.[_Month], s.[_Status],
       s.[_RowId], s.[_RowKey], s.[_RowOrdinal], s.[_TemplateVersion], s.[_SheetCopyOrdinal], s.[_SheetDisplayName],
       s.[_IsArchived], s.[_WorkflowMode], s.[_RecalculatedAfterSubmission],
       CAST(1 AS tinyint) AS [_SourceOrdinal], N'Land' AS [_SourceTemplate], N'WaterOld' AS [_SourceTable],
       CAST(s.[Source_Text] AS nvarchar(400)) AS [Source],
       s.[Volume]                             AS [Volume],
       CAST(NULL AS nvarchar(400))            AS [Purpose]
  FROM rpt.[v_Land_Water_WaterOld_m] AS s
 WHERE s.[_PeriodKey] BETWEEN 202601 AND 202612                  -- діапазон року: доходить до таблиць
   AND s.[_PeriodKey] / 100 * 100 + s.[_Month] <= 202606         -- точна межа за місяцем
UNION ALL
SELECT /* ті самі службові */ CAST(2 AS tinyint), N'Land', N'WaterNew',
       CAST(s.[Src] AS nvarchar(400)), s.[Vol], CAST(s.[Purpose_Text] AS nvarchar(400))
  FROM rpt.[v_Land_Water_WaterNew] AS s
 WHERE s.[_PeriodKey] >= 202607;
```

### 13.8 Клієнт — `src/Ecr.Web/src/features/reportDatasets/`

```ts
// Ключі запитів — у спільному src/api/queryKeys.ts (гарячий файл, є свій тест), не у фічі.
// api.ts — типи з schema.d.ts
export const reportDatasetKeys = {
  list: (template?: string) => ['reportDatasets', 'list', template ?? null] as const,
  detail: (id: number) => ['reportDatasets', id] as const,
  draft: (id: number) => ['reportDatasets', id, 'draft'] as const,
  sourceColumns: (ref: SourceRef) => ['reportDatasets', 'sourceColumns', ref] as const,
  coverage: (q: CoverageQuery) => ['reportDatasets', 'coverage', q] as const,
};
export function useReportDatasets(template?: string): UseQueryResult<ReportDatasetListItem[]>;
export function useReportDatasetDraft(id: number): UseQueryResult<ReportDatasetDraft>;
export function useSaveDraft(id: number): UseMutationResult<ReportDatasetDraft, ApiError, SaveDraftRequest>;
export function useValidateDraft(id: number): UseMutationResult<DatasetValidation, ApiError, void>;
export function usePreviewDraft(id: number): UseMutationResult<DatasetPreview, ApiError, DatasetPreviewRequest>;
export function usePublishDraft(id: number): UseMutationResult<ReportDataset, ApiError, PublishDatasetRequest>;
export function useSourceColumns(ref: SourceRef | null): UseQueryResult<DatasetSourceSchema>;
export function useAutomap(): UseMutationResult<DatasetAutomap, ApiError, DatasetAutomapRequest>;

// draftModel.ts — чиста логіка редактора (vitest без DOM)
export type CellRef = { column: string; source: number };
export function setMap(draft: DatasetSpec, cells: CellRef[], map: DatasetMapSpec): DatasetSpec;
export function pasteColumn(draft: DatasetSpec, from: CellRef, lines: string[], schema: DatasetSourceSchema): PasteResult;
export function moveColumn(draft: DatasetSpec, code: string, toIndex: number): DatasetSpec;
export function addSource(draft: DatasetSpec, source: DatasetSourceSpec, suggestions: AutomapSuggestion[]): DatasetSpec;
export function setBoundary(draft: DatasetSpec, source: number, edge: 'from' | 'to', yearMonth: number | null): DatasetSpec;
export function timelineIssues(draft: DatasetSpec): TimelineIssue[];   // дірки й перетини для смуги часу
export function unmappedCells(draft: DatasetSpec): CellRef[];
export function contractDiff(published: DatasetSpec | null, draft: DatasetSpec): ContractDiff;
```

Компоненти:

| Файл | Що |
|---|---|
| `ReportDatasetsPage.tsx` | список, фільтр за шаблоном, створення |
| `ReportDatasetEditorPage.tsx` | три зони, збереження чернетки, гарячі клавіші |
| `SourceTimeline.tsx` | `sources, issues, selected, onSelect, onBoundaryChange` |
| `MappingMatrix.tsx` | `draft, schemas, selection, onSelectionChange, onMapChange, onPaste`; на наявній сітці `@revolist/react-datagrid` (вона вже дає віртуальну прокрутку; нових залежностей не треба) |
| `MappingCellEditor.tsx` | вибір колонки з пошуком / константа / порожньо |
| `DatasetSidePanel.tsx` | властивості виділеного, типи, попередження, зразки значень |
| `AddSourceWizard.tsx` | шаблон → аркуш → таблиця → форма → межа → автомапінг |
| `DatasetPreviewPanel.tsx` | рядки й теплова смуга за місяцями |
| `PublishDatasetDialog.tsx` | різниця контракту, причина |
| `DatasetContractDialog.tsx` | в'юха, колонки, заготовка `SELECT`, копіювання |
| `CoverageBadge.tsx` | позначка рівня покриття |

Маршрути (`app/routes.ts`): `/admin/report-datasets` і `/admin/report-datasets/:id` з правом `ReportDataset.View`; редагування й публікація вимикаються без відповідних прав.

### 13.9 Тести, які задає цей контракт

| Клас | Що доводить |
|---|---|
| `ReportDatasetValidatorTests` | кожне правило 6.1 окремим випадком; контракт не звужується |
| `ReportDatasetCoverageRulesTests` | п'ять ситуацій покриття на синтетичній історії версій |
| `ReportDatasetAutomapTests` | код → псевдонім → назва; впевненість |
| `ReportDatasetViewGeneratorTests` | ідемпотентність, `Kept` при зниклому джерелі, замок, відкладення |
| `ReportDatasetViewScenarioTests` | «межа в липні → 12 місяців»; «межа року»; архів; перенос «з місяця» |
| `ReportDatasetVolumeTests` | стеля читань і відсікання гілки поза межею |
| `ReportDatasetsHttpTests`, `ReportDatasetRaceTests` | права, коди помилок, гонки чернетки й публікації |
| `ReportDatasetPackageTests` | експорт → імпорт без втрат; чужі поля відхиляються |
| `draftModel.test.ts` | уся логіка редактора без DOM |
| `reportDatasets.spec.ts` (e2e) | створити з таблиці → додати наступницю → опублікувати → перегляд |

---

## 14. Приєднання: поля дозволу, його таблиць, реєстрів та інших таблиць

Вимога людини 03.12: редактор має давати змогу додати в набір поля **дозволу**, **таблиць дозволу разом із параметрами**, а також **будь-яку колонку конкретної таблиці**.

### 14.1 Що є зараз

- Рядок документа пов'язаний із дозволом **значенням**: колонка-довідник (`<Код>_Id` у стабільній в'юсі) або поле шапки документа.
- Дозвіл — запис реєстру; його поля й таблиці (`cfg.PermitTypeTable`) теж лежать у реєстрах як «поле — значення».
- В'юхи дозволів написані руками і лише для повітря: `rpt.v_Permit` (вісім полів шапки), `rpt.v_PermitAirSource`, `rpt.v_PermitAirSourceSubstance`. Нове поле чи новий тип дозволу у звіт без правки SQL не потрапляє.
- З'єднання «факт ↔ ліміт» сьогодні пише автор звіту в SSRS.

### 14.2 Рішення: приєднання до джерела

До кожного джерела набору можна додати **приєднання** — довідкову сутність, з якої беруться додаткові колонки. Рядків воно не додає (типово), лише колонки.

| Вид приєднання | Що дає | Ключ |
|---|---|---|
| **Дозвіл (шапка)** | усі поля шапки дозволу, включно з параметрами типу | колонка-довідник рядка або поле шапки документа |
| **Таблиця дозволу** | поля рядка таблиці дозволу (джерела, ліміти речовин тощо) | дозвіл + пари «колонка рядка = поле таблиці» (наприклад джерело, речовина) |
| **Реєстр** | поля будь-якого запису реєстру, на який посилається колонка-довідник | колонка-довідник |
| **Інша таблиця документа** | будь-яка колонка іншої таблиці того ж документа й періоду | `RowKey` або пари колонок |
| **Шапка документа** | поля шапки документа | документ |

«Будь-яка колонка конкретної таблиці» покривається двічі: колонку можна додати лише для одного джерела (в інших — «порожньо»), а колонку сторонньої таблиці — приєднанням «інша таблиця документа».

### 14.3 Згенеровані в'юхи реєстрів (нова основа)

Щоб приєднання не розбирало «поле — значення» в кожному наборі, генератор будує широкі в'юхи реєстрів — рядок на запис, колонка на поле:

- `rpt.pt_<Тип>` — шапка дозволу типу з **усіма** полями;
- `rpt.pt_<Тип>_<Таблиця>` — кожна таблиця типу дозволу;
- `rpt.reg_<Код>` — звичайний реєстр, якщо на нього посилається набір.

Правила ті самі, що для стабільних в'юх таблиць: колонки лише додаються, тип не звужується, службові `_EntryId`, `_EntryCode`, `_ValidFrom`, `_ValidTo`, `_IsActive`. Три рукописні в'юхи повітря лишаються як є (контракт D-53).

Побічна користь: ці в'юхи корисні SSRS і без наборів.

### 14.4 Кратність і дозвіл у часі

- **Кратність.** Приєднання має давати не більше одного запису на рядок джерела. Перевірка рахує дублікати; якщо вони є — помилка з кількістю і підказкою, якого ключа бракує. Режим «розмножувати рядки» вмикається явно і позначає набір (суми по ньому подвоюються).
- **Який дозвіл брати.** Етап 1: дозвіл зі значення рядка або шапки, як записано. Чинний на кінець місяця з урахуванням сегментів — етап 2, тим самим правилом, що в `rpt.v_DocumentCellsByPermit`.
  ✎ 05.12: зроблено режимом ключа приєднання — `"asOf":"periodEnd"` у `keys[]` (`DatasetJoinKey.AsOf`). Генератор замість записаного значення бере найпізнішу зміну `doc.PermitSegment` з `ValidFrom` не пізніше останнього дня місяця (вʼюха «місяць — рядок») чи кінця періоду документа; без історії — значення як записано. Лише читання, архіву не чіпає. Перевірено на широкій вʼюсі; на вʼюсі «місяць — рядок» — ні.
- **Поділ місяця між дозволами** розмножує значення на частини — це не приєднання. Для нього окремий вид джерела «факт за дозволом» поверх `rpt.v_DocumentCellsByPermit` (етап 2).
  ✎ 05.12: зроблено формою джерела `PermitFact = 2` — згенерована вʼюха `rpt.<вʼюха таблиці>_p` (`rpt.usp_GeneratePermitFactView`) поверх `rpt.v_DocumentCellsByPermit`: колонки `ColumnCode`, `Permit_Id`, `PermitCode`, `PermitSource`, `IsPart`, `PartNo`, `DayFrom`, `DayTo`, `Value`, `IsCalculated`; службові — як у вʼюхи «місяць — рядок». Вʼюху будує опис джерела на вимогу й генератор наборів перед складанням. Міграція `RDS02PermitFactShape` розширює `CK_ReportDatasetSource_Shape`. Покриття колонок таблиці для такої форми не рахується. Обсяги (CROSS APPLY до стабільної вʼюхи на кожен факт) не міряно.

### 14.5 Продуктивність

- Приєднання — `LEFT JOIN` до в'юхи реєстру за ідентифікатором запису: один прохід значень запису на приєднання, незалежно від кількості взятих полів.
- Приєднання, з якого жодна колонка не замаплена, у текст в'юхи не потрапляє.
- Стеля: 6 приєднань на джерело (налаштовується). У заміри етапу 0 додається набір із дозволом і таблицею лімітів.
- Реєстри малі порівняно зі значеннями документів, тож основна ціна лишається в джерелі.

### 14.6 Зміни в моделі й сигнатурах

```csharp
public enum ReportDatasetJoinKind : byte { PermitHeader = 0, PermitTable = 1, Registry = 2, TemplateTable = 3, DocumentHeader = 4 }
public enum ReportDatasetJoinMultiplicity : byte { One = 0, Many = 1 }
public enum ReportDatasetPermitResolution : byte { AsRecorded = 0, EffectiveAtPeriodEnd = 1 }

public sealed class ReportDatasetJoin                      // cfg.ReportDatasetJoin
{
    public ReportDatasetJoin(int sourceId, string alias, ReportDatasetJoinKind kind, string targetJson, string keysJson);
    public int Id { get; private set; }
    public int SourceId { get; private set; }
    public string Alias { get; private set; }               // унікальний у джерелі: permit, limits, site
    public ReportDatasetJoinKind Kind { get; private set; }
    public string TargetJson { get; private set; }          // {"permitType":"AIR","table":"AIR_SOURCE_SUBSTANCES"} | {"registry":"SITES"} | {"sheet":"S1","table":"T2"}
    public string KeysJson { get; private set; }            // [{"source":"Permit_Id","target":"_PermitId"},{"source":"Substance_Id","target":"SUBSTANCE"}]
    public ReportDatasetJoinMultiplicity Multiplicity { get; private set; }
    public ReportDatasetPermitResolution PermitResolution { get; private set; }
}

public sealed record DatasetJoinSpec(string Alias, ReportDatasetJoinKind Kind, DatasetJoinTarget Target,
    IReadOnlyList<DatasetJoinKey> Keys, ReportDatasetJoinMultiplicity Multiplicity = ReportDatasetJoinMultiplicity.One,
    ReportDatasetPermitResolution PermitResolution = ReportDatasetPermitResolution.AsRecorded);
public sealed record DatasetJoinTarget(string? PermitType, string? Table, string? Registry, string? Sheet);
public sealed record DatasetJoinKey(string Source, string Target);

// DatasetSourceSpec отримує: IReadOnlyList<DatasetJoinSpec>? Joins
// DatasetMapSpec отримує:    string? Join   — псевдонім приєднання; null = колонка самого джерела

public interface IReportDatasetSourceReader
{
    // … наявні методи …
    Task<IReadOnlyList<DatasetJoinTargetInfo>> ListJoinTargetsAsync(string templateCode, string sheetCode, string tableCode, CancellationToken ct);
    Task<DatasetSourceSchema> DescribeJoinAsync(DatasetJoinTarget target, ReportDatasetJoinKind kind, CancellationToken ct);
    Task<DatasetJoinCardinality> CheckJoinAsync(int revisionId, int sourceOrdinal, string alias, CancellationToken ct); // рахує дублікати й непарні рядки
}
public sealed record DatasetJoinTargetInfo(ReportDatasetJoinKind Kind, DatasetJoinTarget Target, string Title,
    IReadOnlyList<DatasetJoinKey> SuggestedKeys);         // підказка ключів за колонками-довідниками таблиці
public sealed record DatasetJoinCardinality(int SourceRows, int Unmatched, int Duplicated);
```

```sql
-- Широкі в'юхи реєстрів і типів дозволів. Результат: ViewName, Action, Warning.
CREATE OR ALTER PROCEDURE rpt.usp_GenerateRegistryViews
    @RegistryDefId int = NULL, @PermitTypeDefId int = NULL, @OnlyIfChanged bit = 0, @DdlLockTimeoutMs int = NULL
WITH EXECUTE AS OWNER AS ...;

-- Перевірка кратності приєднання. Результат: SourceRows, Unmatched, Duplicated.
CREATE OR ALTER PROCEDURE rpt.usp_CheckDatasetJoin @RevisionId int, @SourceOrdinal int, @Alias nvarchar(64)
WITH EXECUTE AS OWNER AS ...;
```

API: `GET /report-datasets/join-targets`, `GET /report-datasets/join-columns`, `POST /report-datasets/{id}/draft/check-join`.
Клієнт: `AddJoinDialog.tsx`; у `MappingCellEditor` колонки згруповані за походженням — «таблиця джерела», «дозвіл», «таблиця дозволу», «реєстр», «інша таблиця».
Тести: `ReportDatasetJoinTests` (кожен вид, кратність, приєднання без замаплених колонок не генерується), `RegistryViewGeneratorTests`.

Нове правило перевірки (доповнює 6.1): приєднання з кратністю «один» не має дублікатів; ключі сумісні за типом; псевдонім унікальний.
Нове правило покриття: поле реєстру чи таблиця типу дозволу, на які посилається набір, зникли або змінили тип.

### 14.7 Місце в етапах

- Етап 1: в'юхи реєстрів і типів дозволів; приєднання «дозвіл (шапка)», «таблиця дозволу», «реєстр» із дозволом «як записано».
- Етап 2: «інша таблиця документа», «шапка документа», дозвіл «чинний на кінець місяця», джерело «факт за дозволом».
- Етап 3: діалог приєднання й групування колонок у редакторі.
- ✎ 04.12 (після злиття #1035): «інша таблиця документа» зроблена — вид `TemplateTable = 3`, ціль `{sheet, table}` того самого шаблону, до ключів саме додається «той самий документ і період». Не зроблено з етапу 2: дозвіл «чинний на кінець місяця», джерело «факт за дозволом», автоматичний ключ дозволу й `_PermitSource`, перелік цілей `join-targets`.

- ✎ 04.12 (після злиття #1038): перелік цілей зроблено підказками на клієнті — поля «код типу дозволу», «таблиця типу», «код реєстру» в діалозі приєднань пропонують значення з наявних `GET /permit-types` і `GET /registries` (право `Registry.View`); ввести код руками можна й далі. Окремого `GET /report-datasets/join-targets` і підказки ключів (`SuggestedKeys`) немає. Не зроблено з етапу 2: дозвіл «чинний на кінець місяця», джерело «факт за дозволом», автоматичний ключ дозволу й `_PermitSource`.

- ✎ 04.12: автоматичний ключ дозволу зроблено підказкою — `rpt.usp_DescribeDatasetSource` віддає третій набір «кандидати ключа дозволу» (колонка-довідник рядка, інакше поле шапки; `DatasetSourceSchema.PermitKeys`), і нове приєднання дозволу в редакторі одразу отримує ключ `<Код>_Id` → `_EntryId` / `_PermitId`. Ключ лишається явним у описі набору (окремого режиму `PermitKey = Auto` в моделі немає) — людина бачить його й може змінити. Службової колонки `_PermitSource` немає.

### 14.8 Шапка документа і правило «де дозвіл» (уточнення людини 03.12)

У кожному шаблоні є спільна шапка документа; дозвіл стоїть або в ній, або в рядку таблиці. Перевірено по коду:

- значення шапки лежать у `doc.DocumentHeaderValue` — **на документ**, не на період;
- у звітному шарі шапки **немає зовсім**: стабільні в'юхи таблиць її не віддають, окремої в'юхи теж немає. Єдине місце, що її читає, — `rpt.v_DocumentCellsByPermit`, і лише заради дозволу;
- правило застосунку: якщо таблиця має колонку-довідник дозволу — дозвіл береться з **рядка**; якщо не має — з поля дозволу в **шапці**. Історію змін дозволу тримає `doc.PermitSegment`.

Що з цього випливає для плану:

1. **Нова згенерована в'юха шапки** `rpt.hdr_<Шаблон>`: рядок на документ, колонка на поле шапки за кодом (із супутниками `_Id` / `_Text`), по всіх версіях шаблону, як стабільна в'юха таблиці. Корисна SSRS і без наборів.
2. **Шапка документа доступна в кожному джерелі без налаштування** — ключ завжди документ, кратність завжди «один». У редакторі її поля видно одразу окремою групою.
3. **Приєднання «дозвіл» не питає ключ.** Система сама визначає його за правилом застосунку: колонка рядка, якщо вона є в таблиці, інакше поле шапки. Користувач бачить, звідки взято («рядок» чи «шапка»), і може змінити, якщо колонок дозволу кілька.
4. Набір отримує службову колонку `_PermitSource` (`row` / `header`), як у `rpt.v_DocumentCellsByPermit`.
5. Приєднання «шапка документа» з таблиці 14.2 стає вбудованим, а не тим, що додають руками.

```csharp
// DatasetJoinSpec для дозволу: Keys порожні = «за правилом застосунку»
public enum ReportDatasetPermitKey : byte { Auto = 0, RowColumn = 1, HeaderField = 2 }
// DatasetJoinSpec отримує: ReportDatasetPermitKey PermitKey = Auto, string? PermitKeyCode = null

// IReportDatasetSourceReader
Task<DatasetSourceSchema> DescribeHeaderAsync(string templateCode, CancellationToken ct);
Task<DatasetPermitKeyInfo> ResolvePermitKeyAsync(string templateCode, string sheetCode, string tableCode, CancellationToken ct);
public sealed record DatasetPermitKeyInfo(ReportDatasetPermitKey Key, string? Code, IReadOnlyList<string> RowCandidates,
    IReadOnlyList<string> HeaderCandidates);
```

```sql
-- В'юхи шапки документа: по одній на шаблон, усі версії. Результат: ViewName, Action, Warning.
CREATE OR ALTER PROCEDURE rpt.usp_GenerateHeaderViews
    @TemplateVersionId int = NULL, @OnlyIfChanged bit = 0, @DdlLockTimeoutMs int = NULL
WITH EXECUTE AS OWNER AS ...;
```

Місце в етапах: в'юха шапки й автоматичний ключ дозволу — етап 1 (без них приєднання дозволу не працює для таблиць, де дозвіл у шапці).

### 14.9 Не перевірено
- Скільки типів дозволів і таблиць у них на живій базі — від цього залежить число нових в'юх.
- Чи є типи дозволів, де один рядок документа законно відповідає кільком рядкам таблиці дозволу.

---

## 15. Звірка з наявним кодом (03.12, гілка `lane/integ-b2-frommonth` + `main` `374187e5d`)

Перевірено пошуком по коду; правки за результатами вже внесені в розділи вище. Якщо розділи 3–14 і цей розділ розходяться — правий цей.

### 15.1 Колізій немає

| Що | Результат |
|---|---|
| Імена `ReportDataset*`, `report-datasets`, `reportDatasets`, префікс `ds_` | у `src` і `tests` не зустрічаються |
| Коди процедур `50431`–`50434` | вільні; у `Sql/*.sql` зайняті `50001`–`50060` і `50409`, `50422`, `50423`, `50424` |
| Група помилок `ECR-RDS` | вільна |
| Назва картки стану `reportdatasets` | вільна (є `db`, `jobs`, `sources`, `worker`, `reportviews`, `tzdata`, `transport`) |
| Маршрут `/admin/report-datasets`, тека `features/reportDatasets` | вільні |
| Простір імен `Ecr.Domain.Entities.Reporting` | існує порожнім (`ReportingNamespace.cs`) — сутності лягають туди |
| Номер файла SQL | `16` зайнятий (`16-resource-governor.sql`), беремо `17` |

### 15.2 Що виправлено в плані після звірки

1. **Не `ECR-RPT`.** Ця група належала вирізаним зрізам; сід `RPT-rm-report-snapshots.sql` прибирає її тексти. Тому окрема група `ECR-RDS`, каталог — `src/Ecr.Domain/Errors/ErrorCodes.cs`.
2. **Префікси нових в'юх.** Замість `v_<Шаблон>_Header`, `v_PermitType_*`, `v_Registry_*` — `hdr_`, `pt_`, `reg_`. Стабільні в'юхи таблиць мають вигляд `v_<Шаблон>_<Аркуш>_<Таблиця>`, і шаблон із підкресленням у коді міг дати те саме ім'я. Ніщо в коді не покладається на префікс `v_` для всіх в'юх схеми. У мокапах старі назви могли лишитись у підписах — правий план.
3. **Поле проєкту в кожній в'юсі** (рішення людини 30.11). В'юхи наборів і шапки його мають; у в'юхи реєстрів, типів дозволів і `rpt.v_DatasetColumn` додаються `ProjectId` / `ProjectCode` зі значенням `NULL`.
4. **Сторож цього правила читає лише `05-rpt-views.sql`.** `ReportDefinitionTests` треба розширити на новий файл і на згенеровані тексти, інакше правило для нових в'юх ніхто не тримає.
5. **Родини типів.** У коді їх шість: текст, число, так-ні, дата, довідник, одиниця (`PublishChecks.StorageFamily`). Довідник і одиниця дають у в'юсі супутні колонки `_Id` і `_Text`. Тому до типів колонки набору додано `Key` (ціле, для `_Id` і ключів приєднань), а відповідність береться з `StorageFamily`, без другого списку.
6. **Зміну родини типу вже блокує публікація шаблону** (`ECR-TMPL-0422`). Отже рядок покриття «колонка змінила тип» стосується лише успадкованих конфліктів у старих версіях.
7. **Журнал.** План казав «запис у журнал змін структури» без імені порту; окремого порту для цього немає, запис іде через `IAuditWriter.WriteStructureChangeAsync(StructureChangeRecord, ct)`.
8. **Клієнт.** Ключі запитів живуть у спільному `src/Ecr.Web/src/api/queryKeys.ts` (гарячий файл зі своїм тестом). Матриця будується на наявній сітці `@revolist/react-datagrid` — без нових залежностей і без зміни lock-файла. Бібліотека компонентів — Mantine.
9. **Права.** Форма рядка сіду — `(код, група, ознака)`; права також перелічуються в `PermissionScopes.cs`. Сід нових прав — у файлі фічі, не в `00-prelude.sql`. Наявні `Report.ViewRegulatory`, `Report.ViewCampaign` не чіпаються.
10. **Типи дозволів і реєстри версійні** (`PermitTypeDef.Version` / `Status`, `RegistryDef.DefinitionVersion`). В'юхи `pt_*` і `reg_*` збирають поля за кодом по всіх опублікованих версіях, як стабільні в'юхи таблиць.
11. **Колонка дозволу може посилатись на групу типів** (`cfg.PermitGroup`). Приєднання «дозвіл типу X» для рядка з дозволом іншого типу дає порожні поля; для групи додають по приєднанню на тип.
12. **Імені стабільної в'юхи за кодами ніде взяти:** функції немає, правило вшите в генератор. Змінювати `05-rpt-views.sql` не можна без наслідків (відбиток `fn_ViewsFingerprint`, еталонний текст `_vN`). Тому надійніше читати імена з `rpt.ViewSlot`; якщо цього не досить — власна функція в новому файлі плюс тест, що звіряє її з реальними іменами всіх згенерованих в'юх.
13. **Порядок скриптів** задається в кількох місцях (`tools/setup-dev-db.ps1`, `tools/deploy-ecr.ps1`, `verify-sql-scripts.ps1`, `SqlServerFixture.cs`) — новий файл додається в усі. Точні рядки не звірялись.

### 15.3 Нові знахідки, яких у плані не було

- **Перегляд даних обходить права на документи.** Застосунок перевіряє доступ на кожен документ (`IAccessDecisionService.CanReadDocumentAsync`) і заборони на колонки. Процедура перегляду від власника віддала б рядки будь-якого проєкту. Варіанти: окреме право `ReportDataset.PreviewData` із записом у журнал, або перегляд лише за проєктами, які користувач може читати. **Вирішено людиною 03.12:** окреме право `ReportDataset.PreviewData` плюс обов'язковий фільтр за проєктом і запис у журнал; обробник перегляду має `Permission = "ReportDataset.PreviewData"`, процедура `rpt.usp_PreviewDataset` отримує обов'язковий `@ProjectId`.
- **Текст в'юхи збирається з даних користувача.** Коди — лише `[A-Za-z0-9_]` і через `QUOTENAME`; константи — літерали з подвоєнням лапок; жодного користувацького тексту в коментарях. Окремий тест із ворожими значеннями.
- **В'юхи `_m` може не бути** (генератор її пропускає, якщо не може розвести імена). Форма «місяць-рядок» тоді недоступна, і перевірка каже про це явно.
- **Шапка документа прив'язана до версії шаблону** (`HeaderFieldDef.TemplateVersionId`), а перенос версії може прибрати значення полів, яких немає в цілі. В'юха шапки після переносу показує лише те, що вціліло.
- **Архів.** Набори лише читають `arc.*` через стабільні в'юхи; жодних записів і змін архівних об'єктів план не передбачає.

### 15.4 Що не звірялось

- Мокапи не звірялись із компонентами застосунку — це ілюстрація розкладки.
- Сигнатури не компілювались. Типи `DiagnosticInfo`, `IAccessDecisionService`, `IAuditWriter` існують; решта імен нові.
- Одночасний запуск `usp_GenerateStableViews` і генератора наборів (замки) — лише за читанням коду, без прогону.
- Чи містить `rpt.ViewSlot` усе потрібне для пункту 12 — колонки таблиці не перечитувались.

## 16. D-NEW (25.12.2026): стабільні в'юхи замінюються по таблиці, а не цілим шаблоном

Змінює `D-525` в одному пункті: «DDL в'юх шаблону комітиться разом». Серіалізація записувачів шаблону лишається.

**Чому.** `ALTER VIEW` тримає в'юху закритою до коміту. Коли всі в'юхи шаблону мінялись однією транзакцією, читач першої чекав, доки зміниться остання: на копії великого шаблону — до 201 с. Звіт, який кілька хвилин читає одну нову й одну стару в'юху, кращий за очікування всіх: обидві читають живі дані.

**Правило.**

1. Одна таблиця — одна транзакція: широка в'юха, `_b`, `_m`, `_mm` і карта місць `rpt.ViewSlot` змінюються разом. В'юхи наборів `rpt.ds_*`, які з'єднують кілька таблиць, задача перебудовує після всіх стабільних.
2. Таблиця, чиї читачі не відпустили в'юху за межу очікування, лишається старою, решта — нові. Помилка `50424` називає, скільки таблиць готово і які чекають; задача повторюється сама. Рядок `T` у `rpt.ViewFingerprint` позначає готову таблицю незавершеного шаблону: повтор її не чіпає. Після завершення шаблону позначки зникають.
3. Таблиця, яку не вдалося створити з іншої причини, названа в `50422` з номером помилки й дією; решта таблиць — нові. Якщо водночас хтось чекає, спершу `50424`: інакше повторів не буде.
4. Незмінена в'юха не замінюється. Нова версія шаблону змінює текст в'юх усіх його таблиць (у тексті є перелік версій), тож публікація замінює всі, але кожну окремо.
5. Замок шаблону належить транзакції й береться заново для кожної таблиці. Обірваний виклик (межа часу, скасування, втрачене з'єднання, інструмент із пулом з'єднань) сервер відкочує, і він нікого не тримає. Між двома таблицями може увійти інший запуск: він прочитав стан шаблону пізніше, тому продовжує він, а попередній зупиняється з `50423` і більше нічого не пише. Хто пише зараз, каже рядок `W` у `rpt.ViewFingerprint`. Так старий стан ніколи не лягає поверх нового (`D-525`).
6. **Виняток.** Карта «проєкт → набір перейменувань» пишеться після останньої таблиці. Якщо набір, яким проєкт ще користується, зникає (проєкт отримав інший набір), нові в'юхи не знають старого, а старі — нового. Тоді всі таблиці й карта змінюються однією транзакцією, як раніше: інакше перейменована колонка певний час була б порожня.

Нових прав обліковому запису служби не потрібно.
