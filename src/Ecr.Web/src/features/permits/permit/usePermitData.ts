import { useMemo } from 'react';
import { useQueries, useQuery } from '@tanstack/react-query';
import { SystemRegistryRole, systemRegistryCode, useSystemRegistryCodes } from '@/features/registries/systemRegistryCodes';
import { apiFetch } from '@/api/client';
import type { RegistryEntryDto } from '@/api/types';
import { getRegistryRows } from '@/features/registries/rows/api';
import type { RegistryRow } from '@/features/registries/rows/api';
import { getRegistryTree } from '@/features/registries/tree/treeApi';
import { todayDateOnly } from '@/shared/format/dateOnly';
import type { Permit, PermitType } from '../api/types';
import { permitKeys } from './permitQueries';
import { createLimiter, PickerConcurrency } from './readLimiter';
import { fieldsOf, loadRow, pickerKey, pickerLevel, type LoadedRow, type PermitField, type PickerData } from './model';

// Cache keys and header queries — in `permitQueries.ts` (route budget, D-132); re-export for existing imports.
export { permitKeys, usePermit, usePermitTypeDefinition, useUnitLabels } from './permitQueries';

/** Page of row reading at a time: the server limit is 500. */
const PageSize = 500;

/** Shared pool of picker reads: all `usePickerData` together keep in flight no more than {@link PickerConcurrency} requests. */
export const pickerReads = createLimiter(PickerConcurrency);

/** Picker entry: id and label (for a list from `/rows` — `display`, for NAE — "number · name"). */
export type PickRow = Pick<RegistryRow, 'id' | 'display'>;

/**
 * Entries of ONE level of a registry (`GET …/entries?asOf=&level=`): the NAE list in the row form — only source nodes (`SRC`),
 * without regions, districts, and sites (person 05.11: "there should be only nae"). Label — "<code> · <name>".
 *
 * ⚠ The address without a query string — as a separate literal: `EndpointCoverageTests` reads the whole content between quotes as an address.
 */
async function readEntriesOfLevel(
  code: string,
  level: string,
  run: <T>(task: () => Promise<T>) => Promise<T>,
): Promise<PickRow[]> {
  const baseUrl = `/api/v1/registries/${encodeURIComponent(code)}/entries`;
  // ⛔ `asOf` is required for a temporal registry (as in `readAll`).
  const params = new URLSearchParams({ asOf: todayDateOnly(), level });
  const entries = await run(() => apiFetch<RegistryEntryDto[]>(`${baseUrl}?${params.toString()}`));

  // ⚠ The registry entry code with an auto-code is technical; the business NAE number is the `NaeCode` field, returned only by the tree (`naeCode`).
  // The tree is needed only for the label: a failure to read it does not hide the options — the label falls back to the entry code.
  const naeCodes = new Map<number, string>();
  try {
    const tree = await run(() => getRegistryTree(code, false, ''));
    for (const node of tree.nodes) {
      if (node.naeCode != null && node.naeCode !== '') naeCodes.set(node.id, node.naeCode);
    }
  } catch {
    // label from the entry code
  }

  return entries
    .filter((entry) => entry.levelCode?.toLowerCase() === level.toLowerCase())
    .map((entry) => {
      const prefix = naeCodes.get(entry.id) ?? entry.code;

      return { id: entry.id, display: prefix === '' ? entry.display : `${prefix} · ${entry.display}` };
    });
}

async function readAll(
  code: string,
  parentEntryId?: number,
  run: <T>(task: () => Promise<T>) => Promise<T> = (task) => task(),
): Promise<RegistryRow[]> {
  const rows: RegistryRow[] = [];
  let cursor: string | null = null;
  do {
    // ⛔ `asOf` is required: registries are temporal, without it the server answers `422 ECR-REQ-0422` (e2e stand 19.10).
    const after: string | null = cursor;
    const page: Awaited<ReturnType<typeof getRegistryRows>> = await run(() =>
      getRegistryRows(code, {
        asOf: todayDateOnly(),
        ...(parentEntryId === undefined ? {} : { parentEntryId }),
        cursor: after,
        limit: PageSize,
      }),
    );
    rows.push(...page.items);
    cursor = page.nextCursor ?? null;
  } while (cursor !== null);
  return rows;
}

