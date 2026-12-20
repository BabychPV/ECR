import type { CSSProperties, JSX } from 'react';
import { Badge } from '@mantine/core';
import { t } from '@/shared/i18n';

/**
 * Status badge of the kit (`KIT.md` §6.7, step `UI-04` of directive No. 15).
 *
 * ⛔ **This is the only place where a state becomes visible.** Directive No. 15 §2
 * «Layer 1» states it directly: «the `kind × state → tone` table — one object,
 * a test iterates over all pairs and requires a `status.<kind>.<state>` row in the catalog.
 * **There is no other way left to draw a status in the application**». So
 * the label is taken from the catalog by key, not passed as a prop: a prop would let
 * every screen pass anything, and the component would be not a source but
 * a frame around someone else's text.
 *
 * ✎ 2026-09-19. The paragraph above ended with a list of five live ways that
 * had already diverged: `JobsPage.stateColor` and `PeriodsPage.stateColor` painted
 * an unknown state blue (and in `PeriodsPage` `Scheduled` landed there too);
 * `SourcesPage` painted `Failed` as `statusWarning`; `HealthPage` had its own
 * triple; `DocumentsPage` did not paint at all and printed the raw server code.
 * **All five are gone** — #399, #402 and this PR moved every screen
 * here, and the helpers themselves were deleted. The list remains as a record of WHY this
 * place is the only one, not as a description of the current state: the price of divergence was four different
 * answers to the same question «what does a state we do not know mean».
 *
 * ⛔ **States are taken from the SERVER CODE, not from `KIT.md`.** The mockup was written for
 * demo data and names things that do not exist in the domain: `sheet/Returned` (a return
 * writes `Draft` — `ApprovalState.Reopen()`), `period/Archived` and
 * `period/NotOpened` (`PeriodState` has `Scheduled`), `job/Done` (the server says
 * `Succeeded`), `version/Archived` (`TemplateVersionStatus.Deprecated`),
 * `severity/Critical` (`ValidationSeverity` = `Info|Warning|Error`) and the WHOLE
 * `user` kind (on the server these are four independent boolean fields of `UserView`, and
 * `Invited` corresponds to nothing). The list of discrepancies is in the PR report.
 */

/**
 * Kit tones.
 *
 * ⛔ There is NO «success» tone (green) here, and that is not an omission. `KIT.md` §1.3 and §1
 * «Tones» set the rule directly: «**Green is not used for „all is well“** —
 * only in the success `ResultBanner` right after an action». A normal state is
 * neutral; color marks only what is wrong or awaits action.
 *
 * ⛔ There is no `critical` tone either (solid red from `KIT.md` §6.7), for the same
 * reason: the only state that required it — `severity/Critical` — does not
 * exist on the server. A color that no state leads to is the same dead
 * branch as `Grace`/`Closed` in `ProjectStatus` (`D-123`): it would appear
 * in filters and yield not a single row.
 *
 * `info` is both «awaits action» (`Submitted`) and «in progress» (`Running`): per
 * `KIT.md` it is one tone, because both mean «the system or a person is busy with this
 * right now», and separating them by color would add a difference that the mockup does not
 * draw.
 */
export const statusTones = ['neutral', 'info', 'warning', 'danger', 'muted'] as const;

/** Status tone. */
export type StatusTone = (typeof statusTones)[number];

/** A pair of tokens «text on its own background». */
export interface ToneFill {
  readonly text: string;
  readonly bg: string;
}

/**
 * Tone → color tokens.
 *
 * ⛔ The pair is named EXPLICITLY, not handed to Mantine's variant resolver, and the reason
 * was measured: `variant="light" color="gray"` gives in the light theme `gray[6]`
 * (`#868e96`) on a 10 % fill of the same color — ≈2.9:1, i.e. an AA failure. This is
 * the same defect as `W4.2` (`red`/`orange`) and `Q-262` (`green`), just on
 * gray: Mantine's standard scales are tuned for the typical `primaryShade` (8), while
 * this theme sets `{ light: 6, dark: 5 }`. The `--ecr-*` tokens for this theme are already
 * measured (`cssVariables.ts`), so the tone takes them, not the scale.
 *
 * ⛔ Values are only `var(--ecr-*)` references. A color literal must not be here
 * (`FR-14.11`), and `shared/ui/**` is not an exception in the linter config —
 * the only exception is `shared/theme/**`.
 */
