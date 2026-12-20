import type { JSX } from 'react';
import { Box, Group, Text, UnstyledButton } from '@mantine/core';
import { formatNumber } from '@/shared/format';
import { Hint } from '@/shared/ui/Hint';
import { toneFills, type StatusTone } from '@/shared/ui/StatusBadge';

/**
 * `StatStrip` — ONE muted metrics strip above a list
 * (`KIT.md` §1.6 and §6 `E.StatStrip`, directive No. 15 §2 "Layer 3", rules `L3`
 * and `L4`).
 *
 * The mockup's verbatim requirement (`KIT.md:30`): "ONE strip, ≤ 4 metrics, a small
 * label + a monospaced number, **without tiles, borders and colored backgrounds**;
 * a metric is clickable and filters the list below it; color only on
 * a problem metric (e.g. "7 validation errors")".
 *
 * ⛔ What was NOT carried over from the mockup, and why:
 *
 *  1. **Strip borders** (`index.html:220-223`: `border-top`/`border-bottom` on
 *     `.statstrip`, `border-right` between metrics). `KIT.md` §1.6 in the same
 *     sentence requires "without tiles, **borders** and colored backgrounds" — that is, the
 *     prototype's CSS contradicts its own specification. The specification text was taken:
 *     dividers are that same "tile", only thinner, and they are what made the strip from B "Control Room"
 *     loud. Spacing of the scale separates them.
 *  2. **Underlining the active one in brand blue**
 *     (`.stat[aria-pressed="true"]{box-shadow:inset 0 -2px 0 var(--accent)}`).
 *     Activity is carried by `aria-pressed`, a bold label and underlining —
 *     three channels (`FV-14.18`), none of which is color. Adding color here too
 *     would introduce in the component a SECOND reason to color anything
 *     other than a problem — and the `L3` rule would no longer be checkable by a single
 *     condition.
 *  3. **`console.warn` about extra metrics** (`kit.js:311`) and silent
 *     dropping of the fifth. A console warning will not be seen by anyone — this is
 *     literally the same defect described by `L5` ("not `console.error`:
 *     `src/test/setup.ts` does not guard the console"). The limit is in the TYPE
 *     (`StatStripItems`), and at runtime overflow throws in development mode.
 *  4. **The prototype's `fmt.int`** — replaced by `formatNumber` from
 *     `shared/format`: a number in the UI is formatted with the PRODUCT locale
 *     (`D15-09`), not the kit's own formatter.
 */

/**
 * Tone of a PROBLEM metric.
 *
 * ⛔ A narrowed `StatusTone`, not its own string union. `L3` says "color is only
 * for a problem or an expected action", and the single source of status color in the
 * app is `StatusBadge` (directive No. 15 §2, layer 1: "there is no other way
 * to draw a status in the app"). A separate union would introduce a second
 * tone table that would silently diverge from the first — exactly what already happened
 * with the five `stateColor`s across pages.
 *
 * ⚠ `neutral`/`info`/`muted` are deliberately NOT included here: a metric with nothing
 * to complain about gets no tone at all — it is neutral by
 * default. A tone meaning "all is well" would be a way to bypass `L3`
 * via a prop.
 */
export type StatTone = Extract<StatusTone, 'warning' | 'danger'>;

/** One strip metric. */
export interface StatItem {
  /** Stable identifier — also the filter value. */
  readonly id: string;

  /**
   * Small label under/next to the number.
   *
   * ⛔ Comes as a PROP, not from the catalog by key (unlike
   * `StatusBadge`). The reason is the same as in `DetailDrawer.closeLabel` and
   * `PageHeader.back.label`: the kit does not know which exact string this
   * list needs ("running", "failed today", "validation errors"), and this PR
   * adds no new catalog keys — `09-seed.sql` belongs to neighboring work.
   * The page passes a ready `t('…')` here.
   */
  readonly label: string;

  /** The metric number. Zero is DATA, not emptiness (cf. `KeyValue`). */
  readonly value: number;

  /** Denominator: `48 / 60`. */
  readonly of?: number | undefined;

  /**
   * PROBLEM tone. Applies only for a non-zero value — see `problemTone`.
   */
  readonly tone?: StatTone | undefined;

