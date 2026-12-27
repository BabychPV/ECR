using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Ecr.Domain.Enums;
using Ecr.Expressions.Evaluation;

namespace Ecr.Calculations;

/// <summary>
/// Накопичує трейс обчислення згідно з <see cref="TraceLevel"/>.
/// </summary>
/// <remarks>
/// Політика зберігання — «нічого не затирається» (ЗБР-1), тому обсяг керується
/// **тим, що пишемо**, а не строком: записане живе назавжди, непотрібне просто
/// не пишеться (ЗБР-3). Повний трейс кожного кроку кожної методології кожного
/// періоду перевищив би обсяг самих даних.
/// <para>
/// ✎ HSE301 A3b (FEATURE-HSE301-VIEW §7.1): крок ВИДИМОЇ формули пишеться на
/// будь-якому рівні, крім <c>Off</c>, — інакше на типовому <c>ErrorsOnly</c> «Чому
/// це число?» не мало б що показати саме для тих чисел, які методолог виніс на
/// екран. Невидимі кроки — як і раніше, лише на <c>Full</c>.
/// </para>
/// </remarks>
public sealed class TraceRecorder(TraceLevel level)
{
    private readonly List<TraceStep> _steps = [];
    private long? _substance;

    // B66: ВИХОДИ без результату через помилку рахуються на БУДЬ-ЯКОМУ рівні, навіть Off: із них оркестратор пише
    // проблему рядка StepError. Лише коди виходів (без входів і значень) — рядок без помилок не платить нічим.
    private HashSet<string>? _failedOutputs;

    // The same with the errors, for TakeOver: which of them belong to an output is asked only when two passes over a row are joined.
    private List<(string Output, string Error)>? _failures;

    /// <summary>Code of the step of an output that does not apply to the row; its expression is the code of the output.</summary>
    internal const string OutputNotApplicable = "OutputNotApplicable";

    /// <summary>Рівень деталізації.</summary>
    public TraceLevel Level { get; } = level;

    /// <summary>Речовина, до якої належать наступні кроки; <c>null</c> — рівень рядка.</summary>
    /// <param name="substanceEntryId">Речовина прогону.</param>
    /// <remarks>
    /// ⚠ Речовина — частина адреси кроку (FEATURE-HSE301-VIEW §7.1): за нею крок
    /// <c>tons[SO2]</c> знаходить свій результат, а не результат першої речовини рядка.
    /// </remarks>
    public void EnterSubstance(long? substanceEntryId) => _substance = substanceEntryId;

    /// <summary>Чи буде записано успішний крок формули з такою видимістю.</summary>
    /// <param name="visible">Формула видима (<c>IsVisible</c>).</param>
    /// <remarks>
    /// Модуль питає ДО того, як збирати входи кроку: обчислювати їх для кроку, який
    /// не запишеться, означало б платити рушієм за те, що ніхто не прочитає.
    /// </remarks>
    public bool Records(bool visible)
        => Level == TraceLevel.Full || (visible && Level != TraceLevel.Off);

    /// <summary>Чи буде записано крок, що завершився помилкою.</summary>
    public bool RecordsFailures => Level != TraceLevel.Off;

    /// <summary>Записує успішний крок, якщо рівень це передбачає.</summary>
    /// <param name="code">Код кроку — зазвичай код формули або виходу.</param>
    /// <param name="expression">Вираз як його бачив рушій.</param>
    /// <param name="value">Значення кроку.</param>
    /// <param name="visible">Формула видима — крок пишеться й на <c>ErrorsOnly</c>.</param>
    /// <param name="detail">Одиниця й входи кроку для <c>TraceJson</c> v1.</param>
    /// <param name="source">Бібліотека, чия це формула (HSE301 L); <c>null</c> — своя версія.</param>
    public void Step(
        string code,
        string? expression,
        decimal? value,
        bool visible = false,
        TraceDetail? detail = null,
        TraceSource? source = null)
    {
        // ⛔ Off не пише НІЧОГО — навіть у пам'ять. Накопичити «про всяк
        // випадок» і не зберегти означало б платити пам'яттю воркера за те,
        // що ніхто не прочитає; а на річному перерахунку це мільйони кроків.
        if (!Records(visible))
        {
            return;
        }

        _steps.Add(new TraceStep(
            _steps.Count + 1, code, expression, value, null, Detail: detail, SubstanceEntryId: _substance, Source: source));
    }