export const toneFills: Readonly<Record<StatusTone, ToneFill>> = {
  neutral: { text: 'var(--ecr-text)', bg: 'var(--ecr-sunken)' },
  info: { text: 'var(--ecr-accent-text)', bg: 'var(--ecr-accent-soft)' },
  warning: { text: 'var(--ecr-warning)', bg: 'var(--ecr-sunken)' },
  danger: { text: 'var(--ecr-danger)', bg: 'var(--ecr-sunken)' },
  muted: { text: 'var(--ecr-muted)', bg: 'var(--ecr-sunken)' },
};

/** Status kind — one dictionary unit of the server. */
export type StatusKind =
  | 'sheet'
  | 'period'
  | 'job'
  | 'version'
  | 'project'
  | 'health'
  | 'severity'
  | 'collectionRun'
  | 'coverage'
  | 'notificationDelivery';

/**
 * The `kind × state → tone` table — **one object** (directive No. 15 §2).
 *
 * ⚠ State keys are strings, not a literal union, on purpose: half of these
 * dictionaries reach the client UNTYPED. `sheetStates` is declared as
 * `{ [key: string]: string }` (`schema.d.ts:9133`), `JobStatus.state` and
 * `JobSummary.state` are just `string` (`:9452`, `:9476`), `HealthReportDto
 * .status` too (`:9401`). So an unknown state is not a hypothesis: it will arrive
 * with the very first extension of the server list, and the compiler will not say so.
 * Behavior on it is described in `UnknownStateTone` below.
 */
