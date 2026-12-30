import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, screen, waitFor, within } from '@testing-library/react';
import { Administrator, connection, item, openSources, pagePaths, run, serve } from './sourcesPageServer';

/** F294: connections on the left, one thing at a time on the right; the addresses from before go on working. */

const A = connection(1, 'PI_A');
const B = connection(2, 'PI_B');
const Failed = { errorMessage: 'The source did not answer in 300 s.', finishedAt: '2026-12-27T06:00:00Z', pointsRetrieved: 0, startedAt: '2026-12-27T05:00:00Z', status: 'Failed' };
const DayAgo = (days: number): string => new Date(Date.now() - days * 86_400_000).toISOString();

const rows = (): string[] => [...document.querySelectorAll('[data-connection-entity]')].map((node) => node.getAttribute('data-connection-entity') ?? '');
const link = (selector: string): Element => {
  const node = document.querySelector(selector);
  if (node === null) throw new Error(`no ${selector}`);

  return node;
};
const ready = async (): Promise<void> => {
  await waitFor(() => expect(document.querySelector('[data-reads]')).not.toBeNull(), { timeout: 10_000 });
};

afterEach(() => vi.unstubAllGlobals());

// The setup columns come in a chunk of their own: its first import is not the time under test.
beforeAll(async () => {
  await import('@/features/integration/SourceEntitiesTab');
}, 60_000);

