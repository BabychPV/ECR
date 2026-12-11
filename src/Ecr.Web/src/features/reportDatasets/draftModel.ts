import type { components } from '@/api/schema';

/** Опис набору — те саме значення, що зберігає чернетка і несе файл `ecr-report-dataset.json`. */
export type DatasetSpec = components['schemas']['ReportDatasetSpec'];
export type DatasetColumnSpec = components['schemas']['DatasetColumnSpec'];
export type DatasetSourceSpec = components['schemas']['DatasetSourceSpec'];
export type DatasetMapSpec = components['schemas']['DatasetMapSpec'];
export type DatasetColumnKind = components['schemas']['ReportDatasetColumnKind'];
export type DatasetSourceShape = components['schemas']['ReportDatasetSourceShape'];
export type DatasetSourceSchema = components['schemas']['DatasetSourceSchema'];
export type DatasetSourceColumn = components['schemas']['DatasetSourceColumn'];
export type DatasetMapProposal = components['schemas']['DatasetMapProposal'];
export type DatasetJoinSpec = components['schemas']['DatasetJoinSpec'];
export type DatasetJoinKind = components['schemas']['ReportDatasetJoinKind'];

/** Версія формату опису, яку пише редактор. */
export const DATASET_SPEC_SCHEMA = 1;

/**
 * Звідки читає джерело: таблиця шаблону або — для форми `CalcSubject` («Зовнішній розрахунок», integ-calc-pi-3) — вʼюха
 * потоку розрахунку `rpt.cs_<Код>`; тоді коди шаблону, аркуша й таблиці порожні, а потік — `calcSubjectCode`.
 */
export interface SourceRef {
  templateCode: string;
  sheetCode: string;
  tableCode: string;
  shape: DatasetSourceShape;
  calcSubjectCode?: string | null;
}

/** Потік розрахунку для джерела «Зовнішній розрахунок». */
export type DatasetCalcSubject = components['schemas']['DatasetCalcSubject'];

/** Псевдонім приєднання шапки дозволу, яке редактор додає джерелу «Зовнішній розрахунок» з типом дозволу. */
export const CALC_PERMIT_JOIN_ALIAS = 'permit';

/** Чи джерело читає потік розрахунку, а не таблицю шаблону. */
export function isCalcSubjectSource(source: Pick<DatasetSourceSpec, 'shape'>): boolean {
  return source.shape === 'CalcSubject';
}

/** Посилання на джерело опису (для колонок вʼюхи й автомапінгу). */
export function sourceRefOf(source: DatasetSourceSpec): SourceRef {
  return isCalcSubjectSource(source)
    ? { templateCode: '', sheetCode: '', tableCode: '', shape: 'CalcSubject', calcSubjectCode: source.calcSubjectCode ?? '' }
    : { templateCode: source.templateCode, sheetCode: source.sheetCode, tableCode: source.tableCode, shape: source.shape };
}

/** Посилання на потік розрахунку як джерело. */
export function calcSubjectRef(code: string): SourceRef {
  return { templateCode: '', sheetCode: '', tableCode: '', shape: 'CalcSubject', calcSubjectCode: code };
}

/** Клітинка матриці: колонка набору × джерело. `source` — номер джерела з 1, як у зауваженнях перевірки. */
export interface CellRef {
  column: string;
  source: number;
}

/** Зауваження смуги часу: джерело-наступник перетинається з попередником, має з ним дірку або межа не закрита. */
export interface TimelineIssue {
  kind: 'overlap' | 'gap' | 'open';
  /** Номер джерела-наступника (з 1). */
  source: number;
  /** Номер попередника (з 1). */
  previous: number;
}

/** Різниця контракту вʼюхи між діючою редакцією і чернеткою — те, що побачить автор звіту. */
export interface ContractDiff {
  added: string[];
  removed: string[];
  retyped: { code: string; from: DatasetColumnKind; to: DatasetColumnKind }[];
  reordered: boolean;
  sourcesBefore: number;
  sourcesAfter: number;
}

