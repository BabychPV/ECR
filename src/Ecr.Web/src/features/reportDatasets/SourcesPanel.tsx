import { lazy, Suspense, useState, type JSX } from 'react';
import { ActionIcon, Alert, Badge, Button, Group, Modal, Select, SimpleGrid, Stack, Table, Text, TextInput } from '@mantine/core';
import { useMutation } from '@tanstack/react-query';
import { t } from '@/shared/i18n';
import { SourceTimeline } from './SourceTimeline';
import { showApiError } from '@/shared/ui/notify';
import { StillNeeded } from '@/shared/ui/StillNeeded';
import { useRestoreFocus } from '@/shared/ui/useRestoreFocus';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { automapSource, fetchSourceColumns } from './api';
import {
  addSource,
  addSuccessor,
  addUnreadColumns,
  isYearMonth,
  newSource,
  removeSource,
  timelineIssues,
  unreadSourceColumns,
  updateSource,
  type DatasetSourceSchema,
  type DatasetSpec,
  type SourceRef,
  type TimelineIssue,
  setBoundary,
} from './draftModel';
import { sourceTitle } from './MappingMatrix';
import { neutralBadgeProps } from './neutralBadge';
import { EmptySourcePick, SourceTablePicker, type SourcePick } from './SourceTablePicker';
import { YearMonthInput } from './YearMonthInput';

function monthError(value: number | null): string | undefined {
  return value !== null && !isYearMonth(value) ? t('reportDatasets.sources.monthInvalid') : undefined;
}

// Діалоги приєднань і відбору рядків відкриваються на вимогу — окремими чанками (бюджет маршруту D-132).
const JoinsModal = lazy(async () => ({ default: (await import('./JoinsModal')).JoinsModal }));
const SourceFilterModal = lazy(async () => ({ default: (await import('./SourceFilterModal')).SourceFilterModal }));

function issueText(issue: TimelineIssue): string {
  switch (issue.kind) {
    case 'overlap':
      return t('reportDatasets.sources.issue.overlap', { previous: issue.previous });
    case 'gap':
      return t('reportDatasets.sources.issue.gap', { previous: issue.previous });
    case 'open':
      return t('reportDatasets.sources.issue.open', { previous: issue.previous });
  }
}

function refOf(pick: SourcePick): SourceRef | null {
  return pick.templateCode !== null && pick.sheetCode !== null && pick.tableCode !== null
    ? { templateCode: pick.templateCode, sheetCode: pick.sheetCode, tableCode: pick.tableCode, shape: pick.shape }
    : null;
}

/**
 * Додавання джерела: таблиця шаблону, за бажанням — «продовжує джерело N з місяця»; тоді попередник закривається
 * місяцем раніше. Колонки набору мапляться автоматично (той самий код → перейменування → схожа назва); пропозиції
 * одразу стають відповідностями, решта клітинок лишається незаповненою і видна в матриці.
 */
