# hse400-direct-ref: перехід Land на пряме читання HSE400 (P3)

`REGFIELD(REGFIND('LAND_HSE400_COMPOSITION', [Period].Year, <місяць>, <потік>, <показник>), 'VALUE')` →
`DOCVALUE('HSE400', <потік>, <показник>)`. У тексті не лишається ні року, ні місяця, ні документа, ні проєкту (людина 30.11).
Лише продуктовий API; SQL — тільки SELECT у звірці паритету.

| Файл | Що робить |
|---|---|
| `Convert-Hse400Refs.ps1` | `-Mode Preview` (GET, нічого не пише) / `Apply` / `RollbackPreview` / `Rollback` |
| `Hse400DirectRef.Lib.ps1` | розбір тексту, план, застосування, відкат, порівняння (Pester: `tools/tests/Hse400-DirectRef.Tests.ps1`) |
| `Parity-DirectRef.ps1` | `-Mode Capture` (SELECT) до і після, `-Mode Compare` (вихід 0 — паритет, 2 — різниці) |

## Порядок у вікні (AC-7)

1. Розгорнуто P1+P2, воркер зупинено, document-move зроблено: HSE400 і Land — в одному проєкті. Правок HSE400 між розгортанням і кроком 5 немає.
2. `Parity-DirectRef.ps1 -Mode Capture` → `before`.
3. `Convert-Hse400Refs.ps1` (Preview): `formulas-before-after.csv`, `*-before.ecrs` / `*-after.ecrs`, `refusals.csv`, `gaps.txt`, `dead-formula-rows.csv`, `old-versions.csv`. Вихід 2 — є відмови, далі не йдемо.
4. `-Mode Apply`: чернетки шаблону й методологій → звірка чернетки з планом → публікація методологій (їхні золоті випадки рахують DOCVALUE) → публікація шаблону → `migrate-version` Safe (спершу сухий прогін УСІХ проєктів) → звірка залишків. Повторний Apply нічого не пише.
5. `Capture` → `after`, `Compare`. Погоджені періоди звіряються без Reopen: зміна рядка погодження — сама різниця. Відкриті періоди — перерахунок, ще раз `Capture` і `Compare`.

Потрібні два облікові записи: автор (`Template.Edit`, `Template.Publish` — публікатором, `Calculation.EditFormula`, керування проєктом) і публікатор
(`Calculation.Publish`, `Template.Publish`): публікатор версії методології — не її автор. Паролі — `PSCredential` викликача або змінні середовища.

## План вікна (коротко)

Часи — з репетиції 30.11 на копії live (492 формули, 5 скриптів, документи Land 96/100/101/102).

| Крок | Команда | Далі лише якщо |
|---|---|---|
| 0 Передумови | бекап; P1+P2 розгорнуто; document-move W-2…W-5 (tools/document-move) зроблено; черга порожня; вікно оголошено: правок HSE400 і Land немає | `itg.JobProgress` Queued/Running = 0 і `itg.PendingDelayedJob` = 0 |
| 1 До | `Parity-DirectRef.ps1 -Mode Capture -Database <база> -Documents 96,100 -OutDir <dir>\before` | усі набори непорожні (`results`, `cells`) |
| 2 Preview (~4 хв) | `Convert-Hse400Refs.ps1 -BaseUrl <url> -Credential $author -OutDir <dir>\conv -ExpectFromVersion 1.0.21.0` | код виходу 0: 492 формули, 5 скриптів, 0 відмов |
| 3 Apply (~30 хв: ~25 хв чернетка по ~2,5–3 с на формулу, далі публікація й перенос) | те саме + `-Mode Apply -PublisherCredential $publisher -Database <база> -ConfirmStand <host:port>/<база>` (live ще `-AllowLive`) | `Apply done`; воркер працює (перенос — фонова задача) |
| 4 Перевірка | дочекатись порожньої черги (перенос сам ставить перерахунок залежних відкритих місяців); `Capture` → `after`; `Compare -Before … -After …` | `PARITY: 0 differences`; рядки `approved …: 0`; у звіті Capture: нова версія — `composition 0, DOCVALUE 492` |
| 5 Відкат (за потреби) | `-Mode RollbackPreview`, далі `-Mode Rollback -StateFile <dir>\conv\apply-state.json` + ті самі параметри запису; потім крок 4 | документи на v24, скрипти — старий текст новою версією, `PARITY: 0 differences` |

