import { memo, type JSX, type ReactNode } from 'react';
import { Badge, Box, Group, Table, Text, VisuallyHidden } from '@mantine/core';
import type { CellChangePage } from '@/api/types';
import { cellAuthorHint, cellAuthorName } from '@/features/audit/authorOptions';
import { DefaultAuditSort, type AuditSort } from '@/features/audit/api';
import { SortableTh } from '@/features/audit/SortableTh';
import { decimalDelta } from '@/features/audit/changeDelta';
import { NumericTypes, auditValueText, rowText } from '@/features/audit/auditValue';
import { cellChangeReasonText } from '@/features/audit/cellChangeReason';
import { AuditChangedAt } from '@/features/audit/AuditChangedAt';
import { TwoLine } from '@/shared/ui/TwoLine';
import { t } from '@/shared/i18n';
import { localized } from '@/shared/i18n/localized';
import { formatDecimal, formatPeriodKey } from '@/shared/format';
import './auditTable.css';

/**
 * Cell change journal table in the mockup form (`UI-38`, `docs/design/hybrid/screens-ops.js`
 * `/admin/audit`, «Data changes» tab): WHEN · WHO · DOCUMENT · CELL · WAS → BECOMES · ORIGIN · LATE.
 *
 * ⚠ The journal reads as a history, not a dump: the old value is struck through, the new one is next to it after an arrow,
 * for a number — a signed Δ (`screen-document.js`, the «Δ» column); the first value of a cell is marked «new».
 * The source — as an icon AND a word (an icon alone is read neither by a newcomer's eye nor by a screen reader).
 *
 * ⛔ A screen reader does not announce strikethrough, so «Was»/«Becomes» sit in text hidden from the eye:
 * otherwise «12 15» in a cell cannot be told from «15 12».
 */

export type CellChange = CellChangePage['items'][number];

export { auditValueText, rowText };

/**
 * Δ for display: signed with «+» for growth, in the interface language; `null` — not a number or there is no «was».
 * A zero difference is shown too («0»): an overwritten identical value is a fact, and the journal records it.
 */
export function auditDeltaText(change: Pick<CellChange, 'oldValue' | 'newValue' | 'columnDataType'>): string | null {
  const type = change.columnDataType;
  if (type === null || type === undefined || !NumericTypes.includes(type)) return null;

  const delta = decimalDelta(change.oldValue, change.newValue);
  if (delta === null) return null;

  const shown = formatDecimal(delta) ?? delta;

  return delta.startsWith('-') || delta === '0' ? shown : `+${shown}`;
}

/** Document: human name → business key → number (the document no longer exists). */
function documentText(change: CellChange): string {
  const name = localized(change.documentNameL10n);

  if (name.length > 0) return name;
  if (change.documentBusinessKey !== null && change.documentBusinessKey !== undefined) {
    return change.documentBusinessKey;
  }

  return t('audit.documentGone', { id: change.documentId });
}

/** Column: heading in the interface language, code next to it; with no record — the number. */
function columnText(change: CellChange): string {
  const header = localized(change.columnHeaderL10n);
  const code = change.columnCode ?? null;

  if (header.length > 0) return code === null ? header : `${header} (${code})`;

  return code ?? t('audit.columnGone', { id: change.columnDefId });
}

