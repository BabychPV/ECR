import { Suspense, lazy, useState, type JSX } from 'react';
import { Button, Group, Modal, Stack, Table, Text, TextInput, VisuallyHidden } from '@mantine/core';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type {
  CreatePeriodPolicyRequest,
  PeriodCalendarDto,
  PeriodPolicyDto,
  UpdatePeriodPolicyRequest,
} from '@/api/types';
import { todayDateOnly } from '@/shared/format';
import { localized } from '@/shared/i18n/localized';
import { AsyncBoundary } from '@/shared/ui/AsyncBoundary';
import { showApiError, showDone } from '@/shared/ui/notify';
import { t } from '@/shared/i18n';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import type { LaneSpec } from './PolicyCalendar';
import { PolicyEditor } from './PolicyEditor';
import {
  draftOf,
  draftOffsets,
  projectBasis,
  sampleBasis,
  siteToday,
  type CalendarBasis,
  type PolicyDraft,
} from './policyCalendarModel';
import { fetchProjectTemplates, projectTemplatesKey, type ProjectTemplateDto } from './projectTemplatesApi';
import { ruleKindHint, ruleKindOf, ruleLabel } from './windowModel';

/* ✎ project-window: редактор правила шаблону — за `import()`: потрібен лише після кліку на доріжці. */
const TemplateRuleEditor = lazy(async () => ({
  default: (await import('./TemplateRuleEditor')).TemplateRuleEditor,
}));

/**
 * Нова політика стартує з типових зсувів — тих самих, що й до календаря.
 *
 * ⚠ `yearGraceOffsetDays` — поля в редакторі більше немає (✎ project-window, етап 2: вікно задає проєкт), але `POST` і
 * `PUT` політики його досі вимагають: нова політика шле давнє типове 45, наявна — своє збережене число без змін.
 */
const NewPolicyDefaults: PolicyDraft = {
  openOffsetDays: 0,
  graceOffsetDays: 15,
  hardCloseOffsetDays: 45,
  yearGraceOffsetDays: 45,
};

/** Узагальнені доріжки, коли шаблонів проєкту немає (зразковий рік або перелік шаблонів не прочитано). */
function genericLanes(basis: CalendarBasis): LaneSpec[] {
  if (basis.source === 'sample') {
    return [
      { key: 'monthly', name: t('periods.policyCalendar.lane.genericMonthly'), rule: 'periodic' },
      { key: 'year', name: t('periods.policyCalendar.lane.genericYear'), rule: 'year' },
    ];
  }
  const monthly = basis.kind === 'Monthly';
  return [
    {
      key: 'all',
      name: t(monthly ? 'periods.policyCalendar.lane.genericMonthly' : 'periods.policyCalendar.lane.genericPeriodic'),
      rule: 'periodic',
    },
  ];
}

/** Що доріжкам шаблонів потрібно знати про редактор, у якому вони намальовані. */
interface LaneContext {
  /** Політика, яку зараз редагують: її доріжки йдуть за чернеткою, решта — за збереженими зсувами своєї політики. */
  readonly editedPolicyId: number;
  /** Політика проєкту — за нею живуть шаблони з правилом «як у проєкті». */
  readonly projectPolicy: PeriodPolicyDto;
  readonly policies: readonly PeriodPolicyDto[];
  /** Відкрити редактор правила шаблону; без нього доріжка лише показує правило. */
  readonly onEdit: ((template: ProjectTemplateDto) => void) | undefined;
}

/**
 * ✎ project-window (етап 2, §5.3): доріжка на кожен шаблон проєкту — за ЙОГО правилом у проєкті:
 *   - «як у проєкті» — стан проєкту за політикою проєкту;
 *   - «помісячно» — власний набір зсувів, лише за датами, обрізаний вікном шаблону;
 *   - «усе вікно» (річні дані або всі дані) — одна смуга: відкрито до кінця року проєкту, пізні правки до кінця вікна.
 * Підпис доріжки — назва правила; `onEdit` робить її місцем редагування правила.
 *
 * ⚠ Старіший сервер без `ruleKind`: діє давній прапорець шаблону, і лише в МІСЯЧНОМУ проєкті (`ruleKindOf`).
 */
