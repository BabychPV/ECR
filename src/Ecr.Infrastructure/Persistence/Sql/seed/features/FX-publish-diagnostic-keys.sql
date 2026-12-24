-- FX-publish-diagnostic-keys ── a version without sheets (Publish) and a timed-out source query ──
-- kz is a working translation, to be checked by a terminologist.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-TMPL-0422.versionWithoutSheets', N'ru', N'Версию {version} нельзя опубликовать: в ней нет ни одного листа. Добавьте лист с таблицей.'),
    (N'err.ECR-TMPL-0422.versionWithoutSheets', N'kz', N'{version} нұсқасын жариялау мүмкін емес: онда бірде-бір парақ жоқ. Кестесі бар парақ қосыңыз.'),
    (N'err.ECR-INT-0503.queryTimedOut', N'ru', N'Запрос {query} источника «{dataSource}» не уложился в тайм-аут команды {seconds} с. Повторите позже или обратитесь к администратору источника.'),
    (N'err.ECR-INT-0503.queryTimedOut', N'kz', N'«{dataSource}» көзінің {query} сұрауы {seconds} с команда тайм-аутына сыймады. Кейінірек қайталаңыз немесе дереккөз әкімшісіне хабарласыңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-TMPL-0422.versionWithoutSheets', N'en', N'Version {version} cannot be published: it has no sheets. Add a sheet with a table.', 1),
    (N'err.ECR-INT-0503.queryTimedOut', N'en', N'Query {query} of source "{dataSource}" did not finish within the command timeout of {seconds} s. Try again later or ask the administrator of the source.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- FX-publish-diagnostic-keys ── end of section ──
