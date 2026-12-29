import { useState, type JSX } from 'react';
import { Anchor, Text } from '@mantine/core';
import { t } from '@/shared/i18n';
import { formatNumber } from '@/shared/format/number';

/** How many views stand in the card before "Show all". */
const Shown = 3;

interface ViewWithoutNames {
  readonly view: string;
  readonly names: number;
}

/** `data` of a health check is an open dictionary, so its shape is checked here. */
function viewsOf(data: Readonly<Record<string, unknown>>): readonly ViewWithoutNames[] {
  const value = data['viewsWithoutNames'];
  if (!Array.isArray(value)) return [];

  return (value as readonly Partial<ViewWithoutNames>[]).flatMap(({ view, names }) =>
    typeof view === 'string' && typeof names === 'number' ? [{ view, names }] : [],
  );
}

/** Report views without room for their name columns: how many there are, a short list, and the way to a name. */
export function ViewsWithoutNames({ data }: { readonly data: Readonly<Record<string, unknown>> }): JSX.Element | null {
  const [all, setAll] = useState(false);
  const views = viewsOf(data);
  if (views.length === 0) return null;

  return (
    <>
      <Text size="sm" fw={600}>
        {t('health.reportviews.withoutNames', { count: formatNumber(views.length) })}
      </Text>
      <ul className="ecr-health-sentences" data-views-without-names="">
        {(all ? views : views.slice(0, Shown)).map(({ view, names }) => (
          <li key={view}>
            <Text size="sm" component="span" style={{ overflowWrap: 'anywhere' }}>
              <Text span inherit ff="monospace">
                {view}
              </Text>
              {` — ${t('health.reportviews.namesMissing', { count: formatNumber(names) })}`}
            </Text>
          </li>
        ))}
      </ul>
      {views.length > Shown && (
        <Anchor component="button" type="button" size="sm" style={{ alignSelf: 'flex-start' }} aria-expanded={all} onClick={() => setAll(!all)}>
          {all ? t('health.reportviews.showFew') : t('health.reportviews.showAll', { count: formatNumber(views.length) })}
        </Anchor>
      )}
      <Text size="sm" c="dimmed">
        {t('health.reportviews.namesHow')}
      </Text>
    </>
  );
}
