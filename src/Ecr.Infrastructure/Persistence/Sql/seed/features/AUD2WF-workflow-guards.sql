-- AUD2WF:workflow-guards ── ru/kz: відмови аудиту бізнес-логіки погодження (BL-3 передача власника документа з поданими аркушами; BL-5 строк відкриття періоду; BL-1 рішення погоджувача про застарілий стан аркуша) ──
-- ⚠ kz — робочий переклад, на звірку термінологу.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-DOC-0409.documentOwnerTransferSubmitted', N'ru', N'Владельца документа нельзя сменить, пока у него есть поданные листы ({count}). Сначала завершите согласование или отзовите подачу.'),
    (N'err.ECR-DOC-0409.documentOwnerTransferSubmitted', N'kz', N'Құжатта жіберілген парақтар ({count}) бар кезде оның иесін ауыстыруға болмайды. Алдымен келісуді аяқтаңыз немесе жіберуді кері шақырыңыз.'),
    (N'err.ECR-PRD-0422.reopenUntilTooFar', N'ru', N'Срок открытия не может быть дальше чем через {maxDays} дн. от текущего момента.'),
    (N'err.ECR-PRD-0422.reopenUntilTooFar', N'kz', N'Ашу мерзімі қазіргі сәттен бастап {maxDays} күннен аспауы керек.'),
    (N'err.ECR-DOC-0409.approvalStateChanged', N'ru', N'Лист изменился с момента, когда вы его открыли (отозван, изменён или снова подан). Решение не принято — просмотрите лист ещё раз.'),
    (N'err.ECR-DOC-0409.approvalStateChanged', N'kz', N'Парақ сіз ашқаннан бері өзгерді (кері шақырылды, өзгертілді немесе қайта жіберілді). Шешім қабылданбады — парақты қайта қараңыз.'),
    (N'workflow.approvalStateChanged', N'ru', N'Данные изменились с момента открытия листа. Лист обновлён — просмотрите его ещё раз.'),
    (N'workflow.approvalStateChanged', N'kz', N'Парақ ашылғаннан бері деректер өзгерді. Парақ жаңартылды — оны қайта қараңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- AUD2WF:workflow-guards ── кінець секції ──
-- AUD2WF:workflow-guards ── en ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-DOC-0409.documentOwnerTransferSubmitted', N'en', N'The document owner cannot be changed while the document has submitted sheets ({count}). Finish the approval or recall the submission first.', 1),
    (N'err.ECR-PRD-0422.reopenUntilTooFar', N'en', N'The reopen deadline cannot be more than {maxDays} days from now.', 1),
    (N'err.ECR-DOC-0409.approvalStateChanged', N'en', N'The sheet has changed since you opened it (recalled, edited or resubmitted). The decision was not recorded — review the sheet again.', 1),
    (N'workflow.approvalStateChanged', N'en', N'Data changed since you opened the sheet. The sheet was refreshed — review it again.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- AUD2WF:workflow-guards ── кінець секції ──