function AddSourceModal({
  spec,
  opened,
  onClose,
  onAdd,
}: {
  readonly spec: DatasetSpec;
  readonly opened: boolean;
  readonly onClose: () => void;
  readonly onAdd: (next: DatasetSpec) => void;
}): JSX.Element {
  // Діалог монтується вже відкритим і зникає з дерева при закритті: фокус повертає цей хук, не `returnFocus` Mantine.
  useRestoreFocus(opened);
  const [pick, setPick] = useState<SourcePick>(EmptySourcePick);
  const [previous, setPrevious] = useState<number | null>(null);
  const [from, setFrom] = useState<number | null>(null);
  const [viewMissing, setViewMissing] = useState<string | null>(null);
  const ref = refOf(pick);

  const add = useMutation({
    mutationFn: async (): Promise<DatasetSpec | null> => {
      if (ref === null) {
        return null;
      }

      const schema = await fetchSourceColumns(ref);
      if (!schema.exists) {
        setViewMissing(schema.viewName);
        return null;
      }

      const proposals = spec.columns.length === 0 ? [] : (await automapSource({ ...ref, columns: spec.columns })).proposals;
      return previous !== null && from !== null
        ? addSuccessor(spec, previous, newSource(ref), from, proposals)
        : addSource(spec, newSource(ref), proposals);
    },
    onSuccess: (next) => {
      if (next === null) {
        return;
      }

      onAdd(next);
      onClose();
    },
    onError: showApiError,
  });
  const addLoading = usePendingLoading(add.isPending);

  const needed: string[] = [];
  // Перелік називає те, що справді не вибрано, підписами тих самих полів, що над ними.
  if (pick.templateCode === null) {
    needed.push(t('reportDatasets.pick.template'));
  }

  if (pick.sheetCode === null) {
    needed.push(t('reportDatasets.pick.sheet'));
  }

  if (pick.tableCode === null) {
    needed.push(t('reportDatasets.pick.table'));
  }

  if (previous !== null && (from === null || !isYearMonth(from))) {
    needed.push(t('reportDatasets.sources.from'));
  }

  return (
    <Modal opened={opened} onClose={onClose} returnFocus={false} title={t('reportDatasets.sources.addTitle')} size="lg">
      <Stack gap="sm">
        <SourceTablePicker
          value={pick}
          onChange={(next) => {
            setPick(next);
            setViewMissing(null);
          }}
        />

        {spec.sources.length > 0 && (
          <SimpleGrid cols={{ base: 1, sm: 2 }} spacing="sm">
            <Select
              label={t('reportDatasets.sources.succeeds')}
              description={t('reportDatasets.sources.succeedsHint')}
              inputWrapperOrder={['label', 'input', 'description', 'error']}
              clearable
              data={spec.sources.map((_, index) => ({ value: String(index + 1), label: sourceTitle(spec, index + 1) }))}
              value={previous === null ? null : String(previous)}
              onChange={(value) => setPrevious(value === null ? null : Number(value))}
            />
            <YearMonthInput
              label={t('reportDatasets.sources.from')}
              description={t('reportDatasets.sources.monthHint')}
              inputWrapperOrder={['label', 'input', 'description', 'error']}
              disabled={previous === null}
              value={from}
              error={monthError(from)}
              onChange={(value) => setFrom(value)}
            />
          </SimpleGrid>
        )}

        {viewMissing !== null && (
          <Alert color="statusWarning" title={t('reportDatasets.create.viewMissingTitle')}>
            {t('reportDatasets.create.viewMissing', { view: `rpt.${viewMissing}` })}
          </Alert>
        )}

        <StillNeeded fields={needed} />

        <Group justify="flex-end">
          <Button variant="default" onClick={onClose}>
            {t('common.cancel')}
          </Button>
          <Button
            disabled={needed.length > 0}
            loading={addLoading}
            onClick={() => {
              if (!opened || add.isPending) {
                return;
              }

              add.mutate();
            }}
          >
            {t('reportDatasets.sources.add')}
          </Button>
        </Group>
      </Stack>
    </Modal>
  );
}

/**
 * Джерела набору (PLAN.md 7.3, «смуга часу» у вигляді таблиці): таблиця шаблону, підпис, перший і останній місяць
 * (`yyyymm`, порожньо — межа відкрита), «продовжує джерело N». Перетин, дірка й незакрита межа наступника позначені
 * одразу — тим самим правилом, що перевіряє сервер.
 *
 * Кнопка «Joins» відкриває приєднання джерела (дозвіл, таблиця дозволу, реєстр).
 *
 * ⚠ Графічної смуги часу з перетягуванням меж цей зріз не має; відбір рядків і версії шаблону джерела редагуються файлом
 * опису і тут зберігаються без змін.
 */