export const statusTable: Readonly<Record<StatusKind, Readonly<Record<string, StatusTone>>>> = {
  /**
   * `Ecr.Domain/Enums/Enums.cs` → `DocumentStatus`; dictionary values
   * `DocumentSummary.sheetStates` (`DocumentStore.StatesAsync`:
   * `s => s.Status.ToString()`). Mirror of transitions —
   * `features/workflow/transitions.ts`.
   *
   * ⚠ There is no scalar status of a DOCUMENT (`D-93`): the state lives on the
   * «sheet × period» pair, so the kind is called `sheet`, not `document`.
   */
  sheet: {
    Draft: 'neutral',
    // ✎ UAT-recalc-ux: the DOCUMENT state in the list (some sheets submitted) — `documentState`, not the server's sheet state.
    PartlySubmitted: 'info',
    Submitted: 'info',
    Approved: 'neutral',
    Rejected: 'danger',
  },

  /** `Ecr.Domain/Enums/Enums.cs` → `PeriodState` (`schema.d.ts:10280`). */
  period: {
    // Not yet open: faded — the state exists, but there is nothing to do in it.
    Scheduled: 'muted',
    Open: 'neutral',
    // Grace period: still possible, but not for long — precisely «attention» (`KIT.md` §1).
    Grace: 'warning',
    Closed: 'neutral',
  },

  /**
   * `Ecr.Application/Integration/IntegrationHandlers.cs` → `KnownStates`
   * (`["Queued","Running","Succeeded","Failed","Cancelled"]`) plus two that
   * only `GET /jobs/{jobId}` returns (`QuartzJobScheduler.cs:365`, `:369`).
   *
   * ⚠ `Unknown` and `Unavailable` are NOT a job error, but a refusal to answer about
   * it: the scheduler is off or the identifier is already gone. So `warning`
   * («look into it»), not `danger` («the job crashed») — otherwise the operator would look for
   * the cause of a failure where there was none.
   */
  job: {
    Queued: 'neutral',
    Running: 'info',
    Succeeded: 'neutral',
    Failed: 'danger',
    Cancelled: 'muted',
    Unknown: 'warning',
    Unavailable: 'warning',
    // ⛔ Derived schedule states (P4 FR-9.8, `JobStatus.effectiveState`): the parent is already
    // `Succeeded`, while documents are still being calculated / some failed — this is not «successful».
    FannedOut: 'info',
    SucceededWithErrors: 'warning',
    // ✎ AC-5: recalculation finished, but some rows were not calculated (`JobCompletionWarning.SucceededWithIssues`) —
    // the same meaning as the document mark «Calculated with issues».
    SucceededWithIssues: 'warning',
  },

  /**
   * `Ecr.Domain/Enums/Enums.cs` → `TemplateVersionStatus`
   * (`schema.d.ts:11849`). ⚠ The same list is also used by
   * `MethodologyVersion.Status` — one dictionary, not two.
   */
  version: {
    Draft: 'neutral',
    Published: 'neutral',
    Deprecated: 'muted',
  },

  /** `Ecr.Domain/Enums/Enums.cs` → `ProjectStatus` (`schema.d.ts:10349`). */
  project: {
    Draft: 'neutral',
    Active: 'neutral',
    Archived: 'muted',
  },

  /**
   * `Ecr.Api/Health/HealthReportDto.cs:19` — the stringified
   * platform `HealthStatus`.
   *
   * ⚠ `Degraded` is exactly `warning`, not `danger`: «the system works, but something in
   * it is missing». This is an already recorded decision (`HealthPage.badgeColor`), and
   * showing it in red would teach the operator not to look at
   * red.
   */
  health: {
    Healthy: 'neutral',
    Degraded: 'warning',
    Unhealthy: 'danger',
  },

  /**
   * `Ecr.Domain/Enums/Enums.cs` → `ValidationSeverity`
   * (`schema.d.ts:12200`). ⚠ `Critical` from `KIT.md` is not here — and it is not
   * on the server either.
   */
  severity: {
    Info: 'neutral',
    Warning: 'warning',
    Error: 'danger',
  },

  /**
   * Result of collecting from an external source (`Adapters.PiAf/CollectionRunner.cs`,
   * `schema.d.ts:8602`).
   *
   * ⛔ A separate kind, not `health`, although the words coincide: there `Healthy`,
   * here `Succeeded`, and the only thing the dictionaries share is `Degraded`. Merging them
   * into one would mean that a future change to one silently repaints the other.
   *
   * ⚠ Introduced because the current call is wrong: `SourcesPage.tsx:118`
   * draws `Failed` as `statusWarning` — i.e. a collection failure looks like
   * a warning.
   *
   * ⚠ `Running` is a legitimate state (`CollectionRun` is created with it,
   * `ListCollectionRunsHandler.KnownStates`): while collection is in progress, the last
   * run on `/admin/sources` is exactly that. Without a row here the badge drew
   * `⟦status.collectionRun.Running⟧` in yellow (Y4-03).
   */
  collectionRun: {
    Running: 'info',
    Succeeded: 'neutral',
    Degraded: 'warning',
    Failed: 'danger',
  },

  /**
   * Coverage log event (`CollectionCoverage.KnownStatuses`, `D-118`):
   * the interval was collected, but did not land in the cells.
   *
   * ⚠ `SkippedPointCeiling` — `danger`: the value did not land in the field at all, and
   * only a person can fix it. `SkippedPeriodClosed` — `warning`: the period
   * was closed deliberately, but late data still needs to be reconciled. `ConflictKeptManual`
   * — `info`: the manual value was kept by rule, this is not a failure.
   * `SkippedWriteConflict` — `warning`: the value was not written, although the next
   * run will try again. `SkippedNeedsConfirmation` — `warning`, not
   * `info`: the value was not written, and without a human action (confirmation) it will not
   * land; `info` here would mean «nothing needs doing», as with `ConflictKeptManual`.
   *
   * Registry sync events (`RegistrySyncJob`, FEATURE-REGISTRY-SYNC S5):
   * `RegistryValueRejected` — `danger` (the source value would never fit the field
   * without fixing the mapping or the source); `RegistryDiverged`, `RegistrySourceMissing`,
   * `RegistryElementUnlinked` — `warning` (registry and source have diverged, a
   * human decision is needed: reconcile, link); `RegistryConflictKeptManual` and
   * `RegistryPendingUpdate` — `info`: the first is the `D-118` rule, the second is only the
   * S5 reconciliation, sync does not write yet.
   *
   * `SourceDataRefused` (collection, `CollectionRunner`) — `danger`: the source responds,
   * but cannot provide the interval's data (e.g. an unreadable timestamp), and
   * catching up will not help without fixing the source or the query.
   *
   * Sync under policy `D-212`: `RegistryAutoCreated` — `info` (an `External` sync
   * did its job); `RegistryDeactivated`, `RegistryReactivated`,
   * `RegistryRuleViolation`, `RegistryExternalKeyRelinked` — `warning`: the registry
   * changed without a human or awaits their decision. The same weight as in
   * `NotificationJob.SeverityOf`.
   */
  coverage: {
    SkippedPointCeiling: 'danger',
    SkippedPeriodClosed: 'warning',
    SkippedWriteConflict: 'warning',
    SkippedNeedsConfirmation: 'warning',
    ConflictKeptManual: 'info',
    RegistryDiverged: 'warning',
    RegistryConflictKeptManual: 'info',
    RegistrySourceMissing: 'warning',
    RegistryElementUnlinked: 'warning',
    RegistryValueRejected: 'danger',
    RegistryPendingUpdate: 'info',
    SourceDataRefused: 'danger',
    RegistryAutoCreated: 'info',
    RegistryDeactivated: 'warning',
    RegistryReactivated: 'warning',
    RegistryRuleViolation: 'warning',
    RegistryExternalKeyRelinked: 'warning',
    // FR-13.15: scheduled collection skipped because the dependency schedule has not run yet. `info` (the same
    // tone and tokens as `ConflictKeptManual`): this is a delay by rule, not a failure.
    SkippedDependency: 'info',
    // D2-02: the value of a finished period was written, but coverage is below the threshold, or
    // there are no suitable points and the cell was not updated — `warning`: a person reconciles the source
    // (the same weight as in `NotificationJob.SeverityOf`).
    PartialCoverage: 'warning',
    SkippedNoData: 'warning',
  },

  /**
   * `Ecr.Domain/Enums/Enums.cs` → `NotificationDeliveryStatus` (`BE-33`,
   * `schema.d.ts`: `"Sent" | "Failed" | "Suppressed"`).
   *
   * ⛔ A separate kind, not `job`, although the word `Failed` coincides: there it is a
   * JOB failure, here an undelivered notification about it. Merging them would mean that a
   * change to one dictionary silently repaints the other.
   *
   * ⚠ `Suppressed` — `muted`, not `warning`: the event was deliberately not sent
   * (deduplication by `eventKey`), this is normal operation, not a reason
   * to investigate. Yellow here would teach people not to look at yellow.
   */
  notificationDelivery: {
    Sent: 'neutral',
    Failed: 'danger',
    Suppressed: 'muted',
  },
};

