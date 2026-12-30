# Розбиття `Ecr.Api.Tests` на шарди у восьми частинах (з 2026-11-21; раніше сім, п'ять) для `tools/verify-all.ps1`.
#
# ⚠ Дані, а не код: скрипт читає цей файл і будує з нього фільтри
# `dotnet test --filter`. Префікси — початок імені класу ПІСЛЯ
# `Ecr.Api.Tests.` (літера класу або підпростір імен із крапкою).
#
# ⛔ Шард із `Rest = $true` має бути рівно один і не має префіксів: його
# фільтр — ЗАПЕРЕЧЕННЯ префіксів усіх інших шардів. Тому тест не може
# випасти з розбиття і не може потрапити у два шарди, хоч би які класи
# додавалися; новий клас лише зсуває баланс. Літери, яких зараз немає
# (K, Q, X, Y, Z), і некласи Security.* на `S` ідуть саме сюди.
#
# ⚠ `Part` — до якого кроку `verify-all.ps1` належить шард:
# 1..7 — «Тести API (частина N)». Остання частина (з шардом-залишком) — точне
# доповнення решти (заперечення їхніх префіксів), як і до шардів.
#
# Замір 2026-09-28 (локально, SQL Server Developer, один процес, trx):
# 527 тестів, 118 класів, сума тривалостей 545.2 с, стіна 558.7 с.
# `Seconds` — сума тривалостей тестів шарда з того заміру; скрипт розподіляє
# шарди між процесами за цими числами. Перекіс лагодиться перенесенням
# префікса між шардами з новим заміром, а не новим кроком.
#
# Стіна обох частин через `verify-all.ps1 -Only 'Тести API (частина 1)',
# 'Тести API (частина 2)'` того ж дня, машина під чужими прогонами:
#   K=1 — 580 с (239 + 288 = 527 тестів);
#   K=2 — 570 с (найдовший процес — шарди 4+6, 6.0 хв);
#   K=3 — 269 с (шарди 1–6: 2.37 / 2.03 / 2.53 / 1.90 / 1.59 / 1.86 хв).
#
# ✎ 2026-10-12 (CI-швидкість): ЧОТИРИ частини замість двох. Замір CI
# (`dev/integration`, run 38246048678, журнали `server-part (api-1/api-2)`):
# сума тривалостей тестів 1708 с (962 тести) + 1121 с (950 тестів) = 2829 с,
# стіна кроку «Тести API» 32.8 і 24 хв при одному процесі на частину. Тепер
# ~700 с суми на частину (≈ 14 хв стіни + ~4 хв складання/контейнер).
# `Seconds` нижче — суми тривалостей за класами з тих журналів (сума по префіксу);
# `Security.` розбито на `Security.D/H/S` (на нього одного 844 с), решта
# `Security.*` і літери S/U/A лишаються в залишку (`Part = 4`, ~710 с).
# Частини 1–3 — об'єднання префіксів своїх шардів; частина 4 (шард-залишок) —
# заперечення префіксів усіх шардів частин 1–3. Сторож
# `ApiTestShardsTests` (Architecture) звіряє це з дійсними класами в `tests/Ecr.Api.Tests`.
#
# ✎ 2026-10-22 (rc30, run 39807105785): замір 2026-10-12 застарів — api-3 (D, N, E, P, T, H)
# ішла 27:06 при 661 тесті (сума тривалостей 1089 с; один `DocumentVersionMigrationTests`
# дає 371 с, `EditAssignmentsApiTests` 124 с), тоді як api-1/2/4 — 11–13 хв (суми 365 / 428 / 386 с).
# Фіксовані накладні на частину ~280–370 с. Нові `Seconds` — суми тривалостей тестів за
# префіксами з того ж журналу; прогноз сум на частину: api-1 542, api-2 475, api-3 595, api-4 656
# (≈ 14.5–15.6 хв стіни, ціль правила — ≤ 20 хв). Префікс `D` розкрито в
# `DocumentVersionMigration` (решта `D*` — у залишок), `N` → частина 1, `T` → частина 2, `P` → залишок.
#
# ✎ 2026-10-22 (повторне перебалансування, push-CI run 39829052322): попередній замір
# недооцінив залишок — api-4 (Rest) ішла 26.1 хв при сумі тривалостей 1101 с (а не 656 с):
# залишок містив ВСІ `S*`, `P*`, `D*` (крім DocumentVersionMigration), `A*`, `U*` і майже
# весь `Security.*` (C/R/P/L/E/N/U/G/T/A/V/M). Факт по частинах (крок «Складання, тести,
# розгортання» / сума тривалостей тестів): api-1 665/404 с, api-2 820/480, api-3 918/616,
# api-4 1512/1101. Тести йдуть послідовно (одна колекція), тож стіна кроку ≈ 175 + 1.215 × сума,
# стіна job ≈ крок + ~55 с. Сума по всіх класах 2601 с → ЧОТИРИ частини дають ≥ 17 хв при
# ідеальному балансі, тому ПЯТЬ частин (api-1…api-5, ≈ 500–540 с суми, прогноз стіни
# job ≈ 14–15 хв). `Seconds` нижче — суми тривалостей за префіксами з того ж журналу.
# Частини 1–4 — об'єднання префіксів, частина 5 (залишок) — D* (крім
# DocumentVersionMigration) 137 + P* 146 + S* 256 = 539 с + Security.F/I (0 с) і майбутні класи.
#
# ✎ 2026-10-22 (третя ітерація, повний CI run 39840575446 на п'яти частинах): факт кроку
# «Складання, тести, розгортання» / сума тривалостей тестів: api-1 1299/890 с (job 22.3 хв,
# >20), api-2 950/556, api-3 449/251, api-4 669/375, api-5 643/332. Модель за п'ятьма
# точками: крок ≈ 184 + 1.286 × сума, job ≈ крок + ~55 с; `Seconds` частин 1 і 2 раніше
# були занижені майже вдвічі. Для job ≤ ~15 хв сума на частину ≤ ~500 с (усього 2404 с →
# ~480 с). Перенесено: `Security.D`, `I`, `J`, `W` частина 1 → 3; `N` частина 1 → залишок
# (частина 5); `M` частина 2 → 4. Нові суми 492 / 454 / 499 / 477 / 481 с, прогноз job
# 14.6 / 13.3 / 14.7 / 14.0 / 14.2 хв. `Seconds` — суми за префіксами з журналів цього run;
# залишок = 332 с (колишній) + N 149 с.
# ✎ 2026-10-23 (четверте, фінальне перебалансування; push-CI run 39903854609): факт job /
# крок / сума тривалостей за логом, с: api-1 7.9 хв/417/225, api-2 10.4/567/230, api-3 21.0/1210/697,
# api-4 14.7/824/370, api-5 19.1/1107/516. Модель: стіна кроку тестів ≈ 1.45 × сума за логом,
# + складання/рестор 1:50…3:10, тобто job ≈ 1.45 × сума + ~190 с. Перекіс: api-3 = DocumentVersionMigrationTests
# (≈ 344 с) + Security.DenyRead (86 с) + решта; api-5 (залишок) містив N і P. Нова розкладка:
# DocumentVersionMigration + дрібні Security.* окремою частиною 3; N, P, M, Security.R — у частину 4;
# залишок (D*, S*, Security.E/H/N/S, Security.F/I) — частина 5. Суми по префіксах нижче — повторний розбір
# того ж run за рядками «Passed … [N s]» (по класах, точність до секунди, тож ≈ 1.2 × сума за логом);
# по частинах 538 / 526 / 515 / 520 / 539 (розкид ±3 %). Прогноз job ≈ 12–14 хв для всіх п'яти частин.
# Нового розкиду немає сенсу гасити ітераціями: новий клас лише зсуває баланс, залишок підхоплює все невказане.
# ✎ 2026-10-24 (п'яте перебалансування, СІМ частин; правило 5 CLAUDE.md, «Пришвидшення CI» 24.10):
# замір шести успішних повних прогонів 24.10 (40101368351 dev/integration, 40099684508, 40097789488,
# 40078665029, 40077375686, 40067955901). Факт job, хв (мін…макс): api-1 11.4…19.6, api-2 10.6…16.6,
# api-3 10.6…13.5, api-4 13.9…14.5, api-5 11.6…18.1; стіна прогону 17.3…22.7 хв. Той самий набір тестів
# дає суму тривалостей за логом із розкидом до 1.7× між раннерами (api-1: 407…696 с;
# DocumentVersionMigrationTests 246…359 с, EditAssignmentsApiTests 52…112, Security.DenyRead 42…91), тож
# api-1/api-5 упиралися в 20 хв на повільних раннерах. Модель за 30 точками: job ≈ 170 с + 1.45 × сума
# тривалостей за логом. Сума всіх класів: медіана 2588 с, сума максимумів 2967 с; при ≤ ~13 хв job на
# найповільнішому раннері сума на частину ≤ ~425 с → СІМ частин. Розкладка — жадібне пакування за
# МАКСИМУМОМ класу з шести прогонів (по префіксах): кожна частина 423…425 с макс. (прогноз job ≤ 13.1 хв),
# медіана 346…399 с (≈ 10.5…12.5 хв). DocumentVersionMigration — частина 1; залишок (D* крім неї, S*
# не-Security, Security.F/I і майбутні класи) — частина 7. У кожній частині шард не-Security і шард
# Security.* окремо (для `-ApiParallel` > 1 локально). `Seconds` — сума МЕДІАН класів шарда з тих шести
# прогонів (у шарді-залишку — медіани D*, S* не-Security, Security.F/I).
# ✎ 2026-11-21 (шосте перебалансування, ВІСІМ частин; CI-борг: `server-part (api-7)` ішла 30–35 хв і впиралась
# у `timeout-minutes: 40`). Замір трьох успішних повних прогонів (44859180507 lane/integ-b2 push,
# 44715399202 main schedule, 44849638220 lane/integ-b1 push), журнали `server-part (api-1…7)`, рядки
# «Passed … [N s]», сума за класами. Факт job, хв (мін…макс по трьох): api-1 22.6…29.3, api-2 20.0…29.8,
# api-3 25.5…26.8, api-4 22.5…24.4, api-5 17.9…23.6, api-6 20.0…30.4, api-7 28.6…34.6 — тобто попереднє
# «≤ ~13 хв» (24.10) застаріло: набір виріс до ≈ 7290 с суми тривалостей (було ≈ 2590 с), а не «розкид
# раннерів». Модель за 21 точкою: job ≈ 244 с + 1.17 × сума тривалостей за логом. Ціль — ≤ ~25 хв на
# нормальному раннері без зниження покриття (кожен клас — рівно в одній частині, сторож
# `ApiTestShardsTests`): сума на частину ≤ ~930 с → прогноз job ≈ 22 хв (ВІСІМ частин; семи частин при
# 7290 с — ≥ 1040 с на частину, ≥ 24 хв без запасу). Один лише `DocumentVersionMigrationTests` — 783 с
# у середньому (714…954), тому його частина (2) недовантажена на ≈ 140 с «запасу на розкид» (787 с).
# Розкладка — жадібне пакування за СЕРЕДНІМ часом класу з трьох прогонів; великі літерні групи розкрито
# до двох–трьох літер (`Reg`, `Sc`, `So`, `Me`, `Mo`, `Ai`, `Ro` …) або до `DocumentP`, `DocumentT` …;
# окремі класи названо повністю. Шарди частин: не-Security і Security.* окремо (для `-ApiParallel` > 1).
# Залишок (Part 8, `Rest`) — лише неназвані класи: три `S*`, що збігаються з початком `Security.`
# (≈ 20 с), і всі майбутні; нові класи тут не гасять баланс, а лише повільно його зсувають.
# Прогноз суми за частинами, с: 937 / 787 / 926 / 926 / 927 / 926 / 926 / 929 (job ≈ 21–22 хв; частина 2 з DVM у найгіршому прогоні 954 с → ≈ 22.5 хв).
# ✎ 2026-12-05 (integ-owner-flow, run 47515575883): api-3 двічі впиралась у `timeout-minutes: 40` — тести
# завершувались (467/467, крок 35 хв), job скасовано за 2 с. Сума тривалостей за логом: api-3 1887 с проти
# 1062…1453 с в інших частинах. Перенесено `O` (236 с) → частина 1, `De` (99) і `Ret` (76) → частина 6.
# Прогноз сум: частина 1 ≈ 1298, частина 3 ≈ 1476, частина 6 ≈ 1286 с (job ≈ 244 + 1.17 × сума ≤ ~33 хв).
# `Seconds` шардів 1/4/9 — шкала 21.11 зі зсувом перенесених префіксів (+236 / −411 / +175 с).
# ✎ 2026-12-05 (integ-b47-srv, run 47543802608 на lane/integ-b45, SHA 61b2181be): після переносу O/De/Ret api-3 ожила, зате api-1
# ішла 38.3 хв (сума тривалостей за логом 1809 с проти 1039…1277 с в інших; job ≈ 244 + 1.17 × сума ≤ ~33 хв, на повільному раннері 40).
# Сума по частинах до / після, с: api-1 1809 → 1284; api-2 1277 → 1277 (один DocumentVersionMigrationTests = 1265 с); api-3 1039 → 1183;
# api-4 1184 → 1184; api-5 1117 → 1261; api-6 1250 → 1250; api-7 1086 → 1228; api-8 1142 → 1237; стеля ≤ ~1350 с на частину.
# Перенесено: `U` (144) → частина 5; `J` (95) → частина 8; Security.HiddenSheetRouteMatrixTests (144) → частина 3; Security.HiddenSheetOracleTests (142)
# → частина 7 (префікс Security.H розкрито в чотири імені класів: два перенесені, два лишились у частині 1). `Seconds` усіх шардів — суми з цього run.
# ✎ 2026-12-06 (пачка b47, run 47564552897): HiddenSheetRouteMatrixTests у частині 3 — контроль «campaign» червоний (сам клас 54/54 локально; сусіди частини 3 впливають на огляд кампанії) → повернуто в частину 1 (сума ≈ 1428 с, job ≈ 32 хв). Ізоляція — окрема картка.
# ✎ 2026-12-06 (b48, integ-hiddensheet-campaign-isolation): причина — режим власника проєкту (DocumentAccessMode) — ознака ВСІЄЇ бази, ProjectTemplatesApiTests (частина 3, P) лишав такий проєкт, а огляд кампанії ховає лічильники аркушів читачу без Document.ViewAll → контроль «campaign» до == після. Виправлено (очищення в тестах + скидання в ArrangeAsync класу), частина 3 локально 442/442 → клас повернуто в шард 5 (частина 3).
# ⚠ core-persistence (38.1 хв, step «Infrastructure Persistence») у цьому файлі не описано: матриця й timeout — у `.github/workflows/ci.yml`.
# ✎ 2026-12-07 (план оптимізації тестів, docs/build/TEST-OPTIMIZATION-PLAN-2026-12-07.md): по ТРИ шарди на частину і
# `ECR_API_PARALLEL=3` у `server-part` (ci.yml). Замір — журнали api-1…api-8 прогону 47852708018 (lane/integ-b51, 07.12):
# 2812 тестів, 464 класи, сума тривалостей 9972 с; найдовші частини були api-8 (1880 с суми, 31–35 хв job) і api-2
# (один клас `DocumentVersionMigrationTests` — 1203 с). Префікси ТІ САМІ, що й до правки (жоден не доданий і не прибраний),
# змінено лише їх розкладку по шардах: кожен шард — окремий процес зі своєю базою, найдовший шард частини ≈ 280–710 с
# (частина 2 — 1215 с: клас не ділиться префіксом класу). `Seconds` — суми за префіксами з того ж журналу.
# ✎ 2026-12-10 (integ-ci-api-shards-rebalance; прогони lane/integ-pi-data-flow 48368258261, lane/integ-calc-subject 48371458293, lane/integ-pi-data-flow-2 48426185105): job-и після розкладки 07.12: api-2 18.7 / 15.8 / 16.0 хв, решта api-N 7–15 хв. Частина 2 = шард 4 (один клас DocumentVersionMigrationTests, 669 с суми, крок 15.3 хв) + шарди 5/6 по ~4 хв, що тримали 3 процеси на раннері одночасно. Шарди 5 і 6 винесено в легкі частини 3 і 4 (api-3/api-4 ішли 7–8 хв), частина 2 лишилась з одним шардом без конкуренції за CPU. Префікси не змінено — кожен клас і далі рівно в одному шарді.
# 2026-12-24 (chore-ci-api-split; full runs 51458741565, 51487085547, 51493083360): job minutes api-1..api-8 were
# 13.8/10.4/11.6, 23.7/30.8/26.9, 11.5/14.8/13.4, 12.9/14.1/13.6, 14.3/15.5/17.7, 11.3/12.8/15.2, 13.8/13.9/14.0, 8.9/8.0/10.4.
# Part 2 was ONE class (DocumentVersionMigrationTests, 1019/1375/1142 s) in one process. Such a class is now split by its METHODS:
# a prefix 'Class.X' takes the methods that begin with X (the filter ignores case; Cyrillic and Latin letters are different).
# A method with a letter that is not named here, like a class that is not, goes to the rest shard: nothing can fall out, and
# ApiTestShardsTests checks the methods of split classes as it checks classes. DocumentVersionMigrationTests R, P, S, T, U, W, N, E,
# Б and А (Cyrillic) are in the rest shard on purpose. Model: process = 60 s + 1.14 x sum, job = the longest process + 250 s; no process over 466 s.
# Until now DocumentsControllerTests (3 tests) ran twice: 'DocumentS' takes it as well, because the filter ignores case.
# Seconds: the largest of the three runs. #1537 added 26 methods of that class after them (mostly A: shard 6 has room).
# 2026-12-26 (D20; full run 51951562708, head of batch 21): the parts took 27.2 / 29.2 / 28.5 / 27.2 / 39.9 / 22.6 / 21.3 / 22.9 minutes, part 5 seven
# seconds under the limit of the job. One process did nearly all the work of its part (minutes of the processes 1..24: 26.4 6.2 6.8, 11.6 9.8 24.5,
# 24.8 6.4 6.6, 23.9 19.0 6.7, 9.9 35.4 7.8, 8.5 6.9 18.0, 17.2 6.7 7.1, 11.4 19.1 11.2; the mean is 14), because a class goes to one process and
# four classes had grown to 900-1200 s. They are split by the beginnings of their methods now, and the pieces went to the short processes.
# The sentences 'A ...' and 'An ...' of a class are two prefixes: 'A_' and 'An'. Seconds: the wall time of a process, as expected after the move
# (measured minutes, and for the moved pieces the test times of earlier short runs x 1.3). Expected: no process over 19 minutes, no part over 24.
# 2026-12-26, second (full run 51960224555 after the split above): jobs api-1..8 took 21.7 / 15.1 / 26.6 / 32.6 / 17.5 / 22.2 / 18.5 / 27.8 minutes, the longest
# processes were 11 (28.4: 'Sc' alone is 12.6), 23 (23.7), 10 (22.0), 8 (21.9) and 24 (20.1). Moved: 'Sc' to 21; 'Ar' to 5; 'Tem' to 22; R, T and P of
# DocumentVersionMigrationTests from the rest to 4; 'DocumentPe' to 14; 'U' and 'MonthC' to 15; 'Security.S' to 13; 'SourceI' to 16; 'Ret' and 'W' to 6; 'Ap' and
# 'Da' to 20. 'T', 'So' and 'DocumentP' are split into longer beginnings; a new class that begins otherwise goes to the rest shard.
# Seconds: the expected wall time of a process, 75 s + 1.1 x the sum of its tests in that run (this gave the measured times of all 24 within 1.2 minutes); a job =
# its longest process + 4.5 minutes. Expected: no process over 17.5 minutes, no job over 22.
# 2026-12-27 (batch 23): MonthMirrorRowsApiTests (292 cases) and DependentMonthsApiTests (124) are ten classes by theme now, because one class alone was cut
# off at 25 minutes. Their prefixes 'Class.X' are gone, each class goes to one process: shards 8, 10, 11, 12, 16 and 17. Seconds of these six: the wall
# time of the process in run 52066011989 without the old pieces, and 1.1 x the slowest time measured for each case. MonthMirrorSharedNumberTests counts
# with 500 s; 395 of them are one theory that took 5 to 20 s in every other run. Expected: no process over 20 minutes.
# 2026-12-29 (batch 23; runs 52522839965 and 52549565996): process 24 took 26 and more than 35 minutes, and part 8 was cut off at the limit of the job. 'Removed'
# (301 and 455 s) goes to 9 and 'My' (170 s and the new cases of F354) to 7: part 3 was the shortest of the full parts (processes 16 to 19 minutes).
# 2026-12-30 (batch 24; runs 52664995776 and 52688544687): part 7 took 30 minutes, and on a runner 1.4 times slower it was cut off at the limit of the job. 'Pen'
# goes to 10, 'Ed' to 16 and 'Security.DenyR' to 17: parts 4 and 6 were the shortest (21 to 25 minutes). 'P', 'E' and 'Security.D' are split for it. Seconds of
# these six: 75 s + 1.1 x the sum of the tests in the first run. Expected: part 7 about 26 minutes.
@{
    Measured = '2026-12-26'
    Shards   = @(
        @{ Id = 1; Part = 1; Seconds = 1040; Prefixes = @('MethodologyScriptEndToEndTests.A_', 'Men', 'MethodologyA', 'MethodologyB', 'MethodologyC', 'MethodologyE', 'MethodologyR', 'MethodologyV', 'MethodologySt', 'MethodologySu', 'MethodologyT', 'MethodologyScriptA', 'MethodologyScriptMi', 'MethodologyScriptMo', 'MethodologyScriptP') }
        @{ Id = 2; Part = 1; Seconds = 950; Prefixes = @('MethodologyScriptEndToEndTests.An', 'MethodologyScriptEndToEndTests.Ap', 'MethodologyScriptEndToEndTests.Af', 'MethodologyScriptEndToEndTests.Ac', 'I', 'St', 'Security.L', 'Rep', 'RejectedSheetHttpFlowTests', 'Security.MiddlewareOrderTests') }
        @{ Id = 3; Part = 1; Seconds = 980; Prefixes = @('MethodologyScriptEndToEndTests.T', 'MethodologyScriptEndToEndTests.D', 'MethodologyScriptEndToEndTests.P', 'MethodologyScriptEndToEndTests.W', 'MethodologyScriptEndToEndTests.П', 'MethodologyScriptEndToEndTests.U', 'MethodologyScriptEndToEndTests.C', 'MethodologyScriptEndToEndTests.H', 'MethodologyScriptEndToEndTests.С', 'MethodologyScriptEndToEndTests.А', 'MethodologyScriptEndToEndTests.O', 'MethodologyScriptEndToEndTests.I', 'MethodologyScriptEndToEndTests.B', 'MethodologyScriptEndToEndTests.Ж', 'MethodologyScriptEndToEndTests.З', 'O', 'Security.P', 'Ad') }
        @{ Id = 4; Part = 2; Seconds = 930; Prefixes = @('DocumentVersionMigrationTests.M', 'DocumentVersionMigrationTests.П', 'DocumentVersionMigrationTests.В', 'DocumentVersionMigrationTests.Н', 'DocumentVersionMigrationTests.У', 'DocumentVersionMigrationTests.Ф', 'DocumentVersionMigrationTests.Я', 'B', 'DocumentVersionMigrationTests.R', 'DocumentVersionMigrationTests.T', 'DocumentVersionMigrationTests.P') }
        @{ Id = 5; Part = 2; Seconds = 940; Prefixes = @('DocumentVersionMigrationTests.An', 'DocumentVersionMigrationTests.З', 'DocumentVersionMigrationTests.Д', 'DocumentVersionMigrationTests.К', 'DocumentVersionMigrationTests.М', 'DocumentVersionMigrationTests.І', 'DocumentVersionMigrationTests.Ч', 'DocumentVersionMigrationTests.Г', 'DocumentVersionMigrationTests.Р', 'Ar') }
        @{ Id = 6; Part = 2; Seconds = 900; Prefixes = @('DocumentVersionMigrationTests.A_', 'DocumentVersionMigrationTests.Ap', 'DocumentVersionMigrationTests.As', 'DocumentVersionMigrationTests.Ad', 'DocumentVersionMigrationTests.O', 'DocumentVersionMigrationTests.D', 'DocumentVersionMigrationTests.С', 'DocumentVersionMigrationTests.О', 'DocumentVersionMigrationTests.B', 'DocumentVersionMigrationTests.Ц', 'DocumentVersionMigrationTests.C', 'DocumentVersionMigrationTests.F', 'DocumentVersionMigrationTests.J', 'DocumentVersionMigrationTests.G', 'Ret', 'W') }
        @{ Id = 7; Part = 3; Seconds = 1200; Prefixes = @('My', 'RegistryB', 'RegistryC', 'RegistryD', 'RegistryEn', 'RegistryEx', 'RegistryF', 'RegistryH', 'RegistryK', 'RegistryR', 'RegistryV', 'RegistryW', 'F', 'DocumentKeyChangeTests') }
        @{ Id = 8; Part = 3; Seconds = 1030; Prefixes = @('MonthMirrorYearNumberTests', 'RegistryEdit', 'Security.U', 'DocumentPa', 'DocumentPu') }
        @{ Id = 9; Part = 3; Seconds = 1330; Prefixes = @('Removed', 'H', 'Security.C', 'Sh', 'Security.E', 'DocumentDeleteTests', 'DuplicateRequestHttpTests', 'Security.R', 'Security.HiddenSheetRouteMatrixTests', 'Security.I', 'ReopenedPeriodExpiryTests', 'RequestNumberCultureTests', 'Security.ForwardedClientAddressTests') }
        @{ Id = 10; Part = 4; Seconds = 1165; Prefixes = @('MonthMirrorSharedNumberTests', 'DependentMonthsOwedWorkTests', 'MonthI', 'MonthS', 'DocumentT', 'Security.HiddenSheetHeader', 'Security.W', 'MainPathLocalizedErrorTests', 'AcceptLanguageTagTests', 'GenericMessageKeyLocalizationTests', 'Pen') }
        @{ Id = 11; Part = 4; Seconds = 1060; Prefixes = @('MonthMirrorLateRowsTests', 'MonthMirrorSharedNumberWaysTests', 'Den', 'Dependency', 'DocumentC', 'DocumentH', 'Security.GrantableProjectsApiTests') }
        @{ Id = 12; Part = 4; Seconds = 1045; Prefixes = @('DependentMonthsApiTests', 'Ro', 'J', 'Sy', 'DocumentR', 'SpaFallbackTests', 'Co', 'Cl', 'Cr', 'Cu') }
        @{ Id = 13; Part = 5; Seconds = 960; Prefixes = @('YearResultInApprovedMonthTests.T', 'YearResultInApprovedMonthTests.R', 'YearResultInApprovedMonthTests.O', 'YearResultInApprovedMonthTests.W', 'YearResultInApprovedMonthTests.N', 'YearResultInApprovedMonthTests.E', 'Ca', 'Security.S') }
        @{ Id = 14; Part = 5; Seconds = 1040; Prefixes = @('YearResultInApprovedMonthTests.A_', 'YearC', 'Security.T', 'DocumentPe') }
        @{ Id = 15; Part = 5; Seconds = 910; Prefixes = @('YearResultInApprovedMonthTests.An', 'Au', 'Security.A', 'Security.N', 'Rec', 'MonthC', 'U') }
        @{ Id = 16; Part = 6; Seconds = 1165; Prefixes = @('MonthMirrorMovedFormulaTests', 'MonthMirrorRowsApiTests', 'AirLimitsImportHttpTests.A', 'AirLimitsImportHttpTests.N', 'AirLimitsImportHttpTests.S', 'AirLimitsImportHttpTests.I', 'AirLimitsImportHttpTests.L', 'AirLimitsImportHttpTests.T', 'AirLimitsImportHttpTests.G', 'AirLimitsImportHttpTests.P', 'AirLimitsImportHttpTests.W', 'AirLimitsImportHttpTests.D', 'AirT', 'SourceI', 'Ed') }
        @{ Id = 17; Part = 6; Seconds = 1250; Prefixes = @('DependentMonthsRestartTests', 'DependentMonthsOwedStatusTests', 'AirLimitsImportHttpTests.R', 'AirLimitsImportHttpTests.C', 'Su', 'Security.HiddenSheetOracleTests', 'DocumentS', 'SmtpSettingsHttpTests', 'Security.DenyR') }
        @{ Id = 18; Part = 6; Seconds = 990; Prefixes = @('DocumentListTemplateVersionTests', 'SourceB', 'SourceD', 'SourceE', 'SourceR', 'Sources') }
        @{ Id = 19; Part = 7; Seconds = 1225; Prefixes = @('Pa', 'Per', 'Pi', 'Pr', 'Pu') }
        @{ Id = 20; Part = 7; Seconds = 1220; Prefixes = @('YearL', 'Ec', 'Ef', 'Em', 'En', 'Er', 'Ev', 'Ex', 'L', 'Ap', 'Da') }
        @{ Id = 21; Part = 7; Seconds = 1315; Prefixes = @('Security.DenyB', 'Security.Do', 'DocumentOwnerFilterApiTests', 'Security.HiddenSheetCalc', 'Security.VerifyValidateRateLimitTests', 'Sc') }
        @{ Id = 22; Part = 8; Seconds = 820; Prefixes = @('N', 'Ce', 'Tem') }
        @{ Id = 23; Part = 8; Seconds = 940; Prefixes = @('V', 'Ta', 'Ti', 'Tr') }
        @{ Id = 24; Part = 8; Seconds = 1080; Rest = $true }
    )
}
