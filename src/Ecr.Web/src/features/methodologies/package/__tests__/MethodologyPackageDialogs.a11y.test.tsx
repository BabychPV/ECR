import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { mantineProviderProps } from '@/shared/theme/provider';
import { describe as describeViolations, findViolations } from '@/test/a11y';
import { Themes } from '@/test/__tests__/a11yFixtures';
import { MethodologyExportDialog } from '../MethodologyExportDialog';
import { MethodologyImportDialog } from '../MethodologyImportDialog';
import { Methodologies, PackageJson, planReport } from './methodologyPackageFixtures';

/**
 * Methodology package dialogs: axe with no critical/serious violations in the light and dark theme — export with selection and
 * import with a report (blocker, warnings, disabled rows). Every checkbox has an accessible name, the state is announced.
 */
afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

describe('діалоги пакета методологій — axe', () => {
  it.each(Themes)('тема %s: експорт із вибраними рядками', async (scheme) => {
    render(
      <MantineProvider {...mantineProviderProps} forceColorScheme={scheme}>
        <MethodologyExportDialog methodologies={Methodologies} onClose={() => undefined} />
      </MantineProvider>,
    );
    await new Promise((resolve) => setTimeout(resolve, 60));
    fireEvent.click(document.querySelector('[data-mpkg-export-all]') as HTMLElement);

    const violations = await findViolations(document.body);
    expect(violations, describeViolations(violations)).toHaveLength(0);
    expect(document.querySelector('[data-mpkg-export-count][role="status"]')).not.toBeNull();
  });

  it.each(Themes)('тема %s: імпорт зі звітом', async (scheme) => {
    vi.stubGlobal(
      'fetch',
      vi.fn(async () => new Response(JSON.stringify(planReport()), { status: 200, headers: { 'Content-Type': 'application/json' } })),
    );

    render(
      <MantineProvider {...mantineProviderProps} forceColorScheme={scheme}>
        <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
          <MemoryRouter>
            <MethodologyImportDialog onClose={() => undefined} />
          </MemoryRouter>
        </QueryClientProvider>
      </MantineProvider>,
    );

    // The Mantine focus trap turns on after opening; the person chooses the file only after that.
    await new Promise((resolve) => setTimeout(resolve, 60));
    const input = document.querySelector<HTMLInputElement>('input[type="file"]') as HTMLInputElement;
    const file = new File([PackageJson], 'm.ecr-methodology.json', { type: 'application/json' });
    Object.defineProperty(file, 'text', { value: () => Promise.resolve(PackageJson) });
    fireEvent.change(input, { target: { files: [file] } });
    await waitFor(() => expect(document.querySelector('[data-mpkg-import-table]')).not.toBeNull());

    // Focus after the step — on the step heading.
    expect((document.activeElement as HTMLElement).getAttribute('data-mpkg-step')).toBe('review');

    const violations = await findViolations(document.body);
    expect(violations, describeViolations(violations)).toHaveLength(0);
    expect(document.querySelector('[data-mpkg-status][role="status"]')).not.toBeNull();
  });
});
