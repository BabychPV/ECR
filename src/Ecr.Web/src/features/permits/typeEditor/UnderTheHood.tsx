import type { JSX } from 'react';
import { Text } from '@mantine/core';
import { t } from '@/shared/i18n';
import './typeEditor.css';

export interface UnderTheHoodProps {
  /** Table registry code (`PRM_<type>_<table>`). */
  readonly registryCode: string;
  /** Code of the header registry the table is part of; not set for the header itself. */
  readonly parentCode?: string | undefined;
}

/**
 * Collapsed «Under the hood» note (mockup: `E.Collapsible`): a type table is stored as a registry that
 * belongs to the header. A native `<details>`: expands from the keyboard and by a reader without React state.
 */
export function UnderTheHood({ registryCode, parentCode }: UnderTheHoodProps): JSX.Element {
  return (
    <details className="pt-hood">
      <summary>
        {t('permits.editor.hood.title')}
        <span>{registryCode}</span>
      </summary>
      <Text size="sm" mt="xs">
        {parentCode === undefined
          ? t('permits.editor.hood.noteHead', { registry: registryCode })
          : t('permits.editor.hood.note', { registry: registryCode, parent: parentCode })}
      </Text>
      <dl>
        <dt>{t('permits.editor.hood.registry')}</dt>
        <dd className="pt-mono">{registryCode}</dd>
        {parentCode !== undefined && (
          <>
            <dt>{t('permits.editor.hood.partOf')}</dt>
            <dd className="pt-mono">{parentCode}</dd>
          </>
        )}
        <dt>{t('permits.editor.hood.rows')}</dt>
        <dd>{t('permits.editor.hood.rowsValue')}</dd>
      </dl>
    </details>
  );
}
