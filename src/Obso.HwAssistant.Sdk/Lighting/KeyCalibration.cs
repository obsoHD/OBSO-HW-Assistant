using System.Globalization;

namespace Obso.HwAssistant.Sdk.Lighting;

/// <summary>What the user said about one lit matrix cell.</summary>
public enum CellMark
{
    /// <summary>The cell lights a key (<see cref="CellRecord.Key"/>).</summary>
    Key,
    /// <summary>Nothing visible lit up: the cell has no LED.</summary>
    NotAKey,
    /// <summary>An underglow LED lit up (<see cref="CellRecord.Underglow"/> is its place around the outline, from 1).</summary>
    Underglow,
    /// <summary>Not sure: the cell keeps whatever the shipped layout says.</summary>
    Skip,
}

/// <summary>One answer of a calibration session.</summary>
/// <param name="Cell">Matrix cell, row-major (row * cols + col).</param>
/// <param name="Mark">What the cell is.</param>
/// <param name="Key">Key name for <see cref="CellMark.Key"/>, else null.</param>
/// <param name="Underglow">Place around the outline for <see cref="CellMark.Underglow"/> (1 = first), else 0.</param>
public readonly record struct CellRecord(int Cell, CellMark Mark, string? Key = null, int Underglow = 0);

/// <summary>Outcome of recording an answer.</summary>
public enum CalibrationResult
{
    Recorded,
    /// <summary>Every cell has an answer already; nothing was recorded.</summary>
    Finished,
    /// <summary>The key name isn't a legal layout key name.</summary>
    BadName,
    /// <summary>That key is already assigned to another cell (a key can light only one cell).</summary>
    DuplicateKey,
    /// <summary>That underglow place is already taken, or isn't 1 or more.</summary>
    DuplicateUnderglow,
}

/// <summary>A key whose matrix cell changed.</summary>
public readonly record struct KeyMove(string Key, int FromRow, int FromCol, int ToRow, int ToCol);

/// <summary>What a calibrated layout changes compared to the shipped one.</summary>
public sealed record LayoutDiff(
    IReadOnlyList<KeyMove> Moved,
    IReadOnlyList<string> Added,
    IReadOnlyList<string> Removed,
    int UnderglowBefore,
    int UnderglowAfter,
    bool UnderglowCellsChanged,
    int RowsBefore,
    int RowsAfter)
{
    public bool IsEmpty => Moved.Count == 0 && Added.Count == 0 && Removed.Count == 0 && !UnderglowCellsChanged && RowsBefore == RowsAfter;

    /// <summary>Short human summary, one line per kind of change.</summary>
    public IReadOnlyList<string> Describe()
    {
        var lines = new List<string>();
        if (IsEmpty) { lines.Add("Same as the built-in layout: every recorded key is where the file already says."); return lines; }
        if (RowsBefore != RowsAfter) lines.Add($"Matrix rows: {RowsBefore} → {RowsAfter}.");
        if (Moved.Count > 0)
            lines.Add($"{Moved.Count} moved: " + string.Join(", ", Moved.Select(m => $"{m.Key} (row {m.FromRow} col {m.FromCol} → row {m.ToRow} col {m.ToCol})")));
        if (Added.Count > 0) lines.Add($"{Added.Count} added: " + string.Join(", ", Added));
        if (Removed.Count > 0) lines.Add($"{Removed.Count} removed: " + string.Join(", ", Removed));
        if (UnderglowBefore != UnderglowAfter) lines.Add($"Underglow LEDs: {UnderglowBefore} → {UnderglowAfter}.");
        else if (UnderglowCellsChanged) lines.Add($"Underglow LEDs: still {UnderglowAfter}, on different cells or in a different order.");
        return lines;
    }
}

