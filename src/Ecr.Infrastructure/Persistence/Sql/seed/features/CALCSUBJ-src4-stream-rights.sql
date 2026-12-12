-- CALCSUBJ:src4-stream-rights ── ru/kz: причина вимкнених «Зберегти»/«Синхронізувати» потоку (аудит джерел SRC-4); власна порція ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'extcalc.noStreamWriteRight', N'ru', N'Для изменения и синхронизации потока нужны права Integration.Manage и Calculation.ManageSourceBinding.'),
    (N'extcalc.noStreamWriteRight', N'kz', N'Ағынды өзгерту және синхрондау үшін Integration.Manage және Calculation.ManageSourceBinding құқықтары қажет.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- CALCSUBJ:src4-stream-rights ── кінець секції ──
-- CALCSUBJ:src4-stream-rights ── en: причина вимкнених кнопок потоку (SRC-4); ru/kz — порцією вище ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'extcalc.noStreamWriteRight', N'en', N'Changing and syncing a stream requires the Integration.Manage and Calculation.ManageSourceBinding rights.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- CALCSUBJ:src4-stream-rights ── кінець секції ──
