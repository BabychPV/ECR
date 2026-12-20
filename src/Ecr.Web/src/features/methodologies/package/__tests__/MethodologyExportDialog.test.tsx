import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { saveBlob } from '@/shared/download/saveBlob';
import { showDone } from '@/shared/ui/notify';
import { testTheme } from '@/test/render';
import { MethodologyExportDialog } from '../MethodologyExportDialog';
import { Methodologies } from './methodologyPackageFixtures';

/**
 * Methodology export dialog: multiple selection (nothing pre-selected), a methodology without a script version
 * cannot be marked, "select all" acts on the shown rows, the version is chosen in the row, libraries are added by default.
 *
 * ⛔ Mutations: remove `disabled={!exportable}` and the first test goes red; send `row.versions[0]` instead of the chosen version and
 * the second goes red.
 */
vi.mock('@/shared/ui/notify', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/shared/ui/notify')>()),
  showDone: vi.fn(),
}));
vi.mock('@/shared/download/saveBlob', () => ({ saveBlob: vi.fn() }));

interface Sent {
  readonly versionIds: number[];
  readonly includeLibraries: boolean;
}

const sent: Sent[] = [];

function mockServer(file: unknown, status = 200): void {
  sent.length = 0;
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      if (!url.includes('/api/v1/methodologies/package/export')) throw new Error(`неочікуваний запит у тесті: ${url}`);
      sent.push(JSON.parse(String(init?.body)) as Sent);

      return new Response(JSON.stringify(file), {
        status,
        headers:
          status === 200
            ? { 'Content-Type': 'application/json', 'Content-Disposition': 'attachment; filename="pack.ecr-methodology.json"' }
            : { 'Content-Type': 'application/problem+json' },
      });
    }),
  );
}

function show(onClose: () => void = () => undefined): void {
  render(
    <MantineProvider theme={testTheme}>
      <MethodologyExportDialog methodologies={Methodologies} onClose={onClose} />
    </MantineProvider>,
  );
}

const one = <T extends HTMLElement>(selector: string): T => document.querySelector<T>(selector) as T;
const rowBox = (code: string): HTMLInputElement => one(`[data-mpkg-export-row="${code}"] input[type="checkbox"]`);
const runButton = (): HTMLButtonElement => one('[data-mpkg-export-run]');

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  vi.mocked(showDone).mockClear();
  vi.mocked(saveBlob).mockClear();
});

describe('MethodologyExportDialog', () => {
  it('нічого не відмічено; без вибору експорт вимкнено; формульну методологію позначити не можна', () => {
    mockServer({});
    show();

    for (const code of ['FLARE', 'BOILER', 'LIB_COMMON']) expect(rowBox(code).checked).toBe(false);
    expect(rowBox('OLD_FORMULA').disabled).toBe(true);
    expect(one('[data-mpkg-export-row="OLD_FORMULA"]').textContent).toContain('⟦methodologyPackage.noScriptVersion⟧');
    expect(runButton().disabled).toBe(true);
    expect(one<HTMLInputElement>('[data-mpkg-export-libraries]').checked).toBe(true);

    // "Select all" does not touch a row that cannot be exported.
    fireEvent.click(one('[data-mpkg-export-all]'));
    expect(rowBox('FLARE').checked).toBe(true);
    expect(rowBox('OLD_FORMULA').checked).toBe(false);
    expect(runButton().disabled).toBe(false);

    fireEvent.click(one('[data-mpkg-export-all]'));
    expect(rowBox('FLARE').checked).toBe(false);
    expect(runButton().disabled).toBe(true);
  });

  it('кілька методологій одним файлом: вибрані версії, бібліотеки увімкнено, файл збережено, діалог закрито', async () => {
    mockServer({ methodologies: [{}, {}, {}], warnings: [] });
    const onClose = vi.fn();
    show(onClose);

    fireEvent.click(rowBox('FLARE'));
    fireEvent.click(rowBox('BOILER'));
    // FLARE has two versions: by default the current one (2.0), the person picks the older one.
    const select = one<HTMLSelectElement>('[data-mpkg-export-row="FLARE"] select');
    expect(select.value).toBe('11');
    fireEvent.change(select, { target: { value: '10' } });

    // A double click exports one file.
    fireEvent.click(runButton());
    fireEvent.click(runButton());

    await waitFor(() => expect(onClose).toHaveBeenCalledTimes(1));
    expect(sent).toEqual([{ versionIds: [10, 20], includeLibraries: true }]);
    expect(saveBlob).toHaveBeenCalledTimes(1);
    expect(vi.mocked(saveBlob).mock.calls[0]?.[1]).toBe('pack.ecr-methodology.json');
    expect(showDone).toHaveBeenCalledTimes(1);
  });

  it('пошук звужує рядки, а вибір поза пошуком зберігається', () => {
    mockServer({});
    show();

    fireEvent.click(rowBox('BOILER'));
    fireEvent.change(one('[data-mpkg-export-search]'), { target: { value: 'flare' } });

    expect(document.querySelector('[data-mpkg-export-row="BOILER"]')).toBeNull();
    fireEvent.click(one('[data-mpkg-export-all]'));
    fireEvent.change(one('[data-mpkg-export-search]'), { target: { value: '' } });

    expect(rowBox('FLARE').checked).toBe(true);
    expect(rowBox('BOILER').checked).toBe(true);
    expect(rowBox('LIB_COMMON').checked).toBe(false);
  });

  it('зауваги експорту (бібліотеку не додано) лишають діалог відкритим і показані', async () => {
    mockServer({
      methodologies: [{}],
      warnings: [{ code: 'libraryNotIncluded', params: { library: 'LIB_X', usedBy: 'FLARE' }, detail: 'd' }],
    });
    const onClose = vi.fn();
    show(onClose);

    fireEvent.click(rowBox('FLARE'));
    fireEvent.click(one('[data-mpkg-export-libraries]'));
    fireEvent.click(runButton());

    await waitFor(() => expect(document.querySelector('[data-mpkg-export-notes]')).not.toBeNull());
    expect(sent[0]?.includeLibraries).toBe(false);
    expect(one('[data-mpkg-export-notes]').textContent).toContain('methodologyPackage.issue.libraryNotIncluded (library=LIB_X, usedBy=FLARE)');
    expect(onClose).not.toHaveBeenCalled();
  });

  it('відмова сервера показана, файл не зберігається', async () => {
    mockServer(
      { title: 'err.ECR-CALC-0422', status: 422, errorCode: 'ECR-CALC-0422', correlationId: 'c', detail: 'not a script' },
      422,
    );
    show();

    fireEvent.click(rowBox('FLARE'));
    fireEvent.click(runButton());

    await waitFor(() => expect(document.querySelector('[role="alert"]')).not.toBeNull());
    expect(saveBlob).not.toHaveBeenCalled();
    expect(runButton().disabled).toBe(false);
  });
});
