# Примітки до оновлення: аудит джерел і потоків розрахунку (lane `integ-aud-sources`, 12.2026)

Джерело: аудит безпеки джерел даних (SRC-1, SRC-2, SRC-4, SRC-5, SRC-6, SRC-7, AZ-4). Міграції немає.

## SRC-1. Адреса PI SQL Client — лише драйвер PI SQL Client

**Що змінилось.** Адреса джерела з транспортом PiSqlClient — рядок ODBC, а менеджер драйверів ODBC запускає будь-який
встановлений драйвер, названий у `Driver=`. Тепер дозволено рівно одну ціль:

- `Driver={PI SQL Client}` (дужки й регістр не важливі) або ім'я з нового ключа конфігурації `PiSqlClient:AllowedDrivers`;
- `DSN=<ім'я>` — лише якщо ім'я є в новому ключі `PiSqlClient:AllowedDsns` (типово порожньо, тобто `DSN=` заборонено);
- у рядку не може бути ключів `AttachDBFilename`, `Authentication` (крім `SqlPassword`), `ServerSPN`, `User Instance`,
  `Enclave Attestation Url`, `Server Certificate` не на локальному диску, `DBQ`, `DefaultDir` (як і для джерела Sql).

Правило діє і при збереженні джерела (422 `dataSourceEndpointDriverNotAllowed` / `dataSourceEndpointSqlForbiddenOption`),
і перед КОЖНИМ з'єднанням — зокрема для джерел, збережених до оновлення: збір, перевірка з'єднання й майстер такого
джерела відмовляють із повідомленням `endpointDriverNotAllowed` («виправте поле Endpoint»).

**Що зробити адміністратору до/після оновлення.**

1. Переглянути адреси джерел PI SQL Client (`/admin/sources`). Типова адреса з інструкції —
   `Driver={PI SQL Client};AF Server=<сервер>;AF Database=<база>;Integrated Security=SSPI` — працює без змін.
2. Джерело з `DSN=<ім'я>`: або замінити адресу на рядок `Driver={PI SQL Client};…`, або додати ім'я DSN у конфігурацію
   служби, напр. `appsettings.Production.json`: `"PiSqlClient": { "AllowedDsns": [ "PiSqlEcr" ] }`, і перезапустити EcrApi.
   Додавати лише системні DSN цієї машини, налаштовані на драйвер PI SQL Client.
3. Якщо драйвер PI SQL Client на машині зареєстровано під іншим ім'ям (перевірити: «Джерела даних ODBC (64-розрядна
   версія)» → «Драйвери»), додати це ім'я в `PiSqlClient:AllowedDrivers` і перезапустити EcrApi.

## SRC-7. PI SQL Client перевіряє DNS-ім'я сервера і при з'єднанні

Як і джерело Sql, адаптер PI SQL Client перед кожним з'єднанням ще раз розв'язує ім'я сервера з адреси й відмовляє
(`endpointForbidden`), якщо воно тепер веде на link-local/metadata (169.254.0.0/16, `fd00:ec2::254`, 0.0.0.0/8). Ім'я, що
не розв'язується, — не відмова політики (драйвер повідомить сам). Дій адміністратора не потрібно.

## SRC-5. Розклад синку потоку розрахунку — не частіше ніж раз на 5 хвилин

Збереження потоку (`POST /api/v1/calc-subjects/streams`, `PUT /api/v1/calc-subjects/{id}/stream`) відхиляє `scheduleCron`,
сусідні спрацювання якого ближчі за 5 хвилин (напр. `* * * * * ?`, `0 * * * * ?`) — 422 з полем `scheduleCron`. Уже
збережені розклади не змінюються, доки потік не зберігають знову; перевірити: розклади потоків на сторінці потоків розрахунку.
