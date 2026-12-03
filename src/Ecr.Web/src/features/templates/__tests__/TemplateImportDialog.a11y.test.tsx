import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { mantineProviderProps } from '@/shared/theme/provider';
import { describe as describeViolations, findViolations } from '@/test/a11y';
import { Themes } from '@/test/__tests__/a11yFixtures';
import { TemplateImportDialog } from '../TemplateImportDialog';
import { PackageJson, planReport } from './templateImportFixtures';

/**
 * Діалог імпорту пакета шаблону: axe без порушень рівня critical/serious у світлій і темній темі — із завантаженим звітом
 * (блокери, SSRS, прапорці згод, розкритий перелік) і з причиною, чому «Імпортувати» вимкнено. Фокус після кроку — на
 * заголовку кроку, оголошення стану — у `role="status"`.
 */
afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

describe('TemplateImportDialog — axe', () => {
  it.each(Themes)('тема %s: звіт із залежностями, прапорцями й поясненням', async (scheme) => {
    vi.stubGlobal(
      'fetch',
      vi.fn(async () => new Response(JSON.stringify(planReport()), { status: 200, headers: { 'Content-Type': 'application/json' } })),
    );

    render(
      <MantineProvider {...mantineProviderProps} forceColorScheme={scheme}>
        <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
          <MemoryRouter>
            <TemplateImportDialog onClose={() => undefined} />
          </MemoryRouter>
        </QueryClientProvider>
      </MantineProvider>,
    );

    // Пастка фокуса Mantine вмикається після відкриття; людина обирає файл уже після цього.
    await new Promise((resolve) => setTimeout(resolve, 60));
    const input = document.querySelector<HTMLInputElement>('input[type="file"]') as HTMLInputElement;
    const file = new File([PackageJson], 'p.ecr-template.json', { type: 'application/json' });
    Object.defineProperty(file, 'text', { value: () => Promise.resolve(PackageJson) });
    fireEvent.change(input, { target: { files: [file] } });
    await screen.findByText('⟦templatePackage.ssrs.heading⟧');

    // Фокус після кроку — на заголовку кроку (до будь-яких дій людини).
    expect((document.activeElement as HTMLElement).getAttribute('data-tpl-step')).toBe('review');

    // Розкритий перелік — теж у перевірці.
    const card = document.querySelector('[data-tpl-dependency="STATUSES"]') as HTMLElement;
    fireEvent.click(card.querySelector('[data-tpl-expand]') as HTMLElement);

    // Діалог Mantine — у порталі (поза `container`), тож axe дивиться на весь документ.
    const violations = await findViolations(document.body);
    expect(violations, describeViolations(violations)).toHaveLength(0);

    // Стан оголошується.
    expect(document.querySelector('[data-tpl-status][role="status"]')).not.toBeNull();
    // Прапорці мають доступні імена, кнопка «Імпортувати» вимкнена, причина названа.
    expect(screen.getAllByRole('checkbox', { name: /templatePackage\.check(Create|Extend)/ })).toHaveLength(3);
    expect(document.querySelector('[data-tpl-why-disabled]')).not.toBeNull();
  });
});
