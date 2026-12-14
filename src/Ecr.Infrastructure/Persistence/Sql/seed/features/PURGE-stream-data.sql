-- PURGE:stream-data ── en: перегляд остаточного видалення проєкту — дані потоків розрахунку за місяці проєкту (✎ project-window §7.8, рішення 14.12) ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'projects.purge.streams',                    N'en', N'Calculation streams whose data for this project''s months will be deleted: {streams}', 1),
    (N'projects.purge.streamData',                 N'en', N'Stream rows: {rows} · runs: {runs} · results: {results} · discrepancies: {issues} · months: {periods} · source-project year records: {years}', 1),
    (N'projects.purge.streamApproved',             N'en', N'Approved stream months that will be deleted without reopening: {count}', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- PURGE:stream-data ── кінець секції ──

-- PURGE:stream-data ── ru/kz ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'projects.purge.streams',                    N'ru', N'Потоки расчёта, данные которых за месяцы этого проекта будут удалены: {streams}'),
    (N'projects.purge.streams',                    N'kz', N'Осы жобаның айларындағы деректері жойылатын есептеу ағындары: {streams}'),
    (N'projects.purge.streamData',                 N'ru', N'Строки потоков: {rows} · запуски: {runs} · результаты: {results} · расхождения: {issues} · месяцы: {periods} · записи года проекта-источника: {years}'),
    (N'projects.purge.streamData',                 N'kz', N'Ағын жолдары: {rows} · іске қосулар: {runs} · нәтижелер: {results} · алшақтықтар: {issues} · айлар: {periods} · дереккөз-жоба жылының жазбалары: {years}'),
    (N'projects.purge.streamApproved',             N'ru', N'Согласованные месяцы потоков, которые будут удалены без возврата: {count}'),
    (N'projects.purge.streamApproved',             N'kz', N'Қайтарусыз жойылатын келісілген ағын айлары: {count}')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- PURGE:stream-data ── кінець секції ──
