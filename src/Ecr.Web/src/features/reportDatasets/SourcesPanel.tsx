import { Suspense, useState, type JSX } from 'react';
import { ActionIcon, Badge, Button, Group, Select, Stack, Table, Text, TextInput } from '@mantine/core';
import { t } from '@/shared/i18n';
import { monthError } from './monthError';
import { SourceTimeline } from './SourceTimeline';
import {
  addUnreadColumns,
  isBaseShape,
  removeSource,
  timelineIssues,
  unreadSourceColumns,
  updateSource,
  type DatasetSourceSchema,
  type DatasetSpec,
  type TimelineIssue,
  setBoundary,
} from './draftModel';
import { sourceTitle } from './MappingMatrix';
import { neutralBadgeProps } from './neutralBadge';
import { baseShapeText, baseTitle } from './sourceBase';
import { YearMonthInput } from './YearMonthInput';
import { lazyPart } from '@/shared/ui/lazyPart';
// The join and row filter dialogs open on demand — as separate chunks (route budget D-132).
const JoinsModal = lazyPart(async () => ({ default: (await import('./JoinsModal')).JoinsModal }));
const AddSourceModal = lazyPart(async () => ({ default: (await import('./AddSourceModal')).AddSourceModal }));
const BaseSourceModal = lazyPart(async () => ({ default: (await import('./BaseSourceModal')).BaseSourceModal }));
const SourceFilterModal = lazyPart(async () => ({ default: (await import('./SourceFilterModal')).SourceFilterModal }));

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

/**
 * Dataset sources (PLAN.md 7.3, the «timeline» as a table): template table, label, first and last month
 * (`yyyymm`, empty — the bound is open), «continues source N». An overlap, a gap and an unclosed successor bound are marked
 * at once — by the same rule the server checks.
 *
 * The «Joins» button opens the source joins (permit, permit table, register).
 *
 * ⚠ This slice has no graphical timeline with bound dragging; the row filter and the source template versions are edited by the description
 * file and are kept here unchanged.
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
  /** Source view columns by position in the list; `undefined` — not arrived yet. */
  readonly schemas: readonly (DatasetSourceSchema | undefined)[];
  /** There is a saved draft without unsaved edits: the join cardinality is counted on it. */
  readonly canCheckJoins: boolean;
  readonly readOnly: boolean;
  readonly onChange: (next: DatasetSpec) => void;
  /** The source selected by a click on a timeline segment: its column is highlighted in the matrix. */
  readonly pickedSource?: number | null;
  readonly onPickSource?: (ordinal: number) => void;
}): JSX.Element {
  const [adding, setAdding] = useState(false);
  const [joinsOf, setJoinsOf] = useState<number | null>(null);
  const joinsSchema = joinsOf === null ? undefined : schemas[joinsOf - 1];
  const [baseOf, setBaseOf] = useState<number | null>(null);
  const baseSource = baseOf === null ? undefined : spec.sources[baseOf - 1];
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
                // Table columns that the source does not read yet (usually — added by a new template version).
                const known = schemas[index];
                const schema = known?.exists === true ? known : undefined;
                const unread = schema === undefined ? 0 : unreadSourceColumns(spec, ordinal, schema).length;
                // Row filter: conditions by columns plus, if set, a template version restriction — as one counter.
                const filters = (source.rowFilter?.length ?? 0) + ((source.templateVersions?.length ?? 0) > 0 ? 1 : 0);
                return (
                  <Table.Tr key={index}>
                    <Table.Th scope="row">
                      <Stack gap="xs">
                        <Text size="sm" ff="monospace">
                          {source.shape === 'CalcSubject'
                            ? `${String(ordinal)}. ${t('reportDatasets.sources.calcSubjectTitle', { code: source.calcSubjectCode ?? '' })}`
                            : `${String(ordinal)}. ${baseTitle(source) ?? `${source.templateCode} / ${source.sheetCode} / ${source.tableCode}`}`}
                        </Text>
                        <Group gap="xs">
                          <Badge size="sm" {...neutralBadgeProps}>
                            {source.shape === 'MonthRows'
                        ? t('reportDatasets.shape.monthRows')
                        : source.shape === 'PermitFact'
                          ? t('reportDatasets.shape.permitFact')
                          : source.shape === 'CalcSubject'
                            ? t('reportDatasets.shape.calcSubject')
                            : (baseShapeText(source) ?? t('reportDatasets.shape.wide'))}
                          </Badge>
                          {isBaseShape(source.shape) && (
                            <Button size="xs" variant="default" onClick={() => setBaseOf(ordinal)}>
                              {t('reportDatasets.base.rows')}
                            </Button>
                          )}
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
                    {isBaseShape(source.shape) ? (
                      <Table.Td colSpan={3}>
                        <Text size="sm" c="dimmed">
                          {t('reportDatasets.base.noMonths')}
                        </Text>
                      </Table.Td>
                    ) : (
                      <>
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
                      </>
                    )}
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

      {adding && (
        <Suspense fallback={null}>
          <AddSourceModal spec={spec} opened onClose={() => setAdding(false)} onAdd={onChange} />
        </Suspense>
      )}

      {baseOf !== null && baseSource !== undefined && (
        <Suspense fallback={null}>
          <BaseSourceModal
            source={baseSource}
            readOnly={readOnly}
            onClose={() => setBaseOf(null)}
            onSave={(base) => onChange(updateSource(spec, baseOf, { base }))}
          />
        </Suspense>
      )}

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
