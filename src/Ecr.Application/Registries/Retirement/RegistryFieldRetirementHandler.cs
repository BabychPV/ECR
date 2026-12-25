using System.Globalization;
using System.Text.Json;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;

namespace Ecr.Application.Registries.Retirement;

/// <summary>Who uses a field and whether it can be retired.</summary>
/// <param name="FieldCode">Field.</param>
/// <param name="RetiredAt">When it was retired; <c>null</c> - in use.</param>
/// <param name="EntriesWithValue">Entries that hold a value of it.</param>
/// <param name="DefinitionVersion">Version of the definition: <c>If-Match</c> of retire and bring back.</param>
/// <param name="Uses">What uses the field.</param>
/// <param name="Refusals">Why it cannot be retired; empty - it can.</param>
public sealed record RegistryFieldUsageDto(
    string FieldCode, DateTime? RetiredAt, int EntriesWithValue, int DefinitionVersion,
    IReadOnlyList<UsageItemDto> Uses, IReadOnlyList<RegistryFieldRefusalDto> Refusals);

/// <summary>One reason why a field cannot be retired.</summary>
/// <param name="MessageKey">Key of the text: what, why and what to do next.</param>
/// <param name="Params">Parameters of the text.</param>
public sealed record RegistryFieldRefusalDto(string MessageKey, IReadOnlyDictionary<string, string> Params);

