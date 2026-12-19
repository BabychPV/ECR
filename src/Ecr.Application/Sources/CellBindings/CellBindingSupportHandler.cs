// src/Ecr.Application/Sources/CellBindings/CellBindingSupportHandler.cs
using Ecr.Application.Common;
using Ecr.Application.Integration;
using Ecr.Application.Ports;
using Ecr.Application.Security;

namespace Ecr.Application.Sources.CellBindings;

/// <summary>
/// ✎ integ-pi-binding-next AC-1: чи можна прив'язувати комірки таблиці до PI — і якщо ні, чому (ключ каталогу).
/// </summary>
/// <param name="Bindable">Прив'язка можлива: вкладка «PI» і діалог пропонують дію.</param>
/// <param name="ReasonKey">Ключ пояснення, коли не можна (<c>piBinding.routedTable</c>); <c>null</c> — можна.</param>
/// <param name="Table">Код таблиці — підстановка <c>{table}</c> пояснення.</param>
public sealed record CellBindingSupportDto(bool Bindable, string? ReasonKey, string Table);

/// <summary>
/// ✎ integ-pi-binding-next AC-1: та сама перевірка, якою відмовляє запис (<c>CreateCellBindingsHandler.RefuseRoutedTable</c>,
/// Q-17), — до того, як людина заповнила форму. Таблиця з маршрутизацією місяців (річна розкладка: <c>MonthsInColumns</c> чи
/// <c>PerPeriodInstance</c> версії <c>YearWithMonthColumns</c>) — <c>Bindable = false</c>. Рішення бере роутер за розкладкою
/// версії, а не код шаблону: клієнт нічого не вгадує. Право <c>Integration.View</c> або <c>Integration.Manage</c>.
/// </summary>
/// <param name="store">Сховище прив'язок (таблиця).</param>
/// <param name="monthRouter">Маршрутизація місяців Q-17.</param>
/// <param name="access">Рішення доступу.</param>
/// <param name="currentUser">Поточний користувач.</param>
public sealed class CellBindingSupportHandler(
    ICellSourceBindingStore store, IMonthColumnRouter monthRouter, IAccessDecisionService access, ICurrentUser currentUser)
{
    /// <summary>Ключ пояснення: таблиця маршрутизує місяці (Q-17), прив'язка поки не підтримується.</summary>
    public const string RoutedTableReasonKey = "piBinding.routedTable";

    /// <summary>Підтримка прив'язки для таблиці; таблиці немає — 404 <c>ECR-INT-0405</c>.</summary>
    /// <param name="tableDefId">Таблиця шаблону.</param>
    /// <param name="ct">Скасування.</param>
    public async Task<CellBindingSupportDto> GetAsync(int tableDefId, CancellationToken ct)
    {
        await PermissionCheck
            .RequireAnyAsync(access, currentUser, [ListDataSourcesHandler.Permission, SaveDataSourceHandler.Permission], ct)
            .ConfigureAwait(false);

        var table = await CellBindingSupport.RequireTableAsync(store, tableDefId, ct).ConfigureAwait(false);
        var routed = IsRouted(monthRouter, table);

        return new CellBindingSupportDto(!routed, routed ? RoutedTableReasonKey : null, table.Code);
    }

    /// <summary>Правило, спільне з відмовою запису: роутер увімкнено і таблиця під маршрутизацією.</summary>
    /// <param name="monthRouter">Роутер.</param>
    /// <param name="table">Таблиця.</param>
    internal static bool IsRouted(IMonthColumnRouter monthRouter, Domain.Entities.Configuration.TableDef table)
        => monthRouter is { Enabled: true } && monthRouter.AppliesToTable(table);
}
