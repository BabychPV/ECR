import { Alert, Box, Text, useComputedColorScheme } from '@mantine/core';
import {
  useEffect,
  useImperativeHandle,
  useRef,
  useState,
  type JSX,
  type Ref,
} from 'react';
import { t } from '@/shared/i18n';
import type { MonacoModule } from '../expressions/monaco';
import { loadScriptEditorModules } from './preloadScriptEditor';
import {
  isInsideStringOrComment,
  scriptCompletions,
  ScriptTriggerCharacters,
  type ScriptCompletionContext,
  type ScriptCompletionItem,
  type ScriptCompletionKind,
} from './scriptCompletion';
import { registerScriptLanguage, ScriptLanguageId } from './scriptLanguage';
import { scriptMarkers, type HintedDiagnostic } from './scriptMarkers';
import { fullCard, scriptHoverAt, withFieldsAt } from './scriptHover';
import { docMarkdown } from '../expressions/describe';
import { keepCardOpen, tabLeavesAfterEscape } from './scriptEditorKeys';
import './scriptEditor.css';

/**
 * Methodology script editor on Monaco.
 *
 * ⛔ Monaco is loaded only dynamically (`await import`), as in `ExpressionEditor`:
 * the chunk weighs hundreds of KB gzipped and must not end up in the route chunk (`D-132`).
 * All completion, markup and tokenization logic lives in pure modules alongside.
 */

/** Completion data that does not depend on the cursor. */
export type ScriptCompletionBase = Omit<ScriptCompletionContext, 'text' | 'offset'>;

export interface ScriptEditorHandle {
  /** Moves to a position (1-based line and column) and focuses the editor. */
  readonly reveal: (line: number, column: number) => void;
  /** Replaces a character range of the text (for "Edit as table"). */
  readonly replaceRange: (start: number, end: number, text: string) => void;
  /** Cursor offset in the text. */
  readonly cursorOffset: () => number;
  /** Focuses the editor (cursor and selection are kept). */
  readonly focus: () => void;
  /** Re-layout for a new frame (entering/leaving "full screen"). */
  readonly layout: () => void;
}

export interface ScriptEditorProps {
  readonly value: string;
  readonly onChange: (value: string) => void;
  readonly diagnostics: readonly HintedDiagnostic[];
  /** Read at the moment completion is requested, so it can change without recreating the editor. */
  readonly completion: () => ScriptCompletionBase;
  /** ⛔ Required: Monaco renders the field without a label (FR-14.16). */
  readonly ariaLabel: string;
  readonly height?: number | string;
  readonly onSave?: () => void;
  /** Cursor moved: new offset in the text (for the "Edit as table" button). */
  readonly onCursorChange?: (offset: number) => void;
  readonly readOnly?: boolean;
  readonly ref?: Ref<ScriptEditorHandle>;
}

type Editor = ReturnType<MonacoModule['editor']['create']>;

/** Completion source of each live model, keyed by its `uri`. */
const sources = new Map<string, () => ScriptCompletionBase>();
const providerRegistered = new WeakSet<object>();

const MarkerOwner = 'ecr-script';

function kindOf(monaco: MonacoModule, kind: ScriptCompletionKind): number {
  const k = monaco.languages.CompletionItemKind;
  switch (kind) {
    case 'keyword':
      return k.Keyword;
    case 'snippet':
      return k.Snippet;
    case 'field':
      return k.Field;
    case 'constant':
      return k.Constant;
    case 'variable':
      return k.Variable;
    case 'function':
      return k.Function;
    case 'property':
      return k.Property;
    case 'module':
      return k.Module;
  }
}