const CODE_PATTERN = /^[A-Za-z][A-Za-z0-9_]{0,99}$/;

/** Код набору чи колонки: латинська літера, далі літери, цифри й «_». Службові імена з «_» на початку — не для колонок. */
export function isValidCode(code: string): boolean {
  return CODE_PATTERN.test(code);
}

/** Порожній опис: колонки й джерела додають у редакторі. */
export function emptySpec(code: string, name: Record<string, string>, consumer: string | null = null): DatasetSpec {
  return { schema: DATASET_SPEC_SCHEMA, code, name, description: null, consumer, columns: [], sources: [] };
}

/**
 * Джерело без меж і відповідностей. Для потоку розрахунку з типом дозволу (`permitTypeCode`) — одразу з приєднанням шапки
 * дозволу за `_PermitId` рядка потоку (`permit`): колонки дозволу автор бере з нього, у вʼюху воно потрапляє лише тоді.
 */
export function newSource(ref: SourceRef, permitTypeCode: string | null = null): DatasetSourceSpec {
  const calc = ref.shape === 'CalcSubject';
  return {
    templateCode: calc ? '' : ref.templateCode,
    sheetCode: calc ? '' : ref.sheetCode,
    tableCode: calc ? '' : ref.tableCode,
    shape: ref.shape,
    ...(calc ? { calcSubjectCode: ref.calcSubjectCode ?? '' } : {}),
    label: null,
    fromYearMonth: null,
    toYearMonth: null,
    succeeds: null,
    templateVersions: null,
    rowFilter: null,
    joins:
      calc && permitTypeCode !== null && permitTypeCode.length > 0
        ? [
            {
              alias: CALC_PERMIT_JOIN_ALIAS,
              kind: 'PermitHeader',
              target: { permitType: permitTypeCode, table: null, registry: null, sheet: null },
              keys: [{ source: '_PermitId', target: '_EntryId', from: null, asOf: null }],
            },
          ]
        : null,
    map: {},
  };
}

/** Колонки проєкту вʼюхи потоку розрахунку (`rpt.cs_<Код>`): службові, хоч і без «_» (у наборі — `_ProjectId` / `_ProjectCode`). */
const CALC_PROJECT_COLUMNS: readonly string[] = ['ProjectId', 'ProjectCode'];

/** Колонки вʼюхи джерела, які стають колонками набору: без службових (`_…`, у потоку ще `ProjectId` і `ProjectCode`) і супутніх. */
export function dataColumns(schema: DatasetSourceSchema, shape: DatasetSourceShape = 'Wide'): DatasetSourceColumn[] {
  return schema.columns.filter(
    (column) =>
      !column.isService &&
      !column.isCompanion &&
      isValidCode(column.name) &&
      !(shape === 'CalcSubject' && CALC_PROJECT_COLUMNS.includes(column.name)),
  );
}

/** Набір «одна таблиця»: кожна колонка даних таблиці — колонка набору з тим самим кодом, змаплена один до одного. */
export function specFromTable(
  code: string,
  name: Record<string, string>,
  consumer: string | null,
  ref: SourceRef,
  schema: DatasetSourceSchema,
  permitTypeCode: string | null = null,
): DatasetSpec {
  const columns = dataColumns(schema, ref.shape);
  const source = newSource(ref, permitTypeCode);
  for (const column of columns) {
    source.map[column.name] = { kind: 'Column', column: column.name };
  }

  return {
    ...emptySpec(code, name, consumer),
    columns: columns.map((column) => ({ code: column.name, kind: column.kind })),
    sources: [source],
  };
}

function findKey(map: DatasetSourceSpec['map'], code: string): string | undefined {
  // Зазвичай ключ записано тим самим регістром, що й код колонки: тоді перебір усіх ключів не потрібен. Матриця питає
  // це для кожної клітинки на кожне малювання — на наборі з двох сотень колонок перебір давав десятки тисяч порівнянь.
  if (Object.hasOwn(map, code)) {
    return code;
  }

  const wanted = code.toLowerCase();
  return Object.keys(map).find((key) => key.toLowerCase() === wanted);
}

