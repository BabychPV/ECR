import type { JSX } from 'react';
import { Anchor } from '@mantine/core';
import { Link } from 'react-router-dom';
import { t } from '@/shared/i18n';

/**
 * A link from the registry constructor to its master-detail editor (`ФВ-8.16`).
 *
 * ⚠ Always shown, not only for a registry with parts: the description carries no incoming relations, and
 * to learn whether a registry has parts one can only read its neighbours — the editor page itself does this
 * and honestly says "no parts".
 */
export function CompositionEditorLink({ code }: { readonly code: string }): JSX.Element {
  return (
    <Anchor component={Link} to={`/admin/registries/${encodeURIComponent(code)}/composition`} size="sm">
      {t('registries.rc816.openEditor')}
    </Anchor>
  );
}
