import { Suspense, useRef, useState, type JSX } from 'react';
import { Button, Group, Stack, Text } from '@mantine/core';
import { EcrApiError } from '@/api/client';
import { useRegistryDefinition } from '@/features/registries/rc812/data';
import { useRegistryTree } from '@/features/registries/tree/useRegistryTree';
import { SystemRegistryRole, systemRegistryCode, useSystemRegistryCodes } from '@/features/registries/systemRegistryCodes';
import { RegistryTreeEditor } from '@/features/registries/tree/RegistryTreeEditor';
import { t } from '@/shared/i18n';
import { can, useSession } from '@/shared/session/useSession';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { PageHeader } from '@/shared/ui/PageHeader';
import type { TreeLevel, TreeNode, TreeNodeId } from '@/shared/ui/TreeEditor';
import { useUrlState } from '@/shared/ui/useUrlState';
import { useMayWritePermits } from '../list/permitListRights';
import { PermitsSubnav } from '../shell/PermitsSubnav';
import { NaeEmptyState, NaeSeedRootsButton } from './NaeEmptyState';
import { useSplitTop } from './useSplitTop';
import { WhereUsed } from './WhereUsed';
import './naeStructure.css';
import { lazyPart } from '@/shared/ui/lazyPart';

/*
 * ⚠ The attributes form and the new node dialog - as separate chunks (`D-132`): Mantine `Modal`, fields and localized input
 * are not needed until the person has selected a node or pressed "Add child". The route chunk is under budget.
 */
const NodeAttributesForm = lazyPart(async () => ({
  default: (await import('./NodeAttributesForm')).NodeAttributesForm,
}));
const NodeLifecycleActions = lazyPart(async () => ({
  default: (await import('./NodeLifecycleActions')).NodeLifecycleActions,
}));
const AfImportPanel = lazyPart(async () => ({
  default: (await import('./AfImportPanel')).AfImportPanel,
}));
const AddRegionModal = lazyPart(async () => ({
  default: (await import('./AddRegionModal')).AddRegionModal,
}));
const NaeExcelImportPanel = lazyPart(async () => ({
  default: (await import('./NaeExcelImportPanel')).NaeExcelImportPanel,
}));
const CreateNodeModal = lazyPart(async () => ({
  default: (await import('./CreateNodeModal')).CreateNodeModal,
}));

interface Draft {
  readonly parent: TreeNode | null;
  readonly level: TreeLevel;
}

/**
 * NAE structure (`/admin/permits/nae`, NAE plan N2): the tree region › district › site › equipment › NAE on the left, the node
 * panel on the right - details, attributes (form) and "Where used".
 *
 * ⛔ Right: reading - `Registry.View` (route); adding, moving, retiring and saving attributes - only with
 * `Registry.EditData` and outside simulation (`useMayWritePermits`: the same right as for permits). Without it the
 * tree, search and panel remain, but there are no buttons (hidden, not disabled). The client does not see the `Write` grant on the registry:
 * the server will refuse with `403`, and the refusal is shown as a notification.
 *
 * ⚠ The selected node lives in the address (`?node=<id>`): a page refresh and links return to the same node.
 */
export function NaeStructurePage(): JSX.Element | null {
  // ⚠ `?registry=<code>` replaces the structure registry (code format only): this way e2e works on its own registry, not on
  // the shared NAE tree, which on the stand is created only by loading from AF. Without the parameter — the registry of the `nae.tree` role
  // (✎ no-hardcode-templates PR9b: the code is given by the server, not the client code).
  const [registryParam] = useUrlState('registry');
  const systemCodes = useSystemRegistryCodes();
  const naeRegistryCode = systemRegistryCode(systemCodes.data, SystemRegistryRole.NaeTree);
  const registryCode = registryParam !== null && /^[A-Za-z0-9_]{1,64}$/.test(registryParam) ? registryParam : naeRegistryCode;
  if (registryCode === null) {
    return systemCodes.error === null ? null : <ErrorAlert error={systemCodes.error} onRetry={() => void systemCodes.refetch()} />;
  }

  return <NaeStructureView registryCode={registryCode} isSystemTree={registryCode === naeRegistryCode} />;
}

