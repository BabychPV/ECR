import { useEffect, useMemo, useState, type JSX, type ReactNode } from 'react';
import {
  Alert,
  Autocomplete,
  Button,
  Group,
  Paper,
  ScrollArea,
  Select,
  Skeleton,
  Stack,
  Switch,
  Table,
  TagsInput,
  Text,
  Textarea,
  TextInput,
  Title,
} from '@mantine/core';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { apiFetch, EcrApiError } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import type { MethodologyDto, SourceEntityStatus } from '@/api/types';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { listDataSources } from '@/features/integration/dataSourceApi';
import { projectsQuery } from '@/features/projects/allProjects';
import { localized } from '@/shared/i18n/localized';
import { t } from '@/shared/i18n';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { keptRead } from '@/shared/ui/keptRead';
import { showApiError, showDone } from '@/shared/ui/notify';
import { problemText } from '@/shared/ui/problemText';
import {
  createCalcSubjectStream,
  getCalcSubjectPipeline,
  getCalcSubjectStream,
  listCalcSubjects,
  previewSourceView,
  streamKeys,
  updateCalcSubjectStream,
  type CalcSubjectPermitRule,
  type CalcSubjectProjectLink,
  type CalcSubjectRule,
  type CalcSubjectStream,
} from './api';
import { RuleListEditor } from './RuleListEditor';
import { SourceProjectYears } from './SourceProjectYears';
import { UnpackRuleEditor } from './UnpackRuleEditor';
import { ViewColumnsEditor } from './ViewColumnsEditor';
import { GRAINS, describeCron, emptyStream, isEmptyChain, isNotStream } from './streamModel';

const PreviewRows = 20;

function grainText(grain: string): string {
  switch (grain) {
    case 'Day':
      return t('extcalc.grain.Day');
    case 'Month':
      return t('extcalc.grain.Month');
    default:
      return t('extcalc.grain.Event');
  }
}

function Section({
  index,
  title,
  hint,
  children,
}: {
  readonly index: number;
  readonly title: string;
  readonly hint?: string;
  readonly children: ReactNode;
}): JSX.Element {
  return (
    <Paper component="section" withBorder p="md" aria-label={title} data-editor-section={index}>
      <Stack gap="sm">
        <div>
          <Title order={3} size="h5">
            {index}. {title}
          </Title>
          {hint !== undefined && (
            <Text size="sm" c="dimmed">
              {hint}
            </Text>
          )}
        </div>
        {children}
      </Stack>
    </Paper>
  );
}

/** Name of the field the server error points to (`field` in the problem extension), lowercased. */
function fieldOf(error: unknown): string | null {
  if (!(error instanceof EcrApiError)) return null;
  const field = error.problem.extensions2?.['field'];
  return typeof field === 'string' ? field.toLowerCase() : null;
}

interface StreamFormProps {
  readonly initial: CalcSubjectStream;
  readonly onSaved: (stream: CalcSubjectStream) => void;
  readonly onCancel?: (() => void) | undefined;
  /** Unsaved draft from a previous open (tab or drawer was closed); without it — `initial`. */
  readonly draft?: CalcSubjectStream | undefined;
  /** Reports a draft change: `null` — nothing unsaved. The user is the page (the «Discard changes?» prompt). */
  readonly onDraftChange?: ((draft: CalcSubjectStream | null) => void) | undefined;
  /** ✎ SRC-4: saving needs `Integration.Manage` and `Calculation.ManageSourceBinding`; without them the button is disabled with a reason. */
  readonly canSave?: boolean | undefined;
  /** F322: the stream could not be read again. The server keeps no version of it, so a save could write over a newer edit unseen. */
  readonly isOld?: boolean | undefined;
  /** Block after the projects section that saves itself (entries «year → source project»); a new stream does not have it. */
  readonly afterProjects?: ReactNode | undefined;
}

