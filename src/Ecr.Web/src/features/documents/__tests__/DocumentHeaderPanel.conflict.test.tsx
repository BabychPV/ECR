import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { DocumentHeaderPanel } from '@/features/documents/DocumentHeaderPanel';
import { showWarning } from '@/shared/ui/notify';
import { flushUnsaved, unsavedCount } from '@/shared/ui/unsavedSources';
import { testTheme } from '@/test/render';

/**
 * AN-104 / `D1-04`: `409` на шапці не стирає набране людиною.
 *
 * ⛔ Доти `onError` робив `adopt(fresh)` — `setDraft(draftOf(fresh))`: УСЯ чернетка
 * замінювалась значеннями сервера, порівняти «моє / чинне» було ніде, а сторож
 * переходу після `409` бачив «чисту» чернетку (`unsavedCount() === 0`).
 *
 * ⚠ Сервер — `fetch`-стаб, що віддає шапку ПОСЛІДОВНО: перше читання — точка
 * відліку людини, друге (перечитування після `409`) — чинний стан після чужої
 * правки.
 */

vi.mock('@/shared/ui/notify', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/shared/ui/notify')>()),
  showDone: vi.fn(),
  showWarning: vi.fn(),
}));

const DocumentId = 12;

interface Field {
  code: string;
  dataType: string;
  headerFieldDefId: number;
  isRequired: boolean;
  label: { values: Record<string, string> };
  value: unknown;
}

function fields(a: string, b: string): Field[] {
  return [
    { code: 'A', dataType: 'String', headerFieldDefId: 1, isRequired: false, label: { values: { en: 'Field A' } }, value: a },
    { code: 'B', dataType: 'String', headerFieldDefId: 2, isRequired: false, label: { values: { en: 'Field B' } }, value: b },
  ];
}

const patches: { fields: unknown; baseVersion: unknown }[] = [];

/**
 * @param fresh Шапка після чужої правки — її віддає друге й наступні читання.
 */
function mockServer(fresh: Field[], versions?: readonly [number, number]): void {
  patches.length = 0;
  let gets = 0;

  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      const method = String(init?.method ?? 'GET');

      if (url.endsWith(`/api/v1/documents/${String(DocumentId)}/header`) && method === 'GET') {
        gets += 1;
        const body = {
          ...(gets === 1 ? { fields: fields('1', '2'), version: 'V1' } : { fields: fresh, version: 'V2' }),
          ...(versions === undefined ? {} : { templateVersionId: versions[gets === 1 ? 0 : 1] }),
        };
        return new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });
      }

      if (url.endsWith(`/api/v1/documents/${String(DocumentId)}/header`) && method === 'PATCH') {
        const body = JSON.parse(String(init?.body)) as { fields: unknown; baseVersion: unknown };
        patches.push(body);

        if (versions === undefined ? patches.length === 1 : (body as { templateVersionId?: number }).templateVersionId !== versions[1]) {
          return new Response(
            JSON.stringify({
              title: 'Conflict',
              status: 409,
              errorCode: versions === undefined ? 'ECR-DOC-0409' : 'ECR-DOC-4091',
              correlationId: 'cid-an104',
              detail: 'Someone else changed the document header after you opened it.',
              messageKey: versions === undefined ? 'err.ECR-DOC-0409.headerStale' : 'err.ECR-DOC-4091.structureChanged',
            }),
            { status: 409, headers: { 'Content-Type': 'application/problem+json' } },
          );
        }

        return new Response(JSON.stringify({ fields: fresh, version: 'V3' }), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }

      if (url.endsWith('/api/v1/me') && method === 'GET') {
        return new Response(JSON.stringify({ permissions: [] }), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }

      throw new Error(`неочікуваний запит у тесті: ${method} ${url}`);
    }),
  );
}

