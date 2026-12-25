import type { JSX } from 'react';
import { Anchor, Text } from '@mantine/core';
import { Link } from 'react-router-dom';
import { routes } from '@/app/routes';
import { t } from '@/shared/i18n';
import { Timestamp } from '@/shared/ui/Timestamp';

interface ProblemSource {
  readonly id: number;
  readonly name: string;
  readonly connection: string;
  readonly reason: string;
  readonly gapFromUtc: string | null;
}

interface Named {
  readonly total: number;
  readonly items: readonly ProblemSource[];
}

/** `data` of a health check is an open dictionary, so its shape is checked here; `null` — the answer has no names. */
function namedOf(data: Readonly<Record<string, unknown>>): Named | null {
  const value = data['problemSources'];
  if (typeof value !== 'object' || value === null || !('items' in value) || !Array.isArray(value.items)) return null;

  const items = (value.items as readonly Partial<ProblemSource>[]).flatMap((item) =>
    typeof item.id === 'number' && typeof item.name === 'string'
      ? [
          {
            id: item.id,
            name: item.name,
            connection: item.connection ?? '',
            reason: item.reason ?? '',
            gapFromUtc: item.gapFromUtc ?? null,
          },
        ]
      : [],
  );
  const total = 'total' in value && typeof value.total === 'number' ? value.total : items.length;

  return items.length === 0 ? null : { total, items };
}

/** Keys as literals: the guard of the catalog does not accept a key built from the reason. */
function reasonText(reason: string): string {
  if (reason === 'Failed') return t('health.sources.reasonFailed');
  if (reason === 'NeverCollected') return t('health.sources.reasonNever');

  return t('health.sources.reasonGap');
}

/**
 * The entities behind the number in the card of the collection sources: name, connection, reason, link to the entity.
 *
 * ⚠ The names are only in the answer to a reader who may open the sources. Everyone else is told that, and whom to ask: a number
 * without an address left a person with nothing to do.
 */
export function ProblemSources({ data }: { readonly data: Readonly<Record<string, unknown>> }): JSX.Element | null {
  const named = namedOf(data);

  if (named === null) {
    const some = [data['failedSources'], data['sourcesWithGaps']].some((value) => typeof value === 'number' && value > 0);

    return some ? <Text size="sm">{t('health.sources.namesHidden')}</Text> : null;
  }

  const more = named.total - named.items.length;

  return (
    <>
      <ul className="ecr-health-sentences">
        {named.items.map((item) => (
          <li key={item.id} data-problem-source={item.id}>
            <Text size="sm" component="span">
              <Anchor component={Link} to={`${routes.adminSources.path}?entity=${String(item.id)}`} size="sm">
                {item.name}
              </Anchor>
              {` (${item.connection}) — ${reasonText(item.reason)}`}
              {item.gapFromUtc !== null && (
                <>
                  {` · ${t('health.sources.gapFrom')} `}
                  <Timestamp value={item.gapFromUtc} />
                </>
              )}
            </Text>
          </li>
        ))}
      </ul>
      {more > 0 && <Text size="sm">{t('health.sources.more', { count: String(more) })}</Text>}
    </>
  );
}
