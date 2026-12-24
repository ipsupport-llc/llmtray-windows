namespace LLMTray.Core.Logs;

/// <summary>Keeps a list's rows in line with the log: what's still there stays the same row.</summary>
public static class LogRows
{
    /// <summary>
    /// What makes an entry the same row while it changes: a request is known by its first line
    /// (its summary and numbers change as it runs), a line by itself.
    /// </summary>
    public static string Id(LogEntry entry)
    {
        var line = entry.Kind == LogKind.Request && entry.Lines.Count > 0 ? entry.Lines[0] : entry.Head;
        return $"{entry.Kind}|{line.Time}|{line.Message}";
    }

    /// <summary>
    /// Turns <paramref name="shown"/> into <paramref name="wanted"/> by removing and inserting only what
    /// differs, telling the caller each step to do the same to its rows. Rows gone from the top (the log's
    /// tail moved on), new ones at the end and ones that a filter lets in between all leave the rest alone.
    /// </summary>
    public static void Reconcile(List<string> shown, IReadOnlyList<string> wanted, Action<int> remove, Action<int> insert)
    {
        // How many times each is still to come in what's wanted: two entries may be alike.
        var toCome = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var id in wanted) toCome[id] = toCome.GetValueOrDefault(id) + 1;
        for (var i = 0; i < wanted.Count; i++)
        {
            while (i < shown.Count && shown[i] != wanted[i] && toCome.GetValueOrDefault(shown[i]) == 0)
            {
                shown.RemoveAt(i);
                remove(i);
            }
            if (i >= shown.Count || shown[i] != wanted[i])
            {
                shown.Insert(i, wanted[i]);
                insert(i);
            }
            toCome[wanted[i]]--;
        }
        while (shown.Count > wanted.Count)
        {
            shown.RemoveAt(shown.Count - 1);
            remove(shown.Count);
        }
    }
}