describe('Sources: opening', () => {
  it('asks for the same number of things with 1 and with 10 connections and items', async () => {
    const count = async (n: number): Promise<string[]> => {
      const sources = Array.from({ length: n }, (_, index) => connection(index + 1, `PI_${String(index)}`));
      const asked = serve({
        connections: sources,
        items: sources.map((source, index) =>
          item(index + 1, source, { target: { kind: 'Calculation', id: index + 1, code: `CALC_${String(index)}`, nameL10n: null, methodologyId: 5, methodologyCode: 'M' } }),
        ),
      });
      openSources();
      await waitFor(() => expect(rows()).toHaveLength(n));
      const paths = pagePaths(asked);
      cleanup();

      return paths;
    };

    const one = await count(1);
    expect(one).toEqual(['/api/v1/collection-schedules', '/api/v1/data-sources', '/api/v1/sources']);
    expect(await count(10)).toEqual(one);
  });

  it('shows problems first, and counts them on the left by connection', async () => {
    serve({
      connections: [B, A],
      items: [
        item(1, A),
        item(2, B, { oldestGap: DayAgo(2) }),
        item(3, A, { lastRun: Failed }),
        item(4, A, { lastRun: null }),
        // Inactive: not collected, so nothing of it is a problem.
        item(5, B, { isActive: false, lastRun: Failed, oldestGap: DayAgo(9) }),
      ],
    });
    openSources();
    await ready();

    expect(rows().slice(0, 1)).toEqual(['ITEM_3']);
    expect(rows().slice(-2)).toEqual(['ITEM_1', 'ITEM_5']);
    expect(link('[data-nav-all] .ecr-src-count > span').textContent).toBe('3');
    expect(link('[data-nav-connection="PI_A"] .ecr-src-count > span').textContent).toBe('2');
    expect(link('[data-nav-connection="PI_B"] .ecr-src-count > span').textContent).toBe('1');
  });

  it('a counter filters the list, says it is pressed, and lets it go again', async () => {
    serve({ connections: [A], items: [item(1, A), item(2, A, { lastRun: Failed })] });
    const page = openSources();
    await ready();

    fireEvent.click(link('[data-read-state="failed"]'));
    await waitFor(() => expect(rows()).toEqual(['ITEM_2']));
    expect(link('[data-read-state="failed"]').getAttribute('aria-pressed')).toBe('true');
    expect(page.address()).toBe('/admin/sources?show=failed');

    fireEvent.click(link('[data-read-state="never"]'));
    await waitFor(() => expect(document.querySelector('[data-reads-nothing]')).not.toBeNull());

    fireEvent.click(link('[data-clear-filters]'));
    await waitFor(() => expect(rows()).toHaveLength(2));
  });

  it('shows 50 rows at a time', async () => {
    serve({ connections: [A], items: Array.from({ length: 70 }, (_, index) => item(index + 1, A)) });
    openSources();
    await ready();

    expect(rows()).toHaveLength(50);
    fireEvent.click(within(link('[data-reads-more]') as HTMLElement).getByRole('button'));
    expect(rows()).toHaveLength(70);
    expect(document.querySelector('[data-reads-more]')).toBeNull();
  });

  it('the setup columns show 50 rows at a time too', async () => {
    serve({ connections: [A], items: Array.from({ length: 70 }, (_, index) => item(index + 1, A)) });
    openSources('?panel=PI_A&columns=setup');
    const setupRows = (): number => document.querySelectorAll('[data-entities-tab] tbody tr').length;
    await waitFor(() => expect(setupRows()).toBe(50), { timeout: 20_000 });

    fireEvent.click(within(link('[data-reads-more]') as HTMLElement).getByRole('button'));
    expect(setupRows()).toBe(70);
  }, 60_000);

  it('a chosen order stays while the person types in the search', async () => {
    serve({ connections: [A], items: [item(1, A), item(2, A), item(3, A)] });
    const page = openSources();
    await ready();
    fireEvent.click(link('[data-sort-key="name"]'));
    fireEvent.click(link('[data-sort-key="name"]'));
    expect(rows()).toEqual(['ITEM_3', 'ITEM_2', 'ITEM_1']);

    fireEvent.change(link('[data-reads-search]'), { target: { value: 'Item' } });

    await waitFor(() => expect(page.address()).toContain('Item'));
    expect(rows()).toEqual(['ITEM_3', 'ITEM_2', 'ITEM_1']);
  });

  it('a deletion on hold is not called a gap in the reading, and there is nothing to read from', async () => {
    serve({ connections: [A], items: [item(1, A, { oldestGap: DayAgo(1), removalBlocked: true })] });
    openSources();
    await ready();
    expect(link('[data-connection-entity="ITEM_1"]').querySelector('[data-gap]')?.getAttribute('data-gap')).toBe('removal');

    cleanup();
    openSources('?entity=1');
    await waitFor(() => expect(document.querySelector('[data-source-entity-problem="removal"]')).not.toBeNull(), { timeout: 10_000 });
    expect(document.querySelector('[data-read-from]')).toBeNull();
  });

  it('says that the schedule is switched off, in the list and on the item; the button to read stays', async () => {
    const Good = { ...Failed, errorMessage: null, status: 'Succeeded' };
    serve({
      connections: [A],
      items: [item(1, A, { oldestGap: DayAgo(1), lastRun: Good, scheduleOff: true }), item(2, A, { oldestGap: DayAgo(1), lastRun: Good })],
    });
    openSources();
    await ready();
    expect(link('[data-connection-entity="ITEM_1"]').querySelector('[data-schedule-off]')?.textContent).toContain('sources.page.scheduleOff');
    expect(link('[data-connection-entity="ITEM_2"]').querySelector('[data-schedule-off]')).toBeNull();

    cleanup();
    openSources('?entity=1');
    await waitFor(() => expect(document.querySelector('[data-source-entity-problem="gap"] [data-schedule-off]')).not.toBeNull(), { timeout: 10_000 });
    expect(document.querySelector('[data-read-from]')).not.toBeNull();
  });

  it('a gap at the edge of the look-back is "over 45 days", not a date; 0 points of a successful read are marked', async () => {
    serve({
      connections: [A],
      items: [
        item(1, A, { oldestGap: DayAgo(45), gapOverDays: 45 }),
        item(2, A, { oldestGap: DayAgo(2), lastRun: { ...Failed, errorMessage: null, status: 'Succeeded' } }),
      ],
    });
    openSources();
    await ready();

    const over = link('[data-connection-entity="ITEM_1"]');
    expect(over.querySelector('[data-gap="over"]')).not.toBeNull();
    expect(over.querySelector('[data-gap="since"]')).toBeNull();
    const dated = link('[data-connection-entity="ITEM_2"]');
    expect(dated.querySelector('[data-gap="since"]')).not.toBeNull();
    expect(dated.querySelector('[data-no-points]')?.className).toBe('ecr-src-warning');
    expect(over.querySelector('[data-no-points]')).toBeNull();
  });
});

