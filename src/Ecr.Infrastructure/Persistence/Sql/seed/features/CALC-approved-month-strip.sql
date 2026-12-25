-- CALC:approved-month-strip -- fx-approved-input-changed-same-document: the month strip names an approved month whose data was changed later.
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'document.head.strip.changedLater', N'en', N'Approved figures kept, data they may use was changed later', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'document.head.strip.changedLater', N'ru', N'Утверждённые показатели сохранены, данные, которые они могут использовать, изменены позже'),
    (N'document.head.strip.changedLater', N'kz', N'Бекітілген көрсеткіштер сақталды, олар пайдалануы мүмкін деректер кейін өзгертілді')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
