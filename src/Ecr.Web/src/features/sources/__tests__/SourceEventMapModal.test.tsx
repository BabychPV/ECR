import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { testTheme } from '@/test/render';
import { SourceEventMapModal } from '../SourceEventMapModal';
import type { SourceEventMap } from '../sourceEventsApi';

/**
 * Event mapping form (HSE301 A6-UI) against a `fetch` stub: a new mapping is not saved while a refusal is known in advance
 * (`$start`/`$end`, document, table); an existing one sends `PUT` with exactly what is in the grid; the probe goes with the entity
 * template and the mapping attributes, and an unmapped PI value is added to the correspondence table in one click.
 */

interface Sent {
  readonly method: string;
  readonly path: string;
  readonly body: unknown;
}

let sent: Sent[] = [];

function json(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });
}

const Stored: SourceEventMap = {
  id: 12,
  sourceEntityId: 42,
  documentId: 100,
  tableDefId: 200,
  volumeMode: 'None',
  filterAttribute: null,
  filterScope: null,
  filterValue: null,
  isActive: true,
  rowVersion: '00000000000007D1',
  fields: [
    { id: 1, targetColumnDefId: 1, sourceAttribute: '$start', attributeScope: 'Event', valueKind: 'Direct', sourceUnitId: null, targetUnitId: null, values: [] },
    { id: 2, targetColumnDefId: 2, sourceAttribute: '$end', attributeScope: 'Event', valueKind: 'Direct', sourceUnitId: null, targetUnitId: null, values: [] },
    {
      id: 3,
      targetColumnDefId: 3,
      sourceAttribute: 'TUGF_Category',
      attributeScope: 'Event',
      valueKind: 'ValueMap',
      sourceUnitId: null,
      targetUnitId: null,
      values: [{ id: 5, sourceValue: 'V6', registryEntryId: 700 }],
    },
  ],
};

function respond(): void {
  sent = [];

  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = new URL(String(input), 'http://localhost');
      const path = url.pathname;
      const method = init?.method ?? 'GET';
      const body: unknown = init?.body === undefined || init.body === null ? undefined : JSON.parse(String(init.body));
      sent.push({ method, path, body });

      if (path === '/api/v1/data-sources/7/event-templates') {
        return json([
          {
            templateName: 'FLARE_EVENTS',
            attributes: [{ name: 'TUGF_Category', scope: 'Event', dataType: 'String', sourceUnitSymbol: null }],
          },
        ]);
      }
      if (path === '/api/v1/documents/100/tables') {
        return json([
          { tableDefId: 200, tableInstanceId: 300, allowsDynamicRows: true, tableCode: 'FLARE_RECORD', sheetCode: 'S1' },
          { tableDefId: 201, tableInstanceId: 301, allowsDynamicRows: false, tableCode: 'FIXED', sheetCode: 'S1' },
        ]);
      }
      if (path === '/api/v1/documents/100/tables/300/compact') {
        return json({
          columns: [
            { id: 1, code: 'Start', header: 'Start', dataType: 'Date', lookupRegistryDefId: null, unitId: null },
            { id: 2, code: 'End', header: 'End', dataType: 'Date', lookupRegistryDefId: null, unitId: null },
            { id: 3, code: 'Category', header: 'Category', dataType: 'Lookup', lookupRegistryDefId: 70, unitId: null },
          ],
        });
      }
      if (path === '/api/v1/units') return json([]);
      if (path === '/api/v1/registries') return json([{ id: 70, code: 'TUGF_CATEGORY' }]);
      if (path === '/api/v1/registries/TUGF_CATEGORY/entries') {
        return json([{ id: 700, code: 'V6', display: 'Category V6', parentEntryId: null, validFrom: null, validTo: null }]);
      }
      if (path === '/api/v1/data-sources/7/probe-events') {
        return json({
          fromUtc: '2026-09-01T00:00:00Z',
          toUtc: '2026-09-30T00:00:00Z',
          truncated: false,
          errorCode: null,
          events: [
            {
              eventId: 'e-1',
              name: 'Flaring',
              templateName: 'FLARE_EVENTS',
              startUtc: '2026-09-29T04:00:00Z',
              endUtc: '2026-09-29T04:10:00Z',
              modifiedUtc: null,
              parentId: null,
              primaryElementPath: null,
              attributes: [
                { name: 'TUGF_Category', scope: 'Event', valueString: 'V6', valueNumeric: null, sourceUnitSymbol: null },
                { name: 'TUGF_Category', scope: 'Event', valueString: 'V8', valueNumeric: null, sourceUnitSymbol: null },
              ],
            },
          ],
        });
      }
      if (path === '/api/v1/source-event-maps/12' && method === 'PUT') return json({ ...Stored, ...(body as object) });

      return json(null);
    }),
  );
}

function show(map: SourceEventMap | null, onClose = vi.fn()): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={client}>
        <MemoryRouter>
          <SourceEventMapModal
            dataSourceId={7}
            sourceEntityId={42}
            template="FLARE_EVENTS"
            map={map}
            documents={[{ id: 100, businessKey: 'DOC-000123' } as never]}
            onClose={onClose}
          />
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
}

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

