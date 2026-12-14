# Примітки до оновлення: джерела даних без умовчань замовника (lane `integ-no-hardcode-src-a`, 12.2026)

Підстава: рішення людини 14.12 — дані PI/AF і зовнішніх баз лише потоки даних, без кодів, запитів і імен колонок замовника
в коді. Міграції немає, нових прав БД немає.

## AC-2. Імпорт складу газу: код джерела і запит — лише з налаштувань

**Що змінилось.** Код не має більше умовчань `Flert:Sync:DataSourceCode` і `Flert:Sync:CompositionQuery`; у
`appsettings.json` поставки обидва ключі тепер **порожні**. Без коду джерела імпорт («Імпортувати з FLERT» на сторінці
«Склад газу») до джерела не звертається: прогін завершується `Degraded` з `reason=notConfigured`, а в журналі служби —
попередження з іменем ключа, якого бракує. Те саме, якщо запиту немає ні в `Flert:Sync:CompositionQuery`, ні в каналі
секретів `ECR_Secrets__Sql__<код джерела>__CompositionQuery`.

**Що зробити адміністратору ДО оновлення** (інакше імпорт складу газу лише попереджає і нічого не читає). У файлі
майданчика `%ProgramData%\ECR\config\appsettings.Production.json` (його читають і Api, і воркер; MSI його не перезаписує)
задайте:

```json
{
  "Flert": {
    "Sync": {
      "DataSourceCode": "<код джерела складу газу в «Інтеграція → Джерела»>",
      "CompositionQuery": "<запит знімка, напр. EXEC <схема>.<процедура>;>"
    }
  }
}
```

Значення до оновлення — у `appsettings.json` поточної версії поруч з `Ecr.Api.exe` (ключі `Flert:Sync:*`): перенесіть їх
як є. Запит можна натомість задати змінною служби `ECR_Secrets__Sql__<код>__CompositionQuery` — вона має перевагу.

## AC-1. Майстер «Add PI data»: імена колонок для підказок ролей — з налаштувань

**Що змінилось.** Майстер підказує ключову колонку, початок, кінець і час зміни за іменами з нових ключів (через кому, у
порядку пріоритету): `Integration:SourceColumnHints:Key` (типово `ID,EventId,EventFrameID,ElementId`),
`Integration:SourceColumnHints:Start` (`StartTime`), `Integration:SourceColumnHints:End` (`EndTime`),
`Integration:SourceColumnHints:ChangedAt` (`Modified`). Типові — стандартні колонки вʼюх PI SQL Client. Псевдонім ключа
`EFID` вʼюх старої системи більше не підказується кодом: якщо він потрібен, додайте його в
`Integration:SourceColumnHints:Key` (наприклад, `ID,EFID,EventId,EventFrameID,ElementId`).

Це лише підказка до збереження: ролі вже збережених об'єктів джерела (`ext.SourceEntityColumn`, атрибут ключа) не
змінюються, збір іде за ними, як і раніше.
