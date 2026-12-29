import { Suspense, useState, type JSX } from 'react';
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
import { useShownSince } from '@/shared/ui/failedRead';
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
import { lazyPart } from '@/shared/ui/lazyPart';

/* ✎ project-window: the template rule editor is behind `import()`: needed only after a click on a lane. */
const TemplateRuleEditor = lazyPart(async () => ({
  default: (await import('./TemplateRuleEditor')).TemplateRuleEditor,
}));

/**
 * A new policy starts with the default offsets — the same as before the calendar.
 *
 * ⚠ `yearGraceOffsetDays` — there is no field in the editor any more (✎ project-window, stage 2: the window is set by the project), but policy `POST` and
 * `PUT` still require it: a new policy sends the old default 45, an existing one — its own stored number unchanged.
 */
const NewPolicyDefaults: PolicyDraft = {
  openOffsetDays: 0,
  graceOffsetDays: 15,
  hardCloseOffsetDays: 45,
  yearGraceOffsetDays: 45,
};

/** Generalised lanes when the project has no templates (a sample year or the template list was not read). */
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

/** What the template lanes need to know about the editor they are drawn in. */
interface LaneContext {
  /** The policy being edited now: its lanes follow the draft, the rest — the stored offsets of their own policy. */
  readonly editedPolicyId: number;
  /** The project policy — the templates with the "as in the project" rule live by it. */
  readonly projectPolicy: PeriodPolicyDto;
  readonly policies: readonly PeriodPolicyDto[];
  /** Open the template rule editor; without it the lane only shows the rule. */
  readonly onEdit: ((template: ProjectTemplateDto) => void) | undefined;
}

/**
 * ✎ project-window (stage 2, §5.3): a lane per project template — by ITS rule in the project:
 *   - "as in the project" — the project state by the project policy;
 *   - "monthly" — its own offset set, by dates only, clipped by the template window;
 *   - "whole window" (annual data or all data) — one band: open until the end of the project year, late edits until the end of the window.
 * The lane label is the rule name; `onEdit` makes it the place to edit the rule.
 *
 * ⚠ Older server without `ruleKind`: the old template flag applies, and only in a MONTHLY project (`ruleKindOf`).
 */
function templateLanes(templates: readonly ProjectTemplateDto[], basis: CalendarBasis, context: LaneContext): LaneSpec[] {
  const monthly = basis.kind === 'Monthly';

  return templates.map((template) => {
    const kind = ruleKindOf(template, monthly);
    const rulePolicy = kind === 'Monthly' ? context.policies.find((policy) => policy.id === template.periodPolicyId) : undefined;
    // Whose offsets the lane draws: the monthly rule's own set or the project policy's.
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
      // The auto-return override applies only to a monthly rule; "as in the system" — draw the default (enabled).
      hold: kind === 'Monthly' ? (template.yearEndAutoReopen ?? true) : true,
      note: kind === 'Inherit' ? undefined : ruleKindHint(kind),
      onEdit: onEdit === undefined ? undefined : () => onEdit(template),
      editLabel: t('projects.rule.editOf', { template: template.templateCode }),
    };
  });
}

