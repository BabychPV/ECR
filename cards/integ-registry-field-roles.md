# integ-registry-field-roles — substance, NAE and facility fields are found by configured role, not by literal code

Статус: planned (людина 22.12: так, після integ-permit-field-roles)
Пріоритет: P2
Після: integ-permit-field-roles (same views in `05-rpt-views.sql`; same guard); needs its own migration token
Клас: L
Гілка: lane/integ-registry-field-roles
Знайшов: inventory of `integ-permit-field-roles` (AC-1, Q3), 21.12.

**Defect.** Three field codes are written in code. Rename the field, or use a registry with other codes, and the lookup misses it:

| Code | Belongs to | Sites | What happens today if the code differs |
|---|---|---|---|
| `SUBSTANCE_CODE` | substance registry (customer data) | `src/Ecr.Infrastructure/Persistence/MethodologyStore.cs:399,776`; `src/Ecr.Infrastructure/Persistence/VersionSourceReader.cs:270`; `src/Ecr.Application/Permits/AirLimits/AirLimitsSchema.cs:67`, used in `AirLimitsData.cs:252,278`; `05-rpt-views.sql:2915` | methodologies silently fall back to the entry code, or find no substance registry at all; the air import throws «Registry … has no field …»; `rpt.v_PermitAirSourceSubstance.SubstanceCode` is NULL |
| `NaeCode` | NAE tree (created by the system) | `src/Ecr.Application/Registries/Hierarchy/RegistryHierarchyHandlers.cs:360` (own literal, checked on ANY hierarchical registry); `src/Ecr.Application/Registries/Nae/NaeTreeSchema.cs:43` and its users; `05-rpt-views.sql:2889`; client `src/Ecr.Web/src/features/permits/nae/nodeAttributes.ts:26` | the hierarchy shows no NAE code; `NaeCode` in both air views is NULL |
| `Facility` | document header field of a template (customer data) | `src/Ecr.Application/Permits/Bindings/PermitBindingFacility.cs:17`, used in `PermitBindingValidator.cs:101-107` and `PermitPlanBuilder.cs:150,158` | selecting a permit by facility is refused with `bindingFacilityFieldMissing`, although the template has such a field under another code |

Правило: for any substance registry, NAE tree and document template, whatever their field codes, the application and the report views find the field by a role set in configuration; a missing role is reported, never a silent fallback or an empty value.

Proposed storage: a nullable `Role` on `cfg.RegistryFieldDef` (one field per role in a registry) and on `cfg.HeaderFieldDef` (one per template version). `cfg.PermitFieldMeta` can't hold them: its row belongs to a permit type.

Limits: values and field codes are not renamed; output columns of the rpt views stay the same; no edits to applied migrations. `NaeCode` stays as the code the system uses when it CREATES the tree.

| AC | Що | Доказ | SHA |
|---|---|---|---|
| AC-1 | inventory of every literal in the three groups (file:line), split into behaviour / creation / tests; each behaviour site moved to a role or explained | list | |
| AC-2 | the role is set in the registry editor and in the template header editor (UiString en/ru/kz) and validated: one field per role, right data type | API + UI test | |
| AC-U | a second substance registry, a second hierarchical registry and a second template, created in the test with other field codes, give the same result in methodologies, air import, permit binding and both air views; red before | test | |
| AC-P | `GetSubstanceCodesAsync` and the views: query count and reads before/after with 1 and 1000 substances; no growth per entry | numbers | |
| AC-D | the migration backfills the roles; calculation results and rows of both air views are identical before/after (author: synthetic DB; coordinator: copy of live); the second upgrade gives 0 changes | test + copy | |
| AC-R | a registry or template without the role: the user sees what is missing; no fallback to the entry code without a message | test | |

Two points to decide when the card is briefed (my default in brackets):
- Today a substance without the field uses its entry code as the substance code. Keep that? [Yes, but only when the registry has no field with the role, and with a consistency finding, so that existing results don't change.]
- The backfill has to use the three literal codes once, as in card 4. [Same approach: one migration, one allow-list entry.]

