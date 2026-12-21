import type { ReactNode } from 'react';
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest';
import { cleanup, render } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { loadCatalog, resetMissingReports, t } from '@/shared/i18n';
import { theme } from '@/shared/theme/theme';
import { readSeedSql } from '@/test/seedSql';
import {
  StatusBadge,
  badgeLook,
  statusIconName,
  isKnownStatus,
  statusKey,
  statusTable,
  statusTone,
  type StatusKind,
  type StatusTone,
} from '@/shared/ui/StatusBadge';

/**
 * `UI-04`: the status badge.
 *
 * ⛔ The expectations below are written out VERBATIM, not taken from the component's `statusTable`.
 * A test that iterates the same table it checks stays green after
 * any change to it — it proves only that the table equals itself.
 *
 * ⛔ The source of the expectations is the SERVER CODE, not `KIT.md`: the mockup names states
 * that do not exist in the domain (`sheet/Returned`, `job/Done`, `version/Archived`,
 * `severity/Critical`, the whole `user`). Each row below is accompanied by
 * the enumeration it was taken from.
 */

/**
 * The catalog of interface strings is `09-seed.sql`, the SINGLE source of captions.
 *
 * ⛔ Comment lines are discarded BEFORE parsing, and this is not tidiness. The first
 * revision of this file read raw text — and the mutation probe «comment out
 * the `status.period.Grace` row» passed GREEN: a disabled catalog row
 * looked to the test exactly like a working one. So the check «every pair has a
 * row» checked nothing that can be disabled in the most natural way.
 *
 * ⚠ Specifically a LINE that STARTS with `--` is discarded, not any occurrence:
 * hyphens occur in catalog values (`ECR-AUTH-0401`), and cutting off
 * everything after the first `--` would eat them together with the row.
 */
const seed = readSeedSql()
  .split('\n')
  .filter((line) => !/^\s*--/.test(line))
  .join('\n');

/** A catalog row: `(N'key', N'en', N'text', scope)`. */
const SeedRowRegex = /\(N'([^']+)',\s*N'([a-z]{2})',\s*N'((?:[^']|'')*)',\s*(\d)\)/g;

/** All English catalog rows, key → text. */
function seededStrings(): Map<string, { text: string; scope: string }> {
  const rows = new Map<string, { text: string; scope: string }>();

  for (const match of seed.matchAll(SeedRowRegex)) {
    if (match[2] !== 'en') continue;

    rows.set(match[1] ?? '', { text: (match[3] ?? '').replace(/''/g, "'"), scope: match[4] ?? '' });
  }

  return rows;
}

const catalog = seededStrings();

/**
 * ⚠ The content is mounted into its own probe node: `MantineProvider` puts next to it
 * a `<style>` with the whole theme, and `container.textContent` then contains
 * twenty kilobytes of CSS, not the component's text.
 */
function show(node: ReactNode): HTMLElement {
  const { container } = render(
    <MantineProvider theme={theme}>
      <div data-probe="">{node}</div>
    </MantineProvider>,
  );

  const probe = container.querySelector<HTMLElement>('[data-probe]');
  if (probe === null) throw new Error('пробний вузол не змонтувався');

  return probe;
}

/**
 * The badge's root markup.
 *
 * ⛔ Not `getByText`: Mantine draws the label in a NESTED `<span class="label">`,
 * so the node found by text has neither `data-*` nor the tone style — and a test
 * reading attributes from it would always see `null` and could not tell
 * a broken tone from a correct one.
 */
function badge(probe: HTMLElement, state: string): HTMLElement {
  const root = probe.querySelector<HTMLElement>(`[data-status-state="${state}"]`);
  if (root === null) throw new Error(`бейдж зі станом «${state}» не змонтувався`);

  return root;
}

/**
 * Loads into the app EXACTLY the rows that lie in `09-seed.sql`.
 *
 * ⛔ Not an invented dictionary. By substituting its own rows, the test would prove only that
 * the component can show what is passed to it — i.e. exactly what this step
 * gets rid of. Here the chain is checked whole: row in the seed → catalog →
 * `t(statusKey(...))` → text on screen.
 */
beforeAll(async () => {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = typeof input === 'string' ? input : input.toString();
      if (!url.includes('/ui-strings/')) throw new Error(`Тест не очікував запиту: ${url}`);

      const strings = Object.fromEntries([...catalog].map(([key, row]) => [key, row.text]));

      return new Response(JSON.stringify({ languageCode: 'en', revision: 1, strings }), {
        status: 200,
        headers: { 'Content-Type': 'application/json' },
      });
    }),
  );

  await loadCatalog('en', 'private');
});