/** All rows of the permit table (hidden registry `PRM_…`, parent — the permit), turned into table rows. */
export function usePermitRows(registryCode: string, permitId: number, fields: readonly PermitField[], enabled: boolean) {
  const query = useQuery<RegistryRow[]>({
    queryKey: permitKeys.rows(registryCode, permitId),
    queryFn: () => readAll(registryCode, permitId),
    enabled,
  });
  const rows = useMemo<LoadedRow[] | undefined>(
    () => query.data?.map((row) => loadRow(fields, row)),
    [query.data, fields],
  );
  return { query, rows };
}

/**
 * Values of the row form and paste pickers: shared registries and type lists — rows of their registries, "the table of this
 * permit" — rows of the sibling table. Read only while the form is open (`enabled`).
 */
export function usePickerData(permit: Permit, fields: readonly PermitField[], enabled: boolean) {
  // ✎ no-hardcode-templates PR9b: the NAE tree — by role `nae.tree` (the code is given by the server).
  const systemCodes = useSystemRegistryCodes();
  const naeRegistryCode = systemRegistryCode(systemCodes.data, SystemRegistryRole.NaeTree);
  // Without codes we do not read: the NAE column would otherwise read the whole `/rows` (regions, districts, sites), while only source nodes
  // can be offered (person 05.11). The server refused — pickers show an error (`failed`), not the full list.
  const ready = enabled && systemCodes.isSuccess;
  const targets = useMemo(() => {
    const found = new Map<string, { key: string; code: string; parent: number | undefined; level: string | null }>();
    for (const { column, source } of fields) {
      const key = pickerKey(column, source);
      if (key === null || found.has(key)) continue;
      if (key.startsWith('permit:')) {
        const table = permit.tables.find((candidate) => candidate.code === key.slice('permit:'.length));
        if (table !== undefined) found.set(key, { key, code: table.registryCode, parent: permit.id, level: null });
      } else {
        found.set(key, { key, code: key, parent: undefined, level: pickerLevel(source, naeRegistryCode) });
      }
    }
    return [...found.values()];
  }, [fields, naeRegistryCode, permit]);

  const results = useQueries({
    queries: targets.map((target) =>
      target.level === null
        ? {
            queryKey: permitKeys.list(target.code, String(target.parent ?? 'shared')),
            queryFn: (): Promise<PickRow[]> => readAll(target.code, target.parent, pickerReads),
            enabled: ready,
          }
        : {
            // A separate key: `/entries?level=` does not share cache with the full `/rows` of the same registry.
            queryKey: permitKeys.levelList(target.code, target.level),
            queryFn: (): Promise<PickRow[]> => readEntriesOfLevel(target.code, target.level ?? '', pickerReads),
            enabled: ready,
          },
    ),
  });

  // Without codes the queries are disabled (state "pending" forever) — this is a refusal (`failed`), not waiting.
  const pending = enabled && (systemCodes.isPending || (ready && results.some((result) => result.isPending)));
  const failed = (enabled ? systemCodes.error : null) ?? results.find((result) => result.isError)?.error ?? null;

  const data = useMemo<PickerData>(() => {
    const shared: Record<string, string[]> = {};
    const tables: Record<string, string[]> = {};
    const ids: Record<string, Map<string, string>> = {};
    targets.forEach((target, index) => {
      const rows = results[index]?.data ?? [];
      const labels = rows.map((row) => row.display);
      const map = new Map(rows.map((row) => [row.display, String(row.id)] as const));
      ids[target.key] = map;
      if (target.key.startsWith('permit:')) tables[target.key.slice('permit:'.length)] = labels;
      else shared[target.key] = labels;
    });
    return { sources: { shared, permitTables: tables }, ids };
    // `results` — a new array on every render; the dependency — the query data itself.
  }, [targets, ...results.map((result) => result.data)]);

  return { data, pending, failed };
}

/** Table columns by code from the type definition (empty until the definition is read). */
export function useTableFields(type: PermitType | undefined, tableCode: string, units: ReadonlyMap<number, string>) {
  return useMemo<PermitField[]>(() => {
    const table = type?.tables.find((candidate) => candidate.code === tableCode);
    return table === undefined ? [] : fieldsOf(table, units);
  }, [type, tableCode, units]);
}
