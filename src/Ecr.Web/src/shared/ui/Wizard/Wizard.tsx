import { useCallback, useEffect, useId, useMemo, useRef, useState, type FocusEvent, type JSX, type ReactNode } from 'react';
import { Button, Group, Stack, Text } from '@mantine/core';
import { hasText, t } from '@/shared/i18n';
import { Banner } from '@/shared/ui/Banner';
import { DialogFooter, DisabledReason, FormModal } from '@/shared/ui/FormModal';
import { useRestoreFocus } from '@/shared/ui/useRestoreFocus';

/**
 * Multi-step wizard (`KIT.md` §6 `Wizard`, directive No. 15 §2, layer 3).
 *
 * `KIT.md:393` states when it is used at all: ">= 2 steps or there is something to
 * check before applying (create a document, publish a version,
 * import)". That is, it is not a "dialog with tabs" - it is an action whose cost is such that
 * a SUMMARY must be shown before applying.
 *
 * ⛔ The `Review` step is added BY ITSELF and is not described in `steps`. Otherwise it
 * would be forgotten: the summary before applying is the only thing for which the wizard
 * differs from a form, and it is also the first thing to drop out when each screen
 * writes the steps on its own. `KIT.md:375` states this verbatim: "the Review step
 * is added by itself".
 *
 * ⛔ Step state is LOCAL, not in the address (directive No. 15 §2, `Wizard` row:
 * "step state is local, NOT in URL (except `?dialog=`)"). This is a deliberate exception
 * to the cross-cutting rule `FV-14.29` ("user choice lives in the address"), and
 * the reason is that the address is sent to a colleague. A link to "step 3 with
 * half the data entered" will open an empty step 3 for the colleague - the data
 * stayed in that tab - and that is worse than no link: it
 * looks working. Only the DIALOG itself is addressed (`?dialog=`), and this is
 * handled by the page, not the wizard. Therefore this file imports neither
 * `useUrlState`, nor anything from `react-router`.
 *
 * ⚠ The step strip is NOT on Mantine `Stepper`, although the directive lists `Stepper`
 * among "Mantine directly" (§2, layer 2). The reason is technical and verified in
 * the source: `StepperStep` always renders `UnstyledButton`, i.e. a `<button>`,
 * even when `onStepClick` is not set. In the wizard, moving between steps must
 * go only through `validate` (otherwise `Next` validates, but a click on the strip
 * does not), so these buttons lead nowhere - and at the same time take `Tab`
 * before the step fields. Here the strip is a caption, not a control; the current
 * step is marked `aria-current="step"`.
 */

/** Step validation error: text plus where to put focus (`L9`). */
export interface WizardStepError {
  readonly message: string;

  /**
   * CSS selector of the FIRST invalid field - within the body of this step.
   *
   * ⚠ A selector, not a `ref`: a step draws an arbitrary node, and requiring it to
   * hold a reference to each field would mean that `L9` ("focus on the first
   * invalid field") is fulfilled only where it was not forgotten. The search goes INSIDE
   * the step body, not across the whole document: `#name` on the page under
   * the dialog is not the right field, and focus that went there is worse than none.
   */
  readonly focus?: string | undefined;
}

/**
 * What `validate` returns.
 *
 * ⚠ A string is shorthand for `{ message }` without focus: in a one-field step
 * naming a selector makes no sense, and forcing an object would mean that
 * validation would not be added at all.
 */
export type WizardStepValidation = string | WizardStepError | null | undefined;

export interface WizardStepRenderArgs<TData> {
  readonly data: TData;

  /** Partial update of wizard data; marks them as unsaved. */
  readonly update: (patch: Partial<TData>) => void;
}

export interface WizardStep<TData> {
  readonly id: string;
  readonly label: string;
  readonly hint?: string | undefined;
  readonly render: (args: WizardStepRenderArgs<TData>) => ReactNode;

  /**
   * Step validation on an attempt to go FORWARD (`L9`: "form errors - on an attempt
   * to save").
   *
   * ⛔ The text from here is shown as a banner IN THIS SAME step, not as a toast. A toast
   * lives outside the dialog, disappears in a few seconds and has no link to the field
   * to be fixed; moreover the screen reader announces it at a moment when
   * focus has already moved to the field. The banner stays on screen exactly where the
   * error is - until the step passes validation.
   */
  readonly validate?: ((data: TData) => WizardStepValidation) | undefined;

  /**
   * Whether moving forward is allowed (the `Next` button is disabled until it is).
   *
   * ⚠ Not a replacement for `validate`, but a complement: a disabled button does not explain the REASON,
   * so it marks only the obviously unfinished (nothing chosen), and everything
   * that needs an explanation stays with `validate`.
   */
  readonly canNext?: ((data: TData) => boolean) | undefined;

