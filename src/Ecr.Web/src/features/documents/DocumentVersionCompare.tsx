import { useMemo, useState, type JSX } from 'react';
import { Badge, Button, Group, NativeSelect, Stack, Table, Text, Title } from '@mantine/core';
import {
  compareCellDisplay,
  groupCompareByTable,
  headerFieldLabel,
  isCompareEmpty,
  type TableDiff,
} from '@/features/documents/documentCompareGroups';
import {
  CurrentState,
  useDocumentCompare,
  useDocumentHeaderFields,
  useDocumentVersions,
  type CompareTarget,
  type DocumentHeaderField,
  type DocumentVersion,
  type HeaderFieldChange,
  type RowChange,
} from '@/features/documents/documentVersionsApi';
import { rowKeyText } from '@/features/grid/rowKeyText';
import { formatDate, formatDateTime } from '@/shared/format';
import { t } from '@/shared/i18n';
import { localized } from '@/shared/i18n/localized';
import { Banner } from '@/shared/ui/Banner';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';

/** Whose document and which period we compare. */
export interface DocumentVersionCompareProps {
  /** Document. */
  readonly documentId: number;

  /**
   * Period.
   *
   * ⚠ Part of the data ADDRESS, not a display filter (`R-A6`): versions belong to a
   * period, and the server refuses to compare versions of different periods
   * (`ECR-DOC-0422 .comparePeriods`).
   */
  readonly periodKey: number;

  /** Shown inside the «More → Compare versions» dialog: no toggle button, expanded right away. */
  readonly embedded?: boolean;
}

/** User choice: two versions within the same period. */
interface ComparePick {
  readonly periodKey: number;

  /** Source version; empty string — not chosen yet. */
  readonly from: string;

  /** Target version or {@link CurrentState}. */
  readonly to: string;
}

/** Requested comparison — what has already gone to the server. */
interface CompareRequest {
  readonly periodKey: number;
  readonly from: number;
  readonly to: CompareTarget;
}

/**
 * Comparison of two document versions (`FR-5.22`).
 *
 * ⚠ Collapsed by default, and makes NO request until expanded
 * (`L2`, the same approach as `WorkflowHistory`): the document page already makes
 * four requests on open, and comparing versions is something only one in a few
 * of those who opened it does.
 *
 * ⛔ The comparison is started by the PERSON by pressing the button. An automatic run of the «two
 * newest» right after expanding would show a difference nobody
 * asked for — and would do so on every open of the block.
 *
 * ⛔ The ceilings (200 versions, 1000 entries per list) are set by the SERVER. The client does not
 * add anything to the request beyond the contract: a parameter added here «to avoid pulling
 * extra» would change the behaviour described by the contract and would diverge from it
 * silently.
 */
