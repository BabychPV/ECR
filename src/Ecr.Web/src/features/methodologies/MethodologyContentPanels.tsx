import { useCallback, useDeferredValue, useMemo, useRef, useState, type JSX } from 'react';
import {
  Alert,
  Badge,
  Button,
  Checkbox,
  Group,
  Modal,
  Select,
  Stack,
  Table,
  Text,
  Textarea,
  TextInput,
} from '@mantine/core';
import { ResizableModal } from '@/shared/ui/ResizableModal';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import type {
  CalculationBindingDto,
  MethodologyDraftVersionDto,
  MethodologyRequiredInputDto,
  RequiredInputSeverity,
} from '@/api/types';
import { queryKeys } from '@/api/queryKeys';
import { t } from '@/shared/i18n';
import { localized } from '@/shared/i18n/localized';
import { AsyncBoundary } from '@/shared/ui/AsyncBoundary';
import { Hint } from '@/shared/ui/Hint';
import { showApiError, showDone } from '@/shared/ui/notify';
import {
  calculationBindings,
  deleteMethodologyRequiredInput,
  methodologyDerivedInputs,
  methodologyRequiredInputs,
  saveCalculationBinding,
  saveMethodologyModes,
  saveMethodologyRequiredInput,
} from './api';
import { ColumnDefPicker, savedColumnLabel } from './ColumnDefPicker';
import { InputColumnLabel, useInputColumnNames } from './InputColumnLabel';
import { InputSourceCell, InputStreams, useMethodologyInputSources } from './InputSources';
import { MethodologySection } from './MethodologySection';
import { calendarModeLabel, numericModeLabel, traceLevelLabel } from './versionModeLabels';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { InfiniteListFooter } from '@/features/common/infiniteList/InfiniteListFooter';
import { MaxAutoRows, type InfinitePager } from '@/features/common/infiniteList/useInfiniteScroll';

/**
 * Methodology panels remaining after the formula engine was removed from the UI (human decision 24.11:
 * "there must be only our new editor"): mandatory input columns (a tab of the script page), bindings of
 * outputs to columns and the version's calculation modes. The formulas, constants, outputs, rules and golden set
 * of the formula engine are removed — in a script version all of that lives in the script text.
 */
/** What is common to every version-content panel. */
interface PanelProps {
  /** The container methodology. */
  readonly methodologyId: number;

  /** The version whose content we show. */
  readonly versionId: number;

  /** Whether editing is allowed: a draft **and** the right (`mayEditContent`). */
  readonly editable: boolean;
}

/** The mandatory input column currently being edited. */
interface RequiredInputDraft {
  readonly columnDefId: number;
  /** Label of the saved column for selection (L9-40); a new row has none. */
  readonly columnLabel?: string;
  readonly severity: RequiredInputSeverity;
  readonly hint: string;
  readonly isNew: boolean;
}

/**
 * Mandatory input columns of a methodology — a gate before saving a cell
 * (directive "mandatory input columns of a methodology").
 *
 * ⛔ Not the same as the general column requiredness (`ColumnDef.IsRequired`):
 * this requirement is tied to a SPECIFIC methodology version, and the same column
 * may be mandatory for one table methodology and not for a neighbouring one.
 *
 * ⚠ The record key is `ColumnDefId`, not a code: unlike rules and outputs,
 * this entity has no natural code.
 */
/** ✎ D-578: label of the methodologist's requirement level (Block / Warn / Optional). */
function severityLabel(severity: RequiredInputSeverity): string {
  if (severity === 'Optional') return t('methodologies.severityOptional');
  return severity === 'Warn' ? t('methodologies.severityWarn') : t('methodologies.severityBlock');
}

/**
 * ✎ D-578 (human decision 26.11): fields read by the version script are mandatory for submission automatically (read-only).
 * Only the methodologist can relax the requirement — by adding the field to the list above as Warn or Optional; the row shows which exception
 * applies. There is no automatic list (the script did not compile or the fields are not recorded) — a warning; for a formula version —
 * there is no section.
 */