/** Відповідність клітинки; `undefined` — клітинку не заповнено. Коди колонок порівнюються без регістру, як на сервері. */
export function mapOf(spec: DatasetSpec, cell: CellRef): DatasetMapSpec | undefined {
  const source = spec.sources[cell.source - 1];
  if (!source) {
    return undefined;
  }

  const key = findKey(source.map, cell.column);
  return key === undefined ? undefined : source.map[key];
}

/** Ставить одну відповідність у кілька клітинок; `null` — очищує їх. */
export function setMap(spec: DatasetSpec, cells: readonly CellRef[], map: DatasetMapSpec | null): DatasetSpec {
  const sources = spec.sources.map((source, index) => {
    const mine = cells.filter((cell) => cell.source === index + 1);
    if (mine.length === 0) {
      return source;
    }

    const next = { ...source.map };
    for (const cell of mine) {
      const key = findKey(next, cell.column);
      if (key !== undefined) {
        delete next[key];
      }

      if (map !== null) {
        next[cell.column] = { ...map };
      }
    }

    return { ...source, map: next };
  });

  return { ...spec, sources };
}

/** Клітинки без відповідності: колонка набору буде порожня для рядків цього джерела. */
export function unmappedCells(spec: DatasetSpec): CellRef[] {
  const result: CellRef[] = [];
  spec.sources.forEach((source, index) => {
    for (const column of spec.columns) {
      if (findKey(source.map, column.code) === undefined) {
        result.push({ column: column.code, source: index + 1 });
      }
    }
  });
  return result;
}

/** Чи є в наборі колонка з таким кодом (без регістру). */
export function hasColumn(spec: DatasetSpec, code: string): boolean {
  const wanted = code.toLowerCase();
  return spec.columns.some((column) => column.code.toLowerCase() === wanted);
}

/** Додає колонку в кінець; колонку з наявним кодом не дублює. */
export function addColumn(spec: DatasetSpec, column: DatasetColumnSpec): DatasetSpec {
  return hasColumn(spec, column.code) ? spec : { ...spec, columns: [...spec.columns, column] };
}

/** Змінює колонку; зміна коду переносить її відповідності в усіх джерелах. */
export function updateColumn(spec: DatasetSpec, code: string, patch: Partial<DatasetColumnSpec>): DatasetSpec {
  const current = spec.columns.find((column) => column.code === code);
  if (!current) {
    return spec;
  }

  const nextCode = patch.code ?? code;
  if (nextCode !== code && spec.columns.some((column) => column !== current && column.code.toLowerCase() === nextCode.toLowerCase())) {
    return spec;
  }

  const columns = spec.columns.map((column) => (column === current ? { ...column, ...patch } : column));
  if (nextCode === code) {
    return { ...spec, columns };
  }

  const sources = spec.sources.map((source) => {
    const key = findKey(source.map, code);
    if (key === undefined) {
      return source;
    }

    const { [key]: moved, ...rest } = source.map;
    return moved === undefined ? source : { ...source, map: { ...rest, [nextCode]: moved } };
  });
  return { ...spec, columns, sources };
}

/** Прибирає колонку разом із її відповідностями. */
export function removeColumn(spec: DatasetSpec, code: string): DatasetSpec {
  const sources = spec.sources.map((source) => {
    const key = findKey(source.map, code);
    if (key === undefined) {
      return source;
    }

    const { [key]: _dropped, ...rest } = source.map;
    return { ...source, map: rest };
  });
  return { ...spec, columns: spec.columns.filter((column) => column.code !== code), sources };
}

/**
 * Прибирає кілька колонок разом з їхніми відповідностями за один прохід (а не N разів по `removeColumn`: на 500+
 * колонках це N копій усіх карт відповідностей). Коди порівнюються без регістру, як усюди в описі.
 */
