-- WF-hidden-findings-approve ── ru/kz ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-SUB-4221.hiddenIssuesApprove', N'ru', N'Лист нельзя утвердить: в нём есть ошибки в той части документа, к которой у вас нет доступа. Попросите владельца проекта, чтобы их исправили, или верните лист на доработку.'),
    (N'err.ECR-SUB-4221.hiddenIssuesApprove', N'kz', N'Парақты бекітуге болмайды: құжаттың сізге қолжетімсіз бөлігінде қателер бар. Жоба иесінен оларды түзетуді сұраңыз немесе парақты түзетуге қайтарыңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- WF-hidden-findings-approve ── end of section ──
-- WF-hidden-findings-approve ── en ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-SUB-4221.hiddenIssuesApprove', N'en', N'The sheet cannot be approved: it has errors in a part of the document you have no access to. Ask the project owner to have them corrected, or return the sheet for edits.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- WF-hidden-findings-approve ── end of section ──
