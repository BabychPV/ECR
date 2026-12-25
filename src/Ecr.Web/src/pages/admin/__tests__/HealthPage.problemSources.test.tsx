import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { HealthPage } from '@/pages/admin/HealthPage';

/**
 * F30: "Collection entities with a coverage gap: 4" named none of them and led nowhere. The card names each one, says why it is
 * there and links to its page; a reader without the right to the sources is told that the names exist and whom to ask.
 */

const Sentence = 'Collection entities never read or with a gap: 3.';

let data: Record<string, unknown>;

beforeEach(() => {
  vi.stubGlobal(
    'fetch',
    vi.fn(async () => {
      const report = {
        status: 'Degraded',
        totalDurationMs: 2,
        checks: [{ name: 'sources', status: 'Degraded', description: Sentence, durationMs: 1, data }],
      };

      return new Response(JSON.stringify(report), { status: 200, headers: { 'Content-Type': 'application/json' } });
    }),
  );
});

afterEach(() => {
  vi.unstubAllGlobals();
});

async function card(): Promise<HTMLElement> {
  render(
    <MantineProvider>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <MemoryRouter>
          <HealthPage />
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
  await screen.findAllByText(Sentence);

  return document.querySelector<HTMLElement>('[data-health-section="sources"]')!;
}

describe('the card of the collection sources', () => {
  /** Mutation: draw the names without `Link` — the addresses are missing. */
  it('names every entity, says why, and leads to its page', async () => {
    data = {
      activeSources: 9,
      failedSources: 1,
      sourcesWithGaps: 2,
      problemSources: {
        total: 5,
        items: [
          { id: 4, name: 'Boiler', connection: 'PLANT', reason: 'Failed', gapFromUtc: null },
          { id: 2, name: 'Pump station A', connection: 'PLANT', reason: 'Gap', gapFromUtc: '2026-03-04T05:00:00Z' },
          { id: 3, name: 'Tank farm', connection: 'YARD', reason: 'NeverCollected', gapFromUtc: null },
        ],
      },
    };
    const section = await card();

    const lines = [...section.querySelectorAll('[data-problem-source]')];
    expect(lines.map((line) => line.querySelector('a')?.textContent)).toEqual(['Boiler', 'Pump station A', 'Tank farm']);
    expect(lines.map((line) => line.querySelector('a')?.getAttribute('href'))).toEqual([
      '/admin/sources?entity=4',
      '/admin/sources?entity=2',
      '/admin/sources?entity=3',
    ]);
    expect(lines[0]?.textContent).toContain('(PLANT) — ⟦health.sources.reasonFailed⟧');
    expect(lines[1]?.textContent).toContain('⟦health.sources.reasonGap⟧');
    expect(lines[1]?.querySelector('time')?.getAttribute('dateTime')).toBe('2026-03-04T05:00:00Z');
    expect(lines[2]?.textContent).toContain('⟦health.sources.reasonNever⟧');
    // The list is cut by the server: how many are not shown is said.
    expect(section.textContent).toContain('⟦health.sources.more (count=2)⟧');
    expect(section.textContent).not.toContain('namesHidden');
  });

  it('without the names in the answer: says who sees them', async () => {
    data = { activeSources: 9, failedSources: 0, sourcesWithGaps: 3 };
    const section = await card();

    expect(section.textContent).toContain('⟦health.sources.namesHidden⟧');
    expect(section.querySelector('[data-problem-source]')).toBeNull();
  });

  /** Holds before the change too: a card that is yellow for another reason has no line about hidden names. */
  it('no entity needs attention: nothing is added', async () => {
    data = { activeSources: 9, failedSources: 0, sourcesWithGaps: 0 };
    const section = await card();

    expect(section.textContent).not.toContain('namesHidden');
    expect(section.querySelector('[data-problem-source]')).toBeNull();
  });
});
