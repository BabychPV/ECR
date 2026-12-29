-- SEC-manager-narrow ── ru/kz: P-1201-LIMITS: архівація лише для тих, хто бачить усі документи; відмови без кількості чужих документів ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-AUTH-0403.archiveNeedsViewAll', N'ru', N'Архивировать проект «{projectId}» может только тот, кто видит все его документы (право «Document.ViewAll») или администратор.'),
    (N'err.ECR-AUTH-0403.archiveNeedsViewAll', N'kz', N'«{projectId}» жобасын оның барлық құжаттарын көретін адам («Document.ViewAll» құқығы) немесе әкімші ғана мұрағаттай алады.'),
    (N'err.ECR-PRD-0409.deleteNotDraftHidden', N'ru', N'Удалить можно только черновик проекта без документов (этот: {status}).'),
    (N'err.ECR-PRD-0409.deleteNotDraftHidden', N'kz', N'Тек құжатсыз жоба нобайын жоюға болады (бұл: {status}).'),
    (N'err.ECR-PRD-0409.deleteHasDocumentsHidden', N'ru', N'Удалить можно только черновик проекта без документов (в этом документы есть).'),
    (N'err.ECR-PRD-0409.deleteHasDocumentsHidden', N'kz', N'Тек құжатсыз жоба нобайын жоюға болады (мұнда құжаттар бар).'),
    (N'err.ECR-PRD-0409.templateHasDocumentsHidden', N'ru', N'В проекте есть документы шаблона «{templateCode}»: сначала удалите или перенесите их.'),
    (N'err.ECR-PRD-0409.templateHasDocumentsHidden', N'kz', N'Жобада «{templateCode}» үлгісінің құжаттары бар: алдымен оларды жойыңыз немесе көшіріңіз.'),
    (N'err.ECR-TMPL-0409.documentLimitBelowExistingHidden', N'ru', N'В одном из проектов документов этого шаблона уже больше, поэтому предел не может быть {limit}.'),
    (N'err.ECR-TMPL-0409.documentLimitBelowExistingHidden', N'kz', N'Жобалардың бірінде осы үлгінің құжаттары одан көп, сондықтан шек {limit} бола алмайды.'),
    (N'err.ECR-PRD-0409.purgeHasDependantsHidden', N'ru', N'Проект {code} нельзя удалить: его данные читают документы других проектов, часть из них вам не видна. Видимые: {dependants}. Сначала уберите зависимость.'),
    (N'err.ECR-PRD-0409.purgeHasDependantsHidden', N'kz', N'{code} жобасын жою мүмкін емес: оның деректерін басқа жобалардың құжаттары оқиды, олардың бір бөлігі сізге көрінбейді. Көрінетіндері: {dependants}. Алдымен тәуелділікті алып тастаңыз.'),
    (N'err.ECR-DOC-0409.purgeHasDependantsHidden', N'ru', N'Документ {code} нельзя удалить: его данные читают другие документы, часть из них вам не видна. Видимые: {dependants}. Сначала уберите зависимость.'),
    (N'err.ECR-DOC-0409.purgeHasDependantsHidden', N'kz', N'{code} құжатын жою мүмкін емес: оның деректерін басқа құжаттар оқиды, олардың бір бөлігі сізге көрінбейді. Көрінетіндері: {dependants}. Алдымен тәуелділікті алып тастаңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- SEC-manager-narrow ── кінець секції ──
-- SEC-manager-narrow ── en ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-AUTH-0403.archiveNeedsViewAll', N'en', N'Only someone who sees all documents of project "{projectId}" (the Document.ViewAll permission) or an administrator can archive it.', 1),
    (N'err.ECR-PRD-0409.deleteNotDraftHidden', N'en', N'Only draft projects without documents can be deleted (this one: {status}).', 1),
    (N'err.ECR-PRD-0409.deleteHasDocumentsHidden', N'en', N'Only draft projects without documents can be deleted (this one has documents).', 1),
    (N'err.ECR-PRD-0409.templateHasDocumentsHidden', N'en', N'The project has documents of template «{templateCode}»: delete or move them first.', 1),
    (N'err.ECR-TMPL-0409.documentLimitBelowExistingHidden', N'en', N'One of the projects already has more documents of this template, so the limit cannot be {limit}.', 1),
    (N'err.ECR-PRD-0409.purgeHasDependantsHidden', N'en', N'Project {code} cannot be deleted: documents of other projects read its data, and you cannot see some of them. Visible: {dependants}. Remove the dependency first.', 1),
    (N'err.ECR-DOC-0409.purgeHasDependantsHidden', N'en', N'Document {code} cannot be deleted: other documents read its data, and you cannot see some of them. Visible: {dependants}. Remove the dependency first.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- SEC-manager-narrow ── кінець секції ──
