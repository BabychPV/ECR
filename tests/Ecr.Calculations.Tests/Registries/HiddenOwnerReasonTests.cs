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
using Ecr.Expressions.Ast;
using Ecr.Expressions.Evaluation;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Calculations.Tests.Registries;

/// <summary>
/// F400, portion 1: the rows of an owner that is hidden in the month (a draft, ended, not in force yet) give a reason in a sum instead of a
/// silent 0 - and only there. With the switch off nobody listens at all: <see cref="HiddenOwnerRunTests"/>.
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
        "ROW.VARIANT = 100 OR ROW.VARIANT = @Owner", "ROW.VARIANT = @Owner OR ROW.THING = 299", "ROW.THING = 201", "ROW.AMOUNT > 1000",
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
        var (value, notes) = Ask(Sum, owner);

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
        var (value, notes) = Ask(Sum, owner);

        Assert.Equal(0m, value.AsNumber());
        Assert.Equal([RegistryNote.PartOfMonth], notes);
    }

    /// <summary>With <c>registry as of</c> the day of the row decides: an owner that is not in force on it is hidden, whatever the rest of the month.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Requirement", "F400-1")]
    public void On_the_date_of_a_row_the_owner_is_hidden_as_a_whole()
    {
        var reasons = Reasons();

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
        var (value, notes) = Ask(expression, EndedBefore);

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
    // Nor when the entry itself is switched off: it is not what hides the rows, and none leads to it.
    [InlineData("REGSUM('PART', ROW.THING = 203, ROW.AMOUNT)", InForce, RegistryNote.Unclear)]
    // Beside an owner under OR such a link asks for rows of its own; under AND the owner decides.
    [InlineData("REGSUM('PART', ROW.VARIANT.OWNER = 17 OR ROW.THING = 203, ROW.AMOUNT)", InForce, RegistryNote.Unclear)]
    [InlineData("REGSUM('PART', ROW.THING = 203 AND ROW.VARIANT.OWNER = 17, ROW.AMOUNT)", InForce, RegistryNote.NoRow)]
    public void What_is_not_a_hidden_owner_keeps_0_with_a_note(string expression, long? owner, RegistryNote note)
    {
        var (value, notes) = Ask(expression, owner);

        Assert.Equal(0m, value.AsNumber());
        Assert.Equal([note], notes);
    }

    /// <summary>What hides the rows is found under <c>OR</c> and two steps away.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Requirement", "F400-1")]
    [InlineData("REGSUM('PART', ROW.VARIANT = @Owner OR ROW.AMOUNT > 1000, ROW.AMOUNT)", RegistryMissCause.Ended, "V102")]
    [InlineData("REGSUM('PART', ROW.VARIANT.OWNER = 11, ROW.AMOUNT)", RegistryMissCause.Ended, "O11")]
    [InlineData("REGSUM('PART', 12 = ROW.VARIANT.OWNER AND ROW.THING = 201, ROW.AMOUNT)", RegistryMissCause.Draft, "O12")]
    // The owner is in force, everything between it and the rows is not.
    [InlineData("REGSUM('PART', ROW.VARIANT.OWNER = 16, ROW.AMOUNT)", RegistryMissCause.Ended, "V112")]
    public void The_hidden_owner_is_found_however_the_condition_names_it(string expression, RegistryMissCause cause, string named)
    {
        var (value, notes) = Ask(expression, EndedBefore);

        Assert.Equal((cause, named), (value.Miss?.Cause, value.Miss?.KeyText()));
        Assert.Empty(notes);
        Assert.Equal(0m, Eval(expression, EndedBefore, Source().Build(MonthEnd)).AsNumber());
    }

    /// <summary>No row of the registry is hidden: a link that is no owner finds just nothing, whether its entry is switched off or not.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Requirement", "F400-1")]
    [InlineData("ROW.THING = 203")]
    [InlineData("ROW.THING = 202")]
    [InlineData("ROW.VARIANT.OWNER = 17 OR ROW.THING = 203")]
    public void In_a_registry_without_hidden_rows_a_zero_stays_a_zero(string filter)
    {
        var reasons = Reasons();
        var source = Source((entries, values) =>
        {
            entries.RemoveAll(e => e.RegistryDefId is Variants or Parts && e.Id is not (InForce or 1001 or 1002));
            values.RemoveAll(v => !entries.Exists(e => e.Id == v.EntryId));
        });

        var value = Eval($"REGSUM('PART', {filter}, ROW.AMOUNT)", InForce, reasons.OfMonth(source.Build(MonthEnd)));

        Assert.Equal(0m, value.AsNumber());
        Assert.Equal([RegistryNote.NoRow], reasons.TakeNew());
    }

    /// <summary>
    /// One of the owners the condition names is in force and another is hidden: the number of the first stays, and it is told what is missing from it.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Requirement", "F400-1")]
    [InlineData("REGSUM('PART', ROW.VARIANT = 100 OR ROW.VARIANT = @Owner, ROW.AMOUNT)", EndedBefore, RegistryNote.Ended, "7")]
    [InlineData("REGSUM('PART', @Owner = ROW.VARIANT OR ROW.VARIANT = 100, ROW.AMOUNT)", Draft, RegistryNote.Draft, "7")]
    [InlineData("REGSUM('PART', ROW.VARIANT = 100 OR ROW.VARIANT = @Owner, ROW.AMOUNT)", NotYet, RegistryNote.NotYet, "7")]
    [InlineData("REGSUM('PART', ROW.VARIANT = 100 OR ROW.VARIANT = @Owner, ROW.AMOUNT)", EndedInside, RegistryNote.PartOfMonth, "7")]
    [InlineData("REGSUM('PART', (ROW.VARIANT = 100 OR ROW.VARIANT = @Owner) AND ROW.THING = 201, ROW.AMOUNT)", EndedBefore, RegistryNote.Ended, "7")]
    [InlineData("REGSUM('PART', (ROW.VARIANT = 100 AND ROW.THING = 201) OR (ROW.VARIANT = @Owner AND ROW.THING = 202), ROW.AMOUNT)", EndedBefore, RegistryNote.Ended, "7")]
    [InlineData("REGSUM('PART', ROW.VARIANT = 100 OR ROW.VARIANT.OWNER = 12, ROW.AMOUNT)", InForce, RegistryNote.Draft, "7")]
    [InlineData("REGCOUNT('PART', ROW.VARIANT = 100 OR ROW.VARIANT = @Owner)", EndedBefore, RegistryNote.Ended, "2")]
    [InlineData("REGAVG('PART', ROW.VARIANT = 100 OR ROW.VARIANT = @Owner, ROW.AMOUNT)", EndedBefore, RegistryNote.Ended, "3.5")]
    // Two steps: the owner is in force and one of its variants counts, others are switched off.
    [InlineData("REGSUM('PART', ROW.VARIANT.OWNER = 10, ROW.AMOUNT)", InForce, RegistryNote.RowsOff, "7")]
    public void A_part_of_the_rows_keeps_the_number_with_a_note(string expression, long owner, RegistryNote note, string number)
    {
        var (value, notes) = Ask(expression, owner);

        Assert.Equal(number, value.AsNumber()?.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal([note], notes);
    }

    /// <summary>
    /// Rows of an owner in force: those somebody switched off are told, those that ended or start later were replaced by others and are not.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Requirement", "F400-1")]
    [InlineData(false, null, null, true)]
    [InlineData(false, 5, null, false)]
    [InlineData(false, null, 7, false)]
    [InlineData(true, 5, null, false)]
    [InlineData(true, null, 7, false)]
    public void A_row_switched_off_under_an_owner_in_force_is_told(bool active, int? endedIn, int? startsIn, bool told)
    {
        var reasons = Reasons();
        var off = Entry(
            5000, Parts, "OFF", startsIn is { } from ? new DateOnly(2099, from, 1) : null, endedIn is { } to ? new DateOnly(2099, to, 15) : null, active);
        var source = Source((entries, values) =>
        {
            entries.Add(off);
            values.Add(Link(5000, PartVariant, InForce));
        });

        var value = Eval(Sum, InForce, reasons.OfMonth(source.Build(MonthEnd)));

        Assert.Equal(7m, value.AsNumber());
        Assert.Equal(told ? [RegistryNote.RowsOff] : [], reasons.TakeNew());
    }

    /// <summary>Nothing of what was asked for is hidden: no note.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Requirement", "F400-1")]
    [InlineData("REGSUM('PART', ROW.VARIANT = 100 OR ROW.VARIANT = @Owner, ROW.AMOUNT)", null)]
    [InlineData("REGSUM('PART', ROW.VARIANT = 100 OR ROW.VARIANT = @Owner, ROW.AMOUNT)", InForce)]
    [InlineData("REGSUM('PART', ROW.VARIANT = 100 OR ROW.AMOUNT > 1000, ROW.AMOUNT)", EndedBefore)]
    // A component that is switched off hides no row.
    [InlineData("REGSUM('PART', ROW.VARIANT = 100 AND (ROW.THING = 201 OR ROW.THING = 203), ROW.AMOUNT)", InForce)]
    [InlineData("REGSUM('PART', ROW.VARIANT = 100 OR ROW.THING = 203, ROW.AMOUNT)", InForce)]
    // The way to get only what is in force.
    [InlineData("IfAbsent(REGSUM('PART', ROW.VARIANT = 100, ROW.AMOUNT), 0) + IfAbsent(REGSUM('PART', ROW.VARIANT = @Owner, ROW.AMOUNT), 0)", EndedBefore)]
    public void A_whole_sum_has_no_note(string expression, long? owner)
    {
        var (value, notes) = Ask(expression, owner);

        Assert.Equal(7m, value.AsNumber());
        Assert.Empty(notes);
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

        var reasons = Reasons(new PermitHistoryStarts(headerFrom is { } month ? new DateOnly(2099, month, 16) : null, rows));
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
        var reasons = Reasons(new PermitHistoryStarts(new DateOnly(2099, 5, 16), new Dictionary<(int, string), DateOnly>()));

        var value = Eval(Sum, EndedBefore, reasons.OfMonth(Source().Build(MonthEnd)));

        Assert.Equal(0m, value.AsNumber());
        Assert.Equal(RegistryNote.HistoryNotRead, Assert.Single(reasons.TakeNew()));
        Assert.Empty(reasons.TakeNew());
    }

    /// <summary>
    /// With the switch on only a sum that was 0 may become a reason: every other answer is the one without a listener, for the same budget.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Requirement", "F400-1")]
    public void With_the_switch_on_only_a_zero_sum_may_become_a_reason()
    {
        var asked = Filters
            .SelectMany(f => Valued.Select(name => $"{name}('PART', {f}, ROW.AMOUNT)").Concat([$"REGCOUNT('PART', {f})", $"REGONE('PART', {f})"]))
            .Concat(["REGFIELD(@Owner, 'OWNER')", "REGFIND('VARIANT', 'V102')", "REGFIND('VARIANT', 'V100')", "REGFIND('THING', 'NONE')"])
            .ToList();
        var plain = Source().Build(MonthEnd);
        var reasonsGiven = 0;

        foreach (var expression in asked)
        {
            foreach (var owner in AllOwners.Select(o => (long?)o).Append(null))
            {
                var today = Measured(expression, owner, plain);
                var on = Measured(expression, owner, Reasons().OfMonth(plain));
                if (today == on)
                {
                    continue;
                }

                reasonsGiven++;
                Assert.True(
                    expression.StartsWith("REGSUM", StringComparison.Ordinal) && today.Answer == "Number 0 " && on.Answer == $"Error  {ExpressionErrors.NotAvailable}"
                    && today.Spent == on.Spent,
                    $"{expression}, owner {owner}: {today} became {on}");
            }
        }

        Assert.NotEqual(0, reasonsGiven);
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
        var (value, notes) = Ask(Sum, InForce);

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
        var (value, _) = Ask(expression, owner);

        Assert.Equal(expected, value.ErrorCode ?? value.AsNumber()?.ToString(System.Globalization.CultureInfo.InvariantCulture));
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

    /// <summary>The links are looked for without recursion: a condition of any length does not fill the stack, which would end the process.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Requirement", "F400-1")]
    [InlineData("AND")]
    [InlineData("OR")]
    public void A_very_long_condition_does_not_fill_the_stack(string join)
    {
        // Longer than the parser lets through, so the tree is made here.
        var sum = (FunctionNode)new Ecr.Expressions.Parsing.Parser()
            .Parse($"REGSUM('PART', ROW.AMOUNT = 1000 {join} ROW.VARIANT = @Owner, ROW.AMOUNT)", ExpressionDialect.Methodology).Expression!.Root;
        var both = (BinaryNode)sum.Arguments[1];
        var chain = both.Left;
        for (var i = 0; i < 10_000; i++)
        {
            chain = both with { Left = chain, Right = both.Left };
        }

        sum = sum with { Arguments = [sum.Arguments[0], both with { Left = chain }, sum.Arguments[2]] };
        ExpressionValue? value = null;
        Exception? failure = null;
        var thread = new Thread(
            () =>
            {
                try
                {
                    var context = new Context(EndedBefore, Reasons().OfMonth(Source().Build(MonthEnd))) { Budget = new EvaluationBudget(int.MaxValue) };
                    value = Evaluate(sum, context);
                }
                catch (Exception e)
                {
                    failure = e;
                }
            },
            maxStackSize: 256 * 1024);
        thread.Start();
        thread.Join();

        Assert.Null(failure);
        Assert.Equal(RegistryMissCause.Ended, value?.Miss?.Cause);
    }

    /// <summary>Damaged data: two hidden entries own each other. The way up ends, and the sum has its reason.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Requirement", "F400-1")]
    public void Owners_that_own_each_other_end_with_a_reason()
    {
        var source = Source((_, values) =>
        {
            values.RemoveAll(v => v.FieldDefId == VariantOwner && v.EntryId is (Draft or EndedBefore));
            values.AddRange([Link(Draft, VariantOwner, EndedBefore), Link(EndedBefore, VariantOwner, Draft)]);
        });

        var value = Eval(Sum, EndedBefore, Reasons().OfMonth(source.Build(MonthEnd)));

        Assert.Equal(ExpressionErrors.NotAvailable, value.ErrorCode);
    }

    /// <summary>A name that stands for itself: it is not followed for ever, and it is not taken for the permit of the row.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Requirement", "F400-1")]
    public void A_name_that_stands_for_itself_is_not_the_permit_of_the_row()
    {
        var reasons = Reasons(new PermitHistoryStarts(null, new Dictionary<(int, string), DateOnly> { [(5, "R1")] = new(2099, 6, 16) }));
        reasons.Next(5, "R2");
        var itself = new Ecr.Expressions.Parsing.Parser().Parse("!OWNER", ExpressionDialect.Methodology).Expression!.Root;

        var value = Evaluate(
            "REGSUM('PART', ROW.VARIANT = !OWNER, ROW.AMOUNT)",
            new Context(EndedBefore, reasons.OfMonth(Source().Build(MonthEnd))) { Meaning = itself });

        Assert.Equal(0m, value.AsNumber());
        Assert.Equal([RegistryNote.HistoryNotRead], reasons.TakeNew());
    }

    internal const string Sum = "REGSUM('PART', ROW.VARIANT = @Owner, ROW.AMOUNT)";

    internal static HiddenOwnerReasons Reasons(PermitHistoryStarts? histories = null)
        => new(new HiddenOwnerRules(true, histories ?? PermitHistoryStarts.None), MonthStart, MonthEnd);

    private static (ExpressionValue Value, IReadOnlyList<RegistryNote> Notes) Ask(string expression, long? owner)
    {
        var reasons = Reasons();
        var value = Eval(expression, owner, reasons.OfMonth(Source().Build(MonthEnd)));
        return (value, reasons.TakeNew());
    }

    private static ExpressionValue Eval(string expression, long? owner, IRegistrySnapshot snapshot)
        => Evaluate(expression, new Context(owner, snapshot));

    private static (string Answer, int Spent) Measured(string expression, long? owner, IRegistrySnapshot snapshot)
    {
        var context = new Context(owner, snapshot) { Budget = new EvaluationBudget(100_000) };
        var value = Evaluate(expression, context);
        return ($"{value.Type} {value.Value as decimal?} {value.ErrorCode}", context.Budget.Spent);
    }

    private static ExpressionValue Evaluate(string expression, IEvaluationContext context)
    {
        var parsed = new Ecr.Expressions.Parsing.Parser().Parse(expression, ExpressionDialect.Methodology);
        Assert.True(parsed.IsSuccess, expression);
        return Evaluate(parsed.Expression!.Root, context);
    }

    private static ExpressionValue Evaluate(AstNode root, IEvaluationContext context)
        => new Evaluator(new Ecr.Expressions.Functions.FunctionRegistry()).Evaluate(root, context, ExpressionDialect.Methodology);

    /// <summary>The registries.</summary>
    /// <param name="change">Changes the entries and their values first.</param>
    internal static RegistrySnapshotSource Source(Action<List<RegistryEntry>, List<RegistrySnapshotValue>>? change = null)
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

        change?.Invoke(entries, values);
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

        /// <summary>What every name stands for.</summary>
        public Ecr.Expressions.Ast.AstNode? Meaning { get; init; }

        public IRegistrySnapshot? Registries => snapshot;

        public Ecr.Expressions.Ast.AstNode? StandsFor(string name) => Meaning;

        public PeriodContext Period { get; } = new(MonthStart, MonthEnd, CalendarMode.Actual, 2099, 6);

        public ExpressionValue GetArgument(string name) => owner is { } id ? ExpressionValue.Number(id) : ExpressionValue.Null;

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
