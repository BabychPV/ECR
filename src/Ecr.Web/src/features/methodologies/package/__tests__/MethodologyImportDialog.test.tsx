import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { showDone } from '@/shared/ui/notify';
import { testTheme } from '@/test/render';
import { MethodologyImportDialog } from '../MethodologyImportDialog';
import { PackageJson, appliedReport, planReport } from './methodologyPackageFixtures';

/**
 * The methodology package import dialog: the file is filtered out before the request; the check writes nothing; nothing is pre-selected;
 * a blocked and an already existing methodology cannot be marked; the write happens only after a separate confirmation and with the `planHash`
 * of the last check; `409` → a fresh report and repeated confirmation.
 *
 * ⛔ The server is a `fetch` stub: the same `apiFetch` path as in the product is used.
 * ⛔ Mutations: pre-selecting everything in `adopt` — the second test is red; removing the `confirm` step — the third is red.
 */
vi.mock('@/shared/ui/notify', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/shared/ui/notify')>()),
  showDone: vi.fn(),
}));

interface Sent {
  readonly dryRun: boolean;
  readonly body: { package: unknown; select: string[] | null; planHash: string | null };
}

const sent: Sent[] = [];

const json = (body: unknown, status = 200): Response =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });

function mockServer(apply: (entry: Sent) => Response): void {
  sent.length = 0;

  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      if (url.includes('/api/v1/methodologies/package/import')) {
        const entry: Sent = { dryRun: url.includes('dryRun=true'), body: JSON.parse(String(init?.body)) as Sent['body'] };
        sent.push(entry);

        return entry.dryRun ? json(planReport()) : apply(entry);
      }
      if (url.includes('/api/v1/methodologies')) return json([]);

      throw new Error(`неочікуваний запит у тесті: ${url}`);
    }),
  );
}

function show(): void {
  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <MemoryRouter>
          <MethodologyImportDialog onClose={() => undefined} />
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
}

function pickFile(text: string = PackageJson, size?: number): void {
  const input = document.querySelector<HTMLInputElement>('input[type="file"]');
  if (input === null) throw new Error('немає поля файлу');
  const file = new File([text], 'm.ecr-methodology.json', { type: 'application/json' });
  Object.defineProperty(file, 'text', { value: () => Promise.resolve(text) });
  if (size !== undefined) Object.defineProperty(file, 'size', { value: size });
  fireEvent.change(input, { target: { files: [file] } });
}

const rowBox = (code: string): HTMLInputElement =>
  document.querySelector<HTMLInputElement>(`[data-mpkg-import-row="${code}"] input[type="checkbox"]`) as HTMLInputElement;
const one = <T extends HTMLElement>(selector: string): T => document.querySelector<T>(selector) as T;
const table = (): Promise<HTMLElement> => waitFor(() => one('[data-mpkg-import-table]') ?? Promise.reject(new Error('немає звіту')));

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  vi.mocked(showDone).mockClear();
});

