import { neutralizeFormula, unescapeFormula } from '../grid/formulaGuard';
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
      line.push(cells.some((item) => sameCell(item, cell)) ? neutralizeFormula(mapText(mapOf(spec, cell))) : '');
    }

    lines.push(line.join('\t'));
  }

  return lines.join('\n');
}

/** Псевдонім, який редактор дає приєднанню сам (join1, join2…): така крапкова назва колонкою джерела не буває. */
const AUTO_ALIAS = /^join\d+$/;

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
  if (join === undefined && prefix !== null && AUTO_ALIAS.test(prefix)) {
    // join1.X без приєднання join1 у цьому джерелі — посилання на чуже приєднання: колонкою з крапкою не стає.
    return null;
  }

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
  return pasteResult(spec, text, selection).changes;
}

/** Результат вставки: зміни й кількість клітинок буфера, пропущених через посилання на приєднання, якого в джерелі немає. */
export interface PasteResult {
  changes: MapChange[];
  skipped: number;
}

export function pasteResult(spec: DatasetSpec, text: string, selection: readonly CellRef[]): PasteResult {
  const bounds = boundsOf(spec, selection);
  if (bounds === null) {
    return { changes: [], skipped: 0 };
  }

  const lines = text.replace(/\r\n?/g, '\n').split('\n');
  while (lines.length > 1 && lines[lines.length - 1] === '') {
    lines.pop();
  }

  const block = lines.map((line) => line.split('\t'));
  const aliases = (source: number): string[] => joinsOf(spec, source).map((join) => join.alias);
  const changes: MapChange[] = [];
  let skipped = 0;
  const take = (cell: CellRef, value: string): void => {
    const map = parseMapText(unescapeFormula(value), aliases(cell.source));
    if (map !== null) {
      changes.push({ cell, map });
    } else if (value.trim().length > 0) {
      skipped += 1;
    }
  };

  const single = block.length === 1 && block[0]?.length === 1 ? (block[0][0] ?? '') : null;
  if (single !== null) {
    for (const cell of liveCells(spec, selection)) {
      take(cell, single);
    }

    return { changes, skipped };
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

      take({ column: column.code, source }, value);
    });
  });

  return { changes, skipped };
}
