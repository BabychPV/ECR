import { Suspense, type JSX, type ReactNode } from 'react';
import { Center, Code, Skeleton, Stack, Text, Title, VisuallyHidden } from '@mantine/core';
import { EcrApiError, isTransportErrorCode } from '@/api/client';
import { ErrorAlert } from './ErrorAlert';
import { logSuppressedDetail, problemText } from './problemText';
import { t } from '@/shared/i18n';
import { InlineNotLoaded, lazyPart } from './lazyPart';
import { useShownSince } from './failedRead';
import { NotReadAgain } from './NotReadAgain';

/**
 * ⛔ Correlation copying lives BEHIND `import()` (budget `D-132`).
 *
 * The state boundary sits on EVERY page, and `CopyButton` is used nowhere else in
 * the app. Statically it added +0.4 KB gzip to all 24
 * routes (measured: `TemplateVersionPage` 250.4 → 250.8), although it is needed
 * only where the request failed AND the caller passed the button label.
 */
const CorrelationCopy = lazyPart(() => import('./CorrelationCopy'), InlineNotLoaded);

/** Skeleton shape: what exactly is about to appear. */
type SkeletonShape = 'table' | 'form' | 'none';

interface AsyncBoundaryProps<T> {
  /** Whether loading is in progress. */
  readonly isPending: boolean;

  /** Request error; `null` - the request succeeded. */
  readonly error: unknown;

  /** Data; `undefined` until loaded. */
  readonly data: T | undefined;

  /*
   * ⚠ All optional props explicitly accept `undefined`. Under
   * `exactOptionalPropertyTypes` «field absent» and «field present but `undefined`»
   * are different types, and at a component boundary this distinction gives nothing: a call
   * like `emptyHint={x === null ? undefined : t('…')}` is natural and readable,
   * and forbidding it would force splitting the call in two.
   */

  /** Whether to consider the existing data empty. */
  readonly isEmpty?: ((data: T) => boolean) | undefined;

  /** Empty state heading: WHAT exactly is empty. */
  readonly emptyTitle?: string | undefined;

  /** Explanation: WHY it is empty and what to do about it. */
  readonly emptyHint?: string | undefined;

  /** Empty state heading level (default 4); see `EmptyState`. */
  readonly emptyHeadingOrder?: EmptyHeadingOrder | undefined;

  /** Empty state action; hidden when the permission is missing. */
  readonly emptyAction?: ReactNode | undefined;

  /** Skeleton shape instead of a spinner. */
  readonly skeleton?: SkeletonShape | undefined;

  /** Retry the request. */
  readonly onRetry?: (() => void) | undefined;

  /** Content of the «data» state. */
  readonly children: (data: T) => ReactNode;
}

/**
 * Five view states in one place (`FR-14.21`, `D-130`, PR nav-arch №6/8,
 * directive section B3).
 *
 * ⛔ There used to be FOUR states (`loading`/`empty`/`error`/data); this card adds the
 * FIFTH - `no-permission` - recognising `403` among errors SEPARATELY from
 * the rest (`ForbiddenState` below), not as one more case of `ErrorAlert`.
 * `partial` (directive, B3, fifth state) adds NO code of its own here: pages
 * with several independent requests (`HealthPage`, `MyGroupsPage`,
 * `SecurityPage`) already mount one `<AsyncBoundary>` PER REQUEST - each
 * independently shows its own state (one section loads while the neighbour already
 * shows data or an error), and this needs no second mechanism: `partial` is
 * a property of the COMPOSITION of several boundaries, not a new field of one boundary.
 *
 * ⛔ And most importantly - **empty, error and no-permission never
 * look the same** (`FR-14.22`, extended by the directive to the third state).
 * This requirement has a price, and the price has already been paid: `A7-04` - the health dashboard read
 * `entries` instead of `checks`, `Object.entries(undefined ?? {})` did not throw, and
 * **an empty dashboard looked the same as a healthy system**. The defect lived
 * until the whole system was run.
 *
 * ⚠ The wrapper is needed precisely because the rule is easy to violate unintentionally:
 * `data?.items ?? []` in fifteen areas is fifteen places where a
 * failed request turns into «no data».
 *
 * ⚠ Skeleton instead of a spinner where the layout is known (`FR-14.25`): it removes
 * layout jump and shows what exactly is about to appear.
 *
 * ⚠ The error state is drawn by `<ErrorAlert>` - the same one as in forms. A separate
 * presentation here would mean that on one screen the error code is shown and on
 * another it is not.
 *
 * ⚠ The `no-permission` state does NOT show a «retry» button: the permission will not appear
 * from repeating the same user's request, and a button that changes nothing is
 * the same dead-end screen that the directive (`FR-14.24`)
 * forbids from the other side. The text and error code stay (directive B3:
 * «a clear message, where to turn to») - the heading and permission code are taken
 * from the same catalog that already carries the route denial (`err.ECR-AUTH-0403`,
 * `AccessDeniedPage.tsx`, `Q-279`), and the error code and correlation - from the
 * server response (the same `ErrorAlert` support pattern).
 */
