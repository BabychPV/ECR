import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { MappedFieldPreview, MappingPreview } from '@/api/types';
import { MappingRows } from '@/features/mapping/MappingRows';
import { DeleteMappingAction } from '@/features/mapping/DeleteMappingAction';

/**
 * Deleting a mapping from a view row (`BE-27`, mockup `remove-mapping`).
 *
 * ⛔ The subject of the check is not "the button exists" but three things, each of which would earlier
 * have cost data: the access permission BEFORE the button, the confirmation BEFORE
 * the request, and focus on the safe action in the confirmation itself.
 */
const Field: MappedFieldPreview = {
  fieldMapId: 1,
  sourceField: 'Flare_01_CO',
  outcome: 'Materialized',
  targetRowKey: 'Flare_01',
  targetColumnDefId: 100,
  targetColumnCode: 'CO_MASS',
  aggregation: 'Sum',
  sourceUnitCode: 'kg',
  targetUnitCode: 't',
  pointCount: 2,
  foldedValue: '42.5',
  isActive: true,
    // ⚠ The field is required since FR-16.9: `null` - the mapping does not wait for a unit
    // decision, i.e. the row behaves the same as before this flag appeared.
  pendingSourceUnitChange: null,
};

const Preview: MappingPreview = {
  sourceEntityId: 1,
  code: 'FLARE_01',
  displayName: 'Факел 01',
  fromUtc: '2026-09-01T00:00:00Z',
  toUtc: '2026-09-08T00:00:00Z',
  pointsSeen: 3,
  isTruncated: false,
  fields: [Field, { ...Field, fieldMapId: 2, sourceField: 'Flare_01_NOx', isActive: false }],
  rows: [],
  unmappedSourceFields: [],
  uncoveredColumns: [],
};

function wrap(node: React.ReactNode): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider>
      <QueryClientProvider client={client}>{node}</QueryClientProvider>
    </MantineProvider>,
  );
}

/** `204` response to `DELETE`, logging the URL and method. */
function stubDelete(): ReturnType<typeof vi.fn> {
  const fetchMock = vi.fn(async () => new Response(null, { status: 204 }));

  vi.stubGlobal('fetch', fetchMock);

  return fetchMock;
}

afterEach(() => {
  vi.unstubAllGlobals();
  cleanup();
});

describe('MappingRows: право доступу перед кнопкою видалення', () => {
  it('без права Integration.Manage кнопки видалення немає — ні на діючому рядку, ні на призупиненому', () => {
    wrap(<MappingRows preview={Preview} allowed={false} />);

    expect(screen.queryByText('⟦mapping.delete⟧')).toBeNull();
  });

  it('за замовчуванням (пропс не заданий) кнопки видалення теж немає', () => {
    wrap(<MappingRows preview={Preview} />);

    expect(screen.queryByText('⟦mapping.delete⟧')).toBeNull();
  });

  it('з правом — кнопка стоїть у КОЖНОМУ рядку, і діючому, і призупиненому', () => {
    wrap(<MappingRows preview={Preview} allowed />);

    const activeRow = screen.getByText('Flare_01_CO').closest('tr')!;
    const pausedRow = screen.getByText('Flare_01_NOx').closest('tr')!;

    expect(within(activeRow).getByText('⟦mapping.delete⟧')).toBeDefined();
    expect(within(pausedRow).getByText('⟦mapping.delete⟧')).toBeDefined();
  });
});

