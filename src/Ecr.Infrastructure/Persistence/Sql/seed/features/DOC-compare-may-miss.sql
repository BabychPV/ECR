-- DOC:compare-may-miss -- rows may be missing in the comparison of submitted versions
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'document.compareMayMissRows', N'ru', N'Здесь могут быть не все строки. После отправки проект перенесли на другую версию шаблона, и ваша роль открывает не все таблицы в обеих версиях. На числа в документе это не влияет. Если нужно полное сравнение, обратитесь к администратору.'),
    (N'document.compareMayMissRows', N'kz', N'Мұнда жолдардың бәрі болмауы мүмкін. Жібергеннен кейін жоба үлгінің басқа нұсқасына көшірілді, ал сіздің рөліңіз екі нұсқадағы кестелердің бәрін ашпайды. Құжаттағы сандарға бұл әсер етпейді. Толық салыстыру қажет болса, әкімшіге хабарласыңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'document.compareMayMissRows', N'en', N'Some rows may not be listed here. The project was moved to another version of the template after the submission, and your role does not open every table in both versions. The numbers in the document are not affected. If you need the whole comparison, ask your administrator.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