    /// <summary>Записує крок, що завершився помилкою.</summary>
    /// <param name="code">Код кроку.</param>
    /// <param name="expression">Вираз.</param>
    /// <param name="error">Код помилки-значення (<c>#DIV/0</c>, <c>#UNIT</c>).</param>
    /// <param name="detail">Входи кроку — з якими значеннями він не порахувався.</param>
    /// <param name="source">Бібліотека, чия це формула (HSE301 L); <c>null</c> — своя версія.</param>
    /// <remarks>
    /// ⚠ Помилковий крок пишеться і на <c>ErrorsOnly</c>, і на <c>Full</c>:
    /// саме заради нього рівень <c>ErrorsOnly</c> і є типовим. Число, яке не
    /// порахувалося, без запису неможливо ні пояснити, ні відтворити.
    /// </remarks>
    public void Failed(
        string code, string? expression, string error, TraceDetail? detail = null, TraceSource? source = null)
    {
        if (!RecordsFailures)
        {
            return;
        }

        _steps.Add(new TraceStep(
            _steps.Count + 1, code, expression, null, error, Detail: detail, SubstanceEntryId: _substance, Source: source));
    }

    /// <summary>Код «немає значення»: не помилка (B66), а відсутній вхід — це MissingInputs.</summary>
    public const string NoValueError = "#NULL";

    /// <summary>
    /// B66: вихід методики (не проміжне значення) лишився без результату через помилку — облік на БУДЬ-ЯКОМУ рівні трейсу.
    /// </summary>
    /// <param name="outputCode">Код виходу.</param>
    /// <param name="error">Код помилки; <c>#NULL</c> не рахується (бракує входу — MissingInputs).</param>
    /// <remarks>
    /// ⛔ Саме виходи, а не будь-який невдалий крок (F13 координатора 15.11): бібліотеки (<c>LibraryRun.EvaluateRow</c>/
    /// <c>EvaluateSubstance</c>) обчислюють УСІ свої формули, навіть не імпортовані, а гілка <c>IF</c> може мати помилку,
    /// яка в результат не йде. Облік «будь-якого кроку» давав би StepError рядку з повним результатом. Вихід без
    /// результату — це рівно «нуль або неповний результат», а його код помилки — той, що дійшов до виходу.
    /// Каскад «формула → однойменний вихід → наступна формула» лічильник не завищує: рахуються лише виходи, за кодом
    /// (повтор по речовинах — один).
    /// </remarks>
    public void OutputFailed(string outputCode, string error)
    {
        if (string.Equals(error, NoValueError, StringComparison.Ordinal))
        {
            return;
        }

        if (!string.Equals(error, ArgumentErrorCode, StringComparison.Ordinal))
        {
            AllFailuresAreMissingArgument = false;
        }

        _failures ??= [];
        if (!_failures.Contains((outputCode, error)))
        {
            _failures.Add((outputCode, error));
        }

        _failedOutputs ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (_failedOutputs.Add(outputCode) && FirstFailure is null)
        {
            FirstFailure = (outputCode, error);
        }
    }

    /// <summary>Код помилки «аргументу немає» (<c>ExpressionErrors.ArgumentNotFound</c>).</summary>
    private const string ArgumentErrorCode = "#ARG";

    /// <summary>
    /// ✎ b26 land-stationary-arg: усі невдалі виходи прогону впали саме з <c>#ARG</c> («аргументу немає») — тоді, коли рядок
    /// ще й названий у MissingInputs, StepError лише повторює ту саму причину (немає входів, дія одна: заповнити комірки).
    /// </summary>
    public bool AllFailuresAreMissingArgument { get; private set; } = true;

    /// <summary>B66: перший вихід без результату через помилку і її код; <c>null</c> — таких немає.</summary>
    public (string Code, string Error)? FirstFailure { get; private set; }

    /// <summary>B66: скільки РІЗНИХ виходів (за кодом) лишилось без результату через помилку.</summary>
    public int FailedStepCount => _failedOutputs?.Count ?? 0;

    /// <summary>Записує крок, значення якого замасковане в нуль.</summary>
    /// <param name="code">Код кроку — зазвичай код виходу.</param>
    /// <param name="expression">Вираз.</param>
    /// <param name="value">Значення, яке пішло в результат.</param>
    /// <param name="reason">Причина маскування.</param>
    /// <remarks>
    /// ⛔ Пишеться на БУДЬ-ЯКОМУ рівні, крім <c>Off</c> — навіть на
    /// <c>ErrorsOnly</c>, де кроки зі значеннями не пишуться. Це не виняток,
    /// а весь зміст <c>H-24d-1</c>: число не змінюється, змінюється **тиша**.
    /// Замаскований нуль, якого не видно на типовому рівні трейсу, — це
    /// рівно та тиша, яку ми прибираємо.
    /// </remarks>
    public void Masked(string code, string? expression, decimal? value, MaskedZeroReason reason)
    {
        if (Level == TraceLevel.Off)
        {
            return;
        }

        _steps.Add(new TraceStep(_steps.Count + 1, code, expression, value, null, reason, SubstanceEntryId: _substance));
    }