export function AsyncBoundary<T>({
  isPending,
  error,
  data,
  isEmpty,
  emptyTitle,
  emptyHint,
  emptyHeadingOrder,
  emptyAction,
  skeleton = 'none',
  onRetry,
  children,
}: AsyncBoundaryProps<T>): JSX.Element {
  // ✎ F322: a new reading that failed for a passing reason (5xx, no connection) takes nothing away: the former answer stays, together with
  // what was typed into it, and the notice above says since when it is. With no former answer, or a refusal, everything is as before.
  const readAt = useShownSince(error);
  const since = data === undefined ? null : readAt;

  // ⛔ The order of checks matters. The error comes FIRST: a failed request also
  // leaves `data` empty, and checking emptiness earlier would show «no data»
  // where the server actually refused.
  if (error !== null && error !== undefined && since === null) {
    // ⛔ `403` is a SEPARATE state (directive B3: `no-permission`), checked
    // FIRST among errors: without this branching a permission denial would fall
    // into the general `ErrorAlert` - the same text and «retry» button as
    // for a network failure or 500, although a repeated request changes nothing.
    if (error instanceof EcrApiError && error.problem.status === 403) {
      return <ForbiddenState error={error} />;
    }

    return <ErrorState error={error} onRetry={onRetry} />;
  }

  if (isPending) {
    return <LoadingState shape={skeleton} />;
  }

  if (data === undefined) {
    // Neither error nor data: the request has not been made yet (e.g. no project selected).
    return <EmptyState title={emptyTitle} hint={emptyHint} action={emptyAction} headingOrder={emptyHeadingOrder} />;
  }

  // ⛔ One shape with and without the notice: otherwise its coming and going would mount the content anew.
  return (
    <>
      {since !== null && <NotReadAgain error={error} since={since} onRetry={onRetry} />}
      {isEmpty?.(data) === true ? (
        <EmptyState title={emptyTitle} hint={emptyHint} action={emptyAction} headingOrder={emptyHeadingOrder} />
      ) : (
        children(data)
      )}
    </>
  );
}

/**
 * Error state (directive №15, §2, Layer 2) - **a wrapper around `ErrorAlert`,
 * not its second edition**.
 *
 * ⛔ Nothing here draws the server text, the code or the correlation: all of it is
 * drawn by the same `ErrorAlert` as in forms. A second display of the error code
 * next to the first is exactly the divergence that the wrapper
 * once gave up its own variant to eliminate (comment in `ErrorAlert.tsx`).
 *
 * ⚠ Exactly ONE thing is added: a «copy correlation» button. The directive requires
 * «code + correlation id with Copy»; `ErrorAlert` SHOWS both, but does not let
 * you copy them - for support the identifier is still retyped by eye from the screen.
 *
 * ⛔ The button appears together with `copyLabel` - and this is not a «flag in reverse».
 * There is no string for this label in the catalog (`09-seed.sql`); a button without a name
 * fails `button-name` in the `a11y` gate, and `t()` on a non-existent key would show
 * the screen reader `⟦…⟧`. So the label can only come from the caller - and until it
 * gives one, nothing is drawn (`D15-06`). Therefore an `<AsyncBoundary>` that has no
 * label renders exactly the same as before this change.
 */
