import type { JSX } from 'react';
import { Button } from '@mantine/core';
import { Link } from 'react-router-dom';
import { t } from '@/shared/i18n';

/**
 * ✎ DOCUX (UI review 27.11): the empty state "No collection sources configured" on Mapping preview / Data pipeline / PI data —
 * with a transition to where sources are created (not with an empty entity choice and a second hint "Pick a source entity…").
 */
/** `href` — the address of the Sources screen from the page routes (`features` does not import `app`). */
export function SourcesSetupLink({ href }: { readonly href: string }): JSX.Element {
  return (
    <Button component={Link} to={href} variant="default" data-sources-setup-link="">
      {t('sources.goToSources')}
    </Button>
  );
}

/** Whether the entity list has already arrived and is empty: then there is no choice and no "choose an entity" hint. */
export function noSourcesYet(sources: readonly unknown[] | undefined): boolean {
  return sources !== undefined && sources.length === 0;
}
