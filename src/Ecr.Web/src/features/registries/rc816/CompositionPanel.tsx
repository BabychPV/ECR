import { useEffect, useMemo, useRef, useState, type JSX } from 'react';
import {
  Badge,
  Button,
  Checkbox,
  Group,
  Select,
  Stack,
  Table,
  Text,
  TextInput,
  Title,
  VisuallyHidden,
} from '@mantine/core';
import { useDebouncedValue } from '@mantine/hooks';
import { keepPreviousData, useInfiniteQuery, useQueryClient } from '@tanstack/react-query';
import { queryKeys } from '@/api/queryKeys';
import type { RegistryDefDto, RegistryDefinitionDto } from '@/api/types';
import { t } from '@/shared/i18n';
import { localized } from '@/shared/i18n/localized';
import { Banner } from '@/shared/ui/Banner';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { showDone } from '@/shared/ui/notify';
import { DisabledReason } from '@/features/common/DisabledReason';
import { idOf, useRegistryChoice } from '../rc812/useRegistryChoice';
import { ReadersQuestionAlert } from '../readers/ReadersQuestionAlert';
import { useSaveWithReaders } from '../readers/useSaveWithReaders';
import { getRegistryRows, saveBatch, type RegistryBatchResult } from '../rows/api';
import { changedRowKeys, readStoredNow, type StoredNow } from '../rows/changedMeanwhile';
import { ChangedMeanwhileNotice } from '../rows/ChangedMeanwhileNotice';
import type { CompositionNode } from './compositionTree';
import {
  batchItems,
  changedFields,
  dirtyCount,
  fromServer,
  isDirty,
  newRow,
  problemsByRow,
  rebase,
  setCode,
  setValue,
  toggleDelete,
  type PendingRow,
  type RowProblem,
} from './pendingRows';
import { DateOnlyInput } from './DateOnlyInput';
import { serverMessage } from './serverMessage';
import { SumIndicator } from './SumIndicator';

/** Cache keys of the master-detail editor — under the `registries` domain, so a general invalidation touches them. */
export const compositionKeys = {
  rows: (code: string, parentId: number | null, asOf: string, q: string) =>
    ['registries', 'rc816', 'rows', code, parentId, asOf, q] as const,
  tree: (code: string) => ['registries', 'rc816', 'tree', code] as const,
};

/** A page of panel rows: the parts of one parent fit into one. */
const PanelPage = 500;

/** A registry field as the panel shows it. */
type Field = RegistryDefinitionDto['fields'][number];

/** The editor of one cell by field type. */
function CellEditor({
  field,
  row,
  targetCode,
  asOf,
  readOnly,
  onChange,
}: {
  readonly field: Field;
  readonly row: PendingRow;
  readonly targetCode: string | null;
  readonly asOf: string;
  readonly readOnly: boolean;
  readonly onChange: (value: string) => void;
}): JSX.Element {
  const label = localized(field.nameL10n) || field.code;
  const value = row.values[field.code] ?? '';
  const choice = useRegistryChoice(field.dataType === 'Lookup' ? targetCode : null, asOf, value, idOf);
  const disabled = readOnly || row.deleted;

  if (field.dataType === 'Bool') {
    return (
      <Checkbox
        aria-label={label}
        disabled={disabled}
        checked={value === 'true'}
        onChange={(event) => onChange(event.currentTarget.checked ? 'true' : 'false')}
      />
    );
  }

  if (field.dataType === 'Lookup') {
    // ⚠ The current value stays among the options even if the target is no longer valid at the date: otherwise
    // the select would silently show "—", and saving would erase a reference the person did not touch.
    const known = choice.options;
    const current =
      value !== '' && !known.some((option) => option.value === value)
        ? [{ value, label: row.displays[field.code] ?? value }]
        : [];
    return (
      <Select
        allowDeselect={false}
        size="xs"
        aria-label={label}
        disabled={disabled || choice.all.data === undefined}
        value={value}
        data={[{ value: '', label: '—' }, ...current, ...known, ...choice.part]}
        onChange={(next) => {
          if (next === null) return;
          choice.keep(next);
          onChange(next);
        }}
        {...choice.search}
      />
    );
  }

  if (field.dataType === 'Unit' || !['String', 'Int', 'Decimal', 'Date'].includes(field.dataType)) {
    // The unit and computed kinds are edited in the entry card, not in the parts grid.
    return <Text size="sm">{row.displays[field.code] ?? (value || '—')}</Text>;
  }

  if (field.dataType === 'Date') {
    return <DateOnlyInput ariaLabel={label} value={value} disabled={disabled} clearable onChange={onChange} />;
  }

  return (
    <TextInput
      size="xs"
      aria-label={label}
      inputMode={field.dataType === 'String' ? 'text' : 'decimal'}
      disabled={disabled}
      value={value}
      onChange={(event) => onChange(event.currentTarget.value)}
    />
  );
}