afterEach(() => {
  cleanup();
  resetMissingReports();
});

/**
 * All `kind × state` pairs, written out by hand from the domain enumerations.
 *
 * Sources: `Ecr.Domain/Enums/Enums.cs` (`DocumentStatus`, `PeriodState`,
 * `TemplateVersionStatus`, `ProjectStatus`, `ValidationSeverity`),
 * `Ecr.Application/Integration/IntegrationHandlers.cs` (`KnownStates`),
 * `Ecr.Infrastructure/Jobs/QuartzJobScheduler.cs` (`Unknown`/`Unavailable`),
 * `Ecr.Api/Health/HealthReportDto.cs`, `Adapters.PiAf/CollectionRunner.cs`.
 */
const expected: readonly (readonly [StatusKind, string, StatusTone])[] = [
  ['sheet', 'Draft', 'neutral'],
  // ✎ UAT-recalc-ux: the document state «partially submitted» (`documentState`).
  ['sheet', 'PartlySubmitted', 'info'],
  ['sheet', 'Submitted', 'info'],
  ['sheet', 'Approved', 'neutral'],
  ['sheet', 'Rejected', 'danger'],

  ['period', 'Scheduled', 'muted'],
  ['period', 'Open', 'neutral'],
  ['period', 'Grace', 'warning'],
  ['period', 'Closed', 'neutral'],

  ['job', 'Queued', 'neutral'],
  ['job', 'Running', 'info'],
  ['job', 'Succeeded', 'neutral'],
  ['job', 'Failed', 'danger'],
  ['job', 'Cancelled', 'muted'],
  ['job', 'Unknown', 'warning'],
  ['job', 'Unavailable', 'warning'],
  ['job', 'FannedOut', 'info'],
  ['job', 'SucceededWithErrors', 'warning'],
  ['job', 'SucceededWithIssues', 'warning'],

  ['version', 'Draft', 'neutral'],
  ['version', 'Published', 'neutral'],
  ['version', 'Deprecated', 'muted'],

  ['project', 'Draft', 'neutral'],
  ['project', 'Active', 'neutral'],
  ['project', 'Archived', 'muted'],

  ['health', 'Healthy', 'neutral'],
  ['health', 'Degraded', 'warning'],
  ['health', 'Unhealthy', 'danger'],

  ['severity', 'Info', 'neutral'],
  ['severity', 'Warning', 'warning'],
  ['severity', 'Error', 'danger'],

  ['collectionRun', 'Running', 'info'],
  ['collectionRun', 'Succeeded', 'neutral'],
  ['collectionRun', 'Degraded', 'warning'],
  ['collectionRun', 'Failed', 'danger'],

  // Coverage log events (`D-118`): ceiling of points — the value was not stored at all.
  ['coverage', 'SkippedPointCeiling', 'danger'],
  ['coverage', 'SkippedPeriodClosed', 'warning'],
  ['coverage', 'ConflictKeptManual', 'info'],
  // Not written and not a human edit: a write conflict (retry on the next
  // run) and a required confirmation — both `warning`, not `info`.
  ['coverage', 'SkippedWriteConflict', 'warning'],
  ['coverage', 'SkippedNeedsConfirmation', 'warning'],
  // Reference sync (S5): value rejection — `danger`; mismatch, vanished and
  // unbound item need a human decision — `warning`; a manual value
  // by the `D-118` rule and an update that the sync only reconciled — `info`.
  ['coverage', 'RegistryDiverged', 'warning'],
  ['coverage', 'RegistryConflictKeptManual', 'info'],
  ['coverage', 'RegistrySourceMissing', 'warning'],
  ['coverage', 'RegistryElementUnlinked', 'warning'],
  ['coverage', 'RegistryValueRejected', 'danger'],
  ['coverage', 'RegistryPendingUpdate', 'info'],
  // Collection: the source refused to give the interval's data — it will not pass by itself, `danger`.
  ['coverage', 'SourceDataRefused', 'danger'],
  // Sync under policy `D-212`: auto-creation — work by the `External` rule
  // (`info`); disabling, restoring, rule violation and rebinding —
  // the reference changed without a human, `warning` (as `NotificationJob.SeverityOf`).
  ['coverage', 'RegistryAutoCreated', 'info'],
  ['coverage', 'RegistryDeactivated', 'warning'],
  ['coverage', 'RegistryReactivated', 'warning'],
  ['coverage', 'RegistryRuleViolation', 'warning'],
  ['coverage', 'RegistryExternalKeyRelinked', 'warning'],
  // FR-13.15: skipping a scheduled collection by dependency — a delay by rule, `info`.
  ['coverage', 'SkippedDependency', 'info'],
  // D2-02 (AN-105): coverage of a finished period below the threshold / without usable points — `warning`.
  ['coverage', 'PartialCoverage', 'warning'],
  ['coverage', 'SkippedNoData', 'warning'],

  // `NotificationDeliveryStatus` (`BE-33`): `Suppressed` — deliberately not
  // sent (deduplication), i.e. normal operation, not a reason to investigate.
  ['notificationDelivery', 'Sent', 'neutral'],
  ['notificationDelivery', 'Failed', 'danger'],
  ['notificationDelivery', 'Suppressed', 'muted'],
];