/// <summary>
/// Retires a published field of any registry and brings it back. No value is changed: the field stays in the definition, new
/// entries don't have it. Refused while something that goes on working would read or write nothing: a source mapping, a role, a key,
/// the link of a part to its parent, a current formula, methodology or rule.
/// </summary>
public sealed class RegistryFieldRetirementHandler(
    IRegistryStore registries,
    IRegistryKeyStore keys,
    IRegistryFieldReaderStore readerStore,
    RegistryFieldReaders readers,
    IRegistryBindingLock bindingLock,
    IUnitOfWork uow,
    IAuditWriter audit,
    Security.IAccessDecisionService access,
    ICurrentUser currentUser,
    IClock clock,
    IPublicationOrder? order = null)
{
    /// <summary>Tries when versions keep appearing while the scripts are read.</summary>
    private const int Attempts = 3;

    private sealed class UnreadVersionException : Exception;

    /// <summary>Who uses the field. Right <c>Registry.EditDefinition</c>.</summary>
    /// <param name="code">Registry code.</param>
    /// <param name="fieldCode">Field code.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<RegistryFieldUsageDto> UsageAsync(string code, string fieldCode, CancellationToken ct)
    {
        var (definition, field) = await RequireFieldAsync(code, fieldCode, publishing: false, ct).ConfigureAwait(false);
        var (uses, refusals) = (await InspectAsync(definition, field, new ScriptReadSet(), readScripts: true, ct)
            .ConfigureAwait(false))!.Value;
        var entries = await readerStore.CountEntriesWithValueAsync(field.Id, ct).ConfigureAwait(false);
        return new RegistryFieldUsageDto(field.Code, field.RetiredAt, entries, definition.DefinitionVersion, uses, refusals);
    }

    /// <summary>Retires the field. Rights <c>Registry.EditDefinition</c> and <c>Registry.Publish</c>.</summary>
    /// <param name="code">Registry code.</param>
    /// <param name="fieldCode">Field code.</param>
    /// <param name="reason">Reason for the journal.</param>
    /// <param name="ifMatch"><c>definitionVersion</c> the person saw.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>New version of the definition.</returns>
    public Task<int> RetireAsync(string code, string fieldCode, string reason, string? ifMatch, CancellationToken ct)
        => ChangeAsync(code, fieldCode, retire: true, reason, ifMatch, ct);

    /// <summary>Brings a retired field back; it returns as optional. Rights as <see cref="RetireAsync"/>.</summary>
    /// <param name="code">Registry code.</param>
    /// <param name="fieldCode">Field code.</param>
    /// <param name="reason">Reason for the journal.</param>
    /// <param name="ifMatch"><c>definitionVersion</c> the person saw.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>New version of the definition.</returns>
    public Task<int> BringBackAsync(string code, string fieldCode, string reason, string? ifMatch, CancellationToken ct)
        => ChangeAsync(code, fieldCode, retire: false, reason, ifMatch, ct);

    private async Task<int> ChangeAsync(
        string code, string fieldCode, bool retire, string reason, string? ifMatch, CancellationToken ct)
    {
        SaveRegistryDefinitionHandler.RequireReason(reason);
        var (definition, field) = await RequireFieldAsync(code, fieldCode, publishing: true, ct).ConfigureAwait(false);
        SaveRegistryDefinitionHandler.RequireCurrentVersion(definition, ifMatch);
        var userId = SaveRegistryDefinitionHandler.RequireUser(currentUser);

        // The slow part, reading the scripts, is done before the row of the definition is locked: while it runs nobody waits.
        // Under the lock everything is asked again; a script not read yet means a version appeared meanwhile.
        var known = new ScriptReadSet();
        for (var attempt = 1; ; attempt++)
        {
            if (retire)
            {
                await InspectAsync(definition, field, known, readScripts: true, ct).ConfigureAwait(false);
            }

            try
            {
                await ApplyAsync(definition, field, retire, reason, userId, known, ct).ConfigureAwait(false);
                return definition.DefinitionVersion;
            }
            catch (UnreadVersionException) when (attempt < Attempts)
            {
                // Read it outside the lock and try again.
            }
            catch (UnreadVersionException)
            {
                throw Refused(Refusal("err.ECR-REG-0422.retireChangedWhileChecked", field));
            }
        }
    }

    private Task ApplyAsync(
        RegistryDef definition, RegistryFieldDef field, bool retire, string reason, int userId, ScriptReadSet known,
        CancellationToken ct)
        => uow.ExecuteInTransactionAsync(async innerCt =>
        {
            // Turns with a library publication, before any other lock (the order is at IPublicationOrder).
            if (retire && order is not null)
            {
                await order.EnterRetiredFieldsAsync(innerCt).ConfigureAwait(false);
            }

            // The same order as a save of the definition: the shared lock against archiving, then the row of the definition. A
            // publication that reads this registry takes the row too, so it and this retirement cannot both pass.
            _ = await bindingLock.EnterBindAsync(definition.Id, innerCt).ConfigureAwait(false);
            if (await registries.LockDefinitionIsStaleAsync(definition.Id, definition.DefinitionVersion, innerCt)
                    .ConfigureAwait(false))
            {
                throw SaveRegistryDefinitionHandler.DefinitionChanged(definition);
            }

            // Asked again by a retried transaction: the state is set, not toggled.
            if (retire)
            {
                var (_, refusals) = await InspectAsync(definition, field, known, readScripts: false, innerCt)
                    .ConfigureAwait(false) ?? throw new UnreadVersionException();
                if (refusals.Count > 0)
                {
                    throw Refused(refusals[0]);
                }

                field.Retire(userId, clock.UtcNow);
            }
            else
            {
                field.BringBack();
            }

            definition.BumpDefinitionVersion();
            definition.MarkDefinitionUpdated(userId, clock.UtcNow);

            await audit.WriteStructureChangeAsync(
                new StructureChangeRecord(
                    ChangedAt: clock.UtcNow,
                    TemplateVersionId: 0,
                    EntityType: "cfg.RegistryDef",
                    EntityId: definition.Id,
                    ChangeClass: ChangeClass.Guarded,
                    Operation: retire ? "RetireField" : "BringBackField",
                    OldJson: null,
                    NewJson: JsonSerializer.Serialize(new { field = field.Code, retired = retire }),
                    ChangeReason: reason,
                    ChangedByUserId: userId,
                    CorrelationId: currentUser.CorrelationId),
                innerCt).ConfigureAwait(false);
            await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);
        }, ct);

    private async Task<(RegistryDef Definition, RegistryFieldDef Field)> RequireFieldAsync(
        string code, string fieldCode, bool publishing, CancellationToken ct)
    {
        var profile = await Security.PermissionCheck
            .RequireAsync(access, currentUser, SaveRegistryDefinitionHandler.Permission, ct).ConfigureAwait(false);
        if (publishing)
        {
            await Security.PermissionCheck
                .RequireAsync(access, currentUser, PublishRegistryDefinitionHandler.Permission, ct).ConfigureAwait(false);
        }

        var definition = await registries.FindDefinitionAsync(code, ct).ConfigureAwait(false)
            ?? throw SaveRegistryDefinitionHandler.RegistryNotFound(code);
        RegistryAccess.EnsureNotDenied(profile, definition.Id, code);
        Permits.Groups.PermitGroupRegistryGuard.RequireNotManaged(definition.Code);

        var field = definition.Fields.FirstOrDefault(f => string.Equals(f.Code, fieldCode, StringComparison.OrdinalIgnoreCase))
            ?? throw new NotFoundException(
                "ECR-REG-0404",
                $"Registry {definition.Code} has no field {fieldCode}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-REG-0404.fieldCode",
                    ["registryCode"] = definition.Code,
                    ["fieldCode"] = fieldCode,
                });
        return (definition, field);
    }

    /// <summary>What uses the field, and which of it refuses a retirement - the same answer for the screen and for the action.</summary>
    private async Task<(IReadOnlyList<UsageItemDto> Uses, IReadOnlyList<RegistryFieldRefusalDto> Refusals)?> InspectAsync(
        RegistryDef definition, RegistryFieldDef field, ScriptReadSet known, bool readScripts, CancellationToken ct)
    {
        var uses = new List<UsageItemDto>();
        var refusals = new List<RegistryFieldRefusalDto>();

        var mappings = (await registries.ListFieldMappingsAsync(definition.Id, ct).ConfigureAwait(false))
            .Where(m => m.IsActive && m.RegistryFieldDefId == field.Id).ToList();
        foreach (var mapping in mappings)
        {
            uses.Add(new UsageItemDto(
                UsageKinds.FieldMap, mapping.FieldMapId.ToString(CultureInfo.InvariantCulture),
                mapping.SourceCode + "." + mapping.SourceField, null));
        }

        if (mappings.Count > 0)
        {
            refusals.Add(Refusal("err.ECR-REG-0422.retireMapped", field, ("source", mappings[0].SourceCode)));
        }

        if (field.SystemRole is { } role)
        {
            refusals.Add(Refusal("err.ECR-REG-0422.retireRole", field, ("role", role)));
        }

        if (readerStore.ProgramWriterKey(definition.SystemRole, field.Code) is { } program)
        {
            refusals.Add(Refusal(program, field));
        }

        var active = await keys.ListActiveKeysAsync(definition.Id, ct).ConfigureAwait(false);
        foreach (var key in active.Where(k => k.Fields.Any(f => f.RegistryFieldDefId == field.Id)))
        {
            uses.Add(new UsageItemDto(
                UsageKinds.RegistryField, key.Id.ToString(CultureInfo.InvariantCulture), definition.Code + "." + key.Code,
                "/admin/registries/" + definition.Code + "/definition"));
            refusals.Add(Refusal("err.ECR-REG-0422.retireKey", field, ("key", key.Code)));
        }

        if (field.IsKey && refusals.All(r => r.MessageKey != "err.ECR-REG-0422.retireKey"))
        {
            refusals.Add(Refusal("err.ECR-REG-0422.retireKey", field, ("key", field.Code)));
        }

        if (field.RelationKind == RegistryRelationKind.Composition)
        {
            refusals.Add(Refusal("err.ECR-REG-0422.retireComposition", field));
        }

        var definitions = (await registries.ListDefinitionsAsync(ct).ConfigureAwait(false)).ToDictionary(d => d.Id);
        var reading = await readers.TryFindAsync(definition, field, definitions, known, readScripts, ct).ConfigureAwait(false);
        if (reading is null)
        {
            return null;
        }

        uses.AddRange(reading.Select(r => r.Use));

        // A report keeps the column of a retired field, empty for new entries: it is named, it does not refuse.
        uses.AddRange(await readerStore.ListReportDatasetUsesAsync(definition.Code, field.Code, ct).ConfigureAwait(false));
        foreach (var (cannotTell, messageKey) in new[]
                 {
                     (false, "err.ECR-REG-0422.retireRead"), (true, "err.ECR-REG-0422.retireCannotTell"),
                 })
        {
            var same = reading.Where(r => r.CannotTell == cannotTell).ToList();
            if (same.Count > 0)
            {
                refusals.Add(Refusal(
                    messageKey, field,
                    ("reader", same[0].Use.Label), ("count", same.Count.ToString(CultureInfo.InvariantCulture))));
            }
        }

        return (uses, refusals);
    }

    private static RegistryFieldRefusalDto Refusal(
        string messageKey, RegistryFieldDef field, params (string Name, string Value)[] parameters)
    {
        var all = parameters.ToDictionary(p => p.Name, p => p.Value, StringComparer.Ordinal);
        all["fieldCode"] = field.Code;
        return new RegistryFieldRefusalDto(messageKey, all);
    }

    private static BusinessRuleException Refused(RegistryFieldRefusalDto refusal)
    {
        var details = refusal.Params.ToDictionary(p => p.Key, p => (object?)p.Value, StringComparer.Ordinal);
        details["messageKey"] = refusal.MessageKey;
        return new BusinessRuleException("ECR-REG-0422", $"Field {refusal.Params["fieldCode"]} cannot be retired.", details);
    }
}
