import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { Shell, Themes } from '@/test/__tests__/a11yFixtures';
import { describe as describeViolations, findViolations } from '@/test/a11y';
import { fakeT, Harness, manyFields, nineFields } from './headerFixtures';
import { HeaderPublishImpact } from '../HeaderPublishImpact';
import { withRole } from '../headerRoles';
import { Published, Roles } from './headerFixtures';

/**
 * Header editor, the four approved states in both themes: edit (strip closed), a role moving (warning), an empty
 * required role, and the part of the publish dialog. axe in jsdom does not see contrast: the colours are the theme's
 * status palette (the same pairs the theme contrast test covers) and are measured in a real browser in the pictures.
 */
vi.mock('@/shared/i18n', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/shared/i18n')>()),
  t: (key: string, params?: Record<string, string | number>) => fakeT(key, params),
}));

afterEach(cleanup);

async function scan(container: Element): Promise<void> {
  await waitFor(() => expect(container.textContent).not.toContain('⟦'));
  const violations = await findViolations(container);
  expect(violations, describeViolations(violations)).toHaveLength(0);
}

describe('HeaderEditor — accessibility', { timeout: 180_000 }, () => {
  for (const colorScheme of Themes) {
    it(`${colorScheme}: edit — strip closed, table, inspector of a key field`, async () => {
      const { container } = render(
        <Shell colorScheme={colorScheme}>
          <Harness initial={nineFields()} selectedCode="Ref_No" onRetype={() => undefined} typeHint={() => fakeT('permits.editor.header.values.some', { count: 9, total: 42 })} />
        </Shell>,
      );
      await scan(container);
    });

    it(`${colorScheme}: a role moving — strip open, warning, flag columns open`, async () => {
      const user = userEvent.setup();
      const { container } = render(
        <Shell colorScheme={colorScheme}>
          <Harness initial={nineFields()} />
        </Shell>,
      );
      await user.click(screen.getByRole('button', { name: 'Edit what the system uses' }));
      await user.click(screen.getByText(/Fixed flag columns/));
      await user.selectOptions(screen.getByRole('combobox', { name: /Actual end date/ }), 'Extended');
      await screen.findByRole('alert', { name: /Moving the role/ });
      await scan(container);
      await user.click(screen.getByRole('button', { name: 'Move role' }));
      await scan(container);
    });

    it(`${colorScheme}: an empty required role, sixty fields, long names`, async () => {
      const columns = manyFields(60).map((c, i) => (i === 3 ? { ...c, nameL10n: { en: 'x'.repeat(120) } } : c));
      const { container } = render(
        <Shell colorScheme={colorScheme}>
          <Harness initial={columns} publishedRoles={{}} />
        </Shell>,
      );
      await scan(container);
    });

    it(`${colorScheme}: the part of the publish dialog`, async () => {
      const columns = withRole(withRole(nineFields(), 'r.beta', 'Extended'), 'r.alpha', null);
      const { container } = render(
        <Shell colorScheme={colorScheme}>
          <HeaderPublishImpact columns={columns} roles={Roles} published={Published} permitCount={42} />
        </Shell>,
      );
      await scan(container);
    });
  }
});