export function DocumentVersionCompare({
  documentId,
  periodKey,
  embedded = false,
}: DocumentVersionCompareProps): JSX.Element {
  const [toggled, setOpened] = useState(false);
  const opened = embedded || toggled;
  const versions = useDocumentVersions(documentId, periodKey, opened);

  /*
   * ⛔ The choice and the order carry the PERIOD they were made on — and are shown
   * only under it. This is the same defect already caught on this screen with
   * the check result (`DocumentPage`, audit §10.7): the operator compares
   * versions of period 202401, changes the period in the header — the version list is correctly
   * re-requested, but the diff table stays under a period whose versions are not
   * in it. Resetting by an effect on period change is not possible here for the same reason
   * as there: `periodKey` at the moment of the RESPONSE may already differ from the one at the
   * moment of the request.
   */
  const [pick, setPick] = useState<ComparePick>({ periodKey, from: '', to: CurrentState });
  const picked: ComparePick =
    pick.periodKey === periodKey ? pick : { periodKey, from: '', to: CurrentState };

  const [asked, setAsked] = useState<CompareRequest | null>(null);
  const request = asked !== null && asked.periodKey === periodKey ? asked : null;

  const compare = useDocumentCompare(documentId, request?.from ?? null, request?.to ?? CurrentState);

  const available = versions.data ?? [];
  const options = available.map((version) => ({
    value: String(version.versionId),
    label: versionLabel(version),
  }));

  /*
   * ⛔ Failure and an empty diff are deliberately kept apart (`L10`). «Versions are identical» —
   * is a statement about VERIFIED data; saying it to someone whose request failed means
   * assuring that the view did not change, although in fact it was not compared.
   *
   * ⚠ Therefore the failure flag is checked SEPARATELY from the presence of data: React Query
   * keeps the previous response, and a failed REPEAT read leaves on screen what
   * was already known — but this gives no right to declare the versions identical.
   */
  const failed = compare.error !== null;
  const shown = request === null ? undefined : compare.data;

  /*
   * ⚠ Resolving the header field code into a human name (`HeaderChangesBlock` below,
   * `FR-9.4`) — only when there is REALLY something to resolve: `headerChanges`
   * is non-empty. The same laziness principle as the whole card (`L2`) — the document
   * header request is made neither before expanding, nor even after it, until the
   * comparison has brought changed header fields.
   */
  const needsHeaderLabels = shown !== undefined && shown.headerChanges.length > 0;
  const headerFields = useDocumentHeaderFields(documentId, needsHeaderLabels);

  return (
    <Stack gap="xs" align="flex-start" data-testid="document-version-compare">
      {!embedded && (
        <Button
          variant="subtle"
          aria-expanded={opened}
          onClick={() => setOpened((value) => !value)}
        >
          {t('document.compare')}
        </Button>
      )}

      {opened && versions.error !== null && (
        <ErrorAlert error={versions.error} onRetry={() => void versions.refetch()} />
      )}

      {/* ⛔ An empty list means «the document was never submitted», not a
              malfunction: a version exists only as a submission snapshot. Empty select fields
              without explanation would read as not loaded. */}
      {opened && versions.data?.length === 0 && (
        <Text size="sm" c="dimmed" data-testid="document-compare-no-versions">
          {t('document.compareNoVersions')}
        </Text>
      )}

      {opened && available.length > 0 && (
        <Group gap="xs" align="flex-end">
          {/* ⚠ `NativeSelect`, not `Select`, — for the same reason as in
                  `DocumentListFilterBar`: search in the list is not needed here, the native
                  list works with keyboard and screen reader anyway, while the dropdown
                  `Select` pulls the `Combobox` core into the route chunk (+7.1 KB gzip —
                  measured; `DocumentPage` is already a few kilobytes from the ceiling
              `D-132`). */}
          <NativeSelect
            size="xs"
            miw={220}
            label={t('document.compareFrom')}
            data={[{ value: '', label: t('document.comparePick') }, ...options]}
            value={picked.from}
            onChange={(event) =>
              setPick({ periodKey, from: event.currentTarget.value, to: picked.to })
            }
          />

          {/* ⚠ «Current state» — a separate FIRST option, not an empty value:
                  comparison with what is in the document now is the most frequent question, and
                  it is not a version. The server accepts it as the string `current`. */}
          <NativeSelect
            size="xs"
            miw={220}
            label={t('document.compareTo')}
            data={[{ value: CurrentState, label: t('document.compareCurrent') }, ...options]}
            value={picked.to}
            onChange={(event) =>
              setPick({ periodKey, from: picked.from, to: event.currentTarget.value })
            }
          />

          <Button
            variant="default"
            loading={compare.isFetching}
            disabled={picked.from === ''}
            onClick={() => {
              if (picked.from === '') return;

              setAsked({
                periodKey,
                from: Number(picked.from),
                to: picked.to === CurrentState ? CurrentState : Number(picked.to),
              });
            }}
          >
            {t('document.compareRun')}
          </Button>
        </Group>
      )}

      {opened && request !== null && failed && (
        <ErrorAlert error={compare.error} onRetry={() => void compare.refetch()} />
      )}

      {/* ⛔ A banner, not silence. `truncated` means the server returned only
              part of the differences, and the one the comparison was run for may lie exactly in the
              invisible part: the shown part without this warning
              answers the question «what changed» falsely. */}
      {opened && shown?.truncated === true && (
        <Banner
          tone="warning"
          testId="document-compare-truncated"
          title={t('document.compareTruncatedTitle')}
          text={t('document.compareTruncatedHint', {
            changes: shown.changes.length,
            added: shown.addedRows.length,
            removed: shown.removedRows.length,
          })}
        />
      )}

      {/* Rows may be missing without any limit being reached; the answer does not say whether one is. */}
      {opened && shown?.mayMissRows === true && (
        <Banner
          tone="warning"
          testId="document-compare-may-miss"
          title={t('document.compareTruncatedTitle')}
          text={t('document.compareMayMissRows')}
        />
      )}

      {opened && shown !== undefined && !failed && !shown.mayMissRows && isCompareEmpty(shown) && (
        <Text size="sm" data-testid="document-compare-identical">
          {t('document.compareIdentical')}
        </Text>
      )}

      {/* ⚠ `data-allow-dotted` — on the DATA, not on the page (`test/keyLikeText.ts`):
              the row key, the column code and the cell value itself quite legitimately contain
              dots, and the technical-keys guard would otherwise consider them labels that
              were forgotten to be translated. */}
      {opened && shown !== undefined && !isCompareEmpty(shown) && (
        <Stack gap="md" data-allow-dotted data-testid="document-compare-result">
          {/* ⛔ The header — BEFORE the tables, the same order as on the document page
                  itself (`DocumentHeaderPanel` before `SheetFillSummary`,
                  `DocumentPage.tsx`): the header logically comes first. */}
          {shown.headerChanges.length > 0 && (
            <HeaderChangesBlock changes={shown.headerChanges} fields={headerFields.data} />
          )}

          {groupCompareByTable(shown).map((diff) => (
            <TableDiffBlock key={diff.tableCode} diff={diff} />
          ))}
        </Stack>
      )}
    </Stack>
  );
}