/// <summary>
/// One keyboard calibration pass (issue #60): visits every matrix cell of a key layout in order (row by
/// row), optionally plus one extra probe row below it, and records what lit up for each cell. Pure: it
/// never talks to a device; the host lights <see cref="Current"/> and feeds the answers in.
/// <para>
/// The result (<see cref="BuildLayout"/>) takes each key's rectangle from the shipped layout by name, so
/// the picture stays the same and only the cells change; keys the shipped file doesn't have are placed
/// in a column to the right of the board. Cells that were skipped or not reached keep the shipped
/// layout's key or underglow LED there, unless that key was recorded on another cell.
/// </para>
/// </summary>
public sealed class KeyCalibration
{
    readonly KeyLayout _shipped;
    readonly Dictionary<string, KeySpec> _shippedKeys;
    readonly List<CellRecord> _records = [];
    readonly int[] _order;

    /// <param name="shipped">The layout file that ships with the app (geometry and key names come from it).</param>
    /// <param name="probeExtraRow">Also visit one row below the shipped matrix (for a keyboard that may have more rows than its file says).</param>
    public KeyCalibration(KeyLayout shipped, bool probeExtraRow = false)
    {
        ArgumentNullException.ThrowIfNull(shipped);
        KeyLayoutFile.Validate(shipped);
        _shipped = shipped;
        _shippedKeys = shipped.Keys.ToDictionary(k => k.Key, StringComparer.Ordinal);
        BaseRows = shipped.Matrix.Rows;
        Cols = shipped.Matrix.Cols;
        ProbesExtraRow = probeExtraRow && BaseRows < 32 && (BaseRows + 1) * Cols <= KeyLayoutFile.MaxCells;
        Rows = BaseRows + (ProbesExtraRow ? 1 : 0);
        _order = [.. Enumerable.Range(0, Rows * Cols)];
    }

    /// <summary>The layout calibrated against.</summary>
    public KeyLayout Shipped => _shipped;
    /// <summary>Rows of the shipped matrix.</summary>
    public int BaseRows { get; }
    /// <summary>Rows visited: the shipped rows, plus one when probing an extra row.</summary>
    public int Rows { get; }
    public int Cols { get; }
    public bool ProbesExtraRow { get; }

    /// <summary>Cells in the order they are visited (row-major).</summary>
    public IReadOnlyList<int> Order => _order;
    /// <summary>Answers so far, one per visited cell, in visiting order.</summary>
    public IReadOnlyList<CellRecord> Records => _records;
    /// <summary>How many cells have an answer (also the position of <see cref="Current"/> in <see cref="Order"/>).</summary>
    public int Position => _records.Count;
    /// <summary>Total cells to visit.</summary>
    public int Count => _order.Length;
    public bool IsDone => _records.Count >= _order.Length;
    /// <summary>The cell to light now, or null when every cell has an answer.</summary>
    public int? Current => IsDone ? null : _order[_records.Count];
    /// <summary>True when <paramref name="cell"/> lies in the extra probe row.</summary>
    public bool IsExtraRow(int cell) => cell / Cols >= BaseRows;

    /// <summary>The key the shipped layout puts on <paramref name="cell"/>, if any.</summary>
    public KeySpec? ShippedKeyAt(int cell)
    {
        int row = cell / Cols, col = cell % Cols;
        return _shipped.Keys.FirstOrDefault(k => k.Row == row && k.Col == col);
    }

    /// <summary>The cell <paramref name="key"/> was recorded on in this session, or null.</summary>
    public int? CellOf(string key)
    {
        foreach (var r in _records)
            if (r.Mark == CellMark.Key && string.Equals(r.Key, key, StringComparison.Ordinal)) return r.Cell;
        return null;
    }

    /// <summary>The next free underglow place (1 + the highest recorded).</summary>
    public int NextUnderglow => _records.Where(r => r.Mark == CellMark.Underglow).Select(r => r.Underglow).DefaultIfEmpty(0).Max() + 1;

    /// <summary>Records that the current cell lights <paramref name="key"/>. A key can be recorded only once.</summary>
    public CalibrationResult RecordKey(string key)
    {
        if (IsDone) return CalibrationResult.Finished;
        if (!KeyLayoutFile.IsValidKey(key) || key.StartsWith("underglow-", StringComparison.Ordinal)) return CalibrationResult.BadName;
        if (CellOf(key) is not null) return CalibrationResult.DuplicateKey;
        _records.Add(new CellRecord(Current!.Value, CellMark.Key, key));
        return CalibrationResult.Recorded;
    }