function registerProvider(monaco: MonacoModule): void {
  if (providerRegistered.has(monaco)) return;
  providerRegistered.add(monaco);

  // Where an entry of the list came from: Monaco gives the same object back when the person stops at it.
  const shown = new WeakMap<object, { readonly item: ScriptCompletionItem; readonly base: ScriptCompletionBase }>();

  monaco.languages.registerCompletionItemProvider(ScriptLanguageId, {
    triggerCharacters: [...ScriptTriggerCharacters],
    async provideCompletionItems(model, position) {
      const known = sources.get(model.uri.toString())?.();
      if (known === undefined) return { suggestions: [] };

      const text = model.getValue();
      const offset = model.getOffsetAt(position);
      const base = await withFieldsAt(text, offset, known);
      if (model.isDisposed()) return { suggestions: [] };
      const items = scriptCompletions({ ...base, text, offset });
      const word = model.getWordUntilPosition(position);
      const range = {
        startLineNumber: position.lineNumber,
        endLineNumber: position.lineNumber,
        startColumn: items.length > 0 && isInsideStringOrComment(text, offset)
          // A name in a literal may have spaces and points: the whole beginning of it is replaced, not its last word.
          ? position.column - (offset - 1 - Math.max(text.lastIndexOf('"', offset - 1), text.lastIndexOf("'", offset - 1)))
          : word.startColumn,
        endColumn: word.endColumn,
      };

      return {
        suggestions: items.map((item) => {
          const suggestion = {
            label: item.name === undefined ? item.label : { label: item.label, detail: `  ${item.name}` },
            kind: kindOf(monaco, item.kind),
            // ⛔ What cannot be used leaves the text as it is: an empty text would take away what is typed.
            insertText: item.unusable === true ? word.word : item.insertText,
            ...(item.filterText === undefined ? {} : { filterText: item.filterText }),
            ...(item.unusable === true ? { tags: [monaco.languages.CompletionItemTag.Deprecated] } : {}),
            ...(item.isSnippet
              ? { insertTextRules: monaco.languages.CompletionItemInsertTextRule.InsertAsSnippet }
              : {}),
            ...(item.detail === undefined ? {} : { detail: item.detail }),
            ...(item.documentation === undefined ? {} : { documentation: item.documentation }),
            ...(item.sortText === undefined ? {} : { sortText: item.sortText }),
            range,
          };
          if (item.address !== undefined) shown.set(suggestion, { item, base });
          return suggestion;
        }),
      };
    },
    // The fields of a thing are read only when the person stops at it.
    async resolveCompletionItem(suggestion) {
      const from = shown.get(suggestion);
      const documentation = from === undefined ? undefined : await fullCard(from.item, from.base);
      return documentation === undefined ? suggestion : { ...suggestion, documentation };
    },
  });

  monaco.languages.registerHoverProvider(ScriptLanguageId, {
    async provideHover(model, position) {
      const known = sources.get(model.uri.toString())?.();
      if (known === undefined) return null;

      const text = model.getValue();
      const offset = model.getOffsetAt(position);
      const base = await withFieldsAt(text, offset, known);
      const found = scriptHoverAt(text, offset, base);
      if (found === null) return null;

      const documentation = await fullCard(found.item, base);
      if (model.isDisposed()) return null;

      const from = model.getPositionAt(found.from);
      const to = model.getPositionAt(found.to);
      const { label, detail, name } = found.item;
      return {
        range: { startLineNumber: from.lineNumber, startColumn: from.column, endLineNumber: to.lineNumber, endColumn: to.column },
        contents: [{ value: docMarkdown({ title: label, lines: (documentation ?? detail ?? name ?? '').split('\n') }) }],
      };
    },
  });
}