function DerivedInputsTable({ methodologyId, versionId }: { methodologyId: number; versionId: number }): JSX.Element | null {
  const derived = useQuery({
    queryKey: queryKeys.methodologies.derivedInputs(versionId),
    queryFn: () => methodologyDerivedInputs(methodologyId, versionId),
  });

  // ✎ all1217-pi-data-flow: "where the data comes from" of a script field (PI etc.) and the methodology's calculation flows.
  const sources = useMethodologyInputSources(methodologyId, versionId);

  if (derived.data === undefined || derived.data.status === 'notScript') return null;

  return (
    <Stack gap="xs" mt="md" data-testid="methodology-derived-inputs">
      <InputStreams sources={sources.data} />
      <Text fw={600} size="sm">{t('methodologies.derivedInputs')}</Text>
      {derived.data.status !== 'available' ? (
        <Alert color="statusWarning" variant="light" data-testid="methodology-derived-unavailable">
          {t('methodologies.derivedUnavailable')}
        </Alert>
      ) : (
        <>
          <Text size="xs" c="dimmed">{t('methodologies.derivedInputsHint')}</Text>
          {/* ✎ fx-live-b88-meds AC-1: a wide table scrolls WITHIN ITSELF instead of stretching the page (1533 px at 1366). */}
          <Table.ScrollContainer minWidth={560} type="native">
          <Table withTableBorder>
            <Table.Thead>
              <Table.Tr>
                <Table.Th>{t('methodologies.derivedField')}</Table.Th>
                <Table.Th>{t('methodologies.derivedRequirement')}</Table.Th>
                {/* ✎ fx-live-b87-meds AC-5: the "where the data comes from" column was narrower than its text (5 wrapped lines) — a lower width bound. */}
                <Table.Th miw="16rem">{t('piflow2.whereFrom')}</Table.Th>
              </Table.Tr>
            </Table.Thead>
            <Table.Tbody>
              {derived.data.fields.map((field) => (
                <Table.Tr key={field.fieldCode}>
                  <Table.Td data-derived-field={field.fieldCode}>
                    <InputColumnLabel code={field.fieldCode} name={localized(field.nameL10n)} />
                  </Table.Td>
                  <Table.Td>
                    {!field.inScope
                      ? t('methodologies.derivedOtherMonths')
                      : field.exceptionSeverity === undefined || field.exceptionSeverity === null
                        ? t('methodologies.derivedRequired')
                        : severityLabel(field.exceptionSeverity)}
                  </Table.Td>
                  <Table.Td>
                    <InputSourceCell fieldCode={field.fieldCode} sources={sources.data} />
                  </Table.Td>
                </Table.Tr>
              ))}
            </Table.Tbody>
          </Table>
          </Table.ScrollContainer>
        </>
      )}
    </Stack>
  );
}

