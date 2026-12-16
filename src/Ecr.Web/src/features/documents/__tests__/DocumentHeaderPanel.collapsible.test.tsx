import { afterEach, describe, expect, it, vi } from 'vitest';
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { useRequiredHeader, type RequiredHeaderSignal } from '@/features/documents/header/headSignals';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { DocumentHeaderPanel } from '@/features/documents/DocumentHeaderPanel';
import { testTheme } from '@/test/render';

/**
 * UI-16: шапка документа згорнута з підсумком значень у заголовку (KIT §1 п.4,
 * §6.7 `E.Collapsible`) і розгортається сама, коли поле потребує уваги.
 */
const DocumentId = 31;

interface Field {
  code: string;
  dataType: string;
  headerFieldDefId: number;
  isRequired: boolean;
  label: { values: Record<string, string> };
  value: unknown;
  lookupRegistryDefId?: number;
}

function field(patch: Partial<Field>): Field {
  return {
    code: 'OPERATOR',
    dataType: 'String',
    headerFieldDefId: 1,
    isRequired: false,
    label: { values: { en: 'Operator' } },
    value: 'Acceptance A2',
    ...patch,
  };
}

function show(fields: Field[], canEdit = true, hangOthers = false): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      if (url.endsWith(`/api/v1/documents/${String(DocumentId)}/header`)) {
        if (init?.method === 'PATCH') {
          return new Response(
            JSON.stringify({ title: 'Invalid', status: 422, detail: 'Header refused', errorCode: 'ECR-DOC-0422', correlationId: 'c-1' }),
            { status: 422, headers: { 'Content-Type': 'application/problem+json' } },
          );
        }

        return new Response(JSON.stringify({ fields, version: 'V1' }), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }
      // Профіль, довідники й одиниці «ще вантажаться»: підсумок не має показувати id замість назви.
      if (hangOthers) return new Promise<Response>(() => undefined);
      throw new Error(`неочікуваний запит: ${url}`);
    }),
  );

  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <DocumentHeaderPanel documentId={DocumentId} canEdit={canEdit} collapsible />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
});

let signal: RequiredHeaderSignal | null = null;
const current = (): RequiredHeaderSignal | null => signal;

/** Підписник сигналу (як шапка документа): останнє значення — у `signal`. */
function renderSignal(): () => { missing: number } | null {
  function Probe(): null {
    signal = useRequiredHeader();
    return null;
  }
  render(<Probe />);
  return () => (signal === null ? null : { missing: signal.missing });
}

