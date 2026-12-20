import type { JSX } from 'react';
import { MultiSelect } from '@mantine/core';
import { readerOnlyDescription } from '@/shared/ui/FilterBar';
import { t } from '@/shared/i18n';

/**
 * Multi-select of template versions in the document list filter panel — a separate lazy chunk (`D-132`): `MultiSelect`
 * pulls in `OptionsDropdown` (≈7 KB gzip together), and the list chunk was at the 250 KB limit.
 */
export function DocumentVersionFilter({
  versionOptions,
  versions,
  onChange,
}: {
  readonly versionOptions: readonly string[];
  readonly versions: readonly string[];
  readonly onChange: (versions: string[]) => void;
}): JSX.Element {
  return (
      <MultiSelect
        size="xs"
        miw={160}
        maw={260}
        label={t('documents.versionColumn')}
        description={t('documents.versionFilterHint')}
        styles={readerOnlyDescription}
        placeholder={versions.length === 0 ? t('documents.versionAll') : undefined}
        data={[...new Set([...versionOptions, ...versions])].map((version) => ({
          value: version,
          label: t('documents.versionValue', { version }),
        }))}
        value={[...versions]}
        onChange={onChange}
        clearable
        data-version-filter=""
      />
  );
}