describe('Sources: places and addresses', () => {
  it.each([
    ['?panel=PI_B', '[data-connection-page="PI_B"]'],
    ['?panel=PI_B&tab=schedule', '[data-schedule-tab="PI_B"]'],
    ['?entity=1', '[data-source-entity-page="ITEM_1"]'],
    ['?view=trash', '[data-deleted-sources]'],
    ['?tab=runs', '[data-collection-runs-panel]'],
    // A stale code gives the whole list, not an empty page with a code as its title.
    ['?panel=GONE', '[data-all-connections]'],
    ['?entity=999', '[data-item-not-found]'],
  ])('%s opens %s', async (search, selector) => {
    serve({ connections: [A, B], items: [item(1, A)] });
    openSources(search);

    await waitFor(() => expect(document.querySelector(selector)).not.toBeNull(), { timeout: 10_000 });
  });

  it('an open read from before (?panel=run:<id>) opens the history and the drawer', async () => {
    serve({ connections: [A], items: [item(1, A)], runs: [run(41)] });
    openSources('?panel=run:41');

    expect(await screen.findByRole('dialog', {}, { timeout: 10_000 })).toBeDefined();
    expect(document.querySelector('[data-collection-runs-panel]')).not.toBeNull();
  });

  it('on a connection the history is only its own, and opening a read does not leave the connection', async () => {
    const asked = serve({ connections: [A, B], items: [item(1, A)], runs: [run(41)] });
    const page = openSources('?panel=PI_A&tab=runs');

    await waitFor(() => expect(document.querySelector('[data-run-open="41"]')).not.toBeNull(), { timeout: 10_000 });
    expect(asked.find((entry) => entry.path.endsWith('/collection-runs'))?.query).toContain('dataSource=1');

    fireEvent.click(link('[data-run-open="41"]'));
    await screen.findByRole('dialog', {}, { timeout: 10_000 });
    expect(new URLSearchParams(page.address().split('?')[1]).get('connection')).toBe('PI_A');
    expect(document.querySelector('[data-connection-page="PI_A"]')).not.toBeNull();
  });

  // ⛔ The defect: the filter wrote `?entity=`, which is the address of the item's page, and choosing an item left the list.
  it('the filter of the history by item stays in the history', async () => {
    const asked = serve({ connections: [A], items: [item(1, A)], runs: [run(41)] });
    const page = openSources('?tab=runs');

    const filter = await waitFor(() => link('input[data-runs-filter="item"]'), { timeout: 10_000 });
    fireEvent.click(filter);
    fireEvent.click(await screen.findByRole('option', { name: /Item 1/, hidden: true }));

    await waitFor(() => expect(asked.some((entry) => entry.path.endsWith('/collection-runs') && entry.query.includes('entity=1'))).toBe(true));
    expect(document.querySelector('[data-collection-runs-panel]')).not.toBeNull();
    expect(document.querySelector('[data-source-entity-page]')).toBeNull();
    expect(page.address()).toBe('/admin/sources?tab=runs&item=1');
  });

  it('items of a connection that is not in the list stand under its code, without anything to change', async () => {
    serve({ connections: [A], items: [item(1, A), item(2, B)] });
    openSources('?panel=PI_B');

    await waitFor(() => expect(document.querySelector('[data-orphan-connection="PI_B"]')).not.toBeNull());
    expect(rows()).toEqual(['ITEM_2']);
    expect(document.querySelector('[data-entity-collect]')).toBeNull();
    expect(document.querySelector('[data-nav-connection="PI_B"]')?.getAttribute('aria-current')).toBe('page');
  });
});