describe('MethodologyImportDialog', () => {
  it.each([
    ['не JSON', '{ nope', undefined, 'fileNotJson'],
    ['інший формат', JSON.stringify({ format: 'ecr-template-package', version: 1 }), undefined, 'fileNotPackage'],
    ['пакет формул v1', JSON.stringify({ format: 'ecr-methodology-package', version: 1, methodologies: [{}] }), undefined, 'fileLegacy'],
    ['новіший формат', JSON.stringify({ format: 'ecr-methodology-package', version: 9, methodologies: [{}] }), undefined, 'fileNewer'],
    ['порожній пакет', JSON.stringify({ format: 'ecr-methodology-package', version: 2, methodologies: [] }), undefined, 'fileEmpty'],
    ['завеликий файл', PackageJson, 33 * 1024 * 1024, 'fileTooLarge'],
  ])('негодящий файл (%s) до сервера не доходить', async (_, text, size, key) => {
    mockServer(() => json({}));
    show();
    pickFile(text, size);

    await screen.findByText(`⟦methodologyPackage.${key}⟧`);
    expect(sent).toHaveLength(0);
    expect(document.querySelector('[data-mpkg-import-table]')).toBeNull();
  });

  it('перевірка нічого не пише; нічого не відмічено; заблоковане й наявне позначити не можна', async () => {
    mockServer(() => json({}));
    show();
    pickFile();
    await table();

    expect(sent).toHaveLength(1);
    expect(sent[0]?.dryRun).toBe(true);
    expect(sent[0]?.body.select).toBeNull();
    expect(sent[0]?.body.planHash).toBeNull();

    expect(rowBox('FLARE').checked).toBe(false);
    expect(rowBox('BOILER').checked).toBe(false);
    expect(rowBox('FLARE').disabled).toBe(false);
    expect(rowBox('SAME').disabled).toBe(true);
    expect(rowBox('BROKEN').disabled).toBe(true);

    // The blocking reason and the version renumbering are shown in the row.
    expect(document.querySelector('[data-mpkg-import-row="BROKEN"] [data-mpkg-blocker="scriptHashMismatch"]')).not.toBeNull();
    expect(document.querySelector('[data-mpkg-import-row="BOILER"] [data-mpkg-warning="versionRenumbered"]')).not.toBeNull();
    expect(document.querySelector('[data-mpkg-safe]')).not.toBeNull();

    // Without a selection you cannot proceed.
    expect(one<HTMLButtonElement>('[data-mpkg-import-next]').disabled).toBe(true);

    // "Select all" takes only what can be imported.
    fireEvent.click(one('[data-mpkg-import-all]'));
    expect(rowBox('FLARE').checked).toBe(true);
    expect(rowBox('BOILER').checked).toBe(true);
    expect(rowBox('SAME').checked).toBe(false);
    expect(rowBox('BROKEN').checked).toBe(false);
    expect(one('[data-mpkg-import-count]').textContent).toContain('methodologyPackage.selectedCount (count=2)');
  });

  it('запис — лише після підтвердження: вибране, planHash перевірки, посилання на чернетку', async () => {
    mockServer((entry) => json(appliedReport(entry.body.select ?? [])));
    show();
    pickFile();
    await table();

    fireEvent.click(rowBox('FLARE'));
    fireEvent.click(one('[data-mpkg-import-next]'));

    // The confirmation step: nothing has been written yet, "Back" returns to the selection.
    expect(one('[data-mpkg-confirm]')).not.toBeNull();
    expect(sent).toHaveLength(1);
    fireEvent.click(one('[data-mpkg-confirm-back]'));
    expect(rowBox('FLARE').checked).toBe(true);
    fireEvent.click(one('[data-mpkg-import-next]'));

    // A double click writes once.
    fireEvent.click(one('[data-mpkg-confirm-run]'));
    fireEvent.click(one('[data-mpkg-confirm-run]'));

    await waitFor(() => expect(document.querySelector('[data-mpkg-done="imported"]')).not.toBeNull());
    expect(sent).toHaveLength(2);
    expect(sent[1]?.dryRun).toBe(false);
    expect(sent[1]?.body.select).toEqual(['FLARE']);
    expect(sent[1]?.body.planHash).toBe('hash-1');

    expect(one('[data-mpkg-open-draft="FLARE"]').getAttribute('href')).toBe('/admin/methodologies/100/versions/200/script');
    expect(document.querySelector('[data-mpkg-open-draft="BOILER"]')).toBeNull();
    expect(showDone).toHaveBeenCalledTimes(1);
  });

  it('409 (дані змінилися): нічого не записано, свіжий звіт, вибір звужено, новий planHash після повторного підтвердження', async () => {
    let applies = 0;
    mockServer((entry) => {
      applies += 1;
      if (applies > 1) return json(appliedReport(entry.body.select ?? []));

      // FLARE meanwhile appeared in the database with the same content — now "no changes".
      const fresh = planReport('hash-2');

      return json(
        {
          title: 'err.ECR-CALC-0409',
          status: 409,
          errorCode: 'ECR-CALC-0409',
          correlationId: 'c1',
          detail: 'stale',
          messageKey: 'err.ECR-CALC-0409.methodologyPackagePlanStale',
          report: { ...fresh, items: fresh.items.map((entry2) => (entry2.code === 'FLARE' ? { ...entry2, action: 'unchanged' } : entry2)) },
        },
        409,
      );
    });
    show();
    pickFile();
    await table();

    fireEvent.click(one('[data-mpkg-import-all]'));
    fireEvent.click(one('[data-mpkg-import-next]'));
    fireEvent.click(one('[data-mpkg-confirm-run]'));

    await waitFor(() => expect(document.querySelector('[data-mpkg-stale]')).not.toBeNull());
    expect(document.querySelector('[data-mpkg-done]')).toBeNull();
    expect(rowBox('FLARE').disabled).toBe(true);
    expect(rowBox('FLARE').checked).toBe(false);
    expect(rowBox('BOILER').checked).toBe(true);

    fireEvent.click(one('[data-mpkg-import-next]'));
    fireEvent.click(one('[data-mpkg-confirm-run]'));

    await waitFor(() => expect(document.querySelector('[data-mpkg-done="imported"]')).not.toBeNull());
    expect(sent[2]?.body.planHash).toBe('hash-2');
    expect(sent[2]?.body.select).toEqual(['BOILER']);
  });

  it('новий файл скидає звіт і вибір', async () => {
    mockServer(() => json({}));
    show();
    pickFile();
    await table();
    fireEvent.click(rowBox('FLARE'));

    pickFile('{ nope');

    await screen.findByText('⟦methodologyPackage.fileNotJson⟧');
    expect(document.querySelector('[data-mpkg-import-table]')).toBeNull();
  });
});
