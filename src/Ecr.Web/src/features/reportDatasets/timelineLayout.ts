import type { DatasetSpec } from './draftModel';

/** Смуга одного джерела на спільній осі місяців: частки ширини осі (0..1). */
export interface TimelineBar {
  readonly ordinal: number;
  /** Лівий край смуги, частка ширини осі. */
  readonly left: number;
  /** Ширина смуги, частка ширини осі. */
  readonly width: number;
  /** Межі «від» немає: джерело діє від початку — смуга тягнеться до лівого краю осі. */
  readonly openStart: boolean;
  /** Межі «до» немає: джерело діє й далі — смуга тягнеться до правого краю осі. */
  readonly openEnd: boolean;
}

/** Розкладка смуги часу: вісь у роках і смуга на кожне джерело. */
export interface TimelineLayout {
  /** Роки, з яких починаються поділки осі, і їхнє місце (частка ширини осі). */
  readonly ticks: readonly { readonly year: number; readonly left: number }[];
  readonly bars: readonly TimelineBar[];
  /** Перший місяць осі (суцільний номер, див. `monthIndex`) і її довжина в місяцях: щоб перевести місце на осі в місяць. */
  readonly first: number;
  readonly span: number;
}

/** Вісь, зафіксована на час перетягування межі: інакше вона стискалась би під курсором. */
export interface TimelineAxis {
  readonly first: number;
  readonly span: number;
}

/** Запас осі з відкритого боку, місяців: без нього відкрита смуга не відрізнялась би від закритої краєм осі. */
const OPEN_PAD_MONTHS = 6;

/** Номер місяця на суцільній осі: `202607` → `2026 * 12 + 6`. */
export function monthIndex(yearMonth: number): number {
  return Math.floor(yearMonth / 100) * 12 + (yearMonth % 100) - 1;
}

/** Обернене до {@link monthIndex}: суцільний номер місяця → `yyyymm`. */
export function yearMonthAt(index: number): number {
  return Math.floor(index / 12) * 100 + (index % 12) + 1;
}

/** Місяць під точкою осі (частка ширини 0..1), округлений до межі місяців. */
export function monthAtShare(axis: TimelineAxis, share: number): number {
  return axis.first + Math.round(Math.min(Math.max(share, 0), 1) * axis.span);
}

/**
 * Розкладає межі джерел на спільну вісь. Вісь — від найранішої до найпізнішої названої межі, із запасом з того боку, де
 * хоч одне джерело відкрите. Жодної межі не названо — `null`: малювати нічого, усі джерела діють завжди.
 */
export function timelineLayout(spec: DatasetSpec, axis?: TimelineAxis): TimelineLayout | null {
  const edges = spec.sources.flatMap((source) =>
    [source.fromYearMonth, source.toYearMonth].filter((value): value is number => value !== null && value !== undefined),
  );
  if (edges.length === 0) {
    return null;
  }

  const anyOpenStart = spec.sources.some((source) => source.fromYearMonth === null || source.fromYearMonth === undefined);
  const anyOpenEnd = spec.sources.some((source) => source.toYearMonth === null || source.toYearMonth === undefined);
  const first = axis?.first ?? Math.min(...edges.map(monthIndex)) - (anyOpenStart ? OPEN_PAD_MONTHS : 0);
  // Місяць «до» входить у межу: кінець смуги — початок наступного місяця.
  const last = axis === undefined ? Math.max(...edges.map(monthIndex)) + 1 + (anyOpenEnd ? OPEN_PAD_MONTHS : 0) : axis.first + axis.span;
  const span = Math.max(last - first, 1);

  const bars = spec.sources.map((source, index): TimelineBar => {
    const from = source.fromYearMonth ?? null;
    const to = source.toYearMonth ?? null;
    const openStart = from === null;
    const openEnd = to === null;
    const start = from === null ? first : monthIndex(from);
    const end = to === null ? last : monthIndex(to) + 1;
    return {
      ordinal: index + 1,
      left: (start - first) / span,
      // Межі навиворіт («від» пізніше за «до») — ширини немає; про це каже перевірка опису, смуга просто порожня.
      width: Math.max(end - start, 0) / span,
      openStart,
      openEnd,
    };
  });

  const ticks: { year: number; left: number }[] = [];
  for (let year = Math.ceil(first / 12); year * 12 < last; year += 1) {
    ticks.push({ year, left: (year * 12 - first) / span });
  }

  return { ticks, bars, first, span };
}