function NaeStructureView({ registryCode, isSystemTree }: { readonly registryCode: string; readonly isSystemTree: boolean }): JSX.Element {
  const canEdit = useMayWritePermits();
  const definition = useRegistryDefinition(registryCode);
  const [nodeParam, setNodeParam] = useUrlState('node');
  const [draft, setDraft] = useState<Draft | null>(null);
  const [importOpen, setImportOpen] = useState(false);
  const [addRegionOpen, setAddRegionOpen] = useState(false);
  const [excelOpen, setExcelOpen] = useState(false);
  const session = useSession();
  // ⛔ Loading from AF creates the registry and nodes: the server requires `Registry.EditDefinition` AND `Registry.EditData`.
  const canImport = canEdit && can(session.data, 'Registry.EditDefinition');
  // The registry does not exist yet (the first load from AF creates it): the definition answers 404.
  const notProvisioned = definition.error instanceof EcrApiError && definition.error.problem.status === 404;

  // Nodes without AF (root, regions from the registry, Excel): always EditData; if the call must CREATE the NAE_TREE registry (it
  // does not exist yet) - also EditDefinition + Publish (server: NaeTreeManualHandler). Without them - the "to the administrator" hint.
  const canManual = canEdit && (!notProvisioned || (canImport && can(session.data, 'Registry.Publish')));
  const emptyState = <NaeEmptyState canManual={canManual} />;
  // The tree is empty (or the registry does not exist yet): only then the panel has "Create regions from registries". The same request as in the editor.
  const tree = useRegistryTree(registryCode);
  const treeEmpty = notProvisioned || (!tree.isPending && tree.nodes.length === 0 && tree.query === '');

  const splitRef = useRef<HTMLDivElement>(null);
  useSplitTop(splitRef);

  const selected: TreeNodeId | null = nodeParam === null || nodeParam === '' ? null : Number(nodeParam);
  const registry = definition.data;
  // ⚠ The NAE_TREE record code is technical: the business code is the NaeCode field. Until the definition has arrived, we treat the code as technical.
  const codeAutomatic = registry === undefined || registry.codeMode === 'Auto';

  return (
    <Stack gap="md" data-nae-page="">
      <PageHeader title={t('permits.nae.title')} description={t('permits.nae.description')} />
      <PermitsSubnav current="nae" />
      <Text size="sm" c="dimmed" data-nae-source="">
        {t('permits.nae.sourceNote')}
      </Text>
      {!canEdit && (
        <Text size="sm" c="dimmed" data-nae-readonly="">
          {t('permits.nae.readOnly')}
        </Text>
      )}

      {(canImport || canManual) && (
        <Group gap="xs" data-nae-import-bar="">
          {canManual && (
            <Button size="xs" onClick={() => setAddRegionOpen(true)} data-nae-add-region-open="">
              {t('permits.nae.manual.addRegion')}
            </Button>
          )}
          {canManual && (
            <Button
              variant="default"
              size="xs"
              onClick={() => setExcelOpen((open) => !open)}
              aria-expanded={excelOpen}
              data-nae-excel-open=""
            >
              {t('permits.nae.manual.excel.open')}
            </Button>
          )}
          {canImport && (
            <Button variant="default" size="xs" onClick={() => setImportOpen((open) => !open)} aria-expanded={importOpen}>
              {t('permits.nae.import.open')}
            </Button>
          )}
          {canManual && treeEmpty && <NaeSeedRootsButton />}
        </Group>
      )}
      {canImport && importOpen && (
        <Suspense fallback={null}>
          <AfImportPanel registryCode={registryCode} onClose={() => setImportOpen(false)} />
        </Suspense>
      )}
      {canManual && excelOpen && (
        <Suspense fallback={null}>
          <NaeExcelImportPanel onClose={() => setExcelOpen(false)} />
        </Suspense>
      )}
      {addRegionOpen && (
        <Suspense fallback={null}>
          <AddRegionModal
            opened
            onClose={() => setAddRegionOpen(false)}
            onAdded={(nodeId) => {
              setAddRegionOpen(false);
              setNodeParam(String(nodeId));
            }}
          />
        </Suspense>
      )}

      {notProvisioned ? (
        canManual ? (
          emptyState
        ) : (
          <Text size="sm" role="status" data-nae-not-provisioned="">
            {t('permits.nae.import.hintAskAdmin')}
          </Text>
        )
      ) : (
        definition.error !== null &&
        definition.error !== undefined && <ErrorAlert error={definition.error} onRetry={() => void definition.refetch()} />
      )}
      {!notProvisioned && <div className="nae-split" ref={splitRef} data-nae-split="">
      <RegistryTreeEditor
        registryCode={registryCode}
        label={t('permits.nae.treeLabel')}
        canEdit={canEdit}
        hideEntryCode={codeAutomatic}
        emptyState={canEdit ? emptyState : undefined}
        hideAddRoot={isSystemTree}
        selectedId={selected}
        onSelect={(id) => setNodeParam(id === null ? null : String(id))}
        onAddChild={
          canEdit && registry !== undefined ? (parent, level) => setDraft({ parent, level }) : undefined
        }
        renderPanelExtra={(node) => (
          <div className="nae-panel-extra">
            {/* Closed node ("Retired" toggle): restore or finally delete an unused one (human 04.11). */}
            {canEdit && node.retired === true && (
              <Suspense fallback={null}>
                <NodeLifecycleActions
                  key={`life-${String(node.id)}`}
                  registryCode={registryCode}
                  node={node}
                  onPurged={() => setNodeParam(null)}
                />
              </Suspense>
            )}
            {registry !== undefined && (
              <Suspense fallback={null}>
                <NodeAttributesForm
                  key={String(node.id)}
                  registryCode={registryCode}
                  registryId={registry.id}
                  codeAutomatic={codeAutomatic}
                  fields={registry.fields}
                  target={{ mode: 'edit', node }}
                  readOnly={!canEdit || node.retired === true}
                  onSaved={() => undefined}
                  onOpenNode={(id) => setNodeParam(String(id))}
                />
              </Suspense>
            )}
            <WhereUsed key={`used-${String(node.id)}`} registryCode={registryCode} entryId={Number(node.id)} />
          </div>
        )}
      />
      </div>}

      {draft !== null && registry !== undefined && (
        <Suspense fallback={null}>
          <CreateNodeModal
            registryCode={registryCode}
            registryId={registry.id}
            codeAutomatic={codeAutomatic}
            fields={registry.fields}
            draft={draft}
            onClose={() => setDraft(null)}
            onOpenNode={(id) => {
              setDraft(null);
              setNodeParam(String(id));
            }}
            onCreated={(id) => {
              setDraft(null);
              setNodeParam(String(id));
            }}
          />
        </Suspense>
      )}
    </Stack>
  );
}