/** Change origin: icon + mockup word (`ORIGIN_LABEL`/`ORIGIN_ICON`). */
const OriginIcons: Readonly<Record<string, string>> = {
  UserEdit: 'M4 20l4-1L19 8l-3-3L5 16z',
  // ✎ D-442: approver's edit — a pencil with a check mark: the same human edit, marked by the approval.
  ApproverEdit: 'M4 20l4-1L15 8l-3-3L1 16zM14 18l2.5 2.5L21 16',
  Import: 'M12 16V4M7 9l5-5 5 5M4 20h16',
  // ✎ AN-114: an import that deliberately overwrote a later edit by someone else — the same
  // import arrow, the catalog name says the rest.
  ImportOverwrite: 'M12 16V4M7 9l5-5 5 5M4 20h16',
  // Written by the system: a value from a data source - an arrow into a tray; a value from a permit - a sheet with lines.
  Integration: 'M12 4v12M7 11l5 5 5-5M4 20h16',
  Permit: 'M6 3h9l4 4v14H6zM9 12h7M9 16h7',
  Recalculation: 'M18 7V5H6l7 7-7 7h12v-2',
  Migration:
    'M4 6c0-1.7 3.6-3 8-3s8 1.3 8 3-3.6 3-8 3-8-1.3-8-3zM4 6v12c0 1.7 3.6 3 8 3s8-1.3 8-3V6M4 12c0 1.7 3.6 3 8 3s8-1.3 8-3',
  // Row journal only (sheet log): the template version migration removed, added or restored a row.
  VersionMigration:
    'M4 6c0-1.7 3.6-3 8-3s8 1.3 8 3-3.6 3-8 3-8-1.3-8-3zM4 6v12c0 1.7 3.6 3 8 3s8-1.3 8-3V6M4 12c0 1.7 3.6 3 8 3s8-1.3 8-3',
  // Row journal only: why the results of a sheet are out of date after it, or its project, was opened again.
  FormulasNotWorkedOut: 'M18 7V5H6l7 7-7 7h12v-2',
  SheetReturned: 'M18 7V5H6l7 7-7 7h12v-2',
  MethodologyPublished: 'M18 7V5H6l7 7-7 7h12v-2',
  CalculationSettings: 'M18 7V5H6l7 7-7 7h12v-2',
  ReadByOtherMonth: 'M18 7V5H6l7 7-7 7h12v-2',
  HeaderChanged: 'M18 7V5H6l7 7-7 7h12v-2',
  SheetNameChanged: 'M18 7V5H6l7 7-7 7h12v-2',
  RegistryChanged: 'M18 7V5H6l7 7-7 7h12v-2',
  // ✎ D-461: a manual value instead of a formula — the human edit pencil (the reason stands next to it in words);
  // restoring the formula — the recalculation sign. The catalog name says the rest.
  FormulaOverride: 'M4 20l4-1L19 8l-3-3L5 16z',
  FormulaRestored: 'M18 7V5H6l7 7-7 7h12v-2',
  // ✎ D-603: a manual value instead of PI — the same pencil; return to PI — the recalculation sign.
  SourceOverride: 'M4 20l4-1L19 8l-3-3L5 16z',
  SourceRestored: 'M18 7V5H6l7 7-7 7h12v-2',
  // ✎ C-1 (D-475): calculation error — a triangle with an exclamation mark; resolution — a check mark. The reason is in the reason field.
  CalcError: 'M12 3 2 21h20zM12 10v5M12 18v.5',
  CalcErrorResolved: 'M5 12l5 5 9-9',
};

/** Origin name in the interface language; a value unknown to the server is shown as is (the journal is evidence). */
export function originLabel(origin: string): string {
  return origin in OriginIcons ? t(`audit.originLabel.${origin}`) : origin;
}

const ClockPath = 'M12 21a9 9 0 1 0 0-18 9 9 0 0 0 0 18zM12 7v5l3 2';
const ArrowPath = 'M5 12h14M13 6l6 6-6 6';

function Glyph({ d, size = 12 }: { readonly d: string; readonly size?: number }): JSX.Element {
  return (
    <svg
      width={size}
      height={size}
      viewBox="0 0 24 24"
      fill="none"
      stroke="currentColor"
      strokeWidth={1.75}
      strokeLinecap="round"
      strokeLinejoin="round"
      aria-hidden="true"
      focusable="false"
    >
      <path d={d} />
    </svg>
  );
}