  /**
   * ✎ A-18 (tester 06.12): WHY `Next` is disabled - a hint on the disabled button. Without it - the generic "fill in
   * this step" (`wizard.nextBlocked`): a disabled button without explanation is worse than any explanation.
   */
  readonly nextBlockedReason?: ((data: TData) => string | null) | undefined;
}

/** What the wizard gives to the apply handler (`KIT.md:376`). */
export interface WizardApi {
  /** Close the wizard (apply succeeded). */
  readonly close: () => void;

  /** Show the failure as a banner on the `Review` step without closing the wizard. */
  readonly fail: (message: string) => void;
}

/** Wizard state at the moment of trying to leave with unsaved changes. */
export interface WizardExit<TData> {
  readonly stepId: string;
  readonly stepIndex: number;
  readonly data: TData;
}

/**
 * Labels of the wizard's own controls.
 *
 * ⛔ As PROPS, not catalog keys. In the catalog (`09-seed.sql`) the only one needed
 * is `common.cancel`; `common.back`/`common.next`/`common.review` are
 * not there, and they cannot be added from here - the seed is shared and in this subtask
 * unavailable (CLAUDE.md §2: shared resources are read-only in the parallel phase).
 * Inventing a key and calling `t('common.next')` would show
 * `⟦common.next⟧` on every button of every wizard - i.e. break exactly what
 * the key was meant to make right.
 *
 * ⚠ When the keys appear, the change will be in one place: defaults here, not
 * thirty `t()` calls across screens.
 */
export interface WizardLabels {
  readonly back: string;
  readonly next: string;

  /** Label of the `Review` step in the step strip and in the step heading. */
  readonly review: string;

  /** ⚠ Defaults to the existing catalog key `common.cancel`. */
  readonly cancel?: string | undefined;
}

export interface WizardProps<TData> {
  readonly opened: boolean;

  /** ⚠ With the name of the action's object: "Publish version 3", not "Wizard". */
  readonly title: string;

  readonly initialData: TData;
  readonly steps: readonly WizardStep<TData>[];

  /**
   * Summary for the `Review` step - what the person just entered, gathered together.
   *
   * ⚠ `D15-06`: an empty summary does NOT draw an empty frame. The `Review` step
   * stays (its meaning is a pause before the irreversible), but no space
   * is reserved for the summary.
   */
  readonly summary: (data: TData) => ReactNode;

  /** Sentence above the summary ("Check before publishing"). */
  readonly reviewText?: string | undefined;

  /** ⚠ A VERB on the apply button: "Publish version", not "OK". */
  readonly applyLabel: string;

  readonly danger?: boolean | undefined;
  readonly labels: WizardLabels;

  /** Wider dialog for steps with a table or editor. */
  readonly wide?: boolean | undefined;

  readonly isApplying?: boolean | undefined;
  readonly onApply: (data: TData, api: WizardApi) => void;
  readonly onClose: () => void;

  /**
   * Exit with UNSAVED changes (`KIT.md:33`: "exit with unsaved -
   * `UnsavedGuard`»).
   *
   * ⛔ The prop is REQUIRED, and this is the main decision of this interface. The wizard
   * exists for actions worth gathering over several steps; closing it with `Esc`
   * after three filled steps and silently losing the input is exactly the
   * behavior `D14-12` was written against. Making the prop optional
   * would mean most calls would not pass it (nothing to
   * fill in - nothing to think about), and silent loss would remain the
   * TYPICAL behavior.
   *
   * ⚠ Called ONLY when there is something to lose: until no `update` has happened,
   * `Esc` closes the wizard immediately. A question on an empty wizard is the same
   * habit of answering "yes" without reading that `UnsavedGuard.tsx` describes.
   *
   * Returns `true` - close now; `false` - the wizard stays
   * open, and the caller shows its own confirmation (and closes the wizard
   * itself by clearing `opened`).
   */
  readonly onExitUnsaved: (exit: WizardExit<TData>) => boolean;
}

/**
 * Identifier of the summary step.
 *
 * ⚠ Reserved: a step with such an `id` in `steps` is a developer error, and in
 * development mode the wizard fails on it (below). Silent renaming would give
 * two steps with the same `id` in the strip and unpredictable transitions.
 */
export const WizardReviewStepId = 'review';

/** Focus placement request; new object = new request (`L9`). */
interface FocusRequest {
  readonly selector: string;
}