describe('SourceEventMapModal', () => {
  it('новий мапінг: «Зберегти» вимкнено й названо чому — документ, таблиця, $start/$end', async () => {
    respond();
    show(null);

    const form = await screen.findByRole('dialog');
    const save = within(form).getByRole('button', { name: '⟦common.save⟧' });

    expect(save.hasAttribute('disabled')).toBe(true);
    for (const problem of ['documentRequired', 'tableRequired', 'startEndRequired']) {
      expect(form.querySelector(`[data-source-event-map-problem="${problem}"]`)).not.toBeNull();
    }
    // $start and $end are already grid rows; the person only chooses the column.
    expect(form.querySelector('[data-source-event-field="$start"]')).not.toBeNull();
    expect(form.querySelector('[data-source-event-field="$end"]')).not.toBeNull();
  });

  it('наявний мапінг: документ і таблиця вимкнені, «Зберегти» шле PUT із полями й відповідностями', async () => {
    respond();
    const onClose = vi.fn();
    show(Stored, onClose);

    const form = await screen.findByRole('dialog');
    await waitFor(() => expect(sent.some((s) => s.path === '/api/v1/documents/100/tables/300/compact')).toBe(true));

    expect(form.querySelector<HTMLInputElement>('[data-source-event-map-document]')?.disabled).toBe(true);
    expect(form.querySelector<HTMLInputElement>('[data-source-event-map-table]')?.disabled).toBe(true);

    const save = within(form).getByRole('button', { name: '⟦common.save⟧' });
    await waitFor(() => expect(save.hasAttribute('disabled')).toBe(false));
    fireEvent.click(save);

    await waitFor(() => expect(onClose).toHaveBeenCalled());
    const put = sent.find((s) => s.method === 'PUT');
    expect(put?.path).toBe('/api/v1/source-event-maps/12');
    expect(put?.body).toEqual({
      volumeMode: 'None',
      isActive: true,
      // AN-40 / L9-06: the version from which the form was opened is in the PUT body.
      rowVersion: '00000000000007D1',
      filterAttribute: null,
      filterScope: null,
      filterValue: null,
      fields: [
        { targetColumnDefId: 1, sourceAttribute: '$start', attributeScope: 'Event', valueKind: 'Direct', sourceUnitId: null, targetUnitId: null, values: null },
        { targetColumnDefId: 2, sourceAttribute: '$end', attributeScope: 'Event', valueKind: 'Direct', sourceUnitId: null, targetUnitId: null, values: null },
        {
          targetColumnDefId: 3,
          sourceAttribute: 'TUGF_Category',
          attributeScope: 'Event',
          valueKind: 'ValueMap',
          sourceUnitId: null,
          targetUnitId: null,
          values: [{ sourceValue: 'V6', registryEntryId: 700 }],
        },
      ],
    });
  });

  it('проба: шаблон сутності й атрибути мапінгу; незіставлене значення PI — у таблицю відповідностей одним кліком', async () => {
    respond();
    show(Stored);

    const form = await screen.findByRole('dialog');
    fireEvent.click(within(form).getByRole('button', { name: '⟦sourceEvents.probeRun⟧' }));

    await waitFor(() => expect(form.querySelector('[data-source-event-probe-row="e-1"]')).not.toBeNull());
    const probe = sent.find((s) => s.path === '/api/v1/data-sources/7/probe-events');
    expect(probe?.method).toBe('POST');
    expect(probe?.body).toMatchObject({
      template: 'FLARE_EVENTS',
      attributes: [{ name: 'TUGF_Category', scope: 'Event' }],
      maxEvents: 20,
    });

    // V6 is already mapped: only V8 is offered.
    expect(form.querySelector('[data-source-event-probe-add="V6"]')).toBeNull();
    fireEvent.click(form.querySelector<HTMLElement>('[data-source-event-probe-add="V8"]')!);

    await waitFor(() => expect(form.querySelectorAll('[data-source-event-value-pair]')).toHaveLength(2));
    // A new pair without a reference record cannot be saved until one is chosen.
    expect(form.querySelector('[data-source-event-map-problem="valueMapIncomplete"]')).not.toBeNull();
  });
});

/**
 * Keyboard in the mapping form (WCAG 2.4.3, 2.4.6, 2.1.1).
 *
 * ⛔ Mutation proofs (checked by hand 2026-09-30): remove `summary.current?.focus()` in
 * `SourceEventProbePanel` → red "probe summary"; remove `aria-label` on the "Remove" buttons → red
 * "different names"; remove `tabIndex={0}` from the probe table container → red "scrolling".
 */
describe('SourceEventMapModal — клавіатура', () => {
  it('підсумок проби отримує фокус; таблицю проби можна прокрутити з клавіатури', async () => {
    respond();
    show(Stored);

    const form = await screen.findByRole('dialog');
    const run = within(form).getByRole('button', { name: '⟦sourceEvents.probeRun⟧' });
    run.focus();
    fireEvent.click(run);

    await waitFor(() =>
      expect(document.activeElement?.hasAttribute('data-source-event-probe-summary')).toBe(true),
    );
    const region = within(form).getByRole('region', { name: '⟦sourceEvents.probeTitle⟧' });
    expect(region.getAttribute('tabindex')).toBe('0');
    expect(region.querySelector('[data-source-event-probe-table]')).not.toBeNull();
  });

  it('різні імена: «Прибрати» у кожному рядку несе атрибут або значення', async () => {
    respond();
    show(Stored);

    const form = await screen.findByRole('dialog');
    await waitFor(() => expect(form.querySelectorAll('[data-source-event-value-pair]')).toHaveLength(1));

    for (const name of ['$start', '$end', 'TUGF_Category', 'V6']) {
      expect(within(form).getByRole('button', { name: `⟦sourceEvents.remove⟧: ${name}` })).toBeDefined();
    }
  });
});
