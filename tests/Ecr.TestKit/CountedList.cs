using System.Reflection;
using Ecr.Domain.Entities.Configuration;

namespace Ecr.TestKit;

/// <summary>
/// The list of an entity that counts the elements read through the interface the entity gives out: a search from the first element for each
/// formula shows as a number, on any machine.
/// </summary>
/// <remarks><c>Where</c> and <c>Select</c> read a <see cref="List{T}"/> past its interface and are not counted; <c>FirstOrDefault</c>,
/// <c>Any</c> with a condition, <c>SelectMany</c> and <c>foreach</c> are.</remarks>
public sealed class CountedList<T>(IEnumerable<T> items) : List<T>(items), IReadOnlyList<T>
{
    public long Reads { get; private set; }

    T IReadOnlyList<T>.this[int index]
    {
        get
        {
            Reads++;
            return this[index];
        }
    }

    IEnumerator<T> IEnumerable<T>.GetEnumerator()
    {
        for (var i = 0; i < Count; i++)
        {
            Reads++;
            yield return this[i];
        }
    }
}

/// <summary>Counting lists in the place of the lists a table keeps.</summary>
public static class CountedList
{
    /// <summary>Puts a counting copy into the place of the list.</summary>
    public static CountedList<T> Into<T>(TableDef table, string field)
    {
        var place = typeof(TableDef).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!;
        var counted = new CountedList<T>((List<T>)place.GetValue(table)!);
        place.SetValue(table, counted);
        return counted;
    }
}
