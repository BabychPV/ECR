import type { JSX } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import type { ValidationFindingDto } from '@/api/types';
import { testTheme } from '@/test/render';
import { DocumentInspector } from '../DocumentInspector';

/**
 * ✎ submitted-months AC-4: поки таблиці документа не прийшли, кнопка Issues не каже «0 on this sheet · 33 in document»
 * (число документа є, аркуша ще нема) — нейтральне «Issues» без чисел.
 */

const Findings: ValidationFindingDto[] = Array.from({ length: 3 }, (_, index) => ({
  severity: 'Warning',
  ruleCode: 'HRS',
  message: `Hours exceed the period ${String(index)}`,
  tableDefId: 1,
  rowKey: `R${String(index)}`,
  columnCode: 'C1',
  blocksSave: false,
}));

function Harness(): JSX.Element {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  return (
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={client}>
        <MemoryRouter initialEntries={['/documents/96']}>
          <DocumentInspector documentId={96} periodKey={202601} tables={[]} messages={Findings} onSelectFinding={() => undefined} />
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>
  );
}

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

describe('DocumentInspector: таблиці ще вантажаться', () => {
  it('кнопка Issues без чисел і без «No issues»', () => {
    vi.stubGlobal('fetch', vi.fn(async () => new Response('[]', { status: 200, headers: { 'Content-Type': 'application/json' } })));
    render(<Harness />);

    const button = document.querySelector('[data-inspector-issues]');
    expect(button?.getAttribute('data-inspector-issues')).toBe('none');
    expect(button?.getAttribute('data-inspector-issues-sheet')).toBe('0');
    expect(button?.textContent).not.toMatch(/\d/);
    expect(button?.textContent).not.toContain('inspector.noIssues');
    expect(screen.queryByText(/inspector\.issues\.trigger/)).toBeNull();
  });
});