export function ScriptEditor(props: ScriptEditorProps): JSX.Element {
  const { value, diagnostics, ariaLabel, height = 480, readOnly = false } = props;
  const scheme = useComputedColorScheme('light');

  const host = useRef<HTMLDivElement | null>(null);
  const editor = useRef<Editor | null>(null);
  const api = useRef<MonacoModule | null>(null);
  const themes = useRef<{ light: string; dark: string }>({ light: '', dark: '' });
  const [ready, setReady] = useState(false);
  const [failed, setFailed] = useState(false);

  // Texts the editor has already handed to the parent but the parent has not yet returned in `value` (typing outpaces rendering).
  const emitted = useRef<string[]>([]);
  const valueRef = useRef(value);
  valueRef.current = value;
  const onChangeRef = useRef(props.onChange);
  onChangeRef.current = props.onChange;
  const onSaveRef = useRef(props.onSave);
  onSaveRef.current = props.onSave;
  const onCursorRef = useRef(props.onCursorChange);
  onCursorRef.current = props.onCursorChange;
  const completionRef = useRef(props.completion);
  completionRef.current = props.completion;
  const schemeRef = useRef(scheme);
  schemeRef.current = scheme;

  useImperativeHandle(
    props.ref,
    () => ({
      reveal(line, column) {
        const current = editor.current;
        if (current === null) return;
        current.revealLineInCenterIfOutsideViewport(line);
        current.setPosition({ lineNumber: line, column });
        current.focus();
      },
      replaceRange(start, end, text) {
        const current = editor.current;
        const model = current?.getModel();
        if (current === null || model === null || model === undefined) return;
        const from = model.getPositionAt(start);
        const to = model.getPositionAt(end);
        current.executeEdits('const-table', [
          {
            range: {
              startLineNumber: from.lineNumber,
              startColumn: from.column,
              endLineNumber: to.lineNumber,
              endColumn: to.column,
            },
            text,
          },
        ]);
      },
      cursorOffset() {
        const current = editor.current;
        const model = current?.getModel();
        const position = current?.getPosition();
        if (model === null || model === undefined || position === null || position === undefined) {
          return 0;
        }
        return model.getOffsetAt(position);
      },
      focus() {
        editor.current?.focus();
      },
      layout() {
        editor.current?.layout();
      },
    }),
    [],
  );

  // ── Editor creation ───────────────────────────────────────────────────────
  useEffect(() => {
    let disposed = false;

    void (async () => {
      try {
        // ✎ P-1124-1: both chunks in parallel and with a shared request with the versions page warm-up.
        const [expressions, monaco] = await loadScriptEditorModules();
        if (disposed || host.current === null) return;

        // ⚠ Themes are defined only by `prepare` of the existing module; the call also registers
        // the expression language, which is unused here but costs nothing.
        expressions.prepare('Methodology', () => undefined);

        api.current = monaco;
        themes.current = { light: expressions.LightTheme, dark: expressions.DarkTheme };
        registerScriptLanguage(monaco);
        registerProvider(monaco);

        const created = monaco.editor.create(host.current, {
          value: valueRef.current,
          language: ScriptLanguageId,
          theme: schemeRef.current === 'dark' ? themes.current.dark : themes.current.light,
          ariaLabel,
          readOnly,
          minimap: { enabled: false },
          lineNumbers: 'on',
          scrollBeyondLastLine: false,
          automaticLayout: true,
          fixedOverflowWidgets: true,
          tabSize: 4,
          insertSpaces: true,
          wordWrap: 'off',
          quickSuggestions: { other: true, comments: false, strings: false },
          suggestOnTriggerCharacters: true,
          wordBasedSuggestions: 'off',
          hover: { enabled: 'on', delay: 300 },
        });
        editor.current = created;

        const model = created.getModel();
        if (model !== null) {
          const key = model.uri.toString();
          sources.set(key, () => completionRef.current());
          created.onDidDispose(() => sources.delete(key));
        }

        created.onDidChangeModelContent(() => {
          const text = created.getValue();
          emitted.current.push(text);
          onChangeRef.current(text);
        });
        created.onDidChangeCursorPosition((event) => {
          const current = created.getModel();
          if (current !== null) onCursorRef.current?.(current.getOffsetAt(event.position));
        });
        created.addCommand(monaco.KeyMod.CtrlCmd | monaco.KeyCode.KeyS, () => {
          onSaveRef.current?.();
        });

        keepCardOpen(created);
        tabLeavesAfterEscape(created, monaco.KeyCode.Escape);

        setReady(true);
      } catch {
        if (!disposed) setFailed(true);
      }
    })();

    return () => {
      disposed = true;
      editor.current?.dispose();
      editor.current = null;
      api.current = null;
      setReady(false);
    };
    // The editor is created once; everything mutable is read from refs.
  }, []);

  // ── External text change ──────────────────────────────────────────────────
  useEffect(() => {
    const current = editor.current;
    if (current === null) return;
    if (current.getValue() === value) {
      emitted.current = [];
      return;
    }

    // ⛔ `value` is an echo of what the editor itself just handed over (while typing has moved on): `setValue` would wipe what was typed.
    const own = emitted.current.lastIndexOf(value);
    if (own !== -1) {
      emitted.current = emitted.current.slice(own + 1);
      return;
    }

    emitted.current = [];
    current.setValue(value);
  }, [value, ready]);

  // ── Diagnostics ───────────────────────────────────────────────────────────
  useEffect(() => {
    const monaco = api.current;
    const model = editor.current?.getModel();
    if (monaco === null || model === null || model === undefined) return;

    monaco.editor.setModelMarkers(
      model,
      MarkerOwner,
      scriptMarkers(diagnostics).map((marker) => ({
        ...marker,
        severity: monaco.MarkerSeverity.Error,
      })),
    );
  }, [diagnostics, ready]);

  // ── Theme and read mode ───────────────────────────────────────────────────
  useEffect(() => {
    const monaco = api.current;
    if (monaco === null) return;
    monaco.editor.setTheme(scheme === 'dark' ? themes.current.dark : themes.current.light);
  }, [scheme, ready]);

  useEffect(() => {
    editor.current?.updateOptions({ readOnly });
  }, [readOnly, ready]);

  if (failed) {
    return (
      <Alert color="statusError" role="alert">
        {t('methodologyScript.editorLoadFailed')}
      </Alert>
    );
  }

  return (
    <Box h={height} className="ecr-script-editor">
      <Box ref={host} className="ecr-script-editor-text" data-testid="script-editor" />
      {!readOnly && (
        <Text size="xs" c="dimmed" pt="xs" data-testid="script-editor-keys">
          {t('methodologyScript.editorKeys')}
        </Text>
      )}
    </Box>
  );
}
