-- CALC:publication-order -- publish-both-at-once: a publication waited too long for another one ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-DOC-4091.publicationBusy', N'ru', N'Сейчас сохраняется другая публикация шаблона или методологии. Ничего не сохранено; повторите публикацию через минуту.'),
    (N'err.ECR-DOC-4091.publicationBusy', N'kz', N'Қазір үлгінің немесе әдістеменің басқа жариялануы сақталып жатыр. Ештеңе сақталмады; жариялауды бір минуттан кейін қайталаңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-DOC-4091.publicationBusy', N'en', N'Another publication of a template or a methodology is being saved. Nothing was saved; publish again in a minute.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
