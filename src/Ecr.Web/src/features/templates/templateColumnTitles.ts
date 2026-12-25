import type { components } from '@/api/schema';
import { localized } from '@/shared/i18n/localized';
import { columnTitles, titleText, type ColumnTitle } from '@/features/grid/columnTitle';

type HeaderGroup = components['schemas']['TemplateHeaderGroupDto'];

/** `columnTitles` for a table of a template, whose groups come with their labels in all languages. */
export function templateColumnTitles(
  columns: readonly { readonly code: string; readonly header: string; readonly headerGroupId?: number | null | undefined }[],
  groups: readonly HeaderGroup[] | undefined,
): ReadonlyMap<string, ColumnTitle> {
  return columnTitles(
    columns.map(({ code, header, headerGroupId }) => ({ code, header, headerGroupId: headerGroupId ?? null })),
    groups?.map(({ id, parentId, labelL10n }) => ({ id, parentId: parentId ?? null, label: localized(labelL10n) })),
  );
}

export { titleText };