function show(fresh: Field[], versions?: readonly [number, number]): void {
  mockServer(fresh, versions);

  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <DocumentHeaderPanel documentId={DocumentId} canEdit />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

function saveButton(): HTMLElement {
  return screen.getByRole('button', { name: '⟦common.save⟧' });
}

/** Людина міняє `B` на «5» і зберігає — сервер відповідає `409`. */
async function editBAndHitConflict(): Promise<{ a: HTMLInputElement; b: HTMLInputElement }> {
  const a = (await screen.findByLabelText('Field A')) as HTMLInputElement;
  const b = (await screen.findByLabelText('Field B')) as HTMLInputElement;

  fireEvent.change(b, { target: { value: '5' } });
  fireEvent.click(saveButton());

  await waitFor(() => expect(patches).toHaveLength(1));

  return { a, b };
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('F381: a header left open across a move to another version', () => {
  it('a draft typed under the former version is not saved by leaving the page, only by the button', async () => {
    show(fields('1', '2'), [10, 11]);
    const { b } = await editBAndHitConflict();
    const versions = (): unknown[] => patches.map((patch) => (patch as { templateVersionId?: number }).templateVersionId);
    expect(versions()).toEqual([10]);
    await waitFor(() => expect(saveButton().hasAttribute('disabled')).toBe(false));

    await waitFor(async () => {
      expect(await flushUnsaved()).toBe(false);
      expect(new Set(versions())).toEqual(new Set([10]));
    });
    expect(b.value).toBe('5');

    await waitFor(() => expect(saveButton().hasAttribute('disabled')).toBe(false));
    fireEvent.click(saveButton());
    await waitFor(() => expect(versions().at(-1)).toBe(11));
    await waitFor(() => expect(unsavedCount()).toBe(0));
  });
});

describe('AN-104 / D1-04: 409 на шапці не стирає чернетку', () => {
  it('a typed field that the header no longer has is named with its value', async () => {
    show(fields('1', '2').slice(0, 1));
    await editBAndHitConflict();

    await waitFor(() => expect(showWarning).toHaveBeenCalledWith(expect.stringContaining('Field B: 5'), 'header-gone-12'));
    expect(screen.queryByLabelText('Field B')).toBeNull();
  });

  it('чужа правка ІНШОГО поля: чинне значення приходить, набране лишається, зберегти можна з новою версією', async () => {
    show(fields('9', '2'));
    const { a, b } = await editBAndHitConflict();

    await waitFor(() => expect(a.value).toBe('9'));

    // ⛔ Мутація: повернути `adopt(fresh.data)` в `onError` — тут «2».
    expect(b.value).toBe('5');
    expect(screen.queryByTestId('document-header-conflict')).toBeNull();
    expect(unsavedCount()).toBe(1);

    await waitFor(() => expect(saveButton().hasAttribute('disabled')).toBe(false));
    fireEvent.click(saveButton());

    await waitFor(() => expect(patches).toHaveLength(2));
    expect(patches[1]).toEqual({
      fields: [{ code: 'B', isEmpty: false, value: '5' }],
      baseVersion: 'V2',
    });
  });

  it('чужа правка ТОГО САМОГО поля: «ваше / чинне», збереження вимкнене до рішення; «Keep mine» його вмикає', async () => {
    show(fields('1', '7'));
    const { b } = await editBAndHitConflict();

    const conflict = await screen.findByTestId('document-header-conflict');
    expect(conflict.querySelector('[data-header-conflict="B"]')).not.toBeNull();
    expect(b.value).toBe('5');

    // ⛔ Перезаписати чуже мовчки не можна: спершу рішення людини.
    expect(saveButton().hasAttribute('disabled')).toBe(true);

    fireEvent.click(screen.getByTestId('document-header-conflict-keep'));
    await waitFor(() => expect(screen.queryByTestId('document-header-conflict')).toBeNull());
    expect(saveButton().hasAttribute('disabled')).toBe(false);

    fireEvent.click(saveButton());
    await waitFor(() => expect(patches).toHaveLength(2));
    expect(patches[1]).toEqual({
      fields: [{ code: 'B', isEmpty: false, value: '5' }],
      baseVersion: 'V2',
    });
  });

  it('«Взяти чинне» ставить значення сервера, і зберігати вже нічого', async () => {
    show(fields('1', '7'));
    const { b } = await editBAndHitConflict();

    await screen.findByTestId('document-header-conflict');
    fireEvent.click(screen.getByTestId('document-header-conflict-current'));

    await waitFor(() => expect(b.value).toBe('7'));
    expect(screen.queryByTestId('document-header-conflict')).toBeNull();
    expect(saveButton().hasAttribute('disabled')).toBe(true);
  });

  it('AN-96: після «Взяти чинне» відмова-409 не висить банером — правок і конфліктів немає', async () => {
    show(fields('1', '7'));
    const { b } = await editBAndHitConflict();

    await screen.findByTestId('document-header-conflict');
    // Поки є що вирішувати, банер про застарілу шапку лишається. ⚠ `save.error` ставиться ПІСЛЯ async-`onError`
    // (перечитування шапки), тож банер зʼявляється трохи пізніше за панель «ваше / чинне». ⚠ Банер шукається за
    // кодом відмови, а не за `role="alert"`: панель конфлікту — теж `Alert`, і `queryByRole` кидав би «кілька».
    await screen.findByText('ECR-DOC-0409');

    fireEvent.click(screen.getByTestId('document-header-conflict-current'));
    await waitFor(() => expect(b.value).toBe('7'));

    // ⛔ Мутаційний доказ: поверни `save.error` без `staleSaveError` — банер висить назавжди.
    await waitFor(() => expect(screen.queryByText('ECR-DOC-0409')).toBeNull());
  });
});