/**
 * Tone of an unknown state.
 *
 * ⛔ The decision is stated, not derived «however it turns out». Three were considered:
 *
 *   • **throw an exception** — the server extends lists, and half of them reach
 *     the client untyped (see the comment on `statusTable`); one new string would bring down
 *     the whole document list;
 *   • **neutral** — SILENT, and that is exactly why it was rejected. A neutral tone in this
 *     kit is not «no color» but the assertion «normal state» (`KIT.md`
 *     §1.3): a new `Corrupted` would wear it for years until someone accidentally
 *     opens DevTools;
 *   • **failure (`danger`)** — a lie in the other direction: an unknown state is not
 *     a problem with the DOCUMENT, and a red badge would send the user looking for
 *     a nonexistent error in the data.
 *
 * ⚠ `warning` is exactly the assertion that is true here: «attention, look into it»
 * (`KIT.md` §1, «Tones»). What needs looking into is not the document but the fact that the client
 * has fallen behind the server.
 *
 * ⚠ Visibility is carried not only by color, and that is deliberate — color is one of three
 * channels, not the only one (`FR-14.18`):
 *   1. the `warning` tone, which cannot be read as «all is well»;
 *   2. the label: there is no `status.<kind>.<state>` string in the catalog either, so `t()`
 *      returns the marked key `⟦status.job.Superseded⟧` — `D-138` introduced
 *      these brackets precisely so that the gap would be visible «at first glance and from
 *      any distance»;
 *   3. `console.error('No UI string: …')` in development mode — the same
 *      `t()` mechanism, with no code of its own here.
 * Plus `data-status-known="false"` in the markup — for tests and e2e runs.
 */
