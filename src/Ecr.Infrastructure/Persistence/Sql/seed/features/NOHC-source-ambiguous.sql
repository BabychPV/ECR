-- NOHC:source-ambiguous ── ru/kz: fx-source-stream-ambiguous-text — формула рядка обирає таблицю джерела умовою, з якої потік однозначно не виводиться (SourceStreamAmbiguous); власна порція ──
-- ⚠ kz — робочий переклад, на звірку термінологу.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'document.calcIssues.source.ambiguous.title', N'ru', N'Нет данных источника за {months}, и по формуле строки нельзя однозначно определить, какую таблицу источника она читает — проверьте формулу или методологию'),
    (N'document.calcIssues.source.ambiguous.title', N'kz', N'{months} үшін дереккөз деректері жоқ, ал жол формуласынан дереккөздің қай кестесін оқитынын нақты анықтау мүмкін емес — формуланы немесе әдістемені тексеріңіз'),
    (N'inspector.issues.calc.sourceAmbiguous.problem', N'ru', N'Нельзя определить таблицу источника за {months}'),
    (N'inspector.issues.calc.sourceAmbiguous.problem', N'kz', N'{months} үшін дереккөз кестесін анықтау мүмкін емес'),
    (N'inspector.issues.calc.sourceAmbiguous.why', N'ru', N'Формула строки выбирает таблицу источника условием, которое не сводится к сравнению текста строки с константой. Источник за этот период пуст, поэтому указаны все его пустые потоки. Упростите условие в формуле или методологии.'),
    (N'inspector.issues.calc.sourceAmbiguous.why', N'kz', N'Жол формуласы дереккөз кестесін жол мәтінін тұрақтымен салыстыруға келмейтін шартпен таңдайды. Бұл кезеңде дереккөз бос, сондықтан оның барлық бос ағындары көрсетілген. Формуладағы немесе әдістемедегі шартты жеңілдетіңіз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- NOHC:source-ambiguous ── кінець секції ──

-- NOHC:source-ambiguous ── en: та сама порція англійською (ru/kz — вище) ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'document.calcIssues.source.ambiguous.title', N'en', N'No source data for {months}, and the row formula does not show unambiguously which source table it reads — check the formula or the methodology', 1),
    (N'inspector.issues.calc.sourceAmbiguous.problem', N'en', N'Cannot tell which source table is read for {months}', 1),
    (N'inspector.issues.calc.sourceAmbiguous.why', N'en', N'The row formula picks the source table with a condition that is not a plain comparison of the row text with a constant. The source is empty for this period, so all of its empty streams are listed. Simplify the condition in the formula or the methodology.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- NOHC:source-ambiguous ── кінець секції ──