function templateLanes(templates: readonly ProjectTemplateDto[], basis: CalendarBasis, context: LaneContext): LaneSpec[] {
  const monthly = basis.kind === 'Monthly';

  return templates.map((template) => {
    const kind = ruleKindOf(template, monthly);
    const rulePolicy = kind === 'Monthly' ? context.policies.find((policy) => policy.id === template.periodPolicyId) : undefined;
    // Чиї зсуви малює доріжка: власного набору помісячного правила або політики проєкту.
    const policy = kind === 'Monthly' ? rulePolicy : context.projectPolicy;
    const followsDraft = policy === undefined || policy.id === context.editedPolicyId;
    const onEdit = context.onEdit;

    return {
      key: `t${String(template.templateId)}`,
      name: `${localized(template.templateNameL10n)} (${template.templateCode})`,
      rule: kind === 'WholeWindowYearData' || kind === 'WholeWindowAll' ? 'year' : 'periodic',
      pill: ruleLabel(template, rulePolicy?.code, monthly),
      offsets: followsDraft ? undefined : draftOffsets(draftOf(policy)),
      own: kind === 'Monthly',
      windowOffsetDays: template.windowOffsetDays ?? undefined,
      // Перевизначення автоповернення діє лише на помісячне правило; «як у системі» — малюємо типове (увімкнено).
      hold: kind === 'Monthly' ? (template.yearEndAutoReopen ?? true) : true,
      note: kind === 'Inherit' ? undefined : ruleKindHint(kind),
      onEdit: onEdit === undefined ? undefined : () => onEdit(template),
      editLabel: t('projects.rule.editOf', { template: template.templateCode }),
    };
  });
}

/**
 * CRUD політик періодів (T6/#37).
 *
 * ⛔ До цього завести чи змінити політику можна було лише сідингом або рукою
 * DBA: `GET …/period-policies` уже існував (`A7-56`, форма створення проєкту
 * має з чого вибирати), а запису не було зовсім. Наслідок — річний пільговий
 * строк проєкту (`Project.YearGraceOffsetDays`) стояв літералом `45` завжди,
 * незалежно від обраної політики: змінити його інакше, ніж редагуючи
 * `09-seed.sql` і перерозгортаючи базу, не можна було нічим.
 *
 * ✎ UAT 08.11 (e1): зміна offsets наявної політики одразу просуває стани місяців проєктів, що на неї посилаються
 * (сервер, PeriodStateCatchUp), тому тост — «Policy saved. Month states updated.» (`periods.policyUpdated`), а не
 * «on their next calendar rebuild».
 *
 * ✎ policy-calendar (12.12, макет погоджено власником): замість таблиці з чотирма числами на рядок — перелік політик
 * (вибір; політика проєкту обрана одразу й позначена «Used by …») і редактор обраної: поля зсувів над календарем з
 * доріжкою на кожен шаблон проєкту, смуги живцем за чернеткою, і попередження про наслідки ДО збереження. Політика не
 * цього проєкту і нова політика — на зразковому році. Запити й тіла — ті самі, що й до календаря.
 *
 * ✎ project-window (етап 2, §5.3): поля й колонки «Year grace» немає (вікно задає проєкт; число політики йде в `PUT`
 * незмінним); доріжка шаблону показує його правило в проєкті й відкриває редактор правила (`canEditRules`).
 */