/**
 * Period policy CRUD (T6/#37).
 *
 * ⛔ Before this, a policy could be created or changed only by seeding or by a DBA
 * by hand: `GET …/period-policies` already existed (`A7-56`, the project creation form
 * has something to choose from), but there was no write at all. As a result the project's annual grace
 * period (`Project.YearGraceOffsetDays`) stood as the literal `45` always,
 * regardless of the chosen policy: it could not be changed other than by editing
 * `09-seed.sql` and redeploying the database.
 *
 * ✎ UAT 08.11 (e1): changing the offsets of an existing policy immediately advances the month states of the projects that reference it
 * (server, PeriodStateCatchUp), therefore the toast is "Policy saved. Month states updated." (`periods.policyUpdated`), not
 * «on their next calendar rebuild».
 *
 * ✎ policy-calendar (12.12, layout approved by the owner): instead of a table with four numbers per row — a policy list
 * (selection; the project's policy is chosen at once and marked "Used by …") and an editor of the chosen one: offset fields above the calendar with
 * a lane per project template, bands live by the draft, and a warning about consequences BEFORE saving. A policy
 * not of this project and a new policy — on a sample year. Requests and bodies are the same as before the calendar.
 *
 * ✎ project-window (stage 2, §5.3): there is no "Year grace" field or column (the window is set by the project; the policy number goes into `PUT`
 * unchanged); a template lane shows its rule in the project and opens the rule editor (`canEditRules`).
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
  /** ✎ UAT project-settings: full name of the opener button; without it — "Manage policies". */
  readonly openerLabel?: string;
  /** Id of the action description next to the button (`aria-describedby`). */
  readonly describedBy?: string;
  /** ✎ project-general-ui: full accessible name of the button when the visible label is short ("Manage…"). */
  readonly openerAriaLabel?: string;
  /**
   * ✎ f5: the project calendar, from whose Settings tab the dialog is opened. Policies are shared between projects; the lane calendar is
   * for THIS project. Without it — a sample year.
   */
  readonly calendar?: PeriodCalendarDto | undefined;
  /** Code of the same project — in the heading and the warning. */
  readonly projectCode?: string | undefined;
  /** ✎ policy-calendar: saving recalculates states only for an active project (`PeriodStateCatchUp`). */
  readonly projectActive?: boolean;
  /** ✎ project-window: `Project.Manage` + the Manage grant and a non-archived project — a template lane edits its rule. */
  readonly canEditRules?: boolean;
} = {}): JSX.Element {
  const queryClient = useQueryClient();
  const [opened, setOpened] = useState(false);

  // Draft of a new policy — code and four offsets.
  const [draftCode, setDraftCode] = useState('');
  const [newDraft, setNewDraft] = useState<PolicyDraft>(NewPolicyDefaults);

  // Selected policy: id, "new" or `null` — then this project's policy (otherwise the first in the list).
  const [selection, setSelection] = useState<number | 'new' | null>(null);

  // ✎ project-window: the template whose rule is edited from a lane; the editor is mounted on first opening.
  const [ruleRow, setRuleRow] = useState<ProjectTemplateDto | null>(null);
  const [ruleOpened, setRuleOpened] = useState(false);

  const policies = useQuery({
    queryKey: ['period-policies'],
    queryFn: () => apiFetch<PeriodPolicyDto[]>('/api/v1/projects/period-policies'),
    enabled: opened,
  });

  const projectPolicyId = calendar?.policy.id ?? null;
  const projectId = calendar?.projectId;

  // ✎ policy-calendar: a lane per project template. On failure or empty — a generalised lane, the dialog keeps working.
  const templates = useQuery({
    queryKey: projectTemplatesKey(projectId ?? 0),
    queryFn: () => fetchProjectTemplates(projectId ?? 0),
    enabled: opened && projectId !== undefined && projectCode !== undefined,
  });

  const refresh = async (): Promise<void> => {
    await queryClient.invalidateQueries({ queryKey: ['period-policies'] });
    // ✎ UAT 08.11 (e1): the server immediately advances month states by the new boundaries — calendars are re-read so that
    // Periods shows Locked/Reopen without waiting.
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
      // ✎ policy-calendar: a just-created policy goes straight into the editor (it is already in the list).
      const createdId = (created as Partial<PeriodPolicyDto> | null)?.id;
      if (typeof createdId === 'number') setSelection(createdId);
      showDone(t('periods.policyCreated'));
    },

    // ⚠ A taken code (`ECR-PRD-4091`) or a grace period longer than the hard
    // close (`ECR-PRD-4225`) arrive as an explanation, not as "could not
    // save": both errors are fixable right here.
    onError: showApiError,
  });

  const [editing, setEditing] = useState<Record<number, PolicyDraft>>({});

  // ⛔ UAT 08.11 (f/g): the body is ALWAYS the current policy values (`draftFor`), not `editing[id]`. On an
  // unedited policy `editing[id]` was `undefined`, `JSON.stringify(undefined)` too, and "Save"
  // sent a PUT without a body (415). Re-saving unchanged offsets is legitimate: the server advances states again.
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
  // ✎ FR-14.26: the indicator on the button is delayed (`usePendingLoading`), not from the first frame; a double press
  // is held back by `isPending` in the handler itself (B149), not by the button's look.
  const updateLoading = usePendingLoading(update.isPending);
  const createLoading = usePendingLoading(create.isPending);

  const draftFor = (policy: PeriodPolicyDto): PolicyDraft => editing[policy.id] ?? draftOf(policy);

  // Today — in the project site's time zone (the server computes month states exactly so); without a project — the person's day.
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

  /** Whether an editor (of a new or existing policy) is on screen — then "Close" sits in its button row. */
  const shownSince = useShownSince(policies.error);
  const listShown = policies.error === null || shownSince !== null;
  const hasEditor =
    selection === 'new' || (opened && listShown && policies.data !== undefined && selectedOf(policies.data) !== undefined);

  // ✎ project-window: the effective project window offset — the ceiling of the template's own offset; an older server does not return it,
  // and then the lane only shows the rule.
  const projectOffsetDays = calendar?.effectiveWindowOffsetDays;
  const editRule =
    canEditRules && projectOffsetDays !== undefined
      ? (template: ProjectTemplateDto): void => {
          setRuleRow(template);
          setRuleOpened(true);
        }
      : undefined;

  /**
   * Editor of an existing policy: the project calendar — for its OWN policy and for the offset set that the template rule
   * uses in this project; another policy — on a sample year.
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
              // F322: the server keeps no version of a policy, so old offsets could be written over newer ones unseen.
              disabled={policies.isError}
              loading={busy && updateLoading}
              onClick={() => {
                // ⛔ B149 (KIT §6.9): the window is always mounted — a closed `Modal` stays ~200 ms in the DOM; and per
                // one request per policy (`loading` arrives only with the next render).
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
      <Button variant="default" onClick={() => setOpened(true)} aria-describedby={describedBy} aria-label={openerAriaLabel} data-policy-open="">
        {openerLabel ?? t('periods.managePolicies')}
      </Button>

      <Modal
        opened={opened}
        onClose={() => setOpened(false)}
        title={t('periods.managePolicies')}
        size="xl"
        classNames={{ content: 'ecr-policy-modal-content', body: 'ecr-policy-modal-body' }}
      >
        {/* ✎ policy-calendar: "New policy" — outside `AsyncBoundary`, as before with the create form: its state (blocked on
            a failed list, `Q-254`) must be reachable even when the list was not read. */}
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
         * ⛔ A failed policies request used to look EXACTLY like "no policies
         * defined yet": `policies.data ?? []` swallowed the error silently, and the create
         * form below stayed fully working — an admin could create a
         * SECOND policy with the same code, because the first "did not load" rather than
         * "did not exist" (`Q-254`, the same defect class as `A7-04`).
         *
         * ⚠ `emptyTitle`/`emptyHint` are deliberately NOT set: `AsyncBoundary` without these
         * props itself shows the already existing and loaded
         * `t('state.emptyTitle')` — that is enough for the empty state NOT to
         * draw `role="alert"` and to be distinguished from an error.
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
                {/* Policy list — selection for editing; numbers are the stored values.
                    ⛔ It scrolls by itself: the editor under it pins its buttons only while its own top is in the window, so a long
                    list took Save and Close below the screen (fx-policy-dialog-save-below-768). */}
                <div className="ecr-policy-list" data-policy-list="">
                  <Table striped stickyHeader>
                    <Table.Thead>
                      <Table.Tr>
                        <Table.Th>{t('periods.policyCode')}</Table.Th>
                        <Table.Th>{t('periods.policyOpenOffset')}</Table.Th>
                        <Table.Th>{t('periods.policyGraceOffset')}</Table.Th>
                        <Table.Th>{t('periods.policyHardClose')}</Table.Th>
                        {/* ⚠ `X-29`: the action column — with a name for the screen reader, not an empty cell. */}
                        <Table.Th>
                          <VisuallyHidden>{t('common.actions')}</VisuallyHidden>
                        </Table.Th>
                      </Table.Tr>
                    </Table.Thead>
                    <Table.Tbody>
                      {all.map((policy) => (
                        <Table.Tr
                          key={policy.id}
                          ref={selected?.id === policy.id ? showChosen : undefined}
                          data-policy-row={policy.id}
                          data-selected={selected?.id === policy.id ? '' : undefined}
                        >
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
                </div>
                {selected !== undefined && existingEditor(selected, all)}
              </Stack>
            );
          }}
        </AsyncBoundary>

        {/* ⛔ A new policy — outside `AsyncBoundary`: the draft has no Id yet, and its "Create" button is under the B149 guard
            below even in a closed (still mounted) window. */}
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
                // ⛔ Blocked on a failed list request too: without it the admin would see an empty list and could
                // create a SECOND policy with an already taken code — simply because the first did not load (`Q-254`).
                <Group gap="xs" wrap="nowrap">
                  <Button
                    disabled={draftCode.trim().length === 0 || Boolean(policies.error)}
                    loading={createLoading}
                    onClick={() => {
                      // ⛔ B149 (KIT §6.9): see "Save" above.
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

        {/* ⛔ `X-29`: "Close", not "Cancel". Each policy is saved by its own
            button immediately, so "Cancel" promised to undo what is already
            written — but only closed the window. */}
        {/* UAT 12.12: "Close" — in the same row as the editor's "Save"/"Create"; as a separate row only when no editor is
            on screen (the list is empty, loading or failed to load). */}
        {!hasEditor && (
          <Group justify="flex-end" mt="md">
            {closeButton}
          </Group>
        )}
      </Modal>

      {/* ✎ project-window: the template rule editor — on top of "Manage policies", the same one as on the Templates tab. */}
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

/** The chosen policy (the project's own at first) is in sight in the list, however long the list is. */
function showChosen(row: HTMLTableRowElement | null): void {
  row?.scrollIntoView?.({ block: 'nearest' });
}