export const UnknownStateTone: StatusTone = 'warning';

/** Whether this `kind`/`state` pair is in the kit table. */
export function isKnownStatus(kind: StatusKind, state: string): boolean {
  return statusTable[kind][state] !== undefined;
}

/** Tone of the `kind`/`state` pair; an unknown state — `UnknownStateTone`. */
export function statusTone(kind: StatusKind, state: string): StatusTone {
  return statusTable[kind][state] ?? UnknownStateTone;
}

/**
 * Catalog key for the status label.
 *
 * ⚠ The state is put into the key EXACTLY AS THE SERVER NAMED IT (`Draft`, not
 * `draft`): this is the form already established in this catalog for keys derived from
 * a domain list — cf. `deny.OutsidePermitWindow`, `deny.ColumnReadOnly`
 * (`09-seed.sql`). Case conversion between the server value and the key would be
 * an extra transformation that nobody can verify, and the first source of
 * the `ReadOnlyColumn` versus `ColumnReadOnly` discrepancy (`A7-02`).
 */
export function statusKey(kind: StatusKind, state: string): string {
  return `status.${kind}.${state}`;
}

/**
 * Badge look by tone (`UI-27`, `KIT.md` §6.7, `index.html` `.badge*`).
 *
 * ⛔ Separate from `toneFills`, and this is not a duplicate. `toneFills` is the color of the state TEXT
 * outside the badge (stage counters, `DocumentListSummaryStrip`), while here it is the whole
 * pill: background, border, label and icon. The mockup separates them directly: in
 * the badge a neutral state has no fill, with a thin border, and a problem label is
 * in the normal text color on a soft background; color is carried by the background and the icon
 * (`.badge.bad{background:var(--danger-soft)} .badge.bad svg{color:var(--danger)}`).
 *
 * ⚠ There is one deviation from the mockup, and it favors contrast: in `quiet` the mockup
 * paints the label `--muted` for ANY tone, i.e. also over the soft background
 * of a problem. Here only neutral and faded are muted — a label on a
 * colored background stays in the primary text color.
 */
interface BadgeLook {
  readonly text: string;
  readonly bg: string;
  readonly border: string;
  readonly icon: string;
}

const badgeLooks: Readonly<Record<StatusTone, BadgeLook>> = {
  neutral: { text: 'var(--ecr-text)', bg: 'transparent', border: 'var(--ecr-border)', icon: 'var(--ecr-muted)' },
  muted: { text: 'var(--ecr-muted)', bg: 'transparent', border: 'var(--ecr-border)', icon: 'var(--ecr-muted)' },
  info: { text: 'var(--ecr-text)', bg: 'var(--ecr-accent-soft)', border: 'transparent', icon: 'var(--ecr-accent-text)' },
  warning: { text: 'var(--ecr-text)', bg: 'var(--ecr-warning-soft)', border: 'transparent', icon: 'var(--ecr-warning)' },
  danger: { text: 'var(--ecr-text)', bg: 'var(--ecr-danger-soft)', border: 'transparent', icon: 'var(--ecr-danger)' },
};

