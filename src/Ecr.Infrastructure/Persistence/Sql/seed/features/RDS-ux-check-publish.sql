-- RDS:ux-check-publish ── en: результат перевірки біля кнопки, узгоджена перевірка в діалозі публікації ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'reportDatasets.editor.checking',    N'en', N'Checking…', 1),
    (N'reportDatasets.check.staleBadge',   N'en', N'Outdated: check again', 1),
    (N'reportDatasets.check.summary',      N'en', N'Errors: {errors}, warnings and notes: {warnings}', 1),
    (N'reportDatasets.check.goFirst',      N'en', N'Show first error', 1),
    (N'reportDatasets.publish.checking',   N'en', N'Checking the saved draft…', 1),
    (N'reportDatasets.publish.blocked',    N'en', N'Cannot be published: fix the errors below, save the draft and open this dialog again.', 1),
    (N'reportDatasets.publish.remarks',    N'en', N'Remarks (publishing is possible)', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- RDS:ux-check-publish ── кінець секції ──
-- RDS:ux-check-publish ── ru/kz: ті самі ключі; en — порцією вище ──
-- ⚠ kz — робочий переклад, на звірку термінологу.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'reportDatasets.editor.checking',    N'ru', N'Проверяю…'),
    (N'reportDatasets.editor.checking',    N'kz', N'Тексерілуде…'),
    (N'reportDatasets.check.staleBadge',   N'ru', N'Устарело: проверьте снова'),
    (N'reportDatasets.check.staleBadge',   N'kz', N'Ескірді: қайта тексеріңіз'),
    (N'reportDatasets.check.summary',      N'ru', N'Ошибок: {errors}, предупреждений и замечаний: {warnings}'),
    (N'reportDatasets.check.summary',      N'kz', N'Қателер: {errors}, ескертулер мен ескертпелер: {warnings}'),
    (N'reportDatasets.check.goFirst',      N'ru', N'Показать первую ошибку'),
    (N'reportDatasets.check.goFirst',      N'kz', N'Бірінші қатені көрсету'),
    (N'reportDatasets.publish.checking',   N'ru', N'Проверяю сохранённый черновик…'),
    (N'reportDatasets.publish.checking',   N'kz', N'Сақталған жоба тексерілуде…'),
    (N'reportDatasets.publish.blocked',    N'ru', N'Опубликовать нельзя: исправьте ошибки ниже, сохраните черновик и откройте окно снова.'),
    (N'reportDatasets.publish.blocked',    N'kz', N'Жариялау мүмкін емес: төмендегі қателерді түзетіп, жобаны сақтап, терезені қайта ашыңыз.'),
    (N'reportDatasets.publish.remarks',    N'ru', N'Замечания (публиковать можно)'),
    (N'reportDatasets.publish.remarks',    N'kz', N'Ескертпелер (жариялауға болады)')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- RDS:ux-check-publish ── кінець секції ──
