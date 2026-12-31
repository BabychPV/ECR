-- CATALOGUE:system: refusals of the catalogue of what the system has (F400); ru/kz
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-REQ-0422.catalogueAddressCount', N'ru', N'Передано адресов: {count}. Каталог описывает за один запрос от 1 до {limit}, чтобы ответ не был слишком большим. Укажите хотя бы один адрес, длинный список разделите на части.'),
    (N'err.ECR-REQ-0422.catalogueAddressCount', N'kz', N'Жіберілген мекенжай саны: {count}. Жауап тым үлкен болмауы үшін каталог бір сұрауда 1-ден {limit}-ге дейін мекенжайды сипаттайды. Кемінде бір мекенжай көрсетіңіз, ұзын тізімді бөліктерге бөліңіз.'),
    (N'err.ECR-REQ-0422.catalogueKindUnknown', N'ru', N'В каталоге нет вида «{kind}», поэтому искать нечего. Укажите один из видов: {kinds}, или не указывайте вид.'),
    (N'err.ECR-REQ-0422.catalogueKindUnknown', N'kz', N'Каталогта «{kind}» түрі жоқ, сондықтан іздейтін ештеңе жоқ. Мына түрлердің бірін көрсетіңіз: {kinds}, немесе түрді көрсетпеңіз.'),
    (N'err.ECR-REQ-0422.catalogueTextTooLong', N'ru', N'Текст поиска длиннее {max} символов, таких кодов и названий нет. Введите часть кода или названия.'),
    (N'err.ECR-REQ-0422.catalogueTextTooLong', N'kz', N'Іздеу мәтіні {max} таңбадан ұзын, мұндай код пен атау жоқ. Кодтың немесе атаудың бір бөлігін енгізіңіз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- CATALOGUE:system: en
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-REQ-0422.catalogueAddressCount', N'en', N'{count} addresses were sent. The catalogue describes 1 to {limit} in one request, so that the answer is not too large. Name at least one address, split a longer list into parts.', 1),
    (N'err.ECR-REQ-0422.catalogueKindUnknown', N'en', N'The catalogue has no kind "{kind}", so there is nothing to search. Name one of: {kinds}, or leave the kind out.', 1),
    (N'err.ECR-REQ-0422.catalogueTextTooLong', N'en', N'The text to search is longer than {max} characters; no code or name is that long. Enter a part of a code or a name.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
