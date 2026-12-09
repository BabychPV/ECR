using Ecr.Application.Ports;
using Microsoft.Extensions.DependencyInjection;

namespace Ecr.Calculations;

/// <summary>Реєстрація рушія розрахунків.</summary>
public static class DependencyInjection
{
    /// <summary>Додає модулі і резолвери.</summary>
    /// <param name="services">Колекція сервісів.</param>
    /// <param name="limits">
    /// Ліміти прогону з секції <c>Calculations</c> (ФВ-9.8); <c>null</c> — типові.
    /// Зв'язує їх з конфігурацією викликач: ця збірка <c>IConfiguration</c> не знає.
    /// </param>
    /// <remarks>
    /// ⚠ Модуль рівня 2 (скрипти Roslyn) не реєструється й не реєструватиметься,
    /// доки не буде дозволу ІБ (K-1). Його відсутність не має ламати систему —
    /// саме тому <c>ICalculationModule</c> резолвиться як КОЛЕКЦІЯ, а не як
    /// одиничний сервіс: оркестратор питає «хто вміє це порахувати», і
    /// відсутність одного відповідача не робить питання беззмістовним.
    /// </remarks>
    public static IServiceCollection AddEcrCalculations(
        this IServiceCollection services, CalculationLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        // ⚠ Без EnsureValid тут: недійсне значення зупиняє старт через
        // `EcrConfigurationValidation` з ім'ям ключа й змінною оточення, а
        // оркестратор перевіряє ліміти сам, коли його створюють.
        services.AddSingleton(limits ?? new CalculationLimits());

        services.AddScoped<ConstantResolver>();
        services.AddScoped<MethodologyResolver>();
        services.AddScoped<CalculationInputBuilder>();
        services.AddScoped<CalculationOutputWriter>();
        services.AddSingleton<CalendarContext>();

        // ⚠ Порядок: одиничний `ICalculationModule` (публікація, симуляція) — це ОСТАННЯ реєстрація, і нею
        // має лишатися Generic; оркестратор обирає модуль за `CanHandle` з колекції.
        // ✎ MS: рушій скриптів — перед Generic (його `CanHandle` — лише `Engine == Script`); Generic лишається останнім.
        services.AddSingleton<ScriptProgramCache>();
        services.AddScoped<ScriptRunContext>();
        services.AddScoped<ScriptRowSelector>();
        services.AddScoped<Application.Ports.IScriptPreviewRunner, ScriptPreviewRunner>();
        services.AddScoped<ICalculationModule, MonthColumnArgumentsModule>();
        services.AddScoped<ScriptCalculationModule>();
        services.AddScoped<ICalculationModule>(p => p.GetRequiredService<ScriptCalculationModule>());
        services.AddScoped<ICalculationModule, GenericCalculationModule>();
        // ✎ MS: порівняння старого й скриптового шляхів версії (паритет, план §8.4); нічого не пише.
        services.AddScoped<Scripting.Parity.ParityComparer>();
        services.AddScoped<Application.Ports.IScriptParityRunner, ScriptParityRunner>();
        services.AddScoped<Application.Ports.ICalcSubjectEvaluator, CalcSubjectEvaluator>(); // ✎ integ-calc-subject
        services.AddScoped<CalculationOrchestrator>();
        services.AddScoped<ICalculationRunner>(p => p.GetRequiredService<CalculationOrchestrator>());

        return services;
    }
}