export function MethodologyRequiredInputsPanel({
  methodologyId,
  versionId,
  editable,
}: PanelProps): JSX.Element {
  const queryClient = useQueryClient();
  const [editing, setEditing] = useState<RequiredInputDraft | null>(null);
  // ✎ P-1124-1: removing a requirement — only after confirmation (like deleting a version draft).
  const [removing, setRemoving] = useState<MethodologyRequiredInputDto | null>(null);
  // Column name from the "Read by the script" list; the code stays small (as in the list of derived inputs).
  const inputNames = useInputColumnNames(methodologyId, versionId);

  const requiredInputs = useQuery({
    queryKey: queryKeys.methodologies.requiredInputs(versionId),
    queryFn: () => methodologyRequiredInputs(methodologyId, versionId),
  });

  const save = useMutation({
    mutationFn: (draft: RequiredInputDraft) =>
      saveMethodologyRequiredInput(methodologyId, versionId, draft.columnDefId, {
        severity: draft.severity,
        hintL10n: draft.hint.trim().length === 0 ? null : { en: draft.hint },
      }),
    onSuccess: async () => {
      await queryClient.invalidateQueries({
        queryKey: queryKeys.methodologies.requiredInputs(versionId),
      });
      setEditing(null);
      showDone(t('methodologies.requiredInputSaved'));
    },
    onError: showApiError,
  });

  // ⚠ `FR-14.26`: the spinner on the button — only after 100 ms of the action, not from the first frame.
  const saveLoading = usePendingLoading(save.isPending);

  const remove = useMutation({
    mutationFn: (target: MethodologyRequiredInputDto) =>
      deleteMethodologyRequiredInput(methodologyId, versionId, target.columnDefId),
    onSuccess: async () => {
      await queryClient.invalidateQueries({
        queryKey: queryKeys.methodologies.requiredInputs(versionId),
      });
      setRemoving(null);
      showDone(t('methodologies.requiredInputRemoved'));
    },
    onError: showApiError,
  });
  const removeLoading = usePendingLoading(remove.isPending);

  return (
    <MethodologySection
      sectionId="requiredInputs"
      title={t('methodologies.requiredInputs')}
      actions={editable && (
          <Button
            size="xs"
            variant="default"
            onClick={() =>
              setEditing({ columnDefId: 0, severity: 'Block', hint: '', isNew: true })
            }
          >
            {t('methodologies.addRequiredInput')}
          </Button>
        )}
    >

      <AsyncBoundary<MethodologyRequiredInputDto[]>
        isPending={requiredInputs.isPending}
        error={requiredInputs.error}
        data={requiredInputs.data}
        isEmpty={(list) => list.length === 0}
        emptyTitle={t('methodologies.noRequiredInputs')}
        emptyHint={t('methodologies.noRequiredInputsHint')}
        skeleton="table"
        onRetry={() => void requiredInputs.refetch()}
      >
        {(list) => (
          <Table.ScrollContainer minWidth={560} type="native">
          <Table striped withTableBorder>
            <Table.Thead>
              <Table.Tr>
                <Table.Th>{t('methodologies.columnDefId')}</Table.Th>
                <Table.Th>{t('methodologies.severity')}</Table.Th>
                <Table.Th>{t('methodologies.hint')}</Table.Th>
                <Table.Th />
              </Table.Tr>
            </Table.Thead>
            <Table.Tbody>
              {list.map((requiredInput) => (
                <Table.Tr key={requiredInput.id}>
                  <Table.Td>
                    {/* ✎ fx-live-b88-meds AC-1: the UNATTACHED chip wraps under the name instead of being cut off. */}
                    <Group gap="xs" wrap="wrap">
                      <InputColumnLabel
                        code={requiredInput.columnCode ?? String(requiredInput.columnDefId)}
                        name={
                          localized(requiredInput.nameL10n) ||
                          (requiredInput.columnCode == null ? undefined : inputNames.get(requiredInput.columnCode))
                        }
                      />
                      {/* ⛔ UI audit, lane 5 (`Q-337`): a deactivated binding
                          left the requirement with NO hint that it is stuck —
                          the row kept showing `Column: X, Severity: Block`
                          as if all were well, and kept blocking the saving
                          of data for a column the methodology no longer writes. */}
                      {/* ⚠ `Hint` with `focusable`, not `Tooltip`: the badge is not in
                          the tab order, and `Tooltip` showed the explanation
                          only to the mouse — from the keyboard it was never visible. */}
                      {!requiredInput.hasActiveBinding && (
                        <Hint label={t('methodologies.requiredInputUnattachedHint')} focusable>
                          <Badge size="xs" color="statusWarning" variant="outline">
                            {t('methodologies.requiredInputUnattached')}
                          </Badge>
                        </Hint>
                      )}
                    </Group>
                  </Table.Td>
                  <Table.Td>
                    {severityLabel(requiredInput.severity)}
                  </Table.Td>
                  <Table.Td>
                    <Text size="sm" c="dimmed">
                      {requiredInput.hintL10n?.['en'] ?? '—'}
                    </Text>
                  </Table.Td>
                  <Table.Td>
                    {editable && (
                      <Button
                        size="xs"
                        variant="subtle"
                        onClick={() =>
                          setEditing({
                            columnDefId: requiredInput.columnDefId,
                            columnLabel: savedColumnLabel(requiredInput.columnDefId, requiredInput.columnCode),
                            severity: requiredInput.severity,
                            hint: requiredInput.hintL10n?.['en'] ?? '',
                            isNew: false,
                          })
                        }
                      >
                        {t('methodologies.editFormula')}
                      </Button>
                    )}
                    {editable && (
                      <Button
                        size="xs"
                        variant="subtle"
                        color="statusError"
                        onClick={() => setRemoving(requiredInput)}
                      >
                        {t('methodologies.requiredInputRemove')}
                      </Button>
                    )}
                  </Table.Td>
                </Table.Tr>
              ))}
            </Table.Tbody>
          </Table>
          </Table.ScrollContainer>
        )}
      </AsyncBoundary>

      <DerivedInputsTable methodologyId={methodologyId} versionId={versionId} />

      {/* ⛔ Closing without a button (cross, Esc) is a cancellation: there is no request. */}
      <Modal
        opened={removing !== null}
        onClose={() => setRemoving(null)}
        title={t('methodologies.requiredInputRemoveTitle')}
      >
        <Text size="sm" mb="md">
          {t('methodologies.requiredInputRemoveText', {
            column: removing === null ? '' : String(removing.columnCode ?? removing.columnDefId),
          })}
        </Text>
        <Group justify="flex-end" gap="xs">
          <Button variant="default" onClick={() => setRemoving(null)}>
            {t('common.cancel')}
          </Button>
          <Button
            color="statusError"
            loading={removeLoading}
            onClick={() => {
              // ⛔ B149: the button of a closed dialog (~200 ms in the DOM) must not send a request.
              if (removing === null || remove.isPending) return;
              remove.mutate(removing);
            }}
          >
            {t('methodologies.requiredInputRemove')}
          </Button>
        </Group>
      </Modal>

      <ResizableModal
        sizeKey="methodology.requiredInput"
        opened={editing !== null}
        onClose={() => setEditing(null)}
        title={t('methodologies.requiredInputs')}
      >
        {editing !== null && (
          <Stack gap="sm">
            {/* ⛔ Directive "column search by name instead of a bare
                ColumnDefId": the administrator no longer has to remember
                the internal identifier — selection by name or code,
                the same technique as the reference selection in `ColumnEditor.tsx`. */}
            {/* ⛔ A search failure made the list empty, and a search by name
                answered "nothing found" to ANY query. A person
                reads this as a fact ("there is no such column in the templates") and goes
                to check whether the template version is published, instead of
                retrying the request. */}
            <ColumnDefPicker
              label={t('methodologies.columnDefId')}
              description={t('methodologies.requiredInputColumnHint')}
              disabled={!editing.isNew}
              value={editing.columnDefId}
              currentLabel={editing.columnLabel}
              onChange={(columnDefId) => setEditing({ ...editing, columnDefId })}
            />

            <Select
              label={t('methodologies.severity')}
              description={t('methodologies.severityHint')}
              data={[
                { value: 'Block', label: t('methodologies.severityBlock') },
                { value: 'Warn', label: t('methodologies.severityWarn') },
                { value: 'Optional', label: t('methodologies.severityOptional') },
              ]}
              value={editing.severity}
              allowDeselect={false}
              onChange={(value) =>
                setEditing({
                  ...editing,
                  severity: value === 'Warn' || value === 'Optional' ? value : 'Block',
                })
              }
            />

            <Textarea
              label={t('methodologies.hint')}
              description={t('methodologies.hintHint')}
              value={editing.hint}
              minRows={2}
              autosize
              onChange={(event) => setEditing({ ...editing, hint: event.currentTarget.value })}
            />

            <Button
              disabled={editing.columnDefId <= 0}
              loading={saveLoading}
              onClick={() => {
                if (save.isPending) return;
                save.mutate(editing);
              }}
            >
              {t('methodologies.save')}
            </Button>
          </Stack>
        )}
      </ResizableModal>
    </MethodologySection>
  );
}

