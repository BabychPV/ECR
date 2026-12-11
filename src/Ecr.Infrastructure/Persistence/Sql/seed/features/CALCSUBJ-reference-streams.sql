-- CALCSUBJ:reference-streams ── ru/kz: довідковий потік без методології не рахується (integ-calc-pi-2 PR-2b, AC-L) ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-CALC-0409.calcSubjectReference', N'ru', N'Поток {code} справочный: у него нет методологии, он не рассчитывается — его строки читает STREAMVALUE других расчётов.'),
    (N'err.ECR-CALC-0409.calcSubjectReference', N'kz', N'{code} ағыны анықтамалық: әдістемесі жоқ, ол есептелмейді — оның жолдарын басқа есептердің STREAMVALUE функциясы оқиды.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- CALCSUBJ:reference-streams ── кінець секції ──

-- CALCSUBJ:reference-streams ── en ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-CALC-0409.calcSubjectReference', N'en', N'Stream {code} is a reference stream: it has no methodology and is not calculated — other calculations read its rows with STREAMVALUE.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- CALCSUBJ:reference-streams ── кінець секції ──