export function ErrorState({
  error,
  onRetry,
  copyLabel,
}: {
  readonly error: unknown;
  readonly onRetry?: (() => void) | undefined;

  /** Copy button label; without it there is no button. */
  readonly copyLabel?: string | undefined;
}): JSX.Element | null {
  if (error === null || error === undefined) return null;

  // ⚠ Correlation exists only for a failure parsed by the client. A network failure did not
  // reach the server - there is nothing to copy there, and an empty «copy» button
  // would promise support an identifier that does not exist.
  const correlationId = error instanceof EcrApiError ? error.problem.correlationId : '';

  if (copyLabel === undefined || correlationId === '') {
    return <ErrorAlert error={error} onRetry={onRetry} />;
  }

  return (
    <Stack gap="xs">
      <ErrorAlert error={error} onRetry={onRetry} />

      {/* ⚠ `fallback={null}` is safe: the error text, code and correlation were already
          drawn by `ErrorAlert` above - while the chunk is loading, exactly the
          BUTTON is missing, not the details one takes to support. */}
      <Suspense fallback={null}>
        <CorrelationCopy value={correlationId} label={copyLabel} />
      </Suspense>
    </Stack>
  );
}

/**
 * Empty state: explains and offers an action (`FR-14.23`).
 *
 * ⚠ Not «No data», but «there are no documents in this project yet» plus a button,
 * if the permission exists. An empty screen without explanation looks like a malfunction - and
 * half of the support requests are exactly about this.
 *
 * ⚠ Exported (directive №15, §2, Layer 2): a screen that ITSELF knows that
 * the filter found nothing has no request for this - so `AsyncBoundary`
 * does not suit it, and a third empty state (`L10`: «no permission» ≠ «empty»
 * ≠ «filter found nothing») drawn anew would be a fourth presentation
 * of the same thing.
 */
export type EmptyHeadingOrder = 2 | 3 | 4;

export function EmptyState({
  title,
  hint,
  action,
  headingOrder = 4,
}: {
  readonly title?: string | undefined;
  readonly hint?: string | undefined;
  readonly action?: ReactNode;
  /**
   * Heading level. Default 4 (screens where the empty state sits in a nested section). A page with `h1` and an empty state without
   * intermediate sections passes 2 - otherwise `h1` -> `h4` gives axe `heading-order`; the look is the same (`size="h4"`).
   */
  readonly headingOrder?: EmptyHeadingOrder | undefined;
}): JSX.Element {
  return (
    <Center py="xl">
      <Stack gap="xs" align="center" maw={420}>
        <Title order={headingOrder} {...(headingOrder === 4 ? {} : { size: 'h4' })}>
          {title ?? t('state.emptyTitle')}
        </Title>

        {hint !== undefined && (
          <Text size="sm" c="dimmed" ta="center">
            {hint}
          </Text>
        )}

        {action}
      </Stack>
    </Center>
  );
}

/**
 * The «no permission» state at RESOURCE level (directive B3, `no-permission`) -
 * distinct from the ROUTE guard (`AccessDeniedPage.tsx`, `Q-279`): there it is about
 * the whole page (navigation before render), here - about ONE request
 * inside a page to which the rest of the permissions otherwise apply (for example,
 * `MyGroupsPage`: viewing other people's groups under `Security.ManageUsers`, when
 * the own page is available to everyone).
 *
 * ⚠ The layout is the same as in `EmptyState` (`Center`/`Stack`/`Title
 * order={4}`), DELIBERATELY not `<Alert>` (`ErrorAlert`): empty and no-permission are
 * both «nothing shown», and the identical layout here is a deliberate signal
 * of KINSHIP, not a copy mistake. They are distinguished by: (a) `role="alert"` and
 * the error CODE with correlation (`EmptyState` has none - there is nothing
 * to show support), (b) the heading and text - from the server/catalog
 * of the DENIAL, not «it is empty here». This state differs from `ErrorAlert` by
 * the absence of the colored `Alert` frame and the «retry» button - both are
 * deliberately absent (component comment above).
 *
 * ⚠ The name is `ForbiddenState` (directive №15, §2, Layer 2), it was
 * `NoPermissionState`. A rename, not a second component alongside: two names
 * for one state is exactly the way a second presentation of
 * permission denial gets introduced into the app.
 */
