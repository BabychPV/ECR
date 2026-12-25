# tools/document-move — зведення live в LANDUI2026 (b14, D-579, P-1125-ONEPROJ)

Разовий відрепетируваний скрипт (рішення людини 25.11): перенести документи **HSE400 98** і **HSE401 93** у
місячний проєкт **LANDUI2026** (там уже Land 96 і тестовий Land 100), зберегти значення, стани місяців і історію,
B80 (Land читає склад HSE400) — ті самі числа; потім прибрати HSE400_2026, HSE401_2026, TEST_COORD_2026, HSE400_GOLD
через UI. Дизайн: `.sync-local/DESIGN-document-move.md` rev 2 (+ огляд B1–B6, відповіді людини 25.11).

| Файл | Що робить |
|---|---|
| `Move-Document.ps1` | обгортка: `-Mode PreImage | Preview | Apply | Reverse`, запобіжники (бази `ECR`/`FLERT`/`EcrLegacyProd` — відмова; `EcrLandUi` — запис лише з `-AllowLive`; бекап цього вікна; причина ≥ 10 знаків; pre-image перед Apply) |
| `Move-Document.sql` | один документ, одна транзакція: замки → відмови → знімок → переключення `doc.Document` (+ порожній `TemplateId` = шаблон джерела) і ВСІХ `calc.CalculationRun` документа → Q-17 Apply цього документа за календарем ЦІЛІ (`@WriteLocked = 1`) → видалення невласних місячних копій лише за рівності з власником → перевірки → `aud.SecurityEvent DocumentMovedToProject` → запис післяпереносного стану в бокову базу (`Post<doc>_*`, лише Apply, та сама транзакція) → звіт. **Preview завжди відкочується (у самому SQL)** |
| `Export-PreImage.sql` | бокова база `EcrMovePre_<CorrelationId>`: документи, екземпляри, рядки, комірки, стилі, усі прогони з результатами/кроками/входами/проблемами, помилки формул, reopen, погодження; `dbo.Manifest` (комірки, контрольна сума, прогони, результати) |
| `Reverse-Move.sql` | повертає документ як у pre-image (прогони з ОРИГІНАЛЬНИМИ Id, без W-5 прогонів і reopen, без нових екземплярів/рядків), звіряє з `Manifest`; лише поки проєкт-джерело існує і лише якщо останній рух документа — Apply цього `CorrelationId`; перед записом порівнює поточний стан із післяпереносним і не затирає роботу людей мовчки (розділ Reverse) |
| `Parity-Baseline.sql` | набір паритету R2-4 (лише читання): Land 96/100 результати + контрольна сума, issues, formula errors, HSE400 значення місяців за (рядок, місяць), F_, HSE401 комірки, один робочий HSE400 року, `projectMismatch`, черга, rpt `_m` |
| `DocumentMove.Lib.ps1` | складання тексту SQL (той самий текст ганяють `DocumentMoveSqlTests` і Pester `DocumentMove-Lib.Tests.ps1`) |

Відмови перенесення (`51810`, перелік кодів у повідомленні й результаті `MoveBlocker`): `jobsRunning`, `archived`,
`sameProject`, `otherYear`, `templateNotInTarget`, `versionMismatch`, `singleDocument`, `keyClash`, `periodMissing`,
`workflowKindMismatch`, `columnRenames`, `projectRuns`; ✎ v2 (30.11): `pendingDelayed` (будь-який рядок `itg.PendingDelayedJob`), `unknownReference` (таблиця з `DocumentId`/`TableInstanceId`/`TableRowId`/`CalculationRunId` документа чи `ProjectId` джерела поза переліками в SQL — переглянути й додати), `instanceBound` (переозначення формул, помилки формул, вікна рядків, посилання подій на екземплярі, який Q-17 розкладає), `documentLimit` (замість `singleDocument`, коли є `cfg.Template.MaxDocumentsPerProject`); ✎ AC-42: `ownerAccess` (ціль у режимі власника, а власник документа `CreatedByUserId` неактивний, має заборону активної ролі або не має там рівня Write прямою роллю — без області чи з областю на ціль; роль через групу Windows SQL не бачить — призначити прямо), `directReference` (пряме посилання шукає документ шаблону у СВОЄМУ проєкті: у джерелі лишився б читач без джерела або сам документ читає шаблон, документ якого є в джерелі чи цілі); `waitingValues` (значення джерела, що чекають запису (`ext.WaitingCellValue`), їдуть за документом без змін: `MoveReport.WaitingValuesKept`, будь-яка різниця — `51844`; відмова — лише коли значення чекає в місячній колонці не свого періоду, а Q-17 переносить її комірки в інший період: повідомлення мовою користувача `-UserId` називає комірки, місяці, які їх тримають, і що зробити); `archived` — також будь-який рядок `arc.*` документа; після Q-17: `51811` конфлікти Q-17, `51812` невласна копія
≠ власника, `51813` значення місяця не у власнику, `51814` `projectMismatch`.

