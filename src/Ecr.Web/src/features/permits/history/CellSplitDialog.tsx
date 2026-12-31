import { useState, type JSX } from 'react';
import { Alert, Button, Group, Modal, Stack, Text, TextInput } from '@mantine/core';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import type { PendingEdit } from '@/features/grid/cellPatchRequest';
import { decimalTextOf } from '@/features/grid/rounding';
import { formatDecimal } from '@/shared/format/number';
import { t } from '@/shared/i18n';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import {
  addDecimals,
  dayCount,
  dayMonth,
  divideNumbers,
  dottedDate,
  initialParts,
  leftToDivide,
  shortDecimal,
  splitUnitLabel,
  totalOfParts,
  wholeTo,
  wireDecimal,
  type SplitCellMark,
} from './splitModel';
import { changedSince, seenNow, storedParts, type SeenCell } from './splitConflict';
import { SplitConflictNotice } from './SplitConflictNotice';
import { useOpenedVersions } from './openedVersions';
import type { SplitTarget } from './splitRequest';
import { useSaveCellSplits } from './usePermitChanges';

export interface CellSplitDialogProps {
  readonly target: SplitTarget;
  /** The split cell; `null` — the history has no split for it (nothing to split, or still loading). */
  readonly mark: SplitCellMark | null;
  readonly historyPending: boolean;
  readonly rowLabel: string;
  readonly unit: string | null;
  /** The row version the grid holds (as `PATCH …/cells`); `null` — the row is not read yet, Save waits for it. */
  readonly baseVersion: string | null;
  /** F381: version of the columns of the table under the window, as the page shows it now. */
  readonly templateVersionId?: number | null | undefined;
  /** The raw month value the grid holds: the sum of the parts replaces it (as `expected` of `PATCH …/cells`). */
  readonly seen: unknown;
  /** The one number typed into the ordinary field of this month and refused by the server: it is not lost, part A starts with it. */
  readonly refused?: PendingEdit | null;
  /** Ship 2: the row relies on the document header permit (no permit column of its own). */
  readonly fromHeader?: boolean;
  /** The row could not be read. */
  readonly readError?: unknown;
  readonly onClose: () => void;
}

const PartLetters = 'ABCDEFGH';

function letterOf(partNo: number): string {
  return PartLetters[partNo - 1] ?? String(partNo);
}

function shown(value: string): string {
  return formatDecimal(value) ?? value;
}

/**
 * Feature (j) j2dialog: «Split February 2026 — Sea Water Intake».
 *
 * One line says why there are parts (the permit changed on …); one input per permit with its days and unit; part A
 * starts with the old single value when the month was not split yet; the total A + B updates live. ⛔ ECR never divides
 * the value by days — nothing here computes a part. Save sends the parts (a part may stay empty: partial save).
 *
 * F200: the parts of a CALCULATED number do not make the total, they have to give it. It starts with empty parts, says what is
 * left, puts the rest into the last empty part when asked, and is saved only when nothing is left - or when all the parts
 * were emptied, which removes the division.
 */
