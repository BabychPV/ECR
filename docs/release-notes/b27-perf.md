# b27-perf: швидкість читань (lane/integ-b27-perf)

Лише читання; даних, схеми БД і прав доступу не змінено. Нових `GRANT` немає: `GET /documents/years` читає `doc.Period`
через ту саму роль служби, що й календар проєкту.

## Зроблено

| Пункт | Було | Стало | Доказ |
|---|---|---|---|
| issues-year-batch: `GET /documents/{id}/calculation-issues?year=true` (doc 96) | 5355 SQL | ~960 SQL; тіло відповіді те саме (191 511 байт, `fc /b` без відмінностей) | копія live `EcrLandB26A`, власний хост; `CalculationReasonsReadCacheTests` + мутація |
| documents-years: список «Year» переліку документів | N календарів проєктів (пачками по 4) | один `GET /api/v1/documents/years` | `DocumentYearsApiTests` (видимість Allow/Deny), vitest, `DocumentsPage.periodFilter` |

## issues-year-batch

Рік читав 12 місяців послідовно, і кожен повторював читання рядків і комірок періодів-власників, екземплярів таблиці за рік
і правил версій. `CalculationReasonsReadCache` живе одну відповідь: пара (екземпляр, період) читається раз, екземпляри таблиці
за рік — раз на таблицю, правила версії — раз, комірки — пакетно, лише ті адреси, яких ще не читали (відсутня комірка не
перечитується). Фільтри доступу (`CanReadColumn`, `InPeriod(owner)`) застосовуються так само, як і раніше, до і після кешу.

## documents-years

Новий ендпоінт `GET /api/v1/documents/years` (право `Document.View`): роки періодів проєктів, які читач бачить
(`ListDocumentsHandler.ReadableProjects`, та сама межа, що в переліку). Клієнт: `features/documents/documentYears.ts`.

## Контракт

`contracts/openapi.snapshot.json` і `schema.d.ts`: лише додано `DocumentYearsResponse` і шлях `/api/v1/documents/years`.

## Не зроблено в цій lane

Див. картки в `.sync-local/ready`: perf-b25-2 (AC-1..AC-6) і rpt-sheetname-perf — не починалися (ліміт токенів сесії).
