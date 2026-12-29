-- ERR-names-permission ── changed texts ──
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'err.ECR-AUTH-0403.permission', N'en', N'Requires permission {permission}', N'This needs the permission "{permission}". Ask your administrator to give it to you.'),
    (N'err.ECR-AUTH-0403.permission', N'ru', N'Требуется право {permission}', N'Для этого нужно право «{permission}». Попросите администратора выдать его вам.'),
    (N'err.ECR-AUTH-0403.permission', N'kz', N'{permission} құқығы қажет', N'Бұл үшін «{permission}» құқығы қажет. Әкімшіден оны сізге беруін сұраңыз.'),
    (N'err.ECR-ACCS-0403.permission', N'en', N'Requires permission {permission}', N'This needs the permission "{permission}". Ask your administrator to give it to you.'),
    (N'err.ECR-ACCS-0403.permission', N'ru', N'Требуется право {permission}', N'Для этого нужно право «{permission}». Попросите администратора выдать его вам.'),
    (N'err.ECR-ACCS-0403.permission', N'kz', N'{permission} құқығы қажет', N'Бұл үшін «{permission}» құқығы қажет. Әкімшіден оны сізге беруін сұраңыз.'),
    (N'err.ECR-AUTH-0403.jobNotYours', N'en', N'This background job was started by someone else: permission {permission} is required to act on it.', N'This background job was started by someone else: acting on it needs the permission "{permission}". Ask the person who started it, or your administrator for this permission.'),
    (N'err.ECR-AUTH-0403.jobNotYours', N'ru', N'Эту фоновую задачу запустил другой пользователь: для действий с ней требуется право {permission}.', N'Эту фоновую задачу запустил другой пользователь: для действий с ней нужно право «{permission}». Обратитесь к тому, кто её запустил, или попросите это право у администратора.'),
    (N'err.ECR-AUTH-0403.jobNotYours', N'kz', N'Бұл фондық тапсырманы басқа пайдаланушы іске қосқан: онымен әрекет ету үшін {permission} құқығы қажет.', N'Бұл фондық тапсырманы басқа пайдаланушы іске қосқан: онымен әрекет ету үшін «{permission}» құқығы қажет. Оны іске қосқан адамға хабарласыңыз немесе бұл құқықты әкімшіден сұраңыз.')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
-- ERR-names-permission ── end of section ──
