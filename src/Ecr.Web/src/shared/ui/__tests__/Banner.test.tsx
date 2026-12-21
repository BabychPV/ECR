import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MantineProvider } from '@mantine/core';
import type { JSX, ReactNode } from 'react';
import { theme } from '@/shared/theme/theme';
import { Banner, ResultBanner } from '@/shared/ui/Banner';

/**
 * `Banner` / `ResultBanner` — directive #15 §2, layer 2:
 * «`role="status"` for success, `role="alert"` for danger».
 *
 * ⛔ EXACTLY THE ROLE is checked, not the colour. Colour does not exist for a screen reader at all,
 * while the role determines whether a person will be interrupted mid-sentence. A colour test would
 * be a test for something nobody hears.
 *
 * ⛔ Why this is not a «redundant library check»: Mantine `Alert` hard-codes
 * `role="alert"` AFTER spreading foreign props, so `<Alert role="status">`
 * silently does not work. The very first naive implementation would give danger correctly and
 * success not, and the difference is visible neither on screen nor in any snapshot.
 */

function mount(node: ReactNode): JSX.Element {
  return <MantineProvider theme={theme}>{node}</MantineProvider>;
}

afterEach(() => {
  cleanup();
});

describe('Banner — роль живої області відповідає тону', () => {
  it('success — role="status" (ввічливо), а НЕ alert', () => {
    render(mount(<Banner tone="success" title="Saved" text="Next: submit for approval." testId="b" />));

    const banner = screen.getByTestId('b');

    // A positive assertion: the role is exactly `status`. The wording «not alert»
    // would stay green even when there is no banner at all (#384).
    expect(banner.getAttribute('role')).toBe('status');
    expect(screen.getByRole('status')).toBe(banner);
    expect(screen.queryByRole('alert')).toBeNull();
  });

  it('danger — role="alert" (перебиває), а НЕ status', () => {
    render(mount(<Banner tone="danger" title="Save failed" text="Nothing was written." testId="b" />));

    const banner = screen.getByTestId('b');

    expect(banner.getAttribute('role')).toBe('alert');
    expect(screen.getByRole('alert')).toBe(banner);
    expect(screen.queryByRole('status')).toBeNull();
  });

  it('warning перебиває, info — ні (рішення набору, не цитата директиви)', () => {
    const { unmount } = render(mount(<Banner tone="warning" text="Period closes in 2 days." testId="w" />));
    expect(screen.getByTestId('w').getAttribute('role')).toBe('alert');
    unmount();

    render(mount(<Banner tone="info" text="Waiting for approval." testId="i" />));
    expect(screen.getByTestId('i').getAttribute('role')).toBe('status');
  });

  it('ResultBanner — це success: роль status, і тон не перевизначається', () => {
    render(mount(<ResultBanner title="Version published" text="Next: open the document." testId="r" />));

    const banner = screen.getByTestId('r');

    expect(banner.getAttribute('role')).toBe('status');
    expect(banner.getAttribute('data-tone')).toBe('success');
  });
});

describe('Banner — колір береться з теми, а не з літерала', () => {
  it.each([
    ['danger', 'statusError'],
    ['warning', 'statusWarning'],
    ['success', 'statusSuccess'],
    ['info', 'brand'],
  ] as const)('тон %s малюється кольором теми %s', (tone, token) => {
    render(mount(<Banner tone={tone} text="text" testId="b" />));

    /*
     * ⚠ What is checked is not the token string itself (that would be checking one's own
     * code), but that Mantine RESOLVED it into a theme variable: `--alert-bg`
     * receives a value of the form `var(--mantine-color-<token>-light)`. If the
     * component had the literal `#B42318`, it would be exactly that here — and the test
     * would go red without waiting for the linter.
     */
    const style = screen.getByTestId('b').getAttribute('style') ?? '';

    expect(style).toContain(`--mantine-color-${token}-`);
    expect(style).not.toMatch(/#[0-9a-fA-F]{3,8}\b/);
  });
});

describe('Banner — елемент без даних не малюється (D15-06)', () => {
  it('без заголовка, тексту й дій смуга не з’являється взагалі', () => {
    const { container } = render(mount(<Banner tone="success" testId="empty" />));

    // An empty coloured strip at the top of the screen conveys exactly nothing, and for
    // a screen reader it also «announces» emptiness.
    //
    // ⚠ `container.textContent` is NOT suitable here: `MantineProvider` inserts
    // into the same subtree a `<style>` with theme variables, so the container text
    // is never empty. We check for the presence of the strip node itself.
    expect(screen.queryByTestId('empty')).toBeNull();
    expect(screen.queryByRole('status')).toBeNull();
    expect(container.querySelectorAll('[data-tone]')).toHaveLength(0);
  });

  /*
   * ⚠ The next two tests are a PAIR, and neither is proof alone.
   * The «no body» assertion would turn green from the strip merely disappearing
   * (lesson #384: «the attribute is absent» reads as «the attribute is correct»). So
   * alongside stands the mirror assertion «with text the body IS there» — together they
   * distinguish «did not draw an empty one» from «did not draw anything».
   */
  it('є лише заголовок — смуга Є (це дані), але порожнього ТІЛА немає', () => {
    render(mount(<Banner tone="info" title="Read-only period" testId="b" />));

    const banner = screen.getByTestId('b');

    expect(banner.textContent).toBe('Read-only period');
    expect(banner.querySelectorAll('[id$="-body"]')).toHaveLength(0);
  });

  it('дзеркало: щойно текст є — тіло з’являється', () => {
    render(mount(<Banner tone="info" title="Read-only period" text="Ends on 30 Sep." testId="b" />));

    const banner = screen.getByTestId('b');

    expect(banner.querySelectorAll('[id$="-body"]')).toHaveLength(1);
    expect(banner.textContent).toContain('Ends on 30 Sep.');
  });
});

describe('Banner — дії та закривання', () => {
  it('дії стають кнопками і викликають свій обробник', async () => {
    const user = userEvent.setup();
    const onClick = vi.fn();

    render(
      mount(
        <Banner
          tone="success"
          title="Job restarted"
          actions={[{ label: 'Follow in My tasks', onClick }]}
          testId="b"
        />,
      ),
    );

    await user.click(screen.getByRole('button', { name: 'Follow in My tasks' }));

    expect(onClick).toHaveBeenCalledTimes(1);
  });

  it('кнопка закривання має ІМ’Я, а не лише значок', async () => {
    const user = userEvent.setup();
    const onDismiss = vi.fn();

    render(
      mount(<Banner tone="info" text="Filter applied." dismiss={{ label: 'Dismiss', onDismiss }} testId="b" />),
    );

    // ⛔ Exactly `getByRole(..., {name})`: a button without an accessible name
    // is found, but is announced as «button» — and the only way to remove the
    // strip becomes invisible to someone who cannot see the icon.
    await user.click(screen.getByRole('button', { name: 'Dismiss' }));

    expect(onDismiss).toHaveBeenCalledTimes(1);
  });

  it('без `dismiss` кнопки закривання немає взагалі', () => {
    render(mount(<Banner tone="info" text="Filter applied." testId="b" />));

    expect(screen.queryAllByRole('button')).toHaveLength(0);
  });
});
