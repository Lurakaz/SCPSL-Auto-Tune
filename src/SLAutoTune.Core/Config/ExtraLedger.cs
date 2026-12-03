namespace SLAutoTune.Core.Config;

/// <summary>What the tool wrote to one extra boot.config key, and what was there before it first did.</summary>
public sealed class LedgerEntry
{
    /// <summary>Value before the tool first changed the key (null = absent).</summary>
    public string? Before { get; set; }
    /// <summary>Value the tool last wrote (null = it removed the key).</summary>
    public string? After { get; set; }
    public DateTime Utc { get; set; }
}

/// <summary>
/// Tracks the extra-parameter keys the tool applied, so a later tune starts from the user's own file rather than from
/// an earlier tune's leftovers, and so restore can undo them even after a game update. A key the user (or Steam)
/// changed since is the user's again and is left alone.
/// </summary>
public static class ExtraLedger
{
    /// <summary>Keys whose current value is still what the tool wrote, mapped to the value to put back.</summary>
    public static Dictionary<string, string?> RevertMap(BootConfigDocument current, IReadOnlyDictionary<string, LedgerEntry>? ledger)
    {
        var map = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        if (ledger == null) return map;
        foreach (var (key, e) in ledger)
            if (current.Get(key) == e.After) map[key] = e.Before;
        return map;
    }

    /// <summary>
    /// The value of each extra-parameter key in the user's own file: <paramref name="current"/> with tool leftovers
    /// reverted. Core keys are included as they are.
    /// </summary>
    public static Dictionary<string, string?> BaseValues(BootConfigDocument current, IReadOnlyDictionary<string, LedgerEntry>? ledger)
    {
        var revert = RevertMap(current, ledger);
        var map = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var k in ExtraParameters.OwnedKeys.Concat(ManagedKeys.All).Concat(revert.Keys))
            map[k] = revert.TryGetValue(k, out var before) ? before : current.Get(k);
        return map;
    }

    /// <summary>Records an apply that turned <paramref name="before"/> into <paramref name="after"/>.</summary>
    public static void Update(IDictionary<string, LedgerEntry> ledger, BootConfigDocument before, BootConfigDocument after, DateTime utc)
    {
        // Catalog keys, plus keys an older version wrote (their entries must still be updated or dropped).
        foreach (var key in ExtraParameters.OwnedKeys.Concat(ledger.Keys.ToList()).Distinct(StringComparer.OrdinalIgnoreCase).ToList())
        {
            string? b = before.Get(key), a = after.Get(key);
            ledger.TryGetValue(key, out var e);
            if (a == b)
            {
                // Unchanged by this apply; an entry whose value was changed by someone else is no longer ours.
                if (e != null && e.After != a) ledger.Remove(key);
                continue;
            }
            string? origin = e != null && e.After == b ? e.Before : b;
            if (a == origin) ledger.Remove(key);
            else ledger[key] = new LedgerEntry { Before = origin, After = a, Utc = utc };
        }
    }
}
