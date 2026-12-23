// THROWAWAY EXPERIMENT (docyear): per-snapshot indexes instead of rebuilding them for every binding. EXP_FAST=1 turns them on.
using System.Runtime.CompilerServices;
using Ecr.Domain.Entities.Configuration;
namespace Ecr.Calculations;
internal static class ExpIndex
{
    internal static readonly bool On = Environment.GetEnvironmentVariable("EXP_FAST") == "1";
    private sealed class Ix { public Dictionary<int, string> Codes = null!; public ILookup<int, ColumnDef> ByTable = null!; public Dictionary<int, TableDef> Tables = null!; }
    private static readonly ConditionalWeakTable<TemplateVersionSnapshot, Ix> Map = new();
    private static Ix Of(TemplateVersionSnapshot s) => Map.GetValue(s, x =>
    {
        var t = new Dictionary<int, TableDef>();
        foreach (var d in x.Sheets.SelectMany(q => q.Tables)) { t.TryAdd(d.Id, d); }
        return new Ix { Codes = x.ColumnsById.ToDictionary(p => p.Key, p => p.Value.Code), ByTable = x.ColumnsById.Values.ToLookup(c => c.TableDefId), Tables = t };
    });
    internal static Dictionary<int, string> Codes(TemplateVersionSnapshot s) => On ? Of(s).Codes : s.ColumnsById.ToDictionary(p => p.Key, p => p.Value.Code);
    internal static IEnumerable<ColumnDef> Columns(TemplateVersionSnapshot s, int table) => On ? Of(s).ByTable[table] : s.ColumnsById.Values;
    internal static TableDef? Table(TemplateVersionSnapshot s, int id) => On ? Of(s).Tables.GetValueOrDefault(id) : s.Sheets.SelectMany(x => x.Tables).FirstOrDefault(t => t.Id == id);
}
