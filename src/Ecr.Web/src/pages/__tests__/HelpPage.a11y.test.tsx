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
 * Сторінка — перехід від кнопки (`?from=/documents/1`) на справжній розділ `04-dokument.md`:
 * заголовки, списки, таблиці, знімки. Мова — з адреси, якщо названа явно (тут `ru` при інтерфейсі `en`).
 */
const me = vi.hoisted(() => ({ permissions: ['Document.View'] as string[], isSimulation: false }));

vi.mock('@/shared/session/useSession', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/shared/session/useSession')>()),
  useSession: () => ({ data: me }),
}));

registerA11yFetchMock();

beforeEach(async () => {
  me.permissions = ['Document.View'];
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
      expect(container.querySelector('[data-help-group="admin"]')).toBeNull();
      expect(container.querySelector('[data-help-section="01-vhod"]')).not.toBeNull();
      // Ручного перемикача мов немає: мова — з профілю.
      expect(screen.queryByRole('link', { name: 'Русский' })).toBeNull();

      const violations = await findViolations(container);
      expect(violations, describeViolations(violations)).toHaveLength(0);
    });

    it(`${colorScheme}: адміну — окрема група «For administrators» у змісті й позначка на адмін-розділі`, async () => {
      me.permissions = ['Document.View', 'Security.ManageRoles'];
      const { container } = render(
        <RouteShell colorScheme={colorScheme} path={routes.help.path} entry="/help/en/a05-bezopasnost">
          <HelpPage />
        </RouteShell>,
      );
      await screen.findByRole('heading', { name: 'A5. Security: roles, access, users' });
      const group = screen.getByRole('group', { name: 'For administrators' });
      expect(group.querySelector('[data-help-section="a05-bezopasnost"]')).not.toBeNull();
      expect(group.querySelector('[data-help-section="01-vhod"]')).toBeNull();
      expect(container.querySelector('article [data-help-group="admin"]')?.textContent).toBe('For administrators');

      const violations = await findViolations(container);
      expect(violations, describeViolations(violations)).toHaveLength(0);
    });
  }
});

describe('Довідка — мова з адреси', { timeout: 120_000 }, () => {
  // b60: /help/ru/index і /help/kz/index при інтерфейсі en показували англійський індекс.
  for (const [lang, title] of [
    ['ru', 'ECR Web: руководство пользователя'],
    ['kz', 'ECR Web: пайдаланушы нұсқаулығы'],
  ] as const) {
    it(`/help/${lang}/index при інтерфейсі en — довідка мовою адреси`, async () => {
      const { container } = render(
        <RouteShell colorScheme="light" path={routes.help.path} entry={`/help/${lang}/index`}>
          <HelpPage />
        </RouteShell>,
      );
      await screen.findByRole('heading', { name: title });
      // fx-calc-issues-ui-1213: заголовок сторінки — мовою довідки (адреси), а не інтерфейсу.
      expect(screen.getByRole('heading', { level: 1, name: lang === 'ru' ? 'Справка' : 'Анықтама' })).toBeTruthy();
      expect(container.querySelector('.ecr-help')?.getAttribute('lang')).toBe(lang === 'kz' ? 'kk' : 'ru');
    });
  }
});

describe('Довідка — група адміністратора мовою довідки', { timeout: 120_000 }, () => {
  // fx-live-b70-meds AC-4: /help/ru/index при інтерфейсі en лишав «FOR ADMINISTRATORS» англійською.
  for (const [lang, group] of [
    ['ru', 'Для администраторов'],
    ['kz', 'Әкімшілерге'],
  ] as const) {
    it(`/help/${lang}/index — група адміна «${group}»`, async () => {
      me.permissions = ['Document.View', 'Security.ManageRoles'];
      const { container } = render(
        <RouteShell colorScheme="light" path={routes.help.path} entry={`/help/${lang}/index`}>
          <HelpPage />
        </RouteShell>,
      );
      await screen.findByRole('group', { name: group });
      expect(container.querySelector('.ecr-help-toc-group-title')?.textContent).toBe(group);
    });
  }
});