/** The binding currently being edited. */
interface BindingDraft {
  readonly columnDefId: number;
  /** Label of the saved column for selection (L9-40); a new row has none. */
  readonly columnLabel?: string;
  readonly outputCode: string;
  readonly matchJson: string;
  readonly isActive: boolean;
  readonly isNew: boolean;
}

/** Rows drawn at first and added while scrolling. */
const BindingsPortion = 100;

/** Bindings with the text in what the row shows: table, column, output or condition; the case does not matter. */
function bindingsWith(list: readonly CalculationBindingDto[], text: string): readonly CalculationBindingDto[] {
  const wanted = text.trim().toLowerCase();
  if (wanted === '') return list;

  return list.filter((binding) =>
    [binding.tableCode ?? binding.tableDefId, binding.columnCode ?? binding.columnDefId, binding.outputCode, binding.matchJson].some((value) =>
      String(value).toLowerCase().includes(wanted),
    ),
  );
}

/** The search above the list: with thousands of bindings the wanted one may stand at the very end. */
function SearchableBindings({
  list,
  editable,
  onEdit,
}: {
  readonly list: readonly CalculationBindingDto[];
  readonly editable: boolean;
  readonly onEdit: (binding: CalculationBindingDto) => void;
}): JSX.Element {
  const [text, setText] = useState('');
  const applied = useDeferredValue(text);
  const found = useMemo(() => bindingsWith(list, applied), [list, applied]);
  const input = useRef<HTMLInputElement | null>(null);

  return (
    <>
      <Group gap="xs" align="flex-end">
        <TextInput
          ref={input}
          type="search"
          size="xs"
          style={{ flex: 1 }}
          label={t('methodologies.bindingSearch')}
          value={text}
          onChange={(event) => setText(event.currentTarget.value)}
        />
        {text !== '' && (
          <Button
            size="xs"
            variant="default"
            onClick={() => {
              setText('');
              input.current?.focus();
            }}
          >
            {t('methodologies.bindingSearchClear')}
          </Button>
        )}
      </Group>
      {found.length === 0 ? (
        <Text size="sm" c="dimmed" role="status">
          {t('methodologies.bindingSearchNone', { count: list.length, text: applied.trim() })}
        </Text>
      ) : (
        // A new search starts from its first rows.
        <BindingsTable
          key={applied}
          list={found}
          found={applied.trim() === '' ? undefined : t('methodologies.bindingSearchFound', { found: found.length, count: list.length })}
          editable={editable}
          onEdit={onEdit}
        />
      )}
    </>
  );
}