describe('DocumentHeaderPanel: згорнута секція (UI-16)', () => {
  it('за замовчуванням згорнута, у заголовку — підсумок значень; кнопки «Save» не видно', async () => {
    show([field({}), field({ code: 'DATE', dataType: 'String', label: { values: { en: 'Report date' } }, value: '2026-10-05', headerFieldDefId: 2 })]);

    const toggle = await screen.findByTestId('document-header-toggle');
    expect(toggle.getAttribute('aria-expanded')).toBe('false');
    expect(screen.getByTestId('document-header-summary').textContent).toBe(
      '· Operator Acceptance A2 · Report date 2026-10-05',
    );
    expect(screen.queryByRole('button', { name: '⟦common.save⟧' })).toBeNull();

    fireEvent.click(toggle);

    expect(toggle.getAttribute('aria-expanded')).toBe('true');
    expect(await screen.findByRole('button', { name: '⟦common.save⟧' })).toBeDefined();
    expect(screen.queryByTestId('document-header-summary')).toBeNull();
  });

  it('AC-4 (submitted-months-view): поки довідник вантажиться, у підсумку Lookup немає id («Area 442»), а нейтральний підпис', async () => {
    show(
      [field({ code: 'AREA', dataType: 'Lookup', label: { values: { en: 'Area' } }, value: '442', lookupRegistryDefId: 7 })],
      true,
      true,
    );

    const summary = await screen.findByTestId('document-header-summary');
    expect(summary.textContent).toBe('· Area ⟦document.header.lookupLoading⟧');
    expect(summary.textContent).not.toContain('442');
  });

  it('обов\'язкове порожнє поле — секція розгорнута сама й не згортається', async () => {
    // ⛔ Мутаційний доказ: прибери `missingRequired` з `mustStayOpen` — секція
    // лишиться згорнутою, і перше очікування почервоніє.
    show([field({ isRequired: true, value: null })]);

    const toggle = await screen.findByTestId('document-header-toggle');
    await waitFor(() => expect(toggle.getAttribute('aria-expanded')).toBe('true'));

    fireEvent.click(toggle);
    expect(toggle.getAttribute('aria-expanded')).toBe('true');
    expect(await screen.findByRole('textbox', { name: 'Operator *' })).toBeDefined();
  });

  // ✎ doc-head-a2 (вада 2): шапка документа каже «Fill N required fields» біля «Submit» — сигнал від цієї секції за ЗБЕРЕЖЕНИМИ
  // значеннями (правило сервера `RequiredHeaderCheck`); заповнили й зберегли — сигнал знято; без права редагування — теж є
  // (сервер відмовить однаково).
  it('сигнал «порожні обов\'язкові поля» — кількість за збереженими значеннями; reveal розгортає секцію', async () => {
    show([
      field({ isRequired: true, value: null }),
      field({ code: 'DATE', headerFieldDefId: 2, isRequired: true, value: '  ' }),
      field({ code: 'NOTE', headerFieldDefId: 3, isRequired: false, value: null }),
    ], false);
    const probe = renderSignal();
    await waitFor(() => expect(probe()).toEqual({ missing: 2 }));
    const toggle = screen.getByTestId('document-header-toggle');
    expect(toggle.getAttribute('aria-expanded')).toBe('false');
    act(() => current()?.reveal());
    await waitFor(() => expect(toggle.getAttribute('aria-expanded')).toBe('true'));
  });

  it('усі обов\'язкові заповнені — сигналу немає', async () => {
    show([field({ isRequired: true, value: 'x' })]);
    const probe = renderSignal();
    await screen.findByTestId('document-header-toggle');
    expect(probe()).toBeNull();
  });

  it('незбережена правка не ховається: поки поле змінене, згорнути не можна', async () => {
    show([field({})]);

    const toggle = await screen.findByTestId('document-header-toggle');
    fireEvent.click(toggle);

    fireEvent.change(await screen.findByRole('textbox', { name: 'Operator' }), { target: { value: 'B' } });

    fireEvent.click(toggle);
    expect(toggle.getAttribute('aria-expanded')).toBe('true');
    expect((screen.getByRole('textbox', { name: 'Operator' }) as HTMLInputElement).value).toBe('B');
  });

  it('N3-10: без права редагування порожнє обов’язкове поле не тримає секцію розгорнутою', async () => {
    show([field({ isRequired: true, value: null })], false);

    const toggle = await screen.findByTestId('document-header-toggle');

    expect(toggle.getAttribute('aria-expanded')).toBe('false');
    fireEvent.click(toggle);
    expect(toggle.getAttribute('aria-expanded')).toBe('true');
    fireEvent.click(toggle);
    expect(toggle.getAttribute('aria-expanded')).toBe('false');
  });

  it('N3-10: службове поле Contract (File Number) лише для читання - не тримає секцію розгорнутою', async () => {
    show([field({ code: 'FILE_NUMBER', label: { values: { en: 'File Number' } }, isRequired: true, value: null })]);

    const toggle = await screen.findByTestId('document-header-toggle');

    expect(toggle.getAttribute('aria-expanded')).toBe('false');
  });

  it('N3-10: «Скасувати» після відмови збереження знімає помилку - секцію можна згорнути', async () => {
    show([field({})]);

    const toggle = await screen.findByTestId('document-header-toggle');
    fireEvent.click(toggle);
    fireEvent.change(await screen.findByRole('textbox', { name: 'Operator' }), { target: { value: 'B' } });
    fireEvent.click(screen.getByRole('button', { name: '⟦common.save⟧' }));
    await waitFor(() => expect(screen.getAllByRole('alert').length).toBeGreaterThan(0));

    fireEvent.click(screen.getByRole('button', { name: '⟦common.cancel⟧' }));

    await waitFor(() => expect(screen.queryByRole('alert')).toBeNull());
    fireEvent.click(toggle);
    expect(toggle.getAttribute('aria-expanded')).toBe('false');
  });
});
