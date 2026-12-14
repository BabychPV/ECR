-- PROJECTS:rollover ── ✎ project-window (етап 5, §8.2–8.3): проєкт наступного року — відмови дії, причина в журналі, назва завдання ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-PRD-0409.rolloverNotSingleYear',   N'en', N'The project does not cover a single calendar year, so a next-year project is not created for it.', 1),
    (N'err.ECR-PRD-0409.rolloverSuccessorExists', N'en', N'A next-year project already exists for this project.', 1),
    (N'err.ECR-PRD-0409.rolloverCodeTaken',       N'en', N'Code "{code}" is already in use. Enter another code for the next-year project.', 1),
    (N'err.ECR-REQ-0422.rolloverCodeInvalid',     N'en', N'Code "{code}" does not follow the project code rule: a Latin letter first, then letters, digits or underscores, up to 64 characters.', 1),
    (N'audit.reason.projectRolledOver',           N'en', N'Next-year project ({year}) created from project {code}', 1),
    (N'err.ECR-REQ-0422.rolloverDaysOutOfRange',  N'en', N'The number of days for the year rollover must be between {min} and {max}.', 1),
    (N'jobs.kind.projectRollover',                N'en', N'Next-year projects', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-PRD-0409.rolloverNotSingleYear',   N'ru', N'Проект не на один календарный год, поэтому проект следующего года для него не создаётся.'),
    (N'err.ECR-PRD-0409.rolloverNotSingleYear',   N'kz', N'Жоба бір күнтізбелік жылға арналмаған, сондықтан оған келесі жылдың жобасы құрылмайды.'),
    (N'err.ECR-PRD-0409.rolloverSuccessorExists', N'ru', N'Проект следующего года для этого проекта уже есть.'),
    (N'err.ECR-PRD-0409.rolloverSuccessorExists', N'kz', N'Бұл жоба үшін келесі жылдың жобасы бар.'),
    (N'err.ECR-PRD-0409.rolloverCodeTaken',       N'ru', N'Код «{code}» уже занят. Укажите другой код проекта следующего года.'),
    (N'err.ECR-PRD-0409.rolloverCodeTaken',       N'kz', N'«{code}» коды бос емес. Келесі жыл жобасының басқа кодын көрсетіңіз.'),
    (N'err.ECR-REQ-0422.rolloverCodeInvalid',     N'ru', N'Код «{code}» не соответствует правилу кода проекта: сначала латинская буква, затем буквы, цифры или подчёркивания, до 64 символов.'),
    (N'err.ECR-REQ-0422.rolloverCodeInvalid',     N'kz', N'«{code}» коды жоба кодының ережесіне сай емес: алдымен латын әрпі, содан кейін әріптер, цифрлар немесе астын сызу, 64 таңбаға дейін.'),
    (N'audit.reason.projectRolledOver',           N'ru', N'Проект следующего года ({year}) создан из проекта {code}'),
    (N'audit.reason.projectRolledOver',           N'kz', N'Келесі жылдың жобасы ({year}) {code} жобасынан құрылды'),
    (N'err.ECR-REQ-0422.rolloverDaysOutOfRange',  N'ru', N'Число дней для перехода года — от {min} до {max}.'),
    (N'err.ECR-REQ-0422.rolloverDaysOutOfRange',  N'kz', N'Жыл ауысуына арналған күндер саны — {min} мен {max} аралығында.'),
    (N'jobs.kind.projectRollover',                N'ru', N'Проекты следующего года'),
    (N'jobs.kind.projectRollover',                N'kz', N'Келесі жылдың жобалары')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- PROJECTS:rollover ── кінець секції ──