/** Badge look for a tone — for tests and for `SegmentBar`, which draws the same states. */
export function badgeLook(tone: StatusTone): BadgeLook {
  return badgeLooks[tone];
}

/**
 * State icons (`kit.js` → `BADGES`, the second element of each entry),
 * paths — from `kit.js` → `I` verbatim (viewBox 24, line).
 *
 * ⚠ The key is the state WORD, not the `kind/state` pair: the mockup gives the same word
 * the same icon in all kinds (`Draft` — a pencil in both `sheet` and
 * `version`). Words that are not here get the TONE's icon
 * (`toneIcons`), so a new server state does not remain without a second cue.
 */
const C9 = 'M12 21a9 9 0 1 0 0-18 9 9 0 0 0 0 18z';
const iconPaths = {
  pencil: 'M4 20l4-1L19 8l-3-3L5 16z',
  send: 'M21 3L10 14M21 3l-7 18-4-7-7-4z',
  checkCircle: C9 + 'M8 12.5l3 3 5-6',
  xCircle: C9 + 'M9 9l6 6M15 9l-6 6',
  alertCircle: C9 + 'M12 7.5v5.5M12 16v.5',
  alert: 'M12 4l9 16H3zM12 10v4M12 17v.5',
  clock: C9 + 'M12 7v5l3 2',
  lock: 'M6 11h12v9H6zM8.5 11V8a3.5 3.5 0 0 1 7 0v3',
  archive: 'M3 5h18v4H3zM5 9v10h14V9M10 13h4',
  minus: 'M5 12h14',
  circle: 'M12 19a7 7 0 1 0 0-14 7 7 0 0 0 0 14z',
  info: C9 + 'M12 11v6M12 7.5v.5',
  spin: 'M12 3a9 9 0 1 0 9 9',
} as const;

type IconName = keyof typeof iconPaths;

const stateIcons: Readonly<Record<string, IconName>> = {
  Draft: 'pencil',
  PartlySubmitted: 'send',
  Submitted: 'send',
  Approved: 'checkCircle',
  Rejected: 'xCircle',
  Scheduled: 'clock',
  Open: 'circle',
  Grace: 'clock',
  Closed: 'lock',
  Queued: 'clock',
  Running: 'spin',
  FannedOut: 'spin',
  Succeeded: 'checkCircle',
  SucceededWithErrors: 'alert',
  SucceededWithIssues: 'alert',
  Failed: 'xCircle',
  Cancelled: 'minus',
  Published: 'checkCircle',
  Deprecated: 'archive',
  Active: 'checkCircle',
  Archived: 'archive',
  Healthy: 'checkCircle',
  Degraded: 'alert',
  Unhealthy: 'xCircle',
  Info: 'info',
  Warning: 'alert',
  Error: 'alertCircle',
  Sent: 'checkCircle',
  Suppressed: 'minus',
};

const toneIcons: Readonly<Record<StatusTone, IconName>> = {
  neutral: 'circle',
  muted: 'minus',
  info: 'info',
  warning: 'alert',
  danger: 'xCircle',
};

/** State icon name: the word's own icon, otherwise the tone's icon. */
export function statusIconName(kind: StatusKind, state: string): IconName {
  // ⛔ An unknown state is always «attention», even if the word coincides with a known one
  // in another kind: the icon must not say more than the tone.
  if (!isKnownStatus(kind, state)) return toneIcons[UnknownStateTone];

  return stateIcons[state] ?? toneIcons[statusTone(kind, state)];
}

