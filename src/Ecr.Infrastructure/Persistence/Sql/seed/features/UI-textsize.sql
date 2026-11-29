-- UI:textsize ── ru/kz: розмір тексту A / A+ / A++ у меню користувача (зберігається на сервері); власна порція ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'profile.textSize', N'ru', N'Размер текста'),
    (N'profile.textSize', N'kz', N'Мәтін өлшемі'),
    (N'profile.textSizeNormal', N'ru', N'Размер текста: обычный'),
    (N'profile.textSizeNormal', N'kz', N'Мәтін өлшемі: қалыпты'),
    (N'profile.textSizeLarge', N'ru', N'Размер текста: крупный'),
    (N'profile.textSizeLarge', N'kz', N'Мәтін өлшемі: үлкен'),
    (N'profile.textSizeXLarge', N'ru', N'Размер текста: очень крупный'),
    (N'profile.textSizeXLarge', N'kz', N'Мәтін өлшемі: өте үлкен')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- UI:textsize ── кінець секції ──

-- UI:textsize ── en; ru/kz - порцією вище ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'profile.textSize', N'en', N'Text size', 1),
    (N'profile.textSizeNormal', N'en', N'Text size: standard', 1),
    (N'profile.textSizeLarge', N'en', N'Text size: large', 1),
    (N'profile.textSizeXLarge', N'en', N'Text size: extra large', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- UI:textsize ── кінець секції ──
