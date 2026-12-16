-- PURGE:snapshot-health-card ── debts-1216 (огляд #1272): картка snapshotpurge (/health/ready, /admin/health) — прибирання зрізів подання зупинилось на журналі; ru/kz — порцією нижче ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'health.check.snapshotpurge',             N'en', N'Cleanup of submission snapshots', 1),
    (N'health.snapshotpurge.ok',                N'en', N'The cleanup of old submission snapshots is not blocked.', 1),
    (N'health.snapshotpurge.logBackupRequired', N'en', N'The cleanup of old submission snapshots stopped at {at} without deleting: the transaction log is full and only a log backup can free it (FULL recovery model). Take regular transaction log backups or switch the database to the SIMPLE recovery model (operations runbook, section 8).', 1),
    (N'health.snapshotpurge.logFull',           N'en', N'The cleanup of old submission snapshots stopped at {at}: the transaction log is above the threshold. Check the log size and what holds it (sys.databases.log_reuse_wait_desc).', 1),
    (N'health.snapshotpurge.logUnknown',        N'en', N'The cleanup of old submission snapshots stopped at {at}: the transaction log usage could not be read, so nothing is deleted. See the application log.', 1),
    (N'health.snapshotpurge.stopped',           N'en', N'The last cleanup of old submission snapshots ({at}) ended with the status {status}. See the job log (submission-snapshot-retention) and the operations runbook, section 8.', 1),
    (N'health.snapshotpurge.unknown',           N'en', N'The state of the cleanup of old submission snapshots could not be read. See the application log.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- PURGE:snapshot-health-card ── кінець секції ──
-- PURGE:snapshot-health-card ── ru/kz: ті самі ключі; en — порцією вище ──
-- ⚠ kz — робочий переклад, на звірку термінологу.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'health.check.snapshotpurge',             N'ru', N'Очистка срезов подачи'),
    (N'health.check.snapshotpurge',             N'kz', N'Тапсыру кесінділерін тазалау'),
    (N'health.snapshotpurge.ok',                N'ru', N'Очистка старых срезов подачи не заблокирована.'),
    (N'health.snapshotpurge.ok',                N'kz', N'Ескі тапсыру кесінділерін тазалау бұғатталмаған.'),
    (N'health.snapshotpurge.logBackupRequired', N'ru', N'Очистка старых срезов подачи остановлена в {at} без удаления: журнал транзакций заполнен, и освободить его может только резервная копия журнала (модель восстановления FULL). Настройте регулярные копии журнала транзакций или переведите базу в модель SIMPLE (руководство по эксплуатации, раздел 8).'),
    (N'health.snapshotpurge.logBackupRequired', N'kz', N'Ескі тапсыру кесінділерін тазалау {at} кезінде ештеңе жоймай тоқтады: транзакциялар журналы толы, оны тек журналдың сақтық көшірмесі босата алады (FULL қалпына келтіру моделі). Журналдың тұрақты сақтық көшірмелерін баптаңыз немесе дерекқорды SIMPLE моделіне ауыстырыңыз (пайдалану нұсқаулығы, 8-бөлім).'),
    (N'health.snapshotpurge.logFull',           N'ru', N'Очистка старых срезов подачи остановлена в {at}: журнал транзакций выше порога. Проверьте размер журнала и что его удерживает (sys.databases.log_reuse_wait_desc).'),
    (N'health.snapshotpurge.logFull',           N'kz', N'Ескі тапсыру кесінділерін тазалау {at} кезінде тоқтады: транзакциялар журналы шектен жоғары. Журнал өлшемін және оны не ұстап тұрғанын тексеріңіз (sys.databases.log_reuse_wait_desc).'),
    (N'health.snapshotpurge.logUnknown',        N'ru', N'Очистка старых срезов подачи остановлена в {at}: заполненность журнала транзакций не удалось прочитать, поэтому ничего не удаляется. См. журнал приложения.'),
    (N'health.snapshotpurge.logUnknown',        N'kz', N'Ескі тапсыру кесінділерін тазалау {at} кезінде тоқтады: транзакциялар журналының толуын оқу мүмкін болмады, сондықтан ештеңе жойылмайды. Қолданба журналын қараңыз.'),
    (N'health.snapshotpurge.stopped',           N'ru', N'Последняя очистка старых срезов подачи ({at}) завершилась со статусом {status}. См. журнал задач (submission-snapshot-retention) и руководство по эксплуатации, раздел 8.'),
    (N'health.snapshotpurge.stopped',           N'kz', N'Ескі тапсыру кесінділерін соңғы тазалау ({at}) {status} күйімен аяқталды. Тапсырмалар журналын (submission-snapshot-retention) және пайдалану нұсқаулығының 8-бөлімін қараңыз.'),
    (N'health.snapshotpurge.unknown',           N'ru', N'Состояние очистки старых срезов подачи прочитать не удалось. См. журнал приложения.'),
    (N'health.snapshotpurge.unknown',           N'kz', N'Ескі тапсыру кесінділерін тазалау күйін оқу мүмкін болмады. Қолданба журналын қараңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- PURGE:snapshot-health-card ── кінець секції ──
