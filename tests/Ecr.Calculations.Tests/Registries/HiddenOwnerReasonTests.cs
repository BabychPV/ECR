// tests/Ecr.Calculations.Tests/Registries/HiddenOwnerReasonTests.cs
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Application.Registries;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Expressions;
using Ecr.Expressions.Evaluation;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Calculations.Tests.Registries;

/// <summary>
/// F400, portion 1: the rows of an owner that is hidden in the month (a draft, ended, not in force yet) give a reason in a sum instead of a
/// silent 0 - and with the switch off every function answers as it always did.
/// </summary>
/// <remarks>Invented registries: owners with parts, and parts of parts (a permit, its variants, the components of a variant).</remarks>
public sealed class HiddenOwnerReasonTests
{
    internal const int Owners = 1, Variants = 2, Parts = 3, Things = 4;
    private const int VariantOwner = 21, PartVariant = 31, PartThing = 32, PartAmount = 33;
    internal const long InForce = 100, Draft = 101, EndedBefore = 102, EndedInside = 103, NotYet = 104, OfEndedOwner = 105, SwitchedOff = 106;
    private const long InsideOfDraft = 107, InsideOfEnded = 108, InsideOfInside = 109, NeverTogether = 110, StartedAfterOwner = 111, OnlyVariant = 112;
    private const long WithoutVariants = 17, AllHidden = 16, HiddenThing = 203;
    private const long KnownThing = 201, OtherThing = 202;

    internal static readonly DateOnly MonthStart = new(2099, 6, 1);
    internal static readonly DateOnly MonthEnd = new(2099, 6, 30);

    private static readonly long[] AllOwners = [InForce, Draft, EndedBefore, EndedInside, NotYet, OfEndedOwner, SwitchedOff,
        InsideOfDraft, InsideOfEnded, InsideOfInside, NeverTogether, StartedAfterOwner, OnlyVariant];

    private static readonly string[] Filters =
    [
        "ROW.VARIANT = @Owner", "@Owner = ROW.VARIANT", "ROW.VARIANT = @Owner AND ROW.THING = 201", "ROW.THING = 299 AND ROW.VARIANT = @Owner",
        "ROW.VARIANT = @Owner OR ROW.THING = 299", "ROW.THING = 201", "ROW.AMOUNT > 1000",
        "ROW.VARIANT.OWNER = 11", "ROW.VARIANT.OWNER = 10 AND ROW.THING = 299", "ROW.THING = 203", "NOT (ROW.VARIANT = @Owner)",
    ];