describe('StatusBadge: стан → тон', () => {
  it.each(expected)('%s/%s — тон «%s»', (kind, state, tone) => {
    expect(statusTone(kind, state)).toBe(tone);
  });

  /*
   * ⛔ A check of the expectation set itself, in BOTH directions. Without it the mutation
   * «remove a row from the component's table» would go unnoticed exactly when
   * the row is forgotten here too: the two lists would diverge, and the test would stay
   * green on what is left of them.
   */
  it('перелік вичерпний: 58 пар, і таблиця компонента не має жодної зайвої', () => {
    // ✎ P-1124-3: −3 pairs of kind `snapshot` (the reporting snapshots were removed).
    expect(expected).toHaveLength(58);
    expect(expected.every(([kind, state]) => isKnownStatus(kind, state))).toBe(true);

    const inComponent = Object.entries(statusTable).flatMap(([kind, states]) =>
      Object.keys(states).map((state) => `${kind}/${state}`),
    );

    expect([...inComponent].sort()).toEqual(
      expected.map(([kind, state]) => `${kind}/${state}`).sort(),
    );
  });

  /*
   * ⛔ Mutation control inside the suite itself: if the tone stopped distinguishing
   * states (e.g. `statusTone` always returned one value), this line
   * would show that the suite catches it. It also prevents collapsing the table to a single
   * tone «to keep it simpler».
   */
  it('таблиця РОЗРІЗНЯЄ стани: чотири змістовні тони, не один', () => {
    const loud = expected.filter(([, , tone]) => tone !== 'neutral');

    expect(loud.length).toBeGreaterThanOrEqual(12);

    // info · warning · danger · muted.
    expect(new Set(loud.map(([, , tone]) => tone)).size).toBe(4);
  });
});

describe('кожна пара має рядок у каталозі (директива №15 §2)', () => {
  it.each(expected)('%s/%s — рядок `status.<kind>.<state>` у 09-seed.sql є', (kind, state) => {
    const key = statusKey(kind, state);
    const row = catalog.get(key);

    // ⛔ A named reason, not a silent `undefined`: «no row» must not
    // be read as «the row is correct».
    expect(row, `немає рядка ${key} у 09-seed.sql`).toBeDefined();
    expect(row?.text.trim().length ?? 0, `рядок ${key} порожній`).toBeGreaterThan(0);

    // The scope is private: statuses are visible only after login.
    expect(row?.scope, `рядок ${key} має бути приватним (1)`).toBe('1');
  });

  /*
   * ⛔ The reverse side: the catalog has no `status.*` rows for states that
   * the component does not know. Otherwise labels from the mockup would quietly slip in
   * (`status.sheet.Returned`, `status.user.Invited`) — dead rows that
   * nobody will ever show, and which would look like proof that the state is supported.
   */
  it('зайвих рядків `status.*` у каталозі немає', () => {
    const known = new Set(expected.map(([kind, state]) => statusKey(kind, state)));
    const orphans = [...catalog.keys()].filter((key) => key.startsWith('status.') && !known.has(key));

    expect(orphans).toEqual([]);
  });

  it('підпис на екрані — саме той рядок каталогу, а не код стану', () => {
    const probe = show(<StatusBadge kind="period" state="Scheduled" />);

    // `Not open yet` in the seed; the state code is `Scheduled`. If the component drew
    // the code, this line would fail.
    //
    // ✎ 2026-09-19: previously this said «as `DocumentsPage` does today» — the page
    // was moved to the suite, and the example is gone. The assertion has not
    // changed because of this: the difference between the server code and the catalog row remains
    // what this test guards.
    expect(badge(probe, 'Scheduled').textContent).toBe(catalog.get('status.period.Scheduled')?.text);
    expect(badge(probe, 'Scheduled').textContent).not.toBe('Scheduled');
  });

  it('каталог справді завантажено — інакше все вище перевіряло б ⟦ключі⟧', () => {
    expect(t('status.sheet.Draft')).toBe('Draft');
    expect(t('status.sheet.Draft')).not.toContain('⟦');
  });
});