/** «Was → became · Δ» (`ops-arrow` of the mockup: monospaced, the old value struck through and muted). */
function WasBecomes({ change }: { readonly change: CellChange }): JSX.Element {
  const first = change.oldValue === null || change.oldValue === undefined;
  const delta = auditDeltaText(change);

  return (
    <Group gap="xs" wrap="nowrap" ff="monospace" fz="sm" data-audit-was-becomes="">
      <VisuallyHidden>{t('import.was')}</VisuallyHidden>
      <Text
        span
        inherit
        c={first ? 'var(--ecr-faint)' : 'var(--ecr-muted)'}
        td={first ? undefined : 'line-through'}
        data-audit-was=""
      >
        {auditValueText(change.oldValue, change.columnDataType, change.columnScale, change.oldValueLabelL10n)}
      </Text>
      <Box component="span" c="var(--ecr-faint)" display="inline-flex">
        <Glyph d={ArrowPath} />
      </Box>
      <VisuallyHidden>{t('import.becomes')}</VisuallyHidden>
      <Text span inherit fw={500} data-audit-becomes="" title={change.newValueLabelL10n == null ? undefined : `id ${change.newValue ?? ''}`}>
        {auditValueText(change.newValue, change.columnDataType, change.columnScale, change.newValueLabelL10n)}
      </Text>
      {first ? (
        <Badge size="xs" variant="light" color="brand" data-audit-new="">
          {t('audit.newValue')}
        </Badge>
      ) : (
        delta !== null && (
          <Text span inherit fz="xs" c="var(--ecr-muted)" title={t('audit.delta')} data-audit-delta="">
            <VisuallyHidden>{t('audit.delta')}</VisuallyHidden>
            {delta}
          </Text>
        )
      )}
    </Group>
  );
}

function Origin({ origin }: { readonly origin: string }): JSX.Element {
  const icon = OriginIcons[origin];

  return (
    <Group gap="xs" wrap="nowrap" c="var(--ecr-muted)" fz="xs" title={origin} data-audit-origin={origin}>
      {icon !== undefined && <Glyph d={icon} />}
      <span>{originLabel(origin)}</span>
    </Group>
  );
}

const OverwritePath = 'M4 12a8 8 0 0 1 14-5.3M20 4v4h-4M20 12a8 8 0 0 1-14 5.3M4 20v-4h4';

/**
 * ✎ D-447: «overwrote someone else's edit» — a separate journal flag (`aud.CellChange.IsOverwrite`). An ordinary
 * overwrite is already visible from the origin (`ImportOverwrite`), so the marker is only where the origin is different
 * (approver's edit, `ApproverEdit`): two identical markers never appear in one row.
 */
export function showsOverwriteMark(change: Pick<CellChange, 'isOverwrite' | 'origin'>): boolean {
  return change.isOverwrite && change.origin !== 'ImportOverwrite';
}

/**
 * ✎ D-461: the change reason (`reason`) — under the origin, when there is one. A long human reason (up to 1000 characters)
 * is truncated to two lines; the full text is in the tooltip. The word «Reason» is hidden text for the screen reader.
 */
function Reason({ reason, origin }: { readonly reason: string | null | undefined; readonly origin: string }): ReactNode {
  const text = cellChangeReasonText(reason);
  if (text === null) return null;
  // The server writes the code of the source there for a value a source brought: it is a source, not somebody's reason.
  const label = origin === 'Integration' ? t('audit.source') : t('audit.reason');

  return (
    <Text
      fz="xs"
      c="var(--ecr-muted)"
      lineClamp={2}
      title={`${label}: ${text}`}
      style={{ overflowWrap: 'anywhere' }}
      data-audit-reason=""
    >
      {origin === 'Integration' ? `${label}: ` : <VisuallyHidden>{`${label}: `}</VisuallyHidden>}
      {text}
    </Text>
  );
}

function OriginCell({ change }: { readonly change: CellChange }): JSX.Element {
  return (
    <>
      <Group gap="xs" wrap="nowrap">
        <Origin origin={change.origin} />
        {showsOverwriteMark(change) && (
          <Badge
            size="xs"
            variant="outline"
            color="statusWarning"
            leftSection={<Glyph d={OverwritePath} size={10} />}
            title={t('audit.overwriteHint')}
            data-audit-overwrite=""
          >
            {t('audit.overwriteMark')}
          </Badge>
        )}
      </Group>
      <Reason reason={change.reason} origin={change.origin} />
    </>
  );
}

function Late({ change }: { readonly change: CellChange }): ReactNode {
  return (
    <Group gap="xs" wrap="nowrap">
      {/* ⚠ Late edit — within the grace period after the period end (`D-70`); it is this one that needs explaining. */}
      {change.isLateEdit && (
        <Group gap="xs" wrap="nowrap" c="var(--ecr-warning)" fz="sm" fw={500} title={t('audit.lateHint')} data-audit-late="">
          <Glyph d={ClockPath} />
          <span>{t('audit.lateMark')}</span>
        </Group>
      )}
      {/* ФВ-2.16 / D-239: an edit under the Warn policy outside the access window. */}
      {change.isOutOfWindow && (
        <Badge size="xs" color="statusWarning" variant="outline">
          {t('audit.outOfWindow')}
        </Badge>
      )}
    </Group>
  );
}

