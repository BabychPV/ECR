import { useCallback, useMemo, useRef, useState } from 'react';
import type { TableSliceDto } from '@/api/types';
import { applyQuery, isEmptyQuery, type QueryContext, type QueryResult, type TableQuery } from './tableQuery';

export interface TableQueryView {
  /** Зріз, який бачить сітка (той самий об'єкт, що й `base`, коли запиту немає). */
  readonly view: TableSliceDto | undefined;
  readonly result: QueryResult | null;
  /** Ключі нових рядків, що з'явились після застосування (внизу, з позначкою). */
  readonly newKeys: ReadonlySet<string>;
  /** Застосувати запит наново (за поточними значеннями). */
  readonly refresh: () => void;
}

interface Baseline {
  readonly queryKey: string;
  readonly seq: number;
  readonly result: QueryResult;
  readonly known: ReadonlySet<string>;
}

/**
 * Погляд на зріз за запитом (AC-D).
 *
 * ⛔ Членство й порядок рахуються ОДИН раз — при зміні запиту, першому зрізі чи «Refresh» — і далі тримаються за
 * `rowKey`: правка рядка, що перестав відповідати умові, його не прибирає й не пересуває, доки запит не застосовано
 * наново. Нові рядки (не було при застосуванні) — унизу. Значення правок береться з `contextRef` у момент
 * застосування, тож `pending` НЕ в залежностях: набір тексту в комірці не перебудовує погляд.
 */
export function useTableQueryView(
  base: TableSliceDto | undefined,
  query: TableQuery,
  contextRef: { readonly current: QueryContext },
): TableQueryView {
  const [seq, setSeq] = useState(0);
  const baseline = useRef<Baseline | null>(null);
  const refresh = useCallback(() => setSeq((n) => n + 1), []);
  const queryKey = useMemo(() => JSON.stringify(query), [query]);

  return useMemo(() => {
    if (base === undefined || isEmptyQuery(query)) {
      baseline.current = null;
      return { view: base, result: null, newKeys: EmptyKeys, refresh };
    }
    let current = baseline.current;
    if (current === null || current.queryKey !== queryKey || current.seq !== seq) {
      const result = applyQuery(base, query, contextRef.current);
      current = { queryKey, seq, result, known: new Set(base.rows.map((row) => row.rowKey)) };
      baseline.current = current;
    }
    const byKey = new Map(base.rows.map((row) => [row.rowKey, row]));
    const rows = [];
    for (const key of current.result.order) {
      const row = byKey.get(key);
      if (row !== undefined) rows.push(row);
    }
    const newKeys = new Set<string>();
    for (const row of base.rows) {
      if (!current.known.has(row.rowKey)) {
        rows.push(row);
        newKeys.add(row.rowKey);
      }
    }

    return { view: { ...base, rows }, result: current.result, newKeys, refresh };
  }, [base, query, queryKey, seq, refresh, contextRef]);
}

const EmptyKeys: ReadonlySet<string> = new Set();