  /**
   * Tooltip. Drawn by the shared `Hint` (`shared/ui/Hint.tsx`) — hover,
   * focus, `Escape`, `aria-describedby` — not by a bare `title` attribute.
   */
  readonly hint?: string | undefined;

  /** `false` — the metric does not filter (just a number). By default it filters. */
  readonly filter?: boolean | undefined;
}

/** Limit `L4`. One number for the component, the type and the runtime. */
export const StatStripMaxItems = 4;

/**
 * ⛔ `L4` in the TYPE: "`StatStripProps.items` — a tuple of length ≤ 4" (directive
 * No. 15 §0, row `L4`).
 *
 * ⚠ Specifically a union of tuples, not `readonly StatItem[]` with a runtime check.
 * An array of any length cannot be assigned to a union of tuples, and a tuple of
 * five elements fits none of the four variants — that is, a
 * fifth metric does not compile, and this is known BEFORE running. The runtime
 * check remains (`capItems`), but it guards only what came bypassing the
 * types: `as`, `JSON.parse`, server data.
 *
 * ⚠ There is no empty tuple in the union: a strip without a single number is not a strip.
 * A page that has nothing to show simply does not pass `stats` to `ListPage`
 * (`D15-06`).
 */
export type StatStripItems =
  | readonly [StatItem]
  | readonly [StatItem, StatItem]
  | readonly [StatItem, StatItem, StatItem]
  | readonly [StatItem, StatItem, StatItem, StatItem];

export interface StatStripProps {
  /**
   * Strip name for the screen reader (`role="group"`).
   *
   * ⛔ A required prop, not the `'Summary'` default from the prototype: a group without
   * a name is announced as nameless, and the screen reader does not say WHAT these four numbers
   * refer to. The string comes from the catalog on the page side (`t('…')`), see the metric's
   * `label`.
   */
  readonly label: string;

  readonly items: StatStripItems;

  /**
   * The selected metric — or `null`.
   *
   * ⛔ The component is CONTROLLED, unlike the prototype (`kit.js` keeps `active`
   * inside the node). The selected filter is view state, and in this
   * app it lives in the address (`FV-14.29`, `useUrlState`): a strip with its own
   * `useState` would show "running" highlighted after "Back", when the list
   * is already unfiltered, and vice versa — a link with `?stat=failed` would open a
   * filtered list with an unhighlighted number.
   */
  readonly active?: string | null | undefined;

  /**
   * Click on a metric. `null` — the metric is deselected (repeated click on the active one).
   *
   * ⚠ No handler — the strip stays plain numbers: buttons without an action are not
   * drawn here, because a button that does nothing is worse than text.
   */
  readonly onSelect?: ((id: string | null) => void) | undefined;
}

/**
 * The tone a metric actually gets.
 *
 * ⛔ `L3` verbatim: "color is only for a problem or an expected action; „all
 * is well“ is neutral". Zero problems is "all is well", so `tone: 'danger'`
 * at `value === 0` colors nothing. Otherwise a list without a single error
 * would glow with a red "0 validation errors" — and red would stop meaning anything
 * exactly where it is needed.
 *
 * ⚠ A negative value gets no tone either: there is no such thing as a "−3" problem, it is
 * corrupted data.
 */
export function problemTone(item: StatItem): StatTone | null {
  if (item.tone === undefined) return null;

  return item.value > 0 ? item.tone : null;
}

/**
 * Runtime check of the `L4` limit — for what came bypassing the types.
 *
 * ⛔ In development mode — an EXCEPTION, not the prototype's `console.warn`. The reason
 * is named in `L5` for `DataTable` and is the same here: no one guards a console
 * warning (`src/test/setup.ts` does not check the console), so the fifth
 * metric would reach the user, silently vanishing from the screen.
 *
 * ⚠ In the built app — truncation to four, not a screen crash.
 * The document list must not go dark just because the server returned a fifth
 * counter; the limit is still kept.
 */
