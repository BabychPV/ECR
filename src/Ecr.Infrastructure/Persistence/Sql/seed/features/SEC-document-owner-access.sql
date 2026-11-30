-- SEC:document-owner ── en: права режиму власника документа (✎ 30.11, P-1129-ACCESS-A/-SUPER); ru/kz — порцією нижче ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'permission.Document.ViewAll',    N'en', N'See all documents of the project (owner mode)', 1),
    (N'permission.Document.ApproveAny', N'en', N'Approve data of any document (owner mode)', 1),
    -- ✎ 30.11 (3b, AC-7): ліміт документів шаблону на проєкт (HSE401 = 3).
    (N'err.ECR-DOC-4092.documentLimitReached', N'en', N'This project already has {limit} documents of this template — the template limit per project. Open an existing document.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- SEC:document-owner ── кінець секції ──
-- SEC:document-owner ── ru/kz: ті самі права; en — порцією вище ──
-- ⚠ kz — робочий переклад, на звірку термінологу.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'permission.Document.ViewAll',    N'ru', N'Видеть все документы проекта (режим владельца)'),
    (N'permission.Document.ViewAll',    N'kz', N'Жобаның барлық құжаттарын көру (иесі режимі)'),
    (N'permission.Document.ApproveAny', N'ru', N'Утверждать данные любого документа (режим владельца)'),
    (N'permission.Document.ApproveAny', N'kz', N'Кез келген құжаттың деректерін бекіту (иесі режимі)'),
    (N'err.ECR-DOC-4092.documentLimitReached', N'ru', N'В этом проекте уже {limit} документа(ов) этого шаблона — это предел шаблона на проект. Откройте существующий документ.'),
    (N'err.ECR-DOC-4092.documentLimitReached', N'kz', N'Бұл жобада осы үлгінің {limit} құжаты бар — бұл үлгінің жобаға шегі. Бар құжатты ашыңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- SEC:document-owner ── кінець секції ──
