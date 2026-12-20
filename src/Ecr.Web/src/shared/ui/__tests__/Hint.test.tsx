import { readFileSync } from 'node:fs';
import path from 'node:path';
import type { JSX } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { Badge, Button, DEFAULT_THEME, MantineProvider, mergeMantineTheme } from '@mantine/core';
import { Hint } from '@/shared/ui/Hint';
import { surfaces, theme } from '@/shared/theme/theme';
import { AA, contrast } from '@/shared/theme/contrast';
import { testTheme } from '@/test/render';

/**
 * `Hint` - a hint instead of the `title` attribute.
 *
 * ⚠ The description is checked with the `description` filter in `getByRole` - it computes
 * accname via `dom-accessibility-api`, the same implementation that is behind
 * `toHaveAccessibleDescription` in `jest-dom` (the project does not include it, and
 * a direct dependency on `dom-accessibility-api` is not typed under
 * `moduleResolution: bundler`).
 *
 * ⛔ Focus is by TABBING (`user.tab()`), not `element.focus()`: scripted
 * focus works on an element without `tabIndex` too, i.e. it would prove the wrong thing.
 */

const Text = 'Numbers are rounded to 15 significant digits';

function show(ui: JSX.Element): void {
  render(<MantineProvider theme={testTheme}>{ui}</MantineProvider>);
}

function tooltip(): HTMLElement | null {
  return screen.queryByRole('tooltip');
}

/** Advances fake time inside `act`: `Transition` transitions run to completion. */
async function elapse(ms: number): Promise<void> {
  await act(async () => {
    await vi.advanceTimersByTimeAsync(ms);
  });
}

/**
 * Moves the mouse from `from` to `to` the way a browser does: `mouseout` on
 * the old element with `relatedTarget` = the new one, then `mouseover` on the new one.
 * React builds `onMouseLeave`/`onMouseEnter` from exactly this pair, so both
 * handlers fire in one event - as with real mouse movement.
 */
function moveMouse(from: Element | null, to: Element): void {
  if (from !== null) fireEvent.mouseOut(from, { relatedTarget: to });
  fireEvent.mouseOver(to, { relatedTarget: from });
}

afterEach(() => {
  vi.useRealTimers();
});

/** Elements of role `role` whose computed description is exactly `text`. */
function describedAs(role: string, text: string): HTMLElement[] {
  return screen.queryAllByRole(role, { description: text });
}