    /// <summary>Records that the current cell has no LED.</summary>
    public CalibrationResult RecordNotAKey() => Add(CellMark.NotAKey);

    /// <summary>Records that the current cell is underglow LED number <paramref name="place"/> around the outline (from 1).</summary>
    public CalibrationResult RecordUnderglow(int place)
    {
        if (IsDone) return CalibrationResult.Finished;
        if (place < 1 || place > KeyLayoutFile.MaxEdge || _records.Any(r => r.Mark == CellMark.Underglow && r.Underglow == place))
            return CalibrationResult.DuplicateUnderglow;
        _records.Add(new CellRecord(Current!.Value, CellMark.Underglow, Underglow: place));
        return CalibrationResult.Recorded;
    }

    /// <summary>Records the current cell as the next underglow LED (<see cref="NextUnderglow"/>).</summary>
    public CalibrationResult RecordUnderglow() => RecordUnderglow(NextUnderglow);

    /// <summary>Leaves the current cell as the shipped layout has it.</summary>
    public CalibrationResult Skip() => Add(CellMark.Skip);

    CalibrationResult Add(CellMark mark)
    {
        if (IsDone) return CalibrationResult.Finished;
        _records.Add(new CellRecord(Current!.Value, mark));
        return CalibrationResult.Recorded;
    }

    /// <summary>Takes back the last answer; its cell becomes <see cref="Current"/> again. False if there was none.</summary>
    public bool Undo()
    {
        if (_records.Count == 0) return false;
        _records.RemoveAt(_records.Count - 1);
        return true;
    }