## Вікно (одне вікно стенда; продуктовий код b14 P1+P2 розгорнуто першим)

Усі кроки — координатор на машині стенда; **рядки з ⚠ потребують окремого слова людини** (запис у live).
`$cid` — один CorrelationId на все вікно, напр. `b14move-20261127`.

Усім командам `Move-Document.ps1` потрібен `-UserId <sec.User.Id SysAdmin>` (огляд M-5: SQL перевіряє роль
`SystemAdministrator` в Preview, Apply і Reverse — `51817`; у `DetailsJson` пишеться ще й `ORIGINAL_LOGIN()`).

| Крок | Дія | Доказ / стоп |
|---|---|---|
| W-1 ⚠ | HSE401 v14 у **HSE401_2026** (до перенесення): `tools/hse401/Update-Hse401Template.ps1 -Target Live -ProjectCode HSE401_2026` (diff `Formula` з `ColumnDto.expression`: 9 формул `[Period].Days` → довжина року; ✎ v2 AC-8: «уже з B75» хибно — на live v13 = `SubmitApprove`; оновлювач сам ставить чернетці `workflow-mode None` до publish, пункт різниці `WorkflowMode`) → migrate doc 93 → тиша перерахунку → Compare REAL = 0. **Потім (огляд M-6, DESIGN R2-3)**: пару LANDUI2026 × HSE401 (`doc.ProjectTemplate`, зараз v13) перевести на v14 — «Projects → LANDUI2026 → Templates → HSE401 → migrate» (B74 P3/P4; документів шаблону там ще немає), інакше W-3 відмовить `versionMismatch` (✎ репетиція 30.11: на копії пару без документів переведено від'єднанням і приєднанням — `DELETE /api/v1/projects/{LANDUI2026}/templates/{HSE401}` → `POST /api/v1/projects/{LANDUI2026}/templates {templateVersionId: v14}`; ✎ AC-9: оновлювач читає `TemplateColumnDto.formulaExpression` — без цього різниця `Formula` не бачилась, і v14 лишалась би з `[Period].Days`) | `Parity-Baseline`: `hse401.formulas.withPeriodDays = 0`, `withYearLength = 9`, `hse401.version` = v14; `hse401.cells.*` до/після W-1 рівні (у річному проєкті 365 = 365) |
| W-2 | ✎ v2 (AC-11): спершу ДРЕНАЖ при ПРАЦЮЮЧОМУ воркері — `itg.JobProgress` Queued/Running = 0 і `itg.PendingDelayedJob` = 0 (завислий `Running` не вбивати: SQL відмовить `jobsRunning` з переліком; на live — стоп і питання); і лише потім зупинити `EcrWorker` (як `deploy-ecr.ps1`), оголосити тех. вікно; `jobs.queuedOrRunning = 0`; повний бекап; `sqlcmd … -i Parity-Baseline.sql -v Land=96 Land2=100 Hse400=98 Hse401=93 Year=2026 -o before.txt`; `.\Move-Document.ps1 -Database EcrLandUi -Mode PreImage -Documents 93,98 -CorrelationId $cid -UserId <id>` | `before.txt`, `EcrMovePre_$cid.dbo.Manifest` (комірки, контрольна сума, Id прогонів, `SideRows`) |
| W-2½ | ✎ v2 (AC-13): розгорнути НОВИЙ код (джерело Land = HSE400 свого проєкту / direct-ref) при ЗУПИНЕНОМУ воркері; воркер лишається зупиненим до кінця W-4; жодного перерахунку Land між розгортанням і W-4 (до коміту переносу Land 96 під новим кодом не читає HSE400: doc 98 ще в HSE400_2026) | `/health` API зелений; ✎ AC-43: старт API ставить `IReportViewsJob` (усі шаблони) — з `Queued` W-3 відмовить `jobsRunning`. Переконатись, що в черзі ЛИШЕ він (`itg.JobProgress`, `itg.PendingDelayedJob` = 0), запустити воркер до його завершення, знову зупинити; Queued/Running = 0 і воркер зупинено до W-3 |
| W-3 | `.\Move-Document.ps1 -Database EcrLandUi -Mode Preview -Documents 93,98 -TargetProject LANDUI2026 -CorrelationId $cid -UserId <id>` | звіт `MoveReport` за ПРАВИЛАМИ (огляд B4): doc 98 — `Q17Conflicts 0`, `Q17CopiesWritten = NonOwnerCopiesRemoved` **= кількості непорожніх січневих копій M02..M11 у `before.txt` (огляд L-3; на копії 25.11 — 1750 = 175 × 10)**, `NonOwnerCopiesLeft 0`, `OwnerMismatch 0`, `ProjectMismatch 0`, `RunsRekeyed ≥ 1`; doc 93 — `Q17CopiesWritten 0`, `ChecksumBefore = ChecksumAfter`; `RightsDelta` без `lose` (огляд M1, L-4: deny і `ScopedAssignment` враховано) |
| W-4 ⚠ | `.\Move-Document.ps1 -Database EcrLandUi -Mode Apply -Documents 93,98 -TargetProject LANDUI2026 -CorrelationId $cid -UserId <id> -Reason 'b14: one project LANDUI2026 (human 25.11)' -ConfirmBackup <bak W-2> -AllowLive` (бере замки продукту `ecr:doc-structure`/`ecr:sheet-edit`; відмовляє `51816`, якщо документ змінився після pre-image) | звіт Apply = звіт Preview |
| W-4½ | ✎ v2 (AC-16): ПІСЛЯ Apply і ДО W-5 — перезапуск `Ecr.Api` і запуск `EcrWorker` (кеш графа залежностей `d{Count}:{Max}:{openPeriods}` не бачить зміни `ProjectId`) | `/health` зелений; воркер працює; ✎ AC-43: дочекатись завершення `IReportViewsJob` після старту API (Queued/Running = 0), лише тоді W-5; жодного перерахунку до W-5 |
| W-5 ⚠ | (воркер уже запущено в W-4½) document Reopen doc 98 для 202601–202609 (причина «b14 move: recalc HSE400 by month»); перерахунок doc 98 **202602…202611, а 202601 ОСТАННІМ** (огляд B2: до цього F_ лишаються з прогону 10181, який D-560 видаляє, щойно прогін 202601 стає актуальним — він є в pre-image; огляд L-6); жодного перерахунку Land, поки 202601 doc 98 не актуальний; закрити reopen | `hse400.currentF` = W-2 (за (рядок, код виходу)); ✎ v2 (AC-19): стани місяців doc 98 = стани doc 96 (календар LANDUI2026 «як у Land»: 01–09 Closed, 10 Grace, 11 Open, 12 Scheduled; активних reopen 98 = 0 — окремого вікна правки для HSE400 немає) |
| W-6 | UI (SysAdmin): HSE400 березень і листопад — значення й F_; HSE401 відкривається на «Year 2026» (292 437 значень), правка комірки й **повернення того самого значення** (тоді стан = післяпереносний, Reverse її втратою не вважає; неповернена правка дасть `51840`); `GET /documents/93/tables?periodKey=202611` — рядки якоря (B1); перерахунок doc 93 у LANDUI2026 — `hse401.cells.calculated` = W-1 (B5, N1) | — |
| W-7 | перерахунок Land 96 202610/202611; `Parity-Baseline … -o after.txt`; diff з `before.txt` | усі рядки рівні, крім позначених «changes by design»; `projectMismatch 0`; `hse400.workDocumentsOfYear = 98` |
| W-9 ⚠ | **одразу після W-7** (людина 25.11: «одразу у вікні»): deletion-preview HSE400_2026 і HSE401_2026 → «дозволено»; видалення через UI | після цього Reverse неможливий — відкат лише RESTORE (окреме слово людини) |
| W-10 | після першого нічного: повтор W-7 (`Parity-Baseline` = `after.txt`, `projectMismatch 0`) | рівні; розбіжність — лише RESTORE |

**Порядок документів і `directReference` (AC-43).** `-Documents 93,98`: спершу 93, потім 98. Пряме посилання (`DOCVALUE`)
шукає документ шаблону у проєкті читача; якщо HSE401 (93) читає HSE400, то за порядку `98,93` документ-джерело вже був би в
LANDUI2026, і перенесення 93 відмовило б `directReference`. За `93,98` 93 переїздить, поки HSE400 немає ні в його проєкті, ні в
цілі, а 98 приходить до читачів (Land 96/100, 93) — це мета переносу. Preview кожного документа йде окремою транзакцією з
відкатом, тож показує його БЕЗ сусіда. Якщо відмова `directReference` є, зняти причину до W-3, не обходити: читач у
проєкті-джерелі — перенести першим або прибрати посилання новою версією шаблону (чернетка без `DOCVALUE` → публікація →
migrate документа); власне посилання документа, джерело якого є в проєкті-джерелі чи цілі, — так само новою версією без
посилання, а після переносу повернути його наступною версією. Потім новий PreImage (новий `CorrelationId`): старий дасть `51816`.

**Користувачі (AC-43)** — поза системою від W-2 до кінця W-9: правка між PreImage і Apply дає `51816`, між Apply і Reverse —
`51840`/`51839`.

**`instanceBound` (AC-43)** — також стилі й частини дозволів на місячних колонках не свого періоду та чинні замки рядків і
обговорення таблиць, які Q-17 розкладає по місяцях: зняти/завершити їх до PreImage (стиль — очистити, замок — звільнити).

**Власник документа (AC-43).** `MoveReport.OwnerWarning` (обгортка друкує WARNING, також коли ціль ще Legacy): власник не має
в цілі рівня Write прямою роллю (без області або з областю на цю ціль) — видати роль ДО ввімкнення режиму власника. Роль через
групу Windows SQL не бачить.

**Стоп (R2-5):** будь-яке число Preview поза правилами W-3 → стоп до Apply. Після Apply будь-яка розбіжність
паритету, `projectMismatch > 0` чи збій W-6 → `-Mode Reverse -ReversePreview` по одному документу (лише до W-9). `LostChanges 0` → Reverse, повторна звірка з
`before.txt`. `LostChanges > 0` — це робота людей після перенесення: перелік `ReverseLoss` показати людині; без її слова
`-AcceptLoss` не вживати (варіанти — внести правки знову після Reverse або RESTORE).

### ✎ v2 (30.11, DESIGN §v2 + огляд AC-8…AC-22) — що змінено проти v1

Зміни внесено в рядки таблиці вище. Вилучено застарілі кроки: **W-0** (P1/P2/`YearEditWindow` уже в `main`, b23) і **W-8** (TEST_COORD_2026 і HSE400_GOLD видалено 29.11). Нумерація решти кроків не змінена; нові — W-2½ і W-4½.

- **Reverse (AC-14)**: Reverse-Move — лише разом із відкатом коду per-project (або до його розгортання): під новим кодом після Reverse Land 96 не знайде HSE400 у LANDUI2026.

## Reverse (лише до W-9)

✎ AC-43: **перед Reverse (і ReversePreview)** — користувачі поза системою; дочекатись порожньої черги при ПРАЦЮЮЧОМУ воркері
(`itg.JobProgress` Queued/Running = 0, `itg.PendingDelayedJob` = 0), потім **зупинити `EcrWorker`**. Інакше відмова `51810`
(`jobsRunning` / `pendingDelayed` з переліком); завислий `Running` не вбивати — стоп і питання. Після старту API знову дочекатись
`IReportViewsJob`. Порядок — зворотний до переносу: 98, потім 93.

```powershell
.\Move-Document.ps1 -Database EcrLandUi -Mode Reverse -ReversePreview -Documents 98 -CorrelationId $cid -UserId <id>
.\Move-Document.ps1 -Database EcrLandUi -Mode Reverse -Documents 98 -CorrelationId $cid -UserId <id> -ConfirmBackup <bak> -AllowLive
# те саме для 93 окремо: один документ за виклик (AC-31); свідома втрата, лише за словом людини:
#   ... -AcceptLoss -ExpectedLostChanges <LostChanges з ReversePreview цього документа> -Reason '<>= 10 знаків>'
```

- Бекап для Reverse — **свіжий, знятий перед Reverse** (огляд L-10; `-BackupMaxAgeHours`, типово 12): бекап W-2
  не містить змін після Apply.
- Reverse відновлює комірки, стилі, ручні значення формул (`doc.CellFormulaOverride`), рядки, екземпляри, прогони
  з оригінальними Id і статусами, reopen; **відмовляє `51839`**, якщо після перенесення з'явились/зникли погодження,
  замки рядків, передачі, частини/сегменти дозволів, обговорення, зв'язки джерел чи вікна рядків (огляд M-7) — тоді
  рішення вручну або RESTORE. Інші колонки документа/екземплярів перенесення не змінює (лише `ProjectId`, `TemplateId`
  документа, `ProjectId`/`Status` прогонів, `ModifiedAt` рядків — усе повертається).
- ✎ AC-27: **відмовляє `51842`**, якщо документ не перенесено цим `CorrelationId`, його вже повернуто чи перенесено знову,
  або в боковій базі немає повного післяпереносного стану.
- ✎ AC-28/29/30 (замінює перевірку AC-24 за `aud.CellChange`): Apply в кінці своєї транзакції, під замками, записує стан
  документа в `EcrMovePre_$cid` (`Post<doc>_*`); Reverse порівнює з ним поточний стан. Джерела аудиту й час записів не
  важать. **`51840`** — поточний стан відрізняється там, де Reverse пише; **`51839`** — змінилось те, чого Reverse не
  повертає (тут `-AcceptLoss` не діє).

  | Таблиця | Що робить Reverse | Як видно правку після перенесення |
  |---|---|---|
  | `doc.CellValue` | замінює на pre-image | введена комірка (`IsCalculated = 0`, непорожня) додана/змінена/зникла; обчислена поверх введеної — лише якщо є `aud.CellChange` вводу (не `Recalculation`/`CalcError`/`CalcErrorResolved`) |
  | `doc.TableRow` | видаляє нові, повертає поля | зник/змінився (зміст без `ModifiedAt`); новий живий — крім рядків шаблону (`RowDefId`) і дзеркал ключа, що жив після перенесення в тій самій таблиці року |
  | `doc.TableInstance` | видаляє нові | зник/змінився; новий сам по собі — не робота (створюється читанням), його рядки й комірки рахуються вище |
  | `doc.CellStyle`, `doc.CellFormulaOverride` | замінює на pre-image | будь-яка різниця змісту |
  | `doc.DocumentPeriodReopen` | видаляє нові | новий із причиною, що не починається з `b14 move: recalc` (причина W-5) |
  | `doc.Document` (`ProjectId`, `TemplateId`) | повертає | не ті, що поставив Apply → `51842` |
  | `calc.CalculationRun/Result/Step/Input/RowStatus/Issue`, `calc.FormulaError` | видаляє нові, повертає pre-image | не порівнюються: вихід розрахунку, після Reverse перераховується (нижче) |
  | погодження, передачі (й отримувачі), замки рядків, частини/сегменти дозволів, обговорення (повідомлення, згадки), аркуші-копії (`doc.DocumentSheet`), знімки подання | не чіпає | зміст проти післяпереносного (не лише кількість) → `51839` |
  | `ext.SourceEventLink`, `ext.RowWindowValue` | не чіпає | кількість проти pre-image (`SideRows`) → `51839` |
  | `ext.WaitingCellValue` | не чіпає | ті самі комірки, що чекають (кількість і контрольна сума ключів, `SideRows`), інакше → `51839`; інше значення чи рішення не заважає |

  Apply так само звіряє з pre-image зміст усіх шести відновлюваних таблиць `doc.*` (`51816`) — правка між PreImage і Apply
  не ввійде мовчки в післяпереносний стан.
- ✎ AC-31: `ReversePreview` нічого не змінює і **не** відмовляє на втратах: `ReverseReport.LostChanges`/`LostKinds`/`Verdict`
  і перелік `ReverseLoss` (перші 500). Запис із втратами — лише `-AcceptLoss -ExpectedLostChanges <LostChanges> -Reason …`;
  інше число → `51843` (хтось змінив документ після Preview). Причина й числа — у `DetailsJson` події `DocumentMoveReversed`.
- Потім (огляд B3): перерахунок Land 96/100 за 202610/202611 і `Parity-Baseline` = `before.txt` — витіснені після
  перенесення прогони Land у pre-image не входять.
- Записи `aud.*` перенесення (у т.ч. `Migration` за періоди 202602…202611) лишаються: журнал незмінний (тригери
  забороняють UPDATE/DELETE, огляд L-9). Після Reverse документ знову річний, і перший нічний може поставити
  перерахунок doc 98 за цими місяцями; річний проєкт таких періодів не має — очікувано задача відмовляє без змін даних
  (**не перевірено в lane — перевірити на репетиції після Reverse**: `itg.JobProgress` і стан doc 98).
## Репетиція (НЕ виконано в lane — копія live на іншому ПК)

Двічі на копії live, знятій у день вікна (огляд B4: рівність із live — за правилами, не за числами):
W-1…W-7 повністю, далі один нічний прогін (W-10), далі `Reverse` після W-5-еквівалента (огляд B3) → `Parity-Baseline` =
`before.txt`; плюс повний перерахунок року Land 96 до/після на копії (Reopen 202601–202609) — diff 0 (M4 (3)).