function StreamForm({ initial, draft: restored, onDraftChange, onSaved, onCancel, canSave = true, isOld = false, afterProjects }: StreamFormProps): JSX.Element {
  const queryClient = useQueryClient();
  const [draft, setDraft] = useState<CalcSubjectStream>(restored ?? initial);
  const [saveError, setSaveError] = useState<unknown>(null);
  const patch = (changes: Partial<CalcSubjectStream>): void => setDraft((d) => ({ ...d, ...changes }));
  const dirty = useMemo(() => JSON.stringify(draft) !== JSON.stringify(initial), [draft, initial]);
  useEffect(() => {
    onDraftChange?.(dirty ? draft : null);
  }, [dirty, draft, onDraftChange]);

  const dataSources = useQuery({
    queryKey: streamKeys.dataSources(),
    queryFn: listDataSources,
  });
  const sources = useQuery({
    queryKey: streamKeys.sources(),
    queryFn: () => apiFetch<SourceEntityStatus[]>('/api/v1/sources'),
  });
  const methodologies = useQuery({
    queryKey: streamKeys.methodologies(),
    queryFn: () => apiFetch<MethodologyDto[]>('/api/v1/methodologies'),
  });
  const projects = useQuery(projectsQuery);
  const subjects = useQuery({ queryKey: queryKeys.calcSubjects.list(), queryFn: listCalcSubjects });

  const views = (sources.data ?? []).filter((s) => s.dataSourceId === draft.dataSourceId && s.kind === 'TemplateView');
  const view = views.find((s) => s.id === draft.sourceEntityId);
  const viewName = view === undefined ? '' : (view.entityPath ?? view.code);
  const methodologyOptions = (methodologies.data ?? []).map((m) => ({
    value: String(m.id),
    label: `${m.code} — ${localized(m.nameL10n)}`,
  }));
  // A shadow has no shadow, and a stream is not its own: neither is offered. The chosen one stays readable when the list has it no more.
  const shadowOf = draft.shadowOfId ?? null;
  const shadowOptions = (subjects.data?.items ?? [])
    .filter((s) => s.id !== draft.id && (s.shadowOfCode ?? null) === null)
    .map((s) => ({ value: String(s.id), label: `${s.code} — ${s.name}` }));
  if (shadowOf !== null && !shadowOptions.some((o) => o.value === String(shadowOf))) {
    shadowOptions.push({ value: String(shadowOf), label: draft.shadowOfCode ?? `#${String(shadowOf)}` });
  }
  const projectOptions = (projects.data?.items ?? []).map((p) => ({
    value: String(p.id),
    label: p.code,
  }));

  const preview = useQuery({
    queryKey: streamKeys.preview(draft.dataSourceId, viewName),
    queryFn: () => previewSourceView(draft.dataSourceId, viewName, draft.rangeColumn),
    enabled: false,
    retry: false,
  });
  const columns = preview.data?.columns ?? [];

  const save = useMutation({
    mutationFn: () => (draft.id === null ? createCalcSubjectStream(draft) : updateCalcSubjectStream(draft.id, draft)),
    onSuccess: async (saved) => {
      setSaveError(null);
      onDraftChange?.(null);
      if (saved.id !== null) queryClient.setQueryData(streamKeys.stream(saved.id), saved);
      await queryClient.invalidateQueries({
        queryKey: queryKeys.calcSubjects.all(),
      });
      showDone(t('extcalc.saved', { name: saved.name }));
      onSaved(saved);
    },
    onError: (error) => {
      setSaveError(error);
      if (fieldOf(error) === null) showApiError(error);
    },
  });

  /** Validation error next to a field: the server names the field, and the text comes from the catalog in the user's language. */
  const errorOf = (...names: string[]): string | undefined => {
    const field = fieldOf(saveError);
    if (field === null || !names.some((n) => field === n.toLowerCase() || field.startsWith(`${n.toLowerCase()}.`))) return undefined;
    const shown = problemText(saveError);
    return shown.detail ?? shown.title;
  };

  const saveLoading = usePendingLoading(save.isPending);
  const cron = describeCron(draft.scheduleCron);
  const valid = draft.code.trim() !== '' && draft.name.trim() !== '' && draft.dataSourceId > 0 && draft.sourceEntityId > 0;
  // ✎ calc-pi-2b: the stream methodology is optional (a reference stream, or a methodology only from row rules) — the server checks the rest.
  const reason = !canSave
    ? t('extcalc.noStreamWriteRight')
    : !valid
      ? t('extcalc.save.incomplete') : !dirty ? t('extcalc.save.noChanges') : null;

  return (
    <Stack gap="md" data-testid="extcalc-editor">
      <Section index={1} title={t('extcalc.ed.basics')}>
        <Group align="flex-start" grow>
          <TextInput
            label={t('extcalc.ed.code')}
            // D04: the server never changes the code of a stream that exists.
            readOnly={initial.id !== null}
            description={initial.id !== null ? t('extcalc.ed.codeFixed') : undefined}
            value={draft.code}
            error={errorOf('code')}
            onChange={(e) => patch({ code: e.currentTarget.value })}
          />
          <TextInput
            label={t('extcalc.ed.name')}
            value={draft.name}
            error={errorOf('name')}
            onChange={(e) => patch({ name: e.currentTarget.value })}
          />
        </Group>
        <Group align="flex-start" grow>
          <Select
            label={t('extcalc.ed.methodology')}
            searchable
            clearable
            data={methodologyOptions}
            value={draft.methodologyId !== null && draft.methodologyId > 0 ? String(draft.methodologyId) : null}
            error={errorOf('methodologyId')}
            onChange={(v) => patch({ methodologyId: v === null ? null : Number(v) })}
          />
          <Select
            label={t('extcalc.ed.grain')}
            allowDeselect={false}
            data={GRAINS.map((g) => ({ value: g, label: grainText(g) }))}
            value={draft.grain}
            error={errorOf('grain')}
            onChange={(v) => patch({ grain: v ?? 'Event' })}
          />
        </Group>
        <Select
          label={t('extcalc.ed.shadowOf')}
          description={t('extcalc.ed.shadowOfHint')}
          placeholder={t('extcalc.ed.shadowOfNone')}
          searchable
          clearable
          data-testid="extcalc-shadow-of"
          data={shadowOptions}
          value={shadowOf === null ? null : String(shadowOf)}
          error={errorOf('shadowOfId')}
          onChange={(v) => patch({ shadowOfId: v === null ? null : Number(v) })}
        />
        <Switch label={t('extcalc.ed.active')} checked={draft.isActive} onChange={(e) => patch({ isActive: e.currentTarget.checked })} />
      </Section>

      <Section index={2} title={t('extcalc.ed.source')} hint={t('extcalc.ed.sourceHint')}>
        <Group align="flex-start" grow>
          <Select
            label={t('extcalc.ed.dataSource')}
            searchable
            data={(dataSources.data ?? []).map((d) => ({
              value: String(d.id),
              label: d.code,
            }))}
            value={draft.dataSourceId > 0 ? String(draft.dataSourceId) : null}
            error={errorOf('dataSourceId')}
            onChange={(v) =>
              patch({
                dataSourceId: v === null ? 0 : Number(v),
                sourceEntityId: 0,
              })
            }
          />
          <Select
            label={t('extcalc.ed.view')}
            searchable
            data={views.map((s) => ({
              value: String(s.id),
              label: s.displayName ?? s.entityPath ?? s.code,
            }))}
            value={draft.sourceEntityId > 0 ? String(draft.sourceEntityId) : null}
            nothingFoundMessage={t('extcalc.ed.noViews')}
            disabled={draft.dataSourceId === 0}
            error={errorOf('sourceEntityId')}
            onChange={(v) => patch({ sourceEntityId: v === null ? 0 : Number(v) })}
          />
        </Group>
        <Textarea
          label={t('extcalc.ed.query')}
          description={t('extcalc.ed.queryHint')}
          autosize
          minRows={3}
          maxRows={12}
          spellCheck={false}
          styles={{ input: { fontFamily: 'var(--mantine-font-family-monospace)' } }}
          data-testid="extcalc-query"
          value={draft.query ?? ''}
          error={errorOf('query')}
          onChange={(e) => {
            const value = e.currentTarget.value;
            patch({ query: value.trim() === '' ? null : value });
          }}
        />
        {draft.queryOverridden === true && (
          <Alert color="statusWarning" data-testid="extcalc-query-overridden">
            {t('extcalc.ed.queryOverridden', { code: draft.code })}
          </Alert>
        )}
        <Group>
          <Button
            size="xs"
            variant="default"
            disabled={viewName === ''}
            loading={preview.isFetching}
            data-testid="extcalc-preview"
            onClick={() => void preview.refetch()}
          >
            {t('extcalc.ed.preview')}
          </Button>
        </Group>
        {preview.error !== null && <ErrorAlert error={preview.error} />}
        {preview.data !== undefined && (
          <ScrollArea type="auto" data-testid="extcalc-preview-table">
            <Table withTableBorder striped captionSide="top">
              <Table.Caption>
                {t('extcalc.ed.previewCaption', {
                  count: Math.min(PreviewRows, preview.data.rows.length),
                })}
              </Table.Caption>
              <Table.Thead>
                <Table.Tr>
                  {preview.data.columns.map((c) => (
                    <Table.Th key={c}>{c}</Table.Th>
                  ))}
                </Table.Tr>
              </Table.Thead>
              <Table.Tbody>
                {preview.data.rows.slice(0, PreviewRows).map((row, i) => (
                  <Table.Tr key={i}>
                    {row.map((cell, j) => (
                      <Table.Td key={j}>{cell === null || cell === undefined ? '' : String(cell)}</Table.Td>
                    ))}
                  </Table.Tr>
                ))}
              </Table.Tbody>
            </Table>
          </ScrollArea>
        )}
      </Section>

      <Section index={3} title={t('extcalc.ed.keys')} hint={t('extcalc.ed.keysHint')}>
        <Group align="flex-start" grow>
          <Autocomplete
            label={t('extcalc.ed.eventId')}
            data={columns}
            value={draft.eventIdColumn}
            error={errorOf('eventIdColumn')}
            onChange={(v) => patch({ eventIdColumn: v })}
          />
          <TagsInput
            label={t('extcalc.ed.keyColumns')}
            data={columns}
            value={draft.keyColumns}
            error={errorOf('keyColumns')}
            onChange={(v) => patch({ keyColumns: v })}
          />
        </Group>
        <Group align="flex-start" grow>
          <Autocomplete
            label={t('extcalc.ed.dateColumn')}
            data={columns}
            value={draft.dateColumn ?? ''}
            error={errorOf('dateColumn')}
            onChange={(v) => patch({ dateColumn: v === '' ? null : v })}
          />
          <Autocomplete
            label={t('extcalc.ed.modifiedColumn')}
            description={t('extcalc.ed.modifiedHint')}
            data={columns}
            value={draft.modifiedColumn ?? ''}
            error={errorOf('modifiedColumn')}
            onChange={(v) => patch({ modifiedColumn: v === '' ? null : v })}
          />
          <Autocomplete
            label={t('extcalc.ed.rangeColumn')}
            data={columns}
            value={draft.rangeColumn ?? ''}
            error={errorOf('rangeColumn')}
            onChange={(v) => patch({ rangeColumn: v === '' ? null : v })}
          />
        </Group>
      </Section>

      <Section index={4} title={t('extcalc.ed.reconcile')} hint={t('extcalc.ed.reconcileHint')}>
        {projects.isError && <ErrorAlert error={projects.error} onRetry={() => void projects.refetch()} />}
        {errorOf('projects') !== undefined && <Alert color="statusError">{errorOf('projects')}</Alert>}
        <RuleListEditor<CalcSubjectProjectLink & Record<string, unknown>>
          testId="extcalc-projects"
          rows={draft.projects as (CalcSubjectProjectLink & Record<string, unknown>)[]}
          onChange={(projectsRows) => patch({ projects: projectsRows })}
          columnHints={columns}
          fields={[
            {
              kind: 'select',
              key: 'projectId',
              label: t('extcalc.ed.project'),
              numeric: true,
              options: projectOptions,
            },
            {
              kind: 'number',
              key: 'offsetBeforeDays',
              label: t('extcalc.ed.offsetBefore'),
            },
            {
              kind: 'number',
              key: 'offsetAfterDays',
              label: t('extcalc.ed.offsetAfter'),
            },
          ]}
          newRow={() => ({
            projectId: 0,
            offsetBeforeDays: 0,
            offsetAfterDays: 0,
            filter: [],
          })}
          renderExtra={(row, update) => (
            <Stack gap="xs" mt="sm" data-testid="extcalc-project-filter">
              <Text size="sm" fw={600}>
                {t('extcalc.ed.filter')}
              </Text>
              <Text size="xs" c="dimmed">
                {t('extcalc.ed.filterHint')}
              </Text>
              <RuleListEditor<CalcSubjectRule & Record<string, unknown>>
                testId="extcalc-project-filter-rows"
                rows={row.filter as (CalcSubjectRule & Record<string, unknown>)[]}
                onChange={(filter) => update({ ...row, filter })}
                columnHints={columns}
                fields={[
                  {
                    kind: 'column',
                    key: 'column',
                    label: t('extcalc.rule.column'),
                  },
                  { kind: 'op', key: 'op', label: t('extcalc.rule.op') },
                  {
                    kind: 'text',
                    key: 'value',
                    label: t('extcalc.rule.value'),
                  },
                ]}
                newRow={() => ({ column: '', op: 'Equals', value: null })}
                addLabel={t('extcalc.ed.addFilter')}
                emptyLabel={t('extcalc.ed.noFilter')}
              />
            </Stack>
          )}
          addLabel={t('extcalc.ed.addProject')}
          emptyLabel={t('extcalc.ed.noProjects')}
        />
      </Section>

      {afterProjects}

      <Section index={5} title={t('extcalc.ed.unpack')} hint={t('extcalc.ed.unpackHint')}>
        <UnpackRuleEditor stream={draft} onChange={patch} errorOf={errorOf} columnHints={columns} />
      </Section>

      <Section index={6} title={t('extcalc.ed.methodRules')} hint={t('extcalc.ed.methodRulesHint')}>
        {errorOf('rowMethodologies', 'methodologyId') !== undefined && (
          <Alert color="statusError">{errorOf('rowMethodologies', 'methodologyId')}</Alert>
        )}
        <RuleListEditor<CalcSubjectRule & Record<string, unknown>>
          testId="extcalc-method-rules"
          rows={draft.rowMethodologies as (CalcSubjectRule & Record<string, unknown>)[]}
          onChange={(rows) => patch({ rowMethodologies: rows })}
          columnHints={columns}
          fields={[
            { kind: 'column', key: 'column', label: t('extcalc.rule.column') },
            { kind: 'op', key: 'op', label: t('extcalc.rule.op') },
            { kind: 'text', key: 'value', label: t('extcalc.rule.value') },
            {
              kind: 'select',
              key: 'methodologyId',
              label: t('extcalc.ed.methodology'),
              numeric: true,
              options: methodologyOptions,
            },
          ]}
          newRow={() => ({
            column: '',
            op: 'Equals',
            value: null,
            methodologyId: null,
          })}
          addLabel={t('extcalc.ed.addMethodRule')}
          emptyLabel={t('extcalc.ed.noMethodRules')}
        />
      </Section>

      <Section index={7} title={t('extcalc.ed.permit')} hint={t('extcalc.ed.permitHint')}>
        <Group align="flex-start" grow>
          <Autocomplete
            label={t('extcalc.ed.permitForm')}
            data={columns}
            value={draft.permitFormColumn ?? ''}
            error={errorOf('permitFormColumn')}
            onChange={(v) => patch({ permitFormColumn: v === '' ? null : v })}
          />
          <TextInput
            label={t('extcalc.ed.permitType')}
            value={draft.permitTypeCode ?? ''}
            error={errorOf('permitTypeCode')}
            onChange={(e) =>
              patch({
                permitTypeCode: e.currentTarget.value === '' ? null : e.currentTarget.value,
              })
            }
          />
        </Group>
        {errorOf('permitRules') !== undefined && <Alert color="statusError">{errorOf('permitRules')}</Alert>}
        <RuleListEditor<CalcSubjectPermitRule & Record<string, unknown>>
          testId="extcalc-permit-rules"
          rows={draft.permitRules as (CalcSubjectPermitRule & Record<string, unknown>)[]}
          onChange={(rows) => patch({ permitRules: rows })}
          columnHints={columns}
          fields={[
            { kind: 'op', key: 'op', label: t('extcalc.rule.op') },
            { kind: 'text', key: 'value', label: t('extcalc.rule.value') },
            {
              kind: 'text',
              key: 'permitFlagField',
              label: t('extcalc.rule.flag'),
            },
          ]}
          newRow={() => ({ op: 'Equals', value: null, permitFlagField: '' })}
          addLabel={t('extcalc.ed.addPermitRule')}
          emptyLabel={t('extcalc.ed.noPermitRules')}
        />
      </Section>

      <Section index={8} title={t('extcalc.ed.columns')} hint={t('extcalc.ed.columnsHint')}>
        <ViewColumnsEditor stream={draft} previewColumns={columns} onChange={(viewColumns) => patch({ viewColumns })} />
      </Section>

      <Section index={9} title={t('extcalc.ed.schedule')}>
        <TextInput
          label={t('extcalc.ed.cron')}
          description={t('extcalc.ed.cronHint')}
          value={draft.scheduleCron ?? ''}
          error={errorOf('scheduleCron')}
          onChange={(e) =>
            patch({
              scheduleCron: e.currentTarget.value === '' ? null : e.currentTarget.value,
            })
          }
        />
        <Text size="sm" data-testid="extcalc-cron-text">
          {cron ?? t('extcalc.cron.manual')}
        </Text>
      </Section>

      {saveError !== null && fieldOf(saveError) === null && <ErrorAlert error={saveError} />}
      {saveError !== null && fieldOf(saveError) !== null && (
        <Alert color="statusError" role="alert" data-testid="extcalc-save-error">
          {t('extcalc.save.fieldError')}
        </Alert>
      )}
      <Group justify="flex-end" gap="sm">
        {onCancel !== undefined && (
          <Button variant="default" onClick={onCancel}>
            {t('common.cancel')}
          </Button>
        )}
        <Button
          disabled={reason !== null || isOld}
          loading={saveLoading}
          data-testid="extcalc-save"
          title={reason ?? undefined}
          onClick={() => !save.isPending && save.mutate()}
        >
          {t('common.save')}
        </Button>
      </Group>
      {reason !== null && (
        <Text size="xs" c="dimmed" ta="right">
          {reason}
        </Text>
      )}
    </Stack>
  );
}

