-- PERMITS: permits ── ECR-PRM-4096 ── ru/kz: стан дозволу не дозволяє дію; власна порція ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-PRM-4096', N'ru', N'Состояние разрешения не допускает это действие'),
    (N'err.ECR-PRM-4096', N'kz', N'Рұқсаттың күйі бұл әрекетке жол бермейді'),
    (N'err.ECR-PRM-4096.changed', N'ru', N'Разрешение «{number}» изменили после того, как вы его открыли. Перечитайте его и повторите правку.'),
    (N'err.ECR-PRM-4096.changed', N'kz', N'«{number}» рұқсатын сіз ашқаннан кейін өзгертті. Оны қайта оқып, өзгерісті қайталаңыз.'),
    (N'err.ECR-PRM-4096.notEditable', N'ru', N'Разрешение «{number}» закончилось и больше не редактируется. Чтобы продолжить его, используйте продление: из него создаётся новый черновик.'),
    (N'err.ECR-PRM-4096.notEditable', N'kz', N'«{number}» рұқсатының мерзімі аяқталды, енді өңделмейді. Жалғастыру үшін оны ұзартыңыз: одан жаңа жоба жасалады.'),
    (N'err.ECR-PRM-4096.notDraft', N'ru', N'Разрешение «{number}» в состоянии «{status}»: это возможно только для черновика. Обновите страницу, чтобы увидеть его состояние сейчас.'),
    (N'err.ECR-PRM-4096.notDraft', N'kz', N'«{number}» рұқсаты «{status}» күйінде: бұл тек жоба үшін мүмкін. Қазіргі күйін көру үшін бетті жаңартыңыз.'),
    (N'err.ECR-PRM-4096.inUse', N'ru', N'На разрешение «{number}» или его строки ссылаются ({count}): оно не удаляется. Сначала уберите эти ссылки.'),
    (N'err.ECR-PRM-4096.inUse', N'kz', N'«{number}» рұқсатына немесе оның жолдарына сілтемелер бар ({count}): ол жойылмайды. Алдымен бұл сілтемелерді алып тастаңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- PERMITS: permits ── ECR-PRM-4096 ── ru/kz ── кінець секції ──

-- PERMITS: permits ── en: ECR-PRM-4096 і зміна/видалення дозволу (PM-04) ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-PRM-4096', N'en', N'Permit state does not allow this', 1),
    (N'err.ECR-PRM-4096.changed', N'en', N'The permit "{number}" was changed after you opened it. Reload it and repeat your edit.', 1),
    (N'err.ECR-PRM-4096.notEditable', N'en', N'The permit "{number}" has expired and can no longer be edited. To go on with it, renew it: a new draft is made from it.', 1),
    (N'err.ECR-PRM-4096.notDraft', N'en', N'The permit "{number}" is in the state "{status}": this is only possible for a draft. Reload the page to see its state now.', 1),
    (N'err.ECR-PRM-4096.inUse', N'en', N'The permit "{number}" or its rows are referenced from elsewhere ({count}) and cannot be deleted. Remove those references first.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- PERMITS: permits ── ECR-PRM-4096 ── кінець секції ──