function StatusIcon({ name }: { readonly name: IconName }): JSX.Element {
  return (
    <svg
      width={12}
      height={12}
      viewBox="0 0 24 24"
      fill="none"
      stroke="var(--ecr-badge-icon)"
      strokeWidth={2}
      strokeLinecap="round"
      strokeLinejoin="round"
      aria-hidden="true"
      focusable="false"
      data-status-icon={name}
      style={{ flex: 'none', display: 'block' }}
    >
      <path d={iconPaths[name]} />
    </svg>
  );
}

export interface StatusBadgeProps {
  /** Status kind. */
  readonly kind: StatusKind;

  /** State code as the server named it. */
  readonly state: string;

  /** Without a border — for dense tables (`KIT.md` §6.7 `quiet`). */
  readonly quiet?: boolean | undefined;

  /** Hover hint. */
  readonly title?: string | undefined;
}

/**
 * Status as a badge.
 *
 * ⚠ The second carrier of meaning is the LABEL itself (`FR-14.18`): the state is named in words, not
 * by color alone, so a dichromat and monochrome print read it the same way.
 * The third is the state icon (`UI-27`): pencil, check mark, plane, cross.
 *
 * ✎ `UI-27` (2026-10-06): the look follows the mockup (`index.html` `.badge`): regular
 * case instead of bold small caps, weight 500, height 20, radius `--r1` (4),
 * a 12 px icon on the left. A neutral state has no fill, with a thin border;
 * «awaits action» and problems — a soft background without a border (`badgeLooks`). The state table
 * (`statusTable`) and tones are UNCHANGED.
 */
export function StatusBadge({ kind, state, quiet = false, title }: StatusBadgeProps): JSX.Element {
  const tone = statusTone(kind, state);
  const look = badgeLooks[tone];
  const plain = tone === 'neutral' || tone === 'muted';

  /*
   * ⚠ `quiet` (mockup `.badge.quiet`): no border and no left padding —
   * the badge becomes «icon + word» in a dense table. A neutral label is also
   * muted (weight 400, `--ecr-muted`); the problem background remains — color
   * in a table must be where something is wrong (`KIT.md` §1.3).
   */
  const text = quiet && plain ? 'var(--ecr-muted)' : look.text;
  const border = quiet ? 'transparent' : look.border;

  /*
   * ⛔ `miw="fit-content"` + `width: max-content` — the invariant «the label does not
   * shrink below its own text» (UI audit, lane 8, and 2026-09-25,
   * `period/Grace`): `table-layout: auto` otherwise clipped «Grace period» to
   * «Grace…». Measurement details are in this file's history (git log -L). Via
   * `style`, not `w=`, because `FR-14.30` forbids the `w` prop on `Badge`.
   *
   * ⚠ Mantine `Badge` remains the root (tests and pages look for
   * `.mantine-Badge-root`), but everything that makes it «small caps»
   * is overridden: `textTransform`, `fontWeight`, `letterSpacing`.
   */
  return (
    <Badge
      size="sm"
      variant="transparent"
      miw="fit-content"
      radius="xs"
      c={text}
      bg={look.bg}
      leftSection={<StatusIcon name={statusIconName(kind, state)} />}
      styles={{
        root: {
          height: 20,
          paddingInline: quiet ? '0 var(--mantine-spacing-xs)' : '4px var(--mantine-spacing-xs)',
          border: `1px solid ${border}`,
          textTransform: 'none',
          letterSpacing: 'normal',
          fontWeight: quiet && plain ? 400 : 500,
          fontSize: 'var(--mantine-font-size-xs)',
          gap: 4,
        },
        section: { marginInlineEnd: 0 },
      }}
      style={
        {
          width: 'max-content',
          '--ecr-badge-icon': look.icon,
        } as CSSProperties
      }
      title={title}
      data-status-kind={kind}
      data-status-state={state}
      data-status-tone={tone}
      data-status-known={String(isKnownStatus(kind, state))}
      data-status-quiet={quiet ? 'true' : undefined}
    >
      {t(statusKey(kind, state))}
    </Badge>
  );
}