export function removeColumns(spec: DatasetSpec, codes: Iterable<string>): DatasetSpec {
  const drop = new Set<string>();
  for (const code of codes) {
    drop.add(code.toLowerCase());
  }

  if (!spec.columns.some((column) => drop.has(column.code.toLowerCase()))) {
    return spec;
  }

  const sources = spec.sources.map((source) => {
    const keys = Object.keys(source.map);
    if (!keys.some((key) => drop.has(key.toLowerCase()))) {
      return source;
    }

    const map: DatasetSourceSpec['map'] = {};
    for (const key of keys) {
      const item = source.map[key];
      if (item !== undefined && !drop.has(key.toLowerCase())) {
        map[key] = item;
      }
    }

    return { ...source, map };
  });
  return { ...spec, columns: spec.columns.filter((column) => !drop.has(column.code.toLowerCase())), sources };
}

/** Куди зсунути вибрані колонки: на одне місце чи до краю переліку. */
export type ColumnShift = 'up' | 'down' | 'start' | 'end';

/**
 * Зсуває вибрані колонки разом, зберігаючи їхній взаємний порядок. «Вгору/вниз» — на одне місце (блок, що вже впирається
 * в край, стоїть), «на початок/в кінець» — стискає вибране до краю переліку.
 */
export function moveColumns(spec: DatasetSpec, codes: Iterable<string>, shift: ColumnShift): DatasetSpec {
  const picked = new Set<string>();
  for (const code of codes) {
    picked.add(code.toLowerCase());
  }

  const isPicked = (column: DatasetColumnSpec): boolean => picked.has(column.code.toLowerCase());
  const before = spec.columns;
  let columns: DatasetColumnSpec[];
  if (shift === 'start' || shift === 'end') {
    const chosen = before.filter(isPicked);
    const rest = before.filter((column) => !isPicked(column));
    columns = shift === 'start' ? [...chosen, ...rest] : [...rest, ...chosen];
  } else {
    columns = [...before];
    if (shift === 'up') {
      for (let at = 1; at < columns.length; at += 1) {
        const current = columns[at];
        const previous = columns[at - 1];
        if (current !== undefined && previous !== undefined && isPicked(current) && !isPicked(previous)) {
          columns[at - 1] = current;
          columns[at] = previous;
        }
      }
    } else {
      for (let at = columns.length - 2; at >= 0; at -= 1) {
        const current = columns[at];
        const next = columns[at + 1];
        if (current !== undefined && next !== undefined && isPicked(current) && !isPicked(next)) {
          columns[at + 1] = current;
          columns[at] = next;
        }
      }
    }
  }

  return columns.every((column, at) => column === before[at]) ? spec : { ...spec, columns };
}

/** Переставляє колонку на місце `toIndex` (порядок колонок — порядок у вʼюсі). */
export function moveColumn(spec: DatasetSpec, code: string, toIndex: number): DatasetSpec {
  const from = spec.columns.findIndex((column) => column.code === code);
  if (from < 0) {
    return spec;
  }

  const target = Math.max(0, Math.min(spec.columns.length - 1, toIndex));
  if (target === from) {
    return spec;
  }

  const columns = [...spec.columns];
  const [moved] = columns.splice(from, 1);
  if (moved === undefined) {
    return spec;
  }

  columns.splice(target, 0, moved);
  return { ...spec, columns };
}

/**
 * Додає джерело в кінець. Пропозиції автомапінгу стають відповідностями лише для колонок, яким сервер знайшов пару;
 * решта клітинок лишається незаповненою — їх видно в матриці.
 */
export function addSource(spec: DatasetSpec, source: DatasetSourceSpec, proposals: readonly DatasetMapProposal[] = []): DatasetSpec {
  const map = { ...source.map };
  for (const proposal of proposals) {
    if (proposal.sourceColumn !== null && hasColumn(spec, proposal.columnCode) && findKey(map, proposal.columnCode) === undefined) {
      map[proposal.columnCode] = { kind: 'Column', column: proposal.sourceColumn };
    }
  }

  return { ...spec, sources: [...spec.sources, { ...source, map }] };
}

