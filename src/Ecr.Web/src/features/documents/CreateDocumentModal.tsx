import { useEffect, useRef, useState, type JSX } from 'react';
import { Checkbox, Select, Stack, Text } from '@mantine/core';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useNavigate } from 'react-router-dom';
import { apiFetch, EcrApiError } from '@/api/client';
import type { components } from '@/api/schema';
import type { CreateDocumentRequest, DocumentIdResponse } from '@/api/types';
import { projectsQuery } from '@/features/projects/allProjects';
import { fetchProjectTemplates, projectTemplatesKey } from '@/features/projects/projectTemplatesApi';
import { listDocuments } from './api';
import { groupRuleViolations } from './groupRuleViolations';
import { localized } from '@/shared/i18n/localized';
import { Banner } from '@/shared/ui/Banner';
import { ConfirmModal } from '@/shared/ui/ConfirmModal';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { KeyValue } from '@/shared/ui/KeyValue';
import { LocalizedInput, hasAnyText, type LocalizedValue } from '@/shared/ui/LocalizedInput';
import { showDone } from '@/shared/ui/notify';
import { problemText } from '@/shared/ui/problemText';
import { Wizard, type WizardStep } from '@/shared/ui/Wizard';
import { t } from '@/shared/i18n';

/**
 * Створення документа (`ФВ-3.1`, `ФВ-3.2`) — майстром (UI-31, `KIT.md` §6.9:
 * «≥ 2 кроків або є що перевірити перед застосуванням (створити документ…)» →
 * `Wizard`; макет — `docs/design/hybrid/screens-work.js`, `openCreate`).
 *
 * Кроки: Project → Template → Sheets → Review (додає `Wizard`; ✎ Period clarity: кроку Period немає — «один документ
 * на об'єкт, усі місяці всередині»).
 *
 * ✎ B74 P4 (D-576, рішення людини 13.11): проєкт «рік · об'єкт» тримає документи КІЛЬКОХ шаблонів, тож крок
 * Template повернувся — але обирається ШАБЛОН проєкту (`GET /projects/{id}/templates`), а не версія: версію й далі
 * визначає проєкт (V-12, V-11), вона показується в кроці й у підсумку. Один шаблон — обраний одразу, але крок
 * видно (людина бачить, за яким шаблоном заводиться документ). Аркуші — `document-template?templateId=`,
 * у запиті створення — `templateId`.
 *
 * ⛔ Дії не було в інтерфейсі: сторож вважав `POST /documents` досяжним, бо
 * клієнт ЧИТАЄ `GET /documents` тією самою адресою (`A7-42`).
 *
 * ⛔ Склад аркушів перевіряє сервер за `SheetGroupRule` (`ФВ-3.2`); тут —
 * live-попередження, і людина бачить склад у підсумку ДО створення («N з M»).
 * Типово включені всі аркуші, які віддав сервер (макет: «All are included by
 * default») — `RequiresAll`/`RequiresOne` повний склад не порушує.
 *
 * ⛔ Аркуші — ЛИШЕ з відповіді `GET /projects/{id}/document-template`: сервер
 * не віддає аркушів, яких користувач не бачить (прихований аркуш, P1), і
 * клієнт нічого не домальовує сам.
 *
 * ⚠ Вибір живе в цьому компоненті, а не в `data` майстра: від проєкту
 * залежать запити (шаблон, календар), а хуки запитів мусять жити тут.
 * `Wizard` дає кроки, перевірку, банер помилки й підсумок.
 */

// ⚠ Прямо зі схеми: `api/types.ts` — спільний файл.
type DocumentTemplateDto = components['schemas']['DocumentTemplateDto'];

/** ✎ fx-live-leftovers AC-1: 409 ECR-TMPL-0409 templateArchived — шаблон проєкту в архіві, нових документів за ним немає. */
export function isTemplateArchivedRefusal(error: unknown): boolean {
  return (
    error instanceof EcrApiError &&
    error.problem.errorCode === 'ECR-TMPL-0409' &&
    error.problem.extensions2?.['messageKey'] === 'err.ECR-TMPL-0409.templateArchived'
  );
}

