import type { JSX } from 'react';
import { Checkbox, Select, Stack, Text } from '@mantine/core';
import type { RegistryDefinitionDto } from '@/api/types';
import { t } from '@/shared/i18n';
import {
  ParentDeletePolicies,
  compositionIssues,
  isComposition,
  type CompositionDraft,
  type CompositionIssue,
  type ParentDeletePolicy,
} from './composition';

/** The violation text — as a literal, so the catalog guard sees every key. */
function issueText(issue: CompositionIssue): string {
  switch (issue) {
    case 'registries.rc816.issueMoreThanOne':
      return t('registries.rc816.issueMoreThanOne');
    case 'registries.rc816.issueTargetSelf':
      return t('registries.rc816.issueTargetSelf');
    case 'registries.rc816.issueTemporal':
      return t('registries.rc816.issueTemporal');
    case 'registries.rc816.issueNoTarget':
      return t('registries.rc816.issueNoTarget');
  }
}

/** The constructor's new field to the extent that composition concerns it. */
type Draft = CompositionDraft & { readonly dataType: string; readonly lookupRegistryDefId: number | null };

/**
 * The "Part of parent" switch and the parent deletion policy for a NEW `Lookup` field
 * (`FR-8.16`, FEATURE-REGISTRY-TABLES §8.3: "composition is set when the field is created").
 *
 * ⛔ Only for a new field: the server does not change the relation of an existing one
 * (`err.ECR-REG-0422.relationKindImmutable`) — existing entries would suddenly become parts, invisible
 * without a parent. So an existing field's row has no such control at all.
 *
 * ⚠ Violations (a second composition field, the target is the registry itself, a temporal registry) are shown
 * in words before saving; the server decides the save anyway (`RegistryCompositionRules.Validate`).
 */
export function CompositionFieldOptions<T extends Draft>({
  definition,
  draft,
  otherNew,
  canEdit,
  onChange,
}: {
  readonly definition: Pick<RegistryDefinitionDto, 'id' | 'isTemporal' | 'relations'>;
  readonly draft: T;
  readonly otherNew: readonly Draft[];
  readonly canEdit: boolean;
  readonly onChange: (draft: T) => void;
}): JSX.Element | null {
  if (draft.dataType !== 'Lookup') return null;

  const composed = isComposition(draft);
  const issues = compositionIssues(definition, draft, otherNew);

  return (
    <Stack gap="xs" mt="xs" data-rc816-composition>
      <Checkbox
        size="xs"
        label={t('registries.rc816.partOfParent')}
        description={t('registries.rc816.partOfParentHint')}
        disabled={!canEdit}
        checked={composed}
        onChange={(event) =>
          onChange(
            event.currentTarget.checked
              ? { ...draft, relationKind: 'Composition', onParentDelete: draft.onParentDelete ?? 'Restrict' }
              : { ...draft, relationKind: null, onParentDelete: null },
          )
        }
      />
      {composed && (
        <Select
          allowDeselect={false}
          size="xs"
          label={t('registries.rc816.onParentDelete')}
          disabled={!canEdit}
          value={draft.onParentDelete ?? 'Restrict'}
          data={ParentDeletePolicies.map((policy) => ({
            value: policy,
            label: policy === 'Cascade' ? t('registries.rc816.policyCascade') : t('registries.rc816.policyRestrict'),
          }))}
          onChange={(next) => {
            if (next !== null) onChange({ ...draft, onParentDelete: next as ParentDeletePolicy });
          }}
        />
      )}
      {issues.map((issue) => (
        <Text key={issue} size="xs" c="statusError" role="alert">
          {issueText(issue)}
        </Text>
      ))}
    </Stack>
  );
}