/** Змінює властивості джерела (межі, підпис, наступництво). */
export function updateSource(spec: DatasetSpec, ordinal: number, patch: Partial<DatasetSourceSpec>): DatasetSpec {
  return { ...spec, sources: spec.sources.map((source, index) => (index + 1 === ordinal ? { ...source, ...patch } : source)) };
}

/** Прибирає джерело; посилання «продовжує джерело N» в інших джерелах зсуваються або знімаються. */
export function removeSource(spec: DatasetSpec, ordinal: number): DatasetSpec {
  const sources = spec.sources
    .filter((_, index) => index + 1 !== ordinal)
    .map((source) => {
      if (source.succeeds === null || source.succeeds === undefined) {
        return source;
      }

      if (source.succeeds === ordinal) {
        return { ...source, succeeds: null };
      }

      return source.succeeds > ordinal ? { ...source, succeeds: source.succeeds - 1 } : source;
    });
  return { ...spec, sources };
}

/** Чи схоже число на місяць `yyyymm` (ті самі межі, що приймає сервер). */
export function isYearMonth(value: number): boolean {
  const month = value % 100;
  const year = Math.trunc(value / 100);
  return Number.isInteger(value) && year >= 1900 && year <= 2999 && month >= 1 && month <= 12;
}

/** Наступний місяць за `yyyymm`. */
export function nextYearMonth(value: number): number {
  return value % 100 === 12 ? (Math.trunc(value / 100) + 1) * 100 + 1 : value + 1;
}

/** Попередній місяць перед `yyyymm`. */
export function previousYearMonth(value: number): number {
  return value % 100 === 1 ? (Math.trunc(value / 100) - 1) * 100 + 12 : value - 1;
}

/** Ставить межу джерела; `null` — межа відкрита. */
export function setBoundary(spec: DatasetSpec, ordinal: number, edge: 'from' | 'to', yearMonth: number | null): DatasetSpec {
  return updateSource(spec, ordinal, edge === 'from' ? { fromYearMonth: yearMonth } : { toYearMonth: yearMonth });
}

/**
 * Додає джерело-наступника: попередник закривається місяцем перед `fromYearMonth`, нове джерело починається з нього й
 * позначається наступником — так межі не перетнуться і не лишать дірки.
 */
export function addSuccessor(
  spec: DatasetSpec,
  previous: number,
  source: DatasetSourceSpec,
  fromYearMonth: number,
  proposals: readonly DatasetMapProposal[] = [],
): DatasetSpec {
  const closed = setBoundary(spec, previous, 'to', previousYearMonth(fromYearMonth));
  return addSource(closed, { ...source, fromYearMonth, succeeds: previous }, proposals);
}

/** Зауваження смуги часу — те саме правило, що перевіряє сервер для джерел-наступників. */
export function timelineIssues(spec: DatasetSpec): TimelineIssue[] {
  const result: TimelineIssue[] = [];
  spec.sources.forEach((next, index) => {
    const ordinal = index + 1;
    const previous = next.succeeds;
    if (previous === null || previous === undefined || previous < 1 || previous > spec.sources.length || previous === ordinal) {
      return;
    }

    const prev = spec.sources[previous - 1];
    if (!prev) {
      return;
    }

    if (prev.toYearMonth === null || next.fromYearMonth === null) {
      result.push({ kind: 'open', source: ordinal, previous });
      return;
    }

    const expected = nextYearMonth(prev.toYearMonth);
    if (next.fromYearMonth < expected) {
      result.push({ kind: 'overlap', source: ordinal, previous });
    } else if (next.fromYearMonth > expected) {
      result.push({ kind: 'gap', source: ordinal, previous });
    }
  });
  return result;
}

