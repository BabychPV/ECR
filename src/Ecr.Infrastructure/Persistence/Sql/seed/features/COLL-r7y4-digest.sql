-- COLL:r7y4-digest ── ru/kz: R7-Y4 / Y4-04: тема й рамка зведення збоїв; власна порція ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'notifications.digest.subject', N'ru', N'ECR: сбоев за период — {count}'),
    (N'notifications.digest.subject', N'kz', N'ECR: кезеңдегі ақаулар — {count}'),
    (N'notifications.digest.coverageLine', N'ru', N'период {period}: событий {count}; {details}'),
    (N'notifications.digest.coverageLine', N'kz', N'кезең {period}: оқиғалар {count}; {details}'),
    (N'notifications.digest.noRecipients', N'ru', N'Алерты никому не отправляются: ни у одного активного пользователя не включено получение алертов и не указана почта.'),
    (N'notifications.digest.more', N'ru', N'и ещё {count} такого же вида. Список сокращён; все сбои смотрите в ECR: сбор — на странице «Источники данных», остальное — на странице «Задачи».'),
    (N'notifications.digest.more', N'kz', N'және осы түрден тағы {count}. Тізім қысқартылған; барлық ақауларды ECR ішінен қараңыз: жинау — «Деректер көздері» бетінде, қалғандары — «Тапсырмалар» бетінде.'),
    (N'notifications.digest.noRecipients', N'kz', N'Алерттер ешкімге жіберілмейді: бірде-бір белсенді пайдаланушыда алерт алу қосылмаған және пошта көрсетілмеген.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- COLL:r7y4-digest ── кінець секції ──
-- COLL:r7y4-digest ── R7-Y4 / Y4-04: тема й рамка зведення збоїв (NotificationJob) мовою листа; ru/kz — порцією COLL:r7y4-digest у блоці I18N нижче ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'notifications.digest.subject', N'en', N'ECR: failures in the period — {count}', 1),
    (N'notifications.digest.coverageLine', N'en', N'period {period}: {count} events; {details}', 1),
    (N'notifications.digest.more', N'en', N'and {count} more of this kind. The list is shortened; see all of them in ECR: collection on the Sources page, the rest on the Jobs page.', 1),
    (N'notifications.digest.noRecipients', N'en', N'Alerts are sent to nobody: no active user has alerts turned on and an email address.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- The line about the shortened list counts the others now: {count} instead of {shown}.
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'notifications.digest.more', N'en', N'Only the first {shown} are listed here, there were more. The full list is on the Jobs page.', N'and {count} more of this kind. The list is shortened; see all of them in ECR: collection on the Sources page, the rest on the Jobs page.'),
    (N'notifications.digest.more', N'ru', N'Здесь только первые {shown}, было больше. Полный список — на странице «Задачи».', N'и ещё {count} такого же вида. Список сокращён; все сбои смотрите в ECR: сбор — на странице «Источники данных», остальное — на странице «Задачи».'),
    (N'notifications.digest.more', N'kz', N'Мұнда тек алғашқы {shown}, бұдан көп болды. Толық тізім — «Тапсырмалар» бетінде.', N'және осы түрден тағы {count}. Тізім қысқартылған; барлық ақауларды ECR ішінен қараңыз: жинау — «Деректер көздері» бетінде, қалғандары — «Тапсырмалар» бетінде.')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
-- COLL:r7y4-digest ── кінець секції ──
