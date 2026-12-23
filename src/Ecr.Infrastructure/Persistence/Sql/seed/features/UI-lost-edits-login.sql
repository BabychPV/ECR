-- UI:lost-edits-login: «Discard them» on the login page asks first (fx-lost-edits-login-discard)
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'login.restoreEdits.confirm', N'en', N'Discard {count} unsaved change(s) in document #{documentId}? They cannot be brought back.', 0),
    (N'login.restoreEdits.confirmDiscard', N'en', N'Discard changes: {count}', 0),
    (N'login.restoreEdits.keep', N'en', N'Keep them', 0)
  ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'login.restoreEdits.confirm', N'ru', N'Отбросить несохранённые изменения ({count}) в документе #{documentId}? Вернуть их будет нельзя.'),
    (N'login.restoreEdits.confirm', N'kz', N'#{documentId} құжатындағы сақталмаған өзгерістерді ({count}) тастау керек пе? Оларды қайтару мүмкін болмайды.'),
    (N'login.restoreEdits.confirmDiscard', N'ru', N'Отбросить изменения: {count}'),
    (N'login.restoreEdits.confirmDiscard', N'kz', N'Өзгерістерді тастау: {count}'),
    (N'login.restoreEdits.keep', N'ru', N'Оставить их'),
    (N'login.restoreEdits.keep', N'kz', N'Оларды қалдыру')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