export function capItems(items: readonly StatItem[]): readonly StatItem[] {
  if (items.length <= StatStripMaxItems) return items;

  if (import.meta.env.DEV) {
    throw new Error(
      `[StatStrip] L4: показників має бути ≤ ${StatStripMaxItems}, передано ${items.length} ` +
        `(${items.map((item) => item.id).join(', ')}). Смуга — не панель метрик: ` +
        'зайве число прибирає увагу від потрібного.',
    );
  }

  return items.slice(0, StatStripMaxItems);
}

/**
 * Metrics strip.
 *
 * ⛔ `D15-06`: an empty list (it can only come bypassing types) yields `null`, not
 * an empty group. An empty `role="group"` with a name is announced to the screen reader as
 * existing — a ghost that cannot be seen but can be heard.
 */
export function StatStrip({
  label,
  items,
  active = null,
  onSelect,
}: StatStripProps): JSX.Element | null {
  const shown = capItems(items);

  if (shown.length === 0) return null;

  return (
    /*
     * ⚠ `gap="lg"` and no border — that is what "muted" means (`KIT.md` §1.6).
     * Metrics are separated by distance, not by a line.
     */
    <Group role="group" aria-label={label} gap="lg" wrap="wrap" data-stat-strip="">
      {shown.map((item) => (
        <Stat key={item.id} item={item} active={active} onSelect={onSelect} />
      ))}
    </Group>
  );
}

interface StatProps {
  readonly item: StatItem;
  readonly active: string | null;
  readonly onSelect: ((id: string | null) => void) | undefined;
}

function Stat({ item, active, onSelect }: StatProps): JSX.Element {
  const isActive = active === item.id;
  const tone = problemTone(item);

  /*
   * ⛔ Color comes from `toneFills` — the same table with which
   * `StatusBadge` draws. There is deliberately no own literal (neither `#hex` nor `var(--…)`) here:
   * `FV-14.11` forbids a literal, and a second list of tokens would
   * diverge from the first. A neutral metric takes `toneFills.neutral` —
   * that is, "no tone" is also named through the same source, not by the absence of
   * a prop.
   */
  const fill = toneFills[tone ?? 'neutral'];

  const marks = {
    'data-stat': item.id,
    'data-stat-tone': tone ?? 'neutral',
    'data-stat-active': String(isActive),
  } as const;

  const hintLabel = item.hint !== undefined && item.hint !== '' ? item.hint : null;

  const content = (
    <Group gap="xs" align="baseline" wrap="nowrap">
      {/* The number is monospaced (`KIT.md` §1.6), so digits do not jump on update. */}
      <Text span ff="monospace" fw={500} c={fill.text} data-stat-value="">
        {formatNumber(item.value)}
        {item.of !== undefined && (
          <Text span ff="monospace" size="xs" c="dimmed" data-stat-of="">
            {` / ${formatNumber(item.of)}`}
          </Text>
        )}
      </Text>

      {/*
       * The label is small and muted. Activity is marked by bold and
       * underline: two NON-color channels on top of `aria-pressed`
       * (`FV-14.18`).
       */}
      <Text
        span
        size="xs"
        c="dimmed"
        data-stat-label=""
        {...(isActive ? ({ fw: 700, td: 'underline' } as const) : {})}
      >
        {item.label}
      </Text>
    </Group>
  );

  const select = item.filter === false ? undefined : onSelect;

  if (select === undefined) {
    const box = (
      <Box {...marks}>
        {content}
      </Box>
    );

    // `Box` is not in the tab order by itself: `Hint focusable` gives it
    // `tabIndex=0`, otherwise a metric tooltip without a handler could not be
    // opened from the keyboard at all (`SnapshotFormatBadge` — the same case).
    return hintLabel === null ? box : (
      <Hint label={hintLabel} focusable>
        {box}
      </Hint>
    );
  }

  const button = (
    <UnstyledButton
      type="button"
      aria-pressed={isActive}
      onClick={() => {
        // A repeated click on the active one CLEARS the filter — otherwise there would be
        // no way to clear it from the strip itself (`kit.js:318`).
        select(isActive ? null : item.id);
      }}
      {...marks}
    >
      {content}
    </UnstyledButton>
  );

  // The button is already in the tab order — `focusable` is not needed here, otherwise
  // Escape/focus would double the stop (see `HintProps.focusable`).
  return hintLabel === null ? button : <Hint label={hintLabel}>{button}</Hint>;
}