/** Даних майстра немає: стан — нижче, у компоненті (див. шапку). */
type NoData = Record<string, never>;
const NoInitialData: NoData = {};

export function CreateDocumentModal({
  opened,
  onClose,
  preferredPeriodKey = null,
}: {
  opened: boolean;
  onClose: () => void;
  /**
   * ✎ Period clarity (людина 07.11, п. e): кроку «Period» більше немає — документ охоплює весь рік (сервер період
   * не приймає). Місяць, обраний у переліку, лише визначає, на якому місяці документ відкриється після створення.
   */
  preferredPeriodKey?: number | null;
}): JSX.Element {
  const queryClient = useQueryClient();
  const navigate = useNavigate();

  // ⛔ T2-06: діалог монтується ВЖЕ відкритим (лінивий чанк + `creatingRequested &&` на сторінці), а
  // Mantine `useFocusReturn` запам'ятовує елемент лише при ПЕРЕХОДІ `opened` false → true. Без переходу
  // перше закриття (Esc) лишало фокус на `BODY`. Тому майстер спершу монтується закритим і
  // відкривається наступним рендером, поки фокус ще на кнопці.
  const [armed, setArmed] = useState(false);
  useEffect(() => {
    setArmed(true);
  }, []);

  // ✎ A-18: вибір ЛЮДИНИ; `projectId` нижче — він або єдиний активний проєкт (обраний наперед).
  const [pickedProjectId, setProjectId] = useState<string | null>(null);

  // ✎ B74 P4: шаблон проєкту, обраний людиною; `null` — ще не обрано (єдиний шаблон підставляється нижче).
  const [pickedTemplateId, setPickedTemplateId] = useState<string | null>(null);

  // `null` — типовий склад (усі аркуші з відповіді сервера); масив — вибір людини.
  const [pickedSheets, setPickedSheets] = useState<number[] | null>(null);

  // ⛔ Опційне: `BusinessKey` лишається унікальним технічним ключем незалежно від імені.
  const [name, setName] = useState<LocalizedValue>({});

  // ⚠ Скидання при кожному відкритті — як і дані самого `Wizard`: вибір попереднього
  // разу, що лишився в полях, — найтихіший спосіб створити документ не того проєкту.
  useEffect(() => {
    if (!opened) return;

    setProjectId(null);
    setPickedTemplateId(null);
    setPickedSheets(null);
    setName({});
  }, [opened]);

  const projects = useQuery({
    ...projectsQuery,
    enabled: opened,
  });

  /*
   * ✎ A-18 (тестер 06.12): «єдиний проєкт не вибрано наперед». Єдиний активний проєкт — обраний одразу (як єдиний
   * шаблон нижче): вибору немає, а крок однаково видно. Питання «Discard?» рахує лише вибір людини (`hasInput`).
   */
  const activeProjects = (projects.data?.items ?? []).filter((project) => project.status === 'Active');
  const onlyProject = activeProjects.length === 1 && activeProjects[0] !== undefined ? String(activeProjects[0].id) : null;
  const projectId = pickedProjectId ?? onlyProject;

  /*
   * ✎ B74 P4: шаблони ОБРАНОГО проєкту — лише вони пропонуються в кроці Template (шаблон поза проєктом сервер
   * однаково відхилить: `422 err.ECR-DOC-0422.templateNotInProject`).
   */
  const projectTemplates = useQuery({
    queryKey: projectTemplatesKey(Number(projectId)),
    queryFn: () => fetchProjectTemplates(Number(projectId)),
    enabled: opened && projectId !== null,
  });

  // ✎ fx-live-leftovers-2 (AC-1): архівний шаблон не пропонується — створення на ньому однаково відмовило б
  // `ECR-TMPL-0409` (live: T401 давав сирий GUID і Retry). `=== true`: старіший сервер без поля — як доти.
  const templateRows = (projectTemplates.data ?? []).filter((row) => row.isArchived !== true);

  /*
   * ⚠ Відмову читаємо ТУТ, у рендері компонента, а не лише в `render` кроку: React Query перемальовує компонент лише
   * за властивостями, які той прочитав (tracked props), а `render` кроку викликає `Wizard` пізніше. Доти (до B74)
   * відмову «проявляли» сторонні перерисовки запиту документів проєкту; без нього банер відмови не з'являвся.
   */
  const templatesError = projectTemplates.error;

  // Єдиний шаблон проєкту — обраний одразу (крок однаково видно); вибір людини — лише з шаблонів цього проєкту.
  const templateId =
    pickedTemplateId !== null && templateRows.some((row) => String(row.templateId) === pickedTemplateId)
      ? pickedTemplateId
      : templateRows.length === 1 && templateRows[0] !== undefined
        ? String(templateRows[0].templateId)
        : null;

  const templateRow = templateRows.find((row) => String(row.templateId) === templateId) ?? null;

  /*
   * ✎ Pass2 п. 4 (людський прохід 07.11, P3): повторне створення давало другий документ без жодного слова — майстер
   * ПОПЕРЕДЖАЄ, показуючи наявний документ (`listDocuments`).
   * ✎ B74 (людина 24.11, live: «чому я бачу це і для чого?»): проєкт «рік · об'єкт» тримає документи КІЛЬКОХ
   * шаблонів (D-576), тож «у проєкту вже є документ» на кроці Project був шумом — документ іншого шаблону нічого не
   * каже про новий. Попередження — лише про документ ОБРАНОГО шаблону цього проєкту: перелік питається, коли
   * `documentCount` шаблону проєкту > 0, і фільтрується кодом шаблону (`templateCode`, B109).
   * ⚠ «Один документ на проєкт» — прапорець ШАБЛОНУ (B151, `409 ECR-DOC-4092 documentExistsForTemplate`,
   * `ProjectTemplateDto.singleDocumentPerProject`): прапорцевий шаблон із документом блокує Next (`singleBlocked` нижче),
   * шаблон без прапорця сервер дозволяє вдруге — Next доступний, текст лише не запрошує «створити ще один».
   * ⚠ Ключ під `['documents', …]`: створення інвалідує його разом із переліком.
   */
  const templateCode = templateRow?.templateCode ?? null;
  const existing = useQuery({
    queryKey: ['documents', 'create-existing', projectId, templateCode],
    queryFn: () => listDocuments({ periodKey: null, projectId: Number(projectId), templateCode }),
    enabled:
      opened && projectId !== null && templateRow !== null && templateRow.singleDocumentPerProject && templateRow.documentCount > 0,
  });

  // ✎ b74-no-advisory (людина 25.11): попередження лише для шаблону з прапором «один документ на проєкт»; без прапора — жодної плашки.
  const existingDocs =
    templateRow !== null && templateRow.singleDocumentPerProject && templateRow.documentCount > 0 ? (existing.data?.items ?? []) : [];
  const firstExisting = existingDocs[0] ?? null;

  const template = useQuery({
    queryKey: ['projects', Number(projectId), 'document-template', templateId],
    queryFn: () =>
      apiFetch<DocumentTemplateDto>(
        `/api/v1/projects/${projectId ?? ''}/document-template?templateId=${templateId ?? ''}`,
      ),
    enabled: opened && projectId !== null && templateId !== null,
  });

  // ⚠ Те саме для відмови складу шаблону: прочитана тут — відстежується (див. `templatesError`).
  const templateError = template.error;
  const versionId = template.data?.templateVersionId ?? null;
  const available = template.data?.sheets ?? [];
  const sheets = pickedSheets ?? available.map((sheet) => sheet.id);

  const projectCode =
    projects.data?.items.find((project) => String(project.id) === projectId)?.code ?? null;

  const sheetLabel = (sheet: (typeof available)[number]): string =>
    `${localized(sheet.nameL10n) || sheet.code} (${sheet.code})`;

  // ⛔ Директива «live-попередження про порушення SheetGroupRule»: не блокує — сервер
  // лишається останньою лінією правди.
  const violations = groupRuleViolations(template.data, sheets);

  /*
   * ⛔ B145: одна постановка на відкриття майстра. Сервер дублі документів приймає (ключ видає сам), тож
   * кожен зайвий `POST` — зайвий документ, а самого `create.isPending` для одного запиту мало:
   *   - після відповіді сервера `onSuccess` виклику ще чекає перечитування переліку (`invalidateQueries`):
   *     мутація вже не `isPending`, майстер ще ВІДКРИТИЙ, і активна «Create» слала другий `POST`;
   *   - після `onClose` майстер ще ~200 мс у DOM (анімація закриття) — те саме;
   *   - два кліки до першого перемальовування зайнятість кнопки не зупиняє зовсім.
   * Тому — прапорець: ставиться кліком, знімається лише відмовою сервера (людина виправляє й повторює) і
   * новим відкриттям. `created` тримає кнопку зайнятою від успіху до закриття: активна кнопка, що нічого
   * не робить, — загадка.
   */
  const creating = useRef(false);
  const [created, setCreated] = useState(false);

  useEffect(() => {
    if (!opened) return;

    creating.current = false;
    setCreated(false);
  }, [opened]);

  const create = useMutation({
    // ⛔ N3-05: відмову показує майстер (банер у кроці Review через `api.fail` у per-call
    // `onError`). Глобальна сітка (`queryClient.ts`) бачить лише `options.onError`/`meta.handled`,
    // тож без прапорця додавала другий тост поверх банера.
    meta: { handled: true },
    mutationFn: () =>
      apiFetch<DocumentIdResponse>('/api/v1/documents', {
        method: 'POST',
        body: JSON.stringify({
          projectId: Number(projectId),
          // ✎ B74 P4: документ — за ОБРАНИМ шаблоном проєкту (бізнес-ключ тоді несе код шаблону).
          templateId: Number(templateId),
          templateVersionId: Number(versionId),
          sheetDefIds: sheets,

          // ⚠ Поле пропускається цілком, а не надсилається `undefined`
          // (`exactOptionalPropertyTypes`).
          ...(hasAnyText(name) ? { name } : {}),
        } satisfies CreateDocumentRequest),
      }),
  });

  /*
   * ⛔ Перелік проєктів збирався через `?? []`, тобто відмова сервера робила
   * його порожнім і мовчала: людина читала його як «активних проєктів немає».
   */
  const sourceError = projects.error ?? null;

  /*
   * ✎ Pass2 п. 5 (P3): Esc / ✕ / Cancel посеред майстра мовчки губили введене. Вибір живе тут, а не в `data`
   * майстра (див. шапку), тож `Wizard` не бачить «незбереженого» — питання ставить сам майстер документа, коли є
   * що втрачати (обраний проєкт, змінений склад аркушів або назва). Порожній майстер закривається одразу.
   */
  const hasInput = pickedProjectId !== null || pickedTemplateId !== null || pickedSheets !== null || hasAnyText(name);
  const [discarding, setDiscarding] = useState(false);

  useEffect(() => {
    if (opened) setDiscarding(false);
  }, [opened]);

  const requestClose = (): void => {
    if (hasInput) setDiscarding(true);
    else onClose();
  };

  /** Відкрити наявний документ замість створення ще одного (п. 4). */
  const openExisting = async (documentId: number): Promise<void> => {
    onClose();
    await navigate(
      `/documents/${String(documentId)}` +
        (preferredPeriodKey === null ? '' : `?periodKey=${String(preferredPeriodKey)}`),
    );
  };

  /*
   * ✎ B74 (24.11): шаблон «один документ на проєкт» (B151, `singleDocumentPerProject`) з документом у цьому проєкті —
   * Next вимкнено, а дія кроку — «Open <ключ>»: сервер другий документ однаково відхилив би `409 ECR-DOC-4092`.
   * Рахунок — `documentCount` шаблону проєкту (рахує й невидимі людині документи, як і сервер); невидимий документ —
   * окремий текст без ключа (номер чужого документа не розкривається, як і в деталях 4092).
   */
  const limit = templateRow === null ? null : (templateRow.maxDocumentsPerProject ?? (templateRow.singleDocumentPerProject ? 1 : null));
  const singleBlocked = templateRow !== null && limit !== null && templateRow.documentCount >= limit;

  const hiddenSingleBanner =
    singleBlocked && firstExisting === null && existing.isSuccess ? (
      <Banner
        tone="warning"
        testId="create-existing-documents"
        title={t('documents.createExistsTitle')}
        text={t('documents.createExistsSingleHidden')}
      />
    ) : null;

  const existingBanner =
    firstExisting === null ? hiddenSingleBanner : (
      <Banner
        tone="warning"
        testId="create-existing-documents"
        title={t('documents.createExistsTitle')}
        text={
          singleBlocked
            ? limit === 1
              ? t('documents.createExistsSingleText', { key: firstExisting.businessKey })
              : t('documents.createLimitText', { limit: limit ?? 0, key: firstExisting.businessKey })
            : t('documents.createExistsText', { key: firstExisting.businessKey })
        }
        actions={[
          {
            label: t('documents.createExistsOpen', { key: firstExisting.businessKey }),
            onClick: () => void openExisting(firstExisting.id),
          },
          ...(existingDocs.length > 1 || (existing.data?.nextCursor ?? null) !== null
            ? [
                {
                  label: t('documents.createExistsShowAll'),
                  onClick: () => {
                    onClose();
                    // Перелік документів — маршрут `/`; фільтр проєкту — `?projectId=` (`documentListFilters`).
                    void navigate(`/?projectId=${String(projectId)}`);
                  },
                  variant: 'subtle' as const,
                },
              ]
            : []),
        ]}
      />
    );

  const steps: WizardStep<NoData>[] = [
    {
      id: 'project',
      label: t('documents.project'),
      hint: t('documents.createProjectHint'),
      canNext: () => projectId !== null,
      nextBlockedReason: () => t('periods.pickProject'),
      render: () => (
        <Stack gap="xs">
          {sourceError !== null && (
            <ErrorAlert error={sourceError} onRetry={() => void projects.refetch()} />
          )}

          <Select
            label={t('documents.project')}
            placeholder={t('periods.pickProject')}
            required
            // ⛔ Лише активні: у чернетці періоди закриті (`A7-25`).
            data={activeProjects.map((project) => ({ value: String(project.id), label: project.code }))}
            value={projectId}
            onChange={(value) => {
              setProjectId(value);

              // Шаблони й аркуші належать проєкту: залишений вибір від попереднього послав би
              // на сервер ідентифікатори з чужої структури.
              setPickedTemplateId(null);
              setPickedSheets(null);
            }}
          />

          <LocalizedInput
            label={t('documents.name')}
            description={t('documents.nameHint')}
            value={name}
            onChange={setName}
          />
        </Stack>
      ),
    },
    {
      // ✎ B74 P4 (D-576): шаблон нового документа — лише шаблони обраного проєкту.
      id: 'template',
      label: t('documents.template'),
      hint: t('documents.createTemplateStep'),
      // ✎ B74: прапорцевий шаблон із документом — далі шляху немає, лише «Open <ключ>» у банері кроку.
      canNext: () => templateId !== null && versionId !== null && !singleBlocked,
      render: () => (
        <Stack gap="xs">
          {templatesError !== null && (
            <ErrorAlert error={templatesError} onRetry={() => void projectTemplates.refetch()} />
          )}

          <Select
            label={t('documents.template')}
            required
            data={templateRows.map((row) => {
              const rowName = localized(row.templateNameL10n);

              return {
                value: String(row.templateId),
                label: rowName.length > 0 ? `${row.templateCode} · ${rowName}` : row.templateCode,
              };
            })}
            value={templateId}
            allowDeselect={false}
            onChange={(value) => {
              setPickedTemplateId(value);

              // Аркуші належать шаблону: склад іншого шаблону з цього вибору не складеш.
              setPickedSheets(null);
            }}
          />

          {/* ⚠ Відмова окремим банером: без нього «немає права», архівний шаблон (`ECR-TMPL-0409`) чи шаблон
              поза проєктом (`ECR-DOC-0422`) виглядали б як шаблон без аркушів. */}
          {/* ✎ fx-live-leftovers AC-1: архівний шаблон — людське пояснення без коду, ідентифікатора кореляції й «Retry»
              (повтор не допоможе: шаблон не повернеться з архіву сам); решта відмов — як і була. */}
          {templateError !== null && isTemplateArchivedRefusal(templateError) && (
            <Banner
              tone="warning"
              testId="create-template-archived"
              title={t('documents.createTemplateArchivedTitle')}
              text={problemText(templateError).detail ?? t('documents.createTemplateArchivedText')}
            />
          )}
          {templateError !== null && !isTemplateArchivedRefusal(templateError) && (
            <ErrorAlert error={templateError} onRetry={() => void template.refetch()} />
          )}

          {template.data !== undefined && (
            <KeyValue
              items={[
                {
                  label: t('documents.version'),
                  value: `${template.data.templateCode} · v${template.data.version}`,
                  hint: t('documents.createTemplateHint'),
                },
              ]}
            />
          )}

          {/* ✎ B74: «документ уже є» — лише про ОБРАНИЙ шаблон, тож і місце йому тут, а не на кроці Project. */}
          {existingBanner}
        </Stack>
      ),
    },
    {
      id: 'sheets',
      label: t('documents.sheets'),
      hint: t('documents.createSheetsHint'),
      validate: () =>
        sheets.length === 0
          ? { message: t('documents.createNoSheets'), focus: 'input[type="checkbox"]' }
          : null,
      render: () => (
        <Stack gap="xs">
          <Text size="xs" c="dimmed">
            {t('documents.sheetsHint')}
          </Text>

          {available.map((sheet) => (
            <Checkbox
              key={sheet.id}
              label={sheetLabel(sheet)}
              checked={sheets.includes(sheet.id)}
              onChange={(event) => {
                // ⛔ `checked` читається ОДРАЗУ: `event.currentTarget` React обнуляє після
                // обробника, а апдейтер під `StrictMode` викликається двічі.
                const checked = event.currentTarget.checked;

                setPickedSheets(
                  checked ? [...sheets, sheet.id] : sheets.filter((id) => id !== sheet.id),
                );
              }}
            />
          ))}

          {violations.length > 0 && (
            <Stack gap="xs" mt="xs" data-testid="create-group-violations">
              {violations.map((message) => (
                <Text key={message} size="sm" c="statusError">
                  {message}
                </Text>
              ))}
            </Stack>
          )}
        </Stack>
      ),
    },
  ];

  const included = available.filter((sheet) => sheets.includes(sheet.id));

  // ✎ P-1129-ACCESS (AC-7): сервер відмовив за лімітом — наявні документи, які людина бачить, відкриваються звідси. Читач
  // режиму власника чужих не бачить і не рахує, тож `singleBlocked` його не спиняє: остаточне слово — сервера.
  const limitLinks = limitRefusalDocuments(create.error);

  return (
    <>
    <Wizard<NoData>
      opened={opened && armed}
      title={t('documents.create')}
      initialData={NoInitialData}
      steps={steps}
      labels={{ back: t('wizard.back'), next: t('wizard.next'), review: t('wizard.review') }}
      applyLabel={t('documents.createApply')}
      isApplying={create.isPending || created}
      summary={() => (
        <Stack gap="xs">
        {limitLinks !== null && (
          <Banner
            tone="warning"
            testId="create-limit-refused"
            title={t('documents.createLimitTitle')}
            text={limitLinks.length === 0 ? t('documents.createLimitHidden') : t('documents.createLimitOpen')}
            actions={limitLinks.map((id) => ({
              label: t('documents.createLimitOpenOne', { id }),
              onClick: () => void openExisting(id),
            }))}
          />
        )}
        <KeyValue
          items={[
            { label: t('documents.project'), value: projectCode },
            // ✎ B74 P4 (D-576): шаблон — під власним підписом «Template»; версія — окремим рядком.
            {
              label: t('documents.template'),
              value: template.data === undefined ? null : template.data.templateCode,
              mono: true,
            },
            {
              label: t('documents.version'),
              value: template.data === undefined ? null : `v${template.data.version}`,
            },
            {
              label: t('documents.sheets'),
              value: t('documents.createSheetsCount', {
                included: included.length,
                total: available.length,
              }),
              hint: included.map((sheet) => localized(sheet.nameL10n) || sheet.code).join(' · '),
            },
            { label: t('documents.name'), value: hasAnyText(name) ? localized({ values: name }) : null },
          ]}
        />
        </Stack>
      )}
      // ✎ Pass2 п. 4 / ✎ B74: підсумок перед створенням теж каже, що документ ОБРАНОГО шаблону в проєкті вже є.
      reviewText={
        firstExisting === null
          ? t('documents.createReviewText')
          : `${t('documents.createReviewText')} ${t('documents.createExistsReview', { key: firstExisting.businessKey })}`
      }
      onApply={(_data, api) => {
        // ⛔ B145: одна постановка на відкриття (див. `creating` вище).
        if (creating.current) return;
        creating.current = true;

        create.mutate(undefined, {
          onSuccess: async (result) => {
            setCreated(true);
            await queryClient.invalidateQueries({ queryKey: ['documents'] });

            // ⚠ Не `api.close()`: це той самий `onClose` майстра, тобто `requestClose` з питанням «Discard?» —
            // після створення втрачати нічого.
            onClose();
            showDone(t('documents.created'));

            // Одразу відкриваємо документ: інакше людина шукає його в переліку за
            // бізнес-ключем, якого ще не бачила.
            // ✎ Period clarity: документ — на весь рік; відкривається на місяці, обраному в переліку, а без
            // нього — на поточному (`DocumentPage`).
            await navigate(
              `/documents/${result.documentId}` +
                (preferredPeriodKey === null ? '' : `?periodKey=${String(preferredPeriodKey)}`),
            );
          },

          // ⚠ Відмова (порушення складу, 403, 409) — банером у кроці Review, без втрати
          // введеного: «Back» веде до аркушів, де її можна виправити.
          onError: (error) => {
            creating.current = false;
            const shown = problemText(error);
            api.fail(shown.detail === null ? shown.title : `${shown.title}: ${shown.detail}`);
          },
        });
      }}
      onClose={requestClose}
      // ⚠ `dirty` майстра тут ніколи не стає `true` (вибір живе в цьому компоненті, `update` не викликається),
      // тож питання «Discard?» ставить `requestClose` вище (✎ Pass2 п. 5), а не цей колбек.
      onExitUnsaved={() => true}
    />

    {/* ✎ Pass2 п. 5: підтвердження всередині сторінки (не `window.confirm`) — той самий `ConfirmModal`, що в
        `BindingWizard`/`AddTableWizard`. «Keep editing» лишає майстер із введеним. */}
    <ConfirmModal
      opened={opened && discarding}
      title={t('documents.createDiscardTitle')}
      text={t('documents.createDiscardText')}
      verb={t('documents.createDiscardVerb')}
      cancelLabel={t('documents.createKeepEditing')}
      onConfirm={() => {
        setDiscarding(false);
        onClose();
      }}
      onClose={() => setDiscarding(false)}
    />
    </>
  );
}

/**
 * Документи з відмови за лімітом шаблону (`409 ECR-DOC-4092`): `existingDocumentIds` (ліміт > 1) або `existingDocumentId`
 * (один на проєкт, B151) — сервер називає лише видимі людині. `null` — це не відмова за лімітом.
 */
export function limitRefusalDocuments(error: unknown): readonly number[] | null {
  if (!(error instanceof EcrApiError) || error.problem.errorCode !== 'ECR-DOC-4092') return null;
  const details = error.problem.extensions2 ?? {};
  const many = details['existingDocumentIds'];
  const ids = Array.isArray(many) ? many : [details['existingDocumentId']];

  return ids.map(Number).filter((id) => Number.isSafeInteger(id) && id > 0);
}
