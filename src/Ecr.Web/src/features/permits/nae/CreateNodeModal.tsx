import { useMemo, useState, type JSX } from 'react';
import { Modal, Select } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import { queryKeys } from '@/api/queryKeys';
import type { components } from '@/api/schema';
import { toTreeLevels } from '@/features/registries/tree/treeAdapter';
import { getRegistryHierarchy } from '@/features/registries/tree/treeApi';
import { t } from '@/shared/i18n';
import { childLevelsFor, type TreeLevel, type TreeNode } from '@/shared/ui/TreeEditor';
import { NodeAttributesForm } from './NodeAttributesForm';

export interface CreateNodeModalProps {
  readonly registryCode: string;
  readonly registryId: number;
  /** The record code is issued by the system (`CodeMode = Auto`). */
  readonly codeAutomatic: boolean;
  readonly fields: readonly components['schemas']['RegistryFieldDto'][];
  /** Where the node is added; `null` - the dialog is closed. */
  readonly draft: { readonly parent: TreeNode | null; readonly level: TreeLevel } | null;
  readonly onClose: () => void;
  readonly onCreated: (id: number) => void;
  /** Go to the node that holds the NAE number (the dialog is closed by the page meanwhile). */
  readonly onOpenNode?: ((id: number) => void) | undefined;
}

/**
 * New node dialog. ⚠ The page pulls it through `React.lazy()`: Mantine `Modal` and the form fields load as a separate
 * chunk when the person first presses "Add child" (budget `D-132`).
 *
 * The type of the new node (level) - a choice among the levels allowed under this parent (level order, level nesting in itself);
 * the form under it shows only the fields of the chosen type.
 */
export function CreateNodeModal({
  registryCode,
  registryId,
  codeAutomatic,
  fields,
  draft,
  onClose,
  onCreated,
  onOpenNode,
}: CreateNodeModalProps): JSX.Element {
  const hierarchy = useQuery({
    queryKey: queryKeys.registries.hierarchy(registryCode),
    queryFn: () => getRegistryHierarchy(registryCode),
    enabled: draft !== null,
  });
  const [chosen, setChosen] = useState<string | null>(null);

  const options = useMemo(() => {
    if (draft === null) return [];
    const all = toTreeLevels(hierarchy.data?.levels ?? []);
    const allowed = childLevelsFor(all, draft.parent?.levelCode ?? null);

    return allowed.some((level) => level.code === draft.level.code) ? allowed : [draft.level, ...allowed];
  }, [draft, hierarchy.data]);

  const level = draft === null ? null : (options.find((item) => item.code === (chosen ?? draft.level.code)) ?? draft.level);

  // ⛔ Any closing (X, Esc, "Cancel", jump to the number holder) resets the chosen type: otherwise the next "Add child"
  // would open with the previous type, not with the type the parent offers.
  const close = (): void => {
    setChosen(null);
    onClose();
  };

  return (
    <Modal
      opened={draft !== null}
      onClose={close}
      title={t('permits.nae.form.newNode')}
      size="lg"
    >
      {draft !== null && level !== null && (
        <>
          {options.length > 1 && (
            <Select
              allowDeselect={false}
              mb="sm"
              label={t('permits.nae.form.nodeType')}
              description={t('permits.nae.form.nodeTypeHint')}
              data={options.map((item) => ({ value: item.code, label: item.name }))}
              value={level.code}
              onChange={(next) => { if (next !== null) setChosen(next); }}
              data-nae-node-type=""
            />
          )}
          <NodeAttributesForm
            registryCode={registryCode}
            registryId={registryId}
            codeAutomatic={codeAutomatic}
            fields={fields}
            target={{ mode: 'create', parent: draft.parent, level }}
            parentPath={draft.parent === null ? [] : [draft.parent]}
            readOnly={false}
            onSaved={(id) => {
              setChosen(null);
              onCreated(id);
            }}
            onCancel={close}
            onOpenNode={
              onOpenNode === undefined
                ? undefined
                : (id) => {
                    setChosen(null);
                    onOpenNode(id);
                  }
            }
          />
        </>
      )}
    </Modal>
  );
}