/** Stream editor: `streamId === null` — new (empty configuration), otherwise the configuration is read from the server. */
export function StreamEditor({
  streamId,
  onSaved,
  onCancel,
  draft,
  onDraftChange,
  canSave = true,
  subjectName,
}: {
  readonly streamId: number | null;
  readonly onSaved: (stream: CalcSubjectStream) => void;
  readonly onCancel?: (() => void) | undefined;
  readonly draft?: CalcSubjectStream | undefined;
  readonly onDraftChange?: ((draft: CalcSubjectStream | null) => void) | undefined;
  readonly canSave?: boolean | undefined;
  /** Calculation name for the dialogs of the «year → source project» block; without it — the name from the stream configuration. */
  readonly subjectName?: string | undefined;
}): JSX.Element {
  const chain = useQuery({
    queryKey: streamKeys.pipeline(streamId ?? 0),
    queryFn: () => getCalcSubjectPipeline(streamId ?? 0),
    enabled: streamId !== null,
  });
  const stream = useQuery({
    queryKey: streamKeys.stream(streamId ?? 0),
    queryFn: () => getCalcSubjectStream(streamId ?? 0),
    // ✎ fx-live-b64-meds AC-2: a non-stream (empty chain) does not query /stream — 404 in the console; the chain is shared with the «Chain» tab (cache).
    enabled: streamId !== null && (chain.isSuccess ? !isEmptyChain(chain.data) : chain.isError),
    // ⚠ A background refetch in the middle of editing must not replace the input: the form is taken from the server once and after saving.
    refetchOnWindowFocus: false,
    refetchOnReconnect: false,
  });
  const [version, setVersion] = useState(0);
  const saved = (value: CalcSubjectStream): void => {
    setVersion((v) => v + 1);
    onSaved(value);
  };
  if (streamId === null)
    return (
      <StreamForm
        key={`new-${String(version)}`}
        initial={emptyStream()}
        draft={draft}
        onDraftChange={onDraftChange}
        onSaved={saved}
        onCancel={onCancel}
        canSave={canSave}
      />
    );
  // ✎ project-window: a calculation without a stream also takes documents from the year's project — the years block is shown for it too.
  const notStream = (
    <Stack gap="md">
      <Alert color="gray" title={t('extcalc.notStream.title')} data-testid="extcalc-not-stream">
        {t('extcalc.notStream.text')}
      </Alert>
      <SourceProjectYears subjectId={streamId} subjectName={subjectName ?? ''} />
    </Stack>
  );
  if (chain.isSuccess && isEmptyChain(chain.data)) return notStream;
  if (isNotStream(stream.error)) return notStream;
  const { lost, notice } = keptRead(stream);
  if (lost !== null) return lost;
  if (stream.data === undefined) return <Skeleton h={480} data-testid="extcalc-editor-loading" />;
  return (
    <>
    {notice}
    <StreamForm
      key={`${String(streamId)}-${String(version)}`}
      initial={stream.data}
      draft={draft}
      onDraftChange={onDraftChange}
      onSaved={saved}
      onCancel={onCancel}
      canSave={canSave}
      isOld={notice !== null}
      afterProjects={<SourceProjectYears subjectId={streamId} subjectName={subjectName ?? stream.data.name} />}
    />
    </>
  );
}