/** Difference of one table: changes, then added rows, then removed. */
function TableDiffBlock({ diff }: { readonly diff: TableDiff }): JSX.Element {
  return (
    <Stack gap="xs">
      <Title order={4}>{diff.tableCode}</Title>

      {diff.changes.length > 0 && (
        <Table striped data-testid="document-compare-changes">
          <Table.Thead>
            <Table.Tr>
              <Table.Th>{t('document.compareRowKey')}</Table.Th>
              <Table.Th>{t('document.compareColumn')}</Table.Th>
              <Table.Th>{t('document.compareOldValue')}</Table.Th>
              <Table.Th>{t('document.compareNewValue')}</Table.Th>
            </Table.Tr>
          </Table.Thead>
          <Table.Tbody>
            {diff.changes.map((change) => (
              <Table.Tr key={`${change.rowKey}:${change.columnCode}`}>
                <Table.Td>{change.rowKey}</Table.Td>
                <Table.Td>{change.columnCode}</Table.Td>
                {/* ⛔ Values go AS THEY CAME, formatting depends only on the
                        TYPE (`oldType`/`newType`) — see `compareCellDisplay`. */}
                <Table.Td>
                  <CompareValue value={change.oldValue} type={change.oldType} />
                </Table.Td>
                <Table.Td>
                  <CompareValue value={change.newValue} type={change.newType} />
                </Table.Td>
              </Table.Tr>
            ))}
          </Table.Tbody>
        </Table>
      )}

      {/* ⛔ Added and removed rows are SEPARATE blocks with their own label, not
              rows of the changes table. An added row has nothing to compare with: showing
              it as a change «empty → value» would mean saying that there used to be an
              empty cell there, although before there was no row at all. */}
      {diff.addedRows.length > 0 && (
        <RowMarkBlock
          rows={diff.addedRows}
          testId="document-compare-added"
          title={t('document.compareAddedTitle')}
          mark={t('document.compareAdded')}
          tone="statusSuccess"
        />
      )}

      {diff.removedRows.length > 0 && (
        <RowMarkBlock
          rows={diff.removedRows}
          testId="document-compare-removed"
          title={t('document.compareRemovedTitle')}
          mark={t('document.compareRemoved')}
          tone="statusWarning"
        />
      )}
    </Stack>
  );
}

/**
 * Document header field changes (`FR-9.4`) — modelled on `TableDiffBlock`, the
 * same `CompareValue` for values (no changes: `oldType`/`newType` of header
 * fields — the same `null|date|bool|ref|unit` convention as for cells).
 *
 * ⚠ The «field» column shows the HUMAN NAME, not the raw code: `HeaderFieldChangeDto`
 * deliberately does not carry the name (contract comment), the client resolves it itself via
 * the live header fields of the current template version (`useDocumentHeaderFields`,
 * `documentVersionsApi.ts`). A field that is not among them (removed from the template
 * version, or the resolve has not arrived yet) — `headerFieldLabel` falls back to the code
 * itself, not to emptiness or a crash (the same principle already used for a
 * deleted Lookup record in `DocumentHeaderPanel.tsx`/`lookupCellDisplay`).
 */