export function SourcesPanel({
  datasetId,
  spec,
  schemas,
  canCheckJoins,
  readOnly,
  onChange,
  pickedSource,
  onPickSource,
}: {
  readonly datasetId: number;
  readonly spec: DatasetSpec;
  /** Колонки вʼюх джерел за місцем у переліку; `undefined` — ще не приїхали. */
  readonly schemas: readonly (DatasetSourceSchema | undefined)[];
  /** Є збережена чернетка без незбережених правок: кратність приєднання лічиться на ній. */
  readonly canCheckJoins: boolean;
  readonly readOnly: boolean;
  readonly onChange: (next: DatasetSpec) => void;
  /** Джерело, виділене кліком по відрізку смуги часу: його стовпець підсвічено в матриці. */
  readonly pickedSource?: number | null;
  readonly onPickSource?: (ordinal: number) => void;
}): JSX.Element {
  const [adding, setAdding] = useState(false);
  const [joinsOf, setJoinsOf] = useState<number | null>(null);
  const joinsSchema = joinsOf === null ? undefined : schemas[joinsOf - 1];
  const [filterOf, setFilterOf] = useState<number | null>(null);
  const filterSchema = filterOf === null ? undefined : schemas[filterOf - 1];
  const issues = timelineIssues(spec);

  return (
    <Stack gap="sm">
      {spec.sources.length === 0 ? (
        <Text size="sm" c="dimmed">
          {t('reportDatasets.sources.none')}
        </Text>
      ) : (
        <Table.ScrollContainer minWidth={720}>
          <Table withTableBorder verticalSpacing={4} data-dataset-sources="">
            <Table.Thead>
              <Table.Tr>
                <Table.Th scope="col">{t('reportDatasets.sources.col.source')}</Table.Th>
                <Table.Th scope="col">{t('reportDatasets.sources.col.label')}</Table.Th>
                <Table.Th scope="col">{t('reportDatasets.sources.from')}</Table.Th>
                <Table.Th scope="col">{t('reportDatasets.sources.to')}</Table.Th>
                <Table.Th scope="col">{t('reportDatasets.sources.succeeds')}</Table.Th>
                {!readOnly && <Table.Th scope="col">{t('reportDatasets.matrix.actions')}</Table.Th>}
              </Table.Tr>
            </Table.Thead>
            <Table.Tbody>
              {spec.sources.map((source, index) => {
                const ordinal = index + 1;
                const mine = issues.filter((issue) => issue.source === ordinal);
                const joins = source.joins?.length ?? 0;
                // Колонки таблиці, яких джерело ще не читає (зазвичай — додані новою версією шаблону).
                const known = schemas[index];
                const schema = known?.exists === true ? known : undefined;
                const unread = schema === undefined ? 0 : unreadSourceColumns(spec, ordinal, schema).length;
                // Відбір рядків: умови за колонками плюс, якщо задано, обмеження версіями шаблону — одним лічильником.
                const filters = (source.rowFilter?.length ?? 0) + ((source.templateVersions?.length ?? 0) > 0 ? 1 : 0);
                return (
                  <Table.Tr key={index}>
                    <Table.Th scope="row">
                      <Stack gap="xs">
                        <Text size="sm" ff="monospace">
                          {`${String(ordinal)}. ${source.templateCode} / ${source.sheetCode} / ${source.tableCode}`}
                        </Text>
                        <Group gap="xs">
                          <Badge size="sm" {...neutralBadgeProps}>
                            {source.shape === 'MonthRows'
                        ? t('reportDatasets.shape.monthRows')
                        : source.shape === 'PermitFact'
                          ? t('reportDatasets.shape.permitFact')
                          : t('reportDatasets.shape.wide')}
                          </Badge>
                          {(joins > 0 || !readOnly) && (
                            <Button size="xs" variant="default" onClick={() => setJoinsOf(ordinal)}>
                              {t('reportDatasets.sources.joins', { count: joins })}
                            </Button>
                          )}
                          {(filters > 0 || !readOnly) && (
                            <Button size="xs" variant="default" onClick={() => setFilterOf(ordinal)}>
                              {t('reportDatasets.sources.filters', { count: filters })}
                            </Button>
                          )}
                          {!readOnly && unread > 0 && schema !== undefined && (
                            <Button
                              size="xs"
                              variant="light"
                              title={t('reportDatasets.sources.addUnreadHint')}
                              onClick={() => onChange(addUnreadColumns(spec, ordinal, schema))}
                            >
                              {t('reportDatasets.sources.addUnread', { count: unread })}
                            </Button>
                          )}
                          {mine.map((issue) => (
                            <Badge key={issue.kind} variant="light" color={issue.kind === 'gap' ? 'statusWarning' : 'statusError'} size="sm">
                              {issueText(issue)}
                            </Badge>
                          ))}
                        </Group>
                      </Stack>
                    </Table.Th>
                    <Table.Td>
                      <TextInput
                        size="xs"
                        aria-label={t('reportDatasets.sources.labelOf', { n: ordinal })}
                        readOnly={readOnly}
                        value={source.label ?? ''}
                        onChange={(event) => {
                          const text = event.currentTarget.value;
                          onChange(updateSource(spec, ordinal, { label: text.length === 0 ? null : text }));
                        }}
                      />
                    </Table.Td>
                    <Table.Td>
                      <YearMonthInput
                        size="xs"
                        miw={110}
                        aria-label={t('reportDatasets.sources.fromOf', { n: ordinal })}
                        placeholder={t('reportDatasets.sources.open')}
                        readOnly={readOnly}
                        value={source.fromYearMonth}
                        error={monthError(source.fromYearMonth)}
                        onChange={(value) => onChange(updateSource(spec, ordinal, { fromYearMonth: value }))}
                      />
                    </Table.Td>
                    <Table.Td>
                      <YearMonthInput
                        size="xs"
                        miw={110}
                        aria-label={t('reportDatasets.sources.toOf', { n: ordinal })}
                        placeholder={t('reportDatasets.sources.open')}
                        readOnly={readOnly}
                        value={source.toYearMonth}
                        error={monthError(source.toYearMonth)}
                        onChange={(value) => onChange(updateSource(spec, ordinal, { toYearMonth: value }))}
                      />
                    </Table.Td>
                    <Table.Td>
                      <Select
                        size="xs"
                        miw={220}
                        aria-label={t('reportDatasets.sources.succeedsOf', { n: ordinal })}
                        placeholder={t('reportDatasets.sources.succeedsNone')}
                        clearable={!readOnly}
                        readOnly={readOnly}
                        data={spec.sources
                          .map((_, other) => ({ value: String(other + 1), label: sourceTitle(spec, other + 1) }))
                          .filter((option) => option.value !== String(ordinal))}
                        value={source.succeeds === null ? null : String(source.succeeds)}
                        onChange={(value) => onChange(updateSource(spec, ordinal, { succeeds: value === null ? null : Number(value) }))}
                      />
                    </Table.Td>
                    {!readOnly && (
                      <Table.Td>
                        <ActionIcon
                          variant="subtle"
                          color="statusError"
                          aria-label={t('reportDatasets.sources.remove', { n: ordinal })}
                          onClick={() => onChange(removeSource(spec, ordinal))}
                        >
                          <span aria-hidden="true">×</span>
                        </ActionIcon>
                      </Table.Td>
                    )}
                  </Table.Tr>
                );
              })}
            </Table.Tbody>
          </Table>
        </Table.ScrollContainer>
      )}
      <SourceTimeline
        spec={spec}
        issues={issues}
        readOnly={readOnly}
        picked={pickedSource ?? null}
        {...(onPickSource === undefined ? {} : { onPick: onPickSource })}
        onBoundary={(ordinal, edge, yearMonth) => onChange(setBoundary(spec, ordinal, edge, yearMonth))}
      />

      {!readOnly && (
        <Group>
          <Button size="xs" variant="default" onClick={() => setAdding(true)}>
            {t('reportDatasets.sources.add')}
          </Button>
        </Group>
      )}

      {adding && <AddSourceModal spec={spec} opened onClose={() => setAdding(false)} onAdd={onChange} />}

      {joinsOf !== null && joinsOf <= spec.sources.length && (
        <Suspense fallback={null}>
        <JoinsModal
          opened
          datasetId={datasetId}
          spec={spec}
          ordinal={joinsOf}
          sourceColumns={joinsSchema?.exists === true ? joinsSchema.columns : undefined}
          permitKeys={joinsSchema?.permitKeys}
          canCheck={canCheckJoins}
          readOnly={readOnly}
          onClose={() => setJoinsOf(null)}
          onChange={onChange}
        />
        </Suspense>
      )}

      {filterOf !== null && filterOf <= spec.sources.length && (
        <Suspense fallback={null}>
        <SourceFilterModal
          opened
          spec={spec}
          ordinal={filterOf}
          sourceColumns={filterSchema?.exists === true ? filterSchema.columns : undefined}
          readOnly={readOnly}
          onClose={() => setFilterOf(null)}
          onChange={onChange}
        />
        </Suspense>
      )}
    </Stack>
  );
}
