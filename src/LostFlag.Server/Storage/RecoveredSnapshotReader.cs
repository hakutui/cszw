using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;

namespace LostFlag.Server.Storage;

/// <summary>
/// Shared row readers for the recovered 7.4.0 Master snapshots under Content/.
/// <see cref="RecoveredRuinExplorationCatalog"/> predates this helper and keeps
/// its own private copy; every snapshot added after it reads through here so the
/// Int32 range guard and the failure messages stay identical across catalogs.
/// </summary>
internal static class RecoveredSnapshotReader
{
    public static JsonObject LoadRoot(
        IWebHostEnvironment env,
        string fileName,
        string snapshotKind)
    {
        ArgumentNullException.ThrowIfNull(env);
        ArgumentException.ThrowIfNullOrWhiteSpace(env.ContentRootPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);

        var path = Path.Combine(env.ContentRootPath, "Content", fileName);
        return JsonNode.Parse(File.ReadAllText(path))?.AsObject() ??
            throw new InvalidOperationException(
                $"The recovered {snapshotKind} snapshot is empty.");
    }

    /// <summary>
    /// Reads a logical Master table. A present-but-empty array is legal: two
    /// recovered tables (raid kaleidoscope_assessments, synonym
    /// slot_reroll_lots) really do ship zero rows, and callers must not treat
    /// that as a corrupt snapshot.
    /// </summary>
    public static IReadOnlyList<JsonObject> ReadObjects(
        JsonObject root,
        string property,
        string snapshotKind)
    {
        ArgumentNullException.ThrowIfNull(root);

        if (root[property] is not JsonArray array)
        {
            throw new InvalidOperationException(
                $"The recovered {snapshotKind} snapshot is missing {property}.");
        }

        return ReadOnly(array.Select(node => node?.AsObject() ??
            throw new InvalidOperationException(
                $"The recovered {snapshotKind} {property} array contains a non-object row.")));
    }

    public static IReadOnlyDictionary<int, JsonObject> Index(
        IReadOnlyList<JsonObject> rows,
        string idProperty,
        string rowKind)
    {
        ArgumentNullException.ThrowIfNull(rows);

        var result = new Dictionary<int, JsonObject>();
        foreach (var row in rows)
        {
            var id = ReadInt(row, idProperty, rowKind);
            if (!result.TryAdd(id, row))
            {
                throw new InvalidOperationException(
                    $"The recovered {rowKind} rows contain duplicate id {id}.");
            }
        }

        return new ReadOnlyDictionary<int, JsonObject>(result);
    }

    public static IReadOnlyDictionary<long, JsonObject> IndexByLong(
        IReadOnlyList<JsonObject> rows,
        string idProperty,
        string rowKind)
    {
        ArgumentNullException.ThrowIfNull(rows);

        var result = new Dictionary<long, JsonObject>();
        foreach (var row in rows)
        {
            var id = ReadLong(row, idProperty, rowKind);
            if (!result.TryAdd(id, row))
            {
                throw new InvalidOperationException(
                    $"The recovered {rowKind} rows contain duplicate id {id}.");
            }
        }

        return new ReadOnlyDictionary<long, JsonObject>(result);
    }

    public static IReadOnlyDictionary<int, IReadOnlyList<JsonObject>> Group(
        IReadOnlyList<JsonObject> rows,
        string keyProperty,
        string rowKind)
    {
        ArgumentNullException.ThrowIfNull(rows);

        var groups = new Dictionary<int, List<JsonObject>>();
        foreach (var row in rows)
        {
            var key = ReadInt(row, keyProperty, rowKind);
            if (!groups.TryGetValue(key, out var group))
            {
                group = [];
                groups.Add(key, group);
            }

            group.Add(row);
        }

        return new ReadOnlyDictionary<int, IReadOnlyList<JsonObject>>(
            groups.ToDictionary(pair => pair.Key, pair => ReadOnly(pair.Value)));
    }

