import { Suspense, useMemo, useState, type JSX } from 'react';
import { Button, Skeleton, Stack, Text } from '@mantine/core';
import { DisabledReason } from '@/features/common/DisabledReason';
import { t } from '@/shared/i18n';
import { AsyncBoundary, EmptyState } from '@/shared/ui/AsyncBoundary';
import { useUrlState } from '@/shared/ui/useUrlState';
import type { Permit, PermitTable, PermitType } from '../api/types';
import type { PermitRow } from '../lib/columns';
import { PermitDefTable } from '../table/PermitDefTable';
import { localName, totalSums, type LoadedRow } from './model';
import type { PermitCapabilities } from './permitRules';
import { NewRowId, PanelParam } from './tableParams';
import { usePermitRows, useTableFields } from './usePermitData';
import './permit.css';
import { lazyPart } from '@/shared/ui/lazyPart';

// The row drawer and the paste dialog are the heavy part of the screen, and they are absent on first show: separate chunks that load
// only when opened (route budget, D-132).
const RowDrawer = lazyPart(() => import('./RowDrawer').then((module) => ({ default: module.RowDrawer })));
const PasteDialog = lazyPart(() => import('./PasteDialog').then((module) => ({ default: module.PasteDialog })));

export { NewRowId, PanelParam } from './tableParams';

export interface TableTabProps {
  readonly permit: Permit;
  readonly table: PermitTable;
  readonly type: PermitType;
  readonly units: ReadonlyMap<number, string>;
  readonly caps: PermitCapabilities;
}

/**
 * Tab of one permit table (mockup `tableTab()`): hint line, "Add row" · "Paste from Excel…" ·
 * "Import file…", the wide `PermitDefTable` table with a total, the row drawer in `?panel=`. A finished permit (or a
 * user without write right) sees the table and row read-only.
 */
export function TableTab({ permit, table, type, units, caps }: TableTabProps): JSX.Element {
  const fields = useTableFields(type, table.code, units);
  const { query, rows } = usePermitRows(table.registryCode, permit.id, fields, fields.length > 0);
  const [panel, setPanel] = useUrlState(PanelParam);
  const [paste, setPaste] = useState<'paste' | 'file' | null>(null);
  // The counter remounts the "Save and add next" drawer: the same `__new` address, but the form must be empty.
  const [drawerSerial, setDrawerSerial] = useState(0);
  const name = localName(table.nameL10n) || table.code;
  const columns = useMemo(() => fields.map((field) => field.column), [fields]);
  // A paste adds rows, and a new row does not get a retired field.
  const pasteFields = useMemo(() => fields.filter((field) => field.source.isRetired !== true), [fields]);

  const [panelTable, panelRow] = (panel ?? '').split(':');
  const drawerHere = panelTable === table.code && panelRow !== undefined && panelRow !== '';
  const loadedRow: LoadedRow | null | undefined =
    !drawerHere || rows === undefined
      ? undefined
      : panelRow === NewRowId
        ? null
        : rows.find((candidate) => candidate.row.id === panelRow);

  const openRow = (id: string): void => setPanel(`${table.code}:${id}`);
  const readOnlyReason = caps.editRows ? undefined : t('permits.page.table.readOnlyReason');
  const tableRows: PermitRow[] = rows?.map((loaded) => loaded.row) ?? [];

  // ⛔ U-6 (audit 2026-11): `DisabledReason`, not the native `disabled` + `title`: an unavailable button stays in the tab
  // order, the reader hears the reason (`aria-describedby` from `Hint`), the click is swallowed.
  const reason = readOnlyReason ?? null;

  const tools = (
    <div className="pp-tools">
      <DisabledReason reason={reason}>
        <Button onClick={() => openRow(NewRowId)}>{t('permits.page.table.addRow')}</Button>
      </DisabledReason>
      <DisabledReason reason={reason}>
        <Button variant="default" onClick={() => setPaste('paste')}>
          {t('permits.page.table.paste')}
        </Button>
      </DisabledReason>
      <DisabledReason reason={reason}>
        <Button variant="default" onClick={() => setPaste('file')}>
          {t('permits.page.table.importFile')}
        </Button>
      </DisabledReason>
    </div>
  );

  return (
    <Stack gap="md">
      <Text size="sm" c="dimmed">
        {t('permits.page.table.note', { name, columns: columns.length, rows: table.rowCount })}
      </Text>
      {tools}
      <AsyncBoundary<LoadedRow[]>
        isPending={fields.length === 0 ? false : query.isPending}
        error={query.error}
        data={fields.length === 0 ? [] : rows}
        skeleton="table"
        onRetry={() => void query.refetch()}
      >
        {(loaded) =>
          loaded.length === 0 ? (
            <EmptyState
              title={t('permits.page.table.emptyTitle', { name })}
              headingOrder={2}
              hint={caps.editRows ? t('permits.page.table.emptyHint') : t('permits.page.table.emptyReadOnly')}
            />
          ) : (
            <PermitDefTable
              columns={columns}
              rows={tableRows}
              caption={name}
              totals={
                table.total === null
                  ? undefined
                  : {
                      label: t('permits.page.table.sumAll', { count: table.rowCount }),
                      sums: totalSums(table.totalColumnCode, table.total),
                    }
              }
              onRowClick={(row) => openRow(row.id)}
            />
          )
        }
      </AsyncBoundary>

      {drawerHere && loadedRow !== undefined && (
        <Suspense fallback={<Skeleton height={160} role="status" aria-label={t('common.loading')} />}>
          <RowDrawer
            key={`${panel ?? ''}-${String(drawerSerial)}`}
            permit={permit}
            registryCode={table.registryCode}
            tableName={name}
            fields={fields}
            rows={rows ?? []}
            loaded={loadedRow}
            readOnly={!caps.editRows}
            onAddNext={() => {
              setDrawerSerial((value) => value + 1);
              openRow(NewRowId);
            }}
            onClose={() => setPanel(null)}
          />
        </Suspense>
      )}
      {paste !== null && (
        <Suspense fallback={<Skeleton height={160} role="status" aria-label={t('common.loading')} />}>
          <PasteDialog
            permit={permit}
            registryCode={table.registryCode}
            tableName={name}
            fields={pasteFields}
            fromFile={paste === 'file'}
            onClose={() => setPaste(null)}
          />
        </Suspense>
      )}
    </Stack>
  );
}
