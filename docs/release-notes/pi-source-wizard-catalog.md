# Примітки до оновлення: PI-джерело, каталог вʼюх RTQP і попередній перегляд (integ-pi-source-wizard, ланка 1)

Джерело: макет `pi-source-mockup-1211` (погоджено 11.12), DESIGN `pi-source-wizard-DESIGN.md`. Схема бази не змінюється;
нових об'єктів бази, яких кличе застосунок, немає — нових `GRANT` не потрібно.

## Каталог з'єднання PI SQL Client

**Що змінилось.** Корінь каталогу (`GET /api/v1/data-sources/{id}/catalog`) тепер показує вʼюхи `[Master].[Category].[…]`
(вид `TemplateView`) **без налаштування**: список береться з
метаданих ODBC драйвера PI SQL Client (те саме дерево, що в PI SQL Commander). Раніше вʼюхи з'являлися лише за ключем
`PiSqlClient:CatalogViewsQuery`; якщо ключ заданий — він і далі має перевагу. Табличні функції схеми (вид
`TableFunction`) у дереві з'являться разом з екраном майстра; їхні колонки вже віддає ендпоінт нижче.

## Нові ендпоінти (право `Integration.Manage`, у PI — лише читання)

- `GET /api/v1/data-sources/{id}/objects/columns?kind=TemplateView|TableFunction&name=…` — колонки вʼюхи чи функції з
  типом і підказаною роллю (`ID` → Key, `StartTime` → Start, `EndTime` → End, `Modified` → ChangedAt, числа → Value,
  текст → Text). Вʼюхи немає — `422` (`err.ECR-INT-0422.sourceViewMissing`).
- `POST /api/v1/data-sources/{id}/objects/preview` — перші рядки (типово 5, до 100) вʼюхи від найновішого за `StartTime`
  або власного запиту RTQP: лише один `SELECT`, межі вікна — параметри `@PeriodStart`/`@PeriodEnd` (типово останній 31 день).
  Нічого не зберігається.

**Межі очікування.** Колонки — як каталог (`Integration:CatalogTimeoutSeconds`, типово 10 с); перегляд — не менше 30 с.
PI не відповів — `503 ECR-INT-0503`.

**Перевірено на живому PI (11.12, лише читання).** `Flert_real`: 6 вʼюх у корені, `FlareEventFull_Manual_V` — 18 колонок
з типами, перегляд 5 рядків ~0,3 с.
