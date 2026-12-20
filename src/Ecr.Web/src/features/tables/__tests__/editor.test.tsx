import type { JSX } from 'react';
import { describe, it, expect, vi, afterEach } from 'vitest';
import { fireEvent, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter, Route, Routes } from 'react-router-dom';
import { TableRelationsPage } from '@/pages/admin/TableRelationsPage';

/**
 * Table relations are configured in the web interface (`FR-2.13`).
 *
 * ⛔ The **whole link** is checked, not the form separately and the request module
 * separately. `FR-2.13` says not «the form can build a request body», but «relations
 * are configured on the web»: the proof is that a person's actions on the page
 * reach the server route. A test that clicked `relationBody` or
 * `saveTableRelation` directly would prove only that they work — and be silent
 * about whether there is a path on screen by which they can be reached at all. That is exactly how
 * `cfg.TableRelationDef` lived six stages: a table, an entity and no
 * way to create a relation other than a manual `INSERT`.
 *
 * ⚠ The string catalog is not loaded, so labels arrive as keys in `⟦…⟧`
 * (the same approach as in the mapping view). Not the labels are checked, but
 * the request that went to the network.
 */
const Structure = {
  templateVersionId: 7,
  presentationRevision: 0,
  sheets: [
    {
      id: 1,
      code: 'Water',
      nameL10n: { values: { en: 'Water' } },
      ordinal: 1,
      tables: [
        {
          id: 5,
          code: 'Main',
          layoutKind: 'Matrix',
          rowMode: 'Fixed',
          maxDynamicRows: null,
          columns: [],
          rows: [],
        },
        {
          id: 6,
          code: 'Consolidation',
          layoutKind: 'Matrix',
          rowMode: 'Fixed',
          maxDynamicRows: null,
          columns: [],
          rows: [],
        },
      ],
    },
  ],
};

const Me = {
  userId: 1,
  userName: 'admin',
  language: 'en',
  permissions: ['Template.View', 'Template.Edit'],
  denies: [],
  grants: {},
  isSimulation: false,
  simulatedForUserId: null,
  mustChangePassword: false,
};

interface Call {
  readonly url: string;
  readonly method: string;
  readonly body: string | null;
}

/** Mocked network; returns the list of what went to the server. */
function network(relations: unknown[], isEditable = true): Call[] {
  const calls: Call[] = [];

  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      const method = init?.method ?? 'GET';
      calls.push({ url, method, body: (init?.body as string | undefined) ?? null });

      const body = ((): unknown => {
        if (url.endsWith('/api/v1/me')) return Me;
        if (url.includes('/structure')) return Structure;
        if (url.includes('/relations') && method === 'GET') return { isEditable, relations };

        // Response to the write: the server returns the saved relation.
        return {
          id: 11,
          code: 'Rollup7',
          relationKind: 'Rollup',
          sourceTableDefId: 5,
          sourceTableCode: 'Main',
          targetTableDefId: 6,
          targetTableCode: 'Consolidation',
          matchJson: '{"by":"RowKey"}',
          mapJson: null,
          onSourceChange: 0,
          isActive: true,
        };
      })();

      return Promise.resolve(
        new Response(JSON.stringify(body), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        }),
      );
    }),
  );

  return calls;
}

function show(): JSX.Element {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  return (
    <MantineProvider>
      <QueryClientProvider client={client}>
        <MemoryRouter initialEntries={['/admin/templates/3/versions/7/relations']}>
          <Routes>
            <Route
              path="/admin/templates/:id/versions/:versionId/relations"
              element={<TableRelationsPage />}
            />
          </Routes>
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('Редактор зв’язків між таблицями', () => {
  it('ФВ-2.13: зв’язок заводиться з форми — сторінка шле PUT на маршрут зв’язків версії', async () => {
    const calls = network([]);
    render(show());

    fireEvent.click(await screen.findByText('⟦tables.newRelation⟧'));

    fireEvent.change(await screen.findByLabelText('⟦tables.relationCode⟧'), {
      target: { value: 'Rollup7' },
    });
    fireEvent.change(screen.getByLabelText('⟦tables.sourceTable⟧'), { target: { value: '5' } });
    fireEvent.change(screen.getByLabelText('⟦tables.targetTable⟧'), { target: { value: '6' } });
    fireEvent.change(screen.getByLabelText('⟦tables.matchJson⟧'), {
      target: { value: '{"by":"RowKey"}' },
    });

    fireEvent.click(screen.getByText('⟦tables.saveRelation⟧'));

    // ⛔ The main assertion of the step: an action in the browser reached the server route.
    const saved = await vi.waitFor(() => {
      const put = calls.find((call) => call.method === 'PUT');
      expect(put).toBeDefined();

      return put!;
    });

    expect(saved.url).toBe('/api/v1/template-versions/7/relations/Rollup7');
    expect(JSON.parse(saved.body ?? '{}')).toEqual({
      sourceTableDefId: 5,
      targetTableDefId: 6,
      relationKind: 'Rollup',
      matchJson: '{"by":"RowKey"}',
      mapJson: null,
      onSourceChange: 0,
      isActive: true,
    });
  });

  it('таблиці для вибору приходять зі структури версії, а не з окремого маршруту', async () => {
    const calls = network([]);
    render(show());

    fireEvent.click(await screen.findByText('⟦tables.newRelation⟧'));

    // ⚠ Both version tables are offered, and each is named with the sheet code:
    // without this two `Main`s in the list cannot be told apart.
    const source = (await screen.findByLabelText('⟦tables.sourceTable⟧')) as HTMLSelectElement;
    await vi.waitFor(() => {
      expect([...source.options].map((option) => option.textContent)).toEqual([
        '⟦tables.pickTable⟧',
        'Water · Main',
        'Water · Consolidation',
      ]);
    });

    // ⛔ There is no second table list by construction: it would diverge from
    // the structure at the first change.
    expect(calls.some((call) => call.url.endsWith('/tables'))).toBe(false);
  });

  it('опублікована версія показує зв’язки без кнопок правки', async () => {
    network(
      [
        {
          id: 11,
          code: 'Rollup7',
          relationKind: 'Rollup',
          sourceTableDefId: 5,
          sourceTableCode: 'Main',
          targetTableDefId: 6,
          targetTableCode: 'Consolidation',
          matchJson: '{"by":"RowKey"}',
          mapJson: null,
          onSourceChange: 0,
          isActive: true,
        },
      ],

      // The version state is told by the SERVER; the client does not derive it from `status` itself.
      false,
    );
    render(show());

    expect(await screen.findByText('Rollup7')).toBeDefined();
    expect(screen.queryByText('⟦tables.editRelation⟧')).toBeNull();
    expect(screen.queryByText('⟦tables.newRelation⟧')).toBeNull();
    expect(screen.getByText('⟦tables.readOnly⟧')).toBeDefined();
  });

  it('на опублікованій версії БЕЗ зв’язків кнопки «новий зв’язок» теж немає', async () => {
    // ⛔ Exactly the case for which the response is an envelope. A version without
    // relations is the most common (the mechanism is optional), and a per-element `isEditable`
    // would say nothing here: the button would stand on a frozen version, and the
    // server would refuse with `ECR-TMPL-0409`.
    network([], false);
    render(show());

    expect(await screen.findByText('⟦tables.readOnly⟧')).toBeDefined();
    expect(screen.queryByText('⟦tables.newRelation⟧')).toBeNull();
  });
});