export function CellSplitDialog({ target, mark, historyPending, rowLabel, unit, baseVersion, templateVersionId, seen, refused = null, fromHeader = false, readError = null, onClose }: CellSplitDialogProps): JSX.Element {
  const save = useSaveCellSplits(target.documentId);
  const saveLoading = usePendingLoading(save.isPending);
  const versions = useOpenedVersions(new Map([[target.tableInstanceId, templateVersionId]]));
  // What was typed, with the values the dialog showed when the typing began.
  const [typed, setTyped] = useState<{ readonly texts: readonly string[]; readonly seen: SeenCell } | null>(null);

  const parts = mark?.month.parts ?? [];
  const refusedNumber = mark === null || mark.isCalculated ? null : shortDecimal(wireDecimal(refused?.value));
  const undividedYet = mark !== null && (mark.cell?.parts ?? []).every((part) => part === null);
  const saved = mark === null ? [] : initialParts(mark);
  const initial = refusedNumber !== null && undividedYet ? saved.map((value, index) => (index === 0 ? refusedNumber : value)) : saved;
  const values = typed?.texts ?? initial.map((value) => (value === null ? '' : value));
  const parsed = values.map((text) => (text.trim().length === 0 ? null : decimalTextOf(text)));
  const invalid = values.map((text, index) => text.trim().length > 0 && parsed[index] === null);
  const total = totalOfParts(parsed);
  const isCalculated = mark?.isCalculated === true;
  const number = isCalculated ? shortDecimal(wireDecimal(mark?.cell?.total)) : null;
  const left = invalid.some(Boolean) ? null : leftToDivide(number, parsed);
  const allEmpty = parsed.every((part) => part === null);
  const hadParts = isCalculated && (mark?.cell?.parts ?? []).some((part) => part !== null);
  // A calculated number is divided as a whole or not at all.
  const undivided = isCalculated && !(allEmpty ? hadParts : total !== null && left === '0');
  // «The rest» goes into the last empty part; with none empty, into the last one.
  const restAt = parsed.lastIndexOf(null) === -1 ? parts.length - 1 : parsed.lastIndexOf(null);
  const restPermit = parts[restAt]?.permit ?? '';
  // A row on a page that was never loaded: until it is read there is no version and no value to save over.
  const unread = baseVersion === null;
  const now = seenNow(mark?.cell ?? null, unread ? null : { value: seen ?? null });
  const shownThen = typed?.seen ?? now;
  // An own save also changes the history, just before the dialog closes: not somebody else's.
  const conflict = !save.isPending && !save.isSuccess && changedSince(shownThen.cell, now.cell, parts.length);

  const monthLabel = mark === null ? '' : splitUnitLabel(mark.month);
  const changedOn = parts[1]?.dayFrom;
  const wasSingle = mark !== null && !mark.isSplit && undividedYet && refusedNumber === null ? initial[0] : null;

  const submit = (): void => {
    // ⛔ B149 (KIT §6.9): the spinner turns on only after 100 ms — the second submit sent a second PUT.
    if (save.isPending || mark === null || unread || conflict || undivided || invalid.some(Boolean)) return;
    save.mutate(
      {
        body: {
          periodKey: target.periodKey,
          items: [
            {
              tableInstanceId: target.tableInstanceId,
              rowKey: target.rowKey,
              columnCode: target.columnCode,
              baseVersion: baseVersion ?? '',
              parts: parsed,
              expected: { value: (shownThen.total ?? now.total)?.value ?? null },
              expectedParts: [...storedParts(shownThen.cell, parts.length)],
              ...versions.of(target.tableInstanceId),
            },
          ],
        },
        named: refused === null || refusedNumber === null ? null : { tableInstanceId: target.tableInstanceId, edit: refused },
      },
      { onSuccess: onClose, onError: versions.onRefused },
    );
  };

  const putRest = (): void => {
    const rest = leftToDivide(number, parsed.map((part, index) => (index === restAt ? null : part)));
    if (rest === null) return;
    const next = [...values];
    next[restAt] = rest;
    setTyped({ texts: next, seen: shownThen });
    if (save.error !== null) save.reset();
  };

  return (
    <Modal
      opened
      onClose={onClose}
      title={mark === null ? t('permits.split.titleEmpty') : t('permits.split.title', { month: monthLabel, row: rowLabel })}
      data-split-dialog=""
    >
      {mark === null ? (
        <Text size="sm" role="status">
          {historyPending ? t('permits.split.loading') : t('permits.split.nothing')}
        </Text>
      ) : (
        <form
          onSubmit={(event) => {
            event.preventDefault();
            submit();
          }}
        >
          <Stack gap="sm">
            {changedOn !== undefined && (
              <Alert color="blue" variant="light" data-split-why="">
                {t(fromHeader ? 'permits.header.splitWhy' : 'permits.split.why', { date: dottedDate(changedOn), month: monthLabel })}
              </Alert>
            )}
            {isCalculated && (
              <Text size="sm" fw={600} data-divide-number="">
                {t('permits.divide.number', { value: number === null ? '—' : shown(number) })}
              </Text>
            )}
            {mark.outOfDate && (
              <Alert color="statusWarning" variant="light" data-divide-out-of-date="">
                {t('permits.divide.outOfDate', {
                  month: monthLabel,
                  entered: shown(divideNumbers(mark).entered),
                  number: shown(divideNumbers(mark).number),
                  ...wholeTo(mark),
                })}
              </Alert>
            )}
            {parts.map((part, index) => (
              <TextInput
                key={part.partNo}
                label={`${t('permits.split.part', { part: letterOf(part.partNo) })} · ${part.permit}`}
                description={t('permits.split.partDays', {
                  days: `${dayMonth(part.dayFrom)}–${dottedDate(part.dayTo)}`,
                  count: dayCount(part.dayFrom, part.dayTo),
                })}
                inputMode="decimal"
                value={values[index] ?? ''}
                onChange={(event) => {
                  const next = [...values];
                  next[index] = event.currentTarget.value;
                  setTyped({ texts: next, seen: shownThen });
                  if (save.error !== null) save.reset();
                }}
                rightSection={unit === null ? undefined : <Text size="xs" c="dimmed">{unit}</Text>}
                rightSectionWidth={unit === null ? undefined : 90}
                error={invalid[index] === true ? t('permits.split.notNumber') : undefined}
                data-autofocus={index === 0 ? true : undefined}
                data-split-part={part.partNo}
              />
            ))}
            {refusedNumber !== null && (
              <Text size="xs" c="dimmed" data-split-typed="">
                {t('permits.split.typed', { value: shown(refusedNumber) })}
              </Text>
            )}
            {wasSingle !== null && wasSingle !== undefined && (
              <Text size="xs" c="dimmed" data-split-was="">
                {t('permits.split.was', { value: shown(wasSingle) })}
              </Text>
            )}
            {isCalculated && left !== null && left !== '0' && !allEmpty && (
              <Group gap="xs" role="status" aria-live="polite">
                <Text size="sm" data-divide-difference="">
                  {t('permits.divide.difference', {
                    entered: shown(addDecimals(parsed.map((part) => part ?? '0'))),
                    number: shown(number ?? '0'),
                    difference: shown(left),
                  })}
                </Text>
                <Button size="xs" variant="default" onClick={putRest}>
                  {t('permits.divide.rest', { permit: restPermit })}
                </Button>
              </Group>
            )}
            {isCalculated && allEmpty && hadParts && (
              <Text size="sm" role="status" data-divide-removed="">{t('permits.divide.removed', { permit: wholeTo(mark).permit })}</Text>
            )}
            <Text size="sm" fw={600} role="status" aria-live="polite" data-split-total="">
              {total === null
                ? t('permits.split.totalPending', { month: monthLabel })
                : t('permits.split.total', {
                    month: monthLabel,
                    parts: parsed.map((value) => shown(value ?? '0')).join(' + '),
                    total: shown(total),
                    unit: unit ?? '',
                  })}
            </Text>
            {conflict ? (
              <SplitConflictNotice
                saved={now.cell}
                mine={parsed}
                onTakeSaved={() => {
                  setTyped(null);
                  save.reset();
                }}
                onKeepMine={() => {
                  setTyped({ texts: values, seen: now });
                  save.reset();
                }}
              />
            ) : (
              <ErrorAlert error={save.error ?? (unread ? readError : null)} />
            )}
            <Text size="xs" c="dimmed" data-split-note="">
              {isCalculated ? t('permits.divide.exact') : `${t('permits.split.ownLimit')} ${t('permits.split.limitsOnTotal')}`}
            </Text>
            <Group justify="flex-end">
              <Button variant="default" onClick={onClose}>
                {t('common.cancel')}
              </Button>
              <Button type="submit" loading={saveLoading} disabled={unread || conflict || undivided || invalid.some(Boolean)}>
                {t('permits.split.save')}
              </Button>
            </Group>
          </Stack>
        </form>
      )}
    </Modal>
  );
}
