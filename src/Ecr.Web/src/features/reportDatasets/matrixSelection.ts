import { joinsOf, mapOf, mapText, type CellRef, type DatasetMapSpec, type DatasetSpec } from './draftModel';

/** Зміна однієї клітинки матриці: нова відповідність або `null` — очистити. */
export interface MapChange {
  readonly cell: CellRef;
  readonly map: DatasetMapSpec | null;
}

export function sameCell(a: CellRef, b: CellRef): boolean {
  return a.source === b.source && a.column.toLowerCase() === b.column.toLowerCase();
}

function rowOf(spec: DatasetSpec, cell: CellRef): number {
  const wanted = cell.column.toLowerCase();
  return spec.columns.findIndex((column) => column.code.toLowerCase() === wanted);
}

/** Клітинки, що досі є в описі: колонку чи джерело могли прибрати, поки клітинка була виділена. */
export function liveCells(spec: DatasetSpec, cells: readonly CellRef[]): CellRef[] {
  return cells.filter((cell) => rowOf(spec, cell) >= 0 && cell.source >= 1 && cell.source <= spec.sources.length);
}

/** Прямокутник клітинок між двома кутами (Shift + клік), рядок за рядком. */
export function rectangle(spec: DatasetSpec, from: CellRef, to: CellRef): CellRef[] {
  const fromRow = rowOf(spec, from);
  const toRow = rowOf(spec, to);
  if (fromRow < 0 || toRow < 0) {
    return [to];
  }

  const cells: CellRef[] = [];
  for (let row = Math.min(fromRow, toRow); row <= Math.max(fromRow, toRow); row += 1) {
    const column = spec.columns[row];
    if (!column) {
      continue;
    }

    for (let source = Math.min(from.source, to.source); source <= Math.max(from.source, to.source); source += 1) {
      cells.push({ column: column.code, source });
    }
  }

  return cells;
}

/** Ctrl + клік: додає клітинку до виділення або знімає її. */
export function toggleCell(cells: readonly CellRef[], cell: CellRef): CellRef[] {
  return cells.some((item) => sameCell(item, cell)) ? cells.filter((item) => !sameCell(item, cell)) : [...cells, cell];
}

interface Bounds {
  readonly top: number;
  readonly left: number;
  readonly bottom: number;
  readonly right: number;
}

function boundsOf(spec: DatasetSpec, cells: readonly CellRef[]): Bounds | null {
  const live = liveCells(spec, cells);
  if (live.length === 0) {
    return null;
  }

  const rows = live.map((cell) => rowOf(spec, cell));
  const sources = live.map((cell) => cell.source);
  return {
    top: Math.min(...rows),
    bottom: Math.max(...rows),
    left: Math.min(...sources),
    right: Math.max(...sources),
  };
}

/**
 * Текст виділення для буфера: рядки через перенос, клітинки через табуляцію — той самий напис, що в матриці
 * ({@link mapText}), тож його можна вставити і в електронну таблицю. Клітинка поза виділенням чи незаповнена — порожня.
 */
export function copyText(spec: DatasetSpec, cells: readonly CellRef[]): string {
  const bounds = boundsOf(spec, cells);
  if (bounds === null) {
    return '';
  }

  const lines: string[] = [];
  for (let row = bounds.top; row <= bounds.bottom; row += 1) {
    const column = spec.columns[row];
    const line: string[] = [];
    for (let source = bounds.left; source <= bounds.right; source += 1) {
      const cell: CellRef = { column: column?.code ?? '', source };
      line.push(cells.some((item) => sameCell(item, cell)) ? mapText(mapOf(spec, cell)) : '');
    }

    lines.push(line.join('\t'));
  }

  return lines.join('\n');
}

/**
 * Розбирає напис клітинки назад у відповідність — обернене до {@link mapText}: `= 5` — стала, `@Month` — службове
 * значення, `∅` — порожньо, `A ▸ B` — перша непорожня, решта — колонка джерела. Префікс `псевдонім.` — приєднання, якщо
 * джерело-ціль таке має; інакше крапка лишається частиною назви. Порожній текст — `null`: клітинку не чіпати.
 * Чи є така колонка в джерелі, каже перевірка опису — як і для введеного руками.
 */
export function parseMapText(text: string, joinAliases: readonly string[]): DatasetMapSpec | null {
  const value = text.trim();
  if (value.length === 0) {
    return null;
  }

  if (value === '∅') {
    return { kind: 'Empty' };
  }

  if (value.startsWith('=')) {
    return { kind: 'Constant', value: value.slice(1).trim() };
  }

  if (value.startsWith('@')) {
    return { kind: 'Service', service: value.slice(1).trim() };
  }

  const parts = value
    .split('▸')
    .map((part) => part.trim())
    .filter((part) => part.length > 0);
  const first = parts[0];
  if (first === undefined) {
    return null;
  }

  const dot = first.indexOf('.');
  const prefix = dot > 0 ? first.slice(0, dot).toLowerCase() : null;
  const join = prefix === null ? undefined : joinAliases.find((alias) => alias.toLowerCase() === prefix);
  const strip = (part: string): string =>
    join !== undefined && part.toLowerCase().startsWith(`${join.toLowerCase()}.`) ? part.slice(join.length + 1) : part;
  const columns = parts.map(strip);

  if (columns.length === 1) {
    return {
      kind: 'Column',
      column: columns[0] ?? '',
      ...(join === undefined ? {} : { join }),
    };
  }

  return {
    kind: 'FirstNonEmpty',
    columns,
    ...(join === undefined ? {} : { join }),
  };
}

/**
 * Зміни від вставки тексту з буфера. Одна клітинка в буфері й кілька виділених — заповнює всі виділені. Інакше блок
 * лягає від лівого верхнього кута виділення; що не вміщається в матрицю — відкидається. Порожні клітинки буфера
 * нічого не стирають.
 */
export function pasteChanges(spec: DatasetSpec, text: string, selection: readonly CellRef[]): MapChange[] {
  const bounds = boundsOf(spec, selection);
  if (bounds === null) {
    return [];
  }

  const lines = text.replace(/\r\n?/g, '\n').split('\n');
  while (lines.length > 1 && lines[lines.length - 1] === '') {
    lines.pop();
  }

  const block = lines.map((line) => line.split('\t'));
  const aliases = (source: number): string[] => joinsOf(spec, source).map((join) => join.alias);
  const changes: MapChange[] = [];

  const single = block.length === 1 && block[0]?.length === 1 ? (block[0][0] ?? '') : null;
  if (single !== null) {
    for (const cell of liveCells(spec, selection)) {
      const map = parseMapText(single, aliases(cell.source));
      if (map !== null) {
        changes.push({ cell, map });
      }
    }

    return changes;
  }

  block.forEach((line, rowOffset) => {
    const column = spec.columns[bounds.top + rowOffset];
    if (!column) {
      return;
    }

    line.forEach((value, sourceOffset) => {
      const source = bounds.left + sourceOffset;
      if (source > spec.sources.length) {
        return;
      }

      const map = parseMapText(value, aliases(source));
      if (map !== null) {
        changes.push({ cell: { column: column.code, source }, map });
      }
    });
  });

  return changes;
}
