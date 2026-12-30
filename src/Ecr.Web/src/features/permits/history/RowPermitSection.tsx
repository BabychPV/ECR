import { useState, type JSX } from 'react';
import { Button, Group, Text } from '@mantine/core';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { partsRefusalOf } from '@/features/grid/colourScope';
import { loadedSliceOf } from '@/features/grid/paging/pagedRows';
import { denyText } from '@/features/grid/permissions';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { isPermitTarget, useLookupTargetsSource } from '@/features/registries/lookupTargets';
import { formatDateTime } from '@/shared/format/datetime';
import { formatDecimal } from '@/shared/format/number';
import { t } from '@/shared/i18n';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { AddRowPermitForm } from './AddRowPermitForm';
import { cellKey, dayMonth, divideNumbers, dottedDate, permitGridMarksOf, splitUnitLabel, wholeTo, wireDecimal, type SplitCellMark } from './splitModel';
import { shownVersion } from './openedVersions';
import { rowDisplayName } from './rowName';
import { requestCellSplit } from './splitRequest';
import { usePermitHistory } from './usePermitHistory';
import { useUndoRowPermit } from './usePermitChanges';

/** What the Inspector knows of the cell under the cursor (a subset of `InspectedCell`). */
export interface RowPermitCell {
  readonly tableInstanceId: number;
  readonly periodKey: number;
  readonly rowKey: string;
  readonly rowLabel: string;
  readonly columnCode: string;
  readonly isCalculated: boolean;
  readonly isReadOnly: boolean;
  readonly value: string;
}

export interface RowPermitSectionProps {
  readonly documentId: number;
  readonly periodKey: number;
  readonly tableDefId: number;
  readonly sheetCopyId: number | null;
  readonly cell: RowPermitCell;
}

function shown(value: unknown): string {
  const text = wireDecimal(value);

  return text === null ? '—' : (formatDecimal(text) ?? text);
}

/** Whose a calculated number is now, and the word on the button that divides it. */
function calculatedText(mark: SplitCellMark): { note: string; action: string } {
  const month = splitUnitLabel(mark.month);
  if (mark.isSplit) return { note: t('permits.divide.divided', { month }), action: t('permits.divide.change') };
  if (!mark.outOfDate) return { note: t('permits.divide.why', { month, ...wholeTo(mark) }), action: t('permits.divide.open') };
  const { entered, number } = divideNumbers(mark);

  return {
    note: t('permits.divide.outOfDate', { month, entered: shown(entered), number: shown(number), ...wholeTo(mark) }),
    action: t('permits.divide.again'),
  };
}

/**
 * Feature (j) Inspector «Info» of a row with a permit:
 *  - the permit cell — the row's permit history (who added which permit, from when), «Undo last» and
 *    «Add permit from date…» (j1a/j1b);
 *  - a month cell shared by two permits — the total and the parts, «Edit parts» opens the split dialog (j2);
 *  - F200: a calculated number of a shared month — whose it is, its parts, «Divide between permits»;
 *  - a number of a methodology that cannot be divided — why, and what to do.
 */
