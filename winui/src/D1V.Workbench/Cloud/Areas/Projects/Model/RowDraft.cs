using System.Text.Json;
using D1V.Core.Cloud;

namespace D1V.Workbench.Cloud.Areas.Projects;

/// <summary>What was typed into the row form, and how it becomes values for the server (DatabaseRowDraft).</summary>
public sealed class RowDraft
{
    public sealed record Field(string Text, bool IsNull);

    private readonly IReadOnlyList<DatabaseColumn> _columns;
    private readonly Dictionary<string, Field> _original = new(StringComparer.Ordinal);

    public RowDraft(IReadOnlyList<DatabaseColumn> columns, DatabaseRow? row)
    {
        _columns = columns;
        foreach (var column in columns)
        {
            var text = row?.Text(column.Name);
            Fields[column.Name] = _original[column.Name] = new Field(text ?? "", row is not null && text is null);
        }
    }

    public Dictionary<string, Field> Fields { get; } = new(StringComparer.Ordinal);

    /// <summary>Columns left empty are omitted when the database can fill them in. False names the column that does not fit.</summary>
    public bool TryInsert(out Dictionary<string, JsonElement> values, out DatabaseColumn? invalid) => Try(out values, out invalid, (column, field) =>
        field.IsNull || field.Text.Length > 0 ? true : !(column.HasDefault || column.IsNullable));

    /// <summary>Only the columns that were changed.</summary>
    public bool TryUpdate(out Dictionary<string, JsonElement> values, out DatabaseColumn? invalid) =>
        Try(out values, out invalid, (column, field) => field != _original[column.Name]);

    private bool Try(out Dictionary<string, JsonElement> values, out DatabaseColumn? invalid, Func<DatabaseColumn, Field, bool> include)
    {
        values = new(StringComparer.Ordinal);
        invalid = null;
        foreach (var column in _columns)
        {
            var field = Fields[column.Name];
            if (!include(column, field)) continue;
            var value = field.IsNull ? DatabaseRow.Null : DatabaseRow.Parse(field.Text, column);
            if (value is not { } parsed)
            {
                invalid = column;
                return false;
            }
            values[column.Name] = parsed;
        }
        return true;
    }
}
