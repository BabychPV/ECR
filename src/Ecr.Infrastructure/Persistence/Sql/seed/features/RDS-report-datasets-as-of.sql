-- RDS:report-datasets-as-of ── en: ключ дозволу «чинний на кінець періоду»; ru/kz — порцією нижче ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'reportDatasets.joins.asOfPeriodEnd',     N'en', N'Take the permit valid at the end of the month', 1),
    (N'reportDatasets.joins.asOfPeriodEndHint', N'en', N'If the permit of a row or document changed during the year, each month gets the permit in force on its last day. Without this, the dataset takes the permit as it is written in the row.', 1),
    (N'reportDatasets.shape.permitFact',        N'en', N'Fact by permit (a row per cell and permit)', 1),
    (N'reportDatasets.matrix.hint',             N'en', N'Shift or Ctrl + click selects several cells. Ctrl+C and Ctrl+V copy and paste mappings, Delete clears them.', 1),
    (N'reportDatasets.matrix.selectedCount',    N'en', N'Cells selected: {count}. The cell editor writes to all of them.', 1),
    (N'reportDatasets.matrix.dragHint',         N'en', N'Drag to reorder', 1),
    (N'reportDatasets.timeline.label',          N'en', N'Source time bounds: {ranges}', 1),
    (N'rds.check.joinKeyAsOf',                  N'en', N'Join {join}: "permit valid at the end of the month" applies only to the permit key of a permit join.', 1),
    (N'rds.check.joinKeyAsOfFact',              N'en', N'Join {join}: a "fact by permit" source already takes the permit by date. Turn off "permit valid at the end of the month".', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- RDS:report-datasets-as-of ── кінець секції ──
-- RDS:report-datasets-as-of ── ru/kz: ті самі ключі; en — порцією вище ──
-- ⚠ kz — робочий переклад, на звірку термінологу.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'reportDatasets.joins.asOfPeriodEnd',     N'ru', N'Брать разрешение, действующее на конец месяца'),
    (N'reportDatasets.joins.asOfPeriodEnd',     N'kz', N'Ай соңында қолданыстағы рұқсатты алу'),
    (N'reportDatasets.joins.asOfPeriodEndHint', N'ru', N'Если разрешение строки или документа менялось в течение года, каждый месяц получает разрешение, действующее в его последний день. Без этого набор берёт разрешение так, как оно записано в строке.'),
    (N'reportDatasets.joins.asOfPeriodEndHint', N'kz', N'Жолдың немесе құжаттың рұқсаты жыл ішінде өзгерсе, әр ай өзінің соңғы күні қолданыста болған рұқсатты алады. Онсыз жиынтық рұқсатты жолда жазылғандай алады.'),
    (N'reportDatasets.shape.permitFact',        N'ru', N'Факт по разрешению (строка на ячейку и разрешение)'),
    (N'reportDatasets.shape.permitFact',        N'kz', N'Рұқсат бойынша нақты дерек (ұяшық пен рұқсатқа бір жол)'),
    (N'reportDatasets.matrix.hint',             N'ru', N'Shift или Ctrl + щелчок выделяет несколько ячеек. Ctrl+C и Ctrl+V копируют и вставляют соответствия, Delete очищает их.'),
    (N'reportDatasets.matrix.hint',             N'kz', N'Shift немесе Ctrl + шерту бірнеше ұяшықты таңдайды. Ctrl+C және Ctrl+V сәйкестіктерді көшіріп қояды, Delete оларды тазалайды.'),
    (N'reportDatasets.matrix.selectedCount',    N'ru', N'Выделено ячеек: {count}. Редактор ячейки пишет во все.'),
    (N'reportDatasets.matrix.selectedCount',    N'kz', N'Таңдалған ұяшықтар: {count}. Ұяшық редакторы барлығына жазады.'),
    (N'reportDatasets.matrix.dragHint',         N'ru', N'Перетащите, чтобы изменить порядок'),
    (N'reportDatasets.matrix.dragHint',         N'kz', N'Ретін өзгерту үшін сүйреңіз'),
    (N'reportDatasets.timeline.label',          N'ru', N'Границы источников во времени: {ranges}'),
    (N'reportDatasets.timeline.label',          N'kz', N'Дереккөздердің уақыт шекаралары: {ranges}'),
    (N'rds.check.joinKeyAsOf',                  N'ru', N'Присоединение {join}: «разрешение на конец месяца» применимо только к ключу разрешения в присоединении разрешения.'),
    (N'rds.check.joinKeyAsOfFact',              N'ru', N'Присоединение {join}: источник «факт по разрешению» уже берёт разрешение по дате. Отключите «разрешение на конец месяца».'),
    (N'rds.check.joinKeyAsOfFact',              N'kz', N'{join} қосылымы: «рұқсат бойынша нақты дерек» дереккөзі рұқсатты күні бойынша алады. «Ай соңындағы рұқсатты» өшіріңіз.'),
    (N'rds.check.joinKeyAsOf',                  N'kz', N'{join} қосылымы: «ай соңындағы рұқсат» тек рұқсат қосылымының рұқсат кілтіне қолданылады.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- RDS:report-datasets-as-of ── кінець секції ──