export function Wizard<TData>({
  opened,
  title,
  initialData,
  steps,
  summary,
  reviewText,
  applyLabel,
  danger,
  labels,
  wide,
  isApplying,
  onApply,
  onClose,
  onExitUnsaved,
}: WizardProps<TData>): JSX.Element {
  /*
   * ⛔ The same as in `DataTable` on the eighth column (`L5`): in development mode
   * an EXCEPTION, not `console.error`. `src/test/setup.ts` does not guard the console,
   * so nobody would see the warning - neither in a test nor in the browser, where it
   * would be lost among other output.
   */
  if (import.meta.env.DEV) {
    if (steps.length === 0) {
      throw new Error(
        'Wizard без кроків — це ConfirmDialog: крок Review сам собою не є майстром (KIT.md:393).',
      );
    }

    if (steps.some((entry) => entry.id === WizardReviewStepId)) {
      throw new Error(
        `Ідентифікатор "${WizardReviewStepId}" зарезервовано за кроком підсумку, який Wizard додає сам (KIT.md:375).`,
      );
    }
  }

  useRestoreFocus(opened);
  const [index, setIndex] = useState(0);
  const [data, setData] = useState<TData>(initialData);
  const [dirty, setDirty] = useState(false);
  const [failure, setFailure] = useState<WizardStepError | null>(null);
  const [focusRequest, setFocusRequest] = useState<FocusRequest | null>(null);

  const bodyRef = useRef<HTMLDivElement>(null);
  const labelId = useId();

  /*
   * ⚠ `initialData` lives in a `ref`, not in the dependencies of the effect below. Callers
   * pass an object literal that is recreated on EVERY render of the
   * page, so a dependency would reset what was already entered - and precisely on those screens
   * where the page re-renders more often (request in flight, toast, ticking
   * timer).
   */
  const initialRef = useRef(initialData);
  initialRef.current = initialData;

  /*
   * ⚠ Reset on EVERY open, not on close - literally the same
   * argument as in `ReasonModal`/`ConfirmModal`: data of the previous wizard
   * left in the fields is the quietest way to publish a version with
   * entirely different parameters.
   */
  useEffect(() => {
    if (!opened) return;

    setIndex(0);
    setData(initialRef.current);
    setDirty(false);
    setFailure(null);
    setFocusRequest(null);
  }, [opened]);

  /*
   * ⛔ Focus is set in an EFFECT, not in the click handler. On a step the
   * wizard has just moved to (the check on `Apply` found an invalid step
   * behind), the needed field is not in the DOM yet - `querySelector` in the same tick
   * would find nothing, and `L9` would work only for the current step.
   * The effect runs after commit, i.e. when the fields are already drawn.
   */
  /*
   * ✎ A-18: a new step - focus into its body (and from there to the first field, `focusFirstField`), if it is not there: after
   * `Next`/`Enter` the previous step's field would vanish along with focus. Declared BEFORE the `focusRequest` effect: that one (`L9`,
   * first invalid field) runs later and wins.
   */
  useEffect(() => {
    const body = bodyRef.current;
    if (!opened || body === null || body.contains(document.activeElement)) return;
    body.focus();
  }, [index, opened]);

  useEffect(() => {
    if (focusRequest === null) return;

    bodyRef.current?.querySelector<HTMLElement>(focusRequest.selector)?.focus();
  }, [focusRequest]);

  const update = useCallback((patch: Partial<TData>) => {
    setData((current) => ({ ...current, ...patch }));
    setDirty(true);
    // ✎ fx-admin-polish-2 AC-1 (B-10): editing a field clears the stale step error banner ("Choose a published permit type").
    setFailure(null);
  }, []);

  const reviewIndex = steps.length;
  const onReview = index >= reviewIndex;
  const step = steps[Math.min(index, Math.max(reviewIndex - 1, 0))];

  /** Step strip: the described steps plus the added `Review`. */
  const stepLabels = useMemo(
    () => [...steps.map((entry) => entry.label), labels.review],
    [steps, labels.review],
  );

  /**
   * Validates a step; `null` - can proceed.
   *
   * ⚠ Normalizes both response forms (`'text'` and `{ message, focus }`) in
   * one place - otherwise each call would parse the type itself, and the string form
   * would sooner or later get lost somewhere.
   */
  const checkStep = useCallback(
    (entry: WizardStep<TData>, value: TData): WizardStepError | null => {
      const result = entry.validate?.(value);

      if (result === null || result === undefined) return null;
      if (typeof result === 'string') return result.length === 0 ? null : { message: result };

      return result.message.length === 0 ? null : result;
    },
    [],
  );

  /** Shows the step failure and orders focus on the first invalid field. */
  const reject = useCallback((problem: WizardStepError): void => {
    setFailure(problem);

    // ⚠ A new OBJECT every time: the same error on the same field twice
    // in a row must return focus there a second time, not silently do
    // nothing because of value equality.
    setFocusRequest(
      problem.focus === undefined || problem.focus.length === 0
        ? null
        : { selector: problem.focus },
    );
  }, []);

  const goNext = useCallback((): void => {
    if (step === undefined) return;

    const problem = checkStep(step, data);

    if (problem !== null) {
      reject(problem);

      return;
    }

    setFailure(null);
    setFocusRequest(null);
    setIndex((current) => Math.min(current + 1, reviewIndex));
  }, [checkStep, data, reject, reviewIndex, step]);

  const goBack = useCallback((): void => {
    /*
     * ⛔ Data is NOT reset: `data` lives in the wizard, not in the step, so
     * going back shows exactly what was entered. Only the banner is cleared -
     * it concerned the step we left.
     */
    setFailure(null);
    setFocusRequest(null);
    setIndex((current) => Math.max(current - 1, 0));
  }, []);

  const api = useMemo<WizardApi>(
    () => ({
      close: onClose,
      fail: (message: string) => {
        setFailure({ message });
      },
    }),
    [onClose],
  );

  const apply = useCallback((): void => {
    /*
     * ⛔ B145b: a closing wizard does not apply. `Modal` after `opened = false` stays in the DOM ~200 ms
     * (closing animation), and the second click of a double-click on `Apply` would call `onApply` again - for
     * a "create" wizard that is a second create request (the same class as B145 in `ConfirmModal`).
     */
    if (!opened) return;

    /*
     * ⛔ Before applying ALL steps are checked, not only the last
     * passed one. Data can change even after a step was passed
     * (went back, cleared a field, went forward through already checked steps),
     * and a wizard relying on "it passed once" would apply exactly
     * what `validate` protects against. The first one that fails becomes
     * the current one - along with the banner and focus (`L9`).
     */
    for (let position = 0; position < steps.length; position += 1) {
      const entry = steps[position];
      if (entry === undefined) continue;

      const problem = checkStep(entry, data);
      if (problem === null) continue;

      setIndex(position);
      reject(problem);

      return;
    }

    setFailure(null);
    setFocusRequest(null);
    onApply(data, api);
  }, [api, checkStep, data, onApply, opened, reject, steps]);

  const requestClose = useCallback((): void => {
    if (!dirty) {
      onClose();

      return;
    }

    const exit: WizardExit<TData> = {
      stepId: onReview ? WizardReviewStepId : (step?.id ?? WizardReviewStepId),
      stepIndex: index,
      data,
    };

    if (onExitUnsaved(exit)) onClose();
  }, [data, dirty, index, onClose, onExitUnsaved, onReview, step]);

  const summaryNode = onReview ? summary(data) : null;
  const hasSummary =
    summaryNode !== null && summaryNode !== undefined && summaryNode !== false && summaryNode !== '';

  const hasReviewText = reviewText !== undefined && reviewText.length > 0;
  const hint = onReview ? undefined : step?.hint;
  const hasHint = hint !== undefined && hint.length > 0;

  const nextBlocked = !onReview && step?.canNext !== undefined && !step.canNext(data);
  const fallbackReason = hasText('wizard.nextBlocked') ? t('wizard.nextBlocked') : 'Complete this step to continue.';
  const blockedReason = nextBlocked ? (step?.nextBlockedReason?.(data) ?? fallbackReason) : null;

  /*
   * ✎ A-18 (tester 06.12): "no initial focus". The focus trap still puts it on the NAMED step body
   * (`data-autofocus` below), and from there it immediately moves to the first available field of the step - the person types without
   * an extra `Tab`, while the screen reader, entering the group, still announces the step label. Only when focus came from outside the body
   * (opening, step change): a mouse click on an empty spot of the body does not move focus into the field.
   * ⚠ Not by `relatedTarget`: the Mantine trap sets initial focus TWICE (see `ResizableModal.tsx`), and the second time it
   * already comes from a field inside the body.
   */
  const clickedBody = useRef(false);
  const focusFirstField = (event: FocusEvent<HTMLDivElement>): void => {
    if (event.target !== event.currentTarget) return;
    if (clickedBody.current) {
      clickedBody.current = false;

      return;
    }

    const first = event.currentTarget.querySelector<HTMLElement>(
      'input:not([type="hidden"]):not([disabled]), textarea:not([disabled]), select:not([disabled])',
    );
    // ✎ fx-dialogs-lows (AC-3): focus in a search `Select` opens its dropdown - the wizard does not focus a list field
    // itself (focus stays on the step body, `Tab` leads to the field).
    if (first === null || first.getAttribute('role') === 'combobox' || first.hasAttribute('aria-haspopup')) return;
    first.focus();
  };

  return (
    // ✎ G1: the `FormModal` shell - `Enter` in a field = `Next`/`Apply`, sticky footer, fixed height; the question about
    // unsaved changes is asked by the wizard itself (`onExitUnsaved`), so the shell's own question is disabled.
    <FormModal opened={opened} onClose={requestClose} title={title} size={wide === true ? 'xl' : 'lg'} guard={false} resetKey={index}>
      <Stack gap="md">
        {/*
         * Step strip. Not a control (see the file header) - a caption.
         * `aria-current="step"` is the only thing the screen reader needs here.
         */}
        <Group gap="xs" data-testid="wizard-steps">
          {stepLabels.map((entry, position) => (
            <Text
              key={`${String(position)}:${entry}`}
              size="sm"
              data-step-label={entry}
              {...(position === index
                ? { fw: 600, 'aria-current': 'step' as const }
                : { c: 'dimmed' })}
            >
              {entry}
            </Text>
          ))}
        </Group>

        {/*
         * ⚠ `data-autofocus` on the step BODY, not on a button. The Mantine focus
         * trap without this attribute takes the first focusable node of the dialog -
         * the close cross in the header - and a person who opened the wizard to
         * fill something in starts at the "close" button. Focus on a specific
         * field cannot be set from here: the step draws the fields. So focus goes to the
         * NAMED step region: the screen reader announces the step label, and `Tab` leads
         * to the first field - exactly what the person expects.
         */}
        <div
          ref={bodyRef}
          data-autofocus
          tabIndex={-1}
          role="group"
          aria-labelledby={labelId}
          data-testid="wizard-step-body"
          onFocus={focusFirstField}
          onMouseDown={(event) => {
            clickedBody.current = event.target === event.currentTarget;
          }}
          data-step-id={onReview ? WizardReviewStepId : step?.id}
        >
          <Stack gap="xs">
            <Text id={labelId} fw={600}>
              {onReview ? labels.review : (step?.label ?? '')}
            </Text>

            {/* ⛔ `D15-06`: no hint - no row. */}
            {hasHint ? (
              <Text size="sm" c="dimmed">
                {hint}
              </Text>
            ) : null}

            {/*
             * ⛔ A banner, not a toast, and right HERE - inside the step, above its
             * fields. A `Banner` with `danger` tone carries `role="alert"`, so the
             * screen reader announces the text immediately, while focus already stands on the invalid
             * field.
             */}
            {failure !== null ? (
              <Banner tone="danger" text={failure.message} testId="wizard-step-error" />
            ) : null}

            {onReview ? (
              <>
                {hasReviewText ? <Text size="sm">{reviewText}</Text> : null}

                {/* ⛔ `D15-06`: an empty summary does not draw an empty frame. */}
                {hasSummary ? <div data-testid="wizard-summary">{summaryNode}</div> : null}
              </>
            ) : (
              step?.render({ data, update })
            )}
          </Stack>
        </div>

        <DialogFooter>
          {/*
           * ⛔ `D15-06`: on the first step there is NO "Back" button at all, not
           * a disabled one. A disabled button takes space and reads as "something
           * broke here", although there is simply nowhere to go back.
           */}
          {index > 0 ? (
            <Button variant="default" onClick={goBack} data-testid="wizard-back">
              {labels.back}
            </Button>
          ) : null}

          <Button variant="default" onClick={requestClose} data-testid="wizard-cancel">
            {labels.cancel ?? t('common.cancel')}
          </Button>

          {/*
           * ⛔ `L1`: the dialog has exactly ONE `primary` button. `Next` and `Apply`
           * never exist at the same time - it is one control that changes
           * its label on the last step. `variant` is set EXPLICITLY: without the prop
           * Mantine does not print `data-variant`, and the rule would become
           * unverifiable (see `PageHeaderActions.tsx`).
           */}
          {onReview ? (
            <Button
              variant="filled"
              {...(danger === true ? { color: 'statusError' } : {})}
              loading={isApplying === true}
              onClick={apply}
              data-testid="wizard-apply"
            >
              {applyLabel}
            </Button>
          ) : (
            <DisabledReason reason={nextBlocked ? blockedReason : null}>
              <Button
                variant="filled"
                disabled={nextBlocked}
                onClick={goNext}
                data-testid="wizard-next"
              >
                {labels.next}
              </Button>
            </DisabledReason>
          )}
        </DialogFooter>
      </Stack>
    </FormModal>
  );
}