describe('Sources: reading', () => {
  const collects = (asked: ReturnType<typeof serve>) => asked.filter((entry) => entry.path.endsWith('/collect'));
  const days = (body: unknown): number => {
    const { fromUtc, toUtc } = body as { fromUtc: string; toUtc: string };

    return (Date.parse(toUtc) - Date.parse(fromUtc)) / 86_400_000;
  };

  it('"Read now" reads the usual seven days', async () => {
    const asked = serve({ connections: [A], items: [item(1, A, { oldestGap: DayAgo(20) })] });
    openSources();
    await ready();

    fireEvent.click(link('[data-entity-collect="ITEM_1"]'));
    await waitFor(() => expect(collects(asked)).toHaveLength(1));
    expect(Math.round(days(collects(asked)[0]?.body))).toBe(7);
  });

  // F391: a collection of such a view reads nothing and says "Succeeded".
  describe('of a view that is not collected', () => {
    const view = (over: Record<string, unknown> = {}) =>
      item(1, A, { kind: 'TemplateView', collectsNothing: true, target: { kind: 'Calculation', id: 7, code: 'CALC_7' }, ...over });
    const Binder = [...Administrator, 'Calculation.ManageSourceBinding'];
    const button = () => link('[data-entity-collect="ITEM_1"]') as unknown as HTMLButtonElement;
    const started = (asked: ReturnType<typeof serve>) => asked.filter((entry) => entry.method === 'POST').map((entry) => entry.path);

    it.each(['', '?entity=1'])('"Read now" starts the synchronisation of its calculation (%s)', async (address) => {
      const asked = serve({ connections: [A], items: [view()], permissions: Binder });
      openSources(address);

      fireEvent.click(await waitFor(button, { timeout: 10_000 }));
      await waitFor(() => expect(started(asked)).toEqual(['/api/v1/calc-subjects/7/sync']));
    });

    it.each([
      ['without the right the server asks for', {}, Administrator],
      ['when the calculation may not be seen', { target: { kind: 'Calculation', id: null, code: null } }, Binder],
    ])('the button is off %s', async (_name, over, permissions) => {
      serve({ connections: [A], items: [view(over)], permissions });
      openSources();
      await ready();

      expect(button().disabled).toBe(true);
    });

    it('which nothing reads has the reason and no button', async () => {
      serve({ connections: [A], items: [view({ target: null })], permissions: Binder });
      openSources();
      await ready();

      expect(document.querySelector('[data-entity-collect]')).toBeNull();
      expect(document.querySelector('[data-entity-reads-nothing="ITEM_1"]')?.textContent).toBe('⟦sources.readNow.nothing⟧');
    });

    it('with a gap offers no reading "from ...": the calculation takes no date', async () => {
      serve({ connections: [A], items: [view({ oldestGap: DayAgo(20) })], permissions: Binder });
      openSources('?entity=1');

      await waitFor(() => expect(document.querySelector('[data-source-entity-problem="gap"]')).not.toBeNull(), { timeout: 10_000 });
      expect(document.querySelector('[data-read-from]')).toBeNull();
      expect(button().disabled).toBe(false);
    });

    it('with events or mapped columns is collected as before', async () => {
      const asked = serve({ connections: [A], items: [view({ collectsNothing: false })], permissions: Binder });
      openSources();
      await ready();

      fireEvent.click(button());
      await waitFor(() => expect(started(asked)).toEqual(['/api/v1/sources/1/collect']));
    });
  });

  // ⛔ The defect: the only button read seven days, so a gap older than that stayed after a successful read.
  it('"Read from ..." reads from the start of the gap; a long range asks first', async () => {
    const gap = DayAgo(20);
    const asked = serve({ connections: [A], items: [item(1, A, { oldestGap: gap, lastRun: Failed })] });
    openSources('?entity=1');

    fireEvent.click(await waitFor(() => link('[data-read-from]'), { timeout: 10_000 }));
    const dialog = await screen.findByRole('dialog');
    expect(collects(asked)).toHaveLength(0);

    fireEvent.click(within(dialog).getByRole('button', { name: /longVerb/ }));
    await waitFor(() => expect(collects(asked)).toHaveLength(1));
    expect((collects(asked)[0]?.body as { fromUtc: string }).fromUtc).toBe(gap);
  });

  it('a reason from the catalog is no quotation', async () => {
    serve({ connections: [A], items: [item(1, A, { lastRun: { ...Failed, errorMessage: '{"k":"jobs.collectionTimeout","p":{"minutes":"15"}}' } })] });
    openSources('?entity=1');

    await waitFor(() => expect(document.querySelector('[data-last-error]')).not.toBeNull(), { timeout: 10_000 });
    expect(document.querySelector('[data-last-error] q')).toBeNull();
    expect(document.querySelector('[data-last-error]')?.textContent).not.toContain('{');
  });

  it('beyond the look-back the question names the same 45 days as the button', async () => {
    serve({ connections: [A], items: [item(1, A, { oldestGap: DayAgo(45), gapOverDays: 45 })] });
    openSources('?entity=1');

    fireEvent.click(await waitFor(() => link('[data-read-from]'), { timeout: 10_000 }));
    const dialog = await screen.findByRole('dialog');
    expect(dialog.textContent).toContain('45');
    expect(dialog.textContent).not.toContain('46');
  });

  it('a short gap is read at once', async () => {
    const gap = DayAgo(2);
    const asked = serve({ connections: [A], items: [item(1, A, { oldestGap: gap })] });
    openSources('?entity=1');

    fireEvent.click(await waitFor(() => link('[data-read-from]'), { timeout: 10_000 }));
    await waitFor(() => expect(collects(asked)).toHaveLength(1));
    expect((collects(asked)[0]?.body as { fromUtc: string }).fromUtc).toBe(gap);
  });

  it('an item says why its last read failed', async () => {
    serve({ connections: [A], items: [item(1, A, { lastRun: Failed })] });
    openSources('?entity=1');

    await waitFor(() => expect(document.querySelector('[data-last-error]')?.textContent).toContain('The source did not answer in 300 s.'), { timeout: 10_000 });
    // Words that are not ours are set apart as a quotation.
    expect(document.querySelector('[data-last-error="recorded"] q')?.textContent).toBe('The source did not answer in 300 s.');
    // There is no gap, so there is nothing to read from.
    expect(document.querySelector('[data-read-from]')).toBeNull();
  });
});

