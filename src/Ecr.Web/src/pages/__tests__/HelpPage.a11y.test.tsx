import { beforeEach, describe, expect, it, vi } from 'vitest';
import { render, screen } from '@testing-library/react';
import { HelpButton } from '@/app/HelpButton';
import { routes } from '@/app/routes';
import { HelpPage } from '@/pages/HelpPage';
import { loadCatalog } from '@/shared/i18n';
import { RouteShell, Shell, Themes, registerA11yFetchMock } from '@/test/__tests__/a11yFixtures';
import { describe as describeViolations, findViolations } from '@/test/a11y';

/**
 * Кнопка «Справка» в шапці й сторінка довідки в обох темах — без блокуючих порушень axe.
 * Сторінка — перехід від кнопки (`?from=/documents/1`) на справжній розділ `ru/04-dokument.md`:
 * заголовки, списки, таблиці, знімки.
 */
const me = vi.hoisted(() => ({ permissions: ['Document.View'], isSimulation: false }));

vi.mock('@/shared/session/useSession', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/shared/session/useSession')>()),
  useSession: () => ({ data: me }),
}));

registerA11yFetchMock();

beforeEach(async () => {
  await loadCatalog('en', 'public');
  await loadCatalog('en', 'private');
});

describe('Довідка — доступність', { timeout: 120_000 }, () => {
  for (const colorScheme of Themes) {
    it(`${colorScheme}: кнопка в шапці — посилання з доступною назвою`, async () => {
      const { container } = render(
        <Shell colorScheme={colorScheme}>
          <HelpButton />
        </Shell>,
      );
      const link = screen.getByRole('link', { name: 'Help' });
      expect(link.getAttribute('href')).toBe('/help/en/index?from=%2F');
      expect(link.getAttribute('target')).toBe('_blank');

      const violations = await findViolations(container);
      expect(violations, describeViolations(violations)).toHaveLength(0);
    });

    it(`${colorScheme}: сторінка розділу без порушень, адмін-розділів у змісті немає`, async () => {
      const { container } = render(
        <RouteShell colorScheme={colorScheme} path={routes.help.path} entry="/help/ru/index?from=%2Fdocuments%2F1">
          <HelpPage />
        </RouteShell>,
      );
      await screen.findByRole('heading', { name: '4. Работа в документе' });
      expect(container.querySelector('[data-help-section="a05-bezopasnost"]')).toBeNull();
      expect(container.querySelector('[data-help-section="01-vhod"]')).not.toBeNull();

      const violations = await findViolations(container);
      expect(violations, describeViolations(violations)).toHaveLength(0);
    });
  }
});
