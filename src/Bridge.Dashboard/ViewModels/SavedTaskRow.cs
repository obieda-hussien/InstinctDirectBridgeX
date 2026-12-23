using System;
using Bridge.Dashboard.Services;

namespace Bridge.Dashboard.ViewModels;

/// <summary>One task the owner has allowed his phone to start.</summary>
public sealed class SavedTaskRow
{
    public SavedTaskRow(SavedTaskDto row, Func<SavedTaskRow, Task> remove)
    {
        Id = row.Id;
        Name = row.Name;
        Tool = row.Tool;
        Arguments = string.IsNullOrWhiteSpace(row.ArgumentsJson) || row.ArgumentsJson == "{}" ? "" : row.ArgumentsJson!;
        RemoveCommand = new RelayCommand(() => _ = remove(this));
    }

    public string Id { get; }
    public string Name { get; }
    public string Tool { get; }
    public string Arguments { get; }
    public RelayCommand RemoveCommand { get; }
}