function ProblemText({ problems }: { readonly problems: readonly RowProblem[] }): JSX.Element {
  return (
    <Stack gap="xs">
      {problems.map((problem, index) => (
        <Text key={`${problem.messageKey}:${index}`} size="xs" c="statusError">
          {problem.field !== null ? `${problem.field}: ` : ''}
          {serverMessage(problem.messageKey, problem.params)}
        </Text>
      ))}
    </Stack>
  );
}

/**
 * One panel of the master-detail editor (`FR-8.16`, FEATURE-REGISTRY-TABLES §8.4): registry rows
 * (for a part — only the parts of the chosen parent), editing in the table, adding and deleting, checking
 * and saving as ONE batch.
 *
 * ⛔ The composition field is neither shown nor entered in the parts panel: its value is the parent from
 * the panel above, and that is how "several related registries are edited as one table without entering
 * identifiers by hand".
 */
export function CompositionPanel({
  node,
  parentId,
  parentLabel,
  asOf,
  readOnly,
  registries,
  selectedId,
  onSelect,
  selectionLocked,
  onDirty,
}: {
  readonly node: CompositionNode;
  /** The composition parent; `null` — the top panel. */
  readonly parentId: number | null;
  /** The parent label for the parts panel heading. */
  readonly parentLabel: string | null;
  readonly asOf: string;
  readonly readOnly: boolean;
  readonly registries: readonly RegistryDefDto[];
  /** The chosen row (the panel below shows its parts); `undefined` — a panel without parts. */
  readonly selectedId?: number | null | undefined;
  readonly onSelect?: ((id: number, label: string) => void) | undefined;
  /** The lower panel has unsaved changes — switching the parent now would lose them. */
  readonly selectionLocked?: boolean | undefined;
  readonly onDirty: (code: string, count: number) => void;
}): JSX.Element {
  const { definition, link } = node;
  const code = definition.code;
  const isPart = parentId !== null && link !== null;
  const queryClient = useQueryClient();

  const [search, setSearch] = useState('');
  // ⚠ Search — after a pause, as in the data grid (rc812): otherwise every letter gave a separate request and
  // a new key, and the table disappeared on every letter until the response (L9-19).
  const [debouncedSearch] = useDebouncedValue(search, 300);
  const [edits, setEdits] = useState<PendingRow[] | null>(null);
  const [result, setResult] = useState<RegistryBatchResult | null>(null);
  const [failure, setFailure] = useState<unknown>(null);
  const [busy, setBusy] = useState(false);
  const [storedNow, setStoredNow] = useState<readonly StoredNow[] | null>(null);
  const counter = useRef(0);

  const rowsQuery = useInfiniteQuery({
    queryKey: compositionKeys.rows(code, parentId, asOf, isPart ? '' : debouncedSearch),
    queryFn: ({ pageParam }) =>
      getRegistryRows(
        code,
        isPart
          ? { asOf, parentEntryId: parentId, cursor: pageParam, limit: PanelPage }
          : { asOf, q: debouncedSearch, cursor: pageParam, limit: 100 },
      ),
    initialPageParam: null as string | null,
    getNextPageParam: (page) => page.nextCursor,
    // The previous rows stay on screen until the response to the new search arrives.
    placeholderData: keepPreviousData,
    refetchOnWindowFocus: false,
  });

  const serverRows = useMemo(
    () => (rowsQuery.data?.pages ?? []).flatMap((page) => page.items).map(fromServer),
    [rowsQuery.data],
  );
  // ⚠ Edits — a snapshot of the rows at the moment of the first edit; pages loaded by "Show more" AFTER
  // it are added to the snapshot (before the new rows), otherwise the button "did nothing" (L9-09).
  const rows = useMemo(() => {
    if (edits === null) return serverRows;
    const known = new Set(edits.map((row) => row.key));
    const loaded = serverRows.filter((row) => !known.has(row.key));
    if (loaded.length === 0) return edits;
    return [...edits.filter((row) => row.id !== null), ...loaded, ...edits.filter((row) => row.id === null)];
  }, [edits, serverRows]);
  const dirty = dirtyCount(rows);
  const problems = useMemo(() => problemsByRow(result), [result]);

  useEffect(() => {
    onDirty(code, dirty);
  }, [code, dirty, onDirty]);
  useEffect(() => () => onDirty(code, 0), [code, onDirty]);

  const lookupTargets = useMemo(() => {
    const byId = new Map(registries.map((registry) => [registry.id, registry.code]));
    return (field: Field) => (field.lookupRegistryDefId === null ? null : byId.get(field.lookupRegistryDefId) ?? null);
  }, [registries]);

  const columns = definition.fields.filter((field) => field.isRetired !== true && !(isPart && field.code === link.fieldCode));
  const numeric = useMemo(
    () => new Set(definition.fields.filter((field) => field.dataType === 'Int' || field.dataType === 'Decimal').map((field) => field.code)),
    [definition.fields],
  );
  const manualCode = definition.codeMode !== 'Auto';
  const external = definition.sourceKind === 'External';
  const archived = node.definition.isArchived === true;
  const locked = readOnly || external || archived;
  // ⚠ While the batch is in flight, edits are blocked: after success `setEdits(null)` removes ALL edits,
  // and what was typed during the request would vanish silently, and the grid would show the server value.
  const inputLocked = locked || busy;

  // F246: before a changed value of an existing row is saved - which formulas and scripts read it.
  const changed = useMemo(
    () => [...new Set(rows.filter((row) => row.id !== null && !row.deleted).flatMap(changedFields))],
    [rows],
  );
  const checked = useSaveWithReaders(code, changed, !inputLocked && dirty > 0, () => void submit(false));

  function edit(change: (all: readonly PendingRow[]) => PendingRow[]): void {
    setEdits(change(rows));
    setResult(null);
  }

  async function submit(dryRun: boolean): Promise<void> {
    const items = batchItems(rows, numeric);
    if (items.length === 0) return;

    setBusy(true);
    setFailure(null);
    try {
      const report = await saveBatch(code, items, dryRun);
      setResult(report);
      if (report.applied) {
        setEdits(null);
        setStoredNow(null);
        showDone(t('registries.rc816.saved', { count: items.length }));
        // ⚠ The whole domain, not only its own keys: the data grid of the same registry (rc812), the entry list
        // and the `Lookup` options would otherwise stay with the old `version` — an edit there would give
        // `entryChanged` on the just-saved row. The impact page (RT-25) is a separate key outside the
        // domain (`RegistryImpactPage` `impactKey`), its affected list went stale too (L9-21).
        await Promise.all([
          queryClient.invalidateQueries({ queryKey: queryKeys.registries.all() }),
          queryClient.invalidateQueries({ queryKey: ['registry-impact', code] }),
        ]);
      }
    } catch (error) {
      // ⚠ `422 ECR-REG-4221` — an `Error`-level rule violated after the whole batch: a refusal on the merits,
      // not a failure; the edits stay in place so the person can fix Σ and save again.
      setFailure(error);
    } finally {
      setBusy(false);
    }
  }

  // F445: somebody else has changed entries edited here. What is stored now is read, the edits stay over it.
  const changedKeys = changedRowKeys(problems);
  const changedIds = rows.flatMap((row) => (row.id !== null && changedKeys.includes(row.key) ? row.id : []));

  async function takeStored(): Promise<void> {
    setBusy(true);
    setFailure(null);
    try {
      const { asked, rows: now } = await readStoredNow(code, asOf, changedIds);
      const found: StoredNow[] = [];
      const next: PendingRow[] = [];
      for (const row of rows) {
        if (row.id === null || !asked.includes(row.id)) {
          next.push(row);
          continue;
        }
        const stored = now.get(row.id);
        if (stored === undefined) {
          found.push({ entry: row.display, field: null, now: '' });
          continue;
        }
        const over = rebase(row, stored);
        next.push(over.row);
        for (const field of definition.fields.filter((f) => over.both.includes(f.code))) {
          const value = stored.values[field.code];
          found.push({
            entry: stored.display,
            field: localized(field.nameL10n) || field.code,
            now: value?.display ?? value?.value ?? '',
            // The typed value of a chosen entry or unit is its id: the row shows its name, the list does not repeat the id.
            ...(field.dataType === 'Lookup' || field.dataType === 'Unit' ? {} : { mine: over.row.values[field.code] ?? '' }),
          });
        }
      }
      setEdits(next);
      setResult(null);
      setStoredNow(found);
      // Reads the list again: a deleted entry would otherwise come back from the rows read before.
      await rowsQuery.refetch();
    } catch (error) {
      setFailure(error);
    } finally {
      setBusy(false);
    }
  }

  const heading = isPart
    ? t('registries.rc816.partsOf', { registry: localized(definition.nameL10n) || code, parent: parentLabel ?? '' })
    : localized(definition.nameL10n) || code;
  const violations = result?.rules ?? [];

  return (
    <Stack
      gap="xs"
      component="section"
      aria-label={heading}
      tabIndex={-1}
      data-rc816-panel={code}
    >
      <Group justify="space-between" align="center" wrap="wrap">
        <Group gap="xs">
          <Title order={2} size="h5">
            {heading}
          </Title>
          <Text size="xs" c="dimmed">
            {code}
          </Text>
          {isPart && (
            <Badge variant="light">
              {link.onParentDelete === 'Cascade'
                ? t('registries.rc816.policyCascade')
                : t('registries.rc816.policyRestrict')}
            </Badge>
          )}
        </Group>
        <Text size="xs" c="dimmed">
          {t('registries.rc816.rowCount', { count: rowsQuery.data?.pages[0]?.totalCount ?? 0 })}
          {dirty > 0 ? ` · ${t('registries.rc816.unsaved', { count: dirty })}` : ''}
        </Text>
      </Group>

      {external && <Banner tone="info" text={t('registries.rc816.readOnlyExternal')} />}
      {archived && <Banner tone="info" text={t('registries.data.archived')} />}
      <ChangedMeanwhileNotice count={changedIds.length} loaded={storedNow} onLoad={() => void takeStored()} onDismiss={() => setStoredNow(null)} />

      {!isPart && (
        <TextInput
          size="xs"
          aria-label={t('registries.rc816.search')}
          placeholder={t('registries.rc816.search')}
          value={search}
          disabled={dirty > 0}
          onChange={(event) => setSearch(event.currentTarget.value)}
        />
      )}

      {rowsQuery.error !== null && (
        <ErrorAlert error={rowsQuery.error} onRetry={() => void rowsQuery.refetch()} />
      )}

      {rowsQuery.error === null && !rowsQuery.isPending && rows.length === 0 && (
        <Text size="sm" c="dimmed">
          {isPart ? t('registries.rc816.noParts') : t('registries.rc816.noRows')}
        </Text>
      )}

      {rows.length > 0 && (
        <Table.ScrollContainer minWidth={320}>
          <Table striped highlightOnHover aria-label={heading} data-rc816-table={code}>
            <Table.Thead>
              <Table.Tr>
                <Table.Th>{t('registries.code')}</Table.Th>
                {columns.map((field) => (
                  <Table.Th key={field.code}>{localized(field.nameL10n) || field.code}</Table.Th>
                ))}
                <Table.Th>
                  <VisuallyHidden>{t('registries.rc816.actions')}</VisuallyHidden>
                </Table.Th>
              </Table.Tr>
            </Table.Thead>
            <Table.Tbody>
              {rows.map((row) => {
                const rowProblems = problems.get(row.key) ?? [];
                const selected = row.id !== null && row.id === selectedId;
                return (
                  <Table.Tr
                    key={row.key}
                    aria-selected={onSelect !== undefined ? selected : undefined}
                    data-rc816-row={row.key}
                    data-state={row.deleted ? 'deleted' : isDirty(row) ? 'dirty' : undefined}
                  >
                    <Table.Td>
                      {row.id === null && manualCode ? (
                        <TextInput
                          size="xs"
                          aria-label={t('registries.code')}
                          value={row.code}
                          disabled={inputLocked}
                          onChange={(event) => edit((all) => setCode(all, row.key, event.currentTarget.value))}
                        />
                      ) : onSelect !== undefined && row.id !== null ? (
                        // ⚠ The reason aloud: while the lower level is unsaved, another
                        // row cannot be chosen, and without an explanation the button is simply "dead".
                        <DisabledReason
                          reason={selectionLocked === true && !selected ? t('registries.rc816.selectionLocked') : null}
                        >
                          <Button
                            size="xs"
                            variant={selected ? 'light' : 'subtle'}
                            aria-pressed={selected}
                            onClick={() => onSelect(row.id as number, row.display || row.code)}
                          >
                            {row.code}
                          </Button>
                        </DisabledReason>
                      ) : (
                        <Text size="sm">{row.code || t('registries.rc816.autoCode')}</Text>
                      )}
                      {rowProblems.length > 0 && <ProblemText problems={rowProblems} />}
                    </Table.Td>
                    {columns.map((field) => (
                      <Table.Td key={field.code}>
                        <CellEditor
                          field={field}
                          row={row}
                          targetCode={lookupTargets(field)}
                          asOf={asOf}
                          readOnly={inputLocked}
                          onChange={(value) => edit((all) => setValue(all, row.key, field.code, value))}
                        />
                      </Table.Td>
                    ))}
                    <Table.Td>
                      {!locked && (
                        <Button
                          size="xs"
                          variant="subtle"
                          color={row.deleted ? 'gray' : 'statusError'}
                          disabled={busy}
                          onClick={() => edit((all) => toggleDelete(all, row.key))}
                        >
                          {row.deleted ? t('registries.rc816.undoDelete') : t('registries.rc816.delete')}
                        </Button>
                      )}
                    </Table.Td>
                  </Table.Tr>
                );
              })}
            </Table.Tbody>
          </Table>
        </Table.ScrollContainer>
      )}

      {rowsQuery.hasNextPage && (
        <Button variant="default" disabled={rowsQuery.isFetchingNextPage} onClick={() => void rowsQuery.fetchNextPage()}>
          {t('registries.rc816.more')}
        </Button>
      )}

      {node.sums.map((rule) => (
        <SumIndicator key={rule.code} rule={rule} rows={rows} />
      ))}

      {violations.length > 0 && (
        <Stack gap="xs" data-rc816-violations={code}>
          {violations.map((violation, index) => (
            <Text
              key={`${violation.rule}:${violation.entryId}:${index}`}
              size="xs"
              c={violation.severity === 'Error' ? 'statusError' : 'dimmed'}
            >
              {violation.entryCode} · {serverMessage(violation.messageKey, violation.params)}
            </Text>
          ))}
        </Stack>
      )}

      <ErrorAlert error={failure} />

      <ReadersQuestionAlert question={checked.question} />

      {!locked && (
        <Group gap="xs">
          <Button
            variant="default"
            disabled={busy}
            onClick={() => {
              counter.current += 1;
              edit((all) => [
                ...all,
                newRow(
                  `n${counter.current}`,
                  isPart ? { field: link.fieldCode, parentId } : null,
                ),
              ]);
            }}
          >
            {isPart ? t('registries.rc816.addPart') : t('registries.rc816.addRow')}
          </Button>
          <Button variant="default" disabled={dirty === 0 || busy} onClick={() => void submit(true)}>
            {t('registries.rc816.check')}
          </Button>
          <Button disabled={dirty === 0 || busy} loading={busy || checked.asking} onClick={checked.request}>
            {t('registries.rc816.save', { count: dirty })}
          </Button>
          {dirty > 0 && (
            <Button
              variant="subtle"
              disabled={busy}
              onClick={() => {
                setEdits(null);
                setResult(null);
                setFailure(null);
              }}
            >
              {t('registries.rc816.discard')}
            </Button>
          )}
        </Group>
      )}
    </Stack>
  );
}