describe('DeleteMappingAction: підтвердження перед запитом', () => {
  it('клік по кнопці НЕ надсилає запиту — лише відкриває підтвердження', async () => {
    const fetchMock = stubDelete();

    wrap(<DeleteMappingAction field={Field} />);
    fireEvent.click(screen.getByText('⟦mapping.delete⟧'));

        // ⛔ This is exactly the mutation proof: remove the dialog and call
        // `remove.mutate()` straight from the button - this line goes red.
    expect(fetchMock).not.toHaveBeenCalled();

    await waitFor(() => expect(screen.getByTestId('confirm-verb')).toBeDefined());
    expect(fetchMock).not.toHaveBeenCalled();
  });

  it('фокус стоїть на «Скасувати», а не на кнопці видалення (правило L6)', async () => {
    stubDelete();

    wrap(<DeleteMappingAction field={Field} />);
    fireEvent.click(screen.getByText('⟦mapping.delete⟧'));

    await waitFor(() =>
      expect(document.activeElement).toBe(screen.getByTestId('confirm-cancel')),
    );
  });

  it('«Скасувати» закриває діалог і НЕ надсилає запиту', async () => {
    const fetchMock = stubDelete();

    wrap(<DeleteMappingAction field={Field} />);
    fireEvent.click(screen.getByText('⟦mapping.delete⟧'));
    await waitFor(() => expect(screen.getByTestId('confirm-cancel')).toBeDefined());

    fireEvent.click(screen.getByTestId('confirm-cancel'));

    await waitFor(() => expect(screen.queryByTestId('confirm-verb')).toBeNull());
    expect(fetchMock).not.toHaveBeenCalled();
  });

  it('підтвердження шле DELETE саме на адресу цього мапінгу', async () => {
    const fetchMock = stubDelete();

    wrap(<DeleteMappingAction field={{ ...Field, fieldMapId: 77 }} />);
    fireEvent.click(screen.getByText('⟦mapping.delete⟧'));
    await waitFor(() => expect(screen.getByTestId('confirm-verb')).toBeDefined());

    fireEvent.click(screen.getByTestId('confirm-verb'));

    await waitFor(() => expect(fetchMock).toHaveBeenCalledTimes(1));

    const [url, init] = fetchMock.mock.calls[0] as [string, RequestInit];

    expect(String(url)).toBe('/api/v1/entity-field-maps/77');
    expect(String(init.method)).toBe('DELETE');
  });

  it('заголовок називає поле, а наслідок — адресу, куди мапінг клав значення', async () => {
    stubDelete();

    wrap(<DeleteMappingAction field={Field} />);
    fireEvent.click(screen.getByText('⟦mapping.delete⟧'));

    await waitFor(() => expect(screen.getByTestId('confirm-consequences')).toBeDefined());

        // ⚠ The catalog is not loaded in tests, so `t` returns `⟦key (parameters)⟧` -
        // exactly the parameters are checked: a heading without the field name and a consequence without
        // the address are the most common form of "confirmation about nothing".
    expect(screen.getByText(/⟦mapping\.deleteTitle \(field=Flare_01_CO\)⟧/)).toBeDefined();
    expect(
      within(screen.getByTestId('confirm-consequences')).getByText(
        /⟦mapping\.deleteConsequence \(target=Flare_01 · CO_MASS\)⟧/,
      ),
    ).toBeDefined();
  });

  it('відмова «за мапінгом уже зібрано дані» показує ЧИСЛО точок, а не нейтральний код', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn(
        async () =>
          new Response(
                        // ⚠ Extensions lie FLAT at the top level of the body (RFC 9457
                        // §3.2) - this is how the server writes them and how `problemBodyOf`
                        // collects them into `extensions2`. A fixture that wraps them in `extensions2`
                        // itself would check a shape that does not occur on the wire.
            JSON.stringify({
              status: 409,
              title: 'Conflict',
              errorCode: 'ECR-INT-0409',
              messageKey: 'err.ECR-INT-0409.mappingHasCollectedData',
              collectedPoints: 4812,
            }),
            { status: 409, headers: { 'Content-Type': 'application/problem+json' } },
          ),
      ),
    );

    wrap(<DeleteMappingAction field={Field} />);
    fireEvent.click(screen.getByText('⟦mapping.delete⟧'));
    await waitFor(() => expect(screen.getByTestId('confirm-verb')).toBeDefined());

    fireEvent.click(screen.getByTestId('confirm-verb'));

    await waitFor(() =>
      expect(screen.getByText(/⟦mapping\.deleteBlocked \(points=4812\)⟧/)).toBeDefined(),
    );

        // Dialog closed: offering "delete again" in response to 409 is
        // advice to repeat what the server has just refused to do.
        // ⚠ Via `waitFor`: Mantine removes the `<Modal>` from the DOM not in the same tick as
        // `opened={false}`, but after the transition.
    await waitFor(() => expect(screen.queryByTestId('confirm-verb')).toBeNull());
  });
});
