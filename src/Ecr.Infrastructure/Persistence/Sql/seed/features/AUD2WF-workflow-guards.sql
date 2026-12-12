-- AUD2WF:workflow-guards ── ru/kz: відмови аудиту бізнес-логіки погодження (BL-3 передача власника документа з поданими аркушами) ──
-- ⚠ kz — робочий переклад, на звірку термінологу.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-DOC-0409.documentOwnerTransferSubmitted', N'ru', N'Владельца документа нельзя сменить, пока у него есть поданные листы ({count}). Сначала завершите согласование или отзовите подачу.'),
    (N'err.ECR-DOC-0409.documentOwnerTransferSubmitted', N'kz', N'Құжатта жіберілген парақтар ({count}) бар кезде оның иесін ауыстыруға болмайды. Алдымен келісуді аяқтаңыз немесе жіберуді кері шақырыңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- AUD2WF:workflow-guards ── кінець секції ──
-- AUD2WF:workflow-guards ── en ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-DOC-0409.documentOwnerTransferSubmitted', N'en', N'The document owner cannot be changed while the document has submitted sheets ({count}). Finish the approval or recall the submission first.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- AUD2WF:workflow-guards ── кінець секції ──
