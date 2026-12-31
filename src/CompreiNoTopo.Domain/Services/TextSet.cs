using System.Collections;

namespace CompreiNoTopo.Domain.Services;

/// A few texts, each once and in order, compared by content: the record that holds them keeps comparing by value.
public sealed class TextSet : IReadOnlyList<string>, IEquatable<TextSet>
{
    private readonly string[] _items;

    private TextSet(string[] items) => _items = items;

    /// Null when there is nothing to hold.
    public static TextSet? Of(params IEnumerable<string> items) =>
        items.Where(i => !string.IsNullOrWhiteSpace(i)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray() is { Length: > 0 } kept
            ? new(kept) : null;

    public int Count => _items.Length;
    public string this[int index] => _items[index];
    public IEnumerator<string> GetEnumerator() => ((IEnumerable<string>)_items).GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public bool Equals(TextSet? other) => other is not null && _items.AsSpan().SequenceEqual(other._items);
    public override bool Equals(object? obj) => Equals(obj as TextSet);
    public override int GetHashCode() => _items.Aggregate(0, HashCode.Combine);
}
