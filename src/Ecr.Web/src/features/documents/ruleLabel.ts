/**
 * Label of the "Rule" column of the remarks panel (A2-04).
 *
 * ⚠ The server returns the Check finding code as `REL-<relation code>`, and the template version clone appends to the relation
 * code `_v<new version id>` (the relation code is globally unique, `TemplateVersionStore.ClonedRelationCode`).
 * The operator saw `REL-CHK_TOT_v5` — a service prefix and a version number, neither of which exists in the template
 * they configured. We show the relation code without both; the full code stays in the tooltip.
 *
 * Codes of other rules (`cfg.ValidationRule`, `ECR-…`) — as is: their `_vN` suffix, if any, was set by the author.
 */
export function ruleLabel(ruleCode: string): string {
  if (!ruleCode.startsWith('REL-')) return ruleCode;

  const relation = ruleCode.slice('REL-'.length).replace(/_v\d+$/, '');
  return relation.length > 0 ? relation : ruleCode;
}