export function ForbiddenState({ error }: { readonly error: EcrApiError }): JSX.Element {
  // ⚠ `problem.title` is always a string (required `EcrProblem` field), but when
  // the server answered WITHOUT a structured body (proxy, gateway - `problemOf()`,
  // `client.ts`), the client substitutes literally `HTTP 403` - this string is not
  // a «clear message» (directive B3), so here (and only here)
  // it is replaced with the catalog one, the same text the route guard already shows
  // (`err.ECR-AUTH-0403`, `AccessDeniedPage.tsx`, `Q-279`). `error.message`
  // (`EcrApiError`: `detail ?? title`); in the fallback case it likewise carries nothing
  // beyond the heading - showing «HTTP 403» a SECOND time on the line below makes no
  // sense, so there is simply no explanation here (like `ErrorAlert`, where `hint`
  // is optional).
  // ✎ `R-19`: a heading without a body now arrives as a key (`err.http.forbidden`),
  // not `HTTP 403`, so the «no body» marker is the code composed by the transport.
  const isRawFallback = isTransportErrorCode(error.problem.errorCode);
  const shown = problemText(error);

  // ⚠ `shown.title`, not `error.problem.title`: the heading may arrive
  // as a KEY (`401` without a body, see `problemText`), and here it must already be
  // text - as in `ErrorAlert`.
  const title = isRawFallback ? t('err.ECR-AUTH-0403') : shown.title;

  logSuppressedDetail(shown);

  return (
    <Center py="xl">
      <Stack gap="xs" align="center" maw={420} role="alert">
        <Title order={4}>{title}</Title>

        {/*
          ✎ 2026-09-20. There used to be `error.message` here - i.e. `detail ?? title`
          without language parsing. Now the detail is taken by the same helper as
          in `ErrorAlert`/`showApiError`: only text localized by the
          server (a `messageKey` exists) is shown, the raw one goes to diagnostics.

          ⚠ Two conditions, not one: `isRawFallback` removes DUPLICATION of the heading
          («HTTP 403» twice), and `detail !== null` - a foreign language. These are different
          reasons to stay silent, and merging them into one would mean that the disappearance of the line
          no longer explains anything.
        */}
        {!isRawFallback && shown.detail !== null && (
          <Text size="sm" c="dimmed" ta="center">
            {shown.detail}
          </Text>
        )}

        {/* ⚠ The code and correlation are the same «where to turn to» as in `ErrorAlert`
            (directive B3): support finds this very request in the server
            log by correlation, even when the cause is a missing permission, not a failure. */}
        <Text size="xs">
          <Code>{error.problem.errorCode}</Code> <Code>{error.problem.correlationId}</Code>
        </Text>
      </Stack>
    </Center>
  );
}

/**
 * Loading state: a skeleton where the layout is known (`FR-14.25`).
 *
 * ⚠ The spinner stays for actions of UNKNOWN duration. A table skeleton shows that
 * a table is about to appear, and does not let the layout jump under the cursor.
 */
function LoadingState({ shape }: { shape: SkeletonShape }): JSX.Element {
  if (shape === 'none') {
    return (
      <Center py="xl" role="status" aria-busy="true">
        <Text size="sm" c="dimmed">
          {t('common.loading')}
        </Text>
      </Center>
    );
  }

  const rows = shape === 'table' ? 8 : 4;

  return (
    <Stack gap="xs" role="status" aria-busy="true">
      {/*
       * ⚠ The skeleton by itself is NOT AUDIBLE to a screen reader: these are empty rectangles without
       * text. The hidden caption is the only thing that distinguishes «loading» from
       * «nothing here» for someone who cannot see the screen.
       */}
      <VisuallyHidden>{t('common.loading')}</VisuallyHidden>
      <Skeleton height={28} radius="sm" />
      {Array.from({ length: rows }, (_, index) => (
        <Skeleton key={index} height={shape === 'table' ? 24 : 36} radius="sm" />
      ))}
    </Stack>
  );
}
