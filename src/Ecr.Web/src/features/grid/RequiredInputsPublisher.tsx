import { useEffect } from 'react';
import { useQueries, useQueryClient } from '@tanstack/react-query';
import type { DocumentTableDto } from '@/api/types';
import { clearNeedsInput, publishNeedsInput, publishUnmountedTables } from './needsInputStore';
import { getRequiredInputsFromDocument } from './requiredInputsBatch';
import { requiredInputsKey } from './requiredInputsServer';

// ✎ perf-missing-inputs-panel: винесено з `SheetTables.tsx` і вантажиться ліниво (`lazy`) — чанк сітки (`revo-grid.entry.js`)
// стоїть на стелі PSS-20 (185 КБ gzip), а вузол нічого не малює (`null`), тож його код сітці на старті не потрібен.
/**
 * ✎ DOCUX L6-клієнт (контракт doc-ux-server): порожні обов'язкові входи КОЖНОЇ таблиці аркуша — з сервера, по всіх рядках.
 * Змонтована сітка публікує власну модель (сервер + миттєві правки); за незмонтовані таблиці публікує цей вузол —
 * лічильник «Submit», F8 і вкладка аркуша бачать увесь аркуш. Таблиця, чий перелік ще не прийшов чи не прочитався, —
 * «ще не перевірено» (рядок «Cannot submit…» каже про неї прямо).
 */
export function RequiredInputsPublisher({
  documentId,
  periodKey,
  tables,
  mounted,
}: {
  readonly documentId: number;
  readonly periodKey: number;
  readonly tables: readonly DocumentTableDto[];
  readonly mounted: ReadonlySet<number>;
}): null {
  // ✎ perf-missing-inputs-panel: запити таблиць аркуша діляться ОДНИМ запитом документа за період (`getRequiredInputsFromDocument`);
  // доти — по запиту на таблицю (doc 96 ~83 на період).
  const queryClient = useQueryClient();
  const required = useQueries({
    queries: tables.map((table) => ({
      queryKey: requiredInputsKey(documentId, table.tableInstanceId),
      queryFn: () => getRequiredInputsFromDocument(queryClient, documentId, periodKey, table.tableInstanceId),
      retry: false,
      staleTime: 30_000,
      // Повернення у вікно (з Excel) інакше перечитувало б перелік.
      // Свіжість після правки дає `refreshRequiredInputsAfterSave`, а не фокус вікна.
      refetchOnWindowFocus: false,
    })),
  });
  const requiredSignature = required.map((query) => query.dataUpdatedAt).join(',');
  const mountedSignature = [...mounted].sort((a, b) => a - b).join(',');
  useEffect(() => {
    let unknown = 0;
    tables.forEach((table, index) => {
      if (mounted.has(table.tableInstanceId)) return;
      const raw = required[index]?.data;
      // Відповідь без очікуваної форми (старший сервер, заглушка) — «не перевірено», а не збій сторінки.
      const data = raw !== null && raw !== undefined && Array.isArray(raw.cells) ? raw : undefined;
      if (data === undefined) {
        unknown += 1;
        clearNeedsInput(table.tableInstanceId, periodKey);
        return;
      }
      publishNeedsInput({
        tableInstanceId: table.tableInstanceId,
        tableDefId: table.tableDefId,
        periodKey,
        order: table.tableInstanceId,
        labelOffset: 0,
        cells: data.cells.map((cell, position) => ({
          rowKey: cell.rowKey,
          columnCode: cell.columnCode,
          level: cell.level === 'block' ? ('block' as const) : ('warn' as const),
          source: 'methodology' as const,
          methodologies: cell.methodologies,
          rowIndex: position,
          columnIndex: 0,
        })),
      });
      // ✎ Сервер обрізав перелік (стеля відповіді) — таблицю перевірено не до кінця: рядок «Cannot submit…» це каже.
      if (data.truncated) unknown += 1;
    });
    publishUnmountedTables(unknown);
    // `required` — масив нового посилання щорендеру; підпис — час даних кожного запиту.
  }, [requiredSignature, mountedSignature, tables, periodKey]);
  useEffect(() => () => publishUnmountedTables(0), []);

  return null;
}
