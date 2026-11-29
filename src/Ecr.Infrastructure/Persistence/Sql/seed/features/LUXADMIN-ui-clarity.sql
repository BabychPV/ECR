-- LUXADMIN:ui-clarity ── ru/kz: Methodologies (попередні версії), Documents («?» довідка); lane/lux-admin1; власна порція ──
-- ⚠ kz — робочий переклад, на звірку термінологу.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'methodologies.earlierVersions.one', N'ru', N'{count} более ранняя версия'),
    (N'methodologies.earlierVersions.few', N'ru', N'{count} более ранние версии'),
    (N'methodologies.earlierVersions.many', N'ru', N'{count} более ранних версий'),
    (N'methodologies.earlierVersions.other', N'ru', N'{count} более ранней версии'),
    (N'methodologies.earlierVersions.one', N'kz', N'{count} алдыңғы нұсқа'),
    (N'methodologies.earlierVersions.few', N'kz', N'{count} алдыңғы нұсқа'),
    (N'methodologies.earlierVersions.many', N'kz', N'{count} алдыңғы нұсқа'),
    (N'methodologies.earlierVersions.other', N'kz', N'{count} алдыңғы нұсқа'),
    (N'methodologies.hideEarlierVersions', N'ru', N'Скрыть более ранние версии'),
    (N'methodologies.hideEarlierVersions', N'kz', N'Алдыңғы нұсқаларды жасыру'),
    (N'documents.helpLabel', N'ru', N'Пояснение к списку документов'),
    (N'documents.helpLabel', N'kz', N'Құжаттар тізімі туралы түсініктеме')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- LUXADMIN:ui-clarity ── кінець секції ──

-- LUXADMIN:ui-clarity ── en; ru/kz — порцією LUXADMIN:ui-clarity вище ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'methodologies.earlierVersions.one', N'en', N'{count} earlier version', 1),
    (N'methodologies.earlierVersions.other', N'en', N'{count} earlier versions', 1),
    (N'methodologies.earlierVersions.few', N'en', N'{count} earlier versions', 1),
    (N'methodologies.earlierVersions.many', N'en', N'{count} earlier versions', 1),
    (N'methodologies.hideEarlierVersions', N'en', N'Hide earlier versions', 1),
    (N'documents.helpLabel', N'en', N'About this list of documents', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- LUXADMIN:ui-clarity ── кінець секції ──