/**
 * ⛔ A separate `memo` component: typing in the filter fields redraws the page on every key, and 100
 * table rows along with it caused typing lag up to 117 ms (`R-18`). The response page from React
 * Query is reference-stable — the table is redrawn only when new data arrives.
 */
export const CellChangesTable = memo(function CellChangesTable({
  items,
  sort = DefaultAuditSort,
  onSort,
}: {
  readonly items: readonly CellChange[];
  /** Server-side sort order; the «Changed at» and «By user» headings toggle it through `onSort`. */
  readonly sort?: AuditSort;
  readonly onSort?: (next: AuditSort) => void;
}): JSX.Element {
  return (
    <Table striped className="ecr-sticky-head ecr-audit-table" aria-label={t('audit.title')}>
      <Table.Thead>
        <Table.Tr>
          {onSort === undefined ? (
            <>
              <Table.Th>{t('audit.when')}</Table.Th>
              <Table.Th>{t('audit.who')}</Table.Th>
            </>
          ) : (
            <>
              <SortableTh label={t('audit.when')} column="time" sort={sort} onSort={onSort} />
              <SortableTh label={t('audit.who')} column="user" sort={sort} onSort={onSort} />
            </>
          )}
          <Table.Th>{t('audit.documentCell')}</Table.Th>
          <Table.Th>{t('audit.wasBecomes')}</Table.Th>
          <Table.Th>{t('audit.origin')}</Table.Th>
          <Table.Th>{t('audit.lateMark')}</Table.Th>
        </Table.Tr>
      </Table.Thead>
      <Table.Tbody>
        {items.map((change, index) => (
          <Table.Tr key={`${change.documentId}:${change.rowKey}:${change.columnDefId}:${index}`}>
            <Table.Td data-audit-time-cell="">
              {/* ⛔ Not the raw string: the exact value stays in `dateTime`/`title`.
                  ✎ P-1124-4: the reader's local time, 24 h, on one line (`AuditChangedAt`). */}
              <Text span ff="monospace" fz="sm">
                <AuditChangedAt value={change.changedAt} />
              </Text>
              {/* НФ-8.9.6 / D-247: a row from the audit archive — source marker, value and read bounds are the same. */}
              {change.fromArchive && (
                <Badge
                  ml="xs"
                  size="xs"
                  variant="outline"
                  color="gray"
                  title={t('audit.fromArchiveHint')}
                  data-audit-archive=""
                >
                  {t('audit.fromArchive')}
                </Badge>
              )}
            </Table.Td>
            {/* ⛔ `R-18`: names from the server, not «user 3». The number goes in the tooltip: filters rely on it.
                AN-115: recalculation/integration/migration — «System», who launched it — in the tooltip. */}
            <Table.Td title={cellAuthorHint(change)} data-audit-author="">
              {cellAuthorName(change)}
            </Table.Td>
            <Table.Td>
              {/* Mockup: the top line is the cell, the bottom one is the document (there «· sheet › table»: the server
                  lacks sheet/table names, TODO contract BE-16 in the UI-38 letter). */}
              <TwoLine
                title={`#${String(change.documentId)} · ${change.rowKey} · #${String(change.columnDefId)}`}
                primary={`${rowText(change)} · ${columnText(change)}`}
                secondary={
                  <>
                    <span>{documentText(change)}</span>
                    {' · '}
                    <span title={String(change.periodKey)}>{formatPeriodKey(change.periodKey, change.periodKind ?? undefined) || String(change.periodKey)}</span>
                  </>
                }
              />
            </Table.Td>
            <Table.Td>
              <WasBecomes change={change} />
            </Table.Td>
            <Table.Td>
              <OriginCell change={change} />
            </Table.Td>
            <Table.Td>
              <Late change={change} />
            </Table.Td>
          </Table.Tr>
        ))}
      </Table.Tbody>
    </Table>
  );
});