    /// <summary>Takes over the steps and the failed outputs of another pass over the same row.</summary>
    /// <param name="other">The other pass.</param>
    /// <param name="belongs">Which codes, of a step or of an output. A step that says an output does not apply belongs to that output.</param>
    internal void TakeOver(TraceRecorder other, Func<string, bool> belongs)
    {
        foreach (var step in other._steps.Where(s => belongs(s.Code == OutputNotApplicable ? s.Expression ?? s.Code : s.Code)))
        {
            _steps.Add(step with { Order = _steps.Count + 1 });
        }

        foreach (var (output, error) in (other._failures ?? []).Where(f => belongs(f.Output)))
        {
            OutputFailed(output, error);
        }
    }

    /// <summary>Зібрані кроки.</summary>
    public IReadOnlyList<TraceStep> Steps => _steps;
}

/// <summary>Крок трейсу.</summary>
/// <param name="Order">Порядок кроку.</param>
/// <param name="Code">Код кроку.</param>
/// <param name="Expression">Вираз.</param>
/// <param name="Value">Значення.</param>
/// <param name="Error">Код помилки-значення.</param>
/// <param name="Masked">Чому значення стало нулем (<c>H-24d-1</c>).</param>
/// <param name="Detail">Одиниця й входи кроку; <c>null</c> — крок без виразу (маскування виходу).</param>
/// <param name="SubstanceEntryId">Речовина кроку; <c>null</c> — рівень рядка.</param>
/// <param name="Source">
/// Бібліотека, чия формула рахувалася (HSE301 L); <c>null</c> — формула своєї версії.
/// ⚠ Окремим полем, а не кваліфікованим кодом: <c>StepCode</c> — <c>nvarchar(64)</c>, і
/// «Common@910.Common_WtCi_Methane» туди не вміщається.
/// </param>
public sealed record TraceStep(
    int Order,
    string Code,
    string? Expression,
    decimal? Value,
    string? Error,
    MaskedZeroReason Masked = MaskedZeroReason.None,
    TraceDetail? Detail = null,
    long? SubstanceEntryId = null,
    TraceSource? Source = null)
{
    /// <summary>Крок у схемі <c>TraceJson</c> v1 (FEATURE-HSE301-VIEW §7.2).</summary>
    public string ToJson() => TraceJson.Write(this);
}

/// <summary>Звідки формула кроку: імпортована методологія і її версія (HSE301 L).</summary>
/// <param name="Methodology">Код методології-бібліотеки.</param>
/// <param name="VersionId">Версія бібліотеки, чинна на бізнес-дату прогону.</param>
public sealed record TraceSource(string Methodology, int VersionId);

/// <summary>Те, що крок знає понад значення: одиницю результату й входи.</summary>
/// <param name="UnitCode">Код одиниці результату; <c>null</c> — формула одиниці не оголошує.</param>
/// <param name="Inputs">Входи в порядку першого входження у вираз.</param>
/// <param name="Miss">Registry search the error of the step comes from; <c>null</c> - none.</param>
/// <param name="Reads">What the step read from other tables; <c>null</c> - nothing.</param>
/// <param name="ReadsLeftOut">The step read more than its record keeps.</param>
/// <param name="Depends">What the value rests on; <c>null</c> - a step of plain inputs, which stand in <paramref name="Inputs"/>.</param>
/// <param name="Registries">Registries the value rests on; <c>null</c> - the module does not record them.</param>
public sealed record TraceDetail(
    string? UnitCode, IReadOnlyList<TraceInput> Inputs, RegistryMiss? Miss = null, IReadOnlyList<TraceTableRead>? Reads = null,
    bool ReadsLeftOut = false, TraceDependencies? Depends = null, TraceRegistries? Registries = null);

/// <summary>The registries the value of a step rests on.</summary>
/// <param name="Codes">Their codes; <c>null</c> - not all of them are known.</param>
public sealed record TraceRegistries(IReadOnlyList<string>? Codes);

/// <summary>What the value of a step rests on.</summary>
/// <param name="Tables">Tables with their columns; <c>null</c> - not all of it can be named.</param>
public sealed record TraceDependencies(IReadOnlyList<TraceDependency>? Tables);

