import { readFileSync } from 'node:fs';
import path from 'node:path';
import { describe, it, expect } from 'vitest';
import { render, screen, waitFor } from '@testing-library/react';
import type { JSX } from 'react';
import { theme } from '../theme';
import { RouteHeadingClass } from '../routeHeading';
import { router } from '@/app/router';
import { routeMotionDurationMs, routeMotionEasing } from '@/app/motionTokens';
import { PageHeader } from '@/shared/ui/PageHeader';
import { RouteAnnouncer } from '@/shared/ui/RouteAnnouncer';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';

const cssWithComments = readFileSync(
  path.resolve(process.cwd(), 'src/shared/theme/motion.css'),
  'utf8',
);

// ⚠ Comments are stripped BEFORE the check. Without this, the ban on `outline:
// none` fired on its own comment, which explains that very ban —
// i.e. the test failed precisely because the rule is documented.
const css = cssWithComments.replace(/\/\*[\s\S]*?\*\//g, '');

const routeHeadingRule = new RegExp(
  `:root \\.${RouteHeadingClass}:focus,\\s*:root \\.${RouteHeadingClass}:focus-visible\\s*\\{\\s*outline:\\s*none;\\s*\\}`,
);

const routerSource = readFileSync(path.resolve(process.cwd(), 'src/app/router.tsx'), 'utf8');

/**
 * Motion is minimal and functional (`ФВ-14.27`, `ФВ-14.28`, `D-129`).
 *
 * ⛔ The operator changes route two hundred times a day. A 300 ms transition animation is
 * five minutes of waiting over a working week, and he spends those five minutes
 * watching the screen slide away.
 */
describe('Рух (ФВ-14.27, ФВ-14.28)', () => {
  it('ФВ-14.28: prefers-reduced-motion ВИМИКАЄ рух, а не послаблює', () => {
    const block = css.slice(css.indexOf('prefers-reduced-motion'));
    const body = block.slice(0, block.indexOf('\n}\n'));

    // ⛔ It specifically disables it. For some people motion on screen causes nausea; they
    // have already set this system preference, and interpreting it as "a bit less
    // animation" means ignoring it.
    expect(body).toContain('animation-duration: 0.01ms !important');
    expect(body).toContain('transition-duration: 0.01ms !important');
    expect(body).toContain('scroll-behavior: auto !important');

    // The rule applies to EVERYTHING, including pseudo-elements.
    expect(body).toContain('*::before');
    expect(body).toContain('*::after');
  });

  it('ФВ-14.27: у темі немає тривалості понад 150 мс', () => {
    const durations = JSON.stringify(theme).match(/"?duration"?:\s*(\d+)/g) ?? [];
    const values = durations.map((d) => Number(d.replace(/\D/g, '')));

    // ⛔ There are deliberately NO longer values in the theme, so that there are none in
    // the components either: a value that is absent from the source cannot be taken from there.
    for (const value of values) expect(value).toBeLessThanOrEqual(150);

    const other = theme.other as { motionFast: string; motionBase: string };
    expect(Number.parseInt(other.motionBase, 10)).toBeLessThanOrEqual(150);
    expect(Number.parseInt(other.motionFast, 10)).toBeLessThanOrEqual(150);
  });

  it(
    'перехід між маршрутами — токенізований фейд ≤150мс, не «переходів немає» ' +
      '(ФВ-14.27 переглянуто директивою навігаційної архітектури, PR nav-arch #7)',
    () => {
      // ⚠ This entry PREVIOUSLY forbade the transition animation altogether ("there are no
      // transitions between pages in any state"). The navigation architecture
      // directive (`ECR_navigation_architecture_prompt_v2.md`, section
      // B6/D) explicitly requires an animated transition between routes — an explicit,
      // newer decision of the person who commissioned this very directive,
      // REVISES this restriction of ФВ-14.27 rather than violating it: the transition
      // was added within the SAME budget (≤150ms) that ФВ-14.27 set
      // for any other motion in the application (`Modal`/`Drawer`/`Tooltip`
      // below) — the operator still does not wait longer than the threshold that ФВ-14.27
      // named acceptable.
      //
      // The mechanism still lives OUTSIDE the route tree (`AppLayout.tsx`,
      // `motionTokens.ts`, `routeTransition.css`, `PR nav-arch #7`), not in
      // `router.tsx` — this half of the check remains in force unchanged.
      expect(routerSource).not.toContain('Transition');
      expect(routerSource).not.toContain('motion');
      expect(routerSource).not.toContain('animate');
      expect(router.routes.length).toBeGreaterThan(0);

      // ⛔ `motionTokens.ts` does NOT declare its own number — it is still read
      // from `theme.other.motionBase`/`motionEasing` (the single source). The check
      // is not textual but behavioural: if the theme changes and `motionTokens.ts`
      // is forgotten (or conversely, it gets its own hardcode), the equality
      // below will catch it.
      const other = theme.other as { motionBase: string; motionEasing: string };
      expect(routeMotionDurationMs).toBe(Number.parseInt(other.motionBase, 10));
      expect(routeMotionDurationMs).toBeLessThanOrEqual(150);
      expect(routeMotionEasing).toBe(other.motionEasing);
    },
  );

  it('ФВ-14.19: кільце фокуса не ховається: outline: none без заміни немає', () => {
    // `ФВ-14.19`. A keyboard user without a ring does not know where they are.
    // ⚠ The only exception is the route heading (`tabIndex={-1}`, not a Tab stop),
    // which is checked separately below; outside it `outline: none` is forbidden.
    expect(css).toContain(':focus-visible');
    expect(css).toContain('outline: 2px solid');
    expect(css.replace(routeHeadingRule, '')).not.toMatch(/outline:\s*none/);
  });

  it('заголовок маршруту — без видимої рамки (вимога людини 06.10)', () => {
    /*
     * ✎ 2026-10-06: "the frame must be removed, the text in one line". The quiet 1px
     * `--ecr-faint` ring on centred refusal screens read as a rectangular
     * frame around the text. The heading is not interactive (`tabIndex={-1}`), so
     * WCAG 2.4.7 does not require a frame; focus on it remains (tests below).
     *
     * ⛔ Both `:focus` and `:focus-visible`: Chromium draws `:focus-visible` for
     * programmatic focus too (`X-37`). `:root` — weight over the dark scheme.
     */
    expect(css).toMatch(routeHeadingRule);
    // No other rule returns the ring to the heading (the former dark-scheme line).
    const otherRules = css.replace(routeHeadingRule, '');
    expect(otherRules).not.toContain(`.${RouteHeadingClass}`);
  });

  it('клас стоїть на заголовку, який фокусує застосунок — інакше правило нічого не фарбує', () => {
    /*
     * ⛔ This is the half that rots first: the rule in CSS stays, but the class from
     * the markup disappears during refactoring — and a check of the CSS text does NOT
     * see that. So the real `PageHeader` is rendered here.
     */
    render(
      <MantineProvider>
        <MemoryRouter>
          <PageHeader title="Проба" />
        </MemoryRouter>
      </MantineProvider>,
    );

    const heading = screen.getByRole('heading', { name: 'Проба' });

    expect(heading.classList.contains(RouteHeadingClass)).toBe(true);
    expect(heading.getAttribute('tabindex')).toBe('-1');
  });
});

/**
 * Navigating to a new route moves focus and is announced (`ФВ-14.19`).
 *
 * ⚠ Without this a keyboard user after navigation ends up "nowhere": focus
 * stays on the menu item of the previous screen, and `Tab` leads them through
 * the navigation again — i.e. every transition costs a dozen keypresses.
 */
function Screen({ title }: { title: string }): JSX.Element {
  return (
    <MantineProvider>
      <RouteAnnouncer />
      <PageHeader title={title} />
    </MantineProvider>
  );
}

describe('Фокус і оголошення на зміні маршруту (ФВ-14.19)', () => {
  it('заголовок сторінки отримує фокус при відкритті', () => {
    render(<Screen title="Документи" />);

    const heading = screen.getByRole('heading', { name: 'Документи' });

    expect(document.activeElement).toBe(heading);
  });

  it('заголовок приймає фокус програмно, але не стає зупинкою табу', () => {
    render(<Screen title="Документи" />);

    // ⚠ `tabIndex={-1}`: otherwise every screen would add an extra keypress on
    // the way to the first field.
    expect(screen.getByRole('heading', { name: 'Документи' }).getAttribute('tabindex')).toBe('-1');
  });

  it('назва екрана оголошується через aria-live', async () => {
    render(<Screen title="Реєстри" />);

    const live = screen.getByRole('status');

    expect(live.getAttribute('aria-live')).toBe('polite');

    // ⛔ The screen NAME is announced, not the path: a screen reader pronouncing
    // `/admin/template-versions/42` is worse than silence.
    //
    // ⚠ Specifically the announcement region is checked, not `findByText`: the name is also
    // in the heading, and a text search would find TWO matches and fail — on
    // correct code.
    await waitFor(() => {
      expect(live.textContent).toBe('Реєстри');
    });
  });
});