    /// <summary>
    /// The calibrated layout. With <paramref name="maxRows"/> (e.g. the rows the device is driven with),
    /// answers below that row are left out. Valid for <see cref="KeyLayoutFile.Parse(byte[])"/>; throws
    /// <see cref="KeyLayoutException"/> if nothing would be left (no key at all).
    /// </summary>
    /// <param name="when">Date written into the notes.</param>
    /// <param name="maxRows">Leave out rows from this one down (null = keep every row visited).</param>
    public KeyLayout BuildLayout(DateOnly when, int? maxRows = null)
    {
        int limit = Math.Min(Rows, maxRows is > 0 ? maxRows.Value : Rows);
        bool InRange(int cell) => cell / Cols < limit;
        var recorded = _records.Where(r => InRange(r.Cell)).ToList();
        int rows = Math.Max(BaseRows, recorded.Where(r => r.Mark is CellMark.Key or CellMark.Underglow).Select(r => r.Cell / Cols + 1).DefaultIfEmpty(0).Max());

        var answered = recorded.Where(r => r.Mark != CellMark.Skip).Select(r => r.Cell).ToHashSet();
        var recordedNames = recorded.Where(r => r.Mark == CellMark.Key).Select(r => r.Key!).ToHashSet(StringComparer.Ordinal);

        double right = _shipped.Keys.Max(k => k.X + k.W);
        int extras = 0;
        var keys = new List<KeySpec>();
        foreach (var r in recorded.Where(r => r.Mark == CellMark.Key))
        {
            KeySpec spec;
            if (_shippedKeys.TryGetValue(r.Key!, out var known))
                spec = new KeySpec { Key = known.Key, Label = known.Label, X = known.X, Y = known.Y, W = known.W, H = known.H };
            else
            {
                // A key the drawing doesn't have (media keys, a sixth macro key): a column right of the board.
                double y = Math.Min(extras++, KeyLayoutFile.MaxCoordinate);
                spec = new KeySpec { Key = r.Key!, Label = r.Key!.Length <= 16 ? r.Key : r.Key[..16], X = Math.Min(right + 0.5, KeyLayoutFile.MaxCoordinate), Y = y };
            }
            spec.Row = r.Cell / Cols;
            spec.Col = r.Cell % Cols;
            keys.Add(spec);
        }
        // Skipped and unreached cells keep the shipped key, unless it was recorded elsewhere
        foreach (var k in _shipped.Keys)
        {
            int cell = k.Row * Cols + k.Col;
            if (k.Row >= limit || answered.Contains(cell) || recordedNames.Contains(k.Key)) continue;
            keys.Add(new KeySpec { Key = k.Key, Label = k.Label, Row = k.Row, Col = k.Col, X = k.X, Y = k.Y, W = k.W, H = k.H });
        }

        var edge = recorded.Where(r => r.Mark == CellMark.Underglow).OrderBy(r => r.Underglow)
            .Select(r => new EdgeSpec { Row = r.Cell / Cols, Col = r.Cell % Cols }).ToList();
        foreach (var e in _shipped.Edge ?? [])
        {
            int cell = e.Row * Cols + e.Col;
            if (e.Row >= limit || answered.Contains(cell) || recorded.Any(r => r.Cell == cell && r.Mark == CellMark.Key)) continue;
            edge.Add(new EdgeSpec { Key = e.Key is { } n && !recordedNames.Contains(n) ? n : null, Row = e.Row, Col = e.Col });
        }

        int visited = _records.Count(r => InRange(r.Cell));
        int skipped = recorded.Count(r => r.Mark == CellMark.Skip);
        int cellsInRange = limit * Cols;
        bool complete = visited >= Math.Min(cellsInRange, _order.Length) && skipped == 0;
        int notKeys = recorded.Count(r => r.Mark == CellMark.NotAKey);
        var notes = string.Create(CultureInfo.InvariantCulture,
            $"Calibrated on {when:yyyy-MM-dd} with OBSO HW Assistant's key calibration: {recorded.Count(r => r.Mark == CellMark.Key)} keys, " +
            $"{recorded.Count(r => r.Mark == CellMark.Underglow)} underglow LEDs and {notKeys} cells without a key recorded; " +
            $"{skipped} skipped and {Math.Max(0, cellsInRange - visited)} not reached (those keep the built-in file's cells). " +
            $"Key positions are from the built-in layout '{_shipped.Id}'.");

        var layout = new KeyLayout
        {
            Id = _shipped.Id,
            Name = _shipped.Name,
            Verified = complete,
            Notes = notes,
            Source = "OBSO HW Assistant key calibration",
            Unit = _shipped.Unit,
            Matrix = new MatrixSize { Rows = rows, Cols = Cols },
            Keys = keys,
            Edge = edge.Count > 0 ? edge : null,
        };
        KeyLayoutFile.Validate(layout);
        return layout;
    }

    /// <summary>What <paramref name="calibrated"/> changes compared to <paramref name="shipped"/>.</summary>
    public static LayoutDiff Diff(KeyLayout shipped, KeyLayout calibrated)
    {
        ArgumentNullException.ThrowIfNull(shipped);
        ArgumentNullException.ThrowIfNull(calibrated);
        var before = shipped.Keys.ToDictionary(k => k.Key, StringComparer.Ordinal);
        var after = calibrated.Keys.ToDictionary(k => k.Key, StringComparer.Ordinal);
        var moved = new List<KeyMove>();
        foreach (var k in calibrated.Keys)
            if (before.TryGetValue(k.Key, out var old) && (old.Row != k.Row || old.Col != k.Col))
                moved.Add(new KeyMove(k.Key, old.Row, old.Col, k.Row, k.Col));
        var added = calibrated.Keys.Where(k => !before.ContainsKey(k.Key)).Select(k => k.Key).ToList();
        var removed = shipped.Keys.Where(k => !after.ContainsKey(k.Key)).Select(k => k.Key).ToList();
        var edgeBefore = (shipped.Edge ?? []).Select(e => (e.Row, e.Col)).ToList();
        var edgeAfter = (calibrated.Edge ?? []).Select(e => (e.Row, e.Col)).ToList();
        return new LayoutDiff(moved, added, removed, edgeBefore.Count, edgeAfter.Count, !edgeBefore.SequenceEqual(edgeAfter),
            shipped.Matrix.Rows, calibrated.Matrix.Rows);
    }
}
