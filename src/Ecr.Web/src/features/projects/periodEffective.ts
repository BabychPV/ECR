/**
 * ✎ UAT 08.11 (e2): the EFFECTIVE month state on the client — the same one the server uses to decide on writes (F-08).
 *
 * ⛔ The Periods page showed "Open · closes today" for months locked back in March: the stored state
 * stayed `Open` until the state job ran, and the number of days to the past boundary was clamped to zero. The server now
 * catches the state up when a policy is saved, but between job runs (and on old data) the date decides: the lock boundary
 * has passed, and there is no reopening or it has passed too — the month is locked.
 */
export interface PeriodMoment {
  readonly state: string;
  /** Hard close (exclusive boundary). */
  readonly endsAt: string;
  readonly reopenedUntil?: string | null | undefined;
}

/** State for display: the stored one, or `Closed` if the lock boundary has already passed. */
export function effectivePeriodState(period: PeriodMoment, now: number): string {
  if (period.state !== 'Open' && period.state !== 'Grace') return period.state;

  const reopened = period.reopenedUntil ?? null;
  const lockAt = Date.parse(reopened ?? period.endsAt);

  return !Number.isNaN(lockAt) && lockAt <= now ? 'Closed' : period.state;
}

/**
 * The moment from which the month is locked (for "Locked since …"): the period's own lock boundary (`endsAt`).
 *
 * ✎ debt-1109 F13 (P3 B): the reopen deadline was used here (`reopenedUntil ?? endsAt`), and after an EARLY
 * closing of a reopening the year tile said "Locked since Nov 10" — the date the exception was closed, not the period's.
 * A reopening is a separate tile row ("reopened until …") while it is in effect.
 */
export function lockedSinceOf(period: PeriodMoment): string {
  return period.endsAt;
}
