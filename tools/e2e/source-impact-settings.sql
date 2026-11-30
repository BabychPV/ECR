-- tools/e2e/source-impact-settings.sql
-- B80 N5 (D-554) / P4: налаштування шаблону-джерела (cfg.Template.SourceState/SourcePolicy/SourceRecalculateDependents)
-- для src/Ecr.Web/e2e/sourceImpact.spec.ts.
--
-- ⛔ Лише ТИМЧАСОВА база стенда (	ools/e2e-stand.ps1): продуктовий сід не змінюється, тестових ендпоінтів у продукті
-- немає. API вміє перемикати стан-ворота й перерахунок (PUT /document-sources/{templateId}/source-state|flags), але не
-- політику згоди (Warn / ConfirmWithReason / Block), тож налаштування кладеться сирим SQL.
-- ⚠ Сторож: без позначки Ecr_E2E_Temp на базі скрипт зупиняється — чужу базу він не чіпає.
--
-- Змінні sqlcmd: $(SourceTemplateCode) — код шаблону-джерела (створений API), $(Policy) — 0 None, 1 Warn,
-- 2 ConfirmWithReason, 3 Block. Стан ApprovedOnly (1), перерахунок залежних увімкнено. Споживачів не перелічуємо:
-- їх дає граф залежностей (формула шаблону-споживача читає документ-джерело функцією DOCVALUE).
SET NOCOUNT ON;
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
SET XACT_ABORT ON;

IF NOT EXISTS (SELECT 1 FROM sys.extended_properties WHERE class = 0 AND name = N'Ecr_E2E_Temp')
    THROW 50554, 'source-impact-settings: the database is not an e2e stand database (no Ecr_E2E_Temp mark)', 1;

DECLARE @template int = (SELECT Id FROM cfg.Template WHERE Code = N'$(SourceTemplateCode)');
IF @template IS NULL THROW 50554, 'source-impact-settings: source template not found', 1;

UPDATE cfg.Template
   SET SourceState = 1, SourcePolicy = $(Policy), SourceRecalculateDependents = 1
 WHERE Id = @template;