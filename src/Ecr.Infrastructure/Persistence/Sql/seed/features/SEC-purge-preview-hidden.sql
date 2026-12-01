-- SEC-purge-preview-hidden ── ru/kz: b27, P-1201-LIMITS AC-2: перегляд видалення не називає й не рахує невидимих залежних ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'projects.purge.dependantsHidden', N'ru', N'Часть документов, читающих этот проект, вам не видна — удаление заблокировано. Сначала уберите зависимость или обратитесь к администратору.'),
    (N'projects.purge.dependantsHidden', N'kz', N'Осы жобаны оқитын құжаттардың бір бөлігі сізге көрінбейді — жою бұғатталған. Алдымен тәуелділікті алып тастаңыз немесе әкімшіге жүгініңіз.'),
    (N'documents.purge.dependantsHidden', N'ru', N'Часть документов, читающих этот документ, вам не видна — удаление заблокировано. Сначала уберите зависимость или обратитесь к администратору.'),
    (N'documents.purge.dependantsHidden', N'kz', N'Осы құжатты оқитын құжаттардың бір бөлігі сізге көрінбейді — жою бұғатталған. Алдымен тәуелділікті алып тастаңыз немесе әкімшіге жүгініңіз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- SEC-purge-preview-hidden ── кінець секції ──
-- SEC-purge-preview-hidden ── en ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'projects.purge.dependantsHidden', N'en', N'Some documents that read this project are not visible to you — deletion is blocked. Remove the dependency first or ask an administrator.', 1),
    (N'documents.purge.dependantsHidden', N'en', N'Some documents that read this document are not visible to you — deletion is blocked. Remove the dependency first or ask an administrator.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- SEC-purge-preview-hidden ── кінець секції ──
