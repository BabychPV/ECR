# integ-permit-field-roles — permit fields are found by configured role, not by literal code

Статус: briefed (21.12, handoff/next → інший ПК; спершу план ≤ 1 стор. у #1449)
Пріоритет: P2
Після: #1446 (05-rpt-views.sql); токен міграції після self-heal 3.3
Клас: L
Гілка: lane/integ-permit-field-roles
Рішення людини 21.12: перміти лишаються в довідниках, власних таблиць не робимо; «Так віддай іншому клоду» (ролі полів замість зашитих назв).
Правило: for any permit type, whatever its codes and field names, the application and the report views find a header field (number, issue date, actual end, …) by a role set in the type's configuration; a missing role is reported, never a silent empty value.

Sites on origin/main:
- `src/Ecr.Infrastructure/Persistence/Sql/05-rpt-views.sql`: `rpt.v_Permit` (:2750-2766), `rpt.fn_PermitWindows` (:2785-2816), `rpt.v_PermitAirSource` (:2851-2893, type code 'AIR' and column codes), `rpt.v_PermitAirSourceSubstance` (:2896-2917).
- `src/Ecr.Application/Permits/`: PermitHeaderFields, PermitInput, PermitReader, EndPermitHandler, Bindings/PermitResolver, AirLimits/* (AirLimitsImportHandler, AirLimitsImportTarget, AirLimitsReferenceReader, GetAirLimitsPermitHandler).
- Existing place for the setting: `cfg.PermitFieldMeta` (one row per field of a permit type).

Limits: no move of permit data out of the registries; the output columns of the rpt views stay the same (SSRS reports read them); no edits to applied migrations.

| AC | Що | Доказ | SHA |
|---|---|---|---|
| AC-1 | inventory of every literal permit type/field code in src (file:line), split into behaviour / seed / provisioning; each behaviour site moved to roles or explained | list | |
| AC-2 | role is set in the permit type editor (UiString en/ru/kz) and validated on publish: one field per role, right data type, required roles present | API + UI test | |
| AC-U | a second permit type created in the test with different field codes gives the same correct result in the app and in all four rpt objects; red before | test | |
| AC-P | view/function read count and time before/after with 1 and 1000 permits; no growth per permit | numbers | |
| AC-D | migration backfills roles for existing types; rows of all four rpt objects identical before/after (author: synthetic DB; coordinator: copy of live); upgrade ×2 gives 0 changes the second time | test + copy | |
| AC-0 | on a copy of live, permit reports unchanged and the roles visible in the type editor (coordinator) | copy | |