describe('Sources: rights', () => {
  const world = { connections: [A], items: [item(1, A, { oldestGap: DayAgo(2), lastRun: Failed })] };

  it('view only: the list and the reason, nothing that changes or starts', async () => {
    serve({ ...world, permissions: ['Integration.View'] });
    openSources();
    await ready();

    expect(document.querySelector('[data-new-connection], [data-nav-trash], [data-entity-collect]')).toBeNull();
    expect(document.querySelector('[data-sort-key="schedule"]')).toBeNull();
  });

  it('view only: the page of an item has no buttons either', async () => {
    serve({ ...world, permissions: ['Integration.View'] });
    openSources('?entity=1');

    await waitFor(() => expect(document.querySelector('[data-source-entity-problem="failed"]')).not.toBeNull(), { timeout: 10_000 });
    expect(document.querySelector('[data-read-from], [data-entity-collect], [data-entity-active-toggle]')).toBeNull();
  });

  it('simulation: the line is there, every button that writes is not - also Restore', async () => {
    const deletion = {
      blocked: null,
      canRestore: true,
      code: 'PI_OLD',
      deletedAt: '2026-12-21T12:00:00Z',
      id: 3,
      kind: 'DataSource',
      name: 'Old PI',
      purgeAfter: '2027-01-20T12:00:00Z',
      reason: 'Test is over',
      rowsPurged: 0,
      rowsTotal: 0,
      state: 'InTrash',
    };
    serve({ ...world, deletions: [deletion], simulation: true });
    openSources('?view=trash');

    await waitFor(() => expect(document.querySelector('[data-deleted-source="PI_OLD"]')).not.toBeNull(), { timeout: 10_000 });
    expect(document.querySelector('[data-sources-simulation-read-only]')).not.toBeNull();
    expect(document.querySelector('[data-restore-source]')).toBeNull();
    expect(document.querySelector('[data-new-connection]')).toBeNull();
  });

  it('the address of a source is only on the page of its connection', async () => {
    serve(world);
    openSources();
    await ready();

    expect(document.body.textContent).not.toContain('example.invalid');
  });
});
