-- ERR-names-project ── changed texts ──
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'err.ECR-AUTH-0403.noProjectGrant', N'en', N'You have no grant on project {projectId}.', N'You have no access to the project "{projectId}". Ask the manager of the project or your administrator for access.'),
    (N'err.ECR-AUTH-0403.noProjectGrant', N'ru', N'У вас нет доступа к проекту {projectId}.', N'У вас нет доступа к проекту «{projectId}». Попросите доступ у руководителя проекта или администратора.'),
    (N'err.ECR-AUTH-0403.noProjectGrant', N'kz', N'Сізде {projectId} жобасына қолжетімділік жоқ.', N'Сізде «{projectId}» жобасына қолжетімділік жоқ. Қолжетімділікті жоба басшысынан немесе әкімшіден сұраңыз.'),
    (N'err.ECR-AUTH-0403.noProjectWriteGrant', N'en', N'You have no write grant on project {projectId}.', N'You cannot enter data in the project "{projectId}": your access to it is below the level "Write". Ask the manager of the project or your administrator for this level.'),
    (N'err.ECR-AUTH-0403.noProjectWriteGrant', N'ru', N'У вас нет доступа на запись к проекту {projectId}.', N'Вы не можете вводить данные в проекте «{projectId}»: ваш доступ к нему ниже уровня «Запись». Попросите этот уровень у руководителя проекта или администратора.'),
    (N'err.ECR-AUTH-0403.noProjectWriteGrant', N'kz', N'Сізде {projectId} жобасына жазу қолжетімділігі жоқ.', N'«{projectId}» жобасына деректер енгізе алмайсыз: оған қолжетімділігіңіз «Жазу» деңгейінен төмен. Бұл деңгейді жоба басшысынан немесе әкімшіден сұраңыз.'),
    (N'err.ECR-AUTH-0403.noProjectManageGrant', N'en', N'You have no Manage grant on project {projectId}.', N'You cannot manage the project "{projectId}": your access to it is below the level "Manage". Ask the manager of the project or your administrator for this level.'),
    (N'err.ECR-AUTH-0403.noProjectManageGrant', N'ru', N'У вас нет доступа уровня Manage к проекту {projectId}.', N'Вы не можете управлять проектом «{projectId}»: ваш доступ к нему ниже уровня «Управление». Попросите этот уровень у руководителя проекта или администратора.'),
    (N'err.ECR-AUTH-0403.noProjectManageGrant', N'kz', N'Сізде {projectId} жобасына Manage деңгейіндегі қолжетімділік жоқ.', N'«{projectId}» жобасын басқара алмайсыз: оған қолжетімділігіңіз «Басқару» деңгейінен төмен. Бұл деңгейді жоба басшысынан немесе әкімшіден сұраңыз.')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
-- ERR-names-project ── end of section ──
