import { describe, it, expect, vi, afterEach, beforeAll } from 'vitest';
import { render, screen, cleanup, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import type { ReactNode } from 'react';
import { PageHeader } from '@/shared/ui/PageHeader';
import { RouteAnnouncer } from '@/shared/ui/RouteAnnouncer';

/**
 * Page header extension (directive №15, §2, Layer 2):
 * `badge`, `count`, `meta`, `back`, `primary`, `secondary[≤2]`, `more[]`.
 *
 * ⛔ This file does NOT duplicate the existing focus and announcement checks - they live in
 * `pages/__tests__/ChangePasswordPage.pageHeader.test.tsx` and stayed without
 * any edit; that was the acceptance condition of the extension. Here exactly
 * what did not exist before is checked, plus one guard: that the new props did not eat
 * focus and announcement (the last `describe`).
 *
 * ⚠ All labels come as PROPS. There are no keys for them in the server catalog
 * (`09-seed.sql`), and `t()` on a nonexistent key would fail the guard
 * `Every_string_the_client_requests_is_in_the_catalog`.
 */
function show(node: ReactNode): void {
  render(
    <MantineProvider>
      <MemoryRouter>
        <div data-testid="host">{node}</div>
      </MemoryRouter>
    </MantineProvider>,
  );
}

/**
 * ⛔ A warm-up of `React.lazy`, and without it half of this file would be
 * FALSE-GREEN.
 *
 * The "More" menu loads via `import()` (budget `D-132`, see the comment in
 * `PageHeader.tsx`), i.e. in the very first frame it is NEVER there - neither when
 * it is not requested, nor when it is requested. A check "the menu did not
 * appear" right after render checks nothing in such a world:
 * it is always green. Verified by mutation - with `overflow` at TWO
 * secondary actions it stayed green.
 *
 * After the first resolved `import()` React remembers the module, and all
 * subsequent renders draw the menu SYNCHRONOUSLY. So one warm-up render
 * here gives the remaining tests back the right to assert "present" and "absent" in the same
 * frame.
 *
 * ⚠ The warm-up title does not repeat any other in the file: `announceRoute`
 * deduplicates by text.
 */
beforeAll(async () => {
  render(
    <MantineProvider>
      <MemoryRouter>
        <PageHeader
          title="Прогрів lazy-меню"
          more={[{ label: 'пункт прогріву' }]}
          moreLabel="Прогрів"
        />
      </MemoryRouter>
    </MantineProvider>,
  );

  // ⚠ We wait for the menu BUTTON: the items live in `Menu.Dropdown` and before opening
  // they are not in the tree at all.
  await screen.findByRole('button', { name: 'Прогрів' });
  cleanup();
});

afterEach(() => {
  cleanup();
});

describe('PageHeader: назва, значок, лічильник, пояснення', () => {
  it('badge і count стоять поруч із назвою', () => {
    show(<PageHeader title="Документи" badge={<span>Чернетка</span>} count={42} />);

    expect(screen.getByRole('heading', { name: 'Документи' })).toBeDefined();
    expect(screen.getByText('Чернетка')).toBeDefined();
    expect(screen.getByText('42')).toBeDefined();
  });

  it('meta — окремий рядок пояснення, а не частина назви', () => {
    show(<PageHeader title="Документи" meta="Період січень 2026, 12 аркушів" />);

    // ⛔ Mutation proof by substitution: if `meta` were drawn into the heading
    // (the simplest way to "get the text on screen"), the accessible name
    // of the heading would contain it - and this `getByRole` by exact name would find
    // nothing.
    expect(screen.getByRole('heading', { name: 'Документи' })).toBeDefined();
    expect(screen.getByText('Період січень 2026, 12 аркушів')).toBeDefined();
  });

  it('back — посилання з адресою, а не декоративна стрілка', () => {
    show(<PageHeader title="Аркуш 3" back={{ label: 'Back to Documents', href: '/documents' }} />);

    const link = screen.getByRole('link', { name: '← Back to Documents' });
    expect(link.getAttribute('href')).toBe('/documents');
  });

  /**
   * ⛔ `D15-06`: an element without data is not drawn.
   *
   * ⚠ What is checked is not "no text" but no EMPTY NODES. This is how it
   * really breaks: a `<Group>` wrapper under `badge`/`count` or a `<Stack>`
   * under `meta`, drawn unconditionally, adds no text - it adds
   * padding around nothing and breaks `justify="space-between"`, and this can be noticed
   * only by eye on the screen.
   *
   * ⛔ Mutation proof (both sides): in `PageHeader.tsx` make the `titleRow`
   * wrapper unconditional (`<Group gap="xs">{headingNode}{badge}…</Group>`
   * instead of the ternary choice) - this test fails with a list of empty nodes,
   * and all the others stay green. Remove the `shown()` check - the same.
   */
  it('без badge/count/meta/дій у шапці немає жодного порожнього вузла', () => {
    show(<PageHeader title="Документи" />);

    const host = screen.getByTestId('host');
    const empty = Array.from(host.querySelectorAll('*'))
      .filter((el) => el.children.length === 0 && (el.textContent ?? '').trim() === '')
      .map((el) => `${el.tagName.toLowerCase()}.${el.className}`);

    expect(empty).toEqual([]);
  });

  it('порожній badge (умовний рендер викликача) теж не лишає обгортки', () => {
    // ⚠ `badge={false}` is the usual form of the call `badge={isDraft && <…/>}`.
    // A check for `!== undefined` does not catch this, and that is why the component
    // has `shown()`, not a comparison with `undefined`.
    show(<PageHeader title="Документи" badge={false} />);

    const host = screen.getByTestId('host');
    const empty = Array.from(host.querySelectorAll('*')).filter(
      (el) => el.children.length === 0 && (el.textContent ?? '').trim() === '',
    );

    expect(empty).toEqual([]);
  });
});

describe('PageHeader: дії', () => {
  it('primary — окрема кнопка, і вона `filled` (L1)', async () => {
    const create = vi.fn();
    show(<PageHeader title="Документи" primary={{ label: 'Створити', onClick: create }} />);

    const button = screen.getByRole('button', { name: 'Створити' });

    // ⚠ `L1` (one main action per screen) is checked by the SCREEN test via
    // `data-variant="filled"`; the attribute appears only from an explicit prop, so
    // it is set explicitly in the component.
    expect(button.getAttribute('data-variant')).toBe('filled');

    await userEvent.click(button);
    expect(create).toHaveBeenCalledOnce();
  });

  it('чинний проп `actions` і далі малюється — розширення нічого не забрало', () => {
    show(
      <PageHeader
        title="Документи"
        actions={<button type="button">Власна дія</button>}
        primary={{ label: 'Створити' }}
      />,
    );

    expect(screen.getByRole('button', { name: 'Власна дія' })).toBeDefined();
    expect(screen.getByRole('button', { name: 'Створити' })).toBeDefined();
  });
});

/**
 * ⛔ The main limit of the extension, and exactly it is proven: TWO secondary actions
 * stay buttons, the THIRD takes all three out of view.
 *
 * ⚠ Both sides of the limit in one description on purpose: a test only for "three - in the menu"
 * would stay green even in a component that hides everything in the menu, and a test
 * only for "two - buttons" in one that hides nothing.
 */
describe('PageHeader: межа secondary ≤ 2', () => {
  const exportAction = { label: 'Експорт', onClick: vi.fn() };
  const printAction = { label: 'Друк', onClick: vi.fn() };
  const two = [exportAction, printAction];
  const three = [exportAction, printAction, { label: 'Архів', onClick: vi.fn() }];

  it("дві secondary лишаються кнопками, меню не з'являється", () => {
    show(<PageHeader title="Документи" secondary={two} />);

    expect(screen.getByRole('button', { name: 'Експорт' })).toBeDefined();
    expect(screen.getByRole('button', { name: 'Друк' })).toBeDefined();
    expect(screen.queryByRole('button', { name: 'More' })).toBeNull();
  });

  it('три secondary зникають із видноти — лишається одна кнопка меню', () => {
    show(<PageHeader title="Документи" secondary={three} />);

    expect(screen.queryByRole('button', { name: 'Експорт' })).toBeNull();
    expect(screen.queryByRole('button', { name: 'Друк' })).toBeNull();
    expect(screen.queryByRole('button', { name: 'Архів' })).toBeNull();

    // ⛔ And this is not "the third moved": exactly ONE button is in view - the menu.
    expect(screen.getAllByRole('button')).toHaveLength(1);
    expect(screen.getByRole('button', { name: 'More' })).toBeDefined();
  });

  it('усі три доступні в меню — жодна не загубилася по дорозі', async () => {
    const archive = vi.fn();
    show(
      <PageHeader
        title="Документи"
        secondary={[exportAction, printAction, { label: 'Архів', onClick: archive }]}
      />,
    );

    await userEvent.click(screen.getByRole('button', { name: 'More' }));

    await waitFor(() => {
      expect(screen.getByRole('menuitem', { name: 'Експорт' })).toBeDefined();
    });

    expect(screen.getByRole('menuitem', { name: 'Друк' })).toBeDefined();

    await userEvent.click(screen.getByRole('menuitem', { name: 'Архів' }));
    expect(archive).toHaveBeenCalledOnce();
  });

  it('more[] іде в меню завжди, навіть коли secondary лишилися кнопками', async () => {
    const purge = vi.fn();
    show(<PageHeader title="Документи" secondary={two} more={[{ label: 'Очистити', onClick: purge }]} />);

    // Both secondary - in view…
    expect(screen.getByRole('button', { name: 'Експорт' })).toBeDefined();

    // …and the menu is there anyway, because it holds `more`.
    await userEvent.click(screen.getByRole('button', { name: 'More' }));

    await waitFor(() => {
      expect(screen.getByRole('menuitem', { name: 'Очистити' })).toBeDefined();
    });

    // ⛔ And the secondary are NOT duplicated in the menu: otherwise the same action would be
    // available in two ways at once.
    expect(screen.queryByRole('menuitem', { name: 'Експорт' })).toBeNull();

    await userEvent.click(screen.getByRole('menuitem', { name: 'Очистити' }));
    expect(purge).toHaveBeenCalledOnce();
  });

  it('підпис кнопки меню задається пропом — літерал лише за замовчуванням', () => {
    show(<PageHeader title="Документи" more={[{ label: 'Очистити' }]} moreLabel="Ще" />);

    expect(screen.getByRole('button', { name: 'Ще' })).toBeDefined();
    expect(screen.queryByRole('button', { name: 'More' })).toBeNull();
  });
});

/**
 * ⛔ The extension guard: the new props have no right to cost focus and
 * announcement. The existing tests check this on a header WITHOUT the new props -
 * i.e. exactly the path through which the extension could break them does not
 * pass there.
 */
describe('PageHeader: фокус і оголошення переживають нові пропи', () => {
  it('із back/badge/meta/дій заголовок і далі бере фокус і оголошується', async () => {
    render(
      <MantineProvider>
        <MemoryRouter>
          <RouteAnnouncer />
          {/*
            ⚠ The title here deliberately does NOT repeat any of the previous ones in this file
            : `announceRoute` deduplicates by text in a module
            variable, and a repeated title would give an empty announcement area -
            i.e. the test would fail for the wrong reason.
          */}
          <PageHeader
            title="Зведення за IV квартал"
            back={{ label: 'Back to Documents', href: '/documents' }}
            badge={<span>Чернетка</span>}
            count={7}
            meta="Період січень 2026"
            primary={{ label: 'Зберегти' }}
            secondary={[{ label: 'Експорт' }, { label: 'Друк' }]}
            more={[{ label: 'Очистити' }]}
          />
        </MemoryRouter>
      </MantineProvider>,
    );

    const heading = screen.getByRole('heading', { name: 'Зведення за IV квартал' });

    expect(document.activeElement).toBe(heading);
    expect(heading.getAttribute('tabindex')).toBe('-1');

    await waitFor(() => {
      expect(screen.getByRole('status').textContent).toBe('Зведення за IV квартал');
    });
  });
});