/**
 * Rows of the bindings list. A methodology collects thousands of bindings (every template version keeps its own copies), so
 * they are drawn in portions; the footer says how many there are. Above `MaxAutoRows` one press adds that many rows: the
 * bindings of the current template version have the largest column ids and stand at the end.
 */
function BindingsTable({
  list,
  found,
  editable,
  onEdit,
}: {
  readonly list: readonly CalculationBindingDto[];
  /** How many bindings the search has found; without a search - nothing. */
  readonly found: string | undefined;
  readonly editable: boolean;
  readonly onEdit: (binding: CalculationBindingDto) => void;
}): JSX.Element {
  const [limit, setLimit] = useState(BindingsPortion);
  const shown = Math.min(limit, list.length);
  const fetchNextPage = useCallback((): Promise<void> => {
    setLimit((value) => value + (value >= MaxAutoRows ? MaxAutoRows : BindingsPortion));
    return Promise.resolve();
  }, []);
  const pager = useMemo<InfinitePager>(
    () => ({
      hasNextPage: shown < list.length,
      isFetching: false,
      isFetchingNextPage: false,
      isFetchNextPageError: false,
      error: null,
      fetchNextPage,
    }),
    [shown, list.length, fetchNextPage],
  );

  return (
    <>
      <Table striped withTableBorder>
        <Table.Thead>
          <Table.Tr>
            <Table.Th>{t('methodologies.tableDefId')}</Table.Th>
            <Table.Th>{t('methodologies.columnDefId')}</Table.Th>
            <Table.Th>{t('methodologies.outputCode')}</Table.Th>
            <Table.Th>{t('methodologies.matchJson')}</Table.Th>
            <Table.Th>{t('methodologies.active')}</Table.Th>
            <Table.Th />
          </Table.Tr>
        </Table.Thead>
        <Table.Tbody>
          {list.slice(0, shown).map((binding) => (
            <Table.Tr key={binding.id}>
              {/* ⚠ F-21: table and column by codes, not "193 / 6017";
                  the identifier remains only as a fallback. */}
              <Table.Td>{binding.tableCode ?? binding.tableDefId}</Table.Td>
              <Table.Td>{binding.columnCode ?? binding.columnDefId}</Table.Td>
              <Table.Td>{binding.outputCode}</Table.Td>
              <Table.Td>
                <Text size="sm" ff="monospace">
                  {binding.matchJson}
                </Text>
              </Table.Td>
              <Table.Td>{binding.isActive ? '✓' : '—'}</Table.Td>
              <Table.Td>
                {editable && (
                  <Button
                    size="xs"
                    variant="subtle"
                    onClick={() => onEdit(binding)}
                  >
                    {t('methodologies.editFormula')}
                  </Button>
                )}
              </Table.Td>
            </Table.Tr>
          ))}
        </Table.Tbody>
      </Table>
      <InfiniteListFooter pager={pager} shown={shown} total={list.length} found={found} />
    </>
  );
}

