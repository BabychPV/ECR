import { formatMonthName } from '@/shared/format';
import { groupPathOf, PathSeparator, type HeaderGroupInput } from './headerGroups';

/*
 * The name of a column where it stands without its header rows: lists to choose from, marks of a filter. In a table of a year «Plan» is there
 * twelve times, so the group it stands under, or its month, is said beside it.
 */
export interface ColumnTitle {
  readonly name: string;
  /** What tells it from the other columns; empty - the name says it all. */
  readonly where: string;
}

interface TitledColumn {
  readonly code: string;
  readonly header: string;
  readonly headerGroupId?: number | null;
}

const same = (a: string, b: string): boolean => a.trim().toLocaleLowerCase() === b.trim().toLocaleLowerCase();

/** The titles of all columns of a table, by code. */
export function columnTitles(
  columns: readonly TitledColumn[],
  groups: readonly HeaderGroupInput[] | null | undefined,
  months?: ReadonlyMap<string, { readonly monthNumber: number }>,
): ReadonlyMap<string, ColumnTitle> {
  const byId = new Map((groups ?? []).map((group) => [group.id, group]));
  const titles = new Map<string, ColumnTitle>();
  for (const column of columns) {
    const path = groupPathOf(column.headerGroupId, byId).map((group) => group.label).filter((label) => !same(label, column.header));
    titles.set(column.code, { name: column.header, where: path.join(PathSeparator) });
  }

  // Still alike: the month, and where the template has none, the code.
  for (const tell of [(code: string): string => formatMonthName(months?.get(code)?.monthNumber ?? 0), (code: string): string => code]) {
    const seen = new Map<string, number>();
    for (const title of titles.values()) seen.set(titleText(title), (seen.get(titleText(title)) ?? 0) + 1);
    for (const [code, title] of titles) {
      if ((seen.get(titleText(title)) ?? 0) < 2) continue;
      const more = tell(code);
      if (more !== '') titles.set(code, { ...title, where: title.where === '' ? more : `${title.where}${PathSeparator}${more}` });
    }
  }

  return titles;
}

/** «Plan · January»; empty for a column that is not there. */
export function titleText(title: ColumnTitle | undefined): string {
  return title === undefined ? '' : title.where === '' ? title.name : `${title.name} · ${title.where}`;
}