describe('StatusBadge: невідомий стан', () => {
  /*
   * ⚠ This is not a hypothetical case: half of the dictionaries reach the client
   * untyped — `sheetStates` as `{ [key: string]: string }`,
   * `JobStatus.state` and `HealthReportDto.status` as `string`.
   */
  it('тон — ПОПЕРЕДЖЕННЯ, не нейтральний: тихий читався б як «усе гаразд»', () => {
    expect(statusTone('job', 'Superseded')).toBe('warning');
    expect(statusTone('sheet', 'Returned')).toBe('warning');

    // ⛔ And not a failure: an unknown state is not a problem of the document itself.
    expect(statusTone('job', 'Superseded')).not.toBe('danger');
  });

  it('помітність має три канали, і колір — лише один із них', () => {
    const root = badge(show(<StatusBadge kind="job" state="Superseded" />), 'Superseded');

    // 1. Tone.
    expect(root.getAttribute('data-status-tone')).toBe('warning');
    expect(root.getAttribute('style') ?? '').toContain('var(--ecr-warning)');

    // 2. Label: there is no row in the catalog, so `t()` returns the marked key
    //    (`D-138`) — the omission is visible at first glance, not only in DevTools.
    expect(root.textContent).toBe('⟦status.job.Superseded⟧');

    // 3. Markup — for tests and e2e runs.
    expect(root.getAttribute('data-status-known')).toBe('false');
  });

  it('відомий стан позначений як відомий — атрибут не константа', () => {
    const root = badge(show(<StatusBadge kind="job" state="Failed" />), 'Failed');

    expect(root.getAttribute('data-status-known')).toBe('true');
    expect(root.textContent).toBe('Failed');
  });

  it('невідомий стан НЕ ламає сторінку — бейдж малюється', () => {
    const probe = show(<StatusBadge kind="period" state="Frozen" />);

    expect(badge(probe, 'Frozen')).toBeDefined();
  });
});

describe('StatusBadge: тон доходить до розмітки', () => {
  it('відмова малюється токенами відмови — м\'яке тло й піктограма, а не нейтральна рамка', () => {
    const probe = show(<StatusBadge kind="sheet" state="Rejected" />);
    const style = badge(probe, 'Rejected').getAttribute('style') ?? '';

    // ⛔ Exactly the tokens, not «some colour»: the mutation «always neutral» would give
    // a transparent background with a `var(--ecr-border)` border here, and both rows below would fail.
    expect(style).toContain('var(--ecr-danger-soft)');
    expect(style).toContain('var(--ecr-danger)');
    expect(style).not.toContain('var(--ecr-border)');
  });

  it('нейтральний — без заливки, з тонкою рамкою і звичайним текстом (UI-27, макет `.badge`)', () => {
    const probe = show(<StatusBadge kind="sheet" state="Draft" />);
    const style = badge(probe, 'Draft').getAttribute('style') ?? '';

    expect(style).toContain('var(--ecr-text)');
    expect(style).toContain('var(--ecr-border)');
    expect(style).toContain('background: transparent');
    expect(style).not.toContain('-soft)');
  });

  it('«чекає дії» і «в роботі» — один тон info, з акцентними токенами', () => {
    const probe = show(
      <>
        <StatusBadge kind="sheet" state="Submitted" />
        <StatusBadge kind="job" state="Running" />
      </>,
    );

    for (const state of ['Submitted', 'Running']) {
      const style = badge(probe, state).getAttribute('style') ?? '';

      expect(style, state).toContain('var(--ecr-accent-text)');
      expect(style, state).toContain('var(--ecr-accent-soft)');
    }
  });

  it('бляклий відрізняється від нейтрального — інакше «архів» і «в роботі» однакові', () => {
    const probe = show(
      <>
        <StatusBadge kind="version" state="Deprecated" />
        <StatusBadge kind="version" state="Published" />
      </>,
    );

    expect(badge(probe, 'Deprecated').getAttribute('style') ?? '').toContain('var(--ecr-muted)');
    expect(badge(probe, 'Published').getAttribute('style') ?? '').toContain('var(--ecr-text)');
  });

  it('quiet знімає рамку й приглушує нейтральний підпис (щільні таблиці)', () => {
    const root = badge(show(<StatusBadge kind="sheet" state="Draft" quiet />), 'Draft');
    const style = root.getAttribute('style') ?? '';

    expect(root.getAttribute('data-status-quiet')).toBe('true');
    expect(style).toContain('var(--ecr-muted)');
    expect(style).not.toContain('var(--ecr-border)');
  });

  it('quiet НЕ знімає кольору з проблеми — колір лишається там, де щось не так (KIT §1.3)', () => {
    const root = badge(show(<StatusBadge kind="job" state="Failed" quiet />), 'Failed');
    const style = root.getAttribute('style') ?? '';

    expect(style).toContain('var(--ecr-danger-soft)');
    expect(style).toContain('var(--ecr-danger)');
    expect(style).not.toContain('var(--ecr-muted)');
  });

  it('за замовчуванням проблема — м\'яке тло без рамки', () => {
    const root = badge(show(<StatusBadge kind="job" state="Failed" />), 'Failed');
    const style = root.getAttribute('style') ?? '';

    expect(root.getAttribute('data-status-quiet')).toBeNull();
    expect(style).toContain('var(--ecr-danger-soft)');
    expect(style).toContain('1px solid transparent');
  });
});