/**
 * Bindings of a methodology to document columns (`D-69`).
 *
 * ⛔ The main missing link: without a binding, a document recalculation completes
 * successfully and calculates **nothing** — the scheduler takes methodologies exactly from here, and
 * an empty set of bindings is not an error.
 *
 * ⚠ The panel is on the VERSION screen, although the binding belongs to the methodology: it is here that
 * a person sees the output codes being bound to, and a separate screen would force
 * keeping them in one's head.
 */
export function MethodologyBindingsPanel({
  methodologyId,
  editable,
}: {
  readonly methodologyId: number;
  readonly editable: boolean;
}): JSX.Element {
  const queryClient = useQueryClient();
  const [editing, setEditing] = useState<BindingDraft | null>(null);

  const bindings = useQuery({
    queryKey: queryKeys.methodologies.bindings(methodologyId),
    queryFn: () => calculationBindings(methodologyId),
  });

  const save = useMutation({
    mutationFn: (draft: BindingDraft) =>
      saveCalculationBinding(methodologyId, draft.columnDefId, draft.outputCode, {
        matchJson: draft.matchJson,
        isActive: draft.isActive,
      }),
    onSuccess: async () => {
      await queryClient.invalidateQueries({ queryKey: queryKeys.methodologies.bindings(methodologyId) });
      setEditing(null);
      showDone(t('methodologies.bindingSaved'));
    },
    onError: showApiError,
  });

  // ⚠ `FR-14.26`: the spinner on the button — only after 100 ms of the action, not from the first frame.
  const saveLoading = usePendingLoading(save.isPending);

  return (
    <MethodologySection
      sectionId="bindings"
      title={t('methodologies.bindings')}
      actions={editable && (
          <Button
            size="xs"
            variant="default"
            onClick={() =>
              setEditing({
                columnDefId: 0,
                outputCode: '',
                matchJson: '{}',
                isActive: true,
                isNew: true,
              })
            }
          >
            {t('methodologies.addBinding')}
          </Button>
        )}
    >

      <AsyncBoundary<CalculationBindingDto[]>
        isPending={bindings.isPending}
        error={bindings.error}
        data={bindings.data}
        isEmpty={(list) => list.length === 0}
        emptyTitle={t('methodologies.noBindings')}
        emptyHint={t('methodologies.noBindingsHint')}
        skeleton="table"
        onRetry={() => void bindings.refetch()}
      >
        {(list) => (
          <SearchableBindings
            key={methodologyId}
            list={list}
            editable={editable}
            onEdit={(binding) =>
              setEditing({
                columnDefId: binding.columnDefId,
                columnLabel: savedColumnLabel(binding.columnDefId, binding.columnCode, binding.tableCode),
                outputCode: binding.outputCode,
                matchJson: binding.matchJson,
                isActive: binding.isActive,
                isNew: false,
              })
            }
          />
        )}
      </AsyncBoundary>

      <ResizableModal
        sizeKey="methodology.binding"
        opened={editing !== null}
        onClose={() => setEditing(null)}
        title={t('methodologies.bindings')}
      >
        {editing !== null && (
          <Stack gap="sm">
            {/* ⛔ Directive "column search by name instead of a bare
                ColumnDefId": the same technique as the reference selection in
                `ColumnEditor.tsx` — a search across all versions, because
                the binding is not limited to ONE table. */}
            {/* ⛔ The same request, the same cost as in the mandatory inputs — and
                that is why both consumers were fixed together: fixing one
                would have left the other screen with the same silent
                emptiness. */}
            <ColumnDefPicker
              label={t('methodologies.columnDefId')}
              description={t('methodologies.columnDefIdHint')}
              disabled={!editing.isNew}
              value={editing.columnDefId}
              currentLabel={editing.columnLabel}
              onChange={(columnDefId) => setEditing({ ...editing, columnDefId })}
            />

            <TextInput
              label={t('methodologies.outputCode')}
              description={t('methodologies.outputCodeBindingHint')}
              value={editing.outputCode}
              disabled={!editing.isNew}
              onChange={(event) => setEditing({ ...editing, outputCode: event.currentTarget.value })}
            />

            <Textarea
              label={t('methodologies.matchJson')}
              description={t('methodologies.bindingMatchHint')}
              value={editing.matchJson}
              minRows={2}
              autosize
              onChange={(event) => setEditing({ ...editing, matchJson: event.currentTarget.value })}
            />

            <Checkbox
              label={t('methodologies.active')}
              checked={editing.isActive}
              onChange={(event) => setEditing({ ...editing, isActive: event.currentTarget.checked })}
            />

            <Button
              disabled={editing.outputCode.trim().length === 0 || editing.columnDefId <= 0}
              loading={saveLoading}
              onClick={() => {
                if (save.isPending) return;
                save.mutate(editing);
              }}
            >
              {t('methodologies.save')}
            </Button>
          </Stack>
        )}
      </ResizableModal>
    </MethodologySection>
  );
}