/** Що зміниться для автора звіту після публікації чернетки. Без діючої редакції всі колонки — нові. */
export function contractDiff(published: DatasetSpec | null, draft: DatasetSpec): ContractDiff {
  const before = new Map((published?.columns ?? []).map((column) => [column.code.toLowerCase(), column]));
  const after = new Map(draft.columns.map((column) => [column.code.toLowerCase(), column]));

  const added = draft.columns.filter((column) => !before.has(column.code.toLowerCase())).map((column) => column.code);
  const removed = (published?.columns ?? []).filter((column) => !after.has(column.code.toLowerCase())).map((column) => column.code);
  const retyped = draft.columns.flatMap((column) => {
    const old = before.get(column.code.toLowerCase());
    return old && old.kind !== column.kind ? [{ code: column.code, from: old.kind, to: column.kind }] : [];
  });

  const keptBefore = (published?.columns ?? []).filter((column) => after.has(column.code.toLowerCase())).map((column) => column.code.toLowerCase());
  const keptAfter = draft.columns.filter((column) => before.has(column.code.toLowerCase())).map((column) => column.code.toLowerCase());

  return {
    added,
    removed,
    retyped,
    reordered: keptBefore.join('|') !== keptAfter.join('|'),
    sourcesBefore: published?.sources.length ?? 0,
    sourcesAfter: draft.sources.length,
  };
}

/** Короткий напис відповідності для клітинки матриці. */
export function mapText(map: DatasetMapSpec | undefined): string {
  if (!map) {
    return '';
  }

  const prefix = map.join ? `${map.join}.` : '';
  switch (map.kind) {
    case 'Column':
      return `${prefix}${map.column ?? ''}`;
    case 'FirstNonEmpty':
      return (map.columns ?? []).map((column) => `${prefix}${column}`).join(' ▸ ');
    case 'Constant':
      return `= ${map.value ?? ''}`;
    case 'Service':
      return `@${map.service ?? ''}`;
    default:
      return '∅';
  }
}

/** Розбирає файл опису: потрібен JSON-обʼєкт; решту перевіряє сервер тими самими правилами, що й чернетку. */
export function parseSpecText(text: string): DatasetSpec | null {
  try {
    const value: unknown = JSON.parse(text);
    return typeof value === 'object' && value !== null && !Array.isArray(value) ? (value as DatasetSpec) : null;
  } catch {
    return null;
  }
}

/** Псевдонім вбудованого приєднання шапки документа: є в кожному джерелі без опису, власним приєднанням не займається. */
export const HEADER_JOIN_ALIAS = 'header';

/** Найбільше приєднань на джерело (та сама стеля, що на сервері). */
export const MAX_JOINS_PER_SOURCE = 6;

const ALIAS_PATTERN = /^[A-Za-z][A-Za-z0-9_]{0,63}$/;

/** Псевдонім приєднання: латинська літера, далі літери, цифри й «_», до 64; `header` зарезервовано. */
export function isValidJoinAlias(alias: string): boolean {
  return ALIAS_PATTERN.test(alias) && alias.toLowerCase() !== HEADER_JOIN_ALIAS;
}

/** Приєднання джерела (порожній перелік, якщо їх немає). */
export function joinsOf(spec: DatasetSpec, ordinal: number): DatasetJoinSpec[] {
  return spec.sources[ordinal - 1]?.joins ?? [];
}

/** Вільний псевдонім для нового приєднання: `join1`, `join2`… */
export function nextJoinAlias(joins: readonly DatasetJoinSpec[]): string {
  const taken = new Set(joins.map((join) => join.alias.toLowerCase()));
  let n = joins.length + 1;
  while (taken.has(`join${String(n)}`)) {
    n += 1;
  }

  return `join${String(n)}`;
}

/** Додає приєднання в кінець; понад стелю — без змін. */
export function addJoin(spec: DatasetSpec, ordinal: number, join: DatasetJoinSpec): DatasetSpec {
  const joins = joinsOf(spec, ordinal);
  return joins.length >= MAX_JOINS_PER_SOURCE ? spec : updateSource(spec, ordinal, { joins: [...joins, join] });
}