export function PeriodPolicyManager({
  openerLabel,
  describedBy,
  openerAriaLabel,
  calendar,
  projectCode,
  projectActive = true,
  canEditRules = false,
}: {
  /** ✎ UAT project-settings: повна назва кнопки-відкривача; без неї — «Manage policies». */
  readonly openerLabel?: string;
  /** Id опису дії поруч із кнопкою (`aria-describedby`). */
  readonly describedBy?: string;
  /** ✎ project-general-ui: повна доступна назва кнопки, коли видимий підпис короткий («Manage…»). */
  readonly openerAriaLabel?: string;
  /**
   * ✎ f5: календар проєкту, з вкладки Settings якого відкрито діалог. Політики спільні між проєктами; календар доріжок —
   * для ЦЬОГО проєкту. Без нього — зразковий рік.
   */
  readonly calendar?: PeriodCalendarDto | undefined;
  /** Код того самого проєкту — у заголовку й попередженні. */
  readonly projectCode?: string | undefined;
  /** ✎ policy-calendar: збереження перераховує стани лише активного проєкту (`PeriodStateCatchUp`). */
  readonly projectActive?: boolean;
  /** ✎ project-window: `Project.Manage` + грант Manage і не архівний проєкт — доріжка шаблону редагує його правило. */
  readonly canEditRules?: boolean;
} = {}): JSX.Element {
  const queryClient = useQueryClient();
  const [opened, setOpened] = useState(false);

  // Чернетка нової політики — код і чотири зсуви.
  const [draftCode, setDraftCode] = useState('');
  const [newDraft, setNewDraft] = useState<PolicyDraft>(NewPolicyDefaults);

  // Обрана політика: id, «нова» або `null` — тоді політика цього проєкту (інакше перша в переліку).
  const [selection, setSelection] = useState<number | 'new' | null>(null);

  // ✎ project-window: шаблон, правило якого редагується з доріжки; редактор монтується з першим відкриттям.
  const [ruleRow, setRuleRow] = useState<ProjectTemplateDto | null>(null);
  const [ruleOpened, setRuleOpened] = useState(false);

  const policies = useQuery({
    queryKey: ['period-policies'],
    queryFn: () => apiFetch<PeriodPolicyDto[]>('/api/v1/projects/period-policies'),
    enabled: opened,
  });

  const projectPolicyId = calendar?.policy.id ?? null;
  const projectId = calendar?.projectId;

  // ✎ policy-calendar: доріжка на кожен шаблон проєкту. Збій чи порожньо — узагальнена доріжка, діалог працює далі.
  const templates = useQuery({
    queryKey: projectTemplatesKey(projectId ?? 0),
    queryFn: () => fetchProjectTemplates(projectId ?? 0),
    enabled: opened && projectId !== undefined && projectCode !== undefined,
  });

  const refresh = async (): Promise<void> => {
    await queryClient.invalidateQueries({ queryKey: ['period-policies'] });
    // ✎ UAT 08.11 (e1): сервер одразу просуває стани місяців за новими межами — календарі перечитуються, щоб
    // Periods без очікування показала Locked/Reopen.
    await queryClient.invalidateQueries({ queryKey: ['periods'] });
  };

  const create = useMutation({
    mutationFn: () =>
      apiFetch<PeriodPolicyDto>('/api/v1/projects/period-policies', {
        method: 'POST',
        body: JSON.stringify({
          code: draftCode.trim(),
          ...draftOffsets(newDraft),
        } satisfies CreatePeriodPolicyRequest),
      }),
    onSuccess: async (created) => {
      await refresh();
      setDraftCode('');
      setNewDraft(NewPolicyDefaults);
      // ✎ policy-calendar: щойно створена політика — одразу в редакторі (вона вже в переліку).
      const createdId = (created as Partial<PeriodPolicyDto> | null)?.id;
      if (typeof createdId === 'number') setSelection(createdId);
      showDone(t('periods.policyCreated'));
    },

    // ⚠ Код зайнятий (`ECR-PRD-4091`) або пільговий строк довший за жорстке
    // закриття (`ECR-PRD-4225`) приходять поясненням, а не «не вдалося
    // зберегти»: обидві помилки виправні прямо тут.
    onError: showApiError,
  });

  const [editing, setEditing] = useState<Record<number, PolicyDraft>>({});

  // ⛔ UAT 08.11 (f/g): тіло — ЗАВЖДИ поточні значення політики (`draftFor`), а не `editing[id]`. На
  // невідредагованій політиці `editing[id]` був `undefined`, `JSON.stringify(undefined)` — теж, і «Save»
  // слав PUT без тіла (415). Повторне збереження незмінних зсувів законне: сервер ще раз просуває стани.
  const update = useMutation({
    mutationFn: ({ id, body }: { readonly id: number; readonly body: UpdatePeriodPolicyRequest }) =>
      apiFetch<PeriodPolicyDto>(`/api/v1/projects/period-policies/${id}`, {
        method: 'PUT',
        body: JSON.stringify(body satisfies UpdatePeriodPolicyRequest),
      }),
    onSuccess: async () => {
      await refresh();
      showDone(t('periods.policyUpdated'));
    },
    onError: showApiError,
  });
  // ✎ ФВ-14.26: індикатор на кнопці — із затримкою (`usePendingLoading`), а не з першого кадру; подвійне натискання
  // стримує `isPending` у самому обробнику (B149), а не вигляд кнопки.
  const updateLoading = usePendingLoading(update.isPending);
  const createLoading = usePendingLoading(create.isPending);

  const draftFor = (policy: PeriodPolicyDto): PolicyDraft => editing[policy.id] ?? draftOf(policy);

  // Сьогодні — за поясом майданчика проєкту (стани місяців рахує сервер саме так); без проєкту — день людини.
  const today = (calendar === undefined ? null : siteToday(calendar.timeZoneId)) ?? todayDateOnly();
  const ownBasis = calendar === undefined || projectCode === undefined
    ? null
    : projectBasis(calendar, today, { rederives: projectActive });
  const sample = sampleBasis(todayDateOnly());

  const selectedOf = (all: readonly PeriodPolicyDto[]): PeriodPolicyDto | undefined => {
    if (selection === 'new') return undefined;
    const id = selection ?? (all.some((policy) => policy.id === projectPolicyId) ? projectPolicyId : all[0]?.id);
    return all.find((policy) => policy.id === id);
  };

  const closeButton = (
    <Button variant="default" onClick={() => setOpened(false)}>
      {t('common.close')}
    </Button>
  );

  /** Чи на екрані є редактор (нової чи наявної політики) — тоді «Close» стоїть у його рядку кнопок. */
  const hasEditor =
    selection === 'new' || (opened && !policies.error && policies.data !== undefined && selectedOf(policies.data) !== undefined);

  // ✎ project-window: чинне зміщення вікна проєкту — стеля власного зміщення шаблону; старіший сервер його не віддає,
  // і тоді доріжка правило лише показує.
  const projectOffsetDays = calendar?.effectiveWindowOffsetDays;
  const editRule =
    canEditRules && projectOffsetDays !== undefined
      ? (template: ProjectTemplateDto): void => {
          setRuleRow(template);
          setRuleOpened(true);
        }
      : undefined;

  /**
   * Редактор наявної політики: календар проєкту — для його ВЛАСНОЇ політики й для набору зсувів, який у цьому проєкті
   * вживає правило шаблону; інша політика — на зразковому році.
   */
  const existingEditor = (policy: PeriodPolicyDto, all: readonly PeriodPolicyDto[]): JSX.Element => {
    const isProjectPolicy = policy.id === projectPolicyId;
    const usedByRule = (templates.data ?? []).some(
      (template) => template.ruleKind === 'Monthly' && template.periodPolicyId === policy.id,
    );
    const ofProject = (isProjectPolicy || usedByRule) && ownBasis !== null;
    const basis = ofProject ? ownBasis : sample;
    const fromTemplates = ofProject && templates.data !== undefined && templates.data.length > 0;
    const draft = draftFor(policy);
    const busy = update.isPending && update.variables.id === policy.id;

    let note: JSX.Element | null = null;
    if (isProjectPolicy && projectCode !== undefined) {
      note = (
        <Text size="xs" c="dimmed" data-policy-used-by="">
          {t('periods.policyPreview.usedBy', { project: projectCode })}
        </Text>
      );
    } else if (ofProject && projectCode !== undefined) {
      note = (
        <Text size="xs" c="dimmed" data-policy-used-by-rules="">
          {t('projects.rule.policyUsedByRules', { project: projectCode })}
        </Text>
      );
    } else if (projectCode !== undefined) {
      note = (
        <Text size="xs" c="dimmed" data-policy-sample-note="">
          {t('periods.policyCalendar.header.notThisProject', { project: projectCode })}
        </Text>
      );
    }

    return (
      <PolicyEditor
        key={policy.id}
        heading={
          ofProject
            ? t('periods.policyCalendar.header.project', { project: projectCode ?? '', policy: policy.code })
            : t('periods.policyCalendar.header.sample', { policy: policy.code, year: sample.projectEnd.slice(0, 4) })
        }
        note={note}
        draft={draft}
        saved={draftOffsets(draftOf(policy))}
        onChange={(patch) => setEditing((all) => ({ ...all, [policy.id]: { ...draftFor(policy), ...patch } }))}
        basis={basis}
        lanes={
          fromTemplates && calendar !== undefined
            ? templateLanes(templates.data, basis, {
                editedPolicyId: policy.id,
                projectPolicy: all.find((each) => each.id === projectPolicyId) ?? calendar.policy,
                policies: all,
                onEdit: editRule,
              })
            : genericLanes(basis)
        }
        projectCode={ofProject ? projectCode : undefined}
        impactsProject={isProjectPolicy}
        footer={
          <Group gap="xs" wrap="nowrap">
            <Button
              loading={busy && updateLoading}
              onClick={() => {
                // ⛔ B149 (KIT §6.9): вікно змонтоване завжди — закритий `Modal` ще ~200 мс у DOM; і по
                // одному запиту на політику (`loading` настає лише з наступним рендером).
                if (!opened || busy) return;
                update.mutate({ id: policy.id, body: draftOffsets(draft) });
              }}
            >
              {t('common.save')}
            </Button>
            {closeButton}
          </Group>
        }
      />
    );
  };

  return (
    <>
      <Button variant="default" onClick={() => setOpened(true)} aria-describedby={describedBy} aria-label={openerAriaLabel}>
        {openerLabel ?? t('periods.managePolicies')}
      </Button>

      <Modal
        opened={opened}
        onClose={() => setOpened(false)}
        title={t('periods.managePolicies')}
        size="xl"
        classNames={{ content: 'ecr-policy-modal-content', body: 'ecr-policy-modal-body' }}
      >
        {/* ✎ policy-calendar: «New policy» — поза `AsyncBoundary`, як і раніше форма створення: її стан (заблокована на
            невдалому переліку, `Q-254`) мусить бути досяжним і тоді, коли перелік не прочитався. */}
        <Group justify="flex-end" mb="xs">
          <Button
            variant="default"
            size="xs"
            aria-pressed={selection === 'new'}
            onClick={() => setSelection('new')}
            data-policy-new=""
          >
            {t('periods.policyCalendar.newPolicy')}
          </Button>
        </Group>

        {/*
         * ⛔ Невдалий запит політик раніше виглядав ТОЧНІСІНЬКО як «політик ще
         * не заведено»: `policies.data ?? []` ковтав помилку мовчки, і форма
         * створення нижче лишалася повністю робочою — адмін міг завести
         * ДРУГУ політику з тим самим кодом, бо перша «не завантажилася», а не
         * «не існує» (`Q-254`, той самий клас дефекту, що й `A7-04`).
         *
         * ⚠ `emptyTitle`/`emptyHint` навмисно НЕ задані: `AsyncBoundary` без цих
         * пропів сам показує вже наявний і навантажений
         * `t('state.emptyTitle')` — цього достатньо, щоб порожній стан НЕ
         * малював `role="alert"` і був відрізненний від помилки.
         */}
        <AsyncBoundary<PeriodPolicyDto[]>
          isPending={opened && policies.isPending}
          error={policies.error}
          data={opened ? policies.data : undefined}
          isEmpty={(all) => all.length === 0}
          skeleton="table"
          onRetry={() => void policies.refetch()}
        >
          {(all) => {
            const selected = selectedOf(all);
            return (
              <Stack gap="md">
                {/* Перелік політик — вибір для редагування; числа — збережені значення. */}
                <Table striped>
                  <Table.Thead>
                    <Table.Tr>
                      <Table.Th>{t('periods.policyCode')}</Table.Th>
                      <Table.Th>{t('periods.policyOpenOffset')}</Table.Th>
                      <Table.Th>{t('periods.policyGraceOffset')}</Table.Th>
                      <Table.Th>{t('periods.policyHardClose')}</Table.Th>
                      {/* ⚠ `X-29`: колонка дій — з назвою для читалки, а не порожня клітинка. */}
                      <Table.Th>
                        <VisuallyHidden>{t('common.actions')}</VisuallyHidden>
                      </Table.Th>
                    </Table.Tr>
                  </Table.Thead>
                  <Table.Tbody>
                    {all.map((policy) => (
                      <Table.Tr key={policy.id} data-policy-row={policy.id} data-selected={selected?.id === policy.id ? '' : undefined}>
                        <Table.Td>
                          {policy.code}
                          {policy.id === projectPolicyId && projectCode !== undefined && (
                            <Text size="xs" c="dimmed">
                              {t('periods.policyPreview.usedBy', { project: projectCode })}
                            </Text>
                          )}
                        </Table.Td>
                        <Table.Td>{policy.openOffsetDays}</Table.Td>
                        <Table.Td>{policy.graceOffsetDays}</Table.Td>
                        <Table.Td>{policy.hardCloseOffsetDays}</Table.Td>
                        <Table.Td>
                          <Button
                            size="xs"
                            variant={selected?.id === policy.id ? 'light' : 'subtle'}
                            aria-pressed={selected?.id === policy.id}
                            aria-label={t('periods.policyCalendar.editPolicy', { policy: policy.code })}
                            onClick={() => setSelection(policy.id)}
                          >
                            {t('periods.policyCalendar.edit')}
                          </Button>
                        </Table.Td>
                      </Table.Tr>
                    ))}
                  </Table.Tbody>
                </Table>
                {selected !== undefined && existingEditor(selected, all)}
              </Stack>
            );
          }}
        </AsyncBoundary>

        {/* ⛔ Нова політика — поза `AsyncBoundary`: у чернетки ще немає Id, і її кнопка «Create» — під захистом B149
            нижче навіть у закритому (ще змонтованому) вікні. */}
        {selection === 'new' && (
          <Stack gap="xs" mt="md">
            <PolicyEditor
              heading={t('periods.policyCalendar.header.new', { year: sample.projectEnd.slice(0, 4) })}
              codeField={
                <TextInput
                  size="xs"
                  label={t('periods.policyCode')}
                  value={draftCode}
                  onChange={(event) => setDraftCode(event.currentTarget.value)}
                />
              }
              draft={newDraft}
              saved={null}
              onChange={(patch) => setNewDraft((draft) => ({ ...draft, ...patch }))}
              basis={sample}
              lanes={genericLanes(sample)}
              projectCode={undefined}
              footer={
                // ⛔ Заблоковано і на невдалому запиті переліку теж: без нього адмін бачив би порожній перелік і міг
                // завести ДРУГУ політику з кодом, що вже зайнятий, — просто тому, що перша не завантажилася (`Q-254`).
                <Group gap="xs" wrap="nowrap">
                  <Button
                    disabled={draftCode.trim().length === 0 || Boolean(policies.error)}
                    loading={createLoading}
                    onClick={() => {
                      // ⛔ B149 (KIT §6.9): див. «Save» вище.
                      if (!opened || create.isPending) return;
                      create.mutate();
                    }}
                  >
                    {t('periods.policyCreate')}
                  </Button>
                  {closeButton}
                </Group>
              }
            />
          </Stack>
        )}

        {/* ⛔ `X-29`: «Close», а не «Cancel». Кожна політика зберігається своєю
            кнопкою одразу, тож «Cancel» обіцяв скасування того, що вже
            записано, — а робив лише закриття вікна. */}
        {/* UAT 12.12: «Close» — в одному рядку з «Save»/«Create» редактора; окремим рядком лише коли редактора на
            екрані немає (перелік порожній, вантажиться або не завантажився). */}
        {!hasEditor && (
          <Group justify="flex-end" mt="md">
            {closeButton}
          </Group>
        )}
      </Modal>

      {/* ✎ project-window: редактор правила шаблону — поверх «Manage policies», той самий, що на вкладці Templates. */}
      {ruleRow !== null && projectId !== undefined && projectOffsetDays !== undefined && calendar !== undefined && (
        <Suspense fallback={null}>
          <TemplateRuleEditor
            opened={ruleOpened && opened}
            onClose={() => setRuleOpened(false)}
            projectId={projectId}
            row={ruleRow}
            projectOffsetDays={projectOffsetDays}
            timeZoneId={calendar.timeZoneId}
            monthlyProject={calendar.periodKind === 'Monthly'}
          />
        </Suspense>
      )}
    </>
  );
}