export function RowPermitSection({ documentId, periodKey, tableDefId, sheetCopyId, cell }: RowPermitSectionProps): JSX.Element | null {
  const queryClient = useQueryClient();
  // ✎ Paging (DESIGN §6 R2): column type from the frame, the row (name) from what is loaded.
  const slice = loadedSliceOf(queryClient, { tableInstanceId: cell.tableInstanceId, periodKey });
  const column = slice?.columns.find((candidate) => candidate.code === cell.columnCode);
  const isLookup = column?.dataType === 'Lookup' && column.lookupRegistryDefId !== null;
  const targets = useQuery({ ...useLookupTargetsSource(documentId).query, enabled: isLookup });
  const registry = isLookup ? targets.data?.find((candidate) => candidate.id === column.lookupRegistryDefId) : undefined;
  const isPermitColumn = registry !== undefined && isPermitTarget(registry);

  const history = usePermitHistory(documentId, periodKey);
  const marks = permitGridMarksOf(history.data, tableDefId, sheetCopyId);
  const row = marks.rows.get(cell.rowKey);
  // Never the hex row key in our texts: the row's label, else «row N · permit» (fresh eyes 09.11).
  const rowName = rowDisplayName(slice, cell.rowKey, row?.permits[0]?.permit);
  const mark = marks.cells.get(cellKey(cell.rowKey, cell.columnCode)) ?? marks.calculated.get(cellKey(cell.rowKey, cell.columnCode));

  const undo = useUndoRowPermit(documentId, periodKey);
  const undoLoading = usePendingLoading(undo.isPending);
  const [adding, setAdding] = useState(false);
  const [added, setAdded] = useState<string | null>(null);

  const splitTarget = {
    documentId,
    periodKey,
    tableInstanceId: cell.tableInstanceId,
    tableDefId,
    sheetCopyId,
    rowKey: cell.rowKey,
    columnCode: cell.columnCode,
  };

  if (mark !== undefined) {
    const parts = mark.month.parts;
    // Ship 2 (jh2): the row has no permit column of its own — its month is shared because the HEADER permit changed.
    const fromHeader = row?.permitSource === 'header';
    const divided = mark.isCalculated ? calculatedText(mark) : null;
    // F07: said before the parts are typed, not after.
    const refusal = divided === null ? null : partsRefusalOf(slice, cell.rowKey, cell.columnCode);

    return (
      <section className="ecr-insp-permit" aria-label={t('permits.history.splitSection')} data-permit-split-info="">
        <h3 className="ecr-insp-group">
          <span>{t('permits.history.splitSection')}</span>
        </h3>
        <Text size="sm">{t('permits.history.total', { total: shown(mark.cell?.total) })}</Text>
        {parts.map((part, index) => (
          <Text size="sm" key={part.partNo} data-permit-part={part.partNo}>
            {`${String.fromCharCode(64 + part.partNo)}: ${shown(mark.cell?.parts[index])} · ${part.permit} · ${dayMonth(part.dayFrom)}–${dayMonth(part.dayTo)}`}
          </Text>
        ))}
        {fromHeader && (
          <Text size="xs" data-permit-from-header="">
            {t('permits.header.fromHeader', { permits: (row?.permits ?? []).map((item) => item.permit).join(' → ') })}
          </Text>
        )}
        <Text size="xs" c="dimmed">
          {/* F06: a number put by hand in place of a formula is asked for as an entered one: without its parts the sheet isn't submitted. */}
          {divided !== null && !mark.needsSplit
            ? divided.note
            : mark.needsSplit
              ? t(fromHeader ? 'permits.header.splitNeeded' : 'permits.history.splitNeeded')
              : t('permits.history.splitWhy')}
        </Text>
        {refusal !== null && (
          <Text size="xs" mt="xs" data-permit-split-denied="">
            {denyText(refusal) ?? t('permits.divide.noRight')}
          </Text>
        )}
        {/* The number of a calculated cell is read-only, its parts are not: who may not change them sees the button closed, with the reason. */}
        {(divided !== null || !cell.isReadOnly) && (
          <Button size="xs" variant="default" mt="xs" disabled={refusal !== null} data-permit-split-open="" onClick={() => requestCellSplit(splitTarget)}>
            {divided?.action ?? t('permits.history.editParts')}
          </Button>
        )}
      </section>
    );
  }

  // Only a number the server says cannot be divided; every other calculated number has its button above.
  const whole = marks.whole.get(cellKey(cell.rowKey, cell.columnCode));
  if (whole !== undefined) {
    return (
      <Text size="xs" c="dimmed" p="sm" data-permit-calculated-note="">
        {t(whole)}
      </Text>
    );
  }

  // The server left out what the reader may not see: an empty cell must not read as «no history».
  const hiddenNote = history.data?.hasHidden === true && (
    <Text size="xs" c="dimmed" p="sm" data-permit-hidden="">
      {t('permits.history.hiddenCells')}
    </Text>
  );
  if (cell.value.length === 0 && (isPermitColumn || row !== undefined)) return hiddenNote || null;
  if (!isPermitColumn || cell.value.length === 0) return null;

  const currentEntryId = Number(cell.value);
  const canUndo = row !== undefined && row.permits.some((item) => item.segmentId !== null);

  return (
    <section className="ecr-insp-permit" aria-label={t('permits.history.title')} data-permit-history="">
      {row !== undefined && (
        <>
          <h3 className="ecr-insp-group">
            <span>{t('permits.history.title')}</span>
          </h3>
          <ul className="ecr-insp-permit-list">
            {row.permits.map((item) => (
              <li key={`${String(item.registryEntryId)}:${item.from ?? ''}`} data-permit-history-item="">
                <Text size="sm" ff="monospace">
                  {item.permit}
                </Text>
                <Text size="xs" c="dimmed">
                  {item.from === null
                    ? t('permits.history.until', { until: item.until === null ? '—' : dottedDate(item.until) })
                    : t('permits.history.from', { from: dottedDate(item.from) })}
                  {item.addedBy !== null && item.addedAt !== null
                    ? ` · ${t('permits.history.addedBy', { user: item.addedBy, time: formatDateTime(new Date(item.addedAt)) })}`
                    : ''}
                </Text>
              </li>
            ))}
          </ul>
        </>
      )}
      {hiddenNote}

      {added !== null && (
        <Text size="xs" role="status" data-permit-added="">
          {added.endsWith('-01')
            ? t('permits.history.addedWhole', { date: dottedDate(added), row: rowName })
            : t('permits.history.added', { date: dottedDate(added), row: rowName })}
        </Text>
      )}
      <ErrorAlert error={undo.error} />

      {!cell.isReadOnly && registry !== undefined && (
        adding ? (
          <AddRowPermitForm
            documentId={documentId}
            periodKey={periodKey}
            target={{ kind: 'row', tableInstanceId: cell.tableInstanceId, rowKey: cell.rowKey, columnCode: cell.columnCode }}
            registryCode={registry.code}
            currentEntryId={Number.isFinite(currentEntryId) ? currentEntryId : null}
            templateVersionId={slice?.templateVersionId}
            onDone={(date) => {
              setAdding(false);
              setAdded(date);
            }}
            onCancel={() => setAdding(false)}
          />
        ) : (
          <Group gap="xs" mt="xs">
            <Button size="xs" variant="default" data-permit-add-open="" onClick={() => setAdding(true)}>
              {t('permits.history.add')}
            </Button>
            {canUndo && (
              <Button
                size="xs"
                variant="subtle"
                loading={undoLoading}
                data-permit-undo=""
                onClick={() => {
                  setAdded(null);
                  undo.mutate({
                    tableInstanceId: cell.tableInstanceId, rowKey: cell.rowKey, columnCode: cell.columnCode, ...shownVersion(slice?.templateVersionId),
                  });
                }}
              >
                {t('permits.history.undo')}
              </Button>
            )}
          </Group>
        )
      )}
    </section>
  );
}