function HeaderChangesBlock({
  changes,
  fields,
}: {
  readonly changes: readonly HeaderFieldChange[];
  readonly fields: readonly DocumentHeaderField[] | undefined;
}): JSX.Element {
  const labelByCode = useMemo(() => {
    const map = new Map<string, string>();
    for (const field of fields ?? []) {
      const label = localized(field.label);
      if (label.length > 0) map.set(field.code, label);
    }

    return map;
  }, [fields]);

  return (
    <Stack gap="xs">
      <Title order={4}>{t('document.compareHeaderTitle')}</Title>

      <Table striped data-testid="document-compare-header-changes">
        <Table.Thead>
          <Table.Tr>
            <Table.Th>{t('document.compareField')}</Table.Th>
            <Table.Th>{t('document.compareOldValue')}</Table.Th>
            <Table.Th>{t('document.compareNewValue')}</Table.Th>
          </Table.Tr>
        </Table.Thead>
        <Table.Tbody>
          {changes.map((change) => (
            <Table.Tr key={change.code}>
              <Table.Td>{headerFieldLabel(labelByCode, change.code)}</Table.Td>
              <Table.Td>
                <CompareValue value={change.oldValue} type={change.oldType} />
              </Table.Td>
              <Table.Td>
                <CompareValue value={change.newValue} type={change.newType} />
              </Table.Td>
            </Table.Tr>
          ))}
        </Table.Tbody>
      </Table>
    </Stack>
  );
}

/**
 * Cell value on screen: `oldType`/`newType` selects the formatting.
 *
 * ⚠ The date and boolean are formatted by the SCREEN, not by `documentCompareGroups.ts`: both
 * need application context (`t()`, `formatDate` locale), which the pure
 * layout module deliberately lacks. `ref`/`unit` and untyped text go as is
 * — `compareCellDisplay` already explains why (raw identifier, not a code).
 */
function CompareValue({
  value,
  type,
}: {
  readonly value: string | null;
  readonly type: string | null;
}): JSX.Element {
  const display = compareCellDisplay(value, type);

  if (display.kind === 'bool') {
    return <>{display.value ? t('document.compareBoolYes') : t('document.compareBoolNo')}</>;
  }

  if (display.kind === 'date') {
    const formatted = formatDate(display.raw);

    // ⚠ An unparseable date is shown AS IS — the same approach as `versionLabel`
    // below: `formatDate` returns an empty string for it, and an empty cell
    // would look like a vanished value, not like an unusable server format.
    return <>{formatted === '' ? display.raw : formatted}</>;
  }

  return <>{display.text}</>;
}

/**
 * List of rows with a «new» or «removed» label.
 *
 * ⚠ Labels arrive as ready strings, not keys: the guard
 * `Кожен_рядок_якого_просить_клієнт_є_в_каталозі` sees only `t('key')`
 * as a literal, and `t(added ? 'a' : 'b')` would hide both keys from it.
 */
function RowMarkBlock({
  rows,
  testId,
  title,
  mark,
  tone,
}: {
  readonly rows: readonly RowChange[];
  readonly testId: string;
  readonly title: string;
  readonly mark: string;
  readonly tone: string;
}): JSX.Element {
  return (
    <Stack gap="xs" data-testid={testId}>
      <Text size="sm" fw={600}>
        {title}
      </Text>
      <Group gap="xs" role="list">
        {rows.map((row) => (
          <Group key={row.rowId} gap="xs" role="listitem">
            <Badge size="xs" variant="light" color={tone}>
              {mark}
            </Badge>
            <Text size="sm">{rowKeyText(row.rowKey)}</Text>
          </Group>
        ))}
      </Group>
    </Stack>
  );
}

/**
 * Version label in the dropdown: when submitted and by whom.
 *
 * ⛔ The moment is formatted (`D15-09`), not printed as a raw ISO string: in a list
 * where you must pick one of two hundred, `2026-09-22T08:15:42.1234567Z` is not readable
 * at all. The `<Timestamp>` component will not do here — `Select` takes the label
 * as a string.
 *
 * ⚠ An unparseable moment is shown AS IS: `formatDateTime` returns an
 * empty string for it, and the label «· Ivanov» without a date would look like a broken list,
 * not like a corrupted server value.
 */
function versionLabel(version: DocumentVersion): string {
  const at = formatDateTime(version.submittedAt);

  return `${at === '' ? version.submittedAt : at} · ${version.submittedBy}`;
}