/**
 * Calculation modes of a draft version (`FR-9.9`, `FR-16.11`, `FR-9.13`).
 *
 * ⛔ The form exists because otherwise `Strict` is IMPOSSIBLE to enable: the version
 * constructor sets `Legacy`, a clone carries over the source's mode, and there was no third
 * way. That is, the mode that distinguishes `null` from a silent zero on division by zero
 * (`FR-9.14`) was an unreachable state of the system.
 *
 * ⚠ Both first modes silently change ALL numbers of the version without changing any
 * formula — that is why they are mandatory in the publication diff (`D-78`).
 */
export function MethodologyModesForm({
  methodologyId,
  version,
  editable,
}: {
  readonly methodologyId: number;
  readonly version: MethodologyDraftVersionDto;
  readonly editable: boolean;
}): JSX.Element {
  const queryClient = useQueryClient();
  const [numericMode, setNumericMode] = useState(version.numericMode);
  const [calendarMode, setCalendarMode] = useState(version.calendarMode);
  const [traceLevel, setTraceLevel] = useState(version.traceLevel);
  const [loadedFor, setLoadedFor] = useState(version.id);

  /*
   * ⛔ Audit 2026-09-16 §10.5 (High, silent data corruption): this block did not exist,
   * and the local state was filled EXACTLY ONCE — with the initial value of
   * `useState` on mount. The component renders from the prop
   * `version = selected` of the same list (`MethodologyVersionsPage.tsx`), and
   * switching the version in the list CHANGES THE PROP without remounting the component: the
   * `Select`s kept the modes of the previous version, visually indistinguishable
   * from genuine ones. "Save modes" sent them to version B at the correct
   * address — i.e. it silently overwrote B's modes with A's values. The cost is named
   * by this file's own comments: the first two modes "silently change ALL
   * numbers of the version without changing any formula" (`FR-9.9`, `FR-16.11`).
   *
   * ⚠ Synchronization AT RENDER, not in `useEffect` — the same `loadedFor`
   * pattern already in `PresentationEditor.tsx` and
   * `RegistryEntryEditor.tsx`: an effect would give an extra render with the values of ANOTHER
   * version between the click and the synchronization, i.e. the same defect, just for one
   * frame.
   *
   * ⚠ The condition is precisely `version.id`, not a comparison of the modes themselves: otherwise
   * synchronization would wipe out the admin's own choice (they just changed a Select, and
   * the prop stayed old) on the parent's very first re-render.
   */
  if (loadedFor !== version.id) {
    setLoadedFor(version.id);
    setNumericMode(version.numericMode);
    setCalendarMode(version.calendarMode);
    setTraceLevel(version.traceLevel);
  }

  const save = useMutation({
    mutationFn: () =>
      saveMethodologyModes(methodologyId, version.id, { numericMode, calendarMode, traceLevel }),
    onSuccess: async () => {
      await queryClient.invalidateQueries({
        queryKey: queryKeys.methodologies.versionsOf(methodologyId),
      });
      showDone(t('methodologies.modesSaved'));
    },
    onError: showApiError,
  });

  // ⚠ `FR-14.26`: the spinner on the button — only after 100 ms of the action, not from the first frame.
  const saveLoading = usePendingLoading(save.isPending);

  return (
    <MethodologySection sectionId="modes" title={t('methodologies.modes')}>
      <Text size="sm" c="dimmed">
        {t('methodologies.modesHint')}
      </Text>

      <Group align="end" gap="sm">
        <Select
          label={t('methodologies.numericMode')}
          allowDeselect={false}
          disabled={!editable}
          value={numericMode}
          data={[
            { value: 'Legacy', label: numericModeLabel('Legacy') },
            { value: 'Strict', label: numericModeLabel('Strict') },
          ]}
          onChange={(value) => setNumericMode(value === 'Strict' ? 'Strict' : 'Legacy')}
        />

        <Select
          label={t('methodologies.calendarMode')}
          allowDeselect={false}
          disabled={!editable}
          value={calendarMode}
          data={[
            { value: 'Actual', label: calendarModeLabel('Actual') },
            { value: 'Fixed365', label: calendarModeLabel('Fixed365') },
            { value: 'Fixed360', label: calendarModeLabel('Fixed360') },
          ]}
          onChange={(value) =>
            setCalendarMode(value === 'Fixed365' ? 'Fixed365' : value === 'Fixed360' ? 'Fixed360' : 'Actual')
          }
        />

        <Select
          label={t('methodologies.traceLevel')}
          allowDeselect={false}
          disabled={!editable}
          value={traceLevel}
          data={[
            { value: 'Off', label: traceLevelLabel('Off') },
            { value: 'ErrorsOnly', label: traceLevelLabel('ErrorsOnly') },
            { value: 'Full', label: traceLevelLabel('Full') },
          ]}
          onChange={(value) =>
            setTraceLevel(value === 'Off' ? 'Off' : value === 'Full' ? 'Full' : 'ErrorsOnly')
          }
        />

        {editable && (
          <Button
            variant="default"
            loading={saveLoading}
            onClick={() => {
              if (save.isPending) return;
              save.mutate();
            }}
          >
            {t('methodologies.saveModes')}
          </Button>
        )}
      </Group>
    </MethodologySection>
  );
}
