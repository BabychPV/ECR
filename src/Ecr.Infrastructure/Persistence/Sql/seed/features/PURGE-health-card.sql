-- PURGE:health-card ── fx-purge-logfull-degraded: картка calcpurge (/health/ready, /admin/health) — нічне прибирання прогонів зупинилось; ru/kz — порцією нижче ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'health.check.calcpurge',             N'en', N'Cleanup of calculation runs', 1),
    (N'health.calcpurge.ok',                N'en', N'The cleanup of superseded calculation runs is not blocked.', 1),
    (N'health.calcpurge.logBackupRequired', N'en', N'The cleanup of superseded calculation runs stopped at {at} without deleting: the transaction log is full and only a log backup can free it (FULL recovery model). Take regular transaction log backups or switch the database to the SIMPLE recovery model (operations runbook, section 8).', 1),
    (N'health.calcpurge.logFull',           N'en', N'The cleanup of superseded calculation runs stopped at {at}: the transaction log stayed above the pause threshold. Check the log size and what holds it (sys.databases.log_reuse_wait_desc).', 1),
    (N'health.calcpurge.logUnknown',        N'en', N'The cleanup of superseded calculation runs stopped at {at}: the transaction log usage could not be read, so nothing is deleted. See the application log.', 1),
    (N'health.calcpurge.stopped',           N'en', N'The last cleanup of superseded calculation runs ({at}) ended with the status {status}. See the job log (superseded-results-sweep) and the operations runbook, section 8.', 1),
    (N'health.calcpurge.unknown',           N'en', N'The state of the cleanup of superseded calculation runs could not be read. See the application log.', 1),
    (N'health.calcpurge.notDeleting',       N'en', N'The cleanup of superseded calculation runs has deleted nothing since {since}, although {candidates} runs are waiting. Check that the service runs during the night window (Calculations:SupersededPurge:NightWindow) and the job log (superseded-results-sweep).', 1),
    (N'health.calcpurge.dryRunOnly',        N'en', N'Deletion by the cleanup of superseded calculation runs is switched off (Calculations:SupersededPurge:Enabled or DeleteEnabled = false): passes only count candidates.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- PURGE:health-card ── кінець секції ──
-- PURGE:health-card ── ru/kz: ті самі ключі; en — порцією вище ──
-- ⚠ kz — робочий переклад, на звірку термінологу.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'health.check.calcpurge',             N'ru', N'Очистка прогонов расчёта'),
    (N'health.check.calcpurge',             N'kz', N'Есептеу жүргізулерін тазалау'),
    (N'health.calcpurge.ok',                N'ru', N'Очистка неактуальных прогонов расчёта не заблокирована.'),
    (N'health.calcpurge.ok',                N'kz', N'Өзекті емес есептеу жүргізулерін тазалау бұғатталмаған.'),
    (N'health.calcpurge.logBackupRequired', N'ru', N'Очистка неактуальных прогонов расчёта остановлена в {at} без удаления: журнал транзакций заполнен, и освободить его может только резервная копия журнала (модель восстановления FULL). Настройте регулярные копии журнала транзакций или переведите базу в модель SIMPLE (руководство по эксплуатации, раздел 8).'),
    (N'health.calcpurge.logBackupRequired', N'kz', N'Өзекті емес есептеу жүргізулерін тазалау {at} кезінде ештеңе жоймай тоқтады: транзакциялар журналы толы, оны тек журналдың сақтық көшірмесі босата алады (FULL қалпына келтіру моделі). Журналдың тұрақты сақтық көшірмелерін баптаңыз немесе дерекқорды SIMPLE моделіне ауыстырыңыз (пайдалану нұсқаулығы, 8-бөлім).'),
    (N'health.calcpurge.logFull',           N'ru', N'Очистка неактуальных прогонов расчёта остановлена в {at}: журнал транзакций оставался выше порога паузы. Проверьте размер журнала и что его удерживает (sys.databases.log_reuse_wait_desc).'),
    (N'health.calcpurge.logFull',           N'kz', N'Өзекті емес есептеу жүргізулерін тазалау {at} кезінде тоқтады: транзакциялар журналы үзіліс шегінен жоғары болып қалды. Журнал өлшемін және оны не ұстап тұрғанын тексеріңіз (sys.databases.log_reuse_wait_desc).'),
    (N'health.calcpurge.logUnknown',        N'ru', N'Очистка неактуальных прогонов расчёта остановлена в {at}: заполненность журнала транзакций не удалось прочитать, поэтому ничего не удаляется. См. журнал приложения.'),
    (N'health.calcpurge.logUnknown',        N'kz', N'Өзекті емес есептеу жүргізулерін тазалау {at} кезінде тоқтады: транзакциялар журналының толуын оқу мүмкін болмады, сондықтан ештеңе жойылмайды. Қолданба журналын қараңыз.'),
    (N'health.calcpurge.stopped',           N'ru', N'Последняя очистка неактуальных прогонов расчёта ({at}) завершилась со статусом {status}. См. журнал задач (superseded-results-sweep) и руководство по эксплуатации, раздел 8.'),
    (N'health.calcpurge.stopped',           N'kz', N'Өзекті емес есептеу жүргізулерін соңғы тазалау ({at}) {status} күйімен аяқталды. Тапсырмалар журналын (superseded-results-sweep) және пайдалану нұсқаулығының 8-бөлімін қараңыз.'),
    (N'health.calcpurge.unknown',           N'ru', N'Состояние очистки неактуальных прогонов расчёта прочитать не удалось. См. журнал приложения.'),
    (N'health.calcpurge.unknown',           N'kz', N'Өзекті емес есептеу жүргізулерін тазалау күйін оқу мүмкін болмады. Қолданба журналын қараңыз.'),
    (N'health.calcpurge.notDeleting',       N'ru', N'Очистка неактуальных прогонов расчёта ничего не удаляла с {since}, хотя ожидают {candidates} прогонов. Проверьте, что служба работает в ночном окне (Calculations:SupersededPurge:NightWindow), и журнал задач (superseded-results-sweep).'),
    (N'health.calcpurge.notDeleting',       N'kz', N'Өзекті емес есептеу жүргізулерін тазалау {since} бастап ештеңе жоймады, ал {candidates} жүргізу күтуде. Қызметтің түнгі терезеде жұмыс істейтінін (Calculations:SupersededPurge:NightWindow) және тапсырмалар журналын (superseded-results-sweep) тексеріңіз.'),
    (N'health.calcpurge.dryRunOnly',        N'ru', N'Удаление при очистке неактуальных прогонов расчёта выключено (Calculations:SupersededPurge:Enabled или DeleteEnabled = false): проходы только подсчитывают кандидатов.'),
    (N'health.calcpurge.dryRunOnly',        N'kz', N'Өзекті емес есептеу жүргізулерін тазалау кезінде жою өшірілген (Calculations:SupersededPurge:Enabled немесе DeleteEnabled = false): өтулер тек үміткерлерді санайды.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- PURGE:health-card ── кінець секції ──