function retargetMaps(source: DatasetSourceSpec, alias: string, next: string | null): DatasetSourceSpec['map'] {
  const map: DatasetSourceSpec['map'] = {};
  for (const [code, item] of Object.entries(source.map)) {
    if (item.join !== alias) {
      map[code] = item;
    } else if (next !== null) {
      map[code] = { ...item, join: next };
    }
  }

  return map;
}

/**
 * Змінює приєднання за місцем у переліку. Зміна псевдоніма переносить на нього відповідності, що брали колонки з цього
 * приєднання; зміна виду чи цілі скидає ключі — колонки іншої вʼюхи інші.
 */
export function updateJoin(spec: DatasetSpec, ordinal: number, index: number, patch: Partial<DatasetJoinSpec>): DatasetSpec {
  const source = spec.sources[ordinal - 1];
  const current = source?.joins?.[index];
  if (!source || !current) {
    return spec;
  }

  const next = { ...current, ...patch };
  const joins = (source.joins ?? []).map((join, at) => (at === index ? next : join));
  const map = next.alias === current.alias ? source.map : retargetMaps(source, current.alias, next.alias);
  return updateSource(spec, ordinal, { joins, map });
}

/** Прибирає приєднання разом із відповідностями, що брали з нього колонки (ті клітинки стають незаповненими). */
export function removeJoin(spec: DatasetSpec, ordinal: number, index: number): DatasetSpec {
  const source = spec.sources[ordinal - 1];
  const current = source?.joins?.[index];
  if (!source || !current) {
    return spec;
  }

  const joins = (source.joins ?? []).filter((_, at) => at !== index);
  return updateSource(spec, ordinal, { joins: joins.length === 0 ? null : joins, map: retargetMaps(source, current.alias, null) });
}

/** Скільки клітинок джерела беруть колонки з цього приєднання. */
export function joinUsage(spec: DatasetSpec, ordinal: number, alias: string): number {
  const source = spec.sources[ordinal - 1];
  return source ? Object.values(source.map).filter((item) => item.join === alias).length : 0;
}

/**
 * Колонки даних вʼюхи джерела, яких це джерело ще не читає: жодна клітинка джерела (колонка чи «перша непорожня»,
 * без приєднання) на них не посилається. Саме вони зʼявляються, коли таблиця шаблону росте новою версією.
 */
export function unreadSourceColumns(spec: DatasetSpec, ordinal: number, schema: DatasetSourceSchema): DatasetSourceColumn[] {
  const source = spec.sources[ordinal - 1];
  if (!source) {
    return [];
  }

  const read = new Set<string>();
  for (const map of Object.values(source.map)) {
    if (map.join !== null && map.join !== undefined && map.join.length > 0) {
      continue;
    }

    for (const name of [map.column, ...(map.columns ?? [])]) {
      if (name !== null && name !== undefined) {
        read.add(name.toLowerCase());
      }
    }
  }

  return dataColumns(schema).filter((column) => !read.has(column.name.toLowerCase()));
}

/**
 * Додає в набір усі непрочитані колонки джерела: нова колонка набору з тим самим кодом і видом, змаплена на це
 * джерело один до одного. Якщо колонка з таким кодом у наборі вже є, заповнюється лише порожня клітинка цього джерела —
 * наявну відповідність не перезаписує. Клітинки інших джерел лишаються незаповненими й видні в матриці.
 */
export function addUnreadColumns(spec: DatasetSpec, ordinal: number, schema: DatasetSourceSchema): DatasetSpec {
  let next = spec;
  for (const column of unreadSourceColumns(spec, ordinal, schema)) {
    const existing = next.columns.find((item) => item.code.toLowerCase() === column.name.toLowerCase());
    const code = existing?.code ?? column.name;
    if (existing === undefined) {
      next = addColumn(next, { code, kind: column.kind });
    } else if (mapOf(next, { column: code, source: ordinal }) !== undefined) {
      continue;
    }

    next = setMap(next, [{ column: code, source: ordinal }], { kind: 'Column', column: column.name });
  }

  return next;
}
