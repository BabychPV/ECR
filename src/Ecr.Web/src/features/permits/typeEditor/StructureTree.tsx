import type { JSX } from 'react';
import { Button } from '@mantine/core';
import { t } from '@/shared/i18n';
import type { TypeDraft } from './draftModel';
import { HeadNode, useEditorActions } from './editorActions';
import { textOf } from './labels';
import './typeEditor.css';

export interface StructureTreeProps {
  readonly draft: TypeDraft;
  /** How many fields in the permit header (fixed by the server). */
  readonly headerFieldCount: number;
  /** Code of the selected table or `HeadNode`. */
  readonly selected: string;
  readonly editable: boolean;
  readonly onSelect: (nodeCode: string) => void;
  /** On a narrow screen the tree is closed until it is opened. */
  readonly open: boolean;
}

/**
 * Type structure tree (mockup: `.side` with `.pm-node`): "Permit details" and tables with the number of
 * columns. The "Add table" buttons go through `EditorActions` — the dialog belongs to PM-08c.
 */
export function StructureTree({ draft, headerFieldCount, selected, editable, onSelect, open }: StructureTreeProps): JSX.Element {
  const actions = useEditorActions();
  const node = (code: string, label: string, count: number): JSX.Element => (
    <button
      key={code}
      type="button"
      className="pt-node"
      aria-current={selected === code}
      onClick={() => onSelect(code)}
    >
      <span className="pt-label">{label}</span>
      <span className="pt-n">{count}</span>
    </button>
  );

  return (
    <aside className="pt-side" aria-label={t('permits.editor.tree.aria')} data-open={open}>
      <div className="pt-pane-h">
        <h2>{t('permits.editor.tree.title')}</h2>
        {editable && (
          <Button size="xs" onClick={actions.openAddTable}>
            {t('permits.editor.tree.add')}
          </Button>
        )}
      </div>
      <div className="pt-tree">
        {node(HeadNode, t('permits.editor.tree.head'), headerFieldCount)}
        <div className="pt-tree-label">{t('permits.editor.tree.tables')}</div>
        {draft.tables.map((table) => node(table.code, textOf(table.nameL10n) || table.code, table.columns.length))}
        {draft.tables.length === 0 && <div className="pt-empty">{t('permits.editor.tree.empty')}</div>}
        {editable && (
          <div className="pt-tree-foot">
            <Button variant="default" size="xs" onClick={actions.openAddTable}>
              {t('permits.editor.tree.addAnother')}
            </Button>
          </div>
        )}
      </div>
    </aside>
  );
}
