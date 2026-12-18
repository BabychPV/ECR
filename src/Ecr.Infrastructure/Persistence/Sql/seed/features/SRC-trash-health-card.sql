-- SRC:trash-health-card ── fx-source-delete-followups AC-1: картка sourcetrash (/health/ready, /admin/health) — стирання з кошика джерел зупинене блоком; ru/kz — порцією нижче ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'health.check.sourcetrash',        N'en', N'Source trash', 1),
    (N'health.sourcetrash.ok',           N'en', N'No deleted connection, entity or feed is stuck in the trash.', 1),
    (N'health.sourcetrash.purgeBlocked', N'en', N'Erasing {count} deleted connection(s), entity(ies) or feed(s) from the trash is stopped by a block since {since}; {partial} of them are already partly erased: {codes}. Open Sources → Deleted for the reason, then follow the operations runbook, section 4.5.', 1),
    (N'health.sourcetrash.unknown',      N'en', N'The state of the source trash could not be read. See the application log.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- SRC:trash-health-card ── кінець секції ──
-- SRC:trash-health-card ── ru/kz: ті самі ключі; en — порцією вище ──
-- ⚠ kz — робочий переклад, на звірку термінологу.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'health.check.sourcetrash',        N'ru', N'Корзина источников'),
    (N'health.check.sourcetrash',        N'kz', N'Дереккөздер себеті'),
    (N'health.sourcetrash.ok',           N'ru', N'Удалённые подключения, сущности и потоки в корзине не застряли.'),
    (N'health.sourcetrash.ok',           N'kz', N'Жойылған қосылымдар, мәндер мен ағындар себетте тұрып қалған жоқ.'),
    (N'health.sourcetrash.purgeBlocked', N'ru', N'Стирание из корзины {count} удалённых подключений, сущностей или потоков остановлено блокировкой с {since}; {partial} из них уже стёрты частично: {codes}. Откройте «Источники данных → Удалённые», чтобы увидеть причину, и выполните шаги руководства по эксплуатации, раздел 4.5.'),
    (N'health.sourcetrash.purgeBlocked', N'kz', N'Себеттен {count} жойылған қосылымды, мәнді немесе ағынды өшіру {since} бастап бұғатталған; олардың {partial} ішінара өшірілген: {codes}. Себебін көру үшін «Деректер көздері → Жойылғандар» бөлімін ашыңыз және пайдалану нұсқаулығының 4.5-бөліміндегі қадамдарды орындаңыз.'),
    (N'health.sourcetrash.unknown',      N'ru', N'Состояние корзины источников прочитать не удалось. См. журнал приложения.'),
    (N'health.sourcetrash.unknown',      N'kz', N'Дереккөздер себетінің күйін оқу мүмкін болмады. Қолданба журналын қараңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- SRC:trash-health-card ── кінець секції ──
