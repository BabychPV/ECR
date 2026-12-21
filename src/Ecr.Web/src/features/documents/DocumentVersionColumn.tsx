import type { JSX } from 'react';
import { Badge, Box, Group, Table, Text, UnstyledButton, VisuallyHidden } from '@mantine/core';
import { t } from '@/shared/i18n';
import { resolveTemplateVersion, type VersionSort, type VersionSource } from './documentVersion';

/**
 * "Version" column of the document list: the default document TEMPLATE version (`templateVersion`, contract RPT-STABLE).
 * ✎ Projects/Documents 08.11: the list is by year only — the per-month version (`templateVersionByPeriod`) and the "by
 * period" hint are no longer here.
 *
 * Layout: there is no separate column screen in `docs/design/hybrid/` — the style of the nearest "Issues" column
 * (muted text in the cell, "—" for unknown) + `Badge variant="outline"` from KIT for the version code.
 * ⛔ No version (`null`) — a visible "—" with an explanation in `title`, not an empty cell and not an invented "v0".
 */
export function DocumentVersionCell({ source }: { readonly source: VersionSource }): JSX.Element {
  const version = resolveTemplateVersion(source);

  if (version === null) {
    return (
      <Text c="dimmed" title={t('documents.versionUnknown')} data-document-version="none">
        —
      </Text>
    );
  }

  return (
    <Badge
      variant="outline"
      color="gray"
      radius="sm"
      size="sm"
      tt="none"
      // ⚠ Text - in the theme text colour: `outline` + `gray` in the light theme paints gray-6 (#868e96) on white, < AA
      // (real axe on the live stand); the border stays grey.
      c="var(--mantine-color-text)"
      data-document-version={version}
    >
      {t('documents.versionValue', { version })}
    </Badge>
  );
}

/**
 * Header of the sorting "Version" column. `aria-sort` on the column; the button has a label and a state in words.
 *
 * ⚠ The LOADED page is sorted (the server has no such parameter) - this is said in the button `title`, so the person does not consider
 * the order global.
 */
export function DocumentVersionTh({
  sort,
  onSort,
}: {
  readonly sort: VersionSort | null;
  readonly onSort: () => void;
}): JSX.Element {
  return (
    <Table.Th
      data-column="version"
      aria-sort={sort === null ? 'none' : sort === 'asc' ? 'ascending' : 'descending'}
    >
      <UnstyledButton
        onClick={onSort}
        title={t('documents.versionSortBy')}
        fz="inherit"
        fw="inherit"
        c="inherit"
        data-version-sort={sort ?? 'none'}
      >
        <Group gap="xs" wrap="nowrap">
          <span>{t('documents.versionColumn')}</span>
          <Box component="span" display="inline-flex" opacity={sort === null ? 0.35 : 1}>
            <svg width={10} height={10} viewBox="0 0 10 10" aria-hidden="true" focusable="false">
              {sort === 'asc' && <path d="M5 2 9 8H1z" fill="currentColor" />}
              {sort === 'desc' && <path d="M5 8 1 2h8z" fill="currentColor" />}
              {sort === null && <path d="M5 1 8 4H2zM5 9 2 6h6z" fill="currentColor" />}
            </svg>
          </Box>
          {sort !== null && (
            <VisuallyHidden>{sort === 'asc' ? t('documents.versionSortedAsc') : t('documents.versionSortedDesc')}</VisuallyHidden>
          )}
        </Group>
      </UnstyledButton>
    </Table.Th>
  );
}