/**
 * `UI-27`: the mockup look — normal case and a state icon.
 *
 * ⛔ Small caps («APPROVED») shouted even in the neutral state; the mockup writes
 * the state in normal case and puts the icon on the left (`kit.js` → `BADGES`).
 * jsdom does not apply Mantine CSS, so what is checked is the inline override of
 * `text-transform` that makes the label normal case.
 */
describe('StatusBadge: вигляд макета (UI-27)', () => {
  it('підпис — звичайним регістром, не капітеллю', () => {
    const root = badge(show(<StatusBadge kind="sheet" state="Approved" />), 'Approved');

    expect(root.getAttribute('style') ?? '').toContain('text-transform: none');
  });

  it.each(expected)('%s/%s — має піктограму', (kind, state) => {
    const root = badge(show(<StatusBadge kind={kind} state={state} />), state);
    const icon = root.querySelector('svg[data-status-icon]');

    expect(icon, `${kind}/${state}`).not.toBeNull();
    expect(icon?.getAttribute('aria-hidden')).toBe('true');
  });

  it('піктограма йде за станом, а не за тоном: Draft і Approved обидва нейтральні, але різні', () => {
    expect(statusIconName('sheet', 'Draft')).toBe('pencil');
    expect(statusIconName('sheet', 'Approved')).toBe('checkCircle');
    expect(statusIconName('sheet', 'Submitted')).toBe('send');
    expect(statusIconName('sheet', 'Rejected')).toBe('xCircle');
  });

  it('невідомий стан — піктограма «увага», навіть якщо слово відоме іншому різновиду', () => {
    // `Approved` exists in `sheet` but not in `job` — the icon must not say «ok».
    expect(statusIconName('job', 'Approved')).toBe('alert');
    expect(statusIconName('sheet', 'Returned')).toBe('alert');
  });

  it('колір піктограми — токен тону, переданий змінною', () => {
    const root = badge(show(<StatusBadge kind="sheet" state="Submitted" />), 'Submitted');

    expect(root.getAttribute('style') ?? '').toContain('--ecr-badge-icon: var(--ecr-accent-text)');
    expect(badgeLook('warning').bg).toBe('var(--ecr-warning-soft)');
  });
});

/**
 * The label is not truncated to the first letter (UI audit, lane 8).
 *
 * ⛔ The measurement is live, not a guess: `table-layout: auto` takes the column width from
 * what is RENDERED, and the own `overflow:hidden` in `.mantine-Badge-label` lets
 * the badge «fit» into any width instead of enabling
 * the table's horizontal scroll. At ~554px «Scheduled» became «S…»:
 * label `clientWidth` 9px versus `scrollWidth` 65px.
 *
 * ⚠ The proof is structural — jsdom does not compute layout at all
 * (`getBoundingClientRect` is always zeros), so any «measured» assertion
 * here would be fiction. EXACTLY the inline style that cures the defect is checked,
 * and exactly on the badge root.
 *
 * ⛔ It is checked on SEVERAL kinds and in BOTH fill variants. A test on
 * a single `period/Scheduled` would stay green even if the style were moved back
 * to the page — i.e. it would prove not a property of the suite but one call; and a test
 * only on `default` would miss `quiet`, where another branch composes the props.
 */
