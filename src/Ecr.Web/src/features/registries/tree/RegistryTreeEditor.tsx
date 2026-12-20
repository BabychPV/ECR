import { useMemo, useState, type JSX, type ReactNode } from 'react';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { t } from '@/shared/i18n';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { TreeEditor, TreeNodePanel, type TreeLevel, type TreeNode, type TreeNodeId } from '@/shared/ui/TreeEditor';
import { useRegistryTree } from './useRegistryTree';

export interface RegistryTreeEditorProps {
  readonly registryCode: string;
  /** The tree label (aria-label and section name) - usually the registry name. */
  readonly label: string;
  /** The `Registry.EditData` right (or a `Write` grant) on this registry is present. */
  readonly canEdit: boolean;
  /** The new node form is shown by the page (registry attributes are its business); without it "Add" is not drawn. */
  readonly onAddChild?: ((parent: TreeNode | null, level: TreeLevel) => void) | undefined;
  /** Do not draw the add-tree-root button (the page provides it). */
  readonly hideAddRoot?: boolean | undefined;
  /** Extra blocks under the node details (attributes, "where used"). */
  readonly renderPanelExtra?: ((node: TreeNode) => ReactNode) | undefined;
  /** The entry code is technical (a registry with `CodeMode = Auto`): it is not shown in rows and the panel. */
  readonly hideEntryCode?: boolean | undefined;
  readonly selectedId?: TreeNodeId | null | undefined;
  readonly onSelect?: ((id: TreeNodeId | null) => void) | undefined;
  /** Shown above the tree when it is empty (without a search query): ways to fill it. */
  readonly emptyState?: ReactNode;
}

/**
 * The registry tree editor, connected to the N1 contract (`GET hierarchy/tree`, `POST move/retire`).
 * A thin layer: data and actions - `useRegistryTree`, look and keyboard - `shared/ui/TreeEditor`.
 *
 * ⚠ Node selection - either controlled from outside (`selectedId`/`onSelect`, e.g. from the address), or internal.
 */
export function RegistryTreeEditor({
  registryCode,
  label,
  canEdit,
  onAddChild,
  hideAddRoot,
  renderPanelExtra,
  hideEntryCode = false,
  selectedId,
  onSelect,
  emptyState,
}: RegistryTreeEditorProps): JSX.Element {
  const tree = useRegistryTree(registryCode);
  const nodes = useMemo(
    () => (hideEntryCode ? tree.nodes.map(({ code: _technical, ...rest }) => rest) : tree.nodes),
    [hideEntryCode, tree.nodes],
  );
  const [own, setOwn] = useState<TreeNodeId | null>(null);
  const selected = selectedId !== undefined ? selectedId : own;
  const slow = usePendingLoading(tree.isFetching && !tree.isPending);
  const loadingLate = usePendingLoading(tree.isPending);

  // An instant spinner is forbidden by the ratchet ФВ-14.26: the first ~200 ms - an empty place, then - the "loading" text.
  if (tree.isPending && !loadingLate && (tree.error === null || tree.error === undefined)) {
    return <div aria-busy="true" data-testid="tree-pending" />;
  }

  if (tree.error !== null && tree.error !== undefined && tree.nodes.length === 0) {
    return <ErrorAlert error={tree.error} onRetry={tree.refetch} />;
  }

  const showEmpty = emptyState !== undefined && !tree.isPending && tree.nodes.length === 0 && tree.query === '';

  return (
    <>
      {showEmpty && emptyState}
      <TreeEditor
      label={label}
      nodes={nodes}
      levels={tree.levels}
      selectedId={selected}
      onSelect={(id) => {
        setOwn(id);
        onSelect?.(id);
      }}
      query={tree.query}
      onSearch={tree.setQuery}
      showRetired={tree.showRetired}
      onShowRetiredChange={tree.setShowRetired}
      onMove={tree.move}
      onRetire={tree.retire}
      onAddChild={onAddChild}
      hideAddRoot={hideAddRoot}
      canEdit={canEdit}
      busy={tree.isMutating}
      loading={loadingLate}
      footer={slow ? t('treeEditor.updating') : undefined}
      renderPanel={(node, actions, path) => (
        <TreeNodePanel node={node} path={path} levels={tree.levels} actions={actions}>
          {node !== null && renderPanelExtra?.(node)}
        </TreeNodePanel>
      )}
      />
    </>
  );
}
