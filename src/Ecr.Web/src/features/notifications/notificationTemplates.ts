import type { NotificationRule } from '@/features/notifications/api';

/** A rule-matrix event — exactly the server's list. */
type EventKind = NotificationRule['eventKind'];

/** An event whose text lives in the string catalogue and is edited by the administrator. */
export interface TemplatedEvent {
  readonly eventKind: EventKind;
  /** Key of the email subject in the catalogue. */
  readonly subjectKey: string;
  /** Key of the email body in the catalogue. */
  readonly bodyKey: string;
  /** Substitutions the server fills in the template of this event (ordered by ordinal). */
  readonly placeholders: readonly string[];
  /**
   * ✎ D-451: the email is addressed — the server computes recipients from access to the sheet (`SheetWorkflowNotifier`), and the channel
   * of the rule provides only the mail transport. `undefined` — channel recipients (roles, `D-263`).
   */
  readonly addressed?: 'sheetSubmitted' | 'sheetReturned' | 'sheetApproved' | 'ownerStandInChanged';
}

/**
 * Substitutions the server fills in period event templates (`PeriodStateJob.NotifyAsync`:
 * `{project}` — project code, `{period}` — period key and bounds). Any other would remain in the email
 * as curly braces.
 */
export const TemplatePlaceholders = ['period', 'project'] as const;

/**
 * ✎ D-451: substitutions of sheet emails (`SheetWorkflowNotifier.Args`): document, sheet, period, who, when (UTC),
 * link to the sheet for the period; "returned" — also the reason.
 */
const SheetPlaceholders = ['at', 'by', 'document', 'link', 'period', 'sheet'] as const;
const SheetReturnedPlaceholders = ['at', 'by', 'document', 'link', 'period', 'reason', 'sheet'] as const;

/** Substitutions of the letter to an owner about who works in their place (`OwnerStandInNotifier`). */
const OwnerStandInPlaceholders = [
  'action',
  'approval',
  'by',
  'documents',
  'firstDay',
  'lastDay',
  'project',
  'standIn',
] as const;

/**
 * Events with their own email template (`AN-9`, `PeriodStateJob.NotifyAsync`; ✎ D-451 — sheet emails,
 * `SheetWorkflowNotifier`).
 *
 * ⛔ The list is written out here, not assembled from the server's `eventKinds`: the remaining events (job failures, collection,
 * export, partitions) go through the failure DIGEST (`NotificationJob`), and they have no separate template with
 * placeholders. Showing an empty form for them would promise an edit that changes nothing.
 *
 * ⚠ The keys are the same literals the server passes (`PeriodStateJob.cs`). If the key changes there, this
 * list will show "the template is not in the catalogue", rather than silently editing a dead string.
 */
export const TemplatedEvents = [
  {
    eventKind: 'PeriodOpened',
    subjectKey: 'notifications.periodOpened.subject',
    bodyKey: 'notifications.periodOpened.body',
    placeholders: TemplatePlaceholders,
  },
  {
    eventKind: 'PeriodGraceStarted',
    subjectKey: 'notifications.periodGraceStarted.subject',
    bodyKey: 'notifications.periodGraceStarted.body',
    placeholders: TemplatePlaceholders,
  },
  // ✎ D-451: keys — the same literals as `SheetWorkflowNotifier` (SubmittedSubjectKey…).
  {
    eventKind: 'SheetSubmitted',
    subjectKey: 'notifications.sheetSubmitted.subject',
    bodyKey: 'notifications.sheetSubmitted.body',
    placeholders: SheetPlaceholders,
    addressed: 'sheetSubmitted',
  },
  {
    eventKind: 'SheetReturned',
    subjectKey: 'notifications.sheetReturned.subject',
    bodyKey: 'notifications.sheetReturned.body',
    placeholders: SheetReturnedPlaceholders,
    addressed: 'sheetReturned',
  },
  // ✎ b50: email to the supervisor after final approval (`SheetWorkflowNotifier.ApprovedSubjectKey`…).
  {
    eventKind: 'SheetApproved',
    subjectKey: 'notifications.sheetApproved.subject',
    bodyKey: 'notifications.sheetApproved.body',
    placeholders: SheetPlaceholders,
    addressed: 'sheetApproved',
  },
  {
    eventKind: 'OwnerStandInChanged',
    subjectKey: 'notifications.ownerStandInChanged.subject',
    bodyKey: 'notifications.ownerStandInChanged.body',
    placeholders: OwnerStandInPlaceholders,
    addressed: 'ownerStandInChanged',
  },
] as const satisfies readonly TemplatedEvent[];

/**
 * The set of placeholders of a text — without repeats, ordered.
 *
 * ⚠ Exactly the server's rule (`UiStringResolver.Placeholders`, pattern `\{(\w+)\}`, ordinal order):
 * otherwise the client would let through what the server rejects with `422`, or vice versa.
 *
 * ⛔ L9-31: `\w` in .NET is UNICODE (`[\p{L}\p{Mn}\p{Nd}\p{Pc}]`), in JS — only `[A-Za-z0-9_]`.
 * Until then the client did not consider `{період}` a placeholder (neither "unknown" nor a set mismatch), while the server
 * did — and answered `422`, or the email went out with curly braces. So the class is written out explicitly with
 * the `u` flag. Ordinal order is a comparison of UTF-16 code units, like `StringComparer.Ordinal`.
 */
export function placeholdersOf(text: string): string[] {
  const found = new Set<string>();

  for (const match of text.matchAll(/\{([\p{L}\p{Mn}\p{Nd}\p{Pc}]+)\}/gu)) {
    if (match[1] !== undefined) found.add(match[1]);
  }

  return [...found].sort((a, b) => (a < b ? -1 : a > b ? 1 : 0));
}

/** Why the template text cannot be saved; `null` — it can. */
export type TemplateProblem =
  | { readonly kind: 'empty' }
  | { readonly kind: 'unknownPlaceholder'; readonly names: string[] }
  | {
      readonly kind: 'placeholderMismatch';
      readonly expected: string[];
      readonly actual: string[];
    };

/**
 * Validation of one template field before saving.
 *
 * ⛔ The default language is the reference: it cannot be empty (an email without a subject), and
 * its placeholders must be among those the server fills in. A translation language may be
 * empty — that means "remove the translation", the email will go out in the default language; a non-empty one must carry
 * EXACTLY the reference set — the same rule the server answers `422 placeholderMismatch` with.
 *
 * @param value The entered text.
 * @param reference The text in the default language.
 * @param isDefault Whether the default language is being edited.
 * @param allowed The event's substitutions (✎ D-451: each event has its own set; by default — period events).
 */
export function templateProblem(
  value: string,
  reference: string,
  isDefault: boolean,
  allowed: readonly string[] = TemplatePlaceholders,
): TemplateProblem | null {
  if (value.trim().length === 0) return isDefault ? { kind: 'empty' } : null;

  const actual = placeholdersOf(value);
  const unknown = actual.filter((name) => !allowed.includes(name));
  if (unknown.length > 0) return { kind: 'unknownPlaceholder', names: unknown };

  if (!isDefault) {
    const expected = placeholdersOf(reference);
    if (expected.join(',') !== actual.join(',')) return { kind: 'placeholderMismatch', expected, actual };
  }

  return null;
}