/// <summary>A table the value of a step rests on.</summary>
/// <param name="TableInstanceId">Table of the document.</param>
/// <param name="Columns">Codes of its columns; empty - only its rows.</param>
public sealed record TraceDependency(long TableInstanceId, IReadOnlyList<string> Columns);

/// <summary>One read of another table, however many rows it went over. Codes only: names and rights are asked when a person reads it.</summary>
/// <param name="Tables">Tables of the document: that of the single row, or all the read went over.</param>
/// <param name="Columns">Codes of the columns the value is made of; empty - rows were counted.</param>
/// <param name="Conditions">Codes of the columns that decided which rows count.</param>
/// <param name="Rows">Rows that counted, empty cells too.</param>
/// <param name="RowKey">The row, when there was one.</param>
/// <param name="Value">What the formula got, as text; <c>null</c> - nothing, or several different values (<see cref="Times"/>).</param>
/// <param name="UnitCode">Unit of a single cell.</param>
/// <param name="Times">More than one - the read was repeated and gave different answers.</param>
public sealed record TraceTableRead(
    IReadOnlyList<long> Tables, IReadOnlyList<string> Columns, IReadOnlyList<string> Conditions, int Rows, string? RowKey, string? Value,
    string? UnitCode, int Times = 1);

/// <summary>Один вхід кроку — значення з того самого контексту, що рахував формулу.</summary>
/// <param name="Kind">Вид входу.</param>
/// <param name="Code">Код; для періоду — властивість (<c>Hours</c>).</param>
/// <param name="Value">Значення текстом (інваріантна культура); <c>null</c> — порожньо.</param>
/// <param name="UnitCode">Код одиниці; <c>null</c> — невідома чи безрозмірна.</param>
/// <param name="Cell">Адреса комірки — лише для <c>@Arg</c>.</param>
/// <param name="SubstanceEntryId">Речовина, для якої резолвилася константа.</param>
/// <param name="PeriodOffset">Зсув періоду; ненульовий лише для <c>[Period-1].X</c>.</param>
/// <param name="ShownOnly">
/// The step reads it only by month (<c>row.X[m]</c>). The step shows it; it takes no row of the stored inputs
/// of the run, which would grow by one per row and month.
/// </param>
public sealed record TraceInput(
    TraceInputKind Kind,
    string Code,
    string? Value,
    string? UnitCode,
    TraceCell? Cell = null,
    long? SubstanceEntryId = null,
    int PeriodOffset = 0,
    bool ShownOnly = false);

/// <summary>Комірка, з якої прийшов аргумент.</summary>
/// <param name="TableInstanceId">Таблиця документа.</param>
/// <param name="RowKey">Ключ рядка; <c>null</c> — рівень таблиці.</param>
/// <param name="Column">Код колонки — він же ім'я аргументу.</param>
public sealed record TraceCell(long TableInstanceId, string? RowKey, string Column);

/// <summary>Запис кроку в схемі <c>TraceJson</c> v1 (FEATURE-HSE301-VIEW §7.2).</summary>
/// <remarks>
/// ⚠ Числа — РЯДКАМИ в інваріантній культурі, а не JSON-числами: <c>decimal(34,16)</c>
/// не вміщається в <c>double</c>, яким JSON-число читає більшість клієнтів, і пояснення
/// показало б інше число, ніж лежить у результаті.
/// </remarks>
public static class TraceJson
{
    /// <summary>Версія схеми.</summary>
    public const int Version = 1;