    private static readonly string[] Valued = ["REGSUM", "REGAVG", "REGMIN", "REGMAX"];

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Requirement", "F400-1")]
    [InlineData(Draft, RegistryMissCause.Draft, "V101")]
    [InlineData(SwitchedOff, RegistryMissCause.Draft, "V106")]
    [InlineData(EndedBefore, RegistryMissCause.Ended, "V102")]
    [InlineData(NotYet, RegistryMissCause.NotYet, "V104")]
    // The variant is in force, the owner above it is not: the owner is named.
    [InlineData(OfEndedOwner, RegistryMissCause.Ended, "O11")]
    // The variant ended inside the month, but its owner was not in force on any day of it.
    [InlineData(InsideOfDraft, RegistryMissCause.Draft, "O12")]
    [InlineData(InsideOfEnded, RegistryMissCause.Ended, "O11")]
    // Each was in force on some days, never both.
    [InlineData(NeverTogether, RegistryMissCause.Ended, "V110")]
    // The variant is in force at the end of the month since the 20th; its owner had ended on the 15th.
    [InlineData(StartedAfterOwner, RegistryMissCause.Ended, "O15")]
    public void A_permit_not_in_force_on_any_day_gives_a_reason(long owner, RegistryMissCause cause, string named)
    {
        var (value, notes) = Ask(Sum, owner, on: true);

        Assert.Equal(ExpressionErrors.NotAvailable, value.ErrorCode);
        Assert.Equal(cause, value.Miss!.Cause);
        Assert.Equal(named, value.Miss.KeyText());
        Assert.Empty(notes);
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Requirement", "F400-1")]
    [InlineData(EndedInside)]
    [InlineData(InsideOfInside)]
    public void A_permit_that_ended_on_the_15th_keeps_the_number_with_a_note(long owner)
    {
        var (value, notes) = Ask(Sum, owner, on: true);

        Assert.Equal(0m, value.AsNumber());
        Assert.Equal([RegistryNote.PartOfMonth], notes);
    }

    /// <summary>With <c>registry as of</c> the day of the row decides: an owner that is not in force on it is hidden, whatever the rest of the month.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Requirement", "F400-1")]
    public void On_the_date_of_a_row_the_owner_is_hidden_as_a_whole()
    {
        var reasons = Reasons(on: true);

        var value = Eval(Sum, EndedInside, reasons.OfDay(Source().Build(MonthEnd)));

        Assert.Equal(RegistryMissCause.Ended, value.Miss?.Cause);
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Requirement", "F400-1")]
    [InlineData("REGCOUNT('PART', ROW.VARIANT = @Owner)", 0)]
    [InlineData("REGAVG('PART', ROW.VARIANT = @Owner, ROW.AMOUNT)", null)]
    [InlineData("REGMIN('PART', ROW.VARIANT = @Owner, ROW.AMOUNT)", null)]
    [InlineData("REGMAX('PART', ROW.VARIANT = @Owner, ROW.AMOUNT)", null)]
    public void A_count_keeps_its_zero(string expression, int? expected)
    {
        var (value, notes) = Ask(expression, EndedBefore, on: true);

        Assert.False(value.IsError);
        Assert.Equal((decimal?)expected, value.AsNumber());
        Assert.Equal([RegistryNote.Ended], notes);
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Requirement", "F400-1")]
    // Nothing chosen.
    [InlineData(Sum, null, RegistryNote.NotChosen)]
    // The variant is in force, the component is not in it; the first condition finds no row at all, the owner is the second one.
    [InlineData("REGSUM('PART', ROW.VARIANT = @Owner AND ROW.THING = 202, ROW.AMOUNT)", InForce, RegistryNote.NoRow)]
    [InlineData("REGSUM('PART', ROW.THING = 299 AND ROW.VARIANT = @Owner, ROW.AMOUNT)", InForce, RegistryNote.NoRow)]
    // The condition does not name the owner: hidden rows cannot be told from absent ones.
    [InlineData("REGSUM('PART', ROW.THING = 299, ROW.AMOUNT)", InForce, RegistryNote.Unclear)]
    // Under NOT the rows of the owner are the ones that are not asked for.
    [InlineData("REGSUM('PART', NOT (ROW.VARIANT = @Owner) AND ROW.THING = 299, ROW.AMOUNT)", EndedBefore, RegistryNote.Unclear)]
    // Two steps: the owner is in force, but some of its variants are not, and they may be the ones; an owner without variants has no rows.
    [InlineData("REGSUM('PART', ROW.VARIANT.OWNER = 10 AND ROW.THING = 299, ROW.AMOUNT)", InForce, RegistryNote.Unclear)]
    [InlineData("REGSUM('PART', ROW.VARIANT.OWNER = 17, ROW.AMOUNT)", InForce, RegistryNote.NoRow)]
    [InlineData("REGSUM('PART', ROW.VARIANT.OWNER = 13, ROW.AMOUNT)", InForce, RegistryNote.PartOfMonth)]
    // A link that is no owner, to an entry in force: whether a hidden row points to it is not known.
    [InlineData("REGSUM('PART', ROW.THING = 202, ROW.AMOUNT)", InForce, RegistryNote.Unclear)]
    public void What_is_not_a_hidden_owner_keeps_0_with_a_note(string expression, long? owner, RegistryNote note)
    {
        var (value, notes) = Ask(expression, owner, on: true);

        Assert.Equal(0m, value.AsNumber());
        Assert.Equal([note], notes);
    }

    /// <summary>What hides the rows is found under <c>OR</c>, two steps away and behind a link that is no owner.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Requirement", "F400-1")]
    [InlineData("REGSUM('PART', ROW.VARIANT = @Owner OR ROW.AMOUNT > 1000, ROW.AMOUNT)", RegistryMissCause.Ended, "V102")]
    [InlineData("REGSUM('PART', ROW.VARIANT.OWNER = 11, ROW.AMOUNT)", RegistryMissCause.Ended, "O11")]
    [InlineData("REGSUM('PART', 12 = ROW.VARIANT.OWNER AND ROW.THING = 201, ROW.AMOUNT)", RegistryMissCause.Draft, "O12")]
    // The owner is in force, everything between it and the rows is not.
    [InlineData("REGSUM('PART', ROW.VARIANT.OWNER = 16, ROW.AMOUNT)", RegistryMissCause.Ended, "V112")]
    [InlineData("REGSUM('PART', ROW.THING = 203, ROW.AMOUNT)", RegistryMissCause.Draft, "GONE")]
    public void The_hidden_owner_is_found_however_the_condition_names_it(string expression, RegistryMissCause cause, string named)
    {
        var (value, notes) = Ask(expression, EndedBefore, on: true);

        Assert.Equal((cause, named), (value.Miss?.Cause, value.Miss?.KeyText()));
        Assert.Empty(notes);
        Assert.Equal(0m, Ask(expression, EndedBefore, on: false).Value.AsNumber());
    }

    /// <summary>
    /// Only the permits that count for the answer matter, and only from the month in which they change: one row with a history does not take the
    /// reasons of the others.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Requirement", "F400-1")]
    [InlineData(Sum, null, "R1", 6, "R1", false)]
    [InlineData(Sum, null, "R1", 6, "R2", true)]
    [InlineData(Sum, null, "R1", 7, "R1", true)]
    [InlineData(Sum, 6, null, 6, "R2", false)]
    [InlineData(Sum, 7, null, 6, "R2", true)]
    // What the named formula read is not seen here: any permit of the document may be the one.
    [InlineData("REGSUM('PART', ROW.VARIANT = !OWNER, ROW.AMOUNT)", null, "R1", 6, "R2", false)]
    [InlineData("REGSUM('PART', ROW.VARIANT = !OWNER, ROW.AMOUNT)", null, "R1", 7, "R2", true)]
    // Written in the formula: no permit of the document is the one.
    [InlineData("REGSUM('PART', ROW.VARIANT = 102, ROW.AMOUNT)", null, "R1", 6, "R2", true)]
    public void A_history_of_another_row_or_a_later_month_takes_no_reason(
        string expression, int? headerFrom, string? rowWithHistory, int rowFrom, string row, bool reason)
    {
        var rows = new Dictionary<(int, string), DateOnly>();
        if (rowWithHistory is not null)
        {
            rows[(5, rowWithHistory)] = new DateOnly(2099, rowFrom, 16);
        }

        var reasons = Reasons(on: true, new PermitHistoryStarts(headerFrom is { } month ? new DateOnly(2099, month, 16) : null, rows));
        reasons.Next(5, row);
        var value = Eval(expression, EndedBefore, reasons.OfMonth(Source().Build(MonthEnd)));

        Assert.Equal(reason ? RegistryMissCause.Ended : null, value.Miss?.Cause);
        Assert.Equal(reason ? [] : [RegistryNote.HistoryNotRead], reasons.TakeNew());
    }

    /// <summary>The cell keeps the first permit of a history: what counts in this month is not known, so nothing is claimed.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Requirement", "F400-1")]
    public void A_permit_with_a_history_never_gives_a_reason()
    {
        var reasons = Reasons(on: true, new PermitHistoryStarts(new DateOnly(2099, 5, 16), new Dictionary<(int, string), DateOnly>()));

        var value = Eval(Sum, EndedBefore, reasons.OfMonth(Source().Build(MonthEnd)));

        Assert.Equal(0m, value.AsNumber());
        Assert.Equal(RegistryNote.HistoryNotRead, Assert.Single(reasons.TakeNew()));
        Assert.Empty(reasons.TakeNew());
    }

    /// <summary>The switch is off: every function over every owner answers exactly as without a listener, spends as much of the budget and reads nothing more.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Requirement", "F400-1")]
    public void With_the_switch_off_every_function_answers_as_today()
    {
        var asked = Filters
            .SelectMany(f => Valued.Select(name => $"{name}('PART', {f}, ROW.AMOUNT)")
                .Concat([$"REGCOUNT('PART', {f})", $"REGONE('PART', {f})", $"REGSUM('PART', {f}, ROW.AMOUNT) + 1"]))
            .Concat(["REGFIELD(@Owner, 'OWNER')", "REGFIND('VARIANT', 'V102')", "REGFIND('VARIANT', 'V100')", "REGFIND('THING', 'NONE')"])
            .ToList();
        var plain = Source().Build(MonthEnd);

        foreach (var expression in asked)
        {
            foreach (var owner in AllOwners.Select(o => (long?)o).Append(null))
            {
                var listened = Reasons(on: false).OfMonth(plain);
                var today = Measured(expression, owner, plain);
                var off = Measured(expression, owner, listened);

                Assert.True(today == off, $"{expression}, owner {owner}: {today} became {off}");
            }
        }
    }

    /// <summary>Formulas of cells take the snapshot as it is: nobody listens, so nothing changes in any position of the switch.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Requirement", "F400-1")]
    public void Cell_formulas_keep_their_answers()
    {
        var snapshot = Source().Build(MonthEnd);

        Assert.Null(snapshot.Reasons);
        Assert.All(AllOwners, o => Assert.False(Eval(Sum, o, snapshot).IsError));
        Assert.Equal(0m, Eval(Sum, EndedBefore, snapshot).AsNumber());
        Assert.Equal(7m, Eval(Sum, InForce, snapshot).AsNumber());
    }

    /// <summary>A number that is there is never touched.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Requirement", "F400-1")]
    public void An_owner_in_force_gives_its_number_and_no_note()
    {
        var (value, notes) = Ask(Sum, InForce, on: true);

        Assert.Equal(7m, value.AsNumber());
        Assert.Empty(notes);
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Requirement", "F400-1")]
    [InlineData("IfAbsent(REGSUM('PART', ROW.VARIANT = @Owner, ROW.AMOUNT), 5)", EndedBefore, "5")]
    [InlineData("IfAbsent(REGSUM('PART', ROW.VARIANT = @Owner, ROW.AMOUNT) * 2 + 1, 5)", EndedBefore, "5")]
    [InlineData("IfAbsent(REGSUM('PART', ROW.VARIANT = @Owner, ROW.AMOUNT), 5)", InForce, "7")]
    // Mistakes to correct go on: a name that is not in the list, two rows, a broken link, a division by zero.
    [InlineData("IfAbsent(REGFIND('THING', 'NONE'), 5)", InForce, "#N/A")]
    [InlineData("IfAbsent(REGONE('PART', ROW.VARIANT = @Owner), 5)", InForce, "#MULTI")]
    [InlineData("IfAbsent(REGONE('PART', ROW.AMOUNT > 1000), 5)", InForce, "#N/A")]
    [InlineData("IfAbsent(REGFIELD(@Owner, 'OWNER'), 5)", EndedBefore, "#REF")]
    [InlineData("IfAbsent(1 / 0, 5)", InForce, "#DIV/0")]
    public void IfAbsent_decides_by_the_cause(string expression, long owner, string expected)
    {
        var (value, _) = Ask(expression, owner, on: true);

        Assert.Equal(expected, value.ErrorCode ?? value.AsNumber()?.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    /// <summary>An owner the search has not read is read only with the switch on: a read leaves a step and a missing input behind.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Requirement", "F400-1")]
    public void An_owner_that_was_not_read_stays_unread_with_the_switch_off()
    {
        const string LaterOwner = "REGSUM('PART', ROW.THING = 299 AND ROW.VARIANT = @Owner, ROW.AMOUNT)";
        var reasons = Reasons(on: false);
        var context = new Context(EndedBefore, reasons.OfMonth(Source().Build(MonthEnd)));

        Assert.Equal(0m, Evaluate(LaterOwner, context).AsNumber());

        Assert.Equal(0, context.ArgumentsRead);
        Assert.Equal(RegistryNote.Unclear, Assert.Single(reasons.TakeNew()));
        Assert.Equal(RegistryMissCause.Ended, Ask(LaterOwner, EndedBefore, on: true).Value.Miss?.Cause);
    }

    /// <summary>The number of notes is that of the causes, not of the rows.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Requirement", "F400-1")]
    public void One_note_stands_for_all_rows_of_a_table()
    {
        var notes = Enumerable.Range(1, 1000)
            .Select(i => new HiddenOwnerNote(new RejectedRow(5, i, $"R{i}", 1, 70), RegistryNote.Ended))
            .Append(new HiddenOwnerNote(new RejectedRow(5, 3, "R3", 1, 71), RegistryNote.Ended))
            .Append(new HiddenOwnerNote(new RejectedRow(5, 9, "R9", 1, 70), RegistryNote.NotChosen))
            .Reverse();

        var stored = HiddenOwnerNote.PerTable(notes).Select(n => n.ToStore()).ToList();

        Assert.Equal(["Ended", "NotChosen"], stored.Select(s => s.StepCode));
        Assert.Equal([1000, 1], stored.Select(s => s.AffectedCount));
        Assert.Equal(["R1", "R9"], stored.Select(s => s.RowKey));
        Assert.All(stored, s => Assert.Equal(ICalculationIssueStore.RegistryNote, s.Kind));
    }

    internal const string Sum = "REGSUM('PART', ROW.VARIANT = @Owner, ROW.AMOUNT)";

    internal static HiddenOwnerReasons Reasons(bool on, PermitHistoryStarts? histories = null)
        => new(new HiddenOwnerRules(on, histories ?? PermitHistoryStarts.None), MonthStart, MonthEnd);

    private static (ExpressionValue Value, IReadOnlyList<RegistryNote> Notes) Ask(string expression, long? owner, bool on)
    {
        var reasons = Reasons(on);
        var value = Eval(expression, owner, reasons.OfMonth(Source().Build(MonthEnd)));
        return (value, reasons.TakeNew());
    }

    private static ExpressionValue Eval(string expression, long? owner, IRegistrySnapshot snapshot)
        => Evaluate(expression, new Context(owner, snapshot));

    private static string Measured(string expression, long? owner, IRegistrySnapshot snapshot)
    {
        var context = new Context(owner, snapshot) { Budget = new EvaluationBudget(100_000) };
        var value = Evaluate(expression, context);
        return $"{value.Type} {value.Value as decimal?} {value.ErrorCode} for {context.Budget.Spent}, arguments read {context.ArgumentsRead}";
    }

    private static ExpressionValue Evaluate(string expression, IEvaluationContext context)
    {
        var parsed = new Ecr.Expressions.Parsing.Parser().Parse(expression, ExpressionDialect.Methodology);
        Assert.True(parsed.IsSuccess, expression);
        return new Evaluator(new Ecr.Expressions.Functions.FunctionRegistry()).Evaluate(parsed.Expression!.Root, context, ExpressionDialect.Methodology);
    }

    internal static RegistrySnapshotSource Source()
    {
        var variants = Def(Variants, "VARIANT");
        variants.AddField(Field(Variants, VariantOwner, "OWNER", CellDataType.Lookup, Owners, owns: true));
        var parts = Def(Parts, "PART");
        parts.AddField(Field(Parts, PartVariant, "VARIANT", CellDataType.Lookup, Variants, owns: true));
        parts.AddField(Field(Parts, PartThing, "THING", CellDataType.Lookup, Things));
        parts.AddField(Field(Parts, PartAmount, "AMOUNT", CellDataType.Decimal, null));

        List<RegistryEntry> entries =
        [
            Entry(10, Owners, "O10"), Entry(11, Owners, "O11", to: new(2099, 5, 14)), Entry(12, Owners, "O12", active: false),
            Entry(13, Owners, "O13", to: new(2099, 6, 20)), Entry(14, Owners, "O14", from: new(2099, 6, 10), to: new(2099, 6, 20)),
            Entry(InsideOfDraft, Variants, "V107", to: new(2099, 6, 15)), Entry(InsideOfEnded, Variants, "V108", to: new(2099, 6, 15)),
            Entry(InsideOfInside, Variants, "V109", to: new(2099, 6, 15)), Entry(NeverTogether, Variants, "V110", to: new(2099, 6, 5)),
            Entry(InForce, Variants, "V100"), Entry(Draft, Variants, "V101", active: false),
            Entry(EndedBefore, Variants, "V102", to: new(2099, 5, 14)), Entry(EndedInside, Variants, "V103", to: new(2099, 6, 15)),
            Entry(NotYet, Variants, "V104", from: new(2099, 7, 1)), Entry(OfEndedOwner, Variants, "V105"),
            Entry(SwitchedOff, Variants, "V106", to: new(2099, 6, 15), active: false),
            Entry(15, Owners, "O15", to: new(2099, 6, 15)), Entry(AllHidden, Owners, "O16"), Entry(WithoutVariants, Owners, "O17"),
            Entry(StartedAfterOwner, Variants, "V111", from: new(2099, 6, 20)), Entry(OnlyVariant, Variants, "V112", to: new(2099, 5, 14)),
            Entry(HiddenThing, Things, "GONE", active: false),
            Entry(KnownThing, Things, "KNOWN"), Entry(OtherThing, Things, "OTHER"),
        ];
        List<RegistrySnapshotValue> values = [.. AllOwners.Select(v => Link(v, VariantOwner, v switch
        {
            OfEndedOwner or InsideOfEnded => 11,
            InsideOfDraft => 12,
            InsideOfInside => 13,
            NeverTogether => 14,
            StartedAfterOwner => 15,
            OnlyVariant => AllHidden,
            _ => 10,
        }))];
        var id = 1000L;
        foreach (var variant in AllOwners)
        {
            foreach (var amount in new[] { 3m, 4m })
            {
                entries.Add(Entry(++id, Parts, "P" + id));
                values.AddRange([Link(id, PartVariant, variant), Link(id, PartThing, KnownThing),
                    new(id, PartAmount, amount, null, null, null, null, null, null)]);
            }
        }

        return new RegistrySnapshotSource([Def(Owners, "OWNER"), variants, parts, Def(Things, "THING")], [], entries, values);
    }

    private static RegistrySnapshotValue Link(long entry, int field, long target) => new(entry, field, null, null, null, null, target, null, null);

    internal static RegistryDef Def(int id, string code)
    {
        var def = new RegistryDef(EcrCode.Create(code), Text(code), false);
        typeof(Entity<int>).GetProperty("Id")!.SetValue(def, id);
        return def;
    }

    private static RegistryFieldDef Field(int registry, int id, string code, CellDataType type, int? target, bool owns = false)
    {
        var field = new RegistryFieldDef(registry, EcrCode.Create(code), Text(code), type, id);
        typeof(Entity<int>).GetProperty("Id")!.SetValue(field, id);
        field.PointTo(target);
        if (owns)
        {
            typeof(RegistryFieldDef).GetProperty("RelationKind")!.SetValue(field, RegistryRelationKind.Composition);
        }

        return field;
    }

    private static RegistryEntry Entry(long id, int registry, string code, DateOnly? from = null, DateOnly? to = null, bool active = true)
    {
        var entry = new RegistryEntry(registry, EcrCode.Create(code), Text(code));
        typeof(Entity<long>).GetProperty("Id")!.SetValue(entry, id);
        typeof(RegistryEntry).GetProperty("ValidFrom")!.SetValue(entry, from);
        typeof(RegistryEntry).GetProperty("ValidTo")!.SetValue(entry, to);
        if (!active)
        {
            entry.Deactivate();
        }

        return entry;
    }

    internal static LocalizedText Text(string value) => new(new Dictionary<string, string> { ["en"] = value });

    private sealed class Context(long? owner, IRegistrySnapshot snapshot) : IBudgetedEvaluationContext
    {
        public EvaluationBudget? Budget { get; set; }

        public IRegistrySnapshot? Registries => snapshot;

        public PeriodContext Period { get; } = new(MonthStart, MonthEnd, CalendarMode.Actual, 2099, 6);

        public int ArgumentsRead { get; private set; }

        public ExpressionValue GetArgument(string name)
        {
            ArgumentsRead++;
            return owner is { } id ? ExpressionValue.Number(id) : ExpressionValue.Null;
        }

        public ExpressionValue GetRegistryField(long registryEntryId, string fieldCode) => snapshot.GetField(registryEntryId, fieldCode);

        public IReadOnlyList<ExpressionValue> Read(Ecr.Expressions.Ast.CellReferenceNode reference) => [];

        public ExpressionValue GetCell(int tableDefId, string rowKey, int columnDefId, int periodOffset) => ExpressionValue.Null;

        public IReadOnlyList<ExpressionValue> GetCellsByPredicate(int tableDefId, string filterJson, int columnDefId) => [];

        public ExpressionValue GetConstant(string name) => ExpressionValue.Null;

        public ExpressionValue GetFormulaResult(string name) => owner is { } id ? ExpressionValue.Number(id) : ExpressionValue.Null;

        public ExpressionValue GetHeader(string name) => ExpressionValue.Null;

        public ExpressionValue Convert(ExpressionValue value, string fromUnitCode, string toUnitCode) => value;
    }
}
