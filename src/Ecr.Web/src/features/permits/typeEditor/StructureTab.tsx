import { Suspense, useState, type JSX } from 'react';
import { Button, Code, Menu } from '@mantine/core';
import { useSearchParams } from 'react-router-dom';
import { t } from '@/shared/i18n';
import { Banner } from '@/shared/ui/Banner';
import type { PermitTypeColumn, PermitTypeTable } from '../api/types';
import { useMayEditPermitTypes } from '../permitRights';
import { ColumnsTable } from './ColumnsTable';
import { findColumn, findTable, updateColumn, uniqueKeyParts } from './draftModel';
import { EditorParams, HeadNode, useEditorActions } from './editorActions';
import { problemText } from './problemText';
import { useTypeEditorApi } from './editorContext';
import { headerRegistryCode, tableRegistryCode, textOf } from './labels';
import { useUnits } from './lookups';
import { selectedNode } from './selection';
import { sameCode } from './header/headerRoles';
import { StructureTree } from './StructureTree';
import { UnderTheHood } from './UnderTheHood';
import './typeEditor.css';
import { lazyPart } from '@/shared/ui/lazyPart';

const ColumnInspector = lazyPart(() => import('./ColumnInspector').then((module) => ({ default: module.ColumnInspector })));

const HeaderPanel = lazyPart(() => import('./header/HeaderPanel').then((module) => ({ default: module.HeaderPanel })));

const MaxProblemsShown = 5;

/** The «Structure» tab (mockup, section 4): banner, tree, column table, inspector. */
export function StructureTab(): JSX.Element {
  const api = useTypeEditorApi();
  const actions = useEditorActions();
  const units = useUnits();
  const [params, setParams] = useSearchParams();
  const [treeOpen, setTreeOpen] = useState(false);
  const [adding, setAdding] = useState<'field' | 'flag' | null>(null);
  // Writing is possible only in a draft, and only with the right outside a simulation (the server would refuse anyway, but the UI does not promise).
  const mayEdit = useMayEditPermitTypes();
  const editable = api.editable && mayEdit;
  const { draft, type, problems } = api;

  const selected = selectedNode(params, draft);
  const table: PermitTypeTable | undefined = selected === HeadNode ? undefined : findTable(draft, selected);
  const panel = params.get(EditorParams.panel);
  const column: PermitTypeColumn | undefined = table !== undefined && panel !== null ? findColumn(table, panel) : undefined;

  const go = (change: (next: URLSearchParams) => void): void => {
    const next = new URLSearchParams(params);
    change(next);
    setParams(next, { replace: true });
  };
  const selectNode = (code: string): void => {
    go((next) => {
      next.set(EditorParams.table, code);
      next.delete(EditorParams.panel);
    });
    setTreeOpen(false);
  };
  const closePanel = (): void => go((next) => next.delete(EditorParams.panel));

  const shown = table?.columns ?? draft.headerFields;
  const keyParts =
    table === undefined ? [] : uniqueKeyParts(table, (c) => textOf(c.nameL10n) || c.code);
  const title = table === undefined ? t('permits.editor.tree.head') : textOf(table.nameL10n) || table.code;

  return (
    <div className="pt-structure">
      {editable && (
        <Banner
          tone="info"
          title={t('permits.editor.banner.title')}
          text={t('permits.editor.banner.text')}
          actions={[{ label: t('permits.editor.banner.add'), onClick: actions.openAddTable }]}
        />
      )}
      {editable && problems.length > 0 && (
        <Banner
          tone="warning"
          title={t('permits.editor.problems.title', { count: problems.length })}
          text={
            <ul className="pt-list">
              {problems.slice(0, MaxProblemsShown).map((problem, index) => (
                <li key={`${problem.messageKey}-${index}`}>{problemText(problem)}</li>
              ))}
              {problems.length > MaxProblemsShown && (
                <li>{t('permits.editor.problems.more', { count: problems.length - MaxProblemsShown })}</li>
              )}
            </ul>
          }
        />
      )}
      <div className="pt-split">
        <StructureTree
          draft={draft}
          selected={selected}
          editable={editable}
          onSelect={selectNode}
          open={treeOpen}
        />
        <div className="pt-main">
          <div className="pt-pane-h">
            <h2>
              {title}
              <span className="pt-count">
                {table === undefined
                  ? t('permits.headerRole.fields', { count: shown.length })
                  : t('permits.editor.table.columns', { count: shown.length })}
              </span>
            </h2>
            <div className="pt-pane-actions">
              <Button
                variant="default"
                size="xs"
                className="pt-tree-toggle"
                aria-expanded={treeOpen}
                onClick={() => setTreeOpen((open) => !open)}
              >
                {t('permits.editor.tree.title')}
              </Button>
              {editable && table === undefined && (
                <>
                  <Button variant="default" size="xs" onClick={() => setAdding('field')}>
                    {t('permits.headerRole.addField')}
                  </Button>
                  <Button variant="default" size="xs" onClick={() => setAdding('flag')}>
                    {t('permits.headerRole.addFlag')}
                  </Button>
                </>
              )}
              {editable && table !== undefined && (
                <>
                  <Button variant="default" size="xs" onClick={actions.openAddColumn}>
                    {t('permits.editor.table.addColumn')}
                  </Button>
                  <Menu position="bottom-end" withinPortal>
                    <Menu.Target>
                      <Button variant="default" size="xs">
                        {t('permits.editor.table.more')}
                      </Button>
                    </Menu.Target>
                    <Menu.Dropdown>
                      <Menu.Item onClick={actions.openAddSeries}>{t('permits.editor.table.addSeries')}</Menu.Item>
                      <Menu.Divider />
                      <Menu.Item color="statusError" onClick={() => actions.openDeleteTable(table.code)}>
                        {t('permits.editor.table.delete')}
                      </Menu.Item>
                    </Menu.Dropdown>
                  </Menu>
                </>
              )}
            </div>
          </div>
          {table === undefined ? (
            <Suspense fallback={null}>
              <HeaderPanel
                editable={editable}
                selectedCode={draft.headerFields.find((field) => sameCode(field.code, panel))?.code ?? null}
                onSelect={(code) => go((next) => (code === null ? next.delete(EditorParams.panel) : next.set(EditorParams.panel, code)))}
                adding={adding}
                onAdding={setAdding}
              />
            </Suspense>
          ) : (
            <ColumnsTable
              columns={shown}
              tables={draft.tables}
              selectedCode={column?.code ?? null}
              unitCode={units.symbolOf}
              onSelect={(code) => go((next) => next.set(EditorParams.panel, code))}
            />
          )}
          <div className="pt-below">
            {table !== undefined && (
              <Code block>
                {keyParts.length === 0
                  ? t('permits.editor.key.none')
                  : t('permits.editor.key.hint', {
                      parts: keyParts.join(' + '),
                    })}
              </Code>
            )}
            <UnderTheHood
              registryCode={table === undefined ? headerRegistryCode(type.code) : tableRegistryCode(type.code, table.code)}
              parentCode={table === undefined ? undefined : headerRegistryCode(type.code)}
            />
          </div>
        </div>
        {table !== undefined && column !== undefined && (
          <Suspense fallback={null}>
            <ColumnInspector
              table={table}
              column={column}
              tables={draft.tables}
              editable={editable}
              problems={problems}
              onChange={(next) => api.apply((d) => updateColumn(d, table.code, column.code, next))}
              onClose={closePanel}
            />
          </Suspense>
        )}
      </div>
    </div>
  );
}