    private static readonly JsonWriterOptions Options = new()
    {
        // Вираз містить лапки й апострофи (`'kg'`): стандартний кодувальник перетворив би
        // їх на `'`, і вираз у БД перестав би читатися очима. JSON лишається
        // коректним — екрануються лише обов'язкові символи.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>Серіалізує крок.</summary>
    /// <param name="step">Крок трейсу.</param>
    /// <returns>JSON схеми v1.</returns>
    public static string Write(TraceStep step)
    {
        ArgumentNullException.ThrowIfNull(step);

        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer, Options))
        {
            json.WriteStartObject();
            json.WriteNumber("v", Version);
            json.WriteString("expr", step.Expression);
            json.WriteString("result", Format(step.Value));
            json.WriteString("unit", step.Detail?.UnitCode);
            json.WriteString("masked", step.Masked == MaskedZeroReason.None ? null : step.Masked.ToString());
            json.WriteString("error", step.Error);

            // ⚠ HSE301 L: лише для кроку бібліотечної формули — крок своєї версії лишається
            // побайтно тим самим, що до кроку.
            if (step.Source is { } source)
            {
                json.WriteStartObject("source");
                json.WriteString("methodology", source.Methodology);
                json.WriteNumber("versionId", source.VersionId);
                json.WriteEndObject();
            }

            // Only in the step of such an error: every other step stays byte for byte as it was.
            if (step.Detail?.Miss is { } miss)
            {
                json.WriteStartObject("miss");
                json.WriteString("registry", miss.RegistryCode);
                json.WriteString("value", miss.KeyText());
                json.WriteEndObject();
            }

            json.WriteStartArray("inputs");
            foreach (var input in step.Detail?.Inputs ?? [])
            {
                WriteInput(json, input);
            }

            json.WriteEndArray();
            WriteReads(json, step.Detail);
            json.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    /// <summary>Число в інваріантній культурі.</summary>
    /// <param name="value">Число; <c>null</c> — немає.</param>
    public static string? Format(decimal? value)
        => value?.ToString(CultureInfo.InvariantCulture);

    // What a step says beyond its plain inputs.
    private static void WriteReads(Utf8JsonWriter json, TraceDetail? detail)
    {
        if (detail?.Reads is { Count: > 0 } reads)
        {
            json.WriteStartArray("reads");
            foreach (var read in reads)
            {
                json.WriteStartObject();
                json.WriteStartArray("tables");
                foreach (var table in read.Tables)
                {
                    json.WriteNumberValue(table);
                }

                json.WriteEndArray();
                WriteCodes(json, "columns", read.Columns);
                WriteCodes(json, "conditions", read.Conditions);
                json.WriteNumber("rows", read.Rows);
                json.WriteString("row", read.RowKey);
                json.WriteString("value", read.Value);
                json.WriteString("unit", read.UnitCode);
                json.WriteNumber("times", read.Times);
                json.WriteEndObject();
            }

            json.WriteEndArray();
        }

        if (detail is { ReadsLeftOut: true })
        {
            json.WriteBoolean("readsLeftOut", true);
        }

        if (detail?.Depends is { } depends)
        {
            WriteDependencies(json, depends);
        }

        if (detail?.Registries is { } registries)
        {
            // Also when there are none: a step without this part was recorded before, and nothing is known of it.
            if (registries.Codes is { } codes)
            {
                WriteCodes(json, "registries", codes);
            }
            else
            {
                json.WriteNull("registries");
            }
        }
    }

    private static void WriteDependencies(Utf8JsonWriter json, TraceDependencies depends)
    {
        if (depends.Tables is not { } tables)
        {
            json.WriteNull("depends");
            return;
        }

        json.WriteStartArray("depends");
        foreach (var table in tables)
        {
            json.WriteStartObject();
            json.WriteNumber("table", table.TableInstanceId);
            WriteCodes(json, "columns", table.Columns);
            json.WriteEndObject();
        }

        json.WriteEndArray();
    }

    private static void WriteCodes(Utf8JsonWriter json, string name, IReadOnlyList<string> codes)
    {
        json.WriteStartArray(name);
        foreach (var code in codes)
        {
            json.WriteStringValue(code);
        }

        json.WriteEndArray();
    }

    private static void WriteInput(Utf8JsonWriter json, TraceInput input)
    {
        json.WriteStartObject();
        json.WriteString("kind", input.Kind switch
        {
            TraceInputKind.Argument => "arg",
            TraceInputKind.Constant => "const",
            TraceInputKind.Formula => "formula",
            _ => "period",
        });

        // Для періоду схема називає поле `prop`: це властивість календаря, а не код.
        json.WriteString(input.Kind == TraceInputKind.Period ? "prop" : "code", input.Code);
        json.WriteString("value", input.Value);

        if (input.Kind != TraceInputKind.Period)
        {
            json.WriteString("unit", input.UnitCode);
        }

        if (input.PeriodOffset != 0)
        {
            json.WriteNumber("offset", input.PeriodOffset);
        }

        if (input.SubstanceEntryId is { } substance)
        {
            json.WriteNumber("substance", substance);
        }

        if (input.Cell is { } cell)
        {
            json.WriteStartObject("cell");
            json.WriteNumber("tableInstanceId", cell.TableInstanceId);
            json.WriteString("row", cell.RowKey);
            json.WriteString("column", cell.Column);
            json.WriteEndObject();
        }

        if (input.ShownOnly)
        {
            json.WriteBoolean("shownOnly", true);
        }

        json.WriteEndObject();
    }
}