    public static int ReadInt(JsonObject row, string property, string rowKind)
    {
        var value = ReadLong(row, property, rowKind);
        if (value is < int.MinValue or > int.MaxValue)
        {
            throw new InvalidOperationException(
                $"Recovered {rowKind} row property {property} is outside the Int32 range.");
        }

        return (int)value;
    }

    public static long ReadLong(JsonObject row, string property, string rowKind)
    {
        ArgumentNullException.ThrowIfNull(row);

        if (!long.TryParse(
                row[property]?.ToString(),
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out var value))
        {
            throw new InvalidOperationException(
                $"Recovered {rowKind} row property {property} is missing or not an integer.");
        }

        return value;
    }

    /// <summary>
    /// Reads a numeric column that the recovered CSV leaves blank for "no
    /// value". Master exports blanks rather than zeros in optional reward and
    /// effect slots, so a blank must read as <paramref name="fallback"/> instead
    /// of failing the whole snapshot.
    /// </summary>
    public static long ReadOptionalLong(
        JsonObject row,
        string property,
        string rowKind,
        long fallback = 0)
    {
        ArgumentNullException.ThrowIfNull(row);

        var raw = row[property]?.ToString();
        if (string.IsNullOrWhiteSpace(raw))
        {
            return fallback;
        }

        if (!long.TryParse(
                raw,
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out var value))
        {
            throw new InvalidOperationException(
                $"Recovered {rowKind} row property {property} is not an integer.");
        }

        return value;
    }

    public static int ReadOptionalInt(
        JsonObject row,
        string property,
        string rowKind,
        int fallback = 0)
    {
        var value = ReadOptionalLong(row, property, rowKind, fallback);
        if (value is < int.MinValue or > int.MaxValue)
        {
            throw new InvalidOperationException(
                $"Recovered {rowKind} row property {property} is outside the Int32 range.");
        }

        return (int)value;
    }

    public static string ReadText(JsonObject row, string property)
    {
        ArgumentNullException.ThrowIfNull(row);
        return row[property]?.ToString() ?? string.Empty;
    }

    public static JsonObject Clone(JsonObject source) =>
        source.DeepClone().AsObject();

    public static IReadOnlyList<T> ReadOnly<T>(IEnumerable<T> source) =>
        new ReadOnlyCollection<T>(source.ToArray());

    /// <summary>
    /// Picks one row from a weighted candidate list. Selection is caller
    /// supplied so flows stay deterministic under test; production passes
    /// <see cref="System.Security.Cryptography.RandomNumberGenerator"/>.
    /// </summary>
    public static T SelectWeighted<T>(
        IReadOnlyList<(T Item, long Weight)> candidates,
        long selected,
        string rowKind)
    {
        ArgumentNullException.ThrowIfNull(candidates);

        var boundary = selected;
        foreach (var candidate in candidates)
        {
            boundary -= candidate.Weight;
            if (boundary < 0)
            {
                return candidate.Item;
            }
        }

        throw new InvalidOperationException(
            $"The recovered {rowKind} weighted selection did not resolve a row.");
    }

    /// <summary>
    /// Totals a weight column and rejects ranges the chooser cannot address.
    /// </summary>
    public static int TotalWeight<T>(
        IReadOnlyList<(T Item, long Weight)> candidates,
        string rowKind)
    {
        ArgumentNullException.ThrowIfNull(candidates);

        var total = candidates.Aggregate(0L, (sum, entry) =>
        {
            if (entry.Weight < 0)
            {
                throw new InvalidOperationException(
                    $"The recovered {rowKind} weights contain a negative value.");
            }

            return checked(sum + entry.Weight);
        });

        if (total is <= 0 or > int.MaxValue)
        {
            throw new InvalidOperationException(
                $"The recovered {rowKind} weights do not form a supported selection range.");
        }

        return (int)total;
    }
}