Переривання Apply: запустити ще раз з тим самим `-OutDir`; повний повторний Apply — `Nothing to convert: 0 writes`. Якщо обірвано ДО публікації шаблону, чернетку з новим
номером видалити (або інший `-NewVersion`), чернетки методологій — розібрати: без цього Preview відмовить.

## Лічильник посилань (AC-11)

```sql
SELECT v.Status, COUNT(*) FROM cfg.FormulaDef f JOIN cfg.TableDef t ON t.Id = f.TableDefId JOIN cfg.SheetDef s ON s.Id = t.SheetDefId
JOIN cfg.TemplateVersion v ON v.Id = s.TemplateVersionId
WHERE f.IsDeleted = 0 AND f.Expression LIKE '%LAND[_]HSE400[_]COMPOSITION%' GROUP BY v.Status;   -- 0 Draft, 1 Published, 2 Deprecated
SELECT v.Status, COUNT(*) FROM calc.MethodologyVersion v WHERE v.ScriptText LIKE '%LAND[_]HSE400[_]COMPOSITION%' GROUP BY v.Status;
```

Після Apply старі тексти лишаються в не чинних версіях (репетиція: 1 915 у 14 опублікованих v2…v24 і 41 у чернетці 1.1.1.9999; 25 версій скриптів, з них чинних 0).
Вони не рахуються: версію документа дає `doc.ProjectTemplateVersion` (один крок — v25), формули обчислює лише `RecalculationService` за цією версією; `Reporting`,
архів, `calc.SubmissionSnapshot` і порівняння версій обчислювача не мають (читають збережені значення). Рішення (DESIGN AC-11): v2…v24 вивести з обігу після вікна
(v24 — лише коли відкат більше не потрібен); лічильник «0 посилань» — за статусами Draft і Published.
## Відмови (нічого не записано)

| Код | Коли |
|---|---|
| `unknownShape` | інша форма виклику, поля, ключа, потоку чи показника; формула рядка або комірки; чинна версія методології — рушій формул |
| `monthMismatch` | місяць-літерал ≠ `MonthNumber` колонки або колонка не місячна |
| `yearNotPeriod` | рік — не рік періоду |
| `codeNotUnique` | потік — не рівно одна таблиця, показник — не рівно один рядок (літерал: у кожній таблиці; із `LAND_HSE400_SUBSTANCE`: хоч в одній, прогалини — у `gaps.txt`, там сьогодні теж `#N/A`) |
| `yearlyPeriod` | проєкт Land не місячний або номер періоду ≠ місяцю його кінця (AC-19) |
| `wrongStart` | інша опублікована версія; документ не на ній; HSE400 не в проєкті Land; немає прив'язки; чернетка методології; дві чинні версії за рік; зайнята дата |
| `countMismatch` | не 492 формули або не 5 методологій (`-ExpectFormulas`, `-ExpectMethodologies`) |
| `leftover` | старий код лишився в тексті (коментар) або після Apply |

Зупинка ПІСЛЯ перших записів (чернетка не збіглася, діагностика скрипта, сухий прогін переносу) лишає чернетки для огляду й нічого не публікує далі;
`apply-state.json` пишеться після кожної публікації.

## Відкат

| Крок | Що потрібно |
|---|---|
| `-Mode RollbackPreview -StateFile <…>\apply-state.json` | файл стану прогону Apply |
| Методології: старий текст новою версією, дата чинності «чинна + 1 день» | у силі саме наша версія; старі версії методологій (їх Apply не чіпає); публікатор |
| Документи: `migrate-version` на v24 (Safe) | v24 — `Published` (не виводити з обігу до P4); сухий прогін без втрат і зачеплених погоджених аркушів |
| Числа після відкату | рядок `HSE400_LAND_COMPOSITION` з `readFromDocument`, довідник складу й підміна — до P4; перерахунок лише відкритих періодів, без Reopen |
| v25 і нові версії методологій | лишаються опублікованими й не використовуються; повторний `-Mode Apply` (з новим `-OutDir`) бере ту саму v25 і лише знову переводить скрипти й документи (репетиція: ~3 хв, паритет 0) |

## Не робиться тут

- Старі версії шаблону v2…v23 не виводяться з обігу й не конвертуються (AC-11): перелік — `old-versions.csv`.
- Рядки `calc.MethodologyFormula` версій-скриптів (`dead-formula-rows.csv`): рушій їх не рахує, продукт не дає їх змінити чи видалити (`scriptManaged`), клон версії їх копіює.
- Довідник, прив'язка, підміна — P4.
