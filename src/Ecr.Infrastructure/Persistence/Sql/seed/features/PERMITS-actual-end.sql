-- PERMITS: actual-end ── F432: the window of a record is not set beyond its actual end ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-REG-0422.validAfterActualEnd', N'ru', N'У записи указана фактическая дата окончания {actualEnd}, позже этой даты она действовать не может. Сначала измените или очистите фактическую дату окончания.'),
    (N'err.ECR-REG-0422.validAfterActualEnd', N'kz', N'Жазбада нақты аяқталу күні {actualEnd} көрсетілген, ол осы күннен кейін қолданыста бола алмайды. Алдымен нақты аяқталу күнін өзгертіңіз немесе тазалаңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-REG-0422.validAfterActualEnd', N'en', N'The record has the actual end date {actualEnd} and cannot be valid after it. Change or clear the actual end date first.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- PERMITS: actual-end ── end ──