describe('Hint', () => {
  it('бейдж із focusable: табуляція доходить до нього, опис є без наведення, підказка видна на фокусі', async () => {
    const user = userEvent.setup();
    show(
      <Hint label={Text} focusable>
        <Badge data-testid="badge">legacy</Badge>
      </Hint>,
    );

    const badge = screen.getByTestId('badge');

    // The description is bound BEFORE any interaction - a reader will announce it on
    // focus, without waiting for the visible hint to open.
    expect(describedAs('generic', Text)).toContain(badge);
    expect(tooltip()).toBeNull();

    await user.tab();

    expect(document.activeElement).toBe(badge);
    expect((await screen.findByRole('tooltip')).textContent).toContain(Text);

    // ⛔ `title` did not remain: otherwise the browser would show a SECOND, native hint.
    expect(badge.hasAttribute('title')).toBe(false);
  });

  it('Escape закриває підказку, фокус лишається на тригері, опис — теж', async () => {
    const user = userEvent.setup();
    show(
      <Hint label={Text} focusable>
        <Badge data-testid="badge">legacy</Badge>
      </Hint>,
    );

    await user.tab();
    await screen.findByRole('tooltip');

    await user.keyboard('{Escape}');

    await waitFor(() => expect(tooltip()).toBeNull());
    expect(document.activeElement).toBe(screen.getByTestId('badge'));
    expect(describedAs('generic', Text)).toContain(screen.getByTestId('badge'));

    // The next focus opens it again: Escape closes this showing, not forever.
    await user.tab({ shift: true });
    await user.tab();
    expect((await screen.findByRole('tooltip')).textContent).toContain(Text);
  });

  it('Escape, коли підказку відкрила миша, а фокус деінде, — теж закриває', async () => {
    const user = userEvent.setup();
    show(
      <Hint label={Text} focusable>
        <Badge data-testid="badge">legacy</Badge>
      </Hint>,
    );

    await user.hover(screen.getByTestId('badge'));
    await screen.findByRole('tooltip');
    expect(document.activeElement).toBe(document.body);

    await user.keyboard('{Escape}');

    await waitFor(() => expect(tooltip()).toBeNull());
  });

  it('наведення відкриває, відведення закриває', async () => {
    const user = userEvent.setup();
    show(
      <Hint label={Text} focusable>
        <Badge data-testid="badge">legacy</Badge>
      </Hint>,
    );

    await user.hover(screen.getByTestId('badge'));
    expect((await screen.findByRole('tooltip')).textContent).toContain(Text);

    await user.unhover(screen.getByTestId('badge'));
    await waitFor(() => expect(tooltip()).toBeNull());

    // A normal close does not "dismiss" the hint: the next hover shows it again.
    await user.hover(screen.getByTestId('badge'));
    expect((await screen.findByRole('tooltip')).textContent).toContain(Text);
  });

  it('без focusable не додає зайвої зупинки табуляції фокусованому тригеру', () => {
    show(
      <Hint label={Text}>
        <Button data-testid="action">Export</Button>
      </Hint>,
    );

    const action = screen.getByTestId('action');

    expect(action.hasAttribute('tabindex')).toBe(false);
    expect(describedAs('button', Text)).toContain(action);
  });

  it('disabled: підказки й опису немає, а тригер — той самий вузол, коли disabled знімають', async () => {
    const view = render(
      <MantineProvider theme={testTheme}>
        <Hint label={Text} disabled>
          <Button data-testid="action">Export</Button>
        </Hint>
      </MantineProvider>,
    );

    const action = screen.getByTestId('action');
    action.focus();
    expect(tooltip()).toBeNull();
    expect(action.hasAttribute('aria-describedby')).toBe(false);

    view.rerender(
      <MantineProvider theme={testTheme}>
        <Hint label={Text}>
          <Button data-testid="action">Export</Button>
        </Hint>
      </MantineProvider>,
    );

    // ⛔ Not remounted: keyboard focus on the trigger survives the state change.
    expect(screen.getByTestId('action')).toBe(action);
    expect(document.activeElement).toBe(action);
    expect(describedAs('button', Text)).toContain(action);
  });

  it('текст, що дослівно повторює aria-label тригера, не стає ще й описом', async () => {
    show(
      <Hint label="Documents">
        <Button aria-label="Documents">D</Button>
      </Hint>,
    );

    const action = screen.getByRole('button', { name: 'Documents' });
    expect(action.hasAttribute('aria-describedby')).toBe(false);

    await userEvent.setup().hover(action);
    expect(await screen.findByRole('tooltip')).toBeTruthy();
  });

  it('власний aria-describedby і обробники тригера зберігаються', async () => {
    const user = userEvent.setup();
    let focused = 0;

    show(
      <>
        <span id="own">Own description</span>
        <Hint label={Text}>
          <Button data-testid="action" aria-describedby="own" onFocus={() => (focused += 1)}>
            Export
          </Button>
        </Hint>
      </>,
    );

    const action = screen.getByTestId('action');

    expect(describedAs('button', `Own description ${Text}`)).toContain(action);

    await user.tab();

    expect(focused).toBe(1);
    await screen.findByRole('tooltip');
  });

  /**
   * ⚠ Time is fake. Previously a real `setTimeout(300)` stood here, and during those
   * 300 ms the Mantine `Transition` (two `requestAnimationFrame`s and a `setTimeout` for
   * the transition duration) changed state OUTSIDE `act` - hence the warning
   * `An update to @mantine/core/Transition … not wrapped in act(...)`, and the
   * result depended on how much real time had managed to pass.
   * Now every time step is `advanceTimersByTimeAsync` inside `act`, and
   * "keeps it open" is checked at 1 s - comfortably longer than the closing
   * transition (150 ms + two frames), i.e. a close, had it started, would already
   * have finished.
   *
   * ⚠ The mouse is `moveMouse` (`fireEvent`), not `user-event`: every `user-event`
   * call is wrapped in Testing Library's `asyncWrapper`, which ends with
   * `setTimeout(0)` and advances time only for the fake timers of SOME `jest`;
   * it does not recognise vitest fake timers and waits forever (the test hung until the
   * 5 s timeout). For the same reason - no `findBy*`/`waitFor`.
   */
  it('наведення на саму підказку тримає її відкритою (WCAG 1.4.13)', async () => {
    vi.useFakeTimers();
    show(
      <Hint label={Text} focusable>
        <Badge data-testid="badge">legacy</Badge>
      </Hint>,
    );
    const badge = screen.getByTestId('badge');

    moveMouse(null, badge);
    await elapse(1_000);
    const tip = screen.getByRole('tooltip');

    // From the trigger to the hint itself: the trigger released the mouse.
    moveMouse(badge, tip);
    await elapse(1_000);
    expect(tooltip()?.textContent).toContain(Text);

    moveMouse(tip, document.body);
    await elapse(1_000);
    expect(tooltip()).toBeNull();
  });

  it('підказка — не діалог: немає aria-haspopup/aria-expanded, фокус лишається на тригері', async () => {
    const user = userEvent.setup();
    show(
      <Hint label={Text} focusable>
        <Badge data-testid="badge">legacy</Badge>
      </Hint>,
    );

    await user.tab();
    await screen.findByRole('tooltip');

    const badge = screen.getByTestId('badge');
    expect(badge.hasAttribute('aria-haspopup')).toBe(false);
    expect(badge.hasAttribute('aria-expanded')).toBe(false);
    expect(screen.queryByRole('dialog')).toBeNull();
    expect(document.activeElement).toBe(badge);
  });

  /**
   * ⛔ The hint contrast is on the MERGED app theme, not on the Mantine palette
   * directly: overriding `dark` or `white` in `theme.ts`, or the text in
   * `surfaces`, would change the hint colour, and the test must see that.
   *
   * ⚠ The background is from Mantine's own CSS (`Popover.css`), not from memory: a
   * Mantine update that changes the default will turn the first assertions red, instead of
   * the test quietly measuring a colour that is no longer on screen. The text is
   * `--mantine-color-text`, set by `cssVariables.ts` from `surfaces.*.text`.
   */
  it('текст підказки контрастний в обох темах (AA)', () => {
    const css = readFileSync(
      path.resolve(process.cwd(), 'node_modules/@mantine/core/styles/Popover.css'),
      'utf8',
    );

    expect(css).toMatch(/color-scheme='light'\]\) \.m_38a85659 \{[^}]*background-color: var\(--mantine-color-white\)/);
    expect(css).toMatch(/color-scheme='dark'\]\) \.m_38a85659 \{[^}]*background-color: var\(--mantine-color-dark-6\)/);

    const merged = mergeMantineTheme(DEFAULT_THEME, theme);

    expect(contrast(merged.white, surfaces.light.text)).toBeGreaterThanOrEqual(AA.text);
    expect(contrast(merged.colors.dark[6], surfaces.dark.text)).toBeGreaterThanOrEqual(AA.text);
  });
});
