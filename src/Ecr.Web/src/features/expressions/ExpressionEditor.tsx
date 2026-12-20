import { Alert, Stack, useComputedColorScheme } from '@mantine/core';
import { useCallback, useEffect, useMemo, useRef, useState, type JSX } from 'react';
import type {
  ExpressionDialect,
  ExpressionMetadataDto,
  ExpressionValidationDto,
  TemplateStructureDto,
} from '@/api/types';
import { expressionMetadata, validateExpression, type ExpressionPlacement } from './api';
import type { EditorSymbols } from './completion';
import { languageIdOf } from './dialect';
import { indexStructure } from './references';
import { t } from '@/shared/i18n';
import { localized } from '@/shared/i18n/localized';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { useInResizableModal } from '@/shared/ui/resizableModalContext';
import type { MonacoModule } from './monaco';

/**
 * Expression editor (`FR-9.15a`, `D-113`).
 *
 * ⛔ Monaco is loaded via `await import()` and NEVER statically. One static
 * import would drop 782 KB gzip into the shared entry chunk and break the
 * `D-132` budget at once for all routes, not just this one.
 *
 * ⚠ The component is deliberately thin: all the logic — tokenizer, completion,
 * underlining — lives in pure modules next to it. Rendering Mantine in jsdom takes
 * minutes (`D1-12`), and anything that can only be checked through this file would be
 * practically unverifiable.
 */

/** Delay before server-side validation, ms. */
const ValidateDelay = 400;

/**
 * Whether this is a rejection caused by `AbortController.abort()`, not a real error.
 *
 * ⚠ `fetch` throws a `DOMException` with `name === 'AbortError'` (the
 * `AbortSignal` standard); `apiFetch` (`api/client.ts`) neither intercepts nor
 * substitutes anything here — the rejection reaches the caller as is.
 */
function isAbortError(error: unknown): boolean {
  return error instanceof Error && error.name === 'AbortError';
}

/** Editor props. */
interface ExpressionEditorProps {
  /** Expression text. */
  readonly value: string;
  /** Called on every text change. */
  readonly onChange: (value: string) => void;
  /**
   * The dialect is a **parameter**, not a hard-coded constant (`D-113`): one component
   * serves methodologies, validation rules and template formulas.
   */
  readonly dialect: ExpressionDialect;
  /** Where the expression lives — determines the completeness of validation and the set of hints. */
  readonly placement?: ExpressionPlacement | undefined;
  /**
   * Accessible field name.
   *
   * ⛔ Required. Monaco draws its own text field without a label, and no Mantine
   * `label` covers it: without this line a screen reader user
   * hears "text editing" and nothing more (`FR-14.16`).
   */
  readonly ariaLabel: string;
  /** Field height; by default — sized for a one-line formula with some headroom. */
  readonly height?: string | undefined;
  /**
   * Reports the validation result — so it can be shown alongside.
   *
   * ⚠ `null` means "nothing to validate": the expression is empty (or only whitespace), and
   * no request went to the server (`U-07`). This is NOT "checked, no findings":
   * the caller must not draw red or green for `null` — only a
   * neutral state.
   */
  readonly onValidated?: ((result: ExpressionValidationDto | null) => void) | undefined;
  /**
   * Template version structure — the source of hints after `[` (columns, rows,
   * tables).
   *
   * ⛔ Passed in by the CALLER, not requested here: the version page already keeps
   * it in the cache (`queryKeys.templates.version`), and a second request for the same
   * structure would be network traffic for something already sitting in memory.
   */
  readonly structure?: TemplateStructureDto | undefined;
  /** Read-only — when the version cannot be edited. */
  readonly readOnly?: boolean | undefined;
}

