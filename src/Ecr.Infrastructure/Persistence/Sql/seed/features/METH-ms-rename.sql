-- METH:ms-rename ── ru/kz: перейменування методології на сторінці Methodologies (рішення людини 08.12); власна порція ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'methodologies.rename', N'ru', N'Переименовать'),
    (N'methodologies.rename', N'kz', N'Атауын өзгерту'),
    (N'methodologies.renameTitle', N'ru', N'Переименовать методологию'),
    (N'methodologies.renameTitle', N'kz', N'Әдістеменің атауын өзгерту'),
    (N'methodologies.renameHint', N'ru', N'Одно название для всех языков интерфейса. Пустое поле — показывать код {code}.'),
    (N'methodologies.renameHint', N'kz', N'Интерфейстің барлық тілдері үшін бір атау. Өріс бос болса, {code} коды көрсетіледі.'),
    (N'methodologies.renamed', N'ru', N'Методология переименована'),
    (N'methodologies.renamed', N'kz', N'Әдістеменің атауы өзгертілді'),
    (N'err.ECR-CALC-0422.methodologyNameTooLong', N'ru', N'Название методологии длиннее {maxLength} символов.'),
    (N'err.ECR-CALC-0422.methodologyNameTooLong', N'kz', N'Әдістеме атауы {maxLength} таңбадан ұзын.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- METH:ms-rename ── кінець секції ──
-- METH:ms-rename ── en: перейменування методології; ru/kz — порцією METH:ms-rename вище ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'methodologies.rename', N'en', N'Rename', 1),
    (N'methodologies.renameTitle', N'en', N'Rename methodology', 1),
    (N'methodologies.renameHint', N'en', N'One name for all interface languages. Leave empty to show the code {code}.', 1),
    (N'methodologies.renamed', N'en', N'Methodology renamed', 1),
    (N'err.ECR-CALC-0422.methodologyNameTooLong', N'en', N'The methodology name is longer than {maxLength} characters.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- METH:ms-rename ── кінець секції ──