describe('StatusBadge: підпис не стискається нижче власного тексту', () => {
  it.each([
    ['period', 'Scheduled'],
    ['job', 'Unavailable'],
    ['health', 'Degraded'],
    ['collectionRun', 'Failed'],
  ] as const)('%s/%s — min-width: fit-content на корені бейджа', (kind, state) => {
    const root = badge(show(<StatusBadge kind={kind} state={state} />), state);

    expect(root.style.minWidth, `${kind}/${state}`).toBe('fit-content');
  });

  it('`quiet` не втрачає мінімальної ширини — саме щільні таблиці її й потребують', () => {
    const root = badge(show(<StatusBadge kind="period" state="Scheduled" quiet />), 'Scheduled');

    expect(root.getAttribute('data-variant')).toBe('transparent');
    expect(root.style.minWidth).toBe('fit-content');
  });

  /*
   * ⛔ **A two-word label, not a one-word one.** The test above would catch a regression on
   * `miw` and stay green even if the fix broke again on longer text
   * — `min-width: fit-content` for «Scheduled» (no space) is
   * always right, because for it `min-content == max-content` (see
   * the comment above `w="max-content"` in `StatusBadge.tsx`). The defect lived precisely on
   * TWO-WORD labels («Grace period», «Not open yet»), where `min-content`
   * (the longest word) is less than `max-content` (the whole text) — so the check
   * must take exactly such a string, otherwise it does not catch the same
   * defect that the live measurement found on `/admin/periods`.
   *
   * ⛔ jsdom does not compute layout (`scrollWidth`/`clientWidth` are always 0 there),
   * so a direct comparison of those numbers here would be a fictitious proof — the same
   * principle as in the neighbouring suite above. It is checked structurally: EXACTLY
   * the root's `width` equals `max-content` (and does not rest on `min-width: fit-content`
   * alone, which is not enough for two-word text —
   * see the comment above the fix).
   *
   * ⚠ Mutation proof (done manually, not kept in the test): remove
   * `w="max-content"` from `StatusBadge.tsx`, leaving only
   * `miw="fit-content"` — this test turns red (`root.style.width` is empty).
   * Restore the prop — the test is green again.
   */
  it.each(expected)(
    '%s/%s — width: max-content на корені бейджа',
    (kind, state) => {
      const root = badge(show(<StatusBadge kind={kind} state={state} />), state);

      expect(root.style.width, `${kind}/${state}`).toBe('max-content');
    },
  );

  /*
   * ⛔ A control that the list above really contains long, MULTI-WORD labels
   * — otherwise the parameterized test over all 36 pairs could pass green
   * by accident, without ever touching the very case that the defect
   * broke (`min-content < max-content` because of a space). The source is
   * `09-seed.sql` itself, not an invention here: all labels longer than one word
   * are present in the component's state catalog.
   */
  it('перелік вище справді ловить багатослівні підписи — не лише односкладові', () => {
    const multiWord = expected.filter(([kind, state]) => /\s/.test(t(statusKey(kind, state))));

    // «Grace period», «Not open yet», «Unknown job», «Scheduler unavailable»,
    // «Completed with warnings» — at least these five.
    expect(multiWord.length).toBeGreaterThanOrEqual(5);
  });
});

describe('StatusBadge: один словник на різновид', () => {
  /*
   * ⛔ The same word in different kinds is a DIFFERENT dictionary. `Degraded` in
   * `health` and in `collectionRun` coincides by chance, and `Succeeded` in
   * `collectionRun` has nothing in common with `health`. Merging them would mean
   * that changing one silently recolours the other.
   */
  it('«Degraded» відомий обом різновидам, але кожен має власний рядок', () => {
    expect(isKnownStatus('health', 'Degraded')).toBe(true);
    expect(isKnownStatus('collectionRun', 'Degraded')).toBe(true);

    expect(statusKey('health', 'Degraded')).toBe('status.health.Degraded');
    expect(statusKey('collectionRun', 'Degraded')).toBe('status.collectionRun.Degraded');
  });

  it('«Healthy» належить лише health, «Succeeded» — лише job і collectionRun', () => {
    expect(isKnownStatus('collectionRun', 'Healthy')).toBe(false);
    expect(isKnownStatus('health', 'Succeeded')).toBe(false);
    expect(isKnownStatus('job', 'Succeeded')).toBe(true);
  });
});