/** Expression editor with highlighting, hints and validation on input. */
export function ExpressionEditor(props: ExpressionEditorProps): JSX.Element {
  const { value, onChange, dialect, placement, ariaLabel, height, onValidated, structure, readOnly } =
    props;

  const host = useRef<HTMLDivElement | null>(null);
  const editor = useRef<ReturnType<MonacoModule['editor']['create']> | null>(null);
  const api = useRef<typeof import('./monaco') | null>(null);

  // ⚠ Metadata lives in a ref, not in state: Monaco providers close over the read
  // FUNCTION, and a rerender does not re-register them. State here would mean the list
  // forever stays what it was at registration time.
  const metadata = useRef<ExpressionMetadataDto | undefined>(undefined);

  // ⚠ The structure index is built once per structure, not on every keystroke:
  // the completion provider is called on every letter, and parsing hundreds of columns
  // there would be a noticeable typing delay.
  const structureIndex = useMemo(
    () => (structure === undefined ? undefined : indexStructure(structure, (text) => localized(text))),
    [structure],
  );

  // ⛔ Everything the providers see lives in a ref for the same reason as the metadata:
  // providers close over the read function, not the values.
  const symbols = useRef<EditorSymbols>({ metadata: undefined });
  symbols.current = {
    dialect,
    metadata: metadata.current,
    structure: structureIndex,
    tableDefId: placement?.tableDefId,
    hasTemplateVersion: placement?.templateVersionId !== undefined,
    hasMethodologyVersion: placement?.methodologyVersionId !== undefined,
  };

  // Language and mode the editor was created with — so that their change reaches it.
  const createdDialect = useRef(dialect);
  const createdReadOnly = useRef(readOnly);

  // ⛔ The editor creation effect (below) runs ONCE and is never
  // restarted — so `onDidChangeModelContent`, registered
  // inside it, would close over exactly THAT `onChange` that existed at the moment of
  // mounting, forever. The caller (for example, the formula form) typically passes an
  // inline arrow that reads the current state FROM ITS OWN closure (`editing`) —
  // a stale version of such an arrow would write stale state back,
  // wiping everything that changed in other fields after the editor was mounted.
  // The ref always holds the LATEST function; without it the effect would have to either
  // recreate the editor on every render (resetting the cursor), or could not
  // avoid a stale closure at all.
  const onChangeRef = useRef(onChange);
  onChangeRef.current = onChange;

  // ⛔ Audit 2026-09-16 §10.3: the same, for the same reason, for the TEXT.
  // The creation effect (below) read `value` from its closure, i.e. the value
  // AT MOUNT TIME, yet it creates the editor asynchronously — after
  // `await import('./monaco')`. The Monaco chunk weighs ~818 KB gzip and over a
  // corporate channel easily arrives LATER than a short formula request:
  // the form opens with `value=""`, the text arrives, the editor is created with
  // a stale emptiness — and the very first keypress hands the parent an almost
  // empty string, wiping the correct formula. The ref always holds the latest
  // text, so `create` is seeded with what exists NOW, not what used to be.
  const valueRef = useRef(value);
  valueRef.current = value;

  const scheme = useComputedColorScheme('light');

  // P44: in a window that is expanded or dragged by a corner, the field grows along with the window.
  const grow = useInResizableModal();
  const [ready, setReady] = useState(false);
  const [failed, setFailed] = useState(false);

  // ── Language composition request failure ──────────────────────────────────
  //
  // ⛔ Directive №15 §0, rule `L10`: **failure ≠ empty**. The response to
  // `GET /api/v1/expressions/metadata` is the ONLY source of the list of functions,
  // constants, arguments and formulas. Until it arrives, `metadata.current` stays
  // `undefined`, and `completionsFor` on `undefined` returns an EMPTY list —
  // i.e. the same screen as in a dialect that truly has no functions. The formula
  // author presses `Ctrl+Space`, sees nothing and draws the only possible
  // conclusion: there are no hints here. Then he writes names from memory, and
  // highlighting of unknown names is not enabled either (`applyGrammar` was not
  // called) — so even a typo in a name stays without any sign.
  //
  // ⚠ The error is kept as `unknown`, not as a flag: `ErrorAlert` shows the
  // failure code and correlation, and `403` (no access to the methodology version) and
  // `500` are different conversations with support.
  const [metadataError, setMetadataError] = useState<unknown>(null);

  // Attempt counter: changing the value restarts the language composition effect.
  const [metadataAttempt, setMetadataAttempt] = useState(0);

  const retryMetadata = useCallback(() => {
    setMetadataError(null);
    setMetadataAttempt((n) => n + 1);
  }, []);

  // ── Validation request failure ────────────────────────────────────────────
  //
  // ⛔ The same rule `L10` (**failure ≠ empty**) applies to the second request.
  // `POST /api/v1/expressions/validate` is the ONLY source of underlines: until
  // the response arrives, `showDiagnostics` is not called, and the editor looks
  // exactly like it does on a flawless formula. The author sees a clean field and
  // draws the only possible conclusion — "no errors" — whereas in fact
  // nobody checked anything.
  //
  // ⛔ Before this, `throw error` stood here inside `void (async () => …)()`.
  // Anything thrown from there reaches NO React error boundary: the async IIFE
  // gives its promise to nobody, so it is simply an unhandled rejection
  // (`unhandledrejection` in the browser, "noise" that breaks nothing, in tests).
  // On screen — exactly nothing, as before the neighbouring language-composition fix.
  //
  // ⚠ `prev ?? error` — for the same reason as in the language composition: a new error
  // object in state gives a new render, and a render restarts this same effect.
  // An identical value is dropped by React without a render, and the loop does not start.
  const [validateError, setValidateError] = useState<unknown>(null);

  // Attempt counter: changing the value restarts the validation effect.
  const [validateAttempt, setValidateAttempt] = useState(0);

  const retryValidate = useCallback(() => {
    setValidateError(null);
    setValidateAttempt((n) => n + 1);
  }, []);

  // ── Editor creation ───────────────────────────────────────────────────────
  useEffect(() => {
    let disposed = false;

    void (async () => {
      try {
        const monaco = await import('./monaco');
        if (disposed || host.current === null) return;

        api.current = monaco;
        const languageId = monaco.prepare(dialect, () => metadata.current);

        editor.current = monaco.create(host.current, {
          // ⛔ From the ref, not from the closure (§10.3): the whole loading of the
          // editor chunk passes between mounting and this line, and the text in that time
          // could well have arrived from the server.
          value: valueRef.current,
          language: languageId,
          theme: scheme === 'dark' ? monaco.DarkTheme : monaco.LightTheme,
          ariaLabel,
          // ⚠ Metadata is read from the ref at request time: it arrives AFTER
          // the editor is created.
          symbols: () => ({ ...symbols.current, metadata: metadata.current }),
          readOnly,
        });
        createdDialect.current = dialect;
        createdReadOnly.current = readOnly;

        editor.current.onDidChangeModelContent(() => {
          onChangeRef.current(editor.current?.getValue() ?? '');
        });

        setReady(true);
      } catch {
        // ⛔ The editor chunk weighs 818 KB gzip, and over a corporate channel it
        // may fail to arrive. An empty rectangle in this place is the worst
        // possible outcome: the person sees a field, types into it and does not understand why
        // nothing happens.
        //
        // ⚠ There is deliberately NO fallback input field here. A plain textarea
        // would look like the same editor and silently accept text without
        // highlighting, hints and validation — i.e. it would promise validation
        // that did not happen.
        if (!disposed) setFailed(true);
      }
    })();

    return () => {
      disposed = true;
      editor.current?.dispose();
      editor.current = null;
    };

    // ⛔ The dependency list is deliberately empty: the editor is created ONCE.
    // Recreating it on text change would reset the cursor to the start after every
    // typed letter — i.e. make the field unusable for input.
  }, []);

  // ── External text change ──────────────────────────────────────────────────
  //
  // ⛔ `ready` in the dependencies is not overcaution (§10.3). Until Monaco is
  // loaded, `editor.current === null`, and this effect quietly does nothing:
  // without `ready` it would never be restarted again (`value` after
  // loading does not change by itself), and text that arrived while the chunk
  // was loading would stay invisible forever. Seeding `create` from
  // `valueRef` above closes this same gap from the other side; together they
  // mean that what is shown always equals what was passed — regardless of
  // who came first.
  useEffect(() => {
    const current = editor.current;
    if (current === null || current.getValue() === value) return;

    current.setValue(value);
  }, [value, ready]);

  // ── Dialect ───────────────────────────────────────────────────────────────
  //
  // ⛔ The editor is created once, but the dialect on `/admin/expressions`
  // is switched. Without this effect the model stayed in the language of the FIRST dialect:
  // highlighting and template hints in the field where a methodology is written.
  useEffect(() => {
    const monaco = api.current;
    const current = editor.current;
    if (monaco === null || current === null || createdDialect.current === dialect) return;

    createdDialect.current = dialect;
    monaco.switchLanguage(current, monaco.prepare(dialect, () => metadata.current));
  }, [dialect, ready]);

  // ── Read-only ─────────────────────────────────────────────────────────────
  useEffect(() => {
    const current = editor.current;
    if (current === null || createdReadOnly.current === readOnly) return;

    createdReadOnly.current = readOnly;
    current.updateOptions({ readOnly: readOnly ?? false });
  }, [readOnly, ready]);

  // ── Theme ─────────────────────────────────────────────────────────────────
  useEffect(() => {
    const monaco = api.current;
    if (monaco === null) return;

    monaco.setTheme(scheme === 'dark' ? monaco.DarkTheme : monaco.LightTheme);
  }, [scheme, ready]);

  // ── Language composition ──────────────────────────────────────────────────
  useEffect(() => {
    if (!ready) return;
    let disposed = false;

    void (async () => {
      try {
        const loaded = await expressionMetadata(dialect, placement ?? {});
        if (disposed) return;

        metadata.current = loaded;
        setMetadataError(null);

        // ⛔ Highlighting is re-applied only NOW, once the list of functions
        // is known. Before that no name is marked unknown: red caused by an
        // unsent request looks like an error in the text, and the user
        // starts fixing what is correct.
        const monaco = api.current;
        if (monaco === null) return;

        monaco.applyGrammar(languageIdOf(dialect), dialect, () => metadata.current);
      } catch (error) {
        // ⛔ Without this `catch` the failure was an UNHANDLED promise
        // rejection: in the browser it is `unhandledrejection` (and in tests — "noise"
        // that breaks nothing), on screen — exactly nothing.
        if (disposed) return;

        // ⚠ `prev ?? error`, not a plain assignment. `placement` arrives as
        // an object literal from at least one call site
        // (`features/templates/FormulaEditor.tsx`), i.e. as a NEW reference on
        // every rerender, and this effect restarts there each time. Writing
        // a new error object into state would give a new render → a new request →
        // a new error, i.e. an infinite loop with a request on every turn.
        // An identical value is dropped by React without a render, and the loop does not start;
        // the flag can only be cleared by "retry" (`retryMetadata`).
        setMetadataError((prev: unknown) => prev ?? error);
      }
    })();

    return () => {
      disposed = true;
    };
  }, [ready, dialect, placement, metadataAttempt]);

  // ── Validation on input ───────────────────────────────────────────────────
  useEffect(() => {
    if (!ready) return;

    // ⛔ `U-07`: an empty string is not wrong input but the ABSENCE of input.
    // The server answers `""` with `ECR-TMPL-0422 Unexpected token ""`, and
    // a freshly opened `/admin/expressions` showed a red "Findings: 1" until the
    // first typed letter. Hence: no request (neither on open nor when the
    // text was erased), underlines are cleared, and the caller receives `null` —
    // "nothing to validate", not a green "checked, no findings" (the same
    // distinction as `A7-28` in `SheetFillSummary.tsx`).
    if (value.trim().length === 0) {
      const monaco = api.current;
      const model = editor.current?.getModel();

      if (monaco !== null && model !== null && model !== undefined) {
        monaco.showDiagnostics(model, []);
      }

      setValidateError(null);
      onValidated?.(null);
      return;
    }

    const controller = new AbortController();

    // ⚠ A delay, not a request per keystroke: validation goes to the server, and
    // without it every letter of a long formula would cost a separate call.
    const timer = globalThis.setTimeout(() => {
      void (async () => {
        try {
          const result = await validateExpression(value, dialect, placement ?? {}, controller.signal);

          // ⛔ Without this check an older response (the server is slower specifically
          // on it) could arrive AFTER a newer one and silently overwrite
          // the underlines and `onValidated` with a stale result — the just
          // entered text would show a conclusion about text the user
          // has already changed. `AbortController` here is not a network
          // optimization but the only way to learn that THIS request is no longer
          // needed by anyone.
          if (controller.signal.aborted) return;

          const monaco = api.current;
          const model = editor.current?.getModel();

          if (monaco !== null && model !== null && model !== undefined) {
            monaco.showDiagnostics(model, result.diagnostics);
          }

          setValidateError(null);
          onValidated?.(result);
        } catch (error) {
          // ⚠ A cancelled request is not a validation error but the expected consequence
          // of the text changing again: there is nothing to tell the user.
          // This is a NORMAL state during fast typing — a banner on every
          // keypress would be a second lie instead of the first.
          if (isAbortError(error)) return;

          // ⛔ A real failure becomes VISIBLE: the cause with its code next to the
          // editor. A silent `throw` in this place meant that validation did not
          // happen, and the screen said nothing about it.
          setValidateError((prev: unknown) => prev ?? error);
        }
      })();
    }, ValidateDelay);

    return () => {
      globalThis.clearTimeout(timer);
      controller.abort();
    };

    // ⚠ `onValidated` is deliberately outside the list: the caller most often passes
    // an arrow, and depending on it would restart validation on every
    // rerender of the parent — i.e. reduce the delay to nothing.
  }, [ready, value, dialect, placement, validateAttempt]);

  if (failed) {
    return (
      <Alert color="statusError" title={t('expressions.editorFailed')}>
        {t('expressions.editorFailedHint')}
      </Alert>
    );
  }

  return (
    <Stack gap="xs" data-rm-grow={grow || undefined}>
      {/*
        ⛔ The banner sits ALONGSIDE the editor, not INSTEAD of it. Writing an expression
        without hints is legitimate — the language composition only offers them, the server validates
        everything anyway (`validateExpression`). Hiding or blocking the field would mean
        taking away the very ability to work because the reference is unavailable.

        ⚠ `AsyncBoundary` is deliberately not used here: it draws its own
        `<Title order={4}>`, which breaks `heading-order` and fails the gates
        `a11y (dark)`/`a11y (light)`.
      */}
      {metadataError !== null && <ErrorAlert error={metadataError} onRetry={retryMetadata} />}

      {/*
        ⛔ Likewise ALONGSIDE, not INSTEAD: writing an expression without validation is legitimate —
        the final word is the server's at save time anyway, and an editor without
        underlines stays usable for input. Hiding or blocking
        the field because validation is unavailable would mean taking away work instead of
        naming the cause.
      */}
      {validateError !== null && <ErrorAlert error={validateError} onRetry={retryValidate} />}

      {/*
        ⚠ P44: in a window that changes size, the height is the LOWER bound, and the rest is taken up by `flex`. Basis
        `0` and an explicit `minHeight` are not a detail: with basis `auto` the size of the field would include the already
        laid-out Monaco content (its inner blocks have a height in pixels), and the field would never
        shrink back when the window is narrowed. Re-layout is done by Monaco itself
        (`automaticLayout` in `monaco.ts` watches the size of this block).
      */}
      <div
        ref={host}
        style={
          grow
            ? { flex: '1 1 0', minHeight: height ?? '8rem', width: '100%', overflow: 'hidden' }
            : { height: height ?? '8rem', width: '100%' }
        }
      />
    </Stack>
  );
}
