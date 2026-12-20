import type { JSX } from 'react';

/**
 * Brand mark - an `E` monogram of three bars, i.e. report rows.
 * Human decision of 2026-09-17 (option «B»).
 *
 * ⛔ Proportions are chosen for the SMALLEST size, not the largest. In
 * the first sketch three bars at 16 px merged into three identical dashes and
 * the mark stopped reading as `E`. Fixed with three levers together:
 * the middle bar is noticeably shorter (55% vs 100%), the gap between bars
 * equals their thickness (not half), and the middle bar has its own
 * shade. Each lever alone is insufficient - at 16 px only
 * the combination works.
 *
 * ⚠ Colors are NOT literals: `currentColor` for the outer bars and
 * `--mantine-color-brand-4` for the middle one. So the mark itself becomes light in the
 * dark theme and dark in the light one, and a palette replacement will not affect it -
 * the same single-source requirement as for the rest of the theme (`FR-14.11`).
 *
 * ⚠ `aria-hidden`: next to it in the header is the text «ECR Web», so for
 * a screen reader the mark is decoration. A duplicated name would be read twice.
 */
export function BrandMark({ size = 22 }: { size?: number }): JSX.Element {
  return (
    <svg
      width={size}
      height={size}
      viewBox="0 0 24 24"
      fill="none"
      aria-hidden="true"
      focusable="false"
    >
      <rect x="3" y="4.5" width="18" height="4" rx="1.5" fill="currentColor" />
      <rect
        x="3"
        y="10"
        width="10"
        height="4"
        rx="1.5"
        fill="var(--mantine-color-brand-4)"
      />
      <rect x="3" y="15.5" width="18" height="4" rx="1.5" fill="currentColor" />
    </svg>
  );
}
