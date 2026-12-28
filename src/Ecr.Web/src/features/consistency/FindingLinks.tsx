import type { JSX } from 'react';
import { Anchor, Group } from '@mantine/core';
import { Link } from 'react-router-dom';
import { t } from '@/shared/i18n';
import { periodNameOf } from '@/features/documents/documentPeriod';
import { consistencyFindingParams } from './consistencyFindingText';
import { monthQuery } from '@/shared/documentMonth';

/** Links from a finding to its place. */
export interface FindingLink {
  /** Where to. */
  readonly to: string;

  /** Label in the interface language. */
  readonly label: string;
}

/** A positive integer from a substitution, otherwise `null` (`—`, empty, junk). */
function positive(value: string | undefined): number | null {
  if (value === undefined || !/^\d+$/.test(value)) return null;
  const number = Number(value);
  return number > 0 ? number : null;
}

/**
 * Finding links: the document for the period and the methodology — from the envelope substitutions (`documentId` + `period`/`periodKey`,
 * `methodologyId`). A finding without them (template structure, archive) — has no links.
 *
 * ⚠ Rights are not checked here: the document and methodology pages themselves refuse whoever cannot see them; the journal
 * only names the place that is already in the finding text.
 */
export function findingLinks(message: string): readonly FindingLink[] {
  const params = consistencyFindingParams(message);
  if (params === null) return [];

  const links: FindingLink[] = [];
  const documentId = positive(params.documentId);
  const period = positive(params.period ?? params.periodKey);
  if (documentId !== null && period !== null) {
    links.push({
      to: `/documents/${String(documentId)}?${monthQuery(period)}`,
      label: t('consistency.openDocument', { documentId: String(documentId), period: periodNameOf(period, params.periodKind) }),
    });
  }

  const methodologyId = positive(params.methodologyId);
  if (methodologyId !== null) {
    links.push({
      to: `/admin/methodologies/${String(methodologyId)}/versions`,
      label: t('consistency.openMethodology', { methodology: params.methodology ?? String(methodologyId) }),
    });
  }

  return links;
}

/** A finding link as a row; a click does not open the row drawer. */
export function FindingLinks({ message }: { readonly message: string }): JSX.Element | null {
  const links = findingLinks(message);
  if (links.length === 0) return null;

  return (
    <Group gap="sm" data-finding-links>
      {links.map((link) => (
        <Anchor key={link.to} component={Link} to={link.to} size="xs" onClick={(event) => event.stopPropagation()}>
          {link.label}
        </Anchor>
      ))}
    </Group>
  );
}
