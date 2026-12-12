import type { JSX } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { saveBlob } from '@/shared/download/saveBlob';
import { showApiError } from '@/shared/ui/notify';
import { testTheme } from '@/test/render';
import { TemplateExportButton } from '../TemplateExportButton';
import { useTemplateImport } from '../TemplateImportLauncher';

/**
 * Права на кнопки пакета шаблону: «Експорт» — `Template.View`, «Імпортувати шаблон» — `Template.Import`; відмова експорту
 * (`403 templateExportRegistries`) показується повідомленням сервера, файл не віддається.
 */
vi.mock('@/shared/download/saveBlob', () => ({ saveBlob: vi.fn() }));
vi.mock('@/shared/ui/notify', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/shared/ui/notify')>()),
  showApiError: vi.fn(),
}));

const me = (permissions: string[]): unknown => ({
  denies: [],
  grants: {},
  isSimulation: false,
  language: 'en',
  mustChangePassword: false,
  permissions,
  simulatedForUserId: null,
  userId: 9,
  userName: 'tester',
});

const requested: string[] = [];

function mockServer(permissions: string[], exportResponse?: () => Response): void {
  requested.length = 0;
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);
      requested.push(url);
      if (url.includes('/api/v1/me')) {
        return new Response(JSON.stringify(me(permissions)), { status: 200, headers: { 'Content-Type': 'application/json' } });
      }

      if (url.includes('/export') && exportResponse !== undefined) return exportResponse();

      throw new Error(`неочікуваний запит у тесті: ${url}`);
    }),
  );
}

function Importer(): JSX.Element {
  const action = useTemplateImport();

  return (
    <div>
      {action.allowed && (
        <button type="button" onClick={action.open}>
          open-import
        </button>
      )}
      {action.dialog}
    </div>
  );
}

function show(node: JSX.Element): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={client}>
        <MemoryRouter>{node}</MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
}

const settle = async (): Promise<void> => {
  await waitFor(() => expect(requested.some((url) => url.includes('/api/v1/me'))).toBe(true));
  await new Promise((resolve) => setTimeout(resolve, 20));
};

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  vi.mocked(saveBlob).mockClear();
  vi.mocked(showApiError).mockClear();
});

describe('кнопки пакета шаблону', () => {
  it('«Імпортувати шаблон» є лише з Template.Import', async () => {
    mockServer(['Template.View', 'Template.Edit']);
    show(<Importer />);
    await settle();
    expect(screen.queryByRole('button', { name: 'open-import' })).toBeNull();

    cleanup();
    mockServer(['Template.Import']);
    show(<Importer />);

    fireEvent.click(await screen.findByRole('button', { name: 'open-import' }));
    expect(await screen.findByText('⟦templatePackage.importTitle⟧')).toBeDefined();
  });

  it('«Експорт» є лише з Template.View', async () => {
    mockServer(['Template.Import']);
    show(<TemplateExportButton templateVersionId={5} templateCode="TPL" version="1.0" />);
    await settle();
    expect(document.querySelector('[data-template-export]')).toBeNull();

    cleanup();
    mockServer(['Template.View']);
    show(<TemplateExportButton templateVersionId={5} templateCode="TPL" version="1.0" />);

    expect(await screen.findByRole('button', { name: /templatePackage.exportVersionLabel/ })).toBeDefined();
  });

  it('«Експорт» завантажує файл з іменем сервера, а без імені — <код>-<версія>.ecr-template.json', async () => {
    mockServer(['Template.View'], () => new Response('{}', { status: 200, headers: { 'Content-Disposition': 'attachment; filename="TPL-1.0.ecr-template.json"' } }));
    show(<TemplateExportButton templateVersionId={5} templateCode="TPL" version="1.0" />);

    fireEvent.click(await screen.findByRole('button', { name: /templatePackage.exportVersionLabel/ }));

    await waitFor(() => expect(saveBlob).toHaveBeenCalledTimes(1));
    expect(requested.some((url) => url.endsWith('/api/v1/template-versions/5/export'))).toBe(true);
    expect(vi.mocked(saveBlob).mock.calls[0]?.[1]).toBe('TPL-1.0.ecr-template.json');

    cleanup();
    mockServer(['Template.View'], () => new Response('{}', { status: 200 }));
    show(<TemplateExportButton templateVersionId={6} templateCode="TPL" version="2.0" />);
    fireEvent.click(await screen.findByRole('button', { name: /templatePackage.exportVersionLabel/ }));

    await waitFor(() => expect(saveBlob).toHaveBeenCalledTimes(2));
    expect(vi.mocked(saveBlob).mock.calls[1]?.[1]).toBe('TPL-2.0.ecr-template.json');
  });

  it('403 templateExportRegistries: показано відмову сервера, файл не віддано', async () => {
    mockServer(
      ['Template.View'],
      () =>
        new Response(
          JSON.stringify({
            title: 'err.ECR-AUTH-0403',
            status: 403,
            errorCode: 'ECR-AUTH-0403',
            correlationId: 'c',
            detail: 'registries denied',
            messageKey: 'err.ECR-AUTH-0403.templateExportRegistries',
          }),
          { status: 403, headers: { 'Content-Type': 'application/json' } },
        ),
    );
    show(<TemplateExportButton templateVersionId={5} templateCode="TPL" version="1.0" />);

    fireEvent.click(await screen.findByRole('button', { name: /templatePackage.exportVersionLabel/ }));

    await waitFor(() => expect(showApiError).toHaveBeenCalledTimes(1));
    expect(saveBlob).not.toHaveBeenCalled();
    const error = vi.mocked(showApiError).mock.calls[0]?.[0] as { problem: { extensions2?: Record<string, unknown> } };
    expect(error.problem.extensions2?.['messageKey']).toBe('err.ECR-AUTH-0403.templateExportRegistries');
  });
});
